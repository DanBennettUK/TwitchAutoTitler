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
    private readonly AppRuntime? _runtime;
    private readonly Queue<string> _activity = new();

    public SettingsWindow(CompositionRoot composition, AppRuntime? runtime)
    {
        _composition = composition ?? throw new ArgumentNullException(nameof(composition));
        _runtime = runtime;
        InitializeComponent();
        RulesPathText.Text = _composition.RulesPath;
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

    private void Tab_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource is not System.Windows.Controls.TabControl tabControl || _runtime is null)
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
                $"Paused: {(rules.Paused ? "yes" : "no")}.";
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or System.Text.Json.JsonException)
        {
            RulesSummaryText.Text = $"Rules could not be loaded: {exception.Message}";
        }
    }

    private void OpenRulesFile_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!File.Exists(_composition.RulesPath))
            {
                new RuleConfigurationStore().SaveAsync(
                    _composition.RulesPath, new AutomationRules()).GetAwaiter().GetResult();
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

    private async void SignIn_Click(object sender, RoutedEventArgs e)
    {
        if (_runtime is null)
        {
            System.Windows.MessageBox.Show(this, "Set a Twitch Client ID first.", "TwitchAutoTitler",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            return;
        }

        var dialog = new SignInDialog { Owner = this };
        try
        {
            var connected = await _runtime.Session.SignInAsync(dialog.ShowUserCodeAsync);
            PushActivity(connected ? "Twitch sign-in completed." : "Twitch sign-in did not complete.");
        }
        catch (Exception exception)
        {
            PushActivity($"Twitch sign-in failed: {exception.Message}");
            System.Windows.MessageBox.Show(this, $"Sign-in failed: {exception.Message}", "TwitchAutoTitler",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
        }
        finally
        {
            dialog.Close();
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
            await _runtime.Session.SignOutAsync();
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
}
