using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Phonemic.Controls;

/// <summary>A slim level meter: flat track, single accent fill.</summary>
public sealed class LevelMeter : Control
{
    public static readonly StyledProperty<double> ValueProperty =
        AvaloniaProperty.Register<LevelMeter, double>(nameof(Value));

    public static readonly StyledProperty<IBrush?> TrackProperty =
        AvaloniaProperty.Register<LevelMeter, IBrush?>(nameof(Track));

    public static readonly StyledProperty<IBrush?> FillProperty =
        AvaloniaProperty.Register<LevelMeter, IBrush?>(nameof(Fill));

    static LevelMeter()
    {
        AffectsRender<LevelMeter>(ValueProperty, TrackProperty, FillProperty);
    }

    public double Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public IBrush? Track
    {
        get => GetValue(TrackProperty);
        set => SetValue(TrackProperty, value);
    }

    public IBrush? Fill
    {
        get => GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        if (Bounds.Width <= 0 || Bounds.Height <= 0)
            return;

        var radius = Bounds.Height / 2;
        var track = Track ?? new SolidColorBrush(Color.Parse("#1C2634"));
        var fill = Fill ?? new SolidColorBrush(Color.Parse("#3DDC97"));

        context.DrawRectangle(track, null, new RoundedRect(new Rect(Bounds.Size), radius));

        var value = Math.Clamp(Value, 0, 1);
        if (value <= 0.001)
            return;

        var width = Math.Max(Bounds.Height, Bounds.Width * value);
        context.DrawRectangle(fill, null, new RoundedRect(new Rect(0, 0, width, Bounds.Height), radius));
    }
}
