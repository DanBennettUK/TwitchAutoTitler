using TwitchAutoTitler.Core;

namespace TwitchAutoTitler.Bridge;

public sealed class NativeObsProvider : IObsObservationProvider
{
    private readonly object _sync = new();
    private readonly TimeProvider _clock;
    private ObsInput? _input;
    private DateTimeOffset _received;
    private long _receivedMonotonic;
    private int _commandHolds;

    public NativeObsProvider(TimeProvider? clock = null) => _clock = clock ?? TimeProvider.System;
    public void HoldForCommand() => Interlocked.Increment(ref _commandHolds);
    public void ReleaseCommandHold() => Interlocked.Decrement(ref _commandHolds);

    public bool Push(ObsInput input)
    {
        lock (_sync)
        {
            if (input.Sources is null || input.Sources.Length > 4096 || input.Sources.Any(source => source is null))
                input = new ObsInput(false, false, null, null, [], true);
            var changed = _input is null || _input.Streaming != input.Streaming ||
                _input.ProgramScene != input.ProgramScene || _input.Suspended != input.Suspended ||
                !_input.Sources.SequenceEqual(input.Sources);
            _input = input;
            _received = _clock.GetUtcNow();
            _receivedMonotonic = _clock.GetTimestamp();
            return changed;
        }
    }

    public ValueTask<ObsObservation> ObserveAsync(DateTimeOffset observedAtUtc,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            var input = _input;
            var fresh = input is not null && !input.Suspended && Volatile.Read(ref _commandHolds) == 0 &&
                _clock.GetElapsedTime(_receivedMonotonic) < TimeSpan.FromSeconds(3);
            return ValueTask.FromResult(new ObsObservation(_received, fresh, fresh && input!.Streaming,
                input?.StudioMode, input?.ProgramScene, input?.PreviewScene,
                input?.ProgramScene is { } scene
                    ? new[] { new ObsSceneObservation(scene, true, false, input.Sources) }
                    : Array.Empty<ObsSceneObservation>()));
        }
    }
}
