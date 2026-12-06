using TwitchAutoTitler.Core;
using Xunit;

namespace TwitchAutoTitler.Tests;

public sealed class StatusTextTests
{
    private static readonly DateTimeOffset Start = new(2026, 9, 16, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ConnectedSessionIncludesLoginAndMessage()
    {
        var text = StatusText.ForSession("streamer", true, "Connected as streamer.");

        Assert.Equal("Connected as streamer.", text);
    }

    [Fact]
    public void DisconnectedSessionStatesDisconnected()
    {
        var text = StatusText.ForSession(null, false, "Connect your Twitch account in Settings to get started.");

        Assert.Equal("Not connected to Twitch. Connect your Twitch account in Settings to get started.", text);
    }

    [Fact]
    public void TickWithoutUpdateShowsDecisionOnly()
    {
        var tick = RuntimeTickResult.FromEvaluation(new DecisionEvaluation(
            new CategoryDecision(
                DecisionKind.Blocked, DecisionReason.ObsNotStreaming, Start,
                null, null, null, null, "OBS is not streaming."),
            DecisionState.Empty,
            Array.Empty<CandidatePreview>()));

        var text = StatusText.ForTick(tick);

        Assert.Equal("OBS is not streaming.", text);
    }

    [Fact]
    public void TickWithUpdateAppendsOutcome()
    {
        var tick = new RuntimeTickResult(
            new DecisionEvaluation(
                new CategoryDecision(
                    DecisionKind.RecommendChange, DecisionReason.Foreground, Start,
                    "1", "Category 1", "game-a.exe", Start,
                    "The selected mapped game is stable."),
                DecisionState.Empty,
                Array.Empty<CandidatePreview>()),
            new UpdateResult(
                UpdateOutcome.Confirmed, "1", "1", 1,
                "The category update was confirmed by reading back the channel state."),
            DecisionState.Empty,
            "confirmed");

        var text = StatusText.ForTick(tick);

        Assert.Contains("The selected mapped game is stable.", text);
        Assert.Contains("The category update was confirmed by reading back", text);
    }

    [Fact]
    public void TwitchObservationStatesAreDistinct()
    {
        var notConnected = StatusText.ForTwitchObservation(
            new TwitchObservation(Start, false, false, false, null, null));
        var unauthorized = StatusText.ForTwitchObservation(
            new TwitchObservation(Start, true, false, false, null, null));
        var offline = StatusText.ForTwitchObservation(
            new TwitchObservation(Start, true, true, false, "1", "Category 1"));
        var live = StatusText.ForTwitchObservation(
            new TwitchObservation(Start, true, true, true, "2", "Category 2"));

        Assert.Equal("Twitch isn't connected.", notConnected);
        Assert.Equal("Sign in to Twitch again.", unauthorized);
        Assert.Equal("Your Twitch channel is offline. Current category: Category 1.", offline);
        Assert.Equal("Your Twitch channel is live. Current category: Category 2.", live);
    }

    [Fact]
    public void TickStatusIncludesProviderCategoryHoldAndPinState()
    {
        var evaluation = new DecisionEvaluation(
            new CategoryDecision(DecisionKind.Blocked, DecisionReason.ManualHold, Start,
                "2", "Category 2", "game-b.exe", Start.AddSeconds(15), "Manual hold."),
            DecisionState.Empty with { ManualHold = true },
            Array.Empty<CandidatePreview>());
        var tick = new RuntimeTickResult(
            evaluation,
            null,
            evaluation.NextState,
            "blocked",
            Obs: new ObsObservation(Start, true, true, false, "Program", null, Array.Empty<ObsSceneObservation>()),
            Twitch: new TwitchObservation(Start, true, true, true, "1", "Category 1"),
            IsPinned: true,
            LastUpdate: new UpdateResult(UpdateOutcome.Confirmed, "1", "1", 1, "readback confirmed"));

        var text = StatusText.ForTick(tick);

        Assert.Contains("Your Twitch channel is live", text);
        Assert.Contains("OBS is connected; streaming", text);
        Assert.Contains("Current category: Category 1. Next category: Category 2", text);
        Assert.Contains("Category changes are paused because the Twitch category changed manually", text);
        Assert.Contains("The pinned category lasts until OBS closes", text);
        Assert.Contains("readback confirmed", text);
    }
}
