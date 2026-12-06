using System;
using System.Numerics;

namespace HudNudge
{
    public enum HudSnapMode
    {
        Both,
        Elements,
        ScreenCenter
    }

    public readonly record struct HudSnapRect(Vector2 Position, Vector2 Size)
    {
        /// <summary>A point on the rectangle: (0, 0) is its top left, (1, 1) its bottom right.</summary>
        public Vector2 Point(Vector2 fraction) => Position + fraction * Size;
    }

    public readonly record struct HudSnapResult(bool Found, Vector2 Delta, Vector2 Target);

    public sealed class HudSnapController
    {
        private static readonly Vector2 TopLeft = new(0, 0);
        private static readonly Vector2 TopCenter = new(0.5f, 0);
        private static readonly Vector2 TopRight = new(1, 0);
        private static readonly Vector2 CenterLeft = new(0, 0.5f);
        private static readonly Vector2 Center = new(0.5f, 0.5f);
        private static readonly Vector2 CenterRight = new(1, 0.5f);
        private static readonly Vector2 BottomLeft = new(0, 1);
        private static readonly Vector2 BottomCenter = new(0.5f, 1);
        private static readonly Vector2 BottomRight = new(1, 1);

        // Which point of the selected element snaps to which point of another element. On a tie the
        // earlier pair wins.
        private static readonly (Vector2 Selected, Vector2 Other)[] SnapPairs =
        {
            // Side by side, edges level.
            (TopLeft, TopRight), (BottomLeft, BottomRight), (TopRight, TopLeft), (BottomRight, BottomLeft),
            // Stacked, edges level.
            (TopLeft, BottomLeft), (TopRight, BottomRight), (BottomLeft, TopLeft), (BottomRight, TopRight),
            // Side by side or stacked, centered.
            (CenterLeft, CenterRight), (CenterRight, CenterLeft), (TopCenter, BottomCenter), (BottomCenter, TopCenter),
            // Corner to corner.
            (TopLeft, BottomRight), (TopRight, BottomLeft), (BottomLeft, TopRight), (BottomRight, TopLeft),
        };

        private readonly HudLayoutController hudLayout;

        public HudSnapController(HudLayoutController hudLayout)
        {
            this.hudLayout = hudLayout;
        }

        public HudSnapResult PreviewSelectedSnap(float threshold, HudSnapMode mode)
        {
            if (!hudLayout.TryGetSelectedBounds(out var selected))
                return default;

            var bestDistance = float.MaxValue;
            var best = default(HudSnapResult);

            if (mode is HudSnapMode.Both or HudSnapMode.Elements)
            {
                foreach (var other in hudLayout.GetVisibleHudElementBounds())
                {
                    foreach (var (selectedPoint, otherPoint) in SnapPairs)
                    {
                        var source = selected.Point(selectedPoint);
                        var target = other.Point(otherPoint);
                        var delta = target - source;

                        if (MathF.Abs(delta.X) <= threshold && MathF.Abs(delta.Y) <= threshold)
                            Consider(delta, target, ref bestDistance, ref best);
                    }
                }
            }

            if (mode is HudSnapMode.Both or HudSnapMode.ScreenCenter)
            {
                // Each axis snaps on its own, so an element can be centered horizontally only.
                var (width, height) = hudLayout.GetScreenDimensions();
                var screenCenter = new Vector2(width / 2f, height / 2f);
                var delta = screenCenter - selected.Point(Center);
                var snapX = MathF.Abs(delta.X) <= threshold;
                var snapY = MathF.Abs(delta.Y) <= threshold;

                if (snapX || snapY)
                    Consider(new Vector2(snapX ? delta.X : 0, snapY ? delta.Y : 0), screenCenter, ref bestDistance, ref best);
            }

            return best;
        }

        private static void Consider(Vector2 delta, Vector2 target, ref float bestDistance, ref HudSnapResult best)
        {
            var distance = MathF.Abs(delta.X) + MathF.Abs(delta.Y);

            if (distance >= bestDistance)
                return;

            bestDistance = distance;
            best = new HudSnapResult(true, delta, target);
        }
    }
}
