using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.IO.Compression;
using AiChatApp.Services.Infrastructure;

namespace AiChatApp.Endpoints;

public static class FileManagerEndpoints
{
    public static void MapFileManagerEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/files").RequireAuthorization();

        // GET /api/files/download?path=...&root=... → download file (or folder as zip)
        group.MapGet("/download", async (HttpContext ctx, [FromQuery] string? path, [FromQuery] string? root, SafePathResolver safePathResolver) =>
        {
            var safePath = safePathResolver.Resolve(root, path);
            if (safePath == null)
                return Results.Content(BuildErrorHtml("Access denied"), "text/html");

            if (Directory.Exists(safePath))
                return DownloadDirectoryAsZip(safePath);

            if (!System.IO.File.Exists(safePath))
                return Results.Content(BuildErrorHtml("File not found"), "text/html");

            try
            {
                var fileName = Path.GetFileName(safePath);
                return Results.File(safePath, "application/octet-stream", fileName);
            }
            catch (UnauthorizedAccessException)
            {
                return Results.Content(BuildErrorHtml("Access denied"), "text/html");
            }
        });

        // GET /api/files/download-zip?path=...&root=... → download directory as zip archive
        group.MapGet("/download-zip", (HttpContext ctx, [FromQuery] string? path, [FromQuery] string? root, SafePathResolver safePathResolver) =>
        {
            var safePath = safePathResolver.Resolve(root, path);
            if (safePath == null)
                return Results.Content(BuildErrorHtml("Access denied"), "text/html");
            if (!Directory.Exists(safePath))
                return Results.Content(BuildErrorHtml("Directory not found"), "text/html");

            return DownloadDirectoryAsZip(safePath);
        });

        // GET /api/files?path=/home/user/...&root=/path/to/root → list directory contents as HTML
        group.MapGet("/", async (HttpContext ctx, [FromQuery] string? path, [FromQuery] string? root, [FromQuery] int? page, [FromQuery] int? pageSize, SafePathResolver safePathResolver) =>
        {
            var userId = int.Parse(ctx.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var safePath = safePathResolver.Resolve(root, path);
            if (safePath == null)
                return Results.Content(BuildErrorHtml("Access denied"), "text/html");
            if (!Directory.Exists(safePath))
                return Results.Content(BuildErrorHtml("Directory not found"), "text/html");

            var p = Math.Max(1, page ?? 1);
            var ps = Math.Clamp(pageSize ?? 100, 10, 500);

            var entries = new List<FileEntry>();
            int dirCount = 0;
            int fileCount = 0;
            try
            {
                foreach (var dir in Directory.GetDirectories(safePath))
                {
                    var info = new DirectoryInfo(dir);
                    entries.Add(new FileEntry
                    {
                        Name = info.Name,
                        FullPath = info.FullName,
                        IsDirectory = true,
                        Size = 0,
                        ModifiedAt = info.LastWriteTime
                    });
                    dirCount++;
                }
                foreach (var file in Directory.GetFiles(safePath))
                {
                    var info = new FileInfo(file);
                    entries.Add(new FileEntry
                    {
                        Name = info.Name,
                        FullPath = info.FullName,
                        IsDirectory = false,
                        Size = info.Length,
                        ModifiedAt = info.LastWriteTime
                    });
                    fileCount++;
                }
            }
            catch (UnauthorizedAccessException)
            {
                return Results.Content(BuildErrorHtml("Access denied"), "text/html");
            }

            var sortedEntries = entries.OrderByDescending(e => e.IsDirectory).ThenBy(e => e.Name).ToList();
            var totalCount = sortedEntries.Count;
            var paginatedEntries = sortedEntries.Skip((p - 1) * ps).Take(ps).ToList();
            var hasMore = (p * ps) < totalCount;

            var baseDir = safePathResolver.Resolve(root, null) ?? "";
            return Results.Content(BuildFileListHtml(paginatedEntries, safePath, baseDir, p, ps, hasMore, totalCount, dirCount, fileCount), "text/html");
        });

        // GET /api/files/content?path=...&root=... → read file content as HTML
        group.MapGet("/content", async (HttpContext ctx, [FromQuery] string? path, [FromQuery] string? root, SafePathResolver safePathResolver, IConfiguration config) =>
        {
            var safePath = safePathResolver.Resolve(root, path);
            if (safePath == null)
                return Results.Content(BuildErrorHtml("Access denied"), "text/html");
            if (!System.IO.File.Exists(safePath))
                return Results.Content(BuildErrorHtml("File not found"), "text/html");

            try
            {
                var fileInfo = new FileInfo(safePath);
                var isBinary = IsBinaryFile(safePath);
                var maxReadBytes = config.GetValue<long>("FileManager:MaxReadBytes", 2097152);
                string content = "";

                if (!isBinary)
                {
                    if (fileInfo.Length > maxReadBytes)
                    {
                        using var fs = new FileStream(safePath, FileMode.Open, FileAccess.Read, FileShare.Read, (int)Math.Min(maxReadBytes, int.MaxValue), FileOptions.SequentialScan);
                        using var sr = new StreamReader(fs);
                        var buffer = new char[maxReadBytes];
                        var read = await sr.ReadAsync(buffer, 0, buffer.Length);
                        content = new string(buffer, 0, read) + $"\n\n... [File truncated: {fileInfo.Length:N0} bytes exceeds max read limit of {maxReadBytes:N0} bytes]";
                    }
                    else
                    {
                        content = await System.IO.File.ReadAllTextAsync(safePath);
                    }
                }

                var ext = Path.GetExtension(safePath).ToLowerInvariant();
                var language = GetLanguageFromExtension(ext);
                return Results.Content(BuildFileContentHtml(safePath, content, language, safePathResolver.Resolve(root, null) ?? "", isBinary), "text/html");
            }
            catch (UnauthorizedAccessException)
            {
                return Results.Content(BuildErrorHtml("Access denied"), "text/html");
            }
        });

        // POST /api/files → create file or directory (Admin only)
        group.MapPost("/", async (HttpContext ctx, [FromForm] string path, [FromForm] string? root, [FromForm] string? content, [FromForm] bool isDirectory, SafePathResolver safePathResolver) =>
        {
            var safePath = safePathResolver.Resolve(root, path);
            if (safePath == null)
                return Results.Problem("Access denied", statusCode: 403);
            try
            {
                if (isDirectory)
                {
                    Directory.CreateDirectory(safePath);
                }
                else
                {
                    var dir = Path.GetDirectoryName(safePath)!;
                    Directory.CreateDirectory(dir);
                    await System.IO.File.WriteAllTextAsync(safePath, content ?? "");
                }
                return Results.Ok("Saved");
            }
            catch (UnauthorizedAccessException)
            {
                return Results.Problem("Access denied", statusCode: 403);
            }
            catch (Exception ex)
            {
                return Results.Problem($"Failed to save file: {ex.Message}", statusCode: 500);
            }
        }).RequireAuthorization("AdminOnly").DisableAntiforgery();

        // POST /api/files/upload → upload multiple files (Admin only)
        group.MapPost("/upload", async (HttpContext ctx, [FromForm] string? path, [FromForm] string? root, SafePathResolver safePathResolver) =>
        {
            var safePath = safePathResolver.Resolve(root, path);
            if (safePath == null)
                return Results.Problem("Access denied", statusCode: 403);
            if (!Directory.Exists(safePath))
                Directory.CreateDirectory(safePath);

            try
            {
                if (!ctx.Request.HasFormContentType)
                    return Results.BadRequest("Invalid form data");

                var form = await ctx.Request.ReadFormAsync();
                var files = form.Files;

                foreach (var file in files)
                {
                    var targetFilePath = Path.Combine(safePath, file.FileName);
                    using var stream = new FileStream(targetFilePath, FileMode.Create);
                    await file.CopyToAsync(stream);
                }
                return Results.Ok("Uploaded");
            }
            catch (Exception ex)
            {
                return Results.Problem($"Upload failed: {ex.Message}", statusCode: 500);
            }
        }).RequireAuthorization("AdminOnly").DisableAntiforgery();

        // DELETE /api/files?path=...&root=... → delete file or directory (Admin only)
        group.MapDelete("/", async (HttpContext ctx, [FromQuery] string? path, [FromQuery] string? root, SafePathResolver safePathResolver) =>
        {
            var safePath = safePathResolver.Resolve(root, path);
            if (safePath == null)
                return Results.Content(BuildErrorHtml("Access denied"), "text/html");
            try
            {
                if (Directory.Exists(safePath))
                    Directory.Delete(safePath, true);
                else if (System.IO.File.Exists(safePath))
                    System.IO.File.Delete(safePath);
                return Results.Ok("Deleted");
            }
            catch (UnauthorizedAccessException)
            {
                return Results.Content(BuildErrorHtml("Access denied"), "text/html");
            }
        }).RequireAuthorization("AdminOnly");
    }

    private static IResult DownloadDirectoryAsZip(string safePath)
    {
        var tempZipPath = Path.Combine(Path.GetTempPath(), $"aichat_zip_{Guid.NewGuid():N}.zip");
        try
        {
            var dirName = Path.GetFileName(safePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(dirName))
                dirName = "folder";

            var zipFileName = $"{dirName}.zip";

            ZipFile.CreateFromDirectory(safePath, tempZipPath, CompressionLevel.Fastest, includeBaseDirectory: false);

            var fs = new FileStream(tempZipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.DeleteOnClose);
            return Results.File(fs, "application/zip", zipFileName);
        }
        catch (UnauthorizedAccessException)
        {
            if (System.IO.File.Exists(tempZipPath))
            {
                try { System.IO.File.Delete(tempZipPath); } catch { }
            }
            return Results.Content(BuildErrorHtml("Access denied"), "text/html");
        }
        catch (Exception ex)
        {
            if (System.IO.File.Exists(tempZipPath))
            {
                try { System.IO.File.Delete(tempZipPath); } catch { }
            }
            return Results.Content(BuildErrorHtml($"Failed to create zip: {ex.Message}"), "text/html");
        }
    }

    private static string GetLanguageFromExtension(string ext) => ext switch
    {
        ".cs" => "csharp",
        ".js" => "javascript",
        ".ts" => "typescript",
        ".html" => "html",
        ".css" => "css",
        ".json" => "json",
        ".xml" => "xml",
        ".md" or ".markdown" => "markdown",
        ".py" => "python",
        ".java" => "java",
        ".c" or ".cpp" or ".h" => "cpp",
        ".sh" or ".bash" => "bash",
        _ => "plaintext"
    };

    private static string BuildFileListHtml(List<FileEntry> entries, string currentPath, string baseDir, int page, int pageSize, bool hasMore, int totalCount, int dirCount, int fileCount)
    {
        var parentPath = Directory.GetParent(currentPath)?.FullName ?? currentPath;
        
        // Ensure parent doesn't go above baseDir
        if (!parentPath.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase))
            parentPath = baseDir;

        var relPath = Path.GetRelativePath(baseDir, currentPath).Replace('\\', '/');
        if (relPath == ".") relPath = "";

        var parentRel = Path.GetRelativePath(baseDir, parentPath).Replace('\\', '/');
        if (parentRel == ".") parentRel = "";

        var isRoot = string.IsNullOrEmpty(relPath);

        var sb = new StringBuilder();
        
        // Only render header and breadcrumbs on page 1
        if (page == 1)
        {
            var upBtnClass = isRoot ? "btn btn-ghost btn-sm btn-circle opacity-20 pointer-events-none" : "btn btn-ghost btn-sm btn-circle opacity-60 hover:opacity-100 hover:bg-base-200";
            var upBtnClick = isRoot ? "" : $"onclick=\"browsePath('{parentRel.Replace("'", "\\'")}')\"";

            sb.Append($"""
                <div class="p-4 border-b border-base-content/5 space-y-3 bg-base-100/50 backdrop-blur shrink-0">
                    <div class="flex items-center justify-between gap-2 flex-wrap sm:flex-nowrap">
                        <div class="flex items-center gap-2 min-w-0">
                            <div class="w-8 h-8 rounded-xl bg-primary/10 text-primary flex items-center justify-center shrink-0">
                                <svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="2" stroke="currentColor" class="w-4 h-4"><path stroke-linecap="round" stroke-linejoin="round" d="M2.25 12.75V12A2.25 2.25 0 0 1 4.5 9.75h15A2.25 2.25 0 0 1 21.75 12v.75m-19.5 0A2.25 2.25 0 0 0 4.5 15h15a2.25 2.25 0 0 0 2.25-2.25m-19.5 0v.243a2.25 2.25 0 0 1 1.5 2.121v.001a2.25 2.25 0 0 0 2.25 2.25h15a2.25 2.25 0 0 0 2.25-2.25v-.001a2.25 2.25 0 0 1 1.5-2.121V12.75" /></svg>
                            </div>
                            <div class="min-w-0">
                                <h3 class="text-[10px] font-black uppercase tracking-[0.2em] opacity-40" data-i18n="files">File Manager</h3>
                                <div class="text-[9px] opacity-40 font-mono truncate">{dirCount} dirs · {fileCount} files (total {totalCount})</div>
                            </div>
                        </div>
                        <div class="flex gap-1.5 items-center font-sans ml-auto">
                            <button {upBtnClick} class="{upBtnClass}" title="Go Up (Parent Directory)">
                                <svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="2.5" stroke="currentColor" class="w-4 h-4"><path stroke-linecap="round" stroke-linejoin="round" d="M4.5 10.5 12 3m0 0 7.5 7.5M12 3v18" /></svg>
                            </button>
                            <button onclick="browsePath(currentFilesPath)" class="btn btn-ghost btn-sm btn-circle opacity-60 hover:opacity-100 hover:bg-base-200" title="Refresh">
                                <svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="2" stroke="currentColor" class="w-4 h-4"><path stroke-linecap="round" stroke-linejoin="round" d="M16.023 9.348h4.992v-.001M2.985 19.644v-4.992m0 0h4.992m-4.993 0 3.181 3.183a8.25 8.25 0 0 0 13.803-3.7M4.031 9.865a8.25 8.25 0 0 1 13.803-3.7l3.181 3.182m0-4.991v4.99" /></svg>
                            </button>
                            <a href="/api/files/download-zip?path={Uri.EscapeDataString(relPath)}&root={Uri.EscapeDataString(baseDir)}" download class="btn btn-ghost btn-sm btn-circle opacity-60 hover:opacity-100 hover:bg-base-200 text-primary" title="Download Current Folder as ZIP">
                                <svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="2" stroke="currentColor" class="w-4.5 h-4.5"><path stroke-linecap="round" stroke-linejoin="round" d="M20.25 7.5l-.625 10.632a2.25 2.25 0 0 1-2.247 2.118H6.622a2.25 2.25 0 0 1-2.247-2.118L3.75 7.5m8.25 3v6.75m0 0l-3-3m3 3l3-3M3.375 7.5h17.25c.621 0 1.125-.504 1.125-1.125v-1.5c0-.621-.504-1.125-1.125-1.125H3.375c-.621 0-1.125.504-1.125 1.125v1.5c0 .621.504 1.125 1.125 1.125Z" /></svg>
                            </a>
                            <button onclick="showRootSettings()" class="btn btn-ghost btn-sm btn-circle opacity-60 hover:opacity-100 hover:bg-base-200" title="Set Root Directory">
                                <svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="1.5" stroke="currentColor" class="w-5 h-5"><path stroke-linecap="round" stroke-linejoin="round" d="M9.594 3.94c.09-.542.56-.94 1.11-.94h2.593c.55 0 1.02.398 1.11.94l.213 1.281c.063.374.313.686.645.87.074.04.147.083.22.127.324.196.72.257 1.075.124l1.217-.456a1.125 1.125 0 0 1 1.37.49l1.296 2.247a1.125 1.125 0 0 1-.26 1.431l-1.003.827c-.293.24-.438.613-.431.992a6.759 6.759 0 0 1 0 .255c-.007.378.138.75.43.99l1.005.828c.424.35.534.954.26 1.43l-1.298 2.247a1.125 1.125 0 0 1-1.369.491l-1.217-.456c-.355-.133-.75-.072-1.076.124a6.57 6.57 0 0 1-.22.127c-.332.183-.582.495-.644.869l-.213 1.28c-.09.543-.56.941-1.11.941h-2.594c-.55 0-1.02-.398-1.11-.94l-.213-1.281c-.062-.374-.312-.686-.644-.87a6.52 6.52 0 0 1-.222-.127c-.324-.196-.72-.257-1.075-.124l-1.217.456a1.125 1.125 0 0 1-1.369-.49l-1.297-2.247a1.125 1.125 0 0 1 .26-1.431l1.004-.827c.292-.24.437-.613.43-.992a6.932 6.932 0 0 1 0-.255c.007-.378-.138-.75-.43-.99l-1.004-.828a1.125 1.125 0 0 1-.26-1.43l1.297-2.247a1.125 1.125 0 0 1 1.37-.491l1.216.456c.356.133.751.072 1.076-.124.072-.044.146-.087.22-.128.332-.183.582-.495.644-.869l.214-1.281Z" /><path stroke-linecap="round" stroke-linejoin="round" d="M15 12a3 3 0 1 1-6 0 3 3 0 0 1 6 0Z" /></svg>
                            </button>
                            <button onclick="document.getElementById('fm-file-upload-input').click()" class="btn btn-ghost btn-sm btn-circle opacity-60 hover:opacity-100 hover:bg-base-200" title="Upload Files">
                                <svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="2" stroke="currentColor" class="w-4.5 h-4.5"><path stroke-linecap="round" stroke-linejoin="round" d="M3 16.5v2.25A2.25 2.25 0 0 0 5.25 21h13.5A2.25 2.25 0 0 0 21 18.75V16.5m-13.5-9L12 3m0 0 4.5 4.5M12 3v13.5" /></svg>
                            </button>
                            <input type="file" id="fm-file-upload-input" class="hidden" multiple onchange="uploadFiles(this.files)" />
                            
                            <div class="dropdown dropdown-end">
                                <div tabindex="0" role="button" class="btn btn-primary btn-sm rounded-xl px-4 shadow-lg shadow-primary/20 border-none flex items-center gap-1.5">
                                    <svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="2.5" stroke="currentColor" class="w-4 h-4"><path stroke-linecap="round" stroke-linejoin="round" d="M12 4.5v15m7.5-7.5h-15" /></svg>
                                    <span data-i18n="new">New</span>
                                </div>
                                <ul tabindex="0" class="dropdown-content z-[120] menu p-2 shadow-xl bg-base-300 rounded-xl w-36 border border-base-content/5 mt-1 font-sans">
                                    <li><a onclick="createFile()" class="text-xs font-bold py-2.5 flex items-center gap-2"><svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="2" stroke="currentColor" class="w-4 h-4"><path stroke-linecap="round" stroke-linejoin="round" d="M19.5 14.25v-2.625a3.375 3.375 0 0 0-3.375-3.375h-1.5A1.125 1.125 0 0 1 13.5 7.875v-1.5a3.375 3.375 0 0 0-3.375-3.375H8.25m2.25 0H5.625c-.621 0-1.125.504-1.125 1.125v17.25c0 .621.504 1.125 1.125 1.125h12.75c.621 0 1.125-.504 1.125-1.125V11.25a9 9 0 0 0-9-9Z" /></svg><span data-i18n="new-file">New File</span></a></li>
                                    <li><a onclick="createFolder()" class="text-xs font-bold py-2.5 flex items-center gap-2"><svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="2" stroke="currentColor" class="w-4 h-4 text-primary"><path stroke-linecap="round" stroke-linejoin="round" d="M2.25 12.75V12A2.25 2.25 0 0 1 4.5 9.75h15A2.25 2.25 0 0 1 21.75 12v.75m-19.5 0A2.25 2.25 0 0 0 4.5 15h15a2.25 2.25 0 0 0 2.25-2.25m-19.5 0v.243a2.25 2.25 0 0 1 1.5 2.121v.001a2.25 2.25 0 0 0 2.25 2.25h15a2.25 2.25 0 0 0 2.25-2.25v-.001a2.25 2.25 0 0 1 1.5-2.121V12.75" /></svg><span data-i18n="new-folder">New Folder</span></a></li>
                                </ul>
                            </div>
                        </div>
                    </div>
                    <!-- 路径栏与实时搜索 -->
                    <div class="flex items-center gap-2">
                        <div id="path-container" class="flex-1 flex items-center justify-between bg-base-300/30 rounded-xl px-3 py-2 border border-base-content/5 min-w-0" onclick="if(event.target === this || event.target.id === 'breadcrumbs-wrapper') enablePathEdit();">
                            <div id="breadcrumbs-wrapper" class="flex items-center gap-1 text-[11px] font-mono overflow-x-auto no-scrollbar py-0.5 flex-1 select-none">
                                <button onclick="browsePath('')" class="whitespace-nowrap hover:text-primary transition-colors flex items-center gap-1.5 px-1">
                                    <svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="2" stroke="currentColor" class="w-3 h-3 opacity-40"><path stroke-linecap="round" stroke-linejoin="round" d="m2.25 12 8.954-8.955c.44-.439 1.152-.439 1.591 0L21.75 12M4.5 9.75v10.125c0 .621.504 1.125 1.125 1.125H9.75v-4.875c0-.621.504-1.125 1.125-1.125h2.25c.621 0 1.125.504 1.125 1.125V21h4.125c.621 0 1.125-.504 1.125-1.125V9.75M8.25 21h8.25" /></svg>
                                    <span data-i18n="root">root</span>
                                </button>
            """);

            var parts = relPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var accumulated = "";
            foreach (var part in parts)
            {
                accumulated += (accumulated.Length > 0 ? "/" : "") + part;
                var p = accumulated;
                sb.Append($"""<span class="opacity-20 text-xs">/</span><button onclick="browsePath('{p.Replace("'", "\\'")}')" class="whitespace-nowrap hover:text-primary transition-colors px-1">{part}</button>""");
            }

            var escapedRelPath = relPath.Replace("'", "\\'");
            var escapedAbsPath = currentPath.Replace('\\', '/').Replace("'", "\\'");
            sb.Append($"""
                            </div>
                            <input id="path-input" type="text" class="hidden flex-1 bg-transparent text-[11px] font-mono border-none focus:outline-none focus:ring-0 p-0.5 w-full" value="{escapedRelPath}" onkeydown="if(event.key === 'Enter') browsePath(this.value); else if(event.key === 'Escape') disablePathEdit();" onblur="setTimeout(disablePathEdit, 200)" />
                            
                            <div class="flex items-center gap-1.5 pl-2 border-l border-base-content/5">
                                <button onclick="enablePathEdit(); event.stopPropagation();" class="btn btn-ghost btn-xs btn-circle opacity-45 hover:opacity-100" title="Edit Path">
                                    <svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="2" stroke="currentColor" class="w-3.5 h-3.5"><path stroke-linecap="round" stroke-linejoin="round" d="m16.862 4.487 1.687-1.688a1.875 1.875 0 1 1 2.652 2.652L6.832 19.82a4.5 4.5 0 0 1-1.897 1.13l-2.685.8.8-2.685a4.5 4.5 0 0 1 1.13-1.897L16.863 4.487Zm0 0L19.5 7.125" /></svg>
                                </button>
                                <div class="dropdown dropdown-end">
                                    <div tabindex="0" role="button" class="btn btn-ghost btn-xs btn-circle opacity-45 hover:opacity-100" title="Copy Current Path" onclick="event.stopPropagation();">
                                        <svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="2" stroke="currentColor" class="w-3.5 h-3.5"><path stroke-linecap="round" stroke-linejoin="round" d="M15.75 17.25v3.375c0 .621-.504 1.125-1.125 1.125h-9.75a1.125 1.125 0 0 1-1.125-1.125V7.875c0-.621.504-1.125 1.125-1.125H6.75a9.06 9.06 0 0 1 1.5.124m7.5 10.376h3.375c.621 0 1.125-.504 1.125-1.125V11.25c0-4.46-3.243-8.161-7.5-8.876a9.06 9.06 0 0 0-1.5-.124H9.375c-.621 0-1.125.504-1.125 1.125v3.5m7.5 10.375H9.375a1.125 1.125 0 0 1-1.125-1.125v-9.25m12 6.625v-1.875a3.375 3.375 0 0 0-3.375-3.375h-1.5a1.125 1.125 0 0 1-1.125-1.125v-1.5a3.375 3.375 0 0 0-3.375-3.375H9.75" /></svg>
                                    </div>
                                    <ul tabindex="0" class="dropdown-content z-[120] menu p-2 shadow-xl bg-base-300 rounded-xl w-36 border border-base-content/5 mt-1 font-sans" onclick="event.stopPropagation();">
                                        <li><a onclick="navigator.clipboard.writeText('{escapedRelPath}'); alert('Current relative path copied!'); event.stopPropagation();" class="text-xs font-bold py-2"><span data-i18n="copy-relative">Copy Rel Path</span></a></li>
                                        <li><a onclick="navigator.clipboard.writeText('{escapedAbsPath}'); alert('Current absolute path copied!'); event.stopPropagation();" class="text-xs font-bold py-2"><span data-i18n="copy-absolute">Copy Abs Path</span></a></li>
                                    </ul>
                                </div>
                            </div>
                        </div>

                        <!-- 搜索过滤输入框 -->
                        <div class="relative shrink-0">
                            <input type="text" id="file-quick-filter" placeholder="Filter..." oninput="filterCurrentFileList(this.value)" class="input input-xs bg-base-300/40 rounded-xl px-2.5 py-2 text-[11px] font-mono border border-base-content/5 focus:outline-none focus:border-primary w-24 sm:w-36 transition-all" />
                        </div>
                    </div>

                    <!-- 常用目录快捷键导航 -->
                    <div class="flex flex-wrap items-center gap-1.5 text-[10px] opacity-60">
                        <span class="font-bold mr-1" data-i18n="quick-access">Quick Access:</span>
                        <button onclick="browsePath('')" class="px-2 py-0.5 rounded bg-base-300 hover:bg-primary hover:text-primary-content transition-colors font-mono">root</button>
                    </div>
                </div>
                <div id="file-list-scroll-area" class="flex-1 overflow-y-auto p-3 pb-24 custom-scrollbar">
                    <div id="file-items-container" class="max-w-4xl mx-auto space-y-1">
            """);

            // Parent directory link
            if (!string.IsNullOrEmpty(relPath))
            {
                sb.Append($"""
                        <button onclick="browsePath('{parentRel.Replace("'", "\\'")}')" class="w-full flex items-center gap-3 p-3.5 rounded-2xl hover:bg-base-100 transition-all text-left group border border-transparent hover:border-base-content/5">
                            <div class="w-9 h-9 rounded-xl bg-base-300/50 flex items-center justify-center group-hover:bg-base-300 transition-colors">
                                <svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="2.5" stroke="currentColor" class="w-4 h-4 opacity-40 group-hover:opacity-70"><path stroke-linecap="round" stroke-linejoin="round" d="M6.75 15.75 3 12m0 0 3.75-3.75M3 12h12" /></svg>
                            </div>
                            <span class="text-[11px] font-black uppercase tracking-widest opacity-30 group-hover:opacity-60">.. / (Parent Directory)</span>
                        </button>
                """);
            }
        }

        foreach (var entry in entries)
        {
            var relEntryPath = Path.GetRelativePath(baseDir, entry.FullPath).Replace('\\', '/');
            var icon = entry.IsDirectory 
                ? """<svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="2" stroke="currentColor" class="w-5 h-5 text-primary"><path stroke-linecap="round" stroke-linejoin="round" d="M2.25 12.75V12A2.25 2.25 0 0 1 4.5 9.75h15A2.25 2.25 0 0 1 21.75 12v.75m-19.5 0A2.25 2.25 0 0 0 4.5 15h15a2.25 2.25 0 0 0 2.25-2.25m-19.5 0v.243a2.25 2.25 0 0 1 1.5 2.121v.001a2.25 2.25 0 0 0 2.25 2.25h15a2.25 2.25 0 0 0 2.25-2.25v-.001a2.25 2.25 0 0 1 1.5-2.121V12.75" /></svg>"""
                : """<svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="2" stroke="currentColor" class="w-5 h-5 text-secondary"><path stroke-linecap="round" stroke-linejoin="round" d="M19.5 14.25v-2.625a3.375 3.375 0 0 0-3.375-3.375h-1.5A1.125 1.125 0 0 1 13.5 7.875v-1.5a3.375 3.375 0 0 0-3.375-3.375H8.25m2.25 0H5.625c-.621 0-1.125.504-1.125 1.125v17.25c0 .621.504 1.125 1.125 1.125h12.75c.621 0 1.125-.504 1.125-1.125V11.25a9 9 0 0 0-9-9Z" /></svg>""";
            
            var bgClass = entry.IsDirectory ? "bg-primary/5 group-hover:bg-primary/10" : "bg-secondary/5 group-hover:bg-secondary/10";
            var clickFn = entry.IsDirectory ? $"browsePath('{relEntryPath.Replace("'", "\\'")}')" : $"viewFile('{relEntryPath.Replace("'", "\\'")}')";
            var infoText = entry.IsDirectory ? $"{entry.ModifiedAt:yyyy-MM-dd HH:mm}" : $"{(entry.Size < 1024 ? $"{entry.Size} B" : entry.Size < 1024 * 1024 ? $"{entry.Size / 1024:F1} KB" : $"{entry.Size / (1024 * 1024):F1} MB")} · {entry.ModifiedAt:yyyy-MM-dd HH:mm}";

            string downloadItem;
            string downloadBtn;
            if (entry.IsDirectory)
            {
                downloadItem = $"""<li><a href="/api/files/download-zip?path={Uri.EscapeDataString(relEntryPath)}&root={Uri.EscapeDataString(baseDir)}" download class="text-xs font-bold py-2"><svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="2" stroke="currentColor" class="w-3.5 h-3.5 text-primary"><path stroke-linecap="round" stroke-linejoin="round" d="M20.25 7.5l-.625 10.632a2.25 2.25 0 0 1-2.247 2.118H6.622a2.25 2.25 0 0 1-2.247-2.118L3.75 7.5m8.25 3v6.75m0 0l-3-3m3 3l3-3M3.375 7.5h17.25c.621 0 1.125-.504 1.125-1.125v-1.5c0-.621-.504-1.125-1.125-1.125H3.375c-.621 0-1.125.504-1.125 1.125v1.5c0 .621.504 1.125 1.125 1.125Z" /></svg><span data-i18n="download-zip">Download ZIP</span></a></li>""";
                downloadBtn = $"""
                    <a href="/api/files/download-zip?path={Uri.EscapeDataString(relEntryPath)}&root={Uri.EscapeDataString(baseDir)}" download class="btn btn-ghost btn-xs btn-circle opacity-40 hover:opacity-100 transition-opacity" title="Download Folder as ZIP">
                        <svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="2" stroke="currentColor" class="w-4 h-4 text-primary"><path stroke-linecap="round" stroke-linejoin="round" d="M20.25 7.5l-.625 10.632a2.25 2.25 0 0 1-2.247 2.118H6.622a2.25 2.25 0 0 1-2.247-2.118L3.75 7.5m8.25 3v6.75m0 0l-3-3m3 3l3-3M3.375 7.5h17.25c.621 0 1.125-.504 1.125-1.125v-1.5c0-.621-.504-1.125-1.125-1.125H3.375c-.621 0-1.125.504-1.125 1.125v1.5c0 .621.504 1.125 1.125 1.125Z" /></svg>
                    </a>
                """;
            }
            else
            {
                downloadItem = $"""<li><a href="/api/files/download?path={Uri.EscapeDataString(relEntryPath)}&root={Uri.EscapeDataString(baseDir)}" download class="text-xs font-bold py-2"><svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="2" stroke="currentColor" class="w-3.5 h-3.5"><path stroke-linecap="round" stroke-linejoin="round" d="M3 16.5v2.25A2.25 2.25 0 0 0 5.25 21h13.5A2.25 2.25 0 0 0 21 18.75V16.5M16.5 12 12 16.5m0 0L7.5 12m4.5 4.5V3" /></svg><span data-i18n="download">Download</span></a></li>""";
                downloadBtn = $"""
                    <a href="/api/files/download?path={Uri.EscapeDataString(relEntryPath)}&root={Uri.EscapeDataString(baseDir)}" download class="btn btn-ghost btn-xs btn-circle opacity-40 hover:opacity-100 transition-opacity" title="Download File">
                        <svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="2" stroke="currentColor" class="w-4 h-4"><path stroke-linecap="round" stroke-linejoin="round" d="M3 16.5v2.25A2.25 2.25 0 0 0 5.25 21h13.5A2.25 2.25 0 0 0 21 18.75V16.5M16.5 12 12 16.5m0 0L7.5 12m4.5 4.5V3" /></svg>
                    </a>
                """;
            }

            var safeNameAttr = entry.Name.ToLowerInvariant().Replace("\"", "&quot;");

            sb.Append($"""
                <div class="file-item-row group relative flex items-center gap-3 p-3 rounded-2xl hover:bg-base-100 transition-all border border-transparent hover:border-base-content/5" data-filename="{safeNameAttr}">
                    <button onclick="{clickFn}" class="flex-1 flex items-center gap-3 text-left min-w-0">
                        <div class="w-10 h-10 rounded-xl {bgClass} flex items-center justify-center transition-colors">
                            {icon}
                        </div>
                        <div class="flex-1 min-w-0">
                            <div class="text-[13px] font-bold truncate group-hover:text-primary transition-colors">{entry.Name}</div>
                            <div class="text-[10px] opacity-30 font-mono tracking-tight">{infoText}</div>
                        </div>
                    </button>
                    
                    {downloadBtn}
                    
                    <div class="dropdown dropdown-left dropdown-end opacity-0 group-hover:opacity-100 transition-opacity">
                        <div tabindex="0" role="button" class="btn btn-ghost btn-xs btn-circle">
                            <svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="2" stroke="currentColor" class="w-4 h-4 opacity-40"><path stroke-linecap="round" stroke-linejoin="round" d="M12 6.75a.75.75 0 1 1 0-1.5.75.75 0 0 1 0 1.5ZM12 12.75a.75.75 0 1 1 0-1.5.75.75 0 0 1 0 1.5ZM12 18.75a.75.75 0 1 1 0-1.5.75.75 0 0 1 0 1.5Z" /></svg>
                        </div>
                        <ul tabindex="0" class="dropdown-content z-[110] menu p-2 shadow-xl bg-base-300 rounded-xl w-40 border border-base-content/5 mt-1 font-sans">
                            <li><a onclick="navigator.clipboard.writeText('{relEntryPath.Replace("'", "\\'")}'); alert('Relative path copied!');" class="text-xs font-bold py-2"><svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="2" stroke="currentColor" class="w-3.5 h-3.5"><path stroke-linecap="round" stroke-linejoin="round" d="M15.75 17.25v3.375c0 .621-.504 1.125-1.125 1.125h-9.75a1.125 1.125 0 0 1-1.125-1.125V7.875c0-.621.504-1.125 1.125-1.125H6.75a9.06 9.06 0 0 1 1.5.124m7.5 10.376h3.375c.621 0 1.125-.504 1.125-1.125V11.25c0-4.46-3.243-8.161-7.5-8.876a9.06 9.06 0 0 0-1.5-.124H9.375c-.621 0-1.125.504-1.125 1.125v3.5m7.5 10.375H9.375a1.125 1.125 0 0 1-1.125-1.125v-9.25m12 6.625v-1.875a3.375 3.375 0 0 0-3.375-3.375h-1.5a1.125 1.125 0 0 1-1.125-1.125v-1.5a3.375 3.375 0 0 0-3.375-3.375H9.75" /></svg><span data-i18n="copy-relative">Copy Rel Path</span></a></li>
                            <li><a onclick="navigator.clipboard.writeText('{entry.FullPath.Replace('\\', '/').Replace("'", "\\'")}'); alert('Absolute path copied!');" class="text-xs font-bold py-2"><svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="2" stroke="currentColor" class="w-3.5 h-3.5"><path stroke-linecap="round" stroke-linejoin="round" d="M13.19 8.688a4.5 4.5 0 0 1 1.242 7.244l-4.5 4.5a4.5 4.5 0 0 1-6.364-6.364l1.757-1.757m13.35-.622 1.757-1.757a4.5 4.5 0 0 0-6.364-6.364l-4.5 4.5a4.5 4.5 0 0 0 1.242 7.244" /></svg><span data-i18n="copy-absolute">Copy Abs Path</span></a></li>
                            {downloadItem}
                            <hr class="border-base-content/10 my-1" />
                            <li><a onclick="deleteEntry('{relEntryPath.Replace("'", "\\'")}', {entry.IsDirectory.ToString().ToLower()})" class="text-error text-xs font-bold py-2"><svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="2" stroke="currentColor" class="w-3.5 h-3.5"><path stroke-linecap="round" stroke-linejoin="round" d="m14.74 9-.34 12m-4.72 0-.34-12M4.5 18.75A2.25 2.25 0 0 0 6.75 21h10.5a2.25 2.25 0 0 0 2.25-2.25V6.75m19.5 0A2.25 2.25 0 0 0 19.5 4.5h-15a2.25 2.25 0 0 0-2.25 2.25V6.75m19.5 0v.243a2.25 2.25 0 0 1-1.5 2.121v.001a2.25 2.25 0 0 0 2.25 2.25h15a2.25 2.25 0 0 0 2.25-2.25v-.001a2.25 2.25 0 0 1 1.5-2.121V6.75" /></svg><span data-i18n="delete">Delete</span></a></li>
                        </ul>
                    </div>
                </div>
            """);
        }

        if (totalCount == 0 && page == 1)
        {
            sb.Append("""<div class="flex flex-col items-center justify-center py-20 opacity-20"><div class="w-16 h-16 border-2 border-dashed border-current rounded-full mb-4 animate-pulse"></div><p class="text-xs font-black uppercase tracking-widest">Empty directory</p></div>""");
        }

        // Render load more sentinel / completion indicator
        if (hasMore)
        {
            var remaining = Math.Max(0, totalCount - (page * pageSize));
            sb.Append($"""
                <div id="file-load-more-sentinel" class="py-4 text-center">
                    <button class="btn btn-sm btn-ghost gap-2 opacity-70 hover:opacity-100"
                            hx-get="/api/files?path={Uri.EscapeDataString(relPath)}&root={Uri.EscapeDataString(baseDir)}&page={page + 1}&pageSize={pageSize}"
                            hx-trigger="intersect once, click"
                            hx-target="#file-load-more-sentinel"
                            hx-swap="outerHTML">
                        <span class="loading loading-spinner loading-xs"></span>
                        <span class="text-xs font-mono" data-i18n="load-more">Load more ({remaining} remaining)...</span>
                    </button>
                </div>
            """);
        }
        else if (totalCount > 0)
        {
            sb.Append($"""
                <div id="file-load-more-sentinel" class="py-4 text-center text-[10px] font-mono opacity-30">
                    — All {totalCount} items loaded —
                </div>
            """);
        }

        if (page == 1)
        {
            sb.Append("""
                    </div>
                </div>
            """);
        }

        return sb.ToString();
    }

    private static string BuildFileContentHtml(string fullPath, string content, string language, string baseDir, bool isBinary = false)
    {
        var fileName = Path.GetFileName(fullPath);
        var relPath = Path.GetRelativePath(baseDir, fullPath).Replace('\\', '/');
        var parentDir = Path.GetRelativePath(baseDir, Path.GetDirectoryName(fullPath)!).Replace('\\', '/');
        if (parentDir == ".") parentDir = "";

        // Escape paths for safe JS use
        var safeRelPath = relPath.Replace("'", "\\'");
        var safeParentDir = parentDir.Replace("'", "\\'");

        var parts = parentDir.Split('/', System.StringSplitOptions.RemoveEmptyEntries);
        var accumulated = "";
        var breadcrumbsSb = new System.Text.StringBuilder();
        breadcrumbsSb.Append($"""
            <button onclick="browsePath('')" class="whitespace-nowrap hover:text-primary transition-colors flex items-center gap-1 px-0.5">
                <span data-i18n="root">root</span>
            </button>
        """);

        foreach (var part in parts)
        {
            accumulated += (accumulated.Length > 0 ? "/" : "") + part;
            var p = accumulated;
            breadcrumbsSb.Append($"""<span class="opacity-20 text-xs">/</span><button onclick="browsePath('{p.Replace("'", "\\'")}')" class="whitespace-nowrap hover:text-primary transition-colors px-0.5">{part}</button>""");
        }
        if (!string.IsNullOrEmpty(parentDir))
        {
            breadcrumbsSb.Append($"""<span class="opacity-20 text-xs">/</span>""");
        }
        breadcrumbsSb.Append($"""<span class="opacity-40">{fileName}</span>""");

        var isMarkdown = !isBinary && language == "markdown";

        var mdToggleBtnHtml = isMarkdown ? """
            <button onclick="toggleFileMarkdownPreview()" class="btn btn-ghost btn-xs opacity-60 hover:opacity-100 flex items-center gap-1" id="file-md-toggle-btn" title="Toggle Markdown Preview / Source">
                <svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="2" stroke="currentColor" class="w-3.5 h-3.5"><path stroke-linecap="round" stroke-linejoin="round" d="M17.25 6.75 22.5 12l-5.25 5.25m-10.5 0L1.5 12l5.25-5.25m7.5-3-4.5 16.5" /></svg>
                <span class="text-xs font-bold" id="file-md-toggle-label">Source</span>
            </button>
        """ : "";

        var editBtnHtml = isBinary ? "" : $"""
            <button onclick="enterEditMode('{safeRelPath}', '{safeParentDir}')" class="btn btn-ghost btn-xs opacity-50 hover:opacity-100 flex items-center gap-1" id="file-edit-btn">
                <svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="2" stroke="currentColor" class="w-3.5 h-3.5"><path stroke-linecap="round" stroke-linejoin="round" d="m16.862 4.487 1.687-1.688a1.875 1.875 0 1 1 2.652 2.652L6.832 19.82a4.5 4.5 0 0 1-1.897 1.13l-2.685.8.8-2.685a4.5 4.5 0 0 1 1.13-1.897L16.863 4.487Zm0 0L19.5 7.125" /></svg>
                <span class="text-xs font-bold">Edit</span>
            </button>
        """;

        var preHiddenClass = isMarkdown ? " hidden" : "";
        var mdPreviewHtml = isMarkdown
            ? """<div id="file-md-preview" class="markdown prose prose-sm max-w-none bg-base-300/30 p-6 rounded-2xl border border-base-content/5 shadow-inner leading-relaxed flex-1"></div>"""
            : "";

        var contentAreaHtml = isBinary 
            ? $"""
                <div class="max-w-xl mx-auto py-16 flex flex-col items-center justify-center text-center bg-base-300/10 p-8 rounded-2xl border border-base-content/5 shadow-inner">
                    <div class="w-16 h-16 rounded-2xl bg-secondary/10 text-secondary flex items-center justify-center mb-4">
                        <svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="1.5" stroke="currentColor" class="w-8 h-8"><path stroke-linecap="round" stroke-linejoin="round" d="M19.5 14.25v-2.625a3.375 3.375 0 00-3.375-3.375h-1.5A1.125 1.125 0 0113.5 7.875v-1.5a3.375 3.375 0 00-3.375-3.375H8.25m.75 12h10.5m-11.25 3h11.25M9 8.25h9m-9 3h9m-9 3h9M5.625 21h12.75c.621 0 1.125-.504 1.125-1.125V11.25a9 9 0 00-9-9H5.625a1.125 1.125 0 00-1.125 1.125v17.25c0 .621.504 1.125 1.125 1.125z" /></svg>
                    </div>
                    <h3 class="text-sm font-bold opacity-80 mb-2">Binary File</h3>
                    <p class="text-xs opacity-50 mb-6 max-w-xs">This file contains binary data and cannot be displayed as text. You can download the file to view it on your device.</p>
                    <a href="/api/files/download?path={Uri.EscapeDataString(relPath)}&root={Uri.EscapeDataString(baseDir)}" download class="btn btn-primary rounded-xl px-6 shadow-lg shadow-primary/20 border-none flex items-center gap-2">
                        <svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="2" stroke="currentColor" class="w-4 h-4"><path stroke-linecap="round" stroke-linejoin="round" d="M3 16.5v2.25A2.25 2.25 0 0 0 5.25 21h13.5A2.25 2.25 0 0 0 21 18.75V16.5M16.5 12 12 16.5m0 0L7.5 12m4.5 4.5V3" /></svg>
                        <span class="text-xs font-bold">Download File</span>
                    </a>
                </div>
            """
            : $"""
                <div class="max-w-5xl mx-auto h-full flex flex-col">
                    {mdPreviewHtml}
                    <pre id="file-pre-element" class="text-[11px] font-mono whitespace-pre-wrap overflow-x-auto bg-base-300/30 p-5 rounded-2xl border border-base-content/5 shadow-inner leading-relaxed flex-1{preHiddenClass}"><code id="file-code-element" class="language-{language}">{System.Net.WebUtility.HtmlEncode(content)}</code></pre>
                </div>
            """;

        return $"""
            <div class="flex flex-col h-full bg-base-200/50" id="file-viewer-container">
                <div class="p-4 border-b border-base-content/5 space-y-4 bg-base-100/50 backdrop-blur">
                    <div class="flex items-center justify-between">
                        <div class="flex items-center gap-2" id="file-viewer-actions-left">
                            <button onclick="browsePath('{safeParentDir}')" class="btn btn-ghost btn-sm gap-2 rounded-xl px-3" id="file-back-btn">
                                <svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="2.5" stroke="currentColor" class="w-4 h-4"><path stroke-linecap="round" stroke-linejoin="round" d="M6.75 15.75 3 12m0 0 3.75-3.75M3 12h12" /></svg>
                                <span class="text-xs font-bold" data-i18n="back">Back</span>
                            </button>
                        </div>
                        <div class="flex items-center gap-3" id="file-viewer-actions-right">
                            <div class="badge badge-outline opacity-40 font-mono text-[10px] py-3 tracking-widest uppercase">{language}</div>
                            <a href="/api/files/download?path={Uri.EscapeDataString(safeRelPath)}&root={Uri.EscapeDataString(baseDir)}" download class="btn btn-ghost btn-xs opacity-50 hover:opacity-100 flex items-center gap-1" id="file-download-btn">
                                <svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="2" stroke="currentColor" class="w-3.5 h-3.5"><path stroke-linecap="round" stroke-linejoin="round" d="M3 16.5v2.25A2.25 2.25 0 0 0 5.25 21h13.5A2.25 2.25 0 0 0 21 18.75V16.5M16.5 12 12 16.5m0 0L7.5 12m4.5 4.5V3" /></svg>
                                <span class="text-xs font-bold" data-i18n="download">Download</span>
                            </a>
                            {mdToggleBtnHtml}
                            {editBtnHtml}
                            <div class="dropdown dropdown-end">
                                <div tabindex="0" role="button" class="btn btn-ghost btn-xs btn-circle opacity-40 hover:opacity-100" title="Copy Path Options">
                                    <svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="2" stroke="currentColor" class="w-3.5 h-3.5"><path stroke-linecap="round" stroke-linejoin="round" d="M15.75 17.25v3.375c0 .621-.504 1.125-1.125 1.125h-9.75a1.125 1.125 0 0 1-1.125-1.125V7.875c0-.621.504-1.125 1.125-1.125H6.75a9.06 9.06 0 0 1 1.5.124m7.5 10.376h3.375c.621 0 1.125-.504 1.125-1.125V11.25c0-4.46-3.243-8.161-7.5-8.876a9.06 9.06 0 0 0-1.5-.124H9.375c-.621 0-1.125.504-1.125 1.125v3.5m7.5 10.375H9.375a1.125 1.125 0 0 1-1.125-1.125v-9.25m12 6.625v-1.875a3.375 3.375 0 0 0-3.375-3.375h-1.5a1.125 1.125 0 0 1-1.125-1.125v-1.5a3.375 3.375 0 0 0-3.375-3.375H9.75" /></svg>
                                </div>
                                <ul tabindex="0" class="dropdown-content z-[110] menu p-2 shadow-xl bg-base-300 rounded-xl w-36 border border-base-content/5 mt-1 font-sans">
                                    <li><a onclick="navigator.clipboard.writeText('{safeRelPath}'); alert('Relative path copied!');" class="text-xs font-bold py-2"><span data-i18n="copy-relative">Copy Rel Path</span></a></li>
                                    <li><a onclick="navigator.clipboard.writeText('{fullPath.Replace('\\', '/').Replace("'", "\\'")}'); alert('Absolute path copied!');" class="text-xs font-bold py-2"><span data-i18n="copy-absolute">Copy Abs Path</span></a></li>
                                </ul>
                            </div>
                        </div>
                    </div>
                    <div class="flex items-center gap-3">
                        <div class="w-10 h-10 rounded-xl bg-secondary/10 text-secondary flex items-center justify-center">
                            <svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="2" stroke="currentColor" class="w-5 h-5"><path stroke-linecap="round" stroke-linejoin="round" d="M19.5 14.25v-2.625a3.375 3.375 0 0 0-3.375-3.375h-1.5A1.125 1.125 0 0 1 13.5 7.875v-1.5a3.375 3.375 0 0 0-3.375-3.375H8.25m2.25 0H5.625c-.621 0-1.125.504-1.125 1.125v17.25c0 .621.504 1.125 1.125 1.125h12.75c.621 0 1.125-.504 1.125-1.125V11.25a9 9 0 0 0-9-9Z" /></svg>
                        </div>
                        <div class="min-w-0 flex-1">
                            <h3 class="text-sm font-black truncate">{fileName}</h3>
                            <div class="flex items-center gap-1 text-[11px] font-mono opacity-60 mt-1 overflow-x-auto no-scrollbar select-none">
                                {breadcrumbsSb}
                            </div>
                        </div>
                    </div>
                </div>
                <div class="flex-1 overflow-y-auto p-4 md:p-6 custom-scrollbar" id="file-content-area">
                    {contentAreaHtml}
                </div>
            </div>
        """;
    }

    private static string BuildErrorHtml(string message)
    {
        return $"""
            <div class="flex flex-col items-center justify-center h-full opacity-40 space-y-4">
                <div class="w-16 h-16 border-4 border-dashed border-current rounded-full opacity-20"></div>
                <p class="text-sm font-medium">{message}</p>
            </div>
        """;
    }

    private static bool IsBinaryFile(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var buffer = new byte[1024];
            var read = fs.Read(buffer, 0, buffer.Length);
            for (var i = 0; i < read; i++)
            {
                if (buffer[i] == 0)
                {
                    return true;
                }
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private class FileEntry
    {
        public string Name { get; set; } = "";
        public string FullPath { get; set; } = "";
        public bool IsDirectory { get; set; }
        public long Size { get; set; }
        public DateTime ModifiedAt { get; set; }
    }
}
