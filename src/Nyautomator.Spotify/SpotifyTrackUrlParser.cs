using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Nyautomator.Spotify;

public sealed record SpotifyTrackParseResult(
    bool Found,
    string TrackId,
    string TrackUri,
    string Url,
    string Error)
{
    public static SpotifyTrackParseResult Fail(string error) => new(false, string.Empty, string.Empty, string.Empty, error);
}

public static partial class SpotifyTrackUrlParser
{
    private static readonly HttpClient RedirectClient = CreateRedirectClient();

    private static readonly HashSet<string> ShortLinkHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "spotify.link",
        "spoti.fi"
    };

    private static readonly HashSet<string> SpotifyHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "open.spotify.com",
        "play.spotify.com",
        "spotify.com",
        "www.spotify.com"
    };

    private static readonly HashSet<string> AllowedRedirectHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "spotify.link",
        "spoti.fi",
        "open.spotify.com",
        "play.spotify.com",
        "spotify.com",
        "www.spotify.com"
    };

    [GeneratedRegex(@"https?://[^\s<>""']+|spotify:(?:track|album|playlist|artist|episode|show):[A-Za-z0-9]{22}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TokenRegex();

    [GeneratedRegex(@"^[A-Za-z0-9]{22}$", RegexOptions.CultureInvariant)]
    private static partial Regex TrackIdRegex();

    public static async Task<SpotifyTrackParseResult> ParseAsync(
        string? input,
        bool resolveShortLinks = true,
        Func<Uri, CancellationToken, Task<Uri?>>? shortLinkResolver = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(input))
            return SpotifyTrackParseResult.Fail("Track URL or URI is empty.");

        var trimmed = input.Trim();
        if (TrackIdRegex().IsMatch(trimmed))
            return Success(trimmed);

        string? firstSpecificError = null;

        foreach (Match match in TokenRegex().Matches(input))
        {
            var token = TrimTrailingPunctuation(match.Value);
            if (string.IsNullOrWhiteSpace(token))
                continue;

            var attempt = await TryParseTokenAsync(token, resolveShortLinks, shortLinkResolver, cancellationToken)
                .ConfigureAwait(false);
            if (attempt.Found)
                return attempt;

            if (string.IsNullOrEmpty(firstSpecificError) && !string.IsNullOrWhiteSpace(attempt.Error))
                firstSpecificError = attempt.Error;
        }

        return SpotifyTrackParseResult.Fail(firstSpecificError ?? "No valid Spotify track URL or URI was found.");
    }

    private static async Task<SpotifyTrackParseResult> TryParseTokenAsync(
        string token,
        bool resolveShortLinks,
        Func<Uri, CancellationToken, Task<Uri?>>? shortLinkResolver,
        CancellationToken cancellationToken)
    {
        if (token.StartsWith("spotify:", StringComparison.OrdinalIgnoreCase))
        {
            var parts = token.Split(':', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 3)
            {
                var kind = parts[1].ToLowerInvariant();
                var id = parts[2];
                if (kind != "track")
                    return SpotifyTrackParseResult.Fail($"Only Spotify track links can be queued (received Spotify {kind}).");

                return TrackIdRegex().IsMatch(id)
                    ? Success(id)
                    : SpotifyTrackParseResult.Fail("Invalid Spotify track URI.");
            }

            return SpotifyTrackParseResult.Fail("Invalid Spotify URI.");
        }

        if (!Uri.TryCreate(token, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return SpotifyTrackParseResult.Fail(string.Empty);
        }

        if (ShortLinkHosts.Contains(uri.Host))
        {
            if (!resolveShortLinks)
                return SpotifyTrackParseResult.Fail("Spotify short links are disabled; paste a full open.spotify.com track URL.");

            var resolver = shortLinkResolver ?? ResolveAllowedRedirectAsync;
            var resolved = await resolver(uri, cancellationToken).ConfigureAwait(false);
            if (resolved is null)
                return SpotifyTrackParseResult.Fail("Could not resolve Spotify short link.");

            uri = resolved;
        }

        if (!SpotifyHosts.Contains(uri.Host))
            return SpotifyTrackParseResult.Fail(string.Empty);

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (segments.Count > 0 && segments[0].StartsWith("intl-", StringComparison.OrdinalIgnoreCase))
            segments.RemoveAt(0);
        if (segments.Count > 0 && segments[0].Equals("embed", StringComparison.OrdinalIgnoreCase))
            segments.RemoveAt(0);

        if (segments.Count < 2)
            return SpotifyTrackParseResult.Fail("Spotify URL does not point to a track.");

        var kindSegment = segments[0].ToLowerInvariant();
        if (kindSegment != "track")
            return SpotifyTrackParseResult.Fail($"Only Spotify track links can be queued (received Spotify {kindSegment}).");

        var trackId = segments[1];
        return TrackIdRegex().IsMatch(trackId)
            ? Success(trackId)
            : SpotifyTrackParseResult.Fail("Spotify track ID is invalid.");
    }

    private static SpotifyTrackParseResult Success(string trackId)
        => new(true, trackId, $"spotify:track:{trackId}", $"https://open.spotify.com/track/{trackId}", string.Empty);

    private static async Task<Uri?> ResolveAllowedRedirectAsync(Uri initial, CancellationToken cancellationToken)
    {
        var current = initial;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(3));

        for (var hop = 0; hop < 4; hop++)
        {
            if (!AllowedRedirectHosts.Contains(current.Host))
                return null;
            if (SpotifyHosts.Contains(current.Host))
                return current;

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                using var response = await RedirectClient
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                    .ConfigureAwait(false);

                var status = (int)response.StatusCode;
                if (status is >= 300 and < 400 && response.Headers.Location is { } location)
                {
                    var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                    if ((next.Scheme != Uri.UriSchemeHttp && next.Scheme != Uri.UriSchemeHttps) || !AllowedRedirectHosts.Contains(next.Host))
                        return null;
                    current = next;
                    continue;
                }

                return SpotifyHosts.Contains(current.Host) ? current : null;
            }
            catch
            {
                return null;
            }
        }

        return SpotifyHosts.Contains(current.Host) ? current : null;
    }

    private static HttpClient CreateRedirectClient()
    {
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(4)
        };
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

    private static string TrimTrailingPunctuation(string token)
    {
        var span = token.AsSpan().Trim();
        while (span.Length > 0 && span[^1] is '.' or ',' or '!' or ';' or ')' or ']' or '}' or '>' or '"' or '\'')
            span = span[..^1];
        return span.ToString();
    }
}
