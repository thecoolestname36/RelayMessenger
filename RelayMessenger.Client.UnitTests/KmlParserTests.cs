using System.IO.Compression;
using System.Text;
using System.Text.Json;
using RelayMessenger.Client.Services.Kml;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class KmlParserTests
{
    private const string Sample = """
        <?xml version="1.0" encoding="UTF-8"?>
        <kml xmlns="http://www.opengis.net/kml/2.2"><Document><name>Trail Map</name>
          <Style id="line"><LineStyle><color>ff0000ff</color><width>4</width></LineStyle></Style>
          <Style id="area"><PolyStyle><color>7f00ff00</color><outline>0</outline></PolyStyle></Style>
          <StyleMap id="sm"><Pair><key>normal</key><styleUrl>#line</styleUrl></Pair><Pair><key>highlight</key><styleUrl>#area</styleUrl></Pair></StyleMap>
          <Placemark><name>Camp</name><description><![CDATA[<b>Base</b> &amp; water]]></description><Point><coordinates>-122.3,47.6,12</coordinates></Point></Placemark>
          <Placemark><name>Trail</name><styleUrl>#sm</styleUrl><LineString><coordinates>-122.3,47.6,0 -122.31,47.61,0</coordinates></LineString></Placemark>
          <Placemark><name>Lake</name><styleUrl>#area</styleUrl><Polygon>
            <outerBoundaryIs><LinearRing><coordinates>0,0 0,1 1,1 0,0</coordinates></LinearRing></outerBoundaryIs>
            <innerBoundaryIs><LinearRing><coordinates>0.1,0.2 0.1,0.4 0.3,0.4 0.1,0.2</coordinates></LinearRing></innerBoundaryIs></Polygon></Placemark>
          <Placemark><name>Multi</name><MultiGeometry><Point><coordinates>1,1</coordinates></Point><Point><coordinates>2,2</coordinates></Point></MultiGeometry></Placemark>
          <Placemark><name>Broken</name><Point><coordinates>999,999</coordinates></Point></Placemark>
          <Placemark><name>NoGeometry</name></Placemark>
        </Document></kml>
        """;

    private static JsonElement Parse(out KmlDocument doc)
    {
        doc = KmlParser.ParseKml(Sample);
        return JsonDocument.Parse(doc.GeoJson).RootElement.GetProperty("features");
    }

    [Fact]
    public void ParseKml_ReadsNameAndKeepsOnlyUsablePlacemarks()
    {
        var features = Parse(out var doc);

        Assert.Equal("Trail Map", doc.Name);
        Assert.Equal(4, doc.FeatureCount);
        Assert.Equal(4, features.GetArrayLength());
    }

    [Fact]
    public void ParseKml_Point_DropsAltitudeAndStripsHtmlFromDescription()
    {
        var camp = Parse(out _)[0];

        Assert.Equal("Point", camp.GetProperty("geometry").GetProperty("type").GetString());
        var coords = camp.GetProperty("geometry").GetProperty("coordinates");
        Assert.Equal(2, coords.GetArrayLength());
        Assert.Equal(-122.3, coords[0].GetDouble());
        Assert.Equal(47.6, coords[1].GetDouble());
        Assert.Equal("Base & water", camp.GetProperty("properties").GetProperty("description").GetString());
    }

    [Fact]
    public void ParseKml_LineStyle_ResolvedThroughStyleMap_AndColourConverted()
    {
        var props = Parse(out _)[1].GetProperty("properties");

        Assert.Equal("#ff0000", props.GetProperty("stroke").GetString()); // KML aabbggrr red
        Assert.Equal(4, props.GetProperty("strokeWidth").GetDouble());
        Assert.Equal(1, props.GetProperty("strokeOpacity").GetDouble());
    }

    [Fact]
    public void ParseKml_Polygon_KeepsHoleAndPolyStyle()
    {
        var lake = Parse(out _)[2];

        Assert.Equal(2, lake.GetProperty("geometry").GetProperty("coordinates").GetArrayLength());
        var props = lake.GetProperty("properties");
        Assert.Equal("#00ff00", props.GetProperty("fill").GetString());
        Assert.InRange(props.GetProperty("fillOpacity").GetDouble(), 0.49, 0.51);
        Assert.True(props.GetProperty("noOutline").GetBoolean());
    }

    [Fact]
    public void ParseKml_MultiGeometry_BecomesGeometryCollection()
    {
        var multi = Parse(out _)[3].GetProperty("geometry");

        Assert.Equal("GeometryCollection", multi.GetProperty("type").GetString());
        Assert.Equal(2, multi.GetProperty("geometries").GetArrayLength());
    }

    [Fact]
    public void ParseFile_Kmz_ReadsDocKml()
    {
        using var zipped = new MemoryStream();
        using (var zip = new ZipArchive(zipped, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("doc.kml");
            using var w = new StreamWriter(entry.Open(), Encoding.UTF8);
            w.Write(Sample);
        }
        zipped.Position = 0;

        var doc = KmlParser.ParseFile("trail.kmz", zipped);

        Assert.Equal(4, doc.FeatureCount);
    }

    [Fact]
    public void ParseFile_KmzWithoutKml_Throws()
    {
        using var zipped = new MemoryStream();
        using (var zip = new ZipArchive(zipped, ZipArchiveMode.Create, leaveOpen: true)) zip.CreateEntry("readme.txt");
        zipped.Position = 0;

        Assert.Throws<FormatException>(() => KmlParser.ParseFile("x.kmz", zipped));
    }

    [Fact]
    public void ParseKml_NotXml_ThrowsFormatException()
        => Assert.Throws<FormatException>(() => KmlParser.ParseKml("this is not xml"));

    [Fact]
    public void ParseKml_NoDocumentName_UsesFallback()
        => Assert.Equal("My File", KmlParser.ParseKml("<kml><Placemark><Point><coordinates>1,1</coordinates></Point></Placemark></kml>", "My File").Name);

    private const string OverlayKml = """
        <kml xmlns="http://www.opengis.net/kml/2.2"><GroundOverlay><name>Topo</name><color>80ffffff</color>
          <Icon><href>files/My Map.png</href></Icon>
          <LatLonBox><north>45.03</north><south>45.02</south><east>-92.62</east><west>-92.64</west><rotation>269.8</rotation></LatLonBox>
        </GroundOverlay></kml>
        """;

    private static MemoryStream Kmz(string kml, string? imagePath, byte[]? image)
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var w = new StreamWriter(zip.CreateEntry("doc.kml").Open(), Encoding.UTF8)) w.Write(kml);
            if (imagePath is not null) using (var o = zip.CreateEntry(imagePath).Open()) o.Write(image!);
        }
        ms.Position = 0;
        return ms;
    }

    [Fact]
    public void ParseFile_Kmz_GroundOverlay_ReadsBoxRotationOpacityAndEmbedsImage()
    {
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3 };

        var doc = KmlParser.ParseFile("topo.kmz", Kmz(OverlayKml, "files/My Map.png", png));

        Assert.Equal("Topo", doc.Name);
        Assert.Equal(1, doc.FeatureCount);
        var o = Assert.Single(doc.Overlays);
        Assert.Equal((45.03, 45.02, -92.62, -92.64, 269.8), (o.North, o.South, o.East, o.West, o.Rotation));
        Assert.InRange(o.Opacity, 0.5, 0.51);
        Assert.Equal("data:image/png;base64," + Convert.ToBase64String(png), o.ImageUrl);
    }

    [Fact]
    public void ParseFile_Kmz_GroundOverlay_MissingImage_IsSkipped()
    {
        var doc = KmlParser.ParseFile("topo.kmz", Kmz(OverlayKml, null, null));

        Assert.Empty(doc.Overlays);
        Assert.Equal(0, doc.FeatureCount);
    }
}
