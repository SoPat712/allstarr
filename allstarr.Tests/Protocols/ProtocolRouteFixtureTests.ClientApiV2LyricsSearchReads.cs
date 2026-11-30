using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using allstarr.Core.Capabilities;
using allstarr.Core.ClientApi;
using allstarr.Core.Identity;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    [Fact]
    public async Task ClientApiV2_LyricsSearchReadsTheSameFewCommandsForFiveOrTwentyLibraryHits()
    {
        var probe = new LyricsSearchCommandProbe();
        var errors = new ConcurrentQueue<string>();
        var mediaServer = new ConcurrentQueue<string>();
        var access = new Mock<IBackendLibraryAccessResolver>();
        access.Setup(service => service.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BackendLibraryAccess(true, ["music"]));
        ProtocolExecutionContext? listener = null;
        access.Setup(service => service.ResolveUserAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new BackendLibraryAccessContext(listener, new BackendLibraryAccess(true, ["music"])));
        var songs = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        using var factory = ClientApiFactory(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/Users/Me") return Json(200, """{"Id":"listener"}""");
            if (probe.Counting) mediaServer.Enqueue(path);
            if (path is not ("/Items" or "/Users/listener/Items")) return Json(200, """{"Items":[]}""");
            // A media server read takes a moment, so the timings below show what each extra read costs.
            Thread.Sleep(15);
            var ids = QueryHelpers.ParseQuery(request.RequestUri.Query).TryGetValue("ids", out var values)
                ? values.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries) : [];
            return Json(200, JsonSerializer.Serialize(new
            {
                Items = ids.Where(songs.ContainsKey).Select(id => new
                {
                    Id = id,
                    Type = "Audio",
                    Name = $"Library song {songs[id]}",
                    Album = $"Library album {songs[id]}",
                    AlbumId = "album" + songs[id],
                    ArtistItems = new[] { new { Name = "Library artist", Id = "artist1" } },
                    AlbumArtists = new[] { new { Name = "Library artist", Id = "artist1" } },
                    RunTimeTicks = 1_800_000_000L,
                    MediaSources = new[] { new { Container = "flac", MediaStreams = new[] { new { Type = "Audio", Codec = "flac", SampleRate = 44100 } } } },
                    UserData = new { IsFavorite = songs[id] % 2 == 0 }
                })
            }));
        }, services =>
        {
            services.RemoveAll<IBackendLibraryAccessResolver>();
            services.AddSingleton(access.Object);
            services.AddHttpContextAccessor();
            services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(new LyricsSearchErrorLog(errors));
            services.ConfigureDbContext<AllstarrDbContext>(builder => builder.AddInterceptors(probe));
        });
        probe.Requests = factory.Services.GetRequiredService<IHttpContextAccessor>();
        using var client = CreateClientApiClient(factory);
        var owner = (await factory.Services.GetRequiredService<BackendIdentityResolver>()
            .ResolveAsync(new BackendIdentityDescriptor("Jellyfin", "listener")))!.UserId;
        var context = new ProtocolExecutionContext(ProtocolKind.Jellyfin, "primary", "listener",
            new AllstarrPrincipal(owner, "jellyfin", "primary", "listener", "Listener", false), "search-fixture", DateTimeOffset.UtcNow.AddMinutes(5), default);
        listener = context;
        var index = factory.Services.GetRequiredService<LyricsSearchIndex>();
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync())
        {
            for (var number = 0; number < 20; number++)
            {
                // Each song is its own recording, matched to a service copy, so its track carries a match and a recording.
                var id = Guid.NewGuid().ToString("N");
                songs[id] = number;
                var recording = Guid.NewGuid();
                var track = Guid.NewGuid();
                var external = "library-copy-" + number;
                db.CanonicalRecordings.Add(new() { Id = recording, CreatedByUserId = owner, PublicId = CanonicalRecordingRecord.DefaultPublicId(recording), Title = $"Library song {number}", Revision = 1 });
                db.LibraryTracks.Add(new LibraryTrackRecord
                {
                    Id = track,
                    OwnerUserId = owner,
                    CanonicalRecordingId = recording,
                    BackendLibraryId = "music",
                    Protocol = "jellyfin",
                    BackendInstanceId = "primary",
                    BackendItemId = id,
                    FilePath = "/fixture/" + id,
                    Title = $"Library song {number}",
                    Artist = "Library artist",
                    Album = $"Library album {number}",
                    SourceModifiedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    IndexedAt = DateTimeOffset.UtcNow,
                    Revision = 1
                });
                db.ProviderTrackIdentities.Add(new()
                {
                    Id = Guid.NewGuid(),
                    CanonicalRecordingId = recording,
                    ProviderId = "deezer",
                    ExternalId = external,
                    ExternalIdHash = CanonicalCatalogKeys.Hash(external),
                    ResourceKind = ProviderResourceKind.Track,
                    Scope = ProviderIdentityScope.Catalog,
                    Verification = ProviderIdentityVerification.Verified,
                    VerificationMethod = "isrc",
                    DecisionVersion = 1,
                    Revision = 1
                });
                var snapshot = new ExternalMetadataSnapshotRecord
                {
                    Id = Guid.NewGuid(),
                    OwnerUserId = owner,
                    Protocol = "jellyfin",
                    BackendInstanceId = "primary",
                    BackendPrincipalId = "listener",
                    ProviderId = "deezer",
                    ResourceKind = "track",
                    ExternalIdHash = CanonicalCatalogKeys.Hash(external),
                    SnapshotVersion = 1,
                    PayloadJson = JsonSerializer.Serialize(new { Title = $"Library song {number}", Artist = "Library artist" }),
                    RetrievedAt = DateTimeOffset.UtcNow
                };
                snapshot.PayloadSha256 = CanonicalCatalogKeys.Hash(snapshot.PayloadJson);
                db.ExternalMetadataSnapshots.Add(snapshot);
                db.TrackMatches.Add(new()
                {
                    Id = Guid.NewGuid(),
                    OwnerUserId = owner,
                    ExternalSnapshotId = snapshot.Id,
                    CanonicalRecordingId = recording,
                    LibraryTrackId = track,
                    State = TrackMatchState.Accepted,
                    Confidence = 0.95,
                    DecisionVersion = 1,
                    Revision = 1
                });
                var lines = new List<RichLyricsLine> { new(1000, 2000, $"Silver moon over verse {number}", "lead", []) };
                if (number % 4 == 0) lines.Add(new(2000, 3000, $"Golden river under bridge {number}", "lead", []));
                await index.StoreAsync(context, new Song
                {
                    Id = id,
                    IsLocal = true,
                    Title = $"Library song {number}",
                    Artist = "Library artist",
                    Album = $"Library album {number}"
                }, recording, new(new("backend", "Library"), "line", lines), sharedLibrary: true);
            }
            await db.SaveChangesAsync();
        }
        const string twenty = "q=silver%20moon&limit=20";
        const string five = "q=golden%20river&limit=20";
        // Warm reads, as a listener's next search finds them.
        foreach (var query in new[] { twenty, five })
        {
            await Read("v1", query);
            await Read("v2", query);
        }

        var many = await Count(twenty);
        var few = await Count(five);
        var report = string.Join("\n", new[] { (Hits: 20, Read: many), (Hits: 5, Read: few) }.Select(item =>
            $"{item.Hits} hits: v1 {item.Read.LegacyCommands} commands, {item.Read.LegacyCalls.Count} media server reads; " +
            $"v2 {item.Read.Commands.Count} commands, media server {string.Join(", ", item.Read.Calls)}\n" +
            string.Join("\n", item.Read.Commands.GroupBy(LyricsSearchCommandTable).OrderByDescending(group => group.Count())
                .Select(group => $"  {group.Count()} x {group.Key}")))) + $"\nTimings: {await Timings()}";
        _lyricsSearchOutput.WriteLine(report);

        Assert.Equal(20, many.Hits.Count);
        Assert.Equal(5, few.Hits.Count);
        // Four times the hits read nothing more, and the policy the request already holds is not read again.
        Assert.True(many.Commands.Count == few.Commands.Count, report);
        Assert.True(many.Commands.Count <= 42, report);
        // Library hits need no media server read beyond the one that checks they are visible, as on the older route.
        Assert.True(many.Calls.SequenceEqual(many.LegacyCalls) && few.Calls.SequenceEqual(few.LegacyCalls), report);
        Assert.Equal(new[] { "/Items" }, many.Calls);

        async Task<(List<string> Hits, List<string> Commands, List<string> Calls, int LegacyCommands, List<string> LegacyCalls)> Count(string query)
        {
            probe.Start("/allstarr/v1/search/lyrics");
            mediaServer.Clear();
            var legacy = await Read("v1", query);
            var legacyCommands = probe.Stop().Count;
            var legacyCalls = mediaServer.ToList();
            probe.Start("/allstarr/v2/search/lyrics");
            mediaServer.Clear();
            var native = await Read("v2", query);
            var commands = probe.Stop();
            var calls = mediaServer.ToList();
            // Same hits in the same order as the older route, each with its full library track.
            var legacyIds = legacy["results"]!.AsArray().Select(hit => hit!["itemId"]!.GetValue<string>()).ToList();
            var tracks = native["results"]!.AsArray().Select(hit => hit!["track"]!).ToList();
            Assert.Equal(legacyIds, tracks.Select(track => track["libraryItemId"]!.GetValue<string>()));
            foreach (var track in tracks)
            {
                var number = songs[track["libraryItemId"]!.GetValue<string>()];
                Assert.Equal($"Library song {number}", track["title"]!.GetValue<string>());
                Assert.Equal("flac", track["format"]!["codec"]!.GetValue<string>());
                Assert.Equal(1_800_000_000L / TimeSpan.TicksPerMillisecond, track["durationMs"]!.GetValue<long>());
                Assert.Equal(number % 2 == 0, track["saved"]!.GetValue<bool>());
                Assert.NotNull(track["match"]);
            }
            return (legacyIds, commands, calls, legacyCommands, legacyCalls);
        }

        async Task<JsonNode> Read(string version, string query)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/allstarr/{version}/search/lyrics?{query}");
            if (version == "v2") request.Headers.Authorization = new("Bearer", "listener-token");
            else request.Headers.Add("X-Emby-Token", "listener-token");
            using var response = await client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, body + "\n" + string.Join("\n", errors));
            return JsonNode.Parse(body)!;
        }

        async Task<string> Timings()
        {
            var result = new List<string>();
            foreach (var version in new[] { "v1", "v2" })
            {
                var elapsed = new List<double>();
                for (var run = 0; run < 7; run++)
                {
                    var watch = Stopwatch.StartNew();
                    await Read(version, twenty);
                    elapsed.Add(watch.Elapsed.TotalMilliseconds);
                }
                elapsed.Sort();
                result.Add($"{version} median {elapsed[elapsed.Count / 2]:F1} ms");
            }
            return string.Join("; ", result);
        }
    }

    private static string LyricsSearchCommandTable(string sql)
    {
        var found = Regex.Match(sql, "FROM \"([a-z_]+)\"");
        var kind = sql.TrimStart().Split(' ', 2)[0];
        return found.Success ? kind + " " + found.Groups[1].Value : kind + " " + string.Join(' ', sql.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Take(6));
    }

    // Counts the main database's commands issued while serving a v2 lyric search.
    private sealed class LyricsSearchCommandProbe : DbCommandInterceptor
    {
        private readonly ConcurrentQueue<string> commands = new();
        private volatile string? path;
        public IHttpContextAccessor? Requests;
        public bool Counting => path != null;

        public void Start(string route)
        {
            commands.Clear();
            path = route;
        }

        public List<string> Stop()
        {
            path = null;
            return commands.ToList();
        }

        private void Note(DbCommand command)
        {
            if (path is { } route && Requests?.HttpContext?.Request.Path.StartsWithSegments(route) == true)
                commands.Enqueue(command.CommandText);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        { Note(command); return result; }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        { Note(command); return ValueTask.FromResult(result); }
        public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
        { Note(command); return result; }
        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<object> result, CancellationToken cancellationToken = default)
        { Note(command); return ValueTask.FromResult(result); }
        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        { Note(command); return result; }
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        { Note(command); return ValueTask.FromResult(result); }
    }

    private sealed class LyricsSearchErrorLog(ConcurrentQueue<string> errors) : Microsoft.Extensions.Logging.ILoggerProvider, Microsoft.Extensions.Logging.ILogger
    {
        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => logLevel >= Microsoft.Extensions.Logging.LogLevel.Warning;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) errors.Enqueue(formatter(state, exception) + " " + exception);
        }
        public void Dispose() { }
    }
}
