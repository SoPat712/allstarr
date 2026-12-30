using allstarr.Providers.Contracts;
using allstarr.Core.Music;

namespace allstarr.Tests;

public sealed class ProviderAudioVerifierDensityTests
{
    private static readonly ProviderMediaFormat Flac = new("audio/flac", "flac", "flac");

    [MediaToolsFact]
    public async Task ALosslessFileThatIsMostlySilencePaddingIsRefusedAsAPreviewOrCutFile()
    {
        // Five seconds of sound padded with digital silence to a minute: a padded preview's shape.
        await WithFlacAsync(60, (second, _) => second < 5 ? Noise(20_000) : (short)0, async path =>
        {
            var error = await Assert.ThrowsAsync<IOException>(() => new ProviderAudioVerifier().VerifyFileAsync(path, Flac, 60, default));
            Assert.Contains("silence", error.Message, StringComparison.OrdinalIgnoreCase);
        });
    }

    [MediaToolsFact]
    public async Task AQuietLosslessFileThatCompressesWellIsKept()
    {
        // Quiet music compresses far below raw size yet holds sound throughout.
        await WithFlacAsync(60, (_, _) => Noise(12), async path =>
        {
            var facts = await new ProviderAudioVerifier().VerifyFileAsync(path, Flac, 60, default);
            Assert.InRange(facts.DurationSeconds!.Value, 59.9, 60.1);
        });
    }

    [MediaToolsFact]
    public async Task ALosslessFileWithSoundThroughoutPassesTheSizeCheck()
    {
        await WithFlacAsync(20, (_, _) => Noise(20_000), async path =>
        {
            var facts = await new ProviderAudioVerifier().VerifyFileAsync(path, Flac, 20, default);
            Assert.Equal("flac", facts.Media.Codec);
        });
    }

    [Fact]
    public void TheSizeCheckOnlyLooksAtLosslessFilesBelowAThirdOfTheirRawSize()
    {
        var flac = new ProviderMediaFormat("audio/flac", "flac", "flac", sampleRate: 44100, bitDepth: 16, channels: 2);
        var raw = 44100L * 2 * 2 * 200;
        Assert.True(ProviderAudioVerifier.SmallForItsLength(flac, raw / 4, 200));
        Assert.False(ProviderAudioVerifier.SmallForItsLength(flac, raw / 2, 200));
        Assert.False(ProviderAudioVerifier.SmallForItsLength(new("audio/mpeg", "mp3", "mp3", 320_000, 44100, null, 2), raw / 20, 200));
        Assert.False(ProviderAudioVerifier.SmallForItsLength(flac, raw / 4, null));
    }

    private static readonly Random Sound = new(7);
    private static short Noise(int amplitude) => (short)Sound.Next(-amplitude, amplitude + 1);

    private static async Task WithFlacAsync(int seconds, Func<int, int, short> sample, Func<string, Task> check)
    {
        var directory = Directory.CreateTempSubdirectory("allstarr-density-check-").FullName;
        try
        {
            const int rate = 16000;
            var wave = Path.Combine(directory, "input.wav");
            var flac = Path.Combine(directory, "song.flac");
            await using (var output = File.Create(wave))
            await using (var writer = new BinaryWriter(output))
            {
                var dataLength = seconds * rate * 4;
                writer.Write("RIFF"u8);
                writer.Write(dataLength + 36);
                writer.Write("WAVEfmt "u8);
                writer.Write(16);
                writer.Write((short)1);
                writer.Write((short)2);
                writer.Write(rate);
                writer.Write(rate * 4);
                writer.Write((short)4);
                writer.Write((short)16);
                writer.Write("data"u8);
                writer.Write(dataLength);
                for (var index = 0; index < seconds * rate; index++)
                {
                    writer.Write(sample(index / rate, index));
                    writer.Write(sample(index / rate, index));
                }
            }
            var start = new System.Diagnostics.ProcessStartInfo("ffmpeg") { RedirectStandardError = true, UseShellExecute = false };
            foreach (var argument in new[] { "-v", "error", "-nostdin", "-threads", "1", "-i", wave, "-c:a", "flac", flac })
                start.ArgumentList.Add(argument);
            using (var process = System.Diagnostics.Process.Start(start)!)
            {
                var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
                await process.WaitForExitAsync();
                await errors;
                Assert.Equal(0, process.ExitCode);
            }
            await check(flac);
        }
        finally { Directory.Delete(directory, true); }
    }
}
