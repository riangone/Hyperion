using System.Diagnostics;
using AiChatApp.Data;
using AiChatApp.Models;
using Microsoft.EntityFrameworkCore;

namespace AiChatApp.Services;

public class AttachmentService
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp" };

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".txt", ".md", ".markdown", ".csv", ".log", ".json", ".yaml", ".yml", ".xml",
          ".html", ".htm", ".css", ".js", ".ts", ".jsx", ".tsx", ".vue", ".svelte",
          ".py", ".rb", ".go", ".rs", ".cs", ".java", ".cpp", ".c", ".h", ".hpp",
          ".sh", ".bash", ".zsh", ".fish", ".ps1", ".bat", ".cmd",
          ".sql", ".graphql", ".proto", ".toml", ".ini", ".env", ".conf", ".cfg" };

    private const long MaxFileSizeBytes = 10 * 1024 * 1024; // 10 MB
    private const int MaxTextContentForPrompt = 60_000;      // chars injected into AI prompt
    private static readonly TimeSpan OrphanTtl = TimeSpan.FromHours(1);

    private readonly AppDbContext _db;
    private readonly IWebHostEnvironment _env;
    private readonly string _uploadsRoot;

    public AttachmentService(AppDbContext db, IWebHostEnvironment env, IConfiguration config)
    {
        _db = db;
        _env = env;
        _uploadsRoot = config["Attachments:RootPath"] ?? Path.Combine(env.ContentRootPath, "uploads");
    }

    public string GetUploadsDir(int userId)
    {
        var dir = Path.Combine(_uploadsRoot, userId.ToString());
        Directory.CreateDirectory(dir);
        return dir;
    }

    private string? ResolveFullPath(string? storedPath)
    {
        if (string.IsNullOrWhiteSpace(storedPath)) return null;
        var rel = storedPath.TrimStart('/');
        if (rel.StartsWith("uploads/", StringComparison.OrdinalIgnoreCase))
            rel = rel["uploads/".Length..];
        var full = Path.GetFullPath(Path.Combine(_uploadsRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
        var rootFull = Path.GetFullPath(_uploadsRoot);
        if (!full.StartsWith(rootFull, StringComparison.Ordinal)) return null;
        return full;
    }

    public async Task<(Attachment? Record, string? Error)> SaveAsync(IFormFile file, int userId)
    {
        if (file.Length == 0) return (null, "Empty file.");
        if (file.Length > MaxFileSizeBytes) return (null, $"File too large (max {MaxFileSizeBytes / 1024 / 1024} MB).");

        // 顺带清理该用户超过 1 小时未发送的孤立临时文件
        await CleanupOrphanFilesAsync(userId);

        var ext = Path.GetExtension(file.FileName);
        var safeName = Path.GetFileNameWithoutExtension(file.FileName);
        safeName = string.Concat(safeName.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_'));
        if (safeName.Length == 0) safeName = "file";
        if (safeName.Length > 60) safeName = safeName[..60];

        var storedName = $"{Guid.NewGuid():N}_{safeName}{ext}";
        var dir = GetUploadsDir(userId);
        var fullPath = Path.Combine(dir, storedName);

        using (var stream = File.Create(fullPath))
            await file.CopyToAsync(stream);

        var fileType = GetFileType(ext);
        var relativePath = $"{userId}/{storedName}";

        var attachment = new Attachment
        {
            UserId = userId,
            FileName = file.FileName,
            StoredPath = relativePath,
            ThumbnailPath = null,
            FileSize = file.Length,
            MimeType = file.ContentType ?? "application/octet-stream",
            FileType = fileType,
            UploadedAt = DateTime.UtcNow
        };
        _db.Attachments.Add(attachment);
        await _db.SaveChangesAsync();
        return (attachment, null);
    }

    public async Task<(string? FullPath, string? MimeType, string? FileName)> GetFileForUserAsync(int id, int userId)
    {
        var att = await _db.Attachments.AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == id && a.UserId == userId);
        if (att == null || string.IsNullOrEmpty(att.StoredPath)) return (null, null, null);
        var fullPath = ResolveFullPath(att.StoredPath);
        if (fullPath == null || !File.Exists(fullPath)) return (null, null, null);
        return (fullPath, att.MimeType, att.FileName);
    }

    /// <summary>
    /// 阅后即焚：AI 读取完毕后立即删除磁盘物理文件，仅保留消息中的文件名记录。
    /// </summary>
    public async Task BurnFilesAsync(IEnumerable<int> attachmentIds, int userId)
    {
        var ids = attachmentIds.ToList();
        if (ids.Count == 0) return;

        var attachments = await _db.Attachments
            .Where(a => ids.Contains(a.Id) && a.UserId == userId)
            .ToListAsync();

        foreach (var att in attachments)
        {
            var fullPath = ResolveFullPath(att.StoredPath);
            if (fullPath != null && File.Exists(fullPath))
                try { File.Delete(fullPath); } catch { }

            var thumbPath = ResolveFullPath(att.ThumbnailPath);
            if (thumbPath != null && File.Exists(thumbPath))
                try { File.Delete(thumbPath); } catch { }

            att.StoredPath = "";
            att.ThumbnailPath = null;
        }

        if (attachments.Count > 0)
            await _db.SaveChangesAsync();
    }

    private async Task CleanupOrphanFilesAsync(int userId)
    {
        var cutoff = DateTime.UtcNow - OrphanTtl;
        var orphans = await _db.Attachments
            .Where(a => a.UserId == userId && a.MessageId == null && a.UploadedAt < cutoff && a.StoredPath != "")
            .ToListAsync();
        if (orphans.Count == 0) return;
        foreach (var att in orphans)
        {
            var fullPath = ResolveFullPath(att.StoredPath);
            if (fullPath != null && File.Exists(fullPath))
                try { File.Delete(fullPath); } catch { }
            att.StoredPath = "";
            att.ThumbnailPath = null;
        }
        await _db.SaveChangesAsync();
    }

    public async Task<bool> DeleteAsync(int id, int userId)
    {
        var att = await _db.Attachments.FirstOrDefaultAsync(a => a.Id == id && a.UserId == userId);
        if (att == null) return false;

        var fullPath = ResolveFullPath(att.StoredPath);
        if (fullPath != null && File.Exists(fullPath)) File.Delete(fullPath);

        var thumbFullPath = ResolveFullPath(att.ThumbnailPath);
        if (thumbFullPath != null && File.Exists(thumbFullPath)) File.Delete(thumbFullPath);

        _db.Attachments.Remove(att);
        await _db.SaveChangesAsync();
        return true;
    }

    public static async Task<bool> TryGenerateThumbnailAsync(string sourceFullPath, string thumbFullPath, int maxDimension = 400, int quality = 75)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "ffmpeg",
                ArgumentList =
                {
                    "-v", "error",
                    "-y",
                    "-i", sourceFullPath,
                    "-vf", $"scale='min({maxDimension},iw)':-2",
                    "-q:v", quality.ToString(),
                    thumbFullPath
                },
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var process = new Process { StartInfo = psi };
            if (!process.Start()) return false;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await process.WaitForExitAsync(cts.Token);
            return process.ExitCode == 0 && File.Exists(thumbFullPath);
        }
        catch
        {
            return false;
        }
    }

    public async Task<int> BackfillMissingThumbnailsAsync(CancellationToken ct = default)
    {
        var missing = await _db.Attachments
            .Where(a => a.FileType == "image" && string.IsNullOrEmpty(a.ThumbnailPath))
            .ToListAsync(ct);

        int updated = 0;
        foreach (var att in missing)
        {
            var fullPath = Path.Combine(_env.WebRootPath, att.StoredPath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(fullPath)) continue;

            var dir = Path.GetDirectoryName(fullPath) ?? GetUploadsDir(att.UserId);
            var safeName = Path.GetFileNameWithoutExtension(att.FileName);
            safeName = string.Concat(safeName.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_'));
            if (string.IsNullOrEmpty(safeName)) safeName = "file";
            var thumbName = $"thumb_{Guid.NewGuid():N}_{safeName}.webp";
            var thumbFullPath = Path.Combine(dir, thumbName);

            if (await TryGenerateThumbnailAsync(fullPath, thumbFullPath))
            {
                att.ThumbnailPath = $"/uploads/{att.UserId}/{thumbName}";
                updated++;
            }
        }

        if (updated > 0)
        {
            await _db.SaveChangesAsync(ct);
        }
        return updated;
    }

    public async Task LinkToMessageAsync(IEnumerable<int> attachmentIds, int messageId, int userId)
    {
        var ids = attachmentIds.ToList();
        if (ids.Count == 0) return;
        var attachments = await _db.Attachments
            .Where(a => ids.Contains(a.Id) && a.UserId == userId && a.MessageId == null)
            .ToListAsync();
        foreach (var a in attachments) a.MessageId = messageId;
        await _db.SaveChangesAsync();
    }

    // Builds the context block that gets prepended to the AI prompt
    public async Task<string> BuildPromptContextAsync(IEnumerable<int> attachmentIds, int userId)
    {
        var ids = attachmentIds.ToList();
        if (ids.Count == 0) return "";

        var attachments = await _db.Attachments
            .Where(a => ids.Contains(a.Id) && a.UserId == userId)
            .ToListAsync();

        if (attachments.Count == 0) return "";

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("\n[Attached Files]:");

        foreach (var att in attachments)
        {
            var fullPath = ResolveFullPath(att.StoredPath);
            if (fullPath == null || !File.Exists(fullPath))
            {
                sb.AppendLine($"- File: {att.FileName} [burned / unavailable]");
                continue;
            }

            if (att.FileType == "image")
            {
                // Use absolute path with @ prefix for CLI image support
                sb.AppendLine($"- Image: @{fullPath}");
            }
            else if (att.FileType == "text")
            {
                var content = await File.ReadAllTextAsync(fullPath);
                if (content.Length > MaxTextContentForPrompt)
                    content = content[..MaxTextContentForPrompt] + "\n... [truncated]";
                var ext = Path.GetExtension(att.FileName).TrimStart('.');
                sb.AppendLine($"- File: {att.FileName}");
                sb.AppendLine($"```{ext}");
                sb.AppendLine(content);
                sb.AppendLine("```");
            }
            else
            {
                sb.AppendLine($"- File: {att.FileName} ({att.MimeType}, {att.FileSize / 1024} KB) [binary, content not available]");
            }
        }

        return sb.ToString();
    }

    private static string GetFileType(string ext)
    {
        if (ImageExtensions.Contains(ext)) return "image";
        if (TextExtensions.Contains(ext)) return "text";
        return "binary";
    }
}
