using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using allstarr.Core.Operations;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace allstarr.Tests;

public sealed partial class DashboardAccessTests
{
    private static readonly IPAddress Browser = IPAddress.Parse("192.168.1.25");

    [Fact]
    public void TheCodeInTheLog_WorksOnce()
    {
        var access = new DashboardAccessHarness();

        access.Service.WriteCode(Browser);

        var code = Assert.Single(access.Codes);
        Assert.Matches(CodeShape(), code);
        Assert.Equal(DashboardAccess.CodeLifetime, access.Service.CodeTimeLeft());
        Assert.True(access.Service.TryUseCode(code));
        Assert.False(access.Service.TryUseCode(code));
        Assert.Null(access.Service.CodeTimeLeft());
    }

    [Fact]
    public void ACodeTypedByHand_IsAcceptedWithoutItsHyphensAndInLowerCase()
    {
        var access = new DashboardAccessHarness();
        access.Service.WriteCode(Browser);
        var typed = Assert.Single(access.Codes).Replace('-', ' ').Replace('0', 'o').Replace('1', 'l').ToLowerInvariant();

        Assert.True(access.Service.TryUseCode($"  {typed} "));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0000-0000-0000")]
    [InlineData("0000-0000-0000-0000-0000-0000-0000-0000-0000-0000-0000-0000-0000-0000")]
    public void AWrongCode_IsRefused_AndTheWaitingCodeStillWorks(string? wrong)
    {
        var access = new DashboardAccessHarness();
        access.Service.WriteCode(Browser);

        Assert.False(access.Service.TryUseCode(wrong));
        Assert.True(access.Service.TryUseCode(Assert.Single(access.Codes)));
    }

    [Fact]
    public void NothingIsAccepted_BeforeACodeWasWritten()
    {
        var access = new DashboardAccessHarness();

        Assert.False(access.Service.TryUseCode(""));
        Assert.False(access.Service.TryUseCode("0000-0000-0000"));
    }

    [Fact]
    public void AskingAgain_WhileACodeWaits_WritesNothingNew()
    {
        var access = new DashboardAccessHarness();
        access.Service.WriteCode(Browser);
        access.Clock.Now += TimeSpan.FromMinutes(14);

        access.Service.WriteCode(IPAddress.Parse("192.168.1.99"));

        Assert.True(access.Service.TryUseCode(Assert.Single(access.Codes)));
    }

    [Fact]
    public void ACodeRunsOut_AndANewOneCanThenBeWritten()
    {
        var access = new DashboardAccessHarness();
        access.Service.WriteCode(Browser);
        access.Clock.Now += DashboardAccess.CodeLifetime;

        Assert.Null(access.Service.CodeTimeLeft());
        Assert.False(access.Service.TryUseCode(access.Codes[0]));

        access.Service.WriteCode(Browser);

        Assert.Equal(2, access.Codes.Count);
        Assert.NotEqual(access.Codes[0], access.Codes[1]);
        Assert.False(access.Service.TryUseCode(access.Codes[0]));
        Assert.True(access.Service.TryUseCode(access.Codes[1]));
    }

    [Fact]
    public void APass_WorksForThirtyDays()
    {
        var access = new DashboardAccessHarness();
        var pass = access.Service.CreatePass();

        access.Clock.Now += DashboardAccess.PassLifetime - TimeSpan.FromSeconds(1);
        Assert.True(access.Service.IsPass(pass));

        access.Clock.Now += TimeSpan.FromSeconds(1);
        Assert.False(access.Service.IsPass(pass));
    }

    [Fact]
    public void APass_FromAnotherInstallationOrMadeUp_IsRefused()
    {
        var access = new DashboardAccessHarness();
        var pass = access.Service.CreatePass();

        Assert.False(new DashboardAccessHarness().Service.IsPass(pass));
        Assert.False(access.Service.IsPass(null));
        Assert.False(access.Service.IsPass(""));
        Assert.False(access.Service.IsPass("not a pass"));
        Assert.False(access.Service.IsPass(pass[..^2]));
        Assert.False(access.Service.IsPass(new string('A', 600)));
    }

    [Fact]
    public void TheLogLine_KeepsTheCodeReadable()
    {
        // The console logger blanks out fields and wording that look like secrets; this line must come through.
        var error = new StringWriter();
        using var provider = new RedactingConsoleLoggerProvider(new ConfigurationBuilder().Build(), new StringWriter(), error);
        using var factory = new LoggerFactory([provider]);
        var access = new DashboardAccess(new EphemeralDataProtectionProvider(), factory.CreateLogger<DashboardAccess>(), TimeProvider.System);

        access.WriteCode(Browser);

        using var line = JsonDocument.Parse(error.ToString());
        Assert.Equal("warning", line.RootElement.GetProperty("level").GetString());
        Assert.StartsWith("Dashboard access code {AccessCode} was asked for from {AskedFrom}.",
            line.RootElement.GetProperty("messageTemplate").GetString());
        var fields = line.RootElement.GetProperty("fields");
        Assert.Equal("192.168.1.25", fields.GetProperty("AskedFrom").GetString());
        Assert.Equal(15, fields.GetProperty("ValidMinutes").GetInt32());
        var code = fields.GetProperty("AccessCode").GetString();
        Assert.Matches(CodeShape(), code);
        // The command on the refusal page finds exactly this.
        Assert.Contains($"\"AccessCode\":\"{code}\"", error.ToString());
        Assert.True(access.TryUseCode(code));
    }

    [GeneratedRegex("^[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}$")]
    private static partial Regex CodeShape();
}

/// <summary>A dashboard access service with a clock the test moves and the codes it wrote to its log.</summary>
internal sealed class DashboardAccessHarness
{
    public ManualClock Clock { get; } = new();
    public List<string> Codes { get; } = [];
    public DashboardAccess Service { get; }

    public DashboardAccessHarness() =>
        Service = new DashboardAccess(new EphemeralDataProtectionProvider(), new CodeLog(Codes), Clock);

    internal sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class CodeLog(List<string> codes) : ILogger<DashboardAccess>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (state is IEnumerable<KeyValuePair<string, object?>> values &&
                values.FirstOrDefault(item => item.Key == "AccessCode").Value is string code)
                codes.Add(code);
        }
    }
}
