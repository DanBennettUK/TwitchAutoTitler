using System.Windows;
using System.Windows.Threading;
using TwitchAutoTitler.Core;

namespace TwitchAutoTitler.App;

/// <summary>
/// Owns the tray icon, settings window lifecycle, automation loop and token
/// validation schedule. Background results are always marshalled to the UI
/// dispatcher captured when the host is created.
/// </summary>
public sealed class TrayHost : IDisposable
{
    private readonly CompositionRoot _composition;
    private readonly Dispatcher _dispatcher;
    private AppRuntime? _runtime;
    private readonly System.Windows.Forms.NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _openItem;
    private readonly ToolStripMenuItem _enableItem;
    private readonly ToolStripMenuItem _pauseItem;
    private SettingsWindow? _settingsWindow;
    private AutomationLoop? _loop;
    private CancellationTokenSource? _validationCancellationTokenSource;
    private Task? _validationTask;
    private bool _started;
    private bool _disposed;

    public TrayHost(CompositionRoot composition, AppRuntime? runtime)
    {
        _composition = composition ?? throw new ArgumentNullException(nameof(composition));
        _runtime = runtime;
        _dispatcher = System.Windows.Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

        _statusItem = new ToolStripMenuItem("TwitchAutoTitler — starting…") { Enabled = false };
        _openItem = new ToolStripMenuItem("Open settings…");
        _openItem.Click += (_, _) => OpenSettings();
        _enableItem = new ToolStripMenuItem("Enable automation") { Enabled = _runtime is not null };
        _enableItem.Click += async (_, _) => await ToggleAutomationAsync();
        _pauseItem = new ToolStripMenuItem("Pause automation") { Enabled = _runtime is not null };
        _pauseItem.Click += async (_, _) => await TogglePauseAsync();
        var quitItem = new ToolStripMenuItem("Quit");
        quitItem.Click += (_, _) => Quit();

        _menu = new ContextMenuStrip();
        _menu.Items.Add(_statusItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_openItem);
        _menu.Items.Add(_enableItem);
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
        if (_started)
        {
            return;
        }

        _started = true;
        if (_runtime is null)
        {
            UpdateStatus("No Twitch Client ID configured — open settings to set one up.", warn: true);
            OpenSettings();
            return;
        }

        _ = StartRuntimeAsync();
    }

    /// <summary>Called by the setup screen after the first public Client ID is saved.</summary>
    public void AdoptRuntime(AppRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        if (_runtime is not null)
        {
            return;
        }

        _runtime = runtime;
        _enableItem.Enabled = true;
        _pauseItem.Enabled = true;
        _settingsWindow?.SetRuntime(runtime);
        UpdateStatus("Client ID saved — restoring Twitch session…", warn: false);
        _ = StartRuntimeAsync();
    }

    private async Task StartRuntimeAsync()
    {
        if (_runtime is null || _loop is not null)
        {
            return;
        }

        var runtime = _runtime;
        try
        {
            _loop = runtime.GetOrCreateLoop();
            _loop.TickCompleted += (tick, rules) =>
            {
                UpdateStatus(StatusText.ForTick(tick), warn: tick.Evaluation.Decision.Kind == DecisionKind.Blocked);
                _ = _dispatcher.InvokeAsync(() =>
                {
                    if (_settingsWindow is { IsLoaded: true } window)
                    {
                        window.ReportTick(tick, rules);
                    }
                });
            };
            _loop.RulesError += message => UpdateStatus(message, warn: true);
            _loop.RulesRecovered += message => UpdateStatus(message, warn: true);
            runtime.Session.StateChanged += (login, connected, message) =>
                UpdateStatus(StatusText.ForSession(login, connected, message), warn: !connected);

            var restored = await runtime.Session.TryRestoreAsync();
            await _loop.ReloadRulesAsync();
            UpdateMenuState(_loop.CurrentRules);

            if (!restored)
            {
                UpdateStatus("Twitch is not connected — sign in from settings.", warn: true);
            }

            StartTokenValidationSchedule(runtime);
            _loop.Start();
        }
        catch (Exception exception)
        {
            UpdateStatus($"Startup failed: {exception.Message}", warn: true);
        }
    }

    /// <summary>
    /// Runs the hourly token-validation schedule: an immediate validation, then
    /// a quiet 15-minute check that only calls Twitch when the hour is due.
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

    private async Task ToggleAutomationAsync()
    {
        if (_loop is null)
        {
            return;
        }

        try
        {
            var rules = _loop.CurrentRules;
            if (rules is null)
            {
                await _loop.ReloadRulesAsync();
                rules = _loop.CurrentRules;
            }

            var updated = await _loop.SetAutomationEnabledAsync(!(rules?.AutomationEnabled ?? false));
            UpdateMenuState(updated);
            UpdateStatus(updated.AutomationEnabled
                ? "Automation enabled; writes remain subject to all OBS/Twitch safety gates."
                : "Automation disabled; the app is in preview mode.", warn: !updated.AutomationEnabled);
        }
        catch (Exception exception)
        {
            UpdateStatus($"Enable/disable automation failed: {exception.Message}", warn: true);
        }
    }

    private async Task TogglePauseAsync()
    {
        if (_loop is null)
        {
            return;
        }

        try
        {
            var rules = _loop.CurrentRules;
            if (rules is null)
            {
                await _loop.ReloadRulesAsync();
                rules = _loop.CurrentRules;
            }

            var updated = await _loop.SetPausedAsync(!(rules?.Paused ?? false));
            UpdateMenuState(updated);
            UpdateStatus(updated.Paused ? "Automation paused." : "Automation resumed.", warn: updated.Paused);
        }
        catch (Exception exception)
        {
            UpdateStatus($"Pause/resume failed: {exception.Message}", warn: true);
        }
    }

    private void UpdateMenuState(AutomationRules? rules)
    {
        if (rules is null)
        {
            return;
        }

        _enableItem.Text = rules.AutomationEnabled ? "Disable automation" : "Enable automation";
        _pauseItem.Text = rules.Paused ? "Resume automation" : "Pause automation";
    }

    private void OpenSettings()
    {
        if (_settingsWindow is { IsLoaded: true })
        {
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(_composition, _runtime, AdoptRuntime);
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
    }

    private void Quit()
    {
        _notifyIcon.Visible = false;
        _validationCancellationTokenSource?.Cancel();
        _ = _dispatcher.InvokeAsync(async () =>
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
        if (_disposed)
        {
            return;
        }

        _ = _dispatcher.InvokeAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            var text = message.Length > 63 ? message[..60] + "…" : message;
            _statusItem.Text = text;
            _notifyIcon.Text = text;
            if (_settingsWindow is { IsLoaded: true } window)
            {
                window.ReportStatus(message, warn);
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
        _validationCancellationTokenSource?.Cancel();
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menu.Dispose();
    }
}
