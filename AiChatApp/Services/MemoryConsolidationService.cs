using AiChatApp.Models;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using AiChatApp.Services.Infrastructure;
using AiChatApp.Services.Memory;

namespace AiChatApp.Services;

public class MemoryConsolidationService
{
    private readonly AiService _aiService;
    private readonly MemoryFileService _fileService;
    private readonly ILogger<MemoryConsolidationService> _logger;
    private readonly IConfiguration _config;

    public MemoryConsolidationService(AiService aiService, MemoryFileService fileService, ILogger<MemoryConsolidationService> logger, IConfiguration config)
    {
        _aiService = aiService;
        _fileService = fileService;
        _logger = logger;
        _config = config;
    }

    // チャット応答ごとに fire-and-forget で自動的に AI を呼び出す機能。
    // 既定は有効（従来動作を維持）だが、appsettings.json の AiSettings:MemoryConsolidation:Enabled=false で無効化できる。
    private bool IsEnabled => _config.GetValue("AiSettings:MemoryConsolidation:Enabled", true);

    // 抽出/整理/マージに使うプロバイダー。未設定時は従来どおり _aiService.DefaultProvider を使う。
    private string ConsolidationProvider =>
        _config["AiSettings:MemoryConsolidation:Provider"] is { Length: > 0 } p ? p : _aiService.DefaultProvider;

    private class UserBatch
    {
        public List<string> Messages { get; } = new();
        public DateTime LastTriggerTime { get; set; } = DateTime.UtcNow;
        public readonly SemaphoreSlim Lock = new(1, 1);
    }

    private static readonly ConcurrentDictionary<int, UserBatch> _userBatches = new();
    private const int TriggerBatchSize = 5;
    private static readonly TimeSpan MaxWaitTime = TimeSpan.FromMinutes(10);
    private const int MaxConsolidationLength = 1000;

    private static string Truncate(string text, int maxLength) =>
        text.Length <= maxLength ? text : text[..maxLength] + "…";

    // Skip consolidation when the exchange carries too little information to produce useful memories.
    private static bool IsWorthConsolidating(string userMessage, string aiResponse) =>
        userMessage.Length + aiResponse.Length >= 100 &&
        !Regex.IsMatch(userMessage.Trim(), @"^(ok|okay|yes|no|thanks|thank you|got it|sure|great|good|hi|hello|ありがとう|はい|いいえ|わかった|了解|好的|谢谢|是|否)[\s。！!]*$", RegexOptions.IgnoreCase);

    public async Task TryConsolidateAsync(string userMessage, string aiResponse, int userId)
    {
        if (!IsEnabled) return;
        if (string.IsNullOrWhiteSpace(userMessage) || string.IsNullOrWhiteSpace(aiResponse)) return;
        if (!IsWorthConsolidating(userMessage, aiResponse)) return;

        var batch = _userBatches.GetOrAdd(userId, _ => new UserBatch());
        
        await batch.Lock.WaitAsync();
        try
        {
            batch.Messages.Add($"User: {Truncate(userMessage, 400)}\nAssistant: {Truncate(aiResponse, 600)}");

            bool shouldTrigger = batch.Messages.Count >= TriggerBatchSize || 
                                (DateTime.UtcNow - batch.LastTriggerTime > MaxWaitTime && batch.Messages.Any());

            if (!shouldTrigger) return;

            var conversationToProcess = string.Join("\n\n---\n\n", batch.Messages);
            batch.Messages.Clear();
            batch.LastTriggerTime = DateTime.UtcNow;

            // Trigger actual consolidation
            await PerformConsolidationAsync(conversationToProcess, userId);

            // Also run Ebbinghaus active consolidation and pruning asynchronously
            _ = Task.Run(async () => {
                try { await ConsolidateAndPruneMemoriesAsync(userId); }
                catch (Exception ex) { _logger.LogError(ex, "ConsolidateAndPruneMemoriesAsync failed"); }
            });
        }
        finally
        {
            batch.Lock.Release();
        }
    }

    private async Task PerformConsolidationAsync(string conversation, int userId)
    {
        string extractionPrompt = BuildExtractionPrompt(conversation, DateTime.UtcNow);

        string provider = ConsolidationProvider;
        string rawJson = await _aiService.ExecuteCliDirectAsync(extractionPrompt, provider);
        
        string jsonPart = JsonUtils.ExtractJson(rawJson);

        try
        {
            var root = JsonSerializer.Deserialize<ConsolidationRoot>(jsonPart,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

            if (root?.Memories == null || !root.Memories.Any()) return;

            var existingMemories = (await _fileService.GetMemoriesForUserAsync(userId))
                .Where(m => m.UserId == userId && !string.IsNullOrWhiteSpace(m.Content))
                .ToList();
            // Trigram sets are computed once per batch; new items join the pool so duplicates inside one batch merge too.
            var pool = existingMemories.Select(m => (Memory: m, Grams: MemorySimilarity.Trigrams(m.Content))).ToList();
            int created = 0, merged = 0;

            foreach (var item in root.Memories)
            {
                if (string.IsNullOrWhiteSpace(item.Content)) continue;
                var grams = MemorySimilarity.Trigrams(item.Content);

                // Match by content similarity only. The old tag-equality match overwrote unrelated facts that merely
                // shared a tag string, and exact-content matching missed every re-phrased copy.
                LongTermMemory? existing = null;
                double bestScore = 0, newInOld = 0;
                foreach (var (mem, g) in pool)
                {
                    if (!MemorySimilarity.IsNearDuplicate(grams, g)) continue;
                    var (j, c) = MemorySimilarity.Compare(grams, g);
                    var score = Math.Max(j, c);
                    if (score > bestScore) { bestScore = score; existing = mem; newInOld = grams.Count <= g.Count ? c : 0; }
                }

                if (existing != null)
                {
                    // Keep the richer text: if the new fact is already contained in the old one, don't replace it with a shorter paraphrase.
                    if (newInOld < MemorySimilarity.DefaultContainment)
                        existing.Content = item.Content;
                    existing.Tags = MergeCsv(existing.Tags, item.Tags);
                    existing.LastAccessedAt = DateTime.UtcNow;
                    existing.RelevanceScore = Math.Min(100, existing.RelevanceScore + 5);
                    // Re-stated again: count it as corroboration rather than just overwriting (Hindsight proof count).
                    existing.EvidenceCount = Math.Max(1, existing.EvidenceCount) + 1;
                    existing.FactType ??= MemoryPromptFormatter.NormalizeFactType(item.Type);
                    if (SanitizeOccurredAt(TemporalQueryParser.ParseLooseDate(item.OccurredAt), DateTime.UtcNow) is { } occ && (existing.OccurredAt == null || occ > existing.OccurredAt))
                        existing.OccurredAt = occ;
                    if (item.Relations != null)
                        existing.Relations = MergeCsv(existing.Relations, string.Join(",", item.Relations));
                    await _fileService.WriteAsync(existing);
                    var idx = pool.FindIndex(p => ReferenceEquals(p.Memory, existing));
                    if (idx >= 0) pool[idx] = (existing, MemorySimilarity.Trigrams(existing.Content));
                    merged++;
                }
                else
                {
                    var memory = new LongTermMemory
                    {
                        UserId = userId,
                        Content = item.Content,
                        Tags = string.IsNullOrWhiteSpace(item.Tags) ? "general" : item.Tags,
                        Relations = item.Relations != null ? string.Join(",", item.Relations) : null,
                        RelevanceScore = 80,
                        CreatedAt = DateTime.UtcNow,
                        LastAccessedAt = DateTime.UtcNow,
                        FactType = MemoryPromptFormatter.NormalizeFactType(item.Type),
                        OccurredAt = SanitizeOccurredAt(TemporalQueryParser.ParseLooseDate(item.OccurredAt), DateTime.UtcNow),
                    };
                    await _fileService.WriteAsync(memory);
                    pool.Add((memory, grams));
                    created++;
                }
            }
            _logger.LogInformation("[Memory] Batch consolidation for userId={UserId}: {Created} new, {Merged} merged into near-duplicates.", userId, created, merged);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Memory] Batch consolidation error: {Message}", ex.Message);
        }
    }

    /// <summary>
    /// Hindsight-style retain prompt: each fact must be self-contained (who/what/when resolved, no "he"/"this project"),
    /// classified by kind, and anchored to the date the event happened when the conversation implies one.
    /// </summary>
    internal static string BuildExtractionPrompt(string conversation, DateTime nowUtc) => $$"""
        Extract durable facts about the user from the conversation below for long-term memory.
        Today is {{nowUtc:yyyy-MM-dd}} (UTC).

        Rules:
        - Each memory is ONE self-contained statement that still makes sense months later, read alone:
          resolve pronouns and vague references ("it", "that project", "yesterday") into concrete names and dates.
        - Keep the language of the conversation. Under 200 characters each.
        - Skip small talk, transient task details, and anything only true for this one request.
        - "type" is one of:
            world      = objective fact about a system, project or the outside world
            experience = something that happened with/to the user (decision taken, incident, task completed)
            preference = the user's likes, rules, or how they want the assistant to behave
            opinion    = a subjective judgement that may change later
        - "occurredAt" = the date (YYYY-MM-DD) the event happened, resolved against today's date; null if timeless.
        - "relations" = named entities (projects, tools, people) the memory is about, for the knowledge graph.
        - If nothing is worth remembering, return {"memories": []}.

        CONVERSATION BATCH:
        {{conversation}}

        OUTPUT FORMAT (JSON only):
        {
          "memories": [
            {"content": "Self-contained fact", "type": "world|experience|preference|opinion", "occurredAt": "YYYY-MM-DD or null", "tags": "comma,separated,tags", "relations": ["Entity1", "Entity2"]}
          ]
        }
        """;

    internal static string MergeCsv(string? a, string? b)
    {
        var parts = (a ?? "").Split(',').Concat((b ?? "").Split(','))
            .Select(x => x.Trim()).Where(x => x.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(12);
        return string.Join(",", parts);
    }

    private record ConsolidationRoot(List<ConsolidationItem> Memories);
    private record ConsolidationItem(string Content, string Tags, List<string>? Relations, string? Type = null, string? OccurredAt = null);

    /// <summary>LLMs sometimes hallucinate future dates; anything more than a day ahead is dropped.</summary>
    internal static DateTime? SanitizeOccurredAt(DateTime? d, DateTime nowUtc) => d is { } v && v <= nowUtc.AddDays(1) ? v : null;

    internal const int DecayPointsPerDay = 2;
    internal const int PruneScoreThreshold = 20;
    internal static readonly TimeSpan PruneRecentAccessGrace = TimeSpan.FromDays(14);

    /// <summary>
    /// Charges decay only for the time since max(LastAccessedAt, LastDecayedAt), then advances LastDecayedAt by exactly
    /// the whole half-days charged (the remainder carries over). Previously each run re-charged all days since the last
    /// access without recording it, so scores fell once per prune run instead of once per day.
    /// </summary>
    internal static bool ApplyDecay(LongTermMemory mem, DateTime now)
    {
        var anchor = mem.LastDecayedAt is { } d && d > mem.LastAccessedAt ? d : mem.LastAccessedAt;
        var days = (now - anchor).TotalDays;
        if (days < 1) return false;

        var points = (int)(days * DecayPointsPerDay);
        mem.LastDecayedAt = anchor.AddDays((double)points / DecayPointsPerDay);
        mem.RelevanceScore = Math.Max(0, mem.RelevanceScore - points);
        mem.UpdatedAt = now;
        return true; // checkpoint moved even if the score was already 0 — persist it
    }

    public async Task ConsolidateAndPruneMemoriesAsync(int userId)
    {
        try
        {
            var memories = await _fileService.GetMemoriesForUserAsync(userId);
            if (!memories.Any()) return;

            var now = DateTime.UtcNow;
            var updatedMemories = new List<LongTermMemory>();
            var decayed = new List<LongTermMemory>();
            var memoriesToDelete = new List<LongTermMemory>();

            // DB 才有召回写入的最新访问时间（召回只更新 DB，不写文件）；先合并，否则常被召回的记忆也会按旧时间被衰减删除。
            var dbAccess = await _fileService.GetDbAccessStatsAsync(userId);
            var accessMerged = new List<LongTermMemory>();

            // 1. 艾宾浩斯遗忘衰减
            foreach (var mem in memories)
            {
                if (mem.SourceFile != null && dbAccess.TryGetValue(mem.SourceFile, out var stats) &&
                    (stats.LastAccessedAt > mem.LastAccessedAt || stats.AccessCount > mem.AccessCount))
                {
                    if (stats.LastAccessedAt > mem.LastAccessedAt) mem.LastAccessedAt = stats.LastAccessedAt;
                    mem.AccessCount = Math.Max(mem.AccessCount, stats.AccessCount);
                    accessMerged.Add(mem);
                }

                if (ApplyDecay(mem, now)) decayed.Add(mem);

                // 相关性过低且近期没被召回的记忆才淘汰
                if (mem.RelevanceScore < PruneScoreThreshold && !string.IsNullOrEmpty(mem.SourceFile) &&
                    now - mem.LastAccessedAt > PruneRecentAccessGrace)
                {
                    memoriesToDelete.Add(mem);
                }
                else
                {
                    updatedMemories.Add(mem);
                }
            }

            // 执行物理删除
            foreach (var mem in memoriesToDelete)
            {
                _logger.LogInformation("[MemoryConsolidation] Pruning memory file {File} due to low relevance score ({Score})", mem.SourceFile, mem.RelevanceScore);
                await _fileService.DeleteByFileNameAsync(mem.SourceFile!, userId);
            }

            // 保存衰减后的记忆（只写分数实际变化的；以前每轮重写全部文件，现在 WriteAsync 会真正同步 DB，代价更高）
            foreach (var mem in updatedMemories.Where(m => decayed.Contains(m) || accessMerged.Contains(m)))
            {
                await _fileService.WriteAsync(mem);
            }

            // 2. 主动记忆整理 (Merge similar/conflicting memories)
            if (updatedMemories.Count > 3)
            {
                await PerformActiveConsolidationAsync(updatedMemories, userId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[MemoryConsolidation] Active pruning and consolidation failed: {Message}", ex.Message);
        }
    }

    private async Task PerformActiveConsolidationAsync(List<LongTermMemory> activeMemories, int userId)
    {
        // 只合并内容近似的簇（之前按首个标签分组，会把同一项目下所有无关事实合并成一个巨型记忆，注入时又被截断到 300 字）。
        var candidates = activeMemories.Where(m => !string.IsNullOrEmpty(m.SourceFile) && m.UserId == userId).ToList();
        const int MaxMergeGroup = 6;
        var groups = MemorySimilarity.Cluster(candidates.Select(m => (string?)m.Content).ToList())
            .Select(idx => idx.Select(i => candidates[i]).OrderByDescending(m => m.CreatedAt).Take(MaxMergeGroup).ToList())
            .Where(g => g.Count > 1)
            .Select(g => (Key: (g[0].Tags ?? "").Split(',')[0].Trim().ToLowerInvariant(), Items: g))
            .Take(10) // bound LLM calls per run
            .ToList();

        foreach (var group in groups)
        {
            var memoriesToMerge = group.Items;
            var memoryTexts = string.Join("\n\n", memoriesToMerge.Select(m => $"- [{(m.OccurredAt ?? m.CreatedAt):yyyy-MM-dd}] {m.Content}"));

            string mergePrompt = $$"""
                You are a Memory Consolidator Agent. Your task is to merge and resolve conflicts among multiple fragments of long-term memories under the tag/topic "{{group.Key}}".
                
                Combine them into one concise memory (keep it under 300 characters, same language as the input). Resolve contradictions in favour of the newer date. Do not add facts that are not in the input.
                
                MEMORIES TO MERGE:
                {{memoryTexts}}
                
                OUTPUT FORMAT (Strict JSON only):
                {
                  "mergedContent": "Fully consolidated facts and narrative. No duplicate statements.",
                  "relations": ["Entity1", "Entity2"]
                }
                """;

            try
            {
                string provider = ConsolidationProvider;
                string rawJson = await _aiService.ExecuteCliDirectAsync(mergePrompt, provider);
                string jsonPart = JsonUtils.ExtractJson(rawJson);

                using var doc = JsonDocument.Parse(jsonPart);
                var root = doc.RootElement;
                if (root.TryGetProperty("mergedContent", out var contentProp))
                {
                    var mergedContent = contentProp.GetString();
                    if (!string.IsNullOrWhiteSpace(mergedContent))
                    {
                        var relations = new List<string>();
                        if (root.TryGetProperty("relations", out var relProp))
                        {
                            foreach (var item in relProp.EnumerateArray())
                            {
                                relations.Add(item.GetString() ?? "");
                            }
                        }

                        // 保存合并后的第一个记忆，删除多余的记忆
                        var primary = memoriesToMerge[0];
                        primary.Content = mergedContent;
                        primary.Relations = relations.Any() ? string.Join(",", relations.Distinct()) : primary.Relations;
                        primary.RelevanceScore = Math.Min(100, primary.RelevanceScore + 10);
                        primary.LastAccessedAt = DateTime.UtcNow;
                        // The merged observation inherits the evidence of every fragment it absorbed.
                        primary.EvidenceCount = memoriesToMerge.Sum(m => Math.Max(1, m.EvidenceCount));
                        primary.OccurredAt = memoriesToMerge.Max(m => m.OccurredAt);
                        primary.FactType ??= memoriesToMerge.Select(m => m.FactType).FirstOrDefault(t => t != null);
                        await _fileService.WriteAsync(primary);

                        for (int i = 1; i < memoriesToMerge.Count; i++)
                        {
                            if (!string.IsNullOrEmpty(memoriesToMerge[i].SourceFile))
                            {
                                await _fileService.DeleteByFileNameAsync(memoriesToMerge[i].SourceFile!, userId);
                            }
                        }

                        _logger.LogInformation("[MemoryConsolidation] Successfully merged {Count} memories under tag '{Tag}' into '{File}'", memoriesToMerge.Count, group.Key, primary.SourceFile);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[MemoryConsolidation] Error merging group '{Tag}': {Message}", group.Key, ex.Message);
            }
        }
    }
}
