using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Bitmap = System.Drawing.Bitmap;
using Brush = System.Windows.Media.Brush;
using Graphics = System.Drawing.Graphics;
using Size = System.Drawing.Size;

namespace Scaphe;

/// <summary>
/// 无边框窗口的透明玻璃底板：直接截取窗口背后的桌面原始像素。
/// 静止时按窗口区域取图；拖动时使用整屏快照并平移取景，避免逐帧截图拖垮 UI。
/// </summary>
internal static class GlassBackdrop
{
    private const uint WdaExcludeFromCapture = 0x11;

    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    private static readonly object CaptureGate = new();

    public static Brush? Capture(Window window) => Capture(new WindowInteropHelper(window).Handle);

    public static Brush? Capture(IntPtr handle)
    {
        lock (CaptureGate)
        {
            if (!TryGetWindowRect(handle, out Rect rect))
            {
                return null;
            }

            return CaptureArea(new Rect(rect.X, rect.Y, rect.Width, rect.Height), handle, freeze: true);
        }
    }

    /// <summary>拖动开始时截取整屏原始像素，之后只平移 Viewbox 取景。</summary>
    public static GlassMap? CaptureVirtualScreen(IntPtr handle)
    {
        lock (CaptureGate)
        {
            int left = GetSystemMetrics(SmXVirtualScreen);
            int top = GetSystemMetrics(SmYVirtualScreen);
            int width = GetSystemMetrics(SmCxVirtualScreen);
            int height = GetSystemMetrics(SmCyVirtualScreen);
            if (width <= 0 || height <= 0)
            {
                return null;
            }

            Brush? brush = CaptureArea(new Rect(left, top, width, height), handle, freeze: false);
            if (brush is not ImageBrush imageBrush || imageBrush.ImageSource is null)
            {
                return null;
            }

            if (!TryGetWindowRect(handle, out Rect windowRect))
            {
                return null;
            }

            var map = new GlassMap(imageBrush, left, top);
            map.UpdateViewbox(
                (int)Math.Round(windowRect.X),
                (int)Math.Round(windowRect.Y),
                (int)Math.Round(windowRect.Width),
                (int)Math.Round(windowRect.Height));
            return map;
        }
    }

    private static Brush? CaptureArea(Rect area, IntPtr excludeHandle, bool freeze)
    {
        int width = (int)Math.Round(area.Width);
        int height = (int)Math.Round(area.Height);
        if (width <= 0 || height <= 0)
        {
            return null;
        }

        // GPU 模式会长期排除抓屏；截屏后必须恢复原状态，不能一律清零。
        GetWindowDisplayAffinity(excludeHandle, out uint previous);
        if (!SetWindowDisplayAffinity(excludeHandle, WdaExcludeFromCapture))
        {
            return null;
        }

        DwmFlush();
        try
        {
            using Bitmap screen = CaptureScreen((int)Math.Round(area.X), (int)Math.Round(area.Y), width, height);
            ForceOpaque(screen);
            BitmapSource? source = CreateSource(screen);
            if (source is null)
            {
                return null;
            }

            var brush = new ImageBrush(source)
            {
                Stretch = Stretch.Fill,
                ViewboxUnits = BrushMappingMode.Absolute
            };

            if (freeze)
            {
                brush.Freeze();
            }

            return brush;
        }
        catch (Exception ex) when (ex is ExternalException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
        finally
        {
            SetWindowDisplayAffinity(excludeHandle, previous);
        }
    }

    public static bool TryGetWindowRect(IntPtr handle, out Rect rect)
    {
        rect = Rect.Empty;
        if (!GetWindowRect(handle, out RectNative native))
        {
            return false;
        }

        rect = new Rect(native.Left, native.Top, native.Right - native.Left, native.Bottom - native.Top);
        return true;
    }

    private static Bitmap CaptureScreen(int left, int top, int width, int height)
    {
        var bitmap = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (Graphics graphics = Graphics.FromImage(bitmap))
        {
            graphics.CopyFromScreen(left, top, 0, 0,
                new Size(width, height), System.Drawing.CopyPixelOperation.SourceCopy);
        }

        return bitmap;
    }

    private static BitmapSource? CreateSource(Bitmap bitmap)
    {
        IntPtr hBitmap = bitmap.GetHbitmap();
        try
        {
            BitmapSource source = Imaging.CreateBitmapSourceFromHBitmap(
                hBitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        finally
        {
            DeleteObject(hBitmap);
        }
    }

    private static void ForceOpaque(Bitmap bitmap)
    {
        var bounds = new System.Drawing.Rectangle(0, 0, bitmap.Width, bitmap.Height);
        System.Drawing.Imaging.BitmapData data = bitmap.LockBits(
            bounds,
            System.Drawing.Imaging.ImageLockMode.ReadWrite,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb);

        try
        {
            int length = data.Stride * bitmap.Height;
            byte[] buffer = new byte[length];
            Marshal.Copy(data.Scan0, buffer, 0, length);
            for (int index = 3; index < length; index += 4)
            {
                buffer[index] = 255;
            }

            Marshal.Copy(buffer, 0, data.Scan0, length);
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectNative
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RectNative rect);

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

    [DllImport("user32.dll")]
    private static extern bool GetWindowDisplayAffinity(IntPtr hwnd, out uint affinity);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    /// <summary>整屏玻璃快照，可按窗口位置平移取景。</summary>
    internal sealed class GlassMap
    {
        public GlassMap(ImageBrush brush, int left, int top)
        {
            Brush = brush;
            Left = left;
            Top = top;
        }

        public ImageBrush Brush { get; }

        public int Left { get; }

        public int Top { get; }

        public void UpdateViewbox(int windowLeft, int windowTop, int windowWidth, int windowHeight)
        {
            if (Brush.ImageSource is not { } image)
            {
                return;
            }

            double width = Math.Min(windowWidth, image.Width);
            double height = Math.Min(windowHeight, image.Height);
            double x = Math.Clamp(windowLeft - Left, 0, Math.Max(0, image.Width - width));
            double y = Math.Clamp(windowTop - Top, 0, Math.Max(0, image.Height - height));

            Brush.Viewbox = new Rect(x, y, width, height);
        }
    }
}
