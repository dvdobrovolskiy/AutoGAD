// SPDX-License-Identifier: AGPL-3.0-or-later
using System;
using System.Collections.Generic;

namespace AutoGAD
{
    // Only immutable world coordinates reach the animation timer. No open CAD objects.
    internal readonly record struct WorldPoint(double X, double Y, double Z)
    {
        public WorldPoint Toward(WorldPoint b, double t) =>
            new(X + (b.X - X) * t, Y + (b.Y - Y) * t, Z + (b.Z - Z) * t);
    }

    internal sealed record DrawingStroke(string Label, WorldPoint[] Points)
    {
        // A block's insertion point can be far from the furniture drawn inside it.
        // Trace the footprint in world coordinates, with no change to the block itself.
        public static WorldPoint[] Footprint(WorldPoint min, WorldPoint max)
        {
            double z = (min.Z + max.Z) * 0.5;
            var a = new WorldPoint(min.X, min.Y, z);
            var b = new WorldPoint(max.X, max.Y, z);
            if (a == b) return new[] { a };
            if (a.X == b.X || a.Y == b.Y) return new[] { a, b };
            return new[] { a, new WorldPoint(max.X, min.Y, z), b, new WorldPoint(min.X, max.Y, z), a };
        }
    }

    internal sealed class DrawingMotion
    {
        public readonly McpActivity.Badge Agent;
        public readonly object Drawing;
        public readonly IReadOnlyList<DrawingStroke> Strokes;
        public readonly long Start, End;
        public const int HoldMs = 1400;

        public DrawingMotion(McpActivity.Badge agent, object drawing, IReadOnlyList<DrawingStroke> strokes, long start, int stepMs = 0)
        {
            Agent = agent;
            Drawing = drawing;
            Strokes = strokes;
            Start = start;
            // Share a fixed time budget across very large batches, independent of tool execution.
            int duration = 320;
            foreach (var stroke in strokes)
                duration += 435 + Math.Min(900, 88 * (stroke.Points.Length - 1));
            End = start + (stepMs > 0 ? stepMs : Math.Min(8000, duration));
        }

        internal readonly record struct Frame(int First, int Current, int Vertex, WorldPoint Tip);

        public Frame At(long now)
        {
            double step = (double)(End - Start) / Strokes.Count;
            double progress = Math.Clamp((now - Start) / step, 0, Strokes.Count);
            int index = Math.Min((int)progress, Strokes.Count - 1);
            var points = Strokes[index].Points;
            // Pause briefly at the end, then jump to the next start without drawing a connector.
            double part = Math.Min(1, (progress - index) / 0.88) * (points.Length - 1);
            int vertex = (int)part;
            var tip = points[vertex];
            if (vertex + 1 < points.Length) tip = tip.Toward(points[vertex + 1], part - vertex);
            int first = Math.Max(0, Math.Max(index - 96, (int)((now - Start - 320) / step)));
            return new Frame(Math.Min(first, index), index, vertex, tip);
        }
    }
}
