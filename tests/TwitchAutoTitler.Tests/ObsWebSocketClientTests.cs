using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Xunit;
using TwitchAutoTitler.Infrastructure;

namespace TwitchAutoTitler.Tests;

/// <summary>
/// Fixture tests for the OBS WebSocket v5 protocol adapter. A scripted fake
/// WebSocket replays Hello/Identified and request responses; no live OBS
/// instance is contacted.
/// </summary>
public sealed class ObsWebSocketClientTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 16, 12, 0, 0, TimeSpan.Zero);

    private static JsonElement Json(string json) =>
        JsonDocument.Parse(json).RootElement.Clone();

    private static string Envelope(int op, object data) =>
        JsonSerializer.Serialize(new Dictionary<string, object?> { ["op"] = op, ["d"] = data });

    private static string Response(string requestType, string requestId, object responseData) =>
        Envelope(7, new Dictionary<string, object?>
        {
            ["requestType"] = requestType,
            ["requestId"] = requestId,
            ["requestStatus"] = new Dictionary<string, object?> { ["result"] = true, ["code"] = 100 },
            ["responseData"] = responseData,
        });

    private static string Hello(bool withAuth) => Envelope(1, withAuth
        ? new Dictionary<string, object?>
        {
            ["negotiatedRpcVersion"] = 5,
            ["authentication"] = new Dictionary<string, object?>
            {
                ["challenge"] = "+IzJvW5TQmTJsJkC",
                ["salt"] = "9jceVvS3p9Sxez9A",
            },
        }
        : new Dictionary<string, object?> { ["negotiatedRpcVersion"] = 5 });

    private static string Identified() => Envelope(2, new Dictionary<string, object?> { ["negotiatedRpcVersion"] = 5 });

    /// <summary>
    /// Fake WebSocket that answers each client send with the next scripted
    /// server message, recording the client's outgoing frames.
    /// </summary>
    private sealed class ScriptedWebSocket : WebSocket
    {
        private readonly Queue<string> _serverMessages;
        public readonly List<string> SentFrames = new();
        private bool _closed;

        public ScriptedWebSocket(IEnumerable<string> serverMessages)
        {
            _serverMessages = new Queue<string>(serverMessages);
        }

        public override WebSocketState State => _closed ? WebSocketState.Closed : WebSocketState.Open;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override string? SubProtocol => null;

        public override void Abort() => _closed = true;
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() => _closed = true;

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (_serverMessages.Count == 0)
            {
                throw new WebSocketException("Script exhausted.");
            }

            var bytes = Encoding.UTF8.GetBytes(_serverMessages.Dequeue());
            Array.Copy(bytes, buffer.Array!, bytes.Length);
            await Task.Yield();
            return new WebSocketReceiveResult(
                bytes.Length, WebSocketMessageType.Text, endOfMessage: true);
        }

        public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            SentFrames.Add(Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count));
            await Task.Yield();
        }
    }

    private static (ObsWebSocketClient Client, ScriptedWebSocket Socket) Create(
        ScriptedWebSocket socket, string? password = null)
    {
        var client = new ObsWebSocketClient(
            password: password,
            connectFactory: (_, _) => Task.FromResult<WebSocket>(socket));
        return (client, socket);
    }

    [Fact]
    public async Task ConnectAsync_NoAuth_SendsIdentifyAndCompletes()
    {
        var socket = new ScriptedWebSocket(new[] { Hello(withAuth: false), Identified() });
        var (client, _) = Create(socket);

        await client.ConnectAsync();

        Assert.Single(socket.SentFrames);
        Assert.Contains("\"rpcVersion\":5", socket.SentFrames[0]);
        Assert.DoesNotContain("authentication", socket.SentFrames[0]);
    }

    [Fact]
    public async Task ConnectAsync_WithAuth_SendsComputedAuthentication()
    {
        var socket = new ScriptedWebSocket(new[] { Hello(withAuth: true), Identified() });
        var (client, _) = Create(socket, password: "hunter2");

        await client.ConnectAsync();

        Assert.Single(socket.SentFrames);
        Assert.Contains("\"authentication\":\"", socket.SentFrames[0]);
        // The auth string is base64(SHA256(base64(SHA256(password+salt))+challenge)).
        Assert.Contains("\"rpcVersion\":5", socket.SentFrames[0]);
    }

    [Fact]
    public async Task ConnectAsync_AuthRequiredWithoutPassword_Throws()
    {
        var socket = new ScriptedWebSocket(new[] { Hello(withAuth: true) });
        var (client, _) = Create(socket, password: null);

        var exception = await Assert.ThrowsAsync<ObsWebSocketException>(
            () => client.ConnectAsync());

        Assert.Contains("password", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ObserveAsync_ConnectedAndStreaming_ReturnsPopulatedObservation()
    {
        var socket = new ScriptedWebSocket(new[]
        {
            Hello(withAuth: false),
            Identified(),
            Response("GetStreamStatus", "req-1", new { outputActive = true }),
            Response("GetSceneList", "req-2", new
            {
                currentProgramSceneName = "Game",
                scenes = new object[]
                {
                    new
                    {
                        sceneName = "Game",
                        sources = new object[]
                        {
                            new { sourceName = "EldenRing.exe", inputKind = "game_capture", sceneItemEnabled = true },
                            new { sourceName = "Webcam", inputKind = "dshow_input", sceneItemEnabled = true },
                        },
                    },
                    new { sceneName = "Starting Soon", sources = Array.Empty<object>() },
                },
            }),
            Response("GetCurrentProgramScene", "req-3", new { currentProgramSceneName = "Game" }),
            Response("GetCurrentPreviewScene", "req-4", new { currentPreviewSceneName = "Starting Soon" }),
        });
        var (client, _) = Create(socket);

        await client.ConnectAsync();
        var observation = await client.ObserveAsync(Now);

        Assert.True(observation.IsConnected);
        Assert.True(observation.IsStreaming);
        Assert.True(observation.StudioModeEnabled);
        Assert.Equal("Game", observation.ProgramSceneName);
        Assert.Equal("Starting Soon", observation.PreviewSceneName);
        Assert.Equal(2, observation.Scenes.Count);

        var gameScene = observation.Scenes.Single(s => s.Name == "Game");
        Assert.True(gameScene.IsProgramScene);
        Assert.False(gameScene.IsPreviewScene);
        Assert.Equal(2, gameScene.Sources.Count);

        var capture = gameScene.Sources[0];
        Assert.Equal("EldenRing.exe", capture.SourceIdentity);
        Assert.Equal("EldenRing.exe", capture.ExecutableIdentity);
        Assert.True(capture.ExplicitCapture);
        Assert.False(capture.CaptureHintAmbiguous);

        var webcam = gameScene.Sources[1];
        Assert.Null(webcam.ExecutableIdentity);
        Assert.True(webcam.CaptureHintAmbiguous);
    }

    [Fact]
    public async Task ObserveAsync_NotConnected_ReturnsDisconnectedObservation()
    {
        var client = new ObsWebSocketClient(
            connectFactory: (_, _) => throw new InvalidOperationException("never called"));

        var observation = await client.ObserveAsync(Now);

        Assert.False(observation.IsConnected);
        Assert.False(observation.IsStreaming);
        Assert.Empty(observation.Scenes);
    }

    [Fact]
    public async Task ObserveAsync_RequestFails_DegradesToDisconnected()
    {
        var socket = new ScriptedWebSocket(new[]
        {
            Hello(withAuth: false),
            Identified(),
            Envelope(7, new Dictionary<string, object?>
            {
                ["requestType"] = "GetStreamStatus",
                ["requestId"] = "req-1",
                ["requestStatus"] = new Dictionary<string, object?>
                {
                    ["result"] = false,
                    ["code"] = 500,
                    ["comment"] = "internal error",
                },
            }),
        });
        var (client, _) = Create(socket);

        await client.ConnectAsync();
        var observation = await client.ObserveAsync(Now);

        Assert.False(observation.IsConnected);
        Assert.Empty(observation.Scenes);
    }

    [Fact]
    public async Task ObserveAsync_SkipsEventMessagesUntilMatchingResponse()
    {
        var socket = new ScriptedWebSocket(new[]
        {
            Hello(withAuth: false),
            Identified(),
            // An unsolicited event (op 5) between requests must be skipped.
            Envelope(5, new Dictionary<string, object?>
            {
                ["eventType"] = "StreamStateChanged",
                ["eventIntent"] = 1,
                ["eventData"] = new { outputActive = true },
            }),
            Response("GetStreamStatus", "req-1", new { outputActive = false }),
            Response("GetSceneList", "req-2", new { currentProgramSceneName = "S", scenes = Array.Empty<object>() }),
            Response("GetCurrentProgramScene", "req-3", new { currentProgramSceneName = "S" }),
            Response("GetCurrentPreviewScene", "req-4", new { currentPreviewSceneName = "S" }),
        });
        var (client, _) = Create(socket);

        await client.ConnectAsync();
        var observation = await client.ObserveAsync(Now);

        Assert.True(observation.IsConnected);
        Assert.False(observation.IsStreaming);
        Assert.Equal("S", observation.ProgramSceneName);
    }

    [Fact]
    public async Task ObserveAsync_NestedSceneSource_MapsAsNestedWithoutIdentity()
    {
        var socket = new ScriptedWebSocket(new[]
        {
            Hello(withAuth: false),
            Identified(),
            Response("GetStreamStatus", "req-1", new { outputActive = false }),
            Response("GetSceneList", "req-2", new
            {
                currentProgramSceneName = "Main",
                scenes = new object[]
                {
                    new
                    {
                        sceneName = "Main",
                        sources = new object[]
                        {
                            // Nested scene reference: inputKind is empty.
                            new { sourceName = "Game Overlay", inputKind = "", sceneItemEnabled = true },
                        },
                    },
                    new { sceneName = "Game Overlay", sources = Array.Empty<object>() },
                },
            }),
            Response("GetCurrentProgramScene", "req-3", new { currentProgramSceneName = "Main" }),
            Response("GetCurrentPreviewScene", "req-4", new { currentPreviewSceneName = "Main" }),
        });
        var (client, _) = Create(socket);

        await client.ConnectAsync();
        var observation = await client.ObserveAsync(Now);

        var main = observation.Scenes.Single(s => s.Name == "Main");
        var nested = main.Sources.Single();
        Assert.Equal("Game Overlay", nested.SourceIdentity);
        Assert.Null(nested.ExecutableIdentity);
        Assert.False(nested.ExplicitCapture);
    }

    [Fact]
    public async Task ObserveAsync_DisabledSceneItem_ReportsDisabled()
    {
        var socket = new ScriptedWebSocket(new[]
        {
            Hello(withAuth: false),
            Identified(),
            Response("GetStreamStatus", "req-1", new { outputActive = false }),
            Response("GetSceneList", "req-2", new
            {
                currentProgramSceneName = "Game",
                scenes = new object[]
                {
                    new
                    {
                        sceneName = "Game",
                        sources = new object[]
                        {
                            new { sourceName = "Game.exe", inputKind = "game_capture", sceneItemEnabled = false },
                        },
                    },
                },
            }),
            Response("GetCurrentProgramScene", "req-3", new { currentProgramSceneName = "Game" }),
            Response("GetCurrentPreviewScene", "req-4", new { currentPreviewSceneName = "Game" }),
        });
        var (client, _) = Create(socket);

        await client.ConnectAsync();
        var observation = await client.ObserveAsync(Now);

        var source = observation.Scenes.Single().Sources.Single();
        Assert.False(source.Enabled);
    }
}
