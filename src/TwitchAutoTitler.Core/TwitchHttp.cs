using System.Globalization;
using System.Text.Json;

namespace TwitchAutoTitler.Core;

internal static class TwitchHttp
{
    private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(8);
    private const int MaximumResponseBytes = 1024 * 1024;

    public static async Task<HttpResponseMessage> SendAsync(
        HttpClient httpClient,
        HttpRequestMessage request,
        CancellationToken cancellationToken,
        TimeSpan? requestTimeout = null)
    {
        var deadline = requestTimeout ?? DefaultRequestTimeout;
        if (deadline <= TimeSpan.Zero)
        {
            throw new TwitchConfigurationException("The Twitch request timeout must be positive.");
        }

        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(deadline);
        HttpResponseMessage response;
        try
        {
            response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        }
        catch (HttpRequestException exception)
        {
            timeout.Dispose();
            throw new TwitchTransportException("The Twitch request could not be sent.", exception);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            timeout.Dispose();
            throw new TwitchTransportException("The Twitch request timed out.", new TimeoutException(exception.Message, exception));
        }
        catch
        {
            timeout.Dispose();
            throw;
        }

        if (response.IsSuccessStatusCode)
        {
            return new TimeoutBoundResponse(response, timeout);
        }

        try
        {
            var errorCode = await ReadErrorCodeAsync(response, timeout.Token);
            var retryAfter = ReadRetryAfter(response);
            var statusCode = (int)response.StatusCode;
            throw new TwitchHttpException(statusCode, errorCode, retryAfter);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TwitchTransportException("The Twitch error response exceeded its time limit.",
                new TimeoutException(exception.Message, exception));
        }
        finally
        {
            response.Dispose();
            timeout.Dispose();
        }
    }

    public static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var token = response is TimeoutBoundResponse bounded ? bounded.BodyToken : cancellationToken;
            var bytes = await ReadBoundedBodyAsync(response.Content, token);
            return JsonDocument.Parse(bytes);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TwitchTransportException("The Twitch response timed out while it was being read.",
                new TimeoutException(exception.Message, exception));
        }
        catch (JsonException exception)
        {
            throw new TwitchProtocolException("Twitch returned invalid JSON.", exception);
        }
        catch (IOException exception)
        {
            throw new TwitchTransportException("The Twitch response body could not be read.", exception);
        }
        catch (HttpRequestException exception)
        {
            throw new TwitchTransportException("The Twitch response body could not be read.", exception);
        }
    }

    public static void RequireClientId(string? clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId))
        {
            throw new TwitchConfigurationException("A Twitch public Client ID is required before a request can be sent.");
        }
    }

    public static string RequireValue(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new TwitchConfigurationException($"A Twitch {name} is required before a request can be sent.");
        }

        return value;
    }

    public static string? OptionalString(JsonElement value, string propertyName)
    {
        return value.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
    }

    public static string RequiredString(JsonElement value, string propertyName)
    {
        var result = OptionalString(value, propertyName);
        return string.IsNullOrWhiteSpace(result)
            ? throw new TwitchProtocolException($"Twitch response omitted {propertyName}.")
            : result;
    }

    public static int RequiredInt(JsonElement value, string propertyName)
    {
        return value.TryGetProperty(propertyName, out var property) && property.TryGetInt32(out var result)
            ? result
            : throw new TwitchProtocolException($"Twitch response omitted {propertyName}.");
    }

    public static int OptionalInt(JsonElement value, string propertyName, int fallback = 0)
    {
        return value.TryGetProperty(propertyName, out var property) && property.TryGetInt32(out var result)
            ? result
            : fallback;
    }

    public static bool TryReadUtc(JsonElement value, string propertyName, out DateTimeOffset? result)
    {
        result = null;
        var text = OptionalString(value, propertyName);
        if (text is null)
        {
            return true;
        }

        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            throw new TwitchProtocolException($"Twitch response returned an invalid {propertyName}.");
        }

        result = parsed;
        return true;
    }

    public static DateTimeOffset RequiredUtc(JsonElement value, string propertyName)
    {
        TryReadUtc(value, propertyName, out var result);
        return result ?? throw new TwitchProtocolException($"Twitch response omitted {propertyName}.");
    }

    public static IReadOnlyList<string> StringArray(JsonElement value, string propertyName)
    {
        if (!value.TryGetProperty(propertyName, out var property) || property.ValueKind == JsonValueKind.Null)
        {
            return Array.Empty<string>();
        }

        if (property.ValueKind != JsonValueKind.Array)
        {
            throw new TwitchProtocolException($"Twitch response returned an invalid {propertyName}.");
        }

        var values = new List<string>();
        foreach (var item in property.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
            {
                throw new TwitchProtocolException($"Twitch response returned an invalid {propertyName}.");
            }

            values.Add(item.GetString()!);
        }

        return values;
    }

    public static JsonElement Data(JsonDocument document)
    {
        if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            throw new TwitchProtocolException("Twitch response omitted data.");
        }

        return data;
    }

    private static async Task<string?> ReadErrorCodeAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var bytes = await ReadBoundedBodyAsync(response.Content, cancellationToken);
            using var document = JsonDocument.Parse(bytes);
            return OptionalString(document.RootElement, "error") ?? OptionalString(document.RootElement, "message");
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TwitchTransportException("The Twitch error response timed out while it was being read.",
                new TimeoutException(exception.Message, exception));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is JsonException or IOException or TwitchProtocolException)
        {
            return null;
        }
    }

    private static async Task<byte[]> ReadBoundedBodyAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > MaximumResponseBytes)
        {
            throw new TwitchProtocolException("Twitch returned a response larger than the allowed limit.");
        }

        await using var input = await content.ReadAsStreamAsync(cancellationToken);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var read = await input.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                break;
            }

            if (output.Length + read > MaximumResponseBytes)
            {
                throw new TwitchProtocolException("Twitch returned a response larger than the allowed limit.");
            }

            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }

    private sealed class TimeoutBoundResponse : HttpResponseMessage
    {
        private readonly HttpResponseMessage _response;
        private readonly CancellationTokenSource _timeout;

        public TimeoutBoundResponse(HttpResponseMessage response, CancellationTokenSource timeout)
            : base(response.StatusCode)
        {
            _response = response;
            _timeout = timeout;
            Version = response.Version;
            ReasonPhrase = response.ReasonPhrase;
            RequestMessage = response.RequestMessage;
            Content = response.Content;
            foreach (var header in response.Headers)
            {
                Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        public CancellationToken BodyToken => _timeout.Token;

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _timeout.Cancel();
                _response.Dispose();
                _timeout.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private static TimeSpan? ReadRetryAfter(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta)
        {
            return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        }

        if (response.Headers.RetryAfter?.Date is { } retryDate)
        {
            return retryDate <= DateTimeOffset.UtcNow ? TimeSpan.Zero : retryDate - DateTimeOffset.UtcNow;
        }

        if (response.Headers.TryGetValues("Ratelimit-Reset", out var resetValues) &&
            long.TryParse(resetValues.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var resetUnixSeconds))
        {
            var seconds = resetUnixSeconds - DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return TimeSpan.FromSeconds(Math.Max(0, seconds));
        }

        return null;
    }
}
