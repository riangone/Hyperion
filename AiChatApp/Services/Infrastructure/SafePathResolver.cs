using AiChatApp.Data;
using Microsoft.EntityFrameworkCore;

namespace AiChatApp.Services.Infrastructure;

public class SafePathResolver
{
    private readonly List<string> _allowedRoots;

    public SafePathResolver(IConfiguration config, AppDbContext db)
    {
        var configRoots = config.GetSection("FileManager:AllowedRoots").Get<string[]>()
            ?.Select(NormalizeDir).ToList() ?? new List<string>();

        var projectRoots = db.Projects
            .Select(p => p.RootPath)
            .Where(r => r != null)
            .Distinct()
            .ToList()
            .Select(r => NormalizeDir(r!))
            .ToList();

        _allowedRoots = configRoots.Concat(projectRoots).Distinct().ToList();
    }

    public string? Resolve(string? requestedRoot, string? relativePath)
    {
        string? root;
        if (requestedRoot == null)
        {
            root = _allowedRoots.FirstOrDefault();
        }
        else
        {
            var normalizedRequested = NormalizeDir(requestedRoot);
            root = _allowedRoots.FirstOrDefault(r => normalizedRequested == r);
        }

        if (root == null) return null;

        var full = Path.GetFullPath(Path.Combine(root, relativePath ?? ""));
        var rootNormalized = NormalizeDir(root);

        return full == rootNormalized.TrimEnd(Path.DirectorySeparatorChar) || full.StartsWith(rootNormalized, StringComparison.Ordinal)
            ? full : null;
    }

    private static string NormalizeDir(string p) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)) + Path.DirectorySeparatorChar;
}