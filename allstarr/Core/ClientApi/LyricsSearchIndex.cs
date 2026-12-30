using System.Text.Json;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using allstarr.Providers.Contracts;
using allstarr.Core.Music;
using allstarr.Core.Operations;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;

namespace allstarr.Core.ClientApi;

public sealed record IndexedLyricsDocument(long Id, long TextId, Guid Owner, string Backend, string ItemId, Guid? RecordingId,
    string Source, string Format, Song Song, string Provenance = "public", bool PublicCatalog = false, bool SharedSource = false, long UpdatedAt = 0);

public sealed class LyricsSearchIndex(StorageOptions options, IProviderRouter? router = null, IProviderRegistry? registry = null, ILogger<LyricsSearchIndex>? logger = null) : IDisposable
{
    private const int MostDocuments = 100_000, MostLines = 2000;
    // A line's row number holds its text's id and its place in it, so a text's lines are found without reading the others.
    private const int LineBits = 11;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<long, IndexedLyricsDocument> _documents = [];
    private readonly Dictionary<Guid, (long Revision, long ReadAt)> _libraryStamps = [];
    private long _revision;
    private long Revision => Interlocked.Read(ref _revision);
    internal MemoryCache ListenerCache { get; } = new(new MemoryCacheOptions { SizeLimit = 500_000 });
    // Every cached view is keyed on the index revision or the library, settings and permission versions, so it can live
    // long enough to cover a search session without going stale.
    internal static readonly TimeSpan ListenerViewLifetime = TimeSpan.FromMinutes(1);
    private SqliteConnection? _connection;
    private SqliteTransaction? _transaction;
    private bool _saidFull;
    public string DatabasePath => Path.Combine(options.DataDirectory, "lyrics-search-v2.db");

    public async Task StoreAsync(ProtocolExecutionContext context, Song song, Guid? recordingId, RichLyrics rich,
        bool sharedLibrary = false, string? expectedProvenance = null)
    {
        if (context.Principal == null || rich.Lines.Count is 0 or > MostLines) return;
        var itemId = ItemKey(song);
        if (string.IsNullOrWhiteSpace(itemId)) return;
        recordingId ??= song.CanonicalRecordingId;
        var owner = sharedLibrary && song.IsLocal && rich.Source.Id == "backend" ? Guid.Empty : context.Principal.UserId;
        var providerId = LyricsVersions.ProviderId(rich.Source.Id);
        var provenance = "public";
        var sharedSource = rich.Source.Id is not ("backend" or "kept");
        if (router != null && rich.Source.Id is not ("backend" or "kept"))
        {
            var plan = await router.PlanAsync<IProviderLyricsCapability>(SourceRequest(context, providerId));
            if (plan.Candidates.FirstOrDefault() is not { } candidate) return;
            provenance = AccountProvenance(candidate.Context.Account);
            if (expectedProvenance != null && expectedProvenance != provenance) return;
            if (expectedProvenance == null && (registry?.TryGet(providerId, out var sourceDescriptor) != true ||
                !sourceDescriptor!.Capabilities.Any(capability => capability.Capability == ProviderCapabilityKind.Lyrics && capability.AccountRequirement == ProviderAccountRequirement.None))) return;
            sharedSource = providerId != "spicylyrics" && (candidate.Context.Account == null || candidate.Context.Account.Scope == ProviderAccountScope.Shared);
        }
        var publicCatalog = !song.IsLocal && song.ExternalProvider is { } provider && registry?.TryGet(provider, out var descriptor) == true &&
            descriptor!.Capabilities.Any(capability => capability.Capability == ProviderCapabilityKind.Metadata && capability.AccountRequirement == ProviderAccountRequirement.None);
        var songJson = JsonSerializer.Serialize(song, ClientApiContract.JsonOptions);
        var richJson = JsonSerializer.Serialize(rich, ClientApiContract.JsonOptions);
        if (richJson.Length > 512 * 1024) return;
        var signature = CanonicalCatalogKeys.Hash(songJson + "\n" + richJson + "\n" + recordingId + "\n" + provenance + "\n" + publicCatalog + "\n" + sharedSource);
        using (RequestTiming.Current?.Stage("lock")) await _gate.WaitAsync(context.CancellationToken);
        try
        {
            var db = Open();
            using var existing = Command("SELECT id, text_id, signature FROM documents WHERE owner=$owner AND backend=$backend AND item=$item AND source=$source",
                ("$owner", owner.ToString("N")), ("$backend", context.BackendInstanceId), ("$item", itemId), ("$source", rich.Source.Id));
            long id = 0, previousText = 0;
            using (var reader = existing.ExecuteReader())
                if (reader.Read())
                {
                    if (reader.GetString(2) == signature) return;
                    (id, previousText) = (reader.GetInt64(0), reader.GetInt64(1));
                }
            if (id == 0 && _documents.Count >= MostDocuments)
            {
                if (!_saidFull) logger?.LogWarning("The lyrics search holds {Count} lyrics, the most it can; new songs can't be found by their lyrics", _documents.Count);
                _saidFull = true;
                return;
            }
            using var transaction = db.BeginTransaction();
            _transaction = transaction;
            var textId = StoreText(richJson, rich);
            var updatedAt = DateTimeOffset.UtcNow.UtcTicks;
            using var write = Command("""
                INSERT INTO documents(owner,backend,item,recording,source,format,text_id,song,signature,provenance,public_catalog,shared_source,updated_at)
                VALUES($owner,$backend,$item,$recording,$source,$format,$text,$song,$signature,$provenance,$public,$shared,$updated)
                ON CONFLICT(owner,backend,item,source) DO UPDATE SET recording=excluded.recording,format=excluded.format,text_id=excluded.text_id,
                    song=excluded.song,signature=excluded.signature,provenance=excluded.provenance,public_catalog=excluded.public_catalog,shared_source=excluded.shared_source,updated_at=excluded.updated_at RETURNING id
                """, ("$owner", owner.ToString("N")), ("$backend", context.BackendInstanceId), ("$item", itemId),
                ("$recording", recordingId?.ToString("N")), ("$source", rich.Source.Id), ("$format", rich.Format), ("$text", textId),
                ("$song", songJson), ("$signature", signature), ("$provenance", provenance), ("$public", publicCatalog), ("$shared", sharedSource), ("$updated", updatedAt));
            id = (long)write.ExecuteScalar()!;
            if (previousText != 0) RemoveUnusedText(previousText);
            transaction.Commit();
            _transaction = null;
            _documents[id] = new(id, textId, owner, context.BackendInstanceId, itemId, recordingId, rich.Source.Id, rich.Format,
                JsonSerializer.Deserialize<Song>(songJson, ClientApiContract.JsonOptions)!, provenance, publicCatalog, sharedSource, updatedAt);
            Interlocked.Increment(ref _revision);
        }
        finally { _transaction = null; _gate.Release(); }
    }

    public async Task<IReadOnlyList<IndexedLyricsDocument>> SnapshotAsync(ProtocolExecutionContext context)
    {
        using (RequestTiming.Current?.Stage("lock")) await _gate.WaitAsync(context.CancellationToken);
        try
        {
            Open();
            var key = (nameof(SnapshotAsync), context.BackendInstanceId, context.Principal?.UserId, Revision);
            if (ListenerCache.Get<IndexedLyricsDocument[]>(key) is { } cached)
            { RequestTiming.Current?.NoteCache(true); return cached; }
            RequestTiming.Current?.NoteCache(false);
            var documents = _documents.Values.Where(document => document.Backend == context.BackendInstanceId &&
                (document.Owner == Guid.Empty || document.Owner == context.Principal?.UserId ||
                    document.SharedSource && !document.Source.Contains(':') && document.Source is not ("backend" or "kept") && (document.Song.IsLocal || document.PublicCatalog))).ToArray();
            ListenerCache.Set(key, documents, new MemoryCacheEntryOptions
            {
                Size = Math.Max(1, documents.Length),
                AbsoluteExpirationRelativeToNow = ListenerViewLifetime
            });
            return documents;
        }
        finally { _transaction = null; _gate.Release(); }
    }

    internal async Task<RichLyrics?> ReadBackendAsync(ProtocolExecutionContext context, Song song)
    {
        using (RequestTiming.Current?.Stage("lock")) await _gate.WaitAsync(context.CancellationToken);
        try
        {
            Open();
            var document = _documents.Values.Where(item => item.Backend == context.BackendInstanceId && item.ItemId == ItemKey(song) &&
                item.Source == "backend" && (item.Owner == Guid.Empty || item.Owner == context.Principal?.UserId))
                .OrderByDescending(item => item.UpdatedAt).FirstOrDefault();
            return document == null ? null : ReadLyrics(document.Id);
        }
        finally { _gate.Release(); }
    }

    public async Task<LyricsSearchResponse> SearchAsync(ProtocolExecutionContext context, string query, int limit,
        IReadOnlyList<IndexedLyricsDocument> visible, EffectiveProviderPolicySnapshot policy,
        IReadOnlyDictionary<Guid, string> choices)
    {
        var stage = Stopwatch.StartNew();
        void Timed(string name)
        {
            logger?.LogDebug("Lyrics index stage {Stage}: {ElapsedMs:F2} ms", name, stage.Elapsed.TotalMilliseconds);
            stage.Restart();
        }
        var normalized = LyricsSearchMatcher.Normalize(query);
        if (normalized.Length == 0) return new([], false);
        var order = policy.ApplyProviderAvailability(ProviderCapabilityKind.Lyrics,
            visible.Select(document => LyricsVersions.ProviderId(document.Source)).Distinct(StringComparer.Ordinal));
        var enabledSources = order.ToHashSet(StringComparer.Ordinal);
        bool Allowed(IndexedLyricsDocument document) => enabledSources.Contains(LyricsVersions.ProviderId(document.Source)) &&
            (policy.Preferences.ExplicitFilter != "CleanOnly" || CleanRecordingPolicy.IsVerifiedClean(document.Song) && document.Source is "backend" or "kept");
        var selected = SelectDocuments(visible, Allowed, order.Where(policy.IsAutomatic).ToArray(), choices, context.Principal?.UserId);
        Timed("selection");
        if (selected.Count == 0) return new([], false);
        using (RequestTiming.Current?.Stage("lock")) await _gate.WaitAsync(context.CancellationToken);
        try
        {
            Open();
            Timed("lock-and-open");
            var scorer = new LyricsSearchMatcher.PreparedQuery(normalized);
            _connection!.CreateFunction<string, double>("lyrics_score", text =>
            {
                var split = text.IndexOf('\n');
                return scorer.Score(split < 0 ? text.AsSpan() : text.AsSpan(0, split),
                    split < 0 ? default : text.AsSpan(split + 1));
            }, isDeterministic: true);
            _connection.CreateFunction<long, double>("title_boost", doc =>
                _documents.TryGetValue(doc, out var document) ? scorer.TitleBoost(document.Song.Title) : 0, isDeterministic: true);
            using (var transaction = _connection!.BeginTransaction())
            {
                _transaction = transaction;
                Execute("DELETE FROM eligible");
                using var insert = Command("INSERT INTO eligible(id,text_id) VALUES($id,$text)", ("$id", 0L), ("$text", 0L));
                foreach (var document in selected.Values)
                {
                    if (!_documents.TryGetValue(document.Id, out var current) || current.UpdatedAt != document.UpdatedAt) continue;
                    insert.Parameters["$id"].Value = document.Id;
                    insert.Parameters["$text"].Value = current.TextId;
                    insert.ExecuteNonQuery();
                }
                transaction.Commit();
                _transaction = null;
            }
            Timed("eligible");
            // Lines holding only filler words such as "a" or "my" never score, and scoring them was most of the search's time.
            var fts = string.Join(" OR ", LyricsSearchMatcher.CandidateWords(normalized).Select(word => "\"" + word + "\"*"));
            var matches = new List<(long Id, int Ordinal)>();
            // At most 2,000 lines per document still allows limit + 1 distinct matches.
            using (var exact = Command($"""
                SELECT eligible.id, lines.rowid & {(1 << LineBits) - 1} FROM lines CROSS JOIN eligible ON eligible.text_id=lines.rowid >> {LineBits}
                WHERE lines MATCH $phrase AND lyrics_score(text)=1 ORDER BY lines.rowid LIMIT $take
                """, ("$phrase", "\"" + normalized + "\""), ("$take", (limit + 1) * MostLines)))
            using (var reader = exact.ExecuteReader())
            {
                var seen = new HashSet<long>();
                while (reader.Read())
                {
                    var id = reader.GetInt64(0);
                    if (seen.Add(id)) matches.Add((id, reader.GetInt32(1)));
                    if (matches.Count > limit) break;
                }
            }
            if (matches.Count <= limit)
            {
                matches.Clear();
                using var search = Command($"""
                    SELECT eligible.id, lines.rowid & {(1 << LineBits) - 1}, max(lyrics_score(text)) AS score
                    FROM lines CROSS JOIN eligible ON eligible.text_id=lines.rowid >> {LineBits}
                    WHERE lines MATCH $fts GROUP BY eligible.id HAVING score>0
                    ORDER BY score + title_boost(eligible.id) DESC, eligible.id LIMIT $take
                    """, ("$fts", fts), ("$take", limit + 1));
                using var reader = search.ExecuteReader();
                while (reader.Read()) matches.Add((reader.GetInt64(0), reader.GetInt32(1)));
            }
            Timed("fts");
            var hydrated = new Dictionary<long, RichLyrics>();
            RichLyrics Read(long id) => hydrated.TryGetValue(id, out var known) ? known : hydrated[id] = ReadLyrics(id);
            var results = new List<LyricsSearchResult>();
            foreach (var match in matches.Take(limit))
            {
                var document = selected[match.Id];
                var rich = Read(match.Id);
                var index = match.Ordinal;
                var line = rich.Lines[index];
                var timing = line;
                if (line.StartMs == null)
                {
                    var text = LyricsSearchMatcher.Normalize(line.Text);
                    timing = visible.Where(candidate => candidate.Source != document.Source && candidate.Format is "line" or "word" && Allowed(candidate) &&
                            (candidate.ItemId == document.ItemId || document.RecordingId.HasValue && candidate.RecordingId == document.RecordingId) &&
                            _documents.TryGetValue(candidate.Id, out var current) && current.UpdatedAt == candidate.UpdatedAt)
                        .SelectMany(candidate => Read(candidate.Id).Lines.Select((value, ordinal) => new { Line = value, Ordinal = ordinal }))
                        .Where(candidate => candidate.Line.StartMs.HasValue && LyricsSearchMatcher.Normalize(candidate.Line.Text) == text)
                        .OrderBy(candidate => Math.Abs(candidate.Ordinal - index)).Select(candidate => candidate.Line).FirstOrDefault() ?? line;
                }
                var before = index > 0 ? rich.Lines[index - 1].Text : null;
                var after = index + 1 < rich.Lines.Count ? rich.Lines[index + 1].Text : null;
                var found = LyricsSearchMatcher.Match(line.Text, after, query);
                var song = document.Song;
                // A line that is not the whole phrase gains from a title the search names, without passing for one.
                if (found.Score is > 0 and < 1) found = found with { Score = Math.Min(0.95, found.Score + scorer.TitleBoost(song.Title)) };
                var albumId = song.AlbumId;
                if (!song.IsLocal && !string.IsNullOrWhiteSpace(albumId) && !albumId.StartsWith("ext-", StringComparison.Ordinal))
                    albumId = $"ext-{song.ExternalProvider}-album-{albumId}";
                results.Add(new(document.ItemId, song.Title, song.Artist, song.Album, albumId, !song.IsLocal,
                    new(line.Text, timing.StartMs, timing.EndMs, before, after), found.Highlights, found.Score, rich.Source));
            }
            Timed("hydrate");
            return new(results, matches.Count > limit);
        }
        finally { _transaction = null; _gate.Release(); }
    }

    // One document per recording: of a song's sources the one chosen for it, else the best one used automatically.
    private static Dictionary<long, IndexedLyricsDocument> SelectDocuments(IReadOnlyList<IndexedLyricsDocument> visible,
        Func<IndexedLyricsDocument, bool> allowed, string[] automatic, IReadOnlyDictionary<Guid, string> choices, Guid? listener)
    {
        string? Choice(IndexedLyricsDocument document) => document.RecordingId is { } recording ? choices.GetValueOrDefault(recording) : null;
        bool IsAutomatic(IndexedLyricsDocument document) => !document.Source.Contains(':') && Array.IndexOf(automatic, document.Source) >= 0;
        IndexedLyricsDocument? Select(IGrouping<string, IndexedLyricsDocument> song)
        {
            // Most songs have one source, and an index can hold a hundred thousand of them.
            if (song.Count() == 1)
            {
                var only = song.First();
                var choice = Choice(only);
                return allowed(only) && (only.Source == choice || choice != null && only.Source == LyricsVersions.ProviderId(choice) || IsAutomatic(only)) ? only : null;
            }
            var candidates = song.Where(allowed).GroupBy(document => (document.Source, document.Provenance))
                .Select(source => source.OrderByDescending(document => document.UpdatedAt).ThenByDescending(document => document.Owner == listener).First()).ToArray();
            var pin = song.Select(Choice).FirstOrDefault(source => source != null);
            var chosen = candidates.Where(document => document.Source == pin).OrderByDescending(document => document.Owner == listener).FirstOrDefault() ??
                candidates.Where(document => pin != null && document.Source == LyricsVersions.ProviderId(pin))
                    .OrderByDescending(document => document.Owner == listener).FirstOrDefault() ??
                candidates.Where(IsAutomatic).OrderByDescending(document => LyricsQuality.Rank(document.Format))
                    .ThenBy(document => Array.IndexOf(automatic, document.Source)).ThenByDescending(document => document.Owner == listener).FirstOrDefault();
            return chosen is { RecordingId: null } ? chosen with { RecordingId = song.Select(document => document.RecordingId).FirstOrDefault(recording => recording.HasValue) } : chosen;
        }
        return visible.GroupBy(document => document.ItemId, StringComparer.Ordinal).Select(Select).OfType<IndexedLyricsDocument>()
            .GroupBy(document => document.RecordingId?.ToString("N") ?? document.ItemId, StringComparer.Ordinal)
            .Select(recording => recording.Count() == 1 ? recording.First() : recording.OrderByDescending(document => document.Song.IsLocal)
                .ThenByDescending(document => document.Song.ExternalProvider == "allstarr").ThenBy(document => document.ItemId, StringComparer.Ordinal).First())
            .ToDictionary(document => document.Id);
    }

    public async Task ReconcileVersionsAsync(ProtocolExecutionContext context, Song song, string provider,
        IReadOnlySet<string> versions, bool unavailable = false)
    {
        var snapshot = await SnapshotAsync(context);
        var retained = snapshot.Where(document => document.ItemId == ItemKey(song) &&
            (LyricsVersions.ProviderId(document.Source) != provider || versions.Contains(document.Source) || !unavailable && document.Source == provider))
            .Select(document => document.Source).ToHashSet(StringComparer.Ordinal);
        await ReconcileStoredAsync(context, song, retained, new HashSet<string>(StringComparer.Ordinal) { provider });
    }

    public async Task ReconcileStoredAsync(ProtocolExecutionContext context, Song song, IReadOnlySet<string> sources, IReadOnlySet<string>? unavailableSources = null)
    {
        var itemId = song.IsLocal ? song.Id : $"ext-{song.ExternalProvider}-song-{song.ExternalId}";
        if (song.IsLocal && Guid.TryParse(itemId, out var nativeId)) itemId = nativeId.ToString("N");
        using (RequestTiming.Current?.Stage("lock")) await _gate.WaitAsync(context.CancellationToken);
        try
        {
            Open();
            var ids = _documents.Values.Where(document => document.Owner == context.Principal?.UserId &&
                document.Backend == context.BackendInstanceId && document.ItemId == itemId && !sources.Contains(document.Source) &&
                (LyricsVersions.ProviderId(document.Source) is "kept" or "lrclib" or "lrcred" or "amll" or "zarzlrc" or "paxsenix" or "neteaselyrics" or "qqlyrics" or "kugoulyrics" or "lrcmux" or "unison" or "genius" or "lyricsplus" or "musixmatch" or "spicylyrics" or "spotify") &&
                (unavailableSources == null || document.Source == "kept" || unavailableSources.Contains(LyricsVersions.ProviderId(document.Source))))
                .Select(document => document.Id).ToArray();
            DeleteDocuments(ids);
        }
        finally { _transaction = null; _gate.Release(); }
    }

    public async Task RemoveLibrarySourceAsync(string backend, string itemId, CancellationToken token)
    {
        if (Guid.TryParse(itemId, out var nativeId)) itemId = nativeId.ToString("N");
        using (RequestTiming.Current?.Stage("lock")) await _gate.WaitAsync(token);
        try
        {
            Open();
            var ids = _documents.Values.Where(document => document.Backend == backend && document.ItemId == itemId && document.Source == "backend")
                .Select(document => document.Id).ToArray();
            DeleteDocuments(ids);
        }
        finally { _transaction = null; _gate.Release(); }
    }

    public async Task<bool> LibraryIsCurrentAsync(Guid id, long revision, CancellationToken token)
    {
        using (RequestTiming.Current?.Stage("lock")) await _gate.WaitAsync(token);
        try
        {
            Open();
            return _libraryStamps.TryGetValue(id, out var current) && current.Revision == revision;
        }
        finally { _transaction = null; _gate.Release(); }
    }

    public async Task MarkLibraryAsync(Guid id, long revision, CancellationToken token)
    {
        using (RequestTiming.Current?.Stage("lock")) await _gate.WaitAsync(token);
        try
        {
            Open();
            var readAt = DateTimeOffset.UtcNow.UtcTicks;
            Execute("INSERT INTO library_state(id,revision,read_at) VALUES($id,$revision,$read) ON CONFLICT(id) DO UPDATE SET revision=excluded.revision,read_at=excluded.read_at",
                ("$id", id.ToString("N")), ("$revision", revision), ("$read", readAt));
            _libraryStamps[id] = (revision, readAt);
        }
        finally { _transaction = null; _gate.Release(); }
    }

    /// <summary>What the index last read of each song, and when: a library song under its own id, a service song under <see cref="StampId"/>.</summary>
    internal async Task<IReadOnlyDictionary<Guid, (long Revision, long ReadAt)>> StampsAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            Open();
            return new Dictionary<Guid, (long Revision, long ReadAt)>(_libraryStamps);
        }
        finally { _transaction = null; _gate.Release(); }
    }

    /// <summary>One id for a listener's song, whichever services and pages it is known from.</summary>
    internal static Guid StampId(Guid owner, Guid recording)
    {
        Span<byte> both = stackalloc byte[32];
        owner.TryWriteBytes(both);
        recording.TryWriteBytes(both[16..]);
        return new(System.Security.Cryptography.SHA256.HashData(both).AsSpan(0, 16));
    }

    /// <summary>Forgets the songs that no longer exist, a part at a time so a search never waits long for it.</summary>
    internal async Task KeepStampsAsync(IReadOnlySet<Guid> known, CancellationToken token)
    {
        foreach (var part in (await StampsAsync(token)).Keys.Where(id => !known.Contains(id)).Chunk(2000))
        {
            await _gate.WaitAsync(token);
            try
            {
                using var transaction = Open().BeginTransaction();
                _transaction = transaction;
                foreach (var id in part) Execute("DELETE FROM library_state WHERE id=$id", ("$id", id.ToString("N")));
                transaction.Commit();
                foreach (var id in part) _libraryStamps.Remove(id);
            }
            finally { _transaction = null; _gate.Release(); }
        }
    }

    internal static string? ItemKey(Song song)
    {
        var id = song.IsLocal ? song.Id : string.IsNullOrWhiteSpace(song.ExternalProvider) || string.IsNullOrWhiteSpace(song.ExternalId)
            ? null : $"ext-{song.ExternalProvider}-song-{song.ExternalId}";
        return song.IsLocal && Guid.TryParse(id, out var native) ? native.ToString("N") : id;
    }

    internal static string AccountProvenance(ProviderAccountContext? account) => AccountProvenance(account?.AccountId, account?.Revision);
    internal static string AccountProvenance(Guid? account, long? revision) => account == null ? "public" : $"{account:N}:{revision}";

    internal static ProviderRouteRequest SourceRequest(ProtocolExecutionContext context, string providerId) => new(ProviderCapabilityKind.Lyrics,
        context.RequireActor(), new(new(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, true),
            ProviderExplicitContentPolicy.Allow, false, true, false, [providerId]), "lyrics-search-sources", context.CorrelationId,
        context.Deadline, [providerId], cancellationToken: context.CancellationToken, purpose: ProviderRoutePurpose.ManualSelection);

    private void DeleteDocuments(long[] ids)
    {
        using var transaction = _connection!.BeginTransaction();
        _transaction = transaction;
        foreach (var id in ids)
        {
            Execute("DELETE FROM documents WHERE id=$id", ("$id", id));
            if (_documents.Remove(id, out var document)) RemoveUnusedText(document.TextId);
        }
        transaction.Commit();
        if (ids.Length > 0) Interlocked.Increment(ref _revision);
    }

    // Listeners, and a song's copies on several services, often have the very same lyrics: they are kept and indexed once.
    private long StoreText(string json, RichLyrics rich)
    {
        var hash = CanonicalCatalogKeys.Hash(json);
        using var known = Command("SELECT id FROM texts WHERE hash=$hash", ("$hash", hash));
        if (known.ExecuteScalar() is long stored) return stored;
        using var add = Command("INSERT INTO texts(hash,lyrics) VALUES($hash,$lyrics) RETURNING id", ("$hash", hash), ("$lyrics", Compress(json)));
        var id = (long)add.ExecuteScalar()!;
        using var insert = Command("INSERT INTO lines(rowid,text) VALUES($row,$text)", ("$row", 0L), ("$text", ""));
        var normalized = rich.Lines.Select(line => LyricsSearchMatcher.Normalize(line.Text)).ToArray();
        for (var index = 0; index < normalized.Length; index++)
        {
            insert.Parameters["$row"].Value = (id << LineBits) + index;
            insert.Parameters["$text"].Value = normalized[index] + "\n" + (index + 1 < normalized.Length ? normalized[index + 1] : "");
            insert.ExecuteNonQuery();
        }
        return id;
    }

    private void RemoveUnusedText(long id)
    {
        if (Execute("DELETE FROM texts WHERE id=$id AND NOT EXISTS(SELECT 1 FROM documents WHERE text_id=$id)", ("$id", id)) > 0)
            Execute("DELETE FROM lines WHERE rowid BETWEEN $first AND $last", ("$first", id << LineBits), ("$last", (id << LineBits) + MostLines));
    }

    private RichLyrics ReadLyrics(long id)
    {
        using var read = Command("SELECT lyrics FROM texts WHERE id=$id", ("$id", _documents[id].TextId));
        using var payload = new MemoryStream((byte[])read.ExecuteScalar()!);
        using var decompressed = new BrotliStream(payload, CompressionMode.Decompress);
        return JsonSerializer.Deserialize<RichLyrics>(decompressed, ClientApiContract.JsonOptions)!;
    }

    private static byte[] Compress(string json)
    {
        using var output = new MemoryStream();
        using (var compressed = new BrotliStream(output, CompressionLevel.Fastest, leaveOpen: true))
            compressed.Write(Encoding.UTF8.GetBytes(json));
        return output.ToArray();
    }

    private SqliteConnection Open()
    {
        if (_connection != null) return _connection;
        Directory.CreateDirectory(options.DataDirectory);
        // The betas' index kept every copy of the same lyrics and could fill up; this one is built from the stored lyrics again.
        foreach (var old in Directory.GetFiles(options.DataDirectory, "lyrics-search-v1.db*")) File.Delete(old);
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DatabasePath, Pooling = false }.ToString());
        db.Open();
        _connection = db;
        Execute("""
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=NORMAL;
            PRAGMA cache_size=-8192;
            CREATE TABLE IF NOT EXISTS documents(id INTEGER PRIMARY KEY,owner TEXT NOT NULL,backend TEXT NOT NULL,item TEXT NOT NULL,
                recording TEXT,source TEXT NOT NULL,format TEXT NOT NULL,text_id INTEGER NOT NULL,song TEXT NOT NULL,signature TEXT NOT NULL,provenance TEXT NOT NULL,public_catalog INTEGER NOT NULL,shared_source INTEGER NOT NULL,updated_at INTEGER NOT NULL,
                UNIQUE(owner,backend,item,source));
            CREATE INDEX IF NOT EXISTS documents_text ON documents(text_id);
            CREATE TABLE IF NOT EXISTS texts(id INTEGER PRIMARY KEY,hash TEXT NOT NULL UNIQUE,lyrics BLOB NOT NULL);
            CREATE VIRTUAL TABLE IF NOT EXISTS lines USING fts5(text);
            CREATE TABLE IF NOT EXISTS library_state(id TEXT PRIMARY KEY,revision INTEGER NOT NULL,read_at INTEGER NOT NULL);
            CREATE TEMP TABLE eligible(id INTEGER PRIMARY KEY,text_id INTEGER NOT NULL);
            CREATE INDEX temp.eligible_text ON eligible(text_id);
            """);
        using (var checkpoints = Command("SELECT id,revision,read_at FROM library_state"))
        using (var checkpointReader = checkpoints.ExecuteReader())
            while (checkpointReader.Read())
                _libraryStamps[Guid.Parse(checkpointReader.GetString(0))] = (checkpointReader.GetInt64(1), checkpointReader.GetInt64(2));
        using var command = Command("SELECT id,text_id,owner,backend,item,recording,source,format,song,provenance,public_catalog,shared_source,updated_at FROM documents");
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var id = reader.GetInt64(0);
            _documents[id] = new(id, reader.GetInt64(1), Guid.Parse(reader.GetString(2)), reader.GetString(3), reader.GetString(4),
                reader.IsDBNull(5) ? null : Guid.Parse(reader.GetString(5)), reader.GetString(6), reader.GetString(7),
                JsonSerializer.Deserialize<Song>(reader.GetString(8), ClientApiContract.JsonOptions)!, reader.GetString(9), reader.GetBoolean(10), reader.GetBoolean(11), reader.GetInt64(12));
        }
        return db;
    }

    private SqliteCommand Command(string sql, params (string Name, object? Value)[] parameters)
    {
        var command = _connection!.CreateCommand();
        command.CommandText = sql;
        command.Transaction = _transaction;
        foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value ?? DBNull.Value);
        return command;
    }

    private int Execute(string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(sql, parameters);
        return command.ExecuteNonQuery();
    }

    public void Dispose() { ListenerCache.Dispose(); _connection?.Dispose(); _gate.Dispose(); }
}
