namespace TwitchAutoTitler.Core;

public class TwitchSession
{
    private readonly ITwitchOAuthClient _oauthClient;
    private readonly ITwitchTokenStore _tokenStore;
    private readonly TwitchTokenRefreshCoordinator _refreshCoordinator;
    private readonly IReadOnlyCollection<string> _requiredScopes;
    private readonly TimeProvider _timeProvider;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly SemaphoreSlim _stateGate = new(1, 1);
    private readonly object _signInSync = new();
    private readonly object _restoreSync = new();
    private readonly HashSet<CancellationTokenSource> _restoreCancellations = new();
    private CancellationTokenSource? _signInCancellation;
    private long _generation;
    private volatile bool _restoreRetryRequired;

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

    public event Action<string?, bool, string>? StateChanged;

    public string? AccessToken { get; protected set; }

    public string? BroadcasterId { get; protected set; }

    public string? BroadcasterLogin { get; protected set; }

    public bool IsConnected => AccessToken is not null && BroadcasterId is not null;

    public bool ShouldRetryRestore => _restoreRetryRequired;

    public bool IsSignInInProgress
    {
        get
        {
            lock (_signInSync)
            {
                return _signInCancellation is not null;
            }
        }
    }

    public long Generation => Interlocked.Read(ref _generation);

    public async Task<bool> TryRestoreAsync(CancellationToken cancellationToken = default)
    {
        using var restoreCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_restoreSync)
        {
            _restoreCancellations.Add(restoreCancellation);
        }

        cancellationToken = restoreCancellation.Token;
        var stateGateAcquired = false;
        try
        {
            await _stateGate.WaitAsync(cancellationToken);
            stateGateAcquired = true;
            _restoreRetryRequired = false;
            var stored = await _tokenStore.LoadAsync(cancellationToken);
            if (stored is null)
            {
                ClearSession();
                Raise(null, false, "Connect your Twitch account in Settings to get started.");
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
                    var (replacement, refreshedValidation) = await RefreshAndValidateAsync(
                        cancellationToken, expectedBroadcasterId: null);
                    if (replacement is null)
                    {
                        ClearSession();
                        Raise(null, false, "Your Twitch sign-in expired. Sign in again.");
                        return false;
                    }

                    token = replacement.AccessToken;
                    validation = refreshedValidation!;
                }

                SetConnected(token, validation);
                Raise(validation.Login, true, $"Connected as {validation.Login}.");
                return true;
            }
            catch (TwitchAuthorizationException)
            {
                ClearSession();
                Raise(null, false, "This Twitch sign-in is no longer valid. Sign in again.");
                return false;
            }
            catch (TwitchConfigurationException)
            {
                ClearSession();
                Raise(null, false, "Your Twitch sign-in needs to be renewed. Sign in again.");
                return false;
            }
            catch (TwitchHttpException exception) when (exception.IsTransient)
            {
                ClearSession();
                _restoreRetryRequired = true;
                Raise(null, false, "Couldn't check your Twitch sign-in. Check your connection and try again.");
                return false;
            }
            catch (TwitchHttpException exception) when (!exception.IsTransient)
            {
                ClearSession();
                Raise(null, false, "Your Twitch sign-in is no longer valid. Sign in again.");
                return false;
            }
            catch (TwitchTransportException)
            {
                ClearSession();
                _restoreRetryRequired = true;
                Raise(null, false, "Couldn't check your Twitch sign-in. Check your connection and try again.");
                return false;
            }
            catch (TwitchProtocolException)
            {
                ClearSession();
                _restoreRetryRequired = true;
                Raise(null, false, "Couldn't check your Twitch sign-in. Check your connection and try again.");
                return false;
            }
        }
        finally
        {
            if (stateGateAcquired)
            {
                _stateGate.Release();
            }

            lock (_restoreSync)
            {
                _restoreCancellations.Remove(restoreCancellation);
            }
        }
    }

    public async Task<bool> SignInAsync(
        Func<TwitchDeviceCode, Task> showUserCode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(showUserCode);

        using var signInCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_signInSync)
        {
            if (_signInCancellation is not null)
            {
                throw new InvalidOperationException("Twitch sign-in is already in progress.");
            }

            _signInCancellation = signInCancellation;
        }

        var stateGateAcquired = false;
        try
        {
            await _stateGate.WaitAsync(signInCancellation.Token);
            stateGateAcquired = true;
            var token = signInCancellation.Token;
            var deviceCode = await _oauthClient.RequestDeviceCodeAsync(_requiredScopes, token);
            await showUserCode(deviceCode);

            var tokenSet = await PollDeviceCodeAsync(deviceCode, token);
            var validation = await ValidateTokenAsync(tokenSet.AccessToken, token);

            await _tokenStore.SaveAsync(tokenSet, token);
            SetConnected(tokenSet.AccessToken, validation);
            Raise(validation.Login, true, $"Connected as {validation.Login}.");
            return true;
        }
        finally
        {
            if (stateGateAcquired)
            {
                _stateGate.Release();
            }

            lock (_signInSync)
            {
                if (ReferenceEquals(_signInCancellation, signInCancellation))
                {
                    _signInCancellation = null;
                }
            }
        }
    }

    public async Task<bool> TryRefreshAsync(CancellationToken cancellationToken = default)
    {
        await _stateGate.WaitAsync(cancellationToken);
        try
        {
            try
            {
                var (replacement, validation) = await RefreshAndValidateAsync(cancellationToken, BroadcasterId);
                if (replacement is null)
                {
                    ClearSession();
                    Raise(null, false, "Your Twitch sign-in needs to be renewed. Sign in again.");
                    return false;
                }

                SetConnected(replacement.AccessToken, validation!);
                Raise(validation!.Login, true, $"Twitch sign-in renewed for {validation.Login}.");
                return true;
            }
            catch (TwitchAuthorizationException)
            {
                ClearSession();
                Raise(null, false, "Your Twitch sign-in needs to be renewed. Sign in again.");
                return false;
            }
            catch (TwitchConfigurationException)
            {
                ClearSession();
                Raise(null, false, "Your Twitch sign-in needs to be renewed. Sign in again.");
                return false;
            }
            catch (TwitchHttpException exception) when (!exception.IsTransient)
            {
                ClearSession();
                Raise(null, false, "Your Twitch sign-in needs to be renewed. Sign in again.");
                return false;
            }
        }
        finally
        {
            _stateGate.Release();
        }
    }

    public async Task<TokenValidationOutcome> ValidateNowAsync(CancellationToken cancellationToken = default)
    {
        await _stateGate.WaitAsync(cancellationToken);
        try
        {
            if (AccessToken is null)
            {
                Raise(null, false, "Connect your Twitch account in Settings to get started.");
                return TokenValidationOutcome.NotConnected;
            }

            try
            {
                var validation = await ValidateTokenAsync(AccessToken, cancellationToken);
                SetConnected(AccessToken, validation);
                Raise(validation.Login, true, $"Connected as {validation.Login}.");
                return TokenValidationOutcome.Connected;
            }
            catch (TwitchHttpException exception) when (exception.IsUnauthorized)
            {
                TwitchTokenSet? replacement;
                TwitchTokenValidation? refreshedValidation = null;
                try
                {
                    (replacement, refreshedValidation) = await RefreshAndValidateAsync(
                        cancellationToken, BroadcasterId);
                }
                catch (TwitchTransportException)
                {
                    Raise(BroadcasterLogin, IsConnected,
                        "Couldn't renew your Twitch sign-in. Check your connection and try again.");
                    return TokenValidationOutcome.ValidationUnavailable;
                }
                catch (TwitchHttpException refreshException) when (refreshException.IsTransient)
                {
                    Raise(BroadcasterLogin, IsConnected,
                        "Couldn't renew your Twitch sign-in. Check your connection and try again.");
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
                    Raise(null, false, "Your Twitch sign-in expired or was revoked. Sign in again.");
                    return TokenValidationOutcome.ReconnectRequired;
                }

                AccessToken = replacement.AccessToken;
                try
                {
                    var validation = refreshedValidation ?? await ValidateTokenAsync(AccessToken, cancellationToken);
                    SetConnected(AccessToken, validation);
                    Raise(validation.Login, true, $"Twitch sign-in renewed for {validation.Login}.");
                    return TokenValidationOutcome.RefreshedAndConnected;
                }
                catch (TwitchHttpException secondException) when (secondException.IsUnauthorized)
                {
                    ClearSession();
                    Raise(null, false, "Your Twitch sign-in expired or was revoked. Sign in again.");
                    return TokenValidationOutcome.ReconnectRequired;
                }
                catch (TwitchAuthorizationException)
                {
                    ClearSession();
                    Raise(null, false, "This Twitch sign-in is no longer valid. Sign in again.");
                    return TokenValidationOutcome.ReconnectRequired;
                }
                catch (TwitchTransportException)
                {
                    Raise(BroadcasterLogin, IsConnected,
                        "Couldn't check your Twitch sign-in. Check your connection and try again.");
                    return TokenValidationOutcome.ValidationUnavailable;
                }
                catch (TwitchHttpException secondException) when (secondException.IsTransient)
                {
                    Raise(BroadcasterLogin, IsConnected,
                        "Couldn't check your Twitch sign-in. Check your connection and try again.");
                    return TokenValidationOutcome.ValidationUnavailable;
                }
                catch (TwitchHttpException)
                {
                    ClearSession();
                    Raise(null, false, "Your Twitch sign-in is no longer valid. Sign in again.");
                    return TokenValidationOutcome.ReconnectRequired;
                }
                catch (TwitchProtocolException)
                {
                    Raise(BroadcasterLogin, IsConnected,
                        "Couldn't check your Twitch sign-in. Check your connection and try again.");
                    return TokenValidationOutcome.ValidationUnavailable;
                }
            }
            catch (TwitchAuthorizationException)
            {
                ClearSession();
                Raise(null, false, "This Twitch sign-in is no longer valid. Sign in again.");
                return TokenValidationOutcome.ReconnectRequired;
            }
            catch (TwitchHttpException exception) when (exception.IsTransient)
            {
                Raise(BroadcasterLogin, IsConnected, "Couldn't check your Twitch sign-in. Check your connection and try again.");
                return TokenValidationOutcome.ValidationUnavailable;
            }
            catch (TwitchHttpException)
            {
                ClearSession();
                Raise(null, false, "Your Twitch sign-in is no longer valid. Sign in again.");
                return TokenValidationOutcome.ReconnectRequired;
            }
            catch (TwitchTransportException)
            {
                Raise(BroadcasterLogin, IsConnected, "Couldn't check your Twitch sign-in. Check your connection and try again.");
                return TokenValidationOutcome.ValidationUnavailable;
            }
            catch (TwitchProtocolException)
            {
                Raise(BroadcasterLogin, IsConnected, "Couldn't check your Twitch sign-in. Check your connection and try again.");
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
        CancelSignIn();
        CancelRestore();
        await _stateGate.WaitAsync(cancellationToken);
        try
        {
            ClearSession();
            await _tokenStore.DeleteAsync(cancellationToken);
            Raise(null, false, "Signed out of Twitch.");
        }
        finally
        {
            _stateGate.Release();
        }
    }

    public void CancelSignIn()
    {
        CancellationTokenSource? cancellation;
        lock (_signInSync)
        {
            cancellation = _signInCancellation;
        }

        try
        {
            cancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void CancelRestore()
    {
        CancellationTokenSource[] pending;
        lock (_restoreSync)
        {
            pending = _restoreCancellations.ToArray();
        }

        foreach (var cancellation in pending)
        {
            try
            {
                cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private async Task<(TwitchTokenSet? Token, TwitchTokenValidation? Validation)> RefreshAndValidateAsync(
        CancellationToken cancellationToken,
        string? expectedBroadcasterId)
    {
        TwitchTokenValidation? validation = null;
        var replacement = await _refreshCoordinator.RefreshStoredAsync(
            cancellationToken,
            async (candidate, token) =>
            {
                validation = await ValidateTokenAsync(candidate.AccessToken, token);
                EnsureBroadcaster(validation, expectedBroadcasterId);
            });

        if (replacement is not null && validation is null)
        {
            validation = await ValidateTokenAsync(replacement.AccessToken, cancellationToken);
            EnsureBroadcaster(validation, expectedBroadcasterId);
        }

        return (replacement, validation);
    }

    private static void EnsureBroadcaster(TwitchTokenValidation validation, string? expectedBroadcasterId)
    {
        if (expectedBroadcasterId is not null &&
            !string.Equals(expectedBroadcasterId, validation.UserId, StringComparison.Ordinal))
        {
            throw new TwitchAuthorizationException("The refreshed token belongs to a different Twitch account.");
        }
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
        var changed = !string.Equals(BroadcasterId, validation.UserId, StringComparison.Ordinal);
        AccessToken = accessToken;
        BroadcasterId = validation.UserId;
        BroadcasterLogin = validation.Login;
        _restoreRetryRequired = false;
        if (changed)
        {
            Interlocked.Increment(ref _generation);
        }
    }

    private void ClearSession()
    {
        _restoreRetryRequired = false;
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
