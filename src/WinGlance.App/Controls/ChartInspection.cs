using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using WinGlance.App.ViewModels;
using WinGlance.Core;

namespace WinGlance.App.Controls;

// Shared retained crosshair and interactive hover surface. Leaving the chart for a
// contributor button keeps the surface open; unload and leaving both close it.
internal sealed class ChartInspection
{
    private readonly Canvas _owner;
    private readonly Line _vertical = new(), _horizontal = new();
    private readonly Popup _popup = new();
    private readonly StackPanel _content = new() { Spacing = 5, Width = 340 };
    private readonly Border _surface;
    private readonly ScrollViewer _scroll;
    private Windows.Foundation.Point _anchor;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _leave;
    private bool _overChart, _overSurface;
    private string? _key;
    public event Action<SpikeContributor>? Selected;
    public event Action<bool>? OpenChanged;
    public ChartInspection(Canvas owner)
    {
        _owner = owner;
        foreach (var line in new[] { _vertical, _horizontal })
        {
            line.Stroke = new SolidColorBrush(Microsoft.UI.Colors.Teal); line.StrokeThickness = 1;
            line.Opacity = .65; line.IsHitTestVisible = false; line.Visibility = Visibility.Collapsed;
            Canvas.SetZIndex(line, 90); owner.Children.Add(line);
        }
        owner.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        _scroll = new ScrollViewer { Content = _content, HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _surface = new Border { Child = _scroll, Padding = new Thickness(12), CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 28, 32, 38)),
            BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Teal), BorderThickness = new Thickness(1), RequestedTheme = ElementTheme.Dark };
        _popup.Child = _surface;
        _surface.SizeChanged += (_, _) => Position();
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_surface, "SpikeAttributionPopup");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_content, "SpikeAttributionContent");
        _leave = owner.DispatcherQueue.CreateTimer(); _leave.Interval = TimeSpan.FromMilliseconds(250); _leave.IsRepeating = false;
        _leave.Tick += (_, _) => { if (!_overChart && !_overSurface) Close(); };
        owner.PointerEntered += (_, _) => { _overChart = true; _leave.Stop(); };
        owner.PointerExited += (_, _) => { _overChart = false; _leave.Start(); };
        _surface.PointerEntered += (_, _) => { _overSurface = true; _leave.Stop(); };
        _surface.PointerExited += (_, _) => { _overSurface = false; _leave.Start(); };
        owner.Unloaded += (_, _) => Close();
    }
    public void Show(double x, double y, string key, string header, IEnumerable<SpikeAttribution?> snapshots)
    {
        if (_owner.XamlRoot is null) return;
        _vertical.X1 = _vertical.X2 = Math.Clamp(x, 0, _owner.ActualWidth); _vertical.Y1 = 0; _vertical.Y2 = _owner.ActualHeight;
        _horizontal.X1 = 0; _horizontal.X2 = _owner.ActualWidth; _horizontal.Y1 = _horizontal.Y2 = Math.Clamp(y, 0, _owner.ActualHeight);
        _vertical.Visibility = _horizontal.Visibility = Visibility.Visible;
        if (key != _key)
        {
            _key = key; _content.Children.Clear();
            var heading = new TextBlock { Text = header, FontSize = 12, TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(heading, "SpikeAttributionHeading");
            _content.Children.Add(heading);
            bool found = false;
            foreach (var snapshot in snapshots)
            {
                if (snapshot is null) continue;
                found = true;
                AddText($"{Name(snapshot.Metric)} · {snapshot.Timestamp.LocalDateTime:HH:mm:ss.fff} · 整机 {Value(snapshot.Metric, snapshot.SystemValue)}", 12);
                AddText($"采样区间 {snapshot.StartUtc.LocalDateTime:HH:mm:ss.fff}–{snapshot.EndUtc.LocalDateTime:HH:mm:ss.fff}", 10);
                if (snapshot.Metric == StatisticMetric.Gpu)
                    AddText($"引擎 {snapshot.GpuEngine ?? "不可用"}\nGPU 各应用值不可直接相加等于整机百分比。", 10);
                if (snapshot.Metric is StatisticMetric.Download or StatisticMetric.Upload or StatisticMetric.DiskRead or StatisticMetric.DiskWrite)
                    AddText("应用按进程事件归属，整机按设备统计；两者口径可能不同。", 10);
                if (snapshot.Quality != AttributionQuality.Complete)
                    AddText("覆盖提示：" + Quality(snapshot.Quality), 10);
                if (snapshot.Contributors.Count == 0) AddText("该时刻无可归属应用读数。", 11);
                foreach (var contributor in snapshot.Contributors)
                {
                    var button = new Button { Content = $"{contributor.Name}   {Value(snapshot.Metric, contributor.Value)}",
                        HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                        Padding = new Thickness(6, 3, 6, 3), FontSize = 12 };
                    if (contributor.StartUtc is { } from && contributor.EndUtc is { } to)
                        ToolTipService.SetToolTip(button, $"源区间 {from.LocalDateTime:HH:mm:ss.fff}–{to.LocalDateTime:HH:mm:ss.fff}；点击查看应用");
                    button.Click += (_, _) => { Close(); Selected?.Invoke(contributor); };
                    _content.Children.Add(button);
                }
            }
            if (!found) AddText("该指标或旧记录没有贡献者快照。", 11);
        }
        _popup.XamlRoot = _owner.XamlRoot;
        _anchor = _owner.TransformToVisual(_owner.XamlRoot.Content).TransformPoint(new Windows.Foundation.Point(x, _owner.ActualHeight));
        _scroll.MaxHeight = Math.Max(80, Math.Min(560, _owner.XamlRoot.Size.Height - 40));
        _surface.Measure(new Windows.Foundation.Size(364, double.PositiveInfinity));
        Position();
        if (!_popup.IsOpen)
        {
            OpenChanged?.Invoke(true);
            // A delayed tooltip from the control we just left can outlive PointerExited.
            // Close only tooltips in this XamlRoot, preserving other windows and flyouts.
            foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(_owner.XamlRoot))
                if (popup.Child is ToolTip tooltip) tooltip.IsOpen = false;
        }
        _popup.IsOpen = true;
    }
    private void Position()
    {
        if (_owner.XamlRoot is not { } root) return;
        double height = Math.Max(_surface.ActualHeight, _surface.DesiredSize.Height);
        _popup.HorizontalOffset = Math.Clamp(_anchor.X - 100, 0, Math.Max(0, root.Size.Width - 370));
        _popup.VerticalOffset = Math.Clamp(_anchor.Y + 4, 0, Math.Max(0, root.Size.Height - height - 8));
    }
    public void Close()
    {
        _leave.Stop();
        bool wasOpen = _popup.IsOpen;
        _popup.IsOpen = false; _key = null;
        _vertical.Visibility = _horizontal.Visibility = Visibility.Collapsed;
        if (wasOpen) OpenChanged?.Invoke(false);
    }
    private void AddText(string text, double size) => _content.Children.Add(new TextBlock { Text = text, FontSize = size,
        TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) });
    internal static string Name(StatisticMetric metric) => metric switch
    { StatisticMetric.Cpu => "CPU", StatisticMetric.Gpu => "GPU", StatisticMetric.Download => "下载", StatisticMetric.Upload => "上传", StatisticMetric.DiskRead => "磁盘读取", StatisticMetric.DiskWrite => "磁盘写入", _ => metric.ToString() };
    internal static string Value(StatisticMetric metric, double? value) => metric is StatisticMetric.Cpu or StatisticMetric.Gpu ? Display.Percent(value) : Display.Rate(value);
    private static string Quality(AttributionQuality quality) => string.Join("；", new[]
    {
        quality.HasFlag(AttributionQuality.MissingMembers) ? "部分子进程缺测" : null,
        quality.HasFlag(AttributionQuality.Discontinuity) ? "采集不连续" : null,
        quality.HasFlag(AttributionQuality.LostEvents) ? "ETW 丢事件" : null,
        quality.HasFlag(AttributionQuality.Unattributed) ? "存在未归属事件" : null,
        quality.HasFlag(AttributionQuality.DifferentWindow) ? "源区间不同，贡献为与峰值区间重叠的同帧平均值" : null,
        quality.HasFlag(AttributionQuality.Unavailable) ? "部分数据不可用" : null
    }.Where(s => s is not null));
}
