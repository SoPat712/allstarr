using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using allstarr.Core.Intelligence;
using allstarr.Models.Domain;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Music;

/// <summary>
/// The plays a mix is made from. Imported history can be a hundred thousand plays and more of a few thousand songs, so the
/// plays of a song share one copy of its names, and the songs are only told apart once however many rankings ask.
/// </summary>
internal static class MixHistory
{
    // "history-import:" and the import's id, all that taste reads of where a play came from.
    private const int ImportKeyLength = 47;

    private static readonly ConditionalWeakTable<ListeningEventRecord[], ILookup<string, ListeningEventRecord[]>> Songs = [];

    internal static async Task<ListeningEventRecord[]> ReadAsync(IQueryable<ListeningEventRecord> plays,
        Func<ListeningEventRecord, bool> include, CancellationToken token)
    {
        var texts = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<ListeningEventRecord>();
        await foreach (var play in plays.AsAsyncEnumerable().WithCancellation(token))
        {
            if (!include(play)) continue;
            play.Protocol = Shared(play.Protocol)!;
            play.BackendInstanceId = Shared(play.BackendInstanceId)!;
            play.SourceKind = Shared(play.SourceKind)!;
            play.ClientClass = Shared(play.ClientClass);
            play.DeviceClass = Shared(play.DeviceClass);
            play.ProviderId = Shared(play.ProviderId);
            play.TrackReference = Shared(play.TrackReference)!;
            play.ProviderTrackReference = Shared(play.ProviderTrackReference);
            play.Title = Shared(play.Title);
            play.Artist = Shared(play.Artist);
            play.Album = Shared(play.Album);
            play.AlbumArtist = Shared(play.AlbumArtist);
            play.Isrc = Shared(play.Isrc);
            play.RecordingMusicBrainzId = Shared(play.RecordingMusicBrainzId);
            play.ImportProvenance = Shared(play.ImportProvenance is { Length: > ImportKeyLength } source ? source[..ImportKeyLength] : play.ImportProvenance);
            // Only a play heard here is looked up by its own key.
            if (play.SourceKind != "protocol") play.OccurrenceKey = "";
            result.Add(play);
        }
        return result.ToArray();

        string? Shared(string? text)
        {
            if (text == null) return null;
            if (texts.TryGetValue(text, out var known)) return known;
            texts.Add(text);
            return text;
        }
    }

    /// <summary>The plays under each key a song can be recognized by, each song's plays together.</summary>
    internal static ILookup<string, ListeningEventRecord[]> PlaysBySong(ListeningEventRecord[] plays) => Songs.GetValue(plays, all => all
        .GroupBy(play => (play.TrackReference, play.CanonicalRecordingId, play.Title, play.Artist, play.Isrc))
        .SelectMany(song =>
        {
            var heard = song.ToArray();
            return PersonalMixRules.IdentityKeys(new Song
            {
                Id = song.Key.TrackReference,
                CanonicalRecordingId = song.Key.CanonicalRecordingId,
                Title = song.Key.Title ?? "",
                Artist = song.Key.Artist ?? "",
                Isrc = song.Key.Isrc
            }).Distinct().Select(key => (Key: key, Plays: heard));
        }).ToLookup(item => item.Key, item => item.Plays));
}

/// <summary>
/// Says whether the imported plays changed while a mix was being made. Each play is hashed by itself and the hashes are
/// added up, so the order they are read in doesn't matter and the history is never held as one text.
/// </summary>
internal sealed class MixHistoryStamp(bool imported) : IDisposable
{
    private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private UInt128 total;
    private int count;

    internal void Add(ListeningEventRecord play)
    {
        hash.AppendData(Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"{play.Id:N}|{play.Revision}|{play.UpdatedAt.UtcTicks}|{play.CanonicalRecordingId}|{play.LibraryTrackId}|{play.TrackReference}")));
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        hash.GetHashAndReset(digest);
        total = unchecked(total + BitConverter.ToUInt128(digest));
        count++;
    }

    public override string ToString() => FormattableString.Invariant($"{imported}:{count}:{total:x32}");
    public void Dispose() => hash.Dispose();
}
