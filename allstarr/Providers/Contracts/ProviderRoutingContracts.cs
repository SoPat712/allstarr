using allstarr.Core.Storage;

namespace allstarr.Providers.Contracts;

/// <param name="EvenSignedOut">The account is only needed to read what Allstarr stored under it, so one whose sign-in ran
/// out will do when none is signed in.</param>
public sealed record ProviderRouteAccountRequest(
    ProviderActorContext Actor,
    string ProviderId,
    ProviderCapabilityKind Capability,
    Guid? RequestedAccountId,
    IReadOnlyCollection<ProviderAccountScope>? AllowedScopes = null,
    bool AllowSharedAccount = true,
    bool AllowManagedDiagnosticAccount = false,
    bool EvenSignedOut = false);

public sealed record ProviderRouteAccountResolution(
    ProviderAccountContext Account,
    long CurrentRevision);

public sealed class ProviderAccountAudienceDeniedException() : UnauthorizedAccessException("The provider account is personal to another listener.");

public interface IProviderRouteAccountResolver
{
    Task<ProviderRouteAccountResolution?> ResolveAsync(
        ProviderRouteAccountRequest request,
        CancellationToken cancellationToken = default);
}

public enum ProviderRouteHealthState
{
    Unknown,
    Healthy,
    Degraded,
    Unavailable,
    Unauthorized
}

public sealed record ProviderRouteHealthSnapshot(
    ProviderRouteHealthState State,
    bool CircuitOpen,
    long? AccountRevision = null,
    string? ReasonCode = null)
{
    /// <summary>The revision of the account whose sign-in the service refused at its last word; a new sign-in raises it.</summary>
    public long? RefusedRevision { get; init; }
}

public interface IProviderRouteHealthSource
{
    ProviderRouteHealthSnapshot Get(
        string providerId,
        Guid? providerAccountId,
        ProviderCapabilityKind capability);
}

public interface IProviderRouteSidecarSource
{
    bool IsReady(string dependencyId);
}

public sealed record ProviderRouteProviderState
{
    public ProviderRouteProviderState(
        string providerId,
        bool capabilityEnabled = true,
        Guid? requestedAccountId = null,
        long? expectedAccountRevision = null,
        IEnumerable<ProviderAudioQuality>? availableQualities = null,
        string? trackCatalog = null,
        bool? isExplicit = null,
        bool rateLimitBudgetAvailable = true,
        bool storageCapacityAvailable = true,
        bool providerTermsAllowed = true,
        IEnumerable<ProviderAccountScope>? allowedAccountScopes = null)
    {
        ProviderId = ProviderContractValidation.ProviderId(providerId, nameof(providerId));
        if (requestedAccountId == Guid.Empty)
        {
            throw new ArgumentException("A requested account ID cannot be empty.", nameof(requestedAccountId));
        }

        if (expectedAccountRevision < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedAccountRevision));
        }

        var qualities = (availableQualities ?? [])
            .OrderBy(item => item)
            .ToArray();
        if (qualities.Any(item => !Enum.IsDefined(item)) || qualities.Distinct().Count() != qualities.Length)
        {
            throw new ArgumentException("Available qualities must be valid and unique.", nameof(availableQualities));
        }

        CapabilityEnabled = capabilityEnabled;
        RequestedAccountId = requestedAccountId;
        ExpectedAccountRevision = expectedAccountRevision;
        AvailableQualities = Array.AsReadOnly(qualities);
        TrackCatalog = trackCatalog == null
            ? null
            : ProviderContractValidation.Catalog(trackCatalog, nameof(trackCatalog));
        IsExplicit = isExplicit;
        RateLimitBudgetAvailable = rateLimitBudgetAvailable;
        StorageCapacityAvailable = storageCapacityAvailable;
        ProviderTermsAllowed = providerTermsAllowed;
        var scopes = allowedAccountScopes?.ToArray();
        if (scopes != null && (scopes.Any(scope => !Enum.IsDefined(scope)) || scopes.Distinct().Count() != scopes.Length))
            throw new ArgumentException("Allowed account scopes must be valid and unique.", nameof(allowedAccountScopes));
        AllowedAccountScopes = scopes == null ? null : Array.AsReadOnly(scopes);
    }

    public string ProviderId { get; }

    public bool CapabilityEnabled { get; }

    public Guid? RequestedAccountId { get; }

    public long? ExpectedAccountRevision { get; }

    public IReadOnlyList<ProviderAudioQuality> AvailableQualities { get; }

    public string? TrackCatalog { get; }

    public bool? IsExplicit { get; }

    public bool RateLimitBudgetAvailable { get; }

    public bool StorageCapacityAvailable { get; }

    public bool ProviderTermsAllowed { get; }

    public IReadOnlyList<ProviderAccountScope>? AllowedAccountScopes { get; }
}

public enum ProviderRoutePurpose { Automatic, ManualSelection }

public sealed record ProviderRouteRequest
{
    public ProviderRouteRequest(
        ProviderCapabilityKind capability,
        ProviderActorContext actor,
        ProviderExecutionPolicy policy,
        string operationId,
        string correlationId,
        DateTimeOffset deadline,
        IEnumerable<string> providerPriority,
        IEnumerable<ProviderRouteProviderState>? providerStates = null,
        ProviderExternalResourceId? sourceTrackId = null,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default,
        ProviderRoutePurpose purpose = ProviderRoutePurpose.Automatic)
    {
        if (!Enum.IsDefined(capability))
        {
            throw new ArgumentOutOfRangeException(nameof(capability));
        }

        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(policy);
        if (deadline == default)
        {
            throw new ArgumentException("A route deadline is required.", nameof(deadline));
        }

        var priority = providerPriority
            .Select(item => ProviderContractValidation.ProviderId(item, nameof(providerPriority)))
            .ToArray();
        if (priority.Distinct(StringComparer.Ordinal).Count() != priority.Length)
        {
            throw new ArgumentException("Provider priority cannot contain duplicates.", nameof(providerPriority));
        }

        var states = (providerStates ?? [])
            .ToDictionary(item => item.ProviderId, StringComparer.Ordinal);
        if (sourceTrackId != null && sourceTrackId.ResourceKind != ProviderResourceKind.Track)
        {
            throw new ArgumentException("Route identity fallback accepts only track IDs.", nameof(sourceTrackId));
        }

        Capability = capability;
        Actor = actor;
        Policy = policy;
        OperationId = ProviderContractValidation.RequiredText(operationId, nameof(operationId), 100);
        CorrelationId = ProviderContractValidation.RequiredText(correlationId, nameof(correlationId), 100);
        Deadline = deadline;
        ProviderPriority = Array.AsReadOnly(priority);
        ProviderStates = states;
        SourceTrackId = sourceTrackId;
        IdempotencyKey = ProviderContractValidation.OptionalText(idempotencyKey, nameof(idempotencyKey), 300);
        CancellationToken = cancellationToken;
        if (!Enum.IsDefined(purpose)) throw new ArgumentOutOfRangeException(nameof(purpose));
        Purpose = purpose;
    }

    public ProviderCapabilityKind Capability { get; }

    public ProviderActorContext Actor { get; }

    public ProviderExecutionPolicy Policy { get; }

    public string OperationId { get; }

    public string CorrelationId { get; }

    public DateTimeOffset Deadline { get; }

    public IReadOnlyList<string> ProviderPriority { get; }

    public IReadOnlyDictionary<string, ProviderRouteProviderState> ProviderStates { get; }

    public ProviderExternalResourceId? SourceTrackId { get; }

    public string? IdempotencyKey { get; }

    public CancellationToken CancellationToken { get; }

    public ProviderRoutePurpose Purpose { get; }

    public bool CacheOnly { get; init; }

    /// <summary>The plan only names the account the source would be used with. Nothing is asked of the source, so its
    /// pauses, health and request budget don't leave it out.</summary>
    public bool AccountOnly { get; init; }

    /// <summary>What this plan shares with the other songs of the same listing.</summary>
    public ProviderRouteBatch? Batch { get; init; }
}

public enum ProviderRouteDecisionStatus
{
    Accepted,
    Rejected
}

public sealed record ProviderRouteCandidateDecision(
    string ProviderId,
    Guid? ProviderAccountId,
    ProviderRouteDecisionStatus Status,
    string ReasonCode,
    int Priority);

public sealed record ProviderRouteDecisionRecord(
    string CorrelationId,
    ProviderCapabilityKind Capability,
    string? SelectedProviderId,
    Guid? SelectedProviderAccountId,
    IReadOnlyList<ProviderRouteCandidateDecision> Candidates);

public sealed record ProviderRouteCandidate<TCapability>(
    int Priority,
    ProviderDescriptor Provider,
    ProviderCapabilityDescriptor Descriptor,
    TCapability Implementation,
    ProviderExecutionContext Context,
    ProviderExternalResourceId? TrackId)
    where TCapability : class, IProviderCapability;

public sealed record ProviderRoutePlan<TCapability>(
    ProviderRouteRequest Request,
    IReadOnlyList<ProviderRouteCandidate<TCapability>> Candidates,
    ProviderRouteDecisionRecord Decision)
    where TCapability : class, IProviderCapability;

public enum ProviderFallbackDisposition
{
    Advance,
    StopPolicy,
    StopFailure,
    Exhausted
}

public sealed record ProviderFallbackDecision<TCapability>(
    ProviderFallbackDisposition Disposition,
    string ReasonCode,
    ProviderRouteCandidate<TCapability>? NextCandidate)
    where TCapability : class, IProviderCapability;
