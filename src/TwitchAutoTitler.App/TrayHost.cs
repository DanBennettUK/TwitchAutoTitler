using System.Windows;
using TwitchAutoTitler.Core;

namespace TwitchAutoTitler.App;

/// <summary>
/// Owns the tray icon, the tray menu (status, open settings, pause/resume,
/// quit), the automation loop, and the settings window lifecycle. All UI
/// mutations are marshalled onto the WPF dispatcher; the loop and session
/// events arrive on thread-pool threads.
/// </summary>
public sealed class TrayHost : IDisposable
{
    private readonly CompositionRoot _composition;
    private readonly AppRuntime? _runtime;
    private readonly System.Windows.Forms.NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _pauseItem;
    private SettingsWindow? _settingsWindow;
    private AutomationLoop? _loop;
    private CancellationTokenSource? _validationCancellationTokenSource;
    private Task? _validationTask;
    private bool _disposed;

    public TrayHost(CompositionRoot composition, AppRuntime? runtime)
    {
        _composition = composition ?? throw new ArgumentNullException(nameof(composition));
        _runtime = runtime;

        _statusItem = new ToolStripMenuItem("TwitchAutoTitler — starting…") { Enabled = false };
        _pauseItem = new ToolStripMenuItem("Pause automation") { Enabled = _runtime is not null };
        _pauseItem.Click += async (_, _) => await TogglePauseAsync();
        var openItem = new ToolStripMenuItem("Open settings…") { Enabled = _runtime is not null };
        openItem.Click += (_, _) => OpenSettings();
        var quitItem = new ToolStripMenuItem("Quit");
        quitItem.Click += (_, _) => Quit();

        _menu = new ContextMenuStrip();
        _menu.Items.Add(_statusItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(openItem);
        _menu.Items.Add(_pauseItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(quitItem);

        _notifyIcon = new System.Windows.Forms.NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Information,
            Text = "TwitchAutoTitler",
            ContextMenuStrip = _menu,
            Visible = true
        };
        _notifyIcon.DoubleClick += (_, _) => OpenSettings();
    }

    public void Start()
    {
        if (_runtime is null)
        {
            UpdateStatus("No Twitch Client ID configured — open settings to set one up.", warn: true);
            OpenSettings();
            return;
        }

        UpdateStatus("Restoring Twitch session…", warn: false);
        System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeAsync(async () => await StartAsync());
    }

    private async Task StartAsync()
    {
        var runtime = _runtime!;
        var restored = false;
        try
        {
            restored = await runtime.Session.TryRestoreAsync();
        }
        catch (Exception exception)
        {
            UpdateStatus($"Session restore failed: {exception.Message}", warn: true);
        }

        runtime.Session.StateChanged += (login, connected, message) =>
            UpdateStatus(StatusText.ForSession(login, connected, message), warn: !connected);

        _loop = runtime.GetOrCreateLoop();
        _loop.TickCompleted += (tick, _) => UpdateStatus(StatusText.ForTick(tick), warn: false);
        _loop.RulesError += message => UpdateStatus(message, warn: true);

        if (!restored)
        {
            UpdateStatus("Twitch is not connected — sign in from settings.", warn: true);
        }

        StartTokenValidationSchedule(runtime);
        _loop.Start();
    }

    /// <summary>
    /// Runs the hourly token-validation schedule (PLAN.md §6): one validation at
    /// startup, then a check every 15 minutes that validates only when the hour
    /// has elapsed. A reconnect-required outcome surfaces as a warning.
    /// </summary>
    private void StartTokenValidationSchedule(AppRuntime runtime)
    {
        var scheduler = runtime.GetOrCreateValidationScheduler();
        _validationCancellationTokenSource = new CancellationTokenSource();
        var token = _validationCancellationTokenSource.Token;
        _validationTask = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var outcome = await scheduler.TickAsync(token);
                    if (outcome == TokenValidationOutcome.ReconnectRequired)
                    {
                        UpdateStatus("Twitch authorization was revoked — sign in again from settings.", warn: true);
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                try
                {
                    await Task.Delay(TimeSpan.FromMinutes(15), token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }, token);
    }

    private async Task TogglePauseAsync()
    {
        if (_loop is null)
        {
            return;
        }

        try
        {
            var rules = await new RuleConfigurationStore().LoadAsync(_runtime!.RulesPath);
            await new RuleConfigurationStore().SaveAsync(_runtime.RulesPath, rules with { Paused = !rules.Paused });
            _pauseItem.Text = rules.Paused ? "Resume automation" : "Pause automation";
            UpdateStatus(rules.Paused ? "Automation paused." : "Automation resumed.", warn: rules.Paused);
        }
        catch (Exception exception)
        {
            UpdateStatus($"Pause/resume failed: {exception.Message}", warn: true);
        }
    }

    private void OpenSettings()
    {
        if (_settingsWindow is { IsLoaded: true })
        {
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(_composition, _runtime);
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
    }

    private void Quit()
    {
        _notifyIcon.Visible = false;
        _validationCancellationTokenSource?.Cancel();
        System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeAsync(async () =>
        {
            if (_validationTask is not null)
            {
                try
                {
                    await _validationTask;
                }
                catch (OperationCanceledException)
                {
                }
            }

            if (_loop is not null)
            {
                await _loop.DisposeAsync();
            }

            System.Windows.Application.Current.Shutdown();
        });
    }

    private void UpdateStatus(string message, bool warn)
    {
        var text = message;
        System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeAsync(() =>
        {
            _statusItem.Text = text.Length > 63 ? text[..60] + "…" : text;
            _notifyIcon.Text = text.Length > 63 ? text[..60] + "…" : text;
            if (_settingsWindow is { IsLoaded: true } window)
            {
                window.ReportStatus(text, warn);
            }
        });
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menu.Dispose();
    }
}
