namespace TwitchAutoTitler.Core;

/// <summary>Result of one scheduled token-validation cycle.</summary>
public enum TokenValidationOutcome
{
    /// <summary>No session exists; sign-in is required before validation means anything.</summary>
    NotConnected,

    /// <summary>The token validated successfully.</summary>
    Connected,

    /// <summary>The token was rejected, was refreshed once, and the replacement validated.</summary>
    RefreshedAndConnected,

    /// <summary>The token was rejected and the refresh also failed; the user must sign in again.</summary>
    ReconnectRequired,

    /// <summary>Validation could not complete (transient network/HTTP failure); retry next cycle.</summary>
    ValidationUnavailable,
}

/// <summary>
/// Runs the hourly token-validation schedule required by Twitch: validate at
/// startup and then once per interval. The schedule itself is passive — callers
/// (the automation loop or a timer) invoke <see cref="TickAsync"/> and this class
/// decides whether a validation is due. Kept in Core so the schedule is
/// fixture-testable with a fake clock.
/// </summary>
public sealed class TokenValidationScheduler
{
    /// <summary>Twitch asks clients to validate tokens at least hourly.</summary>
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromHours(1);

    private readonly TwitchSession _session;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _interval;
    private DateTimeOffset? _lastValidatedAtUtc;

    public TokenValidationScheduler(
        TwitchSession session,
        TimeProvider? timeProvider = null,
        TimeSpan? interval = null)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _interval = interval ?? DefaultInterval;
        if (_interval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(interval), "The validation interval must be positive.");
        }
    }

    public DateTimeOffset? LastValidatedAtUtc => _lastValidatedAtUtc;

    /// <summary>
    /// Runs one schedule tick: validates when due (immediately at startup, then
    /// once per interval) and records the attempt. Never throws.
    /// </summary>
    public async Task<TokenValidationOutcome> TickAsync(CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();
        if (_lastValidatedAtUtc is { } last && now - last < _interval)
        {
            return _session.IsConnected
                ? TokenValidationOutcome.Connected
                : TokenValidationOutcome.NotConnected;
        }

        try
        {
            var outcome = await _session.ValidateNowAsync(cancellationToken);
            if (outcome is TokenValidationOutcome.Connected or TokenValidationOutcome.RefreshedAndConnected)
            {
                _lastValidatedAtUtc = now;
            }

            return outcome;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // The schedule must never take the host down; retry on the next tick.
            return TokenValidationOutcome.ValidationUnavailable;
        }
    }

    /// <summary>Forces the next tick to validate regardless of the interval.</summary>
    public void Invalidate() => _lastValidatedAtUtc = null;
}
