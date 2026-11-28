using System.Globalization;
using System.Text.RegularExpressions;

namespace AiChatApp.Services.Memory;

/// <summary>
/// Extracts a time window from a recall query ("上周我们讨论了什么", "先月の件", "last month"), the cheap rule-based
/// counterpart of Hindsight's temporal retrieval channel. Returns null when the query has no time reference, so
/// ordinary questions are unaffected. Windows are [From, To) in UTC; "recent" phrases map to the last 7 days.
/// Relative dates are resolved in UTC (the server's day boundary); off-by-hours at midnight is acceptable for recall.
/// </summary>
public static class TemporalQueryParser
{
    public readonly record struct TimeWindow(DateTime From, DateTime To)
    {
        public bool Contains(DateTime t) => t >= From && t < To;
    }

    private static readonly RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(100);

    public static TimeWindow? Parse(string? query, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        var q = query.Length > 400 ? query[..400] : query; // only the user's own words matter, not appended context
        var today = nowUtc.Date;

        // Explicit dates first: 2026-11-03 / 2026/11/03 / 2026年11月3日, then year-month, then bare year.
        var m = Regex.Match(q, @"(?<!\d)(20\d{2})[-/年.](\d{1,2})[-/月.](\d{1,2})日?(?!\d)", Opt, Timeout);
        if (m.Success && TryDate(m, out var day)) return new(day, day.AddDays(1));
        m = Regex.Match(q, @"(?<!\d)(20\d{2})[-/年.](\d{1,2})月?(?![\d/.-])", Opt, Timeout);
        if (m.Success && int.TryParse(m.Groups[2].Value, out var mon) && mon is >= 1 and <= 12)
        {
            var start = new DateTime(int.Parse(m.Groups[1].Value), mon, 1, 0, 0, 0, DateTimeKind.Utc);
            return new(start, start.AddMonths(1));
        }

        // "N days/weeks/months ago" style windows: from N units ago until now.
        m = Regex.Match(q, @"(?:最近|过去|過去|近|ここ|last|past)\s*(\d{1,3})\s*(天|日|days?|周|週間?|weeks?|个月|ヶ月|か月|カ月|months?)", Opt, Timeout);
        if (m.Success && int.TryParse(m.Groups[1].Value, out var n) && n > 0)
            return new(Back(today, n, m.Groups[2].Value), today.AddDays(1));
        m = Regex.Match(q, @"(\d{1,3})\s*(天|日|days?|周|週間?|weeks?|个月|ヶ月|か月|カ月|months?)\s*(?:前|ago)", Opt, Timeout);
        if (m.Success && int.TryParse(m.Groups[1].Value, out n) && n > 0)
        {
            var center = Back(today, n, m.Groups[2].Value);
            var span = (today - center).TotalDays;
            var pad = Math.Max(1, (int)(span * 0.25)); // "3 weeks ago" ≈ around that point, not a single day
            return new(center.AddDays(-pad), center.AddDays(pad + 1));
        }

        if (Has(q, @"前天|一昨日|おととい|day before yesterday")) return new(today.AddDays(-2), today.AddDays(-1));
        if (Has(q, @"昨天|昨日|昨晚|昨夜|yesterday")) return new(today.AddDays(-1), today);
        if (Has(q, @"今天|今日|本日|today|this morning|今朝|今早")) return new(today, today.AddDays(1));

        var weekStart = today.AddDays(-(((int)today.DayOfWeek + 6) % 7)); // Monday
        if (Has(q, @"上周|上週|上星期|上个星期|上礼拜|先週|last week")) return new(weekStart.AddDays(-7), weekStart);
        if (Has(q, @"这周|這週|本周|本週|这个星期|今週|this week")) return new(weekStart, today.AddDays(1));

        var monthStart = new DateTime(today.Year, today.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        if (Has(q, @"上个月|上個月|上月|先月|last month")) return new(monthStart.AddMonths(-1), monthStart);
        if (Has(q, @"这个月|這個月|本月|今月|this month")) return new(monthStart, today.AddDays(1));

        var yearStart = new DateTime(today.Year, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        if (Has(q, @"去年|昨年|last year")) return new(yearStart.AddYears(-1), yearStart);
        if (Has(q, @"今年|this year")) return new(yearStart, today.AddDays(1));

        if (Has(q, @"最近|近期|这几天|這幾天|前几天|前些天|この間|このあいだ|先日|最近の|recently|lately|the other day"))
            return new(today.AddDays(-7), today.AddDays(1));

        return null;
    }

    private static bool Has(string q, string pattern) => Regex.IsMatch(q, pattern, Opt, Timeout);

    private static DateTime Back(DateTime today, int n, string unit) => unit.ToLowerInvariant() switch
    {
        var u when u.StartsWith("周") || u.StartsWith("週") || u.StartsWith("week") => today.AddDays(-7 * n),
        var u when u.Contains('月') || u.StartsWith("month") => today.AddMonths(-n),
        _ => today.AddDays(-n),
    };

    private static bool TryDate(Match m, out DateTime day)
    {
        day = default;
        return int.TryParse(m.Groups[1].Value, out var y) && int.TryParse(m.Groups[2].Value, out var mo) &&
               int.TryParse(m.Groups[3].Value, out var d) && mo is >= 1 and <= 12 && d >= 1 && d <= DateTime.DaysInMonth(y, mo) &&
               (day = new DateTime(y, mo, d, 0, 0, 0, DateTimeKind.Utc)) != default;
    }

    /// <summary>Lenient ISO-ish date parse for LLM output ("2026-11-03", "2026-11", null, "unknown").</summary>
    public static DateTime? ParseLooseDate(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        string[] formats = { "yyyy-MM-dd", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm:ssZ", "yyyy-MM-ddTHH:mm:ss.fffZ", "yyyy-MM" };
        if (DateTime.TryParseExact(s, formats, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ||
            DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out d))
            return d.Year is >= 2000 and <= 2100 ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : null;
        return null;
    }
}
