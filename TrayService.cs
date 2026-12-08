using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace Scaphe;

/// <summary>
/// 托盘图标与唤起入口。窗口本身不占任务栏，托盘是隐藏后重新唤回的唯一入口，
/// 右键菜单由主窗口统一渲染，避免系统菜单与应用样式割裂。
/// </summary>
internal sealed class TrayService : IDisposable
{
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

    /// <summary>通知区域重建后重新挂载图标；窗口隐藏时托盘是唯一入口。</summary>
    public void RestoreIcon()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Visible = true;
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _icon.Dispose();
    }

    private static Icon CreateIcon()
    {
        using Stream stream = System.Windows.Application.GetResourceStream(
            new Uri("pack://application:,,,/Assets/Scaphe.ico"))?.Stream
            ?? throw new InvalidOperationException("找不到应用图标资源");

        return new Icon(stream);
    }
}
