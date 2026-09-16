using System.Text.Json;

namespace TwitchAutoTitler.Core;

/// <summary>
/// Timer-driven host for the automation runtime. Loads rules from disk, runs
/// ticks on a fixed interval, and raises an event with each tick result for the
/// UI. The loop never throws: provider and coordinator failures are surfaced as
/// blocked decisions by the runtime itself.
/// </summary>
public sealed class AutomationLoop : IAsyncDisposable
{
    private readonly AutomationRuntime _runtime;
    private readonly RuleConfigurationStore _ruleStore;
    private readonly string _rulesPath;
    private readonly TimeSpan _tickInterval;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _tickGate = new(1, 1);
    private CancellationTokenSource? _cancellationTokenSource;
    private Task? _loopTask;
    private AutomationRules? _rules;

    public AutomationLoop(
        AutomationRuntime runtime,
        TwitchSession session,
        RuleConfigurationStore ruleStore,
        string rulesPath,
        TimeSpan? tickInterval = null,
        TimeProvider? timeProvider = null)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _ruleStore = ruleStore ?? throw new ArgumentNullException(nameof(ruleStore));
        _rulesPath = rulesPath ?? throw new ArgumentNullException(nameof(rulesPath));
        _tickInterval = tickInterval ?? TimeSpan.FromSeconds(2);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    private readonly TwitchSession _session;

    /// <summary>Raised after each completed tick with the result and current rules.</summary>
    public event Action<RuntimeTickResult, AutomationRules?>? TickCompleted;

    /// <summary>Raised when rules could not be loaded or validated.</summary>
    public event Action<string>? RulesError;

    /// <summary>
    /// Raised when rules were recovered from the backup file after the primary
    /// configuration failed to load or validate.
    /// </summary>
    public event Action<string>? RulesRecovered;

    public bool IsRunning => _loopTask is not null && !_loopTask.IsCompleted;

    /// <summary>Reloads rules from disk; a pin is never restored from storage.</summary>
    public async Task ReloadRulesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            _rules = await _ruleStore.LoadAsync(_rulesPath, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException)
        {
            _rules = null;
            RulesError?.Invoke($"Rules could not be loaded: {exception.Message}");
            await TryRecoverFromBackupAsync(exception.Message, cancellationToken);
        }
    }

    /// <summary>
    /// Attempts to restore the last known-good configuration from the `.bak`
    /// file written by every save (PLAN.md §7: recoverable backup). Recovery
    /// never overwrites the primary file; the next successful save does.
    /// </summary>
    private async Task TryRecoverFromBackupAsync(string primaryError, CancellationToken cancellationToken)
    {
        var backupPath = $"{_rulesPath}.bak";
        if (!File.Exists(backupPath))
        {
            return;
        }

        try
        {
            _rules = await _ruleStore.LoadAsync(backupPath, cancellationToken);
            RulesRecovered?.Invoke(
                $"Rules recovered from backup after the primary configuration failed ({primaryError}).");
        }
        catch (Exception backupException) when (
            backupException is IOException or InvalidDataException or JsonException)
        {
            RulesError?.Invoke($"Backup configuration also failed to load: {backupException.Message}");
        }
    }

    /// <summary>
    /// Clears a manual hold and drops the remembered external category so the
    /// next tick takes a fresh baseline instead of re-triggering the hold.
    /// </summary>
    public Task ClearManualHoldAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _state = _state with { ManualHold = false, LastObservedCategoryId = null, Pending = null };
        return Task.CompletedTask;
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsRunning)
        {
            return;
        }

        _cancellationTokenSource = new CancellationTokenSource();
        _loopTask = Task.Run(() => RunAsync(_cancellationTokenSource.Token));
    }

    public async Task StopAsync()
    {
        if (_cancellationTokenSource is null)
        {
            return;
        }

        _cancellationTokenSource.Cancel();
        if (_loopTask is { } loop)
        {
            try
            {
                await loop;
            }
            catch (OperationCanceledException)
            {
            }
        }

        _cancellationTokenSource.Dispose();
        _cancellationTokenSource = null;
        _loopTask = null;
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var startedAt = _timeProvider.GetUtcNow();
            await TickOnceAsync(cancellationToken);
            var elapsed = _timeProvider.GetUtcNow() - startedAt;
            var remaining = _tickInterval - elapsed;
            if (remaining > TimeSpan.Zero)
            {
                await Task.Delay(remaining, cancellationToken);
            }
        }
    }

    /// <summary>Runs one automation cycle; never throws.</summary>
    public async Task TickOnceAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!await _tickGate.WaitAsync(0, cancellationToken))
        {
            return; // A tick is still running; skip this cycle.
        }

        try
        {
            if (_rules is null)
            {
                await ReloadRulesAsync(cancellationToken);
                if (_rules is null)
                {
                    return;
                }
            }

            if (!_session.IsConnected)
            {
                return;
            }

            var result = await _runtime.TickAsync(
                _rules,
                _state,
                _session.AccessToken!,
                _session.BroadcasterId!,
                cancellationToken);
            _state = result.State;
            TickCompleted?.Invoke(result, _rules);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            // The loop must survive any unexpected failure; the next tick retries.
            TickCompleted?.Invoke(
                new RuntimeTickResult(
                    new DecisionEvaluation(
                        new CategoryDecision(
                            DecisionKind.Blocked, DecisionReason.TwitchUnavailable,
                            _timeProvider.GetUtcNow(), null, null, null, null,
                            $"The automation loop failed unexpectedly: {exception.Message}"),
                        _state,
                        Array.Empty<CandidatePreview>()),
                    null,
                    _state,
                    "The automation loop failed unexpectedly."),
                _rules);
        }
        finally
        {
            _tickGate.Release();
        }
    }

    private DecisionState _state = DecisionState.Empty;

    private bool _disposed;

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopAsync();
        _tickGate.Dispose();
        _cancellationTokenSource?.Dispose();
    }
}
