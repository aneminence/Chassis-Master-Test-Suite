using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Chassis_Master_Test_Suite.Core;

namespace Chassis_Master_Test_Suite.Controls;

/// <summary>Arrange the original four visuals in place. Moving a pane never unloads a plot or WebView.</summary>
public sealed class DockWorkspace : Panel
{
    private const double Gap = 6;
    private const double GripOverlap = 2;
    private readonly List<DockLayout> _history = new();
    private readonly List<Thumb> _grips = new();
    private readonly Border _guide = new()
    {
        IsHitTestVisible = false, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(2),
        Visibility = Visibility.Collapsed
    };
    private readonly Border _fill = new() { Opacity = .20, CornerRadius = new CornerRadius(7) };
    private readonly Dictionary<WorkspacePanelKind, Rect> _bounds = new();
    private readonly List<Bar> _bars = new();
    private DockLayout _tree = DockLayout.Default;
    private DockLayout? _preview, _resizeStart;
    private WorkspacePanelKind? _moving;
    private Rect _highlight;
    private Point _origin;
    private Bar? _dragBar;
    private Window? _owner;
    public bool CanUndo => _history.Count != 0;
    public event Action<WorkspacePanelKind>? MaximizeRequested;
    private readonly Dictionary<WorkspacePanelKind, FrameworkElement> _panes = new();
    private sealed record Bar(Rect Bounds, bool Across, int Path, double Size, double Span, double Min, double Max);

    public void Initialize(FrameworkElement dashboard, FrameworkElement results, FrameworkElement map, FrameworkElement chart)
    {
        _panes.Add(WorkspacePanelKind.Dashboard, dashboard);
        _panes.Add(WorkspacePanelKind.TestResults, results);
        _panes.Add(WorkspacePanelKind.Map, map);
        _panes.Add(WorkspacePanelKind.Chart, chart);
        _guide.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
        _fill.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
        _guide.Child = _fill;
        for (int i = 0; i < 3; i++)
        {
            var grip = new Thumb { Focusable = true, Style = (Style)FindResource("DockSplitter") };
            grip.DragStarted += StartResize;
            grip.DragDelta += Resize;
            grip.DragCompleted += EndResize;
            grip.PreviewKeyDown += Nudge;
            _grips.Add(grip);
            Children.Add(grip);
        }
        Children.Add(_guide);
        PreviewMouseLeftButtonDown += BeginMove;
        PreviewMouseMove += Move;
        PreviewMouseLeftButtonUp += EndMove;
        LostMouseCapture += (_, _) => { if (_moving.HasValue && !IsMouseCaptured) Cancel(); };
        Unloaded += (_, _) => Cancel();
        SizeChanged += (_, _) => { if (_moving.HasValue) Cancel(); };
    }

    private void Remember(DockLayout previous)
    {
        if (previous == _tree) return;
        _history.Add(previous);
        if (_history.Count > 40) _history.RemoveAt(0);
    }

    public void SetLayout(DockLayout next)
    {
        if (!next.IsValid()) throw new ArgumentException("Invalid workspace layout.", nameof(next));
        var previous = _tree;
        _tree = next;
        Remember(previous);
        InvalidateMeasure();
    }

    public void Undo()
    {
        if (!CanUndo) return;
        _tree = _history[^1];
        _history.RemoveAt(_history.Count - 1);
        InvalidateMeasure();
    }

    private static string LayoutFile => Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "CMTS", "workspace-layout-v1.json");

    public static bool HasSavedLayout => File.Exists(LayoutFile);
    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LayoutFile)!);
        var temp = LayoutFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(_tree));
            File.Move(temp, LayoutFile, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public void Restore()
    {
        var tree = JsonSerializer.Deserialize<DockLayout>(File.ReadAllText(LayoutFile));
        if (tree?.IsValid() != true) throw new InvalidDataException();
        SetLayout(tree);
    }

    private Size? Minimum(DockLayout node)
    {
        if (node.Panel is { } key)
        {
            if (_panes[key].Visibility == Visibility.Collapsed) return null;
            return key switch
            {
                WorkspacePanelKind.Dashboard => new Size(225, 190),
                WorkspacePanelKind.TestResults => new Size(310, 214),
                WorkspacePanelKind.Map => new Size(260, 176),
                _ => new Size(335, 252)
            };
        }
        var first = Minimum(node.First!);
        var second = Minimum(node.Second!);
        if (!first.HasValue || !second.HasValue) return first ?? second;
        var a = first.Value;
        var b = second.Value;
        return node.Across ? new(a.Width + Gap + b.Width, Math.Max(a.Height, b.Height))
            : new(Math.Max(a.Width, b.Width), a.Height + Gap + b.Height);
    }

    private void Plan(DockLayout node, Rect r, Dictionary<WorkspacePanelKind, Rect> panes,
        List<Bar>? bars = null, int path = 1, int depth = 0)
    {
        if (node.Panel is { } key)
        {
            if (_panes[key].Visibility != Visibility.Collapsed) panes[key] = r;
            return;
        }
        var a = Minimum(node.First!);
        var b = Minimum(node.Second!);
        // Least significant bits are the path from the root; high bit terminates it.
        var left = path + (1 << depth);
        var right = path + (2 << depth);
        if (a == null || b == null)
        {
            if (a != null) Plan(node.First!, r, panes, bars, left, depth + 1);
            if (b != null) Plan(node.Second!, r, panes, bars, right, depth + 1);
            return;
        }
        var x = node.Across;
        var span = Math.Max(0, (x ? r.Width : r.Height) - Gap);
        var minA = x ? a.Value.Width : a.Value.Height;
        var minB = x ? b.Value.Width : b.Value.Height;
        var scale = Math.Min(1, span / (minA + minB));
        var min = minA * scale;
        var max = Math.Max(min, span - minB * scale);
        var size = Math.Clamp(Math.Round(span * node.Ratio), min, max);
        var rest = Math.Max(0, span - size);
        var divider = x ? new Rect(r.X + size, r.Y, Gap, r.Height) : new Rect(r.X, r.Y + size, r.Width, Gap);
        // Keep the pointer target 10 DIPs wide without widening the visible gutter.
        var hitArea = divider;
        hitArea.Inflate(x ? GripOverlap : 0, x ? 0 : GripOverlap);
        bars?.Add(new(hitArea, x, path, size, span, min, max));
        Plan(node.First!, x ? new Rect(r.X, r.Y, size, r.Height) : new Rect(r.X, r.Y, r.Width, size),
            panes, bars, left, depth + 1);
        Plan(node.Second!, x ? new Rect(divider.Right, r.Y, rest, r.Height) : new Rect(r.X, divider.Bottom, r.Width, rest),
            panes, bars, right, depth + 1);
    }

    private void Calculate(Size size)
    {
        _bounds.Clear();
        _bars.Clear();
        if (_panes.Count == 4) Plan(_tree, new Rect(size), _bounds, _bars);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Calculate(availableSize);
        foreach (var (key, el) in _panes)
            el.Measure(_bounds.TryGetValue(key, out var bounds) ? bounds.Size : default);
        for (int i = 0; i < _grips.Count; i++)
        {
            var grip = _grips[i];
            var bar = i < _bars.Count ? _bars[i] : null;
            grip.Visibility = bar == null ? Visibility.Collapsed : Visibility.Visible;
            if (bar == null) continue;
            grip.Tag = bar;
            grip.Cursor = bar.Across ? Cursors.SizeWE : Cursors.SizeNS;
            grip.Measure(bar.Bounds.Size);
        }
        _guide.Measure(availableSize);
        return availableSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Calculate(finalSize);
        foreach (var (key, rect) in _bounds) _panes[key].Arrange(rect);
        for (int i = 0; i < _bars.Count; i++) _grips[i].Arrange(_bars[i].Bounds);
        if (_preview != null) _guide.Arrange(_highlight);
        return finalSize;
    }

    private void StartResize(object sender, DragStartedEventArgs e)
    {
        _dragBar = (Bar)((Thumb)sender).Tag;
        _resizeStart = _tree;
    }

    private void Resize(object sender, DragDeltaEventArgs e)
    {
        if (_dragBar is not { Span: > 0 } bar || _resizeStart == null) return;
        // DragDelta is relative to the thumb's current position, including displacement at the limit.
        var current = (Bar)((Thumb)sender).Tag;
        var offset = current.Size - bar.Size + (bar.Across ? e.HorizontalChange : e.VerticalChange);
        _tree = _resizeStart.Resize(bar.Path, Math.Clamp(bar.Size + offset, bar.Min, bar.Max) / bar.Span);
        InvalidateMeasure();
    }

    private void EndResize(object sender, DragCompletedEventArgs e)
    {
        if (_resizeStart == null) return;
        if (e.Canceled) _tree = _resizeStart;
        else Remember(_resizeStart);
        _resizeStart = null;
        _dragBar = null;
        InvalidateMeasure();
    }

    private void Nudge(object sender, KeyEventArgs e)
    {
        if (sender is not Thumb { Tag: Bar { Span: > 0 } bar } thumb) return;
        if (e.Key == Key.Escape) { thumb.CancelDrag(); return; }
        var amount = (bar.Across, e.Key) switch
        {
            (true, Key.Left) or (false, Key.Up) => -16,
            (true, Key.Right) or (false, Key.Down) => 16,
            _ => 0
        };
        if (amount == 0) return;
        SetLayout(_tree.Resize(bar.Path, Math.Clamp(bar.Size + amount, bar.Min, bar.Max) / bar.Span));
        e.Handled = true;
    }

    private void BeginMove(object sender, MouseButtonEventArgs e)
    {
        var element = e.OriginalSource as DependencyObject;
        bool handle = false;
        while (element is Visual && element != this)
        {
            if (element is ButtonBase or TextBoxBase or Selector or Thumb or ScrollViewer or MenuBase) return;
            if (element is FrameworkElement { Tag: "DockHandle" }) handle = true;
            if (handle && element is FrameworkElement pane && _panes.ContainsValue(pane))
            {
                var key = _panes.First(p => p.Value == pane).Key;
                e.Handled = true;
                if (e.ClickCount == 2) { MaximizeRequested?.Invoke(key); return; }
                if (_bounds.Count < 2 || !CaptureMouse()) return;
                _origin = e.GetPosition(this);
                _moving = key;
                _owner = Window.GetWindow(this);
                if (_owner != null)
                {
                    _owner.PreviewKeyDown += CancelKey;
                    _owner.Deactivated += Deactivated;
                }
                return;
            }
            element = VisualTreeHelper.GetParent(element);
        }
    }

    private void CancelKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { e.Handled = true; Cancel(); }
    }
    private void Deactivated(object? sender, EventArgs e) => Cancel();

    private void Move(object sender, MouseEventArgs e)
    {
        if (_moving is not { } moving) return;
        if (e.LeftButton != MouseButtonState.Pressed) { Cancel(); return; }
        PreviewDock(moving, e.GetPosition(this));
    }

    private void PreviewDock(WorkspacePanelKind moving, Point p)
    {
        var diff = p - _origin;
        _preview = null;
        _guide.Visibility = Visibility.Collapsed;
        if (Math.Abs(diff.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(diff.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        if (!new Rect(RenderSize).Contains(p) || !_bounds.ContainsKey(moving)) return;

        var side = NearestEdge(p, new Rect(RenderSize), true);
        WorkspacePanelKind? target = null;
        if (side == DockSide.Center)
        {
            foreach (var (key, rect) in _bounds)
                if (rect.Contains(p)) { target = key; side = NearestEdge(p, rect, false); break; }
            if (target == null || target == moving) return;
        }
        var next = _tree.Move(moving, target, side);
        var future = new Dictionary<WorkspacePanelKind, Rect>();
        Plan(next, new Rect(RenderSize), future);
        _preview = next;
        _highlight = future[moving];
        _guide.Visibility = Visibility.Visible;
        InvalidateArrange();
    }

    private static DockSide NearestEdge(Point p, Rect r, bool outer)
    {
        var dx = outer ? 18 : Math.Max(1, r.Width * .235);
        var dy = outer ? 18 : Math.Max(1, r.Height * .235);
        var edges = new[] { (p.X - r.Left) / dx, (r.Right - p.X) / dx, (p.Y - r.Top) / dy, (r.Bottom - p.Y) / dy };
        return edges.Min() < 1 ? (DockSide)(Array.IndexOf(edges, edges.Min()) + 1) : DockSide.Center;
    }

    private void EndMove(object sender, MouseButtonEventArgs e)
    {
        if (_moving is not { } moving) return;
        PreviewDock(moving, e.GetPosition(this));
        var next = _preview;
        Cancel();
        if (next != null && new Rect(RenderSize).Contains(e.GetPosition(this))) SetLayout(next);
        e.Handled = true;
    }

    private void Cancel()
    {
        if (_owner != null)
        {
            _owner.PreviewKeyDown -= CancelKey;
            _owner.Deactivated -= Deactivated;
            _owner = null;
        }
        _moving = null;
        _preview = null;
        _guide.Visibility = Visibility.Collapsed;
        if (IsMouseCaptured) ReleaseMouseCapture();
    }
}
