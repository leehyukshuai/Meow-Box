using System.Collections.Generic;
using Microsoft.UI.Xaml.Media;
using MeowBox.Core.Models;
using Windows.Foundation;

namespace MeowBox.Controller.Services;

internal sealed class TouchpadPreviewCoordinateSpace
{
    public const double FixedStageWidthDip = 360d;
    public const double FixedStageHeightDip = 234d;
    private const double StageStrokeInset = 1d;
    private const double EdgeOverlayWidthRatio = 0.068d;
    private const double MinEdgeOverlayWidth = 24d;
    private const double PadCornerRadiusDip = 12d;

    private readonly double _surfaceWidth;
    private readonly double _surfaceHeight;

    private TouchpadPreviewCoordinateSpace(
        double surfaceWidth,
        double surfaceHeight,
        double padLeft,
        double padTop,
        double padWidth,
        double padHeight)
    {
        _surfaceWidth = surfaceWidth;
        _surfaceHeight = surfaceHeight;
        PadLeft = padLeft;
        PadTop = padTop;
        PadWidth = padWidth;
        PadHeight = padHeight;
        PadCornerRadius = Math.Clamp(PadCornerRadiusDip, 8d, Math.Min(padWidth, padHeight) * 0.2d);
    }

    public double PadLeft { get; }

    public double PadTop { get; }

    public double PadWidth { get; }

    public double PadHeight { get; }

    public double PadCornerRadius { get; }

    public double EdgeOverlayWidth => Math.Max(MinEdgeOverlayWidth, PadWidth * EdgeOverlayWidthRatio);

    public static TouchpadPreviewCoordinateSpace? Create(
        double layoutWidth,
        double layoutHeight,
        int surfaceWidth,
        int surfaceHeight)
    {
        var usableWidth = layoutWidth - (StageStrokeInset * 2d);
        var usableHeight = layoutHeight - (StageStrokeInset * 2d);
        if (usableWidth <= 0 || usableHeight <= 0)
        {
            return null;
        }

        var safeSurfaceWidth = Math.Max(1d, surfaceWidth);
        var safeSurfaceHeight = Math.Max(1d, surfaceHeight);
        var targetAspect = safeSurfaceWidth / safeSurfaceHeight;
        var padWidth = Math.Min(usableWidth, usableHeight * targetAspect);
        var padHeight = padWidth / targetAspect;
        var padLeft = StageStrokeInset + Math.Max(0d, (usableWidth - padWidth) / 2d);
        var padTop = StageStrokeInset + Math.Max(0d, (usableHeight - padHeight) / 2d);

        return new TouchpadPreviewCoordinateSpace(
            safeSurfaceWidth,
            safeSurfaceHeight,
            padLeft,
            padTop,
            padWidth,
            padHeight);
    }

    public Point MapContact(double x, double y)
    {
        return new Point(
            PadLeft + ScaleToPadWidth(x),
            PadTop + ScaleToPadHeight(y));
    }

    public TouchpadPreviewCornerOverlay DescribeCorner(string regionId, TouchpadRegionBoundsConfiguration bounds)
    {
        var shape = GetCornerOverlayShape(regionId, bounds);
        var labelCenter = new Point(
            shape.IsRightTop
                ? shape.Right - Math.Max(PadCornerRadius + 10d, shape.RadiusX * 0.44d)
                : shape.Left + Math.Max(PadCornerRadius + 10d, shape.RadiusX * 0.44d),
            shape.Top + Math.Max(PadCornerRadius + 8d, shape.RadiusY * 0.44d));

        return new TouchpadPreviewCornerOverlay(
            labelCenter,
            CreateCornerGeometry(shape.IsRightTop, shape.Left, shape.Top, shape.Right, shape.Bottom, shape.RadiusX, shape.RadiusY, PadCornerRadius),
            CreateCornerStrokeGeometry(shape.IsRightTop, shape.Left, shape.Top, shape.Right, shape.Bottom, shape.RadiusX, shape.RadiusY));
    }

    public TouchpadPreviewEdgeOverlay DescribeEdge(
        bool leftSide,
        string excludedRegionId,
        TouchpadRegionBoundsConfiguration excludedBounds)
    {
        var edgeWidth = EdgeOverlayWidth;
        var left = leftSide ? PadLeft : (PadLeft + PadWidth - edgeWidth);
        var excludedCorner = GetCornerOverlayShape(excludedRegionId, excludedBounds);
        var geometry = CreateClippedEdgeGeometry(leftSide, left, edgeWidth, excludedCorner);
        var labelX = left + (edgeWidth / 2d);
        var labelTop = GetEdgeTopBoundaryY(labelX, excludedCorner);
        var labelBottom = GetBottomBoundaryY(labelX);
        var labelCenter = new Point(
            labelX,
            labelTop + ((labelBottom - labelTop) / 2d));

        return new TouchpadPreviewEdgeOverlay(
            left,
            labelTop,
            edgeWidth,
            Math.Max(0d, labelBottom - labelTop),
            labelCenter,
            geometry,
            CreateEdgeStrokeGeometry(leftSide, left, edgeWidth, excludedCorner));
    }

    public Geometry CreatePadClipGeometry(double offsetX = 0d, double offsetY = 0d)
    {
        return CreateRoundedRectGeometry(
            PadLeft - offsetX,
            PadTop - offsetY,
            PadLeft + PadWidth - offsetX,
            PadTop + PadHeight - offsetY,
            PadCornerRadius);
    }

    private double ScaleToPadWidth(double value) => (value / _surfaceWidth) * PadWidth;

    private double ScaleToPadHeight(double value) => (value / _surfaceHeight) * PadHeight;

    private TouchpadPreviewCornerShape GetCornerOverlayShape(string regionId, TouchpadRegionBoundsConfiguration bounds)
    {
        var region = TouchpadCornerRegionMath.Describe(regionId, bounds);
        var radiusX = ScaleToPadWidth(region.RadiusX);
        var radiusY = ScaleToPadHeight(region.RadiusY);
        var originX = region.IsRightTop ? (PadLeft + PadWidth) : PadLeft;
        var originY = PadTop;
        var left = region.IsRightTop ? originX - radiusX : originX;
        var right = region.IsRightTop ? originX : originX + radiusX;
        var bottom = originY + radiusY;
        return new TouchpadPreviewCornerShape(region.IsRightTop, left, originY, right, bottom, radiusX, radiusY);
    }

    private static Geometry CreateCornerGeometry(
        bool isRightTop,
        double left,
        double top,
        double right,
        double bottom,
        double radiusX,
        double radiusY,
        double padCornerRadius)
    {
        var cornerRadius = Math.Clamp(padCornerRadius, 0d, Math.Max(0d, Math.Min(radiusX, radiusY) - 0.5d));
        var segments = new PathSegmentCollection();
        Point startPoint;

        if (isRightTop)
        {
            startPoint = new Point(left, top);
            segments.Add(new LineSegment { Point = new Point(right - cornerRadius, top) });
            segments.Add(new ArcSegment
            {
                Point = new Point(right, top + cornerRadius),
                Size = new Size(cornerRadius, cornerRadius),
                SweepDirection = SweepDirection.Clockwise
            });
            segments.Add(new LineSegment { Point = new Point(right, bottom) });
            segments.Add(new ArcSegment
            {
                Point = startPoint,
                Size = new Size(radiusX, radiusY),
                SweepDirection = SweepDirection.Clockwise
            });
        }
        else
        {
            startPoint = new Point(right, top);
            segments.Add(new LineSegment { Point = new Point(left + cornerRadius, top) });
            segments.Add(new ArcSegment
            {
                Point = new Point(left, top + cornerRadius),
                Size = new Size(cornerRadius, cornerRadius),
                SweepDirection = SweepDirection.Counterclockwise
            });
            segments.Add(new LineSegment { Point = new Point(left, bottom) });
            segments.Add(new ArcSegment
            {
                Point = startPoint,
                Size = new Size(radiusX, radiusY),
                SweepDirection = SweepDirection.Counterclockwise
            });
        }

        return BuildPathGeometry(startPoint, isClosed: true, segments);
    }

    private static Geometry CreateCornerStrokeGeometry(
        bool isRightTop,
        double left,
        double top,
        double right,
        double bottom,
        double radiusX,
        double radiusY)
    {
        var segments = new PathSegmentCollection();
        Point startPoint;

        if (isRightTop)
        {
            startPoint = new Point(right, bottom);
            segments.Add(new ArcSegment
            {
                Point = new Point(left, top),
                Size = new Size(radiusX, radiusY),
                SweepDirection = SweepDirection.Clockwise
            });
        }
        else
        {
            startPoint = new Point(left, bottom);
            segments.Add(new ArcSegment
            {
                Point = new Point(right, top),
                Size = new Size(radiusX, radiusY),
                SweepDirection = SweepDirection.Counterclockwise
            });
        }

        return BuildPathGeometry(startPoint, isClosed: false, segments);
    }

    private static Geometry CreateRoundedRectGeometry(
        double left,
        double top,
        double right,
        double bottom,
        double radius)
    {
        var safeRadius = Math.Clamp(radius, 0d, Math.Min((right - left) / 2d, (bottom - top) / 2d));
        var startPoint = new Point(left + safeRadius, top);
        var segments = new PathSegmentCollection();
        segments.Add(new LineSegment { Point = new Point(right - safeRadius, top) });
        segments.Add(new ArcSegment
        {
            Point = new Point(right, top + safeRadius),
            Size = new Size(safeRadius, safeRadius),
            SweepDirection = SweepDirection.Clockwise
        });
        segments.Add(new LineSegment { Point = new Point(right, bottom - safeRadius) });
        segments.Add(new ArcSegment
        {
            Point = new Point(right - safeRadius, bottom),
            Size = new Size(safeRadius, safeRadius),
            SweepDirection = SweepDirection.Clockwise
        });
        segments.Add(new LineSegment { Point = new Point(left + safeRadius, bottom) });
        segments.Add(new ArcSegment
        {
            Point = new Point(left, bottom - safeRadius),
            Size = new Size(safeRadius, safeRadius),
            SweepDirection = SweepDirection.Clockwise
        });
        segments.Add(new LineSegment { Point = new Point(left, top + safeRadius) });
        segments.Add(new ArcSegment
        {
            Point = startPoint,
            Size = new Size(safeRadius, safeRadius),
            SweepDirection = SweepDirection.Clockwise
        });

        return BuildPathGeometry(startPoint, isClosed: true, segments);
    }

    private PathGeometry CreateClippedEdgeGeometry(
        bool leftSide,
        double left,
        double width,
        TouchpadPreviewCornerShape excludedCorner)
    {
        var right = left + width;
        var points = new List<Point>(40);

        if (leftSide)
        {
            AddSampledPoints(points, right, left, 18, x => new Point(x, GetEdgeTopBoundaryY(x, excludedCorner)));
            AddSampledPoints(points, left, right, 18, x => new Point(x, GetBottomBoundaryY(x)));
        }
        else
        {
            AddSampledPoints(points, left, right, 18, x => new Point(x, GetEdgeTopBoundaryY(x, excludedCorner)));
            AddSampledPoints(points, right, left, 18, x => new Point(x, GetBottomBoundaryY(x)));
        }

        return CreateClosedPolygonGeometry(points);
    }

    private Geometry CreateEdgeStrokeGeometry(
        bool leftSide,
        double left,
        double width,
        TouchpadPreviewCornerShape excludedCorner)
    {
        var innerX = leftSide ? left + width : left;
        var top = GetEdgeTopBoundaryY(innerX, excludedCorner);
        var bottom = GetBottomBoundaryY(innerX);
        var segments = new PathSegmentCollection();
        segments.Add(new LineSegment { Point = new Point(innerX, bottom) });
        return BuildPathGeometry(new Point(innerX, top), isClosed: false, segments);
    }

    private double GetEdgeTopBoundaryY(double x, TouchpadPreviewCornerShape excludedCorner)
    {
        var top = GetTopBoundaryY(x);
        if (x < excludedCorner.Left || x > excludedCorner.Right)
        {
            return top;
        }

        // Start strictly at or below the quarter-ellipse arc of LT/RT so edge strips never overlap corners.
        return Math.Max(top, GetTrueCornerArcY(excludedCorner, x));
    }

    private static double GetTrueCornerArcY(TouchpadPreviewCornerShape corner, double x)
    {
        var originX = corner.IsRightTop ? corner.Right : corner.Left;
        var normalized = Math.Clamp((x - originX) / Math.Max(0.0001d, corner.RadiusX), -1d, 1d);
        var vertical = Math.Sqrt(Math.Max(0d, 1d - (normalized * normalized)));
        return corner.Top + (corner.RadiusY * vertical);
    }

    private static PathGeometry CreateClosedPolygonGeometry(IReadOnlyList<Point> points)
    {
        var segments = new PathSegmentCollection();
        for (var i = 1; i < points.Count; i++)
        {
            segments.Add(new LineSegment { Point = points[i] });
        }

        return BuildPathGeometry(points[0], isClosed: true, segments);
    }

    private static PathGeometry BuildPathGeometry(Point startPoint, bool isClosed, PathSegmentCollection segments)
    {
        var figure = new PathFigure
        {
            StartPoint = startPoint,
            IsClosed = isClosed,
            Segments = segments
        };

        var figures = new PathFigureCollection();
        figures.Add(figure);

        return new PathGeometry { Figures = figures };
    }

    private static void AddSampledPoints(List<Point> target, double startX, double endX, int sampleCount, Func<double, Point> selector)
    {
        for (var index = 0; index <= sampleCount; index++)
        {
            var t = index / (double)sampleCount;
            var x = startX + ((endX - startX) * t);
            target.Add(selector(x));
        }
    }

    private double GetTopBoundaryY(double x)
    {
        var radius = PadCornerRadius;
        var leftCenterX = PadLeft + radius;
        var rightCenterX = PadLeft + PadWidth - radius;
        var topCenterY = PadTop + radius;

        if (x < leftCenterX)
        {
            var dx = x - leftCenterX;
            return topCenterY - Math.Sqrt(Math.Max(0d, (radius * radius) - (dx * dx)));
        }

        if (x > rightCenterX)
        {
            var dx = x - rightCenterX;
            return topCenterY - Math.Sqrt(Math.Max(0d, (radius * radius) - (dx * dx)));
        }

        return PadTop;
    }

    private double GetBottomBoundaryY(double x)
    {
        var radius = PadCornerRadius;
        var leftCenterX = PadLeft + radius;
        var rightCenterX = PadLeft + PadWidth - radius;
        var bottomCenterY = PadTop + PadHeight - radius;

        if (x < leftCenterX)
        {
            var dx = x - leftCenterX;
            return bottomCenterY + Math.Sqrt(Math.Max(0d, (radius * radius) - (dx * dx)));
        }

        if (x > rightCenterX)
        {
            var dx = x - rightCenterX;
            return bottomCenterY + Math.Sqrt(Math.Max(0d, (radius * radius) - (dx * dx)));
        }

        return PadTop + PadHeight;
    }
}

internal readonly record struct TouchpadPreviewCornerOverlay(
    Point LabelCenter,
    Geometry Geometry,
    Geometry StrokeGeometry);

internal readonly record struct TouchpadPreviewCornerShape(
    bool IsRightTop,
    double Left,
    double Top,
    double Right,
    double Bottom,
    double RadiusX,
    double RadiusY);

internal readonly record struct TouchpadPreviewEdgeOverlay(
    double Left,
    double Top,
    double Width,
    double Height,
    Point LabelCenter,
    Geometry Geometry,
    Geometry StrokeGeometry);
