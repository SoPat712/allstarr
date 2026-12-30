using System.Security.Cryptography;
using System.Text;
using allstarr.Core.Operations;
using allstarr.Core.Providers;

namespace allstarr.Providers.Contracts;

/// <summary>What the built-in adapters that stream and download with a listener's account do alike.</summary>
internal static class ProviderAccountMedia
{
    /// <summary>Checks a request for one track; null when the adapter may go on.</summary>
    internal static ProviderError? Validate(ProviderExecutionContext context, ProviderExternalResourceId trackId, string providerId)
    {
        ArgumentNullException.ThrowIfNull(context);
        try { context.RequireResourceOwner(trackId, ProviderResourceKind.Track); }
        catch (Exception exception) when (exception is ArgumentException or UnauthorizedAccessException)
        { return new(ProviderErrorKind.Forbidden); }
        if (!context.ProviderId.Equals(providerId, StringComparison.Ordinal) || !context.Policy.AllowsProvider(providerId))
            return new(ProviderErrorKind.Forbidden);
        if (context.CancellationToken.IsCancellationRequested)
            return new(ProviderErrorKind.Canceled);
        if (context.IsExpired(DateTimeOffset.UtcNow))
            return new(ProviderErrorKind.CapabilityUnavailable);
        return context.Account == null ? new(ProviderErrorKind.AccountNeedsConfiguration) : null;
    }

    internal static ProviderError AccountError(Exception exception, ProviderExecutionContext context, ProviderErrorKind otherwise) => exception switch
    {
        OperationCanceledException => ProviderCatalogMetadata.Interrupted(context),
        KeyNotFoundException => new(ProviderErrorKind.AccountNeedsConfiguration),
        _ => new(otherwise)
    };

    internal static ProviderError StreamError(Exception exception, ProviderExecutionContext context,
        Func<HttpRequestException, ProviderError> httpError, ProviderErrorKind otherwise) => exception switch
        {
            InvalidDataException => new(ProviderErrorKind.IncompatibleMedia),
            HttpRequestException http => httpError(http),
            _ => AccountError(exception, context, otherwise)
        };

    internal static ProviderError DownloadError(Exception exception, ProviderExecutionContext context,
        Func<HttpRequestException, ProviderError> httpError) => exception switch
        {
            UnauthorizedAccessException => new(ProviderErrorKind.Forbidden),
            IOException => new(ProviderErrorKind.TransientFailure),
            _ => StreamError(exception, context, httpError, ProviderErrorKind.PermanentFailure)
        };

    internal static bool TryHttpsUri(string value, out Uri uri)
    {
        uri = null!;
        return OutboundRequestGuard.TryCreateSafeHttpUri(value, out var parsed, out _) &&
               parsed!.Scheme == Uri.UriSchemeHttps && (uri = parsed) != null;
    }

    internal static string ArtifactId(string trackId, string extension) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(trackId))) + extension;
}
