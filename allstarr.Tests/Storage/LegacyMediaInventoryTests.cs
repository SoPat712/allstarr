using allstarr.Core.Configuration;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace allstarr.Tests;

public sealed class LegacyMediaInventoryTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "allstarr-legacy-media", Guid.NewGuid().ToString("N"));
    private readonly ServiceProvider services;

    public LegacyMediaInventoryTests()
    {
        Directory.CreateDirectory(root);
        services = new ServiceCollection().AddDbContext<AllstarrDbContext>(options => options.UseSqlite("Data Source=:memory:"))
            .AddManagedFilePlacement().BuildServiceProvider();
    }

    [Fact]
    public void Preview_ReadsOnlyInventoryAndPreservesOriginalFiles()
    {
        var file = Create("kept/Artist/Album/01 - Song [deezer-123].flac");
        var modified = File.GetLastWriteTimeUtc(file);
        var plan = Inventory().Preview(Document("STORAGE_MODE=Permanent"));
        var candidate = Assert.Single(plan.Files);
        Assert.Equal(file, candidate.Path);
        Assert.Equal("deezer", candidate.ProviderId);
        Assert.Equal("123", candidate.ExternalId);
        Assert.Equal("Song", candidate.Metadata.Title);
        Assert.Equal(["Artist"], candidate.Metadata.Artists);
        Assert.True(candidate.Kept);
        Assert.NotEmpty(candidate.FileId);
        Assert.Equal("original fixture bytes", File.ReadAllText(file));
        Assert.Equal(modified, File.GetLastWriteTimeUtc(file));
    }

    [Fact]
    public void Preview_NestedKeptWinsAndUnknownAudioIsNotAssignedAnInventedIdentity()
    {
        Create("downloads/kept/Unknown.flac");
        Create("downloads/Artist/Album/Song [qobuz-456].mp3");
        Create("downloads/cache/temporary.flac");
        Create("downloads/Artist/Album/Song.lrc");
        var plan = Inventory().Preview(Document("STORAGE_MODE=Permanent"));
        Assert.Equal(2, plan.Files.Count);
        Assert.Null(plan.Files.Single(item => item.Kept).ProviderId);
        Assert.Equal("qobuz", plan.Files.Single(item => !item.Kept).ProviderId);
    }

    [Fact]
    public async Task Preview_SkipsOnlyAlreadyOwnedFilesInsideTheLegacyMount()
    {
        Create("kept/Artist/Album/Original [deezer-123].flac");
        var managed = Create("kept/Allstarr/Artist/Album/New [qobuz-456].flac");
        Create("kept/Allstarr/Album/Original [deezer-789].flac");
        await using var database = await SqliteTestDatabase.CreateAsync();
        await using (var db = new AllstarrDbContext(database.Options))
        {
            var rootId = Guid.CreateVersion7();
            db.ManagedFiles.Add(new ManagedFileOwnershipEntity
            {
                Id = Guid.CreateVersion7(),
                RootId = rootId,
                TargetRootPath = Path.Combine(root, "kept", "Allstarr"),
                CanonicalPath = managed,
                ContentSha256 = new string('a', 64),
                Length = 22,
                PlacementMethod = ManagedFilePlacementMethod.Copy,
                ScopeKey = ManagedFileScopeKey.Create(null, rootId),
                IsManaged = true,
                CreatedAt = DateTimeOffset.UtcNow,
                Revision = 1
            });
            await db.SaveChangesAsync();
        }
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Legacy:AllowedRoots"] = Path.Combine(root, "kept"),
            ["Legacy:KeptPath"] = Path.Combine(root, "kept"),
            ["Library:KeptPath"] = Path.Combine(root, "kept", "Allstarr")
        }).Build();
        var plan = new LegacyMediaInventory(configuration, services.GetRequiredService<IServiceScopeFactory>(), new InventoryFactory(database.Options))
            .Preview(Document("STORAGE_MODE=Permanent"));
        Assert.Equal(["123", "789"], plan.Files.Select(item => item.ExternalId!).Order().ToArray());
        Assert.Equal("original fixture bytes", File.ReadAllText(managed));
    }

    [Fact]
    public void Preview_NeverFollowsLinksOrOutsideRootOverrides()
    {
        if (OperatingSystem.IsWindows()) return;
        var outside = Path.Combine(root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "private.flac"), "outside bytes");
        Directory.CreateDirectory(Path.Combine(root, "kept"));
        Directory.CreateSymbolicLink(Path.Combine(root, "kept", "escape"), outside);
        var plan = Inventory().Preview(Document("LIBRARY_KEPT_PATH=" + outside));
        Assert.Empty(plan.Files);
        Assert.Contains(plan.Notices, notice => notice.Contains("outside", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(plan.Notices, notice => notice.Contains("links", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Adoption_RejectsAReplacementAndNeverCopiesOrChangesOriginalBytes()
    {
        var path = Create("kept/Artist/Album/Song [deezer-123].flac");
        var plan = Inventory().Preview(Document("STORAGE_MODE=Permanent"));
        var snapshot = Assert.Single(plan.Files);
        using var scope = services.CreateScope();
        var files = scope.ServiceProvider.GetRequiredService<FilePlacementService>();
        var prepared = await files.PrepareLegacyAdoptionAsync(snapshot, DateTimeOffset.UtcNow, default);
        Assert.Equal(ManagedFilePlacementMethod.Adopted, prepared.PlacementMethod);
        Assert.Equal(path, prepared.CanonicalPath);
        Assert.Equal("original fixture bytes", File.ReadAllText(path));
        File.Move(path, path + ".original");
        File.WriteAllText(path, "original fixture bytes");
        Assert.Throws<IOException>(() => files.ValidateLegacySnapshot(snapshot));
        Assert.Equal("original fixture bytes", File.ReadAllText(path + ".original"));
    }

    [Fact]
    public void Preview_StopsAtItsBoundAndSaysTheImportJobWorksThroughTheRest()
    {
        for (var index = 0; index < 5; index++) Create($"kept/Artist/Album {index}/Song [deezer-{index}].flac");
        var plan = Inventory(fileLimit: 2).Preview(Document("STORAGE_MODE=Permanent"));
        Assert.Equal(["0", "1"], plan.Files.Select(item => item.ExternalId!).ToArray());
        Assert.True(plan.MoreThanOnePass);
        Assert.Contains(plan.Notices, notice => notice.Contains("every folder", StringComparison.Ordinal));
        Assert.Contains(plan.Roots, item => item.RootPath == Path.Combine(root, "kept") && item.Kept);

        var entries = Inventory(entryLimit: 3).Preview(Document("STORAGE_MODE=Permanent"));
        Assert.True(entries.MoreThanOnePass);
        Assert.True(entries.Files.Count < 5);
        Assert.False(Inventory().Preview(Document("STORAGE_MODE=Permanent")).MoreThanOnePass);
    }

    [Fact]
    public void Preview_AnUnreadableFileInTheMiddleIsNamedAndTheFilesAfterItAreStillListed()
    {
        Create("kept/Artist/Album/A [deezer-1].flac");
        var unreadable = Create("kept/Artist/Album/B [deezer-2].flac");
        Create("kept/Artist/Album/C [deezer-3].flac");
        var operations = new RefusingManagedFileOperations();
        operations.Unopenable.Add(unreadable);
        using var refusing = new ServiceCollection().AddDbContext<AllstarrDbContext>(options => options.UseSqlite("Data Source=:memory:"))
            .AddManagedFilePlacement().AddSingleton<IManagedFileOperations>(operations).BuildServiceProvider();
        var plan = Inventory(refusing).Preview(Document("STORAGE_MODE=Permanent"));
        Assert.Equal(["1", "3"], plan.Files.Select(item => item.ExternalId!).ToArray());
        Assert.Equal(1, plan.ProblemCount);
        var problem = Assert.Single(plan.Problems);
        Assert.Equal(Path.Combine(root, "kept"), problem.Mount);
        Assert.Equal(Path.Combine("Artist", "Album", "B [deezer-2].flac"), problem.Path);
        Assert.Contains("permissions", problem.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(root, problem.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Preview_AnUnreadableFolderInTheMiddleIsNamedAndTheFoldersAfterItAreStillScanned()
    {
        if (OperatingSystem.IsWindows()) return;
        Create("kept/Artist/A1/Song [deezer-1].flac");
        Create("kept/Artist/A2/Song [deezer-2].flac");
        Create("kept/Artist/A3/Song [deezer-3].flac");
        var locked = Path.Combine(root, "kept", "Artist", "A2");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(locked, UnixFileMode.None);
        try
        {
            // An account that reads every folder regardless of permissions cannot show this.
            try { _ = Directory.EnumerateFileSystemEntries(locked).ToArray(); return; }
            catch (UnauthorizedAccessException) { }
            var plan = Inventory().Preview(Document("STORAGE_MODE=Permanent"));
            Assert.Equal(["1", "3"], plan.Files.Select(item => item.ExternalId!).ToArray());
            var problem = Assert.Single(plan.Problems);
            Assert.Equal(1, plan.ProblemCount);
            Assert.Equal(Path.Combine("Artist", "A2"), problem.Path);
            Assert.Contains("permissions", problem.Reason, StringComparison.Ordinal);
        }
        finally
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void Walk_ResumedAfterAnyFileGoesOnWithTheNextOneWithoutRepeatsOrGaps()
    {
        foreach (var name in new[] { "a.flac", "c.flac", "b/x.flac", "b/c.flac", "b/y/z.flac", "b/y/a.flac", "b y/w.flac", "b/notes.txt" })
            Create("kept/" + name);
        var kept = new LegacyMediaRoot(Guid.NewGuid(), Path.Combine(root, "kept"), true);
        var inventory = Inventory();
        string[] Files(string[]? after) => inventory.Walk(kept, [kept.RootPath], after, default)
            .Where(item => item.IsFile).Select(item => string.Join('/', item.Position)).ToArray();
        var all = Files(null);
        Assert.Equal(["a.flac", "c.flac", "b/c.flac", "b/notes.txt", "b/x.flac", "b/y/a.flac", "b/y/z.flac", "b y/w.flac"], all);
        for (var index = 0; index < all.Length; index++)
            Assert.Equal(all[(index + 1)..], Files(all[index].Split('/')));
    }

    [Fact]
    public void Walk_NeverEntersALinkedFolderAndCountsLinkedFilesAsSkipped()
    {
        if (OperatingSystem.IsWindows()) return;
        var outside = Path.Combine(root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "private.flac"), "outside bytes");
        Create("kept/Artist/Album/Song.flac");
        Directory.CreateSymbolicLink(Path.Combine(root, "kept", "Artist", "escape"), outside);
        File.CreateSymbolicLink(Path.Combine(root, "kept", "Artist", "Album", "linked.flac"), Path.Combine(outside, "private.flac"));
        var kept = new LegacyMediaRoot(Guid.NewGuid(), Path.Combine(root, "kept"), true);
        var entries = Inventory().Walk(kept, [kept.RootPath], null, default).ToArray();
        Assert.DoesNotContain(entries, item => item.FullPath.StartsWith(outside, StringComparison.Ordinal));
        Assert.Equal(2, entries.Count(item => item.Kind == LegacyMediaEntryKind.Skipped));
        Assert.Equal(Path.Combine(root, "kept", "Artist", "Album", "Song.flac"),
            Assert.Single(entries, item => item.Kind == LegacyMediaEntryKind.Audio).FullPath);
    }

    private sealed class InventoryFactory(DbContextOptions<AllstarrDbContext> options) : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);
    }

    private string Create(string relative)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "original fixture bytes");
        return path;
    }
    private LegacyMediaInventory Inventory(ServiceProvider? provider = null, int fileLimit = 1000, int entryLimit = 5000) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Legacy:AllowedRoots"] = Path.Combine(root, "kept") + "," + Path.Combine(root, "downloads"),
            ["Legacy:KeptPath"] = Path.Combine(root, "kept"),
            ["Legacy:DownloadPath"] = Path.Combine(root, "downloads")
        }).Build(), (provider ?? services).GetRequiredService<IServiceScopeFactory>())
        { FileLimit = fileLimit, EntryLimit = entryLimit };
    private static LegacyEnvDocument Document(string text) => LegacyEnvParser.Parse(System.Text.Encoding.UTF8.GetBytes(text));
    public void Dispose() { services.Dispose(); Directory.Delete(root, true); }
}

/// <summary>Real file operations, except that chosen files cannot be opened or read, as with missing permissions.</summary>
internal sealed class RefusingManagedFileOperations : IManagedFileOperations
{
    private readonly PhysicalManagedFileOperations inner = new();
    internal HashSet<string> Unopenable { get; } = new(StringComparer.Ordinal);
    internal HashSet<string> Unreadable { get; } = new(StringComparer.Ordinal);

    public Stream OpenRead(string path, bool sequential = false) => Unreadable.Contains(path) || Unopenable.Contains(path)
        ? throw new UnauthorizedAccessException("Access to the file is denied.")
        : ((IManagedFileOperations)inner).OpenRead(path, sequential);
    public bool TryGetFileIdentity(string path, out ManagedFileSystemIdentity identity)
    {
        identity = null!;
        return !Unopenable.Contains(path) && inner.TryGetFileIdentity(path, out identity);
    }
    public bool TryGetFileIdentity(Stream stream, out ManagedFileSystemIdentity identity) => inner.TryGetFileIdentity(stream, out identity);
    public bool TryCreateHardLink(string linkPath, string existingPath) => inner.TryCreateHardLink(linkPath, existingPath);
    public bool TryCreateReflink(string destinationPath, string sourcePath) => inner.TryCreateReflink(destinationPath, sourcePath);
    public Task CopyAsync(string sourcePath, string destinationPath, CancellationToken token) => inner.CopyAsync(sourcePath, destinationPath, token);
    public void MoveNoReplace(string sourcePath, string destinationPath) => inner.MoveNoReplace(sourcePath, destinationPath);
}
