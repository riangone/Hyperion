using AiChatApp.Data;
using AiChatApp.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Text.RegularExpressions;
using AiChatApp.Services.Memory;

namespace AiChatApp.Services;

public class MemorySearchService
{
    internal const int FtsCandidateLimit = 200;
    private readonly AppDbContext _db;
    private readonly MemoryFileService _fileService;
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly AiChatApp.Services.Memory.HybridMemoryRanker? _hybrid;
    private readonly ILogger<MemorySearchService>? _logger;
    internal const int VectorCandidateLimit = 50;
    internal const int CandidateOverfetch = 4;

    public MemorySearchService(AppDbContext db, MemoryFileService fileService,
        AiChatApp.Services.Memory.HybridMemoryRanker? hybrid = null, ILogger<MemorySearchService>? logger = null,
        IServiceScopeFactory? scopeFactory = null)
    {
        _db = db;
        _fileService = fileService;
        _hybrid = hybrid;
        _logger = logger;
        _scopeFactory = scopeFactory;
    }

    internal static string CleanFtsQuery(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return "";
        var cleaned = Regex.Replace(query, @"[^\w\s\u4e00-\u9fa5\u3040-\u309f\u30a0-\u30ff\u31f0-\u31ff]", " ");
        cleaned = Regex.Replace(cleaned, @"\s+", " ").Trim();
        return cleaned;
    }

    private static bool IsCjk(char c) =>
        (c >= '\u4e00' && c <= '\u9fff') || (c >= '\u3040' && c <= '\u30ff') || (c >= '\u31f0' && c <= '\u31ff') || (c >= '\uac00' && c <= '\ud7af');

    /// <summary>
    /// Builds an FTS5 MATCH expression for the trigram-tokenized LongTermMemoriesFts table.
    /// Terms are OR-ed (the raw cleaned prompt was an implicit AND across every word, so natural-language
    /// questions matched 0 rows). Trigram cannot match terms shorter than 3 chars, so those are dropped;
    /// CJK runs (no spaces) are split into overlapping 3-grams. Ranking is left to bm25 + CalculateRefinedScore.
    /// </summary>
    internal static string BuildFtsMatchQuery(string prompt, int maxTerms = 32)
    {
        var cleaned = CleanFtsQuery(prompt);
        if (cleaned.Length == 0) return "";
        var terms = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string t) { if (t.Length >= 3 && terms.Count < maxTerms && seen.Add(t)) terms.Add(t); }

        foreach (var token in cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            int i = 0;
            while (i < token.Length)
            {
                bool cjk = IsCjk(token[i]);
                int j = i;
                while (j < token.Length && IsCjk(token[j]) == cjk) j++;
                var run = token[i..j];
                if (!cjk || run.Length <= 3) Add(run.ToLowerInvariant());
                else for (int k = 0; k + 3 <= run.Length; k++) Add(run.Substring(k, 3));
                i = j;
            }
        }
        return string.Join(" OR ", terms.Select(t => "\"" + t + "\""));
    }

    private static readonly HashSet<string> CjkStopTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "可以", "需要", "什么", "怎么", "如何", "问题", "还有", "哪些", "这个", "那个",
        "已经", "现在", "因为", "所以", "如果", "但是", "一个", "没有", "以及", "通过",
        "です", "ます", "ある", "いる", "こと", "もの", "する", "して", "され", "たい"
    };

    internal static int CalculateRefinedScore(LongTermMemory m, string prompt)
    {
        var wordTokens = prompt
            .Split(new[] { ' ', '　', '、', '。', ',', '.', '!', '?', '\n', '\r', '\t' },
                   StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.ToLowerInvariant())
            .Where(w => w.Length >= 2)
            .ToHashSet();

        var charTokens = new HashSet<string>();
        if (prompt.Any(c => c > 127))
        {
            for (int i = 0; i < prompt.Length - 1; i++)
            {
                if (!char.IsWhiteSpace(prompt[i]) && !char.IsWhiteSpace(prompt[i+1]))
                {
                    var bigram = prompt.Substring(i, 2);
                    if (!CjkStopTokens.Contains(bigram))
                        charTokens.Add(bigram);
                }
            }
        }

        var memTags = (m.Tags ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim().ToLowerInvariant()).ToList();
        int score = 0;

        foreach (var tag in memTags)
        {
            if (wordTokens.Contains(tag)) score += 50;
            if (tag.Length >= 2 && charTokens.Contains(tag)) score += 40;
            if (prompt.Contains(tag, StringComparison.OrdinalIgnoreCase)) score += 30;
        }

        foreach (var word in wordTokens)
            if (m.Content.Contains(word, StringComparison.OrdinalIgnoreCase)) score += 10;
        
        int charTokenHits = 0;
        foreach (var token in charTokens)
        {
            if (m.Content.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                charTokenHits++;
                if (charTokenHits <= 6) // Cap CJK bigram hits at 30 points (6 * 5) to prevent long irrelevant text spamming scores
                    score += 5;
            }
        }

        score = (int)(score * (m.RelevanceScore / 100.0));
        // Corroborated facts (confirmed by several independent extractions) outrank one-off mentions — but only once
        // the memory is relevant at all, so evidence alone never lets an off-topic memory through.
        if (score > 0) score += Math.Min((m.EvidenceCount - 1) * 5, 20);
        score += Math.Min(m.AccessCount, 20);

        return score;
    }

    /// <summary>プロンプトに関連する記憶をFTS5 + 数据库 + グラフ拡張で検索する。</summary>
    public async Task<List<LongTermMemory>> SearchAsync(string prompt, int userId, int maxResults = 5, string? agentRole = null)
    {
        List<LongTermMemory> initialResults = new();
        try
        {
            var matchQuery = BuildFtsMatchQuery(prompt);
            List<LongTermMemory> dbResults;
            if (!string.IsNullOrWhiteSpace(matchQuery))
            {
                // userId + LIMIT inside the raw SQL: a composed .Where() would wrap this as a subquery
                // and apply LIMIT across all users first.
                dbResults = await _db.LongTermMemories
                    .FromSqlInterpolated($@"
                        SELECT m.*
                        FROM LongTermMemories m
                        JOIN LongTermMemoriesFts f ON m.Id = f.rowid
                        WHERE LongTermMemoriesFts MATCH {matchQuery} AND m.UserId = {userId}
                        ORDER BY bm25(LongTermMemoriesFts)
                        LIMIT {FtsCandidateLimit}")
                    .ToListAsync();
            }
            else
            {
                dbResults = await _db.LongTermMemories
                    .Where(m => m.UserId == userId)
                    .ToListAsync();
            }

            var keywordRanked = dbResults
                .Where(m => agentRole == null || m.BoundAgentRole == null || m.BoundAgentRole == agentRole)
                .Select(m => (Memory: m, Score: CalculateRefinedScore(m, prompt)))
                .Where(x => x.Score > 0)
                .OrderByDescending(x => x.Score)
                .Select(x => x.Memory)
                .ToList();

            // Over-fetch, then drop near-duplicates so the few prompt slots carry distinct facts.
            var pool = maxResults * CandidateOverfetch;
            var temporalRanked = await TemporalCandidatesAsync(prompt, userId, agentRole);
            var ranked = await FuseWithVectorsAsync(prompt, userId, agentRole, keywordRanked, temporalRanked, pool)
                ?? FuseKeywordTemporal(keywordRanked, temporalRanked, pool);
            initialResults = AiChatApp.Services.Memory.MemorySimilarity.Diversify(ranked.DistinctBy(m => m.Id), m => m.Content, maxResults);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "DB memory search failed; falling back to file search");
            initialResults = await _fileService.SearchAsync(prompt, userId, maxResults, agentRole);
        }

        if (initialResults.Any())
        {
            var ids = initialResults.Select(m => m.Id).ToList();
            var now = DateTime.UtcNow;
            foreach (var mem in initialResults)
            {
                mem.AccessCount++;
                mem.LastAccessedAt = now;
            }
            if (_scopeFactory != null)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        using var scope = _scopeFactory.CreateScope();
                        var db = scope.ServiceProvider.GetService<AppDbContext>();
                        if (db != null)
                        {
                            await db.LongTermMemories
                                .Where(m => ids.Contains(m.Id))
                                .ExecuteUpdateAsync(s => s
                                    .SetProperty(m => m.AccessCount, m => m.AccessCount + 1)
                                    .SetProperty(m => m.LastAccessedAt, now));
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogDebug(ex, "Background memory access stats update failed");
                    }
                });
            }
            else
            {
                try
                {
                    await _db.LongTermMemories
                        .Where(m => ids.Contains(m.Id))
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(m => m.AccessCount, m => m.AccessCount + 1)
                            .SetProperty(m => m.LastAccessedAt, now));
                }
                catch (Exception ex)
                {
                    _logger?.LogDebug(ex, "Synchronous memory access stats update failed");
                }
            }
        }

        return initialResults;
    }

    internal const int TemporalCandidateLimit = 30;

    /// <summary>
    /// Temporal channel (after Hindsight): when the query names a time ("上周", "先月", "2026-10"), memories whose event
    /// time — OccurredAt, else CreatedAt — falls inside the window, newest first. Empty for queries without a time phrase.
    /// </summary>
    private async Task<List<LongTermMemory>> TemporalCandidatesAsync(string prompt, int userId, string? agentRole)
    {
        if (TemporalQueryParser.Parse(prompt, DateTime.UtcNow) is not { } w) return new();
        try
        {
            return await _db.LongTermMemories
                .Where(m => m.UserId == userId && (agentRole == null || m.BoundAgentRole == null || m.BoundAgentRole == agentRole))
                .Where(m => (m.OccurredAt ?? m.CreatedAt) >= w.From && (m.OccurredAt ?? m.CreatedAt) < w.To)
                .OrderByDescending(m => m.OccurredAt ?? m.CreatedAt)
                .Take(TemporalCandidateLimit)
                .ToListAsync();
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Temporal memory channel failed");
            return new();
        }
    }

    internal static List<LongTermMemory> FuseKeywordTemporal(List<LongTermMemory> keywordRanked, List<LongTermMemory> temporalRanked, int take)
    {
        if (temporalRanked.Count == 0) return keywordRanked.Take(take).ToList();
        var byId = keywordRanked.Concat(temporalRanked).DistinctBy(m => m.Id).ToDictionary(m => m.Id);
        return AiChatApp.Services.Memory.HybridMemoryRanker
            .FuseMany(take, keywordRanked.Select(m => m.Id).ToList(), temporalRanked.Select(m => m.Id).ToList())
            .Select(id => byId[id]).ToList();
    }

    /// <summary>Hybrid keyword+vector(+temporal) ranking via RRF; null when the semantic layer is off/unavailable.</summary>
    private async Task<List<LongTermMemory>?> FuseWithVectorsAsync(string prompt, int userId, string? agentRole, List<LongTermMemory> keywordRanked, List<LongTermMemory> temporalRanked, int maxResults)
    {
        if (_hybrid is not { Enabled: true }) return null;
        try
        {
            var stampRows = await _db.LongTermMemories.AsNoTracking()
                .Where(m => m.UserId == userId && (agentRole == null || m.BoundAgentRole == null || m.BoundAgentRole == agentRole))
                .Select(m => new { m.Id, m.UpdatedAt })
                .ToListAsync();
            var vectorIds = await _hybrid.RankAsync(prompt, userId, stampRows.Select(r => (r.Id, r.UpdatedAt)).ToList(), VectorCandidateLimit);
            if (vectorIds is null || vectorIds.Count == 0) return null;

            var fusedIds = AiChatApp.Services.Memory.HybridMemoryRanker.FuseMany(maxResults,
                keywordRanked.Select(m => m.Id).ToList(), vectorIds, temporalRanked.Select(m => m.Id).ToList());
            var byId = keywordRanked.Concat(temporalRanked).DistinctBy(m => m.Id).ToDictionary(m => m.Id);
            var missing = fusedIds.Where(id => !byId.ContainsKey(id)).ToList();
            if (missing.Count > 0)
                foreach (var m in await _db.LongTermMemories.Where(m => missing.Contains(m.Id)).ToListAsync())
                    byId[m.Id] = m;
            return fusedIds.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Vector memory ranking failed; using keyword ranking");
            return null;
        }
    }

    /// <summary>有効スキルをトリガーキーワードで検索する（DB）。</summary>
    public async Task<List<Skill>> SearchSkillsAsync(string prompt, int userId, string? agentRole = null)
    {
        var query = _db.Skills
            .Where(s => s.UserId == userId && s.IsEnabled && (!s.IsAutoGenerated || s.IsApproved));

        if (agentRole != null)
            query = query.Where(s => s.BoundAgentRole == null || s.BoundAgentRole == agentRole);
        else
            query = query.Where(s => s.BoundAgentRole == null);

        var skills = await query.ToListAsync();

        return skills.Where(s =>
        {
            if (string.IsNullOrWhiteSpace(s.TriggerKeywords))
            {
                // 无关键词时：仅当明确绑定了当前 agentRole 时作为角色专属技能生效；未绑定角色的通用技能不自动触发
                return !string.IsNullOrEmpty(agentRole) && s.BoundAgentRole == agentRole;
            }
            var keywords = s.TriggerKeywords
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(k => k.Trim());

            return keywords.Any(k => KeywordMatches(prompt, k));
        }).ToList();
    }

    /// <summary>
    /// ASCII keywords match on word boundaries ("write" no longer fires on "rewrite"/"overwrite"/"writes to the DB");
    /// CJK keywords have no word boundaries, so they stay substring matches.
    /// </summary>
    internal static bool KeywordMatches(string text, string keyword)
    {
        if (string.IsNullOrEmpty(keyword) || string.IsNullOrEmpty(text)) return false;
        if (keyword.Any(c => c > 127)) return text.Contains(keyword, StringComparison.OrdinalIgnoreCase);
        return Regex.IsMatch(text, $@"(?<![A-Za-z0-9_]){Regex.Escape(keyword)}(?![A-Za-z0-9_])", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200));
    }
}
