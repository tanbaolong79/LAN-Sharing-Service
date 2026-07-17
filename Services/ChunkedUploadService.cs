using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LanFileShare;

public static class UploadLimits
{
    public const long MaxFileSize = 200L * 1024 * 1024 * 1024;
    public const int ChunkSize = 5 * 1024 * 1024;
    public const int MaxChunkRequestSize = ChunkSize + 1024 * 1024;
}

public class UploadSessionMeta
{
    public string UploadId { get; set; } = "";
    public string UserId { get; set; } = "";
    public string UserFolder { get; set; } = "";
    public string SubPath { get; set; } = "";
    public string SafeRelativePath { get; set; } = "";
    public long FileSize { get; set; }
    public string PartPath { get; set; } = "";
    public string SessionKey { get; set; } = "";
    public DateTime UpdatedAtUtc { get; set; }
    // 预解析的基础目录（共享文件夹上传时用，非空就跳过 UserFolder 解析）
    public string? ResolvedBaseDir { get; set; }
}

public class ChunkedUploadService
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };
    private readonly string _sessionsRoot;
    private readonly FileShareService _service;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    public ChunkedUploadService(FileShareService service)
    {
        _service = service;
        _sessionsRoot = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".upload-sessions");
        Directory.CreateDirectory(_sessionsRoot);
    }

    public (bool ok, string? error, string? uploadId, long uploadedBytes, int chunkSize, bool fileExists) Init(
        string userId, string userFolder, string subPath, string fileName, long fileSize, string? resolvedBaseDir = null)
    {
        if (fileSize <= 0) return (false, "无效的文件大小", null, 0, UploadLimits.ChunkSize, false);
        if (fileSize > UploadLimits.MaxFileSize)
            return (false, "单文件不能超过 200GB", null, 0, UploadLimits.ChunkSize, false);

        subPath = FileShareService.NormalizeSubPath(subPath);
        var safeRelativePath = SanitizeRelativePath(fileName.Replace('/', Path.DirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(safeRelativePath))
            return (false, "无效的文件名", null, 0, UploadLimits.ChunkSize, false);

        var baseDir = resolvedBaseDir ?? (userFolder == "__public__"
            ? _service.GetPublicSharePath()
            : _service.ResolveBaseDirectory(userFolder));
        var targetDir = string.IsNullOrEmpty(subPath) ? baseDir : Path.Combine(baseDir, subPath);
        var destPath = Path.Combine(targetDir, safeRelativePath);
        if (!FileShareService.IsPathUnderDirectory(baseDir, targetDir)
            || !FileShareService.IsPathUnderDirectory(baseDir, destPath))
            return (false, "无效的上传路径", null, 0, UploadLimits.ChunkSize, false);

        var fileExists = File.Exists(destPath);

        var sessionKey = BuildSessionKey(userId, subPath, safeRelativePath, fileSize);
        var userDir = GetUserDir(userId);
        Directory.CreateDirectory(userDir);

        var existing = FindExistingSession(userDir, sessionKey);
        if (existing != null)
        {
            var uploaded = GetPartLength(existing.PartPath);
            if (uploaded > fileSize) uploaded = 0;
            existing.UpdatedAtUtc = DateTime.UtcNow;
            SaveMeta(existing, userDir);
            return (true, null, existing.UploadId, uploaded, UploadLimits.ChunkSize, fileExists);
        }

        var uploadId = Guid.NewGuid().ToString("N");
        var partPath = Path.Combine(userDir, uploadId + ".part");
        var meta = new UploadSessionMeta
        {
            UploadId = uploadId,
            UserId = userId,
            UserFolder = userFolder,
            SubPath = subPath,
            SafeRelativePath = safeRelativePath,
            FileSize = fileSize,
            PartPath = partPath,
            SessionKey = sessionKey,
            UpdatedAtUtc = DateTime.UtcNow,
            ResolvedBaseDir = resolvedBaseDir
        };
        SaveMeta(meta, userDir);
        if (!File.Exists(partPath))
            File.Create(partPath).Dispose();

        return (true, null, uploadId, 0, UploadLimits.ChunkSize, fileExists);
    }

    public async Task<(bool ok, string? error, long uploadedBytes)> WriteChunkAsync(
        string userId, string uploadId, long offset, Stream body, CancellationToken ct)
    {
        var meta = LoadMeta(userId, uploadId);
        if (meta == null) return (false, "上传会话不存在或已过期", 0);

        // 获取上传限速 (MB/s)
        var (upLimitMBps, _) = _service.GetBandwidthLimit(userId);

        var gate = _locks.GetOrAdd(uploadId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var currentLen = GetPartLength(meta.PartPath);
            if (offset > meta.FileSize) return (false, "偏移量超出文件大小", currentLen);
            if (offset > currentLen) return (false, "请按顺序上传分块", currentLen);

            await using var fs = new FileStream(meta.PartPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            if (offset < fs.Length)
                fs.SetLength(offset);

            fs.Seek(offset, SeekOrigin.Begin);

            // 带限速和实时速度追踪的流拷贝
            var buffer = new byte[65536];
            long totalCopied = 0;
            long batchBytes = 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int read;
            while ((read = await body.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
            {
                await fs.WriteAsync(buffer, 0, read, ct);
                totalCopied += read;
                batchBytes += read;

                // 每约 256KB 更新一次速度追踪
                if (batchBytes >= 262144)
                {
                    _service.TrackUserUploadBytes(userId, batchBytes);
                    batchBytes = 0;
                }

                if (upLimitMBps > 0)
                {
                    var targetMs = totalCopied / (upLimitMBps * 1048576.0) * 1000.0;
                    var delay = targetMs - sw.ElapsedMilliseconds;
                    if (delay > 0)
                        await Task.Delay((int)Math.Min(delay, 1000), ct);
                }
            }
            // 补上尾部不足 256KB 的字节
            if (batchBytes > 0)
                _service.TrackUserUploadBytes(userId, batchBytes);

            var uploaded = fs.Length;
            if (uploaded > meta.FileSize)
            {
                fs.SetLength(meta.FileSize);
                uploaded = meta.FileSize;
            }

            meta.UpdatedAtUtc = DateTime.UtcNow;
            SaveMeta(meta, GetUserDir(userId));
            return (true, null, uploaded);
        }
        finally
        {
            gate.Release();
        }
    }

    public (bool ok, string? error, string? relativePath) Complete(string userId, string uploadId)
    {
        var meta = LoadMeta(userId, uploadId);
        if (meta == null) return (false, "上传会话不存在或已过期", null);

        var gate = _locks.GetOrAdd(uploadId, _ => new SemaphoreSlim(1, 1));
        gate.Wait();
        try
        {
            var uploaded = GetPartLength(meta.PartPath);
            if (uploaded != meta.FileSize)
                return (false, $"文件未传完（{uploaded}/{meta.FileSize} 字节）", null);

            var baseDir = meta.ResolvedBaseDir ?? (meta.UserFolder == "__public__"
                ? _service.GetPublicSharePath()
                : _service.ResolveBaseDirectory(meta.UserFolder));
            var targetDir = string.IsNullOrEmpty(meta.SubPath) ? baseDir : Path.Combine(baseDir, meta.SubPath);
            var destPath = Path.Combine(targetDir, meta.SafeRelativePath);
            if (!FileShareService.IsPathUnderDirectory(baseDir, destPath))
                return (false, "无效的目标路径", null);

            var destDir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(destDir) && !Directory.Exists(destDir))
                Directory.CreateDirectory(destDir);

            if (File.Exists(destPath))
                File.Delete(destPath);
            File.Move(meta.PartPath, destPath);

            _service.AddLog("UPLD", "客户端", $"接收文件: {meta.SafeRelativePath} ({FormatSize(meta.FileSize)})");

            DeleteSession(meta, GetUserDir(userId));
            return (true, null, meta.SafeRelativePath);
        }
        finally
        {
            gate.Release();
        }
    }

    private static string BuildSessionKey(string userId, string subPath, string safeRelativePath, long fileSize) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{userId}|{subPath}|{safeRelativePath}|{fileSize}"))).ToLowerInvariant();

    private string GetUserDir(string userId) => Path.Combine(_sessionsRoot, SanitizePathSegment(userId));

    // Windows 路径非法字符替换（: < > " / \ | ? *）
    private static string SanitizePathSegment(string segment)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = segment.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (invalid.Contains(chars[i])) chars[i] = '_';
        }
        return new string(chars);
    }

    private static long GetPartLength(string partPath) =>
        File.Exists(partPath) ? new FileInfo(partPath).Length : 0;

    private UploadSessionMeta? FindExistingSession(string userDir, string sessionKey)
    {
        if (!Directory.Exists(userDir)) return null;
        foreach (var metaFile in Directory.GetFiles(userDir, "*.json"))
        {
            try
            {
                var meta = JsonSerializer.Deserialize<UploadSessionMeta>(File.ReadAllText(metaFile), JsonOpts);
                if (meta != null && meta.SessionKey == sessionKey && File.Exists(meta.PartPath))
                    return meta;
            }
            catch { }
        }
        return null;
    }

    private UploadSessionMeta? LoadMeta(string userId, string uploadId)
    {
        var path = Path.Combine(GetUserDir(userId), uploadId + ".json");
        if (!File.Exists(path)) return null;
        try
        {
            var meta = JsonSerializer.Deserialize<UploadSessionMeta>(File.ReadAllText(path), JsonOpts);
            if (meta == null || meta.UploadId != uploadId) return null;
            return meta;
        }
        catch { return null; }
    }

    private static void SaveMeta(UploadSessionMeta meta, string userDir)
    {
        var path = Path.Combine(userDir, meta.UploadId + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(meta, JsonOpts));
    }

    private static void DeleteSession(UploadSessionMeta meta, string userDir)
    {
        var metaPath = Path.Combine(userDir, meta.UploadId + ".json");
        if (File.Exists(metaPath)) File.Delete(metaPath);
        if (File.Exists(meta.PartPath)) File.Delete(meta.PartPath);
    }

    public void CancelSession(string userId, string uploadId)
    {
        var meta = LoadMeta(userId, uploadId);
        if (meta == null) return;

        var gate = _locks.GetOrAdd(uploadId, _ => new SemaphoreSlim(1, 1));
        gate.Wait();
        try
        {
            DeleteSession(meta, GetUserDir(userId));
        }
        finally
        {
            gate.Release();
        }
    }

    private static string SanitizeRelativePath(string path)
    {
        var parts = path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var safe = parts
            .Where(p => !string.IsNullOrWhiteSpace(p) && p != "..")
            .Select(p => string.Join("_", p.Split(Path.GetInvalidFileNameChars())));
        return string.Join(Path.DirectorySeparatorChar.ToString(), safe);
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 0) return "0 B";
        string[] sizes = { "B", "KB", "MB", "GB", "TB" };
        int order = 0;
        double len = bytes;
        while (len >= 1024 && order < sizes.Length - 1) { order++; len /= 1024; }
        return $"{len:0.#} {sizes[order]}";
    }
}
