using allstarr.Core.ListeningHistory;
using allstarr.Core.Providers;
using allstarr.Controllers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using allstarr.Services.Validation;
using allstarr.Services.Admin;
using allstarr.Models.Admin;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using allstarr.Providers.Contracts;
using allstarr.Core.Storage;
using allstarr.Core.Configuration;
using allstarr.Core.Jobs;
using allstarr.Core.Playback;
using allstarr.Filters;
using Microsoft.AspNetCore.Mvc.Routing;
using Moq;
using System.Collections.Immutable;
using allstarr.Core.Settings;

namespace allstarr.Tests;

public sealed class HostCompositionTests
{
    [Fact]
    public async Task FreshPersistentHost_ServesHealthAndGuidedSetupBeforeABackendIsChosen()
    {
        using var factory = new AllstarrFactory("Jellyfin", pendingBackend: true);
        Assert.Equal(DurableStorageReadiness.Ready, factory.Services.GetRequiredService<DurableStorageState>().GetSnapshot().Readiness);
        Assert.False(factory.Services.GetRequiredService<BackendSetupService>().IsConfigured);
        var health = await factory.CreateClient().GetAsync("/health");
        Assert.Equal(System.Net.HttpStatusCode.OK, health.StatusCode);
        var context = await factory.Server.SendAsync(context =>
        {
            context.Request.Path = "/api/admin/auth/setup";
            context.Request.Method = "GET";
            context.Request.Scheme = "http";
            context.Request.Host = new HostString("localhost", 5275);
            context.Connection.LocalPort = 5275;
            context.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
        });
        Assert.Equal(200, context.Response.StatusCode);
        using var document = await System.Text.Json.JsonDocument.ParseAsync(context.Response.Body);
        Assert.False(document.RootElement.GetProperty("configured").GetBoolean());
        Assert.True(document.RootElement.GetProperty("storageReady").GetBoolean());
        Assert.False(string.IsNullOrEmpty(document.RootElement.GetProperty("csrfToken").GetString()));
    }

    [Fact]
    public async Task FreshHost_TellsMusicAppsInTheirOwnProtocolThatSetupIsUnfinished()
    {
        using var factory = new AllstarrFactory("Jellyfin", pendingBackend: true);
        using var client = factory.CreateClient();

        using var jellyfin = await client.GetAsync("/System/Info/Public");
        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, jellyfin.StatusCode);
        Assert.Equal("application/problem+json", jellyfin.Content.Headers.ContentType?.MediaType);
        using (var problem = System.Text.Json.JsonDocument.Parse(await jellyfin.Content.ReadAsStringAsync()))
        {
            Assert.Equal(503, problem.RootElement.GetProperty("status").GetInt32());
            Assert.Equal("Allstarr isn't set up yet. Finish setup in its dashboard.", problem.RootElement.GetProperty("detail").GetString());
        }
        using var signIn = await client.PostAsync("/Users/AuthenticateByName",
            new StringContent("{\"Username\":\"listener-fixture\",\"Pw\":\"fixture\"}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, signIn.StatusCode);

        using var json = await client.GetAsync("/rest/ping.view?u=listener-fixture&p=fixture&v=1.16.1&c=fixture&f=json");
        Assert.Equal(System.Net.HttpStatusCode.OK, json.StatusCode);
        using (var envelope = System.Text.Json.JsonDocument.Parse(await json.Content.ReadAsStringAsync()))
        {
            var response = envelope.RootElement.GetProperty("subsonic-response");
            Assert.Equal("failed", response.GetProperty("status").GetString());
            Assert.Equal(("allstarr", AppVersion.Version, true), (response.GetProperty("type").GetString(),
                response.GetProperty("serverVersion").GetString(), response.GetProperty("openSubsonic").GetBoolean()));
            Assert.Equal(0, response.GetProperty("error").GetProperty("code").GetInt32());
            Assert.Equal("Allstarr isn't set up yet. Finish setup in its dashboard.", response.GetProperty("error").GetProperty("message").GetString());
        }
        using var xml = await client.GetAsync("/rest/search3?u=listener-fixture&p=fixture&v=1.16.1&c=fixture&query=love");
        var document = System.Xml.Linq.XDocument.Parse(await xml.Content.ReadAsStringAsync());
        Assert.Equal("failed", document.Root!.Attribute("status")!.Value);
        Assert.Equal(("allstarr", AppVersion.Version, "true"), (document.Root.Attribute("type")?.Value,
            document.Root.Attribute("serverVersion")?.Value, document.Root.Attribute("openSubsonic")?.Value));
        Assert.Equal("Allstarr isn't set up yet. Finish setup in its dashboard.",
            document.Root.Elements().Single(item => item.Name.LocalName == "error").Attribute("message")!.Value);

        Assert.Equal(System.Net.HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);

        // A person who opens the music port in a browser gets a page that says where setup is.
        using var visit = new HttpRequestMessage(HttpMethod.Get, "http://music.example.com:5274/");
        visit.Headers.Accept.ParseAdd("text/html,application/xhtml+xml;q=0.9,*/*;q=0.8");
        using var page = await client.SendAsync(visit);
        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, page.StatusCode);
        Assert.Equal("text/html", page.Content.Headers.ContentType?.MediaType);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("href=\"http://localhost:5275\"", html, StringComparison.Ordinal);
        Assert.Contains("ssh -L 5275:127.0.0.1:5275 you@music.example.com<", html, StringComparison.Ordinal);
        Assert.Contains("<code>http://music.example.com:5274</code>", html, StringComparison.Ordinal);
    }

    // Apps that save a playlist with GET put every song id in the address; the ids here are as long as any server's.
    [Fact]
    public async Task APlaylistOf2000SongsFitsInTheAddressAndALongerOneIsRefused()
    {
        using var factory = new AllstarrFactory("Subsonic");
        var configured = factory.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions>>().Value.Limits;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Limits.MaxRequestLineSize = configured.MaxRequestLineSize;
            options.Limits.MaxRequestHeadersTotalSize = configured.MaxRequestHeadersTotalSize;
            options.Limits.MaxRequestBufferSize = configured.MaxRequestBufferSize;
            options.Listen(System.Net.IPAddress.Loopback, 0);
        });
        await using var app = builder.Build();
        app.MapGet("/rest/updatePlaylist.view", (HttpRequest request) => request.Query["songIdToAdd"].Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        string Address(int songs) => "/rest/updatePlaylist.view?playlistId=1" + string.Concat(Enumerable.Range(0, songs).Select(index =>
            $"&songIdToAdd=00000000-0000-0000-0000-{index:D12}"));

        Assert.Equal("2000", await client.GetStringAsync(Address(2000)));
        using var refused = await client.GetAsync(Address(4000));
        Assert.Equal(System.Net.HttpStatusCode.RequestUriTooLong, refused.StatusCode);
        await app.StopAsync();
    }

    [Theory]
    [InlineData("Subsonic")]
    [InlineData("Jellyfin")]
    public void DashboardSignIn_GivesUpOnAMediaServerThatNeverAnswers(string backend)
    {
        using var factory = new AllstarrFactory(backend);
        using var client = factory.Services.GetRequiredService<IHttpClientFactory>().CreateClient(AdminAuthController.HttpClientName);
        Assert.InRange(client.Timeout, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void MetadataAddresses_UseTheTransportThatChecksWhereItConnects()
    {
        using var factory = new AllstarrFactory("Jellyfin");
        var handler = factory.Services.GetRequiredService<IHttpMessageHandlerFactory>()
            .CreateHandler(allstarr.Core.Operations.OutboundRequestGuard.MetadataHttpClientName);
        while (handler is DelegatingHandler outer) handler = outer.InnerHandler!;
        var transport = Assert.IsType<SocketsHttpHandler>(handler);
        Assert.NotNull(transport.ConnectCallback);
        Assert.False(transport.UseProxy);
    }

    [Fact]
    public async Task AudioMuse_is_optional_in_core_and_uses_a_private_bounded_transport()
    {
        using var factory = new AllstarrFactory("Jellyfin", pendingBackend: true);
        var settings = await factory.Services.GetRequiredService<allstarr.Core.AudioMuse.AudioMuseSettings>().GetAsync(default);
        Assert.Equal("", settings.BaseUrl);
        Assert.False(settings.KeyConfigured);
        Assert.NotNull(factory.Services.GetRequiredService<allstarr.Core.AudioMuse.AudioMuseDiscovery>());
        Assert.Equal(System.Net.HttpStatusCode.OK, (await factory.CreateClient().GetAsync("/health")).StatusCode);
        using var client = factory.Services.GetRequiredService<IHttpClientFactory>().CreateClient("AudioMuse");
        Assert.Equal(TimeSpan.FromSeconds(3), client.Timeout);
        var handler = factory.Services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler("AudioMuse");
        while (handler is DelegatingHandler outer)
        {
            Assert.DoesNotContain("Logging", outer.GetType().Name, StringComparison.Ordinal);
            handler = outer.InnerHandler!;
        }
        var transport = Assert.IsType<SocketsHttpHandler>(handler);
        Assert.False(transport.AllowAutoRedirect);
        Assert.False(transport.UseCookies);
    }

    [Fact]
    public void BackendSetupTransport_DoesNotFollowRedirectsOrShareCookies()
    {
        using var factory = new AllstarrFactory("Jellyfin");
        var handler = factory.Services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(BackendConnectionVerifier.HttpClientName);
        while (handler is DelegatingHandler outer) handler = outer.InnerHandler!;
        var transport = Assert.IsType<HttpClientHandler>(handler);
        Assert.False(transport.AllowAutoRedirect);
        Assert.False(transport.UseCookies);
        using var client = factory.Services.GetRequiredService<IHttpClientFactory>().CreateClient(BackendConnectionVerifier.HttpClientName);
        Assert.Equal(TimeSpan.FromSeconds(15), client.Timeout);
        Assert.Equal(1024 * 1024, client.MaxResponseContentBufferSize);
    }

    // A transport chosen for one client must survive the host-wide defaults, whichever was registered first: these
    // send to addresses a listener, an extension or a webhook can name, and a redirect would bypass their checks.
    [Theory]
    [InlineData("problem-alerts")]
    [InlineData("health-webhook")]
    [InlineData("Odesli")]
    [InlineData("ExtensionSdkV1")]
    [InlineData(allstarr.Providers.Extensions.ExtensionSessionVerificationClient.HttpClientName)]
    [InlineData("IExactScopePlaybackScrobbleTarget")]
    [InlineData("AudioMuse")]
    public void ClientsWithTheirOwnTransport_DoNotFollowRedirects(string name)
    {
        using var factory = new AllstarrFactory("Jellyfin");
        var handler = factory.Services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(name);
        while (handler is DelegatingHandler outer) handler = outer.InnerHandler!;
        switch (handler)
        {
            case SocketsHttpHandler sockets: Assert.False(sockets.AllowAutoRedirect); break;
            case HttpClientHandler client: Assert.False(client.AllowAutoRedirect); break;
            default: Assert.Fail($"Unexpected transport {handler.GetType().Name}"); break;
        }
        if (name == "IExactScopePlaybackScrobbleTarget")
            Assert.NotNull(Assert.IsType<SocketsHttpHandler>(handler).ConnectCallback);
    }

    [Fact]
    public void ClientsWithoutTheirOwnTransport_KeepFollowingRedirects()
    {
        using var factory = new AllstarrFactory("Jellyfin");
        var handler = factory.Services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler("no-transport-of-its-own");
        while (handler is DelegatingHandler outer) handler = outer.InnerHandler!;
        var transport = Assert.IsType<HttpClientHandler>(handler);
        Assert.True(transport.AllowAutoRedirect);
        Assert.Equal(5, transport.MaxAutomaticRedirections);
    }

    // A registry is someone else's server: its catalog and package links may redirect (release downloads), but neither
    // a redirect nor a name may lead the fetch to this host or the local network.
    [Fact]
    public void ExtensionPackageTransport_FollowsRedirectsOnlyToPublicAddresses()
    {
        using var factory = new AllstarrFactory("Jellyfin");
        var handler = factory.Services.GetRequiredService<IHttpMessageHandlerFactory>()
            .CreateHandler(allstarr.Providers.Extensions.ExtensionManager.PackageHttpClientName);
        while (handler is DelegatingHandler outer) handler = outer.InnerHandler!;
        var transport = Assert.IsType<SocketsHttpHandler>(handler);
        Assert.True(transport.AllowAutoRedirect);
        Assert.Equal(5, transport.MaxAutomaticRedirections);
        Assert.False(transport.UseCookies);
        Assert.False(transport.UseProxy);
        Assert.NotNull(transport.ConnectCallback);
    }

    [Fact]
    public void RetiredSquidWtfProviderIsNotComposed()
    {
        using var factory = new AllstarrFactory("Jellyfin");

        Assert.DoesNotContain(factory.Services.GetRequiredService<IProviderRegistry>().Providers,
            provider => provider.Id == "squidwtf");
    }

    [Fact]
    public void FrozenBuiltInTidalSourceIsNotComposed()
    {
        Assert.False(allstarr.Providers.Tidal.TidalProviderRegistration.Offered);
        using var factory = new AllstarrFactory("Jellyfin");

        Assert.DoesNotContain(factory.Services.GetRequiredService<IProviderRegistry>().Providers,
            provider => provider.Id == "tidal");
        Assert.Null(factory.Services.GetService<allstarr.Providers.Tidal.TidalSignIn>());
    }

    [Fact]
    public void ExtensionLifecycleUsesOnlyDurablePackageRoutes()
    {
        var routes = typeof(ExtensionController).GetMethods()
            .SelectMany(method => method.GetCustomAttributes(typeof(HttpMethodAttribute), true)
                .Cast<HttpMethodAttribute>())
            .Select(attribute => attribute.Template)
            .ToArray();

        Assert.Contains("packages/{packageId:guid}/activate", routes);
        Assert.Contains("packages/{packageId:guid}/disable", routes);
        Assert.Contains("packages/{packageId:guid}", routes);
        Assert.DoesNotContain(routes, route => route is "repos" or "installed" or
            "uninstall/{id}" or "disable/{id}" or "enable/{id}");
    }

    [Theory]
    [InlineData("Jellyfin", typeof(JellyfinController), typeof(SubsonicController))]
    [InlineData("Subsonic", typeof(SubsonicController), typeof(JellyfinController))]
    public void Host_RegistersOneProtocolSurface(
        string backend,
        Type expectedProtocolController,
        Type excludedProtocolController)
    {
        using var factory = new AllstarrFactory(backend);
        var descriptors = factory.Services
            .GetRequiredService<IActionDescriptorCollectionProvider>()
            .ActionDescriptors.Items
            .OfType<ControllerActionDescriptor>()
            .ToList();
        var controllerTypes = descriptors
            .Select(item => item.ControllerTypeInfo.AsType())
            .Distinct()
            .ToList();

        Assert.Contains(expectedProtocolController, controllerTypes);
        Assert.DoesNotContain(excludedProtocolController, controllerTypes);
        Assert.Equal(backend == "Subsonic", controllerTypes.Contains(typeof(SubsonicPicturesController)));

        var routes = descriptors.Select(item => item.AttributeRouteInfo?.Template).OfType<string>().ToArray();
        Assert.Contains("api/admin/config", routes);
        Assert.Contains("api/admin/config/migration/preview", routes);
        Assert.Contains("api/admin/media-probe", routes);
        Assert.Contains("api/admin/ui/now-playing", routes);
        Assert.Contains("api/admin/history/imports", routes);
        Assert.Contains("api/admin/downloads/artwork/{itemId}", routes);
        Assert.DoesNotContain(routes, route => route is
            "api/admin/status" or "api/admin/sessions" or "api/admin/scrobbling-sessions" or
            "api/admin/debug/endpoint-usage" or "api/admin/restart" or "api/admin/export-env" or
            "api/admin/import-env" or "api/admin/config/effective-provider-policy" or "api/admin/downloads/queue");

        var backendNeutralControllers = typeof(Program).Assembly.DefinedTypes
            .Where(type => !type.IsAbstract && typeof(ControllerBase).IsAssignableFrom(type))
            .Where(type => type.AsType() != typeof(JellyfinController) &&
                           type.AsType() != typeof(SubsonicController) &&
                           type.AsType() != typeof(SubsonicPicturesController) &&
                           !typeof(allstarr.Controllers.ClientApiV2.ClientApiV2ControllerBase).IsAssignableFrom(type))
            .Select(type => type.AsType())
            .ToArray();
        Assert.All(backendNeutralControllers, controllerType =>
            Assert.Contains(controllerType, controllerTypes));

        var clientApiControllers = typeof(Program).Assembly.DefinedTypes
            .Where(type => !type.IsAbstract && typeof(allstarr.Controllers.ClientApiV2.ClientApiV2ControllerBase).IsAssignableFrom(type))
            .Select(type => type.AsType())
            .ToArray();
        Assert.NotEmpty(clientApiControllers);
        Assert.All(clientApiControllers, controllerType =>
        {
            if (backend == "Jellyfin") Assert.Contains(controllerType, controllerTypes);
            else Assert.DoesNotContain(controllerType, controllerTypes);
        });

        var handlers = factory.Services.GetServices<IDurableJobHandler>().Select(item => item.GetType()).ToArray();
        Assert.Contains(typeof(ListeningHistoryImportJobHandler), handlers);
        Assert.Contains(typeof(PlaybackSignalJobHandler), handlers);

        var startupValidators = factory.Services.GetServices<IStartupValidator>().ToList();
        Assert.Single(startupValidators);
        Assert.Contains(backend, startupValidators[0].ServiceName, StringComparison.OrdinalIgnoreCase);

        using var scope = factory.Services.CreateScope();
        foreach (var controllerType in controllerTypes)
        {
            var exception = Record.Exception(() =>
                ActivatorUtilities.CreateInstance(scope.ServiceProvider, controllerType));
            Assert.True(exception == null, $"{backend} could not activate {controllerType.Name}: {exception}");
        }
    }

    [Theory]
    [InlineData(typeof(JellyfinController), typeof(JellyfinAuthFilter))]
    [InlineData(typeof(SubsonicController), typeof(SubsonicAuthFilter))]
    public void ProtocolControllers_CreateExecutionContextAfterAuthentication(
        Type controllerType,
        Type authenticationFilterType)
    {
        var filters = controllerType
            .GetCustomAttributes(typeof(ServiceFilterAttribute), inherit: true)
            .Cast<ServiceFilterAttribute>()
            .ToList();
        var authentication = Assert.Single(filters, filter =>
            filter.ServiceType == authenticationFilterType);
        var executionContext = Assert.Single(filters, filter =>
            filter.ServiceType == typeof(ProtocolExecutionContextFilter));

        Assert.True(authentication.Order < executionContext.Order);
    }

    [Fact]
    public void SubsonicController_UsesSafeExceptionFilter()
    {
        var filters = typeof(SubsonicController)
            .GetCustomAttributes(typeof(ServiceFilterAttribute), inherit: true)
            .Cast<ServiceFilterAttribute>();

        Assert.Single(filters, filter => filter.ServiceType == typeof(SubsonicExceptionFilter));
    }

    [Fact]
    public async Task HealthEndpoints_SeparateProcessLivenessFromDurableReadiness()
    {
        using var factory = new AllstarrFactory("Jellyfin");
        using var client = factory.CreateClient();
        factory.Services.GetRequiredService<allstarr.Core.Storage.DurableStorageState>().Set(
            allstarr.Core.Storage.DurableStorageReadiness.Unavailable,
            errorCode: "database_unavailable");

        using var live = await client.GetAsync("/health/live");
        using var ready = await client.GetAsync("/health/ready");

        Assert.Equal(System.Net.HttpStatusCode.OK, live.StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        Assert.Contains(
            "database_unavailable",
            await ready.Content.ReadAsStringAsync(),
            StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NonAdministratorSchema_ExposesOnlyReadyAccountSelfService(
        bool allowConnections)
    {
        using var factory = new AllstarrFactory("Jellyfin", allowConnections);
        using var scope = factory.Services.CreateScope();
        var controller = ActivatorUtilities.CreateInstance<AdminUiController>(scope.ServiceProvider);
        controller.ControllerContext = Context(administrator: false);

        var result = Assert.IsType<OkObjectResult>(await controller.GetSchema());
        var schema = Assert.IsType<AdminUiSchemaResponse>(result.Value);

        Assert.Equal(allowConnections, schema.ListenersCanConnectOwnAccounts);
        Assert.Equal(["home", "playlists", "mappings", "sources", "activity", "preferences"], schema.Routes.Select(route => route.Id));
        Assert.All(schema.Providers, provider =>
        {
            Assert.Empty(provider.ConfigSchema);
            Assert.Empty(provider.RuntimeCapabilities);
        });
        Assert.Empty(schema.ProviderSupportMatrix);
        Assert.Empty(schema.ConfigSections);
        Assert.Empty(schema.ExtensionStore.Repositories);
    }

    [Theory]
    [InlineData(false, ProviderUseMode.ManualOnly)]
    [InlineData(true, ProviderUseMode.Off)]
    public async Task SchemaSourceModeReflectsTheViewer(bool administrator, ProviderUseMode mode)
    {
        using var factory = new AllstarrFactory("Jellyfin");
        using var scope = factory.Services.CreateScope();
        var policies = new Mock<IEffectiveProviderPolicyResolver>(MockBehavior.Strict);
        var user = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        policies.Setup(item => item.ResolveForUserAsync(user, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EffectiveProviderPolicySnapshot(
                ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty,
                ImmutableHashSet<string>.Empty, "High", 0.07)
            { ProviderModes = ImmutableDictionary<string, ProviderUseMode>.Empty.Add("artistgrid", mode) });
        var controller = ActivatorUtilities.CreateInstance<AdminUiController>(scope.ServiceProvider, policies.Object);
        controller.ControllerContext = Context(administrator);
        var schema = Assert.IsType<AdminUiSchemaResponse>(
            Assert.IsType<OkObjectResult>(await controller.GetSchema()).Value);
        Assert.Equal(ProviderUsePolicy.Name(mode), Assert.Single(schema.Providers, item => item.Id == "artistgrid").UseMode);
        policies.VerifyAll();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AccountProviders_PublishTheirProperNamesInEveryUiSchema(bool administrator)
    {
        using var factory = new AllstarrFactory("Jellyfin");
        using var scope = factory.Services.CreateScope();
        var controller = ActivatorUtilities.CreateInstance<AdminUiController>(scope.ServiceProvider);
        controller.ControllerContext = Context(administrator);
        var schema = Assert.IsType<AdminUiSchemaResponse>(
            Assert.IsType<OkObjectResult>(await controller.GetSchema()).Value);
        foreach (var id in new[] { "lastfm", "listenbrainz", "spotify", "deezer", "apple-musickit" })
        {
            var expected = Assert.Single(CurrentProviderSupportCatalog.All, item => item.Id == id);
            Assert.Equal(expected.Name, Assert.Single(schema.Providers, item => item.Id == id).Name);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LyricsSourcesExposeTheirExistingSetupAndRoutingSurface(bool disabled)
    {
        var policy = new EffectiveProviderPolicySnapshot(
            ProviderOrderPolicyCatalog.Definitions.ToImmutableDictionary(
                item => item.Capability, item => item.DefaultValue.Split(',').ToImmutableArray()),
            disabled ? ImmutableHashSet.Create(StringComparer.OrdinalIgnoreCase, "musixmatch") : ImmutableHashSet<string>.Empty,
            "CdLossless", 0.07);
        using var factory = new AllstarrFactory("Jellyfin", effectivePolicy: policy);
        using var scope = factory.Services.CreateScope();
        var controller = ActivatorUtilities.CreateInstance<AdminUiController>(scope.ServiceProvider);
        controller.ControllerContext = Context(administrator: true);
        var schema = Assert.IsType<AdminUiSchemaResponse>(
            Assert.IsType<OkObjectResult>(await controller.GetSchema()).Value);
        var plus = Assert.Single(schema.Providers, item => item.Id == "lyricsplus");
        Assert.Equal("operator_managed", plus.ConnectionKind);
        Assert.Equal("lyricsPlus.baseUrl", Assert.Single(plus.ConfigSchema).ValuePath);
        var musixmatch = Assert.Single(schema.Providers, item => item.Id == "musixmatch");
        Assert.Equal(disabled ? "disabled" : "available", musixmatch.Status);
        Assert.Equal("needs_config", Assert.Single(schema.Providers, item => item.Id == "qobuz").Status);
        var secret = Assert.Single(musixmatch.AccountSettings);
        Assert.Equal("userToken", secret.Key);
        Assert.Equal("Debug Info or user token", secret.Label);
        Assert.Equal("password", secret.Type);
        using var serialized = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(schema));
        var fields = serialized.RootElement.GetProperty("providers").EnumerateArray()
            .SelectMany(item => item.GetProperty("accountSettings").EnumerateArray()).ToArray();
        Assert.True(Assert.Single(fields, field => field.GetProperty("key").GetString() == "userToken")
            .GetProperty("multiline").GetBoolean());
        Assert.All(fields.Where(field => field.GetProperty("key").GetString() != "userToken"),
            field => Assert.False(field.GetProperty("multiline").GetBoolean()));
        Assert.False(secret.Required);
        Assert.True(secret.Sensitive);
        Assert.Equal("Paste the Debug Info from the Musixmatch app, or just the user token. Optional: Musixmatch works without it.",
            secret.HelpText);
        Assert.Equal("not_required", Assert.Single(musixmatch.RuntimeCapabilities).Configuration);
        Assert.Contains("lyrics", musixmatch.Categories);
    }

    [Fact]
    public async Task AdministratorSchema_RetainsFullManagementSurface()
    {
        using var factory = new AllstarrFactory("Jellyfin");
        using var scope = factory.Services.CreateScope();
        var controller = ActivatorUtilities.CreateInstance<AdminUiController>(scope.ServiceProvider);
        controller.ControllerContext = Context(administrator: true);

        var result = Assert.IsType<OkObjectResult>(await controller.GetSchema());
        var schema = Assert.IsType<AdminUiSchemaResponse>(result.Value);

        Assert.Contains(schema.Routes, route => route.Id == "settings");
        Assert.NotEmpty(schema.Providers);
        Assert.NotEmpty(schema.ProviderSupportMatrix);
        Assert.NotEmpty(schema.ConfigSections);
        Assert.Equal("/api/admin/extensions/packages", schema.ExtensionStore.InstalledEndpoint);
    }

    [Fact]
    public async Task AdministratorSchema_ExposesIndependentSimilarSongFallbackSettings()
    {
        using var factory = new AllstarrFactory("Jellyfin");
        using var scope = factory.Services.CreateScope();
        var controller = ActivatorUtilities.CreateInstance<AdminUiController>(scope.ServiceProvider);
        controller.ControllerContext = Context(administrator: true);

        var schema = Assert.IsType<AdminUiSchemaResponse>(
            Assert.IsType<OkObjectResult>(await controller.GetSchema()).Value);
        var general = Assert.Single(schema.ConfigSections, item => item.Id == "general");
        // Preparing the next song is part of playback, not a setting.
        Assert.DoesNotContain(general.Fields, item => item.Key.StartsWith("PLAYBACK_PREPARE_UPCOMING", StringComparison.Ordinal));

        Assert.Collection(
            general.Fields.Where(item => item.Key is "PLAYBACK_LASTFM_SIMILAR_ENABLED" or "PLAYBACK_LISTENBRAINZ_SIMILAR_ENABLED" or "PLAYBACK_DEEZER_SIMILAR_ENABLED"),
            lastFm =>
            {
                Assert.Equal("PLAYBACK_LASTFM_SIMILAR_ENABLED", lastFm.Key);
                Assert.Equal("toggle", lastFm.Type);
                Assert.Equal("playback.lastFmSimilarEnabled", lastFm.ValuePath);
            },
            listenBrainz =>
            {
                Assert.Equal("PLAYBACK_LISTENBRAINZ_SIMILAR_ENABLED", listenBrainz.Key);
                Assert.Equal("toggle", listenBrainz.Type);
                Assert.Equal("playback.listenBrainzSimilarEnabled", listenBrainz.ValuePath);
            },
            deezer =>
            {
                Assert.Equal("PLAYBACK_DEEZER_SIMILAR_ENABLED", deezer.Key);
                Assert.Equal("toggle", deezer.Type);
                Assert.Equal("playback.deezerSimilarEnabled", deezer.ValuePath);
            });
        var localScrobbles = Assert.Single(general.Fields, item => item.Key == "SCROBBLING_LOCAL_TRACKS_ENABLED");
        Assert.Equal("toggle", localScrobbles.Type);
        Assert.Equal("scrobbling.localTracksEnabled", localScrobbles.ValuePath);
    }

    [Fact]
    public async Task AdministratorSchema_UsesHouseholdProviderPolicy()
    {
        var orders = ProviderOrderPolicyCatalog.Definitions.ToImmutableDictionary(
            item => item.Capability,
            item => (item.Capability == ProviderCapabilityKind.Streaming
                ? new[] { "qobuz", "deezer" }
                : item.Capability == ProviderCapabilityKind.Lyrics
                    ? item.DefaultValue.Split(',').Append("removed-source").ToArray()
                    : item.DefaultValue.Split(',')).ToImmutableArray());
        var policy = new EffectiveProviderPolicySnapshot(
            orders,
            ImmutableHashSet.Create(StringComparer.OrdinalIgnoreCase, "deezer"),
            "CdLossless",
            0.07);
        using var factory = new AllstarrFactory("Jellyfin", effectivePolicy: policy);
        using var scope = factory.Services.CreateScope();
        var controller = ActivatorUtilities.CreateInstance<AdminUiController>(scope.ServiceProvider);
        controller.ControllerContext = Context(administrator: true);

        var result = Assert.IsType<OkObjectResult>(await controller.GetSchema());
        var schema = Assert.IsType<AdminUiSchemaResponse>(result.Value);
        var streaming = Assert.Single(schema.PriorityGroups, item => item.Id == "streaming");

        Assert.Equal(["qobuz", "deezer"], streaming.Providers.Take(2));
        Assert.Equal("disabled", Assert.Single(schema.Providers, item => item.Id == "deezer").Status);
        var lyrics = Assert.Single(schema.PriorityGroups, item => item.Id == "lyrics");
        Assert.Null(lyrics.PinnedProvider);
        Assert.Equal("backend", lyrics.Providers[0]);
        Assert.Equal("kept", lyrics.Providers[1]);
        Assert.DoesNotContain("removed-source", lyrics.Providers);
        Assert.DoesNotContain(schema.Providers, item => item.Id is "backend" or "kept");
        Assert.NotNull(streaming.PinnedProvider);
    }

    [Fact]
    public void Provider_schema_does_not_call_missing_configuration_degraded()
    {
        ProviderRuntimeStatus Status(ProviderConfigurationState configuration) => new()
        {
            Provider = "qobuz",
            Capability = "metadata",
            IsSupported = true,
            IsEnabled = true,
            Configuration = configuration,
            Health = allstarr.Core.Providers.ProviderHealthState.Degraded
        };

        Assert.Equal("needs_config", AdminUiProviders.AggregateStatus(
            [Status(ProviderConfigurationState.NeedsConfiguration)]));
        Assert.Equal("degraded", AdminUiProviders.AggregateStatus(
            [Status(ProviderConfigurationState.Configured)]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AdministratorSchema_IncludesActiveExtensionCapabilities(bool searchable)
    {
        using var factory = new AllstarrFactory("Jellyfin");
        using var scope = factory.Services.CreateScope();
        var registry = scope.ServiceProvider.GetRequiredService<IDynamicProviderRegistry>();
        registry.RegisterOrReplaceExtension(new ProviderRegistration(
            new ProviderDescriptor("fixture-extension", "Fixture Extension", "Fixture provider",
                ProviderOrigin.Extension, "1", "1.0",
                [new ProviderCapabilityDescriptor(ProviderCapabilityKind.Metadata,
                    ProviderCapabilitySupportState.Supported, ProviderAccountRequirement.Optional, "1.0",
                    searchable ? ["searchTracks", "getTrack"] : ["getTrack"], [ProviderAccountScope.Personal])],
                new ProviderPermissionDescriptor(), entryPoint: "index.js"),
            [new FixtureExtensionMetadata()]));
        var controller = ActivatorUtilities.CreateInstance<AdminUiController>(scope.ServiceProvider);
        controller.ControllerContext = Context(administrator: true);

        var result = Assert.IsType<OkObjectResult>(await controller.GetSchema());
        var schema = Assert.IsType<AdminUiSchemaResponse>(result.Value);
        var provider = Assert.Single(schema.Providers, item => item.Id == "fixture-extension");
        Assert.Equal("Fixture provider", provider.Description);
        Assert.Contains("metadata", provider.Categories);
        var metadata = Assert.Single(schema.PriorityGroups, item => item.Id == "metadata");
        Assert.Equal(searchable, metadata.Providers.Contains(provider.Id));
    }

    [Fact]
    public void Host_RegistersDeezerAsTypedBuiltInMetadataCapability()
    {
        using var factory = new AllstarrFactory("Jellyfin");
        var registry = factory.Services.GetRequiredService<IProviderRegistry>();

        var descriptor = registry.GetRequired("deezer");
        var capability = registry.GetRequiredCapability<IProviderMetadataCapability>(
            "deezer",
            ProviderCapabilityKind.Metadata);

        Assert.Equal(ProviderOrigin.BuiltIn, descriptor.Origin);
        Assert.Equal("deezer", capability.ProviderId);
        Assert.Equal(ProviderCapabilityKind.Metadata, capability.Capability);
    }

    [Fact]
    public void Host_ResolvesTypedCapabilitiesForEveryOperationalDescriptor()
    {
        using var factory = new AllstarrFactory("Jellyfin");
        var registry = factory.Services.GetRequiredService<IProviderRegistry>();

        AssertOperationalTypedCapabilityContract(registry);

        const string providerId = "fixture-contract-extension";
        factory.Services.GetRequiredService<IDynamicProviderRegistry>().RegisterOrReplaceExtension(
            new ProviderRegistration(
                ExtensionContractDescriptor(providerId),
                [
                    MockCapability<IProviderMetadataCapability>(
                        providerId, ProviderCapabilityKind.Metadata),
                    MockCapability<IProviderPlaylistCapability>(
                        providerId, ProviderCapabilityKind.Playlist),
                    MockCapability<IProviderStreamingCapability>(
                        providerId, ProviderCapabilityKind.Streaming),
                    MockCapability<IProviderLyricsCapability>(
                        providerId, ProviderCapabilityKind.Lyrics)
                ]));

        Assert.Contains(registry.Providers, provider => provider.Id == providerId);
        AssertOperationalTypedCapabilityContract(registry);
    }

    [Fact]
    public void LyricsFallbackClients_HaveBoundedProviderTimeouts()
    {
        using var factory = new AllstarrFactory("Jellyfin");
        var clients = factory.Services.GetRequiredService<IHttpClientFactory>();

        Assert.Equal(TimeSpan.FromSeconds(5), clients.CreateClient("Lrclib").Timeout);
        Assert.Equal(TimeSpan.FromSeconds(6), clients.CreateClient("Odesli").Timeout);
    }

    [Theory]
    [InlineData("Lrclib")]
    [InlineData(allstarr.Core.ClientApiV2.LyricsTranslation.HttpClientName)]
    [InlineData(allstarr.Core.Protocols.ProtocolProviderGateway.StreamingClientName)]
    public async Task ClientsForServicesOnTheInternet_DoNotReachTheLocalNetwork(string name)
    {
        using var factory = new AllstarrFactory("Jellyfin");
        using var client = factory.Services.GetRequiredService<IHttpClientFactory>().CreateClient(name);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("http://localhost:9/"));

        Assert.Contains("local or private", error.Message + error.InnerException?.Message);
    }

    private static ControllerContext Context(bool administrator)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.SignIn(Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), administrator, userId: "fixture", name: "fixture",
            instance: "primary");
        return new ControllerContext { HttpContext = httpContext };
    }

    private static void AssertOperationalTypedCapabilityContract(IProviderRegistry registry)
    {
        foreach (var provider in registry.Providers)
        {
            foreach (var capability in provider.Capabilities.Where(item =>
                         item.HasUsableImplementation &&
                         item.Capability is ProviderCapabilityKind.Metadata or
                             ProviderCapabilityKind.Playlist or
                             ProviderCapabilityKind.Streaming or
                             ProviderCapabilityKind.Lyrics))
            {
                switch (capability.Capability)
                {
                    case ProviderCapabilityKind.Metadata:
                        AssertTypedCapability<IProviderMetadataCapability>(
                            registry, provider.Id, capability);
                        break;
                    case ProviderCapabilityKind.Playlist:
                        AssertTypedCapability<IProviderPlaylistCapability>(
                            registry, provider.Id, capability);
                        break;
                    case ProviderCapabilityKind.Streaming:
                        AssertTypedCapability<IProviderStreamingCapability>(
                            registry, provider.Id, capability);
                        break;
                    case ProviderCapabilityKind.Lyrics:
                        AssertTypedCapability<IProviderLyricsCapability>(
                            registry, provider.Id, capability);
                        break;
                }
            }
        }
    }

    private static void AssertTypedCapability<TCapability>(
        IProviderRegistry registry,
        string providerId,
        ProviderCapabilityDescriptor descriptor)
        where TCapability : class, IProviderCapability
    {
        var implementation = registry.GetRequiredCapability<TCapability>(providerId, descriptor.Capability);

        Assert.Equal(providerId, implementation.ProviderId);
        Assert.Equal(descriptor.Capability, implementation.Capability);
    }

    private static TCapability MockCapability<TCapability>(
        string providerId,
        ProviderCapabilityKind capability)
        where TCapability : class, IProviderCapability
    {
        var mock = new Mock<TCapability>(MockBehavior.Strict);
        mock.SetupGet(item => item.ProviderId).Returns(providerId);
        mock.SetupGet(item => item.Capability).Returns(capability);
        return mock.Object;
    }

    private static ProviderDescriptor ExtensionContractDescriptor(string providerId) => new(
        providerId,
        "Fixture Contract Extension",
        "Four typed capabilities for registry contract coverage.",
        ProviderOrigin.Extension,
        sdkVersion: "1",
        compatibilityVersion: "fixture-v1",
        capabilities:
        [
            new ProviderCapabilityDescriptor(
                ProviderCapabilityKind.Metadata,
                ProviderCapabilitySupportState.Supported,
                ProviderAccountRequirement.None,
                compatibilityVersion: "1",
                hooks: ["searchTracks", "getTrack"]),
            new ProviderCapabilityDescriptor(
                ProviderCapabilityKind.Playlist,
                ProviderCapabilitySupportState.Supported,
                ProviderAccountRequirement.Required,
                compatibilityVersion: "1",
                hooks: ["getUserPlaylists", "getPlaylistTracks"],
                allowedAccountScopes: [ProviderAccountScope.Personal]),
            new ProviderCapabilityDescriptor(
                ProviderCapabilityKind.Streaming,
                ProviderCapabilitySupportState.Supported,
                ProviderAccountRequirement.None,
                compatibilityVersion: "1",
                hooks: ["getStreamLease"]),
            new ProviderCapabilityDescriptor(
                ProviderCapabilityKind.Lyrics,
                ProviderCapabilitySupportState.Supported,
                ProviderAccountRequirement.None,
                compatibilityVersion: "1",
                hooks: ["fetchLyrics"])
        ],
        permissions: new ProviderPermissionDescriptor(),
        entryPoint: "index.js");

    private sealed class FixtureExtensionMetadata : IProviderMetadataCapability
    {
        public string ProviderId => "fixture-extension";
        public ProviderCapabilityKind Capability => ProviderCapabilityKind.Metadata;
        public Task<ProviderOutcome<ProviderPage<ProviderTrackMetadata>>> SearchTracksAsync(ProviderExecutionContext context, ProviderMetadataSearchRequest request) => throw new NotSupportedException();
        public Task<ProviderOutcome<ProviderTrackMetadata>> GetTrackAsync(ProviderExecutionContext context, ProviderTrackLookupRequest request) => throw new NotSupportedException();
        public Task<ProviderOutcome<ProviderTrackMetadata>> LookupByIsrcAsync(ProviderExecutionContext context, ProviderIsrcLookupRequest request) => throw new NotSupportedException();
        public Task<ProviderOutcome<ProviderPage<ProviderAlbumMetadata>>> SearchAlbumsAsync(ProviderExecutionContext context, ProviderMetadataSearchRequest request) => throw new NotSupportedException();
        public Task<ProviderOutcome<ProviderAlbumMetadata>> GetAlbumAsync(ProviderExecutionContext context, ProviderAlbumLookupRequest request) => throw new NotSupportedException();
        public Task<ProviderOutcome<ProviderPage<ProviderArtistMetadata>>> SearchArtistsAsync(ProviderExecutionContext context, ProviderMetadataSearchRequest request) => throw new NotSupportedException();
        public Task<ProviderOutcome<ProviderArtistMetadata>> GetArtistAsync(ProviderExecutionContext context, ProviderArtistLookupRequest request) => throw new NotSupportedException();
    }

    private sealed class AllstarrFactory : WebApplicationFactory<Program>
    {
        private readonly string _backend;
        private readonly bool _allowConnections;
        private readonly EffectiveProviderPolicySnapshot? _effectivePolicy;
        private readonly SqliteTestDatabase _database;
        private readonly string _extensionDirectory;

        public AllstarrFactory(
            string backend,
            bool allowConnections = true,
            EffectiveProviderPolicySnapshot? effectivePolicy = null,
            bool pendingBackend = false)
        {
            _database = Task.Run(() => pendingBackend ? SqliteTestDatabase.CreateAsync() :
                SqliteTestDatabase.CreateConfiguredBackendAsync(backend)).GetAwaiter().GetResult();
            _extensionDirectory = Path.Combine(_database.StorageOptions.DataDirectory, "extensions");
            _backend = backend;
            _allowConnections = allowConnections;
            _effectivePolicy = effectivePolicy;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseTestSettings(Directory.GetParent(_extensionDirectory)!.FullName, _backend);
            builder.UseSetting(
                "ProviderAccounts:ListenersCanConnectOwnAccounts",
                _allowConnections.ToString());
            builder.ConfigureAppConfiguration((_, configuration) =>
            {
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Backend:Type"] = _backend,
                    ["ProviderAccounts:ListenersCanConnectOwnAccounts"] = _allowConnections.ToString(),
                    ["SpotifyApi:Enabled"] = "false",
                    ["SpotifyImport:Enabled"] = "false",
                    ["Extensions:Directory"] = _extensionDirectory,
                    ["Cache:GenreDirectory"] = Path.Combine(
                        Directory.GetParent(_extensionDirectory)!.FullName,
                        "genres"),
                    ["MULTI_PROVIDER_DISABLED_PROVIDERS"] = "applemusic,deezer,qobuz,spotify"
                });
            });
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IStartupFilter, TestRateLimiterCleanup>();
                services.RemoveAll<IHostedService>();
                if (_effectivePolicy == null) return;
                services.RemoveAll<IEffectiveProviderPolicyResolver>();
                var resolver = new Mock<IEffectiveProviderPolicyResolver>(MockBehavior.Strict);
                resolver.Setup(item => item.ResolveAsync(
                        It.IsAny<CancellationToken>()))
                    .ReturnsAsync(_effectivePolicy);
                resolver.Setup(item => item.ResolveForUserAsync(
                        It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync((Guid userId, CancellationToken _) => _effectivePolicy with { UserId = userId });
                services.AddSingleton(resolver.Object);
            });
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && Directory.Exists(_database.StorageOptions.DataDirectory))
            {
                _database.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }
    }
}
