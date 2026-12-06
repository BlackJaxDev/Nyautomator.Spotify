using System;
using Nyautomator;
using Nyautomator.Spotify;

namespace Nyautomator.Modules.Spotify;

internal sealed class SpotifyModuleCredentials
{
    private readonly Func<SpotifyModuleOptions> _readOptions;
    private readonly Func<IntegrationToken?> _getStoredToken;
    private readonly Action<IntegrationToken> _saveStoredToken;
    private readonly Action _clearStoredToken;

    public SpotifyModuleCredentials(
        Func<SpotifyModuleOptions> readOptions,
        Func<IntegrationToken?>? getStoredToken = null,
        Action<IntegrationToken>? saveStoredToken = null,
        Action? clearStoredToken = null)
    {
        _readOptions = readOptions ?? throw new ArgumentNullException(nameof(readOptions));
        _getStoredToken = getStoredToken ?? SpotifyOAuth.GetToken;
        _saveStoredToken = saveStoredToken ?? (token => IntegrationTokenStore.Set(SpotifyOAuth.TokenKey, token));
        _clearStoredToken = clearStoredToken ?? SpotifyOAuth.ClearToken;
    }

    public SpotifyModuleOptions Options => _readOptions() ?? SpotifyModuleOptions.CreateDefault();

    public IntegrationToken? StoredToken => _getStoredToken();

    public SpotifyCredentialsSnapshot BuildSnapshot()
    {
        var opts = Options;
        var stored = _getStoredToken();
        var refreshToken = !string.IsNullOrWhiteSpace(stored?.RefreshToken)
            ? stored.RefreshToken
            : opts.RefreshToken;

        return new SpotifyCredentialsSnapshot(
            ClientId: opts.ClientId?.Trim(),
            ClientSecret: opts.ClientSecret?.Trim(),
            RefreshToken: refreshToken?.Trim(),
            Scope: stored?.Scope,
            PollSeconds: Math.Clamp(opts.PollSeconds <= 0 ? 6 : opts.PollSeconds, 2, 30),
            DefaultDeviceId: string.IsNullOrWhiteSpace(opts.DefaultDeviceId) ? null : opts.DefaultDeviceId.Trim());
    }

    public void PersistRefreshedToken(string refreshToken, string? scope)
    {
        var existing = _getStoredToken() ?? new IntegrationToken();
        existing.RefreshToken = refreshToken.Trim();
        existing.TokenType = "Bearer";
        if (!string.IsNullOrWhiteSpace(scope))
            existing.Scope = scope.Trim();
        _saveStoredToken(existing);
    }

    public void ClearToken() => _clearStoredToken();
}
