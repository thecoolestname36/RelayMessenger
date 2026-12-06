using System.Globalization;
using System.Text;
using QRCoder;

namespace RelayMessenger.Client.Services;

/// <summary>
/// A QR code as inline SVG (the channel share dialog). QRCoder makes the module grid (managed code, no image library);
/// the SVG is drawn here: one path of dark squares, runs in a row merged, on a white square with the standard 4-module
/// quiet zone, so phone cameras read it on a dark page too.
/// </summary>
public static class QrSvg
{
    /// <summary>Medium error correction: about 15% of the code can be damaged or glared and still read.</summary>
    public static string Render(string text, string label)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        using var data = QRCodeGenerator.GenerateQrCode(text, QRCodeGenerator.ECCLevel.M);
        var rows = data.ModuleMatrix; // includes the quiet zone
        var size = rows.Count;

        var path = new StringBuilder();
        for (var y = 0; y < size; y++)
        {
            var row = rows[y];
            for (var x = 0; x < size; x++)
            {
                if (!row[x]) continue;
                var start = x;
                while (x + 1 < size && row[x + 1]) x++;
                path.Append(CultureInfo.InvariantCulture, $"M{start} {y}h{x - start + 1}v1h-{x - start + 1}z");
            }
        }

        var title = System.Net.WebUtility.HtmlEncode(label);
        return $"""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 {size} {size}" shape-rendering="crispEdges" role="img" aria-label="{title}"><rect width="{size}" height="{size}" fill="#fff"/><path fill="#000" d="{path}"/></svg>""";
    }

    /// <summary>The module grid (quiet zone included), for tests.</summary>
    public static bool[][] Modules(string text)
    {
        using var data = QRCodeGenerator.GenerateQrCode(text, QRCodeGenerator.ECCLevel.M);
        return data.ModuleMatrix.Select(r => Enumerable.Range(0, r.Count).Select(i => r[i]).ToArray()).ToArray();
    }
}
