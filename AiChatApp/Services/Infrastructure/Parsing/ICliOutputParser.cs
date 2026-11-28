using System.Text.Json;

namespace AiChatApp.Services.Infrastructure.Parsing;

public record CliParseResult(
    string? Text,
    string? Model,
    int? PromptTokens,
    int? CompletionTokens,
    int? TotalTokens,
    string? Error = null,
    bool FoundSomething = false
);

public interface ICliOutputParser
{
    bool CanHandle(string provider);
    CliParseResult Parse(JsonElement root, bool isIncremental);
}
