using System.Net;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Core.Tracking;
using Xunit;

namespace Nuvio.Tizen.Core.Tests;

public sealed class TraktClientTests
{
    [Fact]
    public async Task Scrobble_Pause_Uses_Stop_Endpoint_And_Deduplicates_Start()
    {
        var paths = new List<string>();
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            paths.Add(req.RequestUri!.AbsolutePath);
            return StubHttpMessageHandler.Json(HttpStatusCode.Created, """{ "action": "pause" }""");
        });

        using var http = new HttpClient(handler);
        var client = new TraktClient(http, "trakt-cid", "trakt-sec");
        var session = new TraktAuthSession { AccessToken = "tok-1", Username = "user" };

        Assert.True(await client.ScrobbleAsync(session, "start", "tt0903747", "series", 1, 1, 10.0));
        // Duplicate start within 8s and 1.5% is skipped
        Assert.True(await client.ScrobbleAsync(session, "start", "tt0903747", "series", 1, 1, 10.4));
        // Pause immediately after start is NEVER skipped and calls /scrobble/stop (Android parity)
        Assert.True(await client.ScrobbleAsync(session, "pause", "tt0903747", "series", 1, 1, 10.5));

        Assert.Equal(new[] { "/scrobble/start", "/scrobble/stop" }, paths);
    }

    [Fact]
    public async Task PullSyncSnapshot_Includes_Watched_Watchlist_And_Playback_Progress()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            return path switch
            {
                "/sync/watched/movies" => StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                [{ "last_watched_at": "2026-06-01T12:00:00Z", "movie": { "title": "Matrix", "ids": { "imdb": "tt0133093" } } }]
                """),
                "/sync/watched/shows" => StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                [{
                  "show": { "title": "Dark", "ids": { "imdb": "tt5753856" } },
                  "seasons": [{ "number": 1, "episodes": [{ "number": 1, "last_watched_at": "2026-06-02T12:00:00Z" }] }]
                }]
                """),
                "/sync/watchlist" => StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                [{ "type": "movie", "listed_at": "2026-06-03T12:00:00Z", "movie": { "title": "Dune", "ids": { "imdb": "tt1160419" } } }]
                """),
                "/sync/playback/movies" => StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                [{ "type": "movie", "progress": 42.5, "paused_at": "2026-06-04T15:00:00Z", "movie": { "title": "Interstellar", "ids": { "imdb": "tt0816692" } } }]
                """),
                "/sync/playback/episodes" => StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                [{
                  "type": "episode",
                  "progress": 60.0,
                  "paused_at": "2026-06-05T18:00:00Z",
                  "show": { "title": "Breaking Bad", "ids": { "imdb": "tt0903747" } },
                  "episode": { "season": 2, "number": 4, "title": "Down" }
                }]
                """),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        });

        using var http = new HttpClient(handler);
        var client = new TraktClient(http, "trakt-cid", "trakt-sec");
        var session = new TraktAuthSession { AccessToken = "tok-1", Username = "user" };

        var snap = await client.PullSyncSnapshotAsync(session);

        Assert.Equal(2, snap.WatchedItems.Count);
        Assert.Single(snap.WatchlistItems);
        Assert.Equal(2, snap.PlaybackProgress.Count);
        Assert.Contains(snap.PlaybackProgress, p => p.ContentId == "tt0816692" && p.ContentType == "movie");
        Assert.Contains(snap.PlaybackProgress, p => p.ContentId == "tt0903747" && p.Season == 2 && p.Episode == 4);
    }

    [Fact]
    public async Task PollDeviceToken_Handles_409_AlreadyUsed_As_Expired()
    {
        var handler = new StubHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.Conflict));
        using var http = new HttpClient(handler);
        var client = new TraktClient(http, "trakt-cid", "trakt-sec");

        var poll = await client.PollDeviceTokenAsync("used-code");
        Assert.Equal("expired", poll.Status);
    }
}
