using System.Text.Json;

namespace TwitchAutoTitler.Core;

/// <summary>
/// Timer-driven host for the automation runtime. Loads rules from disk, runs
/// ticks on a fixed interval, and raises an event with each tick result for the
/// UI. Commands and ticks share one gate so a pause, reload or hold-clear cannot
/// be overwritten by an in-flight result.
/// </summary>
public sealed class AutomationLoop : IAsyncDisposable
{
    private readonly AutomationRuntime _runtime;
    private readonly RuleConfigurationStore _ruleStore;
    private readonly string _rulesPath;
    private readonly TimeSpan _tickInterval;
    private readonly TimeProvider _timeProvider;
    private readonly TwitchSession _session;
    private readonly SemaphoreSlim _tickGate = new(1, 1);
    private CancellationTokenSource? _cancellationTokenSource;
    private Task? _loopTask;
    private AutomationRules? _rules;
    private DecisionState _state = DecisionState.Empty;
    private long _sessionGeneration = -1;
    private bool _disposed;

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
        if (_tickInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(tickInterval), "The tick interval must be positive.");
        }
    }

    /// <summary>Raised after each completed tick with the result and current rules.</summary>
    public event Action<RuntimeTickResult, AutomationRules?>? TickCompleted;

    /// <summary>Raised when rules could not be loaded or validated.</summary>
    public event Action<string>? RulesError;

    /// <summary>Raised when rules were recovered from the backup file.</summary>
    public event Action<string>? RulesRecovered;

    public bool IsRunning => _loopTask is not null && !_loopTask.IsCompleted;

    public AutomationRules? CurrentRules => _rules;

    /// <summary>Reloads rules from disk; a pin is never restored from storage.</summary>
    public async Task ReloadRulesAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _tickGate.WaitAsync(cancellationToken);
        try
        {
            await ReloadRulesCoreAsync(cancellationToken);
        }
        finally
        {
            _tickGate.Release();
        }
    }

    /// <summary>Changes pause state in memory and on disk, invalidating pending work immediately.</summary>
    public async Task<AutomationRules> SetPausedAsync(bool paused, CancellationToken cancellationToken = default)
    {
        return await UpdateRulesAsync(rules => rules with { Paused = paused }, cancellationToken);
    }

    /// <summary>
    /// Explicitly arms or disarms Twitch writes. Disarming is the default for a
    /// new or recovered configuration and always drops pending work.
    /// </summary>
    public async Task<AutomationRules> SetAutomationEnabledAsync(
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        return await UpdateRulesAsync(rules => rules with { AutomationEnabled = enabled }, cancellationToken);
    }

    /// <summary>Clears a manual hold and takes a fresh Twitch baseline next tick.</summary>
    public async Task ClearManualHoldAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _tickGate.WaitAsync(cancellationToken);
        try
        {
            _state = _state with { ManualHold = false, LastObservedCategoryId = null, Pending = null };
        }
        finally
        {
            _tickGate.Release();
        }
    }

    /// <summary>
    /// Serializes sign-out with the current tick so no write can pass its final
    /// eligibility check after the user has started disconnecting the account.
    /// </summary>
    public async Task SignOutAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _tickGate.WaitAsync(cancellationToken);
        try
        {
            await _session.SignOutAsync(cancellationToken);
            _state = DecisionState.Empty;
        }
        finally
        {
            _tickGate.Release();
        }
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsRunning)
        {
            return;
        }

        _cancellationTokenSource?.Dispose();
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

    /// <summary>Runs one automation cycle; unexpected failures are surfaced, never thrown.</summary>
    public async Task TickOnceAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!await _tickGate.WaitAsync(0, cancellationToken))
        {
            return; // A tick or command is still running; skip this cycle.
        }

        try
        {
            if (_rules is null)
            {
                await ReloadRulesCoreAsync(cancellationToken);
                if (_rules is null)
                {
                    return;
                }
            }

            if (!_session.IsConnected)
            {
                _state = DecisionState.Empty;
                return;
            }

            if (_sessionGeneration != _session.Generation)
            {
                _state = DecisionState.Empty;
                _sessionGeneration = _session.Generation;
            }

            var accessToken = _session.AccessToken!;
            var broadcasterId = _session.BroadcasterId!;
            var result = await _runtime.TickAsync(
                _rules,
                _state,
                accessToken,
                broadcasterId,
                cancellationToken,
                isCurrentSession: () =>
                    _session.IsConnected &&
                    string.Equals(_session.AccessToken, accessToken, StringComparison.Ordinal) &&
                    string.Equals(_session.BroadcasterId, broadcasterId, StringComparison.Ordinal));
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

    /// <summary>Applies and persists a validated rules edit under the tick gate.</summary>
    public async Task<AutomationRules> UpdateRulesAsync(
        Func<AutomationRules, AutomationRules> update,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _tickGate.WaitAsync(cancellationToken);
        try
        {
            if (_rules is null)
            {
                await ReloadRulesCoreAsync(cancellationToken);
            }

            var current = _rules ?? new AutomationRules();
            var updated = update(current);
            await _ruleStore.SaveAsync(_rulesPath, updated, cancellationToken);
            _rules = updated;
            _state = _state with
            {
                Pending = null,
                InvalidCategoryIds = CategoryConfigurationChanged(current, updated)
                    ? null
                    : _state.InvalidCategoryIds
            };
            return updated;
        }
        finally
        {
            _tickGate.Release();
        }
    }

    private static bool CategoryConfigurationChanged(AutomationRules before, AutomationRules after) =>
        !SequenceEqual(before.Mappings, after.Mappings) ||
        !SequenceEqual(before.SceneRules, after.SceneRules) ||
        !Equals(before.Pin, after.Pin);

    private static bool SequenceEqual<T>(IReadOnlyList<T>? before, IReadOnlyList<T>? after)
    {
        var left = before ?? Array.Empty<T>();
        var right = after ?? Array.Empty<T>();
        return left.SequenceEqual(right);
    }

    private async Task ReloadRulesCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            _rules = await _ruleStore.LoadAsync(_rulesPath, cancellationToken);
            _state = _state with { Pending = null, InvalidCategoryIds = null };
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            _rules = null;
            RulesError?.Invoke($"Rules could not be loaded: {exception.Message}");
            await TryRecoverFromBackupAsync(exception.Message, cancellationToken);
        }
    }

    /// <summary>
    /// Attempts to restore the last known-good configuration from the `.bak`
    /// file. Recovered rules are deliberately disarmed until the user reviews
    /// them, because the backup may predate a safety-setting change.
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
            _rules = (await _ruleStore.LoadAsync(backupPath, cancellationToken)) with
            {
                AutomationEnabled = false
            };
            _state = _state with { Pending = null, InvalidCategoryIds = null };
            RulesRecovered?.Invoke(
                $"Rules recovered from backup after the primary configuration failed ({primaryError}); automation remains disabled until reviewed.");
        }
        catch (Exception backupException) when (
            backupException is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            RulesError?.Invoke($"Backup configuration also failed to load: {backupException.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopAsync();
        _tickGate.Dispose();
    }
}
