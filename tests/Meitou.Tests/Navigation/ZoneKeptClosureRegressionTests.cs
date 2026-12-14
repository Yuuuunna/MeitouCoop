using System.Numerics;
using Meitou.Data.World;
using Meitou.Simulation.Navigation;

namespace Meitou.Tests.Navigation;

/// <summary>
/// Two adjacent zones, each with isolated patches of ground touching only their common border.
/// </summary>
public class ZoneKeptClosureRegressionTests
{
    /// <summary>
    /// The zone immediately west of the seam.
    /// </summary>
    static readonly ZoneCoordinate West = new(32, 32);

    /// <summary>
    /// The zone immediately east of the seam.
    /// </summary>
    static readonly ZoneCoordinate East = new(33, 32);

    /// <summary>
    /// A batch may replace or retire one side of a link while shrinking the neighbour's component array.
    /// The previous generation's second component cannot be addressed in the replacement.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RebuildingNeighboursOnlyUsesNewComponentNumbers(bool unloadWest)
    {
        var settings = new NavBuildSettings();
        var old = new Dictionary<ZoneCoordinate, ZoneNavMesh>
        {
            [West] = Ground(West, 2, true),
            [East] = Ground(East, 2, false),
        };
        var before = ClosureSnapshot.Empty.ApplyZones(new HashSet<ZoneCoordinate>(), old, settings.SeedDistance, out _);
        Assert.Equal(new[] { true, true }, before.LiveKept[East]);

        var removed = new HashSet<ZoneCoordinate>();
        var replacements = new Dictionary<ZoneCoordinate, ZoneNavMesh>();
        if (unloadWest) removed.Add(West);
        else replacements.Add(West, Ground(West, 1, false));
        replacements.Add(East, Ground(East, 1, false));

        var after = before.ApplyZones(removed, replacements, settings.SeedDistance, out var changed);
        Assert.Contains(West, changed);
        Assert.Contains(East, changed);
        Assert.Equal(unloadWest, Assert.Single(after.LiveKept[East]));
        Assert.Equal(new[] { true, true }, before.LiveKept[East]);
    }

    /// <summary>
    /// The exposed border is the only original root. Loading the neighbour closes it and leaves a pair of mutually
    /// reachable components, neither of which should be kept until a real root appears.
    /// </summary>
    [Fact]
    public void LoadingAcrossTheLastOpenBorderDoesNotKeepAnUnrootedCycle()
    {
        var settings = new NavBuildSettings();
        var none = new HashSet<ZoneCoordinate>();
        var west = new Dictionary<ZoneCoordinate, ZoneNavMesh> { [West] = Ground(West, 1, false) };
        var east = new Dictionary<ZoneCoordinate, ZoneNavMesh> { [East] = Ground(East, 1, false) };
        var before = ClosureSnapshot.Empty.ApplyZones(none, west, settings.SeedDistance, out _);
        Assert.True(Assert.Single(before.LiveKept[West]));

        var closed = before.ApplyZones(none, east, settings.SeedDistance, out var changed);
        Assert.Contains(West, changed);
        Assert.False(Assert.Single(closed.LiveKept[West]));
        Assert.False(Assert.Single(closed.LiveKept[East]));
        var fresh = ZoneKeptClosure.Resolve(closed.Full, settings);
        Assert.Equal(fresh[West], closed.LiveKept[West]);
        Assert.Equal(fresh[East], closed.LiveKept[East]);

        east[East] = Ground(East, 1, true);
        var rooted = closed.ApplyZones(none, east, settings.SeedDistance, out _);
        Assert.True(Assert.Single(rooted.LiveKept[West]));
        Assert.True(Assert.Single(rooted.LiveKept[East]));
    }

    /// <summary>
    /// Builds disjoint rectangles lining up across the seam at water level. The zero-height terrain makes their
    /// common edge eligible for the unloaded-border rule, but they touch no other zone edge.
    /// </summary>
    static ZoneNavMesh Ground(ZoneCoordinate zone, int count, bool kept)
    {
        var (x, z) = WorldLayout.ZoneOrigin(zone);
        float left = zone == West ? (float)x + WorldLayout.ZoneSize - 40 : (float)x;
        const float y = WorldWater.Height;
        var vertices = new Vector3[count * 4];
        var polygons = new int[count][];
        var neighbours = new int[count][];
        for (int i = 0; i < count; i++)
        {
            float bottom = (float)z + 20 + 50 * i;
            int start = i * 4;
            vertices[start] = new(left, y, bottom);
            vertices[start + 1] = new(left + 40, y, bottom);
            vertices[start + 2] = new(left + 40, y, bottom + 20);
            vertices[start + 3] = new(left, y, bottom + 20);
            polygons[i] = [start, start + 1, start + 2, start + 3];
            neighbours[i] = [-1, -1, -1, -1];
        }

        const int step = WorldLayout.SamplesPerZone;
        return new ZoneNavMesh
        {
            ZoneX = zone.X,
            ZoneZ = zone.Y,
            Vertices = vertices,
            Polygons = polygons,
            Neighbours = neighbours,
            Areas = Enumerable.Repeat(NavArea.Ground, count).ToArray(),
            Kept = Enumerable.Repeat(kept, count).ToArray(),
            BoundsMin = new((float)x, (float)z),
            BoundsMax = new((float)x + WorldLayout.ZoneSize, (float)z + WorldLayout.ZoneSize),
            Terrain = new HeightWindow(zone.X * step, zone.Y * step, step, 2, 2, new ushort[4]),
        };
    }
}
