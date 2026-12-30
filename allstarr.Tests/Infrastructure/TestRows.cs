using allstarr.Core.Storage;

namespace allstarr.Tests;

internal static class TestRows
{
    public static UserRecord User(Guid id, string principal, string name, DateTimeOffset at = default, bool admin = false,
        string backend = "jellyfin", string instance = "backend") => new()
        {
            Id = id,
            BackendType = backend,
            BackendInstanceId = instance,
            BackendPrincipalId = principal,
            DisplayName = name,
            IsAdmin = admin,
            Enabled = true,
            CreatedAt = at,
            UpdatedAt = at,
            LastSeenAt = at
        };

    public static ProviderAccountRecord Account(Guid id, Guid? owner, string provider, string name = "", DateTimeOffset at = default,
        long revision = 0, bool enabled = true) => new()
        {
            Id = id,
            OwnerUserId = owner,
            ProviderId = provider,
            DisplayName = name,
            Enabled = enabled,
            Revision = revision,
            CreatedAt = at,
            UpdatedAt = at
        };
}
