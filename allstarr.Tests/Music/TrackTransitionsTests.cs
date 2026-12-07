using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Enrichment;
using allstarr.Core.Music;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Tests;

public sealed class TrackTransitionsTests
{
    // A 20-second song at -14 LUFS: two seconds of silence, a three-second fade in, a body, a four-second fade out and
    // a second of silence, as ebur128 logs it every 100 ms.
    private static List<(double Seconds, double Momentary)> Song(double? spikeAt = null)
    {
        var frames = new List<(double, double)>();
        for (var step = 1; step <= 200; step++)
        {
            var time = step / 10.0;
            var level = time switch
            {
                <= 2 => -120.7,
                <= 5 => -60 + (time - 2) / 3 * 46,
                <= 15 => -14,
                <= 19 => -14 - (time - 15) / 4 * 46,
                _ => -120.7
            };
            if (spikeAt is { } spike && Math.Abs(time - spike) < 0.05) level = -14;
            frames.Add((Math.Round(time, 1), level));
        }
        return frames;
    }

    [Fact]
    public void A_song_with_a_fade_in_and_out_marks_where_its_audio_starts_rises_falls_and_ends()
    {
        var transitions = TrackTransitions.FromFrames(Song(), -14)!;

        // Near-silence is 30 LU under the song (-44 LUFS), full level within 10 LU (-24 LUFS).
        Assert.InRange(transitions.SoundStartMs, 2600, 3200);
        Assert.InRange(transitions.FadeInEndMs, 4300, 4500);
        Assert.InRange(transitions.FadeOutStartMs, 15800, 16000);
        Assert.InRange(transitions.SoundEndMs, 17600, 17800);
        Assert.Equal(20000, transitions.DurationMs);
        Assert.Equal(250, transitions.StepMs);
        Assert.Equal(TrackTransitions.EnvelopeSteps, transitions.StartLoudness.Count);
        Assert.Equal(TrackTransitions.EnvelopeSteps, transitions.EndLoudness.Count);
        Assert.Equal(-70, transitions.StartLoudness[0]);
        Assert.Equal(-14, transitions.StartLoudness[^1]);
        Assert.Equal(-70, transitions.EndLoudness[^1]);
        Assert.True(transitions.EndLoudness.Zip(transitions.EndLoudness.Skip(1)).All(pair => pair.First >= pair.Second));
    }

    [Fact]
    public void One_loud_moment_in_a_quiet_intro_does_not_end_the_fade_in()
    {
        var transitions = TrackTransitions.FromFrames(Song(spikeAt: 3.0), -14)!;

        Assert.InRange(transitions.FadeInEndMs, 4300, 4500);
    }

    [Fact]
    public void Silence_and_too_little_audio_have_no_transitions()
    {
        Assert.Null(TrackTransitions.FromFrames([(0.1, -120.7), (0.2, -120.7)], -70));
        Assert.Null(TrackTransitions.FromFrames([(0.1, -14)], -14));
        Assert.Null(TrackTransitions.FromFrames(Song(), double.NaN));
    }

    [Fact]
    public void Ebur128_frame_lines_give_their_time_and_momentary_loudness()
    {
        Assert.Equal((12.3, -15.2), TrackTransitions.ParseFrame(
            "[Parsed_ebur128_0 @ 0x5581] t: 12.3      TARGET:-23 LUFS    M: -15.2 S: -16.0     I: -14.9 LUFS       LRA:   5.1 LU  FTPK: -1.2 dBFS  TPK: -0.8 dBFS"));
        Assert.Equal((0.1, -120.7), TrackTransitions.ParseFrame(
            "[Parsed_ebur128_0 @ 0x5581] t: 0.1       TARGET:-23 LUFS    M:-120.7 S:-120.7     I: -70.0 LUFS       LRA:   0.0 LU"));
        Assert.Equal(-120, TrackTransitions.ParseFrame("[Parsed_ebur128_0 @ 0x1] t: 0.2 TARGET:-23 LUFS M: -inf S: -inf")!.Value.Momentary);
        Assert.Null(TrackTransitions.ParseFrame("    Integrated loudness:"));
        Assert.Null(TrackTransitions.ParseFrame("    I:         -14.9 LUFS"));
    }

    [Fact]
    public async Task The_loudness_pass_reads_every_frame_while_keeping_only_the_tail_of_its_log()
    {
        var log = new System.Text.StringBuilder();
        for (var step = 1; step <= 3000; step++)
            log.Append(System.Globalization.CultureInfo.InvariantCulture,
                $"[Parsed_ebur128_0 @ 0x1] t: {step / 10.0}  TARGET:-23 LUFS    M: -14.0 S: -14.0     I: -14.0 LUFS       LRA:   0.0 LU\n");
        log.Append("[Parsed_ebur128_0 @ 0x1] Summary:\n\n  Integrated loudness:\n    I:         -14.0 LUFS\n");
        var frames = new List<(double Seconds, double Momentary)>();

        var tail = await PromotionReplayGain.ReadBoundedAsync(new StringReader(log.ToString()), true, default, frames);

        Assert.Equal(3000, frames.Count);
        Assert.Equal(300, frames[^1].Seconds);
        Assert.True(tail.Length <= 65536);
        Assert.Contains("Integrated loudness:", tail, StringComparison.Ordinal);
    }

    [Fact]
    public void Measured_media_facts_keep_their_transitions_through_storage_and_onto_the_song()
    {
        var transitions = TrackTransitions.FromFrames(Song(), -14)!;
        var facts = new TrackMediaFacts(new("audio/flac", "flac", "flac", null, 44100, 16, 2), 1000, 20,
            new ProviderReplayGain { TrackGain = -4 })
        { Transitions = transitions };

        var payload = JsonSerializer.Serialize(facts);
        // Stored snapshots refuse names that look like media payloads, which once dropped every measured song's facts.
        allstarr.Core.Playlists.PersistenceGuard.ValidateSafeJson(payload, "PayloadJson");
        var stored = JsonSerializer.Deserialize<TrackMediaFacts>(payload)!;
        var merged = new TrackMediaFacts(new("audio/flac", "flac", "flac", null, null, null, null)).WithFallback(stored);
        var song = new Song { ExternalProvider = "deezer", ExternalId = "fixture-1" };
        merged.Apply(song);

        Assert.Equal(transitions.FadeOutStartMs, song.Transitions!.FadeOutStartMs);
        Assert.Equal(transitions.EndLoudness, song.Transitions.EndLoudness);
    }

    [Fact]
    public async Task Transitions_measured_when_a_song_is_added_are_read_back_for_the_whole_household()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var factory = new Factory(database.Options);
        var adder = Guid.NewGuid();
        var recording = Guid.NewGuid();
        var other = Guid.NewGuid();
        var now = DateTimeOffset.Parse("2026-01-02T03:04:05Z", System.Globalization.CultureInfo.InvariantCulture);
        await using (var db = factory.CreateDbContext())
        {
            db.Users.Add(new() { Id = adder, DisplayName = "Listener", Enabled = true, BackendType = "jellyfin", BackendInstanceId = "primary", BackendPrincipalId = "listener-1", CreatedAt = now, UpdatedAt = now });
            await db.SaveChangesAsync();
        }
        var first = TrackTransitions.FromFrames(Song(), -14)!;
        var later = first with { FadeOutStartMs = first.FadeOutStartMs - 500 };

        await RecordingTransitionsStore.RememberAsync(factory, adder, new Dictionary<Guid, TrackTransitions> { [recording] = first }, now, default);
        await RecordingTransitionsStore.RememberAsync(factory, adder, new Dictionary<Guid, TrackTransitions> { [recording] = first }, now.AddMinutes(1), default);
        await using (var db = factory.CreateDbContext())
        {
            Assert.Equal(1, await db.ExternalMetadataSnapshots.CountAsync());
            Assert.Equal(first.FadeInEndMs, (await RecordingTransitionsStore.ReadAsync(db, [recording, other], default))[recording].FadeInEndMs);
        }
        await RecordingTransitionsStore.RememberAsync(factory, adder, new Dictionary<Guid, TrackTransitions> { [recording] = later }, now.AddMinutes(2), default);
        await using (var db = factory.CreateDbContext())
        {
            var read = await RecordingTransitionsStore.ReadAsync(db, [recording, other], default);
            Assert.Equal(later.FadeOutStartMs, Assert.Single(read).Value.FadeOutStartMs);
        }
    }

    [Fact]
    public async Task The_loudness_pass_measures_a_real_files_fades()
    {
        var directory = Path.Combine(Path.GetTempPath(), "transitions-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "song.wav");
            WriteFadedTone(path);

            var track = Assert.Single((await new PromotionReplayGain().AnalyzeAsync([path], default)).Tracks);

            var transitions = track.Transitions!;
            Assert.InRange(transitions.SoundStartMs, 700, 1300);
            Assert.InRange(transitions.FadeInEndMs, 1500, 2600);
            Assert.InRange(transitions.FadeOutStartMs, 4400, 6000);
            Assert.InRange(transitions.SoundEndMs, 5600, 6400);
            Assert.InRange(transitions.DurationMs, 6800, 7100);
            Assert.InRange(transitions.StartLoudness[^1], -70, -10);
        }
        finally { Directory.Delete(directory, true); }
    }

    // One second of silence, a one-second fade in, three seconds of tone, a one-second fade out and one second of silence.
    private static void WriteFadedTone(string path)
    {
        const int rate = 44100;
        const int samples = rate * 7;
        using var wave = new BinaryWriter(File.Create(path));
        wave.Write(System.Text.Encoding.ASCII.GetBytes("RIFF")); wave.Write(36 + samples * 2);
        wave.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt ")); wave.Write(16); wave.Write((short)1);
        wave.Write((short)1); wave.Write(rate); wave.Write(rate * 2); wave.Write((short)2); wave.Write((short)16);
        wave.Write(System.Text.Encoding.ASCII.GetBytes("data")); wave.Write(samples * 2);
        for (var index = 0; index < samples; index++)
        {
            var time = index / (double)rate;
            var gain = time switch { < 1 => 0, < 2 => time - 1, < 5 => 1, < 6 => 6 - time, _ => 0 };
            wave.Write((short)(short.MaxValue * 0.5 * gain * gain * Math.Sin(2 * Math.PI * 1000 * index / rate)));
        }
    }

    private sealed class Factory(DbContextOptions<AllstarrDbContext> options) : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);
        public Task<AllstarrDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());
    }
}
