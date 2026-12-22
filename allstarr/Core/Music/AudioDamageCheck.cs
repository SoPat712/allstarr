using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace allstarr.Core.Music;

/// <summary>A stretch of a song that cannot be read, in milliseconds from the start of the file.</summary>
public sealed record AudioDamageRange(
    [property: JsonPropertyName("startMs")] long StartMs,
    [property: JsonPropertyName("endMs")] long EndMs);

public enum AudioDamageState { Ok, Damaged, Unknown }

public sealed record AudioDamageResult(AudioDamageState State, IReadOnlyList<AudioDamageRange> Ranges)
{
    public static AudioDamageResult Ok { get; } = new(AudioDamageState.Ok, []);
    /// <summary>The file gives no reliable way to tell, so nothing is claimed about it.</summary>
    public static AudioDamageResult Unknown { get; } = new(AudioDamageState.Unknown, []);
}

/// <summary>
/// Reads one audio file, changing nothing, and says whether audio is missing from it: a hole inside the song, or an end
/// well before the length the file's own headers claim. A decoder's complaints are never taken as damage, because
/// perfectly good files cause them (tags after the audio, a first MP3 frame that leans on data before it, encoder
/// delay). Each format is judged by what the file itself says should be there, and one that does not say is unknown:
/// <list type="bullet">
/// <item>FLAC: every frame carries its own sample number and checksum, so a jump between two good frames is audio that
/// is in the file but unreadable.</item>
/// <item>AAC and ALAC in MP4: the sample table lists every frame with its time. A listed frame that does not decode is
/// missing audio; a jump in the times alone is an edit and is not.</item>
/// <item>MP3: frames say nothing about their place, so unreadable bytes between them count only when the frame count in
/// the file's header (Xing, Info or VBRI) is short by about as much audio as those bytes held.</item>
/// <item>Ogg (Opus and Vorbis): pages are numbered, checksummed and carry the time they end at, so lost pages show
/// where and how much. Nothing in the file tells its length, so a cut end stays unknown.</item>
/// <item>WAV and AIFF: raw samples have nothing to check inside, so only a data chunk shorter than its header says
/// counts.</item>
/// </list>
/// </summary>
public sealed partial class AudioDamageCheck
{
    internal const int MaximumRanges = 20;
    // Damage this close together is one bad stretch to a listener.
    private const long MergeWithinMs = 1000;
    // Encoder delay, padding and rounded header lengths all stay well under a second at either end of a song.
    private const double EdgeMs = 1000;
    // Times are read in microseconds; the smallest real hole is one frame, a few milliseconds at the very least.
    private const double RoundingMs = 2;
    // A decoder that trips this often is one that can't read this kind of file, which says nothing about the file.
    private const int ImplausibleHoles = 50;

    /// <summary>How long one read of a file may take before it is given up on as unknown.</summary>
    internal TimeSpan Limit { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Judges the file at <paramref name="path"/>. Damage is only reported when a second full read finds the same: a
    /// slow disk or a dropped network share can cut one read short. Throws <see cref="IOException"/> when the file can't
    /// be read, or reads differently each time.
    /// </summary>
    public async Task<AudioDamageResult> CheckAsync(string path, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(Limit);
        try
        {
            var first = await ReadAsync(path, limit.Token);
            if (first.State != AudioDamageState.Damaged) return first;
            var second = await ReadAsync(path, limit.Token);
            return second.State == first.State && second.Ranges.SequenceEqual(first.Ranges) ? first
                : throw new IOException("The file read differently the second time.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return AudioDamageResult.Unknown; }
    }

    private static async Task<AudioDamageResult> ReadAsync(string path, CancellationToken token)
    {
        using var file = new AudioBytes(path);
        var start = AfterLeadingTags(file);
        switch (Identify(file, start))
        {
            case Container.Flac: return await ReadFramesAsync(path, numberedFrames: true, cutShort: false, token);
            case Container.Mp4: return await ReadFramesAsync(path, numberedFrames: false, AtomsCutShort(file), token);
            case Container.Ogg: return await Task.Run(() => ReadOgg(file, token), token);
            case Container.Wave: return ReadWave(file);
            case Container.Aiff: return ReadAiff(file);
            default: return await Task.Run(() => ReadMpeg(file, start, token), token);
        }
    }

    private enum Container { Other, Flac, Mp4, Ogg, Wave, Aiff }

    // By content: a file's extension is whatever somebody named it.
    private static Container Identify(AudioBytes file, long start)
    {
        Span<byte> head = stackalloc byte[12];
        if (!file.Read(start, head)) return Container.Other;
        if (head.StartsWith("fLaC"u8)) return Container.Flac;
        if (head[4..8].SequenceEqual("ftyp"u8)) return Container.Mp4;
        if (head.StartsWith("OggS"u8)) return Container.Ogg;
        if (head.StartsWith("RIFF"u8) && head[8..].SequenceEqual("WAVE"u8)) return Container.Wave;
        if (head.StartsWith("FORM"u8) && (head[8..].SequenceEqual("AIFF"u8) || head[8..].SequenceEqual("AIFC"u8))) return Container.Aiff;
        return Container.Other;
    }

    /// <summary>
    /// Lists the packets and the frames they decode to. With <paramref name="numberedFrames"/> a frame's time comes from
    /// the frame itself; otherwise it comes from the container, and only packets that decode to nothing make a hole.
    /// </summary>
    private static async Task<AudioDamageResult> ReadFramesAsync(string path, bool numberedFrames, bool cutShort, CancellationToken token)
    {
        var header = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!await ProbeAsync(["-show_entries", "stream=codec_name,sample_rate,duration", path], line =>
            {
                if (header.Count == 0 && line.StartsWith("stream|", StringComparison.Ordinal))
                    foreach (var (name, value) in Fields(line)) header[name] = value;
            }, token)) return AudioDamageResult.Unknown;
        if (header.GetValueOrDefault("codec_name") is not ("flac" or "aac" or "alac") || Number(header, "sample_rate") is not { } rate || rate <= 0)
            return AudioDamageResult.Unknown;
        var claimed = Number(header, "duration") * 1000;

        var holes = new List<(double Start, double End)>();
        double? end = null, firstSilent = null;
        bool waiting = false, silent = false, incoherent = false;
        // A FLAC frame that fails its own checksum is dropped here as the strictest players drop it. The option has to
        // come before the file, and is left out for MP4, whose frames carry no checksum.
        string[] strict = numberedFrames ? ["-err_detect:a", "crccheck+explode"] : [];
        if (!await ProbeAsync([.. strict, "-show_packets", "-show_frames", "-show_entries",
                "packet=pts_time,flags:frame=pts_time,nb_samples", path], line =>
            {
                if (line.StartsWith("packet|", StringComparison.Ordinal))
                {
                    if (waiting) silent = true;
                    var packet = Fields(line);
                    // The container marks packets outside its edit list, which are meant to stay silent.
                    waiting = packet.GetValueOrDefault("flags")?.Contains('D', StringComparison.Ordinal) != true;
                    if (waiting && end == null) firstSilent ??= Number(packet, "pts_time") * 1000;
                }
                else if (line.StartsWith("frame|", StringComparison.Ordinal))
                {
                    var frame = Fields(line);
                    var at = Number(frame, "pts_time") * 1000 ?? end ?? 0;
                    if (end == null)
                    {
                        // Encoder delay is silent at the start of every AAC file; only a longer silence is a loss.
                        var first = numberedFrames ? 0 : firstSilent ?? at;
                        if (silent && at - first >= EdgeMs) holes.Add((first, at));
                    }
                    else if (at > end + RoundingMs)
                    {
                        if (numberedFrames || silent) holes.Add((end.Value, at));
                    }
                    // Numbers that run backwards were joined or numbered wrongly, so a jump forward means nothing either.
                    else if (numberedFrames && at < end - RoundingMs) incoherent = true;
                    end = at + (Number(frame, "nb_samples") ?? 0) * 1000 / rate;
                    waiting = silent = false;
                }
            }, token) || end == null || incoherent || holes.Count > ImplausibleHoles) return AudioDamageResult.Unknown;
        if (numberedFrames && claimed > 0 && end > claimed + EdgeMs) return AudioDamageResult.Unknown;
        if (claimed - end >= EdgeMs)
        {
            // A song shortened without re-encoding can keep the old length in its header, but then it ends on a whole
            // frame. A file that was cut off or overwritten ends in bytes that can't be read.
            if (waiting || silent || cutShort) holes.Add((end.Value, claimed!.Value));
            else if (holes.Count == 0) return AudioDamageResult.Unknown;
        }
        return Damaged(holes);
    }

    private static AudioDamageResult Damaged(IEnumerable<(double Start, double End)> holes)
    {
        var ranges = new List<AudioDamageRange>();
        foreach (var (start, end) in holes)
        {
            var next = new AudioDamageRange(Math.Max(0, (long)Math.Floor(start)), (long)Math.Ceiling(end));
            if (ranges.Count > 0 && next.StartMs - ranges[^1].EndMs <= MergeWithinMs) ranges[^1] = ranges[^1] with { EndMs = next.EndMs };
            else if (ranges.Count < MaximumRanges) ranges.Add(next);
            else break;
        }
        return ranges.Count == 0 ? AudioDamageResult.Ok : new(AudioDamageState.Damaged, ranges);
    }

    private static Dictionary<string, string> Fields(string line)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in line.Split('|'))
            if (part.IndexOf('=', StringComparison.Ordinal) is > 0 and var at) fields[part[..at]] = part[(at + 1)..];
        return fields;
    }

    private static double? Number(Dictionary<string, string> fields, string name) =>
        double.TryParse(fields.GetValueOrDefault(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? value : null;

    // False when ffprobe can't open the file as audio at all.
    private static async Task<bool> ProbeAsync(IEnumerable<string> arguments, Action<string> line, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "ffprobe" : "nice")
        { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8 };
        if (!OperatingSystem.IsWindows())
            foreach (var argument in new[] { "-n", "19", "ffprobe" }) start.ArgumentList.Add(argument);
        foreach (var argument in new[] { "-v", "quiet", "-threads", "1", "-protocol_whitelist", "file,pipe", "-select_streams", "a:0",
                     "-of", "compact=print_section=1:nokey=0" }.Concat(arguments)) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("ffprobe could not start.");
        using var registration = token.Register(() => Stop(process));
        var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, CancellationToken.None);
        try
        {
            while (await process.StandardOutput.ReadLineAsync(token) is { } text) line(text);
            await process.WaitForExitAsync(token);
            // 1 is ffprobe's own refusal; anything else means it is missing or was killed, which is no verdict.
            return process.ExitCode switch
            {
                0 => true,
                1 => false,
                _ => throw new IOException("ffprobe did not finish.")
            };
        }
        finally
        {
            Stop(process);
            await process.WaitForExitAsync(CancellationToken.None);
            await errors;
        }
    }

    private static void Stop(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }
}
