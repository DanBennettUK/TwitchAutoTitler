using System.IO;
using System.Net.Http;
using TwitchAutoTitler.Core;
using TwitchAutoTitler.Infrastructure;

namespace TwitchAutoTitler.App;

/// <summary>
/// Composition root: builds the Twitch session, observation adapter, and update
/// coordinator from local configuration. Constructing this class performs no
/// network I/O; connections happen only when the user signs in or a tick runs.
/// </summary>
public sealed class CompositionRoot
{
    public const string DefaultClientIdSettingName = "TwitchClientId";

    private readonly string _dataDirectory;

    public CompositionRoot(string? dataDirectory = null)
    {
        _dataDirectory = dataDirectory
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TwitchAutoTitler");
        Directory.CreateDirectory(_dataDirectory);
    }

    public string DataDirectory => _dataDirectory;

    public string RulesPath => Path.Combine(_dataDirectory, "rules.json");

    public string ClientIdPath => Path.Combine(_dataDirectory, "client-id.txt");

    public string ObsPasswordPath => Path.Combine(_dataDirectory, "obs-password.bin");

    /// <summary>Reads the public client ID from local settings, or null when unset.</summary>
    public string? LoadClientId()
    {
        try
        {
            var clientId = File.ReadAllText(ClientIdPath).Trim();
            return string.IsNullOrWhiteSpace(clientId) ? null : clientId;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void SaveClientId(string clientId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        var temporaryPath = $"{ClientIdPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporaryPath, clientId.Trim());
            File.Move(temporaryPath, ClientIdPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    public string? LoadObsPassword() =>
        new DpapiSecretStore(ObsPasswordPath, "TwitchAutoTitler/v1/obs-password").Load();

    public void SaveObsPassword(string? password) =>
        new DpapiSecretStore(ObsPasswordPath, "TwitchAutoTitler/v1/obs-password").Save(password);

    /// <summary>
    /// Builds the runtime graph. Returns null when no client ID is configured —
    /// the UI must show setup guidance instead of a half-wired runtime.
    /// </summary>
    public AppRuntime? Build()
    {
        var clientId = LoadClientId();
        if (string.IsNullOrWhiteSpace(clientId))
        {
            return null;
        }

        var oauthOptions = new TwitchOAuthOptions(clientId);
        var apiOptions = new TwitchApiOptions(clientId);
        var oauthClient = new TwitchOAuthClient(new HttpClient(oAuthHandler()), oauthOptions);
        var apiClient = new TwitchApiClient(new HttpClient(apiHandler()), apiOptions);
        var tokenStore = new DpapiTokenStore(_dataDirectory);
        var refreshCoordinator = new TwitchTokenRefreshCoordinator(oauthClient, tokenStore);
        var session = new TwitchSession(
            oauthClient, tokenStore, refreshCoordinator, oauthOptions.RequiredScopes);

        var coordinator = new CategoryUpdateCoordinator(
            apiClient,
            apiClient,
            async (_, cancellationToken) =>
            {
                if (!await session.TryRefreshAsync(cancellationToken))
                {
                    return null;
                }

                return session.AccessToken;
            },
            TimeProvider.System);

        var twitchAdapter = new TwitchObservationAdapter(
            apiClient,
            () => session.AccessToken ?? string.Empty,
            () => session.BroadcasterId ?? string.Empty);

        return new AppRuntime(session, twitchAdapter, coordinator, apiClient, RulesPath, LoadObsPassword);
    }

    private static HttpMessageHandler oAuthHandler() => new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    };

    private static HttpMessageHandler apiHandler() => new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    };
}

/// <summary>The wired runtime graph handed to the UI.</summary>
public sealed record AppRuntime(
    TwitchSession Session,
    TwitchObservationAdapter TwitchAdapter,
    CategoryUpdateCoordinator Coordinator,
    ITwitchApiReader ApiReader,
    string RulesPath,
    Func<string?> ObsPasswordProvider)
{
    private AutomationLoop? _loop;
    private TokenValidationScheduler? _validationScheduler;

    /// <summary>
    /// Lazily builds the automation loop on first use so the UI can construct
    /// the runtime before the tray host starts ticking.
    /// </summary>
    public AutomationLoop GetOrCreateLoop()
    {
        if (_loop is not null)
        {
            return _loop;
        }

        _loop = new AutomationLoop(
            new AutomationRuntime(
                new WindowsProcessObservationProvider(),
                new ObsObservationAdapter(() => new ObsWebSocketClient(password: ObsPasswordProvider())),
                TwitchAdapter,
                Coordinator),
            Session,
            new RuleConfigurationStore(),
            RulesPath);
        return _loop;
    }

    /// <summary>
    /// Lazily builds the hourly token-validation scheduler (PLAN.md §6: validate
    /// at startup and hourly; on revoked authorization stop writes and show
    /// reconnect).
    /// </summary>
    public TokenValidationScheduler GetOrCreateValidationScheduler()
    {
        if (_validationScheduler is not null)
        {
            return _validationScheduler;
        }

        _validationScheduler = new TokenValidationScheduler(Session);
        return _validationScheduler;
    }

    public Task ClearManualHoldAsync() => GetOrCreateLoop().ClearManualHoldAsync();

    public Task SignOutAsync() => GetOrCreateLoop().SignOutAsync();

    public Task ReloadRulesAsync() => GetOrCreateLoop().ReloadRulesAsync();
}
