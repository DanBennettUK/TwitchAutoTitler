using System.Net.WebSockets;
using System.Runtime.Versioning;
using TwitchAutoTitler.Core;

namespace TwitchAutoTitler.Infrastructure;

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
