using System.Security.Cryptography;
using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Jobs;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Services.MusicBrainz;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Enrichment;

public sealed partial class SongReplacements
{
    // Two files of one song: their lyrics then fit both.
    private const double SameLengthSeconds = 2;

    public async Task<DurableJobCompletion> ExecuteAsync(DurableJobExecutionContext execution, CancellationToken token)
    {
        SongReplacementPayload? payload;
        try { payload = execution.Claim.Payload.Deserialize<SongReplacementPayload>(); } catch (JsonException) { payload = null; }
        if (payload == null || execution.Claim.OwnerUserId is not { } owner)
            return DurableJobCompletion.Failure("song_replacement_invalid", "The saved replacement request is invalid.");
        await using var db = await factory.CreateDbContextAsync(token);
        var row = await db.SongReplacements.SingleOrDefaultAsync(item => item.Id == payload.ReplacementId && item.JobId == execution.Claim.JobId, token);
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(item => item.Id == owner && item.Enabled && item.IsAdmin, token);
        if (row == null || user == null) return DurableJobCompletion.Cancelled();
        try
        {
            return row.State switch
            {
                Preparing => await PrepareAsync(db, row, user, execution, token),
                Replacing => await ReplaceAsync(db, row, user, token),
                Restoring => await RestoreAsync(db, row, user, token),
                _ => DurableJobCompletion.Success()
            };
        }
        catch (DbUpdateConcurrencyException)
        {
            // It was dropped from the dashboard while the new version was being prepared.
            DeleteFolder(Workspace(row.Id));
            return DurableJobCompletion.Cancelled();
        }
    }

    // Gets the chosen version, checks that it plays to its end and tags it like the file it may replace. Nothing in the
    // library is changed here; the old file is only read.
    private async Task<DurableJobCompletion> PrepareAsync(AllstarrDbContext db, SongReplacementRecord row, UserRecord user,
        DurableJobExecutionContext execution, CancellationToken token)
    {
        var claim = execution.Claim;
        var context = LibraryIndexExecution.Create(user, null, claim.CorrelationId, clock, token);
        try
        {
            // A service that didn't send it the last time is still why it takes long, so that stays on the page meanwhile.
            if (claim.AttemptNumber <= 1) await SayAsync(db, row, "Getting the new version.", token);
            PromotionRoots.RejectLinks(row.LibraryPath);
            if (!File.Exists(row.LibraryPath)) return await FailAsync(db, row, "Your file isn't there any more. Nothing was changed.");
            row.OldSha256 = await HashAsync(row.LibraryPath, token);
            row.OldFactsJson = JsonSerializer.Serialize(await DescribeAsync(row.LibraryPath, null, token));
            row.NewRecordingId = await RecordingAsync(context, row, token);

            var download = await downloads.DownloadAsync(new(row.Id, user.Id, claim.JobId, claim.CorrelationId, claim.AttemptNumber,
                row.ProviderId, row.ExternalId)
            { AnyQuality = true, Purpose = "replacement" }, token);
            if (download.Wait is { } wait)
            {
                await SayAsync(db, row, (download.Error ?? "Waiting for the service to send the new version.") +
                    " You can also stop and pick another version.", token);
                return wait;
            }
            if (download.Path == null)
            {
                if (!download.Retryable || claim.AttemptNumber >= 3)
                    return await FailAsync(db, row, (download.Error ?? "The service didn't send the new version.") + " Nothing was changed.");
                await SayAsync(db, row, "The service isn't answering right now. Trying again.", token);
                return DurableJobCompletion.Retry("song_replacement_download", download.Error);
            }

            await SayAsync(db, row, "Checking and tagging the new version.", token);
            var profile = (await profiles.GetMineAsync(context, token)).Values;
            var workspace = Workspace(row.Id);
            DeleteFolder(workspace);
            Directory.CreateDirectory(workspace);
            PromotionRoots.RejectLinks(workspace);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(workspace, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var copy = Path.Combine(workspace, "new" + Path.GetExtension(download.Path).ToLowerInvariant());
            File.Copy(download.Path, copy, true);
            LibraryBetterCopyCheck check;
            try { check = await audio.VerifyAsync(copy, token); }
            catch (Exception error) when (error is IOException or InvalidDataException)
            {
                return await FailAsync(db, row, "The version the service sent doesn't play to its end. Nothing was changed.");
            }
            var sound = new Song { Codec = check.Facts.Codec, BitDepth = check.Facts.BitDepth, SampleRate = check.Facts.SampleRate };
            if (LibraryPromotionService.AboveCeiling(sound, profile))
                copy = (await LibraryPromotionService.ApplyCeilingAsync(copy, sound, profile, conversions, token)).Path;
            var tags = await RecordingTagsAsync(row, context, profile, copy, check.Facts.DurationSeconds, token);
            try { await Task.Run(() => SongReplacementTags.Write(row.LibraryPath, copy, tags, token), token); }
            catch (Exception error) when (error is TagLib.CorruptFileException or TagLib.UnsupportedFormatException or InvalidDataException)
            {
                return await FailAsync(db, row, "The tags of your file couldn't be copied to the new version. Nothing was changed.");
            }

            var facts = await DescribeAsync(copy, check.Verdict, token);
            await PreviewAsync(row.LibraryPath, Preview(row.Id, true), Facts(row.OldFactsJson)!, token);
            await PreviewAsync(copy, Preview(row.Id, false), facts, token);
            row.NewPath = copy;
            row.NewSha256 = await HashAsync(copy, token);
            row.NewFactsJson = JsonSerializer.Serialize(facts);
            row.State = Ready;
            await SayAsync(db, row, "Ready. Listen to both before you replace yours.", token);
            return DurableJobCompletion.Success();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning("A song replacement could not be prepared ({ErrorType})", error.GetType().Name);
            return await FailAsync(db, row, "The new version couldn't be prepared. Nothing was changed.");
        }
    }

    // The recording the new file is. A damaged file is replaced by the same recording, so the song keeps the one it has.
    private async Task<Guid?> RecordingAsync(ProtocolExecutionContext context, SongReplacementRecord row, CancellationToken token)
    {
        // Playlists that asked for the clean version of a song get the explicit one from here on, so it stays the same song.
        if (row.Reason is Damaged or Clean && row.OldRecordingId is { } same) return same;
        var item = $"ext-{row.ProviderId}-song-{row.ExternalId}";
        try
        {
            await providers.RememberTrackAsync(context, item);
            return (await identities.ResolveRecordingAsync(context.RequireActor(), item, token))?.Id ?? row.OldRecordingId;
        }
        catch (Exception error) when (error is HttpRequestException or TimeoutException or InvalidOperationException or KeyNotFoundException)
        {
            logger?.LogInformation("A replacement's service song has no recording yet ({ErrorType})", error.GetType().Name);
            return row.OldRecordingId;
        }
    }

    // What is true of the new recording. Everything about the album stays as the old file has it, and nothing else about the
    // old recording does.
    private async Task<Dictionary<string, string>> RecordingTagsAsync(SongReplacementRecord row, ProtocolExecutionContext context,
        PromotionProfile profile, string copy, double? seconds, CancellationToken token)
    {
        var song = JsonSerializer.Deserialize<SongReplacementSong>(row.SongJson)!;
        var tags = new Dictionary<string, string>();
        // A damaged file is replaced by the same recording, so what the file says about that still holds.
        if (row.Reason == Damaged)
        {
            var held = await Task.Run(() => SongReplacementTags.ReadRecording(row.LibraryPath), token);
            foreach (var name in new[] { "isrc", "musicbrainz_recordingid", "advisory" })
                if (held.TryGetValue(name, out var value)) tags[name] = value;
        }
        else if (await MusicBrainzAsync(song.Isrc, token) is { } recording) tags["musicbrainz_recordingid"] = recording;
        if (song.Isrc is { Length: > 0 } isrc) tags["isrc"] = isrc;
        if (song.Rating is { Length: > 0 } rating) tags["advisory"] = rating;

        var known = new Song
        {
            Title = song.Title,
            Artist = song.Artist,
            Album = song.Album ?? row.Album ?? "",
            Isrc = song.Isrc,
            ExternalProvider = row.ProviderId,
            ExternalId = row.ExternalId,
            ExplicitContentLyrics = song.Rating switch { "explicit" => 1, "clean" => 3, _ => null }
        };
        var own = LyricsOf(row.LibraryPath);
        var text = profile.LyricsMode == "off" ? own : await LyricsForAsync(context, known, row, seconds, token) ??
            (seconds is { } length && Facts(row.OldFactsJson)?.DurationSeconds is { } before && Math.Abs(length - before) <= SameLengthSeconds ? own : null);
        if (text != null) tags["lyrics"] = LyricsTiming.TagContent(text);
        if (text != null && LyricsTiming.HasWordTimes(text)) tags["wordlyrics"] = text;
        // A song that had its lyrics in a file beside it gets the new ones there too: the media server reads that file first.
        if (text != null && (profile.LyricsMode is "both" or ".lrc" || LibraryFileLyrics.HasFileBeside(row.LibraryPath)))
            await File.WriteAllTextAsync(Path.ChangeExtension(copy, ".lrc"), text, token);

        if (replayGain != null)
            try
            {
                foreach (var (name, value) in (await replayGain.AnalyzeAsync([copy], token)).Tracks[0].Tags) tags[name] = value;
            }
            // The song then plays at its own loudness, as one without these tags always does.
            catch (Exception error) when (error is IOException or TimeoutException or InvalidDataException or InvalidOperationException) { }

        if (artwork != null && !HasCover(row.LibraryPath))
            try
            {
                var cover = (await artwork.ResolveArtworkAsync($"ext-{row.ProviderId}-song-{row.ExternalId}", context, token))?.Content;
                if (PromotionCover.IsCover(cover)) tags["cover"] = Convert.ToBase64String(PromotionCover.Embedded(cover, profile.EmbeddedCoverSize));
            }
            catch (Exception error) when (error is HttpRequestException or TimeoutException) { }
        return tags;
    }

    private async Task<string?> LyricsForAsync(ProtocolExecutionContext context, Song song, SongReplacementRecord row, double? seconds, CancellationToken token)
    {
        if (lyrics == null || seconds is not > 0) return null;
        try
        {
            // What was found for the clean version doesn't answer for the explicit one, though both are one song.
            var asked = row.Reason == Clean ? row.Id : row.NewRecordingId ?? row.Id;
            return await LibraryPromotionService.FindLyricsAsync(lyrics, context, song, asked.ToString("N"),
                (long)(seconds.Value * 1000), token);
        }
        catch (Exception error) when (error is HttpRequestException or TimeoutException or InvalidOperationException) { return null; }
    }

    private async Task<string?> MusicBrainzAsync(string? isrc, CancellationToken token)
    {
        if (musicBrainz == null || string.IsNullOrWhiteSpace(isrc)) return null;
        try { return Guid.TryParse((await musicBrainz.LookupByIsrcAsync(isrc, token))?.Id, out var id) ? id.ToString("D") : null; }
        catch (Exception error) when (error is MusicBrainzLookupException or HttpRequestException or TimeoutException or JsonException) { return null; }
    }

    // A song's lyrics as its file has them, or else as the lyrics file beside it does.
    private static string? LyricsOf(string path)
    {
        if (LibraryFileLyrics.Own(path) is { } own) return own;
        var beside = Path.ChangeExtension(path, ".lrc");
        try { return File.Exists(beside) && File.ReadAllText(beside) is { } text && !string.IsNullOrWhiteSpace(text) ? text : null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static bool HasCover(string path)
    {
        try
        {
            using var file = TagLib.File.Create(path, TagLib.ReadStyle.PictureLazy);
            return file.Tag.Pictures.Length > 0;
        }
        catch (Exception error) when (error is TagLib.CorruptFileException or TagLib.UnsupportedFormatException) { return true; }
    }

    private async Task<SongReplacementFile> DescribeAsync(string path, string? check, CancellationToken token)
    {
        LibraryBetterCopyFacts? facts = null;
        try { facts = await audio.ReadAsync(path, token); }
        catch (Exception error) when (error is IOException or InvalidDataException) { }
        var (isrc, rating) = await Task.Run<(string?, string?)>(() =>
        {
            try
            {
                using var file = TagLib.File.Create(path, TagLib.ReadStyle.PictureLazy);
                return (file.Tag.ISRC, TagLibManagedTagFileMutator.ReadAdvisory(path));
            }
            catch (Exception error) when (error is TagLib.CorruptFileException or TagLib.UnsupportedFormatException) { return (null, null); }
        }, token);
        return new(facts?.Format ?? Path.GetExtension(path).TrimStart('.').ToLowerInvariant(), facts?.Codec, facts?.BitDepth, facts?.SampleRate,
            facts?.Bitrate, facts?.DurationSeconds, new FileInfo(path).Length, string.IsNullOrWhiteSpace(isrc) ? null : isrc,
            string.IsNullOrEmpty(rating) ? null : rating, await Task.Run(() => LyricsOf(path) != null, token), check);
    }

    // Some browsers can't play Apple Lossless or Dolby files. The compare screen then plays a copy they all can.
    private async Task PreviewAsync(string path, string preview, SongReplacementFile file, CancellationToken token)
    {
        if (file.Codec is null or "flac" or "mp3" or "aac" or "opus" or "vorbis" || file.Codec.StartsWith("pcm_", StringComparison.Ordinal)) return;
        try
        {
            await ProviderAudioTranscoder.ConvertFileAsync(path, preview, new(new("audio/" + file.Format, file.Format, file.Codec),
                new ProviderMediaFormat("audio/flac", "flac", "flac"), "flac", "flac"), conversions, token);
        }
        // The file itself is offered then; a browser that can't play it says so.
        catch (Exception error) when (error is IOException or ArgumentException) { if (File.Exists(preview)) File.Delete(preview); }
    }

    private async Task SayAsync(AllstarrDbContext db, SongReplacementRecord row, string message, CancellationToken token)
    {
        row.Message = Clip(message, 1000);
        Touch(row);
        await db.SaveChangesAsync(token);
    }

    private async Task<DurableJobCompletion> FailAsync(AllstarrDbContext db, SongReplacementRecord row, string message)
    {
        DeleteFolder(Workspace(row.Id));
        row.NewPath = null;
        row.State = Failed;
        await SayAsync(db, row, message, CancellationToken.None);
        return DurableJobCompletion.Failure("song_replacement_failed", row.Message);
    }

    private static async Task<string> HashAsync(string path, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token));
    }
}
