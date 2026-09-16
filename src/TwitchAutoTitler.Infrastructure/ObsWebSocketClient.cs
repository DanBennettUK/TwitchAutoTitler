using System.Net.WebSockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using TwitchAutoTitler.Core;

namespace TwitchAutoTitler.Infrastructure;

/// <summary>
/// OBS WebSocket v5 protocol adapter (PLAN.md §4 OBS provider): connects to the
/// bundled obs-websocket interface, authenticates with the configured password,
/// and reads streaming state, the current program scene, and scene source lists
/// into the engine-facing <see cref="ObsObservation"/>. Read-only: this adapter
/// never mutates OBS state.
/// </summary>
[SupportedOSPlatform("windows10.0.19041.0")]
public sealed class ObsWebSocketClient : IAsyncDisposable
{
    public const int ProtocolVersion = 5;

    private readonly Uri _uri;
    private readonly string? _password;
    private readonly Func<Uri, CancellationToken, Task<WebSocket>> _connectFactory;
    private WebSocket? _socket;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private int _nextRequestId;

    public ObsWebSocketClient(
        Uri? uri = null,
        string? password = null,
        Func<Uri, CancellationToken, Task<WebSocket>>? connectFactory = null)
    {
        _uri = uri ?? new Uri("ws://127.0.0.1:4455");
        _password = password;
        _connectFactory = connectFactory ?? DefaultConnectAsync;
    }

    public bool IsConnected => _socket is { State: WebSocketState.Open };

    /// <summary>Connects and authenticates. Throws ObsWebSocketException on failure.</summary>
    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        await DisconnectAsync();
        var socket = await _connectFactory(_uri, cancellationToken);
        _socket = socket;

        // op 1: Hello — carries the challenge when authentication is required.
        var hello = await ReceiveMessageAsync(cancellationToken);
        if (hello.Op != 1)
        {
            throw new ObsWebSocketException($"Expected Hello (op 1) but received op {hello.Op}.");
        }

        var negotiatedRpcVersion = GetNestedInt(hello.Data, "negotiatedRpcVersion", "rpcVersion");
        if (negotiatedRpcVersion is not (null or ProtocolVersion))
        {
            throw new ObsWebSocketException(
                $"OBS negotiated RPC version {negotiatedRpcVersion}; this client supports {ProtocolVersion}.");
        }

        var challenge = GetNestedString(hello.Data, "authentication", "challenge");
        if (challenge is not null)
        {
            if (string.IsNullOrEmpty(_password))
            {
                throw new ObsWebSocketException(
                    "OBS requires a WebSocket password; configure one in OBS settings.");
            }

            var salt = GetNestedString(hello.Data, "authentication", "salt")
                ?? throw new ObsWebSocketException("OBS sent a challenge without a salt.");
            var auth = ComputeAuth(_password, salt, challenge);

            // op 1: Identify with the computed authentication string.
            await SendMessageAsync(1, new Dictionary<string, object?>
            {
                ["rpcVersion"] = ProtocolVersion,
                ["authentication"] = auth,
            }, cancellationToken);

            var identified = await ReceiveMessageAsync(cancellationToken);
            if (identified.Op != 2)
            {
                throw new ObsWebSocketException(
                    $"Expected Identified (op 2) but received op {identified.Op}.");
            }
        }
        else
        {
            // No auth required; still identify.
            await SendMessageAsync(1, new Dictionary<string, object?>
            {
                ["rpcVersion"] = ProtocolVersion,
            }, cancellationToken);

            var identified = await ReceiveMessageAsync(cancellationToken);
            if (identified.Op != 2)
            {
                throw new ObsWebSocketException(
                    $"Expected Identified (op 2) but received op {identified.Op}.");
            }
        }
    }

    /// <summary>
    /// Reads the full OBS snapshot: streaming state, program/preview scenes and
    /// the program scene's source list with capture hints.
    /// </summary>
    public async Task<ObsObservation> ObserveAsync(
        DateTimeOffset observedAtUtc, CancellationToken cancellationToken = default)
    {
        if (!IsConnected)
        {
            return Disconnected(observedAtUtc);
        }

        try
        {
            var streamStatus = await CallAsync("GetStreamStatus", null, cancellationToken);
            var sceneList = await CallAsync("GetSceneList", null, cancellationToken);
            var currentProgramScene = await CallAsync("GetCurrentProgramScene", null, cancellationToken);
            var currentPreviewScene = await CallSafeAsync("GetCurrentPreviewScene", cancellationToken);

            var isStreaming = GetBool(streamStatus, "outputActive") ?? false;
            var programSceneName = GetString(currentProgramScene, "currentProgramSceneName")
                ?? GetString(currentProgramScene, "sceneName");
            var previewSceneName = currentPreviewScene is null
                ? null
                : GetString(currentPreviewScene.Value, "currentPreviewSceneName")
                    ?? GetString(currentPreviewScene.Value, "sceneName");

            var scenes = ParseScenes(sceneList, programSceneName, previewSceneName);
            return new ObsObservation(
                observedAtUtc,
                IsConnected: true,
                IsStreaming: isStreaming,
                StudioModeEnabled: previewSceneName is not null,
                ProgramSceneName: programSceneName,
                PreviewSceneName: previewSceneName,
                scenes);
        }
        catch (Exception exception) when (
            exception is ObsWebSocketException or WebSocketException or IOException or JsonException)
        {
            // A failed poll degrades to a disconnected observation; the engine's
            // availability gate then blocks writes until the next reconnect.
            await DisconnectAsync();
            return Disconnected(observedAtUtc);
        }
    }

    /// <summary>Disconnects; safe to call when already disconnected.</summary>
    public async Task DisconnectAsync()
    {
        if (_socket is { } socket)
        {
            _socket = null;
            try
            {
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
                }
            }
            catch (Exception exception) when (
                exception is WebSocketException or IOException or OperationCanceledException)
            {
            }
            finally
            {
                socket.Dispose();
            }
        }
    }

    private static ObsObservation Disconnected(DateTimeOffset observedAtUtc) => new(
        observedAtUtc, IsConnected: false, IsStreaming: false, StudioModeEnabled: null,
        ProgramSceneName: null, PreviewSceneName: null, Array.Empty<ObsSceneObservation>());

    private async Task<JsonElement> CallAsync(
        string requestType, JsonElement? requestData, CancellationToken cancellationToken)
    {
        var requestId = $"req-{Interlocked.Increment(ref _nextRequestId)}";
        var data = new Dictionary<string, object?>
        {
            ["requestType"] = requestType,
            ["requestId"] = requestId,
        };
        if (requestData is { } payload)
        {
            data["requestData"] = payload;
        }

        await _sendGate.WaitAsync(cancellationToken);
        try
        {
            await SendRawAsync(6, data, cancellationToken);
        }
        finally
        {
            _sendGate.Release();
        }

        // Read until the matching response arrives; events (op 5) are skipped.
        while (true)
        {
            var message = await ReceiveMessageAsync(cancellationToken);
            if (message.Op != 7)
            {
                continue;
            }

            if (!string.Equals(
                    GetString(message.Data, "requestId"), requestId, StringComparison.Ordinal))
            {
                continue;
            }

            var status = GetNested(message.Data, "requestStatus");
            var result = status is not null && (GetBool(status, "result") ?? false);
            if (!result)
            {
                var code = status is null ? 0 : GetInt(status, "code") ?? 0;
                var comment = status is null ? null : GetString(status, "comment");
                throw new ObsWebSocketException(
                    $"OBS request {requestType} failed (code {code}): {comment ?? "no comment"}.");
            }

            if (message.Data.TryGetProperty("responseData", out var responseData))
            {
                return responseData.Clone();
            }

            return JsonDocument.Parse("{}").RootElement;
        }
    }

    private async Task<JsonElement?> CallSafeAsync(string requestType, CancellationToken cancellationToken)
    {
        try
        {
            return await CallAsync(requestType, null, cancellationToken);
        }
        catch (ObsWebSocketException)
        {
            // Preview scene is unavailable when Studio Mode is off; that is normal.
            return null;
        }
    }

    private static IReadOnlyList<ObsSceneObservation> ParseScenes(
        JsonElement sceneList, string? programSceneName, string? previewSceneName)
    {
        var scenes = new List<ObsSceneObservation>();
        if (!sceneList.TryGetProperty("scenes", out var rawScenes) ||
            rawScenes.ValueKind != JsonValueKind.Array)
        {
            return scenes;
        }

        foreach (var rawScene in rawScenes.EnumerateArray())
        {
            var name = GetString(rawScene, "sceneName") ?? string.Empty;
            var isProgram = string.Equals(name, programSceneName, StringComparison.OrdinalIgnoreCase);
            var isPreview = string.Equals(name, previewSceneName, StringComparison.OrdinalIgnoreCase);
            var sources = new List<ObsSourceObservation>();
            if (rawScene.TryGetProperty("sources", out var rawSources) &&
                rawSources.ValueKind == JsonValueKind.Array)
            {
                foreach (var rawSource in rawSources.EnumerateArray())
                {
                    var source = ParseSource(rawSource);
                    if (source is not null)
                    {
                        sources.Add(source);
                    }
                }
            }

            scenes.Add(new ObsSceneObservation(name, isProgram, isPreview, sources));
        }

        return scenes;
    }

    /// <summary>
    /// Maps an OBS scene item to an engine source observation. Only explicit
    /// game/window capture inputs produce an executable identity hint; display
    /// and window capture of unknown windows stay ambiguous per PLAN.md §4.
    /// </summary>
    private static ObsSourceObservation? ParseSource(JsonElement rawSource)
    {
        var sourceName = GetString(rawSource, "sourceName") ?? string.Empty;
        var inputKind = GetString(rawSource, "inputKind") ?? string.Empty;
        var enabled = GetBool(rawSource, "sceneItemEnabled") ?? true;

        // Nested scenes and groups appear as sources with inputKind empty/scene.
        var isNestedScene = inputKind.Length == 0 || inputKind == "scene";

        string? executableIdentity = null;
        var explicitCapture = false;
        var ambiguous = false;

        if (inputKind == "game_capture")
        {
            explicitCapture = true;
            // The capture target is a hint only; obs-websocket v5 does not expose
            // the hooked process in the scene item payload, so the identity is
            // unknown here and the engine falls back to foreground evidence.
            ambiguous = true;
        }
        else if (inputKind == "window_capture")
        {
            explicitCapture = true;
            ambiguous = true;
        }
        else if (inputKind == "dshow_input" || inputKind == "display_capture")
        {
            // Camera/display capture never identifies a game.
            ambiguous = true;
        }

        // Source names that exactly match a mapped executable file name are the
        // one supported identity hint (users commonly name captures after games).
        if (sourceName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            executableIdentity = sourceName;
            ambiguous = false;
        }

        return new ObsSourceObservation(
            sourceName,
            executableIdentity,
            enabled,
            Visible: true,
            explicitCapture,
            ambiguous,
            ParentVisible: true);
    }

    private static string ComputeAuth(string password, string salt, string challenge)
    {
        var secret = Convert.ToBase64String(
            System.Security.Cryptography.SHA256.HashData(
                Encoding.UTF8.GetBytes(password + salt)));
        return Convert.ToBase64String(
            System.Security.Cryptography.SHA256.HashData(
                Encoding.UTF8.GetBytes(secret + challenge)));
    }

    private static async Task<WebSocket> DefaultConnectAsync(Uri uri, CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        await socket.ConnectAsync(uri, cancellationToken);
        return socket;
    }

    private async Task<(int Op, JsonElement Data)> ReceiveMessageAsync(
        CancellationToken cancellationToken)
    {
        var socket = _socket ?? throw new ObsWebSocketException("The OBS socket is not connected.");
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(
                new ArraySegment<byte>(buffer), cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                throw new ObsWebSocketException("The OBS socket closed during a read.");
            }

            message.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
            {
                break;
            }
        }

        var document = JsonDocument.Parse(Encoding.UTF8.GetString(message.ToArray()));
        using (document)
        {
            var op = document.RootElement.TryGetProperty("op", out var opElement)
                ? opElement.GetInt32()
                : throw new ObsWebSocketException("An OBS message lacked an op field.");
            var data = document.RootElement.TryGetProperty("d", out var dataElement)
                ? dataElement.Clone()
                : throw new ObsWebSocketException("An OBS message lacked a d field.");
            return (op, data);
        }
    }

    private async Task SendMessageAsync(
        int op, Dictionary<string, object?> data, CancellationToken cancellationToken)
    {
        await _sendGate.WaitAsync(cancellationToken);
        try
        {
            await SendRawAsync(op, data, cancellationToken);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private async Task SendRawAsync(
        int op, Dictionary<string, object?> data, CancellationToken cancellationToken)
    {
        var socket = _socket ?? throw new ObsWebSocketException("The OBS socket is not connected.");
        var envelope = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["op"] = op,
            ["d"] = data,
        });
        var bytes = Encoding.UTF8.GetBytes(envelope);
        await socket.SendAsync(
            new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cancellationToken);
    }

    private static string? GetString(JsonElement? element, string property) =>
        element is { ValueKind: JsonValueKind.Object } inner &&
        inner.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool? GetBool(JsonElement? element, string property) =>
        element is { ValueKind: JsonValueKind.Object } inner &&
        inner.TryGetProperty(property, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => (bool?)null,
            }
            : null;

    private static int? GetInt(JsonElement? element, string property) =>
        element is { ValueKind: JsonValueKind.Object } inner &&
        inner.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.Number
            ? value.GetInt32()
            : null;

    private static JsonElement? GetNested(JsonElement? element, string property) =>
        element is { ValueKind: JsonValueKind.Object } inner &&
        inner.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.Object
            ? value.Clone()
            : null;

    private static string? GetNestedString(JsonElement element, string container, string property) =>
        GetNested(element, container) is { } nested ? GetString(nested, property) : null;

    private static int? GetNestedInt(JsonElement element, string container, string property)
    {
        if (GetNested(element, container) is not { } nested)
        {
            return null;
        }

        return GetInt(nested, property);
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync();
        _sendGate.Dispose();
    }
}

/// <summary>Protocol-level failure raised by the OBS WebSocket client.</summary>
public sealed class ObsWebSocketException : Exception
{
    public ObsWebSocketException(string message) : base(message)
    {
    }
}
