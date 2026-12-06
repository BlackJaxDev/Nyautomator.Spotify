using System;
using System.Threading;
using System.Threading.Tasks;
using Nyautomator.Spotify;

namespace NyautomatorUI.Server.Automation;

/// <summary>
/// Delegates wired by the Spotify module entrypoint so automation nodes can interact
/// with the Spotify Web API without reading host configuration directly.
/// </summary>
public static class SpotifyAutomationHost
{
    public static Func<SpotifyQueueRequest, CancellationToken, Task<SpotifyQueueResult>>? AddToQueue { get; set; }
    public static Func<string?, CancellationToken, Task<SpotifyActionResult>>? Pause { get; set; }
    public static Func<string?, CancellationToken, Task<SpotifyActionResult>>? Resume { get; set; }
    public static Func<string?, CancellationToken, Task<SpotifyActionResult>>? SkipNext { get; set; }
    public static Func<bool, CancellationToken, Task<SpotifyTrackSnapshot>>? GetNowPlaying { get; set; }

    public static void Reset()
    {
        AddToQueue = null;
        Pause = null;
        Resume = null;
        SkipNext = null;
        GetNowPlaying = null;
    }
}
