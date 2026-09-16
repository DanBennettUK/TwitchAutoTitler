using TwitchAutoTitler.Core;
using Xunit;

namespace TwitchAutoTitler.Tests;

public sealed class TokenValidationSchedulerTests
{
    private static readonly DateTimeOffset Start = new(2026, 9, 16, 9, 0, 0, TimeSpan.Zero);

    private static readonly string[] Scopes = { "channel:manage:broadcast" };

    [Fact]
    public async Task FirstTickValidatesImmediately()
    {
        var (scheduler, oauth, session, clock) = CreateScheduler();
        oauth.ValidationResult = Validation(Scopes);

        var outcome = await scheduler.TickAsync();

        Assert.Equal(TokenValidationOutcome.Connected, outcome);
        Assert.Equal(1, oauth.ValidateCount);
        Assert.Equal(Start, scheduler.LastValidatedAtUtc);
        Assert.True(session.IsConnected);
    }

    [Fact]
    public async Task TickWithinIntervalDoesNotValidateAgain()
    {
        var (scheduler, oauth, _, clock) = CreateScheduler();
        oauth.ValidationResult = Validation(Scopes);
        await scheduler.TickAsync();

        clock.SetUtcNow(Start.AddMinutes(30));
        var outcome = await scheduler.TickAsync();

        Assert.Equal(TokenValidationOutcome.Connected, outcome);
        Assert.Equal(1, oauth.ValidateCount); // Still only the startup validation.
    }

    [Fact]
    public async Task TickAfterIntervalValidatesAgain()
    {
        var (scheduler, oauth, _, clock) = CreateScheduler();
        oauth.ValidationResult = Validation(Scopes);
        await scheduler.TickAsync();

        clock.SetUtcNow(Start.AddHours(1).AddSeconds(1));
        var outcome = await scheduler.TickAsync();

        Assert.Equal(TokenValidationOutcome.Connected, outcome);
        Assert.Equal(2, oauth.ValidateCount);
        Assert.Equal(Start.AddHours(1).AddSeconds(1), scheduler.LastValidatedAtUtc);
    }

    [Fact]
    public async Task UnauthorizedTokenIsRefreshedOnceAndRevalidated()
    {
        var (scheduler, oauth, session, clock) = CreateScheduler();
        oauth.ValidationResult = Validation(Scopes);
        await scheduler.TickAsync();

        // The token now validates as unauthorized; the refresh returns a new token
        // that validates successfully.
        clock.SetUtcNow(Start.AddHours(2));
        oauth.ValidateResults.Enqueue(new TwitchHttpException(401, "invalid token", null));
        oauth.ValidateResults.Enqueue(Validation(Scopes));
        oauth.RefreshResult = TokenSet("fresh-token", "fresh-refresh");

        var outcome = await scheduler.TickAsync();

        Assert.Equal(TokenValidationOutcome.RefreshedAndConnected, outcome);
        Assert.Equal(1, oauth.RefreshCount);
        Assert.Equal(3, oauth.ValidateCount);
        Assert.Equal("fresh-token", session.AccessToken);
        Assert.True(session.IsConnected);
    }

    [Fact]
    public async Task RevokedTokenDisconnectsAndRequiresReconnect()
    {
        var (scheduler, oauth, session, clock) = CreateScheduler();
        oauth.ValidationResult = Validation(Scopes);
        await scheduler.TickAsync();

        clock.SetUtcNow(Start.AddHours(2));
        // Both the original token and the refreshed replacement are rejected.
        oauth.ValidateResults.Enqueue(new TwitchHttpException(401, "invalid token", null));
        oauth.ValidateResults.Enqueue(new TwitchHttpException(401, "invalid token", null));
        oauth.RefreshResult = TokenSet("fresh-token", "fresh-refresh");

        var outcome = await scheduler.TickAsync();

        Assert.Equal(TokenValidationOutcome.ReconnectRequired, outcome);
        Assert.False(session.IsConnected);
        Assert.Null(session.AccessToken);
    }

    [Fact]
    public async Task TransientValidationFailureKeepsSessionAndRetriesNextTick()
    {
        var (scheduler, oauth, session, clock) = CreateScheduler();
        oauth.ValidationResult = Validation(Scopes);
        await scheduler.TickAsync();

        clock.SetUtcNow(Start.AddHours(2));
        oauth.ValidateResults.Enqueue(new TwitchTransportException("network down", new IOException("boom")));

        var outcome = await scheduler.TickAsync();

        Assert.Equal(TokenValidationOutcome.ValidationUnavailable, outcome);
        Assert.True(session.IsConnected); // Session preserved for the next cycle.

        clock.SetUtcNow(Start.AddHours(2).AddMinutes(1));
        oauth.ValidateResults.Enqueue(Validation(Scopes));
        var retry = await scheduler.TickAsync();

        Assert.Equal(TokenValidationOutcome.Connected, retry);
        Assert.Equal(3, oauth.ValidateCount);
    }

    [Fact]
    public async Task NotConnectedSessionReportsNotConnectedWithoutNetwork()
    {
        var (scheduler, oauth, _, clock) = CreateScheduler(connected: false);

        var outcome = await scheduler.TickAsync();

        Assert.Equal(TokenValidationOutcome.NotConnected, outcome);
        Assert.Equal(0, oauth.ValidateCount);
        Assert.Null(scheduler.LastValidatedAtUtc);
    }

    [Fact]
    public async Task SchedulerSurvivesUnexpectedSessionFailure()
    {
        var (scheduler, oauth, _, clock) = CreateScheduler();
        oauth.ValidationResult = Validation(Scopes);
        await scheduler.TickAsync();

        clock.SetUtcNow(Start.AddHours(2));
        oauth.ValidateResults.Enqueue(new InvalidOperationException("simulated crash"));

        var outcome = await scheduler.TickAsync();

        Assert.Equal(TokenValidationOutcome.ValidationUnavailable, outcome);
    }

    [Fact]
    public async Task InvalidateForcesValidationOnNextTick()
    {
        var (scheduler, oauth, _, clock) = CreateScheduler();
        oauth.ValidationResult = Validation(Scopes);
        await scheduler.TickAsync();

        scheduler.Invalidate();
        var outcome = await scheduler.TickAsync(); // Same clock instant; still must validate.

        Assert.Equal(TokenValidationOutcome.Connected, outcome);
        Assert.Equal(2, oauth.ValidateCount);
    }

    private static (TokenValidationScheduler Scheduler, ScriptedOAuth OAuth, TestSession Session, SettableTime Clock) CreateScheduler(
        bool connected = true)
    {
        var clock = new SettableTime(Start);
        var oauth = new ScriptedOAuth();
        var store = new FakeStore();
        var refreshCoordinator = new TwitchTokenRefreshCoordinator(oauth, store);
        var session = new TestSession(oauth, store, refreshCoordinator, clock);
        if (connected)
        {
            session.SetConnected("token", "42");
            store.Current = TokenSet("token", "refresh");
        }

        var scheduler = new TokenValidationScheduler(session, clock);
        return (scheduler, oauth, session, clock);
    }

    private static TwitchTokenValidation Validation(string[] scopes) =>
        new("client", "42", "streamer", 3600, scopes, Start);

    private static TwitchTokenSet TokenSet(string accessToken, string? refreshToken) =>
        new(accessToken, refreshToken, 3600, Scopes, Start);

    private sealed class SettableTime(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;

        public void SetUtcNow(DateTimeOffset value) => _now = value;

        public override DateTimeOffset GetUtcNow() => _now;
    }

    /// <summary>Exposes the session's protected setters for fixture wiring.</summary>
    private sealed class TestSession(
        ITwitchOAuthClient oauth,
        ITwitchTokenStore store,
        TwitchTokenRefreshCoordinator refreshCoordinator,
        TimeProvider timeProvider) : TwitchSession(oauth, store, refreshCoordinator, Scopes, timeProvider)
    {
        public void SetConnected(string token, string broadcasterId)
        {
            AccessToken = token;
            BroadcasterId = broadcasterId;
        }
    }

    private sealed class ScriptedOAuth : ITwitchOAuthClient
    {
        public TwitchTokenValidation? ValidationResult { get; set; }

        public Queue<object> ValidateResults { get; } = new();

        public TwitchTokenSet? RefreshResult { get; set; }

        public int ValidateCount { get; private set; }

        public int RefreshCount { get; private set; }

        public Task<TwitchDeviceCode> RequestDeviceCodeAsync(
            IReadOnlyCollection<string> scopes, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<TwitchTokenSet> ExchangeDeviceCodeAsync(string deviceCode, IReadOnlyCollection<string> scopes, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<TwitchTokenSet> RefreshAsync(string refreshToken, CancellationToken cancellationToken = default)
        {
            RefreshCount++;
            return Task.FromResult(RefreshResult ?? throw new InvalidOperationException("no refresh scripted"));
        }

        public Task<TwitchTokenValidation> ValidateAsync(string accessToken, CancellationToken cancellationToken = default)
        {
            ValidateCount++;
            if (ValidateResults.Count > 0)
            {
                var next = ValidateResults.Dequeue();
                if (next is Exception exception)
                {
                    throw exception;
                }

                return Task.FromResult((TwitchTokenValidation)next);
            }

            return Task.FromResult(ValidationResult ?? throw new InvalidOperationException("no validation scripted"));
        }
    }

    private sealed class FakeStore : ITwitchTokenStore
    {
        public TwitchTokenSet? Current { get; set; }

        public Task<TwitchTokenSet?> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Current);

        public Task SaveAsync(TwitchTokenSet tokenSet, CancellationToken cancellationToken = default)
        {
            Current = tokenSet;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(CancellationToken cancellationToken = default)
        {
            Current = null;
            return Task.CompletedTask;
        }
    }
}
