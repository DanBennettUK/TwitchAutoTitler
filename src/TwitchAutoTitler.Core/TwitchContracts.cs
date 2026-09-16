namespace TwitchAutoTitler.Core;

public sealed class TwitchConfigurationException : Exception
{
    public TwitchConfigurationException(string message)
        : base(message)
    {
    }
}

public class TwitchProtocolException : Exception
{
    public TwitchProtocolException(string message)
        : base(message)
    {
    }

    public TwitchProtocolException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

public sealed class TwitchAuthorizationException : TwitchProtocolException
{
    public TwitchAuthorizationException(string message)
        : base(message)
    {
    }
}

public sealed class TwitchTransportException : Exception
{
    public TwitchTransportException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

public sealed class TwitchHttpException : Exception
{
    public TwitchHttpException(int statusCode, string? errorCode, TimeSpan? retryAfter)
        : base($"Twitch returned HTTP {statusCode}.")
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
        RetryAfter = retryAfter;
    }

    public int StatusCode { get; }

    public string? ErrorCode { get; }

    public TimeSpan? RetryAfter { get; }

    public bool IsUnauthorized => StatusCode == 401;

    public bool IsForbidden => StatusCode == 403;

    public bool IsRateLimited => StatusCode == 429;

    public bool IsTransient => StatusCode == 429 || StatusCode is >= 500 and <= 599;
}

public sealed class TwitchOAuthOptions
{
    public TwitchOAuthOptions(string? clientId)
    {
        ClientId = clientId;
    }

    public string? ClientId { get; }

    public Uri DeviceCodeEndpoint { get; init; } = new("https://id.twitch.tv/oauth2/device");

    public Uri TokenEndpoint { get; init; } = new("https://id.twitch.tv/oauth2/token");

    public Uri ValidateEndpoint { get; init; } = new("https://id.twitch.tv/oauth2/validate");

    public IReadOnlySet<string> RequiredScopes { get; init; } =
        new HashSet<string>(new[] { "channel:manage:broadcast" }, StringComparer.Ordinal);
}

public sealed class TwitchApiOptions
{
    public TwitchApiOptions(string? clientId)
    {
        ClientId = clientId;
    }

    public string? ClientId { get; }

    public Uri BaseUri { get; init; } = new("https://api.twitch.tv/helix/");
}

public sealed record TwitchDeviceCode(
    string DeviceCode,
    string UserCode,
    Uri VerificationUri,
    Uri? VerificationUriComplete,
    int ExpiresInSeconds,
    int PollingIntervalSeconds);

public sealed record TwitchTokenSet(
    string AccessToken,
    string? RefreshToken,
    int ExpiresInSeconds,
    IReadOnlyList<string> Scopes,
    DateTimeOffset AcquiredAtUtc,
    string TokenType = "bearer");

public sealed record TwitchTokenValidation(
    string ClientId,
    string UserId,
    string Login,
    int ExpiresInSeconds,
    IReadOnlyList<string> Scopes,
    DateTimeOffset ValidatedAtUtc)
{
    public bool HasScope(string scope)
    {
        return Scopes.Contains(scope, StringComparer.Ordinal);
    }

    public void RequireScopes(IEnumerable<string> requiredScopes)
    {
        ArgumentNullException.ThrowIfNull(requiredScopes);
        var missing = requiredScopes
            .Where(scope => !string.IsNullOrWhiteSpace(scope) && !HasScope(scope))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (missing.Length > 0)
        {
            throw new TwitchAuthorizationException("The validated Twitch token lacks a required scope.");
        }
    }
}

public sealed record TwitchCategory(string Id, string Name, Uri? BoxArtUrl);

public sealed record TwitchChannel(
    string BroadcasterId,
    string BroadcasterLogin,
    string BroadcasterName,
    string GameId,
    string GameName,
    string Title,
    string Language,
    int DelaySeconds,
    DateTimeOffset? LastChangedAtUtc);

public sealed record TwitchLiveStream(
    string Id,
    string UserId,
    string GameId,
    string GameName,
    string Type,
    string Title,
    int ViewerCount,
    DateTimeOffset StartedAtUtc,
    string Language);

public interface ITwitchOAuthClient
{
    /// <summary>Requests a public-client device code.</summary>
    Task<TwitchDeviceCode> RequestDeviceCodeAsync(IReadOnlyCollection<string> scopes, CancellationToken cancellationToken = default);

    /// <summary>Attempts one device-code exchange; authorization_pending is returned as a typed HTTP error.</summary>
    Task<TwitchTokenSet> ExchangeDeviceCodeAsync(
        string deviceCode,
        IReadOnlyCollection<string> scopes,
        CancellationToken cancellationToken = default);

    Task<TwitchTokenSet> RefreshAsync(string refreshToken, CancellationToken cancellationToken = default);

    Task<TwitchTokenValidation> ValidateAsync(string accessToken, CancellationToken cancellationToken = default);
}

public interface ITwitchApiReader
{
    Task<IReadOnlyList<TwitchCategory>> SearchCategoriesAsync(string accessToken, string query, int first = 20, CancellationToken cancellationToken = default);

    Task<TwitchChannel?> GetChannelAsync(string accessToken, string broadcasterId, CancellationToken cancellationToken = default);

    Task<TwitchLiveStream?> GetLiveStreamAsync(string accessToken, string broadcasterId, CancellationToken cancellationToken = default);
}

public interface ITwitchCategoryWriter
{
    /// <summary>Explicitly changes only the broadcaster's Twitch game/category.</summary>
    Task UpdateCategoryAsync(string accessToken, string broadcasterId, string categoryId, CancellationToken cancellationToken = default);
}

public interface ITwitchTokenStore
{
    Task<TwitchTokenSet?> LoadAsync(CancellationToken cancellationToken = default);

    Task SaveAsync(TwitchTokenSet tokenSet, CancellationToken cancellationToken = default);

    Task DeleteAsync(CancellationToken cancellationToken = default);
}
