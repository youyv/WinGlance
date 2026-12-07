using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using WinGlance.Core;

namespace WinGlance.App.Controls;

public sealed class Sparkline : Canvas
{
    protected override Microsoft.UI.Xaml.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => new ChartAutomationPeer(this);
    private IReadOnlyList<(DateTimeOffset Timestamp, double? Value)> _values = [];
    private DateTimeOffset _end;
    private readonly Line _baseline = new() { Opacity = 0.12, StrokeThickness = 1 };
    private readonly List<Polyline> _segments = [];
    public Brush Stroke { get; set; } = new SolidColorBrush(Microsoft.UI.Colors.Teal);
    public double FixedMaximum { get; set; }
    private readonly ChartInspection _inspection;
    private IReadOnlyDictionary<DateTimeOffset, SpikeAttribution> _attributions = new Dictionary<DateTimeOffset, SpikeAttribution>();
    public event Action<SpikeContributor>? ContributorSelected;
    public event Action<bool>? InspectionChanged;
    public Sparkline()
    {
        Children.Add(_baseline); SizeChanged += (_, _) => Draw();
        _inspection = new(this); _inspection.Selected += c => ContributorSelected?.Invoke(c);
        _inspection.OpenChanged += open => InspectionChanged?.Invoke(open);
        PointerMoved += (_, e) =>
        {
            if (_values.Count == 0 || _attributions.Count == 0 || ActualWidth < 1) return;
            var point = e.GetCurrentPoint(this).Position;
            var time = _end.AddSeconds(-60 + Math.Clamp(point.X / ActualWidth, 0, 1) * 60);
            var nearest = _values.MinBy(v => Math.Abs((v.Timestamp - time).TotalSeconds));
            if (Math.Abs((nearest.Timestamp - time).TotalSeconds) > 2.5) { _inspection.Close(); return; }
            _inspection.Show((60 - (_end - nearest.Timestamp).TotalSeconds) * ActualWidth / 60, point.Y,
                nearest.Timestamp.ToString("O"), "实时 60 秒 · 同帧贡献 Top 3", [_attributions.GetValueOrDefault(nearest.Timestamp)]);
        };
    }
    public void SetAttributions(IEnumerable<SpikeAttribution> values) => _attributions = values.ToDictionary(v => v.Timestamp);
    public void SetPoints(IEnumerable<(DateTimeOffset Timestamp, double? Value)> values, DateTimeOffset end)
    {
        if (Services.AppPaths.DisableCharts) return;
        _end = end;
        _values = values.Where(p => p.Timestamp >= end.AddSeconds(-60) && p.Timestamp <= end).TakeLast(600).ToArray();
        Draw();
    }
    private void Draw()
    {
        if (ActualWidth < 1 || ActualHeight < 1) return;
        _baseline.X2 = ActualWidth;
        _baseline.Y1 = _baseline.Y2 = ActualHeight - 1;
        _baseline.Stroke = Stroke;
        var maximum = FixedMaximum > 0 ? FixedMaximum : Math.Max(1, _values.Count == 0 ? 0 : _values.Max(v => v.Value ?? 0) * 1.1);
        var points = new List<PointCollection>();
        PointCollection? segment = null;
        for (int i = 0; i < _values.Count; i++)
        {
            if (_values[i].Value is not double value || !double.IsFinite(value)) { segment = null; continue; }
            if (i > 0 && (_values[i].Timestamp - _values[i - 1].Timestamp).TotalSeconds > 2.5) segment = null;
            if (segment is null) { segment = new PointCollection(); points.Add(segment); }
            var x = (60 - (_end - _values[i].Timestamp).TotalSeconds) * ActualWidth / 60;
            var y = 2 + (ActualHeight - 4) * (1 - Math.Clamp(value / maximum, 0, 1));
            segment.Add(new Point(x, y));
        }
        while (_segments.Count > points.Count)
        {
            Children.Remove(_segments[^1]);
            _segments.RemoveAt(_segments.Count - 1);
        }
        for (int i = 0; i < points.Count; i++)
        {
            if (i == _segments.Count)
            {
                var line = new Polyline { StrokeThickness = 1.8, StrokeLineJoin = PenLineJoin.Round };
                _segments.Add(line); Children.Add(line);
            }
            _segments[i].Stroke = Stroke;
            // Build the point collection while detached, then invalidate the retained line once.
            _segments[i].Points = points[i];
        }
    }
}
