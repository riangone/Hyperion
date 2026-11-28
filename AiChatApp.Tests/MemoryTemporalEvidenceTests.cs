using AiChatApp.Models;
using AiChatApp.Services;
using AiChatApp.Services.Memory;

namespace AiChatApp.Tests;

public class MemoryTemporalEvidenceTests
{
    // Wednesday 2026-11-18 10:00 UTC
    private static readonly DateTime Now = new(2026, 11, 18, 10, 0, 0, DateTimeKind.Utc);
    private static DateTime D(int y, int m, int d) => new(y, m, d, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("昨天我们讨论了什么", 2026, 11, 17, 2026, 11, 18)]
    [InlineData("昨日の件どうなった？", 2026, 11, 17, 2026, 11, 18)]
    [InlineData("what did we do yesterday", 2026, 11, 17, 2026, 11, 18)]
    [InlineData("上周的部署问题", 2026, 11, 9, 2026, 11, 16)]
    [InlineData("先週の障害", 2026, 11, 9, 2026, 11, 16)]
    [InlineData("上个月做了哪些决定", 2026, 10, 1, 2026, 11, 1)]
    [InlineData("last month decisions", 2026, 10, 1, 2026, 11, 1)]
    [InlineData("2026-10-25 发生了什么", 2026, 10, 25, 2026, 10, 26)]
    [InlineData("2026年10月25日の事故", 2026, 10, 25, 2026, 10, 26)]
    [InlineData("2026-09 的重构", 2026, 9, 1, 2026, 10, 1)]
    [InlineData("最近3天", 2026, 11, 15, 2026, 11, 19)]
    [InlineData("past 2 weeks", 2026, 11, 4, 2026, 11, 19)]
    [InlineData("最近有什么进展", 2026, 11, 11, 2026, 11, 19)]
    [InlineData("去年的计划", 2025, 1, 1, 2026, 1, 1)]
    public void Parse_RecognizesTimePhrases(string q, int fy, int fm, int fd, int ty, int tm, int td)
    {
        var w = TemporalQueryParser.Parse(q, Now);
        Assert.NotNull(w);
        Assert.Equal(D(fy, fm, fd), w!.Value.From);
        Assert.Equal(D(ty, tm, td), w.Value.To);
    }

    [Theory]
    [InlineData("怎么配置数据库连接")]
    [InlineData("refactor the memory service")]
    [InlineData("port 5000 and 2026 errors")]   // bare numbers/years alone are not a window
    [InlineData("")]
    public void Parse_ReturnsNullWithoutTimeReference(string q) => Assert.Null(TemporalQueryParser.Parse(q, Now));

    [Fact]
    public void Parse_InvalidCalendarDate_Ignored() => Assert.Null(TemporalQueryParser.Parse("2026-02-30", Now));

    [Theory]
    [InlineData("2026-11-03", true)]
    [InlineData("2026-11", true)]
    [InlineData("null", false)]
    [InlineData("unknown", false)]
    [InlineData(null, false)]
    [InlineData("1970-01-01", false)]
    public void ParseLooseDate_HandlesLlmOutput(string? s, bool ok) => Assert.Equal(ok, TemporalQueryParser.ParseLooseDate(s) != null);

    [Fact]
    public void SanitizeOccurredAt_DropsFutureDates()
    {
        Assert.Null(MemoryConsolidationService.SanitizeOccurredAt(Now.AddDays(5), Now));
        Assert.Equal(D(2026, 11, 1), MemoryConsolidationService.SanitizeOccurredAt(D(2026, 11, 1), Now));
    }

    [Theory]
    [InlineData("preference", "preference")]
    [InlineData("Event", "experience")]
    [InlineData("fact", "world")]
    [InlineData("garbage", null)]
    [InlineData(null, null)]
    public void NormalizeFactType_MapsSynonyms(string? input, string? expected) =>
        Assert.Equal(expected, MemoryPromptFormatter.NormalizeFactType(input));

    [Fact]
    public void Prefix_ShowsEventDateTypeAndEvidence()
    {
        var m = new LongTermMemory { CreatedAt = D(2026, 11, 10), OccurredAt = D(2026, 11, 3), FactType = "preference", EvidenceCount = 3 };
        Assert.Equal("[2026-11-03 · preference · ×3] ", MemoryPromptFormatter.Prefix(m));

        var legacy = new LongTermMemory { CreatedAt = D(2026, 7, 5) };
        Assert.Equal("[2026-07-05] ", MemoryPromptFormatter.Prefix(legacy)); // world/null type and ×1 are omitted
    }

    [Fact]
    public void RefinedScore_EvidenceBoostsOnlyRelevantMemories()
    {
        LongTermMemory Mem(int ev) => new() { Content = "deploy uses systemd unit aichatapp", Tags = "deploy", EvidenceCount = ev };
        Assert.True(MemorySearchService.CalculateRefinedScore(Mem(4), "deploy steps") > MemorySearchService.CalculateRefinedScore(Mem(1), "deploy steps"));
        Assert.Equal(0, MemorySearchService.CalculateRefinedScore(Mem(4), "xyz uvw")); // off-topic stays at 0
    }

    [Fact]
    public void FuseKeywordTemporal_PromotesItemsInBothChannels()
    {
        var a = new LongTermMemory { Id = 1 }; var b = new LongTermMemory { Id = 2 }; var c = new LongTermMemory { Id = 3 };
        var fused = MemorySearchService.FuseKeywordTemporal(new() { a, b }, new() { b, c }, 3);
        Assert.Equal(2, fused[0].Id);
        Assert.Equal(3, fused.Count);
        Assert.Equal(new[] { 1, 2 }, MemorySearchService.FuseKeywordTemporal(new() { a, b }, new(), 5).Select(m => m.Id));
    }

    [Fact]
    public void ExtractionPrompt_CarriesTodayAndSchema()
    {
        var p = MemoryConsolidationService.BuildExtractionPrompt("User: hi", Now);
        Assert.Contains("2026-11-18", p);
        Assert.Contains("\"occurredAt\"", p);
        Assert.Contains("preference", p);
    }
}
