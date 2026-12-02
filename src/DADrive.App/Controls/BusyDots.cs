// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace DADrive.App.Controls;

/// <summary>
/// Shows that something is under way: a row of dots, one of them brighter, moving on a step at a time.
/// </summary>
/// <remarks>
/// In place of a progress bar that moves without end. That one is an animation: while it runs, the whole window is
/// drawn again for every frame, sixty times a second. It costs a quarter of a processor on any computer, and where
/// the desktop is drawn without a graphics card and sent over a network (a remote desktop), it makes the whole
/// session too slow to click in, for as long as the wait lasts. These dots are drawn again only when the bright one
/// moves, a few times a second, and not at all while nothing is under way.
/// </remarks>
public sealed class BusyDots : Control
{
    /// <summary>How long the bright dot stays where it is. Not shorter: each step draws the window again.</summary>
    internal static readonly TimeSpan Step = TimeSpan.FromMilliseconds(400);

    public static readonly StyledProperty<bool> IsActiveProperty = AvaloniaProperty.Register<BusyDots, bool>(nameof(IsActive));

    public static readonly StyledProperty<IBrush?> FillProperty = AvaloniaProperty.Register<BusyDots, IBrush?>(nameof(Fill));

    private const int Count = 5;
    private const double Dot = 8;
    private const double Gap = 8;

    private DispatcherTimer? _timer;
    private int _bright;

    static BusyDots()
    {
        AffectsRender<BusyDots>(FillProperty, IsActiveProperty);
    }

    /// <summary>Whether what the dots stand for is under way. They move only while it is, and while they are on screen.</summary>
    public bool IsActive
    {
        get => GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    public IBrush? Fill
    {
        get => GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    /// <summary>Whether the dots are moving now. For tests.</summary>
    internal bool IsMoving => _timer is not null;

    public override void Render(DrawingContext context)
    {
        var fill = Fill ?? Brushes.Gray;
        var top = (Bounds.Height - Dot) / 2;
        for (var i = 0; i < Count; i++)
        {
            using (context.PushOpacity(IsActive && i == _bright ? 1 : 0.25))
            {
                context.DrawEllipse(fill, null, new Rect(i * (Dot + Gap), top, Dot, Dot));
            }
        }
    }

    protected override Size MeasureOverride(Size availableSize) => new((Count * Dot) + ((Count - 1) * Gap), Dot);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        MoveOrRest();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Rest();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsActiveProperty)
        {
            MoveOrRest();
        }
    }

    private void MoveOrRest()
    {
        if (!IsActive || !this.IsAttachedToVisualTree())
        {
            Rest();

            return;
        }

        if (_timer is null)
        {
            _timer = new DispatcherTimer(Step, DispatcherPriority.Background, (_, _) => Advance());
            _timer.Start();
        }
    }

    private void Rest()
    {
        _timer?.Stop();
        _timer = null;
        _bright = 0;
    }

    private void Advance()
    {
        // Hidden with its screen while still under way: nothing to draw.
        if (!IsEffectivelyVisible)
        {
            return;
        }

        _bright = (_bright + 1) % Count;
        InvalidateVisual();
    }
}
