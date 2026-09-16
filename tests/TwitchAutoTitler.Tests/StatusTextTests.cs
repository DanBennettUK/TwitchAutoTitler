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

        Assert.Equal("Connected as streamer. Connected as streamer.", text);
    }

    [Fact]
    public void DisconnectedSessionStatesDisconnected()
    {
        var text = StatusText.ForSession(null, false, "No stored Twitch authorization. Sign in to connect.");

        Assert.Equal("Disconnected. No stored Twitch authorization. Sign in to connect.", text);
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

        Assert.Equal("Blocked (ObsNotStreaming): OBS is not streaming.", text);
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

        Assert.Contains("RecommendChange (Foreground)", text);
        Assert.Contains("Update: Confirmed", text);
        Assert.Contains("confirmed by reading back", text);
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

        Assert.Equal("Twitch: not connected.", notConnected);
        Assert.Equal("Twitch: authorization is invalid — sign in again.", unauthorized);
        Assert.Equal("Twitch: channel offline. Current category: Category 1.", offline);
        Assert.Equal("Twitch: live. Current category: Category 2.", live);
    }
}
