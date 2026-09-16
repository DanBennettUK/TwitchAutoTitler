using System.Net.WebSockets;
using System.Runtime.Versioning;
using TwitchAutoTitler.Core;

namespace TwitchAutoTitler.Infrastructure;

/// <summary>
/// Adapts <see cref="ObsWebSocketClient"/> to the engine's
/// <see cref="IObsObservationProvider"/> contract. Each observation opens a
/// short-lived connection, reads the snapshot, and disconnects — the automation
/// loop ticks every 2 seconds, and a persistent socket with event subscriptions
/// is a later optimization once the M0 live gate proves the protocol surface.
/// </summary>
[SupportedOSPlatform("windows10.0.19041.0")]
public sealed class ObsObservationAdapter : IObsObservationProvider
{
    private readonly Func<ObsWebSocketClient> _clientFactory;

    public ObsObservationAdapter(Func<ObsWebSocketClient>? clientFactory = null)
    {
        _clientFactory = clientFactory ?? (() => new ObsWebSocketClient());
    }

    public async ValueTask<ObsObservation> ObserveAsync(
        DateTimeOffset observedAtUtc, CancellationToken cancellationToken = default)
    {
        var client = _clientFactory();
        try
        {
            await client.ConnectAsync(cancellationToken);
            return await client.ObserveAsync(observedAtUtc, cancellationToken);
        }
        catch (Exception exception) when (
            exception is ObsWebSocketException or WebSocketException or IOException or System.Text.Json.JsonException or
                ObjectDisposedException ||
                exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // Unavailable OBS blocks writes through the engine's availability gate.
            return new ObsObservation(
                observedAtUtc,
                IsConnected: false,
                IsStreaming: false,
                StudioModeEnabled: null,
                ProgramSceneName: null,
                PreviewSceneName: null,
                Array.Empty<ObsSceneObservation>());
        }
        finally
        {
            await client.DisposeAsync();
        }
    }
}
