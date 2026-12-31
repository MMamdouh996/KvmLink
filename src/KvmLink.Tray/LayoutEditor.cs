using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace KvmLink.Tray;

/// <summary>Shows how the PCs stand on the desk; slaves can be dragged to another place. The table offers the same with the keyboard.</summary>
public sealed class LayoutEditor : Canvas
{
    private const double TileW = 112, TileH = 62, Gap = 8;
    private static readonly Brush MasterBrush = Frozen(0x1F, 0x4E, 0x9E), SlaveBrush = Frozen(0x2E, 0x7D, 0x5B), OffBrush = Frozen(0x6B, 0x70, 0x78);

    private ObservableCollection<SlaveRow>? _slaves;
    private SlaveRow? _dragged;
    private FrameworkElement? _tile;
    private Point _grab;
    private Point _origin;
    private List<ScreenLayoutModel.Spot> _spots = new();

    public event Action<SlaveRow>? Selected;

    public LayoutEditor()
    {
        ClipToBounds = true;
        Background = Brushes.Transparent;
        SizeChanged += (_, _) => Redraw();
    }

    public void Attach(ObservableCollection<SlaveRow> slaves)
    {
        _slaves = slaves;
        foreach (var s in slaves) s.PropertyChanged += (_, _) => Redraw();
        slaves.CollectionChanged += (_, e) =>
        {
            foreach (SlaveRow s in e.NewItems ?? Array.Empty<SlaveRow>()) s.PropertyChanged += (_, _) => Redraw();
            Redraw();
        };
        Redraw();
    }

    private void Redraw()
    {
        if (_slaves is null || _dragged is not null || ActualWidth == 0) return;
        Children.Clear();
        var placed = ScreenLayoutModel.Place(_slaves);
        FindOrigin(placed.Values);
        foreach (var (row, cell) in placed) AddTile(row, Position(cell));

        // Slaves whose place is taken wait in the lower left corner.
        double x = 4;
        foreach (var row in _slaves.Where(s => !placed.ContainsKey(s)))
        {
            AddTile(row, new Point(x, Math.Max(0, ActualHeight - TileH - 4)));
            x += TileW + Gap;
        }
    }

    private void FindOrigin(IReadOnlyCollection<ScreenLayoutModel.Cell> cells)
    {
        double midX = (cells.Min(c => c.X) + cells.Max(c => c.X)) / 2.0, midY = (cells.Min(c => c.Y) + cells.Max(c => c.Y)) / 2.0;
        _origin = new Point(ActualWidth / 2 - TileW / 2 - midX * (TileW + Gap), ActualHeight / 2 - TileH / 2 - midY * (TileH + Gap));
    }

    private Point Position(ScreenLayoutModel.Cell c) => new(_origin.X + c.X * (TileW + Gap), _origin.Y + c.Y * (TileH + Gap));

    private void AddTile(SlaveRow row, Point at)
    {
        bool master = row == SettingsModel.ThisPc;
        var tile = new Border
        {
            Width = TileW, Height = TileH, CornerRadius = new CornerRadius(5), Padding = new Thickness(6),
            Background = master ? MasterBrush : row.Enabled ? SlaveBrush : OffBrush,
            Cursor = master ? Cursors.Arrow : Cursors.SizeAll,
            ToolTip = master ? "This PC (the master)" : $"{row.Name}: drag to where this PC stands",
            Child = new TextBlock
            {
                Text = master ? "This PC" : row.Enabled ? row.Name : $"{row.Name} (off)",
                Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            },
        };
        MoveTile(tile, at);
        Children.Add(tile);
        if (!master) tile.MouseLeftButtonDown += (_, e) => BeginDrag(row, tile, e);
    }

    private static void MoveTile(UIElement tile, Point at) { SetLeft(tile, at.X); SetTop(tile, at.Y); }

    private void BeginDrag(SlaveRow row, Border tile, MouseButtonEventArgs e)
    {
        Selected?.Invoke(row);
        _spots = ScreenLayoutModel.FreeSpots(_slaves!, row);
        _dragged = row;
        _tile = tile;
        _grab = e.GetPosition(tile);
        foreach (var s in _spots)
        {
            var hint = new System.Windows.Shapes.Rectangle
            {
                Width = TileW, Height = TileH, RadiusX = 5, RadiusY = 5, Stroke = Brushes.Gray, StrokeThickness = 1.5,
                StrokeDashArray = new DoubleCollection { 4, 3 }, IsHitTestVisible = false,
            };
            MoveTile(hint, Position(s.Cell));
            Children.Insert(0, hint);
        }
        SetZIndex(tile, 1);
        tile.Opacity = 0.85;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_tile is null) return;
        var p = e.GetPosition(this);
        MoveTile(_tile, new Point(p.X - _grab.X, p.Y - _grab.Y));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_dragged is null || _tile is null) return;
        var at = new Point(GetLeft(_tile), GetTop(_tile));
        var nearest = _spots.Select(s => (Spot: s, Distance: (Position(s.Cell) - at).Length)).OrderBy(x => x.Distance).FirstOrDefault();
        var row = _dragged;
        _dragged = null;
        ReleaseMouseCapture();
        if (nearest.Spot.Parent is not null && nearest.Distance < TileW * 0.75) (row.Parent, row.Edge) = (nearest.Spot.Parent, nearest.Spot.Edge);
        Redraw();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _dragged = null;
        _tile = null;
        Redraw();
    }

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
