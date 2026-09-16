using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;

namespace TwitchAutoTitler.Core;

internal static class TwitchHttp
{
    public static async Task<HttpResponseMessage> SendAsync(
        HttpClient httpClient,
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (HttpRequestException exception)
        {
            throw new TwitchTransportException("The Twitch request could not be sent.", exception);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TwitchTransportException("The Twitch request timed out.", new TimeoutException(exception.Message, exception));
        }

        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        try
        {
            var errorCode = await ReadErrorCodeAsync(response, cancellationToken);
            var retryAfter = ReadRetryAfter(response);
            var statusCode = (int)response.StatusCode;
            throw new TwitchHttpException(statusCode, errorCode, retryAfter);
        }
        finally
        {
            response.Dispose();
        }
    }

    public static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            await using var content = await response.Content.ReadAsStreamAsync(cancellationToken);
            return await JsonDocument.ParseAsync(content, cancellationToken: cancellationToken);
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
            await using var content = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(content, cancellationToken: cancellationToken);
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
        catch (Exception exception) when (exception is JsonException or IOException)
        {
            return null;
        }
    }

    private static TimeSpan? ReadRetryAfter(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta)
        {
            return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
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
