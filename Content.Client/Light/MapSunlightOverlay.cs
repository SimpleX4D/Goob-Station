// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Numerics;
using Content.Client.Graphics;
using Content.Client.Light.EntitySystems;
using Content.Shared.Light;
using Content.Shared.Light.Components;
using Robust.Client.Graphics;
using Robust.Shared.Enums;
using Robust.Shared.Graphics;
using Robust.Shared.Prototypes;

namespace Content.Client.Light;

/// <summary>
/// Draws the current sunlight mask on top of ambient lighting. The server supplies distant shadows as light bands,
/// and this overlay projects nearby moving shadows using the client's interpolated grid poses.
/// </summary>
internal sealed class MapSunlightOverlay : Overlay
{
    // Padding lets the same world-aligned pixels cover small camera pans. Keep bilinear sampling away from the edge.
    private const int Padding = 32;
    private const int FilterMargin = 2;
    private static readonly ProtoId<ShaderPrototype> Unshaded = "unshaded";
    private static readonly ProtoId<ShaderPrototype> WriteCoverage = "StencilMask";
    private static readonly ProtoId<ShaderPrototype> ClearCoverage = "StencilClear";
    private static readonly ProtoId<ShaderPrototype> ReadCoverage = "MapSunlightReadCoverage";
    private static readonly RenderTargetFormatParameters MaskFormat = new(RenderTargetColorFormat.Rgba8, hasDepthStencil: true);
    private static readonly TextureSampleParameters MaskSampling = new() { Filter = true };

    [Dependency] private IClyde _clyde = default!;
    [Dependency] private IEntityManager _entities = default!;
    [Dependency] private IPrototypeManager _prototypes = default!;

    private readonly PlanetLightSystem _lighting;
    private readonly SharedTransformSystem _transform;
    private readonly List<Vector2> _liveVertices = new();
    private readonly OverlayResourceCache<ViewportMask> _masks = new();

    public override OverlaySpace Space => OverlaySpace.BeforeLighting;

    public MapSunlightOverlay(PlanetLightSystem lighting)
    {
        IoCManager.InjectDependencies(this);
        _lighting = lighting;
        _transform = _entities.System<SharedTransformSystem>();
        ZIndex = AfterLightTargetOverlay.ContentZIndex + 2;
    }

    protected override void Draw(in OverlayDrawArgs args)
    {
        var viewport = args.Viewport;
        if (viewport.Eye is not { } eye || _lighting.Sunlight is not { } snapshot
            || !_entities.TryGetComponent(args.MapUid, out MapSunlightComponent? sun) || !sun.Enabled)
            return;

        var cache = _masks.GetForViewport(viewport, static _ => new ViewportMask());
        var map = _entities.GetNetEntity(args.MapUid);
        var geometryChanged = cache.Map != map || cache.Snapshot == null;
        if (geometryChanged || cache.Snapshot != snapshot)
        {
            // A snapshot can update only a shuttle's fallback pose. Reuse the static triangles when the bands match.
            geometryChanged |= cache.Snapshot == null || !snapshot.SameRegions(cache.Snapshot);
            cache.SetLiveGrids(snapshot, map);
            cache.Snapshot = snapshot;
            if (geometryChanged)
                cache.SetGeometry(snapshot, map);
        }
        if (cache.Bounds.Count == 0)
            return;

        var light = viewport.LightRenderTarget;
        var scale = viewport.RenderScale * (light.Size / (Vector2) viewport.Size);
        var worldToLight = light.GetWorldToLocalMatrix(eye, scale);
        var size = light.Size + new Vector2i(2 * Padding, 2 * Padding);
        var offset = cache.WorldToMask.Translation - worldToLight.Translation;
        var fits = cache.Mask?.Size == size && FitsMask(cache.WorldToMask, worldToLight, offset);
        var liveChanged = UpdateLivePoses(cache, args.MapUid);
        if (!fits)
        {
            // Quantize the mask origin to the light pixel grid so a camera pan does not re-rasterize the edges.
            cache.WorldToMask = worldToLight with
            {
                Translation = new Vector2(MathF.Round(worldToLight.M31) + Padding, MathF.Round(worldToLight.M32) + Padding),
            };
            offset = cache.WorldToMask.Translation - worldToLight.Translation;
        }

        if (geometryChanged || !fits || liveChanged)
            RenderMask(cache, args.WorldHandle, size);

        var mask = cache.Mask!;
        // Both targets use top-left pixel coordinates. Draw the padded texture offset against the light target;
        // the framebuffer clips the excess, and the usual texture sampler handles fractional camera positions.
        var screen = args.RenderHandle.DrawingHandleScreen;
        var destination = new UIBox2(-offset.X, -offset.Y, size.X - offset.X, size.Y - offset.Y);
        var color = sun.Color;
        screen.RenderInRenderTarget(light, () =>
        {
            screen.SetTransform(Matrix3x2.Identity);
            screen.UseShader(_prototypes.Index(Unshaded).Instance());
            screen.DrawTextureRect(mask.Texture, destination, color);
        }, null);
    }

    private void RenderMask(ViewportMask cache, DrawingHandleWorld handle, Vector2i size)
    {
        if (cache.Mask?.Size != size)
        {
            cache.Mask?.Dispose();
            cache.Mask = _clyde.CreateRenderTarget(size, MaskFormat, MaskSampling, "map-sunlight-mask");
        }

        BuildLiveShadows(cache, size);
        var sunToMask = cache.SunToWorld * cache.WorldToMask;
        handle.RenderInRenderTarget(cache.Mask, () =>
        {
            if (cache.Vertices.Count == 0)
                return;

            // First mark where the server evaluated the light. The stencil covers the union of all regions on this map.
            handle.UseShader(_prototypes.Index(WriteCoverage).Instance());
            handle.SetTransform(cache.WorldToMask);
            foreach (var bounds in cache.Bounds)
                handle.DrawRect(bounds, Color.White);

            // Moving shadows punch holes in that coverage at their current poses.
            handle.SetTransform(sunToMask);
            if (_liveVertices.Count != 0)
            {
                handle.UseShader(_prototypes.Index(ClearCoverage).Instance());
                handle.DrawPrimitives(DrawPrimitiveTopology.TriangleList, _liveVertices, Color.White);
            }

            // Only pixels still marked in stencil can receive direct light from a static band.
            handle.UseShader(_prototypes.Index(ReadCoverage).Instance());
            handle.DrawPrimitives(DrawPrimitiveTopology.TriangleList, cache.Vertices, Color.White);
        }, Color.White.WithAlpha(0f)); // Keep RGB white so bilinear filtering affects only the mask's alpha.
    }

    private bool UpdateLivePoses(ViewportMask cache, EntityUid map)
    {
        var changed = cache.LiveDirty;
        cache.LiveDirty = false;
        if (cache.LivePoses.Length != cache.Grids.Count)
            cache.LivePoses = new Matrix3x2?[cache.Grids.Count];

        // The client's transform interpolation runs between snapshots. A change here alone invalidates the mask.
        for (var i = 0; i < cache.Grids.Count; i++)
        {
            var pose = GetGridPose(_entities, _transform, cache.Grids[i], map);
            changed |= cache.LivePoses[i] != pose;
            cache.LivePoses[i] = pose;
        }

        return changed;
    }

    private void BuildLiveShadows(ViewportMask cache, Vector2i size)
    {
        _liveVertices.Clear();
        if (cache.Grids.Count == 0 || cache.Vertices.Count == 0)
            return;

        Matrix3x2.Invert(cache.WorldToMask, out var maskToWorld);
        // Extend through the padded target. A shadow must reach into the margin that a subsequent camera pan can reveal.
        var worldToSun = cache.WorldToSun;
        var farDepth = (maskToWorld * worldToSun).TransformBox(new Box2(0, 0, size.X, size.Y)).Right;
        for (var i = 0; i < cache.Grids.Count; i++)
        {
            if (cache.LivePoses[i] is not { } pose)
                continue;

            var gridToSun = pose * worldToSun;
            foreach (var contour in cache.Grids[i].Contours)
                AddShadowVertices(_liveVertices, contour, gridToSun, farDepth);
        }
    }

    internal static Matrix3x2? GetGridPose(IEntityManager entities, SharedTransformSystem transform,
        MapSunlightGrid group, EntityUid map)
    {
        // A known grid on a different map stopped casting here. If it is outside PVS, use the server's last pose.
        if (entities.TryGetEntity(group.Grid, out var grid)
            && entities.TryGetComponent(grid.Value, out TransformComponent? xform) && xform.MapUid is { } gridMap)
            return gridMap == map ? transform.GetWorldMatrix(xform) : null;

        return Matrix3x2.CreateRotation((float) group.Rotation.Theta) * Matrix3x2.CreateTranslation(group.Position);
    }

    internal static void AddShadowVertices(List<Vector2> vertices, ReadOnlySpan<Vector2> contour, Matrix3x2 gridToSun, float farDepth)
    {
        var previous = Vector2.Transform(contour[^1], gridToSun);
        foreach (var vertex in contour)
        {
            var point = Vector2.Transform(vertex, gridToSun);
            // For a CCW contour, these edges face the sun along negative X.
            if (previous.Y > point.Y && Math.Min(previous.X, point.X) < farDepth)
            {
                var end = Math.Max(farDepth, Math.Max(previous.X, point.X));
                AddQuad(vertices, point, new Vector2(end, point.Y), new Vector2(end, previous.Y), previous);
            }

            previous = point;
        }
    }

    private static void AddQuad(List<Vector2> vertices, Vector2 a, Vector2 b, Vector2 c, Vector2 d)
    {
        vertices.Add(a);
        vertices.Add(b);
        vertices.Add(c);
        vertices.Add(a);
        vertices.Add(c);
        vertices.Add(d);
    }

    private static bool FitsMask(Matrix3x2 mask, Matrix3x2 current, Vector2 offset)
    {
        // Reuse rasterized pixels for translations only. A zoom or eye rotation changes the other matrix components.
        return (mask with { Translation = current.Translation }) == current
            && offset.X is >= FilterMargin and <= 2 * Padding - FilterMargin
            && offset.Y is >= FilterMargin and <= 2 * Padding - FilterMargin;
    }

    protected override void DisposeBehavior()
    {
        _masks.Dispose();
        base.DisposeBehavior();
    }

    private sealed class ViewportMask : IDisposable
    {
        public readonly List<Box2> Bounds = new();
        public readonly List<Vector2> Vertices = new();
        public readonly List<MapSunlightGrid> Grids = new();
        public MapSunlightSnapshot? Snapshot;
        public Matrix3x2?[] LivePoses = [];
        public bool LiveDirty;
        public IRenderTexture? Mask;
        public Matrix3x2 WorldToMask;
        public NetEntity Map;
        public Vector2 Direction;

        public Matrix3x2 WorldToSun => new(Direction.X, -Direction.Y, Direction.Y, Direction.X, 0f, 0f);
        public Matrix3x2 SunToWorld => new(Direction.X, Direction.Y, -Direction.Y, Direction.X, 0f, 0f);

        public void SetLiveGrids(MapSunlightSnapshot snapshot, NetEntity map)
        {
            // Keep the latest server fallback pose even when the contours and local render pose are unchanged.
            var i = 0;
            foreach (var grid in snapshot.Grids)
            {
                if (grid.Map != map)
                    continue;

                if (i == Grids.Count)
                {
                    Grids.Add(grid);
                    LiveDirty = true;
                }
                else
                {
                    LiveDirty |= !Grids[i].SameContours(grid);
                    Grids[i] = grid;
                }

                i++;
            }

            if (i < Grids.Count)
            {
                Grids.RemoveRange(i, Grids.Count - i);
                LiveDirty = true;
            }
        }

        public void SetGeometry(MapSunlightSnapshot snapshot, NetEntity map)
        {
            Map = map;
            Bounds.Clear();
            Vertices.Clear();
            foreach (var region in snapshot.Regions)
            {
                if (region.Map != map)
                    continue;

                Direction = region.Direction;
                Bounds.Add(region.Bounds);
                var nearDepth = WorldToSun.TransformBox(region.Bounds).Left;
                foreach (var strip in region.Lit)
                {
                    // Start at the near edge of the receiver's sun-space AABB, or earlier if the band crosses it.
                    // This keeps the quad convex. The stencil clips it to the exact world-space receiver.
                    var near = Math.Min(nearDepth, Math.Min(strip.EndAtMin, strip.EndAtMax));
                    var a = new Vector2(near, strip.MinOffset);
                    var b = new Vector2(strip.EndAtMin, strip.MinOffset);
                    var c = new Vector2(strip.EndAtMax, strip.MaxOffset);
                    AddQuad(Vertices, a, b, c, new Vector2(near, strip.MaxOffset));
                }
            }
        }

        public void Dispose()
        {
            Mask?.Dispose();
        }
    }
}
