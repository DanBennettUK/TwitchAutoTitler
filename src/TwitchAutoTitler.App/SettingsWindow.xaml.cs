using System.IO;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TwitchAutoTitler.Core;

namespace TwitchAutoTitler.App;

public partial class SettingsWindow : System.Windows.Window
{
    private readonly CompositionRoot _composition;
    private readonly Action<AppRuntime>? _runtimeChanged;
    private readonly Action<string>? _activitySink;
    private AppRuntime? _runtime;
    private readonly Queue<string> _activity = new();
    private string? _lastActivityMessage;
    private AutomationRules? _editorRules;
    private string? _selectedMappingIdentity;
    private CancellationTokenSource? _categorySearchCancellation;
    private bool _refreshingDetectedApps;

    public SettingsWindow(
        CompositionRoot composition,
        AppRuntime? runtime,
        Action<AppRuntime>? runtimeChanged = null,
        IEnumerable<string>? previousActivity = null,
        Action<string>? activitySink = null)
    {
        _composition = composition ?? throw new ArgumentNullException(nameof(composition));
        _runtime = runtime;
        _runtimeChanged = runtimeChanged;
        _activitySink = activitySink;
        InitializeComponent();
        RulesPathText.Text = _composition.RulesPath;
        ClientIdTextBox.Text = _composition.LoadClientId() ?? string.Empty;
        SetRuntimeControls(runtime);
        UpdateObsPasswordStatus();
        foreach (var message in previousActivity ?? Array.Empty<string>())
        {
            PushActivity(message, notifySink: false);
        }
    }

    public void SetRuntime(AppRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        _runtime = runtime;
        SetRuntimeControls(runtime);
        ReportStatus("Client ID saved; the runtime is ready. Sign in with Twitch to connect.", warn: false);
    }

    public void ReportStatus(string message, bool warn, bool recordActivity = true)
    {
        Dispatcher.Invoke(() =>
        {
            StatusLine.Text = message;
            StatusLine.Foreground = warn
                ? (System.Windows.Media.Brush)FindResource("WarnBrush")
                : (System.Windows.Media.Brush)FindResource("MutedBrush");
            SetRuntimeControls(_runtime);
            if (recordActivity)
            {
                PushActivity(message);
            }
        });
    }

    public void ReportTick(RuntimeTickResult tick, AutomationRules? rules)
    {
        Dispatcher.Invoke(() =>
        {
            var decision = tick.Evaluation.Decision;
            var countdown = decision.ReadyAtUtc is { } readyAt
                ? $" Eligible in {Math.Max(0, (int)Math.Ceiling((readyAt - DateTimeOffset.UtcNow).TotalSeconds))}s (ready at {readyAt:HH:mm:ss} UTC)."
                : string.Empty;
            DecisionText.Text = $"{decision.Kind} / {decision.Reason}: {decision.Explanation}{countdown}";
            TwitchStateText.Text = tick.Twitch is { } twitch
                ? StatusText.ForTwitchObservation(twitch)
                : "Twitch state is unavailable.";
            ObsStateText.Text = tick.Obs is { } obs
                ? $"OBS: {(obs.IsConnected ? "connected" : "disconnected")}; " +
                  $"{(obs.IsStreaming ? "streaming" : "not streaming")}; " +
                  $"program scene: {obs.ProgramSceneName ?? "unknown"}."
                : "OBS state is unavailable.";
            var currentCategory = tick.Twitch?.CurrentCategoryName ?? tick.Twitch?.CurrentCategoryId ?? "unknown";
            var desiredCategory = tick.Evaluation.Decision.CategoryName ?? tick.Evaluation.Decision.CategoryId;
            CategoryStateText.Text =
                $"Current category: {currentCategory}. Candidate: {desiredCategory ?? "none"}. " +
                $"{(tick.State.ManualHold ? "Manual hold is active. " : string.Empty)}" +
                $"{(tick.IsPinned ? "A session-only pin is active. " : string.Empty)}" +
                (tick.LastUpdate is { } update ? $"Last update: {update.Outcome} — {update.Explanation}" : string.Empty);
            RefreshDetectedApps(tick.Processes);
            if (rules is not null)
            {
                RefreshPinChoices(rules);
                AutomationToggleButton.Content = rules.AutomationEnabled
                    ? "Disable automation"
                    : "Enable automation";
                PauseToggleButton.Content = rules.Paused ? "Resume automation" : "Pause automation";
                SetRuntimeControls(_runtime);
            }
        });
    }

    private void Tab_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource is not System.Windows.Controls.TabControl tabControl)
        {
            return;
        }

        if (Equals(tabControl.SelectedItem, RulesTabItem))
        {
            _ = LoadRulesEditorAsync();
        }
    }

    private async Task LoadRulesEditorAsync()
    {
        try
        {
            var rules = await LoadEditorRulesAsync();
            _editorRules = rules;
            MappingsListBox.ItemsSource = null;
            MappingsListBox.ItemsSource = rules.Mappings?.ToArray() ?? Array.Empty<GameMapping>();
            RulesSummaryText.Text = FormatRulesSummary(rules);
            RefreshPinChoices(rules);
            RemoveMappingButton.IsEnabled = MappingsListBox.SelectedItem is GameMapping;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or System.Text.Json.JsonException)
        {
            RulesSummaryText.Text = $"Rules could not be loaded: {exception.Message}";
            _editorRules = null;
            MappingsListBox.ItemsSource = null;
        }
    }

    private async Task<AutomationRules> LoadEditorRulesAsync()
    {
        if (_runtime is not null)
        {
            var loop = _runtime.GetOrCreateLoop();
            if (loop.CurrentRules is null)
            {
                await loop.ReloadRulesAsync();
            }

            if (loop.CurrentRules is not null)
            {
                return loop.CurrentRules;
            }
        }

        return File.Exists(_composition.RulesPath)
            ? await new RuleConfigurationStore().LoadAsync(_composition.RulesPath)
            : new AutomationRules();
    }

    private static string FormatRulesSummary(AutomationRules rules)
    {
        var mappings = rules.Mappings?.Count ?? 0;
        var scenes = rules.SceneRules?.Count ?? 0;
        var blacklist = rules.BlacklistedExecutableIdentities?.Count ?? 0;
        return
            $"Mappings: {mappings}. Scene rules: {scenes}. Blacklisted: {blacklist}. " +
            $"Stability delay: {rules.StabilityDelay.TotalSeconds:0}s. Cooldown: {rules.Cooldown.TotalSeconds:0}s. " +
            $"Paused: {(rules.Paused ? "yes" : "no")}. " +
            $"Automation writes: {(rules.AutomationEnabled ? "enabled" : "disabled (preview mode)")}.";
    }

    private async void OpenRulesFile_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!File.Exists(_composition.RulesPath))
            {
                await new RuleConfigurationStore().SaveAsync(
                    _composition.RulesPath, new AutomationRules());
            }

            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo("notepad.exe", $"\"{_composition.RulesPath}\"")
                {
                    UseShellExecute = true
                });
            await LoadRulesEditorAsync();
        }
        catch (Exception exception)
        {
            PushActivity($"Opening rules.json failed: {exception.Message}");
        }
    }

    private async void SearchCategories_Click(object sender, RoutedEventArgs e)
    {
        var runtime = _runtime;
        if (runtime?.CanAuthenticate != true || runtime.Session.AccessToken is not { } accessToken)
        {
            PushActivity("Sign in with Twitch before searching categories.");
            return;
        }

        var query = CategorySearchTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(query))
        {
            PushActivity("Enter a category search term first.");
            return;
        }

        _categorySearchCancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        _categorySearchCancellation = cancellation;
        try
        {
            SearchCategoriesButton.IsEnabled = false;
            var categories = await runtime.ApiReader.SearchCategoriesAsync(
                accessToken, query, first: 20, cancellation.Token);
            CategoryResultsListBox.ItemsSource = categories;
            PushActivity(categories.Count == 0
                ? "No Twitch categories matched that search."
                : $"Found {categories.Count} Twitch category matches; select one to confirm it.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            PushActivity($"Category search failed: {exception.Message}");
        }
        finally
        {
            if (ReferenceEquals(_categorySearchCancellation, cancellation))
            {
                _categorySearchCancellation = null;
                cancellation.Dispose();
                SearchCategoriesButton.IsEnabled = _runtime is not null;
            }
        }
    }

    private void CategoryResult_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CategoryResultsListBox.SelectedItem is not TwitchCategory category)
        {
            return;
        }

        CategoryIdTextBox.Text = category.Id;
        CategoryNameTextBox.Text = category.Name;
    }

    private void RefreshDetectedApps(IReadOnlyList<ProcessObservation>? processes)
    {
        if (processes is null)
        {
            return;
        }

        var selectedIdentity = (DetectedAppsComboBox.SelectedItem as DetectedAppOption)?.Identity;
        var apps = processes
            .Where(process => process.IsRunning && process.Instance.IsValid)
            .Select(process => process.Instance.ExecutableIdentity)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(identity => new DetectedAppOption(
                identity,
                Path.GetFileNameWithoutExtension(identity) is { Length: > 0 } name ? name : identity))
            .OrderBy(app => app.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(app => app.Identity, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var currentApps = DetectedAppsComboBox.ItemsSource as IReadOnlyList<DetectedAppOption>;
        if (currentApps is not null && currentApps.SequenceEqual(apps))
        {
            return;
        }

        _refreshingDetectedApps = true;
        try
        {
            DetectedAppsComboBox.ItemsSource = apps;
            DetectedAppsComboBox.SelectedItem = apps.FirstOrDefault(app =>
                string.Equals(app.Identity, selectedIdentity, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            _refreshingDetectedApps = false;
        }
    }

    private void RefreshPinChoices(AutomationRules? rules)
    {
        if (rules is null)
        {
            return;
        }

        var selectedId = (PinCategoryComboBox.SelectedItem as CategoryChoice)?.CategoryId ?? rules.Pin?.CategoryId;
        var choices = (rules.Mappings ?? Array.Empty<GameMapping>())
            .Where(mapping => mapping.Enabled && !string.IsNullOrWhiteSpace(mapping.CategoryId))
            .Select(mapping => new CategoryChoice(mapping.CategoryId!, mapping.CategoryName ?? mapping.CategoryId!))
            .Concat((rules.SceneRules ?? Array.Empty<SceneRule>())
                .Where(rule => rule.Enabled && rule.Action == SceneRuleAction.ForceCategory &&
                               !string.IsNullOrWhiteSpace(rule.CategoryId))
                .Select(rule => new CategoryChoice(rule.CategoryId!, rule.CategoryName ?? rule.CategoryId!)))
            .Concat(rules.Pin is { } pin
                ? new[] { new CategoryChoice(pin.CategoryId, pin.CategoryName) }
                : Array.Empty<CategoryChoice>())
            .GroupBy(choice => choice.CategoryId, StringComparer.Ordinal)
            .Select(group => group.First())
            .OrderBy(choice => choice.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        PinCategoryComboBox.ItemsSource = choices;
        PinCategoryComboBox.SelectedItem = choices.FirstOrDefault(choice =>
            string.Equals(choice.CategoryId, selectedId, StringComparison.Ordinal));
    }

    private async void PinCategory_Click(object sender, RoutedEventArgs e)
    {
        if (_runtime is null || PinCategoryComboBox.SelectedItem is not CategoryChoice category)
        {
            PushActivity("Choose a configured category before pinning it.");
            return;
        }

        try
        {
            var rules = await _runtime.GetOrCreateLoop().SetPinnedCategoryAsync(category.CategoryId, category.DisplayName);
            _editorRules = rules;
            RefreshPinChoices(rules);
            PushActivity($"Pinned {category.DisplayName} for this app session.");
        }
        catch (Exception exception)
        {
            PushActivity($"Pinning the category failed: {exception.Message}");
        }
    }

    private async void ReleasePin_Click(object sender, RoutedEventArgs e)
    {
        if (_runtime is null)
        {
            return;
        }

        try
        {
            var rules = await _runtime.GetOrCreateLoop().ReleasePinAsync();
            _editorRules = rules;
            RefreshPinChoices(rules);
            PushActivity("Released the session-only category pin; normal qualification starts fresh.");
        }
        catch (Exception exception)
        {
            PushActivity($"Releasing the category pin failed: {exception.Message}");
        }
    }

    private void Mapping_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MappingsListBox.SelectedItem is not GameMapping mapping)
        {
            RemoveMappingButton.IsEnabled = false;
            return;
        }

        _selectedMappingIdentity = mapping.ExecutableIdentity;
        ExecutableIdentityTextBox.Text = mapping.ExecutableIdentity;
        MappingDisplayNameTextBox.Text = mapping.DisplayName;
        MappingPriorityTextBox.Text = mapping.Priority.ToString(CultureInfo.InvariantCulture);
        MappingEnabledCheckBox.IsChecked = mapping.Enabled;
        CategoryIdTextBox.Text = mapping.CategoryId ?? string.Empty;
        CategoryNameTextBox.Text = mapping.CategoryName ?? string.Empty;
        CategorySearchTextBox.Text = mapping.CategoryName ?? string.Empty;
        RemoveMappingButton.IsEnabled = true;
    }

    private void DetectedApp_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingDetectedApps || DetectedAppsComboBox.SelectedItem is not DetectedAppOption app)
        {
            return;
        }

        _selectedMappingIdentity = null;
        MappingsListBox.SelectedItem = null;
        ExecutableIdentityTextBox.Text = app.Identity;
        MappingDisplayNameTextBox.Text = app.DisplayName;
        RemoveMappingButton.IsEnabled = false;
    }

    private void NewMapping_Click(object sender, RoutedEventArgs e)
    {
        ClearMappingEditor();
        DetectedAppsComboBox.SelectedItem = null;
    }

    private async void SaveMapping_Click(object sender, RoutedEventArgs e)
    {
        var identity = ExecutableIdentityTextBox.Text.Trim();
        var displayName = MappingDisplayNameTextBox.Text.Trim();
        var categoryId = CategoryIdTextBox.Text.Trim();
        var categoryName = CategoryNameTextBox.Text.Trim();
        if (!int.TryParse(MappingPriorityTextBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var priority) ||
            priority is < -1000 or > 1000)
        {
            PushActivity("Priority must be a whole number from -1000 to 1000.");
            return;
        }

        if (string.IsNullOrWhiteSpace(identity) || string.IsNullOrWhiteSpace(displayName) ||
            string.IsNullOrWhiteSpace(categoryId) || string.IsNullOrWhiteSpace(categoryName))
        {
            PushActivity("Executable identity, display name, category ID and category name are required.");
            return;
        }

        var mapping = new GameMapping(identity, displayName, categoryId, categoryName,
            priority, MappingEnabledCheckBox.IsChecked == true);
        try
        {
            var selectedIdentity = _selectedMappingIdentity;
            var currentRules = _editorRules ?? await LoadEditorRulesAsync();
            if (!MappingRulesEditor.TryApply(
                    currentRules, mapping, selectedIdentity, out _, out var collision))
            {
                PushActivity(MappingCollisionMessage(collision!));
                return;
            }

            await PersistRulesEditAsync(rules =>
            {
                if (!MappingRulesEditor.TryApply(
                        rules, mapping, selectedIdentity, out var updatedRules, out var latestCollision))
                {
                    throw new InvalidOperationException(MappingCollisionMessage(latestCollision!));
                }

                return updatedRules;
            });
            await LoadRulesEditorAsync();
            ClearMappingEditor();
            PushActivity($"Saved the mapping for {displayName}.");
        }
        catch (Exception exception)
        {
            PushActivity($"Saving the mapping failed: {exception.Message}");
        }
    }

    private async void RemoveMapping_Click(object sender, RoutedEventArgs e)
    {
        if (MappingsListBox.SelectedItem is not GameMapping mapping)
        {
            return;
        }

        try
        {
            await PersistRulesEditAsync(rules => rules with
            {
                Mappings = (rules.Mappings ?? Array.Empty<GameMapping>())
                    .Where(candidate => !string.Equals(
                        candidate.ExecutableIdentity, mapping.ExecutableIdentity,
                        StringComparison.OrdinalIgnoreCase))
                    .ToArray()
            });
            await LoadRulesEditorAsync();
            ClearMappingEditor();
            PushActivity($"Removed the mapping for {mapping.DisplayName}.");
        }
        catch (Exception exception)
        {
            PushActivity($"Removing the mapping failed: {exception.Message}");
        }
    }

    private async Task PersistRulesEditAsync(Func<AutomationRules, AutomationRules> update)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (_runtime is not null)
        {
            await _runtime.GetOrCreateLoop().UpdateRulesAsync(update);
            return;
        }

        var current = _editorRules ?? await LoadEditorRulesAsync();
        await new RuleConfigurationStore().SaveAsync(_composition.RulesPath, update(current));
    }

    private static string MappingCollisionMessage(GameMapping collision) =>
        $"The identity already belongs to {collision.DisplayName}; select it to edit that mapping or choose another identity.";

    private void ClearMappingEditor()
    {
        _selectedMappingIdentity = null;
        ExecutableIdentityTextBox.Clear();
        MappingDisplayNameTextBox.Clear();
        CategorySearchTextBox.Clear();
        CategoryIdTextBox.Clear();
        CategoryNameTextBox.Clear();
        MappingPriorityTextBox.Text = "0";
        MappingEnabledCheckBox.IsChecked = true;
        CategoryResultsListBox.SelectedItem = null;
        MappingsListBox.SelectedItem = null;
        RemoveMappingButton.IsEnabled = false;
    }

    private void SaveClientId_Click(object sender, RoutedEventArgs e)
    {
        var clientId = ClientIdTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(clientId))
        {
            PushActivity("A Twitch Client ID is required before sign-in.");
            return;
        }

        try
        {
            _composition.SaveClientId(clientId);
            var runtime = _composition.Build();
            if (runtime is null)
            {
                throw new InvalidOperationException("The runtime could not be built after saving the Client ID.");
            }

            SetRuntime(runtime);
            _runtimeChanged?.Invoke(runtime);
            PushActivity("Twitch Client ID saved.");
        }
        catch (Exception exception)
        {
            PushActivity($"Saving the Twitch Client ID failed: {exception.Message}");
        }
    }

    private void SaveObsPassword_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _composition.SaveObsPassword(ObsPasswordBox.Password);
            ObsPasswordBox.Clear();
            UpdateObsPasswordStatus();
            PushActivity(string.IsNullOrWhiteSpace(_composition.LoadObsPassword())
                ? "OBS password removed."
                : "OBS password saved using Windows current-user protection.");
        }
        catch (Exception exception)
        {
            PushActivity($"Saving the OBS password failed: {exception.Message}");
        }
    }

    private async void AutomationToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_runtime?.CanAuthenticate != true)
        {
            PushActivity("Save a Twitch Client ID before enabling automation.");
            return;
        }

        try
        {
            var loop = _runtime.GetOrCreateLoop();
            if (loop.CurrentRules is null)
            {
                await loop.ReloadRulesAsync();
            }

            var enabled = !(loop.CurrentRules?.AutomationEnabled ?? false);
            var rules = await loop.SetAutomationEnabledAsync(enabled);
            SetRuntimeControls(_runtime);
            PushActivity(enabled
                ? "Automation enabled; writes remain subject to every safety gate."
                : "Automation disabled; the app is in preview mode.");
            ReportStatus(enabled
                ? "Automation enabled; writes remain subject to every safety gate."
                : "Automation disabled; the app is in preview mode.", warn: !enabled);
            AutomationToggleButton.Content = rules.AutomationEnabled
                ? "Disable automation"
                : "Enable automation";
        }
        catch (Exception exception)
        {
            PushActivity($"Changing automation state failed: {exception.Message}");
        }
    }

    private async void PauseToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_runtime is null)
        {
            return;
        }

        try
        {
            var loop = _runtime.GetOrCreateLoop();
            if (loop.CurrentRules is null)
            {
                await loop.ReloadRulesAsync();
            }

            var paused = !(loop.CurrentRules?.Paused ?? false);
            var rules = await loop.SetPausedAsync(paused);
            PauseToggleButton.Content = rules.Paused ? "Resume automation" : "Pause automation";
            PushActivity(rules.Paused ? "Automation paused." : "Automation resumed.");
            ReportStatus(rules.Paused ? "Automation paused." : "Automation resumed.", warn: rules.Paused);
        }
        catch (Exception exception)
        {
            PushActivity($"Changing pause state failed: {exception.Message}");
        }
    }

    private async void SignIn_Click(object sender, RoutedEventArgs e)
    {
        if (_runtime?.CanAuthenticate != true)
        {
            PushActivity("Save a Twitch Client ID before signing in.");
            return;
        }

        using var cancellation = new CancellationTokenSource();
        var dialog = new SignInDialog { Owner = this };
        EventHandler closed = (_, _) => cancellation.Cancel();
        dialog.Closed += closed;
        try
        {
            SignInButton.IsEnabled = false;
            var connected = await _runtime.Session.SignInAsync(dialog.ShowUserCodeAsync, cancellation.Token);
            PushActivity(connected ? "Twitch sign-in completed." : "Twitch sign-in did not complete.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            PushActivity("Twitch sign-in was cancelled.");
        }
        catch (Exception exception)
        {
            PushActivity($"Twitch sign-in failed: {exception.Message}");
            System.Windows.MessageBox.Show(this, $"Sign-in failed: {exception.Message}", "TwitchAutoTitler",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
        }
        finally
        {
            SignInButton.IsEnabled = _runtime?.CanAuthenticate == true && !_runtime.Session.IsConnected;
            dialog.Closed -= closed;
            if (dialog.IsVisible)
            {
                dialog.Close();
            }
        }
    }

    private async void SignOut_Click(object sender, RoutedEventArgs e)
    {
        if (_runtime is null)
        {
            return;
        }

        try
        {
            await _runtime.SignOutAsync();
            PushActivity("Signed out of Twitch.");
        }
        catch (Exception exception)
        {
            PushActivity($"Sign-out failed: {exception.Message}");
        }
    }

    private async void ResumeHold_Click(object sender, RoutedEventArgs e)
    {
        if (_runtime is null)
        {
            return;
        }

        try
        {
            await _runtime.ClearManualHoldAsync();
            PushActivity("Manual hold cleared; a fresh baseline will be taken.");
        }
        catch (Exception exception)
        {
            PushActivity($"Resume failed: {exception.Message}");
        }
    }

    private async void ReloadRules_Click(object sender, RoutedEventArgs e)
    {
        if (_runtime is null)
        {
            return;
        }

        await _runtime.ReloadRulesAsync();
        PushActivity("Rules reloaded from disk.");
        await LoadRulesEditorAsync();
    }
    private void PushActivity(string message, bool notifySink = true)
    {
        if (string.Equals(_lastActivityMessage, message, StringComparison.Ordinal))
        {
            return;
        }

        _lastActivityMessage = message;
        _activity.Enqueue($"{DateTimeOffset.Now:HH:mm:ss}  {message}");
        while (_activity.Count > 200)
        {
            _activity.Dequeue();
        }

        ActivityList.ItemsSource = null;
        ActivityList.ItemsSource = _activity.Reverse().ToArray();
        ActivityList.ScrollIntoView(ActivityList.Items[0]);
        if (notifySink)
        {
            _activitySink?.Invoke(message);
        }
    }

    private void SetRuntimeControls(AppRuntime? runtime)
    {
        var canAuthenticate = runtime?.CanAuthenticate == true;
        ClientIdTextBox.IsEnabled = !canAuthenticate;
        SaveClientIdButton.IsEnabled = !canAuthenticate;
        AutomationToggleButton.IsEnabled = canAuthenticate;
        SearchCategoriesButton.IsEnabled = canAuthenticate && runtime!.Session.IsConnected;
        SignInButton.IsEnabled = canAuthenticate && !runtime!.Session.IsConnected && !runtime.Session.IsSignInInProgress;
        SignOutButton.IsEnabled = canAuthenticate && runtime!.Session.IsConnected;
        if (runtime is not null)
        {
            var rules = runtime!.GetOrCreateLoop().CurrentRules;
            if (rules is not null)
            {
                AutomationToggleButton.Content = rules.AutomationEnabled
                    ? "Disable automation"
                    : "Enable automation";
                PauseToggleButton.Content = rules.Paused ? "Resume automation" : "Pause automation";
            }
        }

        PauseToggleButton.IsEnabled = runtime is not null;

        RefreshPinChoices(runtime?.GetOrCreateLoop().CurrentRules ?? _editorRules);

        TwitchConnectionText.Text = canAuthenticate
            ? runtime!.Session.IsConnected
                ? $"Connected as {runtime.Session.BroadcasterLogin ?? runtime.Session.BroadcasterId}."
                : "Not connected. Use Sign in with Twitch to authorize this app."
            : "Local preview is available. Save a Twitch Client ID before signing in or enabling writes.";
    }

    private void UpdateObsPasswordStatus()
    {
        ObsPasswordStatusText.Text = string.IsNullOrWhiteSpace(_composition.LoadObsPassword())
            ? "No OBS password is stored."
            : "An OBS password is stored using Windows current-user protection; it is not displayed here.";
    }

    protected override void OnClosed(EventArgs e)
    {
        _categorySearchCancellation?.Cancel();
        _categorySearchCancellation?.Dispose();
        base.OnClosed(e);
    }
}

internal sealed record DetectedAppOption(string Identity, string DisplayName);

internal sealed record CategoryChoice(string CategoryId, string DisplayName);
