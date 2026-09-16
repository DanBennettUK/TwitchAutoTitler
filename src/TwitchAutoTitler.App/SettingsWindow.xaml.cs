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
            _ = LoadRulesSummaryAsync();
        }
    }

    private async Task LoadRulesSummaryAsync()
    {
        try
        {
            var rules = await new RuleConfigurationStore().LoadAsync(_composition.RulesPath);
            var mappings = rules.Mappings.Count;
            var scenes = rules.SceneRules.Count;
            var blacklist = rules.BlacklistedExecutableIdentities.Count;
            RulesSummaryText.Text =
                $"Mappings: {mappings}. Scene rules: {scenes}. Blacklisted: {blacklist}. " +
                $"Stability delay: {rules.StabilityDelay.TotalSeconds:0}s. Cooldown: {rules.Cooldown.TotalSeconds:0}s. " +
                $"Paused: {(rules.Paused ? "yes" : "no")}. " +
                $"Automation writes: {(rules.AutomationEnabled ? "enabled" : "disabled (preview mode)")}.";
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or System.Text.Json.JsonException)
        {
            RulesSummaryText.Text = $"Rules could not be loaded: {exception.Message}";
        }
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
        }
        catch (Exception exception)
        {
            PushActivity($"Opening rules.json failed: {exception.Message}");
        }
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
        await LoadRulesSummaryAsync();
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
}
