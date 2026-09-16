using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using TwitchAutoTitler.Infrastructure;
using Xunit;

namespace TwitchAutoTitler.Tests;

public sealed class ObsWebSocketClientTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 16, 12, 0, 0, TimeSpan.Zero);

    private static string Envelope(int op, object data) =>
        JsonSerializer.Serialize(new { op, d = data });

    private static string Hello(bool auth = false, int rpcVersion = 1) =>
        auth
            ? Envelope(0, new
            {
                obsWebSocketVersion = "5.5.2", rpcVersion,
                authentication = new
                {
                    challenge = "+IxH4CnCiqpX1rM9scsNynZzbOe4KhDeYcTNS3PDaeY=",
                    salt = "lM1GncleQOaCu9lT1yeUZhFYnqhsLLP1G5lAGo3ixaI="
                }
            })
            : Envelope(0, new { obsWebSocketVersion = "5.5.2", rpcVersion });

    private static object Item(string name, string? kind = null, bool enabled = true,
        bool scene = false, bool group = false) => new
    {
        sourceName = name,
        sourceUuid = name + "-uuid",
        sourceType = scene ? "OBS_SOURCE_TYPE_SCENE" : "OBS_SOURCE_TYPE_INPUT",
        inputKind = kind,
        isGroup = group,
        sceneItemId = 1,
        sceneItemIndex = 0,
        sceneItemEnabled = enabled,
        sceneItemLocked = false,
        sceneItemTransform = new { }
    };

    private static ObsWebSocketClient Client(ScriptedWebSocket socket, string? password = null) =>
        new(password: password, connectFactory: (_, _) => Task.FromResult<WebSocket>(socket));

    [Fact]
    public async Task NoAuthNegotiatesRpcOneWithoutAuthentication()
    {
        var socket = new ScriptedWebSocket();
        await using var client = Client(socket);
        await client.ConnectAsync();
        Assert.True(client.IsConnected);
        var frame = Assert.Single(socket.SentFrames);
        Assert.Equal(1, frame.GetProperty("op").GetInt32());
        var data = frame.GetProperty("d");
        Assert.Equal(1, data.GetProperty("rpcVersion").GetInt32());
        Assert.Equal(0, data.GetProperty("eventSubscriptions").GetInt32());
        Assert.False(data.TryGetProperty("authentication", out _));
    }

    [Fact]
    public async Task AuthenticationMatchesFixedChallengeVector()
    {
        var socket = new ScriptedWebSocket(Hello(auth: true));
        await using var client = Client(socket, "supersecretpassword");
        await client.ConnectAsync();
        Assert.Equal("1Ct943GAT+6YQUUX47Ia/ncufilbe6+oD6lY+5kaCu4=",
            Assert.Single(socket.SentFrames).GetProperty("d").GetProperty("authentication").GetString());
    }

    [Fact]
    public async Task NewerServerCanNegotiateSupportedRpcOne()
    {
        var socket = new ScriptedWebSocket(Hello(rpcVersion: 2));
        await using var client = Client(socket);
        await client.ConnectAsync();
        Assert.True(client.IsConnected);
        Assert.Equal(1, Assert.Single(socket.SentFrames).GetProperty("d").GetProperty("rpcVersion").GetInt32());
    }

    [Theory]
    [InlineData(1, "{\"rpcVersion\":1}")]
    [InlineData(0, "{}")]
    [InlineData(0, "{\"rpcVersion\":0}")]
    [InlineData(0, "{\"rpcVersion\":\"1\"}")]
    [InlineData(0, "{\"negotiatedRpcVersion\":{\"rpcVersion\":1}}")]
    [InlineData(0, "{\"rpcVersion\":1,\"authentication\":{}}")]
    public async Task InvalidHelloIsRejectedAndSocketDisposed(int op, string data)
    {
        using var document = JsonDocument.Parse(data);
        var socket = new ScriptedWebSocket(Envelope(op, document.RootElement));
        await using var client = Client(socket, "password");
        await Assert.ThrowsAsync<ObsWebSocketException>(() => client.ConnectAsync());
        Assert.False(client.IsConnected);
        Assert.True(socket.Disposed);
        Assert.Empty(socket.SentFrames);
    }

    [Theory]
    [InlineData(1, "{\"negotiatedRpcVersion\":1}")]
    [InlineData(2, "{\"negotiatedRpcVersion\":5}")]
    [InlineData(2, "{}")]
    public async Task InvalidIdentifiedIsRejected(int op, string data)
    {
        using var document = JsonDocument.Parse(data);
        var socket = new ScriptedWebSocket { Identified = Envelope(op, document.RootElement) };
        await using var client = Client(socket);
        await Assert.ThrowsAsync<ObsWebSocketException>(() => client.ConnectAsync());
        Assert.False(client.IsConnected);
        Assert.True(socket.Disposed);
    }

    [Fact]
    public async Task AuthenticationRequiresPassword()
    {
        var socket = new ScriptedWebSocket(Hello(auth: true));
        await using var client = Client(socket);
        var error = await Assert.ThrowsAsync<ObsWebSocketException>(() => client.ConnectAsync());
        Assert.Contains("password", error.Message);
        Assert.True(socket.Disposed);
    }

    [Fact]
    public async Task SnapshotUsesSceneItemRequestsAndSeparatesProgramFromPreview()
    {
        var socket = new ScriptedWebSocket
        {
            Preview = "Preview",
            SceneNames = ["Main", "Preview"],
            Items =
            {
                ["Main"] = [Item("Game.exe", "game_capture"), Item("Camera.exe", "dshow_input")],
                ["Preview"] = [Item("Other.exe", "window_capture")]
            }
        };
        await using var client = Client(socket);
        await client.ConnectAsync();
        var observation = await client.ObserveAsync(Now);
        Assert.True(observation.IsConnected);
        Assert.True(observation.IsStreaming);
        Assert.True(observation.StudioModeEnabled);
        Assert.Equal(Now, observation.ObservedAtUtc);
        var program = Assert.Single(observation.Scenes, s => s.IsProgramScene);
        Assert.Equal("Main", program.Name);
        Assert.Equal(2, program.Sources.Count);
        var capture = program.Sources[0];
        Assert.True(capture.ExplicitCapture);
        Assert.True(capture.CaptureHintAmbiguous);
        Assert.Null(capture.ExecutableIdentity);
        Assert.True(capture.IsEffectivelyVisible);
        Assert.False(program.Sources[1].ExplicitCapture);
        Assert.Null(program.Sources[1].ExecutableIdentity);
        var preview = Assert.Single(observation.Scenes, s => s.IsPreviewScene);
        Assert.Equal("Other.exe", Assert.Single(preview.Sources).SourceIdentity);
        Assert.Equal(new[] { "GetVersion", "GetStreamStatus", "GetSceneList", "GetSceneItemList", "GetSceneItemList" },
            socket.Requests.Select(r => r.Type));
        Assert.Equal(new[] { "Main", "Preview" }, socket.Requests.Skip(3).Select(r => r.Scene));
    }

    [Fact]
    public async Task StudioModeOffUsesNullPreviewWithoutUnsupportedPreviewRequest()
    {
        var socket = new ScriptedWebSocket { Streaming = false };
        await using var client = Client(socket);
        await client.ConnectAsync();
        var observation = await client.ObserveAsync(Now);
        Assert.True(observation.IsConnected);
        Assert.False(observation.IsStreaming);
        Assert.False(observation.StudioModeEnabled);
        Assert.Null(observation.PreviewSceneName);
        Assert.Empty(Assert.Single(observation.Scenes).Sources);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task NestedSceneAndGroupInheritEveryAncestorsVisibility(bool parentEnabled, bool groupEnabled)
    {
        var socket = new ScriptedWebSocket
        {
            Items =
            {
                ["Main"] = [Item("Nested", scene: true, enabled: parentEnabled)],
                ["Nested"] = [Item("Group", kind: "group", group: true, enabled: groupEnabled)],
                ["Group"] = [Item("Game.exe", "game_capture"), Item("Hidden", "window_capture", enabled: false)]
            }
        };
        await using var client = Client(socket);
        await client.ConnectAsync();
        var observation = await client.ObserveAsync(Now);
        Assert.True(observation.IsConnected);
        var sources = Assert.Single(observation.Scenes).Sources;
        var game = Assert.Single(sources, s => s.SourceIdentity == "Game.exe");
        Assert.True(game.Enabled);
        Assert.True(game.Visible);
        Assert.Equal(parentEnabled && groupEnabled, game.ParentVisible);
        Assert.Equal(parentEnabled && groupEnabled, game.IsEffectivelyVisible);
        var hidden = Assert.Single(sources, s => s.SourceIdentity == "Hidden");
        Assert.False(hidden.Enabled);
        Assert.False(hidden.Visible);
        Assert.False(hidden.IsEffectivelyVisible);
        Assert.Contains(socket.Requests, r => r.Type == "GetGroupSceneItemList" && r.Scene == "Group");
        Assert.Contains(socket.Requests, r => r.Type == "GetSceneItemList" && r.Scene == "Nested");
    }

    [Fact]
    public async Task CyclesTerminateWithoutSuppressingSharedSceneOccurrences()
    {
        var socket = new ScriptedWebSocket
        {
            Items =
            {
                ["Main"] = [Item("Nested", scene: true, enabled: false), Item("Nested", scene: true)],
                ["Nested"] = [Item("Main", scene: true), Item("Game", "game_capture")]
            }
        };
        await using var client = Client(socket);
        await client.ConnectAsync();
        var observation = await client.ObserveAsync(Now);
        Assert.True(observation.IsConnected);
        var games = Assert.Single(observation.Scenes).Sources.Where(s => s.SourceIdentity == "Game").ToArray();
        Assert.Equal(2, games.Length);
        Assert.False(games[0].IsEffectivelyVisible);
        Assert.True(games[1].IsEffectivelyVisible);
        Assert.Single(socket.Requests, r => r.Scene == "Nested");
        Assert.Single(socket.Requests, r => r.Scene == "Main");
    }

    [Fact]
    public async Task ExcessiveNestingDegradesInsteadOfOverflowing()
    {
        var socket = new ScriptedWebSocket();
        socket.Items["Main"] = [Item("0", scene: true)];
        for (var i = 0; i < 70; i++)
            socket.Items[i.ToString()] = [Item((i + 1).ToString(), scene: true)];
        await using var client = Client(socket);
        await client.ConnectAsync();
        Assert.False((await client.ObserveAsync(Now)).IsConnected);
        Assert.True(socket.Disposed);
    }

    [Fact]
    public async Task ExcessiveSceneExpansionDegrades()
    {
        var socket = new ScriptedWebSocket();
        socket.Items["Main"] = Enumerable.Range(0, 4097).Select(i => Item(i.ToString())).ToArray();
        await using var client = Client(socket);
        await client.ConnectAsync();
        Assert.False((await client.ObserveAsync(Now)).IsConnected);
    }

    [Fact]
    public async Task EventsAndUnrelatedResponseIdsAreSkipped()
    {
        var socket = new ScriptedWebSocket { InjectUnrelatedMessages = true };
        await using var client = Client(socket);
        await client.ConnectAsync();
        Assert.True((await client.ObserveAsync(Now)).IsConnected);
    }

    [Theory]
    [InlineData("GetStreamStatus")]
    [InlineData("GetSceneList")]
    [InlineData("GetSceneItemList")]
    [InlineData("GetGroupSceneItemList")]
    public async Task FailedReadDegradesAndClosesConnection(string failedRequest)
    {
        var socket = new ScriptedWebSocket
        {
            FailedRequest = failedRequest,
            Items = { ["Main"] = [Item("Group", group: true)], ["Group"] = [] }
        };
        await using var client = Client(socket);
        await client.ConnectAsync();
        var observation = await client.ObserveAsync(Now);
        Assert.False(observation.IsConnected);
        Assert.Empty(observation.Scenes);
        Assert.False(client.IsConnected);
        Assert.True(socket.Disposed);
    }

    [Theory]
    [InlineData("GetSceneList")]
    [InlineData("GetSceneItemList")]
    public async Task MissingResponseArraysDegrade(string request)
    {
        var socket = new ScriptedWebSocket { MalformedRequest = request };
        await using var client = Client(socket);
        await client.ConnectAsync();
        Assert.False((await client.ObserveAsync(Now)).IsConnected);
    }

    [Fact]
    public async Task MissingItemVisibilityDoesNotDefaultToVisible()
    {
        var socket = new ScriptedWebSocket();
        socket.Items["Main"] = [new { sourceName = "Game", inputKind = "game_capture" }];
        await using var client = Client(socket);
        await client.ConnectAsync();
        Assert.False((await client.ObserveAsync(Now)).IsConnected);
    }

    [Fact]
    public async Task InconsistentProgramSceneDegrades()
    {
        var socket = new ScriptedWebSocket { SceneNames = ["Other"] };
        await using var client = Client(socket);
        await client.ConnectAsync();
        Assert.False((await client.ObserveAsync(Now)).IsConnected);
    }

    [Fact]
    public async Task NotConnectedReturnsDisconnectedWithoutRequests()
    {
        var socket = new ScriptedWebSocket();
        await using var client = Client(socket);
        Assert.False((await client.ObserveAsync(Now)).IsConnected);
        Assert.Empty(socket.SentFrames);
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("{\"op\":0,\"d\":null}")]
    [InlineData("{\"op\":\"hello\",\"d\":{}}")]
    public async Task AdapterDegradesMalformedHandshakeAndDisposesSocket(string hello)
    {
        var socket = new ScriptedWebSocket(hello);
        var adapter = new ObsObservationAdapter(() => Client(socket));
        Assert.False((await adapter.ObserveAsync(Now)).IsConnected);
        Assert.True(socket.Disposed);
    }

    [Fact]
    public async Task AdapterCanRecoverOnNextSnapshotAfterFailure()
    {
        var failed = new ScriptedWebSocket { FailedRequest = "GetSceneItemList" };
        var recovered = new ScriptedWebSocket();
        var sockets = new Queue<ScriptedWebSocket>([failed, recovered]);
        var adapter = new ObsObservationAdapter(() => Client(sockets.Dequeue()));
        Assert.False((await adapter.ObserveAsync(Now)).IsConnected);
        Assert.True((await adapter.ObserveAsync(Now.AddSeconds(2))).IsConnected);
        Assert.True(failed.Disposed);
        Assert.True(recovered.Disposed);
    }

    [Fact]
    public async Task CancellationInterruptsHandshakeAndCleansUp()
    {
        var socket = new ScriptedWebSocket { StallReceives = true };
        await using var client = Client(socket);
        using var cancellation = new CancellationTokenSource();
        var connecting = client.ConnectAsync(cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting);
        Assert.False(client.IsConnected);
        Assert.True(socket.Disposed);
    }

    [Fact]
    public async Task OversizedHandshakeIsRejectedAndDisposed()
    {
        var socket = new ScriptedWebSocket(new string(' ', 4 * 1024 * 1024 + 1));
        await using var client = Client(socket);
        await Assert.ThrowsAsync<ObsWebSocketException>(() => client.ConnectAsync());
        Assert.True(socket.Disposed);
    }

    [Fact]
    public async Task SnapshotDeadlineDegradesSilentPeer()
    {
        var socket = new ScriptedWebSocket();
        await using var client = Client(socket);
        await client.ConnectAsync();
        socket.StallReceives = true;
        // The caller does not cancel: the client must enforce its own deadline.
        var observation = await client.ObserveAsync(Now).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.False(observation.IsConnected);
        Assert.True(socket.Disposed);
    }

    private sealed class ScriptedWebSocket : WebSocket
    {
        private readonly Queue<byte[]> _messages = new();
        private int _offset;
        public List<JsonElement> SentFrames { get; } = [];
        public List<(string Type, string? Scene)> Requests { get; } = [];
        public Dictionary<string, object[]> Items { get; } = new() { ["Main"] = [] };
        public string[] SceneNames { get; set; } = ["Main"];
        public string? Preview { get; set; }
        public bool Streaming { get; set; } = true;
        public bool Disposed { get; private set; }
        public bool InjectUnrelatedMessages { get; set; }
        public bool StallReceives { get; set; }
        public string? FailedRequest { get; set; }
        public string? MalformedRequest { get; set; }
        public string Identified { get; set; } = Envelope(2, new { negotiatedRpcVersion = 1 });

        public ScriptedWebSocket(string? hello = null) => Enqueue(hello ?? Hello());
        private void Enqueue(string message) => _messages.Enqueue(Encoding.UTF8.GetBytes(message));
        public override WebSocketState State => Disposed ? WebSocketState.Closed : WebSocketState.Open;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override string? SubProtocol => null;
        public override void Abort() => Disposed = true;
        public override void Dispose() => Disposed = true;
        public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken token) =>
            Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken token) =>
            Task.CompletedTask;

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (StallReceives) await Task.Delay(Timeout.InfiniteTimeSpan, token);
            await Task.Yield();
            if (!_messages.TryPeek(out var bytes)) throw new WebSocketException("Script exhausted.");
            var count = Math.Min(buffer.Count, bytes.Length - _offset);
            Array.Copy(bytes, _offset, buffer.Array!, buffer.Offset, count);
            _offset += count;
            var end = _offset == bytes.Length;
            if (end)
            {
                _messages.Dequeue();
                _offset = 0;
            }
            return new WebSocketReceiveResult(count, WebSocketMessageType.Text, end);
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using var document = JsonDocument.Parse(Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count));
            var frame = document.RootElement.Clone();
            SentFrames.Add(frame);
            var data = frame.GetProperty("d");
            if (frame.GetProperty("op").GetInt32() == 1)
            {
                Enqueue(Identified);
                return Task.CompletedTask;
            }
            Assert.Equal(6, frame.GetProperty("op").GetInt32());
            var request = data.GetProperty("requestType").GetString()!;
            var id = data.GetProperty("requestId").GetString()!;
            string? scene = data.TryGetProperty("requestData", out var args)
                ? args.GetProperty("sceneName").GetString() : null;
            Requests.Add((request, scene));
            // Unknown or mutating requests fail the fixture rather than being silently accepted.
            object response = request switch
            {
                "GetVersion" => new
                {
                    obsWebSocketVersion = "5.5.2",
                    rpcVersion = 1,
                    availableRequests = new[] { "GetVersion", "GetStreamStatus", "GetSceneList", "GetSceneItemList", "GetGroupSceneItemList" }
                },
                "GetStreamStatus" => new { outputActive = Streaming, outputReconnecting = false },
                "GetSceneList" => new
                {
                    currentProgramSceneName = "Main",
                    currentProgramSceneUuid = "main-uuid",
                    currentPreviewSceneName = Preview,
                    currentPreviewSceneUuid = Preview is null ? null : "preview-uuid",
                    scenes = SceneNames.Select((name, index) => new
                    {
                        sceneIndex = index, sceneName = name, sceneUuid = name + "-uuid"
                    }).ToArray()
                },
                "GetSceneItemList" or "GetGroupSceneItemList" => new { sceneItems = Items[scene!] },
                _ => throw new InvalidOperationException("Unexpected request: " + request)
            };
            if (request == MalformedRequest) response = new { };
            if (InjectUnrelatedMessages)
            {
                Enqueue(Envelope(5, new { eventType = "StreamStateChanged", eventIntent = 64 }));
                Enqueue(Envelope(7, new { requestId = "unrelated" }));
            }
            Enqueue(Envelope(7, new
            {
                requestType = request, requestId = id,
                requestStatus = new { result = request != FailedRequest, code = request == FailedRequest ? 600 : 100 },
                responseData = response
            }));
            return Task.CompletedTask;
        }
    }
}
