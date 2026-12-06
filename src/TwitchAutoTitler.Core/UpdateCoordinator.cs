namespace TwitchAutoTitler.Core;

public enum UpdateOutcome
{
    Confirmed,
    SkippedAlreadyCurrent,
    SkippedDecisionChanged,
    FailedRetryable,
    FailedAuthorization,
    FailedInvalidMapping,
    FailedHoldRequired
}

public sealed record UpdateRequest(
    string CategoryId,
    string CategoryName,
    string WinningExecutableIdentity,
    DecisionReason Reason,
    string DecisionExplanation,
    PendingCandidate? QualifiedCandidate = null,
    string? ProgramSceneName = null);

public sealed record UpdateResult(
    UpdateOutcome Outcome,
    string CategoryId,
    string? ConfirmedCategoryId,
    int Attempts,
    string Explanation,
    bool ManualHoldEntered = false);

public sealed class CategoryUpdateCoordinator
{
    private readonly ITwitchApiReader _reader;
    private readonly ITwitchCategoryWriter _writer;
    private readonly Func<string, CancellationToken, Task<string?>> _refreshAccessToken;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private DateTimeOffset? _retryNotBeforeUtc;

    public CategoryUpdateCoordinator(
        ITwitchApiReader reader,
        ITwitchCategoryWriter writer,
        Func<string, CancellationToken, Task<string?>> refreshAccessToken,
        TimeProvider? timeProvider = null)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        _refreshAccessToken = refreshAccessToken ?? throw new ArgumentNullException(nameof(refreshAccessToken));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public bool IsBusy => _writeGate.CurrentCount == 0;

    public async Task<UpdateResult> ApplyAsync(
        UpdateRequest request,
        string accessToken,
        string broadcasterId,
        DecisionState state,
        AutomationRules rules,
        CancellationToken cancellationToken = default,
        Func<CancellationToken, Task<bool>>? verifyEligibility = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(rules);
        var token = TwitchHttp.RequireValue(accessToken, "access token");
        var broadcaster = TwitchHttp.RequireValue(broadcasterId, "broadcaster ID");

        if (!await _writeGate.WaitAsync(0, cancellationToken))
        {
            return Skipped(request, "A category update is already running. The next check will use the latest game selection.");
        }

        try
        {
            if (_retryNotBeforeUtc is { } retryNotBefore && _timeProvider.GetUtcNow() < retryNotBefore)
            {
                return Failed(request, "Twitch asked us to wait before trying another category change.");
            }

            return await ApplyLockedAsync(
                request, token, broadcaster, state, cancellationToken, verifyEligibility);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task<UpdateResult> ApplyLockedAsync(
        UpdateRequest request,
        string accessToken,
        string broadcasterId,
        DecisionState state,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<bool>>? verifyEligibility)
    {
        var preflight = await ReadChannelWithRefreshAsync(
            accessToken, broadcasterId, allowRefresh: true, cancellationToken);
        if (preflight.Status == ChannelReadStatus.Unauthorized)
        {
            return AuthorizationFailure(request, "Sign in to Twitch again before changing the category.");
        }

        if (preflight.Status != ChannelReadStatus.Success || preflight.Channel is null)
        {
            if (preflight.RetryAfter is { } retryAfter)
            {
                ScheduleRetry(retryAfter);
            }

            return Failed(request, preflight.Error ?? "Couldn't check your Twitch channel before changing the category.");
        }

        var effectiveToken = preflight.AccessToken;
        var refreshUsed = preflight.RefreshUsed;
        var oldCategoryId = preflight.Channel.GameId;
        if (state.LastObservedCategoryId is not null &&
            !string.Equals(oldCategoryId, state.LastObservedCategoryId, StringComparison.Ordinal))
        {
            return new UpdateResult(
                UpdateOutcome.FailedHoldRequired,
                request.CategoryId,
                oldCategoryId,
                0,
                "The Twitch category changed outside this plugin. Select Resume to continue.",
                ManualHoldEntered: true);
        }

        if (string.Equals(oldCategoryId, request.CategoryId, StringComparison.Ordinal))
        {
            return new UpdateResult(
                UpdateOutcome.SkippedAlreadyCurrent,
                request.CategoryId,
                oldCategoryId,
                0,
                "Twitch already shows this category. No change was needed.");
        }

        var lastError = "Twitch didn't confirm the category change.";
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (attempt > 1)
            {
                var retryRead = await ReadChannelWithRefreshAsync(
                    effectiveToken, broadcasterId, allowRefresh: !refreshUsed, cancellationToken);
                if (retryRead.Status == ChannelReadStatus.Unauthorized)
                {
                    return AuthorizationFailure(request, "Sign in to Twitch again before retrying the category change.", attempt);
                }

                if (retryRead.Status != ChannelReadStatus.Success || retryRead.Channel is null)
                {
                    if (retryRead.RetryAfter is { } retryAfter)
                    {
                        ScheduleRetry(retryAfter);
                    }

                    return Failed(request, retryRead.Error ?? "Couldn't check your Twitch channel before retrying.");
                }

                effectiveToken = retryRead.AccessToken;
                refreshUsed |= retryRead.RefreshUsed;
                var retryCategoryId = retryRead.Channel.GameId;
                if (string.Equals(retryCategoryId, request.CategoryId, StringComparison.Ordinal))
                {
                    return new UpdateResult(
                        UpdateOutcome.SkippedAlreadyCurrent, request.CategoryId, retryCategoryId, attempt - 1,
                        "Twitch already shows this category. No change was needed.");
                }

                if (!string.Equals(retryCategoryId, oldCategoryId, StringComparison.Ordinal))
                {
                    return new UpdateResult(
                        UpdateOutcome.FailedHoldRequired, request.CategoryId, retryCategoryId, attempt - 1,
                        "The Twitch category changed outside this plugin. Select Resume to continue.",
                        ManualHoldEntered: true);
                }
            }

            if (verifyEligibility is not null && !await verifyEligibility(cancellationToken))
            {
                return Skipped(request, "The game or stream changed before the update. Checking the latest state.");
            }

            var uncertain = false;
            var writeAccepted = false;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var writeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                await _writer.UpdateCategoryAsync(effectiveToken, broadcasterId, request.CategoryId, writeTimeout.Token);
                writeAccepted = true;
            }
            catch (TwitchTransportException)
            {
                lastError = "Couldn't reach Twitch to confirm the category change.";
                uncertain = true;
            }
            catch (TwitchHttpException exception) when (exception.IsUnauthorized && !refreshUsed)
            {
                var refreshed = await TryRefreshAsync(request, effectiveToken, cancellationToken);
                if (refreshed.Token is null)
                {
                    return refreshed.Result!;
                }

                effectiveToken = refreshed.Token;
                refreshUsed = true;
                lastError = "Twitch sign-in renewed. Checking the game and stream before trying again.";
                continue;
            }
            catch (TwitchHttpException exception)
            {
                var failure = MapHttpFailure(request, exception, attempt);
                if (failure is not null)
                {
                    return failure;
                }

                lastError = Describe(exception);
                if (exception.IsRateLimited)
                {
                    ScheduleRetry(exception.RetryAfter ?? TimeSpan.FromSeconds(30));
                    return Failed(request, "Twitch is limiting category changes. Wait a little, then try again.");
                }

                uncertain = exception.StatusCode is >= 500 and <= 599;
                if (!uncertain)
                {
                    return Failed(request, $"Twitch couldn't update the category. {lastError}");
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                lastError = "The category update timed out.";
                uncertain = true;
            }

            ConfirmationResult confirmation;
            try
            {
                confirmation = await ConfirmAsync(
                    effectiveToken,
                    broadcasterId,
                    oldCategoryId,
                    request.CategoryId,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new UpdateResult(
                    UpdateOutcome.FailedHoldRequired, request.CategoryId, null, attempt,
                    "OBS stopped the update before Twitch confirmed the result. Check the category, then select Resume if needed.",
                    ManualHoldEntered: true);
            }

            switch (confirmation.Status)
            {
                case ConfirmationStatus.Confirmed:
                    return new UpdateResult(
                        UpdateOutcome.Confirmed,
                        request.CategoryId,
                        confirmation.CategoryId,
                        attempt,
                        attempt == 1
                            ? "Twitch confirmed the category change."
                            : "Twitch confirmed the category change after a retry.");
                case ConfirmationStatus.ExternalChange:
                    return new UpdateResult(
                        UpdateOutcome.FailedHoldRequired,
                        request.CategoryId,
                        confirmation.CategoryId,
                        attempt,
                        "The Twitch category changed during the update. Check it, then select Resume to continue.",
                        ManualHoldEntered: true);
                case ConfirmationStatus.Unauthorized:
                    return AuthorizationFailure(request, "Sign in to Twitch again to confirm the category change.");
                case ConfirmationStatus.InvalidMapping:
                    return new UpdateResult(
                        UpdateOutcome.FailedInvalidMapping,
                        request.CategoryId,
                        null,
                        attempt,
                        confirmation.Error ?? "Twitch no longer recognizes this category. Choose it again in the rule.");
                default:
                    if (confirmation.RetryAfter is { } confirmationRetryAfter)
                    {
                        ScheduleRetry(confirmationRetryAfter);
                    }

                    lastError = confirmation.Error ?? lastError;
                    return new UpdateResult(
                        UpdateOutcome.FailedHoldRequired,
                        request.CategoryId,
                        confirmation.CategoryId,
                        attempt,
                        uncertain || writeAccepted
                            ? "Twitch may have changed the category, but the result couldn't be checked. Review Twitch, then select Resume."
                            : "Couldn't confirm the category change. Review Twitch, then select Resume.",
                        ManualHoldEntered: true);
            }
        }

        return new UpdateResult(
            UpdateOutcome.FailedRetryable,
            request.CategoryId,
            null,
            MaxAttempts,
            $"Couldn't confirm the category change after {MaxAttempts} tries. {lastError}");
    }

    private async Task<(string? Token, UpdateResult? Result)> TryRefreshAsync(
        UpdateRequest request,
        string currentToken,
        CancellationToken cancellationToken)
    {
        try
        {
            var refreshed = await _refreshAccessToken(currentToken, cancellationToken);
            return refreshed is null
                ? (null, AuthorizationFailure(request, "Your Twitch sign-in expired. Sign in again."))
                : (refreshed, null);
        }
        catch (TwitchTransportException)
        {
            return (null, Failed(request, "Couldn't renew your Twitch sign-in. Check your connection and try again."));
        }
        catch (TwitchHttpException exception)
        {
            return (null, exception.IsTransient
                ? Failed(request, "Couldn't renew your Twitch sign-in. Check your connection and try again.")
                : AuthorizationFailure(request, "Your Twitch sign-in expired. Sign in again."));
        }
        catch (TwitchAuthorizationException exception)
        {
            return (null, AuthorizationFailure(request, exception.Message));
        }
    }

    private async Task<ChannelReadResult> ReadChannelWithRefreshAsync(
        string accessToken,
        string broadcasterId,
        bool allowRefresh,
        CancellationToken cancellationToken)
    {
        try
        {
            var channel = await _reader.GetChannelAsync(accessToken, broadcasterId, cancellationToken);
            return channel is null
                ? ChannelReadResult.Failed(accessToken, "Couldn't find your Twitch channel. Check your sign-in.")
                : ChannelReadResult.Success(channel, accessToken, refreshUsed: false);
        }
        catch (TwitchHttpException exception) when (exception.IsUnauthorized && allowRefresh)
        {
            string? refreshed;
            try
            {
                refreshed = await _refreshAccessToken(accessToken, cancellationToken);
            }
            catch (TwitchTransportException)
            {
                return ChannelReadResult.Failed(accessToken, "Couldn't renew your Twitch sign-in. Check your connection and try again.");
            }
            catch (TwitchHttpException refreshException)
            {
                return refreshException.IsTransient
                    ? ChannelReadResult.Failed(accessToken, "Couldn't renew your Twitch sign-in. Try again later.", refreshException.RetryAfter)
                    : ChannelReadResult.Unauthorized(accessToken);
            }

            if (string.IsNullOrWhiteSpace(refreshed))
            {
                return ChannelReadResult.Unauthorized(accessToken);
            }

            try
            {
                var channel = await _reader.GetChannelAsync(refreshed, broadcasterId, cancellationToken);
                return channel is null
                    ? ChannelReadResult.Failed(refreshed, "Couldn't find your Twitch channel. Check your sign-in.")
                    : ChannelReadResult.Success(channel, refreshed, refreshUsed: true);
            }
            catch (TwitchHttpException secondException) when (secondException.IsUnauthorized)
            {
                return ChannelReadResult.Unauthorized(refreshed);
            }
            catch (TwitchTransportException)
            {
                return ChannelReadResult.Failed(refreshed, "Couldn't reach Twitch to check your channel.");
            }
            catch (TwitchHttpException readException)
            {
                return ChannelReadResult.Failed(refreshed, Describe(readException), readException.RetryAfter);
            }
        }
        catch (TwitchHttpException exception) when (exception.IsUnauthorized)
        {
            return ChannelReadResult.Unauthorized(accessToken);
        }
        catch (TwitchTransportException)
        {
                return ChannelReadResult.Failed(accessToken, "Couldn't reach Twitch to check your channel.");
        }
        catch (TwitchHttpException exception)
        {
            return ChannelReadResult.Failed(accessToken, Describe(exception), exception.RetryAfter);
        }
    }

    private async Task<ConfirmationResult> ConfirmAsync(
        string accessToken,
        string broadcasterId,
        string oldCategoryId,
        string desiredCategoryId,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < MaxReadbackAttempts; attempt++)
        {
            try
            {
                var channel = await _reader.GetChannelAsync(accessToken, broadcasterId, cancellationToken);
                if (channel is null)
                {
                    return ConfirmationResult.Failed("Couldn't check the category on Twitch.");
                }

                if (string.Equals(channel.GameId, desiredCategoryId, StringComparison.Ordinal))
                {
                    return ConfirmationResult.Confirmed(channel.GameId);
                }

                if (!string.Equals(channel.GameId, oldCategoryId, StringComparison.Ordinal))
                {
                    return ConfirmationResult.ExternalChange(channel.GameId);
                }

                if (attempt + 1 < MaxReadbackAttempts)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
                }
            }
            catch (TwitchHttpException exception) when (exception.IsUnauthorized)
            {
                return ConfirmationResult.Unauthorized();
            }
            catch (TwitchTransportException)
            {
                if (attempt + 1 < MaxReadbackAttempts)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
                    continue;
                }

                return ConfirmationResult.Failed("Couldn't reach Twitch to check the category.");
            }
            catch (TwitchHttpException exception) when (exception.StatusCode is 400 or 404)
            {
                return ConfirmationResult.InvalidMapping(Describe(exception));
            }
            catch (TwitchHttpException exception)
            {
                if (exception.IsRateLimited)
                {
                    return ConfirmationResult.Failed(
                        Describe(exception), exception.RetryAfter ?? TimeSpan.FromSeconds(30));
                }

                return ConfirmationResult.Failed(Describe(exception));
            }
        }

        return ConfirmationResult.Failed("Couldn't confirm the category change on Twitch.");
    }

    private static UpdateResult? MapHttpFailure(UpdateRequest request, TwitchHttpException exception, int attempt)
    {
        if (exception.IsUnauthorized || exception.IsForbidden)
        {
            return AuthorizationFailure(request, "Your Twitch sign-in no longer allows category changes. Sign in again.", attempt);
        }

        if (exception.StatusCode is 400 or 404)
        {
            return new UpdateResult(
                UpdateOutcome.FailedInvalidMapping,
                request.CategoryId,
                null,
                attempt,
                "Twitch didn't accept this category. Choose it again in the rule.");
        }

        return exception.IsTransient
            ? null
            : Failed(request, $"Twitch couldn't update the category. {Describe(exception)}");
    }

    private void ScheduleRetry(TimeSpan requestedDelay)
    {
        var delay = requestedDelay < TimeSpan.Zero ? TimeSpan.Zero : requestedDelay;
        var retryAt = _timeProvider.GetUtcNow() + delay;
        if (_retryNotBeforeUtc is null || retryAt > _retryNotBeforeUtc)
        {
            _retryNotBeforeUtc = retryAt;
        }
    }

    private static string Describe(TwitchHttpException exception) =>
        $"HTTP {exception.StatusCode}{(exception.RetryAfter is { } wait ? $" (retry after {wait.TotalSeconds:0}s)" : string.Empty)}.";

    private static UpdateResult AuthorizationFailure(UpdateRequest request, string explanation, int attempts = 0) =>
        new(UpdateOutcome.FailedAuthorization, request.CategoryId, null, attempts, explanation);

    private static UpdateResult Skipped(UpdateRequest request, string explanation) =>
        new(UpdateOutcome.SkippedDecisionChanged, request.CategoryId, null, 0, explanation);

    private static UpdateResult Failed(UpdateRequest request, string explanation) =>
        new(UpdateOutcome.FailedRetryable, request.CategoryId, null, 0, explanation);

    private enum ChannelReadStatus
    {
        Success,
        Unauthorized,
        Failed
    }

    private sealed record ChannelReadResult(
        ChannelReadStatus Status,
        TwitchChannel? Channel,
        string AccessToken,
        bool RefreshUsed,
        string? Error,
        TimeSpan? RetryAfter = null)
    {
        public static ChannelReadResult Success(TwitchChannel channel, string token, bool refreshUsed) =>
            new(ChannelReadStatus.Success, channel, token, refreshUsed, null);

        public static ChannelReadResult Unauthorized(string token) =>
            new(ChannelReadStatus.Unauthorized, null, token, false, null);

        public static ChannelReadResult Failed(string token, string error, TimeSpan? retryAfter = null) =>
            new(ChannelReadStatus.Failed, null, token, false, error, retryAfter);
    }

    private enum ConfirmationStatus
    {
        Confirmed,
        ExternalChange,
        Unauthorized,
        InvalidMapping,
        Failed
    }

    private sealed record ConfirmationResult(
        ConfirmationStatus Status,
        string? CategoryId,
        string? Error,
        TimeSpan? RetryAfter = null)
    {
        public static ConfirmationResult Confirmed(string categoryId) => new(ConfirmationStatus.Confirmed, categoryId, null);

        public static ConfirmationResult ExternalChange(string categoryId) => new(ConfirmationStatus.ExternalChange, categoryId, null);

        public static ConfirmationResult Unauthorized() => new(ConfirmationStatus.Unauthorized, null, null);

        public static ConfirmationResult InvalidMapping(string error) => new(ConfirmationStatus.InvalidMapping, null, error);

        public static ConfirmationResult Failed(string error, TimeSpan? retryAfter = null) =>
            new(ConfirmationStatus.Failed, null, error, retryAfter);
    }

    private const int MaxAttempts = 3;
    private const int MaxReadbackAttempts = 3;
}
