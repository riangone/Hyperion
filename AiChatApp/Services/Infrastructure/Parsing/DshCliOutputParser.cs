using System.Text.Json;

namespace AiChatApp.Services.Infrastructure.Parsing;

/// <summary>
/// dsh（--profile headless --json）のイベント列を解析する。
/// 実測したイベント: <c>session</c> / <c>status</c>（turn_start | step_start | step_end | turn_end）/
/// <c>text</c> / <c>tool_call</c> / <c>tool_result</c> / <c>thinking</c> / <c>final</c>。
/// <para>
/// <b>final.text は「このターンの最終テキスト全体」の再送</b>であり、ストリーミング中に流れた
/// <c>text</c> イベントの連結と同じ内容になる（実測で完全一致）。そのまま追記すると出力が
/// 「T + T」に二重化する（2026-11-19: 保存されたアシスタントメッセージの本文が丸ごと2回繰り返された事故）。
/// </para>
/// <para>
/// もう一つ、<c>final</c> は <c>reason.error.message</c> を持ち、BaseCliOutputParser がそれを
/// 「[Error: ...]」テキストとして読み取ってしまう。成功時は何も返さず、失敗時は
/// <c>turn_end</c> で既に表面化したエラーを重複させないようにする。
/// </para>
/// </summary>
public class DshCliOutputParser : BaseCliOutputParser
{
    public override bool CanHandle(string provider) =>
        provider.Equals("dsh", StringComparison.OrdinalIgnoreCase) ||
        provider.Equals("deepseek-dsh", StringComparison.OrdinalIgnoreCase);

    public override CliParseResult Parse(JsonElement root, bool isIncremental)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return base.Parse(root, isIncremental);

        // final は Base の汎用フィールド読み取り（error → "[Error: ...]" 等）をしない。単独で処理する。
        if (TryGetType(root) == "final")
            return ParseFinal(root, isIncremental);

        var result = base.Parse(root, isIncremental);
        string? content = result.Text;
        bool foundSomething = result.FoundSomething;
        int? pt = result.PromptTokens;
        int? ct = result.CompletionTokens;
        int? tt = result.TotalTokens;

        switch (TryGetType(root))
        {
            case "text":
                if (TryGetText(root, out var txt) && !string.IsNullOrEmpty(txt))
                {
                    content = (content ?? "") + txt;
                    foundSomething = true;
                }
                break;

            case "thinking":
                if (TryGetText(root, out var thinkTxt) && !string.IsNullOrWhiteSpace(thinkTxt))
                {
                    content = (content ?? "") + "> [Thinking]\n> " + thinkTxt.TrimEnd().Replace("\n", "\n> ") + "\n\n";
                }
                foundSomething = true;
                break;

            case "status":
                foundSomething = true;
                if (root.TryGetProperty("usage", out var uEl) && uEl.ValueKind == JsonValueKind.Object)
                {
                    if (TryGetNumberProperty(uEl, "inputTokens", out var it)) pt = it;
                    if (TryGetNumberProperty(uEl, "outputTokens", out var ot)) ct = ot;
                    if (TryGetNumberProperty(uEl, "totalTokens", out var tot)) tt = tot;
                }
                // turn_end は final より先に届く。テキストが無ければ失敗理由を表面化させる。
                if (TryGetReasonKind(root) is "error" or "failed" && string.IsNullOrEmpty(content)
                    && TryGetErrorMessage(root) is { Length: > 0 } turnErr)
                {
                    content = $"[Error: {turnErr}]";
                }
                break;

            case "session" or "tool_call" or "tool_result":
                foundSomething = true;
                break;
        }

        return result with
        {
            Text = content,
            PromptTokens = pt,
            CompletionTokens = ct,
            TotalTokens = tt,
            FoundSomething = foundSomething
        };
    }

    private CliParseResult ParseFinal(JsonElement root, bool isIncremental)
    {
        var errorKind = TryGetReasonKind(root) is "error" or "failed";
        var errorMsg = TryGetErrorMessage(root);

        if (errorKind)
        {
            // turn_end で既に "[Error: ...]" を出している場合は追記しない（二重エラー表示の防止）。
            // 以前のイベントが一切無かった場合のみここで失敗理由を返す。
            return new CliParseResult(
                string.IsNullOrEmpty(errorMsg) ? null : $"[Error: {errorMsg}]",
                null, null, null, null, errorMsg, FoundSomething: true);
        }

        // 成功時: final.text は既にストリーミングされた本文のコピーなので流さない。
        return new CliParseResult(null, null, null, null, null, null, FoundSomething: true);
    }

    private static string? TryGetType(JsonElement root) =>
        root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;

    private static bool TryGetText(JsonElement root, out string? text)
    {
        text = root.TryGetProperty("text", out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;
        return text != null;
    }

    private static string? TryGetReasonKind(JsonElement root) =>
        root.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.Object &&
        r.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;

    private static string? TryGetErrorMessage(JsonElement root)
    {
        if (!root.TryGetProperty("error", out var e) &&
            !(root.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.Object && r.TryGetProperty("error", out e)))
            return null;
        if (e.ValueKind == JsonValueKind.String) return e.GetString();
        if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String) return m.GetString();
        return null;
    }
}
