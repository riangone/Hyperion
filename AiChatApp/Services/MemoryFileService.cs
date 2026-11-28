using AiChatApp.Models;
using System.Text.RegularExpressions;
using System.Collections.Concurrent;
using AiChatApp.Data;
using Microsoft.EntityFrameworkCore;

namespace AiChatApp.Services;

/// <summary>
/// 各ユーザーごとのサブディレクトリを用いて、mdファイルを物理的・論理的に隔離して管理する記憶ストア。
/// </summary>
public class MemoryFileService : IDisposable
{
    private readonly string _memoryDir;
    private readonly ConcurrentDictionary<int, List<LongTermMemory>> _userCaches = new();
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _userLocks = new();
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<MemoryFileService>? _logger;

    public MemoryFileService(IConfiguration config, IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
        _logger = serviceProvider.GetService(typeof(ILogger<MemoryFileService>)) as ILogger<MemoryFileService>;
        var dir = config["MemoryDir"];
        if (string.IsNullOrEmpty(dir))
        {
            dir = Path.Combine(AppContext.BaseDirectory, "memory");
        }

        if (!Path.IsPathRooted(dir))
        {
            dir = Path.GetFullPath(dir, Directory.GetCurrentDirectory());
        }

        _memoryDir = dir.Replace("~/", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + "/");
        Directory.CreateDirectory(_memoryDir);

        // 旧バージョンのフラットな記憶ファイルを、ユーザー別の物理サブディレクトリへ移行
        MigrateOldMemories();
    }

    private SemaphoreSlim GetUserLock(int userId)
    {
        return _userLocks.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
    }

    private void MigrateOldMemories()
    {
        try
        {
            if (!Directory.Exists(_memoryDir)) return;

            foreach (var filePath in Directory.GetFiles(_memoryDir, "*.md"))
            {
                var fileName = Path.GetFileName(filePath);
                if (fileName.Equals("MEMORY.md", StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(filePath);
                    continue;
                }

                var text = File.ReadAllText(filePath);
                var match = Regex.Match(text, @"^---\s*\n(.*?)\n---\s*\n?(.*)", RegexOptions.Singleline);
                if (!match.Success) continue;

                var fm = match.Groups[1].Value;
                string Get(string key) =>
                    Regex.Match(fm, $@"^{key}:[ \t]*(.+?)[ \t]*\r?$", RegexOptions.Multiline).Groups[1].Value.Trim() is { Length: > 0 } v ? v : "";

                int.TryParse(Get("userId"), out var userId);

                var targetDir = userId == 0 
                    ? Path.Combine(_memoryDir, "shared") 
                    : Path.Combine(_memoryDir, $"user_{userId}");

                Directory.CreateDirectory(targetDir);
                var targetPath = Path.Combine(targetDir, fileName);

                if (!File.Exists(targetPath))
                {
                    File.Move(filePath, targetPath);
                }
                else
                {
                    File.Delete(filePath);
                }
            }
        }
        catch { /* 静かに無視 */ }
    }

    private async Task EnsureUserCacheLoadedAsync(int userId)
    {
        if (_userCaches.ContainsKey(userId)) return;

        var userLock = GetUserLock(userId);
        await userLock.WaitAsync();
        try
        {
            if (_userCaches.ContainsKey(userId)) return;

            var result = new List<LongTermMemory>();

            // 1. 共有メモリのロード (shared/)
            var sharedDir = Path.Combine(_memoryDir, "shared");
            if (Directory.Exists(sharedDir))
            {
                foreach (var filePath in Directory.GetFiles(sharedDir, "*.md"))
                {
                    var fileName = Path.GetFileName(filePath);
                    if (fileName.Equals("MEMORY.md", StringComparison.OrdinalIgnoreCase)) continue;

                    var mem = await ParseFileAsync(filePath);
                    if (mem != null)
                    {
                        mem.UserId = 0;
                        result.Add(mem);
                    }
                }
            }

            // 2. ユーザー個別メモリのロード (user_{userId}/)
            var userDir = Path.Combine(_memoryDir, $"user_{userId}");
            if (Directory.Exists(userDir))
            {
                foreach (var filePath in Directory.GetFiles(userDir, "*.md"))
                {
                    var fileName = Path.GetFileName(filePath);
                    if (fileName.Equals("MEMORY.md", StringComparison.OrdinalIgnoreCase)) continue;

                    var mem = await ParseFileAsync(filePath);
                    if (mem != null)
                    {
                        mem.UserId = userId;
                        result.Add(mem);
                    }
                }
            }

            _userCaches[userId] = result;

            // 双源同步：files are the source of truth; bring the DB rows (used by FTS/vector recall) in line.
            var snapshot = result.Where(r => r.UserId > 0).ToList();
            if (userId > 0)
            {
                _ = Task.Run(async () =>
                {
                    try { await ReconcileDbAsync(userId, snapshot); }
                    catch (Exception ex) { _logger?.LogWarning(ex, "[Memory] DB reconcile failed for userId={UserId}", userId); }
                });
            }
        }
        finally
        {
            userLock.Release();
        }
    }

    public string MemoryDir => _memoryDir;

    // ─── 読み込み ───────────────────────────────────────────────────────────

    /// <summary>指定ユーザーの記憶を全件返す。userId=0のファイルは全ユーザーに共有。</summary>
    public async Task<List<LongTermMemory>> GetMemoriesForUserAsync(int userId, string? agentRole = null)
    {
        await EnsureUserCacheLoadedAsync(userId);

        if (_userCaches.TryGetValue(userId, out var list))
        {
            return list
                .Where(m => agentRole == null || m.BoundAgentRole == null || m.BoundAgentRole == agentRole)
                .OrderByDescending(m => m.CreatedAt)
                .ToList();
        }
        return new List<LongTermMemory>();
    }

    private const int MaxScoringCandidates = 150;

    /// <summary>プロンプトに関連する記憶を多段スコアリングで検索する。</summary>
    public async Task<List<LongTermMemory>> SearchAsync(string prompt, int userId, int maxResults = 5, string? agentRole = null)
    {
        // Cap candidates before the O(n) scoring loop to prevent unbounded CPU growth.
        var all = (await GetMemoriesForUserAsync(userId, agentRole))
            .Where(m => m.RelevanceScore > 20)
            .OrderByDescending(m => m.RelevanceScore)
            .Take(MaxScoringCandidates)
            .ToList();

        // 单词分割（主要针对英文）
        var wordTokens = prompt
            .Split(new[] { ' ', '　', '、', '。', ',', '.', '!', '?', '\n', '\r', '\t' },
                   StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.ToLowerInvariant())
            .Where(w => w.Length >= 2)
            .ToHashSet();

        // 字符级分割（针对中日韩等无空格语言）
        var charTokens = new HashSet<string>();
        if (prompt.Any(c => c > 127)) // 包含非 ASCII 字符
        {
            for (int i = 0; i < prompt.Length - 1; i++)
            {
                if (!char.IsWhiteSpace(prompt[i]))
                    charTokens.Add(prompt.Substring(i, 1));
                
                // 二元语法 (Bigram) 提高精准度
                if (!char.IsWhiteSpace(prompt[i]) && !char.IsWhiteSpace(prompt[i+1]))
                    charTokens.Add(prompt.Substring(i, 2));
            }
        }

        var scored = all.Select(m =>
        {
            var memTags = m.Tags.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(t => t.Trim().ToLowerInvariant()).ToList();
            int score = 0;

            // 标签匹配 (权重最高)
            foreach (var tag in memTags)
            {
                if (wordTokens.Contains(tag)) score += 50;
                if (charTokens.Contains(tag)) score += 40;
                if (prompt.Contains(tag, StringComparison.OrdinalIgnoreCase)) score += 30;
            }

            // 内容匹配
            foreach (var word in wordTokens)
                if (m.Content.Contains(word, StringComparison.OrdinalIgnoreCase)) score += 10;
            
            foreach (var token in charTokens)
                if (token.Length > 1 && m.Content.Contains(token, StringComparison.OrdinalIgnoreCase)) score += 5;

            // 基础相关度加权
            score = (int)(score * (m.RelevanceScore / 100.0));
            
            // 访问次数加成
            score += Math.Min(m.AccessCount, 20);

            return (Memory: m, Score: score);
        })
        .Where(x => x.Score > 0)
        .OrderByDescending(x => x.Score)
        .Take(maxResults)
        .ToList();

        // キーワードマッチが0件の場合、関連度スコード上位のメモリをフォールバックとして使用
        if (scored.Count == 0)
        {
            var fallback = all
                .OrderByDescending(m => m.RelevanceScore)
                .Take(maxResults)
                .Select(m => (Memory: m, Score: 0))
                .ToList();
            scored = fallback;
        }

        // アクセス数をキャッシュのみ更新（ディスクIO削減）
        foreach (var x in scored)
        {
            x.Memory.AccessCount++;
            x.Memory.LastAccessedAt = DateTime.UtcNow;
        }

        return scored.Select(x => x.Memory).ToList();
    }

    // ─── 書き込み ───────────────────────────────────────────────────────────

    /// <summary>記憶をファイルに書き込む。SourceFileが設定されていれば上書き、なければ新規ファイル生成。</summary>
    public async Task WriteAsync(LongTermMemory memory)
    {
        await EnsureUserCacheLoadedAsync(memory.UserId);

        var fileName = memory.SourceFile ?? GenerateFileName(memory.Tags);
        
        var targetDir = memory.UserId == 0 
            ? Path.Combine(_memoryDir, "shared") 
            : Path.Combine(_memoryDir, $"user_{memory.UserId}");

        Directory.CreateDirectory(targetDir);
        var filePath = Path.Combine(targetDir, fileName);

        static string CleanFm(string? s) => string.IsNullOrEmpty(s) ? "" : s.Replace("\r", " ").Replace("\n", " ").Trim();
        var shortDesc = CleanFm(memory.Content.Length > 80 ? memory.Content[..80] + "..." : memory.Content);
        var cleanTags = CleanFm(memory.Tags);
        var cleanRelations = CleanFm(memory.Relations);
        var cleanRole = CleanFm(memory.BoundAgentRole);
        var fm = $"""
            ---
            name: {cleanTags}
            description: {shortDesc}
            type: user
            userId: {memory.UserId}
            tags: {cleanTags}
            relations: {cleanRelations}
            relevanceScore: {memory.RelevanceScore}
            accessCount: {memory.AccessCount}
            createdAt: {memory.CreatedAt:O}
            lastAccessedAt: {memory.LastAccessedAt:O}
            lastDecayedAt: {(memory.LastDecayedAt is { } ld ? ld.ToString("O") : "")}
            boundAgentRole: {cleanRole}
            factType: {CleanFm(memory.FactType)}
            occurredAt: {(memory.OccurredAt is { } oa ? oa.ToString("O") : "")}
            evidenceCount: {memory.EvidenceCount}
            ---

            {memory.Content}
            """;

        await File.WriteAllTextAsync(filePath, fm);
        memory.SourceFile = fileName;

        // キャッシュ更新
        if (memory.UserId == 0)
        {
            _userCaches.Clear();
        }
        else
        {
            var userLock = GetUserLock(memory.UserId);
            await userLock.WaitAsync();
            try
            {
                if (_userCaches.TryGetValue(memory.UserId, out var list))
                {
                    if (!list.Any(m => m.SourceFile == fileName))
                    {
                        list.Add(memory);
                    }
                }
            }
            finally
            {
                userLock.Release();
            }
        }

        await RefreshUserIndexAsync(memory.UserId);

        // 数据库同步（仅同步用户级记忆，共享记忆 UserId=0 不做 DB 同步避免 FK 约束失败）
        if (memory.UserId <= 0) return;
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var existing = await db.LongTermMemories.FirstOrDefaultAsync(m => m.UserId == memory.UserId && m.SourceFile == fileName);
            if (existing != null)
            {
                existing.Content = memory.Content;
                existing.Tags = memory.Tags;
                existing.Relations = memory.Relations;
                existing.RelevanceScore = memory.RelevanceScore;
                // Recall updates access stats in the DB only; never let a stale file copy roll them back.
                existing.AccessCount = Math.Max(existing.AccessCount, memory.AccessCount);
                existing.LastAccessedAt = existing.LastAccessedAt > memory.LastAccessedAt ? existing.LastAccessedAt : memory.LastAccessedAt;
                existing.LastDecayedAt = memory.LastDecayedAt;
                existing.BoundAgentRole = memory.BoundAgentRole;
                existing.FactType = memory.FactType;
                existing.OccurredAt = memory.OccurredAt;
                existing.EvidenceCount = memory.EvidenceCount;
                existing.UpdatedAt = DateTime.UtcNow;
                db.LongTermMemories.Update(existing);
            }
            else
            {
                var dbMem = new LongTermMemory
                {
                    UserId = memory.UserId,
                    Content = memory.Content,
                    Tags = memory.Tags,
                    Relations = memory.Relations,
                    RelevanceScore = memory.RelevanceScore,
                    AccessCount = memory.AccessCount,
                    CreatedAt = memory.CreatedAt,
                    LastAccessedAt = memory.LastAccessedAt,
                    LastDecayedAt = memory.LastDecayedAt,
                    BoundAgentRole = memory.BoundAgentRole,
                    FactType = memory.FactType,
                    OccurredAt = memory.OccurredAt,
                    EvidenceCount = memory.EvidenceCount,
                    SourceFile = fileName,
                    UpdatedAt = DateTime.UtcNow
                };
                db.LongTermMemories.Add(dbMem);
            }
            await db.SaveChangesAsync();
            memory.Id = existing?.Id ?? memory.Id;
        }
        catch (Exception ex) { _logger?.LogWarning(ex, "[Memory] DB write sync failed for {File}", fileName); }
    }

    // ─── 削除 ───────────────────────────────────────────────────────────────

    public async Task DeleteByFileNameAsync(string safeFileName, int userId)
    {
        if (safeFileName.Contains('/') || safeFileName.Contains('\\') || safeFileName.Contains("..")) return;

        var targetDir = userId == 0 
            ? Path.Combine(_memoryDir, "shared") 
            : Path.Combine(_memoryDir, $"user_{userId}");

        var path = Path.Combine(targetDir, safeFileName);
        if (File.Exists(path)) File.Delete(path);

        // キャッシュから削除
        if (userId == 0)
        {
            _userCaches.Clear();
        }
        else
        {
            var userLock = GetUserLock(userId);
            await userLock.WaitAsync();
            try
            {
                if (_userCaches.TryGetValue(userId, out var list))
                {
                    list.RemoveAll(m => m.SourceFile == safeFileName);
                }
            }
            finally
            {
                userLock.Release();
            }
        }

        await RefreshUserIndexAsync(userId);

        // 数据库同步删除（共享记忆不涉及 DB）
        if (userId <= 0) return;
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var rows = await db.LongTermMemories.Where(m => m.UserId == userId && m.SourceFile == safeFileName).ToListAsync();
            if (rows.Count > 0)
            {
                db.LongTermMemories.RemoveRange(rows);
                await db.SaveChangesAsync();
            }
        }
        catch (Exception ex) { _logger?.LogWarning(ex, "[Memory] DB delete sync failed for {File}", safeFileName); }
    }

    /// <summary>Access stats per SourceFile from the DB, which is where recall records them.</summary>
    public async Task<Dictionary<string, (DateTime LastAccessedAt, int AccessCount)>> GetDbAccessStatsAsync(int userId)
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var rows = await db.LongTermMemories.AsNoTracking()
                .Where(m => m.UserId == userId && m.SourceFile != null)
                .Select(m => new { m.SourceFile, m.LastAccessedAt, m.AccessCount })
                .ToListAsync();
            return rows.GroupBy(r => r.SourceFile!)
                .ToDictionary(g => g.Key, g => (g.Max(r => r.LastAccessedAt), g.Max(r => r.AccessCount)));
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[Memory] Failed to read DB access stats for user {UserId}", userId);
            return new();
        }
    }

    // ─── DB 整合 ─────────────────────────────────────────────────────────────

    public sealed record ReconcileResult(int Linked, int Inserted, int Updated, int RemovedExactDuplicates, int RemovedOrphans);

    /// <summary>
    /// Makes LongTermMemories mirror the user's memory files. Until SourceFile was mapped, every cache load re-inserted
    /// all files (the lookup by an unmapped column always missed) and updates/deletes never reached the DB, so the DB
    /// grew ~5 identical rows per fact. Per file: reuse the row linked by SourceFile, else adopt an unlinked row with the
    /// same content, else insert. Then drop (a) unlinked rows whose content is an exact copy of another row — those are
    /// the bug's copies — and (b) linked rows whose file no longer exists. Unlinked rows with unique content are kept:
    /// they are DB-only memories (save_memory tool, session-memory promotion).
    /// </summary>
    public async Task<ReconcileResult> ReconcileDbAsync(int userId, IReadOnlyList<LongTermMemory> files)
    {
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await db.LongTermMemories.Where(m => m.UserId == userId).ToListAsync();
        static string Key(string? c) => (c ?? "").Trim();

        var byFile = rows.Where(r => r.SourceFile != null).GroupBy(r => r.SourceFile!).ToDictionary(g => g.Key, g => g.ToList());
        var unlinkedByContent = rows.Where(r => r.SourceFile == null).GroupBy(r => Key(r.Content))
            .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.AccessCount).ThenBy(r => r.Id).ToList());
        var keep = new HashSet<int>();
        var toRemove = new List<LongTermMemory>();
        int linked = 0, inserted = 0, updated = 0;
        var now = DateTime.UtcNow;

        foreach (var f in files.Where(f => f.SourceFile != null && f.UserId == userId))
        {
            LongTermMemory? row = null;
            if (byFile.TryGetValue(f.SourceFile!, out var linkedRows))
            {
                row = linkedRows[0];
                toRemove.AddRange(linkedRows.Skip(1));
            }
            else if (unlinkedByContent.TryGetValue(Key(f.Content), out var candidates) && candidates.Count > 0)
            {
                row = candidates[0];
                candidates.RemoveAt(0);
                row.SourceFile = f.SourceFile;
                linked++;
            }

            if (row == null)
            {
                row = new LongTermMemory
                {
                    UserId = userId, Content = f.Content, Tags = f.Tags, Relations = f.Relations,
                    RelevanceScore = f.RelevanceScore, AccessCount = f.AccessCount, CreatedAt = f.CreatedAt,
                    LastAccessedAt = f.LastAccessedAt, LastDecayedAt = f.LastDecayedAt, BoundAgentRole = f.BoundAgentRole, SourceFile = f.SourceFile, UpdatedAt = now,
                    FactType = f.FactType, OccurredAt = f.OccurredAt, EvidenceCount = f.EvidenceCount
                };
                db.LongTermMemories.Add(row);
                inserted++;
                continue;
            }

            keep.Add(row.Id);
            if (row.Content != f.Content || row.Tags != f.Tags || row.Relations != f.Relations || row.BoundAgentRole != f.BoundAgentRole ||
                row.FactType != f.FactType || row.OccurredAt != f.OccurredAt || row.EvidenceCount != f.EvidenceCount)
            {
                row.Content = f.Content; row.Tags = f.Tags; row.Relations = f.Relations; row.BoundAgentRole = f.BoundAgentRole;
                row.FactType = f.FactType; row.OccurredAt = f.OccurredAt; row.EvidenceCount = f.EvidenceCount;
                row.RelevanceScore = f.RelevanceScore;
                row.UpdatedAt = now;
                updated++;
            }
        }

        // (a) exact copies among unlinked rows: of a kept/linked row's content, or of each other (keep the first).
        var keptContent = rows.Where(r => keep.Contains(r.Id)).Select(r => Key(r.Content)).ToHashSet();
        foreach (var (content, list) in unlinkedByContent)
        {
            if (list.Count == 0) continue;
            var survivors = keptContent.Contains(content) ? 0 : 1;
            toRemove.AddRange(list.Skip(survivors));
        }
        int exactDups = toRemove.Count;

        // (b) rows linked to files that were deleted (prune/merge deletes never reached the DB before).
        var fileNames = files.Select(f => f.SourceFile).Where(n => n != null).ToHashSet();
        var orphans = rows.Where(r => r.SourceFile != null && !fileNames.Contains(r.SourceFile)).ToList();
        toRemove.AddRange(orphans);

        if (toRemove.Count > 0) db.LongTermMemories.RemoveRange(toRemove.DistinctBy(r => r.Id));
        await db.SaveChangesAsync();

        var res = new ReconcileResult(linked, inserted, updated, exactDups, orphans.Count);
        if (linked + inserted + updated + exactDups + orphans.Count > 0)
            _logger?.LogInformation("[Memory] DB reconcile userId={UserId}: {Result}", userId, res);
        return res;
    }

    public sealed record DedupeResult(int Clusters, int FilesRemoved, int DbRowsRemoved, List<string> Samples);

    /// <summary>
    /// One-off cleanup of near-duplicate memories (re-phrased copies the exact-match dedupe missed). Per cluster the
    /// newest-then-longest file is kept; a member is removed only if it is directly a near-duplicate of the keeper
    /// (no transitive chains). DB-only rows that duplicate a kept memory are removed too. dryRun reports only.
    /// </summary>
    public async Task<DedupeResult> DedupeAsync(int userId, bool dryRun)
    {
        if (userId <= 0) return new DedupeResult(0, 0, 0, new());
        var files = (await GetMemoriesForUserAsync(userId)).Where(m => m.UserId == userId && m.SourceFile != null).ToList();
        if (!dryRun) await ReconcileDbAsync(userId, files);

        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var dbOnly = await db.LongTermMemories.Where(m => m.UserId == userId && m.SourceFile == null).ToListAsync();

        // Items: files first (they win as keepers), then DB-only rows.
        var items = files.Select(f => (File: f, Row: (LongTermMemory?)null))
            .Concat(dbOnly.Select(r => (File: (LongTermMemory?)null, Row: (LongTermMemory?)r)))
            .Select(x => (x.File, x.Row, Mem: (x.File ?? x.Row)!))
            .ToList();
        var clusters = AiChatApp.Services.Memory.MemorySimilarity.Cluster(items.Select(i => (string?)i.Mem.Content).ToList());

        int filesRemoved = 0, rowsRemoved = 0;
        var samples = new List<string>();
        foreach (var cluster in clusters)
        {
            var ordered = cluster
                .OrderBy(i => items[i].File == null ? 1 : 0)
                .ThenByDescending(i => items[i].Mem.CreatedAt)
                .ThenByDescending(i => items[i].Mem.Content.Length)
                .ToList();
            var keeper = items[ordered[0]];
            var keeperGrams = AiChatApp.Services.Memory.MemorySimilarity.Trigrams(keeper.Mem.Content);
            foreach (var idx in ordered.Skip(1))
            {
                var it = items[idx];
                if (!AiChatApp.Services.Memory.MemorySimilarity.IsNearDuplicate(keeperGrams, AiChatApp.Services.Memory.MemorySimilarity.Trigrams(it.Mem.Content)))
                    continue;
                if (samples.Count < 10)
                    samples.Add($"{Clip(it.Mem.Content, 60)}  ⇒  {Clip(keeper.Mem.Content, 60)}");
                if (it.File != null)
                {
                    filesRemoved++;
                    if (!dryRun) await DeleteByFileNameAsync(it.File.SourceFile!, userId);
                }
                else
                {
                    rowsRemoved++;
                    if (!dryRun) db.LongTermMemories.Remove(it.Row!);
                }
            }
        }
        if (!dryRun) await db.SaveChangesAsync();
        _logger?.LogInformation("[Memory] Dedupe userId={UserId} dryRun={DryRun}: {Clusters} clusters, {Files} files, {Rows} DB-only rows",
            userId, dryRun, clusters.Count, filesRemoved, rowsRemoved);
        return new DedupeResult(clusters.Count, filesRemoved, rowsRemoved, samples);

        static string Clip(string s, int n) { s = s.Replace('\n', ' '); return s.Length <= n ? s : s[..n] + "…"; }
    }

    // ─── ファイル名生成 ──────────────────────────────────────────────────────

    private static string GenerateFileName(string tags)
    {
        var slug = Regex.Replace(tags.Split(',')[0].Trim().ToLowerInvariant(), @"[^\w]", "_");
        slug = slug.Length > 20 ? slug[..20] : slug;
        var suffix = Guid.NewGuid().ToString("N")[..6];
        return $"mem_{slug}_{suffix}.md";
    }

    // ─── パース ──────────────────────────────────────────────────────────────

    public async Task<LongTermMemory?> ParseFileAsync(string filePath)
    {
        try
        {
            var text = await File.ReadAllTextAsync(filePath);
            var match = Regex.Match(text, @"^---\s*\n(.*?)\n---\s*\n?(.*)", RegexOptions.Singleline);

            string fm = "", body = text.Trim();
            if (match.Success)
            {
                fm = match.Groups[1].Value;
                body = match.Groups[2].Value.Trim();
            }

            string Get(string key, string def = "") =>
                Regex.Match(fm, $@"^{key}:[ \t]*(.+?)[ \t]*\r?$", RegexOptions.Multiline).Groups[1].Value.Trim() is { Length: > 0 } v ? v : def;

            int GetInt(string key, int def = 0) =>
                int.TryParse(Get(key), out var v) ? v : def;

            DateTime GetDate(string key) =>
                DateTime.TryParse(Get(key), out var v) ? v.ToUniversalTime() : File.GetCreationTimeUtc(filePath);

            var tags = Get("tags");
            if (string.IsNullOrWhiteSpace(tags)) tags = Get("name");
            if (string.IsNullOrWhiteSpace(tags)) tags = Path.GetFileNameWithoutExtension(filePath);

            var relations = Get("relations");

            return new LongTermMemory
            {
                Id = 0,
                UserId = GetInt("userId", 0),
                Content = body,
                Tags = tags,
                Relations = string.IsNullOrWhiteSpace(relations) ? null : relations,
                RelevanceScore = GetInt("relevanceScore", 80),
                AccessCount = GetInt("accessCount", 0),
                CreatedAt = GetDate("createdAt"),
                LastAccessedAt = GetDate("lastAccessedAt"),
                LastDecayedAt = DateTime.TryParse(Get("lastDecayedAt"), out var ldv) ? ldv.ToUniversalTime() : null,
                BoundAgentRole = Get("boundAgentRole") is { Length: > 0 } bar ? bar : null,
                FactType = Get("factType") is { Length: > 0 } ft ? ft : null,
                OccurredAt = DateTime.TryParse(Get("occurredAt"), out var oav) ? oav.ToUniversalTime() : null,
                EvidenceCount = Math.Max(1, GetInt("evidenceCount", 1)),
                SourceFile = Path.GetFileName(filePath),
            };
        }
        catch { return null; }
    }

    // ─── インデックス更新 ────────────────────────────────────────────────────

    public async Task RefreshUserIndexAsync(int userId)
    {
        await EnsureUserCacheLoadedAsync(userId);

        var targetDir = userId == 0 
            ? Path.Combine(_memoryDir, "shared") 
            : Path.Combine(_memoryDir, $"user_{userId}");

        Directory.CreateDirectory(targetDir);
        var indexPath = Path.Combine(targetDir, "MEMORY.md");

        if (_userCaches.TryGetValue(userId, out var list))
        {
            var lines = new List<string> { $"# {(userId == 0 ? "Shared" : $"User {userId}")} Memory Index", "" };

            var sorted = list.OrderBy(m => m.SourceFile).ToList();
            foreach (var mem in sorted)
            {
                var title = mem.Tags.Split(',')[0].Trim();
                var hook = mem.Content.Length > 60 ? mem.Content[..60].Replace('\n', ' ') + "..." : mem.Content.Replace('\n', ' ');
                lines.Add($"- [{title}]({mem.SourceFile}) — {hook}");
            }

            await File.WriteAllTextAsync(indexPath, string.Join("\n", lines) + "\n");
        }
    }

    public void Dispose()
    {
        foreach (var userLock in _userLocks.Values)
        {
            userLock.Dispose();
        }
    }
}
