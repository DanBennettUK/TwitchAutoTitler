using System.Net.WebSockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using TwitchAutoTitler.Core;

namespace TwitchAutoTitler.Infrastructure;

[SupportedOSPlatform("windows10.0.19041.0")]
public sealed class ObsWebSocketClient : IAsyncDisposable
{
    public const int ObsWebSocketMajorVersion = 5;
    public const int RpcVersion = 1;
    private const int HelloOpCode = 0;
    private const int IdentifyOpCode = 1;
    private const int IdentifiedOpCode = 2;
    private const int RequestOpCode = 6;
    private const int RequestResponseOpCode = 7;
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(8);

    private readonly Uri _uri;
    private readonly string? _password;
    private readonly Func<Uri, CancellationToken, Task<WebSocket>> _connectFactory;
    private WebSocket? _socket;
    private bool _identified;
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

    public bool IsConnected => _identified && _socket is { State: WebSocketState.Open };

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        await DisconnectAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(OperationTimeout);
        var token = timeout.Token;
        try
        {
            _socket = await _connectFactory(_uri, token);
            var hello = await ReceiveMessageAsync(token);
            if (hello.Op != HelloOpCode)
                throw new ObsWebSocketException($"Expected Hello (op {HelloOpCode}) but received op {hello.Op}.");

            if (GetInt(hello.Data, "rpcVersion") is not { } serverVersion || serverVersion < RpcVersion)
                throw new ObsWebSocketException("OBS did not advertise a supported RPC version.");

            string? authentication = null;
            if (hello.Data.TryGetProperty("authentication", out _))
            {
                if (string.IsNullOrEmpty(_password))
                    throw new ObsWebSocketException("OBS requires a WebSocket password.");
                var challenge = GetNestedString(hello.Data, "authentication", "challenge");
                var salt = GetNestedString(hello.Data, "authentication", "salt");
                if (string.IsNullOrEmpty(challenge) || string.IsNullOrEmpty(salt))
                    throw new ObsWebSocketException("OBS sent an invalid authentication challenge.");
                authentication = ComputeAuth(_password, salt, challenge);
            }

            await SendEnvelopeAsync(writer =>
            {
                writer.WriteNumber("op", IdentifyOpCode);
                writer.WritePropertyName("d");
                writer.WriteStartObject();
                writer.WriteNumber("rpcVersion", RpcVersion);
                writer.WriteNumber("eventSubscriptions", 0);
                if (authentication is not null)
                {
                    writer.WriteString("authentication", authentication);
                }

                writer.WriteEndObject();
            }, token);
            var identified = await ReceiveMessageAsync(token);
            if (identified.Op != IdentifiedOpCode || GetInt(identified.Data, "negotiatedRpcVersion") != RpcVersion)
                throw new ObsWebSocketException("OBS did not identify this client with RPC version 1.");
            _identified = true;
        }
        catch
        {
            _socket?.Dispose();
            _socket = null;
            _identified = false;
            throw;
        }
    }

    public async Task<ObsObservation> ObserveAsync(
        DateTimeOffset observedAtUtc, CancellationToken cancellationToken = default)
    {
        if (!IsConnected)
        {
            return Disconnected(observedAtUtc);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(OperationTimeout);
        var token = timeout.Token;
        try
        {
            var version = await CallAsync("GetVersion", null, token);
            ValidateCapabilities(version);
            var streamStatus = await CallAsync("GetStreamStatus", null, token);
            var sceneList = await CallAsync("GetSceneList", null, token);

            var isStreaming = GetBool(streamStatus, "outputActive") ?? false;
            var programSceneName = GetString(sceneList, "currentProgramSceneName");
            // GetSceneList returns null preview fields when Studio Mode is disabled.
            var previewSceneName = GetString(sceneList, "currentPreviewSceneName");

            var scenes = await ReadScenesAsync(sceneList, programSceneName, previewSceneName, token);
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
            exception is ObsWebSocketException or WebSocketException or IOException or JsonException ||
            exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            await DisconnectAsync();
            return Disconnected(observedAtUtc);
        }
    }

    public async Task DisconnectAsync()
    {
        _identified = false;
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

    private static void ValidateCapabilities(JsonElement version)
    {
        if (version.ValueKind != JsonValueKind.Object ||
            GetInt(version, "rpcVersion") is not { } rpcVersion ||
            rpcVersion != RpcVersion ||
            !version.TryGetProperty("availableRequests", out var availableRequests) ||
            availableRequests.ValueKind != JsonValueKind.Array)
        {
            throw new ObsWebSocketException("OBS returned an invalid capability description.");
        }

        var available = new HashSet<string>(StringComparer.Ordinal);
        foreach (var request in availableRequests.EnumerateArray())
        {
            if (request.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(request.GetString()))
            {
                available.Add(request.GetString()!);
            }
        }

        var required = new[] { "GetStreamStatus", "GetSceneList", "GetSceneItemList", "GetGroupSceneItemList" };
        var missing = required.Where(request => !available.Contains(request)).ToArray();
        if (missing.Length > 0)
        {
            throw new ObsWebSocketException($"OBS does not support the required read-only requests: {string.Join(", ", missing)}.");
        }
    }

    private async Task<JsonElement> CallAsync(
        string requestType, string? sceneName, CancellationToken cancellationToken)
    {
        var requestId = $"req-{Interlocked.Increment(ref _nextRequestId)}";
        await SendEnvelopeAsync(writer =>
        {
            writer.WriteNumber("op", RequestOpCode);
            writer.WritePropertyName("d");
            writer.WriteStartObject();
            writer.WriteString("requestType", requestType);
            writer.WriteString("requestId", requestId);
            if (sceneName is not null)
            {
                writer.WritePropertyName("requestData");
                writer.WriteStartObject();
                writer.WriteString("sceneName", sceneName);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }, cancellationToken);

        while (true)
        {
            var message = await ReceiveMessageAsync(cancellationToken);
            if (message.Op != RequestResponseOpCode)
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

            using var empty = JsonDocument.Parse("{}");
            return empty.RootElement.Clone();
        }
    }

    private async Task<IReadOnlyList<ObsSceneObservation>> ReadScenesAsync(
        JsonElement sceneList, string? programSceneName, string? previewSceneName,
        CancellationToken cancellationToken)
    {
        var scenes = new List<ObsSceneObservation>();
        if (sceneList.ValueKind != JsonValueKind.Object ||
            !sceneList.TryGetProperty("scenes", out var rawScenes) ||
            rawScenes.ValueKind != JsonValueKind.Array)
        {
            throw new ObsWebSocketException("OBS omitted the scene list.");
        }

        var cache = new Dictionary<(string Name, bool Group), JsonElement>();
        var remainingItems = 4096;
        foreach (var rawScene in rawScenes.EnumerateArray())
        {
            var name = GetString(rawScene, "sceneName");
            if (string.IsNullOrWhiteSpace(name))
                throw new ObsWebSocketException("OBS returned a scene without a name.");
            var isProgram = string.Equals(name, programSceneName, StringComparison.Ordinal);
            var isPreview = string.Equals(name, previewSceneName, StringComparison.Ordinal);
            var sources = new List<ObsSourceObservation>();
            if (isProgram || isPreview)
                await VisitAsync(name, false, true, new HashSet<(string, bool)>(), sources);

            scenes.Add(new ObsSceneObservation(name, isProgram, isPreview, sources));
        }

        if (!scenes.Any(scene => scene.IsProgramScene) ||
            previewSceneName is not null && !scenes.Any(scene => scene.IsPreviewScene))
            throw new ObsWebSocketException("OBS returned an inconsistent program/preview scene list.");
        return scenes;

        async Task VisitAsync(string name, bool group, bool parentVisible,
            HashSet<(string, bool)> ancestors, List<ObsSourceObservation> sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = (name, group);
            if (ancestors.Contains(key)) return;
            if (ancestors.Count >= 64)
                throw new ObsWebSocketException("OBS scene nesting exceeds the snapshot limit.");
            ancestors.Add(key);
            try
            {
                if (!cache.TryGetValue(key, out var items))
                {
                    var response = await CallAsync(
                        group ? "GetGroupSceneItemList" : "GetSceneItemList",
                        name,
                        cancellationToken);
                    if (response.ValueKind != JsonValueKind.Object ||
                        !response.TryGetProperty("sceneItems", out items) || items.ValueKind != JsonValueKind.Array)
                        throw new ObsWebSocketException("OBS omitted the scene items.");
                    cache.Add(key, items);
                }
                foreach (var item in items.EnumerateArray())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (--remainingItems < 0)
                        throw new ObsWebSocketException("OBS scene items exceed the snapshot limit.");
                    var source = ParseSource(item, parentVisible);
                    sources.Add(source);
                    var isGroup = GetBool(item, "isGroup") == true;
                    if (isGroup || GetString(item, "sourceType") == "OBS_SOURCE_TYPE_SCENE")
                        await VisitAsync(source.SourceIdentity, isGroup, source.IsEffectivelyVisible, ancestors, sources);
                }
            }
            finally
            {
                ancestors.Remove(key);
            }
        }
    }

    private static ObsSourceObservation ParseSource(JsonElement rawSource, bool parentVisible)
    {
        var sourceName = GetString(rawSource, "sourceName");
        if (string.IsNullOrWhiteSpace(sourceName))
            throw new ObsWebSocketException("OBS returned an item without a source name.");
        var inputKind = GetString(rawSource, "inputKind") ?? string.Empty;
        var enabled = GetBool(rawSource, "sceneItemEnabled")
            ?? throw new ObsWebSocketException("OBS omitted scene item visibility.");

        var explicitCapture = inputKind is "game_capture" or "window_capture";
        var ambiguous = explicitCapture || inputKind is "dshow_input" or "display_capture" or "monitor_capture";


        return new ObsSourceObservation(
            sourceName,
            ExecutableIdentity: null,
            enabled,
            Visible: enabled, // OBS's eye/visibility state is sceneItemEnabled.
            explicitCapture,
            ambiguous,
            ParentVisible: parentVisible);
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
        try
        {
            await socket.ConnectAsync(uri, cancellationToken);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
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

            if (result.MessageType != WebSocketMessageType.Text || message.Length + result.Count > 4 * 1024 * 1024)
                throw new ObsWebSocketException("OBS sent an unsupported or oversized message.");

            message.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
            {
                break;
            }
        }

        var document = JsonDocument.Parse(Encoding.UTF8.GetString(message.ToArray()));
        using (document)
        {
            var op = GetInt(document.RootElement, "op")
                ?? throw new ObsWebSocketException("An OBS message lacked a valid op field.");
            var data = GetNested(document.RootElement, "d")
                ?? throw new ObsWebSocketException("An OBS message lacked a valid d field.");
            return (op, data);
        }
    }

    private async Task SendEnvelopeAsync(
        Action<Utf8JsonWriter> writeProperties, CancellationToken cancellationToken)
    {
        await _sendGate.WaitAsync(cancellationToken);
        try
        {
            var socket = _socket ?? throw new ObsWebSocketException("The OBS socket is not connected.");
            using var stream = new MemoryStream();
            await using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                writeProperties(writer);
                writer.WriteEndObject();
            }

            await socket.SendAsync(
                new ArraySegment<byte>(stream.GetBuffer(), 0, (int)stream.Length),
                WebSocketMessageType.Text,
                true,
                cancellationToken);
        }
        finally
        {
            _sendGate.Release();
        }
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
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : null;

    private static JsonElement? GetNested(JsonElement? element, string property) =>
        element is { ValueKind: JsonValueKind.Object } inner &&
        inner.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.Object
            ? value.Clone()
            : null;

    private static string? GetNestedString(JsonElement element, string container, string property) =>
        GetNested(element, container) is { } nested ? GetString(nested, property) : null;

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync();
        _sendGate.Dispose();
    }
}

public sealed class ObsWebSocketException : Exception
{
    public ObsWebSocketException(string message) : base(message)
    {
    }
}
