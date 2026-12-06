namespace TwitchAutoTitler.Core;

public sealed class TwitchTokenRefreshCoordinator
{
    private readonly ITwitchOAuthClient _oauthClient;
    private readonly ITwitchTokenStore _tokenStore;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    public TwitchTokenRefreshCoordinator(ITwitchOAuthClient oauthClient, ITwitchTokenStore tokenStore)
    {
        _oauthClient = oauthClient ?? throw new ArgumentNullException(nameof(oauthClient));
        _tokenStore = tokenStore ?? throw new ArgumentNullException(nameof(tokenStore));
    }

    public async Task<TwitchTokenSet?> RefreshStoredAsync(
        CancellationToken cancellationToken = default,
        Func<TwitchTokenSet, CancellationToken, Task>? validateBeforeStore = null)
    {
        var observed = await _tokenStore.LoadAsync(cancellationToken);
        if (observed is null)
        {
            return null;
        }

        await _refreshGate.WaitAsync(cancellationToken);
        try
        {
            var current = await _tokenStore.LoadAsync(cancellationToken);
            if (current is null)
            {
                return null;
            }

            if (!string.Equals(current.AccessToken, observed.AccessToken, StringComparison.Ordinal) ||
                current.AcquiredAtUtc != observed.AcquiredAtUtc)
            {
                return current;
            }

            var refreshToken = TwitchHttp.RequireValue(current.RefreshToken, "refresh token");
            var replacement = await _oauthClient.RefreshAsync(refreshToken, cancellationToken);
            if (string.IsNullOrWhiteSpace(replacement.RefreshToken))
            {
                replacement = replacement with { RefreshToken = current.RefreshToken };
            }

            if (validateBeforeStore is not null)
            {
                await validateBeforeStore(replacement, cancellationToken);
            }

            await _tokenStore.SaveAsync(replacement, cancellationToken);
            return replacement;
        }
        finally
        {
            _refreshGate.Release();
        }
    }
}
