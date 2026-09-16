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
    string DecisionExplanation);

public sealed record UpdateResult(
    UpdateOutcome Outcome,
    string CategoryId,
    string? ConfirmedCategoryId,
    int Attempts,
    string Explanation,
    bool ManualHoldEntered = false);

/// <summary>
/// Single-writer coordinator between the deterministic engine and the Twitch
/// writer. Desired state replaces older pending state. Every write is preceded
/// by a fresh channel read and eligibility callback, then reconciled by bounded
/// readback before another write is attempted.
/// </summary>
public sealed class CategoryUpdateCoordinator
{
    private readonly ITwitchApiReader _reader;
    private readonly ITwitchCategoryWriter _writer;
    private readonly Func<string, CancellationToken, Task<string?>> _refreshAccessToken;
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public CategoryUpdateCoordinator(
        ITwitchApiReader reader,
        ITwitchCategoryWriter writer,
        Func<string, CancellationToken, Task<string?>> refreshAccessToken,
        TimeProvider? timeProvider = null)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        _refreshAccessToken = refreshAccessToken ?? throw new ArgumentNullException(nameof(refreshAccessToken));
        _ = timeProvider; // Retained for constructor compatibility; delays are bounded below.
    }

    /// <summary>At most one update is in flight; a newer desired state is dropped in favor of a later tick.</summary>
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
            return Skipped(request, "Another update is already in flight; the newer desired state replaces it.");
        }

        try
        {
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
            return AuthorizationFailure(request, "Authorization failed while reading the channel before the update.");
        }

        if (preflight.Status != ChannelReadStatus.Success || preflight.Channel is null)
        {
            return Failed(request, preflight.Error ?? "The Twitch channel could not be read before the update.");
        }

        var effectiveToken = preflight.AccessToken;
        var refreshUsed = preflight.RefreshUsed;
        var oldCategoryId = preflight.Channel.GameId;
        if (string.Equals(oldCategoryId, request.CategoryId, StringComparison.Ordinal))
        {
            return new UpdateResult(
                UpdateOutcome.SkippedAlreadyCurrent,
                request.CategoryId,
                oldCategoryId,
                0,
                "Twitch already shows the desired category; no write was sent.");
        }

        if (state.LastObservedCategoryId is not null &&
            !string.Equals(oldCategoryId, state.LastObservedCategoryId, StringComparison.Ordinal))
        {
            return new UpdateResult(
                UpdateOutcome.FailedHoldRequired,
                request.CategoryId,
                oldCategoryId,
                0,
                "The Twitch category changed outside this app before the write; manual hold is required.",
                ManualHoldEntered: true);
        }

        var lastError = "The category update could not be confirmed by readback.";
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (verifyEligibility is not null && !await verifyEligibility(cancellationToken))
            {
                return Skipped(request, "The game, OBS, Twitch or account state changed before the write; no stale update was sent.");
            }

            var uncertain = false;
            try
            {
                await _writer.UpdateCategoryAsync(effectiveToken, broadcasterId, request.CategoryId, cancellationToken);
            }
            catch (TwitchTransportException exception)
            {
                lastError = exception.Message;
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
                try
                {
                    await _writer.UpdateCategoryAsync(effectiveToken, broadcasterId, request.CategoryId, cancellationToken);
                }
                catch (TwitchTransportException refreshException)
                {
                    lastError = refreshException.Message;
                    uncertain = true;
                }
                catch (TwitchHttpException refreshException)
                {
                    var failure = MapHttpFailure(request, refreshException, attempt);
                    if (failure is not null)
                    {
                        return failure;
                    }

                    lastError = Describe(refreshException);
                    await DelayBeforeRetryAsync(refreshException.RetryAfter, cancellationToken);
                    continue;
                }
            }
            catch (TwitchHttpException exception)
            {
                var failure = MapHttpFailure(request, exception, attempt);
                if (failure is not null)
                {
                    return failure;
                }

                lastError = Describe(exception);
                await DelayBeforeRetryAsync(exception.RetryAfter, cancellationToken);
                continue;
            }

            var confirmation = await ConfirmAsync(
                effectiveToken,
                broadcasterId,
                oldCategoryId,
                request.CategoryId,
                cancellationToken);
            switch (confirmation.Status)
            {
                case ConfirmationStatus.Confirmed:
                    return new UpdateResult(
                        UpdateOutcome.Confirmed,
                        request.CategoryId,
                        confirmation.CategoryId,
                        attempt,
                        attempt == 1
                            ? "The category update was confirmed by reading back the channel state."
                            : $"The category update was confirmed on attempt {attempt} after a readback.");
                case ConfirmationStatus.ExternalChange:
                    return new UpdateResult(
                        UpdateOutcome.FailedHoldRequired,
                        request.CategoryId,
                        confirmation.CategoryId,
                        attempt,
                        "The channel category differed from both the old and desired values; manual hold is required.",
                        ManualHoldEntered: true);
                case ConfirmationStatus.Unauthorized:
                    return AuthorizationFailure(request, "Authorization failed while confirming the category update.");
                case ConfirmationStatus.InvalidMapping:
                    return new UpdateResult(
                        UpdateOutcome.FailedInvalidMapping,
                        request.CategoryId,
                        null,
                        attempt,
                        confirmation.Error ?? "The selected Twitch category is no longer valid.");
                default:
                    lastError = confirmation.Error ?? lastError;
                    if (uncertain)
                    {
                        return new UpdateResult(
                            UpdateOutcome.FailedHoldRequired,
                            request.CategoryId,
                            confirmation.CategoryId,
                            attempt,
                            "The write outcome was uncertain and the readback did not confirm it; manual hold is required.",
                            ManualHoldEntered: true);
                    }

                    await DelayBeforeRetryAsync(null, cancellationToken);
                    break;
            }
        }

        return new UpdateResult(
            UpdateOutcome.FailedRetryable,
            request.CategoryId,
            null,
            MaxAttempts,
            $"The category update was not confirmed after {MaxAttempts} attempts: {lastError}");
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
                ? (null, AuthorizationFailure(request, "Authorization expired and no refresh token is available."))
                : (refreshed, null);
        }
        catch (TwitchTransportException exception)
        {
            return (null, Failed(request, $"Token refresh failed: {exception.Message}"));
        }
        catch (TwitchHttpException exception)
        {
            return (null, exception.IsTransient
                ? Failed(request, $"Token refresh failed: {Describe(exception)}")
                : AuthorizationFailure(request, $"Authorization refresh failed: {Describe(exception)}"));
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
                ? ChannelReadResult.Failed(accessToken, "The Twitch channel could not be found.")
                : ChannelReadResult.Success(channel, accessToken, refreshUsed: false);
        }
        catch (TwitchHttpException exception) when (exception.IsUnauthorized && allowRefresh)
        {
            string? refreshed;
            try
            {
                refreshed = await _refreshAccessToken(accessToken, cancellationToken);
            }
            catch (TwitchTransportException transportException)
            {
                return ChannelReadResult.Failed(accessToken, $"Token refresh failed: {transportException.Message}");
            }
            catch (TwitchHttpException refreshException)
            {
                return refreshException.IsTransient
                    ? ChannelReadResult.Failed(accessToken, $"Token refresh failed: {Describe(refreshException)}")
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
                    ? ChannelReadResult.Failed(refreshed, "The Twitch channel could not be found after refresh.")
                    : ChannelReadResult.Success(channel, refreshed, refreshUsed: true);
            }
            catch (TwitchHttpException secondException) when (secondException.IsUnauthorized)
            {
                return ChannelReadResult.Unauthorized(refreshed);
            }
            catch (TwitchTransportException transportException)
            {
                return ChannelReadResult.Failed(refreshed, transportException.Message);
            }
            catch (TwitchHttpException readException)
            {
                return ChannelReadResult.Failed(refreshed, Describe(readException));
            }
        }
        catch (TwitchHttpException exception) when (exception.IsUnauthorized)
        {
            return ChannelReadResult.Unauthorized(accessToken);
        }
        catch (TwitchTransportException exception)
        {
            return ChannelReadResult.Failed(accessToken, exception.Message);
        }
        catch (TwitchHttpException exception)
        {
            return ChannelReadResult.Failed(accessToken, Describe(exception));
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
                    return ConfirmationResult.Failed("The Twitch channel could not be read back.");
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
            catch (TwitchTransportException exception)
            {
                if (attempt + 1 < MaxReadbackAttempts)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
                    continue;
                }

                return ConfirmationResult.Failed(exception.Message);
            }
            catch (TwitchHttpException exception) when (exception.StatusCode is 400 or 404)
            {
                return ConfirmationResult.InvalidMapping(Describe(exception));
            }
            catch (TwitchHttpException exception)
            {
                if (exception.IsTransient && attempt + 1 < MaxReadbackAttempts)
                {
                    await DelayBeforeRetryAsync(exception.RetryAfter, cancellationToken);
                    continue;
                }

                return ConfirmationResult.Failed(Describe(exception));
            }
        }

        return ConfirmationResult.Failed("The category update could not be confirmed by readback.");
    }

    private static UpdateResult? MapHttpFailure(UpdateRequest request, TwitchHttpException exception, int attempt)
    {
        if (exception.IsUnauthorized || exception.IsForbidden)
        {
            return AuthorizationFailure(request, $"Authorization failed: {Describe(exception)}", attempt);
        }

        if (exception.StatusCode is 400 or 404)
        {
            return new UpdateResult(
                UpdateOutcome.FailedInvalidMapping,
                request.CategoryId,
                null,
                attempt,
                $"The selected Twitch category was rejected: {Describe(exception)}");
        }

        return exception.IsTransient
            ? null
            : Failed(request, $"The Twitch update failed: {Describe(exception)}");
    }

    private static async Task DelayBeforeRetryAsync(TimeSpan? retryAfter, CancellationToken cancellationToken)
    {
        var delay = retryAfter is { } requested
            ? requested
            : TimeSpan.FromMilliseconds(100);
        delay = delay < TimeSpan.Zero ? TimeSpan.Zero : TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds, 30_000));
        if (delay > TimeSpan.Zero)
        {
            await Task.Delay(delay, cancellationToken);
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
        string? Error)
    {
        public static ChannelReadResult Success(TwitchChannel channel, string token, bool refreshUsed) =>
            new(ChannelReadStatus.Success, channel, token, refreshUsed, null);

        public static ChannelReadResult Unauthorized(string token) =>
            new(ChannelReadStatus.Unauthorized, null, token, false, null);

        public static ChannelReadResult Failed(string token, string error) =>
            new(ChannelReadStatus.Failed, null, token, false, error);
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
        string? Error)
    {
        public static ConfirmationResult Confirmed(string categoryId) => new(ConfirmationStatus.Confirmed, categoryId, null);

        public static ConfirmationResult ExternalChange(string categoryId) => new(ConfirmationStatus.ExternalChange, categoryId, null);

        public static ConfirmationResult Unauthorized() => new(ConfirmationStatus.Unauthorized, null, null);

        public static ConfirmationResult InvalidMapping(string error) => new(ConfirmationStatus.InvalidMapping, null, error);

        public static ConfirmationResult Failed(string error) => new(ConfirmationStatus.Failed, null, error);
    }

    private const int MaxAttempts = 3;
    private const int MaxReadbackAttempts = 3;
}
