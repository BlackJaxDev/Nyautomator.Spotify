using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nyautomator;
using Nyautomator.Module.Abstractions;
using Nyautomator.Spotify;

namespace Nyautomator.Modules.Spotify;

internal sealed class SpotifyModuleApiHandler : IModuleApiHandler
{
    public const string ModuleIdValue = "spotify";

    private readonly SpotifyModuleCredentials _credentials;
    private readonly SpotifyApiClient _client;
    private readonly Func<SpotifyOAuthOptions, CancellationToken, Task<SpotifyOAuthResult>> _authorizeLoopback;

    public SpotifyModuleApiHandler(
        SpotifyModuleCredentials credentials,
        SpotifyApiClient client,
        Func<SpotifyOAuthOptions, CancellationToken, Task<SpotifyOAuthResult>>? authorizeLoopback = null)
    {
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _authorizeLoopback = authorizeLoopback ?? SpotifyOAuth.AuthorizeLoopbackAsync;
    }

    public string ModuleId => ModuleIdValue;

    public Task<ModuleApiResponse> HandleAsync(ModuleApiRequest request, CancellationToken cancellationToken)
    {
        var path = ModuleHttp.NormalizePath(request.Path);

        if (ModuleHttp.IsMethod(request, "GET") && path is "" or "status")
            return Task.FromResult(ModuleHttp.Ok(BuildStatusPayload()));

        if (ModuleHttp.IsMethod(request, "POST") && path == "connect")
            return ConnectAsync(cancellationToken);

        if (ModuleHttp.IsMethod(request, "POST") && path == "authorize")
            return AuthorizeLoopbackAsync(cancellationToken);

        if (ModuleHttp.IsMethod(request, "GET") && path == "auth/start")
            return Task.FromResult(StartBrowserAuthorization(request));

        if (ModuleHttp.IsMethod(request, "GET") && path == "callback")
            return CompleteBrowserCallbackAsync(request, cancellationToken);

        if ((ModuleHttp.IsMethod(request, "POST") || ModuleHttp.IsMethod(request, "DELETE")) && path == "disconnect")
            return Task.FromResult(Disconnect());

        if (ModuleHttp.IsMethod(request, "GET") && path == "state")
            return GetStateAsync(request, cancellationToken);

        if (ModuleHttp.IsMethod(request, "GET") && path == "devices")
            return GetDevicesAsync(cancellationToken);

        if (ModuleHttp.IsMethod(request, "POST") && path == "queue")
            return AddToQueueAsync(request, cancellationToken);

        if (ModuleHttp.IsMethod(request, "POST") && path == "pause")
            return RunPlaybackControlAsync(request, _client.PauseAsync, cancellationToken);

        if (ModuleHttp.IsMethod(request, "POST") && path == "resume")
            return RunPlaybackControlAsync(request, _client.ResumeAsync, cancellationToken);

        if (ModuleHttp.IsMethod(request, "POST") && path == "skip")
            return RunPlaybackControlAsync(request, _client.SkipNextAsync, cancellationToken);

        if (ModuleHttp.IsMethod(request, "POST") && path == "mock")
            return PushMockAsync(request, cancellationToken);

        if (ModuleHttp.IsMethod(request, "POST") && path == "mock/clear")
        {
            _client.ClearManualOverride();
            return Task.FromResult(ModuleHttp.Ok(new { ok = true }));
        }

        return Task.FromResult(ModuleHttp.NotFound("Spotify", path));
    }

    private object BuildStatusPayload()
    {
        var snapshot = _credentials.BuildSnapshot();
        var token = _credentials.StoredToken;
        var hasRefreshToken = !string.IsNullOrWhiteSpace(snapshot.RefreshToken);
        var connected = snapshot.HasClientCredentials && hasRefreshToken;
        var scopes = ParseScopes(snapshot.Scope);
        var hasQueueScope = scopes.Length == 0
            ? false
            : SpotifyOAuth.HasScope(snapshot.Scope, SpotifyOAuth.ModifyPlaybackScope);
        var needsReauthForQueue = connected && !hasQueueScope;

        return new
        {
            success = true,
            configured = snapshot.HasClientCredentials,
            connected,
            isConnected = connected,
            hasClientId = !string.IsNullOrWhiteSpace(snapshot.ClientId),
            hasClientSecret = !string.IsNullOrWhiteSpace(snapshot.ClientSecret),
            hasRefreshToken,
            requiresAuth = snapshot.HasClientCredentials && !hasRefreshToken,
            hasQueueScope,
            needsReauthForQueue,
            scopes,
            scope = snapshot.Scope,
            displayName = token?.AccountDisplayName,
            accountLogin = token?.AccountLogin,
            updatedAtUtc = token?.UpdatedAtUtc,
            message = !snapshot.HasClientCredentials
                ? "Add your Spotify client ID and client secret in Settings."
                : !hasRefreshToken
                    ? "Spotify credentials saved; authorize your account to connect."
                    : needsReauthForQueue
                        ? "Connected for Now Playing. Reauthorize Spotify to grant 'user-modify-playback-state' for song requests."
                        : "Spotify connected (Now Playing + Song Requests ready)."
        };
    }

    private async Task<ModuleApiResponse> ConnectAsync(CancellationToken cancellationToken)
    {
        var snapshot = _credentials.BuildSnapshot();
        if (!snapshot.HasClientCredentials)
        {
            return ModuleHttp.Ok(new
            {
                success = false,
                requiresAuth = false,
                message = "Spotify client ID and secret must be configured before connecting."
            });
        }

        if (string.IsNullOrWhiteSpace(snapshot.RefreshToken))
        {
            return ModuleHttp.Ok(new
            {
                success = false,
                requiresAuth = true,
                authUrl = "/spotify/auth/start",
                message = "Spotify authorization required. Complete the login flow to generate a refresh token."
            });
        }

        _client.ResetAuthorization(clearCachedSnapshot: true);
        var track = await _client.GetCurrentTrackAsync(forceRefresh: true, cancellationToken).ConfigureAwait(false);
        var ok = track is { HasError: false, IsConfigured: true };
        var needsAuth = !ok && track.RequiresAuth;

        return ModuleHttp.Ok(new
        {
            success = ok,
            requiresAuth = needsAuth,
            authUrl = needsAuth ? "/spotify/auth/start" : null,
            status = track.Status,
            message = ok ? "Spotify connection validated." : (track.Error ?? "Unable to validate Spotify connection.")
        });
    }

    private async Task<ModuleApiResponse> AuthorizeLoopbackAsync(CancellationToken cancellationToken)
    {
        var options = _credentials.Options;
        if (!options.HasClientCredentials)
            return ModuleHttp.Ok(new { success = false, message = "Configure Spotify client ID and client secret before starting OAuth." });

        var result = await _authorizeLoopback(options.ToOAuthOptions(), cancellationToken).ConfigureAwait(false);
        if (result.Success)
            _client.ResetAuthorization(clearCachedSnapshot: true);

        return ModuleHttp.Ok(new
        {
            success = result.Success,
            message = result.Message,
            scope = result.Token?.Scope,
            scopes = ParseScopes(result.Token?.Scope),
            displayName = result.Token?.AccountDisplayName
        });
    }

    private ModuleApiResponse StartBrowserAuthorization(ModuleApiRequest request)
    {
        var options = _credentials.Options;
        if (!options.HasClientCredentials)
            return ModuleHttp.Html(BuildAuthResultHtml(false, "Spotify client ID and secret must be configured before authorizing."));

        var redirectUri = ResolveRedirectUri(request, options);
        var (authorizeUrl, _) = SpotifyOAuth.BeginBrowserAuthorization(
            options.ClientId!,
            redirectUri,
            options.EffectiveScopes);

        return ModuleHttp.Redirect(authorizeUrl);
    }

    private async Task<ModuleApiResponse> CompleteBrowserCallbackAsync(ModuleApiRequest request, CancellationToken cancellationToken)
    {
        var options = _credentials.Options;
        if (!options.HasClientCredentials)
            return ModuleHttp.Html(BuildAuthResultHtml(false, "Spotify client credentials are missing. Configure them and try again."));

        var code = ModuleHttp.Query(request, "code");
        var state = ModuleHttp.Query(request, "state");
        var error = ModuleHttp.Query(request, "error");

        var result = await SpotifyOAuth
            .CompleteBrowserAuthorizationAsync(options.ClientId!, options.ClientSecret!, code, state, error, cancellationToken)
            .ConfigureAwait(false);

        if (result.Success)
            _client.ResetAuthorization(clearCachedSnapshot: true);

        return ModuleHttp.Html(BuildAuthResultHtml(result.Success, result.Message));
    }

    private ModuleApiResponse Disconnect()
    {
        _credentials.ClearToken();
        _client.ResetAuthorization(clearCachedSnapshot: true);
        return ModuleHttp.Ok(new { success = true, message = "Spotify disconnected." });
    }

    private async Task<ModuleApiResponse> GetStateAsync(ModuleApiRequest request, CancellationToken cancellationToken)
    {
        var wid = ModuleHttp.Query(request, "wid") ?? "default";
        var force = ModuleHttp.QueryBool(request, "force", false);
        var snapshot = await _client.GetCurrentTrackAsync(force, cancellationToken).ConfigureAwait(false);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Cache-Control"] = "no-store, no-cache, max-age=0",
            ["Pragma"] = "no-cache",
            ["Expires"] = "0"
        };

        return ModuleHttp.Ok(new
        {
            widgetId = wid,
            status = snapshot.Status,
            isConfigured = snapshot.IsConfigured,
            hasError = snapshot.HasError,
            error = snapshot.Error,
            requiresAuth = snapshot.RequiresAuth,
            isPlaying = snapshot.IsPlaying,
            isPaused = snapshot.IsPaused,
            trackId = snapshot.TrackId,
            trackUri = snapshot.TrackUri,
            title = snapshot.Title,
            artist = snapshot.Artist,
            album = snapshot.Album,
            artUrl = snapshot.ArtworkUrl,
            durationMs = snapshot.DurationMs,
            progressMs = snapshot.ProgressMs,
            deviceName = snapshot.DeviceName,
            context = snapshot.Context,
            isMock = snapshot.IsMock,
            fetchedAtMs = new DateTimeOffset(snapshot.FetchedUtc).ToUnixTimeMilliseconds(),
            serverTimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        }, headers);
    }

    private async Task<ModuleApiResponse> GetDevicesAsync(CancellationToken cancellationToken)
    {
        try
        {
            var devices = await _client.GetDevicesAsync(cancellationToken).ConfigureAwait(false);
            return ModuleHttp.Ok(new { success = true, devices });
        }
        catch (SpotifyApiException ex)
        {
            return ModuleHttp.Ok(new { success = false, error = ex.Message, errorCode = ex.ErrorCode, devices = Array.Empty<SpotifyDeviceInfo>() });
        }
    }

    private async Task<ModuleApiResponse> AddToQueueAsync(ModuleApiRequest request, CancellationToken cancellationToken)
    {
        var body = await ModuleHttp.ReadBodyAsync<QueueTrackBody>(request, cancellationToken).ConfigureAwait(false);
        var trackOrUrl = body?.TrackOrUrl ?? body?.Url ?? body?.Uri ?? string.Empty;
        var result = await _client.AddToQueueAsync(
            new SpotifyQueueRequest(
                TrackOrUrl: trackOrUrl,
                DeviceId: body?.DeviceId,
                MaxDurationSeconds: body?.MaxDurationSeconds ?? 0,
                BlockExplicit: body?.BlockExplicit ?? false,
                ValidateTrackMetadata: body?.ValidateTrackMetadata ?? true,
                ResolveShortLinks: body?.ResolveShortLinks ?? true),
            cancellationToken).ConfigureAwait(false);

        return ModuleHttp.Ok(new
        {
            ok = result.Success,
            success = result.Success,
            trackId = result.TrackId,
            trackUri = result.TrackUri,
            url = result.Url,
            title = result.Title,
            artist = result.Artist,
            durationSeconds = result.DurationSeconds,
            error = result.Error,
            errorCode = result.ErrorCode
        });
    }

    private static async Task<ModuleApiResponse> RunPlaybackControlAsync(
        ModuleApiRequest request,
        Func<string?, CancellationToken, Task<SpotifyActionResult>> command,
        CancellationToken cancellationToken)
    {
        var body = await ModuleHttp.ReadBodyAsync<DeviceBody>(request, cancellationToken).ConfigureAwait(false);
        var result = await command(body?.DeviceId, cancellationToken).ConfigureAwait(false);
        return ModuleHttp.Ok(new
        {
            ok = result.Success,
            success = result.Success,
            message = result.Message,
            error = result.Success ? string.Empty : result.Message,
            errorCode = result.ErrorCode
        });
    }

    private async Task<ModuleApiResponse> PushMockAsync(ModuleApiRequest request, CancellationToken cancellationToken)
    {
        var body = await ModuleHttp.ReadBodyAsync<MockTrackBody>(request, cancellationToken).ConfigureAwait(false)
            ?? new MockTrackBody();

        var playing = body.IsPlaying ?? true;
        var duration = Math.Max(0, body.DurationMs ?? 0);
        var progress = Math.Clamp(body.ProgressMs ?? 0, 0, duration > 0 ? duration : int.MaxValue);

        var snapshot = new SpotifyTrackSnapshot
        {
            IsConfigured = true,
            HasError = false,
            IsPlaying = playing && (!string.IsNullOrWhiteSpace(body.Title) || !string.IsNullOrWhiteSpace(body.Artist)),
            IsPaused = !playing && progress > 0 && progress < duration,
            Title = string.IsNullOrWhiteSpace(body.Title) ? null : body.Title.Trim(),
            Artist = string.IsNullOrWhiteSpace(body.Artist) ? null : body.Artist.Trim(),
            Album = string.IsNullOrWhiteSpace(body.Album) ? null : body.Album.Trim(),
            ArtworkUrl = string.IsNullOrWhiteSpace(body.ArtUrl) ? null : body.ArtUrl.Trim(),
            DurationMs = duration > 0 ? duration : null,
            ProgressMs = progress > 0 ? progress : null,
            FetchedUtc = DateTime.UtcNow
        };

        _client.SetManualOverride(snapshot, TimeSpan.FromMinutes(3));
        return ModuleHttp.Ok(new { ok = true, mock = true });
    }

    private static string ResolveRedirectUri(ModuleApiRequest request, SpotifyModuleOptions options)
    {
        if (request.Headers.TryGetValue("X-Nyautomator-Spotify-Redirect-Uri", out var explicitRedirect)
            && !string.IsNullOrWhiteSpace(explicitRedirect))
        {
            return explicitRedirect.Trim();
        }

        if (!string.IsNullOrWhiteSpace(options.RedirectUri))
            return options.RedirectUri.Trim();

        if (request.Headers.TryGetValue("Host", out var host) && !string.IsNullOrWhiteSpace(host))
        {
            var normalizedHost = host.Trim();
            if (normalizedHost.StartsWith("localhost", StringComparison.OrdinalIgnoreCase))
                normalizedHost = "127.0.0.1" + normalizedHost["localhost".Length..];

            return $"http://{normalizedHost}/spotify/callback";
        }

        return SpotifyOAuth.DefaultRedirectUri;
    }

    private static string BuildAuthResultHtml(bool success, string message)
    {
        var payload = JsonSerializer.Serialize(new { type = "spotify-auth", success, message }, ModuleHttp.JsonOptions);
        var safeMessage = WebUtility.HtmlEncode(message ?? string.Empty);
        var heading = success ? "Spotify Connected" : "Spotify Authorization Failed";
        return $@"<!doctype html>
<html>
<head>
<meta charset=""utf-8"" />
<meta name=""viewport"" content=""width=device-width, initial-scale=1"" />
<title>Spotify Authorization</title>
<style>
  body{{font-family:sans-serif;background:#0f172a;color:#e2e8f0;display:flex;align-items:center;justify-content:center;height:100vh;margin:0}}
  .card{{background:#1e293b;padding:24px 28px;border-radius:14px;box-shadow:0 18px 36px rgba(15,23,42,0.4);max-width:420px;text-align:center}}
  .card h1{{font-size:1.35rem;margin:0 0 12px}}
  .card p{{margin:0 0 18px;line-height:1.45}}
  .card button{{background:#1db954;border:none;color:#0f172a;padding:10px 16px;border-radius:999px;font-weight:600;cursor:pointer}}
</style>
</head>
<body>
  <div class=""card"">
    <h1>{heading}</h1>
    <p>{safeMessage}</p>
    <button type=""button"" onclick=""window.close()"">Close Window</button>
  </div>
  <script>
    (function(){{
      try {{
        const payload = {payload};
        if (window.opener) {{
          window.opener.postMessage(payload, window.location.origin);
        }}
      }} catch (err) {{
        console.error('Failed to notify opener about Spotify auth result.', err);
      }}
    }})();
  </script>
</body>
</html>";
    }

    internal static string[] ParseScopes(string? scope)
        => string.IsNullOrWhiteSpace(scope)
            ? []
            : scope
                .Split([' ', ',', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

    private sealed class QueueTrackBody
    {
        public string? TrackOrUrl { get; set; }
        public string? Url { get; set; }
        public string? Uri { get; set; }
        public string? DeviceId { get; set; }
        public int MaxDurationSeconds { get; set; }
        public bool BlockExplicit { get; set; }
        public bool? ValidateTrackMetadata { get; set; }
        public bool? ResolveShortLinks { get; set; }
    }

    private sealed class DeviceBody
    {
        public string? DeviceId { get; set; }
    }

    private sealed class MockTrackBody
    {
        public string? Title { get; set; }
        public string? Artist { get; set; }
        public string? Album { get; set; }
        public string? ArtUrl { get; set; }
        public int? DurationMs { get; set; }
        public int? ProgressMs { get; set; }
        public bool? IsPlaying { get; set; }
    }
}
