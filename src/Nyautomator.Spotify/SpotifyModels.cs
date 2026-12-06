using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Nyautomator.Spotify;

public sealed record SpotifyCredentialsSnapshot(
    string? ClientId,
    string? ClientSecret,
    string? RefreshToken,
    string? Scope = null,
    int PollSeconds = 6,
    string? DefaultDeviceId = null)
{
    public bool HasClientCredentials =>
        !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);
}

public sealed record SpotifyTrackInfo(
    string Id,
    string Uri,
    string Url,
    string Title,
    string Artist,
    string? Album,
    string? ArtworkUrl,
    int DurationMs,
    bool IsExplicit,
    bool IsPlayable = true)
{
    public int DurationSeconds => (int)Math.Round(DurationMs / 1000.0);
}

public sealed record SpotifyDeviceInfo(
    string Id,
    string Name,
    string Type,
    bool IsActive,
    bool IsRestricted,
    int? VolumePercent);

public sealed record SpotifyQueueRequest(
    string TrackOrUrl,
    string? DeviceId = null,
    int MaxDurationSeconds = 0,
    bool BlockExplicit = false,
    bool ValidateTrackMetadata = true,
    bool ResolveShortLinks = true);

public sealed record SpotifyQueueResult(
    bool Success,
    string TrackId,
    string TrackUri,
    string Url,
    string Title,
    string Artist,
    int DurationSeconds,
    string Error,
    string ErrorCode)
{
    public static SpotifyQueueResult Fail(string error, string errorCode, string trackId = "", string trackUri = "", string url = "", string title = "", string artist = "", int durationSeconds = 0)
        => new(false, trackId, trackUri, url, title, artist, durationSeconds, error, errorCode);

    public static SpotifyQueueResult Ok(string trackId, string trackUri, string url, string title, string artist, int durationSeconds)
        => new(true, trackId, trackUri, url, title, artist, durationSeconds, string.Empty, string.Empty);
}

public sealed record SpotifyActionResult(
    bool Success,
    string Message,
    string ErrorCode = "")
{
    public static SpotifyActionResult Ok(string message = "") => new(true, message);
    public static SpotifyActionResult Fail(string message, string errorCode = "api_error") => new(false, message, errorCode);
}

public sealed record SpotifyTrackSnapshot
{
    public bool IsConfigured { get; init; }
    public bool HasError { get; init; }
    public string? Error { get; init; }
    public bool RequiresAuth { get; init; }
    public bool IsPlaying { get; init; }
    public bool IsPaused { get; init; }
    public string? TrackId { get; init; }
    public string? TrackUri { get; init; }
    public string? Title { get; init; }
    public string? Artist { get; init; }
    public string? Album { get; init; }
    public string? ArtworkUrl { get; init; }
    public int? DurationMs { get; init; }
    public int? ProgressMs { get; init; }
    public string? DeviceName { get; init; }
    public string? Context { get; init; }
    public bool IsMock { get; init; }
    public DateTime FetchedUtc { get; init; } = DateTime.UtcNow;
    public string Status => HasError ? "error" : !IsConfigured ? "unconfigured" : IsPlaying ? "playing" : IsPaused ? "paused" : "idle";

    public SpotifyTrackSnapshot Copy() => this with { };

    public static SpotifyTrackSnapshot CreateError(string message, bool requiresAuth = false) => new()
    {
        HasError = true,
        Error = message,
        RequiresAuth = requiresAuth,
        IsConfigured = false,
        FetchedUtc = DateTime.UtcNow
    };

    public static SpotifyTrackSnapshot CreateUnconfigured(string message) => new()
    {
        HasError = true,
        Error = message,
        IsConfigured = false,
        FetchedUtc = DateTime.UtcNow
    };

    public static SpotifyTrackSnapshot CreateIdle() => new()
    {
        IsConfigured = true,
        HasError = false,
        IsPlaying = false,
        IsPaused = false,
        FetchedUtc = DateTime.UtcNow
    };

    public static SpotifyTrackSnapshot FromSpotifyPayload(JsonElement root)
    {
        var now = DateTime.UtcNow;
        if (!root.TryGetProperty("item", out var item) || item.ValueKind != JsonValueKind.Object)
            return CreateIdle() with { FetchedUtc = now };

        var isPlaying = root.TryGetProperty("is_playing", out var playingElement) && playingElement.ValueKind == JsonValueKind.True;
        int? progressMs = null;
        if (root.TryGetProperty("progress_ms", out var progressElement) && progressElement.TryGetInt32(out var progressValue))
            progressMs = progressValue;

        string? trackId = item.TryGetProperty("id", out var idEl) ? idEl.GetString()?.Trim() : null;
        string? trackUri = item.TryGetProperty("uri", out var uriEl) ? uriEl.GetString()?.Trim() : null;
        string? title = item.TryGetProperty("name", out var nameElement) ? nameElement.GetString()?.Trim() : null;
        int? durationMs = null;
        if (item.TryGetProperty("duration_ms", out var durationElement) && durationElement.TryGetInt32(out var durationValue))
            durationMs = durationValue;

        var artist = ExtractArtists(item);
        string? album = null;
        if (item.TryGetProperty("album", out var albumElement) && albumElement.ValueKind == JsonValueKind.Object)
        {
            if (albumElement.TryGetProperty("name", out var albumNameElement))
            {
                var albumName = albumNameElement.GetString();
                if (!string.IsNullOrWhiteSpace(albumName))
                    album = albumName.Trim();
            }
        }
        else if (item.TryGetProperty("show", out var showElementAlt)
            && showElementAlt.ValueKind == JsonValueKind.Object
            && showElementAlt.TryGetProperty("name", out var showNameAlt))
        {
            var name = showNameAlt.GetString();
            if (!string.IsNullOrWhiteSpace(name))
                album = name.Trim();
        }

        string? artwork = null;
        if (item.TryGetProperty("album", out var albumForArt)
            && albumForArt.ValueKind == JsonValueKind.Object
            && albumForArt.TryGetProperty("images", out var imagesElement)
            && imagesElement.ValueKind == JsonValueKind.Array)
        {
            artwork = SelectBestImageUrl(imagesElement);
        }
        else if (item.TryGetProperty("images", out var fallbackImages) && fallbackImages.ValueKind == JsonValueKind.Array)
        {
            artwork = SelectBestImageUrl(fallbackImages);
        }

        string? deviceName = null;
        if (root.TryGetProperty("device", out var deviceElement)
            && deviceElement.ValueKind == JsonValueKind.Object
            && deviceElement.TryGetProperty("name", out var deviceNameElement))
        {
            var device = deviceNameElement.GetString();
            if (!string.IsNullOrWhiteSpace(device))
                deviceName = device.Trim();
        }

        string? context = null;
        if (root.TryGetProperty("context", out var contextElement)
            && contextElement.ValueKind == JsonValueKind.Object
            && contextElement.TryGetProperty("type", out var typeElement))
        {
            var type = typeElement.GetString();
            if (!string.IsNullOrWhiteSpace(type))
                context = type.Trim();
        }

        var isPaused = !isPlaying && progressMs.HasValue && durationMs.HasValue && progressMs.Value > 0 && durationMs.Value > 0 && progressMs.Value < durationMs.Value;

        return new SpotifyTrackSnapshot
        {
            IsConfigured = true,
            HasError = false,
            IsPlaying = isPlaying,
            IsPaused = isPaused,
            TrackId = string.IsNullOrWhiteSpace(trackId) ? null : trackId,
            TrackUri = string.IsNullOrWhiteSpace(trackUri) ? null : trackUri,
            Title = string.IsNullOrWhiteSpace(title) ? null : title,
            Artist = string.IsNullOrWhiteSpace(artist) ? null : artist,
            Album = string.IsNullOrWhiteSpace(album) ? null : album,
            ArtworkUrl = string.IsNullOrWhiteSpace(artwork) ? null : artwork,
            DurationMs = durationMs,
            ProgressMs = progressMs,
            DeviceName = string.IsNullOrWhiteSpace(deviceName) ? null : deviceName,
            Context = string.IsNullOrWhiteSpace(context) ? null : context,
            FetchedUtc = now
        };
    }

    internal static string? ExtractArtists(JsonElement item)
    {
        if (item.TryGetProperty("artists", out var artistsElement) && artistsElement.ValueKind == JsonValueKind.Array)
        {
            var names = new List<string>();
            foreach (var artistEl in artistsElement.EnumerateArray())
            {
                if (artistEl.ValueKind == JsonValueKind.Object && artistEl.TryGetProperty("name", out var artistName))
                {
                    var name = artistName.GetString();
                    if (!string.IsNullOrWhiteSpace(name))
                        names.Add(name.Trim());
                }
            }

            if (names.Count > 0)
                return string.Join(", ", names);
        }
        else if (item.TryGetProperty("show", out var showElement) && showElement.ValueKind == JsonValueKind.Object)
        {
            if (showElement.TryGetProperty("publisher", out var publisherElement))
            {
                var publisher = publisherElement.GetString();
                if (!string.IsNullOrWhiteSpace(publisher))
                    return publisher.Trim();
            }

            if (showElement.TryGetProperty("name", out var showNameElement))
            {
                var showName = showNameElement.GetString();
                if (!string.IsNullOrWhiteSpace(showName))
                    return showName.Trim();
            }
        }

        return null;
    }

    internal static string? SelectBestImageUrl(JsonElement images)
    {
        string? best = null;
        var bestWidth = -1;
        foreach (var image in images.EnumerateArray())
        {
            if (image.ValueKind != JsonValueKind.Object || !image.TryGetProperty("url", out var urlElement))
                continue;

            var url = urlElement.GetString();
            if (string.IsNullOrWhiteSpace(url))
                continue;

            var width = image.TryGetProperty("width", out var widthElement) && widthElement.TryGetInt32(out var w) ? w : 0;
            if (best is null || width > bestWidth)
            {
                best = url;
                bestWidth = width;
            }
        }

        return best;
    }
}

public sealed class SpotifyApiException : Exception
{
    public bool RequiresTokenRefresh { get; }
    public bool RequiresAuth { get; }
    public string ErrorCode { get; }
    public int StatusCode { get; }

    public SpotifyApiException(
        string message,
        string errorCode = "api_error",
        int statusCode = 0,
        bool requiresTokenRefresh = false,
        bool requiresAuth = false,
        Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
        StatusCode = statusCode;
        RequiresTokenRefresh = requiresTokenRefresh;
        RequiresAuth = requiresAuth;
    }
}
