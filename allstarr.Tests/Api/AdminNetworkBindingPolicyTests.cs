using allstarr.Services.Admin;
using Microsoft.Extensions.Configuration;
using System.Net;

namespace allstarr.Tests;

public class AdminNetworkBindingPolicyTests
{
    [Fact]
    public void ShouldBindAdminAnyIp_DefaultsToFalse_WhenUnset()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>())
            .Build();

        var bindAnyIp = AdminNetworkBindingPolicy.ShouldBindAdminAnyIp(configuration);

        Assert.False(bindAnyIp);
    }

    [Fact]
    public void ShouldBindAdminAnyIp_ReturnsTrue_WhenConfigured()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Admin:BindAnyIp"] = "true"
            })
            .Build();

        var bindAnyIp = AdminNetworkBindingPolicy.ShouldBindAdminAnyIp(configuration);

        Assert.True(bindAnyIp);
    }

    [Fact]
    public void ShouldListenAdminAnyIp_ReturnsTrue_ForContainerizedHostMapping()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Admin:BindAnyIp"] = "false",
                ["Admin:Containerized"] = "true"
            })
            .Build();

        Assert.True(AdminNetworkBindingPolicy.ShouldListenAdminAnyIp(configuration));
        Assert.False(AdminNetworkBindingPolicy.ShouldBindAdminAnyIp(configuration));
    }

    [Theory]
    [InlineData("false", null, true)]
    [InlineData(null, null, true)]
    [InlineData("true", null, false)]
    [InlineData("false", "true", false)]
    public void AVersion2Layout_AnswersWithGuidance_OnlyWhileRemoteAccessIsOff(string? bindAnyIp, string? containerized, bool expected)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Storage:LegacyLayout"] = "true",
                ["Admin:BindAnyIp"] = bindAnyIp,
                ["Admin:Containerized"] = containerized
            })
            .Build();

        Assert.Equal(expected, AdminNetworkBindingPolicy.AnswersOnlyWithGuidance(configuration));
        // Either way the port answers: with guidance, or for the networks the administrator listed.
        Assert.True(AdminNetworkBindingPolicy.ShouldListenAdminAnyIp(configuration));
    }

    [Fact]
    public void OutsideAVersion2Layout_TheListenerStaysInsideTheContainerByDefault()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();

        Assert.False(AdminNetworkBindingPolicy.AnswersOnlyWithGuidance(configuration));
        Assert.False(AdminNetworkBindingPolicy.ShouldListenAdminAnyIp(configuration));
    }

    [Theory]
    [InlineData("192.168.1.25", "192.168.1.0/24")]
    [InlineData("10.20.30.40", "10.20.30.0/24")]
    [InlineData("100.101.102.103", "100.101.102.0/24")]
    [InlineData("::ffff:192.168.1.25", "192.168.1.0/24")]
    [InlineData("172.18.0.1", "172.18.0.0/16")]
    [InlineData("fd12:3456:789a:1:aaaa:bbbb:cccc:dddd", "fd12:3456:789a:1::/64")]
    [InlineData("203.0.113.9", null)]
    [InlineData("172.32.0.1", null)]
    [InlineData("2001:db8::1", null)]
    [InlineData("127.0.0.1", null)]
    public void SuggestTrustedSubnet_NamesTheNetworkAroundAPrivateAddress(string remote, string? expected)
    {
        IPNetwork[] containerNetworks = [IPNetwork.Parse("172.18.0.0/16")];

        Assert.Equal(expected, AdminNetworkBindingPolicy.SuggestTrustedSubnet(IPAddress.Parse(remote), containerNetworks));
    }

    [Fact]
    public void ParseTrustedSubnets_ReturnsOnlyValidNetworks()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Admin:TrustedSubnets"] = "192.168.1.0/24, invalid,10.0.0.0/8"
            })
            .Build();

        var subnets = AdminNetworkBindingPolicy.ParseTrustedSubnets(configuration);

        Assert.Equal(2, subnets.Count);
        Assert.Contains(subnets, n => n.ToString() == "192.168.1.0/24");
        Assert.Contains(subnets, n => n.ToString() == "10.0.0.0/8");
    }

    [Fact]
    public void ParseLinuxDefaultGateways_DecodesProcRouteLittleEndianAddress()
    {
        var routes = new[]
        {
            "Iface Destination Gateway Flags RefCnt Use Metric Mask MTU Window IRTT",
            "eth0 00000000 01D7A8C0 0003 0 0 0 00000000 0 0 0"
        };

        var gateways = AdminNetworkBindingPolicy.ParseLinuxDefaultGateways(routes);

        Assert.Contains(IPAddress.Parse("192.168.215.1"), gateways);
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("192.168.1.55", true)]
    [InlineData("10.25.1.3", false)]
    public void IsRemoteIpAllowed_HonorsLoopbackAndTrustedSubnets(string ip, bool expected)
    {
        var trusted = new List<IPNetwork>();
        Assert.True(IPNetwork.TryParse("192.168.1.0/24", out var subnet));
        trusted.Add(subnet);

        var allowed = AdminNetworkBindingPolicy.IsRemoteIpAllowed(IPAddress.Parse(ip), trusted);

        Assert.Equal(expected, allowed);
    }
}
