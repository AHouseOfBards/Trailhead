using System.Globalization;
using System.Text;
using QRCoder;

namespace Jellyfin.Plugin.Trailhead.Wizard;

/// <summary>
/// A QR code as SVG (A7: a proven library, drawn on the server). QRCoder makes the module grid; the SVG is written
/// here as one path. QRCoder's own SvgQRCode wasn't used: its net6.0 build pulls System.Drawing.Common in for colours,
/// which Jellyfin doesn't ship and which only half works off Windows.
/// </summary>
internal static class QrSvg
{
    /// <summary>The longest text drawn. A Trailhead URL is well under this; anything longer is a bug, not a QR code.</summary>
    internal const int MaxText = 512;

    internal static string Render(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0 || text.Length > MaxText)
        {
            throw new ArgumentException("The text for a QR code is empty or too long.", nameof(text));
        }

        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        var rows = data.ModuleMatrix;
        var size = rows.Count;
        var path = new StringBuilder();
        for (var y = 0; y < size; y++)
        {
            var row = rows[y];
            var x = 0;
            while (x < size)
            {
                if (!row[x])
                {
                    x++;
                    continue;
                }

                // One rectangle per run of dark modules in a row keeps the path short.
                var start = x;
                while (x < size && row[x])
                {
                    x++;
                }

                path.Append(CultureInfo.InvariantCulture, $"M{start} {y}h{x - start}v1h{start - x}z");
            }
        }

        // White behind, black on top, whatever the theme: a phone camera needs the contrast. The grid carries
        // QRCoder's quiet zone already.
        return string.Create(
            CultureInfo.InvariantCulture,
            $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {size} {size}\" shape-rendering=\"crispEdges\" role=\"img\"><rect width=\"{size}\" height=\"{size}\" fill=\"#fff\"/><path fill=\"#000\" d=\"{path}\"/></svg>");
    }
}
