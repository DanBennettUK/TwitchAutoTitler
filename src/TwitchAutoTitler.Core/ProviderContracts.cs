namespace TwitchAutoTitler.Core;

public interface IProcessObservationProvider
{
    ValueTask<IReadOnlyList<ProcessObservation>> ObserveAsync(
        DateTimeOffset observedAtUtc,
        CancellationToken cancellationToken = default);
}

public interface IObsObservationProvider
{
    ValueTask<ObsObservation> ObserveAsync(
        DateTimeOffset observedAtUtc,
        CancellationToken cancellationToken = default);
}

public interface ITwitchObservationProvider
{
    ValueTask<TwitchObservation> ObserveAsync(
        DateTimeOffset observedAtUtc,
        CancellationToken cancellationToken = default);
}
