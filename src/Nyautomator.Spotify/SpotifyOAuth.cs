using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nyautomator;
using Nyautomator.OAuth;

namespace Nyautomator.Spotify;

public sealed record SpotifyOAuthOptions(
    string? ClientId,
    string? ClientSecret,
    string? RedirectUri = null,
    IReadOnlyList<string>? Scopes = null,
    string? AuthBrowserPath = null);

public sealed record SpotifyOAuthResult(
    bool Success,
    string Message,
    IntegrationToken? Token = null);

public static class SpotifyOAuth
{
    public const string TokenKey = "spotify";
    public const string DefaultRedirectUri = "http://127.0.0.1:8087/spotify/callback";
    public const string ModifyPlaybackScope = "user-modify-playback-state";

    public static readonly string[] DefaultScopes =
    [
        "user-read-currently-playing",
        "user-read-playback-state",
        ModifyPlaybackScope
    ];

    private sealed record PendingAuthorization(string CodeVerifier, string RedirectUri, string Scope, DateTime ExpiresUtc);

    private static readonly object PendingGate = new();
    private static readonly Dictionary<string, PendingAuthorization> PendingAuthorizations = new(StringComparer.Ordinal);
    private static readonly TimeSpan AuthorizationLifetime = TimeSpan.FromMinutes(10);
    private static readonly HttpClient AuthHttpClient = CreateAuthHttpClient();

    public static IntegrationToken? GetToken() => IntegrationTokenStore.Get(TokenKey);

    public static void ClearToken() => IntegrationTokenStore.Clear(TokenKey);

    public static string[] NormalizeScopes(IEnumerable<string>? scopes)
    {
        var list = new List<string>();
        foreach (var scope in scopes ?? DefaultScopes)
        {
            var trimmed = scope?.Trim();
            if (!string.IsNullOrWhiteSpace(trimmed) && !list.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                list.Add(trimmed);
        }

        if (list.Count == 0)
            list.AddRange(DefaultScopes);

        return list.ToArray();
    }

    public static bool HasScope(string? grantedScope, string requiredScope)
    {
        if (string.IsNullOrWhiteSpace(grantedScope) || string.IsNullOrWhiteSpace(requiredScope))
            return false;

        return grantedScope
            .Split([' ', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(s => string.Equals(s, requiredScope, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Creates a PKCE authorization URL for redirect-based browser flows (such as /spotify/auth/start).
    /// </summary>
    public static (string AuthorizeUrl, string State) BeginBrowserAuthorization(
        string clientId,
        string redirectUri,
        IEnumerable<string>? scopes = null)
    {
        var scopeString = string.Join(' ', NormalizeScopes(scopes));
        var state = BuildStateToken();
        var verifier = GenerateCodeVerifier();
        var challenge = ComputeCodeChallenge(verifier);

        lock (PendingGate)
        {
            CleanupPendingNoLock();
            PendingAuthorizations[state] = new PendingAuthorization(verifier, redirectUri, scopeString, DateTime.UtcNow + AuthorizationLifetime);
        }

        var url = BuildAuthorizeUrl(clientId.Trim(), redirectUri, scopeString, state, challenge);
        return (url, state);
    }

    /// <summary>
    /// Completes a redirect-based PKCE callback using the code and state returned by Spotify.
    /// </summary>
    public static async Task<SpotifyOAuthResult> CompleteBrowserAuthorizationAsync(
        string clientId,
        string clientSecret,
        string? code,
        string? state,
        string? error,
        CancellationToken cancellationToken = default)
    {
        PendingAuthorization? pending = null;
        if (!string.IsNullOrWhiteSpace(state))
        {
            lock (PendingGate)
            {
                CleanupPendingNoLock();
                if (PendingAuthorizations.TryGetValue(state, out var stored))
                {
                    pending = stored;
                    PendingAuthorizations.Remove(state);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(error))
            return new SpotifyOAuthResult(false, $"Spotify authorization failed: {error}.");

        if (pending is null)
            return new SpotifyOAuthResult(false, "Authorization request expired or is invalid. Please start again.");

        if (string.IsNullOrWhiteSpace(code))
            return new SpotifyOAuthResult(false, "Spotify did not return an authorization code. Please try again.");

        return await ExchangeCodeAndPersistAsync(
            clientId.Trim(),
            clientSecret.Trim(),
            pending.RedirectUri,
            code.Trim(),
            pending.CodeVerifier,
            pending.Scope,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs an interactive loopback PKCE OAuth flow using <see cref="OAuthCallbackListener"/>.
    /// </summary>
    public static async Task<SpotifyOAuthResult> AuthorizeLoopbackAsync(
        SpotifyOAuthOptions options,
        CancellationToken cancellationToken = default)
    {
        if (options is null || string.IsNullOrWhiteSpace(options.ClientId) || string.IsNullOrWhiteSpace(options.ClientSecret))
            return new SpotifyOAuthResult(false, "Configure Spotify client ID and client secret before starting OAuth.");

        var redirectText = string.IsNullOrWhiteSpace(options.RedirectUri)
            ? DefaultRedirectUri
            : options.RedirectUri.Trim();

        if (!Uri.TryCreate(redirectText, UriKind.Absolute, out var redirectUri))
            return new SpotifyOAuthResult(false, "Spotify redirect URI must be an absolute URI (for example http://127.0.0.1:8087/spotify/callback).");

        // Spotify requires 127.0.0.1 rather than localhost for loopback redirect URIs.
        if (redirectUri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            var builder = new UriBuilder(redirectUri) { Host = "127.0.0.1" };
            redirectUri = builder.Uri;
        }

        var scopeString = string.Join(' ', NormalizeScopes(options.Scopes));
        var state = BuildStateToken();
        var verifier = GenerateCodeVerifier();
        var challenge = ComputeCodeChallenge(verifier);
        var authorizeUrl = BuildAuthorizeUrl(options.ClientId.Trim(), redirectUri.ToString(), scopeString, state, challenge);

        LaunchBrowser(authorizeUrl, options.AuthBrowserPath);

        var callback = await OAuthCallbackListener
            .WaitForCodeAsync(redirectUri, state, TimeSpan.FromMinutes(5), cancellationToken)
            .ConfigureAwait(false);

        if (callback.TimedOut)
            return new SpotifyOAuthResult(false, "Spotify authorization timed out. Try again.");

        if (!string.IsNullOrWhiteSpace(callback.Error))
        {
            var detail = string.IsNullOrWhiteSpace(callback.ErrorDescription) ? callback.Error : callback.ErrorDescription;
            return new SpotifyOAuthResult(false, $"Spotify authorization failed: {detail}.");
        }

        if (string.IsNullOrWhiteSpace(callback.Code))
            return new SpotifyOAuthResult(false, "Spotify did not return an authorization code.");

        return await ExchangeCodeAndPersistAsync(
            options.ClientId.Trim(),
            options.ClientSecret.Trim(),
            redirectUri.ToString(),
            callback.Code.Trim(),
            verifier,
            scopeString,
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<SpotifyOAuthResult> ExchangeCodeAndPersistAsync(
        string clientId,
        string clientSecret,
        string redirectUri,
        string code,
        string codeVerifier,
        string requestedScope,
        CancellationToken cancellationToken)
    {
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["code_verifier"] = codeVerifier,
            ["client_id"] = clientId
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://accounts.spotify.com/api/token")
        {
            Content = new FormUrlEncodedContent(form)
        };

        if (!string.IsNullOrWhiteSpace(clientSecret))
        {
            var creds = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", creds);
        }

        HttpResponseMessage response;
        string payload;
        try
        {
            response = await AuthHttpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new SpotifyOAuthResult(false, $"Spotify token exchange failed: {ex.Message}");
        }

        if (!response.IsSuccessStatusCode)
            return new SpotifyOAuthResult(false, $"Spotify token exchange failed ({(int)response.StatusCode}). {Trim(payload)}");

        string? accessToken = null;
        string? refreshToken = null;
        string? grantedScope = null;
        int expiresIn = 3600;

        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.TryGetProperty("access_token", out var accessEl))
                accessToken = accessEl.GetString();
            if (root.TryGetProperty("refresh_token", out var refreshEl))
                refreshToken = refreshEl.GetString();
            if (root.TryGetProperty("scope", out var scopeEl))
                grantedScope = scopeEl.GetString();
            if (root.TryGetProperty("expires_in", out var expiresEl) && expiresEl.TryGetInt32(out var seconds) && seconds > 0)
                expiresIn = seconds;
        }
        catch (JsonException)
        {
            return new SpotifyOAuthResult(false, "Spotify token response could not be parsed.");
        }

        var existing = IntegrationTokenStore.Get(TokenKey);
        if (string.IsNullOrWhiteSpace(refreshToken))
            refreshToken = existing?.RefreshToken;

        if (string.IsNullOrWhiteSpace(refreshToken))
            return new SpotifyOAuthResult(false, "Spotify did not return a refresh token. Ensure the required scopes were granted and try again.");

        var token = new IntegrationToken
        {
            AccessToken = accessToken?.Trim(),
            RefreshToken = refreshToken.Trim(),
            TokenType = "Bearer",
            Scope = string.IsNullOrWhiteSpace(grantedScope) ? requestedScope : grantedScope.Trim(),
            ExpiresAtUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, expiresIn - 60)),
            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["redirectUri"] = redirectUri
            }
        };

        await TryPopulateProfileAsync(token, cancellationToken).ConfigureAwait(false);
        IntegrationTokenStore.Set(TokenKey, token);

        return new SpotifyOAuthResult(true, "Spotify authorization complete.", token.Clone());
    }

    private static async Task TryPopulateProfileAsync(IntegrationToken token, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token.AccessToken))
            return;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.spotify.com/v1/me");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
            using var res = await AuthHttpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
                return;

            var json = await res.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                token.AccountId = idEl.GetString();
            if (root.TryGetProperty("display_name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
                token.AccountDisplayName = nameEl.GetString();
            token.AccountLogin = token.AccountDisplayName ?? token.AccountId;
            if (root.TryGetProperty("product", out var productEl) && productEl.ValueKind == JsonValueKind.String)
                token.Metadata["product"] = productEl.GetString() ?? string.Empty;
        }
        catch
        {
            // Optional profile metadata; ignore failures.
        }
    }

    private static string BuildAuthorizeUrl(string clientId, string redirectUri, string scope, string state, string challenge)
    {
        var query = new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = clientId,
            ["redirect_uri"] = redirectUri,
            ["scope"] = scope,
            ["state"] = state,
            ["code_challenge_method"] = "S256",
            ["code_challenge"] = challenge,
            ["show_dialog"] = "true"
        };

        var qs = QueryStringBuilder.Build(query);
        return $"https://accounts.spotify.com/authorize?{qs}";
    }

    private static void CleanupPendingNoLock()
    {
        if (PendingAuthorizations.Count == 0)
            return;

        var now = DateTime.UtcNow;
        var expired = PendingAuthorizations
            .Where(kvp => kvp.Value.ExpiresUtc <= now)
            .Select(kvp => kvp.Key)
            .ToList();

        foreach (var key in expired)
            PendingAuthorizations.Remove(key);
    }

    private static string BuildStateToken()
    {
        Span<byte> buffer = stackalloc byte[16];
        RandomNumberGenerator.Fill(buffer);
        return Base64UrlEncode(buffer);
    }

    private static string GenerateCodeVerifier()
    {
        Span<byte> buffer = stackalloc byte[64];
        RandomNumberGenerator.Fill(buffer);
        var verifier = Base64UrlEncode(buffer);
        if (verifier.Length < 43)
            verifier = verifier.PadRight(43, 'x');
        else if (verifier.Length > 128)
            verifier = verifier[..128];
        return verifier;
    }

    private static string ComputeCodeChallenge(string verifier)
    {
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        return Base64UrlEncode(hash);
    }

    private static string Base64UrlEncode(ReadOnlySpan<byte> data)
        => Convert.ToBase64String(data).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private static void LaunchBrowser(string url, string? browserPath)
    {
        try
        {
            ProcessStartInfo psi;
            if (!string.IsNullOrWhiteSpace(browserPath))
            {
                psi = new ProcessStartInfo
                {
                    FileName = browserPath.Trim(),
                    Arguments = $"\"{url}\"",
                    UseShellExecute = false
                };
            }
            else
            {
                psi = new ProcessStartInfo
                {
                    FileName = url,
                    UseShellExecute = true
                };
            }
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Failed to launch browser for Spotify OAuth: {ex.Message}");
        }
    }

    private static HttpClient CreateAuthHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        try
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Nyautomator.Spotify/1.0 (+https://github.com/BlackJaxDev/Nyautomator.Spotify)");
        }
        catch
        {
            // Non-critical.
        }
        return client;
    }

    private static string Trim(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;
        text = text.Trim();
        return text.Length <= 256 ? text : text[..256] + "...";
    }
}
