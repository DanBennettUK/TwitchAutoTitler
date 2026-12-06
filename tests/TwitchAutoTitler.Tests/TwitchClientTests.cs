using System.Net;
using System.Net.Http.Headers;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using TwitchAutoTitler.Core;
using Xunit;

namespace TwitchAutoTitler.Tests;

public sealed class TwitchClientTests
{
    [Fact]
    public async Task MissingClientIdDoesNotSendApiRequest()
    {
        var handler = new FakeHttpHandler(_ => JsonResponse("{}"));
        var client = new TwitchApiClient(new HttpClient(handler), new TwitchApiOptions(null));

        await Assert.ThrowsAsync<TwitchConfigurationException>(() => client.SearchCategoriesAsync("token", "game"));
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task MissingAccessTokenDoesNotSendApiRequest()
    {
        var handler = new FakeHttpHandler(_ => JsonResponse("{}"));
        var client = new TwitchApiClient(new HttpClient(handler), new TwitchApiOptions("client"));

        await Assert.ThrowsAsync<TwitchConfigurationException>(() => client.SearchCategoriesAsync(string.Empty, "game"));
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task DeviceCodeRequestUsesPublicClientAndRequestedScopes()
    {
        var handler = new FakeHttpHandler(_ => JsonResponse("""
            {
              "device_code": "device-code",
              "user_code": "user-code",
              "verification_uri": "https://www.twitch.tv/activate",
              "verification_uri_complete": "https://www.twitch.tv/activate?user_code=user-code",
              "expires_in": 600,
              "interval": 5
            }
            """));
        var oauth = new TwitchOAuthClient(new HttpClient(handler), new TwitchOAuthOptions("public-client")
        {
            DeviceCodeEndpoint = new Uri("https://fake.test/oauth/device")
        });

        var result = await oauth.RequestDeviceCodeAsync(new[] { "channel:manage:broadcast", "channel:manage:broadcast" });

        Assert.Equal("device-code", result.DeviceCode);
        Assert.Equal(1, handler.CallCount);
        Assert.Equal(HttpMethod.Post, handler.LastMethod);
        Assert.Contains("client_id=public-client", handler.LastBody);
        Assert.Contains("scopes=channel%3Amanage%3Abroadcast", handler.LastBody);
        Assert.DoesNotContain("client_secret", handler.LastBody, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RefreshReturnsRotatedAccessAndRefreshTokens()
    {
        var handler = new FakeHttpHandler(_ => JsonResponse("""
            {
              "access_token": "new-access",
              "refresh_token": "new-refresh",
              "expires_in": 3600,
              "scope": ["channel:manage:broadcast"],
              "token_type": "bearer"
            }
            """));
        var oauth = new TwitchOAuthClient(new HttpClient(handler), new TwitchOAuthOptions("public-client")
        {
            TokenEndpoint = new Uri("https://fake.test/oauth/token")
        });

        var result = await oauth.RefreshAsync("old-refresh");

        Assert.Equal("new-access", result.AccessToken);
        Assert.Equal("new-refresh", result.RefreshToken);
        Assert.Contains("grant_type=refresh_token", handler.LastBody);
        Assert.Contains("refresh_token=old-refresh", handler.LastBody);
    }

    [Fact]
    public async Task RefreshCoordinatorPreservesRefreshTokenWhenProviderOmitsReplacement()
    {
        var current = TokenSet("old-access", "old-refresh");
        var replacementWithoutRefresh = TokenSet("new-access", null);
        var store = new FakeTokenStore(current);
        var oauth = new FakeOAuthClient(_ => Task.FromResult(replacementWithoutRefresh));
        var coordinator = new TwitchTokenRefreshCoordinator(oauth, store);

        var result = await coordinator.RefreshStoredAsync();

        Assert.NotNull(result);
        Assert.Equal("new-access", result!.AccessToken);
        Assert.Equal("old-refresh", result.RefreshToken);
        Assert.Same(result, store.Saved);
    }

    [Fact]
    public async Task RefreshCoordinatorSerializesRefreshesAndReloadsInsideGate()
    {
        var store = new FakeTokenStore(TokenSet("access-0", "refresh-0"));
        var oauth = new FakeOAuthClient(async refreshToken =>
        {
            await Task.Delay(10);
            return TokenSet($"access-{refreshToken}", $"refresh-{refreshToken}");
        });
        var coordinator = new TwitchTokenRefreshCoordinator(oauth, store);

        await Task.WhenAll(coordinator.RefreshStoredAsync(), coordinator.RefreshStoredAsync());

        Assert.Equal(4, store.LoadCount);
        Assert.Equal(1, oauth.RefreshCount);
        Assert.NotNull(store.Saved);
        Assert.Equal("refresh-refresh-0", store.Saved!.RefreshToken);
    }

    [Fact]
    public async Task ValidateUsesOAuthHeaderAndChecksClientIdentity()
    {
        var handler = new FakeHttpHandler(_ => JsonResponse("""
            {
              "client_id": "public-client",
              "login": "streamer",
              "scopes": ["channel:manage:broadcast"],
              "user_id": "42",
              "expires_in": 3600
            }
            """));
        var oauth = new TwitchOAuthClient(new HttpClient(handler), new TwitchOAuthOptions("public-client")
        {
            ValidateEndpoint = new Uri("https://fake.test/oauth/validate")
        });

        var result = await oauth.ValidateAsync("access-token");

        Assert.Equal("42", result.UserId);
        Assert.Equal("streamer", result.Login);
        Assert.Equal(HttpMethod.Get, handler.LastMethod);
        Assert.Equal("OAuth access-token", handler.LastAuthorization);
    }

    [Fact]
    public async Task ValidateRejectsTokenWithoutRequiredWriterScope()
    {
        var handler = new FakeHttpHandler(_ => JsonResponse("""
            {
              "client_id": "public-client",
              "login": "streamer",
              "scopes": [],
              "user_id": "42",
              "expires_in": 3600
            }
            """));
        var oauth = new TwitchOAuthClient(new HttpClient(handler), new TwitchOAuthOptions("public-client")
        {
            ValidateEndpoint = new Uri("https://fake.test/oauth/validate")
        });

        await Assert.ThrowsAsync<TwitchAuthorizationException>(() => oauth.ValidateAsync("access-token"));
    }

    [Fact]
    public async Task OAuthErrorsExposeMessageFallbackWithoutLeakingBody()
    {
        var handler = new FakeHttpHandler(_ => JsonResponse("{\"status\":400,\"message\":\"authorization_pending\"}", HttpStatusCode.BadRequest));
        var oauth = new TwitchOAuthClient(new HttpClient(handler), new TwitchOAuthOptions("public-client")
        {
            TokenEndpoint = new Uri("https://fake.test/oauth/token")
        });

        var exception = await Assert.ThrowsAsync<TwitchHttpException>(() => oauth.ExchangeDeviceCodeAsync(
            "device-code", new[] { "channel:manage:broadcast" }));

        Assert.Equal("authorization_pending", exception.ErrorCode);
        Assert.DoesNotContain("authorization_pending", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.InternalServerError, false)]
    public async Task ApiErrorsExposeStatusWithoutResponseBody(HttpStatusCode statusCode, bool rateLimited)
    {
        var handler = new FakeHttpHandler(_ =>
        {
            var response = JsonResponse("{\"error\":\"redacted-test-error\"}", statusCode);
            if (rateLimited)
            {
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(3));
            }

            return response;
        });
        var client = new TwitchApiClient(new HttpClient(handler), new TwitchApiOptions("client"));

        var exception = await Assert.ThrowsAsync<TwitchHttpException>(() => client.SearchCategoriesAsync("token", "game"));

        Assert.Equal((int)statusCode, exception.StatusCode);
        Assert.Equal(rateLimited, exception.IsRateLimited);
        Assert.Equal(statusCode is >= HttpStatusCode.InternalServerError and <= HttpStatusCode.NetworkAuthenticationRequired, exception.IsTransient && !rateLimited);
        Assert.DoesNotContain("redacted-test-error", exception.Message, StringComparison.Ordinal);
        if (rateLimited)
        {
            Assert.Equal(TimeSpan.FromSeconds(3), exception.RetryAfter);
        }
    }

    [Fact]
    public async Task RateLimitRetryAfterDateIsConvertedToADuration()
    {
        var retryAt = DateTimeOffset.UtcNow.AddSeconds(20);
        var handler = new FakeHttpHandler(_ =>
        {
            var response = JsonResponse("{}", HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(retryAt);
            return response;
        });
        var client = ApiClient(handler);

        var exception = await Assert.ThrowsAsync<TwitchHttpException>(
            () => client.SearchCategoriesAsync("token", "game"));

        Assert.True(exception.IsRateLimited);
        Assert.NotNull(exception.RetryAfter);
        Assert.InRange(exception.RetryAfter!.Value, TimeSpan.FromSeconds(19), TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task RateLimitFromCategoryWriteBlocksAllApiReadsUntilReset()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 9, 22, 12, 0, 0, TimeSpan.Zero));
        var handler = new FakeHttpHandler(request =>
        {
            if (request.Method == HttpMethod.Patch)
            {
                var limited = JsonResponse("{}", HttpStatusCode.TooManyRequests);
                limited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(60));
                return limited;
            }

            return JsonResponse("{\"data\":[]}");
        });
        var client = new TwitchApiClient(new HttpClient(handler), new TwitchApiOptions("client")
        {
            BaseUri = new Uri("https://fake.test/helix/")
        }, time);

        var rateLimit = await Assert.ThrowsAsync<TwitchHttpException>(
            () => client.UpdateCategoryAsync("token", "42", "7"));
        Assert.Equal(TimeSpan.FromSeconds(60), rateLimit.RetryAfter);

        time.Advance(TimeSpan.FromSeconds(30));
        var deferredRead = await Assert.ThrowsAsync<TwitchHttpException>(
            () => client.GetChannelAsync("token", "42"));
        Assert.Equal(TimeSpan.FromSeconds(30), deferredRead.RetryAfter);
        Assert.Equal(1, handler.CallCount);

        time.Advance(TimeSpan.FromSeconds(30));
        await client.GetChannelAsync("token", "42");
        Assert.Equal(2, handler.CallCount);
    }

    [Fact]
    public async Task PollRateLimitDefersUpdatePreflightUntilReset()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 9, 22, 12, 0, 0, TimeSpan.Zero));
        var call = 0;
        var categoryId = "111";
        var handler = new FakeHttpHandler(request =>
        {
            call++;
            if (call == 1)
            {
                var limited = JsonResponse("{}", HttpStatusCode.TooManyRequests);
                limited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(60));
                return limited;
            }

            if (request.Method == HttpMethod.Patch)
            {
                categoryId = "509658";
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            return JsonResponse($$"""{"data":[{"broadcaster_id":"42","broadcaster_login":"streamer","broadcaster_name":"Streamer","game_id":"{{categoryId}}","game_name":"Category","title":"Live","delay":0}]}""");
        });
        var api = new TwitchApiClient(new HttpClient(handler), new TwitchApiOptions("client")
        {
            BaseUri = new Uri("https://fake.test/helix/")
        }, time);
        var observation = new TwitchObservationAdapter(api, () => "token", () => "42", time);
        var coordinator = new CategoryUpdateCoordinator(
            api, api, (_, _) => Task.FromResult<string?>(null), time);

        var unavailable = await observation.ObserveAsync(time.GetUtcNow());
        Assert.False(unavailable.IsConnected);
        Assert.Equal(1, handler.CallCount);

        var request = new UpdateRequest(
            "509658", "Game", "game.exe", DecisionReason.Foreground, "test");
        var rules = new AutomationRules { AutomationEnabled = true };
        var first = await coordinator.ApplyAsync(
            request, "token", "42", new DecisionState(LastObservedCategoryId: "111"), rules);
        time.Advance(TimeSpan.FromSeconds(30));
        var earlyRetry = await coordinator.ApplyAsync(
            request, "token", "42", new DecisionState(LastObservedCategoryId: "111"), rules);

        Assert.Equal(UpdateOutcome.FailedRetryable, first.Outcome);
        Assert.Equal(UpdateOutcome.FailedRetryable, earlyRetry.Outcome);
        Assert.Equal(1, handler.CallCount);

        time.Advance(TimeSpan.FromSeconds(30));
        var afterReset = await coordinator.ApplyAsync(
            request, "token", "42", new DecisionState(LastObservedCategoryId: "111"), rules);

        Assert.Equal(UpdateOutcome.Confirmed, afterReset.Outcome);
        Assert.Equal(4, handler.CallCount);
    }

    [Fact]
    public async Task CategorySearchParsesResultsAndSendsBearerHeaders()
    {
        var handler = new FakeHttpHandler(_ => JsonResponse("""
            {
              "data": [
                { "id": "509658", "name": "Just Chatting", "box_art_url": "https://cdn.test/{width}x{height}.jpg" }
              ],
              "pagination": {}
            }
            """));
        var client = ApiClient(handler);

        var categories = await client.SearchCategoriesAsync("access-token", "Just Chatting");

        var category = Assert.Single(categories);
        Assert.Equal("509658", category.Id);
        Assert.Equal("Just Chatting", category.Name);
        Assert.Equal("Bearer access-token", handler.LastAuthorization);
        Assert.Contains("query=Just%20Chatting", handler.LastUri!.Query, StringComparison.Ordinal);
        Assert.Contains("first=20", handler.LastUri.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChannelReadParsesCurrentCategory()
    {
        var handler = new FakeHttpHandler(_ => JsonResponse("""
            {
              "data": [
                {
                  "broadcaster_id": "42",
                  "broadcaster_login": "streamer",
                  "broadcaster_name": "Streamer",
                  "game_id": "509658",
                  "game_name": "Just Chatting",
                  "broadcaster_language": "en",
                  "title": "Live",
                  "delay": 0,
                  "tags": [],
                  "content_classification_labels": [],
                  "is_branded_content": false
                }
              ]
            }
            """));
        var client = ApiClient(handler);

        var channel = await client.GetChannelAsync("access-token", "42");

        Assert.NotNull(channel);
        Assert.Equal("509658", channel!.GameId);
        Assert.Equal("Just Chatting", channel.GameName);
        Assert.Contains("broadcaster_id=42", handler.LastUri!.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveReadReturnsNullWhenChannelIsOffline()
    {
        var handler = new FakeHttpHandler(_ => JsonResponse("{\"data\":[],\"pagination\":{}}"));
        var client = ApiClient(handler);

        var stream = await client.GetLiveStreamAsync("access-token", "42");

        Assert.Null(stream);
    }

    [Fact]
    public async Task LiveReadParsesStreamState()
    {
        var handler = new FakeHttpHandler(_ => JsonResponse("""
            {
              "data": [
                {
                  "id": "stream-1",
                  "user_id": "42",
                  "user_login": "streamer",
                  "user_name": "Streamer",
                  "game_id": "509658",
                  "game_name": "Just Chatting",
                  "type": "live",
                  "title": "Live",
                  "tags": [],
                  "viewer_count": 10,
                  "started_at": "2026-09-15T14:00:00Z",
                  "language": "en",
                  "thumbnail_url": "https://cdn.test/{width}x{height}.jpg",
                  "is_mature": false
                }
              ]
            }
            """));
        var client = ApiClient(handler);

        var stream = await client.GetLiveStreamAsync("access-token", "42");

        Assert.NotNull(stream);
        Assert.Equal("stream-1", stream!.Id);
        Assert.Equal(10, stream.ViewerCount);
        Assert.Equal(new DateTimeOffset(2026, 9, 15, 14, 0, 0, TimeSpan.Zero), stream.StartedAtUtc);
    }

    [Fact]
    public async Task ResponseBodyReadUsesTheConfiguredRequestDeadline()
    {
        var handler = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new StallingStream())
        });
        var client = ApiClient(handler, TimeSpan.FromMilliseconds(100));
        var stopwatch = Stopwatch.StartNew();

        var exception = await Assert.ThrowsAsync<TwitchTransportException>(
            () => client.GetChannelAsync("access-token", "42"));

        Assert.Contains("timed out", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task OversizedApiResponseIsRejectedBeforeJsonParsing()
    {
        var handler = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[1024 * 1024 + 1])
        });
        var client = ApiClient(handler);

        var exception = await Assert.ThrowsAsync<TwitchProtocolException>(
            () => client.GetChannelAsync("access-token", "42"));

        Assert.Contains("larger than the allowed limit", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CategoryUpdateSendsOnlyGameId()
    {
        var handler = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var client = ApiClient(handler);

        await client.UpdateCategoryAsync("access-token", "42", "509658");

        Assert.Equal(HttpMethod.Patch, handler.LastMethod);
        Assert.Contains("broadcaster_id=42", handler.LastUri!.Query, StringComparison.Ordinal);
        using var body = JsonDocument.Parse(handler.LastBody!);
        var properties = body.RootElement.EnumerateObject().ToArray();
        var property = Assert.Single(properties);
        Assert.Equal("game_id", property.Name);
        Assert.Equal("509658", property.Value.GetString());
    }

    private static TwitchApiClient ApiClient(FakeHttpHandler handler, TimeSpan? requestTimeout = null)
    {
        return new TwitchApiClient(new HttpClient(handler), new TwitchApiOptions("client")
        {
            BaseUri = new Uri("https://fake.test/helix/"),
            RequestTimeout = requestTimeout ?? TimeSpan.FromSeconds(8)
        });
    }

    private static TwitchTokenSet TokenSet(string accessToken, string? refreshToken)
    {
        return new TwitchTokenSet(accessToken, refreshToken, 3600, new[] { "channel:manage:broadcast" }, DateTimeOffset.UtcNow);
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode statusCode = HttpStatusCode.OK)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private sealed class FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responseFactory = responseFactory;

        public int CallCount { get; private set; }

        public HttpMethod? LastMethod { get; private set; }

        public Uri? LastUri { get; private set; }

        public string? LastBody { get; private set; }

        public string? LastAuthorization { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            LastMethod = request.Method;
            LastUri = request.RequestUri;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            LastAuthorization = request.Headers.Authorization?.ToString();
            if (LastAuthorization is null && request.Headers.TryGetValues("Authorization", out var values))
            {
                LastAuthorization = values.FirstOrDefault();
            }

            return _responseFactory(request);
        }
    }

    private sealed class FakeTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;

        public void Advance(TimeSpan duration) => _now += duration;

        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class FakeTokenStore(TwitchTokenSet? current) : ITwitchTokenStore
    {
        private TwitchTokenSet? _current = current;

        public TwitchTokenSet? Saved { get; private set; }

        public int LoadCount { get; private set; }

        public Task<TwitchTokenSet?> LoadAsync(CancellationToken cancellationToken = default)
        {
            LoadCount++;
            return Task.FromResult(_current);
        }

        public Task SaveAsync(TwitchTokenSet tokenSet, CancellationToken cancellationToken = default)
        {
            Saved = tokenSet;
            _current = tokenSet;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(CancellationToken cancellationToken = default)
        {
            _current = null;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeOAuthClient(Func<string, Task<TwitchTokenSet>> refresh) : ITwitchOAuthClient
    {
        private readonly Func<string, Task<TwitchTokenSet>> _refresh = refresh;

        public int RefreshCount { get; private set; }

        public Task<TwitchDeviceCode> RequestDeviceCodeAsync(IReadOnlyCollection<string> scopes, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<TwitchTokenSet> ExchangeDeviceCodeAsync(string deviceCode, IReadOnlyCollection<string> scopes, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<TwitchTokenSet> RefreshAsync(string refreshToken, CancellationToken cancellationToken = default)
        {
            RefreshCount++;
            return _refresh(refreshToken);
        }

        public Task<TwitchTokenValidation> ValidateAsync(string accessToken, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class StallingStream : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(
            byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
