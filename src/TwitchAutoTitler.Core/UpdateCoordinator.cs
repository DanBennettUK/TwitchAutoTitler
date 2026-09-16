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
/// Single-writer coordinator between the deterministic engine and the Twitch writer.
/// Desired state replaces older pending state; there is never a queue of stale
/// category changes. Every write is preceded by a fresh read and followed by a
/// readback confirmation with bounded retries.
/// </summary>
public sealed class CategoryUpdateCoordinator
{
    private readonly ITwitchApiReader _reader;
    private readonly ITwitchCategoryWriter _writer;
    private readonly Func<string, CancellationToken, Task<string?>> _refreshAccessToken;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly TimeProvider _timeProvider;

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

    /// <summary>At most one request in flight; a newer desired state replaces an older one.</summary>
    public bool IsBusy => _writeGate.CurrentCount == 0;

    public async Task<UpdateResult> ApplyAsync(
        UpdateRequest request,
        string accessToken,
        string broadcasterId,
        DecisionState state,
        AutomationRules rules,
        CancellationToken cancellationToken = default)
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
            return await ApplyLockedAsync(request, token, broadcaster, state, cancellationToken);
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
        CancellationToken cancellationToken)
    {
        // Fresh preflight read: never trust an older snapshot for a write decision.
        var channel = await ReadChannelAsync(accessToken, broadcasterId, cancellationToken);
        if (channel is null)
        {
            return Failed(request, "The Twitch channel could not be read before the update.");
        }

        if (string.Equals(channel.GameId, request.CategoryId, StringComparison.Ordinal))
        {
            return new UpdateResult(
                UpdateOutcome.SkippedAlreadyCurrent,
                request.CategoryId,
                channel.GameId,
                0,
                "Twitch already shows the desired category; no write was sent.");
        }

        // External change since the last observation: hold instead of overwriting a human.
        if (state.LastObservedCategoryId is not null &&
            !string.Equals(channel.GameId, state.LastObservedCategoryId, StringComparison.Ordinal))
        {
            return new UpdateResult(
                UpdateOutcome.FailedHoldRequired,
                request.CategoryId,
                channel.GameId,
                0,
                "The Twitch category changed outside this app before the write; manual hold is required.",
                ManualHoldEntered: true);
        }

        var attempts = 0;
        string? lastError = null;
        while (attempts < MaxAttempts)
        {
            attempts++;
            cancellationToken.ThrowIfCancellationRequested();

            var effectiveToken = accessToken;
            var writeUncertain = false;
            try
            {
                await _writer.UpdateCategoryAsync(effectiveToken, broadcasterId, request.CategoryId, cancellationToken);
            }
            catch (TwitchTransportException exception)
            {
                // A timeout may mean the update succeeded: read back before retrying.
                lastError = exception.Message;
                writeUncertain = true;
            }
            catch (TwitchHttpException exception) when (exception.IsUnauthorized && attempts == 1)
            {
                // Refresh exactly once; a second 401 is a user-action failure.
                var refreshed = await _refreshAccessToken(accessToken, cancellationToken);
                if (refreshed is null)
                {
                    return Failed(request, "Authorization expired and no refresh token is available.");
                }

                effectiveToken = refreshed;
                try
                {
                    await _writer.UpdateCategoryAsync(effectiveToken, broadcasterId, request.CategoryId, cancellationToken);
                }
                catch (TwitchHttpException secondException)
                {
                    lastError = Describe(secondException);
                    if (secondException.IsUnauthorized || secondException.IsForbidden)
                    {
                        return new UpdateResult(
                            UpdateOutcome.FailedAuthorization,
                            request.CategoryId,
                            null,
                            attempts,
                            $"Authorization failed after refresh: {lastError}");
                    }

                    if (!IsRetryable(secondException))
                    {
                        return Failed(request, $"The Twitch update failed: {lastError}");
                    }

                    // 429/5xx after refresh: the write was rejected, retry without a readback.
                    continue;
                }
            }
            catch (TwitchHttpException exception)
            {
                lastError = Describe(exception);
                if (exception.IsUnauthorized || exception.IsForbidden)
                {
                    return new UpdateResult(
                        UpdateOutcome.FailedAuthorization,
                        request.CategoryId,
                        null,
                        attempts,
                        $"Authorization failed: {lastError}");
                }

                if (!IsRetryable(exception))
                {
                    return Failed(request, $"The Twitch update failed: {lastError}");
                }

                // 429/5xx: the write was rejected, so retry without a readback.
                continue;
            }

            // A timeout may mean the update succeeded: read back before retrying.
            var confirmed = await ConfirmAsync(effectiveToken, broadcasterId, request.CategoryId, cancellationToken);
            if (confirmed is not null)
            {
                return new UpdateResult(
                    UpdateOutcome.Confirmed,
                    request.CategoryId,
                    confirmed,
                    attempts,
                    attempts == 1
                        ? "The category update was confirmed by reading back the channel state."
                        : $"The category update was confirmed on attempt {attempts} after a readback.");
            }

            if (writeUncertain)
            {
                // The write may have landed while the readback shows a different value:
                // enter hold rather than risk a write loop against an external edit.
                return new UpdateResult(
                    UpdateOutcome.FailedHoldRequired,
                    request.CategoryId,
                    null,
                    attempts,
                    "The write outcome was uncertain and the readback did not confirm it; manual hold is required.",
                    ManualHoldEntered: true);
            }

            lastError = "The category update could not be confirmed by readback.";
        }

        return new UpdateResult(
            UpdateOutcome.FailedRetryable,
            request.CategoryId,
            null,
            attempts,
            $"The category update was not confirmed after {attempts} attempts: {lastError}");
    }

    private async Task<string?> ConfirmAsync(
        string accessToken,
        string broadcasterId,
        string categoryId,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < MaxReadbackAttempts; attempt++)
        {
            try
            {
                var channel = await ReadChannelAsync(accessToken, broadcasterId, cancellationToken);
                if (channel is null)
                {
                    return null;
                }

                // A differing value is a manual hold, never a retry loop.
                return string.Equals(channel.GameId, categoryId, StringComparison.Ordinal)
                    ? channel.GameId
                    : null;
            }
            catch (TwitchTransportException)
            {
                // Transient read failure: bounded retry for propagation.
            }
        }

        return null;
    }

    private async Task<TwitchChannel?> ReadChannelAsync(
        string accessToken,
        string broadcasterId,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _reader.GetChannelAsync(accessToken, broadcasterId, cancellationToken);
        }
        catch (TwitchHttpException exception) when (exception.IsUnauthorized)
        {
            return null;
        }
    }

    private static bool IsRetryable(TwitchHttpException exception) =>
        exception.IsRateLimited || exception.StatusCode is >= 500 and <= 599;

    private static string Describe(TwitchHttpException exception) =>
        $"HTTP {exception.StatusCode}{(exception.RetryAfter is { } wait ? $" (retry after {wait.TotalSeconds:0}s)" : string.Empty)}.";

    private static UpdateResult Skipped(UpdateRequest request, string explanation) =>
        new(UpdateOutcome.SkippedDecisionChanged, request.CategoryId, null, 0, explanation);

    private static UpdateResult Failed(UpdateRequest request, string explanation) =>
        new(UpdateOutcome.FailedRetryable, request.CategoryId, null, 0, explanation);

    private const int MaxAttempts = 3;
    private const int MaxReadbackAttempts = 3;
}
