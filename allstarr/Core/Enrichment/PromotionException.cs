namespace allstarr.Core.Enrichment;

public enum PromotionFailure
{
    LibraryFolderNotSet,
    LibraryFolderUnavailable,
    LibraryFolderFull,
    LibraryFolderMissing,
    LibraryFolderReadOnly,
    LibraryFolderMismatch,
    NamingPatternNotSelected,
    NamingMetadataMissing,
    ReleaseMetadataUnavailable,
    DestinationChoiceRequired,
    ExistingAlbumLayoutMismatch,
    SourceChanged,
    PromotionChanged,
    NotAuthorized,
    InvalidRequest,
    NotResumable
}

public sealed class PromotionException(PromotionFailure failure) : InvalidOperationException(MessageFor(failure))
{
    public PromotionFailure Failure { get; } = failure;
    public string Reason => Failure switch
    {
        PromotionFailure.LibraryFolderNotSet => "library-folder-not-set",
        PromotionFailure.LibraryFolderUnavailable => "library-folder-unavailable",
        PromotionFailure.LibraryFolderFull => "library-folder-full",
        PromotionFailure.LibraryFolderMissing => "library-folder-missing",
        PromotionFailure.LibraryFolderReadOnly => "library-folder-read-only",
        PromotionFailure.LibraryFolderMismatch => "library-folder-mismatch",
        PromotionFailure.NamingPatternNotSelected => "naming-pattern-not-selected",
        PromotionFailure.NamingMetadataMissing => "naming-metadata-missing",
        PromotionFailure.ReleaseMetadataUnavailable => "release-metadata-unavailable",
        PromotionFailure.DestinationChoiceRequired => "destination-choice-required",
        PromotionFailure.ExistingAlbumLayoutMismatch => "existing-album-layout-mismatch",
        PromotionFailure.SourceChanged => "source-changed",
        PromotionFailure.PromotionChanged => "promotion-changed",
        PromotionFailure.NotAuthorized => "not-authorized",
        PromotionFailure.NotResumable => "promotion-not-resumable",
        _ => "invalid-request"
    };
    public int Status => Failure switch
    {
        PromotionFailure.LibraryFolderNotSet or PromotionFailure.LibraryFolderUnavailable or PromotionFailure.LibraryFolderFull => 503,
        PromotionFailure.NotAuthorized => 403,
        PromotionFailure.LibraryFolderMismatch or PromotionFailure.LibraryFolderMissing or PromotionFailure.LibraryFolderReadOnly => 400,
        PromotionFailure.InvalidRequest => 400,
        _ => 409
    };

    private static string MessageFor(PromotionFailure failure) => failure switch
    {
        PromotionFailure.LibraryFolderNotSet => "Adding to your library isn't set up. Choose where added songs go in the dashboard under Settings → Library. Allstarr needs write access to that folder.",
        PromotionFailure.LibraryFolderUnavailable => "The approved library folder is unavailable. Ask an administrator to check its mount and write access.",
        PromotionFailure.LibraryFolderFull => "The library drive is almost full, so nothing was added. Free up space on it, then try again.",
        PromotionFailure.LibraryFolderMissing => "There's no folder at that path. Enter it the way Allstarr's container sees it.",
        PromotionFailure.LibraryFolderReadOnly => "Allstarr can't write in that folder. Give it write access there, then try again.",
        PromotionFailure.LibraryFolderMismatch => "This folder is not mapped to the selected Jellyfin library. Ask an administrator to select its music folder again.",
        PromotionFailure.NamingPatternNotSelected => "Choose and confirm a naming pattern under Settings → Library in the dashboard before adding songs.",
        PromotionFailure.DestinationChoiceRequired => "An existing album folder differs from the proposed destination. Open the song preview and choose which folder to use before adding it.",
        PromotionFailure.ExistingAlbumLayoutMismatch => "This album already has a folder that the selected naming pattern cannot reproduce. Choose a matching naming pattern under Settings → Library before adding songs.",
        PromotionFailure.ReleaseMetadataUnavailable => "The service's listing for this album is incomplete or doesn't clearly include this song, so the whole album can't be added. You can still add this song on its own.",
        PromotionFailure.NamingMetadataMissing => "This song is missing a year or track number used by your naming pattern. Choose a naming pattern without those fields under Settings → Library, or add the song from another service. Nothing was added.",
        PromotionFailure.SourceChanged => "The source copy changed or is no longer available. Refresh and choose a verified complete copy.",
        PromotionFailure.PromotionChanged => "The promotion changed. Review its current status before trying again.",
        PromotionFailure.NotAuthorized => "Your account isn't authorized to add to this library.",
        PromotionFailure.NotResumable => "There is nothing to try again here. That only works for an addition that stopped, was cancelled, holds songs it could not write, or could not confirm its songs in the library.",
        _ => "This promotion request is invalid. Review the song, folder and requested action."
    };
}
