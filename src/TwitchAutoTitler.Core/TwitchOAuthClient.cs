using System.Text.Json;

namespace TwitchAutoTitler.Core;

public sealed class TwitchOAuthClient : ITwitchOAuthClient
{
    private readonly HttpClient _httpClient;
    private readonly TwitchOAuthOptions _options;
    private readonly TimeProvider _timeProvider;

    public TwitchOAuthClient(HttpClient httpClient, TwitchOAuthOptions options, TimeProvider? timeProvider = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<TwitchDeviceCode> RequestDeviceCodeAsync(
        IReadOnlyCollection<string> scopes,
        CancellationToken cancellationToken = default)
    {
        TwitchHttp.RequireClientId(_options.ClientId);
        if (scopes is null)
        {
            throw new TwitchConfigurationException("OAuth scopes are required.");
        }

        var scopeValues = scopes
            .Where(scope => !string.IsNullOrWhiteSpace(scope))
            .Select(scope => scope.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (scopeValues.Length == 0)
        {
            throw new TwitchConfigurationException("At least one OAuth scope is required.");
        }

        var missingRequestedScopes = _options.RequiredScopes
            .Where(required => !scopeValues.Contains(required, StringComparer.Ordinal))
            .ToArray();
        if (missingRequestedScopes.Length > 0)
        {
            throw new TwitchConfigurationException("The requested OAuth scopes must include the configured writer scope.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, _options.DeviceCodeEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = _options.ClientId!,
                ["scopes"] = string.Join(' ', scopeValues)
            })
        };
        using var response = await TwitchHttp.SendAsync(_httpClient, request, cancellationToken, _options.RequestTimeout);
        using var document = await TwitchHttp.ReadJsonAsync(response, cancellationToken);
        var root = document.RootElement;
        var deviceCode = TwitchHttp.RequiredString(root, "device_code");
        var userCode = TwitchHttp.RequiredString(root, "user_code");
        var verificationUriText = TwitchHttp.RequiredString(root, "verification_uri");
        if (!Uri.TryCreate(verificationUriText, UriKind.Absolute, out var verificationUri))
        {
            throw new TwitchProtocolException("Twitch returned an invalid verification URI.");
        }

        var verificationUriCompleteText = TwitchHttp.OptionalString(root, "verification_uri_complete");
        Uri? verificationUriComplete = null;
        if (verificationUriCompleteText is not null &&
            !Uri.TryCreate(verificationUriCompleteText, UriKind.Absolute, out verificationUriComplete))
        {
            throw new TwitchProtocolException("Twitch returned an invalid complete verification URI.");
        }

        return new TwitchDeviceCode(
            deviceCode,
            userCode,
            verificationUri,
            verificationUriComplete,
            TwitchHttp.RequiredInt(root, "expires_in"),
            Math.Max(1, TwitchHttp.OptionalInt(root, "interval", 5)));
    }

    public Task<TwitchTokenSet> ExchangeDeviceCodeAsync(
        string deviceCode,
        IReadOnlyCollection<string> scopes,
        CancellationToken cancellationToken = default)
    {
        TwitchHttp.RequireClientId(_options.ClientId);
        var value = TwitchHttp.RequireValue(deviceCode, "device code");
        if (scopes is null)
        {
            throw new TwitchConfigurationException("OAuth scopes are required.");
        }

        var scopeValues = scopes
            .Where(scope => !string.IsNullOrWhiteSpace(scope))
            .Select(scope => scope.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (scopeValues.Length == 0)
        {
            throw new TwitchConfigurationException("At least one OAuth scope is required.");
        }

        return RequestTokenAsync(new Dictionary<string, string>
        {
            ["client_id"] = _options.ClientId!,
            ["scopes"] = string.Join(' ', scopeValues),
            ["device_code"] = value,
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code"
        }, cancellationToken);
    }

    public Task<TwitchTokenSet> RefreshAsync(
        string refreshToken,
        CancellationToken cancellationToken = default)
    {
        TwitchHttp.RequireClientId(_options.ClientId);
        var value = TwitchHttp.RequireValue(refreshToken, "refresh token");
        return RequestTokenAsync(new Dictionary<string, string>
        {
            ["client_id"] = _options.ClientId!,
            ["refresh_token"] = value,
            ["grant_type"] = "refresh_token"
        }, cancellationToken);
    }

    public async Task<TwitchTokenValidation> ValidateAsync(
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        TwitchHttp.RequireClientId(_options.ClientId);
        var value = TwitchHttp.RequireValue(accessToken, "access token");
        using var request = new HttpRequestMessage(HttpMethod.Get, _options.ValidateEndpoint);
        request.Headers.TryAddWithoutValidation("Authorization", $"OAuth {value}");
        using var response = await TwitchHttp.SendAsync(_httpClient, request, cancellationToken, _options.RequestTimeout);
        using var document = await TwitchHttp.ReadJsonAsync(response, cancellationToken);
        var root = document.RootElement;
        var clientId = TwitchHttp.RequiredString(root, "client_id");
        if (!string.Equals(clientId, _options.ClientId, StringComparison.Ordinal))
        {
            throw new TwitchAuthorizationException("The validated token belongs to a different Twitch client.");
        }

        var validation = new TwitchTokenValidation(
            clientId,
            TwitchHttp.RequiredString(root, "user_id"),
            TwitchHttp.RequiredString(root, "login"),
            TwitchHttp.RequiredInt(root, "expires_in"),
            TwitchHttp.StringArray(root, "scopes"),
            _timeProvider.GetUtcNow());
        validation.RequireScopes(_options.RequiredScopes);
        return validation;
    }

    private async Task<TwitchTokenSet> RequestTokenAsync(
        IReadOnlyDictionary<string, string> values,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _options.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(values)
        };
        using var response = await TwitchHttp.SendAsync(_httpClient, request, cancellationToken, _options.RequestTimeout);
        using var document = await TwitchHttp.ReadJsonAsync(response, cancellationToken);
        var root = document.RootElement;
        return new TwitchTokenSet(
            TwitchHttp.RequiredString(root, "access_token"),
            TwitchHttp.OptionalString(root, "refresh_token"),
            TwitchHttp.RequiredInt(root, "expires_in"),
            TwitchHttp.StringArray(root, "scope"),
            _timeProvider.GetUtcNow(),
            TwitchHttp.OptionalString(root, "token_type") ?? "bearer");
    }
}
