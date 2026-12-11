using Cshubben.Core.Shared;
using Microsoft.UI.Xaml.Media;

namespace Cshubben.Ui.ChangeMaps;

/// <summary>WinUI geometry from the layout's figures (curves and arrow heads).</summary>
static class FlowGeometry
{
    private static Windows.Foundation.Point Pt(SvgPoint p) => new(p.X, p.Y);

    public static PathGeometry From(SvgFigure figure, bool filled)
    {
        var pf = new PathFigure { StartPoint = Pt(figure.Start), IsClosed = figure.Closed, IsFilled = filled };
        foreach (var seg in figure.Segments)
        {
            if (seg.Kind == SvgSegmentKind.Cubic) pf.Segments.Add(new BezierSegment { Point1 = Pt(seg.Control1), Point2 = Pt(seg.Control2), Point3 = Pt(seg.To) });
            else pf.Segments.Add(new LineSegment { Point = Pt(seg.To) });
        }

        var geometry = new PathGeometry();
        geometry.Figures.Add(pf);
        return geometry;
    }
}
