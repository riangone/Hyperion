using System.Text.Json;
using System.Text.Json.Nodes;
using AiChatApp.Services;
using AiChatApp.Services.Infrastructure.Parsing;

namespace AiChatApp.Tests;

/// <summary>
/// 2026-11-19 事故：助手回复在数据库里被保存成整段文字重复两遍（一条消息出现两个相同回复）。
/// dsh headless 的 --json 事件流在最后一行带 {"type":"final", ... ,"text":"&lt;整段最终文本&gt;"}，
/// 而 {"type":"text"} 事件已经在流里逐段出现过同一段文字。DshCliOutputParser 原先把 final.text
/// 追加到已有内容之后，于是每个回合的输出都变成 "T + T"。
/// </summary>
public class DshCliOutputParserTests
{
    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static string Accumulate(DshCliOutputParser parser, IEnumerable<string> events, ref int pt, ref int ct, ref int tt)
    {
        string? content = null;
        foreach (var evt in events)
        {
            var r = parser.Parse(Parse(evt), isIncremental: false);
            if (r.Text != null) content = (content ?? "") + r.Text;
            if (r.PromptTokens.HasValue) pt += r.PromptTokens.Value;
            if (r.CompletionTokens.HasValue) ct += r.CompletionTokens.Value;
            if (r.TotalTokens.HasValue) tt += r.TotalTokens.Value;
        }
        return content ?? "";
    }

    // 実測した dsh（--profile headless --json）のイベント列そのまま
    private static readonly string[] RealEventStream =
    {
        "{\"type\":\"session\",\"sessionId\":\"session-x\",\"cwd\":\"/tmp\"}",
        "{\"type\":\"status\",\"phase\":\"turn_start\",\"turn\":1}",
        "{\"type\":\"status\",\"phase\":\"step_start\",\"turn\":1,\"step\":1}",
        "{\"type\":\"text\",\"text\":\"hello world。\\nMEMORY: probe=1\"}",
        "{\"type\":\"status\",\"phase\":\"step_end\",\"turn\":1,\"step\":1,\"usage\":{\"inputTokens\":303,\"outputTokens\":9,\"cacheReadTokens\":5248,\"cacheWriteTokens\":0,\"totalTokens\":5560}}",
        "{\"type\":\"status\",\"phase\":\"turn_end\",\"turn\":1,\"reason\":{\"kind\":\"completed\"}}",
        "{\"type\":\"final\",\"sessionId\":\"session-x\",\"reason\":{\"kind\":\"completed\"},\"text\":\"hello world。\\nMEMORY: probe=1\"}"
    };

    [Fact]
    public void FinalEvent_DoesNotDuplicateStreamedText()
    {
        var parser = new DshCliOutputParser();
        int pt = 0, ct = 0, tt = 0;
        var text = Accumulate(parser, RealEventStream, ref pt, ref ct, ref tt);

        Assert.Equal("hello world。\nMEMORY: probe=1", text);
        Assert.Equal(303, pt);
        Assert.Equal(9, ct);
        Assert.Equal(5560, tt);
    }

    [Fact]
    public void CoreCleanup_RepairsMessageAlreadyPersistedTwice()
    {
        const string half = "结论：可以直接实现。\n\n1. 出稿\n2. 复核\n\n本轮未修改任何代码。";
        Assert.Equal(half, AiResponseProcessor.RemoveDoubledResponse(half + half));
        Assert.Equal(half, AiResponseProcessor.RemoveDoubledResponse(half));
    }

    [Fact]
    public void FinalEvent_WithErrorAlreadyReported_IsNotAppended()
    {
        var parser = new DshCliOutputParser();
        int pt = 0, ct = 0, tt = 0;
        const string msg = "llm-deepseek: no API key for provider route \"deepseek-official\"";
        var turnEnd = new JsonObject { ["type"] = "turn_end", ["reason"] = new JsonObject { ["kind"] = "error", ["error"] = new JsonObject { ["message"] = msg } } };
        var final = new JsonObject { ["type"] = "final", ["sessionId"] = "session-x", ["text"] = "", ["reason"] = new JsonObject { ["kind"] = "error", ["error"] = new JsonObject { ["message"] = msg } } };
        var text = Accumulate(parser, new[] { turnEnd.ToJsonString(), final.ToJsonString() }, ref pt, ref ct, ref tt);

        Assert.Equal($"[Error: {msg}]", text);
    }

    [Fact]
    public void ErrorFinal_SurfacesError_WhenNothingElseProduced()
    {
        var parser = new DshCliOutputParser();
        int pt = 0, ct = 0, tt = 0;
        var text = Accumulate(parser, new[]
        {
            "{\"type\":\"session\",\"sessionId\":\"session-x\",\"cwd\":\"/tmp\"}",
            "{\"type\":\"final\",\"sessionId\":\"session-x\",\"reason\":{\"kind\":\"error\",\"error\":{\"message\":\"boom\"}},\"text\":\"\"}"
        }, ref pt, ref ct, ref tt);

        Assert.Equal("[Error: boom]", text);
    }

    [Fact]
    public void RealCapturedOutput_FromDshCli_IsNotDoubled()
    {
        // /tmp/dsh2.out: 実際の dsh（--profile headless --json）から取得した生出力 7 行。
        // 最後の行は {"type":"final", ... "text":"LINE-1 ... \nLINE-2 ... \nLINE-3 ..."} で、
        // text イベントと連結した本文と完全一致する。保存される本文はちょうど1回でなければならない。
        var parser = new DshCliOutputParser();
        string? content = null;
        foreach (var line in RealCapturedOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            using var doc = JsonDocument.Parse(line);
            var r = parser.Parse(doc.RootElement, isIncremental: true);
            if (r.Text != null) content = (content ?? "") + r.Text;
        }

        const string expected = "LINE-1 这是第一行文本，内容不限。\nLINE-2 这是第二行文本，内容同样不限。\nLINE-3 这是第三行文本，三行到此结束。";
        Assert.Equal(expected, content);
    }

    private const string RealCapturedOutput =
        "{\"type\":\"session\",\"sessionId\":\"session-ea5bb390-6f66-4d2e-912d-96be0aa4b7df\",\"cwd\":\"/home/ubuntu/ws/ai-chat-app\"}\n" +
        "{\"type\":\"status\",\"phase\":\"turn_start\",\"turn\":1}\n" +
        "{\"type\":\"status\",\"phase\":\"step_start\",\"turn\":1,\"step\":1}\n" +
        "{\"type\":\"text\",\"text\":\"LINE-1 这是第一行文本，内容不限。\\nLINE-2 这是第二行文本，内容同样不限。\\nLINE-3 这是第三行文本，三行到此结束。\"}\n" +
        "{\"type\":\"status\",\"phase\":\"step_end\",\"turn\":1,\"step\":1,\"usage\":{\"inputTokens\":6837,\"outputTokens\":39,\"cacheReadTokens\":5248,\"cacheWriteTokens\":0,\"totalTokens\":12124}}\n" +
        "{\"type\":\"status\",\"phase\":\"turn_end\",\"turn\":1,\"reason\":{\"kind\":\"completed\"}}\n" +
        "{\"type\":\"final\",\"sessionId\":\"session-ea5bb390-6f66-4d2e-912d-96be0aa4b7df\",\"reason\":{\"kind\":\"completed\"},\"text\":\"LINE-1 这是第一行文本，内容不限。\\nLINE-2 这是第二行文本，内容同样不限。\\nLINE-3 这是第三行文本，三行到此结束。\"}";
}
