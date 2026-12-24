using System.Text;
using allstarr.Core.ManagedFiles;

namespace allstarr.Tests;

public sealed class WorkingCopyNamesTests
{
    private static readonly string Folder = Path.Combine(Path.GetTempPath(), "Artist", "Album");

    [Fact]
    public void ANameWithRoomForTheAdditionsStaysWhole()
    {
        Assert.Equal(Path.Combine(Folder, ".01 Song.flac.x.partial"), WorkingCopyNames.For(Path.Combine(Folder, "01 Song.flac"), ".x.partial", prefix: "."));
        // Exactly as long as a name can be.
        var name = new string('a', 242) + ".flac";
        Assert.Equal(Path.Combine(Folder, name + ".partial"), WorkingCopyNames.For(Path.Combine(Folder, name), ".partial"));
    }

    [Theory]
    [InlineData("a", 250)]
    [InlineData("歌", 83)]
    [InlineData("🎵", 62)]
    public void ALongNameIsCutToFitAndStaysRecognisable(string letter, int count)
    {
        var name = string.Concat(Enumerable.Repeat(letter, count)) + ".flac";
        var copy = WorkingCopyNames.For(Path.Combine(Folder, name), ".0123456789abcdef0123456789abcdef.partial", prefix: ".");

        Assert.Equal(Folder, Path.GetDirectoryName(copy));
        Assert.InRange(Encoding.UTF8.GetByteCount(Path.GetFileName(copy)), 240, 255);
        Assert.StartsWith("." + string.Concat(Enumerable.Repeat(letter, 40)), Path.GetFileName(copy), StringComparison.Ordinal);
        Assert.EndsWith(".0123456789abcdef0123456789abcdef.partial", copy, StringComparison.Ordinal);
        // No letter is cut in half.
        Assert.DoesNotContain("\uFFFD", Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(copy)), StringComparison.Ordinal);
    }

    [Fact]
    public void TwoLongNamesThatDifferOnlyAtTheEndGetTheirOwn()
    {
        string Copy(string end) => WorkingCopyNames.For(Path.Combine(Folder, new string('a', 240) + end + ".flac"), ".partial");
        Assert.NotEqual(Copy("[one-1234]"), Copy("[one-1235]"));
        Assert.Equal(Copy("[one-1234]"), Copy("[one-1234]"));
    }
}
