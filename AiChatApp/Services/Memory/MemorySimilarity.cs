using System.Text;

namespace AiChatApp.Services.Memory;

/// <summary>
/// Cheap lexical near-duplicate detection for long-term memories (no model call).
/// Character trigrams over a normalized form work for CJK and Latin text alike; the LLM extractor tends to
/// re-phrase the same fact slightly or truncate it, which exact string/tag matching misses.
/// </summary>
public static class MemorySimilarity
{
    /// <summary>Jaccard over trigram sets at or above this → same fact.</summary>
    public const double DefaultJaccard = 0.6;
    /// <summary>Share of the shorter text's trigrams found in the longer one at or above this → the shorter is subsumed.</summary>
    public const double DefaultContainment = 0.85;
    /// <summary>Containment is only trusted when the shorter text has at least this many trigrams (avoids "AiChatApp" ⊂ everything).</summary>
    public const int MinTrigramsForContainment = 24;

    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    public static HashSet<string> Trigrams(string? text)
    {
        var n = Normalize(text);
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (n.Length == 0) return set;
        if (n.Length < 3) { set.Add(n); return set; }
        for (int i = 0; i + 3 <= n.Length; i++) set.Add(n.Substring(i, 3));
        return set;
    }

    public static (double Jaccard, double Containment) Compare(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return (0, 0);
        var (small, large) = a.Count <= b.Count ? (a, b) : (b, a);
        // Jaccard >= t needs |small|/|large| >= t; containment needs nothing, so only skip when neither can pass.
        int inter = 0;
        foreach (var g in small) if (large.Contains(g)) inter++;
        double jaccard = (double)inter / (a.Count + b.Count - inter);
        double containment = (double)inter / small.Count;
        return (jaccard, containment);
    }

    public static bool IsNearDuplicate(HashSet<string> a, HashSet<string> b,
        double jaccard = DefaultJaccard, double containment = DefaultContainment)
    {
        if (a.Count == 0 || b.Count == 0) return false;
        var (j, c) = Compare(a, b);
        return j >= jaccard || (c >= containment && Math.Min(a.Count, b.Count) >= MinTrigramsForContainment);
    }

    public static bool IsNearDuplicate(string? a, string? b) => IsNearDuplicate(Trigrams(a), Trigrams(b));

    /// <summary>
    /// Greedy diversity filter over an already relevance-ordered list: keeps an item only if it is not a near-duplicate
    /// of anything kept so far. Equivalent to MMR with λ→1 plus a hard redundancy cutoff, which is what the prompt needs
    /// (5 slots, previously filled by 5 copies of one fact).
    /// </summary>
    public static List<T> Diversify<T>(IEnumerable<T> ranked, Func<T, string?> text, int max)
    {
        var kept = new List<T>();
        var keptGrams = new List<HashSet<string>>();
        foreach (var item in ranked)
        {
            if (kept.Count >= max) break;
            var g = Trigrams(text(item));
            if (g.Count == 0) continue;
            bool dup = false;
            foreach (var k in keptGrams)
                if (IsNearDuplicate(g, k)) { dup = true; break; }
            if (dup) continue;
            kept.Add(item);
            keptGrams.Add(g);
        }
        return kept;
    }

    /// <summary>
    /// Clusters near-duplicates (single-link via union-find). Returns only clusters with 2+ members, as index lists.
    /// O(n²) comparisons with a size-ratio prefilter; fine for the few thousand memories a user has.
    /// </summary>
    public static List<List<int>> Cluster(IReadOnlyList<string?> texts)
    {
        var grams = texts.Select(Trigrams).ToList();
        var parent = Enumerable.Range(0, texts.Count).ToArray();
        int Find(int x) { while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }

        for (int i = 0; i < grams.Count; i++)
        {
            if (grams[i].Count == 0) continue;
            for (int j = i + 1; j < grams.Count; j++)
            {
                if (grams[j].Count == 0) continue;
                int lo = Math.Min(grams[i].Count, grams[j].Count), hi = Math.Max(grams[i].Count, grams[j].Count);
                // Neither rule can pass: jaccard ≤ lo/hi, and containment is disabled below the trigram floor.
                if ((double)lo / hi < DefaultJaccard && lo < MinTrigramsForContainment) continue;
                if (IsNearDuplicate(grams[i], grams[j]))
                {
                    int ri = Find(i), rj = Find(j);
                    if (ri != rj) parent[rj] = ri;
                }
            }
        }
        return Enumerable.Range(0, texts.Count)
            .GroupBy(Find)
            .Where(g => g.Count() > 1)
            .Select(g => g.ToList())
            .ToList();
    }
}
