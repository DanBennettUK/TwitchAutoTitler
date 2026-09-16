using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TwitchAutoTitler.Core;

namespace TwitchAutoTitler.App;

/// <summary>
/// The three M3 screens (Status, Games &amp; rules, Connections) as tabs, plus
/// the device-code sign-in dialog. All Twitch calls go through the session;
/// nothing here talks to the network directly.
/// </summary>
public partial class SettingsWindow : System.Windows.Window
{
    private readonly CompositionRoot _composition;
    private readonly Action<AppRuntime>? _runtimeChanged;
    private AppRuntime? _runtime;
    private readonly Queue<string> _activity = new();
    private AutomationRules? _editorRules;
    private string? _selectedMappingIdentity;
    private CancellationTokenSource? _categorySearchCancellation;

    public SettingsWindow(
        CompositionRoot composition,
        AppRuntime? runtime,
        Action<AppRuntime>? runtimeChanged = null)
    {
        _composition = composition ?? throw new ArgumentNullException(nameof(composition));
        _runtime = runtime;
        _runtimeChanged = runtimeChanged;
        InitializeComponent();
        RulesPathText.Text = _composition.RulesPath;
        ClientIdTextBox.Text = _composition.LoadClientId() ?? string.Empty;
        SetRuntimeControls(runtime);
        UpdateObsPasswordStatus();
    }

    /// <summary>Adopts the runtime created after first-run Client ID setup.</summary>
    public void SetRuntime(AppRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        _runtime = runtime;
        SetRuntimeControls(runtime);
        ReportStatus("Client ID saved; the runtime is ready. Sign in with Twitch to connect.", warn: false);
    }

    /// <summary>Called by the tray host when the session or a tick changes state.</summary>
    public void ReportStatus(string message, bool warn)
    {
        Dispatcher.Invoke(() =>
        {
            StatusLine.Text = message;
            StatusLine.Foreground = warn
                ? (System.Windows.Media.Brush)FindResource("WarnBrush")
                : (System.Windows.Media.Brush)FindResource("MutedBrush");
            PushActivity(message);
        });
    }

    /// <summary>Updates the visible decision and provider state after each tick.</summary>
    public void ReportTick(RuntimeTickResult tick, AutomationRules? rules)
    {
        Dispatcher.Invoke(() =>
        {
            DecisionText.Text = $"{tick.Evaluation.Decision.Kind} / {tick.Evaluation.Decision.Reason}: {tick.Evaluation.Decision.Explanation}";
            TwitchStateText.Text = tick.Evaluation.Decision.Kind == DecisionKind.Blocked
                ? "Provider gates are closed until the blocking condition clears."
                : "Provider gates are currently open for evaluation.";
            if (rules is not null)
            {
                AutomationToggleButton.Content = rules.AutomationEnabled
                    ? "Disable automation"
                    : "Enable automation";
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
        if (runtime?.Session.AccessToken is not { } accessToken)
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
        CategoryIdTextBox.Text = mapping.CategoryId ?? string.Empty;
        CategoryNameTextBox.Text = mapping.CategoryName ?? string.Empty;
        CategorySearchTextBox.Text = mapping.CategoryName ?? string.Empty;
        RemoveMappingButton.IsEnabled = true;
    }

    private async void SaveMapping_Click(object sender, RoutedEventArgs e)
    {
        var identity = ExecutableIdentityTextBox.Text.Trim();
        var displayName = MappingDisplayNameTextBox.Text.Trim();
        var categoryId = CategoryIdTextBox.Text.Trim();
        var categoryName = CategoryNameTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(identity) || string.IsNullOrWhiteSpace(displayName) ||
            string.IsNullOrWhiteSpace(categoryId) || string.IsNullOrWhiteSpace(categoryName))
        {
            PushActivity("Executable identity, display name, category ID and category name are required.");
            return;
        }

        var mapping = new GameMapping(identity, displayName, categoryId, categoryName);
        try
        {
            var selectedIdentity = _selectedMappingIdentity;
            await PersistRulesEditAsync(rules => UpsertMapping(rules, mapping, selectedIdentity));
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

    private static AutomationRules UpsertMapping(
        AutomationRules rules,
        GameMapping mapping,
        string? selectedIdentity)
    {
        var mappings = (rules.Mappings ?? Array.Empty<GameMapping>())
            .Where(candidate =>
                !string.Equals(candidate.ExecutableIdentity, selectedIdentity, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(candidate.ExecutableIdentity, mapping.ExecutableIdentity, StringComparison.OrdinalIgnoreCase))
            .Append(mapping)
            .ToArray();
        return rules with { Mappings = mappings };
    }

    private void ClearMappingEditor()
    {
        _selectedMappingIdentity = null;
        ExecutableIdentityTextBox.Clear();
        MappingDisplayNameTextBox.Clear();
        CategorySearchTextBox.Clear();
        CategoryIdTextBox.Clear();
        CategoryNameTextBox.Clear();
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
        if (_runtime is null)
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

    private async void SignIn_Click(object sender, RoutedEventArgs e)
    {
        if (_runtime is null)
        {
            System.Windows.MessageBox.Show(this, "Set a Twitch Client ID first.", "TwitchAutoTitler",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            return;
        }

        using var cancellation = new CancellationTokenSource();
        var dialog = new SignInDialog { Owner = this };
        EventHandler closed = (_, _) => cancellation.Cancel();
        dialog.Closed += closed;
        try
        {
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
    private void PushActivity(string message)
    {
        _activity.Enqueue($"{DateTimeOffset.Now:HH:mm:ss}  {message}");
        while (_activity.Count > 200)
        {
            _activity.Dequeue();
        }

        ActivityList.ItemsSource = null;
        ActivityList.ItemsSource = _activity.Reverse().ToArray();
        ActivityList.ScrollIntoView(ActivityList.Items[^1]);
    }

    private void SetRuntimeControls(AppRuntime? runtime)
    {
        var hasRuntime = runtime is not null;
        ClientIdTextBox.IsEnabled = !hasRuntime;
        SaveClientIdButton.IsEnabled = !hasRuntime;
        AutomationToggleButton.IsEnabled = hasRuntime;
        SearchCategoriesButton.IsEnabled = hasRuntime;
        if (hasRuntime)
        {
            var rules = runtime!.GetOrCreateLoop().CurrentRules;
            AutomationToggleButton.Content = rules?.AutomationEnabled == true
                ? "Disable automation"
                : "Enable automation";
        }

        TwitchConnectionText.Text = hasRuntime
            ? runtime!.Session.IsConnected
                ? $"Connected as {runtime.Session.BroadcasterLogin ?? runtime.Session.BroadcasterId}."
                : "Not connected. Use Sign in with Twitch to authorize this app."
            : "Save a Twitch Client ID before signing in.";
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
