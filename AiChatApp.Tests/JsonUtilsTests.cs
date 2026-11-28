using AiChatApp.Services.Infrastructure;

namespace AiChatApp.Tests;

public class JsonUtilsTests
{
    [Fact]
    public void ExtractAllJsonObjects_SingleObject_ReturnsIt()
    {
        var input = """{"key": "value", "nested": {"a": 1}}""";
        var result = JsonUtils.ExtractAllJsonObjects(input);
        Assert.Single(result);
        Assert.Contains("\"key\"", result[0]);
    }

    [Fact]
    public void ExtractAllJsonObjects_MixedText_ReturnsOnlyJson()
    {
        var input = "Here is some text\n{\"name\": \"test\"}\nAnd more text";
        var result = JsonUtils.ExtractAllJsonObjects(input);
        Assert.Single(result);
        Assert.Contains("\"name\"", result[0]);
    }

    [Fact]
    public void ExtractAllJsonObjects_MultipleJsonObjects_ReturnsAll()
    {
        var input = """{"a": 1} some text {"b": 2}""";
        var result = JsonUtils.ExtractAllJsonObjects(input);
        Assert.Equal(2, result.Count);
    }

    [Fact]
    public void ExtractAllJsonObjects_EmptyInput_ReturnsEmpty()
    {
        var result = JsonUtils.ExtractAllJsonObjects("");
        Assert.Empty(result);
    }

    [Fact]
    public void ExtractAllJsonObjects_NestedJson_ExtractsOutermost()
    {
        var input = """{"outer": {"inner": "value"}}""";
        var result = JsonUtils.ExtractAllJsonObjects(input);
        Assert.Single(result);
        Assert.Contains("\"outer\"", result[0]);
    }

    [Fact]
    public void ExtractJson_ValidJson_ReturnsJson()
    {
        var input = """{"key": "value"}""";
        var result = JsonUtils.ExtractJson(input);
        Assert.NotNull(result);
        Assert.Contains("key", result!);
    }

    [Fact]
    public void ExtractJson_NoJson_ReturnsEmptyOrNull()
    {
        var result = JsonUtils.ExtractJson("no json here");
        // ExtractJson may return "{}" or null for non-JSON input depending on implementation
        // Both behaviors are acceptable
        Assert.True(result == null || result == "{}");
    }
}
