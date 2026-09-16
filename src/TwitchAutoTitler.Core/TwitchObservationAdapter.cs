namespace TwitchAutoTitler.Core;

/// <summary>
/// Builds the engine-facing Twitch observation from live API reads. The last
/// successful read is cached so a failed poll degrades to a stale observation
/// (which blocks writes) instead of a hard failure, and so the engine's
/// staleness gate (MaxProviderAge) governs availability.
/// </summary>
public sealed class TwitchObservationAdapter : ITwitchObservationProvider, ITwitchObservationCache
{
    private static readonly TimeSpan MinimumPollInterval = TimeSpan.FromSeconds(30);
    private readonly ITwitchApiReader _reader;
    private readonly Func<string> _accessToken;
    private readonly Func<string> _broadcasterId;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeProvider _timeProvider;
    private TwitchObservation? _lastObservation;
    private string? _lastBroadcasterId;
    private string? _lastAccessToken;

    public TwitchObservationAdapter(
        ITwitchApiReader reader,
        Func<string> accessToken,
        Func<string> broadcasterId,
        TimeProvider? timeProvider = null)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _accessToken = accessToken ?? throw new ArgumentNullException(nameof(accessToken));
        _broadcasterId = broadcasterId ?? throw new ArgumentNullException(nameof(broadcasterId));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async ValueTask<TwitchObservation> ObserveAsync(
        DateTimeOffset observedAtUtc, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var accessToken = _accessToken();
            var broadcasterId = _broadcasterId();
            if (string.IsNullOrWhiteSpace(accessToken) || string.IsNullOrWhiteSpace(broadcasterId))
            {
                InvalidateCore();
                return new TwitchObservation(
                    observedAtUtc, IsConnected: false, IsAuthorized: false, IsLive: false, null, null);
            }

            if (!string.Equals(_lastBroadcasterId, broadcasterId, StringComparison.Ordinal) ||
                !string.Equals(_lastAccessToken, accessToken, StringComparison.Ordinal))
            {
                InvalidateCore();
                _lastBroadcasterId = broadcasterId;
                _lastAccessToken = accessToken;
            }

            if (_lastObservation is { } recent &&
                observedAtUtc - recent.ObservedAtUtc < MinimumPollInterval)
            {
                return recent;
            }

            TwitchChannel? channel;
            TwitchLiveStream? live = null;
            var readFailed = false;
            try
            {
                channel = await _reader.GetChannelAsync(accessToken, broadcasterId, cancellationToken);
                live = await _reader.GetLiveStreamAsync(accessToken, broadcasterId, cancellationToken);
            }
            catch (TwitchHttpException exception) when (exception.IsUnauthorized || exception.IsForbidden)
            {
                // An invalid authorization is a distinct, non-stale state: the
                // engine must show reconnect-required, not a stale snapshot.
                _lastObservation = new TwitchObservation(
                    observedAtUtc, IsConnected: true, IsAuthorized: false, IsLive: false, null, null);
                return _lastObservation;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                readFailed = true;
                channel = null;
            }

            if (!readFailed && channel is not null)
            {
                _lastObservation = new TwitchObservation(
                    observedAtUtc,
                    IsConnected: true,
                    IsAuthorized: true,
                    IsLive: live is not null,
                    channel.GameId,
                    channel.GameName);
                return _lastObservation;
            }

            if (_lastObservation is { } cached)
            {
                // Degrade to the cached observation; the engine's staleness gate
                // decides whether it is still usable.
                return cached;
            }

            return new TwitchObservation(
                observedAtUtc, IsConnected: false, IsAuthorized: false, IsLive: false, null, null);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void RecordCategory(string categoryId, string? categoryName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(categoryId);
        _gate.Wait();
        try
        {
            _lastObservation = new TwitchObservation(
                _timeProvider.GetUtcNow(),
                IsConnected: true,
                IsAuthorized: true,
                IsLive: _lastObservation?.IsLive ?? false,
                categoryId,
                categoryName);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Invalidate()
    {
        _gate.Wait();
        try
        {
            InvalidateCore();
        }
        finally
        {
            _gate.Release();
        }
    }

    private void InvalidateCore()
    {
        _lastObservation = null;
        _lastBroadcasterId = null;
        _lastAccessToken = null;
    }
}
