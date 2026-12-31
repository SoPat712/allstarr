using allstarr.Core.Playback;
using allstarr.Providers.Contracts;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Identity;

public sealed record ProviderAccountResolutionRequest(
    AllstarrPrincipal Principal,
    string ProviderId,
    string Capability,
    Guid? RequestedAccountId = null,
    IReadOnlyCollection<ProviderAccountScope>? AllowedScopes = null,
    bool AllowSharedAccount = true,
    bool AllowManagedDiagnosticAccount = false);

public sealed record ResolvedProviderAccount(ProviderAccountRecord Account, string Reason);

public sealed class ProviderAccountResolver(IDbContextFactory<AllstarrDbContext> contextFactory)
{
    // One read for the enabled user and the accounts it may use: no row at all means the user is unavailable. Every plan asks
    // it for each source, so it is prepared once.
    private readonly Func<AllstarrDbContext, Guid, string, Guid?, bool, bool, bool, IAsyncEnumerable<ProviderAccountRecord?>> usableAccounts =
        EF.CompileAsyncQuery((AllstarrDbContext context, Guid userId, string providerId, Guid? requestedId, bool allowPersonal, bool allowShared,
            bool allowManagedDiagnosticAccount) =>
                from user in context.Users.AsNoTracking().Where(user => user.Id == userId && user.Enabled)
                from account in context.ProviderAccounts.AsNoTracking()
                    .Where(item => item.Enabled && item.ProviderId == providerId &&
                        (allowPersonal && item.OwnerUserId == userId ||
                         allowManagedDiagnosticAccount && item.Id == requestedId && item.OwnerUserId.HasValue ||
                         allowShared && item.OwnerUserId == null))
                    .Where(item => !item.SecretReferenceId.HasValue || context.SecretReferences.Any(secret =>
                        secret.Id == item.SecretReferenceId && secret.RevokedAt == null))
                    .DefaultIfEmpty()
                select account);

    public async Task<bool> HasOtherPersonalAccountAsync(Guid userId, string providerId,
        CancellationToken cancellationToken = default, Guid? accountId = null)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var accounts = await context.ProviderAccounts.AsNoTracking().Where(item => item.Enabled &&
            (!accountId.HasValue || item.Id == accountId) &&
            item.ProviderId == providerId && item.OwnerUserId != null && item.OwnerUserId != userId)
            .ToListAsync(cancellationToken);
        return accounts.Any(item => !ProviderAccountSettings.IsRemoved(item));
    }

    public async Task<ResolvedProviderAccount?> ResolveAsync(
        ProviderAccountResolutionRequest request,
        CancellationToken cancellationToken = default) =>
        (await ResolveCandidatesAsync(request, cancellationToken)).FirstOrDefault();

    public async Task<IReadOnlyList<ResolvedProviderAccount>> ResolveCandidatesAsync(
        ProviderAccountResolutionRequest request,
        CancellationToken cancellationToken = default)
    {
        using var timing = PlaybackStartTimings.Current?.Measure(PlaybackStartPhase.Account);
        if (string.IsNullOrWhiteSpace(request.ProviderId) || string.IsNullOrWhiteSpace(request.Capability))
            throw new ArgumentException("Provider and capability are required.", nameof(request));

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var providerId = request.ProviderId.Trim().ToLowerInvariant();
        var principalId = request.Principal.UserId;
        var allowPersonal = request.AllowedScopes == null || request.AllowedScopes.Contains(ProviderAccountScope.Personal);
        var allowShared = request.AllowSharedAccount &&
            (request.AllowedScopes == null || request.AllowedScopes.Contains(ProviderAccountScope.Shared));
        var allowManagedDiagnosticAccount = request.AllowManagedDiagnosticAccount &&
            request.Principal.IsAdministrator &&
            request.RequestedAccountId.HasValue &&
            allowPersonal;
        var rows = await usableAccounts(context, principalId, providerId, request.RequestedAccountId, allowPersonal, allowShared,
            allowManagedDiagnosticAccount).ToListAsync(cancellationToken);
        if (rows.Count == 0) throw new UnauthorizedAccessException("The requesting user is unavailable.");
        var accounts = rows.OfType<ProviderAccountRecord>()
            .OrderByDescending(item => item.OwnerUserId.HasValue)
            .ThenBy(item => item.CreatedAt)
            .ThenBy(item => item.Id)
            .ToList();

        accounts.RemoveAll(ProviderAccountSettings.IsRemoved);
        if (request.RequestedAccountId.HasValue)
        {
            var requested = accounts.SingleOrDefault(item => item.Id == request.RequestedAccountId.Value)
                ?? throw new UnauthorizedAccessException("The requested provider account is unavailable to this user.");
            return [new(requested, "explicit_account")];
        }

        return accounts.Select(account => new ResolvedProviderAccount(account,
            account.OwnerUserId.HasValue ? "personal_account" : "shared_account")).ToArray();
    }
}
