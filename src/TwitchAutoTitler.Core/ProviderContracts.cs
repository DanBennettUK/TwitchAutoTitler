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

public interface ITwitchFreshObservationProvider
{
    ValueTask<TwitchObservation> ObserveFreshAsync(
        DateTimeOffset observedAtUtc,
        CancellationToken cancellationToken = default);
}

public interface ITwitchObservationCache
{
    void RecordCategory(string categoryId, string? categoryName);

    void Invalidate();
}
