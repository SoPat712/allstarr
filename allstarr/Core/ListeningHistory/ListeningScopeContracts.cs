namespace allstarr.Core.ListeningHistory;

/// <summary>One listener on one backend: the scope listening history and personal accounts are kept under.</summary>
public sealed record IntelligenceScope(Guid OwnerUserId, string Protocol,
    string BackendInstanceId);
