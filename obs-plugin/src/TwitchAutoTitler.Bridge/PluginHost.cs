using System.Net.Http;
using System.Threading.Channels;
using TwitchAutoTitler.Core;
using TwitchAutoTitler.Infrastructure;

namespace TwitchAutoTitler.Bridge;

public sealed class PluginHost
{
    private static readonly string WindowsDirectoryPrefix = ResolveWindowsDirectoryPrefix();
    private static readonly string[] EditionSuffixes =
    [
        "Game of the Year Edition",
        "GOTY Edition",
        "Definitive Edition",
        "Ultimate Edition",
        "Complete Edition",
        "Anniversary Edition",
        "Enhanced Edition",
        "Special Edition",
        "Deluxe Edition",
        "Standard Edition",
        "Director's Cut",
        "Directors Cut",
        "Remastered",
        "Enhanced"
    ];

    private readonly string _directory;
    private readonly Lazy<SteamInstalledGameCatalog> _steamGames;
    private readonly IProcessObservationProvider? _processProvider;
    private readonly object _sync = new();
    private readonly NativeObsProvider _obs = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _commands = new(1, 1);
    private readonly List<string> _history = new();
    private readonly HashSet<string> _gameDiscoveryInFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _gameDiscoveryChecked = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _gameDiscoveryRetryAfter = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Task> _work = new();
    private readonly Channel<PluginCommand> _queue = Channel.CreateBounded<PluginCommand>(
        new BoundedChannelOptions(32) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private AutomationLoop? _loop;
    private TwitchSession? _session;
    private TwitchApiClient? _api;
    private TokenValidationScheduler? _validator;
    private HttpClient? _oauthHttp;
    private HttpClient? _apiHttp;
    private Task? _maintenance;
    private Task? _signIn;
    private AutomationRules _rules = new();
    private RuntimeTickResult? _tick;
    private string _clientId, _status = "Starting local preview…", _error = "";
    private string _userCode = "", _verificationUrl = "";
    private PublicCategory[] _categories = [];
    private string[] _historySnapshot = [];
    private string[] _userProcessesSnapshot = [];
    private int _busy;
    private int _stopping;

    public PluginHost(
        string directory,
        string? clientId = null,
        SteamInstalledGameCatalog? steamGames = null,
        IProcessObservationProvider? processProvider = null)
    {
        _directory = Path.GetFullPath(directory);
        _steamGames = new Lazy<SteamInstalledGameCatalog>(
            () => steamGames ?? new SteamInstalledGameCatalog(),
            LazyThreadSafetyMode.ExecutionAndPublication);
        _processProvider = processProvider;
        var configuredClientId = clientId?.Trim() ?? "";
        _clientId = configuredClientId.Length is > 0 and <= 128 && configuredClientId.All(char.IsAsciiLetterOrDigit)
            ? configuredClientId : "";
        Directory.CreateDirectory(_directory);
    }

    public void Start() => Track(Task.Run(async () =>
    {
        await _commands.WaitAsync(_stop.Token);
        try
        {
            await BuildAsync(_clientId);
            _maintenance = Task.Run(MaintainAsync);
        }
        catch (OperationCanceledException) { }
        catch (Exception) { ReportError("The plugin could not initialize. Check access to its settings folder."); }
        finally { _commands.Release(); }
        try
        {
            await foreach (var command in _queue.Reader.ReadAllAsync(_stop.Token)) await ExecuteAsync(command);
        }
        catch (OperationCanceledException) { }
    }));

    public void Observe(ObsInput input)
    {
        if (_obs.Push(input) && _loop is { } loop)
            Track(InvalidateSafelyAsync(loop));
    }

    private async Task InvalidateSafelyAsync(AutomationLoop loop)
    {
        try { await loop.InvalidateObservationAsync(_stop.Token); }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    public bool Submit(PluginCommand command)
    {
        if (Volatile.Read(ref _stopping) != 0) return false;
        if (command.Action == "cancel_sign_in") _session?.CancelSignIn();
        if (ChangesDecision(command))
        {
            _obs.HoldForCommand();
            _loop?.CancelPendingObservation();
        }
        if (command.Action == "sign_out")
        {
            _session?.CancelSignIn();
            _session?.CancelRestore();
        }
        Interlocked.Increment(ref _busy);
        if (_queue.Writer.TryWrite(command)) return true;
        Interlocked.Decrement(ref _busy);
        if (ChangesDecision(command)) _obs.ReleaseCommandHold();
        return false;
    }

    private async Task ExecuteAsync(PluginCommand command)
    {
        var acquired = false;
        try
        {
            await _commands.WaitAsync(_stop.Token);
            acquired = true;
            var loop = _loop ?? throw new InvalidOperationException("The plugin is still starting.");
            lock (_sync) _error = "";
            switch (command.Action)
            {
                case "enable":
                    _rules = await loop.SetAutomationEnabledAsync(command.Value, _stop.Token);
                    Record(command.Value ? "Automatic category changes enabled." : "Preview mode enabled.");
                    break;
                case "pause":
                    _rules = await loop.SetPausedAsync(command.Value, _stop.Token);
                    Record(command.Value ? "Automation paused." : "Automation resumed.");
                    break;
                case "resume":
                    await loop.ClearManualHoldAsync(_stop.Token);
                    _rules = await loop.SetPausedAsync(false, _stop.Token);
                    Record("Checking Twitch before automation resumes.");
                    break;
                case "pin":
                    _rules = await loop.SetPinnedCategoryAsync(Required(command.Id), Required(command.Name), _stop.Token);
                    Record("Pinned category for this OBS session.");
                    break;
                case "unpin":
                    _rules = await loop.ReleasePinAsync(_stop.Token);
                    Record("Category pin cleared.");
                    break;
                case "rules":
                    var edit = command.Rules ?? throw new InvalidDataException("No rules supplied.");
                    _rules = await loop.UpdateRulesAsync(current => edit with
                    {
                        AutomationEnabled = current.AutomationEnabled,
                        Paused = current.Paused,
                        Pin = current.Pin
                    }, _stop.Token);
                    lock (_sync)
                    {
                        _gameDiscoveryChecked.Clear();
                        _gameDiscoveryRetryAfter.Clear();
                    }
                    Record("Game and scene rules saved.");
                    break;
                case "sign_in":
                    if (string.IsNullOrWhiteSpace(_clientId))
                        throw new InvalidDataException("Twitch sign-in isn't available in this build.");
                    if (_signIn is { IsCompleted: false }) break;
                    await loop.SetAutomationEnabledAsync(false, _stop.Token);
                    _signIn = SignInAsync(_session!);
                    Track(_signIn);
                    break;
                case "cancel_sign_in":
                    _session?.CancelSignIn();
                    break;
                case "sign_out":
                    _session?.CancelSignIn();
                    _session?.CancelRestore();
                    _rules = await loop.SetAutomationEnabledAsync(false, _stop.Token);
                    await loop.SignOutAsync(_stop.Token);
                    lock (_sync) { _categories = []; _userCode = ""; _verificationUrl = ""; }
                    Record("Signed out of Twitch. Automatic category changes are off.");
                    break;
                case "search":
                    lock (_sync) _categories = [];
                    if (_session?.IsConnected != true) throw new InvalidDataException("Connect your Twitch account before searching categories.");
                    var query = Required(command.Text);
                    IReadOnlyList<TwitchCategory> results;
                    try { results = await _api!.SearchCategoriesAsync(_session.AccessToken!, query, cancellationToken: _stop.Token); }
                    catch (TwitchHttpException error) when (error.IsUnauthorized)
                    {
                        if (!await _session.TryRefreshAsync(_stop.Token)) throw new InvalidDataException("Sign in to Twitch again to search.");
                        results = await _api!.SearchCategoriesAsync(_session.AccessToken!, query, cancellationToken: _stop.Token);
                    }
                    lock (_sync) _categories = results.Select(c => new PublicCategory(c.Id, c.Name)).ToArray();
                    Record(results.Count == 0 ? "No categories found." : "Categories found. Choose one from the list.");
                    break;
                default: throw new InvalidDataException("Unknown plugin command.");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is InvalidDataException or ArgumentException)
        {
            ReportError(error.Message);
        }
        catch (TwitchHttpException error) { ReportError($"Twitch returned error {error.StatusCode}. Check your connection and sign-in, then try again."); }
        catch (Exception) { ReportError("Couldn't complete that action. Check your connection and try again."); }
        finally
        {
            if (acquired) _commands.Release();
            if (ChangesDecision(command)) _obs.ReleaseCommandHold();
            Interlocked.Decrement(ref _busy);
        }
    }

    private async Task BuildAsync(string clientId)
    {
        _clientId = clientId;
        _oauthHttp = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(10) });
        _apiHttp = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(10) });
        var options = new TwitchOAuthOptions(clientId);
        var oauth = new TwitchOAuthClient(_oauthHttp, options);
        _api = new TwitchApiClient(_apiHttp, new TwitchApiOptions(clientId));
        var store = new DpapiTokenStore(_directory);
        var session = new TwitchSession(oauth, store, new TwitchTokenRefreshCoordinator(oauth, store), options.RequiredScopes);
        _session = session;
        session.StateChanged += (_, _, message) => Record(message);
        var adapter = new TwitchObservationAdapter(_api, () => session.AccessToken ?? "", () => session.BroadcasterId ?? "",
            refreshAuthorization: token => session.TryRefreshAsync(token));
        var coordinator = new CategoryUpdateCoordinator(_api, _api,
            async (_, token) => await session.TryRefreshAsync(token) ? session.AccessToken : null);
        var runtime = new AutomationRuntime(_processProvider ?? new WindowsProcessObservationProvider(), _obs, adapter, coordinator);
        var loop = new AutomationLoop(runtime, session, new RuleConfigurationStore(), Path.Combine(_directory, "rules.json"));
        _loop = loop;
        _validator = new TokenValidationScheduler(session);
        loop.RulesError += ReportError;
        loop.RulesRecovered += Record;
        loop.TickCompleted += (tick, rules) =>
        {
            var userProcesses = ComputeUserProcessPaths(tick.Processes);
            lock (_sync)
            {
                _tick = tick;
                _userProcessesSnapshot = userProcesses;
                if (rules is not null) _rules = rules;
                _status = tick.Evaluation.Decision.Explanation;
            }
            if (tick.Update is { } update) Record(update.Explanation);
            QueueGameDiscovery(tick, rules);
        };
        await loop.ReloadRulesAsync(_stop.Token);
        if (loop.CurrentRules is not null)
        {
            _rules = await loop.SetAutomationEnabledAsync(false, _stop.Token);
            var normalized = await Task.Run(() => NormalizeSteamMappings(_rules, _steamGames.Value), _stop.Token);
            if (!MappingsEqual(_rules.Mappings, normalized.Mappings))
                _rules = await loop.UpdateRulesAsync(_ => normalized, _stop.Token);
        }
        loop.Start();
        if (!string.IsNullOrWhiteSpace(clientId)) await session.TryRestoreAsync(_stop.Token);
    }

    private void QueueGameDiscovery(RuntimeTickResult tick, AutomationRules? rules)
    {
        if (_api is null || _loop is null || _session?.IsConnected != true || tick.Processes is null)
        {
            return;
        }

        var process = tick.Processes.FirstOrDefault(observation =>
            observation.IsRunning && observation.IsForeground && observation.Instance.IsValid);
        if (process is null)
        {
            return;
        }

        var identity = process.Instance.ExecutableIdentity;
        if ((rules?.Mappings ?? Array.Empty<GameMapping>()).Any(mapping =>
                mapping.AllExecutableIdentities.Any(mapped => IdentityMatches(mapped, identity))))
        {
            return;
        }

        lock (_sync)
        {
            if (_gameDiscoveryInFlight.Contains(identity) || _gameDiscoveryChecked.Contains(identity) ||
                (_gameDiscoveryRetryAfter.TryGetValue(identity, out var retryAfter) && retryAfter > DateTimeOffset.UtcNow))
            {
                return;
            }

            _gameDiscoveryInFlight.Add(identity);
        }

        Track(DiscoverGameAsync(process));
    }

    private async Task DiscoverGameAsync(ProcessObservation process)
    {
        var identity = process.Instance.ExecutableIdentity;
        try
        {
            var steamGame = await Task.Run(
                () => _steamGames.Value.FindGameForExecutable(identity),
                _stop.Token);
            if (steamGame is null)
            {
                lock (_sync) _gameDiscoveryChecked.Add(identity);
                return;
            }

            var displayName = steamGame.Name;
            if (_session?.IsConnected != true)
            {
                return;
            }

            var (searched, category) = await FindGameCategoryAsync(displayName, _stop.Token);
            if (!searched || _session?.IsConnected != true)
            {
                return;
            }

            if (category is null)
            {
                lock (_sync) _gameDiscoveryChecked.Add(identity);
                return;
            }

            await _commands.WaitAsync(_stop.Token);
            try
            {
                var loop = _loop ?? throw new InvalidOperationException("The plugin is still starting.");
                var current = loop.CurrentRules ?? _rules;
                var mappings = (current.Mappings ?? Array.Empty<GameMapping>()).ToList();
                var existingIndex = mappings.FindIndex(mapping =>
                    string.Equals(mapping.SteamAppId, steamGame.AppId, StringComparison.Ordinal) &&
                    string.Equals(mapping.CategoryId, category.Id, StringComparison.Ordinal));
                if (existingIndex >= 0)
                {
                    var existing = mappings[existingIndex];
                    if (!existing.AllExecutableIdentities.Any(mapped => IdentityMatches(mapped, identity)))
                    {
                        var aliases = existing.AllExecutableIdentities
                            .Append(identity)
                            .Where(mapped => !string.Equals(mapped, existing.ExecutableIdentity, StringComparison.OrdinalIgnoreCase))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToArray();
                        var aliasExcluded = (current.BlacklistedExecutableIdentities ?? Array.Empty<string>())
                            .Any(blocked => IdentityMatches(blocked, identity));
                        mappings[existingIndex] = existing with
                        {
                            AdditionalExecutableIdentities = aliases.Length == 0 ? null : aliases,
                            Enabled = existing.Enabled && !aliasExcluded
                        };
                        _rules = await loop.UpdateRulesAsync(currentRules => currentRules with { Mappings = mappings }, _stop.Token);
                        Record($"Found another executable for {displayName}. It shares the existing game entry.");
                    }

                    lock (_sync) _gameDiscoveryChecked.Add(identity);
                    return;
                }

                if (mappings.Any(mapping =>
                        mapping.AllExecutableIdentities.Any(mapped => IdentityMatches(mapped, identity))))
                {
                    lock (_sync) _gameDiscoveryChecked.Add(identity);
                    return;
                }

                var wasExcluded = (current.BlacklistedExecutableIdentities ?? Array.Empty<string>())
                    .Any(blocked => IdentityMatches(blocked, identity));
                var discovered = new GameMapping(identity, displayName, category.Id, category.Name, Enabled: !wasExcluded)
                {
                    SteamAppId = steamGame.AppId
                };
                _rules = await loop.UpdateRulesAsync(existing => existing with
                {
                    Mappings = mappings.Append(discovered).ToArray()
                }, _stop.Token);
                lock (_sync) _gameDiscoveryChecked.Add(identity);
                Record(wasExcluded
                    ? $"Found {displayName} ({category.Name}). It remains turned off."
                    : $"Found {displayName}. Twitch category: {category.Name}.");
            }
            finally
            {
                _commands.Release();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (TwitchHttpException)
        {
            lock (_sync) _gameDiscoveryRetryAfter[identity] = DateTimeOffset.UtcNow.AddMinutes(1);
        }
        catch (Exception)
        {
            lock (_sync) _gameDiscoveryRetryAfter[identity] = DateTimeOffset.UtcNow.AddMinutes(1);
        }
        finally
        {
            lock (_sync) _gameDiscoveryInFlight.Remove(identity);
        }
    }

    private async Task<(bool Searched, TwitchCategory? Category)> FindGameCategoryAsync(
        string gameName,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(gameName)) return (true, null);
        var results = await SearchCategoriesWithRefreshAsync(gameName, cancellationToken);
        if (results is null) return (false, null);
        var normalizedQuery = NormalizeGameName(gameName);
        var exact = results.FirstOrDefault(category => NormalizeGameName(category.Name) == normalizedQuery);
        if (exact is not null) return (true, exact);

        var baseTitle = StripEditionSuffix(gameName);
        var normalizedBase = NormalizeGameName(baseTitle);
        if (normalizedBase.Length < 2 || normalizedBase == normalizedQuery)
        {
            return (true, null);
        }

        var inInitial = results.FirstOrDefault(category => NormalizeGameName(category.Name) == normalizedBase);
        if (inInitial is not null) return (true, inInitial);

        var fallbackResults = await SearchCategoriesWithRefreshAsync(baseTitle, cancellationToken);
        if (fallbackResults is null) return (false, null);
        return (true, fallbackResults.FirstOrDefault(category => NormalizeGameName(category.Name) == normalizedBase));
    }

    public static string StripEditionSuffix(string gameName)
    {
        var trimmed = (gameName ?? string.Empty)
            .Replace("™", "", StringComparison.Ordinal)
            .Replace("®", "", StringComparison.Ordinal)
            .Trim();
        foreach (var suffix in EditionSuffixes)
        {
            if (!trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) || trimmed.Length <= suffix.Length)
            {
                continue;
            }

            var prefix = trimmed[..^suffix.Length].TrimEnd(' ', ':', '-', '–', '—');
            if (prefix.Length >= 2)
            {
                return prefix;
            }
        }

        return trimmed;
    }

    private async Task<IReadOnlyList<TwitchCategory>?> SearchCategoriesWithRefreshAsync(
        string query,
        CancellationToken cancellationToken)
    {
        var session = _session;
        var api = _api;
        if (session?.IsConnected != true || api is null || string.IsNullOrWhiteSpace(session.AccessToken))
        {
            return null;
        }

        try
        {
            return await api.SearchCategoriesAsync(session.AccessToken, query, cancellationToken: cancellationToken);
        }
        catch (TwitchHttpException error) when (error.IsUnauthorized)
        {
            if (!await session.TryRefreshAsync(cancellationToken) || string.IsNullOrWhiteSpace(session.AccessToken))
            {
                return null;
            }

            return await api.SearchCategoriesAsync(session.AccessToken, query, cancellationToken: cancellationToken);
        }
    }

    private static string NormalizeGameName(string value) =>
        string.Concat(value.Where(char.IsLetterOrDigit)).ToUpperInvariant();

    private static AutomationRules NormalizeSteamMappings(AutomationRules rules, SteamInstalledGameCatalog catalog)
    {
        var blacklist = rules.BlacklistedExecutableIdentities ?? Array.Empty<string>();
        var mappings = new List<GameMapping>();
        foreach (var source in rules.Mappings ?? Array.Empty<GameMapping>())
        {
            var identities = source.AllExecutableIdentities.ToArray();
            var steamGame = identities
                .Select(catalog.FindGameForExecutable)
                .FirstOrDefault(game => game is not null);
            var appId = source.SteamAppId ?? steamGame?.AppId;
            var mapping = source with
            {
                SteamAppId = appId,
                Enabled = source.Enabled && !identities.Any(identity =>
                    blacklist.Any(blocked => IdentityMatches(blocked, identity)))
            };

            var matchIndex = string.IsNullOrWhiteSpace(appId)
                ? -1
                : mappings.FindIndex(existing =>
                    string.Equals(existing.SteamAppId, appId, StringComparison.Ordinal) &&
                    string.Equals(existing.CategoryId, mapping.CategoryId, StringComparison.Ordinal));
            if (matchIndex < 0)
            {
                mappings.Add(mapping);
                continue;
            }

            var prior = mappings[matchIndex];
            var allIdentities = prior.AllExecutableIdentities
                .Concat(mapping.AllExecutableIdentities)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var aliases = allIdentities
                .Where(identity => !string.Equals(identity, prior.ExecutableIdentity, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            mappings[matchIndex] = prior with
            {
                SteamAppId = appId,
                AdditionalExecutableIdentities = aliases.Length == 0 ? null : aliases,
                Enabled = prior.Enabled && mapping.Enabled,
                Priority = Math.Max(prior.Priority, mapping.Priority)
            };
        }

        return rules with { Mappings = mappings };
    }

    private static bool MappingsEqual(IReadOnlyList<GameMapping>? left, IReadOnlyList<GameMapping>? right)
    {
        var a = left ?? Array.Empty<GameMapping>();
        var b = right ?? Array.Empty<GameMapping>();
        return a.Count == b.Count && a.Zip(b).All(pair =>
            string.Equals(pair.First.ExecutableIdentity, pair.Second.ExecutableIdentity, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(pair.First.DisplayName, pair.Second.DisplayName, StringComparison.Ordinal) &&
            string.Equals(pair.First.CategoryId, pair.Second.CategoryId, StringComparison.Ordinal) &&
            string.Equals(pair.First.CategoryName, pair.Second.CategoryName, StringComparison.Ordinal) &&
            pair.First.Priority == pair.Second.Priority && pair.First.Enabled == pair.Second.Enabled &&
            string.Equals(pair.First.SteamAppId, pair.Second.SteamAppId, StringComparison.Ordinal) &&
            pair.First.AllExecutableIdentities.SequenceEqual(pair.Second.AllExecutableIdentities, StringComparer.OrdinalIgnoreCase));
    }

    private static bool IdentityMatches(string configuredIdentity, string observedIdentity)
    {
        if (string.Equals(configuredIdentity.Trim(), observedIdentity.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return !Path.IsPathRooted(configuredIdentity) &&
               string.Equals(Path.GetFileName(configuredIdentity), Path.GetFileName(observedIdentity),
                   StringComparison.OrdinalIgnoreCase);
    }

    private async Task SignInAsync(TwitchSession session)
    {
        try
        {
            await session.SignInAsync(code =>
            {
                var uri = code.VerificationUri;
                if (uri.Scheme != "https" || (uri.Host != "www.twitch.tv" && uri.Host != "twitch.tv" && uri.Host != "id.twitch.tv"))
                    throw new InvalidDataException("Twitch returned an unexpected sign-in address.");
                lock (_sync) { _userCode = code.UserCode; _verificationUrl = uri.AbsoluteUri; }
                Record("Open Twitch in your browser and enter the code shown in Settings.");
                return Task.CompletedTask;
            }, _stop.Token);
        }
        catch (OperationCanceledException) { Record("Sign-in cancelled."); }
        catch (Exception) { ReportError("Twitch sign-in failed or expired. Start again from Settings."); }
        finally { lock (_sync) { _userCode = ""; _verificationUrl = ""; } }
    }

    private async Task MaintainAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), _stop.Token);
                if (!await _commands.WaitAsync(0, _stop.Token)) continue;
                try
                {
                    if (_session is not null && !_session.IsSignInInProgress && !string.IsNullOrWhiteSpace(_clientId))
                    {
                        if (_session.ShouldRetryRestore) await _session.TryRestoreAsync(_stop.Token);
                        if (_validator is not null) await _validator.TickAsync(_stop.Token);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { ReportError("Twitch session check failed; reconnection may be needed."); }
                finally { _commands.Release(); }
            }
        }
        catch (OperationCanceledException) { }
    }

    public PluginSnapshot Snapshot()
    {
        lock (_sync)
        {
            var tick = _tick;
            var rules = _loop?.CurrentRules ?? _rules;
            return new(rules, !string.IsNullOrWhiteSpace(_clientId), _session?.IsConnected == true, _session?.BroadcasterLogin ?? "Not connected",
                _status, _error, _userCode, _verificationUrl, _session?.IsSignInInProgress == true, Volatile.Read(ref _busy) > 0,
                tick?.Twitch?.CurrentCategoryName ?? "Not available", tick?.Evaluation.Decision.CategoryName ?? "None",
                tick?.Obs?.ProgramSceneName ?? "None", tick?.Obs?.IsStreaming == true,
                tick?.State.ManualHold == true, tick?.Evaluation.Decision.ReadyAtUtc,
                _userProcessesSnapshot,
                _categories, _historySnapshot, tick?.LastUpdate?.Explanation ?? "No category changes yet.");
        }
    }

    public void ReportError(string message)
    {
        lock (_sync) _error = message;
        Record(message);
    }

    private void Record(string message)
    {
        lock (_sync)
        {
            _history.Add($"{DateTimeOffset.Now:HH:mm:ss}  {message}");
            if (_history.Count > 100) _history.RemoveAt(0);
            _historySnapshot = _history.ToArray();
        }
    }

    private void Track(Task task)
    {
        lock (_sync) { _work.RemoveAll(t => t.IsCompleted); _work.Add(task); }
    }

    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _stopping, 1) != 0) return;
        _obs.Push(new ObsInput(false, false, null, null, [], true));
        _loop?.CancelPendingObservation();
        _stop.Cancel();
        _queue.Writer.TryComplete();
        _session?.CancelSignIn();
        _session?.CancelRestore();
        if (_loop is not null) await _loop.StopAsync();
        Task[] work;
        lock (_sync) work = _work.ToArray();
        try { await Task.WhenAll(work); } catch (OperationCanceledException) { }
        if (_maintenance is not null) await _maintenance;
        if (_loop is not null) await _loop.DisposeAsync();
        _apiHttp?.Dispose();
        _oauthHttp?.Dispose();
    }

    private static string ResolveWindowsDirectoryPrefix()
    {
        var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return string.IsNullOrWhiteSpace(windowsDir)
            ? string.Empty
            : Path.TrimEndingDirectorySeparator(windowsDir) + Path.DirectorySeparatorChar;
    }

    private static string[] ComputeUserProcessPaths(IReadOnlyList<ProcessObservation>? processes)
    {
        if (processes is null || processes.Count == 0) return [];
        return processes
            .Where(p => p.IsRunning && !string.IsNullOrWhiteSpace(p.Instance.ExecutableIdentity) &&
                        (string.IsNullOrEmpty(WindowsDirectoryPrefix) ||
                         !p.Instance.ExecutableIdentity.StartsWith(WindowsDirectoryPrefix, StringComparison.OrdinalIgnoreCase)))
            .Select(p => p.Instance.ExecutableIdentity)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string Required(string? value) => string.IsNullOrWhiteSpace(value)
        ? throw new InvalidDataException("A required value is missing.") : value.Trim();
    private static bool ChangesDecision(PluginCommand command) => command.Action is
        "pause" or "enable" or "rules" or "pin" or "unpin" or "resume" or "sign_in" or "sign_out";
}
