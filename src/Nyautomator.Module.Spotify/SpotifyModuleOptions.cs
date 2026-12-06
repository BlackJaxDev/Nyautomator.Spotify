using System;
using System.Collections.Generic;
using System.Linq;
using Nyautomator.Spotify;

namespace Nyautomator.Modules.Spotify;

public sealed class SpotifyModuleOptions
{
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? RefreshToken { get; set; }
    public string? RedirectUri { get; set; }
    public string? DefaultDeviceId { get; set; }
    public string? AuthBrowserPath { get; set; }
    public int PollSeconds { get; set; } = 6;
    public List<string>? Scopes { get; set; }

    public bool HasClientCredentials =>
        !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);

    public string[] EffectiveScopes => SpotifyOAuth.NormalizeScopes(Scopes);

    public SpotifyOAuthOptions ToOAuthOptions()
        => new(
            ClientId: ClientId?.Trim(),
            ClientSecret: ClientSecret?.Trim(),
            RedirectUri: string.IsNullOrWhiteSpace(RedirectUri) ? null : RedirectUri.Trim(),
            Scopes: EffectiveScopes,
            AuthBrowserPath: string.IsNullOrWhiteSpace(AuthBrowserPath) ? null : AuthBrowserPath.Trim());

    public static SpotifyModuleOptions CreateDefault()
        => new()
        {
            PollSeconds = 6,
            Scopes = SpotifyOAuth.DefaultScopes.ToList()
        };
}
