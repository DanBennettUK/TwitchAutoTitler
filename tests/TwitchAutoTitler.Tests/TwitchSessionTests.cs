using TwitchAutoTitler.Core;
using Xunit;

namespace TwitchAutoTitler.Tests;

public sealed class TwitchSessionTests
{
    private static readonly DateTimeOffset Start = new(2026, 9, 16, 12, 0, 0, TimeSpan.Zero);
    private static readonly string[] Scopes = ["channel:manage:broadcast"];

    [Fact]
    public async Task SignInPollsPendingDeviceCodeThenStoresValidatedToken()
    {
        var oauth = new ScriptedOAuth
        {
            DeviceCode = new TwitchDeviceCode(
                "device-code", "ABCD-EFGH", new Uri("https://www.twitch.tv/activate"), null, 600, 5),
            ValidationResult = Validation("new-access")
        };
        oauth.ExchangeResults.Enqueue(new TwitchHttpException(400, "authorization_pending", null));
        oauth.ExchangeResults.Enqueue(TokenSet("new-access", "refresh-token"));
        var store = new FakeStore();
        var session = CreateSession(oauth, store, (_, _) => Task.CompletedTask);
        TwitchDeviceCode? displayed = null;

        var connected = await session.SignInAsync(code =>
        {
            displayed = code;
            return Task.CompletedTask;
        });

        Assert.True(connected);
        Assert.Equal("ABCD-EFGH", displayed?.UserCode);
        Assert.Equal(2, oauth.ExchangeCount);
        Assert.Equal(Scopes, oauth.LastExchangeScopes);
        Assert.Equal("new-access", session.AccessToken);
        Assert.Equal("42", session.BroadcasterId);
        Assert.Equal("new-access", store.Current?.AccessToken);
    }

    [Fact]
    public async Task RestoreRefreshesUnauthorizedStoredTokenAndRevalidates()
    {
        var oauth = new ScriptedOAuth { ValidationResult = Validation("fresh-access") };
        oauth.ValidationResults.Enqueue(new TwitchHttpException(401, "invalid token", null));
        oauth.ValidationResults.Enqueue(Validation("fresh-access"));
        oauth.RefreshResult = TokenSet("fresh-access", "fresh-refresh");
        var store = new FakeStore { Current = TokenSet("old-access", "old-refresh") };
        var session = CreateSession(oauth, store);

        var restored = await session.TryRestoreAsync();

        Assert.True(restored);
        Assert.Equal("fresh-access", session.AccessToken);
        Assert.Equal(1, oauth.RefreshCount);
        Assert.Equal("fresh-access", store.Current?.AccessToken);
    }

    [Fact]
    public async Task NonTransientValidationFailureDisconnectsSession()
    {
        var oauth = new ScriptedOAuth { ValidationResult = Validation("access") };
        var store = new FakeStore { Current = TokenSet("access", "refresh") };
        var session = CreateSession(oauth, store);
        Assert.True(await session.TryRestoreAsync());

        oauth.ValidationResults.Enqueue(new TwitchHttpException(403, "forbidden", null));
        var outcome = await session.ValidateNowAsync();

        Assert.Equal(TokenValidationOutcome.ReconnectRequired, outcome);
        Assert.False(session.IsConnected);
        Assert.Null(session.AccessToken);
    }

    [Fact]
    public async Task TransientRestoreFailureLeavesSessionDisconnectedForRetry()
    {
        var oauth = new ScriptedOAuth { ValidationResult = Validation("access") };
        oauth.ValidationResults.Enqueue(new TwitchHttpException(503, "temporarily unavailable", null));
        var store = new FakeStore { Current = TokenSet("access", "refresh") };
        var session = CreateSession(oauth, store);

        var restored = await session.TryRestoreAsync();

        Assert.False(restored);
        Assert.False(session.IsConnected);
        Assert.True(session.ShouldRetryRestore);
        Assert.Null(session.AccessToken);
        Assert.Equal("access", store.Current?.AccessToken);

        Assert.True(await session.TryRestoreAsync());
        Assert.True(session.IsConnected);
        Assert.False(session.ShouldRetryRestore);
    }

    [Fact]
    public async Task PermanentRefreshFailureClearsActiveSession()
    {
        var oauth = new ScriptedOAuth { ValidationResult = Validation("access") };
        var store = new FakeStore { Current = TokenSet("access", "refresh") };
        var session = CreateSession(oauth, store);
        Assert.True(await session.TryRestoreAsync());

        oauth.RefreshException = new TwitchHttpException(400, "invalid refresh token", null);
        var refreshed = await session.TryRefreshAsync();

        Assert.False(refreshed);
        Assert.False(session.IsConnected);
        Assert.Null(session.AccessToken);
    }

    [Fact]
    public async Task RefreshValidatesReplacementAndKeepsSameAccountGeneration()
    {
        var oauth = new ScriptedOAuth { ValidationResult = Validation("access") };
        oauth.RefreshResult = TokenSet("rotated-access", "rotated-refresh");
        var store = new FakeStore { Current = TokenSet("access", "refresh") };
        var session = CreateSession(oauth, store);
        Assert.True(await session.TryRestoreAsync());
        var generation = session.Generation;

        var refreshed = await session.TryRefreshAsync();

        Assert.True(refreshed);
        Assert.Equal("rotated-access", session.AccessToken);
        Assert.Equal("rotated-access", store.Current?.AccessToken);
        Assert.Equal(generation, session.Generation);
    }

    [Fact]
    public async Task RefreshRejectsDifferentAccountBeforeSavingReplacement()
    {
        var oauth = new ScriptedOAuth { ValidationResult = Validation("access") };
        oauth.RefreshResult = TokenSet("other-account-access", "other-account-refresh");
        oauth.ValidationResults.Enqueue(Validation("other-account-access", "99"));
        var store = new FakeStore { Current = TokenSet("access", "refresh") };
        var session = CreateSession(oauth, store);
        Assert.True(await session.TryRestoreAsync());

        var refreshed = await session.TryRefreshAsync();

        Assert.False(refreshed);
        Assert.False(session.IsConnected);
        Assert.Equal("access", store.Current?.AccessToken);
    }

    [Fact]
    public async Task TransientRefreshValidationFailureKeepsCurrentSessionAndStoredToken()
    {
        var oauth = new ScriptedOAuth { ValidationResult = Validation("access") };
        oauth.RefreshResult = TokenSet("rotated-access", "rotated-refresh");
        var store = new FakeStore { Current = TokenSet("access", "refresh") };
        var session = CreateSession(oauth, store);
        Assert.True(await session.TryRestoreAsync());
        oauth.ValidationResults.Enqueue(new TwitchHttpException(503, "temporary", null));

        await Assert.ThrowsAsync<TwitchHttpException>(() => session.TryRefreshAsync());

        Assert.True(session.IsConnected);
        Assert.Equal("access", session.AccessToken);
        Assert.Equal("access", store.Current?.AccessToken);
    }

    [Fact]
    public async Task SignOutCancelsAnOutstandingDeviceCodeFlow()
    {
        var delayStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oauth = new ScriptedOAuth
        {
            DeviceCode = new TwitchDeviceCode(
                "device-code", "ABCD-EFGH", new Uri("https://www.twitch.tv/activate"), null, 600, 5)
        };
        oauth.ExchangeResults.Enqueue(new TwitchHttpException(400, "authorization_pending", null));
        var store = new FakeStore();
        var session = CreateSession(oauth, store, async (_, cancellationToken) =>
        {
            delayStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        });

        var signIn = session.SignInAsync(_ => Task.CompletedTask);
        await delayStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await session.SignOutAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => signIn);
        Assert.False(session.IsConnected);
        Assert.Null(store.Current);
    }

    [Fact]
    public async Task ExplicitSignOutRemovesTheTokenSoRestoreCannotReconnectIt()
    {
        var oauth = new ScriptedOAuth { ValidationResult = Validation("access") };
        var store = new FakeStore { Current = TokenSet("access", "refresh") };
        var session = CreateSession(oauth, store);
        Assert.True(await session.TryRestoreAsync());

        await session.SignOutAsync();
        var restored = await session.TryRestoreAsync();

        Assert.False(restored);
        Assert.False(session.IsConnected);
        Assert.Null(store.Current);
        Assert.False(session.ShouldRetryRestore);
    }

    [Fact]
    public async Task SignOutCancelsAnInFlightStoredTokenRestore()
    {
        var validationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oauth = new ScriptedOAuth
        {
            ValidateHandler = async (_, cancellationToken) =>
            {
                validationStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return Validation("access");
            }
        };
        var store = new FakeStore { Current = TokenSet("access", "refresh") };
        var session = CreateSession(oauth, store);

        var restore = session.TryRestoreAsync();
        await validationStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await session.SignOutAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => restore);
        Assert.False(session.IsConnected);
        Assert.Null(store.Current);
    }

    private static TwitchSession CreateSession(
        ScriptedOAuth oauth,
        FakeStore store,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        return new TwitchSession(
            oauth,
            store,
            new TwitchTokenRefreshCoordinator(oauth, store),
            Scopes,
            new SettableTime(Start),
            delayAsync);
    }

    private static TwitchTokenValidation Validation(string token, string userId = "42") =>
        new("client", userId, "streamer", 3600, Scopes, Start);

    private static TwitchTokenSet TokenSet(string accessToken, string? refreshToken) =>
        new(accessToken, refreshToken, 3600, Scopes, Start);

    private sealed class SettableTime(DateTimeOffset initial) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => initial;
    }

    private sealed class ScriptedOAuth : ITwitchOAuthClient
    {
        public TwitchDeviceCode DeviceCode { get; init; } =
            new("device", "CODE", new Uri("https://www.twitch.tv/activate"), null, 600, 5);

        public TwitchTokenValidation? ValidationResult { get; init; }

        public Queue<object> ExchangeResults { get; } = new();

        public Queue<object> ValidationResults { get; } = new();

        public TwitchTokenSet? RefreshResult { get; set; }

        public Exception? RefreshException { get; set; }

        public Func<string, CancellationToken, Task<TwitchTokenValidation>>? ValidateHandler { get; init; }

        public int ExchangeCount { get; private set; }

        public int RefreshCount { get; private set; }

        public IReadOnlyCollection<string>? LastExchangeScopes { get; private set; }

        public Task<TwitchDeviceCode> RequestDeviceCodeAsync(
            IReadOnlyCollection<string> scopes, CancellationToken cancellationToken = default) =>
            Task.FromResult(DeviceCode);

        public Task<TwitchTokenSet> ExchangeDeviceCodeAsync(
            string deviceCode,
            IReadOnlyCollection<string> scopes,
            CancellationToken cancellationToken = default)
        {
            ExchangeCount++;
            LastExchangeScopes = scopes.ToArray();
            var next = ExchangeResults.Dequeue();
            return next is Exception exception
                ? Task.FromException<TwitchTokenSet>(exception)
                : Task.FromResult((TwitchTokenSet)next);
        }

        public Task<TwitchTokenSet> RefreshAsync(
            string refreshToken, CancellationToken cancellationToken = default)
        {
            RefreshCount++;
            return RefreshException is not null
                ? Task.FromException<TwitchTokenSet>(RefreshException)
                : Task.FromResult(RefreshResult ?? throw new InvalidOperationException("No refresh result scripted."));
        }

        public async Task<TwitchTokenValidation> ValidateAsync(
            string accessToken, CancellationToken cancellationToken = default)
        {
            if (ValidateHandler is not null)
            {
                return await ValidateHandler(accessToken, cancellationToken);
            }

            var next = ValidationResults.Count > 0
                ? ValidationResults.Dequeue()
                : ValidationResult ?? throw new InvalidOperationException("No validation result scripted.");
            return next is Exception exception
                ? throw exception
                : (TwitchTokenValidation)next;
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
