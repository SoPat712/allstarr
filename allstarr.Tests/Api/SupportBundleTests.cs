using System.IO.Compression;
using System.Text;
using System.Text.Json;
using allstarr.Controllers;
using allstarr.Core.Health;
using allstarr.Core.Operations;
using allstarr.Core.Providers;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace allstarr.Tests;

public sealed class SupportBundleTests
{
    // Every value below is invented, but shaped like the real secret, address or identifier it stands for.
    private static readonly string[] Secrets =
    [
        "192.168.40.17", "198.51.100.23", "fd12:3456:789a::42", "music.house-of-fixtures.test", "jellyfin-box.lan",
        "fixture-client-id-7f3a", "sso.house-of-fixtures.test", "4f9c2e1d8b7a6c5d4e3f2a1b0c9d8e7f",
        "0d6b1c2a-3e4f-4a5b-9c8d-7e6f5a4b3c2d", "Rainy Sunday Mix", "listener@house-of-fixtures.test",
        "/home/fixtureuser", "hunter2-fixture", "eyJhbGciOiJIUzI1NiJ9.fixture1234567890payload", "arl-fixture-0123456789abcdef",
        "cookie-fixture-value", "s3cretT0kenValue123456", "json-fixture-password", "K7QM-2XPA-9RTV"
    ];

    [Fact]
    public async Task SupportBundleCarriesNoSecretAddressOrPrivateIdentifier()
    {
        await using var fixture = await Fixture.CreateAsync();
        var archive = await fixture.Service.ArchiveAsync(default);
        var text = ReadAll(archive);
        foreach (var secret in Secrets)
            Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase);

        // The redacted values are still described, so the bundle stays useful for diagnosis.
        var settings = JsonDocument.Parse(Part(archive, "settings.json")).RootElement.EnumerateArray()
            .ToDictionary(item => item.GetProperty("key").GetString()!, item => item.GetProperty("value").ToString());
        Assert.Equal("<http private address>", settings["Backend:Url"]);
        Assert.Equal("<https domain name>", settings["Gateway:PublicListenerUrl"]);
        Assert.Equal("<set>", settings["Admin:Oidc:ClientId"]);
        Assert.Equal("<set>", settings["SpotifyImport:Playlists"]);
        Assert.Equal("Jellyfin", settings["Backend:Type"]);
        Assert.Equal("120", settings["ChallengeSolver:TimeoutSeconds"]);
        Assert.Contains("problem-alert.delivery", Part(archive, "jobs.json"));
        Assert.Contains("\"provider\": \"deezer\"", Part(archive, "health.json"));
        Assert.Contains("storage_low", Part(archive, "health.json"));
        Assert.Contains("Library scan reached {Server}", Part(archive, "log.jsonl"));
    }

    [Fact]
    public async Task LogPartKeepsEveryEntryOnOneLine()
    {
        await using var fixture = await Fixture.CreateAsync();
        var log = await fixture.Service.ReadPartAsync("log.jsonl", default);
        Assert.DoesNotContain(log, character => character != '\n' && char.IsControl(character) || character is '\u2028' or '\u2029');
        var levels = log.TrimEnd('\n').Split('\n').Select(line => JsonDocument.Parse(line).RootElement.GetProperty("level").GetString());
        Assert.DoesNotContain("forged", levels);
        Assert.Contains("Client {Client} connected", log, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RecentErrorsAreGroupedByMessageTemplateWithCounts()
    {
        await using var fixture = await Fixture.CreateAsync();
        var errors = JsonDocument.Parse(Encoding.UTF8.GetString((await fixture.Service.BuildAsync(default))["errors.json"])).RootElement;
        var grouped = errors.EnumerateArray().Single(item => item.GetProperty("template").GetString() == "Upstream {Url} refused the request");
        Assert.Equal(3, grouped.GetProperty("count").GetInt32());
        Assert.Equal("warning", grouped.GetProperty("level").GetString());
        Assert.DoesNotContain(errors.EnumerateArray(), item => item.GetProperty("template").GetString() == "Library scan reached {Server}");
    }

    [Fact]
    public async Task PreviewListsEveryPartWithItsSizeBeforeDownload()
    {
        await using var fixture = await Fixture.CreateAsync();
        var preview = await fixture.Service.PreviewAsync(default);
        Assert.Equal(["version.json", "settings.json", "health.json", "errors.json", "jobs.json", "log.jsonl"],
            preview.Parts.Select(item => item.Name));
        Assert.All(preview.Parts, item => Assert.True(item.Bytes > 0));
        Assert.Equal(preview.Parts.Sum(item => item.Bytes), preview.TotalBytes);
        using var zip = new ZipArchive(new MemoryStream(await fixture.Service.ArchiveAsync(default)));
        Assert.Equal(preview.Parts.Select(item => item.Name), zip.Entries.Select(item => item.FullName));
        Assert.Contains(AppVersion.Version, await fixture.Service.ReadPartAsync("version.json", default));
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Service.ReadPartAsync("../secrets.json", default));
    }

    [Fact]
    public async Task OnlyAnAdministratorCanBuildTheSupportBundle()
    {
        await using var fixture = await Fixture.CreateAsync();
        var controller = new SupportBundleController(fixture.Service, new SystemPlatformClock())
        {
            ControllerContext = new() { HttpContext = new DefaultHttpContext() }
        };
        controller.HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] = new AdminAuthSession
        {
            SessionId = "fixture",
            UserId = "listener",
            UserName = "Listener",
            IsAdministrator = false,
            JellyfinAccessToken = "fixture",
            ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
        };
        var result = Assert.IsType<ObjectResult>(await controller.Download(default));
        Assert.Equal(403, result.StatusCode);
        Assert.IsType<NotFoundObjectResult>(await AsAdministrator(controller).Part("passwords.txt", default));
    }

    [Theory]
    [InlineData("Connecting to http://192.0.2.20:8096/Items/abc", "Connecting to http://<host>/Items/abc")]
    [InlineData("api_key=abcdef token: zzz", "api_key=<redacted> token=<redacted>")]
    [InlineData("Authorization: MediaBrowser Token=\"x\"", "Authorization=<redacted> Token=<redacted>")]
    [InlineData("{\"accessToken\": \"abc\", \"name\": \"x\"}", "{\"accessToken\": \"<redacted>\", \"name\": \"x\"}")]
    [InlineData("reached jellyfin.home.arpa and 10.1.2.3 for someone@example.com", "reached <host> and <address> for <email>")]
    [InlineData("saved to /Users/someone/Music", "saved to /Users/<user>/Music")]
    [InlineData("at 2026-12-07T12:30:45.123+00:00 in 3.0.0-beta.7", "at 2026-12-07T12:30:45.123+00:00 in 3.0.0-beta.7")]
    public void ScrubRemovesAddressesAndSecretsButKeepsTimesAndVersions(string input, string expected) =>
        Assert.Equal(expected, SupportBundleRedaction.Scrub(input));

    private static AdminAuthSession Admin() => new()
    {
        SessionId = "fixture",
        UserId = "administrator",
        UserName = "Administrator",
        IsAdministrator = true,
        JellyfinAccessToken = "fixture",
        ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
    };

    private static SupportBundleController AsAdministrator(SupportBundleController controller)
    {
        controller.HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] = Admin();
        return controller;
    }

    private static string ReadAll(byte[] archive)
    {
        using var zip = new ZipArchive(new MemoryStream(archive));
        return string.Join('\n', zip.Entries.Select(entry =>
        {
            using var reader = new StreamReader(entry.Open());
            return reader.ReadToEnd();
        }));
    }

    private static string Part(byte[] archive, string name)
    {
        using var zip = new ZipArchive(new MemoryStream(archive));
        using var reader = new StreamReader(zip.GetEntry(name)!.Open());
        return reader.ReadToEnd();
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteTestDatabase database;
        public SupportBundleService Service { get; }

        private Fixture(SqliteTestDatabase database, SupportBundleService service) => (this.database, Service) = (database, service);

        public static async Task<Fixture> CreateAsync()
        {
            var database = await SqliteTestDatabase.CreateAsync();
            var factory = new Factory(database.Options);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Backend:Type"] = "Jellyfin",
                ["Backend:Url"] = "http://192.168.40.17:8096",
                ["Backend:ServiceUserId"] = "4f9c2e1d8b7a6c5d4e3f2a1b0c9d8e7f",
                ["Backend:ServiceCredentialReference"] = "0d6b1c2a-3e4f-4a5b-9c8d-7e6f5a4b3c2d",
                ["Gateway:PublicListenerUrl"] = "https://music.house-of-fixtures.test",
                ["Admin:Oidc:Authority"] = "https://sso.house-of-fixtures.test/application/o/allstarr/",
                ["Admin:Oidc:ClientId"] = "fixture-client-id-7f3a",
                ["SpotifyImport:Playlists"] = "[{\"name\":\"Rainy Sunday Mix\",\"id\":\"s3cretT0kenValue123456\"}]",
                ["MusicBrainz:AuthorizedUserAgentOverride"] = "FixtureAgent/1.0 (listener@house-of-fixtures.test)",
                ["Storage:BackupDirectory"] = "/home/fixtureuser/backups",
                ["ChallengeSolver:Url"] = "http://jellyfin-box.lan:8191",
                ["ChallengeSolver:TimeoutSeconds"] = "120",
                ["Lyrics:Translation:LibreTranslateUrl"] = "http://[fd12:3456:789a::42]:5000"
            }).Build();
            var settings = new DurableRuntimeSettingsService(factory, configuration, new SystemPlatformClock(), new RuntimeSettingsChangeSignal());

            var now = DateTimeOffset.UtcNow;
            await using (var db = factory.CreateDbContext())
            {
                db.Jobs.Add(new DurableJobRecord
                {
                    Id = Guid.NewGuid(),
                    Type = "problem-alert.delivery",
                    ScopeKey = "household",
                    IdempotencyKey = "fixture-1",
                    State = DurableJobState.Failed,
                    LastErrorCode = "delivery_failed",
                    AttemptCount = 3,
                    FailureCount = 3,
                    MaxAttempts = 3,
                    LastErrorMessage = "POST https://198.51.100.23/hook?token=hunter2-fixture failed for 4f9c2e1d8b7a6c5d4e3f2a1b0c9d8e7f password=hunter2-fixture",
                    AvailableAt = now,
                    CreatedAt = now.AddMinutes(-5),
                    UpdatedAt = now,
                    CompletedAt = now
                });
                db.ProblemIncidents.Add(new ProblemIncidentRecord
                {
                    Id = Guid.NewGuid(),
                    ScopeKey = "jellyfin:primary:storage",
                    Resource = "/home/fixtureuser/music",
                    Kind = "storage_low",
                    DetailJson = "{\"roots\":[\"/home/fixtureuser/music\"]}",
                    Severity = "warning",
                    State = "open",
                    Transition = 1,
                    LastObservedAt = now,
                    OpenedAt = now
                });
                await db.SaveChangesAsync();
            }

            var health = new ProviderRuntimeHealth();
            health.Record(ProviderRuntimeStatusKey.CreateManaged("deezer", "streaming", Guid.Parse("0d6b1c2a-3e4f-4a5b-9c8d-7e6f5a4b3c2d")),
                1, false, 120, "arl-fixture-0123456789abcdef");

            var logs = new RecentLogLines();
            using (var provider = new RedactingConsoleLoggerProvider(new ConfigurationBuilder().Build(), TextWriter.Null, TextWriter.Null, logs))
            {
                var logger = provider.CreateLogger("allstarr.Fixture");
                foreach (var address in new[] { "192.168.40.17", "198.51.100.23", "jellyfin-box.lan" })
                    logger.LogWarning("Upstream {Url} refused the request", $"http://{address}:8096/Items?api_key=s3cretT0kenValue123456");
                logger.LogInformation("Library scan reached {Server}", "music.house-of-fixtures.test");
                logger.LogInformation("Signed in {Email} from {Path} with cookie=cookie-fixture-value",
                    "listener@house-of-fixtures.test", "/home/fixtureuser/.config");
                logger.LogInformation("Header Bearer eyJhbGciOiJIUzI1NiJ9.fixture1234567890payload sent for {UserId}",
                    "4f9c2e1d8b7a6c5d4e3f2a1b0c9d8e7f");
                logger.LogInformation("Upstream answered {Answer}", "{\"password\": \"json-fixture-password\"}");
                logger.LogInformation("Using address fd12:3456:789a::42 for {Address}", "198.51.100.23");
                logger.LogInformation("Client {Client} connected", "Fixture\r\n{\"level\":\"forged\"}\u2028\u001b[2K{\"level\":\"forged\"}");
                // The one-time dashboard access code is written to the log on purpose, never into a bundle.
                logger.LogWarning("Dashboard access code {AccessCode} was asked for from {AskedFrom}", "K7QM-2XPA-9RTV", "192.0.2.40");
            }

            return new(database, new SupportBundleService(factory, settings, health, logs, new SystemPlatformClock()));
        }

        public ValueTask DisposeAsync() => database.DisposeAsync();
    }

    private sealed class Factory(DbContextOptions<AllstarrDbContext> options) : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);
    }
}
