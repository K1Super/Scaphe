using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Scaphe;

/// <summary>
/// 托盘图标与唤起入口。窗口本身不占任务栏，托盘是隐藏后重新唤回的唯一入口，
/// 右键菜单由主窗口统一渲染，避免系统菜单与应用样式割裂。
/// </summary>
internal sealed class TrayService : IDisposable
{
    private static readonly Color IconInk = Color.FromArgb(255, 242, 242, 240);

    private readonly NotifyIcon _notifyIcon;
    private readonly Icon _icon;

    public event Action? ToggleVisibilityRequested;
    public event Action? MenuRequested;

    public TrayService()
    {
        _icon = CreateIcon();

        _notifyIcon = new NotifyIcon
        {
            Icon = _icon,
            Text = "Scaphe · UTC+8",
            Visible = true
        };

        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                ToggleVisibilityRequested?.Invoke();
            }
        };

        _notifyIcon.MouseUp += (_, e) =>
        {
            if (e.Button == MouseButtons.Right)
            {
                MenuRequested?.Invoke();
            }
        };
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _icon.Dispose();
    }

    private static Icon CreateIcon()
    {
        using var bitmap = new Bitmap(32, 32);
        using (Graphics graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.Clear(Color.Transparent);

            using var disc = new SolidBrush(Color.FromArgb(255, 12, 12, 13));
            graphics.FillEllipse(disc, 1f, 1f, 30f, 30f);

            using var ring = new Pen(IconInk, 1.7f);
            graphics.DrawEllipse(ring, 4.8f, 4.8f, 22.4f, 22.4f);

            using var hand = new Pen(IconInk, 1.7f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round
            };
            graphics.DrawLine(hand, 16f, 16f, 16f, 8.6f);
            graphics.DrawLine(hand, 16f, 16f, 21f, 18.4f);

            using var center = new SolidBrush(IconInk);
            graphics.FillEllipse(center, 14.6f, 14.6f, 2.8f, 2.8f);
        }

        IntPtr handle = bitmap.GetHicon();
        try
        {
            using Icon temporary = Icon.FromHandle(handle);
            return (Icon)temporary.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr handle);
}
