using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace Hermes.Desktop.Views;

/// <summary>A vector map. The scene is static between pointer, keyboard or timeline changes.</summary>
public sealed class StarField : Control
{
    internal static readonly IBrush SkillInk = Brush("#9DA5FF");
    internal static readonly IBrush MemoryInk = Brush("#FFD083");
    private static readonly IBrush Mist = Brush("#9BA0C7");
    private static readonly IBrush Space = Brush("#090A20");
    private static readonly IBrush Glow = Brush("#263ABD");
    private static readonly IBrush Frost = Brush("#E0E2FF");
    private static readonly IBrush Ring = Brush("#5464B2");
    private static IBrush Brush(string color) => new ImmutableSolidColorBrush(Color.Parse(color));

    private StarLayout? _layout;
    private HashSet<string>? _filter;
    private double _progress = 1;
    private double _zoom = 1;
    private Vector _pan;
    private Point? _origin;
    private Vector _grab;
    private bool _dragged;
    private StarLayout.Star? _hover;
    private StarLayout.Star? _chosen;
    internal Action<string>? Picked { get; set; }
    internal double Zoom => _zoom;
    internal string? Selected => _chosen?.Node.Id;

    public StarField()
    {
        ClipToBounds = true;
        Focusable = true;
        AutomationProperties.SetName(this, "Star Map. Use arrow keys to select, plus or minus to zoom and Home to fit.");
    }

    internal void Present(StarLayout? layout)
    {
        _layout = layout;
        _filter = null;
        _chosen = _hover = null;
        _progress = 1;
        Fit();
    }

    internal void Reveal(double progress, HashSet<string>? filter)
    {
        _progress = Math.Clamp(progress, 0, 1);
        _filter = filter;
        if (_chosen != null && !Matches(_chosen)) _chosen = null;
        if (_hover != null && !Matches(_hover)) _hover = null;
        InvalidateVisual();
    }

    private bool Matches(StarLayout.Star star) => star.Time <= _progress && (_filter?.Contains(star.Node.Id) ?? true);

    internal void SelectNode(string? id, bool bringIntoView = true)
    {
        _chosen = _layout?.Stars.FirstOrDefault(s => s.Node.Id == id && Matches(s));
        if (bringIntoView && _chosen is { } star && !new Rect(Bounds.Size).Deflate(14).Contains(Project(star)))
            _pan = -(Vector)star.Location * Scale;
        InvalidateVisual();
    }

    internal void Fit()
    {
        _pan = default;
        _zoom = 1;
        InvalidateVisual();
    }

    internal void ChangeZoom(double factor, Point? at = null)
    {
        var next = Math.Clamp(_zoom * factor, .35, 5);
        var center = new Rect(Bounds.Size).Center;
        var anchor = (Vector)((at ?? center) - center);
        _pan = anchor + (_pan - anchor) * (next / _zoom);
        _zoom = next;
        InvalidateVisual();
    }

    private Point Center => new Rect(Bounds.Size).Center + _pan;
    private double Scale => Math.Max(16, Math.Min(Bounds.Width, Bounds.Height) / 2 - 30) * _zoom;
    internal Point Project(StarLayout.Star star) => Center + (Vector)star.Location * Scale;

    private StarLayout.Star? Hit(Point point) => _layout?.Stars.Where(Matches)
        .Select(s => (Star: s, Distance: ((Vector)(Project(s) - point)).Length))
        .Where(x => x.Distance < 13).OrderBy(x => x.Distance).FirstOrDefault().Star;

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        ChangeZoom(Math.Pow(1.14, e.Delta.Y), e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Focus();
        _origin = e.GetPosition(this);
        _grab = _pan;
        _dragged = false;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var point = e.GetPosition(this);
        if (_origin is { } start)
        {
            var delta = (Vector)(point - start);
            if (delta.Length > 4) _dragged = true;
            if (!_dragged) return;
            _hover = null;
            _pan = _grab + delta;
        }
        else
        {
            var next = Hit(point);
            if (next == _hover) return;
            _hover = next;
            Cursor = next == null ? Cursor.Default : new Cursor(StandardCursorType.Hand);
        }
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hover = null;
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_origin == null) return;
        var star = !_dragged ? Hit(e.GetPosition(this)) : null;
        _origin = null;
        e.Pointer.Capture(null);
        if (star != null) Picked?.Invoke(star.Node.Id);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        _origin = null;
        base.OnPointerCaptureLost(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key is Key.Add or Key.OemPlus) ChangeZoom(1.3);
        else if (e.Key is Key.Subtract or Key.OemMinus) ChangeZoom(1 / 1.3);
        else if (e.Key == Key.Home) Fit();
        else if (e.Key is Key.Left or Key.Up or Key.Down or Key.Right && _layout != null)
        {
            var stars = _layout.Stars.Where(Matches).ToArray();
            if (stars.Length == 0) return;
            var step = e.Key is Key.Left or Key.Up ? -1 : 1;
            var index = _chosen == null ? 0 : (Array.IndexOf(stars, _chosen) + step + stars.Length) % stars.Length;
            Picked?.Invoke(stars[index].Node.Id);
        }
        else return;
        e.Handled = true;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var bounds = new Rect(Bounds.Size);
        if (bounds.Width < 10 || bounds.Height < 10) return;
        context.DrawRectangle(Space, null, bounds);
        if (_layout == null) return;
        var center = Center;
        double scale = Scale;
        var active = _hover ?? _chosen;
        using var clip = context.PushClip(bounds);
        DrawOrbits(context, center, scale);
        var adjacent = new HashSet<string>();
        var normal = new Pen(Ring, .85, DashStyle.Dash);
        var bright = new Pen(Frost, 1.4);
        foreach (var link in _layout.Links)
        {
            if (link.From.Time > _progress || link.To.Time > _progress) continue;
            bool highlighted = link.From == active || link.To == active;
            if (highlighted)
            {
                adjacent.Add(link.From.Node.Id);
                adjacent.Add(link.To.Node.Id);
            }
            using var visibility = context.PushOpacity(highlighted ? .86 : active == null ? .56 : .18);
            context.DrawLine(highlighted ? bright : normal, Project(link.From), Project(link.To));
        }
        foreach (var star in _layout.Stars)
        {
            if (star.Time > _progress || star == active) continue;
            var point = Project(star);
            if (!bounds.Inflate(20).Contains(point)) continue;
            bool related = adjacent.Contains(star.Node.Id);
            double opacity = !Matches(star) ? .13 : active != null && !related ? .43 : .65 + .35 * star.Time;
            using var visibility = context.PushOpacity(opacity);
            DrawStar(context, point, star, related, false);
        }
        if (active != null) DrawStar(context, Project(active), active, true, true);
        DrawLabels(context, bounds, active, adjacent);
    }

    private void DrawOrbits(DrawingContext context, Point center, double scale)
    {
        var line = new Pen(Ring, 1);
        var axis = new Pen(Mist, 1, DashStyle.Dot);
        using (context.PushOpacity(.17))
        {
            context.DrawLine(axis, center - new Vector(scale, 0), center + new Vector(scale, 0));
            context.DrawLine(axis, center - new Vector(0, scale), center + new Vector(0, scale));
        }
        for (int i = StarLayout.Bands; i > 0; i--)
        {
            double ratio = (double)i / StarLayout.Bands;
            double radius = (.04 + .98 * ratio) * scale;
            using (context.PushOpacity(.035)) context.DrawEllipse(Glow, null, center, radius, radius);
            using (context.PushOpacity(i == StarLayout.Bands ? .59 : .34))
                context.DrawEllipse(null, line, center, radius, radius);
        }
        for (int i = 0; i < 80; i++)
        {
            double angle = Math.Tau * i / 80;
            var axisVector = new Vector(Math.Cos(angle), Math.Sin(angle));
            var edge = center + axisVector * (1.02 * scale);
            using var alpha = context.PushOpacity(i % 5 == 0 ? .8 : .36);
            context.DrawLine(line, edge, edge + axisVector * (i % 5 == 0 ? 6 : 3));
        }
        using (context.PushOpacity(.65))
        {
            context.DrawLine(new Pen(Frost, 1), center - new Vector(4, 0), center + new Vector(4, 0));
            context.DrawLine(new Pen(Frost, 1), center - new Vector(0, 4), center + new Vector(0, 4));
        }
    }

    private void DrawStar(DrawingContext context, Point point, StarLayout.Star star, bool highlighted, bool focused)
    {
        bool memory = star.Node.Kind == "memory";
        var ink = memory ? MemoryInk : SkillInk;
        var r = (memory ? 5 : 4.5 + Math.Min(5, Math.Log2(1 + Math.Max(0d, star.Node.UseCount)))) *
            Math.Clamp(Math.Sqrt(_zoom), .8, 1.55);
        if (highlighted) r += 1.2;
        using (context.PushOpacity(highlighted ? .22 : .09)) context.DrawEllipse(ink, null, point, r * 2.45, r * 2.45);
        using (context.PushOpacity(.19)) context.DrawEllipse(ink, null, point, r * 1.6, r * 1.6);
        if (memory)
        {
            using var rotation = context.PushTransform(Matrix.CreateRotation(Math.PI / 4, point));
            context.DrawRectangle(ink, null, new Rect(point.X - r * .8, point.Y - r * .8, 1.6 * r, 1.6 * r), 1.2, 1.2);
        }
        else
        {
            context.DrawEllipse(ink, null, point, r, r);
            using var shine = context.PushOpacity(.65);
            context.DrawEllipse(Brushes.White, null, point - new Vector(.2 * r, .23 * r), .47 * r, .47 * r);
        }
        if (focused || star.Node.Pinned)
            context.DrawEllipse(null, new Pen(focused ? Frost : ink, focused ? 1.25 : .85), point, r + 5, r + 5);
    }

    private void DrawLabels(DrawingContext context, Rect bounds, StarLayout.Star? active, HashSet<string> adjacent)
    {
        if (_layout == null || bounds.Width < 110) return;
        var keep = new List<Rect>();
        var face = new Typeface(Ui.Font("BodyFont"), FontStyle.Normal, FontWeight.SemiBold);
        int limit = _zoom > 1.5 ? 20 : 8;
        var visible = _layout.Stars.Where(Matches).OrderByDescending(s => active == s)
            .ThenByDescending(s => adjacent.Contains(s.Node.Id)).ThenByDescending(s => s.Node.UseCount)
            .ThenByDescending(s => s.Time);
        foreach (var star in visible)
        {
            var p = Project(star);
            if (!bounds.Contains(p) || active != null && active != star && !adjacent.Contains(star.Node.Id)) continue;
            var label = star.Node.Label;
            if (label.Length > 23) label = label[..(char.IsHighSurrogate(label[21]) ? 21 : 22)] + "…";
            var text = new FormattedText(label, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                face, star == active ? 13 : 11.5, star == active ? Brushes.White : Frost);
            double x = p.X > bounds.Center.X ? p.X - text.Width - 19 : p.X + 19;
            x = Math.Clamp(x, 6, Math.Max(6, bounds.Width - text.Width - 6));
            var rect = new Rect(x, p.Y - text.Height / 2, text.Width, text.Height);
            if (keep.Any(r => r.Intersects(rect.Inflate(6)))) continue;
            if (active != star && _layout.Stars.Any(s => s.Time <= _progress && s != star && rect.Inflate(8).Contains(Project(s)))) continue;
            if (active == star) context.DrawRectangle(Space, new Pen(Ring, 1), rect.Inflate(5), 4, 4);
            context.DrawText(text, rect.TopLeft);
            keep.Add(rect);
            if (keep.Count == limit) break;
        }
    }
}
