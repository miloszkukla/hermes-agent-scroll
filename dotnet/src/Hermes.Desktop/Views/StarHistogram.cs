using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Hermes.Desktop.Views;

public sealed class StarHistogram : Control
{
    private StarLayout? _layout;
    private double _progress;

    internal void Update(StarLayout? layout, double progress)
    {
        _layout = layout;
        _progress = progress;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_layout == null || _layout.Stars.Length == 0) return;
        var peak = _layout.Histogram.Max(b => b.Skills + b.Memories);
        double width = Bounds.Width / StarLayout.Buckets;
        double height = Bounds.Height / Math.Max(1, peak);
        for (int i = 0; i < StarLayout.Buckets; i++)
        {
            var bar = _layout.Histogram[i];
            using var visibility = context.PushOpacity(i < _progress * StarLayout.Buckets ? .95 : .29);
            var baseline = Bounds.Height - height * bar.Skills;
            double fill = Math.Max(1, width * .74);
            if (bar.Skills != 0)
                context.DrawRectangle(StarField.SkillInk, null, new Rect(i * width, baseline, fill, bar.Skills * height), 1, 1);
            if (bar.Memories != 0)
                context.DrawRectangle(StarField.MemoryInk, null, new Rect(i * width, baseline - bar.Memories * height, fill, bar.Memories * height), 1, 1);
        }
    }
}
