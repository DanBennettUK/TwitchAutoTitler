namespace TwitchAutoTitler.Core;

public sealed class TwitchObservationAdapter : ITwitchObservationProvider, ITwitchFreshObservationProvider, ITwitchObservationCache
{
    private static readonly TimeSpan MinimumPollInterval = TimeSpan.FromSeconds(30);
    private readonly ITwitchApiReader _reader;
    private readonly Func<string> _accessToken;
    private readonly Func<string> _broadcasterId;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeProvider _timeProvider;
    private readonly Func<CancellationToken, Task<bool>>? _refreshAuthorization;
    private TwitchObservation? _lastObservation;
    private string? _lastBroadcasterId;
    private string? _lastAccessToken;
    private DateTimeOffset? _retryNotBeforeUtc;

    public TwitchObservationAdapter(
        ITwitchApiReader reader,
        Func<string> accessToken,
        Func<string> broadcasterId,
        TimeProvider? timeProvider = null,
        Func<CancellationToken, Task<bool>>? refreshAuthorization = null)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _accessToken = accessToken ?? throw new ArgumentNullException(nameof(accessToken));
        _broadcasterId = broadcasterId ?? throw new ArgumentNullException(nameof(broadcasterId));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _refreshAuthorization = refreshAuthorization;
    }

    public async ValueTask<TwitchObservation> ObserveAsync(
        DateTimeOffset observedAtUtc, CancellationToken cancellationToken = default) =>
        await ObserveCoreAsync(observedAtUtc, forceRefresh: false, cancellationToken);

    public async ValueTask<TwitchObservation> ObserveFreshAsync(
        DateTimeOffset observedAtUtc, CancellationToken cancellationToken = default) =>
        await ObserveCoreAsync(observedAtUtc, forceRefresh: true, cancellationToken);

    private async ValueTask<TwitchObservation> ObserveCoreAsync(
        DateTimeOffset observedAtUtc,
        bool forceRefresh,
        CancellationToken cancellationToken)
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

            if (_retryNotBeforeUtc is { } retryAfter && observedAtUtc < retryAfter)
            {
                return forceRefresh ? Unavailable(observedAtUtc) : CachedOrUnavailable(observedAtUtc);
            }

            if (!forceRefresh && _lastObservation is { } recent &&
                observedAtUtc - recent.ObservedAtUtc < MinimumPollInterval)
            {
                return recent;
            }

            for (var attempt = 0; attempt < 2; attempt++)
            {
                TwitchChannel? channel;
                TwitchLiveStream? live;
                try
                {
                    channel = await _reader.GetChannelAsync(accessToken, broadcasterId, cancellationToken);
                    live = await _reader.GetLiveStreamAsync(accessToken, broadcasterId, cancellationToken);
                }
                catch (TwitchHttpException exception) when (
                    exception.IsUnauthorized && attempt == 0 && _refreshAuthorization is not null)
                {
                    bool refreshed;
                    try
                    {
                        refreshed = await _refreshAuthorization(cancellationToken);
                    }
                    catch (TwitchHttpException refreshException) when (refreshException.IsTransient)
                    {
                        _retryNotBeforeUtc = observedAtUtc + RetryDelay(refreshException);
                        return forceRefresh ? Unavailable(observedAtUtc) : CachedOrUnavailable(observedAtUtc);
                    }
                    catch (TwitchTransportException)
                    {
                        _retryNotBeforeUtc = observedAtUtc + TimeSpan.FromSeconds(2);
                        return forceRefresh ? Unavailable(observedAtUtc) : CachedOrUnavailable(observedAtUtc);
                    }

                    if (!refreshed)
                    {
                        return RecordUnauthorized(observedAtUtc);
                    }

                    accessToken = _accessToken();
                    broadcasterId = _broadcasterId();
                    if (string.IsNullOrWhiteSpace(accessToken) || string.IsNullOrWhiteSpace(broadcasterId))
                    {
                        InvalidateCore();
                        return Unavailable(observedAtUtc);
                    }

                    InvalidateCore();
                    _lastBroadcasterId = broadcasterId;
                    _lastAccessToken = accessToken;
                    continue;
                }
                catch (TwitchHttpException exception) when (exception.IsUnauthorized || exception.IsForbidden)
                {
                    return RecordUnauthorized(observedAtUtc);
                }
                catch (TwitchHttpException exception) when (exception.IsTransient)
                {
                    _retryNotBeforeUtc = observedAtUtc + RetryDelay(exception);
                    return forceRefresh ? Unavailable(observedAtUtc) : CachedOrUnavailable(observedAtUtc);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    _retryNotBeforeUtc = observedAtUtc + TimeSpan.FromSeconds(2);
                    return forceRefresh ? Unavailable(observedAtUtc) : CachedOrUnavailable(observedAtUtc);
                }

                _retryNotBeforeUtc = null;
                if (channel is null)
                {
                    return CachedOrUnavailable(observedAtUtc);
                }

                _lastObservation = new TwitchObservation(
                    observedAtUtc,
                    IsConnected: true,
                    IsAuthorized: true,
                    IsLive: live is not null,
                    channel.GameId,
                    channel.GameName);
                return _lastObservation;
            }

            return Unavailable(observedAtUtc);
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
            var previous = _lastObservation;
            _lastObservation = new TwitchObservation(
                previous?.ObservedAtUtc ?? _timeProvider.GetUtcNow(),
                IsConnected: previous?.IsConnected ?? true,
                IsAuthorized: previous?.IsAuthorized ?? true,
                IsLive: previous?.IsLive ?? false,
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
        _retryNotBeforeUtc = null;
    }

    private TwitchObservation RecordUnauthorized(DateTimeOffset observedAtUtc)
    {
        _retryNotBeforeUtc = null;
        _lastObservation = new TwitchObservation(
            observedAtUtc, IsConnected: true, IsAuthorized: false, IsLive: false, null, null);
        return _lastObservation;
    }

    private TwitchObservation CachedOrUnavailable(DateTimeOffset observedAtUtc) =>
        _lastObservation ?? Unavailable(observedAtUtc);

    private static TwitchObservation Unavailable(DateTimeOffset observedAtUtc) =>
        new(observedAtUtc, IsConnected: false, IsAuthorized: false, IsLive: false, null, null);

    private static TimeSpan RetryDelay(TwitchHttpException exception) =>
        exception.RetryAfter is { } retryAfter && retryAfter > TimeSpan.Zero
            ? retryAfter
            : TimeSpan.FromSeconds(2);
}
