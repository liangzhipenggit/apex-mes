using Mes.Models;

namespace Mes.WinUI;

internal sealed class LabelCanvas : ScrollableControl
{
    [Flags]
    private enum Edge { Move = 0, Left = 1, Top = 2, Right = 4, Bottom = 8 }

    private const int Ruler = 30, MarginPx = 14;
    private LabelDesign _design = new();
    private LabelElement? _selected;
    private float _scale = 6;
    private bool _fit = true;
    private Point _down;
    private RectangleF _initial;
    private Edge _edge;

    internal event Action<LabelElement?>? Selected;
    internal event Action? Edited;
    internal event Action<LabelKind, PointF>? Dropped;
    internal event Action<string>? ZoomChanged;
    [System.ComponentModel.DefaultValue(true)]
    internal bool Grid { get; set; } = true;
    [System.ComponentModel.DefaultValue(false)]
    internal bool Snap { get; set; }
    internal bool Dragging { get; private set; }
    private PointF Origin => new(
        AutoScrollPosition.X + Math.Max(Ruler + MarginPx, (ClientSize.Width + Ruler - _design.Width * _scale) / 2),
        AutoScrollPosition.Y + Math.Max(Ruler + MarginPx, (ClientSize.Height + Ruler - _design.Height * _scale) / 2));

    internal LabelCanvas()
    {
        Dock = DockStyle.Fill;
        BackColor = Color.FromArgb(224, 230, 238);
        AutoScroll = AllowDrop = DoubleBuffered = ResizeRedraw = TabStop = true;
        SetStyle(ControlStyles.Selectable, true);
    }

    internal void Bind(LabelDesign design, LabelElement? selected, bool fit = false)
    {
        _design = design;
        _selected = selected;
        if (fit) _fit = true;
        UpdateScale();
    }

    internal void Zoom(float factor)
    {
        _fit = factor == 0;
        if (!_fit) _scale *= factor;
        UpdateScale();
    }

    private void UpdateScale()
    {
        if (_fit)
        {
            const int inset = Ruler + 2 * MarginPx;
            _scale = Math.Min((ClientSize.Width - inset) / _design.Width, (ClientSize.Height - inset) / _design.Height);
        }
        _scale = Math.Clamp(_scale, 0.5f, 40);
        var size = Size.Round(new SizeF(_design.Width * _scale, _design.Height * _scale));
        AutoScrollMinSize = new Size(size.Width + Ruler + 2 * MarginPx, size.Height + Ruler + 2 * MarginPx);
        ZoomChanged?.Invoke($"{_scale * 25.4f / DeviceDpi:P0}");
        Invalidate();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (_fit && _design != null) UpdateScale();
    }

    protected override void OnScroll(ScrollEventArgs se)
    {
        base.OnScroll(se);
        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (ModifierKeys.HasFlag(Keys.Control)) Zoom(e.Delta > 0 ? 1.2f : 1 / 1.2f);
        else base.OnMouseWheel(e);
        Invalidate();
    }

    private RectangleF Box(LabelElement item) => new(item.X * _scale, item.Y * _scale,
        Math.Max(1, item.Width * _scale), Math.Max(1, item.Height * _scale));

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        var origin = Origin;
        var state = g.Save();
        g.TranslateTransform(origin.X, origin.Y);
        float width = _design.Width * _scale, height = _design.Height * _scale;
        g.FillRectangle(Brushes.Silver, 3, 3, width, height);
        g.FillRectangle(Brushes.White, 0, 0, width, height);
        if (Grid)
        {
            using var grid = new Pen(Color.FromArgb(232, 239, 247));
            int step = _scale < 5 ? 5 : 1;
            for (int i = step; i < _design.Width; i += step) g.DrawLine(grid, i * _scale, 0, i * _scale, height);
            for (int i = step; i < _design.Height; i += step) g.DrawLine(grid, 0, i * _scale, width, i * _scale);
        }

        var values = _design.Defaults(sample: true);
        foreach (var item in _design.Elements)
        {
            var box = Box(item);
            if (!g.IsVisible(box)) continue;
            try
            {
                LabelRenderer.DrawElement(g, item, values, _scale);
            }
            catch (Exception)
            {
                // 草稿可以暂时缺少字段、图片或条码内容，不能阻止其他元素的编辑。
                g.FillRectangle(Brushes.MistyRose, box);
                g.DrawRectangle(Pens.IndianRed, box);
                g.DrawString("待修正", Font, Brushes.Firebrick, box);
            }
        }
        if (_selected != null)
        {
            using var pen = new Pen(UiTheme.Primary, 1.5f);
            g.DrawRectangle(pen, Box(_selected));
            foreach (var (_, handle) in Handles(_selected))
            {
                g.FillRectangle(Brushes.White, handle);
                g.DrawRectangle(pen, handle);
            }
        }
        g.Restore(state);
        DrawRulers(g, origin);
    }

    private void DrawRulers(Graphics g, PointF origin)
    {
        g.FillRectangle(Brushes.WhiteSmoke, 0, 0, ClientSize.Width, Ruler);
        g.FillRectangle(Brushes.WhiteSmoke, 0, 0, Ruler, ClientSize.Height);
        using var font = new Font(Font.FontFamily, 11, GraphicsUnit.Pixel);
        int interval = _scale >= 4 ? 10 : _scale >= 1.6f ? 20 : 50;
        for (int i = 0; i <= Math.Max(_design.Width, _design.Height); i += _scale >= 4 ? 1 : 5)
        {
            int tick = i % interval == 0 ? 10 : i % 5 == 0 ? 6 : 3;
            float x = origin.X + i * _scale, y = origin.Y + i * _scale;
            if (i <= _design.Width && x >= Ruler)
            {
                g.DrawLine(Pens.SlateGray, x, Ruler - tick, x, Ruler);
                if (tick == 10) g.DrawString(i.ToString(), font, Brushes.SlateGray, x - 4, 3);
            }
            if (i <= _design.Height && y >= Ruler)
            {
                g.DrawLine(Pens.SlateGray, Ruler - tick, y, Ruler, y);
                if (tick == 10) g.DrawString(i.ToString(), font, Brushes.SlateGray, 0, y - 7);
            }
        }
        g.FillRectangle(Brushes.Gainsboro, 0, 0, Ruler, Ruler);
        g.DrawString("mm", font, Brushes.DimGray, 2, 7);
    }

    private IEnumerable<(Edge Edge, RectangleF Rect)> Handles(LabelElement item)
    {
        var b = Box(item);
        foreach (var x in new[] { Edge.Left, Edge.Right, Edge.Move })
        foreach (var y in new[] { Edge.Top, Edge.Bottom, Edge.Move })
        {
            if (x == Edge.Move && (b.Width < 20 || y == Edge.Move) || y == Edge.Move && b.Height < 20) continue;
            float cx = x == Edge.Left ? b.Left : x == Edge.Right ? b.Right : b.Left + b.Width / 2;
            float cy = y == Edge.Top ? b.Top : y == Edge.Bottom ? b.Bottom : b.Top + b.Height / 2;
            yield return (x | y, new RectangleF(cx - 3.5f, cy - 3.5f, 7, 7));
        }
    }

    private (LabelElement? Item, Edge Edge) HitTest(Point point)
    {
        if (point.X < Ruler || point.Y < Ruler) return default;
        var p = new PointF(point.X - Origin.X, point.Y - Origin.Y);
        if (_selected != null)
            foreach (var (edge, handle) in Handles(_selected))
                if (handle.Contains(p)) return (_selected, edge);
        for (int i = _design.Elements.Count - 1; i >= 0; i--)
        {
            var item = _design.Elements[i];
            var box = Box(item);
            if (item.Kind == LabelKind.Rectangle && RectangleF.Inflate(box, -4, -4).Contains(p)) continue;
            if (RectangleF.Inflate(box, 2, 2).Contains(p)) return (item, Edge.Move);
        }
        return default;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left || !Focus()) return;
        (_selected, _edge) = HitTest(e.Location);
        Selected?.Invoke(_selected);
        if (_selected == null) return;
        _down = e.Location;
        _initial = new RectangleF(_selected.X, _selected.Y, _selected.Width, _selected.Height);
        Dragging = Capture = true;
    }

    private float Round(float mm) => MathF.Round(mm, Snap ? 0 : 1);

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!Dragging || _selected == null)
        {
            var (item, edge) = HitTest(e.Location);
            Cursor = edge switch
            {
                Edge.Move => item == null ? Cursors.Default : Cursors.SizeAll,
                Edge.Top or Edge.Bottom => Cursors.SizeNS,
                Edge.Left or Edge.Right => Cursors.SizeWE,
                (Edge.Left | Edge.Top) or (Edge.Right | Edge.Bottom) => Cursors.SizeNWSE,
                _ => Cursors.SizeNESW
            };
            return;
        }
        float dx = (e.X - _down.X) / _scale, dy = (e.Y - _down.Y) / _scale;
        (float Start, float Size) Axis(float start, float size, float delta, float limit, Edge near, Edge far)
        {
            if (delta == 0 || (_edge != Edge.Move && (_edge & (near | far)) == 0)) return (start, size);
            float end = start + size;
            if (_edge == Edge.Move) return (Math.Clamp(Round(start + delta), 0, Math.Max(0, limit - size)), size);
            if (_edge.HasFlag(near)) start = Math.Clamp(Round(start + delta), 0, Math.Max(0, end - 0.1f));
            if (_edge.HasFlag(far)) end = Math.Clamp(Round(end + delta), start + 0.1f, Math.Max(limit, start + 0.1f));
            return (start, MathF.Round(end - start, 3));
        }
        (_selected.X, _selected.Width) = Axis(_initial.Left, _initial.Width, dx, _design.Width, Edge.Left, Edge.Right);
        (_selected.Y, _selected.Height) = Axis(_initial.Top, _initial.Height, dy, _design.Height, Edge.Top, Edge.Bottom);
        Invalidate();
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (Capture || !Dragging) return;
        Dragging = false;
        if (_selected is { } item && _initial != new RectangleF(item.X, item.Y, item.Width, item.Height))
            Edited?.Invoke();
    }

    private static bool GetKind(IDataObject? data, out LabelKind kind)
    {
        kind = default;
        return data != null && data.TryGetData<string>(DataFormats.UnicodeText, true, out var text)
            && Enum.TryParse(text, out kind) && Enum.IsDefined(kind);
    }

    protected override void OnDragEnter(DragEventArgs e)
    {
        base.OnDragEnter(e);
        if (GetKind(e.Data, out _)) e.Effect = DragDropEffects.Copy;
    }

    protected override void OnDragDrop(DragEventArgs e)
    {
        base.OnDragDrop(e);
        if (!GetKind(e.Data, out var kind)) return;
        var p = PointToClient(new Point(e.X, e.Y));
        Dropped?.Invoke(kind, new PointF(Round((p.X - Origin.X) / _scale), Round((p.Y - Origin.Y) / _scale)));
    }
}
