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
    public static void Attach(FrameworkElement element)
    {
        if (element is not ScrollView scroll) return;
        // Hit-testable empty space, so a press between the cards reaches the handlers below.
        scroll.Background ??= new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        uint? pointer = null;
        var start = default(Windows.Foundation.Point);
        double startH = 0, startV = 0;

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
