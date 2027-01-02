using System.Text.Json;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Enrichment;

public sealed record PromotionQualityFloor(string CodecFamily = "lossless", int MinBitDepth = 16, int MinSampleRate = 44100);
public sealed record PromotionQualityCeiling(int MaxBitDepth = 24, int MaxSampleRate = 96000);

public sealed record PromotionProfile
{
    public const string DefaultNamingScript = "$if2(%albumartist%,%artist%)/%album%$if(%year%, \\(%year%\\))/$if($gt(%totaldiscs%,1),%discnumber%-)$num(%tracknumber%,2) - %title%.%_extension%";
    public string NamingScript { get; init; } = DefaultNamingScript;
    public bool NamingConfirmed { get; init; }
    public Guid? LibraryRootId { get; init; }
    public PromotionQualityFloor QualityFloor { get; init; } = new();
    public PromotionQualityCeiling HiResCeiling { get; init; } = new();
    public bool FakeLosslessCheck { get; init; } = true;
    public bool AllowLossy { get; init; }
    public bool MusicBrainzTags { get; init; } = true;
    public string CoverMode { get; init; } = "both";
    /// <summary>The longest side, in pixels, of the cover put inside a song file; 0 embeds it as the service gives it.</summary>
    public int EmbeddedCoverSize { get; init; } = DefaultEmbeddedCoverSize;
    public const int DefaultEmbeddedCoverSize = 1000;
    public string LyricsMode { get; init; } = "both";
    public bool ReplayGain { get; init; } = true;
    // A song's add button adds that song unless the listener or household chose whole albums.
    public string DefaultUnit { get; init; } = "song";
    // Once the media server has the song it is the library's; Allstarr's own copy would only be the same audio twice.
    public bool RemoveKeptCopy { get; init; } = true;
}

/// <summary>
/// How much each listener may add in a rolling period: a number of additions (an album counts as one) and, optionally,
/// the bytes those additions placed. A null limit is off; administrators have no allowance.
/// </summary>
public sealed record PromotionAllowance(int? Requests = null, int PeriodDays = 7, long? StorageBytes = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Enabled => Requests != null || StorageBytes != null;
}

/// <param name="Allowance">Left out when saving, the saved allowance stays as it is.</param>
public sealed record HouseholdPromotionProfile(PromotionProfile Values, string AddWithoutApproval = "admins-and-trusted-listeners",
    PromotionAllowance? Allowance = null);
public sealed record PersonalPromotionProfile(PromotionProfile Values, HouseholdPromotionProfile HouseholdDefault, bool UsesHouseholdDefault);

public sealed class PromotionProfileValidationException(IReadOnlyList<PromotionNamingError> errors)
    : ArgumentException("The naming script is invalid.")
{
    public IReadOnlyList<PromotionNamingError> Errors { get; } = errors;
}

public sealed class PromotionProfiles(IDbContextFactory<AllstarrDbContext> factory, PromotionRoots? roots = null,
    IBackendLibraryAccessResolver? libraryAccess = null)
{
    private const string HouseholdKey = "household";
    private readonly SemaphoreSlim gate = new(1, 1);

    // effectiveRoot fills in the folder the listener's adds actually go to; the settings page reads the saved choice instead.
    public async Task<PersonalPromotionProfile> GetMineAsync(ProtocolExecutionContext context, CancellationToken token = default,
        bool effectiveRoot = true)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var user = await RequireUserAsync(db, context, token);
        var household = await ReadHouseholdAsync(db, token);
        var key = user.Id.ToString("N");
        var saved = await db.PromotionProfiles.AsNoTracking().SingleOrDefaultAsync(item => item.Key == key && item.OwnerUserId == user.Id, token);
        var values = saved == null ? household.Values : JsonSerializer.Deserialize<PromotionProfile>(saved.PayloadJson)!;
        return new(effectiveRoot ? await WithEffectiveRootAsync(context, values, household, token) : values, household, saved == null);
    }

    internal async Task<PromotionRoot[]> AccessibleRootsAsync(ProtocolExecutionContext context, CancellationToken token)
    {
        if (roots == null || libraryAccess == null) return [];
        var access = await libraryAccess.ResolveAsync(context, token);
        var candidates = new List<PromotionRoot>();
        foreach (var root in await roots.ReadAsync(token))
        {
            if (root.BackendLibraryId == null || !access.Allows(root.BackendLibraryId)) continue;
            try { candidates.Add(await roots.RequireAsync(root.Id, token, checkFreeSpace: false)); }
            catch (PromotionException) { }
        }
        return candidates.ToArray();
    }

    public async Task<PromotionSetup> SetupAsync(ProtocolExecutionContext context, CancellationToken token = default) =>
        await roots!.SetupAsync((await GetMineAsync(context, token)).Values.LibraryRootId ?? Guid.Empty, token);

    private async Task<PromotionProfile> WithEffectiveRootAsync(ProtocolExecutionContext context, PromotionProfile values,
        HouseholdPromotionProfile household, CancellationToken token)
    {
        var rootId = values.LibraryRootId ?? household.Values.LibraryRootId;
        if (rootId == null && await AccessibleRootsAsync(context, token) is { Length: 1 } candidates)
            rootId = candidates[0].Id;
        return values with { LibraryRootId = rootId };
    }

    public async Task<HouseholdPromotionProfile> GetHouseholdAsync(ProtocolExecutionContext context, CancellationToken token = default)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        await RequireUserAsync(db, context, token, administrator: true);
        return await ReadHouseholdAsync(db, token);
    }

    public async Task<PersonalPromotionProfile> SaveMineAsync(ProtocolExecutionContext context, PromotionProfile? profile, CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var user = await RequireUserAsync(db, context, token);
            if (profile != null) await ValidateAsync(profile, token);
            var key = user.Id.ToString("N");
            var saved = await db.PromotionProfiles.SingleOrDefaultAsync(item => item.Key == key && item.OwnerUserId == user.Id, token);
            if (profile == null)
            {
                if (saved != null) db.PromotionProfiles.Remove(saved);
            }
            else await SaveAsync(db, key, user.Id, JsonSerializer.Serialize(profile), token);
            await db.SaveChangesAsync(token);
            var household = await ReadHouseholdAsync(db, token);
            return new(profile ?? household.Values, household, profile == null);
        }
        finally { gate.Release(); }
    }

    public async Task<HouseholdPromotionProfile> SaveHouseholdAsync(ProtocolExecutionContext context, HouseholdPromotionProfile profile,
        CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            await RequireUserAsync(db, context, token, administrator: true);
            if (profile == null || profile.AddWithoutApproval is not ("admins" or "admins-and-trusted-listeners"))
                throw new ArgumentException("Choose which household roles may add without approval.");
            await ValidateAsync(profile.Values, token);
            if (profile.Allowance is { } allowance && (allowance.Requests is < 1 or > 10000 || allowance.PeriodDays is < 1 or > 365 ||
                allowance.StorageBytes is < 1 or > 1L << 50))
                throw new ArgumentException("Choose an allowance of 1 to 10,000 additions or a storage budget, over 1 to 365 days.");
            profile = profile with { Allowance = profile.Allowance ?? (await ReadHouseholdAsync(db, token)).Allowance };
            await SaveAsync(db, HouseholdKey, null, JsonSerializer.Serialize(profile), token);
            await db.SaveChangesAsync(token);
            return profile;
        }
        finally { gate.Release(); }
    }

    internal static async Task<UserRecord> RequireUserAsync(AllstarrDbContext db, ProtocolExecutionContext context,
        CancellationToken token, bool administrator = false)
    {
        if (context.Principal == null) throw new UnauthorizedAccessException("A linked backend user is required.");
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(item => item.Id == context.Principal.UserId && item.Enabled &&
            item.BackendInstanceId == context.BackendInstanceId && item.BackendPrincipalId == context.VerifiedBackendPrincipalId, token);
        var protocol = context.Protocol == ProtocolKind.Jellyfin ? "jellyfin" : "subsonic";
        if (user == null || user.BackendType != protocol && !(protocol == "subsonic" && user.BackendType is "navidrome" or "opensubsonic") ||
            administrator && !user.IsAdmin)
            throw new UnauthorizedAccessException("The linked backend identity is unavailable.");
        return user;
    }

    private static readonly Song ExampleSong = new()
    { Title = "Title", Artist = "Artist", AlbumArtist = "Artist", Album = "Album", Year = 2000, Track = 1, DiscNumber = 1 };

    private async Task ValidateAsync(PromotionProfile profile, CancellationToken token)
    {
        if (profile == null) throw new ArgumentException("A promotion profile is required.");
        var errors = PromotionNaming.Validate(profile.NamingScript);
        if (errors.Count == 0) errors = PromotionNaming.RenderFile(profile.NamingScript, PromotionSongFields.FromSong(ExampleSong)).Errors;
        if (errors.Count > 0) throw new PromotionProfileValidationException(errors);
        var floor = profile.QualityFloor;
        var ceiling = profile.HiResCeiling;
        if (profile.LibraryRootId == Guid.Empty || floor == null || ceiling == null ||
            floor.CodecFamily is not ("lossless" or "lossy" or "any") ||
            floor.MinBitDepth is < 0 or > 32 || floor.CodecFamily == "lossless" && floor.MinBitDepth == 0 ||
            floor.MinSampleRate is < 8000 or > 768000 || ceiling.MaxBitDepth is < 16 or > 32 ||
            ceiling.MaxSampleRate is < 44100 or > 768000 || floor.MinBitDepth > ceiling.MaxBitDepth || floor.MinSampleRate > ceiling.MaxSampleRate ||
            floor.CodecFamily is "lossy" or "any" && !profile.AllowLossy ||
            profile.CoverMode is not ("none" or "embedded" or "cover.jpg" or "both") ||
            profile.EmbeddedCoverSize is not (0 or >= PromotionCover.SmallestCoverSide and <= 4096) ||
            profile.LyricsMode is not ("off" or ".lrc" or "embedded" or "both") || profile.DefaultUnit is not ("album" or "song"))
            throw new ArgumentException("The promotion profile contains an invalid quality, root or mode.");
        if (roots != null && profile.LibraryRootId is { } rootId && !(await roots.ReadAsync(token)).Any(item => item.Id == rootId))
            throw new ArgumentException("Choose an approved library root.");
    }

    private static async Task<HouseholdPromotionProfile> ReadHouseholdAsync(AllstarrDbContext db, CancellationToken token)
    {
        var saved = await db.PromotionProfiles.AsNoTracking().SingleOrDefaultAsync(item => item.Key == HouseholdKey && item.OwnerUserId == null, token);
        var profile = saved == null ? new(new()) : JsonSerializer.Deserialize<HouseholdPromotionProfile>(saved.PayloadJson)!;
        return profile with { Allowance = profile.Allowance ?? new() };
    }

    private static async Task SaveAsync(AllstarrDbContext db, string key, Guid? owner, string payload, CancellationToken token)
    {
        var saved = await db.PromotionProfiles.SingleOrDefaultAsync(item => item.Key == key, token);
        if (saved == null)
        {
            saved = new() { Key = key, OwnerUserId = owner };
            db.PromotionProfiles.Add(saved);
        }
        saved.PayloadJson = payload;
        saved.Revision++;
    }
}
