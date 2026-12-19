using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media;
using QRCoder;
using Point = System.Windows.Point;
using Color = System.Windows.Media.Color;

namespace SlateCast.Host.Wpf.Services;

/// <summary>
/// Generates CSPRNG 6-digit numeric room PINs and crisp vector QR codes for mobile pairing.
/// </summary>
public static class PinAndQrService
{
    public static string GeneratePin()
    {
        var value = RandomNumberGenerator.GetInt32(100000, 1000000);
        return value.ToString("D6");
    }

    public static string FormatPinSpaced(string pin) =>
        pin.Length == 6 ? $"{pin[..3]} {pin[3..]}" : pin;

    /// <summary>
    /// Renders a sharp vector DrawingImage QR code (zero bitmap blur at any DPI).
    /// </summary>
    public static DrawingImage CreateVectorQr(string payloadUrl)
    {
        using var generator = new QRCodeGenerator();
        using var qrData = generator.CreateQrCode(payloadUrl, QRCodeGenerator.ECCLevel.M);
        var matrix = qrData.ModuleMatrix;
        var count = matrix.Count;
        const double moduleSize = 4.0;
        const double quietZone = 8.0;

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            for (var row = 0; row < count; row++)
            {
                var line = matrix[row];
                for (var col = 0; col < count; col++)
                {
                    if (!line[col]) continue;
                    var x = quietZone + col * moduleSize;
                    var y = quietZone + row * moduleSize;
                    ctx.BeginFigure(new Point(x, y), true, true);
                    ctx.LineTo(new Point(x + moduleSize, y), false, false);
                    ctx.LineTo(new Point(x + moduleSize, y + moduleSize), false, false);
                    ctx.LineTo(new Point(x, y + moduleSize), false, false);
                }
            }
        }
        geometry.Freeze();

        var totalSize = quietZone * 2 + count * moduleSize;
        var bg = new GeometryDrawing(
            new SolidColorBrush(Color.FromRgb(0xE6, 0xED, 0xF5)),
            null,
            new RectangleGeometry(new Rect(0, 0, totalSize, totalSize)));
        var fg = new GeometryDrawing(
            new SolidColorBrush(Color.FromRgb(0x10, 0x15, 0x1C)),
            null,
            geometry);

        var group = new DrawingGroup();
        group.Children.Add(bg);
        group.Children.Add(fg);
        group.Freeze();

        var drawingImage = new DrawingImage(group);
        drawingImage.Freeze();
        return drawingImage;
    }
}
