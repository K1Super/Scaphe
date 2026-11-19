using System.Windows;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;

namespace Scaphe;

/// <summary>
/// 秒刻度带：60 根离散刻度构成一把分钟尺，已走过的刻度保持高亮，
/// 尺头标记当前秒内进度。
/// </summary>
public sealed class SecondScale : FrameworkElement
{
    private const int TickCount = 60;

    private static readonly Brush PendingBrush = CreateBrush(0.10);
    private static readonly Brush PendingMajorBrush = CreateBrush(0.20);
    private static readonly Brush ElapsedBrush = CreateBrush(0.55);
    private static readonly Brush ElapsedBaseBrush = CreateBrush(0.70);
    private static readonly Brush HeadBrush = CreateBrush(1.0);
    private static readonly Brush BaseBrush = CreateBrush(0.08);

    public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        nameof(Progress), typeof(double), typeof(SecondScale),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>当前分钟进度，取值 0–1。</summary>
    public double Progress
    {
        get => (double)GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth;
        double height = ActualHeight;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        double step = width / TickCount;
        double position = Math.Clamp(Progress, 0, 1) * TickCount;
        double rulerHeight = height - 1;
        double headX = Math.Clamp(position * step, 0, Math.Max(0, width - 1));

        dc.DrawRectangle(BaseBrush, null, new Rect(0, height - 1, width, 1));
        dc.DrawRectangle(ElapsedBaseBrush, null, new Rect(0, height - 1, headX, 1));

        for (int i = 0; i < TickCount; i++)
        {
            double tickHeight = i % 15 == 0 ? rulerHeight
                : i % 5 == 0 ? Math.Round(rulerHeight * 0.62)
                : Math.Round(rulerHeight * 0.34);

            Brush brush = i <= position
                ? ElapsedBrush
                : i % 15 == 0 ? PendingMajorBrush : PendingBrush;

            double x = Math.Round(i * step);
            dc.DrawRectangle(brush, null, new Rect(x, height - 1 - tickHeight, 1, tickHeight));
        }

        dc.DrawRectangle(HeadBrush, null, new Rect(headX, 0, 1, height));
        dc.DrawRectangle(HeadBrush, null, new Rect(headX - 1, 0, 3, 2));
    }

    private static Brush CreateBrush(double opacity)
    {
        var brush = new SolidColorBrush(Color.FromArgb((byte)Math.Round(opacity * 255), 255, 255, 255));
        brush.Freeze();
        return brush;
    }
}
