using AiChatApp.Services.Infrastructure;
using Xunit;

namespace AiChatApp.Tests;

public class InFlightChatRegistryTests
{
    [Fact]
    public async Task ReplayedRequest_AttachesToInFlightGeneration_AndReceivesAllFrames()
    {
        var reg = new InFlightChatRegistry(TimeSpan.FromMinutes(2));
        var key = InFlightChatRegistry.BuildKey(1, "req-1", "515", "所有都做，开始吧。", "");
        Assert.True(reg.TryBegin(key, out var owner));
        owner.SessionId = 515;
        owner.Append("data: a\n\n");

        Assert.False(reg.TryBegin(key, out var dup));
        Assert.Same(owner, dup);
        Assert.Equal(515, dup.SessionId);

        var replay = Task.Run(async () => {
            var got = new List<string>();
            await foreach (var f in dup.ReplayAsync()) got.Add(f);
            return got;
        });
        await Task.Delay(50);
        owner.Append("data: b\n\n");
        reg.Complete(key, owner);

        var frames = await replay.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { "data: a\n\n", "data: b\n\n" }, frames);
    }

    [Fact]
    public void CompletedWithRequestId_IsRetained_SoLateReplayGetsResult()
    {
        var reg = new InFlightChatRegistry(TimeSpan.FromMinutes(2));
        var key = InFlightChatRegistry.BuildKey(1, "req-1", "515", "x", "");
        reg.TryBegin(key, out var owner);
        reg.Complete(key, owner, retain: true);
        Assert.False(reg.TryBegin(key, out _));
    }

    [Fact]
    public void NewSubmitOfSameText_HasNewRequestId_AndRunsAgain()
    {
        var reg = new InFlightChatRegistry(TimeSpan.FromMinutes(2));
        var k1 = InFlightChatRegistry.BuildKey(1, "req-1", "515", "提交推送", "");
        var k2 = InFlightChatRegistry.BuildKey(1, "req-2", "515", "提交推送", "");
        reg.TryBegin(k1, out var e1);
        reg.Complete(k1, e1);
        Assert.True(reg.TryBegin(k2, out _));
    }

    [Fact]
    public void LegacyClientWithoutRequestId_DedupesOnlyWhileInFlight()
    {
        var reg = new InFlightChatRegistry(TimeSpan.FromMinutes(2));
        var key = InFlightChatRegistry.BuildKey(1, null, "515", "提交推送", "");
        Assert.True(reg.TryBegin(key, out var e1));
        Assert.False(reg.TryBegin(key, out _));
        reg.Complete(key, e1, retain: false);
        Assert.True(reg.TryBegin(key, out _));
    }

    [Fact]
    public void Abandon_AllowsImmediateRetry()
    {
        var reg = new InFlightChatRegistry(TimeSpan.FromMinutes(2));
        var key = InFlightChatRegistry.BuildKey(1, "req-1", "", "x", "");
        reg.TryBegin(key, out var e1);
        reg.Abandon(key, e1);
        Assert.True(reg.TryBegin(key, out _));
    }
}
