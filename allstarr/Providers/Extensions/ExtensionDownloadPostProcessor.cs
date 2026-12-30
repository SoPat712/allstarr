using allstarr.Core.Playback;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace allstarr.Providers.Extensions;

internal sealed record ExtensionDecryptedMedia(string Container, string Codec);

internal sealed record ExtensionMediaProcessingDiagnostic(string Operation, string Step, string Failure, int? ExitCode,
    string Stderr, long? InputBytes, long? OutputBytes, double? DeclaredDuration, double? InputDuration, double? OutputDuration, long ElapsedMs);

internal delegate Task<string> ExtensionMediaProcessRunner(string executable, IEnumerable<string> arguments,
    string? output, long maximumBytes, CancellationToken token);

internal sealed class ExtensionDownloadPostProcessor
{
    private readonly TimeSpan timeout;
    private readonly ExtensionMediaProcessRunner run;
    internal ExtensionDownloadPostProcessor(TimeSpan timeout, ExtensionMediaProcessRunner? runner = null, MediaConversionGate? conversions = null)
    {
        this.timeout = timeout;
        var gate = conversions ?? new MediaConversionGate();
        var spawn = runner ?? RunAsync;
        run = (executable, arguments, output, maximumBytes, token) => executable == "ffmpeg"
            ? gate.RunAsync(() => spawn(executable, arguments, output, maximumBytes, token), token)
            : spawn(executable, arguments, output, maximumBytes, token);
    }
    internal const string FailureMessage = "Download decryption failed.";
    internal const string ConversionFailureMessage = "Download container conversion failed.";
    internal const string ToolsUnavailableMessage = "Download media tools are unavailable.";
    internal const string DiagnosticKey = "MediaProcessing";

    private sealed class ProcessingState
    {
        public readonly long Started = Stopwatch.GetTimestamp();
        public string Operation = "decryption";
        public string Step = "descriptor";
        public long? InputBytes;
        public long? OutputBytes;
        public double? DeclaredDuration;
        public double? InputDuration;
        public double? OutputDuration;
    }

    public async Task<ExtensionDecryptedMedia> ProcessAsync(string input, string resultJson, long maximumBytes,
        CancellationToken cancellationToken)
    {
        var conversion = false;
        var state = new ProcessingState();
        try
        {
            if (resultJson.Length > 64 * 1024) throw new InvalidDataException();
            using var result = JsonDocument.Parse(resultJson, new JsonDocumentOptions { MaxDepth = 16 });
            var value = result.RootElement;
            conversion = value.TryGetProperty("requires_container_conversion", out var flag) && flag.ValueKind == JsonValueKind.True;
            state.Operation = conversion ? "conversion" : "decryption";
            cancellationToken.ThrowIfCancellationRequested();
            state.Step = "declared-size";
            state.InputBytes = new FileInfo(input).Length;
            ValidateDeclaredSize(value, state.InputBytes.Value);
            var encrypted = new[] { "decryption", "decryption_key", "encrypted", "needs_decryption", "encryption_scheme" }
                .Any(name => value.TryGetProperty(name, out var marker) && marker.ValueKind is not
                    (JsonValueKind.Null or JsonValueKind.False) && marker.ToString().Length > 0);
            if (encrypted || !conversion)
            {
                state.Operation = "decryption";
                var decrypted = await DecryptAsync(input, resultJson, maximumBytes, cancellationToken, state);
                if (!conversion && decrypted.Codec != "flac") return decrypted;
                conversion = true;
            }
            state.Operation = "conversion";
            return await ConvertContainerAsync(input, value, maximumBytes, cancellationToken, state);
        }
        catch (LocalCapacityException) { throw; }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
        {
            exception.Data[DiagnosticKey] = Diagnostic(state, exception, "canceled");
            throw;
        }
        catch (Exception exception)
        {
            var missingTool = exception is Win32Exception { NativeErrorCode: 2 };
            var error = new InvalidDataException(missingTool ? ToolsUnavailableMessage :
                state.Operation == "conversion" ? ConversionFailureMessage : FailureMessage);
            error.Data[DiagnosticKey] = Diagnostic(state, exception,
                exception is OperationCanceledException ? "timeout" : exception.GetType().Name);
            throw error;
        }
    }

    /// <summary>
    /// Moves the sound of a WebM file into Ogg as it is, since few players and tag readers open WebM. Returns the codec,
    /// or null for a file that isn't WebM, which stays as it was.
    /// </summary>
    public async Task<string?> WebmToOggAsync(string path, long maximumBytes, CancellationToken cancellationToken)
    {
        var magic = new byte[4];
        await using (var file = File.OpenRead(path))
            if (await file.ReadAtLeastAsync(magic, magic.Length, false, cancellationToken) < magic.Length ||
                !magic.AsSpan().SequenceEqual((ReadOnlySpan<byte>)[0x1A, 0x45, 0xDF, 0xA3])) return null;
        var output = Path.Combine(Path.GetDirectoryName(path)!, $"convert-{Guid.NewGuid():N}.ogg");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            await run("ffmpeg", ["-v", "error", "-nostdin", "-y", "-threads", "1", "-protocol_whitelist", "file",
                "-f", "matroska", "-i", path, "-map", "0:a:0", "-map_metadata", "-1", "-map_chapters", "-1", "-c", "copy",
                "-fs", maximumBytes.ToString(CultureInfo.InvariantCulture), "-f", "ogg", output], output, maximumBytes, limit.Token);
            var codec = (await AudioMediaFacts.ReadFileAsync(output, limit.Token))?.Media.Codec;
            if (codec is not ("opus" or "vorbis")) throw new InvalidDataException();
            File.Move(output, path, overwrite: true);
            return codec;
        }
        catch (Exception exception) when (exception is not LocalCapacityException && !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidDataException(exception is Win32Exception { NativeErrorCode: 2 } ? ToolsUnavailableMessage : ConversionFailureMessage, exception);
        }
        finally { File.Delete(output); }
    }

    private static ExtensionMediaProcessingDiagnostic Diagnostic(ProcessingState state, Exception exception, string failure) =>
        new(state.Operation, state.Step,
            exception.Data["MediaValidationCheck"] is ValidationCheck check ? $"{failure} ({check.Name})" : failure,
            exception.Data["MediaExitCode"] as int?, exception.Data["MediaStderr"] as string ?? "",
            state.InputBytes, state.OutputBytes, state.DeclaredDuration, state.InputDuration, state.OutputDuration,
            (long)Stopwatch.GetElapsedTime(state.Started).TotalMilliseconds);

    private sealed record ValidationCheck(string Name);

    private static InvalidDataException ValidationFailure(string check)
    {
        var error = new InvalidDataException();
        error.Data["MediaValidationCheck"] = new ValidationCheck(check);
        return error;
    }

    private async Task<ExtensionDecryptedMedia> ConvertContainerAsync(string input, JsonElement value, long maximumBytes,
        CancellationToken cancellationToken, ProcessingState state)
    {
        state.Step = "descriptor";
        var output = Path.Combine(Path.GetDirectoryName(input)!, $"convert-{Guid.NewGuid():N}.flac");
        using var deadline = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var token = linked.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            state.Step = "descriptor";
            var codec = Text(value, "audio_codec");
            if (codec is not (null or "" or "aac" or "flac" or "alac")) throw ValidationFailure("unsupported-codec");
            if (Path.GetExtension(input).ToLowerInvariant() is not (".mp4" or ".m4a")) throw ValidationFailure("input-extension");
            state.Step = "input-size";
            state.InputBytes = new FileInfo(input).Length;
            ValidateSize(input, maximumBytes);
            state.Step = "declared-duration";
            state.DeclaredDuration = Duration(value);
            state.Step = "input-probe";
            var before = await ProbeAsync(input, null, token);
            token.ThrowIfCancellationRequested();
            state.Step = "input-validation";
            var inputAudio = ProbeAudioStream(before);
            if (string.IsNullOrEmpty(codec)) codec = Text(inputAudio, "codec_name");
            if (codec is not ("aac" or "flac" or "alac")) throw ValidationFailure("unsupported-codec");
            state.InputDuration = TryProbeDuration(before);
            Validate(before, codec, state.DeclaredDuration, allowMissingDuration: true);
            var expectedDuration = state.DeclaredDuration ?? state.InputDuration;
            state.Step = "input-audio-properties";
            var audio = ProbeAudioProperties(before, aac: codec == "aac");
            state.Step = "input-hash";
            var beforeAudio = await AudioHashAsync(input, "mov", audio.Bits, token, expectedDuration, measureDuration: true);
            state.InputDuration ??= beforeAudio.Duration;
            expectedDuration = state.DeclaredDuration ?? state.InputDuration;
            token.ThrowIfCancellationRequested();
            if (codec is "aac" or "alac") return new("m4a", codec);
            state.Step = "encode";
            await run("ffmpeg", ["-v", "error", "-nostdin", "-y", "-threads", "1", "-protocol_whitelist", "file",
                "-f", "mov", "-i", input, "-map", "0:a:0", "-map_metadata", "-1", "-map_chapters", "-1",
                "-threads", "1", "-c:a", "flac", "-compression_level", "5", "-sample_fmt", audio.Bits == 16 ? "s16" : "s32",
                "-bits_per_raw_sample", audio.Bits.ToString(CultureInfo.InvariantCulture),
                "-fs", maximumBytes.ToString(CultureInfo.InvariantCulture), "-f", "flac", output],
                output, maximumBytes, token);
            state.Step = "output-size";
            state.OutputBytes = new FileInfo(output).Length;
            ValidateSize(output, maximumBytes);
            state.Step = "output-magic";
            using (var stream = File.OpenRead(output))
            {
                var magic = new byte[4];
                if (stream.ReadAtLeast(magic, magic.Length, throwOnEndOfStream: false) != magic.Length ||
                    !magic.AsSpan().SequenceEqual("fLaC"u8)) throw new InvalidDataException();
            }
            state.Step = "output-probe";
            var after = await ProbeAsync(output, null, token, "flac");
            state.Step = "output-validation";
            state.OutputDuration = ProbeDuration(after);
            Validate(after, codec, expectedDuration, "flac");
            state.Step = "output-audio-properties";
            if (ProbeAudioProperties(after) != audio) throw new InvalidDataException();
            state.Step = "output-decode";
            await run("ffmpeg", ["-v", "error", "-nostdin", "-xerror", "-err_detect", "explode", "-threads", "1",
                "-protocol_whitelist", "file", "-f", "flac", "-i", output, "-map", "0:a:0", "-threads", "1", "-f", "null", "-"],
                null, maximumBytes, token);
            state.Step = "output-hash";
            var afterHash = await AudioHashAsync(output, "flac", audio.Bits, token);
            state.Step = "hash-comparison";
            if (!string.Equals(beforeAudio.Hash, afterHash.Hash, StringComparison.OrdinalIgnoreCase)) throw ValidationFailure("audio-hash");
            token.ThrowIfCancellationRequested();
            state.Step = "replace-input";
            File.Move(output, input, overwrite: true);
            return new("flac", "flac");
        }
        finally
        {
            try { if (File.Exists(output)) File.Delete(output); }
            catch { }
        }
    }

    private static void ValidateDeclaredSize(JsonElement value, long actualBytes)
    {
        foreach (var name in new[] { "size", "size_bytes", "sizeBytes" })
        {
            if (!value.TryGetProperty(name, out var item) || item.ValueKind == JsonValueKind.Null) continue;
            long declared;
            if (item.ValueKind == JsonValueKind.Number ? !item.TryGetInt64(out declared) :
                item.ValueKind != JsonValueKind.String || !long.TryParse(item.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out declared))
                throw new InvalidDataException();
            if (declared < 0 || declared > 0 && declared != actualBytes) throw new InvalidDataException();
        }
    }

    private static void ValidateSize(string path, long maximumBytes)
    {
        var size = new FileInfo(path).Length;
        if (size < 1 || size > maximumBytes) throw new InvalidDataException();
    }

    private async Task<ExtensionDecryptedMedia> DecryptAsync(string input, string resultJson, long maximumBytes,
        CancellationToken cancellationToken, ProcessingState state)
    {
        state.Step = "descriptor";
        var output = Path.Combine(Path.GetDirectoryName(input)!, $"decrypt-{Guid.NewGuid():N}.m4a");
        using var deadline = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var token = linked.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            if (resultJson.Length > 64 * 1024) throw new InvalidDataException();
            using var result = JsonDocument.Parse(resultJson, new JsonDocumentOptions { MaxDepth = 16 });
            var value = result.RootElement;
            if (value.TryGetProperty("decryption", out var encryption) && encryption.ValueKind is not
                (JsonValueKind.Object or JsonValueKind.Null)) throw new InvalidDataException();
            var descriptor = value.TryGetProperty("decryption", out var item) && item.ValueKind == JsonValueKind.Object ? item : value;
            var key = Text(descriptor, "key") ?? Text(value, "decryption_key");
            var duplicateKey = Text(value, "decryption_key");
            var strategy = Text(descriptor, "strategy");
            var scheme = Text(descriptor, "scheme") ?? Text(value, "encryption_scheme");
            var keyId = Text(descriptor, "key_id") ?? Text(value, "key_id");
            var codec = Text(value, "audio_codec");
            if (!Hex128(key) || (duplicateKey is { Length: > 0 } && !string.Equals(key, duplicateKey, StringComparison.OrdinalIgnoreCase)) ||
                (keyId is { Length: > 0 } && !Hex128(keyId)) ||
                (strategy != null && strategy != "ffmpeg.mov_key") ||
                (scheme != null && scheme is not ("cenc" or "cenc-aes-ctr")) ||
                (Text(descriptor, "input_format") is { } format && format is not ("mov" or "mp4" or "m4a")) ||
                value.TryGetProperty("license_url", out _) || descriptor.TryGetProperty("license_url", out _) ||
                codec is not ("aac" or "alac" or "flac" or "opus" or "eac3" or "ac4") ||
                Path.GetExtension(input).ToLowerInvariant() is not (".mp4" or ".m4a"))
                throw new InvalidDataException();
            state.Step = "input-size";
            state.InputBytes = new FileInfo(input).Length;
            ValidateSize(input, maximumBytes);
            state.Step = "declared-duration";
            state.DeclaredDuration = Duration(value);
            state.Step = "input-probe";
            var before = await ProbeAsync(input, key, token);
            state.Step = "input-validation";
            state.InputDuration = ProbeDuration(before);
            Validate(before, codec, state.DeclaredDuration);
            var expectedDuration = state.DeclaredDuration ?? state.InputDuration;
            state.Step = "decrypt";
            await run("ffmpeg", ["-v", "error", "-nostdin", "-y", "-threads", "1", "-protocol_whitelist", "file",
                "-decryption_key", key!, "-f", "mov", "-i", input, "-map", "0:a:0", "-map_metadata", "-1", "-map_chapters", "-1",
                "-c", "copy", "-strict", "experimental", "-fs", maximumBytes.ToString(CultureInfo.InvariantCulture),
                "-f", "mp4", output], output, maximumBytes, token);
            state.Step = "output-size";
            state.OutputBytes = new FileInfo(output).Length;
            ValidateSize(output, maximumBytes);
            state.Step = "output-probe";
            var after = await ProbeAsync(output, null, token);
            state.Step = "output-validation";
            state.OutputDuration = ProbeDuration(after);
            Validate(after, codec, expectedDuration);
            // A remux can succeed with corrupt packets and a wrong key. Decode without retaining PCM.
            state.Step = "output-decode";
            await run("ffmpeg", ["-v", "error", "-nostdin", "-xerror", "-err_detect", "explode", "-threads", "1",
                "-protocol_whitelist", "file", "-f", "mov", "-i", output, "-map", "0:a:0", "-threads", "1", "-f", "null", "-"],
                null, maximumBytes, token);
            token.ThrowIfCancellationRequested();
            state.Step = "replace-input";
            File.Move(output, input, overwrite: true);
            return new("m4a", codec!);
        }
        finally
        {
            try { if (File.Exists(output)) File.Delete(output); }
            catch { }
        }
    }

    private static bool Hex128(string? value) => value is { Length: 32 } && value.All(char.IsAsciiHexDigit);
    private static string? Text(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var item) || item.ValueKind == JsonValueKind.Null) return null;
        if (item.ValueKind != JsonValueKind.String) throw new InvalidDataException();
        return item.GetString();
    }

    private static double? Duration(JsonElement value)
    {
        if (!value.TryGetProperty("duration_ms", out var item) && !value.TryGetProperty("duration", out item)) return null;
        if (!item.TryGetDouble(out var duration) || !double.IsFinite(duration) || duration < 0) throw new InvalidDataException();
        if (value.TryGetProperty("duration_ms", out _)) duration /= 1000;
        return duration > 0 ? duration : null;
    }

    private async Task<JsonElement> ProbeAsync(string path, string? key, CancellationToken token, string container = "mov")
    {
        List<string> arguments = ["-v", "error", "-threads", "1", "-protocol_whitelist", "file"];
        if (key != null) arguments.AddRange(["-decryption_key", key]);
        arguments.AddRange(["-f", container, "-i", path, "-show_entries", "stream=codec_type,codec_name,duration,sample_rate,channels,bits_per_raw_sample:format=format_name,duration", "-of", "json"]);
        using var document = JsonDocument.Parse(await run("ffprobe", arguments, null, 0, token));
        return document.RootElement.Clone();
    }

    private static (int SampleRate, int Channels, int Bits) ProbeAudioProperties(JsonElement probe, bool aac = false)
    {
        var stream = probe.GetProperty("streams")[0];
        if (!int.TryParse(Text(stream, "sample_rate"), NumberStyles.None, CultureInfo.InvariantCulture, out var sampleRate) ||
            sampleRate <= 0 || !stream.TryGetProperty("channels", out var channelValue) ||
            !channelValue.TryGetInt32(out var channels) || channels <= 0) throw ValidationFailure("audio-properties");
        // AAC has no source bit depth; 24-bit PCM is used only for the validation decode.
        var bits = 24;
        if (!aac && (!int.TryParse(Text(stream, "bits_per_raw_sample"), NumberStyles.None, CultureInfo.InvariantCulture, out bits) ||
            bits is not (16 or 24))) throw ValidationFailure("audio-bit-depth");
        return (sampleRate, channels, bits);
    }

    private async Task<(string Hash, double? Duration)> AudioHashAsync(string path, string container, int bits, CancellationToken token,
        double? expectedDuration = null, bool measureDuration = false)
    {
        // Hash full-precision PCM so 24-bit differences cannot disappear through a 16-bit decode.
        var timing = expectedDuration.HasValue || measureDuration;
        List<string> arguments = ["-v", "error", "-nostdin", "-xerror", "-err_detect", "explode", "-threads", "1"];
        if (timing)
            arguments.AddRange(["-nostats", "-stats_period", "3600", "-progress", "pipe:1"]);
        arguments.AddRange(["-protocol_whitelist", "file", "-f", container, "-i", path, "-map", "0:a:0", "-threads", "1"]);
        if (timing) arguments.AddRange(["-af", "asetpts=N/SR/TB"]);
        arguments.AddRange(["-c:a", bits == 16 ? "pcm_s16le" : "pcm_s24le", "-f", "md5", "-"]);
        var result = (await run("ffmpeg", arguments, null, 0, token)).Trim();
        token.ThrowIfCancellationRequested();
        var hash = result;
        double? duration = null;
        if (timing)
        {
            var lines = result.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            hash = lines.SingleOrDefault(line => line.StartsWith("MD5=", StringComparison.Ordinal)) ?? "";
            var elapsed = lines.LastOrDefault(line => line.StartsWith("out_time_us=", StringComparison.Ordinal));
            if (!lines.Contains("progress=end") || elapsed == null ||
                !long.TryParse(elapsed[12..], NumberStyles.None, CultureInfo.InvariantCulture, out var microseconds) || microseconds <= 0)
                throw ValidationFailure("decoded-duration");
            duration = microseconds / 1_000_000d;
            // Container metadata can describe missing fragments; compare the audio actually decoded.
            if (expectedDuration.HasValue) ValidateDuration(duration.Value, expectedDuration.Value);
        }
        if (hash.Length != 36 || !hash.StartsWith("MD5=", StringComparison.Ordinal) || !hash[4..].All(char.IsAsciiHexDigit))
            throw ValidationFailure("audio-hash");
        return (hash, duration);
    }

    private static double? TryProbeDuration(JsonElement probe)
    {
        if (!probe.TryGetProperty("format", out var format) || !format.TryGetProperty("duration", out var item) ||
            item.ValueKind != JsonValueKind.String ||
            !double.TryParse(item.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var duration) ||
            !double.IsFinite(duration) || duration <= 0) return null;
        return duration;
    }

    private static double ProbeDuration(JsonElement probe) => TryProbeDuration(probe) ?? throw ValidationFailure("container-duration");

    private static JsonElement ProbeAudioStream(JsonElement probe)
    {
        if (!probe.TryGetProperty("streams", out var streams) || streams.ValueKind != JsonValueKind.Array || streams.GetArrayLength() != 1 ||
            Text(streams[0], "codec_type") != "audio") throw ValidationFailure("audio-streams");
        return streams[0];
    }

    private static void Validate(JsonElement probe, string? codec, double? expectedDuration, string container = "mp4",
        bool allowMissingDuration = false)
    {
        var stream = ProbeAudioStream(probe);
        if (Text(stream, "codec_name") != codec) throw ValidationFailure("codec-mismatch");
        if (!probe.TryGetProperty("format", out var format) ||
            !(Text(format, "format_name") ?? "").Split(',').Contains(container)) throw ValidationFailure("container-mismatch");
        var duration = TryProbeDuration(probe);
        if (!duration.HasValue && !allowMissingDuration) throw ValidationFailure("container-duration");
        if (expectedDuration.HasValue && duration.HasValue) ValidateDuration(duration.Value, expectedDuration.Value);
    }

    private static void ValidateDuration(double actual, double expected)
    {
        if (Math.Abs(actual - expected) > Math.Max(0.25, expected * 0.02)) throw ValidationFailure("duration-mismatch");
    }

    internal static async Task<string> RunAsync(string executable, IEnumerable<string> arguments, string? output,
        long maximumBytes, CancellationToken token)
    {
        using var timing = PlaybackStartTimings.Current?.Measure(PlaybackStartPhase.Process);
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidDataException();
        var stderr = ReadStderrTailAsync(process.StandardError, token);
        void AttachDetails(Exception exception)
        {
            if (stderr.IsCompletedSuccessfully) exception.Data["MediaStderr"] = stderr.GetAwaiter().GetResult();
            if (process.HasExited) exception.Data["MediaExitCode"] = process.ExitCode;
        }
        try
        {
            try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException) { }
            var stdout = ReadBoundedAsync(process.StandardOutput, token);
            var completion = process.WaitForExitAsync(token);
            try
            {
                while (!completion.IsCompleted)
                {
                    token.ThrowIfCancellationRequested();
                    if (stdout.IsFaulted) await stdout;
                    if (stderr.IsFaulted) await stderr;
                    if (output != null && File.Exists(output) && new FileInfo(output).Length > maximumBytes)
                        throw new InvalidDataException();
                    await Task.WhenAny(completion, Task.Delay(25, token));
                }
                await completion;
                await Task.WhenAll(stdout, stderr);
                if (process.ExitCode != 0) throw new InvalidDataException();
                return await stdout;
            }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
                try { await Task.WhenAll(stdout, stderr); }
                catch { }
            }
        }
        catch (OperationCanceledException exception) { AttachDetails(exception); throw; }
        catch (Exception)
        {
            var error = new InvalidDataException(FailureMessage);
            AttachDetails(error);
            throw error;
        }
    }

    private static async Task<string> ReadStderrTailAsync(StreamReader reader, CancellationToken token)
    {
        const int limit = 4096;
        var lines = new Queue<string>();
        var line = new StringBuilder();
        var length = 0;
        var omitted = false;
        void AppendLine()
        {
            var safe = omitted ? "<stderr line omitted>" : SanitizeStderr(line.ToString());
            while (lines.Count > 0 && length + safe.Length + 1 > limit) length -= lines.Dequeue().Length + 1;
            lines.Enqueue(safe);
            length += safe.Length + 1;
            line.Clear();
            omitted = false;
        }
        var buffer = new char[1024];
        int count;
        try
        {
            while ((count = await reader.ReadAsync(buffer, token)) > 0)
            {
                for (var index = 0; index < count; index++)
                {
                    if (buffer[index] == '\n') AppendLine();
                    else if (!omitted)
                    {
                        if (line.Length == limit) { line.Clear(); omitted = true; }
                        else line.Append(buffer[index]);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { line.Clear(); omitted = false; }
        if (omitted || line.Length > 0) AppendLine();
        return string.Join("\n", lines);
    }

    private static string SanitizeStderr(string text)
    {
        text = Regex.Replace(text, @"\b[a-z][a-z0-9+.-]*://[^\s""'<>]+", "<link>", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"(authorization|password|secret|token|cookie|api[-_]?key|decryption[-_]?key|session[-_]?id|install[-_]?id|key)\b[""']?\s*[:=]\s*[""']?(?:(?:bearer|basic)\s+)?[^\s,;""'}&]+",
            "$1=<redacted>", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\b[0-9a-f]{32,}\b", "<redacted>", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\s+", " ").Trim();
        return text.Length < 4096 ? text : "<stderr line omitted>";
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, CancellationToken token)
    {
        var text = new StringBuilder();
        var buffer = new char[4096];
        int count;
        while ((count = await reader.ReadAsync(buffer, token)) > 0)
        {
            if (text.Length + count > 64 * 1024) throw new InvalidDataException();
            text.Append(buffer, 0, count);
        }
        return text.ToString();
    }
}
