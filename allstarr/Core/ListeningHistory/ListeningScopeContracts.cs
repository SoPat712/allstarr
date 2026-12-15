namespace allstarr.Core.Intelligence;

/// <summary>One listener on one backend: the scope listening history, signals and personal accounts are kept under.</summary>
public sealed record IntelligenceScope(Guid OwnerUserId, string Protocol,
    string BackendInstanceId);

public interface IRecommendationSignalWriter
{
    Task<bool> WriteAsync(IntelligenceScope scope, string signalType, string trackKey,
        double value, DateTimeOffset observedAt, CancellationToken cancellationToken = default);
}
public interface IIdempotentRecommendationSignalWriter : IRecommendationSignalWriter
{
    Task<bool> WriteIdempotentAsync(IntelligenceScope scope, string signalType, string trackKey, double value,
        DateTimeOffset observedAt, string signalKey, Guid sourceJobId, CancellationToken cancellationToken = default);
}
