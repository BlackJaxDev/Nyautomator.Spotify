using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Nyautomator.Spotify;

namespace NyautomatorUI.Server.Automation;

/// <summary>
/// Parses a Spotify track URL/URI (or a raw message containing one) and queues it on the
/// active Spotify playback device via <c>POST /v1/me/player/queue</c>.
/// </summary>
[AutomationOutputs(
    "out",
    "success",
    "trackid",
    "trackuri",
    "url",
    "title",
    "artist",
    "durationseconds",
    "error",
    "errorcode"
)]
public sealed class SpotifyAddToQueueReaction : ReactionType, IHasOutputs, IAsyncReaction
{
    public override string Id => "Spotify.Playback.AddToQueue";
    public override string DisplayName => "Spotify: Add Track to Queue";
    public override string Description =>
        "Queues a Spotify track (accepts a track URL, URI, ID, or a redeem message containing a Spotify track link) to play next on Spotify.";

    [Description("Spotify track URL, spotify:track URI, track ID, or a freeform redeem message containing a Spotify track link.")]
    public string TrackOrUrl { get; set; } = string.Empty;

    [Description("Optional Spotify device ID override. Leave empty to queue on the currently active Spotify device.")]
    public string DeviceId { get; set; } = string.Empty;

    [Description("Maximum allowed track duration in seconds. Set to 0 to disable the duration limit.")]
    public int MaxDurationSeconds { get; set; } = 600;

    [Description("Reject tracks marked as explicit on Spotify.")]
    public bool BlockExplicit { get; set; }

    [Description("Fetch track metadata before queuing so Title, Artist, and DurationSeconds outputs are populated and guardrails enforced.")]
    public bool ValidateTrackMetadata { get; set; } = true;

    [Description("Resolve spotify.link / spoti.fi short links automatically.")]
    public bool ResolveShortLinks { get; set; } = true;

    public IDictionary<string, object?> Outputs { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

    public override void Execute() => ExecuteAsync().GetAwaiter().GetResult();

    public async Task ExecuteAsync()
    {
        SetDefaults();

        var handler = SpotifyAutomationHost.AddToQueue;
        if (handler is null)
        {
            Outputs["Error"] = "Spotify module is not loaded.";
            Outputs["ErrorCode"] = "module_not_loaded";
            return;
        }

        var result = await handler(
            new SpotifyQueueRequest(
                TrackOrUrl: TrackOrUrl ?? string.Empty,
                DeviceId: string.IsNullOrWhiteSpace(DeviceId) ? null : DeviceId.Trim(),
                MaxDurationSeconds: Math.Max(0, MaxDurationSeconds),
                BlockExplicit: BlockExplicit,
                ValidateTrackMetadata: ValidateTrackMetadata,
                ResolveShortLinks: ResolveShortLinks),
            CancellationToken.None).ConfigureAwait(false);

        Outputs["Success"] = result.Success;
        Outputs["TrackId"] = result.TrackId;
        Outputs["TrackUri"] = result.TrackUri;
        Outputs["Url"] = result.Url;
        Outputs["Title"] = result.Title;
        Outputs["Artist"] = result.Artist;
        Outputs["DurationSeconds"] = result.DurationSeconds;
        Outputs["Error"] = result.Error;
        Outputs["ErrorCode"] = result.ErrorCode;
        Outputs["out"] = result.Success
            ? (!string.IsNullOrWhiteSpace(result.Title)
                ? (string.IsNullOrWhiteSpace(result.Artist) ? result.Title : $"{result.Title} - {result.Artist}")
                : result.TrackUri)
            : result.Error;
    }

    public override Type? GetOutputType(string? outputHandle)
    {
        var handle = AutomationValueHelper.NormalizeValueHandle(outputHandle).ToLowerInvariant();
        return handle switch
        {
            "success" => ResolveOutputTypeToken("boolean", fallbackToObject: false),
            "durationseconds" => ResolveOutputTypeToken("int32", fallbackToObject: false),
            _ => ResolveOutputTypeToken("string", fallbackToObject: false)
        };
    }

    private void SetDefaults()
    {
        Outputs.Clear();
        Outputs["out"] = string.Empty;
        Outputs["Success"] = false;
        Outputs["TrackId"] = string.Empty;
        Outputs["TrackUri"] = string.Empty;
        Outputs["Url"] = string.Empty;
        Outputs["Title"] = string.Empty;
        Outputs["Artist"] = string.Empty;
        Outputs["DurationSeconds"] = 0;
        Outputs["Error"] = string.Empty;
        Outputs["ErrorCode"] = string.Empty;
    }
}
