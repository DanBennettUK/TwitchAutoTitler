namespace TwitchAutoTitler.Core;

/// <summary>
/// Owns the Twitch session lifecycle: token load, device-code sign-in, refresh,
/// validation and sign-out. State transitions are serialized so an old
/// validation or refresh cannot resurrect a session after sign-out.
/// </summary>
public class TwitchSession
{
    private readonly ITwitchOAuthClient _oauthClient;
    private readonly ITwitchTokenStore _tokenStore;
    private readonly TwitchTokenRefreshCoordinator _refreshCoordinator;
    private readonly IReadOnlyCollection<string> _requiredScopes;
    private readonly TimeProvider _timeProvider;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly SemaphoreSlim _stateGate = new(1, 1);
    private long _generation;

    public TwitchSession(
        ITwitchOAuthClient oauthClient,
        ITwitchTokenStore tokenStore,
        TwitchTokenRefreshCoordinator refreshCoordinator,
        IReadOnlyCollection<string> requiredScopes,
        TimeProvider? timeProvider = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _oauthClient = oauthClient ?? throw new ArgumentNullException(nameof(oauthClient));
        _tokenStore = tokenStore ?? throw new ArgumentNullException(nameof(tokenStore));
        _refreshCoordinator = refreshCoordinator ?? throw new ArgumentNullException(nameof(refreshCoordinator));
        _requiredScopes = requiredScopes ?? throw new ArgumentNullException(nameof(requiredScopes));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _delayAsync = delayAsync ?? Task.Delay;
    }

    /// <summary>Raised on state changes: (login, connected, message).</summary>
    public event Action<string?, bool, string>? StateChanged;

    public string? AccessToken { get; protected set; }

    public string? BroadcasterId { get; protected set; }

    public string? BroadcasterLogin { get; protected set; }

    public bool IsConnected => AccessToken is not null && BroadcasterId is not null;

    /// <summary>Changes whenever the active account/session identity changes.</summary>
    public long Generation => Interlocked.Read(ref _generation);

    /// <summary>
    /// Loads a stored token and validates it. An expired token is refreshed once
    /// when possible; a transient failure leaves the session disconnected without
    /// misreporting it as a valid authorization.
    /// </summary>
    public async Task<bool> TryRestoreAsync(CancellationToken cancellationToken = default)
    {
        await _stateGate.WaitAsync(cancellationToken);
        try
        {
            var stored = await _tokenStore.LoadAsync(cancellationToken);
            if (stored is null)
            {
                ClearSession();
                Raise(null, false, "No stored Twitch authorization. Sign in to connect.");
                return false;
            }

            try
            {
                var token = stored.AccessToken;
                TwitchTokenValidation validation;
                try
                {
                    validation = await ValidateTokenAsync(token, cancellationToken);
                }
                catch (TwitchHttpException exception) when (exception.IsUnauthorized)
                {
                    var replacement = await RefreshCoreAsync(cancellationToken);
                    if (replacement is null)
                    {
                        ClearSession();
                        Raise(null, false, "The stored Twitch authorization expired. Sign in again.");
                        return false;
                    }

                    token = replacement.AccessToken;
                    validation = await ValidateTokenAsync(token, cancellationToken);
                }

                SetConnected(token, validation);
                Raise(validation.Login, true, $"Connected as {validation.Login}.");
                return true;
            }
            catch (TwitchAuthorizationException)
            {
                ClearSession();
                Raise(null, false, "The stored Twitch authorization has the wrong client or scope. Sign in again.");
                return false;
            }
            catch (TwitchConfigurationException)
            {
                ClearSession();
                Raise(null, false, "The stored Twitch authorization cannot be refreshed. Sign in again.");
                return false;
            }
            catch (TwitchHttpException exception) when (exception.IsTransient)
            {
                ClearSession();
                Raise(null, false, $"Stored Twitch authorization could not be checked yet: {exception.Message}");
                return false;
            }
            catch (TwitchHttpException exception) when (!exception.IsTransient)
            {
                ClearSession();
                Raise(null, false, "The stored Twitch authorization is no longer valid. Sign in again.");
                return false;
            }
            catch (TwitchTransportException exception)
            {
                ClearSession();
                Raise(null, false, $"Stored Twitch authorization could not be checked: {exception.Message}");
                return false;
            }
            catch (TwitchProtocolException exception)
            {
                ClearSession();
                Raise(null, false, $"Stored Twitch authorization could not be checked: {exception.Message}");
                return false;
            }
        }
        finally
        {
            _stateGate.Release();
        }
    }

    /// <summary>
    /// Runs the device-code sign-in, polling at Twitch's supplied interval until
    /// authorization succeeds, expires, is cancelled or is rejected.
    /// </summary>
    public async Task<bool> SignInAsync(
        Func<TwitchDeviceCode, Task> showUserCode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(showUserCode);

        await _stateGate.WaitAsync(cancellationToken);
        try
        {
            var deviceCode = await _oauthClient.RequestDeviceCodeAsync(_requiredScopes, cancellationToken);
            await showUserCode(deviceCode);

            var tokenSet = await PollDeviceCodeAsync(deviceCode, cancellationToken);
            var validation = await ValidateTokenAsync(tokenSet.AccessToken, cancellationToken);

            await _tokenStore.SaveAsync(tokenSet, cancellationToken);
            SetConnected(tokenSet.AccessToken, validation);
            Raise(validation.Login, true, $"Connected as {validation.Login}.");
            return true;
        }
        finally
        {
            _stateGate.Release();
        }
    }

    /// <summary>Refreshes the stored token once and updates the active session.</summary>
    public async Task<bool> TryRefreshAsync(CancellationToken cancellationToken = default)
    {
        await _stateGate.WaitAsync(cancellationToken);
        try
        {
            TwitchTokenSet? replacement;
            try
            {
                replacement = await RefreshCoreAsync(cancellationToken);
            }
            catch (TwitchAuthorizationException)
            {
                ClearSession();
                Raise(null, false, "Twitch authorization cannot be refreshed. Sign in again.");
                return false;
            }
            catch (TwitchConfigurationException)
            {
                ClearSession();
                Raise(null, false, "Twitch authorization has no usable refresh token. Sign in again.");
                return false;
            }
            catch (TwitchHttpException exception) when (!exception.IsTransient)
            {
                ClearSession();
                Raise(null, false, "Twitch authorization cannot be refreshed. Sign in again.");
                return false;
            }

            if (replacement is null)
            {
                ClearSession();
                Raise(null, false, "Twitch authorization cannot be refreshed. Sign in again.");
                return false;
            }

            AccessToken = replacement.AccessToken;
            return true;
        }
        finally
        {
            _stateGate.Release();
        }
    }

    /// <summary>
    /// Validates the current access token against Twitch. A 401 refreshes once;
    /// permanent authorization failures disconnect, while transport failures
    /// remain retryable for the next scheduled validation.
    /// </summary>
    public async Task<TokenValidationOutcome> ValidateNowAsync(CancellationToken cancellationToken = default)
    {
        await _stateGate.WaitAsync(cancellationToken);
        try
        {
            if (AccessToken is null)
            {
                Raise(null, false, "No Twitch authorization. Sign in to connect.");
                return TokenValidationOutcome.NotConnected;
            }

            try
            {
                var validation = await ValidateTokenAsync(AccessToken, cancellationToken);
                SetConnected(AccessToken, validation);
                Raise(validation.Login, true, $"Token validated; connected as {validation.Login}.");
                return TokenValidationOutcome.Connected;
            }
            catch (TwitchHttpException exception) when (exception.IsUnauthorized)
            {
                TwitchTokenSet? replacement;
                try
                {
                    replacement = await RefreshCoreAsync(cancellationToken);
                }
                catch (TwitchTransportException refreshException)
                {
                    Raise(BroadcasterLogin, IsConnected,
                        $"Token refresh could not complete: {refreshException.Message}");
                    return TokenValidationOutcome.ValidationUnavailable;
                }
                catch (TwitchHttpException refreshException) when (refreshException.IsTransient)
                {
                    Raise(BroadcasterLogin, IsConnected,
                        $"Token refresh could not complete: {refreshException.Message}");
                    return TokenValidationOutcome.ValidationUnavailable;
                }
                catch (TwitchAuthorizationException)
                {
                    replacement = null;
                }
                catch (TwitchConfigurationException)
                {
                    replacement = null;
                }
                catch (TwitchHttpException)
                {
                    replacement = null;
                }

                if (replacement is null)
                {
                    ClearSession();
                    Raise(null, false, "Twitch authorization was revoked or expired. Sign in again to reconnect.");
                    return TokenValidationOutcome.ReconnectRequired;
                }

                AccessToken = replacement.AccessToken;
                try
                {
                    var validation = await ValidateTokenAsync(AccessToken, cancellationToken);
                    SetConnected(AccessToken, validation);
                    Raise(validation.Login, true, $"Token refreshed; connected as {validation.Login}.");
                    return TokenValidationOutcome.RefreshedAndConnected;
                }
                catch (TwitchHttpException secondException) when (secondException.IsUnauthorized)
                {
                    ClearSession();
                    Raise(null, false, "Twitch authorization was revoked or expired. Sign in again to reconnect.");
                    return TokenValidationOutcome.ReconnectRequired;
                }
                catch (TwitchAuthorizationException)
                {
                    ClearSession();
                    Raise(null, false, "The refreshed Twitch authorization has the wrong client or scope. Sign in again.");
                    return TokenValidationOutcome.ReconnectRequired;
                }
                catch (TwitchTransportException refreshValidationException)
                {
                    Raise(BroadcasterLogin, IsConnected,
                        $"The refreshed token could not be validated: {refreshValidationException.Message}");
                    return TokenValidationOutcome.ValidationUnavailable;
                }
                catch (TwitchHttpException secondException) when (secondException.IsTransient)
                {
                    Raise(BroadcasterLogin, IsConnected,
                        $"The refreshed token could not be validated: {secondException.Message}");
                    return TokenValidationOutcome.ValidationUnavailable;
                }
                catch (TwitchHttpException)
                {
                    ClearSession();
                    Raise(null, false, "The refreshed Twitch authorization is no longer valid. Sign in again.");
                    return TokenValidationOutcome.ReconnectRequired;
                }
                catch (TwitchProtocolException refreshValidationException)
                {
                    Raise(BroadcasterLogin, IsConnected,
                        $"The refreshed token could not be validated: {refreshValidationException.Message}");
                    return TokenValidationOutcome.ValidationUnavailable;
                }
            }
            catch (TwitchAuthorizationException)
            {
                ClearSession();
                Raise(null, false, "The Twitch authorization has the wrong client or scope. Sign in again.");
                return TokenValidationOutcome.ReconnectRequired;
            }
            catch (TwitchHttpException exception) when (exception.IsTransient)
            {
                Raise(BroadcasterLogin, IsConnected, $"Token validation could not complete: {exception.Message}");
                return TokenValidationOutcome.ValidationUnavailable;
            }
            catch (TwitchHttpException exception)
            {
                ClearSession();
                Raise(null, false, $"Twitch authorization is no longer valid: {exception.Message}");
                return TokenValidationOutcome.ReconnectRequired;
            }
            catch (TwitchTransportException exception)
            {
                Raise(BroadcasterLogin, IsConnected, $"Token validation could not complete: {exception.Message}");
                return TokenValidationOutcome.ValidationUnavailable;
            }
            catch (TwitchProtocolException exception)
            {
                Raise(BroadcasterLogin, IsConnected, $"Token validation could not complete: {exception.Message}");
                return TokenValidationOutcome.ValidationUnavailable;
            }
        }
        finally
        {
            _stateGate.Release();
        }
    }

    public async Task SignOutAsync(CancellationToken cancellationToken = default)
    {
        await _stateGate.WaitAsync(cancellationToken);
        try
        {
            // Invalidate memory before touching the file so a failing delete
            // cannot leave an active writer using credentials the user revoked.
            ClearSession();
            await _tokenStore.DeleteAsync(cancellationToken);
            Raise(null, false, "Signed out; the stored authorization was deleted.");
        }
        finally
        {
            _stateGate.Release();
        }
    }

    private async Task<TwitchTokenSet?> RefreshCoreAsync(CancellationToken cancellationToken)
    {
        return await _refreshCoordinator.RefreshStoredAsync(cancellationToken);
    }

    private async Task<TwitchTokenSet> PollDeviceCodeAsync(
        TwitchDeviceCode deviceCode,
        CancellationToken cancellationToken)
    {
        var expiresAt = _timeProvider.GetUtcNow().AddSeconds(Math.Max(1, deviceCode.ExpiresInSeconds));
        var interval = TimeSpan.FromSeconds(Math.Max(1, deviceCode.PollingIntervalSeconds));
        while (true)
        {
            try
            {
                return await _oauthClient.ExchangeDeviceCodeAsync(
                    deviceCode.DeviceCode, _requiredScopes, cancellationToken);
            }
            catch (TwitchHttpException exception) when (
                string.Equals(exception.ErrorCode, "authorization_pending", StringComparison.OrdinalIgnoreCase))
            {
                if (_timeProvider.GetUtcNow() >= expiresAt)
                {
                    throw new TwitchProtocolException("The Twitch device code expired before authorization completed.");
                }

                await _delayAsync(interval, cancellationToken);
            }
            catch (TwitchHttpException exception) when (
                string.Equals(exception.ErrorCode, "slow_down", StringComparison.OrdinalIgnoreCase))
            {
                interval += TimeSpan.FromSeconds(5);
                if (_timeProvider.GetUtcNow() >= expiresAt)
                {
                    throw new TwitchProtocolException("The Twitch device code expired before authorization completed.");
                }

                await _delayAsync(interval, cancellationToken);
            }
        }
    }

    private async Task<TwitchTokenValidation> ValidateTokenAsync(
        string accessToken,
        CancellationToken cancellationToken)
    {
        var validation = await _oauthClient.ValidateAsync(accessToken, cancellationToken);
        validation.RequireScopes(_requiredScopes);
        return validation;
    }

    private void SetConnected(string accessToken, TwitchTokenValidation validation)
    {
        var changed = !string.Equals(AccessToken, accessToken, StringComparison.Ordinal) ||
                      !string.Equals(BroadcasterId, validation.UserId, StringComparison.Ordinal);
        AccessToken = accessToken;
        BroadcasterId = validation.UserId;
        BroadcasterLogin = validation.Login;
        if (changed)
        {
            Interlocked.Increment(ref _generation);
        }
    }

    private void ClearSession()
    {
        if (AccessToken is not null || BroadcasterId is not null || BroadcasterLogin is not null)
        {
            Interlocked.Increment(ref _generation);
        }

        AccessToken = null;
        BroadcasterId = null;
        BroadcasterLogin = null;
    }

    private void Raise(string? login, bool connected, string message) =>
        StateChanged?.Invoke(login, connected, message);
}
