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

    [Fact]
    public async Task ForcedFreshObservationBypassesWarmCacheAndSeesOfflineChannel()
    {
        var reader = new FakeReader
        {
            Channel = new TwitchChannel("42", "streamer", "Streamer", "509658", "PUBG", "Title", "en", 0, null),
            Live = new TwitchLiveStream("s1", "42", "509658", "PUBG", "live", "T", 10, Start, "en")
        };
        var adapter = new TwitchObservationAdapter(reader, () => "token", () => "42");
        var cached = await adapter.ObserveAsync(Start);
        reader.Live = null;

        var fresh = await adapter.ObserveFreshAsync(Start.AddSeconds(2));

        Assert.True(cached.IsLive);
        Assert.False(fresh.IsLive);
        Assert.Equal(2, reader.ChannelReads);
        Assert.Equal(2, reader.LiveReads);
    }

    [Fact]
    public async Task RecordCategoryDoesNotRenewLiveObservationAge()
    {
        var reader = new FakeReader
        {
            Channel = new TwitchChannel("42", "streamer", "Streamer", "509658", "PUBG", "Title", "en", 0, null),
            Live = new TwitchLiveStream("s1", "42", "509658", "PUBG", "live", "T", 10, Start, "en")
        };
        var adapter = new TwitchObservationAdapter(reader, () => "token", () => "42");
        await adapter.ObserveAsync(Start);

        adapter.RecordCategory("111", "Confirmed locally");
        var cached = await adapter.ObserveAsync(Start.AddSeconds(29));

        Assert.Equal(Start, cached.ObservedAtUtc);
        Assert.Equal("111", cached.CurrentCategoryId);
        Assert.True(cached.IsLive);
    }

    [Fact]
    public async Task RateLimitBackoffSuppressesPollUntilRetryDeadline()
    {
        var reader = new FakeReader { RateLimited = true };
        var adapter = new TwitchObservationAdapter(reader, () => "token", () => "42");

        var first = await adapter.ObserveAsync(Start);
        var duringBackoff = await adapter.ObserveAsync(Start.AddSeconds(30));
        Assert.False(first.IsConnected);
        Assert.False(duringBackoff.IsConnected);
        Assert.Equal(1, reader.ChannelReads);

        reader.RateLimited = false;
        reader.Channel = new TwitchChannel("42", "streamer", "Streamer", "509658", "PUBG", "Title", "en", 0, null);
        var afterBackoff = await adapter.ObserveAsync(Start.AddSeconds(60));

        Assert.True(afterBackoff.IsConnected);
        Assert.Equal(2, reader.ChannelReads);
    }

    [Fact]
    public async Task OrdinaryPollRefreshesExpiredAuthorizationAndRetriesOnce()
    {
        var accessToken = "expired";
        var refreshCount = 0;
        var reader = new FakeReader
        {
            UnauthorizedAccessToken = "expired",
            Channel = new TwitchChannel("42", "streamer", "Streamer", "509658", "PUBG", "Title", "en", 0, null),
            Live = new TwitchLiveStream("s1", "42", "509658", "PUBG", "live", "T", 10, Start, "en")
        };
        var adapter = new TwitchObservationAdapter(reader, () => accessToken, () => "42",
            refreshAuthorization: _ =>
            {
                refreshCount++;
                accessToken = "fresh";
                return Task.FromResult(true);
            });

        var observation = await adapter.ObserveAsync(Start);

        Assert.True(observation.IsConnected);
        Assert.True(observation.IsAuthorized);
        Assert.True(observation.IsLive);
        Assert.Equal(1, refreshCount);
        Assert.Equal(2, reader.ChannelReads);
        Assert.Equal(1, reader.LiveReads);
    }

    private sealed class FakeReader : ITwitchApiReader
    {
        public TwitchChannel? Channel { get; set; }

        public TwitchLiveStream? Live { get; set; }

        public bool ThrowUnauthorized { get; init; }

        public string? UnauthorizedAccessToken { get; init; }

        public bool ThrowTransport { get; set; }

        public bool RateLimited { get; set; }

        public int ChannelReads { get; private set; }

        public int LiveReads { get; private set; }

        public Task<TwitchChannel?> GetChannelAsync(
            string accessToken, string broadcasterId, CancellationToken cancellationToken = default)
        {
            ChannelReads++;
            if (RateLimited)
            {
                throw new TwitchHttpException(429, "rate_limited", TimeSpan.FromSeconds(60));
            }

            if (ThrowUnauthorized || string.Equals(accessToken, UnauthorizedAccessToken, StringComparison.Ordinal))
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
            if (ThrowUnauthorized || string.Equals(accessToken, UnauthorizedAccessToken, StringComparison.Ordinal))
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
