using System.Drawing;
using System.Drawing.Imaging;
using System.Threading;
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

        // 4K 屏下 Bitmap 分配 + DrawImage + JPEG 编码合计可达数百毫秒，
        // 且顺序敏感（可能触发显卡驱动内部锁）。放在独立线程执行，
        // 不占用指令处理线程与 UI 线程，避免「截屏一次，整机卡一下」。
        byte[]? data = null;
        var width = 0;
        var height = 0;
        Exception? failure = null;

        var worker = new Thread(() =>
        {
            try
            {
                using var full = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
                using (var graphics = Graphics.FromImage(full))
                {
                    graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);
                }

                var target = ScaleToWidth(full, maxWidth);
                try
                {
                    data = EncodeJpeg(target, quality);
                    width = target.Width;
                    height = target.Height;
                }
                finally
                {
                    if (!ReferenceEquals(target, full)) target.Dispose();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        })
        {
            IsBackground = true,
            Name = "SmlApp.ScreenCapture",
        };

        worker.SetApartmentState(ApartmentState.STA); // GDI+ / CopyFromScreen 需要 STA
        worker.Start();

        // 上限 15 秒：远程桌面断连、显卡驱动挂起时 CopyFromScreen 可能长时间不返回，
        // 没有上限就会让这次指令永远悬挂，后续心跳与指令全部排队（表现为卡死）。
        if (!worker.Join(TimeSpan.FromSeconds(15)))
            throw new TimeoutException("截屏超时（15 秒），屏幕采集未响应");

        if (failure is not null)
            throw new InvalidOperationException("截屏失败：" + failure.Message, failure);

        if (data is null)
            throw new InvalidOperationException("截屏未产生图像数据");

        return (data, width, height);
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
