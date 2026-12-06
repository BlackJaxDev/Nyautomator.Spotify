using System;
using System.Threading;
using Nyautomator.Spotify;

namespace NyautomatorUI.Server.Automation;

[AutomationOutputs("out", "isplaying", "ispaused", "title", "artist", "album", "trackid", "devicename", "status")]
public sealed class SpotifyNowPlayingValueNode : ValueNodeType
{
    public override string Id => "Value.Spotify.NowPlaying";
    public override string DisplayName => "Spotify: Now Playing";
    public override string Description => "Reads the currently playing Spotify track title, artist, album, and playback status.";

    public override object? ComputeValue(string? outputHandle)
    {
        var normalized = AutomationValueHelper.NormalizeValueHandle(outputHandle).ToLowerInvariant();
        var provider = SpotifyAutomationHost.GetNowPlaying;
        var snapshot = provider is null
            ? SpotifyTrackSnapshot.CreateError("Spotify module is not loaded.")
            : provider(false, CancellationToken.None).GetAwaiter().GetResult();

        var summary = string.IsNullOrWhiteSpace(snapshot.Title)
            ? string.Empty
            : string.IsNullOrWhiteSpace(snapshot.Artist)
                ? snapshot.Title
                : $"{snapshot.Title} - {snapshot.Artist}";

        return normalized switch
        {
            "isplaying" => snapshot.IsPlaying,
            "ispaused" => snapshot.IsPaused,
            "title" => snapshot.Title ?? string.Empty,
            "artist" => snapshot.Artist ?? string.Empty,
            "album" => snapshot.Album ?? string.Empty,
            "trackid" => snapshot.TrackId ?? string.Empty,
            "devicename" => snapshot.DeviceName ?? string.Empty,
            "status" => snapshot.Status,
            _ => summary
        };
    }

    public override Type? GetOutputType(string? outputHandle)
    {
        var normalized = AutomationValueHelper.NormalizeValueHandle(outputHandle).ToLowerInvariant();
        return normalized is "isplaying" or "ispaused"
            ? ResolveOutputTypeToken("boolean", fallbackToObject: false)
            : ResolveOutputTypeToken("string", fallbackToObject: false);
    }
}
