using Microsoft.AspNetCore.Hosting;

namespace allstarr.Tests;

internal static class TestHostSettings
{
    // The prepared database is up to date, and nothing edits the settings files while a test runs. Looking for changes to
    // either took a third of each host's start.
    public static IWebHostBuilder UseTestSettings(this IWebHostBuilder builder, string dataDirectory, string backend) =>
        builder.UseEnvironment("Testing")
            .UseSetting("Storage:DataDirectory", dataDirectory)
            .UseSetting("Storage:AutoMigrate", "false")
            .UseSetting("Backend:Type", backend)
            .UseSetting("hostBuilder:reloadConfigOnChange", "false");
}
