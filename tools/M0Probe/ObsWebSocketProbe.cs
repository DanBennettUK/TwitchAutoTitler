using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal static class ObsProbeRunner
{
    public static int Run(string[] args)
    {
        if (!ObsProbeOptions.TryParse(args, out var options, out var parseError))
        {
            Console.WriteLine($"outcome=invalid-input reason={parseError}");
            return 2;
        }

        Console.WriteLine("probe=obs-websocket-read-only");
        Console.WriteLine($"endpointScope={(options.Endpoint.IsLoopback ? "loopback" : "configured")} endpointPort={options.Endpoint.Port}");
        Console.WriteLine($"attempts={options.Attempts} passwordProvided={options.Password is not null}");

        ObsProbeFailure? lastFailure = null;
        for (var attempt = 1; attempt <= options.Attempts; attempt++)
        {
            if (attempt > 1)
            {
                Console.WriteLine($"reconnectAttempt={attempt}");
            }

            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                var snapshot = ObsWebSocketClient.GetSnapshotAsync(options.Endpoint, options.Password, timeout.Token)
                    .GetAwaiter()
                    .GetResult();

                Console.WriteLine("outcome=success");
                Console.WriteLine("hello=ok protocol=5");
                Console.WriteLine("identify=ok");
                Console.WriteLine($"getVersion=ok rpcVersion={snapshot.RpcVersion}");
                Console.WriteLine($"getStreamStatus=ok streaming={snapshot.Streaming} reconnecting={snapshot.Reconnecting}");
                Console.WriteLine($"programScene={(snapshot.ProgramSceneAvailable ? "available" : "unavailable")}");
                Console.WriteLine($"studioMode={snapshot.StudioMode switch { true => "enabled", false => "disabled", null => "unavailable" }}");
                Console.WriteLine("snapshot=read-only-complete");
                return 0;
            }
            catch (ObsProbeFailure failure)
            {
                lastFailure = failure;
                Console.WriteLine($"attempt={attempt} outcome={failure.Outcome}");
                if (!failure.Retryable || attempt == options.Attempts)
                {
                    break;
                }

                Console.WriteLine("reconnect=retrying");
            }
            catch (OperationCanceledException)
            {
                lastFailure = new ObsProbeFailure("timeout", retryable: true);
                Console.WriteLine($"attempt={attempt} outcome=timeout");
                if (attempt == options.Attempts)
                {
                    break;
                }

                Console.WriteLine("reconnect=retrying");
            }
            catch (Exception exception) when (exception is SocketException or WebSocketException or JsonException or InvalidOperationException or ArgumentException)
            {
                lastFailure = new ObsProbeFailure("unavailable", retryable: true);
                Console.WriteLine($"attempt={attempt} outcome=unavailable");
                if (attempt == options.Attempts)
                {
                    break;
                }

                Console.WriteLine("reconnect=retrying");
            }
        }

        Console.WriteLine($"outcome={lastFailure?.Outcome ?? "unavailable"}");
        Console.WriteLine("snapshot=not-available");
        return 1;
    }
}

internal sealed class ObsProbeOptions
{
    private ObsProbeOptions(Uri endpoint, string? password, int attempts)
    {
        Endpoint = endpoint;
        Password = password;
        Attempts = attempts;
    }

    public Uri Endpoint { get; }

    public string? Password { get; }

    public int Attempts { get; }

    public static bool TryParse(string[] args, out ObsProbeOptions options, out string error)
    {
        string? endpointText = Environment.GetEnvironmentVariable("OBS_WEBSOCKET_URL");
        string? password = Environment.GetEnvironmentVariable("OBS_WEBSOCKET_PASSWORD");
        var attempts = 1;

        for (var index = 0; index < args.Length; index++)
        {
            switch (args[index].ToLowerInvariant())
            {
                case "--endpoint":
                    if (!TryReadValue(args, ref index, out endpointText))
                    {
                        options = null!;
                        error = "missing-endpoint";
                        return false;
                    }

                    break;
                case "--password":
                    if (!TryReadValue(args, ref index, out password))
                    {
                        options = null!;
                        error = "missing-password";
                        return false;
                    }

                    break;
                case "--attempts":
                    if (!TryReadValue(args, ref index, out var attemptsText) ||
                        !int.TryParse(attemptsText, out attempts) ||
                        attempts is < 1 or > 3)
                    {
                        options = null!;
                        error = "invalid-attempts";
                        return false;
                    }

                    break;
                case "--help":
                case "-h":
                    options = null!;
                    error = "use-help-command";
                    return false;
                default:
                    options = null!;
                    error = "unknown-option";
                    return false;
            }
        }

        if (!Uri.TryCreate(endpointText ?? "ws://127.0.0.1:4455", UriKind.Absolute, out var endpoint) ||
            endpoint.Scheme is not ("ws" or "wss") ||
            endpoint.UserInfo.Length > 0)
        {
            options = null!;
            error = "invalid-endpoint";
            return false;
        }

        options = new ObsProbeOptions(endpoint, password, attempts);
        error = string.Empty;
        return true;
    }

    private static bool TryReadValue(string[] args, ref int index, out string? value)
    {
        if (index + 1 >= args.Length)
        {
            value = null;
            return false;
        }

        value = args[++index];
        return true;
    }
}

internal static class ObsWebSocketClient
{
    private const int ExpectedRpcVersion = 1;

    public static async Task<ObsSnapshot> GetSnapshotAsync(Uri endpoint, string? password, CancellationToken cancellationToken)
    {
        using var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);

        try
        {
            await socket.ConnectAsync(endpoint, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SocketException)
        {
            throw new ObsProbeFailure("unavailable", retryable: true);
        }
        catch (WebSocketException)
        {
            throw new ObsProbeFailure("unavailable", retryable: true);
        }

        var hello = await ReceiveAsync(socket, cancellationToken);
        if (hello.OpCode != 0 || hello.Data.ValueKind != JsonValueKind.Object)
        {
            throw new ObsProbeFailure("protocol-error", retryable: false);
        }

        var helloRpcVersion = ReadRequiredInt(hello.Data, "rpcVersion");
        if (helloRpcVersion != ExpectedRpcVersion)
        {
            throw new ObsProbeFailure("unsupported-rpc", retryable: false);
        }

        var authentication = BuildAuthentication(hello.Data, password);
        await SendAsync(socket, 1, new Dictionary<string, object?>
        {
            ["rpcVersion"] = ExpectedRpcVersion,
            ["authentication"] = authentication
        }.Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value), cancellationToken);

        var identified = await ReceiveUntilAsync(socket, expectedOpCode: 2, cancellationToken);
        if (identified.OpCode != 2)
        {
            throw new ObsProbeFailure("protocol-error", retryable: false);
        }

        var versionData = await RequestAsync(socket, "GetVersion", cancellationToken);
        var rpcVersion = versionData.TryGetProperty("rpcVersion", out var versionRpc) && versionRpc.TryGetInt32(out var parsedRpc)
            ? parsedRpc
            : ExpectedRpcVersion;

        var streamData = await RequestAsync(socket, "GetStreamStatus", cancellationToken);
        var streaming = ReadRequiredBool(streamData, "outputActive");
        var reconnecting = streamData.TryGetProperty("outputReconnecting", out var reconnectingValue) && reconnectingValue.ValueKind == JsonValueKind.True;

        var programSceneAvailable = await TryGetProgramSceneAsync(socket, cancellationToken);
        var studioMode = await TryGetStudioModeAsync(socket, cancellationToken);

        try
        {
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "snapshot complete", CancellationToken.None);
        }
        catch (WebSocketException)
        {
            // The snapshot is already complete; a peer closing first is harmless.
        }

        return new ObsSnapshot(rpcVersion, streaming, reconnecting, programSceneAvailable, studioMode);
    }

    private static async Task<bool> TryGetProgramSceneAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        try
        {
            var data = await RequestAsync(socket, "GetCurrentProgramScene", cancellationToken);
            return data.TryGetProperty("currentProgramSceneName", out var sceneName) &&
                   sceneName.ValueKind == JsonValueKind.String;
        }
        catch (ObsRequestRejectedException)
        {
            return false;
        }
    }

    private static async Task<bool?> TryGetStudioModeAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        try
        {
            var data = await RequestAsync(socket, "GetStudioModeEnabled", cancellationToken);
            if (!data.TryGetProperty("studioModeEnabled", out var enabled))
            {
                return null;
            }

            return enabled.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null
            };
        }
        catch (ObsRequestRejectedException)
        {
            return null;
        }
    }

    private static async Task<JsonElement> RequestAsync(ClientWebSocket socket, string requestType, CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid().ToString("N");
        await SendAsync(socket, 6, new
        {
            requestType,
            requestId,
            requestData = new { }
        }, cancellationToken);

        while (true)
        {
            var message = await ReceiveAsync(socket, cancellationToken);
            if (message.OpCode == 5)
            {
                continue;
            }

            if (message.OpCode != 7 ||
                !message.Data.TryGetProperty("requestId", out var responseId) ||
                !string.Equals(responseId.GetString(), requestId, StringComparison.Ordinal))
            {
                throw new ObsProbeFailure("protocol-error", retryable: false);
            }

            if (!message.Data.TryGetProperty("requestStatus", out var status) ||
                !status.TryGetProperty("result", out var result) ||
                result.ValueKind != JsonValueKind.True)
            {
                throw new ObsRequestRejectedException();
            }

            return message.Data.TryGetProperty("responseData", out var responseData)
                ? responseData.Clone()
                : default;
        }
    }

    private static async Task<ObsMessage> ReceiveUntilAsync(ClientWebSocket socket, int expectedOpCode, CancellationToken cancellationToken)
    {
        while (true)
        {
            var message = await ReceiveAsync(socket, cancellationToken);
            if (message.OpCode == 5)
            {
                continue;
            }

            if (message.OpCode != expectedOpCode)
            {
                throw new ObsProbeFailure("protocol-error", retryable: false);
            }

            return message;
        }
    }

    private static async Task<ObsMessage> ReceiveAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        using var payload = new MemoryStream();
        var buffer = new byte[8192];
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(buffer, cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                throw ObsProbeFailure.FromClose(result.CloseStatus);
            }

            if (result.MessageType != WebSocketMessageType.Text)
            {
                throw new ObsProbeFailure("protocol-error", retryable: false);
            }

            payload.Write(buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);

        try
        {
            using var document = JsonDocument.Parse(payload.ToArray());
            var root = document.RootElement;
            if (!root.TryGetProperty("op", out var op) || !op.TryGetInt32(out var opCode) ||
                !root.TryGetProperty("d", out var data))
            {
                throw new ObsProbeFailure("protocol-error", retryable: false);
            }

            return new ObsMessage(opCode, data.Clone());
        }
        catch (JsonException)
        {
            throw new ObsProbeFailure("protocol-error", retryable: false);
        }
    }

    private static async Task SendAsync(ClientWebSocket socket, int opCode, object data, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new { op = opCode, d = data });
        await socket.SendAsync(payload, WebSocketMessageType.Text, endOfMessage: true, cancellationToken);
    }

    private static string? BuildAuthentication(JsonElement helloData, string? password)
    {
        if (!helloData.TryGetProperty("authentication", out var authentication))
        {
            return null;
        }

        if (password is null)
        {
            throw new ObsProbeFailure("auth-required", retryable: false);
        }

        if (!authentication.TryGetProperty("challenge", out var challengeValue) ||
            !authentication.TryGetProperty("salt", out var saltValue) ||
            challengeValue.ValueKind != JsonValueKind.String ||
            saltValue.ValueKind != JsonValueKind.String)
        {
            throw new ObsProbeFailure("protocol-error", retryable: false);
        }

        var challenge = challengeValue.GetString()!;
        var salt = saltValue.GetString()!;
        var secretHash = SHA256.HashData(Encoding.UTF8.GetBytes(password + salt));
        var secret = Convert.ToBase64String(secretHash);
        var authHash = SHA256.HashData(Encoding.UTF8.GetBytes(secret + challenge));
        return Convert.ToBase64String(authHash);
    }

    private static int ReadRequiredInt(JsonElement value, string propertyName)
    {
        return value.TryGetProperty(propertyName, out var property) && property.TryGetInt32(out var result)
            ? result
            : throw new ObsProbeFailure("protocol-error", retryable: false);
    }

    private static bool ReadRequiredBool(JsonElement value, string propertyName)
    {
        return value.TryGetProperty(propertyName, out var property) && property.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new ObsProbeFailure("protocol-error", retryable: false)
        };
    }

    private readonly record struct ObsMessage(int OpCode, JsonElement Data);
}

internal sealed record ObsSnapshot(
    int RpcVersion,
    bool Streaming,
    bool Reconnecting,
    bool ProgramSceneAvailable,
    bool? StudioMode);

internal sealed class ObsRequestRejectedException : Exception;

internal sealed class ObsProbeFailure : Exception
{
    public ObsProbeFailure(string outcome, bool retryable)
    {
        Outcome = outcome;
        Retryable = retryable;
    }

    public string Outcome { get; }

    public bool Retryable { get; }

    public static ObsProbeFailure FromClose(WebSocketCloseStatus? status)
    {
        return status switch
        {
            WebSocketCloseStatus.PolicyViolation => new ObsProbeFailure("auth-failed", retryable: false),
            (WebSocketCloseStatus)4008 => new ObsProbeFailure("protocol-error", retryable: false),
            (WebSocketCloseStatus)4009 => new ObsProbeFailure("auth-failed", retryable: false),
            WebSocketCloseStatus.EndpointUnavailable or (WebSocketCloseStatus)1006 => new ObsProbeFailure("unavailable", retryable: true),
            _ => new ObsProbeFailure("connection-closed", retryable: true)
        };
    }
}
