//========= Copyright Valve Corporation, All rights reserved. ============//
//
// Inspired by and based on the Half-Life 2 Source SDK 2013 by Valve:
// https://github.com/ValveSoftware/source-sdk-2013
//
//=============================================================================//

using System.Globalization;

using SourceSharp.MapFormats.Bsp;
using SourceSharp.MapFormats.Geometry;
using SourceSharp.MapFormats.Nav;

using SourceSharp.MapTools.Rooms;

namespace SourceSharp.MapTools.Nav;

/// <summary>
/// Builds a room's navigation from its compile: the clearance grid of the
/// cell with every door open, what capping each door changes, each door's
/// point, the room's dynamic obstacles and overhanging brushes, and its
/// points of interest checked against the library's presets.
/// </summary>
/// <remarks>
/// <para>
/// <b>The room alone stands for the level.</b> A room is built without its
/// neighbours, so what lies beyond its cell has to be assumed, and the
/// assumption is the kit: outside the cell is solid, except that behind
/// each open door the neighbour's side of the wall has the same opening,
/// <c>wall_depth</c> deep (every room of a library shares one kit, and a
/// joined door always meets the same door), and past that wall is the
/// neighbour's room, taken to be open near its door. The door's own plug
/// brush is left out for the open state and put back for the capped one,
/// with the neighbour's side solid.
/// </para>
/// <para>
/// <b>Why that is exact at the seams.</b> A voxel's record lists only the
/// obstacles no nearer one dominates. Beside a doorway the door's jambs (the
/// wall either side of the opening, floor to top) are at most half the
/// opening's width away sideways and block every height, so anything in the
/// neighbour's room farther than the jambs is dominated and cannot change a
/// record. The stitched grid therefore equals the whole level's where every
/// room keeps the inside of each door clear out to the jambs' distance plus
/// a voxel; a fact checks the sample levels voxel for voxel, clearances
/// included, against the flattened level's compile.
/// </para>
/// <para>
/// <b>Caps compose.</b> Capping a door adds solids and never removes any
/// the grid counts (the neighbour's wall pieces it replaces lie inside the
/// solid slab it puts behind the face), so a voxel's record with a set of
/// doors capped is its records with each capped door's solids merged
/// (<see cref="NavRecord.Merge"/>), and the link merges exactly that way.
/// </para>
/// <para>
/// <b>Rotation is not recomputed.</b> The room is built at turn 0 only; its
/// other turns are the same answer permuted (<see cref="RoomNav.Turned"/>),
/// which a fact checks against building the room turned.
/// </para>
/// </remarks>
public static class RoomNavBuilder
{
    /// <summary>How close a brush's bounds must come to a socket's plug box to be the plug.</summary>
    private const float PlugTolerance = 0.01f;

    /// <summary>Builds a room's navigation from its compiled BSP.</summary>
    /// <param name="definition">The room.</param>
    /// <param name="bsp">The room's compiled BSP, room-local, plugs in.</param>
    /// <param name="pois">The room's points of interest (<see cref="RoomPois.Extract"/>).</param>
    /// <param name="role">The room's transition role.</param>
    /// <param name="settings">The library's navigation settings.</param>
    /// <param name="modelBounds">A prop model's hull by its path, or null when unknown; null leaves props out.</param>
    /// <param name="waterSockets">
    /// The room's water sockets by socket name (<see cref="LibraryRoom.WaterSockets"/>),
    /// or null for none: an open one's doorway holds water up to its level
    /// (<see cref="DoorwayWater"/>).
    /// </param>
    /// <param name="cancellationToken">Cancels the build.</param>
    /// <returns>The room's navigation at turn 0.</returns>
    /// <exception cref="RoomLibraryException">The settings do not fit the room's cell.</exception>
    /// <exception cref="RoomLintException">A point of interest is where its presets cannot be, or names an unknown preset.</exception>
    public static RoomNav Build(
        RoomDefinition definition,
        BspData bsp,
        IReadOnlyList<AuthoredPoi> pois,
        RoomRole role,
        NavSettings settings,
        Func<string, (Vec3 Mins, Vec3 Maxs)?>? modelBounds = null,
        IReadOnlyDictionary<string, RoomWaterSocket>? waterSockets = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bsp);
        return Build(definition, NavGeometry.FromBsp(bsp, modelBounds), pois, role, settings, waterSockets, cancellationToken);
    }

    /// <summary>
    /// Builds a room's navigation from its compiled BSP with its static props
    /// solid: each solid prop's collision (<see cref="NavGeometry.StaticPropSolids"/>),
    /// in the states of the room its <c>room_needs</c> and <c>room_socket</c>
    /// keep it in (<see cref="KeptIn"/>), as the room compile builds it.
    /// </summary>
    /// <param name="definition">The room.</param>
    /// <param name="bsp">The room's compiled BSP, room-local, plugs in.</param>
    /// <param name="pois">The room's points of interest.</param>
    /// <param name="role">The room's transition role.</param>
    /// <param name="settings">The library's navigation settings.</param>
    /// <param name="modelBounds">A model's hull by its path (prop entities' and static props'), or null when unknown.</param>
    /// <param name="modelPieces">A static prop model's collision pieces by its path (<see cref="NavModelBounds.LoadPiecesAsync"/>), or null when unknown.</param>
    /// <param name="props">
    /// The room's static props as its compile read them (each one's
    /// conditions and socket, in the lump's order), or null to keep every
    /// solid prop in every state.
    /// </param>
    /// <param name="waterSockets">The room's water sockets by socket name, or null for none.</param>
    /// <param name="cancellationToken">Cancels the build.</param>
    /// <returns>The room's navigation at turn 0.</returns>
    /// <remarks>
    /// <para>
    /// <b>Why the room's props are in its navigation.</b> A static prop is
    /// solid in the game (the engine collides with its model), but a room was
    /// built from its world brushes and entities only, so the navigation was
    /// open inside every crate and drum of a linked level, and agents planned
    /// routes through them. The whole-map build (<see cref="LevelNavFromBsp"/>)
    /// already makes them solid; this is the same solid, prop by prop.
    /// </para>
    /// <para>
    /// With neither <paramref name="modelBounds"/> nor <paramref name="modelPieces"/>
    /// the props are left out, as the other overload leaves them out.
    /// </para>
    /// </remarks>
    internal static RoomNav Build(
        RoomDefinition definition,
        BspData bsp,
        IReadOnlyList<AuthoredPoi> pois,
        RoomRole role,
        NavSettings settings,
        Func<string, (Vec3 Mins, Vec3 Maxs)?>? modelBounds,
        Func<string, IReadOnlyList<NavPiece>?>? modelPieces,
        RoomStaticProps? props,
        IReadOnlyDictionary<string, RoomWaterSocket>? waterSockets = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bsp);
        NavGeometry geometry = NavGeometry.FromBsp(bsp, modelBounds);
        if (modelBounds is null && modelPieces is null)
        {
            return Build(definition, geometry, pois, role, settings, waterSockets, cancellationToken);
        }

        (IReadOnlyList<IReadOnlyList<NavBrush>> perProp, IReadOnlyList<string> propWarnings) = NavGeometry.StaticPropSolids(bsp, modelBounds, modelPieces);
        List<RoomNavPropSolid> solids = [];
        for (int i = 0; i < perProp.Count; i++)
        {
            RoomProp? prop = props is not null && i < props.Props.Count ? props.Props[i] : null;
            foreach (NavBrush brush in perProp[i])
            {
                solids.Add(new RoomNavPropSolid(brush, prop?.Needs ?? [], prop?.Socket ?? -1));
            }
        }

        NavGeometry withWarnings = new()
        {
            Brushes = geometry.Brushes,
            Obstacles = geometry.Obstacles,
            Ladders = geometry.Ladders,
            Warnings = [.. geometry.Warnings, .. propWarnings],
        };
        return Build(definition, withWarnings, solids, pois, role, settings, waterSockets, cancellationToken);
    }

    /// <summary>Builds a room's navigation from its geometry (room-local, plugs in).</summary>
    /// <param name="definition">The room.</param>
    /// <param name="geometry">The room's geometry; a world brush filling a socket's plug box is that socket's plug.</param>
    /// <param name="pois">The room's points of interest.</param>
    /// <param name="role">The room's transition role.</param>
    /// <param name="settings">The library's navigation settings.</param>
    /// <param name="waterSockets">The room's water sockets by socket name, or null for none (<see cref="DoorwayWater"/>).</param>
    /// <param name="cancellationToken">Cancels the build.</param>
    /// <returns>The room's navigation at turn 0.</returns>
    public static RoomNav Build(
        RoomDefinition definition,
        NavGeometry geometry,
        IReadOnlyList<AuthoredPoi> pois,
        RoomRole role,
        NavSettings settings,
        IReadOnlyDictionary<string, RoomWaterSocket>? waterSockets = null,
        CancellationToken cancellationToken = default) =>
        Build(definition, geometry, [], pois, role, settings, waterSockets, cancellationToken);

    /// <summary>
    /// Builds a room's navigation from its geometry and the solids it keeps
    /// only in some states (its static props, <see cref="KeptIn"/>): the open
    /// grid with the props every socket open keeps, and each socket's cap
    /// with the props that cap keeps.
    /// </summary>
    internal static RoomNav Build(
        RoomDefinition definition,
        NavGeometry geometry,
        IReadOnlyList<RoomNavPropSolid> props,
        IReadOnlyList<AuthoredPoi> pois,
        RoomRole role,
        NavSettings settings,
        IReadOnlyDictionary<string, RoomWaterSocket>? waterSockets,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(geometry);
        ArgumentNullException.ThrowIfNull(props);
        ArgumentNullException.ThrowIfNull(pois);
        ArgumentNullException.ThrowIfNull(settings);
        definition.Validate();

        // The room's own box (17.6): its cell's footprint, its height up; a
        // cube's n x n x n.
        // A room larger than one cell (17.8) has one grid over its whole
        // footprint, n voxels to each of its cells.
        float cell = definition.CellSize;
        int n = settings.CellVoxels(cell);
        int nz = settings.ColumnVoxels(definition);
        NavRegion region = new(0, 0, 0, n * definition.CellsX, n * definition.CellsY, nz, settings.VoxelSize);

        // The plugs, found by their boxes, and everything else.
        int[] plugOf = new int[definition.Sockets.Count];
        Array.Fill(plugOf, -1);
        List<NavBrush> fixedBrushes = [];
        for (int b = 0; b < geometry.Brushes.Count; b++)
        {
            int socket = PlugSocket(definition, geometry.Brushes[b]);
            if (socket >= 0 && plugOf[socket] < 0)
            {
                plugOf[socket] = b;
            }
            else
            {
                fixedBrushes.Add(geometry.Brushes[b]);
            }
        }

        NavGeometry fixedGeometry = new()
        {
            Brushes = fixedBrushes,
            Obstacles = geometry.Obstacles,
            Ladders = geometry.Ladders,
            Warnings = geometry.Warnings,
        };
        NavRecordTable records = new();
        NavGeometry open = fixedGeometry.With(
            [.. Outside(definition, capped: -1), .. DoorwayWater(definition, waterSockets, capped: -1), .. PropsKept(definition, props, capped: -1)]);
        NavGrid grid = NavClearanceBuilder.Build(open, region, settings, records, cancellationToken);
        IReadOnlyList<NavBrush> overhang = NavClearanceBuilder.OverhangBrushes(open);

        List<RoomNavSocket> sockets = [];
        for (int s = 0; s < definition.Sockets.Count; s++)
        {
            List<NavBrush> shut =
                [.. Outside(definition, capped: s), .. DoorwayWater(definition, waterSockets, capped: s), .. PropsKept(definition, props, capped: s)];
            if (plugOf[s] >= 0)
            {
                shut.Add(geometry.Brushes[plugOf[s]]);
            }

            NavGrid capped = NavClearanceBuilder.Build(fixedGeometry.With(shut), region, settings, records, cancellationToken);
            List<NavCapChange> changes = [];
            for (int v = 0; v < grid.Keys.Length; v++)
            {
                if (grid.Keys[v] != capped.Keys[v])
                {
                    changes.Add(new NavCapChange(v, capped.Keys[v]));
                }
            }

            sockets.Add(new RoomNavSocket(changes, DoorPoint(definition, definition.Sockets[s], grid)));
        }

        return new RoomNav
        {
            CellSize = cell,
            VoxelSize = settings.VoxelSize,
            CellVoxels = n,
            ColumnVoxels = nz,
            CellsX = definition.CellsX,
            CellsY = definition.CellsY,
            Slots = definition.Kit.Slots,
            FloorNormalZ = settings.FloorNormalZ,
            StepHeight = settings.StepHeight,
            JumpHeight = settings.JumpHeight,
            JumpDistance = settings.JumpDistance,
            WaterCost = settings.WaterCost,
            LadderCost = settings.LadderCost,
            Turn = 0,
            Role = role,
            Agents = settings.Agents,
            Sockets = definition.Sockets,
            Pois = PlacePois(definition, pois, settings, grid, overhang),
            Records = records.Records,
            Columns = NavColumns.Of(grid),
            SocketData = sockets,
            Obstacles = [.. geometry.Obstacles.Select(o => new RoomNavObstacle(o.ClassName, o.TargetName, o.HammerId, o.Kind, o.Bounds))],
            Brushes = [.. overhang.Select(b => b.PlaneFloats())],
            Warnings = geometry.Warnings,
        };
    }

    /// <summary>
    /// Whether an agent fits in a voxel of a grid: its record's corners and
    /// overhanging brushes, the reader's own test.
    /// </summary>
    /// <param name="grid">The grid.</param>
    /// <param name="overhang">The overhanging brushes its records name.</param>
    /// <param name="x">The voxel along x.</param>
    /// <param name="y">Along y.</param>
    /// <param name="z">Along z.</param>
    /// <param name="agent">The agent.</param>
    /// <returns>True when it fits.</returns>
    public static bool Fits(NavGrid grid, IReadOnlyList<NavBrush> overhang, int x, int y, int z, NavAgentSpec agent)
    {
        ArgumentNullException.ThrowIfNull(grid);
        ArgumentNullException.ThrowIfNull(overhang);
        ArgumentNullException.ThrowIfNull(agent);
        byte[] record = grid.Record(x, y, z, agent.ClipClass);
        NavBox voxel = grid.Region.Voxel(x, y, z);
        double r = agent.Width * 0.5;
        if (Nav3dClearance.CornersBlock(record, r, agent.Height, voxel.MaxZ, []))
        {
            return false;
        }

        NavBox swept = new(voxel.MinX - r, voxel.MinY - r, voxel.MinZ, voxel.MaxX + r, voxel.MaxY + r, voxel.MaxZ + agent.Height);
        for (int i = 0; i < Nav3dClearance.BrushCount(record); i++)
        {
            if (overhang[Nav3dClearance.Brush(record, i)].Overlaps(swept))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The solids of the props a state of the room keeps (<see cref="KeptIn"/>).</summary>
    private static IEnumerable<NavBrush> PropsKept(RoomDefinition definition, IReadOnlyList<RoomNavPropSolid> props, int capped) =>
        props.Where(p => KeptIn(definition, p.Needs, p.Socket, capped)).Select(p => p.Brush);

    /// <summary>
    /// Whether a static prop is in the level in a state of the room:
    /// <paramref name="capped"/> names the one socket shut, or -1 for every
    /// socket open, as the navigation's states are.
    /// </summary>
    /// <param name="definition">The room.</param>
    /// <param name="needs">The prop's <c>room_needs</c> conditions, in the room's authored frame.</param>
    /// <param name="socket">The socket the prop is furniture of (<c>room_socket</c>), or -1.</param>
    /// <param name="capped">The socket shut, or -1.</param>
    /// <returns>True when the link would keep it there.</returns>
    /// <remarks>
    /// <para>
    /// <b>The link's rule, where the room can know it.</b> A state has every
    /// socket joined but the capped one, so <c>joined_&lt;socket&gt;</c> holds
    /// for every socket but that one, and <c>joined_&lt;side&gt;</c> when some
    /// other socket on that side is joined; socket furniture is dropped at a
    /// cap. A capped doorway's panel (<c>!joined_</c>) is then in that cap's
    /// state only, and a joined doorway's dressing in the open one.
    /// </para>
    /// <para>
    /// <b>Where it cannot, solid.</b> Whether a neighbour cell holds a room
    /// depends on the level, which a room is built without; such a condition
    /// counts as holding, so the prop is solid in the navigation wherever it
    /// may be in the game. At a joint the link keeps only one side's socket
    /// furniture, and the room cannot know which, so its own is kept there.
    /// Both err as the props' shells do (<see cref="NavGeometry.StandingShell"/>):
    /// the navigation may block more than the game, never less.
    /// </para>
    /// </remarks>
    internal static bool KeptIn(RoomDefinition definition, IReadOnlyList<RoomNeed> needs, int socket, int capped)
    {
        if (socket >= 0 && socket == capped)
        {
            return false;
        }

        foreach (RoomNeed need in needs)
        {
            bool value;
            if (need.Socket >= 0)
            {
                value = need.Socket != capped;
            }
            else if (need.Joined)
            {
                value = false;
                for (int s = 0; s < definition.Sockets.Count; s++)
                {
                    value |= s != capped && LevelLinker.SideOf(definition.Sockets[s].Facing) == need.Direction;
                }
            }
            else
            {
                continue;
            }

            if (value == need.Negated)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The water in each open water socket's doorway: the socket's plug box,
    /// from its floor up to the declared level (the whole box when the
    /// level is at or above the door's top), as water. <paramref name="capped"/>
    /// names the one socket shut, or -1 for every socket open.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why the room assumes it.</b> A room is built with its plugs in, and
    /// its open state takes the plug out and assumes what a joint puts there
    /// (<see cref="Outside"/>). At an ordinary door that is air. At a water
    /// socket it is water: the joint rule lets a water socket meet only
    /// another water socket at the same level, the link carves the doorway's
    /// water leaves up to that level, and the flattened level's compile fills
    /// both plug boxes with water to it. Assuming air there left the
    /// doorway's voxels dry in the stitched navigation (no water flag, dry
    /// cost) where the flattened level's grid had them wet; the samples'
    /// equivalence facts found it.
    /// </para>
    /// <para>
    /// Only the room's own plug box: the navigation covers the room's cell,
    /// and the neighbour's half of the doorway is in the neighbour's cell,
    /// which its own navigation, built the same way, covers. The contents are
    /// water's whatever the declared material: the grid reads water and
    /// slime alike (<see cref="Nav3dFormat.WaterContents"/>), and neither is
    /// solid to any agent. A capped water socket keeps its plug, so its
    /// doorway is solid and holds no water.
    /// </para>
    /// </remarks>
    internal static List<NavBrush> DoorwayWater(
        RoomDefinition definition, IReadOnlyDictionary<string, RoomWaterSocket>? waterSockets, int capped)
    {
        List<NavBrush> water = [];
        if (waterSockets is null || waterSockets.Count == 0)
        {
            return water;
        }

        for (int s = 0; s < definition.Sockets.Count; s++)
        {
            if (s == capped || !waterSockets.TryGetValue(definition.Sockets[s].Name, out RoomWaterSocket? socket))
            {
                continue;
            }

            Box plug = RoomLinter.SealBox(definition, definition.Sockets[s], definition.CellSize);
            float top = Math.Min(socket.Level, plug.Maxs.Z);
            if (top > plug.Mins.Z)
            {
                water.Add(NavBrush.Box(plug.Mins, new Vec3(plug.Maxs.X, plug.Maxs.Y, top), WaterContents));
            }
        }

        return water;
    }

    /// <summary>The contents a doorway's water takes: <c>CONTENTS_WATER</c>.</summary>
    private const int WaterContents = 0x20;

    /// <summary>
    /// The solid the room assumes beyond its cell: a thick slab past each of
    /// the six faces (the top one at the room's own height); but past a wall
    /// with an open socket, only the
    /// neighbour's side of that wall, <c>wall_depth</c> deep, with the same
    /// opening, and nothing beyond it (the neighbour's room, open near its
    /// door). <paramref name="capped"/> names the one socket shut, or -1 for
    /// every socket open.
    /// </summary>
    /// <remarks>
    /// Nothing, rather than solid, past the neighbour's wall: that is what the
    /// neighbour's room is near a door it lets agents through. The jambs of
    /// both walls dominate anything farther, so the assumption decides no
    /// record where a room keeps its doorway clear.
    /// </remarks>
    internal static List<NavBrush> Outside(RoomDefinition definition, int capped)
    {
        // The footprint's far sides (17.8): the cell itself for a room of one
        // cell, whose boxes are then the ones it always had.
        float cx = definition.SpanX;
        float cy = definition.SpanY;
        float h = definition.Height;
        float big = (2 * Math.Max(Math.Max(cx, cy), h)) + 4096;
        float depth = definition.Kit.Depth;
        int solid = 1;
        List<NavBrush> boxes =
        [
            NavBrush.Box(new Vec3(-big, -big, -big), new Vec3(cx + big, cy + big, 0), solid),
            NavBrush.Box(new Vec3(-big, -big, h), new Vec3(cx + big, cy + big, h + big), solid),
        ];

        foreach (RoomFacing facing in Enum.GetValues<RoomFacing>())
        {
            List<Box> open = [];
            for (int s = 0; s < definition.Sockets.Count; s++)
            {
                if (definition.Sockets[s].Facing == facing && s != capped)
                {
                    open.Add(RoomLinter.SealBox(definition, definition.Sockets[s], definition.CellSize));
                }
            }

            (int axis, bool high) = facing switch
            {
                RoomFacing.PositiveX => (0, true),
                RoomFacing.NegativeX => (0, false),
                RoomFacing.PositiveY => (1, true),
                _ => (1, false),
            };

            float face = axis == 0 ? cx : cy;
            float along = axis == 0 ? cy : cx;
            (float nearLo, float nearHi) = high ? (face, face + depth) : (-depth, 0f);
            if (open.Count == 0)
            {
                boxes.Add(Slab(axis, high ? face : -big, high ? face + big : 0, -big, along + big, -big, along + big));
                continue;
            }

            // The neighbour's side of the wall, cut by every open door on
            // this face: the strips between and beside the doors, then the
            // parts below and above each. One door gives the four boxes a
            // room of one cell always had, in their order.
            open.Sort((a, b) => (axis == 0 ? a.Mins.Y : a.Mins.X).CompareTo(axis == 0 ? b.Mins.Y : b.Mins.X));
            float from = -big;
            foreach (Box plug in open)
            {
                float u0 = axis == 0 ? plug.Mins.Y : plug.Mins.X;
                boxes.Add(Slab(axis, nearLo, nearHi, from, u0, -big, along + big));
                from = axis == 0 ? plug.Maxs.Y : plug.Maxs.X;
            }

            boxes.Add(Slab(axis, nearLo, nearHi, from, along + big, -big, along + big));
            foreach (Box plug in open)
            {
                (float u0, float u1) = axis == 0 ? (plug.Mins.Y, plug.Maxs.Y) : (plug.Mins.X, plug.Maxs.X);
                boxes.Add(Slab(axis, nearLo, nearHi, u0, u1, -big, plug.Mins.Z));
                boxes.Add(Slab(axis, nearLo, nearHi, u0, u1, plug.Maxs.Z, along + big));
            }
        }

        return boxes;
    }

    /// <summary>A box given its range along a horizontal axis, the other horizontal axis and z.</summary>
    private static NavBrush Slab(int axis, float aLo, float aHi, float bLo, float bHi, float zLo, float zHi) =>
        axis == 0
            ? NavBrush.Box(new Vec3(aLo, bLo, zLo), new Vec3(aHi, bHi, zHi), 1)
            : NavBrush.Box(new Vec3(bLo, aLo, zLo), new Vec3(bHi, aHi, zHi), 1);

    /// <summary>Which socket's plug box a brush fills, or -1.</summary>
    private static int PlugSocket(RoomDefinition definition, NavBrush brush)
    {
        for (int s = 0; s < definition.Sockets.Count; s++)
        {
            Box plug = RoomLinter.SealBox(definition, definition.Sockets[s], definition.CellSize);
            if (Math.Abs(brush.MinX - plug.Mins.X) <= PlugTolerance && Math.Abs(brush.MinY - plug.Mins.Y) <= PlugTolerance
                && Math.Abs(brush.MinZ - plug.Mins.Z) <= PlugTolerance && Math.Abs(brush.MaxX - plug.Maxs.X) <= PlugTolerance
                && Math.Abs(brush.MaxY - plug.Maxs.Y) <= PlugTolerance && Math.Abs(brush.MaxZ - plug.Maxs.Z) <= PlugTolerance)
            {
                return s;
            }
        }

        return -1;
    }

    /// <summary>
    /// A door's point: on the cell face at the opening's middle, on the floor
    /// of the doorway's middle column (the plug's bottom when the doorway has
    /// no floor a player stands on).
    /// </summary>
    internal static Vec3 DoorPoint(RoomDefinition definition, RoomSocket socket, NavGrid grid)
    {
        // On the footprint's side at the socket's cell edge (17.8): the
        // cell's own face for a room of one cell.
        Box plug = RoomLinter.SealBox(definition, socket, definition.CellSize);
        int nx = grid.Region.SizeX, ny = grid.Region.SizeY;
        double s = grid.Region.VoxelSize;
        float middleX = (plug.Mins.X + plug.Maxs.X) / 2;
        float middleY = (plug.Mins.Y + plug.Maxs.Y) / 2;
        (float px, float py, int vx, int vy) = socket.Facing switch
        {
            RoomFacing.PositiveX => (definition.SpanX, middleY, nx - 1, VoxelOf(middleY, s, ny)),
            RoomFacing.NegativeX => (0f, middleY, 0, VoxelOf(middleY, s, ny)),
            RoomFacing.PositiveY => (middleX, definition.SpanY, VoxelOf(middleX, s, nx), ny - 1),
            _ => (middleX, 0f, VoxelOf(middleX, s, nx), 0),
        };

        float floor = plug.Mins.Z;
        for (int z = 0; z < grid.Region.SizeZ; z++)
        {
            NavVoxelKey key = grid[vx, vy, z];
            if ((key.Flags & Nav3dLeafFlags.GroundedPlayer) != 0)
            {
                floor = key.PlayerFloorZ;
                break;
            }
        }

        return new Vec3(px, py, floor);
    }

    /// <summary>Checks each point against the presets it applies to, and turns it into the stored form.</summary>
    private static List<RoomNavPoi> PlacePois(
        RoomDefinition definition, IReadOnlyList<AuthoredPoi> pois, NavSettings settings, NavGrid grid, IReadOnlyList<NavBrush> overhang)
    {
        List<RoomNavPoi> placed = [];
        uint all = settings.Agents.Count == 32 ? uint.MaxValue : (1u << settings.Agents.Count) - 1;
        foreach (AuthoredPoi poi in pois)
        {
            string who = $"room \"{definition.Name}\": {RoomPois.Entity} {poi.Id} at ({Fmt(poi.Origin)})";
            uint mask = 0;
            foreach (string name in poi.Agents)
            {
                int found = -1;
                for (int a = 0; a < settings.Agents.Count; a++)
                {
                    if (settings.Agents[a].Name == name)
                    {
                        found = a;
                    }
                }

                if (found < 0)
                {
                    throw new RoomLintException(
                        $"{who} applies to agent \"{name}\", which the library's {NavSettings.AgentsKey} does not name"
                        + $" ({string.Join(", ", settings.Agents.Select(x => x.Name))}).");
                }

                mask |= 1u << found;
            }

            if (mask == 0)
            {
                mask = all;
            }

            bool arrival = poi.Type == RoomPois.ArrivalType;
            if (arrival)
            {
                int player = settings.PlayerAgent;
                if (player < 0)
                {
                    throw new RoomLintException($"{who} is an arrival point, but no agent of the library collides like the player.");
                }

                if (poi.Agents.Count > 0 && mask != 1u << player)
                {
                    throw new RoomLintException(
                        $"{who} is an arrival point, which applies to the player's agent \"{settings.Agents[player].Name}\" alone.");
                }

                mask = 1u << player;
            }

            int x = VoxelOf(poi.Origin.X, grid.Region.VoxelSize, grid.Region.SizeX);
            int y = VoxelOf(poi.Origin.Y, grid.Region.VoxelSize, grid.Region.SizeY);
            int z = VoxelOf(poi.Origin.Z, grid.Region.VoxelSize, grid.Region.SizeZ);
            for (int a = 0; a < settings.Agents.Count; a++)
            {
                if ((mask & (1u << a)) == 0)
                {
                    continue;
                }

                NavAgentSpec agent = settings.Agents[a];
                int at = OnFloorInside(grid, overhang, x, y, z, agent, poi.Origin.Z) ? z + 1 : z;
                if (!Fits(grid, overhang, x, y, at, agent))
                {
                    throw new RoomLintException(
                        $"{who} is where agent \"{agent.Name}\" does not fit (voxel {x} {y} {at} is blocked for it);"
                        + " a point of interest stands where the agents it applies to can stand.");
                }

                if (arrival && !Standing(grid, overhang, x, y, at, agent))
                {
                    throw new RoomLintException(
                        $"{who} is an arrival point off the floor (voxel {x} {y} {at} has no floor under it); a player arrives standing.");
                }
            }

            placed.Add(new RoomNavPoi(poi.Origin, poi.Yaw, poi.HasFacing, poi.Radius, poi.Type, poi.Tags, poi.Name, mask, poi.Id));
        }

        return placed;
    }

    /// <summary>
    /// Whether a point stands on a floor whose top lies inside its voxel
    /// <paramref name="z"/>: that voxel blocked for the agent, the one above
    /// it open, grounded for the agent's class, on a floor recorded within
    /// voxel <paramref name="z"/> and no higher than the point. The grid
    /// stands an agent on such a floor in the voxel above it, with the
    /// floor's height, so the point is checked there.
    /// </summary>
    /// <remarks>
    /// A kit whose wall depth is not a whole number of voxels (wall_depth 8
    /// under nav_voxel_size 16) puts every floor's top inside a voxel: the
    /// floor slab fills z 0 to 8, the voxel from 0 to 16 is blocked, and the
    /// agents stand in the voxel from 16 on a floor recorded at 8, as the
    /// door points do. A point placed on that floor, at z 8, is in the
    /// blocked voxel by its height alone; this is the voxel the grid stands
    /// it in. A floor on a voxel face (wall_depth 16) never takes this path:
    /// a point on it is in the open voxel above already.
    /// </remarks>
    private static bool OnFloorInside(NavGrid grid, IReadOnlyList<NavBrush> overhang, int x, int y, int z, NavAgentSpec agent, float pointZ)
    {
        if (z + 1 >= grid.Region.SizeZ || Fits(grid, overhang, x, y, z, agent) || !Fits(grid, overhang, x, y, z + 1, agent))
        {
            return false;
        }

        NavVoxelKey above = grid[x, y, z + 1];
        bool player = agent.ClipClass == Nav3dClipClass.Player;
        if ((above.Flags & (player ? Nav3dLeafFlags.GroundedPlayer : Nav3dLeafFlags.GroundedNpc)) == 0)
        {
            return false;
        }

        double floor = player ? above.PlayerFloorZ : above.NpcFloorZ;
        double bottom = grid.Region.OriginZ + (z * grid.Region.VoxelSize);
        return floor > bottom && floor <= pointZ + FloorTolerance;
    }

    /// <summary>How far below a recorded floor a point may stand and still be on it: the brush's float top against the author's typed height.</summary>
    private const double FloorTolerance = 0.125;

    /// <summary>Whether an agent stands in a voxel: it fits, and the floor under it is walkable or the voxel under it too tight for it.</summary>
    private static bool Standing(NavGrid grid, IReadOnlyList<NavBrush> overhang, int x, int y, int z, NavAgentSpec agent)
    {
        NavVoxelKey key = grid[x, y, z];
        bool player = agent.ClipClass == Nav3dClipClass.Player;
        if ((key.Flags & (player ? Nav3dLeafFlags.GroundedPlayer : Nav3dLeafFlags.GroundedNpc)) != 0)
        {
            return (key.Flags & (player ? Nav3dLeafFlags.WalkablePlayer : Nav3dLeafFlags.WalkableNpc)) != 0;
        }

        return z > 0 && !Fits(grid, overhang, x, y, z - 1, agent);
    }

    /// <summary>The voxel holding a coordinate: half-open voxels, the cell's far face counted in its last voxel.</summary>
    internal static int VoxelOf(float coordinate, double voxel, int n) =>
        (int)Math.Clamp(Math.Floor(coordinate / voxel), 0, n - 1);

    private static string Fmt(Vec3 v) =>
        string.Create(CultureInfo.InvariantCulture, $"{v.X:0.###} {v.Y:0.###} {v.Z:0.###}");
}

/// <summary>
/// One solid of a room's static prop for its navigation: a piece of the
/// prop's collision, with the conditions and socket that decide which of
/// the room's states keep it (<see cref="RoomNavBuilder.KeptIn"/>).
/// </summary>
/// <param name="Brush">The solid, room-local.</param>
/// <param name="Needs">The prop's <c>room_needs</c> conditions; none keeps it everywhere.</param>
/// <param name="Socket">The socket it is furniture of, or -1.</param>
internal readonly record struct RoomNavPropSolid(NavBrush Brush, IReadOnlyList<RoomNeed> Needs, int Socket);
