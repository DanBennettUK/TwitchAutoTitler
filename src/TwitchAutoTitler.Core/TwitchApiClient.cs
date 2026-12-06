using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace TwitchAutoTitler.Core;

public sealed class TwitchApiClient : ITwitchApiReader, ITwitchCategoryWriter
{
    private readonly HttpClient _httpClient;
    private readonly TwitchApiOptions _options;
    private readonly Uri _baseUri;
    private readonly TimeProvider _timeProvider;
    private readonly object _rateLimitLock = new();
    private DateTimeOffset? _retryNotBeforeUtc;

    public TwitchApiClient(HttpClient httpClient, TwitchApiOptions options, TimeProvider? timeProvider = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _baseUri = new Uri(options.BaseUri.AbsoluteUri.TrimEnd('/') + "/", UriKind.Absolute);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<IReadOnlyList<TwitchCategory>> SearchCategoriesAsync(
        string accessToken,
        string query,
        int first = 20,
        CancellationToken cancellationToken = default)
    {
        var token = PrepareRead(accessToken);
        var search = TwitchHttp.RequireValue(query, "category search query");
        if (first is < 1 or > 100)
        {
            throw new TwitchConfigurationException("Category search size must be between 1 and 100.");
        }

        var uri = RelativeUri($"search/categories?query={Uri.EscapeDataString(search)}&first={first}");
        using var response = await SendApiAsync(HttpMethod.Get, uri, token, cancellationToken);
        using var document = await TwitchHttp.ReadJsonAsync(response, cancellationToken);
        var data = TwitchHttp.Data(document);
        var categories = new List<TwitchCategory>();
        foreach (var item in data.EnumerateArray())
        {
            var boxArt = TwitchHttp.OptionalString(item, "box_art_url");
            Uri? boxArtUri = null;
            if (boxArt is not null && !Uri.TryCreate(boxArt, UriKind.Absolute, out boxArtUri))
            {
                throw new TwitchProtocolException("Twitch returned an invalid category image URL.");
            }

            categories.Add(new TwitchCategory(
                TwitchHttp.RequiredString(item, "id"),
                TwitchHttp.RequiredString(item, "name"),
                boxArtUri));
        }

        return categories;
    }

    public async Task<TwitchChannel?> GetChannelAsync(
        string accessToken,
        string broadcasterId,
        CancellationToken cancellationToken = default)
    {
        var token = PrepareRead(accessToken);
        var broadcaster = TwitchHttp.RequireValue(broadcasterId, "broadcaster ID");
        var uri = RelativeUri($"channels?broadcaster_id={Uri.EscapeDataString(broadcaster)}");
        using var response = await SendApiAsync(HttpMethod.Get, uri, token, cancellationToken);
        using var document = await TwitchHttp.ReadJsonAsync(response, cancellationToken);
        var data = TwitchHttp.Data(document);
        return data.GetArrayLength() == 0 ? null : ParseChannel(data[0]);
    }

    public async Task<TwitchLiveStream?> GetLiveStreamAsync(
        string accessToken,
        string broadcasterId,
        CancellationToken cancellationToken = default)
    {
        var token = PrepareRead(accessToken);
        var broadcaster = TwitchHttp.RequireValue(broadcasterId, "broadcaster ID");
        var uri = RelativeUri($"streams?user_id={Uri.EscapeDataString(broadcaster)}");
        using var response = await SendApiAsync(HttpMethod.Get, uri, token, cancellationToken);
        using var document = await TwitchHttp.ReadJsonAsync(response, cancellationToken);
        var data = TwitchHttp.Data(document);
        return data.GetArrayLength() == 0 ? null : ParseStream(data[0]);
    }

    public async Task UpdateCategoryAsync(
        string accessToken,
        string broadcasterId,
        string categoryId,
        CancellationToken cancellationToken = default)
    {
        var token = PrepareRead(accessToken);
        var broadcaster = TwitchHttp.RequireValue(broadcasterId, "broadcaster ID");
        var category = TwitchHttp.RequireValue(categoryId, "category ID");
        var uri = RelativeUri($"channels?broadcaster_id={Uri.EscapeDataString(broadcaster)}");
        using var request = CreateApiRequest(HttpMethod.Patch, uri, token);
        request.Content = JsonContent.Create(new Dictionary<string, string> { ["game_id"] = category },
            CoreJsonContext.Default.DictionaryStringString);
        using var response = await SendApiRequestAsync(request, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendApiAsync(
        HttpMethod method,
        Uri uri,
        string accessToken,
        CancellationToken cancellationToken)
    {
        using var request = CreateApiRequest(method, uri, accessToken);
        return await SendApiRequestAsync(request, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendApiRequestAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ThrowIfRateLimited();
        try
        {
            return await TwitchHttp.SendAsync(_httpClient, request, cancellationToken, _options.RequestTimeout);
        }
        catch (TwitchHttpException exception) when (exception.IsRateLimited)
        {
            RememberRateLimit(exception.RetryAfter);
            throw;
        }
    }

    private void ThrowIfRateLimited()
    {
        lock (_rateLimitLock)
        {
            var now = _timeProvider.GetUtcNow();
            if (_retryNotBeforeUtc is not { } retryNotBefore)
            {
                return;
            }

            if (now >= retryNotBefore)
            {
                _retryNotBeforeUtc = null;
                return;
            }

            throw new TwitchHttpException(
                (int)HttpStatusCode.TooManyRequests, "rate_limited", retryNotBefore - now);
        }
    }

    private void RememberRateLimit(TimeSpan? retryAfter)
    {
        var delay = retryAfter is { } value && value > TimeSpan.Zero
            ? value
            : TimeSpan.FromSeconds(30);
        var deadline = _timeProvider.GetUtcNow() + delay;
        lock (_rateLimitLock)
        {
            if (_retryNotBeforeUtc is null || deadline > _retryNotBeforeUtc)
            {
                _retryNotBeforeUtc = deadline;
            }
        }
    }

    private HttpRequestMessage CreateApiRequest(HttpMethod method, Uri uri, string accessToken)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.TryAddWithoutValidation("Client-ID", _options.ClientId!);
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {accessToken}");
        return request;
    }

    private string PrepareRead(string accessToken)
    {
        TwitchHttp.RequireClientId(_options.ClientId);
        return TwitchHttp.RequireValue(accessToken, "access token");
    }

    private Uri RelativeUri(string relativePath)
    {
        return new Uri(_baseUri, relativePath);
    }

    private static TwitchChannel ParseChannel(JsonElement value)
    {
        TwitchHttp.TryReadUtc(value, "last_game_id_changed_at", out var lastChangedAt);
        return new TwitchChannel(
            TwitchHttp.RequiredString(value, "broadcaster_id"),
            TwitchHttp.RequiredString(value, "broadcaster_login"),
            TwitchHttp.RequiredString(value, "broadcaster_name"),
            TwitchHttp.OptionalString(value, "game_id") ?? string.Empty,
            TwitchHttp.OptionalString(value, "game_name") ?? string.Empty,
            TwitchHttp.OptionalString(value, "title") ?? string.Empty,
            TwitchHttp.OptionalString(value, "language") ?? string.Empty,
            TwitchHttp.OptionalInt(value, "delay"),
            lastChangedAt);
    }

    private static TwitchLiveStream ParseStream(JsonElement value)
    {
        return new TwitchLiveStream(
            TwitchHttp.RequiredString(value, "id"),
            TwitchHttp.RequiredString(value, "user_id"),
            TwitchHttp.OptionalString(value, "game_id") ?? string.Empty,
            TwitchHttp.OptionalString(value, "game_name") ?? string.Empty,
            TwitchHttp.OptionalString(value, "type") ?? string.Empty,
            TwitchHttp.OptionalString(value, "title") ?? string.Empty,
            TwitchHttp.OptionalInt(value, "viewer_count"),
            TwitchHttp.RequiredUtc(value, "started_at"),
            TwitchHttp.OptionalString(value, "language") ?? string.Empty);
    }
}
