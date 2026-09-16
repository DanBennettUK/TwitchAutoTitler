using TwitchAutoTitler.Core;
using Xunit;

namespace TwitchAutoTitler.Tests;

public sealed class TwitchObservationAdapterTests
{
    private static readonly DateTimeOffset Start = new(2026, 9, 16, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task SuccessfulReadProducesConnectedAuthorizedObservation()
    {
        var reader = new FakeReader
        {
            Channel = new TwitchChannel("42", "streamer", "Streamer", "509658", "PUBG", "Title", "en", 0, null),
            Live = new TwitchLiveStream("s1", "42", "509658", "PUBG", "live", "T", 10, Start, "en")
        };
        var adapter = new TwitchObservationAdapter(reader, () => "token", () => "42");

        var observation = await adapter.ObserveAsync(Start);

        Assert.True(observation.IsConnected);
        Assert.True(observation.IsAuthorized);
        Assert.True(observation.IsLive);
        Assert.Equal("509658", observation.CurrentCategoryId);
        Assert.Equal("PUBG", observation.CurrentCategoryName);
        Assert.Equal(1, reader.ChannelReads);
        Assert.Equal(1, reader.LiveReads);
    }

    [Fact]
    public async Task OfflineChannelReportsNotLive()
    {
        var reader = new FakeReader
        {
            Channel = new TwitchChannel("42", "streamer", "Streamer", "509658", "PUBG", "Title", "en", 0, null)
        };
        var adapter = new TwitchObservationAdapter(reader, () => "token", () => "42");

        var observation = await adapter.ObserveAsync(Start);

        Assert.False(observation.IsLive);
    }

    [Fact]
    public async Task UnauthorizedReadReportsReconnectRequired()
    {
        var reader = new FakeReader { ThrowUnauthorized = true };
        var adapter = new TwitchObservationAdapter(reader, () => "token", () => "42");

        var observation = await adapter.ObserveAsync(Start);

        Assert.True(observation.IsConnected);
        Assert.False(observation.IsAuthorized);
        Assert.False(observation.IsLive);
    }

    [Fact]
    public async Task TransportFailureDegradesToCachedObservation()
    {
        var reader = new FakeReader
        {
            Channel = new TwitchChannel("42", "streamer", "Streamer", "509658", "PUBG", "Title", "en", 0, null)
        };
        var adapter = new TwitchObservationAdapter(reader, () => "token", () => "42");
        var good = await adapter.ObserveAsync(Start);

        reader.ThrowTransport = true;
        var degraded = await adapter.ObserveAsync(Start.AddSeconds(30));

        Assert.Equal(good, degraded);
        Assert.Equal("509658", degraded.CurrentCategoryId);
    }

    [Fact]
    public async Task FailureWithoutCacheReportsDisconnected()
    {
        var reader = new FakeReader { ThrowTransport = true };
        var adapter = new TwitchObservationAdapter(reader, () => "token", () => "42");

        var observation = await adapter.ObserveAsync(Start);

        Assert.False(observation.IsConnected);
        Assert.False(observation.IsAuthorized);
        Assert.Null(observation.CurrentCategoryId);
    }

    private sealed class FakeReader : ITwitchApiReader
    {
        public TwitchChannel? Channel { get; init; }

        public TwitchLiveStream? Live { get; init; }

        public bool ThrowUnauthorized { get; init; }

        public bool ThrowTransport { get; set; }

        public int ChannelReads { get; private set; }

        public int LiveReads { get; private set; }

        public Task<TwitchChannel?> GetChannelAsync(
            string accessToken, string broadcasterId, CancellationToken cancellationToken = default)
        {
            ChannelReads++;
            if (ThrowUnauthorized)
            {
                throw new TwitchHttpException(401, null, null);
            }

            if (ThrowTransport)
            {
                throw new TwitchTransportException("simulated outage", new HttpRequestException());
            }

            return Task.FromResult(Channel);
        }

        public Task<TwitchLiveStream?> GetLiveStreamAsync(
            string accessToken, string broadcasterId, CancellationToken cancellationToken = default)
        {
            LiveReads++;
            if (ThrowUnauthorized)
            {
                throw new TwitchHttpException(401, null, null);
            }

            if (ThrowTransport)
            {
                throw new TwitchTransportException("simulated outage", new HttpRequestException());
            }

            return Task.FromResult(Live);
        }

        public Task<IReadOnlyList<TwitchCategory>> SearchCategoriesAsync(
            string accessToken, string query, int first = 20, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<TwitchCategory>>(Array.Empty<TwitchCategory>());
    }
}
