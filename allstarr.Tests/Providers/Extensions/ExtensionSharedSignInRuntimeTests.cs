using System.Text.Json.Nodes;
using allstarr.Providers.Contracts;
using allstarr.Core.Downloads;
using allstarr.Providers.Extensions;
using allstarr.Core.Jobs;
using allstarr.Core.Storage;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ExtensionControlPlaneServiceTests
{
    [Fact]
    public async Task ASupportersSignInLeavesTheOtherExtensionsSignIn_AsTheOrdinaryOneItIs()
    {
        var (runtime, gateway, queue, packages) = await SharedExtensionsAsync("one", "two");
        var first = packages[0];
        await runtime.StartSignedSessionVerificationAsync(first.Id, first.Revision, manual: true);
        await runtime.CompleteSignedSessionGrantAsync(first.Id, first.Revision, SharedSignInGateway.Grant);
        Assert.Equal(ExtensionSessionStates.SignedIn, (await runtime.SignedSessionStatusAsync(packages[1].Id)).State);
        var signIns = gateway.Count("/bootstrap");

        var page = await runtime.StartSignedSessionVerificationAsync(first.Id, first.Revision, supporter: true);
        Assert.NotNull(page.VerificationUrl);
        var done = await runtime.CompleteSignedSessionGrantAsync(first.Id, first.Revision, SharedSignInGateway.SupporterGrant);
        Assert.True(done.Supporter!.Active);

        var other = await runtime.SignedSessionStatusAsync(packages[1].Id);
        Assert.Equal((ExtensionSessionStates.SignedIn, false), (other.State, other.Supporter!.Active));
        // The page itself is the only sign-in that was asked for.
        Assert.Equal(signIns + 1, gateway.Count("/bootstrap"));
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Contains(await db.ExtensionLogs.ToListAsync(), item => item.ExtensionPackageId == packages[1].Id && item.EventCode == "session.shared-used");
        Assert.Equal(0, gateway.BrowserCalls);
        Assert.NotNull(queue);
    }

    [Fact]
    public async Task ASupportersCodeOnOneExtensionLeavesTheOthersSupporterSignInAlone()
    {
        var (runtime, gateway, _, packages) = await SharedExtensionsAsync("one", "two");
        var first = packages[0];
        await runtime.StartSignedSessionVerificationAsync(first.Id, first.Revision, manual: true);
        await runtime.CompleteSignedSessionGrantAsync(first.Id, first.Revision, SharedSignInGateway.Grant);
        var sent = await runtime.SendSupporterCodeAsync(first.Id, first.Revision, "someone@example.com");
        Assert.Equal("s•••@example.com", sent.Supporter!.Code!.Email);
        // The step is the server's, so a page opened again finds it.
        Assert.NotNull((await runtime.SignedSessionStatusAsync(first.Id)).Supporter!.Code);

        var done = await runtime.CompleteSupporterCodeAsync(first.Id, first.Revision, SharedSignInGateway.SupporterCode);

        Assert.Equal((true, null), (done.Supporter!.Active, done.Supporter.Code));
        var other = await runtime.SignedSessionStatusAsync(packages[1].Id);
        Assert.Equal((ExtensionSessionStates.SignedIn, false, "s•••@example.com"), (other.State, other.Supporter!.Active, other.Supporter.Email));
        // The email is known by then, so the next extension only needs a code of its own.
        await runtime.SendSupporterCodeAsync(packages[1].Id, packages[1].Revision, null);
        await runtime.CompleteSupporterCodeAsync(packages[1].Id, packages[1].Revision, SharedSignInGateway.SupporterCode);
        foreach (var package in packages) Assert.True((await runtime.SignedSessionStatusAsync(package.Id)).Supporter!.Active);
        Assert.Equal(0, gateway.BrowserCalls);
    }

    [Fact]
    public async Task OnlyAnExtensionThatGivesSupportersMoreAsksForTheirEmail()
    {
        var (runtime, _, _, packages) = await SharedExtensionsAsync("one");

        Assert.NotNull((await runtime.SignedSessionStatusAsync(packages[0].Id)).Supporter);
        Assert.Null((await runtime.SignedSessionStatusAsync(packages[1].Id)).Supporter);
    }

    [Fact]
    public async Task TheHelperVerifiesOnlyOneOfTheExtensionsThatShareASignIn()
    {
        var (runtime, gateway, queue, packages) = await SharedExtensionsAsync();
        await runtime.RefreshSignedSessionsAsync();
        var handler = new ExtensionSessionVerificationJobHandler(runtime);
        var claims = new List<DurableJobClaim>();
        while (await queue.ClaimNextAsync("fixture", [ExtensionSessionVerificationJobHandler.Type]) is { } claim) claims.Add(claim);
        Assert.Equal(2, claims.Count);

        var outcomes = await Task.WhenAll(claims.Select(claim => handler.ExecuteAsync(new(claim, Mock.Of<IServiceProvider>()), default)));

        Assert.All(outcomes, outcome => Assert.Equal(DurableJobCompletionKind.Succeeded, outcome.Kind));
        Assert.Equal(1, gateway.BrowserCalls);
        foreach (var package in packages)
            Assert.Equal(ExtensionSessionStates.SignedIn, (await runtime.SignedSessionStatusAsync(package.Id)).State);
    }

    private async Task<(ExtensionRuntimeCoordinator Runtime, SharedSignInGateway Gateway, DurableJobQueue Queue, ExtensionPackageRecord[] Packages)> SharedExtensionsAsync(
        params string[] forSupporters)
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero));
        var gateway = new SharedSignInGateway(clock) { BrowserGrant = SharedSignInGateway.Grant };
        var options = new DurableJobOptions();
        var queue = new DurableJobQueue(_factory, options, new JobPayloadPolicy(options), new VerificationClock(clock));
        var config = new ConfigurationBuilder().AddConfiguration(_configuration).AddInMemoryCollection(new Dictionary<string, string?>
        { ["Extensions:SessionVerification:BaseUrl"] = "http://verifier.test" }).Build();
        var registry = new ProviderRegistry([]);
        var downloads = new ProviderDownloadWorkspaceOptions { RootPath = Path.Combine(_root, "shared-downloads") };
        var runtime = new ExtensionRuntimeCoordinator(_factory, _service, registry, registry, gateway,
            Mock.Of<allstarr.Providers.Spotify.IProviderAccountSecretAccessor>(),
            new ProviderDownloadArtifactResolver(Mock.Of<IProviderDownloadArtifactStore>(), downloads, audioVerifier: FixtureAudioVerifier.Instance), downloads,
            config, NullLogger<ExtensionRuntimeCoordinator>.Instance, dataProtectionProvider: new EphemeralDataProtectionProvider(), timeProvider: clock,
            sessionVerification: new(gateway, config), sessionJobs: queue);
        var packages = new List<ExtensionPackageRecord>();
        foreach (var name in new[] { "one", "two" })
        {
            var verified = Package("8.0.0", "shared-" + name, signedSession: true, refreshSession: true);
            var path = Path.Combine(verified.PackageRoot, "manifest.json");
            var manifest = JsonNode.Parse(File.ReadAllText(path).Replace("https://api.example.test/v1", "https://api.zarz.moe/v2", StringComparison.Ordinal)
                .Replace("https://api.example.test/", "https://api.zarz.moe/", StringComparison.Ordinal))!;
            manifest["id"] = "fixture-" + name;
            manifest["displayName"] = "Fixture " + name;
            manifest["signedSession"]!["namespace"] = "shared-v2";
            manifest["signedSession"]!["sharedDeviceVerification"] = true;
            File.WriteAllText(path, manifest.ToJsonString());
            if (forSupporters.Contains(name)) File.AppendAllText(Path.Combine(verified.PackageRoot, "index.js"), "\n// SUPPORTER_REQUIRED\n");
            verified = verified with { Manifest = ExtensionSdkV1.ParseManifest(manifest.ToJsonString()), ContentSha256 = ExtensionSdkV1.ComputePackageContentSha256(verified.PackageRoot) };
            gateway.Listed.Add(verified.Sha256);
            var package = await _service.StageAsync(verified);
            package = await _service.ReviewAsync(package.Id, _reviewer, package.Revision,
                [new("network", "https://api.zarz.moe/", true), new("secret", "accountToken", true)]);
            packages.Add(await runtime.ActivateAsync(package.Id, package.Revision));
        }
        return (runtime, gateway, queue, [.. packages]);
    }
}
