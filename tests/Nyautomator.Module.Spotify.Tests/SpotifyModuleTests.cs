using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nyautomator;
using Nyautomator.Module.Abstractions;
using Nyautomator.Modules.Spotify;
using Nyautomator.Spotify;
using NyautomatorUI.Server.Automation;
using Xunit;

namespace Nyautomator.Module.Spotify.Tests;

public sealed class SpotifyModuleTests : IDisposable
{
    public void Dispose()
    {
        SpotifyModule.ResetForTests();
    }

    [Theory]
    [InlineData("play https://open.spotify.com/track/4cOdK2wGLETKBW3PvgPWqT?si=123 please!", "4cOdK2wGLETKBW3PvgPWqT")]
    [InlineData("https://open.spotify.com/intl-ja/track/4cOdK2wGLETKBW3PvgPWqT", "4cOdK2wGLETKBW3PvgPWqT")]
    [InlineData("spotify:track:4cOdK2wGLETKBW3PvgPWqT", "4cOdK2wGLETKBW3PvgPWqT")]
    [InlineData("4cOdK2wGLETKBW3PvgPWqT", "4cOdK2wGLETKBW3PvgPWqT")]
    public async Task TrackUrlParser_ExtractsTrackIdFromMessage(string input, string expectedId)
    {
        var parsed = await SpotifyTrackUrlParser.ParseAsync(input, resolveShortLinks: false);
        Assert.True(parsed.Found);
        Assert.Equal(expectedId, parsed.TrackId);
        Assert.Equal($"spotify:track:{expectedId}", parsed.TrackUri);
    }

    [Fact]
    public async Task TrackUrlParser_RejectsPlaylist()
    {
        var parsed = await SpotifyTrackUrlParser.ParseAsync("https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M", resolveShortLinks: false);
        Assert.False(parsed.Found);
        Assert.Contains("playlist", parsed.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AddToQueue_FetchesMetadataAndQueuesTrack()
    {
        var seenRequests = new List<(HttpMethod Method, string Uri)>();
        var handler = new FakeHttpMessageHandler(req =>
        {
            seenRequests.Add((req.Method, req.RequestUri!.AbsoluteUri));
            if (req.RequestUri.AbsoluteUri.StartsWith("https://accounts.spotify.com/api/token", StringComparison.Ordinal))
            {
                return JsonResponse("""{"access_token":"tok_123","expires_in":3600,"scope":"user-read-playback-state user-modify-playback-state"}""");
            }

            if (req.Method == HttpMethod.Get && req.RequestUri.AbsoluteUri.Contains("/v1/tracks/4cOdK2wGLETKBW3PvgPWqT", StringComparison.Ordinal))
            {
                return JsonResponse("""{"id":"4cOdK2wGLETKBW3PvgPWqT","uri":"spotify:track:4cOdK2wGLETKBW3PvgPWqT","name":"Never Gonna Give You Up","duration_ms":213000,"explicit":false,"artists":[{"name":"Rick Astley"}]}""");
            }

            if (req.Method == HttpMethod.Post && req.RequestUri.AbsoluteUri.Contains("/v1/me/player/queue", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var client = new SpotifyApiClient(
            () => new SpotifyCredentialsSnapshot("cid", "csec", "rtok", "user-read-playback-state user-modify-playback-state"),
            httpMessageHandler: handler);

        var result = await client.AddToQueueAsync(new SpotifyQueueRequest(
            "yo queue https://open.spotify.com/track/4cOdK2wGLETKBW3PvgPWqT?si=abc",
            MaxDurationSeconds: 300));

        Assert.True(result.Success);
        Assert.Equal("4cOdK2wGLETKBW3PvgPWqT", result.TrackId);
        Assert.Equal("Never Gonna Give You Up", result.Title);
        Assert.Equal("Rick Astley", result.Artist);
        Assert.Equal(213, result.DurationSeconds);
        Assert.Contains(seenRequests, r => r.Method == HttpMethod.Post && r.Uri.Contains("uri=spotify%3Atrack%3A4cOdK2wGLETKBW3PvgPWqT", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AddToQueue_BlocksTrackExceedingMaxDuration()
    {
        var queueCalled = false;
        var handler = new FakeHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.Contains("api/token", StringComparison.Ordinal))
                return JsonResponse("""{"access_token":"tok_123","expires_in":3600}""");
            if (req.RequestUri.AbsoluteUri.Contains("/v1/tracks/", StringComparison.Ordinal))
                return JsonResponse("""{"id":"4cOdK2wGLETKBW3PvgPWqT","uri":"spotify:track:4cOdK2wGLETKBW3PvgPWqT","name":"Long Jam","duration_ms":720000,"explicit":false,"artists":[{"name":"Band"}]}""");
            if (req.RequestUri.AbsoluteUri.Contains("/v1/me/player/queue", StringComparison.Ordinal))
                queueCalled = true;
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });

        var client = new SpotifyApiClient(
            () => new SpotifyCredentialsSnapshot("cid", "csec", "rtok", SpotifyOAuth.ModifyPlaybackScope),
            httpMessageHandler: handler);

        var result = await client.AddToQueueAsync(new SpotifyQueueRequest("spotify:track:4cOdK2wGLETKBW3PvgPWqT", MaxDurationSeconds: 300));

        Assert.False(result.Success);
        Assert.Equal("too_long", result.ErrorCode);
        Assert.False(queueCalled);
    }

    [Fact]
    public async Task AddToQueue_DetectsMissingModifyPlaybackScope()
    {
        var client = new SpotifyApiClient(
            () => new SpotifyCredentialsSnapshot("cid", "csec", "rtok", "user-read-currently-playing user-read-playback-state"));

        var result = await client.AddToQueueAsync(new SpotifyQueueRequest("spotify:track:4cOdK2wGLETKBW3PvgPWqT"));

        Assert.False(result.Success);
        Assert.Equal("missing_scope", result.ErrorCode);
    }

    [Fact]
    public async Task AddToQueue_MapsNoActiveDeviceError()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.Contains("api/token", StringComparison.Ordinal))
                return JsonResponse("""{"access_token":"tok_123","expires_in":3600}""");
            if (req.RequestUri.AbsoluteUri.Contains("/v1/me/player/queue", StringComparison.Ordinal))
                return JsonResponse("""{"error":{"status":404,"message":"Player command failed: No active device found","reason":"NO_ACTIVE_DEVICE"}}""", HttpStatusCode.NotFound);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var client = new SpotifyApiClient(
            () => new SpotifyCredentialsSnapshot("cid", "csec", "rtok", SpotifyOAuth.ModifyPlaybackScope),
            httpMessageHandler: handler);

        var result = await client.AddToQueueAsync(new SpotifyQueueRequest("spotify:track:4cOdK2wGLETKBW3PvgPWqT", ValidateTrackMetadata: false));

        Assert.False(result.Success);
        Assert.Equal("no_active_device", result.ErrorCode);
    }

    [Fact]
    public async Task SpotifyAddToQueueReaction_ExposesOutputsFromHostDelegate()
    {
        SpotifyAutomationHost.AddToQueue = (req, _) => Task.FromResult(
            SpotifyQueueResult.Ok("4cOdK2wGLETKBW3PvgPWqT", "spotify:track:4cOdK2wGLETKBW3PvgPWqT", "https://open.spotify.com/track/4cOdK2wGLETKBW3PvgPWqT", "Song", "Artist", 180));

        var reaction = new SpotifyAddToQueueReaction
        {
            TrackOrUrl = "https://open.spotify.com/track/4cOdK2wGLETKBW3PvgPWqT"
        };

        await reaction.ExecuteAsync();

        Assert.Equal(true, reaction.Outputs["Success"]);
        Assert.Equal("Song", reaction.Outputs["Title"]);
        Assert.Equal("Artist", reaction.Outputs["Artist"]);
        Assert.Equal("Song - Artist", reaction.Outputs["out"]);
        Assert.Equal(180, reaction.Outputs["DurationSeconds"]);
    }

    [Fact]
    public async Task ApiHandler_StatusReportsNeedsReauthWhenQueueScopeMissing()
    {
        var stored = new IntegrationToken
        {
            RefreshToken = "rtok",
            Scope = "user-read-currently-playing user-read-playback-state",
            AccountDisplayName = "Tester"
        };
        var creds = new SpotifyModuleCredentials(
            () => new SpotifyModuleOptions { ClientId = "cid", ClientSecret = "csec" },
            getStoredToken: () => stored,
            saveStoredToken: _ => { },
            clearStoredToken: () => { });
        var client = new SpotifyApiClient(creds.BuildSnapshot);
        var api = new SpotifyModuleApiHandler(creds, client);

        var res = await api.HandleAsync(
            new ModuleApiRequest("spotify", "GET", "/status", new Dictionary<string, string?>(), Stream.Null, null, new Dictionary<string, string>()),
            CancellationToken.None);

        Assert.Equal(200, res.StatusCode);
        var json = JsonSerializer.Serialize(res.Body);
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("connected").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("needsReauthForQueue").GetBoolean());
        Assert.False(doc.RootElement.GetProperty("hasQueueScope").GetBoolean());
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class FakeHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
