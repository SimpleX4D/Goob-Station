// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Numerics;
using Robust.Shared.Serialization;

namespace Content.Shared.Light;

/// <summary>
/// Geometry for all sunlight-enabled views of one session. Regions carry light bands calculated from server fixtures,
/// including fixtures beyond PVS. Grids carry the contours that can be projected at interpolated poses on the client.
/// </summary>
[Serializable, NetSerializable]
public sealed class MapSunlightSnapshot(MapSunlightRegion[] regions, MapSunlightGrid[] grids) : EntityEventArgs
{
    public readonly MapSunlightRegion[] Regions = regions;
    public readonly MapSunlightGrid[] Grids = grids;

    /// <summary>Checks whether the client can reuse its per-map light-band meshes.</summary>
    public bool SameRegions(MapSunlightSnapshot other)
    {
        if (Regions.Length != other.Regions.Length)
            return false;

        for (var i = 0; i < Regions.Length; i++)
        {
            var left = Regions[i];
            var right = other.Regions[i];
            if (left.Map != right.Map || left.Direction != right.Direction || left.Bounds != right.Bounds
                || !left.Lit.AsSpan().SequenceEqual(right.Lit))
                return false;
        }

        return true;
    }

    /// <summary>Checks both contours and fallback poses before deciding whether a new snapshot must be sent.</summary>
    public bool SameGrids(MapSunlightSnapshot other)
    {
        if (Grids.Length != other.Grids.Length)
            return false;

        for (var i = 0; i < Grids.Length; i++)
        {
            var left = Grids[i];
            var right = other.Grids[i];
            if (left.Position != right.Position || left.Rotation != right.Rotation || !left.SameContours(right))
                return false;
        }

        return true;
    }
}

/// <summary>A world-space receiver rectangle with the light direction and its bands in sun space.</summary>
[Serializable, NetSerializable]
public readonly record struct MapSunlightRegion(NetEntity Map, Box2 Bounds, Vector2 Direction, SunlightBand[] Lit);

/// <summary>
/// Grid-local contours and a world pose. The pose is the fallback while the client lacks the grid's transform.
/// </summary>
[Serializable, NetSerializable]
public readonly record struct MapSunlightGrid(NetEntity Map, NetEntity Grid, Vector2 Position, Angle Rotation, Vector2[][] Contours)
{
    /// <summary>Compare the projected geometry's inputs independently of the grid pose.</summary>
    public bool SameContours(MapSunlightGrid other)
    {
        if (Map != other.Map || Grid != other.Grid || Contours.Length != other.Contours.Length)
            return false;

        for (var i = 0; i < Contours.Length; i++)
        {
            if (!Contours[i].AsSpan().SequenceEqual(other.Contours[i]))
                return false;
        }

        return true;
    }
}

/// <summary>A transverse Y interval in sun space and the lit depth at each end. Light travels along positive X.</summary>
[Serializable, NetSerializable]
public readonly record struct SunlightBand(float MinOffset, float MaxOffset, float EndAtMin, float EndAtMax);
