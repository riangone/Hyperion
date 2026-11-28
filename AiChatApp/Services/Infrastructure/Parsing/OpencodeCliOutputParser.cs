using System.Text.Json;

namespace AiChatApp.Services.Infrastructure.Parsing;

public class OpencodeCliOutputParser : BaseCliOutputParser
{
    public override bool CanHandle(string provider) =>
        provider.Equals("opencode", StringComparison.OrdinalIgnoreCase);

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
            else if (t is "step_start" or "step_finish" or "step-start" or "step-finish" or "tool" or
                      "tool_use" or "tool-invocation" or "patch" or "snapshot" or "reasoning" or
                      "session.updated" or "session.tools_updated")
            {
                foundSomething = true;
            }
        }

        return result with { Text = content, FoundSomething = foundSomething };
    }
}
