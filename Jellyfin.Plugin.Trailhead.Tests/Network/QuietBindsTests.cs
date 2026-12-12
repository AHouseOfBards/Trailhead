using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Jellyfin.Plugin.Trailhead.Network;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Network;

/// <summary>
/// No test binds a socket to anything but loopback. A bind to every address made Windows Firewall ask the person at
/// the screen about the test program, for every new build folder. Set once for the whole test assembly, before any
/// test runs; a non-loopback bind throws, which fails the test that made it.
/// </summary>
internal static class QuietBinds
{
    [ModuleInitializer]
    internal static void Install() => BindAddresses.UseLoopbackForTests(Check);

    internal static void Check(IPAddress address)
    {
        if (!IPAddress.IsLoopback(address))
        {
            throw new InvalidOperationException("A test tried to bind " + address + "; tests bind loopback only.");
        }
    }
}

public sealed class QuietBindsTests
{
    [Fact]
    public void The_guard_is_on_and_refuses_every_address()
    {
        Assert.True(BindAddresses.LoopbackOnly);
        Assert.Equal(IPAddress.Loopback, BindAddresses.Wildcard(AddressFamily.InterNetwork));
        Assert.Equal(IPAddress.IPv6Loopback, BindAddresses.Wildcard(AddressFamily.InterNetworkV6));
        Assert.Throws<InvalidOperationException>(() => BindAddresses.Seen(IPAddress.Any));
        Assert.Throws<InvalidOperationException>(() => BindAddresses.Seen(IPAddress.IPv6Any));
        Assert.Throws<InvalidOperationException>(() => BindAddresses.Seen(IPAddress.Parse("192.168.1.50")));
        Assert.Equal(IPAddress.Loopback, BindAddresses.Seen(IPAddress.Loopback));
    }

    [Fact]
    public void The_port_probe_and_the_listener_check_bind_loopback_under_test()
    {
        var port = PortHolderProbe();
        Assert.True(port > 0);
        Assert.True(Jellyfin.Plugin.Trailhead.Network.PortHolder.Check(port).Free);
    }

    private static int PortHolderProbe()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }
}
