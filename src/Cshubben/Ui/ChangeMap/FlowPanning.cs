using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Cshubben.Ui.ChangeMaps;

/// <summary>
/// Drag to pan a <see cref="ScrollView"/> with the mouse: the middle button anywhere, or the left button on empty space (cards and call dots
/// are buttons, which take their own left presses). The wheel scrolls, Shift+wheel scrolls sideways and Ctrl+wheel zooms, as ScrollView does.
/// </summary>
static class FlowPanning
{
    /// <summary>The smallest zoom a map opens at; smaller than this the card text stops being readable.</summary>
    private const double MinFit = 0.85;

    /// <summary>
    /// Scrolls so a part of the drawing (in unzoomed drawing units) is in the middle of the view, unless all of it is already showing: a
    /// card the reader just clicked should not jump, one picked from a list or a chip should come to them.
    /// </summary>
    public static void Reveal(ScrollView? scroll, double x, double y, double width, double height)
    {
        if (scroll is null || scroll.ViewportWidth <= 0) return;
        var zoom = scroll.ZoomFactor;
        var (left, top, right, bottom) = (x * zoom, y * zoom, (x + width) * zoom, (y + height) * zoom);
        var visible = left >= scroll.HorizontalOffset && right <= scroll.HorizontalOffset + scroll.ViewportWidth
            && top >= scroll.VerticalOffset && bottom <= scroll.VerticalOffset + scroll.ViewportHeight;
        if (visible) return;
        scroll.ScrollTo(
            Math.Max(0, (left + right) / 2 - scroll.ViewportWidth / 2),
            Math.Max(0, (top + bottom) / 2 - scroll.ViewportHeight / 2));
    }

    public static void Attach(FrameworkElement element)
    {
        if (element is not ScrollView scroll) return;
        // Hit-testable empty space, so a press between the cards reaches the handlers below.
        scroll.Background ??= new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        uint? pointer = null;
        var start = default(Windows.Foundation.Point);
        double startH = 0, startV = 0;

        // Open a large map scaled to fit (never below MinFit, never above 100 %; wider maps pan), once: after that the zoom is the reader's.
        var fitted = false;
        scroll.ExtentChanged += (_, _) =>
        {
            if (fitted || scroll.ExtentWidth <= 0 || scroll.ViewportWidth <= 0) return;
            fitted = true;
            var fit = Math.Min(scroll.ViewportWidth / scroll.ExtentWidth, scroll.ViewportHeight / scroll.ExtentHeight);
            if (fit < 1) scroll.ZoomTo((float)Math.Max(MinFit, fit), null, new ScrollingZoomOptions(ScrollingAnimationMode.Disabled));
        };

        scroll.PointerPressed += (_, e) =>
        {
            if (e.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;
            var props = e.GetCurrentPoint(scroll).Properties;
            if (!props.IsMiddleButtonPressed && !props.IsLeftButtonPressed) return;
            if (!scroll.CapturePointer(e.Pointer)) return;
            pointer = e.Pointer.PointerId;
            start = e.GetCurrentPoint(scroll).Position;
            (startH, startV) = (scroll.HorizontalOffset, scroll.VerticalOffset);
            e.Handled = true;
        };
        scroll.PointerMoved += (_, e) =>
        {
            if (pointer != e.Pointer.PointerId) return;
            var now = e.GetCurrentPoint(scroll).Position;
            scroll.ScrollTo(startH - (now.X - start.X), startV - (now.Y - start.Y), new ScrollingScrollOptions(ScrollingAnimationMode.Disabled));
            e.Handled = true;
        };
        void End(object _, PointerRoutedEventArgs e)
        {
            if (pointer != e.Pointer.PointerId) return;
            pointer = null;
            scroll.ReleasePointerCapture(e.Pointer);
        }
        scroll.PointerReleased += End;
        scroll.PointerCaptureLost += End;
        scroll.PointerCanceled += End;
    }
}
