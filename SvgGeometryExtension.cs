using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Media;
using System.Xml;
using System.Xml.Linq;

namespace OpenReplay;

[MarkupExtensionReturnType(typeof(Geometry))]
public sealed class SvgGeometryExtension : MarkupExtension
{
    public string Source { get; set; } = string.Empty;

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        if (string.IsNullOrWhiteSpace(Source))
            throw new InvalidOperationException("An SVG resource path is required.");

        var source = Source.Replace('\\', '/').TrimStart('/');
        var uri = new Uri($"pack://application:,,,/{source}", UriKind.Absolute);
        var resource = System.Windows.Application.GetResourceStream(uri)
            ?? throw new InvalidOperationException($"Could not load SVG resource '{Source}'.");

        using var stream = resource.Stream;
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null
        });

        var document = XDocument.Load(reader, LoadOptions.None);
        var root = document.Root
            ?? throw new InvalidOperationException($"SVG resource '{Source}' has no root element.");
        var geometry = new GeometryGroup();

        foreach (var element in root.Descendants())
        {
            var item = element.Name.LocalName switch
            {
                "path" => ParsePath(element),
                "line" => ParseLine(element),
                "circle" => ParseCircle(element),
                "ellipse" => ParseEllipse(element),
                "rect" => ParseRectangle(element),
                "polyline" => ParsePoints(element, close: false),
                "polygon" => ParsePoints(element, close: true),
                _ => null
            };

            if (item is not null)
                geometry.Children.Add(item);
        }

        if (geometry.Children.Count == 0)
            throw new InvalidOperationException($"SVG resource '{Source}' contains no supported vector shapes.");

        geometry.Freeze();
        return geometry;
    }

    private static Geometry? ParsePath(XElement element)
    {
        var data = (string?)element.Attribute("d");
        return string.IsNullOrWhiteSpace(data) ? null : Geometry.Parse(data);
    }

    private static Geometry ParseLine(XElement element)
    {
        var x1 = Number(element, "x1");
        var y1 = Number(element, "y1");
        var x2 = Number(element, "x2");
        var y2 = Number(element, "y2");
        return Geometry.Parse($"M {Format(x1)} {Format(y1)} L {Format(x2)} {Format(y2)}");
    }

    private static Geometry ParseCircle(XElement element)
    {
        var center = new System.Windows.Point(Number(element, "cx"), Number(element, "cy"));
        var radius = Number(element, "r");
        return new EllipseGeometry(center, radius, radius);
    }

    private static Geometry ParseEllipse(XElement element)
    {
        var center = new System.Windows.Point(Number(element, "cx"), Number(element, "cy"));
        return new EllipseGeometry(center, Number(element, "rx"), Number(element, "ry"));
    }

    private static Geometry ParseRectangle(XElement element)
    {
        var rect = new Rect(
            Number(element, "x"),
            Number(element, "y"),
            Number(element, "width"),
            Number(element, "height"));
        return new RectangleGeometry(
            rect,
            Number(element, "rx", fallback: 0),
            Number(element, "ry", fallback: 0));
    }

    private static Geometry? ParsePoints(XElement element, bool close)
    {
        var points = (string?)element.Attribute("points");
        if (string.IsNullOrWhiteSpace(points))
            return null;

        var values = Regex.Matches(points, @"[-+]?(?:\d*\.?\d+)(?:[eE][-+]?\d+)?")
            .Select(match => double.Parse(match.Value, CultureInfo.InvariantCulture))
            .ToArray();
        if (values.Length < 4 || values.Length % 2 != 0)
            return null;

        var path = $"M {Format(values[0])} {Format(values[1])}";
        for (var index = 2; index < values.Length; index += 2)
            path += $" L {Format(values[index])} {Format(values[index + 1])}";
        if (close)
            path += " Z";

        return Geometry.Parse(path);
    }

    private static double Number(XElement element, string name, double fallback = 0)
    {
        var value = (string?)element.Attribute(name);
        return string.IsNullOrWhiteSpace(value)
            ? fallback
            : double.Parse(value, CultureInfo.InvariantCulture);
    }

    private static string Format(double value) => value.ToString("R", CultureInfo.InvariantCulture);
}
