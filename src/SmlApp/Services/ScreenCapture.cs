using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Forms;

namespace SmlApp.Services;

/// <summary>屏幕截图。返回 JPEG 字节流，供服务器或小程序端预览。</summary>
public static class ScreenCapture
{
    public static (byte[] data, int width, int height) CapturePrimary(int maxWidth = 1600, int quality = 70)
    {
        var screen = Screen.PrimaryScreen
                     ?? throw new InvalidOperationException("未检测到可用显示器");

        var bounds = screen.Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0)
            throw new InvalidOperationException("显示器尺寸无效");

        using var full = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(full))
        {
            graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);
        }

        var target = ScaleToWidth(full, maxWidth);
        try
        {
            return (EncodeJpeg(target, quality), target.Width, target.Height);
        }
        finally
        {
            if (!ReferenceEquals(target, full)) target.Dispose();
        }
    }

    private static Bitmap ScaleToWidth(Bitmap source, int maxWidth)
    {
        if (maxWidth <= 0 || source.Width <= maxWidth) return source;

        var ratio = (double)maxWidth / source.Width;
        var width = maxWidth;
        var height = Math.Max(1, (int)Math.Round(source.Height * ratio));

        var result = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using var graphics = Graphics.FromImage(result);
        graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
        graphics.DrawImage(source, 0, 0, width, height);
        return result;
    }

    private static byte[] EncodeJpeg(Bitmap bitmap, int quality)
    {
        var codec = ImageCodecInfo.GetImageEncoders()
            .FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);

        using var stream = new MemoryStream();

        if (codec is null)
        {
            bitmap.Save(stream, ImageFormat.Jpeg);
            return stream.ToArray();
        }

        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(Encoder.Quality, Math.Clamp(quality, 20, 100));
        bitmap.Save(stream, codec, parameters);
        return stream.ToArray();
    }
}
