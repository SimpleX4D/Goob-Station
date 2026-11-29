// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Numerics;
using Content.Shared.Light;

namespace Content.Server.Light.EntitySystems;

/// <summary>An edge represented as X(Y) over a transverse Y interval in sun space.</summary>
internal readonly record struct SunlightSegment(float Min, float Max, double Slope, double Intercept)
{
    public static SunlightSegment FromPoints(Vector2 first, Vector2 second)
    {
        // Store slope and intercept in double precision for edges with a small transverse span.
        var slope = ((double) second.X - first.X) / ((double) second.Y - first.Y);
        return new SunlightSegment(Math.Min(first.Y, second.Y), Math.Max(first.Y, second.Y), slope, first.X - slope * first.Y);
    }

    public double At(double offset) => Slope * offset + Intercept;

    public float Intersection(SunlightSegment other) => (float) ((other.Intercept - Intercept) / (Slope - other.Slope));
}

internal static class SunlightEnvelope
{
    // A ray at transverse offset Y hits the smallest edge depth X. The envelope stores only those first hits.
    public static List<SunlightSegment> Build(List<SunlightSegment> edges)
    {
        return Build(edges, 0, edges.Count);
    }

    private static List<SunlightSegment> Build(List<SunlightSegment> edges, int start, int count)
    {
        if (count == 0)
            return [];
        if (count == 1)
            return [edges[start]];

        var half = count / 2;
        return Merge(Build(edges, start, half), Build(edges, start + half, count - half));
    }

    // Merge two sorted, non-overlapping envelopes into another envelope. A crossing can split a span between both edges.
    private static List<SunlightSegment> Merge(List<SunlightSegment> left, List<SunlightSegment> right)
    {
        var result = new List<SunlightSegment>(Math.Max(left.Count, right.Count));
        var i = 0;
        var j = 0;
        var offset = Math.Min(left[0].Min, right[0].Min);
        while (i < left.Count || j < right.Count)
        {
            // Sweep to the next edge start or end. The active edge from each input stays the same until that event.
            var a = i < left.Count ? left[i] : default;
            var b = j < right.Count ? right[j] : default;
            var activeA = i < left.Count && a.Min <= offset;
            var activeB = j < right.Count && b.Min <= offset;
            var nextA = i == left.Count ? float.PositiveInfinity : activeA ? a.Max : a.Min;
            var nextB = j == right.Count ? float.PositiveInfinity : activeB ? b.Max : b.Min;
            var end = Math.Min(nextA, nextB);

            if (activeA && activeB)
            {
                var crossing = a.Intersection(b);
                if (crossing > offset && crossing < end)
                {
                    AppendNearest(result, a, b, offset, crossing);
                    AppendNearest(result, a, b, crossing, end);
                }
                else
                {
                    AppendNearest(result, a, b, offset, end);
                }
            }
            else if (activeA || activeB)
            {
                Append(result, activeA ? a : b, offset, end);
            }

            offset = end;
            if (activeA && a.Max <= offset)
                i++;
            if (activeB && b.Max <= offset)
                j++;
        }

        return result;
    }

    private static void AppendNearest(List<SunlightSegment> result, SunlightSegment a, SunlightSegment b, float start, float end)
    {
        // The caller has already split at a crossing, so one midpoint determines the winner for this entire interval.
        var middle = ((double) start + end) * 0.5;
        Append(result, a.At(middle) <= b.At(middle) ? a : b, start, end);
    }

    private static void Append(List<SunlightSegment> result, SunlightSegment line, float start, float end)
    {
        if (start >= end)
            return;

        // Merge adjacent pieces of the same line to avoid serializing artificial boundaries from the sweep.
        if (result.Count > 0 && result[^1] is var last && last.Max == start
            && last.Slope == line.Slope && last.Intercept == line.Intercept)
            result[^1] = last with { Max = end };
        else
            result.Add(line with { Min = start, Max = end });
    }

    // Cull against the receiver's sun-space AABB. The client stencil clips the bands to the exact receiver.
    public static SunlightBand[] GetLightBands(List<SunlightSegment> envelope, Box2 bounds)
    {
        // Skip all edges below the receiver. The envelope is sorted along the transverse Y axis.
        var edgeIndex = 0;
        var limit = envelope.Count;
        while (edgeIndex < limit)
        {
            var middle = edgeIndex + (limit - edgeIndex) / 2;
            if (envelope[middle].Max <= bounds.Bottom)
                edgeIndex = middle + 1;
            else
                limit = middle;
        }

        var lit = new List<SunlightBand>();
        var cursor = bounds.Bottom;
        for (; edgeIndex < envelope.Count && cursor < bounds.Top; edgeIndex++)
        {
            var edge = envelope[edgeIndex];
            if (edge.Min >= bounds.Top)
                break;

            var start = Math.Max(cursor, edge.Min);
            var end = Math.Min(bounds.Top, edge.Max);
            // No first hit in this gap, so the entire depth of the receiver receives light.
            if (cursor < start)
                lit.Add(new SunlightBand(cursor, start, bounds.Right, bounds.Right));

            var depthAtStart = (float) edge.At(start);
            var depthAtEnd = (float) edge.At(end);
            // If both endpoints lie before the receiver, the entire band is in shadow.
            if (Math.Max(depthAtStart, depthAtEnd) > bounds.Left)
                lit.Add(new SunlightBand(start, end, depthAtStart, depthAtEnd));

            cursor = end;
        }

        if (cursor < bounds.Top)
            lit.Add(new SunlightBand(cursor, bounds.Top, bounds.Right, bounds.Right));

        return lit.ToArray();
    }
}
