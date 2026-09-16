using TwitchAutoTitler.Core;

namespace TwitchAutoTitler.Core;

/// <summary>
/// Owns the Twitch session lifecycle: token load, device-code sign-in, and
/// refresh. All state changes are surfaced through an event so the UI can
/// display connection state without polling.
/// </summary>
public class TwitchSession
{
    private readonly ITwitchOAuthClient _oauthClient;
    private readonly ITwitchTokenStore _tokenStore;
    private readonly TwitchTokenRefreshCoordinator _refreshCoordinator;
    private readonly IReadOnlyCollection<string> _requiredScopes;
    private readonly TimeProvider _timeProvider;

    public TwitchSession(
        ITwitchOAuthClient oauthClient,
        ITwitchTokenStore tokenStore,
        TwitchTokenRefreshCoordinator refreshCoordinator,
        IReadOnlyCollection<string> requiredScopes,
        TimeProvider? timeProvider = null)
    {
        _oauthClient = oauthClient ?? throw new ArgumentNullException(nameof(oauthClient));
        _tokenStore = tokenStore ?? throw new ArgumentNullException(nameof(tokenStore));
        _refreshCoordinator = refreshCoordinator ?? throw new ArgumentNullException(nameof(refreshCoordinator));
        _requiredScopes = requiredScopes ?? throw new ArgumentNullException(nameof(requiredScopes));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Raised on state changes: (login, connected, message).</summary>
    public event Action<string?, bool, string>? StateChanged;

    public string? AccessToken { get; protected set; }

    public string? BroadcasterId { get; protected set; }

    public string? BroadcasterLogin { get; protected set; }

    public bool IsConnected => AccessToken is not null && BroadcasterId is not null;

    /// <summary>
    /// Loads a stored token and validates it. Returns true when a valid session
    /// is available. No network request is made when no token is stored.
    /// </summary>
    public async Task<bool> TryRestoreAsync(CancellationToken cancellationToken = default)
    {
        var stored = await _tokenStore.LoadAsync(cancellationToken);
        if (stored is null)
        {
            Raise(null, false, "No stored Twitch authorization. Sign in to connect.");
            return false;
        }

        try
        {
            var validation = await _oauthClient.ValidateAsync(stored.AccessToken, cancellationToken);
            validation.RequireScopes(_requiredScopes);
            AccessToken = stored.AccessToken;
            BroadcasterId = validation.UserId;
            BroadcasterLogin = validation.Login;
            Raise(validation.Login, true, $"Connected as {validation.Login}.");
            return true;
        }
        catch (Exception exception) when (exception is TwitchHttpException or TwitchProtocolException)
        {
            AccessToken = null;
            BroadcasterId = null;
            BroadcasterLogin = null;
            Raise(null, false, "The stored Twitch authorization is no longer valid. Sign in again.");
            return false;
        }
    }

    /// <summary>
    /// Runs the device-code sign-in: requests a code, hands the user code to the
    /// UI via <paramref name="showUserCode"/>, polls the token endpoint, then
    /// validates and stores the result.
    /// </summary>
    public async Task<bool> SignInAsync(
        Func<TwitchDeviceCode, Task> showUserCode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(showUserCode);

        var deviceCode = await _oauthClient.RequestDeviceCodeAsync(_requiredScopes, cancellationToken);
        await showUserCode(deviceCode);

        var tokenSet = await _oauthClient.ExchangeDeviceCodeAsync(deviceCode.DeviceCode, cancellationToken);
        var validation = await _oauthClient.ValidateAsync(tokenSet.AccessToken, cancellationToken);
        validation.RequireScopes(_requiredScopes);

        await _tokenStore.SaveAsync(tokenSet, cancellationToken);
        AccessToken = tokenSet.AccessToken;
        BroadcasterId = validation.UserId;
        BroadcasterLogin = validation.Login;
        Raise(validation.Login, true, $"Connected as {validation.Login}.");
        return true;
    }

    /// <summary>Refreshes the stored token once; returns false when no refresh token exists.</summary>
    public async Task<bool> TryRefreshAsync(CancellationToken cancellationToken = default)
    {
        var replacement = await _refreshCoordinator.RefreshStoredAsync(cancellationToken);
        if (replacement is null)
        {
            return false;
        }

        AccessToken = replacement.AccessToken;
        return true;
    }

    /// <summary>
    /// Validates the current access token against Twitch (the hourly requirement).
    /// On a 401 the token is refreshed exactly once and re-validated; if that also
    /// fails the session is disconnected and a reconnect is required. Transient
    /// failures keep the session and are reported for retry on the next cycle.
    /// </summary>
    public async Task<TokenValidationOutcome> ValidateNowAsync(CancellationToken cancellationToken = default)
    {
        if (AccessToken is null)
        {
            Raise(null, false, "No Twitch authorization. Sign in to connect.");
            return TokenValidationOutcome.NotConnected;
        }

        try
        {
            var validation = await _oauthClient.ValidateAsync(AccessToken, cancellationToken);
            validation.RequireScopes(_requiredScopes);
            BroadcasterId = validation.UserId;
            BroadcasterLogin = validation.Login;
            Raise(validation.Login, true, $"Token validated; connected as {validation.Login}.");
            return TokenValidationOutcome.Connected;
        }
        catch (TwitchHttpException exception) when (exception.IsUnauthorized)
        {
            if (await TryRefreshAsync(cancellationToken) && AccessToken is not null)
            {
                try
                {
                    var validation = await _oauthClient.ValidateAsync(AccessToken, cancellationToken);
                    validation.RequireScopes(_requiredScopes);
                    BroadcasterId = validation.UserId;
                    BroadcasterLogin = validation.Login;
                    Raise(validation.Login, true, $"Token refreshed; connected as {validation.Login}.");
                    return TokenValidationOutcome.RefreshedAndConnected;
                }
                catch (Exception inner) when (
                    inner is TwitchHttpException or TwitchProtocolException or TwitchTransportException)
                {
                    // Fall through to the reconnect-required state below.
                }
            }

            AccessToken = null;
            BroadcasterId = null;
            BroadcasterLogin = null;
            Raise(null, false, "Twitch authorization was revoked or expired. Sign in again to reconnect.");
            return TokenValidationOutcome.ReconnectRequired;
        }
        catch (Exception exception) when (
            exception is TwitchHttpException or TwitchProtocolException or TwitchTransportException)
        {
            // Transient failure: keep the session; the next validation cycle retries.
            Raise(BroadcasterLogin, IsConnected, $"Token validation could not complete: {exception.Message}");
            return TokenValidationOutcome.ValidationUnavailable;
        }
    }

    public async Task SignOutAsync(CancellationToken cancellationToken = default)
    {
        await _tokenStore.DeleteAsync(cancellationToken);
        AccessToken = null;
        BroadcasterId = null;
        BroadcasterLogin = null;
        Raise(null, false, "Signed out; the stored authorization was deleted.");
    }

    private void Raise(string? login, bool connected, string message) =>
        StateChanged?.Invoke(login, connected, message);
}
