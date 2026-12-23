using System.Net;
using System.Net.NetworkInformation;
using Jellyfin.Plugin.Trailhead.Router.Guide;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Router.Guide;

public class DhcpLeaseTests
{
    private static readonly IPAddress Here = IPAddress.Parse("192.168.1.5");

    [Theory]
    [InlineData(PrefixOrigin.Dhcp, true)]
    [InlineData(PrefixOrigin.Manual, false)]
    [InlineData(PrefixOrigin.WellKnown, null)]
    [InlineData(PrefixOrigin.Other, null)]
    public void Windows_answers_from_the_prefix_origin(PrefixOrigin origin, bool? want)
        => Assert.Equal(want, DhcpLease.IsLeased(Here, new Os(true, origin)));

    [Fact]
    public void Windows_with_the_address_not_on_this_machine_is_unknown()
        => Assert.Null(DhcpLease.IsLeased(Here, new Os(true, null)));

    [Theory]
    [InlineData("lease {\n  fixed-address 192.168.1.5;\n}")]
    [InlineData("# networkd\nADDRESS=192.168.1.5\nROUTER=192.168.1.1\n")]
    public void Linux_a_lease_file_naming_the_address_means_leased(string file)
        => Assert.True(DhcpLease.IsLeased(Here, new Os(false, null, file)));

    [Theory]
    [InlineData("ADDRESS=192.168.1.50\n")]
    [InlineData("fixed-address 10.192.168.1.5;")]
    [InlineData("")]
    public void Linux_without_a_lease_naming_this_exact_address_is_unknown_not_static(string file)
        => Assert.Null(DhcpLease.IsLeased(Here, new Os(false, null, file)));

    [Fact]
    public void Linux_with_no_lease_files_is_unknown()
        => Assert.Null(DhcpLease.IsLeased(Here, new Os(false, null)));

    [Fact]
    public void A_failing_os_read_is_unknown_not_an_exception()
        => Assert.Null(DhcpLease.IsLeased(Here, new Throwing()));

    [Fact]
    public void The_real_machine_answers_without_throwing()
    {
        // Loopback is never leased; on Windows its origin is WellKnown, elsewhere there is no lease file for it.
        var answer = DhcpLease.IsLeased(IPAddress.Loopback);
        Assert.NotEqual(true, answer);
    }

    private sealed class Os : IAddressOrigins
    {
        private readonly PrefixOrigin? _origin;
        private readonly string[] _files;

        internal Os(bool windows, PrefixOrigin? origin, params string[] files)
        {
            IsWindows = windows;
            _origin = origin;
            _files = files;
        }

        public bool IsWindows { get; }

        public PrefixOrigin? WindowsOrigin(IPAddress address) => _origin;

        public IEnumerable<string> LeaseFiles() => _files;
    }

    private sealed class Throwing : IAddressOrigins
    {
        public bool IsWindows => false;

        public PrefixOrigin? WindowsOrigin(IPAddress address) => throw new NetworkInformationException();

        public IEnumerable<string> LeaseFiles() => throw new UnauthorizedAccessException();
    }
}
