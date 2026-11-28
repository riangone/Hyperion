using AiChatApp.Services;

namespace AiChatApp.Tests;

public class AiPromptServiceTests
{
    [Fact]
    public void TruncateSemantic_ShortText_ReturnsAsIs()
    {
        var input = "Short sentence.";
        Assert.Equal(input, AiPromptService.TruncateSemantic(input, 50));
    }

    [Fact]
    public void TruncateSemantic_BreaksAtSentenceEnd_WhenNearLimit()
    {
        var input = "First sentence. Second sentence with detail. Third sentence.";
        // maxChars around 45 should capture up to "Second sentence with detail."
        var truncated = AiPromptService.TruncateSemantic(input, 48);
        Assert.Equal("First sentence. Second sentence with detail.", truncated);
    }

    [Fact]
    public void TruncateSemantic_ChinesePunctuation_BreaksCleanly()
    {
        var input = "第一句话说明背景。第二句话详细阐述设计原则与方案。第三句话是补充结论。";
        var truncated = AiPromptService.TruncateSemantic(input, 30);
        Assert.Equal("第一句话说明背景。第二句话详细阐述设计原则与方案。", truncated);
    }

    [Fact]
    public void TruncateSemantic_NoPunctuation_FallsBackToEllipsis()
    {
        var input = "abcdefghijklmnopqrstuvwxyz0123456789";
        var truncated = AiPromptService.TruncateSemantic(input, 20);
        Assert.StartsWith("abcdefghijklmnopqrst", truncated);
        Assert.EndsWith("...", truncated);
    }
}
