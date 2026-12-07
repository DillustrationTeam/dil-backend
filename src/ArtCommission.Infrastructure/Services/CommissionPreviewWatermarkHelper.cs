using System.Numerics;
using SixLabors.Fonts;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing.Processing;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace ArtCommission.Infrastructure.Services;

/// <summary>
/// Đóng lớp watermark nổi bán trong suốt lên bản duyệt WIP của milestone
/// trước khi nhúng thuỷ vân DWT, giúp khách vẫn soi được nét/màu nhưng không
/// thể lấy ảnh sạch sử dụng trực tiếp trước khi thanh toán.
/// </summary>
internal static class CommissionPreviewWatermarkHelper
{
    private const string TileText = "PREVIEW · dillustration";
    private const float RotationRadians = -0.52f; // ~ -30 degrees
    private static readonly Color DarkTileColor = Color.FromRgba(36, 31, 26, 48);
    private static readonly Color LightTileColor = Color.FromRgba(255, 255, 255, 42);
    private static readonly Color HatchColor = Color.FromRgba(36, 31, 26, 36);

    public static async Task<MemoryStream> StampPreviewWatermarkAsync(
        Stream sourceStream,
        CancellationToken cancellationToken = default)
    {
        sourceStream.Position = 0;
        using var image = await Image.LoadAsync<Rgba32>(sourceStream, cancellationToken);

        var family = TryGetFontFamily();
        if (family is { } f)
        {
            DrawTiledText(image, f);
        }
        else
        {
            DrawHatch(image);
        }

        var output = new MemoryStream();
        await image.SaveAsPngAsync(output, cancellationToken);
        output.Position = 0;
        return output;
    }

    private static FontFamily? TryGetFontFamily()
    {
        foreach (var name in new[] { "DejaVu Sans", "Arial", "Segoe UI", "Liberation Sans" })
        {
            if (SystemFonts.TryGet(name, out var family))
            {
                return family;
            }
        }

        return SystemFonts.Collection.Families.Any() ? SystemFonts.Collection.Families.First() : null;
    }

    private static void DrawTiledText(Image<Rgba32> image, FontFamily family)
    {
        var size = Math.Max(14f, image.Width * 0.032f);
        var font = family.CreateFont(size, FontStyle.Bold);
        var textSize = TextMeasurer.MeasureSize(TileText, new TextOptions(font));
        var stepX = textSize.Width + size * 2.4f;
        var stepY = textSize.Height + size * 3.4f;

        var center = new Vector2(image.Width / 2f, image.Height / 2f);
        var reach = (float)Math.Sqrt(image.Width * image.Width + image.Height * image.Height);

        image.Mutate(ctx =>
        {
            ctx.SetDrawingTransform(Matrix3x2.CreateRotation(RotationRadians, center));
            var row = 0;
            for (var y = center.Y - reach; y < center.Y + reach; y += stepY, row++)
            {
                var offset = row % 2 == 0 ? 0 : stepX / 2;
                for (var x = center.X - reach - offset; x < center.X + reach; x += stepX)
                {
                    ctx.DrawText(TileText, font, LightTileColor, new PointF(x + 1f, y + 1f));
                    ctx.DrawText(TileText, font, DarkTileColor, new PointF(x, y));
                }
            }
            ctx.SetDrawingTransform(Matrix3x2.Identity);
        });
    }

    private static void DrawHatch(Image<Rgba32> image)
    {
        var spacing = Math.Max(24f, image.Width / 12f);
        image.Mutate(ctx =>
        {
            for (var x = -image.Height; x < image.Width; x += (int)spacing)
            {
                ctx.DrawLine(HatchColor, 2f, new PointF(x, image.Height), new PointF(x + image.Height, 0));
            }
        });
    }
}
