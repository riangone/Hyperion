using System.Text.RegularExpressions;

namespace AiChatApp.Services;

/// <summary>
/// Detects a CLI turn that ended with only a progress note ("测试正在运行，稍等片刻", "接下来我会…", "Let me run the tests")
/// instead of a result. CLIs sometimes end their turn while a background command is still running; the app sees a
/// normal exit, so AiService asks once more ("继续，并给出结果") instead of saving the stub as the final answer.
/// </summary>
public static class ProgressOnlyReplyDetector
{
    public const int DefaultMaxChars = 200;
    public const string ContinuePrompt =
        "继续。上一轮你只给了进度说明就结束了。请把刚才的工作做完（需要的话重新执行命令并等待它结束），然后直接给出最终结果。";

    private static readonly Regex ProgressPattern = new(
        // zh
        @"稍等|稍候|请等待|等待.{0,12}(完成|结束|结果)|正在(运行|执行|处理|构建|编译|测试|等待|检查|部署|安装|下载|生成|分析)|(运行|执行|测试|构建|编译)中|" +
        @"接下来(我)?(会|将|要|再)|我(先|会|将|这就|马上|现在)(去)?(运行|执行|检查|查看|跑|等待|开始|确认)|完成后(再)?(告诉|通知|汇报|回复|继续)|" +
        // ja
        @"お待ちください|少々お待ち|実行中|待機中|(これから|今から|次に).{0,20}(します|いたします|しましょう)|完了(したら|次第)|" +
        // ko
        @"잠시만|잠시 기다|실행 중|진행 중|" +
        // en
        @"please wait|hold on|in progress|\b(is|are) (still )?running\b|\bI('ll| will) (now )?(run|check|wait|start|proceed|continue|look)\b|" +
        @"\blet me (now )?(run|check|wait|start|look)\b|\bwill (report|update|get) back\b|\bonce (it|this|that|the \w+) (finishes|completes|is done)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200));

    /// <summary>The app's own provider-fallback banner ("> ⚡ `x` 调用失败…") is not part of the model's reply.</summary>
    private static readonly Regex FallbackBanner = new(@"^>\s*⚡.*$", RegexOptions.Multiline | RegexOptions.Compiled);

    public static bool IsProgressOnly(string? reply, int maxChars = DefaultMaxChars)
    {
        if (string.IsNullOrWhiteSpace(reply)) return false; // empty replies are handled as errors elsewhere
        var text = FallbackBanner.Replace(reply, "").Trim();
        if (text.Length == 0 || text.Length > maxChars) return false;
        if (text.StartsWith("[Error", StringComparison.Ordinal) || text.StartsWith("⚠️", StringComparison.Ordinal)) return false;
        if (text.Contains("```", StringComparison.Ordinal) || text.Contains("<tool_call>", StringComparison.Ordinal)) return false;
        // A question back to the user ("要从 P1 开始吗？") is a legitimate end of turn.
        var last = text[^1];
        if (last is '?' or '？') return false;
        try { return ProgressPattern.IsMatch(text); }
        catch (RegexMatchTimeoutException) { return false; }
    }
}
