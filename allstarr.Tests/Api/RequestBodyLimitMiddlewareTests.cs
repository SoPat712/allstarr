using System.Reflection;
using allstarr.Controllers;
using allstarr.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Tests;

public sealed class RequestBodyLimitMiddlewareTests
{
    // Kestrel takes any body size, so without this an anonymous sign-in could make the server hold any amount.
    [Theory]
    [InlineData(null, RequestBodyLimits.Default + 1, StatusCodes.Status413PayloadTooLarge)]
    [InlineData(null, RequestBodyLimits.Default, StatusCodes.Status204NoContent)]
    [InlineData(RequestBodyLimits.SignIn, RequestBodyLimits.SignIn + 1, StatusCodes.Status413PayloadTooLarge)]
    [InlineData(RequestBodyLimits.SignIn, 512L, StatusCodes.Status204NoContent)]
    [InlineData(2_000_000_000L, 1_500_000_000L, StatusCodes.Status204NoContent)]
    public async Task ADeclaredBodyOverTheRouteLimitIsRefusedBeforeItIsRead(long? routeLimit, long length, int expected)
    {
        var (context, feature) = Context(length, routeLimit is { } value ? new RequestSizeLimitAttribute(value) : null);
        var reached = false;

        await new RequestBodyLimitMiddleware(http => { reached = true; http.Response.StatusCode = 204; return Task.CompletedTask; })
            .InvokeAsync(context);

        Assert.Equal(expected, context.Response.StatusCode);
        Assert.Equal(expected == StatusCodes.Status204NoContent, reached);
        if (reached) Assert.Equal(routeLimit ?? RequestBodyLimits.Default, feature.MaxRequestBodySize);
    }

    // A body without a declared length (chunked) is held to the same limit while it is read.
    [Fact]
    public async Task AnUndeclaredLengthGetsTheLimitWhileReading()
    {
        var (context, feature) = Context(null, new DisableRequestSizeLimitAttribute());
        feature.MaxRequestBodySize = 1;
        await new RequestBodyLimitMiddleware(_ => Task.CompletedTask).InvokeAsync(context);
        Assert.Null(feature.MaxRequestBodySize);

        (context, feature) = Context(null, null);
        await new RequestBodyLimitMiddleware(_ => Task.CompletedTask).InvokeAsync(context);
        Assert.Equal(RequestBodyLimits.Default, feature.MaxRequestBodySize);
    }

    [Theory]
    [InlineData(typeof(JellyfinController), nameof(JellyfinController.AuthenticateByName), RequestBodyLimits.SignIn)]
    [InlineData(typeof(AdminAuthController), nameof(AdminAuthController.Login), RequestBodyLimits.SignIn)]
    [InlineData(typeof(JellyfinController), nameof(JellyfinController.ReportCapabilities), RequestBodyLimits.PlaybackReport)]
    [InlineData(typeof(JellyfinController), nameof(JellyfinController.ReportPlaybackStart), RequestBodyLimits.PlaybackReport)]
    [InlineData(typeof(JellyfinController), nameof(JellyfinController.ReportPlaybackProgress), RequestBodyLimits.PlaybackReport)]
    [InlineData(typeof(JellyfinController), nameof(JellyfinController.ReportPlaybackStopped), RequestBodyLimits.PlaybackReport)]
    public void AnonymousAndPlaybackRoutesDeclareTightLimits(Type controller, string action, long limit)
    {
        var method = controller.GetMethod(action, BindingFlags.Public | BindingFlags.Instance)!;
        Assert.Equal(limit, ((Microsoft.AspNetCore.Http.Metadata.IRequestSizeLimitMetadata)method.GetCustomAttribute<RequestSizeLimitAttribute>()!).MaxRequestBodySize);
    }

    private static (DefaultHttpContext Context, LimitFeature Feature) Context(long? length, object? metadata)
    {
        var context = new DefaultHttpContext();
        var feature = new LimitFeature();
        context.Features.Set<IHttpMaxRequestBodySizeFeature>(feature);
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentLength = length;
        context.SetEndpoint(new Endpoint(_ => Task.CompletedTask,
            metadata == null ? EndpointMetadataCollection.Empty : new EndpointMetadataCollection(metadata), "fixture"));
        return (context, feature);
    }

    private sealed class LimitFeature : IHttpMaxRequestBodySizeFeature
    {
        public bool IsReadOnly => false;
        public long? MaxRequestBodySize { get; set; }
    }
}
