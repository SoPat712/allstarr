using System.Text.Json;
using allstarr.Core.Configuration;
using allstarr.Core.Identity;
using allstarr.Core.Storage;
using allstarr.Models.Settings;
using allstarr.Services.Admin;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace allstarr.Tests;

public sealed partial class BackendSetupServiceTests
{
    private static BackendSetupRequest SubsonicRequest(bool scans) => new()
    {
        Backend = "Subsonic",
        Url = "http://backend-fixture:4533/",
        Username = "admin-fixture",
        Password = "private-password-fixture",
        UseForLibraryScans = scans
    };

    private void AcceptSubsonic() => verifier.Setup(item => item.VerifyAsync(BackendType.Subsonic, "http://backend-fixture:4533", "admin-fixture",
        "private-password-fixture", It.IsAny<CancellationToken>())).ReturnsAsync(new AdminOidcBackendUser("Admin-Fixture", "Admin-Fixture", true, ""));

    [Fact]
    public async Task SubsonicSave_WithLibraryScansKeepsTheAdministratorsGrantForTheUserTheirSignInResolvesTo()
    {
        AcceptSubsonic();
        await Service().SaveAsync(SubsonicRequest(scans: true), default);

        await using var db = new AllstarrDbContext(database.Options);
        var user = await db.Users.SingleAsync();
        Assert.Equal(("subsonic", "primary", "Admin-Fixture"), (user.BackendType, user.BackendInstanceId, user.BackendPrincipalId));
        Assert.True(user.IsAdmin);
        Assert.True(user.Enabled);
        var grant = await db.SecretReferences.SingleAsync();
        Assert.Equal(user.Id, grant.UserId);
        Assert.Equal(BackendCredentialScope.SubsonicPurpose, grant.Purpose);
        Assert.DoesNotContain("private-password-fixture", JsonSerializer.Serialize(await db.RuntimeSettings.ToListAsync()), StringComparison.Ordinal);
        // The library index status reads the same grant, so it is ready right after setup.
        var access = await allstarr.Core.Matching.SubsonicLibraryAccessStatus.ReadAsync(db, "subsonic", user.Id, default);
        Assert.Equal(allstarr.Core.Matching.SubsonicLibraryAccessStatus.Ready, access!.State);

        // The library index and playlist sync open it exactly as a grant given later from the dashboard.
        using (var lease = await secrets.OpenSubsonicPlaylistCredentialAsync("primary", "Admin-Fixture", null))
        using (var payload = JsonDocument.Parse(lease.ReadUtf8()))
        {
            Assert.Equal("Admin-Fixture", payload.RootElement.GetProperty("username").GetString());
            Assert.Equal("private-password-fixture", payload.RootElement.GetProperty("password").GetString());
        }

        // Signing in after the restart finds this user rather than creating a second one.
        var resolver = new BackendIdentityResolver(factory, storage, new IdentityOptions(), clock);
        var principal = await resolver.ResolveAsync(new BackendIdentityDescriptor("Subsonic", "Admin-Fixture", "Admin-Fixture", true));
        Assert.Equal(user.Id, principal!.UserId);
    }

    [Fact]
    public async Task SubsonicSave_WithoutLibraryScansKeepsNoPassword()
    {
        AcceptSubsonic();
        await Service().SaveAsync(SubsonicRequest(scans: false), default);

        await using var db = new AllstarrDbContext(database.Options);
        Assert.Empty(await db.SecretReferences.ToListAsync());
        Assert.Empty(await db.Users.ToListAsync());
        Assert.Equal(3, await db.RuntimeSettings.CountAsync());
    }
}
