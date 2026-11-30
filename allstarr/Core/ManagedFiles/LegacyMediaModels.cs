namespace allstarr.Core.ManagedFiles;

public sealed record LegacyMediaFileSnapshot(Guid RootId, string RootPath, string Path, long Length,
    string DeviceId, string FileId, long LastWriteUtcTicks, bool Kept,
    string? ProviderId, string? ExternalId, KeptRecordingMetadata Metadata);

/// <summary>A version 2 kept or download folder under an approved mount that the file import walks.</summary>
public sealed record LegacyMediaRoot(Guid RootId, string RootPath, bool Kept);

/// <summary>An entry that could not be read. <see cref="Path"/> is relative to <see cref="Mount"/>.</summary>
public sealed record LegacyMediaProblem(string Mount, string Path, string Reason);

public sealed record LegacyMediaPlan(IReadOnlyList<LegacyMediaFileSnapshot> Files, IReadOnlyList<string> Notices)
{
    public IReadOnlyList<LegacyMediaRoot> Roots { get; init; } = [];
    // The preview stopped at its bound; the import job walks every folder of every root.
    public bool MoreThanOnePass { get; init; }
    public int AlreadyRecorded { get; init; }
    public int ProblemCount { get; init; }
    public IReadOnlyList<LegacyMediaProblem> Problems { get; init; } = [];
    public static LegacyMediaPlan Empty { get; } = new([], []);
}

public sealed record LegacyMediaPreview(int Files, int Identified, int NeedsIdentification, IReadOnlyList<string> Notices)
{
    public bool MoreThanOnePass { get; init; }
    public int AlreadyRecorded { get; init; }
    public int ProblemCount { get; init; }
    public IReadOnlyList<LegacyMediaProblem> Problems { get; init; } = [];

    internal static LegacyMediaPreview From(LegacyMediaPlan plan) =>
        new(plan.Files.Count, plan.Files.Count(item => item.ProviderId != null), plan.Files.Count(item => item.ProviderId == null), plan.Notices)
        {
            MoreThanOnePass = plan.MoreThanOnePass,
            AlreadyRecorded = plan.AlreadyRecorded,
            ProblemCount = plan.ProblemCount,
            Problems = plan.Problems
        };
}

public sealed class LegacyMediaAdoptionRecord
{
    public Guid Id { get; set; }
    public Guid ImportId { get; set; }
    public Guid ManagedFileId { get; set; }
    public Guid? CanonicalRecordingId { get; set; }
    public string? ProviderId { get; set; }
    public string? ExternalId { get; set; }
    public bool Kept { get; set; }
    public string MetadataJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; }
}
