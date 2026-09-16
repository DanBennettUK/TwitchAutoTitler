using TwitchAutoTitler.Core;

namespace TwitchAutoTitler.App;

/// <summary>
/// Placeholder process provider used until the M0 live gate wires the real
/// Windows process observation. It reports no processes, so the engine
/// evaluates "no eligible game" and never recommends a write.
/// </summary>
public sealed class StubProcessProvider : IProcessObservationProvider
{
    public ValueTask<IReadOnlyList<ProcessObservation>> ObserveAsync(
        DateTimeOffset observedAtUtc, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<IReadOnlyList<ProcessObservation>>(Array.Empty<ProcessObservation>());
}

/// <summary>
/// Placeholder OBS provider used until the M0 live gate wires the OBS WebSocket
/// adapter. It reports OBS as not connected, which blocks all writes.
/// </summary>
public sealed class StubObsProvider : IObsObservationProvider
{
    public ValueTask<ObsObservation> ObserveAsync(
        DateTimeOffset observedAtUtc, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new ObsObservation(
            observedAtUtc,
            IsConnected: false,
            IsStreaming: false,
            StudioModeEnabled: null,
            ProgramSceneName: null,
            PreviewSceneName: null,
            Array.Empty<ObsSceneObservation>()));
}
