using System.Globalization;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Trailhead.Wizard;
using QRCoder;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Wizard;

/// <summary>The QR code's SVG, read back module by module and matched against QRCoder's own grid.</summary>
public sealed class QrSvgTests
{
    // Paints the path's rectangles onto a grid: each is "M x y h w v1 h -w z".
    private static bool[,] Paint(string svg, out int size)
    {
        var view = Regex.Match(svg, "viewBox=\"0 0 (\\d+) (\\d+)\"");
        Assert.True(view.Success, "no viewBox");
        size = int.Parse(view.Groups[1].Value, CultureInfo.InvariantCulture);
        var grid = new bool[size, size];
        var d = Regex.Match(svg, "<path fill=\"#000\" d=\"([^\"]*)\"").Groups[1].Value;
        var runs = Regex.Matches(d, "M(\\d+) (\\d+)h(\\d+)v1h-(\\d+)z");
        Assert.NotEmpty(runs);
        Assert.Equal(d.Length, runs.Sum(r => r.Length));
        foreach (Match r in runs)
        {
            var x = int.Parse(r.Groups[1].Value, CultureInfo.InvariantCulture);
            var y = int.Parse(r.Groups[2].Value, CultureInfo.InvariantCulture);
            var w = int.Parse(r.Groups[3].Value, CultureInfo.InvariantCulture);
            Assert.Equal(w, int.Parse(r.Groups[4].Value, CultureInfo.InvariantCulture));
            for (var i = 0; i < w; i++)
            {
                Assert.False(grid[y, x + i], "a module drawn twice");
                grid[y, x + i] = true;
            }
        }

        return grid;
    }

    [Theory]
    [InlineData("https://alex.freeddns.org/.trailhead/phone/0123456789abcdef0123456789abcdef")]
    [InlineData("https://alex.freeddns.org:10443")]
    [InlineData("x")]
    public void Every_module_matches_QRCoders_grid(string text)
    {
        var svg = QrSvg.Render(text);
        var grid = Paint(svg, out var size);

        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        Assert.Equal(data.ModuleMatrix.Count, size);
        var dark = 0;
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                Assert.True(data.ModuleMatrix[y][x] == grid[y, x], $"module {x},{y}");
                dark += grid[y, x] ? 1 : 0;
            }
        }

        Assert.True(dark > size, "almost nothing was drawn");
        Assert.StartsWith("<svg xmlns=\"http://www.w3.org/2000/svg\"", svg, StringComparison.Ordinal);
        Assert.DoesNotContain("<script", svg, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Nothing_to_draw_or_too_much_is_refused()
    {
        Assert.Throws<ArgumentException>(() => QrSvg.Render(string.Empty));
        Assert.Throws<ArgumentException>(() => QrSvg.Render(new string('a', QrSvg.MaxText + 1)));
    }
}
