using allstarr.Core.Music;
using allstarr.Core.Playback;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace allstarr.Core.Enrichment;

public sealed record PromotionReplayGainTrack(string Path, double GainDb, double Peak, TrackTransitions? Transitions = null)
{
    public IReadOnlyDictionary<string, string> Tags => new Dictionary<string, string>
    {
        ["REPLAYGAIN_TRACK_GAIN"] = PromotionReplayGain.FormatGain(GainDb),
        ["REPLAYGAIN_TRACK_PEAK"] = PromotionReplayGain.FormatPeak(Peak)
    };
}

public sealed record PromotionReplayGainResult(
    IReadOnlyList<PromotionReplayGainTrack> Tracks, double AlbumGainDb, double AlbumPeak)
{
    public IReadOnlyDictionary<string, string> AlbumTags => new Dictionary<string, string>
    {
        ["REPLAYGAIN_ALBUM_GAIN"] = PromotionReplayGain.FormatGain(AlbumGainDb),
        ["REPLAYGAIN_ALBUM_PEAK"] = PromotionReplayGain.FormatPeak(AlbumPeak)
    };
}

// One song's measurement, kept so a measurement that was stopped part way through can go on from the next song.
public sealed record PromotionReplayGainMeasurement(double GainDb, double Peak, double? Loudness,
    IReadOnlyList<(double Seconds, double Momentary)> Frames, string? ChannelMap = null);

public sealed class PromotionReplayGain(MediaConversionGate? conversions = null)
{
    public const double TargetLufs = -18;
    private const int MaximumTracks = 256;
    private const int MaximumOutputCharacters = 65536;
    private readonly MediaConversionGate conversionGate = conversions ?? new();

    // Songs found in `measured` are not decoded again while their file is unchanged; songs measured now are added to it.
    public async Task<PromotionReplayGainResult> AnalyzeAsync(
        IReadOnlyList<string> paths, CancellationToken cancellationToken,
        IDictionary<string, PromotionReplayGainMeasurement>? measured = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count is < 1 or > MaximumTracks)
            throw new ArgumentException($"ReplayGain requires between 1 and {MaximumTracks} files.", nameof(paths));
        var sources = paths.Select(Path.GetFullPath).ToArray();
        if (sources.Any(path => !System.IO.File.Exists(path)))
            throw new FileNotFoundException("A ReplayGain source file is missing.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // Generous for long albums: each pass has its own limit, this only stops one that never ends.
        deadline.CancelAfter(TimeSpan.FromHours(4));
        try
        {
            var tracks = new List<PromotionReplayGainTrack>(sources.Length);
            var mappings = new List<string>(sources.Length);
            var blocks = new List<double>();
            var framesComplete = true;
            var measuring = System.Diagnostics.Stopwatch.StartNew();
            foreach (var source in sources)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var key = MeasurementKey(source);
                if (measured == null || !measured.TryGetValue(key, out var song))
                {
                    var map = sources.Length > 1 ? await ReadChannelMapAsync(source, deadline.Token) : null;
                    // The same pass logs each 100 ms frame, which marks where the song fades in and out.
                    var frames = new List<(double Seconds, double Momentary)>();
                    var result = await MeasureAsync(
                        ["-threads", "1", "-protocol_whitelist", "file,pipe", "-i", source,
                            "-map", "0:a:0", "-af", "ebur128=peak=true:framelog=info"], deadline.Token, frames);
                    song = new(result.GainDb, result.Peak, result.Loudness, frames, map);
                    if (measured != null) measured[key] = song;
                }
                if (sources.Length > 1) mappings.Add(song.ChannelMap ?? await ReadChannelMapAsync(source, deadline.Token));
                tracks.Add(new(source, song.GainDb, song.Peak,
                    song.Loudness is { } loudness ? TrackTransitions.FromFrames(song.Frames, loudness) : null));
                if (song.Frames.Count == 0) framesComplete = false;
                blocks.AddRange(song.Frames.Select(frame => frame.Momentary));
            }

            if (tracks.Count == 1) return new(tracks, tracks[0].GainDb, tracks[0].Peak);
            // True peak belongs to the original audio, before common PCM resampling.
            var albumPeak = tracks.Max(track => track.Peak);
            // Each song's 100 ms momentary values are the 400 ms gating blocks of ITU-R BS.1770, so the album's loudness
            // follows from them without decoding the whole album a second time (a 7-hour soundtrack ran out of time).
            if (framesComplete && AlbumLoudness(blocks) is { } albumLoudness)
                return new(tracks, TargetLufs - albumLoudness, albumPeak);
            var arguments = new List<string>();
            foreach (var source in sources)
                arguments.AddRange(["-threads", "1", "-protocol_whitelist", "file,pipe", "-i", source]);
            arguments.AddRange(["-filter_complex", BuildAlbumFilter(mappings), "-map", "[analysis]"]);
            // Decoding every song again takes about as long as measuring them did; the limit follows the album's length.
            var album = await MeasureAsync(arguments, deadline.Token,
                limit: TimeSpan.FromTicks(Math.Max(TimeSpan.FromMinutes(15).Ticks, measuring.Elapsed.Ticks * 3)));
            return new(tracks, album.GainDb, albumPeak);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException("ReplayGain analysis exceeded its time limit.");
        }
    }

    // A song's file as it is now: writing its tags changes both, so a measurement of an older state is not reused.
    internal static string MeasurementKey(string path)
    {
        var file = new FileInfo(path);
        return string.Create(CultureInfo.InvariantCulture, $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}");
    }

    /// <summary>
    /// Integrated loudness (LUFS) of 400 ms gating blocks taken every 100 ms, as ITU-R BS.1770 gates them: blocks under
    /// -70 LUFS are dropped, then those more than 10 LU under the mean of the rest. Null when nothing is left.
    /// </summary>
    internal static double? AlbumLoudness(IReadOnlyCollection<double> blockLoudness)
    {
        static double Energy(double lufs) => Math.Pow(10, (lufs + 0.691) / 10);
        static double Lufs(double energy) => -0.691 + 10 * Math.Log10(energy);
        var audible = blockLoudness.Where(value => double.IsFinite(value) && value > -70).ToArray();
        if (audible.Length == 0) return null;
        var relativeGate = Lufs(audible.Average(Energy)) - 10;
        var gated = audible.Where(value => value > relativeGate).ToArray();
        return gated.Length == 0 ? null : Lufs(gated.Average(Energy));
    }

    public static string FormatGain(double gainDb) =>
        gainDb.ToString("+0.00;-0.00;+0.00", CultureInfo.InvariantCulture) + " dB";

    public static string FormatPeak(double peak) => peak.ToString("0.00000000", CultureInfo.InvariantCulture);

    internal static (double GainDb, double Peak) ParseSummary(string output)
    {
        var (gain, peak, _) = ParseLoudness(output);
        return (gain, peak);
    }

    /// <summary>The gain and true peak, plus the integrated loudness itself when the audio is not silent.</summary>
    internal static (double GainDb, double Peak, double? Loudness) ParseLoudness(string output)
    {
        var matches = Regex.Matches(output,
            @"Integrated loudness:\s*I:\s*(?<loudness>\S+)\s+LUFS[\s\S]*?True peak:\s*Peak:\s*(?<peak>\S+)\s+dBFS",
            RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        if (matches.Count == 0) throw new InvalidDataException("ReplayGain returned no complete loudness and true peak summary.");
        var summary = matches[^1];
        var peakText = summary.Groups["peak"].Value;
        if (!double.TryParse(summary.Groups["loudness"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var loudness) ||
            !double.IsFinite(loudness) || loudness is < -120 or > 30)
            throw new InvalidDataException("ReplayGain returned invalid integrated loudness.");
        if (peakText.Equals("-inf", StringComparison.OrdinalIgnoreCase)) return (0, 0, null);
        if (!double.TryParse(peakText, NumberStyles.Float, CultureInfo.InvariantCulture, out var peakDb) ||
            !double.IsFinite(peakDb) || peakDb is < -1000 or > 100)
            throw new InvalidDataException("ReplayGain returned invalid true peak.");
        return (loudness <= -70 ? 0 : TargetLufs - loudness, Math.Pow(10, peakDb / 20), loudness <= -70 ? null : loudness);
    }

    internal static string BuildAlbumFilter(int tracks) =>
        BuildAlbumFilter(Enumerable.Repeat("FL=c0|FR=c1", tracks).ToArray());

    internal static string BuildAlbumFilter(IReadOnlyList<string> mappings)
    {
        if (mappings.Count is < 2 or > MaximumTracks) throw new ArgumentOutOfRangeException(nameof(mappings));
        var filter = new StringBuilder();
        for (var index = 0; index < mappings.Count; index++)
            filter.Append(CultureInfo.InvariantCulture,
                $"[{index}:a:0]aresample=48000,pan=7.1|{mappings[index]},aformat=sample_fmts=dbl,asetpts=PTS-STARTPTS[a{index}];");
        for (var index = 0; index < mappings.Count; index++) filter.Append(CultureInfo.InvariantCulture, $"[a{index}]");
        filter.Append(CultureInfo.InvariantCulture,
            $"concat=n={mappings.Count}:v=0:a=1,ebur128=peak=true:framelog=verbose[analysis]");
        return filter.ToString();
    }

    internal static string ChannelMap(string? layout, int channels)
    {
        string[]? names = layout switch
        {
            "mono" => ["FC"],
            "stereo" => ["FL", "FR"],
            "2.1" => ["FL", "FR", "LFE"],
            "3.0" => ["FL", "FR", "FC"],
            "4.0" => ["FL", "FR", "FC", "BC"],
            "quad" => ["FL", "FR", "BL", "BR"],
            "quad(side)" => ["FL", "FR", "SL", "SR"],
            "5.0" => ["FL", "FR", "FC", "BL", "BR"],
            "5.0(side)" => ["FL", "FR", "FC", "SL", "SR"],
            "5.1" => ["FL", "FR", "FC", "LFE", "BL", "BR"],
            "5.1(side)" => ["FL", "FR", "FC", "LFE", "SL", "SR"],
            "7.1" => ["FL", "FR", "FC", "LFE", "BL", "BR", "SL", "SR"],
            null or "" or "unknown" when channels == 1 => ["FC"],
            null or "" or "unknown" when channels == 2 => ["FL", "FR"],
            _ => null
        };
        // A back-center channel cannot be mapped at unity into a layout without it.
        if (names is null || names.Length != channels || names.Contains("BC"))
            throw new InvalidDataException("The album channel layout cannot be measured without changing its loudness.");
        return string.Join('|', names.Select((name, index) => $"{name}=c{index}"));
    }

    private async Task<string> ReadChannelMapAsync(string path, CancellationToken token)
    {
        var output = await RunAsync("ffprobe", ["-v", "error", "-threads", "1", "-protocol_whitelist", "file,pipe",
            "-select_streams", "a:0", "-show_entries", "stream=channels,channel_layout", "-of", "json", path],
            TimeSpan.FromSeconds(20), token);
        using var document = JsonDocument.Parse(output.Output);
        if (!document.RootElement.TryGetProperty("streams", out var streams) || streams.GetArrayLength() != 1)
            throw new InvalidDataException("The ReplayGain source has no audio stream.");
        var stream = streams[0];
        return ChannelMap(stream.TryGetProperty("channel_layout", out var layout) ? layout.GetString() : null,
            stream.GetProperty("channels").GetInt32());
    }

    private async Task<(double GainDb, double Peak, double? Loudness)> MeasureAsync(IEnumerable<string> input, CancellationToken token,
        List<(double Seconds, double Momentary)>? frames = null, TimeSpan? limit = null)
    {
        List<string> arguments = ["-hide_banner", "-nostdin", "-v", "info", "-nostats", "-xerror",
            "-filter_threads", "1", "-filter_complex_threads", "1"];
        arguments.AddRange(input);
        arguments.AddRange(["-vn", "-sn", "-dn", "-threads", "1", "-f", "null", "-"]);
        var output = await RunAsync("ffmpeg", arguments, limit ?? TimeSpan.FromMinutes(15), token, frames);
        return ParseLoudness(output.Errors);
    }

    private async Task<(string Output, string Errors)> RunAsync(
        string executable, IEnumerable<string> arguments, TimeSpan duration, CancellationToken token,
        List<(double Seconds, double Momentary)>? frames = null)
    {
        token.ThrowIfCancellationRequested();
        using var capacity = executable == "ffmpeg" ? await conversionGate.EnterAsync(token) : null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(duration);
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? executable : "nice")
        { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        if (!OperatingSystem.IsWindows())
            foreach (var argument in new[] { "-n", "19", executable }) start.ArgumentList.Add(argument);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("The ReplayGain process could not start.");
        using var registration = timeout.Token.Register(() => Stop(process));
        var output = ReadProcessOutputAsync(process.StandardOutput, false, process, timeout.Token);
        var errors = ReadProcessOutputAsync(process.StandardError, true, process, timeout.Token, frames);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            await Task.WhenAll(output, errors);
            timeout.Token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0) throw new IOException("The ReplayGain process could not read the audio.");
            return (await output, await errors);
        }
        finally
        {
            Stop(process);
            await process.WaitForExitAsync(CancellationToken.None);
            timeout.Cancel();
            try { await Task.WhenAll(output, errors); }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (InvalidDataException) { }
        }
    }

    private static async Task<string> ReadProcessOutputAsync(StreamReader reader, bool keepTail, Process process, CancellationToken token,
        List<(double Seconds, double Momentary)>? frames = null)
    {
        try { return await ReadBoundedAsync(reader, keepTail, token, frames); }
        catch
        {
            Stop(process);
            throw;
        }
    }

    internal static async Task<string> ReadBoundedAsync(TextReader reader, bool keepTail, CancellationToken token,
        List<(double Seconds, double Momentary)>? frames = null)
    {
        var result = new StringBuilder();
        var line = new StringBuilder();
        var buffer = new char[4096];
        int count;
        while ((count = await reader.ReadAsync(buffer, token)) > 0)
        {
            if (!keepTail && result.Length + count > MaximumOutputCharacters)
                throw new InvalidDataException("The ReplayGain process output exceeded its limit.");
            result.Append(buffer, 0, count);
            if (result.Length > MaximumOutputCharacters) result.Remove(0, result.Length - MaximumOutputCharacters);
            // Frame lines are read as they pass, since only the tail of the whole log is kept.
            if (frames != null)
                for (var index = 0; index < count; index++)
                {
                    var character = buffer[index];
                    if (character is '\n' or '\r')
                    {
                        if (line.Length > 0 && TrackTransitions.ParseFrame(line.ToString()) is { } frame) frames.Add(frame);
                        line.Clear();
                    }
                    else if (line.Length < 1024) line.Append(character);
                }
        }
        if (frames != null && line.Length > 0 && TrackTransitions.ParseFrame(line.ToString()) is { } final) frames.Add(final);
        return result.ToString();
    }

    private static void Stop(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }
}
