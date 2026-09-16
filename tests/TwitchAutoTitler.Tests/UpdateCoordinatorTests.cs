using System.Net;
using System.Text;
using TwitchAutoTitler.Core;
using Xunit;

namespace TwitchAutoTitler.Tests;

public sealed class UpdateCoordinatorTests
{
    [Fact]
    public async Task AlreadyCurrentSkipsWrite()
    {
        var handler = new FakeHandler((_, _) => Channel("509658"));
        var (reader, writer) = Clients(handler);
        var coordinator = new CategoryUpdateCoordinator(reader, writer, RefreshNever);

        var result = await coordinator.ApplyAsync(
            Request("509658"), "access", "42", DecisionState.Empty, ValidRules());

        Assert.Equal(UpdateOutcome.SkippedAlreadyCurrent, result.Outcome);
        Assert.Equal(0, result.Attempts);
        Assert.Equal(0, handler.WriteCount);
        Assert.Equal(1, handler.ReadCount);
    }

    [Fact]
    public async Task ExternalChangeBeforeWriteEntersHoldWithoutWriting()
    {
        var handler = new FakeHandler((_, _) => Channel("111"));
        var (reader, writer) = Clients(handler);
        var coordinator = new CategoryUpdateCoordinator(reader, writer, RefreshNever);
        var state = new DecisionState(LastObservedCategoryId: "222");

        var result = await coordinator.ApplyAsync(
            Request("509658"), "access", "42", state, ValidRules());

        Assert.Equal(UpdateOutcome.FailedHoldRequired, result.Outcome);
        Assert.True(result.ManualHoldEntered);
        Assert.Equal(0, handler.WriteCount);
    }

    [Fact]
    public async Task SuccessfulWriteIsConfirmedByReadback()
    {
        var handler = new FakeHandler((request, self) =>
        {
            if (request.Method == HttpMethod.Patch)
            {
                return NoContent();
            }

            // First readback still shows the old category (propagation), then the new one.
            return Channel(self.ReadCount >= 2 ? "509658" : "111");
        });
        var (reader, writer) = Clients(handler);
        var coordinator = new CategoryUpdateCoordinator(reader, writer, RefreshNever);

        var result = await coordinator.ApplyAsync(
            Request("509658"), "access", "42", new DecisionState(LastObservedCategoryId: "111"), ValidRules());

        Assert.Equal(UpdateOutcome.Confirmed, result.Outcome);
        Assert.Equal("509658", result.ConfirmedCategoryId);
        Assert.Equal(1, handler.WriteCount);
        Assert.Equal(2, handler.ReadCount);
    }

    [Fact]
    public async Task UnauthorizedWriteRefreshesOnceAndRetries()
    {
        var handler = new FakeHandler((request, self) =>
        {
            if (request.Method == HttpMethod.Patch)
            {
                if (request.Headers.Authorization?.Parameter == "stale")
                {
                    return Status(HttpStatusCode.Unauthorized);
                }

                return NoContent();
            }

            // Preflight reads the old category; readback after a write sees the new one.
            return Channel(self.WriteCount > 0 ? "509658" : "111");
        });
        var (reader, writer) = Clients(handler);
        var refreshedTokens = 0;
        var coordinator = new CategoryUpdateCoordinator(reader, writer, (_, _) =>
        {
            refreshedTokens++;
            return Task.FromResult<string?>("fresh");
        });

        var result = await coordinator.ApplyAsync(
            Request("509658"), "stale", "42", new DecisionState(LastObservedCategoryId: "111"), ValidRules());

        Assert.Equal(UpdateOutcome.Confirmed, result.Outcome);
        Assert.Equal(1, refreshedTokens);
        Assert.Equal(2, handler.WriteCount);
    }

    [Fact]
    public async Task SecondUnauthorizedAfterRefreshStopsWithoutRetryLoop()
    {
        var handler = new FakeHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Patch)
            {
                return Status(HttpStatusCode.Unauthorized);
            }

            return Channel("111");
        });
        var (reader, writer) = Clients(handler);
        var coordinator = new CategoryUpdateCoordinator(reader, writer, (_, _) => Task.FromResult<string?>("fresh"));

        var result = await coordinator.ApplyAsync(
            Request("509658"), "stale", "42", new DecisionState(LastObservedCategoryId: "111"), ValidRules());

        Assert.Equal(UpdateOutcome.FailedAuthorization, result.Outcome);
        Assert.Equal(2, handler.WriteCount);
    }

    [Fact]
    public async Task ForbiddenStopsImmediatelyWithoutRefresh()
    {
        var handler = new FakeHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Patch)
            {
                return Status(HttpStatusCode.Forbidden);
            }

            return Channel("111");
        });
        var (reader, writer) = Clients(handler);
        var refreshedTokens = 0;
        var coordinator = new CategoryUpdateCoordinator(reader, writer, (_, _) =>
        {
            refreshedTokens++;
            return Task.FromResult<string?>("fresh");
        });

        var result = await coordinator.ApplyAsync(
            Request("509658"), "access", "42", new DecisionState(LastObservedCategoryId: "111"), ValidRules());

        Assert.Equal(UpdateOutcome.FailedAuthorization, result.Outcome);
        Assert.Equal(0, refreshedTokens);
        Assert.Equal(1, handler.WriteCount);
    }

    [Fact]
    public async Task RateLimitedWriteRetriesWithinBoundedAttempts()
    {
        var handler = new FakeHandler((request, self) =>
        {
            if (request.Method == HttpMethod.Patch)
            {
                return self.WriteCount < 3 ? Status(HttpStatusCode.TooManyRequests) : NoContent();
            }

            return Channel(self.WriteCount > 0 ? "509658" : "111");
        });
        var (reader, writer) = Clients(handler);
        var coordinator = new CategoryUpdateCoordinator(reader, writer, RefreshNever);

        var result = await coordinator.ApplyAsync(
            Request("509658"), "access", "42", new DecisionState(LastObservedCategoryId: "111"), ValidRules());

        Assert.Equal(UpdateOutcome.Confirmed, result.Outcome);
        Assert.Equal(3, handler.WriteCount);
        Assert.Equal(3, result.Attempts);
    }

    [Fact]
    public async Task TimeoutAfterServerAppliedChangeReadsBackInsteadOfBlindRetry()
    {
        var handler = new FakeHandler((request, self) =>
        {
            if (request.Method == HttpMethod.Patch)
            {
                // Simulate a timeout: the server applied the change but the client saw a failure.
                throw new TwitchTransportException("simulated timeout", new TimeoutException());
            }

            return Channel(self.WriteCount > 0 ? "509658" : "111");
        });
        var (reader, writer) = Clients(handler);
        var coordinator = new CategoryUpdateCoordinator(reader, writer, RefreshNever);

        var result = await coordinator.ApplyAsync(
            Request("509658"), "access", "42", new DecisionState(LastObservedCategoryId: "111"), ValidRules());

        Assert.Equal(UpdateOutcome.Confirmed, result.Outcome);
        Assert.Equal(1, handler.WriteCount);
        Assert.Equal("509658", result.ConfirmedCategoryId);
    }

    [Fact]
    public async Task DifferingValueAfterUncertainWriteDoesNotLoop()
    {
        var handler = new FakeHandler((request, self) =>
        {
            if (request.Method == HttpMethod.Patch)
            {
                // Simulate a timeout: the write outcome is unknown to the caller.
                throw new TwitchTransportException("simulated timeout", new TimeoutException());
            }

            // The readback shows a category that is neither the old nor the desired one.
            return Channel(self.WriteCount > 0 ? "999" : "111");
        });
        var (reader, writer) = Clients(handler);
        var coordinator = new CategoryUpdateCoordinator(reader, writer, RefreshNever);

        var result = await coordinator.ApplyAsync(
            Request("509658"), "access", "42", new DecisionState(LastObservedCategoryId: "111"), ValidRules());

        Assert.Equal(UpdateOutcome.FailedHoldRequired, result.Outcome);
        Assert.True(result.ManualHoldEntered);
        Assert.Equal(1, handler.WriteCount);
        // One preflight read plus one readback: a differing value stops immediately.
        Assert.Equal(2, handler.ReadCount);
    }

    [Fact]
    public async Task ExternalEditAfterWriteEntersHoldAndDoesNotRetry()
    {
        var handler = new FakeHandler((request, self) =>
        {
            if (request.Method == HttpMethod.Patch)
            {
                return NoContent();
            }

            // The first read is the preflight baseline; an unrelated value on
            // readback means the write raced an external editor.
            return Channel(self.ReadCount == 1 ? "111" : "999");
        });
        var (reader, writer) = Clients(handler);
        var coordinator = new CategoryUpdateCoordinator(reader, writer, RefreshNever);

        var result = await coordinator.ApplyAsync(
            Request("509658"), "access", "42", new DecisionState(LastObservedCategoryId: "111"), ValidRules());

        Assert.Equal(UpdateOutcome.FailedHoldRequired, result.Outcome);
        Assert.True(result.ManualHoldEntered);
        Assert.Equal(1, handler.WriteCount);
        Assert.Equal(2, handler.ReadCount);
    }

    [Fact]
    public async Task EligibilityCallbackCanCancelBeforeWrite()
    {
        var handler = new FakeHandler((request, _) =>
            request.Method == HttpMethod.Patch ? NoContent() : Channel("111"));
        var (reader, writer) = Clients(handler);
        var coordinator = new CategoryUpdateCoordinator(reader, writer, RefreshNever);

        var result = await coordinator.ApplyAsync(
            Request("509658"), "access", "42", new DecisionState(LastObservedCategoryId: "111"), ValidRules(),
            verifyEligibility: _ => Task.FromResult(false));

        Assert.Equal(UpdateOutcome.SkippedDecisionChanged, result.Outcome);
        Assert.Equal(0, handler.WriteCount);
        Assert.Equal(1, handler.ReadCount);
    }

    [Fact]
    public async Task ConcurrentApplyIsCoalescedToSingleWriter()
    {
        var firstReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FakeHandler((request, self) =>
        {
            if (request.Method == HttpMethod.Patch)
            {
                return NoContent();
            }

            if (!firstReadStarted.Task.IsCompleted)
            {
                firstReadStarted.SetResult();
            }

            return Channel(self.WriteCount > 0 ? "509658" : "111");
        }, writeDelay: () => releaseWrite.Task);
        var (reader, writer) = Clients(handler);
        var coordinator = new CategoryUpdateCoordinator(reader, writer, RefreshNever);

        var first = coordinator.ApplyAsync(
            Request("509658"), "access", "42", new DecisionState(LastObservedCategoryId: "111"), ValidRules());

        // The first call now holds the write gate and is blocked inside its write,
        // so the second call deterministically observes a busy coordinator.
        await firstReadStarted.Task;

        var second = await coordinator.ApplyAsync(
            Request("222"), "access", "42", new DecisionState(LastObservedCategoryId: "111"), ValidRules());

        releaseWrite.SetResult();
        var firstResult = await first;

        Assert.Equal(UpdateOutcome.Confirmed, firstResult.Outcome);
        Assert.Equal(UpdateOutcome.SkippedDecisionChanged, second.Outcome);
        Assert.Equal(1, handler.WriteCount);
    }

    [Fact]
    public async Task MissingAccessTokenDoesNotSendAnyRequest()
    {
        var handler = new FakeHandler((_, _) => Channel("111"));
        var (reader, writer) = Clients(handler);
        var coordinator = new CategoryUpdateCoordinator(reader, writer, RefreshNever);

        await Assert.ThrowsAsync<TwitchConfigurationException>(() => coordinator.ApplyAsync(
            Request("509658"), string.Empty, "42", DecisionState.Empty, ValidRules()));

        Assert.Equal(0, handler.ReadCount);
        Assert.Equal(0, handler.WriteCount);
    }
    private static (TwitchApiClient Reader, TwitchApiClient Writer) Clients(FakeHandler handler) =>
        (new TwitchApiClient(new HttpClient(handler), ApiOptions()),
         new TwitchApiClient(new HttpClient(handler), ApiOptions()));

    private static TwitchApiOptions ApiOptions() => new("client")
    {
        BaseUri = new Uri("https://fake.test/helix/")
    };

    private static UpdateRequest Request(string categoryId) =>
        new(categoryId, "Category", "game.exe", DecisionReason.Foreground, "test");

    private static AutomationRules ValidRules() => new()
    {
        AutomationEnabled = true,
        Mappings = new[] { new GameMapping("game.exe", "Game", "509658", "Category") }
    };

    private static Task<string?> RefreshNever(string _, CancellationToken __) =>
        Task.FromResult<string?>(null);

    private static HttpResponseMessage Channel(string gameId) =>
        JsonResponse("{\"data\":[{\"broadcaster_id\":\"42\",\"broadcaster_login\":\"streamer\"," +
                     $"\"broadcaster_name\":\"Streamer\",\"game_id\":\"{gameId}\",\"game_name\":\"Category\"," +
                     "\"title\":\"Live\",\"delay\":0}]}");

    private static HttpResponseMessage NoContent() => new(HttpStatusCode.NoContent);

    private static HttpResponseMessage Status(HttpStatusCode statusCode) => new(statusCode)
    {
        Content = new StringContent("{\"error\":\"redacted\"}", Encoding.UTF8, "application/json")
    };

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class FakeHandler(
        Func<HttpRequestMessage, FakeHandler, HttpResponseMessage> responseFactory,
        Func<Task>? writeDelay = null) : HttpMessageHandler
    {
        public int ReadCount { get; private set; }

        public int WriteCount { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Patch)
            {
                WriteCount++;
                if (writeDelay is not null)
                {
                    await writeDelay();
                }
            }
            else
            {
                ReadCount++;
            }

            return responseFactory(request, this);
        }
    }
}
