namespace allstarr.Core.Protocols;

/// <summary>
/// Library access for a picture request without a sign-in, read with the access saved for background work. Only for
/// answers that show album pictures.
/// </summary>
internal sealed class SavedLibraryAccess(IBackendLibraryAccessResolver inner) : IBackendLibraryAccessResolver
{
    public Task<BackendLibraryAccess> ResolveAsync(ProtocolExecutionContext context, CancellationToken cancellationToken = default) =>
        inner.ResolveAsync(context with { UseStoredBackendCredentials = true }, cancellationToken);

    public async Task<BackendLibraryAccessContext> ResolveUserAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var found = await inner.ResolveUserAsync(userId, cancellationToken);
        return found.Access.Succeeded || found.Context == null ? found
            : found with { Access = await ResolveAsync(found.Context, cancellationToken) };
    }

    public Task InvalidateAsync(ProtocolKind protocol, string backendInstanceId, string backendPrincipalId) =>
        inner.InvalidateAsync(protocol, backendInstanceId, backendPrincipalId);
}
