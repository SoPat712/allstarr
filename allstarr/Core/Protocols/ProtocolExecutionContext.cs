using allstarr.Providers.Contracts;
using allstarr.Core.Identity;
using allstarr.Core.Operations;
using allstarr.Core.Settings;
using allstarr.Middleware;
using System.Text.Json.Serialization;

namespace allstarr.Core.Protocols;

public enum ProtocolKind
{
    Unknown = 0,
    Jellyfin = 1,
    Subsonic = 2
}

public sealed record ProtocolClientDescriptor
{
    public ProtocolClientDescriptor(
        string? clientId = null,
        string? deviceId = null,
        string? deviceName = null)
    {
        ClientId = ProviderContractValidation.OptionalText(clientId, nameof(clientId), 200);
        DeviceId = ProviderContractValidation.OptionalText(deviceId, nameof(deviceId), 200);
        DeviceName = ProviderContractValidation.OptionalText(deviceName, nameof(deviceName), 200);
    }

    public string? ClientId { get; }

    public string? DeviceId { get; }

    public string? DeviceName { get; }
}

public sealed record ProtocolExecutionContext
{
    internal bool RefreshLyrics { get; init; }
    /// <summary>Asks the services again instead of using what they answered to the same search a while ago.</summary>
    internal bool RefreshSearch { get; init; }
    /// <summary>
    /// Lets a search take its whole time for every service instead of answering once a few have results: nobody waits
    /// for it, and it needs to know which services have something rather than to show something soon.
    /// </summary>
    internal bool SearchEveryService { get; init; }
    /// <summary>
    /// The only services a streamed search asks, by id; null asks every service the listener uses. Naming a service picks
    /// it by hand, so one set to Manual only is asked too, but one that is off or closed to the listener still isn't.
    /// </summary>
    internal IReadOnlySet<string>? SearchSources { get; init; }
    /// <summary>Told how many services a streamed search asks for songs, albums and artists, before any of them has answered.</summary>
    internal Action<int>? SearchAsks { get; init; }
    public ProtocolExecutionContext(
        ProtocolKind protocol,
        string backendInstanceId,
        string verifiedBackendPrincipalId,
        AllstarrPrincipal? principal,
        string correlationId,
        DateTimeOffset deadline,
        CancellationToken cancellationToken,
        ProtocolClientDescriptor? client = null)
    {
        if (!Enum.IsDefined(protocol) || protocol == ProtocolKind.Unknown)
        {
            throw new ArgumentOutOfRangeException(nameof(protocol));
        }

        if (deadline == default)
        {
            throw new ArgumentException("A protocol execution deadline is required.", nameof(deadline));
        }

        BackendInstanceId = ProviderContractValidation.RequiredText(
            backendInstanceId,
            nameof(backendInstanceId),
            200);
        VerifiedBackendPrincipalId = ProviderContractValidation.RequiredText(
            verifiedBackendPrincipalId,
            nameof(verifiedBackendPrincipalId),
            500);
        CorrelationId = ProviderContractValidation.RequiredText(
            correlationId,
            nameof(correlationId),
            100);

        var expectedBackendType = protocol.ToString().ToLowerInvariant();
        if (principal != null &&
            (!principal.BackendType.Equals(expectedBackendType, StringComparison.Ordinal) ||
             !principal.BackendInstanceId.Equals(BackendInstanceId, StringComparison.Ordinal) ||
             !principal.BackendPrincipalId.Equals(VerifiedBackendPrincipalId, StringComparison.Ordinal)))
        {
            throw new UnauthorizedAccessException(
                "The canonical principal does not match the verified protocol principal.");
        }

        Protocol = protocol;
        Principal = principal;
        Client = client ?? new ProtocolClientDescriptor();
        Deadline = deadline;
        CancellationToken = cancellationToken;
        Actor = principal == null
            ? null
            : new ProviderActorContext(
                principal.IsAdministrator
                    ? ProviderActorKind.Administrator
                    : ProviderActorKind.User,
                principal.UserId,
                new ProviderBackendPrincipal(
                    principal.BackendType,
                    principal.BackendInstanceId,
                    principal.BackendPrincipalId));
    }

    public ProtocolKind Protocol { get; }

    public string BackendInstanceId { get; }

    public string VerifiedBackendPrincipalId { get; }

    public AllstarrPrincipal? Principal { get; }

    public ProviderActorContext? Actor { get; }

    public ProtocolClientDescriptor Client { get; }

    public string CorrelationId { get; }

    public DateTimeOffset Deadline { get; private init; }

    [JsonIgnore]
    public CancellationToken CancellationToken { get; private init; }

    public bool CanRunUserScopedWork => Actor != null;

    /// <summary>The same listener and client for work that goes on after the request, with its own end.</summary>
    public ProtocolExecutionContext Detached(DateTimeOffset deadline, CancellationToken cancellationToken) =>
        new(Protocol, BackendInstanceId, VerifiedBackendPrincipalId, Principal, CorrelationId, deadline, cancellationToken, Client)
        { Policy = Policy, RequestedItemId = RequestedItemId };

    /// <summary>The same request with a token of its own, for a part of it that may be given up before the rest.</summary>
    internal ProtocolExecutionContext Within(CancellationToken cancellationToken) => this with { CancellationToken = cancellationToken };

    internal ProtocolExecutionContext Within(DateTimeOffset deadline, CancellationToken cancellationToken) =>
        this with { Deadline = deadline, CancellationToken = cancellationToken };

    public EffectiveProviderPolicySnapshot? Policy { get; init; }

    public string? RequestedItemId { get; init; }

    /// <summary>Set while one request plans a route for each song of a listing.</summary>
    internal allstarr.Providers.Contracts.ProviderRouteBatch? RouteBatch { get; init; }

    public bool IsPreparation { get; init; }

    public ProviderAudioQuality PreparationQuality { get; init; } = ProviderAudioQuality.Any;

    public bool IsOriginalDownload { get; init; }

    public bool RetainOriginalMedia { get; init; }

    public bool IsReadOnly { get; init; }

    internal bool UseStoredBackendCredentials { get; init; }

    internal Guid? BackendCredentialReferenceId { get; init; }

    public allstarr.Core.Music.ProviderAudioDeliveryRequest? AudioDelivery { get; init; }

    public ProviderActorContext RequireActor() => Actor ?? throw new UnauthorizedAccessException(
        "The verified backend principal is not linked to an Allstarr user.");
}

public sealed class ProtocolExecutionOptions
{
    public const string SectionName = "ProtocolExecution";

    public int OperationTimeoutSeconds { get; set; } = 30;

    public int DownloadStreamTimeoutSeconds { get; set; } = 150;

    public int DownloadDiagnosticTimeoutSeconds { get; set; } = 180;

    public int SourceStartTimeoutSeconds { get; set; } = 15;

    public TimeSpan GetSourceStartTimeout()
    {
        if (SourceStartTimeoutSeconds is < 1 or > 150)
            throw new InvalidOperationException("ProtocolExecution:SourceStartTimeoutSeconds must be between 1 and 150.");
        return TimeSpan.FromSeconds(SourceStartTimeoutSeconds);
    }

    public TimeSpan GetDownloadDiagnosticTimeout()
    {
        if (DownloadDiagnosticTimeoutSeconds is < 1 or > 300)
        {
            throw new InvalidOperationException(
                "ProtocolExecution:DownloadDiagnosticTimeoutSeconds must be between 1 and 300.");
        }

        return TimeSpan.FromSeconds(DownloadDiagnosticTimeoutSeconds);
    }

    public TimeSpan GetOperationTimeout()
    {
        if (OperationTimeoutSeconds is < 1 or > 300)
        {
            throw new InvalidOperationException(
                "ProtocolExecution:OperationTimeoutSeconds must be between 1 and 300.");
        }

        return TimeSpan.FromSeconds(OperationTimeoutSeconds);
    }

    public TimeSpan GetDownloadStreamTimeout()
    {
        if (DownloadStreamTimeoutSeconds is < 30 or > 300)
        {
            throw new InvalidOperationException(
                "ProtocolExecution:DownloadStreamTimeoutSeconds must be between 30 and 300.");
        }

        return TimeSpan.FromSeconds(DownloadStreamTimeoutSeconds);
    }
}

public sealed class ProtocolExecutionContextFactory
{
    public const string HttpContextItemKey = "allstarr.protocol-execution-context";

    private readonly ProtocolExecutionOptions _options;
    private readonly IPlatformClock _clock;
    private readonly IdentityOptions _identityOptions;

    public ProtocolExecutionContextFactory(
        ProtocolExecutionOptions options,
        IPlatformClock clock,
        IdentityOptions identityOptions)
    {
        _options = options;
        _clock = clock;
        _identityOptions = identityOptions;
    }

    public ProtocolExecutionContext Create(
        HttpContext httpContext,
        ProtocolKind protocol,
        string verifiedBackendPrincipalId,
        string? backendInstanceId = null,
        ProtocolClientDescriptor? client = null)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        var principal = httpContext.Items.TryGetValue(
                BackendIdentityResolver.HttpContextPrincipalItemKey,
                out var value)
            ? value as AllstarrPrincipal
            : null;
        var correlationId = httpContext.Items[
                CorrelationMiddleware.HttpContextItemKey]?.ToString()
            ?? httpContext.TraceIdentifier;
        correlationId = correlationId.Length <= 100
            ? correlationId
            : correlationId[..100];
        backendInstanceId ??= principal?.BackendInstanceId ?? _identityOptions.BackendInstanceId;

        return new ProtocolExecutionContext(
            protocol,
            backendInstanceId,
            verifiedBackendPrincipalId,
            principal,
            correlationId,
            _clock.UtcNow.Add(_options.GetOperationTimeout()),
            httpContext.RequestAborted,
            client);
    }
}

public static class ProtocolExecutionHttpContextExtensions
{
    public static ProtocolExecutionContext? GetProtocolExecutionContext(this HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        return httpContext.Items.TryGetValue(
                ProtocolExecutionContextFactory.HttpContextItemKey,
                out var value)
            ? value as ProtocolExecutionContext
            : null;
    }

    public static ProtocolExecutionContext RequireProtocolExecutionContext(this HttpContext httpContext) =>
        httpContext.GetProtocolExecutionContext()
        ?? throw new InvalidOperationException(
            "No verified protocol execution context is available for this request.");
}
