using System.Text.Json;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Enrichment;

/// <summary>What Allstarr has stored about a song that its tags are made from.</summary>
internal sealed record SharedTagDetails(IReadOnlyList<SharedTagMetadata> Captured, LibraryTrackRecord? Library, DateTimeOffset LatestAt)
{
    /// <summary>Each source's newest genres.</summary>
    public IReadOnlyList<SharedTagBatch> Batches { get; } = Captured.SelectMany(item => item.Batches).GroupBy(item => item.Source)
        .Select(group => group.FirstOrDefault(batch => batch.Tags.Count > 0) ?? group.First()).ToArray();

    public IReadOnlyList<string> ArtistKeys { get; } = Captured.SelectMany(item => item.ArtistKeys).Distinct().ToArray();

    // An artist's name is never a tag of their song.
    public IReadOnlyList<string> ArtistNames { get; } = Captured.SelectMany(item => item.ArtistNames)
        .DefaultIfEmpty(Library?.Artist ?? "").ToArray();

    /// <summary>Whether saving these details would leave the song's tags and artists as they are.</summary>
    public bool AlreadyIn(SharedTagDocument saved)
    {
        var sources = Batches.Select(batch => batch.Source).ToHashSet(StringComparer.Ordinal);
        return ArtistKeys.All(saved.ArtistKeys.Contains) &&
            Undated(SharedTagNormalization.Evidence(Batches, ArtistNames))
                .SetEquals(Undated(saved.Evidence.Where(item => sources.Contains(item.Source))));

        static HashSet<SharedTagEvidence> Undated(IEnumerable<SharedTagEvidence> evidence) =>
            evidence.Select(item => item with { FetchedAt = default }).ToHashSet();
    }

    public static async Task<SharedTagDetails> ReadAsync(AllstarrDbContext db, Guid recording, CancellationToken token)
    {
        var snapshots = await (from snapshot in db.ExternalMetadataSnapshots.AsNoTracking()
                               join identity in db.ProviderTrackIdentities on snapshot.ProviderTrackIdentityId equals identity.Id
                               where identity.CanonicalRecordingId == recording && identity.Verification == ProviderIdentityVerification.Verified &&
                                   identity.VerificationMethod != "automatic-suggestion" && identity.VerificationMethod != "manual-released" &&
                                   identity.VerificationMethod != "manual-replaced" && identity.VerificationMethod != "superseded" &&
                                   (snapshot.ResourceKind == "track" || snapshot.ResourceKind == "playback-metadata")
                               orderby snapshot.RetrievedAt descending
                               select snapshot).Take(100).ToArrayAsync(token);
        var captured = new List<SharedTagMetadata>();
        foreach (var snapshot in snapshots) Capture(snapshot.ProviderId, snapshot.PayloadJson, snapshot.RetrievedAt);
        var library = await db.LibraryTracks.AsNoTracking().FirstOrDefaultAsync(item => item.CanonicalRecordingId == recording, token);
        var kept = await db.Set<RecordingKeptRouteEntity>().AsNoTracking().FirstOrDefaultAsync(item => item.CanonicalRecordingId == recording, token);
        if (kept?.DisplayMetadataJson is { } metadata) Capture("library", metadata, kept.CreatedAt);
        return new(captured, library, snapshots.Select(item => item.RetrievedAt).Append(library?.UpdatedAt ?? DateTimeOffset.MinValue)
            .Append(kept?.UpdatedAt ?? DateTimeOffset.MinValue).Max());

        void Capture(string source, string json, DateTimeOffset at)
        {
            try { captured.Add(SharedTagMetadata.Read(source, json, at)); }
            catch (JsonException) { }
        }
    }
}
