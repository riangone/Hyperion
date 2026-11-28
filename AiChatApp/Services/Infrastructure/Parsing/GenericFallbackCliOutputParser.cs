using System.Text.Json;

namespace AiChatApp.Services.Infrastructure.Parsing;

public class GenericFallbackCliOutputParser : BaseCliOutputParser
{
    public override bool CanHandle(string provider) => false; // Only used as fallback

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
            if (t == "text" && root.TryGetProperty("part", out var op) && op.ValueKind == JsonValueKind.Object && op.TryGetProperty("text", out var otText) && otText.ValueKind == JsonValueKind.String)
            {
                content = (content ?? "") + otText.GetString();
                foundSomething = true;
            }
            else if (t == "assistant.message" && root.TryGetProperty("content", out var amc) && amc.ValueKind == JsonValueKind.String)
            {
                content = (content ?? "") + amc.GetString();
                foundSomething = true;
            }
            else if (t == "message" && root.TryGetProperty("content", out var mMsg) && mMsg.ValueKind == JsonValueKind.String &&
                     (!root.TryGetProperty("role", out var roleProp) || roleProp.GetString() != "user"))
            {
                content = (content ?? "") + mMsg.GetString();
                foundSomething = true;
            }
            else if (t == "assistant.message_delta" && root.TryGetProperty("data", out var dd) && dd.ValueKind == JsonValueKind.Object && dd.TryGetProperty("deltaContent", out var dc) && dc.ValueKind == JsonValueKind.String)
            {
                content = (content ?? "") + dc.GetString();
                foundSomething = true;
            }
            else if (t == "result" && root.TryGetProperty("result", out var rc) && rc.ValueKind == JsonValueKind.String)
            {
                content = rc.GetString();
                foundSomething = true;
            }
            else if (t == "item.completed" && root.TryGetProperty("item", out var itemProp) && itemProp.ValueKind == JsonValueKind.Object &&
                     itemProp.TryGetProperty("text", out var itemText) && itemText.ValueKind == JsonValueKind.String)
            {
                content = (content ?? "") + itemText.GetString();
                foundSomething = true;
            }
            else if (t is "step_start" or "step_finish" or "step-start" or "step-finish" or "tool" or
                      "tool_use" or "tool-invocation" or "patch" or "snapshot" or "reasoning" or
                      "session.updated" or "session.tools_updated")
            {
                foundSomething = true;
            }
        }

        if (string.IsNullOrEmpty(content))
        {
            if (root.TryGetProperty("response", out var res) && res.ValueKind == JsonValueKind.String) { content = (content ?? "") + res.GetString(); foundSomething = true; }
            else if (root.TryGetProperty("content", out var res3) && res3.ValueKind == JsonValueKind.String) { content = (content ?? "") + res3.GetString(); foundSomething = true; }
            else if (root.TryGetProperty("text", out var res4) && res4.ValueKind == JsonValueKind.String) { content = (content ?? "") + res4.GetString(); foundSomething = true; }
            else if (root.TryGetProperty("data", out var dataProp) && dataProp.ValueKind == JsonValueKind.Object && dataProp.TryGetProperty("content", out var dataContent) && dataContent.ValueKind == JsonValueKind.String) { content = (content ?? "") + dataContent.GetString(); foundSomething = true; }
            else if (root.TryGetProperty("message", out var msgProp) && msgProp.ValueKind == JsonValueKind.Object && msgProp.TryGetProperty("content", out var msgContent) && msgContent.ValueKind == JsonValueKind.String) { content = (content ?? "") + msgContent.GetString(); foundSomething = true; }
        }

        return result with { Text = content, FoundSomething = foundSomething };
    }
}
