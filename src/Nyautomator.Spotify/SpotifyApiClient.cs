using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Nyautomator.Spotify;

/// <summary>
/// Spotify Web API client handling OAuth token refresh, Now Playing polling,
/// track metadata validation, song request queuing, and playback controls.
/// </summary>
public sealed class SpotifyApiClient
{
    private sealed record SpotifyAuthState(string AccessToken, DateTime ExpiresAtUtc, string? Scope);
    private sealed record ManualOverride(SpotifyTrackSnapshot Snapshot, DateTime ExpiresUtc);

    private readonly HttpClient _httpClient;
    private readonly Func<SpotifyCredentialsSnapshot> _credentialsProvider;
    private readonly Action<string, string?>? _persistToken;
    private readonly Func<Uri, CancellationToken, Task<Uri?>>? _shortLinkResolver;
    private readonly object _gate = new();

    private SpotifyAuthState? _auth;
    private SpotifyTrackSnapshot? _cachedSnapshot;
    private ManualOverride? _manualOverride;

    public SpotifyApiClient(
        Func<SpotifyCredentialsSnapshot> credentialsProvider,
        Action<string, string?>? persistToken = null,
        HttpMessageHandler? httpMessageHandler = null,
        Func<Uri, CancellationToken, Task<Uri?>>? shortLinkResolver = null)
    {
        _credentialsProvider = credentialsProvider ?? throw new ArgumentNullException(nameof(credentialsProvider));
        _persistToken = persistToken;
        _shortLinkResolver = shortLinkResolver;
        _httpClient = CreateHttpClient(httpMessageHandler);
    }

    public void ResetAuthorization(bool clearCachedSnapshot = false)
    {
        lock (_gate)
        {
            _auth = null;
            if (clearCachedSnapshot)
                _cachedSnapshot = null;
        }
    }

    public void SetManualOverride(SpotifyTrackSnapshot snapshot, TimeSpan? duration = null)
    {
        var normalized = snapshot with
        {
            IsMock = true,
            IsConfigured = true,
            HasError = false,
            FetchedUtc = DateTime.UtcNow
        };
        var expires = DateTime.UtcNow + (duration ?? TimeSpan.FromMinutes(2));
        lock (_gate)
        {
            _manualOverride = new ManualOverride(normalized, expires);
            _cachedSnapshot = normalized;
        }
    }

    public void ClearManualOverride()
    {
        lock (_gate)
        {
            _manualOverride = null;
        }
    }

    public async Task<SpotifyTrackSnapshot> GetCurrentTrackAsync(bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        var manual = GetOverrideIfActive();
        if (manual is not null)
            return manual;

        var creds = _credentialsProvider();
        if (!creds.HasClientCredentials)
            return SpotifyTrackSnapshot.CreateUnconfigured("Spotify client ID and secret are not configured.");

        var cacheWindow = TimeSpan.FromSeconds(Math.Clamp(creds.PollSeconds <= 0 ? 6 : creds.PollSeconds, 2, 30));
        if (!forceRefresh && TryGetCached(cacheWindow, out var cached))
            return cached;

        SpotifyTrackSnapshot snapshot;
        try
        {
            snapshot = await ExecuteWithAuthRetryAsync(
                creds,
                forceRefresh,
                (token, ct) => FetchNowPlayingAsync(token, ct),
                cancellationToken).ConfigureAwait(false);
        }
        catch (SpotifyApiException ex)
        {
            snapshot = SpotifyTrackSnapshot.CreateError(ex.Message, requiresAuth: ex.RequiresAuth);
        }
        catch (Exception ex)
        {
            snapshot = SpotifyTrackSnapshot.CreateError($"Spotify request failed: {ex.Message}");
        }

        lock (_gate)
        {
            _cachedSnapshot = snapshot.Copy();
        }

        return snapshot;
    }

    public async Task<SpotifyTrackInfo?> GetTrackAsync(string trackId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(trackId))
            return null;

        var creds = _credentialsProvider();
        return await ExecuteWithAuthRetryAsync(
            creds,
            forceRefresh: false,
            async (token, ct) =>
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.spotify.com/v1/tracks/{Uri.EscapeDataString(trackId.Trim())}");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                req.Headers.Accept.ParseAdd("application/json");

                using var res = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
                if (res.StatusCode == HttpStatusCode.Unauthorized)
                    throw new SpotifyApiException("Spotify access token expired.", "token_expired", 401, requiresTokenRefresh: true);
                if (res.StatusCode == HttpStatusCode.NotFound)
                    return null;

                var payload = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!res.IsSuccessStatusCode)
                    throw CreateApiError(res.StatusCode, payload, "Failed to look up Spotify track metadata.");

                using var doc = JsonDocument.Parse(payload);
                return ParseTrackInfo(doc.RootElement, trackId.Trim());
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<SpotifyQueueResult> AddToQueueAsync(SpotifyQueueRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var parsed = await SpotifyTrackUrlParser
            .ParseAsync(request.TrackOrUrl, request.ResolveShortLinks, _shortLinkResolver, cancellationToken)
            .ConfigureAwait(false);

        if (!parsed.Found)
            return SpotifyQueueResult.Fail(parsed.Error, "invalid_url");

        var creds = _credentialsProvider();
        if (!creds.HasClientCredentials)
            return SpotifyQueueResult.Fail("Spotify client ID and secret are not configured.", "not_configured", parsed.TrackId, parsed.TrackUri, parsed.Url);

        if (string.IsNullOrWhiteSpace(creds.RefreshToken))
            return SpotifyQueueResult.Fail("Spotify is not authorized. Connect Spotify in Settings first.", "auth_required", parsed.TrackId, parsed.TrackUri, parsed.Url);

        if (!string.IsNullOrWhiteSpace(creds.Scope) && !SpotifyOAuth.HasScope(creds.Scope, SpotifyOAuth.ModifyPlaybackScope))
        {
            return SpotifyQueueResult.Fail(
                "Spotify account needs reauthorization with 'user-modify-playback-state' to queue tracks.",
                "missing_scope",
                parsed.TrackId,
                parsed.TrackUri,
                parsed.Url);
        }

        SpotifyTrackInfo? metadata = null;
        if (request.ValidateTrackMetadata || request.MaxDurationSeconds > 0 || request.BlockExplicit)
        {
            try
            {
                metadata = await GetTrackAsync(parsed.TrackId, cancellationToken).ConfigureAwait(false);
                if (metadata is null)
                    return SpotifyQueueResult.Fail("Spotify track was not found.", "not_found", parsed.TrackId, parsed.TrackUri, parsed.Url);

                if (request.MaxDurationSeconds > 0 && metadata.DurationSeconds > request.MaxDurationSeconds)
                {
                    return SpotifyQueueResult.Fail(
                        $"Track '{metadata.Title}' ({metadata.DurationSeconds}s) exceeds the maximum duration of {request.MaxDurationSeconds}s.",
                        "too_long",
                        metadata.Id,
                        metadata.Uri,
                        metadata.Url,
                        metadata.Title,
                        metadata.Artist,
                        metadata.DurationSeconds);
                }

                if (request.BlockExplicit && metadata.IsExplicit)
                {
                    return SpotifyQueueResult.Fail(
                        $"Track '{metadata.Title}' is marked explicit and explicit tracks are blocked.",
                        "explicit_blocked",
                        metadata.Id,
                        metadata.Uri,
                        metadata.Url,
                        metadata.Title,
                        metadata.Artist,
                        metadata.DurationSeconds);
                }
            }
            catch (SpotifyApiException ex)
            {
                return SpotifyQueueResult.Fail(ex.Message, ex.ErrorCode, parsed.TrackId, parsed.TrackUri, parsed.Url);
            }
            catch (Exception ex)
            {
                return SpotifyQueueResult.Fail($"Failed to validate Spotify track: {ex.Message}", "api_error", parsed.TrackId, parsed.TrackUri, parsed.Url);
            }
        }

        var effectiveDeviceId = !string.IsNullOrWhiteSpace(request.DeviceId)
            ? request.DeviceId.Trim()
            : creds.DefaultDeviceId?.Trim();

        try
        {
            await ExecuteWithAuthRetryAsync(
                creds,
                forceRefresh: false,
                async (token, ct) =>
                {
                    var endpoint = $"https://api.spotify.com/v1/me/player/queue?uri={Uri.EscapeDataString(parsed.TrackUri)}";
                    if (!string.IsNullOrWhiteSpace(effectiveDeviceId))
                        endpoint += $"&device_id={Uri.EscapeDataString(effectiveDeviceId)}";

                    using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    req.Headers.Accept.ParseAdd("application/json");

                    using var res = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
                    if (res.StatusCode == HttpStatusCode.Unauthorized)
                        throw new SpotifyApiException("Spotify access token expired.", "token_expired", 401, requiresTokenRefresh: true);

                    if (res.IsSuccessStatusCode)
                        return true;

                    var payload = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    throw CreateApiError(res.StatusCode, payload, "Failed to queue Spotify track.");
                },
                cancellationToken).ConfigureAwait(false);

            return SpotifyQueueResult.Ok(
                parsed.TrackId,
                parsed.TrackUri,
                parsed.Url,
                metadata?.Title ?? string.Empty,
                metadata?.Artist ?? string.Empty,
                metadata?.DurationSeconds ?? 0);
        }
        catch (SpotifyApiException ex)
        {
            return SpotifyQueueResult.Fail(
                ex.Message,
                ex.ErrorCode,
                parsed.TrackId,
                parsed.TrackUri,
                parsed.Url,
                metadata?.Title ?? string.Empty,
                metadata?.Artist ?? string.Empty,
                metadata?.DurationSeconds ?? 0);
        }
        catch (Exception ex)
        {
            return SpotifyQueueResult.Fail(
                $"Spotify queue request failed: {ex.Message}",
                "api_error",
                parsed.TrackId,
                parsed.TrackUri,
                parsed.Url,
                metadata?.Title ?? string.Empty,
                metadata?.Artist ?? string.Empty,
                metadata?.DurationSeconds ?? 0);
        }
    }

    public async Task<IReadOnlyList<SpotifyDeviceInfo>> GetDevicesAsync(CancellationToken cancellationToken = default)
    {
        var creds = _credentialsProvider();
        return await ExecuteWithAuthRetryAsync(
            creds,
            forceRefresh: false,
            async (token, ct) =>
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.spotify.com/v1/me/player/devices");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                req.Headers.Accept.ParseAdd("application/json");

                using var res = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
                if (res.StatusCode == HttpStatusCode.Unauthorized)
                    throw new SpotifyApiException("Spotify access token expired.", "token_expired", 401, requiresTokenRefresh: true);

                var payload = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!res.IsSuccessStatusCode)
                    throw CreateApiError(res.StatusCode, payload, "Failed to fetch Spotify devices.");

                var devices = new List<SpotifyDeviceInfo>();
                using var doc = JsonDocument.Parse(payload);
                if (doc.RootElement.TryGetProperty("devices", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in arr.EnumerateArray())
                    {
                        if (el.ValueKind != JsonValueKind.Object)
                            continue;

                        var id = el.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? string.Empty : string.Empty;
                        var name = el.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? string.Empty : string.Empty;
                        var type = el.TryGetProperty("type", out var typeEl) ? typeEl.GetString() ?? string.Empty : string.Empty;
                        var isActive = el.TryGetProperty("is_active", out var actEl) && actEl.ValueKind == JsonValueKind.True;
                        var isRestricted = el.TryGetProperty("is_restricted", out var resEl) && resEl.ValueKind == JsonValueKind.True;
                        int? volume = el.TryGetProperty("volume_percent", out var volEl) && volEl.TryGetInt32(out var v) ? v : null;
                        devices.Add(new SpotifyDeviceInfo(id, name, type, isActive, isRestricted, volume));
                    }
                }
                return (IReadOnlyList<SpotifyDeviceInfo>)devices;
            },
            cancellationToken).ConfigureAwait(false);
    }

    public Task<SpotifyActionResult> PauseAsync(string? deviceId = null, CancellationToken cancellationToken = default)
        => SendPlaybackCommandAsync(HttpMethod.Put, "https://api.spotify.com/v1/me/player/pause", deviceId, "Playback paused.", cancellationToken);

    public Task<SpotifyActionResult> ResumeAsync(string? deviceId = null, CancellationToken cancellationToken = default)
        => SendPlaybackCommandAsync(HttpMethod.Put, "https://api.spotify.com/v1/me/player/play", deviceId, "Playback resumed.", cancellationToken);

    public Task<SpotifyActionResult> SkipNextAsync(string? deviceId = null, CancellationToken cancellationToken = default)
        => SendPlaybackCommandAsync(HttpMethod.Post, "https://api.spotify.com/v1/me/player/next", deviceId, "Skipped to next track.", cancellationToken);

    private async Task<SpotifyActionResult> SendPlaybackCommandAsync(
        HttpMethod method,
        string baseUrl,
        string? deviceId,
        string successMessage,
        CancellationToken cancellationToken)
    {
        var creds = _credentialsProvider();
        if (!creds.HasClientCredentials)
            return SpotifyActionResult.Fail("Spotify client ID and secret are not configured.", "not_configured");
        if (string.IsNullOrWhiteSpace(creds.RefreshToken))
            return SpotifyActionResult.Fail("Spotify is not authorized.", "auth_required");

        var effectiveDeviceId = !string.IsNullOrWhiteSpace(deviceId)
            ? deviceId.Trim()
            : creds.DefaultDeviceId?.Trim();

        var endpoint = string.IsNullOrWhiteSpace(effectiveDeviceId)
            ? baseUrl
            : $"{baseUrl}?device_id={Uri.EscapeDataString(effectiveDeviceId)}";

        try
        {
            await ExecuteWithAuthRetryAsync(
                creds,
                forceRefresh: false,
                async (token, ct) =>
                {
                    using var req = new HttpRequestMessage(method, endpoint);
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    using var res = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
                    if (res.StatusCode == HttpStatusCode.Unauthorized)
                        throw new SpotifyApiException("Spotify access token expired.", "token_expired", 401, requiresTokenRefresh: true);
                    if (res.IsSuccessStatusCode)
                        return true;

                    var payload = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    throw CreateApiError(res.StatusCode, payload, "Spotify playback command failed.");
                },
                cancellationToken).ConfigureAwait(false);

            return SpotifyActionResult.Ok(successMessage);
        }
        catch (SpotifyApiException ex)
        {
            return SpotifyActionResult.Fail(ex.Message, ex.ErrorCode);
        }
        catch (Exception ex)
        {
            return SpotifyActionResult.Fail($"Spotify playback command failed: {ex.Message}");
        }
    }

    private async Task<T> ExecuteWithAuthRetryAsync<T>(
        SpotifyCredentialsSnapshot creds,
        bool forceRefresh,
        Func<string, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        var token = await EnsureAccessTokenAsync(creds, forceRefresh, cancellationToken).ConfigureAwait(false);
        try
        {
            return await operation(token, cancellationToken).ConfigureAwait(false);
        }
        catch (SpotifyApiException ex) when (ex.RequiresTokenRefresh)
        {
            var refreshedToken = await EnsureAccessTokenAsync(creds, forceRefresh: true, cancellationToken).ConfigureAwait(false);
            return await operation(refreshedToken, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<string> EnsureAccessTokenAsync(
        SpotifyCredentialsSnapshot creds,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        if (!creds.HasClientCredentials)
            throw new SpotifyApiException("Spotify client ID and secret must be configured first.", "not_configured");

        if (string.IsNullOrWhiteSpace(creds.RefreshToken))
            throw new SpotifyApiException("Spotify refresh token is missing. Authorize Spotify in Settings.", "auth_required", requiresAuth: true);

        lock (_gate)
        {
            if (!forceRefresh && _auth is { } auth && auth.ExpiresAtUtc > DateTime.UtcNow.AddSeconds(30))
                return auth.AccessToken;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://accounts.spotify.com/api/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = creds.RefreshToken.Trim()
            })
        };

        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{creds.ClientId!.Trim()}:{creds.ClientSecret!.Trim()}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            if (IsInvalidGrantResponse(payload))
            {
                ResetAuthorization(clearCachedSnapshot: true);
                throw new SpotifyApiException("Spotify refresh token has been revoked. Please reauthorize Spotify.", "auth_required", (int)response.StatusCode, requiresAuth: true);
            }

            throw new SpotifyApiException($"Spotify token refresh failed ({(int)response.StatusCode}). {Trim(payload)}", "auth_error", (int)response.StatusCode);
        }

        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        if (!root.TryGetProperty("access_token", out var tokenElement))
            throw new SpotifyApiException("Spotify token refresh response did not include an access_token field.", "auth_error");

        var accessToken = tokenElement.GetString();
        if (string.IsNullOrWhiteSpace(accessToken))
            throw new SpotifyApiException("Spotify token refresh returned an empty token.", "auth_error");

        string? returnedScope = root.TryGetProperty("scope", out var scopeEl) ? scopeEl.GetString() : creds.Scope;
        if (root.TryGetProperty("refresh_token", out var refreshEl))
        {
            var refreshed = refreshEl.GetString()?.Trim();
            if (!string.IsNullOrWhiteSpace(refreshed) && !string.Equals(refreshed, creds.RefreshToken.Trim(), StringComparison.Ordinal))
                _persistToken?.Invoke(refreshed, returnedScope);
        }

        var expiresIn = root.TryGetProperty("expires_in", out var expiresEl) && expiresEl.TryGetInt32(out var seconds) && seconds > 0
            ? seconds
            : 3600;

        var expiresAt = DateTime.UtcNow.AddSeconds(Math.Max(60, expiresIn - 60));
        lock (_gate)
        {
            _auth = new SpotifyAuthState(accessToken, expiresAt, returnedScope);
        }

        return accessToken;
    }

    private async Task<SpotifyTrackSnapshot> FetchNowPlayingAsync(string accessToken, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.spotify.com/v1/me/player/currently-playing?additional_types=track,episode");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        request.Headers.Accept.ParseAdd("application/json");

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NoContent)
            return SpotifyTrackSnapshot.CreateIdle();
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new SpotifyApiException("Spotify access token expired.", "token_expired", 401, requiresTokenRefresh: true);

        var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw CreateApiError(response.StatusCode, payload, "Spotify currently-playing request failed.");

        if (string.IsNullOrWhiteSpace(payload))
            return SpotifyTrackSnapshot.CreateIdle();

        using var document = JsonDocument.Parse(payload);
        return SpotifyTrackSnapshot.FromSpotifyPayload(document.RootElement);
    }

    private static SpotifyTrackInfo ParseTrackInfo(JsonElement root, string fallbackId)
    {
        var id = root.TryGetProperty("id", out var idEl) && !string.IsNullOrWhiteSpace(idEl.GetString())
            ? idEl.GetString()!.Trim()
            : fallbackId;
        var uri = root.TryGetProperty("uri", out var uriEl) && !string.IsNullOrWhiteSpace(uriEl.GetString())
            ? uriEl.GetString()!.Trim()
            : $"spotify:track:{id}";
        var title = root.TryGetProperty("name", out var nameEl) ? nameEl.GetString()?.Trim() ?? string.Empty : string.Empty;
        var artist = SpotifyTrackSnapshot.ExtractArtists(root) ?? string.Empty;
        var durationMs = root.TryGetProperty("duration_ms", out var durEl) && durEl.TryGetInt32(out var d) ? d : 0;
        var isExplicit = root.TryGetProperty("explicit", out var expEl) && expEl.ValueKind == JsonValueKind.True;
        var isPlayable = !root.TryGetProperty("is_playable", out var playEl) || playEl.ValueKind != JsonValueKind.False;

        string? album = null;
        string? artwork = null;
        if (root.TryGetProperty("album", out var albumEl) && albumEl.ValueKind == JsonValueKind.Object)
        {
            if (albumEl.TryGetProperty("name", out var albumName))
                album = albumName.GetString()?.Trim();
            if (albumEl.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array)
                artwork = SpotifyTrackSnapshot.SelectBestImageUrl(images);
        }

        return new SpotifyTrackInfo(
            id,
            uri,
            $"https://open.spotify.com/track/{id}",
            title,
            artist,
            album,
            artwork,
            durationMs,
            isExplicit,
            isPlayable);
    }

    private static SpotifyApiException CreateApiError(HttpStatusCode statusCode, string payload, string fallbackMessage)
    {
        var code = (int)statusCode;
        var apiMessage = ExtractSpotifyErrorMessage(payload, out var reason);

        if (statusCode == HttpStatusCode.TooManyRequests)
            return new SpotifyApiException(apiMessage ?? "Spotify rate limit exceeded. Try again shortly.", "rate_limited", code);

        if (statusCode == HttpStatusCode.NotFound
            && (string.Equals(reason, "NO_ACTIVE_DEVICE", StringComparison.OrdinalIgnoreCase)
                || (apiMessage?.Contains("No active device", StringComparison.OrdinalIgnoreCase) ?? false)))
        {
            return new SpotifyApiException(
                "No active Spotify playback device found. Start playing Spotify on a device first.",
                "no_active_device",
                code);
        }

        if (statusCode == HttpStatusCode.Forbidden)
        {
            if (string.Equals(reason, "PREMIUM_REQUIRED", StringComparison.OrdinalIgnoreCase)
                || (apiMessage?.Contains("Premium", StringComparison.OrdinalIgnoreCase) ?? false))
            {
                return new SpotifyApiException("Spotify Premium is required to queue tracks or control playback.", "premium_required", code);
            }

            if (apiMessage?.Contains("scope", StringComparison.OrdinalIgnoreCase) ?? false)
            {
                return new SpotifyApiException(
                    "Spotify token is missing required playback permissions ('user-modify-playback-state'). Please reauthorize Spotify.",
                    "missing_scope",
                    code,
                    requiresAuth: true);
            }
        }

        var message = !string.IsNullOrWhiteSpace(apiMessage)
            ? $"Spotify API error ({code}): {apiMessage}"
            : $"{fallbackMessage} ({code}). {Trim(payload)}";

        return new SpotifyApiException(message, "api_error", code);
    }

    private static string? ExtractSpotifyErrorMessage(string? payload, out string? reason)
    {
        reason = null;
        if (string.IsNullOrWhiteSpace(payload))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.TryGetProperty("error", out var err))
            {
                if (err.ValueKind == JsonValueKind.Object)
                {
                    if (err.TryGetProperty("reason", out var reasonEl))
                        reason = reasonEl.GetString();
                    if (err.TryGetProperty("message", out var msgEl))
                        return msgEl.GetString();
                }
                else if (err.ValueKind == JsonValueKind.String)
                {
                    return err.GetString();
                }
            }
        }
        catch
        {
            // Ignore JSON errors.
        }

        return null;
    }

    private static bool IsInvalidGrantResponse(string? payload)
        => !string.IsNullOrWhiteSpace(payload)
           && payload.Contains("invalid_grant", StringComparison.OrdinalIgnoreCase);

    private SpotifyTrackSnapshot? GetOverrideIfActive()
    {
        lock (_gate)
        {
            if (_manualOverride is not { } entry)
                return null;

            if (entry.ExpiresUtc <= DateTime.UtcNow)
            {
                _manualOverride = null;
                return null;
            }

            return entry.Snapshot.Copy();
        }
    }

    private bool TryGetCached(TimeSpan freshnessWindow, out SpotifyTrackSnapshot snapshot)
    {
        lock (_gate)
        {
            if (_cachedSnapshot is { } cached && DateTime.UtcNow - cached.FetchedUtc <= freshnessWindow)
            {
                snapshot = cached.Copy();
                return true;
            }
        }

        snapshot = null!;
        return false;
    }

    private static HttpClient CreateHttpClient(HttpMessageHandler? handler)
    {
        var client = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        client.Timeout = TimeSpan.FromSeconds(12);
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
