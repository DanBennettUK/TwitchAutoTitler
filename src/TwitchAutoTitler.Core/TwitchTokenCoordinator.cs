namespace TwitchAutoTitler.Core;

/// <summary>
/// Coordinates one explicit refresh and stores the replacement token set. A production
/// implementation of ITwitchTokenStore must protect the token set with Windows DPAPI
/// or an equivalent OS credential facility; this project does not provide plaintext storage.
/// </summary>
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

    public async Task<TwitchTokenSet?> RefreshStoredAsync(CancellationToken cancellationToken = default)
    {
        // Capture the version observed by this caller. If another caller rotates the
        // token while this call waits for the gate, return that replacement instead
        // of issuing a second refresh request.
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

            await _tokenStore.SaveAsync(replacement, cancellationToken);
            return replacement;
        }
        finally
        {
            _refreshGate.Release();
        }
    }
}
