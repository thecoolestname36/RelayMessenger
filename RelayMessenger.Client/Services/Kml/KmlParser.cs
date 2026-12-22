using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace RelayMessenger.Client.Services.Kml;

/// <summary>
/// A KML <c>GroundOverlay</c>: an image stretched over a lat/lon box and rotated about its centre.
/// <see cref="Rotation"/> is degrees counter-clockwise (KML convention). <see cref="ImageUrl"/> is a data URL
/// (image taken from the KMZ) or an http(s) URL.
/// </summary>
public sealed record KmlGroundOverlay(string Name, double North, double South, double East, double West, double Rotation, double Opacity, string ImageUrl);

/// <summary>A parsed KML/KMZ file: its name, placemarks as a GeoJSON FeatureCollection (2D) and ground overlays.</summary>
public sealed record KmlDocument(string Name, string GeoJson, int FeatureCount, IReadOnlyList<KmlGroundOverlay> Overlays);

/// <summary>
/// Converts KML/KMZ into GeoJSON that the map's GeoJSON sources can draw. Supports Point, LineString,
/// LinearRing, Polygon (with holes) and MultiGeometry placemarks, plus line/polygon/icon colours from
/// styles (<c>Style</c>, <c>StyleMap</c> normal, <c>styleUrl</c>). Altitude, network links, ground overlays,
/// models and tours are ignored. Descriptions are reduced to plain text.
/// <c>GroundOverlay</c> images are read from the KMZ and reported separately, since GeoJSON cannot carry them. One that points at
/// a web address is left out: opening somebody's file must not tell a server of their choice that this device did.
/// </summary>
public static partial class KmlParser
{
    /// <summary>Largest KMZ/KML accepted, and largest KML inside a KMZ once decompressed (zip-bomb guard).</summary>
    public const long MaxBytes = 25L * 1024 * 1024;

    /// <summary>The most all overlay images of a KMZ may take once decompressed.</summary>
    private const long MaxImageBytes = 40L * 1024 * 1024;

    public static KmlDocument ParseFile(string fileName, Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var fallbackName = Path.GetFileNameWithoutExtension(fileName);
        var bytes = ReadLimited(stream, MaxBytes, "File is too large.");
        // KMZ is a zip ("PK"); a bare KML is XML.
        if (bytes.Length > 4 && bytes[0] == 'P' && bytes[1] == 'K')
        {
            using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
            var entry = zip.GetEntry("doc.kml")
                ?? zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(".kml", StringComparison.OrdinalIgnoreCase))
                ?? throw new FormatException("The KMZ does not contain a .kml file.");
            string kml;
            using (var kmlStream = entry.Open())
                kml = Encoding.UTF8.GetString(ReadLimited(kmlStream, MaxBytes, "The KML inside the KMZ is too large."));
            var left = MaxImageBytes;
            return ParseKml(kml, fallbackName, href =>
            {
                var image = ReadKmzImage(zip, entry.FullName, href, left);
                left -= image?.Length ?? 0;
                return image;
            });
        }
        return ParseKml(Encoding.UTF8.GetString(bytes), fallbackName);
    }

    /// <param name="resolveImage">Returns the bytes for a relative overlay image href (KMZ entries), or null.</param>
    public static KmlDocument ParseKml(string kml, string fallbackName = "Layer", Func<string, byte[]?>? resolveImage = null)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Parse(kml.TrimStart('﻿'), LoadOptions.None);
        }
        catch (XmlException ex)
        {
            throw new FormatException("Not a valid KML file: " + ex.Message, ex);
        }

        var root = doc.Root ?? throw new FormatException("Empty KML file.");
        var styles = ReadStyles(root);

        using var buffer = new MemoryStream();
        var count = 0;
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("type", "FeatureCollection");
            w.WriteStartArray("features");
            foreach (var pm in root.Descendants().Where(e => e.Name.LocalName == "Placemark"))
            {
                if (WriteFeature(w, pm, styles)) count++;
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }

        var overlays = new List<KmlGroundOverlay>();
        foreach (var go in root.Descendants().Where(e => e.Name.LocalName == "GroundOverlay"))
        {
            if (ReadOverlay(go, resolveImage) is { } overlay) overlays.Add(overlay);
        }

        // Prefer a Document/Folder name; a bare GroundOverlay/Placemark root falls back to its own name.
        var name = root.Descendants().FirstOrDefault(e => e.Name.LocalName is "Document" or "Folder" or "GroundOverlay")?.Elements()
            .FirstOrDefault(e => e.Name.LocalName == "name")?.Value.Trim();
        return new KmlDocument(string.IsNullOrWhiteSpace(name) ? fallbackName : name, Encoding.UTF8.GetString(buffer.ToArray()), count + overlays.Count, overlays);
    }

    // ---- Ground overlays ------------------------------------------------------------------------
    private static KmlGroundOverlay? ReadOverlay(XElement go, Func<string, byte[]?>? resolveImage)
    {
        static string? Text(XElement? parent, string name) => parent?.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim();
        static double? Num(string? s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

        var box = go.Elements().FirstOrDefault(e => e.Name.LocalName == "LatLonBox");
        var href = Text(go.Elements().FirstOrDefault(e => e.Name.LocalName == "Icon"), "href");
        if (box is null || string.IsNullOrEmpty(href)) return null; // gx:LatLonQuad and other forms are not supported

        if (Num(Text(box, "north")) is not { } north || Num(Text(box, "south")) is not { } south ||
            Num(Text(box, "east")) is not { } east || Num(Text(box, "west")) is not { } west) return null;
        if (north is < -90 or > 90 || south is < -90 or > 90 || north <= south || east is < -180 or > 180 || west is < -180 or > 180) return null;

        if (MimeFor(href) is not { } mime || resolveImage?.Invoke(href) is not { Length: > 0 } image) return null;
        var url = $"data:{mime};base64,{Convert.ToBase64String(image)}";

        var (_, alpha) = ParseColor(Text(go, "color"));
        var name = Text(go, "name");
        return new KmlGroundOverlay(string.IsNullOrEmpty(name) ? "Overlay" : name, north, south, east, west, Num(Text(box, "rotation")) ?? 0, alpha ?? 1, url);
    }

    private static string? MimeFor(string href) => Path.GetExtension(href.Split('?')[0]).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        _ => null,
    };

    private static byte[]? ReadKmzImage(ZipArchive zip, string kmlEntryName, string href, long maxBytes)
    {
        var path = Uri.UnescapeDataString(href).Replace('\\', '/').TrimStart('/');
        while (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
        var dir = kmlEntryName.Contains('/') ? kmlEntryName[..kmlEntryName.LastIndexOf('/')] + "/" : "";
        var entry = zip.Entries.FirstOrDefault(e => string.Equals(e.FullName, path, StringComparison.OrdinalIgnoreCase))
            ?? zip.Entries.FirstOrDefault(e => string.Equals(e.FullName, dir + path, StringComparison.OrdinalIgnoreCase));
        if (entry is null) return null;
        using var s = entry.Open();
        return ReadLimited(s, maxBytes, "The images in the KMZ are too large.");
    }

    // ---- Styles ---------------------------------------------------------------------------------
    private sealed record KmlStyle(string? Stroke, double? StrokeOpacity, double? StrokeWidth, string? Fill, double? FillOpacity, bool? FillOn, bool? OutlineOn, string? IconColor);

    private static Dictionary<string, KmlStyle> ReadStyles(XElement root)
    {
        var styles = new Dictionary<string, KmlStyle>(StringComparer.Ordinal);
        foreach (var s in root.Descendants().Where(e => e.Name.LocalName == "Style" && e.Attribute("id") is not null))
            styles[s.Attribute("id")!.Value] = ParseStyle(s);

        // StyleMap: use the "normal" pair (resolve its styleUrl, or an inline Style).
        foreach (var map in root.Descendants().Where(e => e.Name.LocalName == "StyleMap" && e.Attribute("id") is not null))
        {
            var normal = map.Elements().FirstOrDefault(p => p.Name.LocalName == "Pair" &&
                p.Elements().Any(k => k.Name.LocalName == "key" && k.Value.Trim() == "normal"));
            if (normal is null) continue;
            var inline = normal.Elements().FirstOrDefault(e => e.Name.LocalName == "Style");
            var url = normal.Elements().FirstOrDefault(e => e.Name.LocalName == "styleUrl")?.Value.Trim().TrimStart('#');
            if (inline is not null) styles[map.Attribute("id")!.Value] = ParseStyle(inline);
            else if (url is not null && styles.TryGetValue(url, out var target)) styles[map.Attribute("id")!.Value] = target;
        }
        return styles;
    }

    private static KmlStyle ParseStyle(XElement style)
    {
        XElement? Child(string name) => style.Elements().FirstOrDefault(e => e.Name.LocalName == name);
        static string? Text(XElement? parent, string name) => parent?.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim();

        var line = Child("LineStyle");
        var poly = Child("PolyStyle");
        var icon = Child("IconStyle");
        var (stroke, strokeOpacity) = ParseColor(Text(line, "color"));
        var (fill, fillOpacity) = ParseColor(Text(poly, "color"));
        var (iconColor, _) = ParseColor(Text(icon, "color"));
        double? width = double.TryParse(Text(line, "width"), NumberStyles.Float, CultureInfo.InvariantCulture, out var w) ? w : null;
        return new KmlStyle(stroke, strokeOpacity, width, fill, fillOpacity, ParseBool(Text(poly, "fill")), ParseBool(Text(poly, "outline")), iconColor);
    }

    private static bool? ParseBool(string? v) => v switch { "1" or "true" => true, "0" or "false" => false, _ => null };

    /// <summary>KML colour is aabbggrr hex; returns CSS "#rrggbb" plus opacity 0..1.</summary>
    internal static (string? Css, double? Opacity) ParseColor(string? kmlColor)
    {
        if (kmlColor is not { Length: 8 } c || !uint.TryParse(c, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _)) return (null, null);
        var a = int.Parse(c[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return ($"#{c[6..8]}{c[4..6]}{c[2..4]}".ToLowerInvariant(), Math.Round(a / 255.0, 3));
    }

    // ---- Features -------------------------------------------------------------------------------
    private static bool WriteFeature(Utf8JsonWriter w, XElement placemark, Dictionary<string, KmlStyle> styles)
    {
        var geometries = placemark.Elements().Where(e => e.Name.LocalName is "Point" or "LineString" or "LinearRing" or "Polygon" or "MultiGeometry").ToList();
        if (geometries.Count == 0) return false;

        // Build into a scratch buffer first so a placemark with no usable coordinates is dropped whole.
        using var scratch = new MemoryStream();
        bool wroteGeometry;
        using (var gw = new Utf8JsonWriter(scratch))
        {
            wroteGeometry = WriteGeometry(gw, geometries.Count == 1 ? geometries[0] : null, geometries);
        }
        if (!wroteGeometry) return false;

        w.WriteStartObject();
        w.WriteString("type", "Feature");
        w.WriteStartObject("properties");
        var name = placemark.Elements().FirstOrDefault(e => e.Name.LocalName == "name")?.Value.Trim();
        if (!string.IsNullOrEmpty(name)) w.WriteString("name", name);
        var desc = PlainText(placemark.Elements().FirstOrDefault(e => e.Name.LocalName == "description")?.Value);
        if (!string.IsNullOrEmpty(desc)) w.WriteString("description", desc);

        var style = ResolveStyle(placemark, styles);
        if (style is not null)
        {
            if (style.Stroke is not null) w.WriteString("stroke", style.Stroke);
            if (style.StrokeOpacity is { } so) w.WriteNumber("strokeOpacity", so);
            if (style.StrokeWidth is { } sw) w.WriteNumber("strokeWidth", sw);
            if (style.Fill is not null) w.WriteString("fill", style.Fill);
            if (style.FillOpacity is { } fo) w.WriteNumber("fillOpacity", fo);
            if (style.FillOn == false) w.WriteBoolean("noFill", true);
            if (style.OutlineOn == false) w.WriteBoolean("noOutline", true);
            if (style.IconColor is not null) w.WriteString("iconColor", style.IconColor);
        }
        w.WriteEndObject();
        w.WritePropertyName("geometry");
        w.WriteRawValue(scratch.ToArray());
        w.WriteEndObject();
        return true;
    }

    private static KmlStyle? ResolveStyle(XElement placemark, Dictionary<string, KmlStyle> styles)
    {
        var inline = placemark.Elements().FirstOrDefault(e => e.Name.LocalName == "Style");
        if (inline is not null) return ParseStyle(inline);
        var url = placemark.Elements().FirstOrDefault(e => e.Name.LocalName == "styleUrl")?.Value.Trim();
        return url is { Length: > 1 } && url[0] == '#' && styles.TryGetValue(url[1..], out var s) ? s : null;
    }

    /// <summary>Writes one geometry (or a GeometryCollection). Returns false when nothing usable was found.</summary>
    private static bool WriteGeometry(Utf8JsonWriter w, XElement? single, List<XElement> all)
    {
        if (single is not null && single.Name.LocalName != "MultiGeometry") return WriteSimple(w, single);

        var parts = new List<XElement>();
        foreach (var g in all) Flatten(g, parts);
        if (parts.Count == 0) return false;

        var ok = new List<byte[]>();
        foreach (var part in parts)
        {
            using var ms = new MemoryStream();
            using (var pw = new Utf8JsonWriter(ms)) { if (!WriteSimple(pw, part)) continue; }
            ok.Add(ms.ToArray());
        }
        if (ok.Count == 0) return false;
        if (ok.Count == 1) { w.WriteRawValue(ok[0]); return true; }

        w.WriteStartObject();
        w.WriteString("type", "GeometryCollection");
        w.WriteStartArray("geometries");
        foreach (var g in ok) w.WriteRawValue(g);
        w.WriteEndArray();
        w.WriteEndObject();
        return true;
    }

    private static void Flatten(XElement g, List<XElement> parts)
    {
        if (g.Name.LocalName == "MultiGeometry")
            foreach (var child in g.Elements().Where(e => e.Name.LocalName is "Point" or "LineString" or "LinearRing" or "Polygon" or "MultiGeometry"))
                Flatten(child, parts);
        else parts.Add(g);
    }

    private static bool WriteSimple(Utf8JsonWriter w, XElement g)
    {
        switch (g.Name.LocalName)
        {
            case "Point":
            {
                var pts = Coordinates(g);
                if (pts.Count == 0) return false;
                w.WriteStartObject();
                w.WriteString("type", "Point");
                w.WritePropertyName("coordinates");
                WritePosition(w, pts[0]);
                w.WriteEndObject();
                return true;
            }
            case "LineString":
            case "LinearRing":
            {
                var pts = Coordinates(g);
                if (pts.Count < 2) return false;
                w.WriteStartObject();
                w.WriteString("type", "LineString");
                w.WritePropertyName("coordinates");
                WriteRing(w, pts);
                w.WriteEndObject();
                return true;
            }
            case "Polygon":
            {
                var rings = new List<List<(double Lon, double Lat)>>();
                var outer = g.Elements().FirstOrDefault(e => e.Name.LocalName == "outerBoundaryIs");
                if (outer is not null) rings.Add(Coordinates(outer));
                rings.AddRange(g.Elements().Where(e => e.Name.LocalName == "innerBoundaryIs").Select(Coordinates));
                rings.RemoveAll(r => r.Count < 3);
                if (rings.Count == 0 || outer is null) return false;
                w.WriteStartObject();
                w.WriteString("type", "Polygon");
                w.WritePropertyName("coordinates");
                w.WriteStartArray();
                foreach (var ring in rings) WriteRing(w, ring);
                w.WriteEndArray();
                w.WriteEndObject();
                return true;
            }
            default:
                return false;
        }
    }

    private static void WritePosition(Utf8JsonWriter w, (double Lon, double Lat) p)
    {
        w.WriteStartArray();
        w.WriteNumberValue(p.Lon);
        w.WriteNumberValue(p.Lat);
        w.WriteEndArray();
    }

    private static void WriteRing(Utf8JsonWriter w, List<(double Lon, double Lat)> pts)
    {
        w.WriteStartArray();
        foreach (var p in pts) WritePosition(w, p);
        w.WriteEndArray();
    }

    /// <summary>All "lon,lat[,alt]" tuples under the first descendant &lt;coordinates&gt;; invalid tuples are skipped.</summary>
    private static List<(double Lon, double Lat)> Coordinates(XElement parent)
    {
        var result = new List<(double, double)>();
        var el = parent.Name.LocalName == "outerBoundaryIs" || parent.Name.LocalName == "innerBoundaryIs"
            ? parent.Descendants().FirstOrDefault(e => e.Name.LocalName == "coordinates")
            : parent.Elements().FirstOrDefault(e => e.Name.LocalName == "coordinates");
        if (el is null) return result;
        foreach (var tuple in el.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = tuple.Split(',');
            if (parts.Length >= 2 &&
                double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var lon) &&
                double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat) &&
                lat is >= -90 and <= 90 && lon is >= -180 and <= 180)
            {
                result.Add((lon, lat));
            }
        }
        return result;
    }

    private static string? PlainText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        var text = WebUtility.HtmlDecode(TagRegex().Replace(html, " "));
        text = WhitespaceRegex().Replace(text, " ").Trim();
        return text.Length == 0 ? null : text.Length > 600 ? text[..600] + "…" : text;
    }

    private static byte[] ReadLimited(Stream s, long max, string message)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = s.Read(buffer, 0, buffer.Length)) > 0)
        {
            ms.Write(buffer, 0, read);
            if (ms.Length > max) throw new InvalidDataException(message);
        }
        return ms.ToArray();
    }

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}
