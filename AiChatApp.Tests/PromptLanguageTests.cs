using System.Text.RegularExpressions;
using AiChatApp.Models;
using AiChatApp.Services;
using Xunit;

namespace AiChatApp.Tests;

/// <summary>Fixed prompt text and structural headings are English; the reply language follows the user.</summary>
public class PromptLanguageTests
{
    private static readonly Regex Cjk = new(@"[\p{IsCJKUnifiedIdeographs}\p{IsHiragana}\p{IsKatakana}\p{IsHangulSyllables}]");

    [Theory]
    [InlineData(AiPromptService.DefaultPersona)]
    [InlineData(AiPromptService.DefaultMemoryInstruction)]
    [InlineData(AiPromptService.HistoryHeading)]
    [InlineData(AiService.DefaultTitleSystemPrompt)]
    [InlineData(ProgressOnlyReplyDetector.ContinuePrompt)]
    public void FixedPrompts_AreEnglish(string text) => Assert.DoesNotMatch(Cjk, text);

    [Fact]
    public void DefaultPersona_IsUnnamed_AndDefersLanguageToUser()
    {
        Assert.DoesNotContain("Hyperion", AiPromptService.DefaultPersona);
        Assert.Contains("language the user writes in", AiPromptService.DefaultPersona);
    }

    [Fact]
    public void FormattedHistory_UsesEnglishHeadings()
    {
        var state = new ConversationCompactionService.SummaryState(1, "Goal: x");
        var (history, _) = ConversationCompactionService.FormatHistory(state,
            new List<Message> { new() { Id = 2, IsAi = true, Content = "好的" } }, "next", 2000);
        Assert.StartsWith("[CONVERSATION SUMMARY]:", history);
        Assert.Contains("[CONVERSATION HISTORY]:", history);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AiChatApp", "pipelines", "policies", "completion.md"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    /// <summary>Every markdown file that agents read as instructions: agent docs, policies, stage prompts and bundled skills.</summary>
    public static IEnumerable<object[]> PromptMarkdownFiles()
    {
        var root = RepoRoot();
        var files = new List<string>
        {
            Path.Combine(root, "AGENTS.md"),
            Path.Combine(root, "AGENT.md"),
            Path.Combine(root, "CLAUDE.md"),
            Path.Combine(root, "GEMINI.md"),
        };
        files.AddRange(Directory.GetFiles(Path.Combine(root, "AiChatApp", "pipelines"), "*.md", SearchOption.AllDirectories));
        files.AddRange(Directory.GetFiles(Path.Combine(root, "AiChatApp", "AgentSkills"), "SKILL.md", SearchOption.AllDirectories));
        return files.Select(f => new object[] { Path.GetRelativePath(root, f) });
    }

    [Theory]
    [MemberData(nameof(PromptMarkdownFiles))]
    public void PromptMarkdown_IsEnglish(string relativePath)
    {
        var text = File.ReadAllText(Path.Combine(RepoRoot(), relativePath));
        var match = Cjk.Match(text);
        Assert.False(match.Success, $"{relativePath} contains CJK text near: {(match.Success ? text.Substring(Math.Max(0, match.Index - 20), Math.Min(60, text.Length - Math.Max(0, match.Index - 20))) : "")}");
    }
}
