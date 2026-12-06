using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Nyautomator.Spotify;

namespace NyautomatorUI.Server.Automation;

public abstract class SpotifyPlaybackCommandReactionBase : ReactionType, IHasOutputs, IAsyncReaction
{
    [Description("Optional Spotify device ID override. Leave blank to target the currently active device.")]
    public string DeviceId { get; set; } = string.Empty;

    public IDictionary<string, object?> Outputs { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

    public override void Execute() => ExecuteAsync().GetAwaiter().GetResult();

    protected abstract Func<string?, CancellationToken, Task<SpotifyActionResult>>? ResolveHandler();

    public async Task ExecuteAsync()
    {
        Outputs.Clear();
        Outputs["Success"] = false;
        Outputs["Message"] = string.Empty;
        Outputs["Error"] = string.Empty;
        Outputs["ErrorCode"] = string.Empty;

        var handler = ResolveHandler();
        if (handler is null)
        {
            Outputs["Error"] = "Spotify module is not loaded.";
            Outputs["ErrorCode"] = "module_not_loaded";
            return;
        }

        var result = await handler(
            string.IsNullOrWhiteSpace(DeviceId) ? null : DeviceId.Trim(),
            CancellationToken.None).ConfigureAwait(false);

        Outputs["Success"] = result.Success;
        Outputs["Message"] = result.Message;
        Outputs["Error"] = result.Success ? string.Empty : result.Message;
        Outputs["ErrorCode"] = result.ErrorCode;
    }

    public override Type? GetOutputType(string? outputHandle)
    {
        var handle = AutomationValueHelper.NormalizeValueHandle(outputHandle).ToLowerInvariant();
        return handle == "success"
            ? ResolveOutputTypeToken("boolean", fallbackToObject: false)
            : ResolveOutputTypeToken("string", fallbackToObject: false);
    }
}

[AutomationOutputs("success", "message", "error", "errorcode")]
public sealed class SpotifyPausePlaybackReaction : SpotifyPlaybackCommandReactionBase
{
    public override string Id => "Spotify.Playback.Pause";
    public override string DisplayName => "Spotify: Pause Playback";
    public override string Description => "Pauses playback on the active Spotify device.";

    protected override Func<string?, CancellationToken, Task<SpotifyActionResult>>? ResolveHandler()
        => SpotifyAutomationHost.Pause;
}

[AutomationOutputs("success", "message", "error", "errorcode")]
public sealed class SpotifyResumePlaybackReaction : SpotifyPlaybackCommandReactionBase
{
    public override string Id => "Spotify.Playback.Resume";
    public override string DisplayName => "Spotify: Resume Playback";
    public override string Description => "Resumes playback on the active Spotify device.";

    protected override Func<string?, CancellationToken, Task<SpotifyActionResult>>? ResolveHandler()
        => SpotifyAutomationHost.Resume;
}

[AutomationOutputs("success", "message", "error", "errorcode")]
public sealed class SpotifySkipNextReaction : SpotifyPlaybackCommandReactionBase
{
    public override string Id => "Spotify.Playback.SkipNext";
    public override string DisplayName => "Spotify: Skip to Next Track";
    public override string Description => "Skips to the next track in the active Spotify queue.";

    protected override Func<string?, CancellationToken, Task<SpotifyActionResult>>? ResolveHandler()
        => SpotifyAutomationHost.SkipNext;
}
