using System.Text.Json;

namespace AiChatApp.Services.Infrastructure.Parsing;

public class ClaudeCliOutputParser : BaseCliOutputParser
{
    public override bool CanHandle(string provider) =>
        provider.Equals("claude", StringComparison.OrdinalIgnoreCase) ||
        provider.Equals("claudecode", StringComparison.OrdinalIgnoreCase);

    public override CliParseResult Parse(JsonElement root, bool isIncremental)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return base.Parse(root, isIncremental);

        var result = base.Parse(root, isIncremental);
        string? content = result.Text;
        bool foundSomething = result.FoundSomething;

        if (root.TryGetProperty("type", out var typeProp))
        {
            var t = typeProp.GetString();
            if (t == "content_block_delta" || t == "text_delta")
            {
                if (root.TryGetProperty("delta", out var deltaProp) && deltaProp.ValueKind == JsonValueKind.Object &&
                    deltaProp.TryGetProperty("text", out var deltaTextProp))
                {
                    var deltaText = deltaTextProp.GetString();
                    if (!string.IsNullOrEmpty(deltaText))
                    {
                        content = (content ?? "") + deltaText;
                        foundSomething = true;
                    }
                }
            }
            else if (t == "message" && root.TryGetProperty("content", out var mMsg) && mMsg.ValueKind == JsonValueKind.String &&
                     (!root.TryGetProperty("role", out var roleProp) || roleProp.GetString() != "user"))
            {
                content = (content ?? "") + mMsg.GetString();
                foundSomething = true;
            }
            else if (t == "assistant" && root.TryGetProperty("message", out var msgEl) && msgEl.ValueKind == JsonValueKind.Object &&
                     msgEl.TryGetProperty("content", out var blocksEl) && blocksEl.ValueKind == JsonValueKind.Array)
            {
                // stream-json: {"type":"assistant","message":{"content":[{"type":"text","text":"..."}]}}
                foreach (var block in blocksEl.EnumerateArray())
                {
                    if (block.ValueKind == JsonValueKind.Object && block.TryGetProperty("type", out var bt) && bt.GetString() == "text" &&
                        block.TryGetProperty("text", out var btEl))
                    {
                        var s = btEl.GetString();
                        if (!string.IsNullOrEmpty(s))
                        {
                            content = (content ?? "") + s;
                            foundSomething = true;
                        }
                    }
                }
            }
            else if (t == "result" && root.TryGetProperty("result", out var resEl) &&
                     resEl.ValueKind == JsonValueKind.String)
            {
                // --output-format json final object: "result" holds the complete answer,
                // so it replaces any per-event text rather than appending to it.
                var s = resEl.GetString();
                if (!string.IsNullOrEmpty(s))
                {
                    content = s;
                    foundSomething = true;
                }
            }
        }

        return result with { Text = content, FoundSomething = foundSomething };
    }
}
