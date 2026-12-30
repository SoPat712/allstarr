using System.Text.RegularExpressions;

namespace allstarr.Tests;

public sealed class RuntimeFileOwnershipContractTests
{
    [Fact]
    public void ProductionSources_DoNotContainLegacyTenantScope()
    {
        var productionRoot = Path.Combine(FindRepositoryRoot(), "allstarr");
        var violations = Directory.EnumerateFiles(productionRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => !Path.GetRelativePath(productionRoot, path).Split(Path.DirectorySeparatorChar)
                .Any(segment => segment is "bin" or "obj"))
            .Where(path => File.ReadAllText(path).Contains("TenantId", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(productionRoot, path))
            .ToArray();

        Assert.Empty(violations);
    }

    private static readonly string[] WriterMarkers =
    [
        "File.WriteAll", "IOFile.WriteAll", "File.AppendAll", "IOFile.AppendAll",
        "File.Create(", "IOFile.Create(", "File.Copy(", "IOFile.Copy(",
        "File.Move(", "IOFile.Move(", "ExtractToFile(", "FileMode.Create",
        "FileMode.Append", "new StreamWriter("
    ];

    private static readonly IReadOnlyDictionary<string, string> AllowedWriterOwners =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Controllers/AppleMusicController.cs"] = "managed audio",
            ["Controllers/DownloadsController.cs"] = "managed audio and lyrics sidecars",
            ["Core/Downloads/ProviderDownloadArtifactResolver.cs"] = "managed audio",
            ["Core/Enrichment/LibraryPromotionService.cs"] = "private promotion audio workspace",
            ["Core/Enrichment/LibraryPromotionService.Albums.cs"] = "private promotion audio workspace and new library sidecars",
            ["Core/Enrichment/SongReplacements.Prepare.cs"] = "the new version of a song in its private replacement workspace",
            ["Core/Enrichment/SongReplacements.Swap.cs"] = "the approved new version of a library song; the old file is moved to the holding folder and back, never written to",
            ["Core/Enrichment/PromotionRoots.cs"] = "temporary approved-root write probe",
            ["Core/Enrichment/SongReplacementTags.cs"] = "tags of the new version of a library song; the original is only read",
            ["Core/Enrichment/TagLibManagedMetadataWriter.cs"] = "managed audio and artwork",
            ["Providers/Extensions/ExtensionSdkV1.cs"] = "extension packages",
            ["Providers/Extensions/ExtensionSignedSessionClient.cs"] = "protected extension session",
            ["Providers/Extensions/ExtensionSharedSignIn.cs"] = "protected key and receipt of the sign-in extensions of one service share",
            ["Core/ListeningHistory/ListeningHistoryImportPersistence.cs"] = "bounded listening-history upload",
            ["Core/Matching/LibraryDuplicates.Quarantine.cs"] = "duplicate copies Allstarr placed, moved aside to its quarantine folder and back",
            ["Core/Matching/LibraryFileCodes.cs"] = "nothing: it opens a library file's tags only to read the recording code",
            ["Core/Matching/LibraryBetterCopies.Jobs.cs"] = "tags copied onto a better copy in its private workspace",
            ["Core/Matching/LibraryBetterCopies.Replace.cs"] = "private better-copy workspace, and the lyrics sidecar beside a better copy Allstarr placed",
            ["Core/ManagedFiles/FilePlacementService.cs"] = "managed audio and artwork",
            ["Core/ManagedFiles/FilePlacementService.Recovery.cs"] = "owned data-folder identity marker",
            ["Core/ManagedFiles/RecordingKeptFiles.CacheMove.cs"] = "managed audio and lyrics sidecars",
            ["Core/ManagedFiles/PhysicalManagedFileOperations.cs"] = "managed audio and artwork",
            ["Core/Music/ChosenLyricsFiles.cs"] = "a library song's lyrics tags when an administrator chose a version, previous lyrics kept in the data folder",
            ["Core/Music/LibraryFileSource.cs"] = "temporary copy of a library file while it is checked for damage",
            ["Core/Music/LyricsRefreshSidecars.cs"] = "lyrics sidecars beside kept and library files, previous version kept",
            ["Core/Music/ProviderAudioTimeSeek.cs"] = "request-scoped temporary audio",
            ["Core/Music/ProviderAudioTranscoder.cs"] = "request-scoped temporary conversion input",
            ["Core/Music/ProviderAudioVerifier.cs"] = "bounded temporary audio verification",
            ["Core/Operations/PlatformReadinessService.cs"] = "temporary readiness probe",
            ["Core/Storage/DatabaseCleanStop.cs"] = "note beside the database that it was closed properly",
            ["Core/Storage/DurableBackupService.cs"] = "backup archive",
            ["Core/Storage/DurableBackupService.BeforeUpdate.cs"] = "backup archive saved before the database is updated",
            ["Core/Storage/DurableStorageInitializer.cs"] = "database of a first start that was cut off, moved aside",
            ["Core/Storage/DurableBackupService.Restore.cs"] = "staged restore and previous database/key ring",
            ["Core/Storage/DurableBackupService.DataProtection.cs"] = "data-protection keys restored from a backup, never replacing a key the server has",
            ["Core/Secrets/FileSecretKeyRingProvider.cs"] = "private encryption key ring",
            ["Providers/Extensions/ExtensionManager.cs"] = "extension packages",
            ["Providers/Extensions/ExtensionControlPlaneService.GoBack.cs"] = "a new copy of the kept extension package, in the packages folder",
            ["Providers/Extensions/ExtensionHostBridge.cs"] = "an extension's own cache, and invocation-scoped temporary audio",
            ["Providers/Extensions/ExtensionHostBridge.Transform.cs"] = "invocation-scoped temporary audio",
            ["Providers/Extensions/ExtensionHostBridge.Segments.cs"] = "invocation-scoped temporary audio",
            ["Providers/Extensions/ExtensionHostBridge.Utilities.cs"] = "invocation-scoped temporary audio",
            ["Providers/Extensions/ExtensionHostBridge.Binary.cs"] = "invocation-scoped temporary audio",
            ["Providers/Extensions/ExtensionDownloadPostProcessor.cs"] = "invocation-scoped temporary audio",
            ["Providers/Extensions/ExtensionProgressiveTransfer.Deezer.cs"] = "invocation-scoped temporary audio",
            ["Core/Caching/FileMediaApplicationCache.cs"] = "bounded media cache",
            ["Providers/ArtistGrid/ArtistGridStoredLists.cs"] = "bounded, rebuildable copy of ArtistGrid's lists",
            ["Core/ClientApiV2/V2ConvertedDownloads.cs"] = "bounded cache of converted download copies",
            ["Core/Playback/ManagedTrackCacheService.cs"] = "managed audio cache",
            ["Core/Playback/ProgressiveAudioFinalizer.cs"] = "managed audio cache",
            ["Services/Lyrics/KeptLyricsSidecarService.cs"] = "lyrics sidecar",
        };

    [Fact]
    public void RuntimeFileWriters_AreLimitedToExplicitArtifactOwners()
    {
        var productionRoot = Path.Combine(FindRepositoryRoot(), "allstarr");
        var writers = Directory.GetFiles(productionRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}",
                StringComparison.Ordinal))
            .Where(path =>
            {
                var source = File.ReadAllText(path);
                return WriterMarkers.Any(source.Contains);
            })
            .Select(path => Path.GetRelativePath(productionRoot, path)
                .Replace(Path.DirectorySeparatorChar, '/'))
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Empty(writers.Except(AllowedWriterOwners.Keys, StringComparer.Ordinal));
    }

    [Fact]
    public void RuntimeJsonWriters_HaveExplicitArtifactOrKeyRingOwners()
    {
        var productionRoot = Path.Combine(FindRepositoryRoot(), "allstarr");
        var jsonWriters = Directory.GetFiles(productionRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}",
                StringComparison.Ordinal))
            .Where(path =>
            {
                var source = File.ReadAllText(path);
                return Regex.IsMatch(
                    source,
                    @"(?:JsonSerializer\.Serialize(?:Async)?\b[\s\S]{0,600}(?:File\.WriteAll|File\.Move|FileMode\.Create)|(?:File\.WriteAll|FileMode\.Create)[\s\S]{0,600}JsonSerializer\.Serialize(?:Async)?\b)");
            })
            .Select(path => Path.GetRelativePath(productionRoot, path)
                .Replace(Path.DirectorySeparatorChar, '/'))
            .ToArray();
        var allowed = new[]
        {
            "Providers/Extensions/ExtensionSdkV1.cs",
            "Providers/Extensions/ExtensionSignedSessionClient.cs",
            "Providers/Extensions/ExtensionSharedSignIn.cs",
            "Core/Enrichment/LibraryPromotionService.cs",
            "Core/Enrichment/TagLibManagedMetadataWriter.cs",
            "Core/ManagedFiles/FilePlacementService.cs",
            "Core/Storage/DurableBackupService.cs",
            "Core/Storage/DurableBackupService.BeforeUpdate.cs",
            "Core/Storage/DurableBackupService.Restore.cs",
            "Core/Secrets/FileSecretKeyRingProvider.cs",
            "Providers/Extensions/ExtensionHostBridge.cs",
            "Core/Caching/FileMediaApplicationCache.cs",
            "Providers/ArtistGrid/ArtistGridStoredLists.cs",
            "Core/Music/ChosenLyricsFiles.cs"
        };

        Assert.Empty(jsonWriters.Except(allowed, StringComparer.Ordinal));
    }

    [Fact]
    public void RemovedLegacyMatcher_CannotBeRegistered()
    {
        var productionRoot = Path.Combine(FindRepositoryRoot(), "allstarr");
        var source = string.Join('\n', Directory.GetFiles(productionRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}",
                StringComparison.Ordinal))
            .Select(File.ReadAllText));

        foreach (var removed in new[]
                 {
                     "SpotifyPlaylistMatchingAdapter", "PlaylistMatchingCoordinator",
                     "LegacyPlaylistMatchRecovery", "IPlaylistMatchingCoordinator"
                 })
            Assert.DoesNotContain(removed, source, StringComparison.Ordinal);
    }

    [Fact]
    public void StateOwnershipMatrix_ExplicitlyAllowsNonBusinessArtifacts()
    {
        var architecture = File.ReadAllText(
            Path.Combine(FindRepositoryRoot(), "docs", "architecture", "overview.md"));
        foreach (var allowed in new[]
                 {
                     "Managed audio and artwork", "target playlist files",
                     "kept lyrics sidecars", "installed extension package payloads",
                     "encryption key ring", "verified backup artifacts",
                     "Rebuildable media cache with bounded size/TTL",
                     "atomic staging files", "data-directory location"
                 })
            Assert.Contains(allowed, architecture, StringComparison.OrdinalIgnoreCase);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "allstarr.sln")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("Could not locate allstarr.sln");
    }
}
