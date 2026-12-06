namespace TwitchAutoTitler.Core;

public enum TokenValidationOutcome
{
    NotConnected,

    Connected,

    RefreshedAndConnected,

    ReconnectRequired,

    ValidationUnavailable,
}

public sealed class TokenValidationScheduler
{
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
            return TokenValidationOutcome.ValidationUnavailable;
        }
    }

    public void Invalidate() => _lastValidatedAtUtc = null;
}
