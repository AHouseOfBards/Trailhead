using System.Security.Cryptography.X509Certificates;
using Jellyfin.Plugin.Trailhead.Acme;
using Jellyfin.Plugin.Trailhead.Edge;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Edge;

/// <summary>The slot keeps the served certificate when the same one is loaded again, and disposes the extra copy.</summary>
public sealed class CertificateSlotTests
{
    [Fact]
    public void Loading_the_same_certificate_again_keeps_the_served_copy_and_disposes_the_new_one()
    {
        var stored = EdgeCerts.Make();
        var again = new StoredCertificate(
            new X509Certificate2(stored.Leaf),
            stored.Chain);
        var slot = new CertificateSlot();
        Assert.True(slot.Swap(ServingCertificate.From(stored)));
        var served = slot.Current;

        Assert.False(slot.Swap(ServingCertificate.From(again)));

        Assert.Same(served, slot.Current);
        Assert.NotEqual(IntPtr.Zero, served!.Leaf.Handle);
        Assert.Equal(IntPtr.Zero, again.Leaf.Handle);
        served.Leaf.Dispose();
    }
}
