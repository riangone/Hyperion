using System.Text;
using System.Text.Json;

namespace AiChatApp.Services.Infrastructure.Parsing;

public class GeminiCliOutputParser : BaseCliOutputParser
{
    public override bool CanHandle(string provider) =>
        provider.Equals("gemini", StringComparison.OrdinalIgnoreCase) ||
        provider.Equals("antigravity", StringComparison.OrdinalIgnoreCase);

    public override CliParseResult Parse(JsonElement root, bool isIncremental)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return base.Parse(root, isIncremental);

        var result = base.Parse(root, isIncremental);
        string? content = result.Text;
        bool foundSomething = result.FoundSomething;

        // Gemini API native format: candidates[0].content.parts[*].text
        if (root.TryGetProperty("candidates", out var candidatesEl) &&
            candidatesEl.ValueKind == JsonValueKind.Array && candidatesEl.GetArrayLength() > 0)
        {
            var firstCandidate = candidatesEl[0];
            if (firstCandidate.ValueKind == JsonValueKind.Object && firstCandidate.TryGetProperty("content", out var candidateContent) &&
                candidateContent.TryGetProperty("parts", out var partsEl) &&
                partsEl.ValueKind == JsonValueKind.Array)
            {
                var sb = new StringBuilder();
                foreach (var part in partsEl.EnumerateArray())
                {
                    if (part.ValueKind == JsonValueKind.Object && part.TryGetProperty("text", out var partText) && partText.ValueKind == JsonValueKind.String)
                    {
                        var txt = partText.GetString();
                        if (!string.IsNullOrEmpty(txt)) sb.Append(txt);
                    }
                }
                if (sb.Length > 0)
                {
                    content = (content ?? "") + sb.ToString();
                    foundSomething = true;
                }
            }
        }

        return result with { Text = content, FoundSomething = foundSomething };
    }
}
