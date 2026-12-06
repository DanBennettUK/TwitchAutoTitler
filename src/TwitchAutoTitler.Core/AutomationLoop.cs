using System.Text.Json;

namespace TwitchAutoTitler.Core;

public sealed class AutomationLoop : IAsyncDisposable
{
    private readonly AutomationRuntime _runtime;
    private readonly RuleConfigurationStore _ruleStore;
    private readonly string _rulesPath;
    private readonly TimeSpan _tickInterval;
    private readonly TimeProvider _timeProvider;
    private readonly TwitchSession _session;
    private readonly SemaphoreSlim _tickGate = new(1, 1);
    private readonly object _tickCancellationSync = new();
    private CancellationTokenSource? _activeTickCancellation;
    private long _commandGeneration;
    private CancellationTokenSource? _cancellationTokenSource;
    private Task? _loopTask;
    private AutomationRules? _rules;
    private DecisionState _state = DecisionState.Empty;
    private UpdateResult? _lastUpdateResult;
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

    public event Action<RuntimeTickResult, AutomationRules?>? TickCompleted;

    public event Action<string>? RulesError;

    public event Action<string>? RulesRecovered;

    public bool IsRunning => _loopTask is not null && !_loopTask.IsCompleted;

    public AutomationRules? CurrentRules => _rules;

    public async Task ReloadRulesAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        CancelActiveTick();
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

    public async Task<AutomationRules> SetPausedAsync(bool paused, CancellationToken cancellationToken = default)
    {
        try
        {
            return await UpdateRulesAsync(rules => rules with { Paused = paused }, cancellationToken);
        }
        catch when (paused)
        {
            await ApplyInMemoryStopAsync(rules => rules with { Paused = true });
            throw;
        }
    }

    public async Task<AutomationRules> SetAutomationEnabledAsync(
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await UpdateRulesAsync(rules => rules with { AutomationEnabled = enabled }, cancellationToken);
        }
        catch when (!enabled)
        {
            await ApplyInMemoryStopAsync(rules => rules with { AutomationEnabled = false });
            throw;
        }
    }

    private async Task ApplyInMemoryStopAsync(Func<AutomationRules, AutomationRules> stop)
    {
        CancelActiveTick();
        await _tickGate.WaitAsync(CancellationToken.None);
        try
        {
            var current = _rules ?? new AutomationRules();
            _rules = stop(current);
            _state = _state with { Pending = null };
        }
        finally
        {
            _tickGate.Release();
        }
    }

    public Task<AutomationRules> SetPinnedCategoryAsync(
        string categoryId,
        string categoryName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(categoryId);
        ArgumentException.ThrowIfNullOrWhiteSpace(categoryName);
        return UpdateRulesAsync(rules => rules with { Pin = new PinSelection(categoryId, categoryName) },
            cancellationToken);
    }

    public Task<AutomationRules> ReleasePinAsync(CancellationToken cancellationToken = default) =>
        UpdateRulesAsync(rules => rules with { Pin = null }, cancellationToken);

    public async Task ClearManualHoldAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        CancelActiveTick();
        await _tickGate.WaitAsync(cancellationToken);
        try
        {
            _runtime.InvalidateTwitchObservation();
            _state = _state with { ManualHold = true, ResumePending = true, Pending = null };
        }
        finally
        {
            _tickGate.Release();
        }
    }

    public async Task SignOutAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        CancelActiveTick();
        _session.CancelSignIn();
        _session.CancelRestore();
        await _tickGate.WaitAsync(cancellationToken);
        try
        {
            await _session.SignOutAsync(cancellationToken);
            _state = DecisionState.Empty;
            _lastUpdateResult = null;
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

    public async Task TickOnceAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        long commandGeneration;
        lock (_tickCancellationSync)
        {
            commandGeneration = _commandGeneration;
        }

        if (!await _tickGate.WaitAsync(0, cancellationToken))
        {
            return;
        }

        CancellationTokenSource? tickCancellation = null;
        try
        {
            lock (_tickCancellationSync)
            {
                if (commandGeneration != _commandGeneration)
                {
                    return;
                }

                tickCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                _activeTickCancellation = tickCancellation;
            }

            var tickToken = tickCancellation.Token;
            if (_rules is null)
            {
                await ReloadRulesCoreAsync(tickToken);
                if (_rules is null)
                {
                    return;
                }
            }

            if (_sessionGeneration != _session.Generation)
            {
                _state = DecisionState.Empty;
                _lastUpdateResult = null;
                _sessionGeneration = _session.Generation;
            }

            if (!_session.IsConnected)
            {
                var preview = await _runtime.PreviewAsync(_rules, _state, tickToken);
                _state = preview.State;
                PublishTick(preview);
                return;
            }

            var accessToken = _session.AccessToken!;
            var broadcasterId = _session.BroadcasterId!;
            var result = await _runtime.TickAsync(
                _rules,
                _state,
                accessToken,
                broadcasterId,
                tickToken,
                isCurrentSession: () =>
                    IsCommandCurrent(commandGeneration) &&
                    _session.IsConnected &&
                    string.Equals(_session.AccessToken, accessToken, StringComparison.Ordinal) &&
                    string.Equals(_session.BroadcasterId, broadcasterId, StringComparison.Ordinal));
            _state = result.State;
            PublishTick(result);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            TickCompleted?.Invoke(
                new RuntimeTickResult(
                    new DecisionEvaluation(
                        new CategoryDecision(
                            DecisionKind.Blocked, DecisionReason.TwitchUnavailable,
                            _timeProvider.GetUtcNow(), null, null, null, null,
                            "Category automation hit a problem. It will try again."),
                        _state,
                        Array.Empty<CandidatePreview>()),
                    null,
                    _state,
                    "Category automation hit a problem. It will try again."),
                _rules);
        }
        finally
        {
            lock (_tickCancellationSync)
            {
                if (ReferenceEquals(_activeTickCancellation, tickCancellation))
                {
                    _activeTickCancellation = null;
                }
            }

            tickCancellation?.Dispose();
            _tickGate.Release();
        }
    }

    private void PublishTick(RuntimeTickResult result)
    {
        if (result.Update is not null)
        {
            _lastUpdateResult = result.Update;
        }

        TickCompleted?.Invoke(result with { LastUpdate = _lastUpdateResult }, _rules);
    }

    public async Task<AutomationRules> UpdateRulesAsync(
        Func<AutomationRules, AutomationRules> update,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        ObjectDisposedException.ThrowIf(_disposed, this);
        CancelActiveTick();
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

    public void CancelPendingObservation() => CancelActiveTick();

    public async Task InvalidateObservationAsync(CancellationToken cancellationToken = default)
    {
        CancelActiveTick();
        await _tickGate.WaitAsync(cancellationToken);
        try { _state = _state with { Pending = null }; }
        finally { _tickGate.Release(); }
    }

    private void CancelActiveTick()
    {
        CancellationTokenSource? activeTick;
        lock (_tickCancellationSync)
        {
            _commandGeneration++;
            activeTick = _activeTickCancellation;
        }

        try
        {
            activeTick?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private bool IsCommandCurrent(long generation)
    {
        lock (_tickCancellationSync)
        {
            return generation == _commandGeneration;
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
            (exception is FileNotFoundException or DirectoryNotFoundException) &&
            !File.Exists(_rulesPath) && !File.Exists($"{_rulesPath}.bak"))
        {
            _rules = new AutomationRules();
            await _ruleStore.SaveAsync(_rulesPath, _rules, cancellationToken);
            _state = _state with { Pending = null, InvalidCategoryIds = null };
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            _rules = null;
            RulesError?.Invoke($"Couldn't open your saved rules. {exception.Message}");
            await TryRecoverFromBackupAsync(cancellationToken);
        }
    }

    private async Task TryRecoverFromBackupAsync(CancellationToken cancellationToken)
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
                "Your saved rules were restored from a backup. Automation stays off until you review them.");
        }
        catch (Exception backupException) when (
            backupException is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            RulesError?.Invoke($"Couldn't open your saved rules or the backup. {backupException.Message}");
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
