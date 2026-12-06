//========= Copyright Valve Corporation, All rights reserved. ============//
//
// Inspired by and based on the Half-Life 2 Source SDK 2013 by Valve:
// https://github.com/ValveSoftware/source-sdk-2013
//
//=============================================================================//

using SourceSharp.MapFormats.Geometry;
using SourceSharp.MapFormats.Nav;
using SourceSharp.MapFormats.Text;

using SourceSharp.MapTools.Bsp;
using SourceSharp.MapTools.Options;
using SourceSharp.MapTools.Nav;
using SourceSharp.MapTools.Rooms;

using SourceSharp.Tests.MapTools.Rooms;

using Xunit;

namespace SourceSharp.Tests.MapTools.Nav;

/// <summary>
/// A room's static props in its navigation, as the room library compile
/// builds it: a solid prop leaves no walkable voxel inside its hull, a
/// capped doorway's panel is solid only in its socket's cap, a joined
/// doorway's dressing only while the socket is open, socket furniture goes
/// at its cap, and a condition on a neighbour cell keeps the prop solid in
/// every state.
/// </summary>
public sealed class RoomNavStaticPropsTests
{
    /// <summary>Where the facts stand a box: one voxel column (x 128 to 144, y 128 to 144), on the hub's floor.</summary>
    private static readonly Vec3 BoxAt = new(136, 136, 16);

    /// <summary>The voxel column the box fills.</summary>
    private const int Column = 8;

    /// <summary>The voxels the box fills upwards: z 16 to 48.</summary>
    private static readonly int[] Inside = [1, 2];

    /// <summary>
    /// A solid static prop in a room: no voxel inside its hull is walkable in
    /// the room's navigation, where the same room without it walks there.
    /// </summary>
    [Fact]
    public async Task AStaticPropLeavesNoWalkableVoxelInsideItsHull()
    {
        RoomNav bare = await HubNavAsync();
        RoomNav propped = await HubNavAsync(RoomPropHarness.Prop(700, RoomPropHarness.BoxModel, BoxAt, "0 0 0", ("solid", "6")));

        Assert.True(WalkableInside(bare, []) > 0, "the room without the prop walks where the prop would stand");
        Assert.Equal(0, WalkableInside(propped, []));
    }

    /// <summary>
    /// A prop kept only where its socket is capped (<c>room_needs !joined_east</c>,
    /// a capped doorway's panel) is open in the room's open grid and solid in
    /// the east socket's cap, and another socket's cap leaves it open.
    /// </summary>
    [Fact]
    public async Task ACappedDoorwaysPanelIsSolidOnlyInItsSocketsCap()
    {
        RoomNav nav = await HubNavAsync(RoomPropHarness.Prop(700, RoomPropHarness.BoxModel, BoxAt, "0 0 0", ("solid", "6"), ("room_needs", "!joined_east"), ("disableshadows", "1")));

        Assert.True(WalkableInside(nav, []) > 0, "open, the panel is not there");
        Assert.Equal(0, WalkableInside(nav, Cap(nav, "east")));
        Assert.True(WalkableInside(nav, Cap(nav, "west")) > 0, "the west cap keeps the east socket joined");
    }

    /// <summary>
    /// A prop kept only where its socket is joined (<c>room_needs joined_east</c>,
    /// a joined doorway's dressing) is solid in the open grid and open once
    /// the east socket is capped.
    /// </summary>
    [Fact]
    public async Task AJoinedDoorwaysDressingIsSolidUntilItsSocketIsCapped()
    {
        RoomNav nav = await HubNavAsync(RoomPropHarness.Prop(700, RoomPropHarness.BoxModel, BoxAt, "0 0 0", ("solid", "6"), ("room_needs", "joined_east"), ("disableshadows", "1")));

        Assert.Equal(0, WalkableInside(nav, []));
        Assert.True(WalkableInside(nav, Cap(nav, "east")) > 0, "capped, the dressing is gone");
        Assert.Equal(0, WalkableInside(nav, Cap(nav, "west")));
    }

    /// <summary>Socket furniture is in every state of the room but its own socket's cap.</summary>
    [Fact]
    public void SocketFurnitureIsDroppedAtItsSocketsCap()
    {
        RoomDefinition hub = RoomPropHarness.Hub;
        int east = Socket(hub, "east");
        int west = Socket(hub, "west");

        Assert.True(RoomNavBuilder.KeptIn(hub, [], east, capped: -1));
        Assert.True(RoomNavBuilder.KeptIn(hub, [], east, capped: west));
        Assert.False(RoomNavBuilder.KeptIn(hub, [], east, capped: east));
    }

    /// <summary>
    /// A condition on a neighbour cell, which a room built alone cannot know,
    /// keeps the prop in every state, negated or not: the navigation may
    /// block more than the game, never less.
    /// </summary>
    [Fact]
    public void ANeighbourCellConditionKeepsThePropInEveryState()
    {
        RoomDefinition hub = RoomPropHarness.Hub;
        Assert.True(RoomNeeds.TryParse("!northeast", out List<RoomNeed> empty, out _));
        Assert.True(RoomNeeds.TryParse("northeast", out List<RoomNeed> full, out _));
        for (int capped = -1; capped < hub.Sockets.Count; capped++)
        {
            Assert.True(RoomNavBuilder.KeptIn(hub, empty, -1, capped));
            Assert.True(RoomNavBuilder.KeptIn(hub, full, -1, capped));
        }
    }

    /// <summary>The hub's navigation as <see cref="RoomLibraryCompiler"/> builds it, with the given entities in the hub, against the harness's models.</summary>
    private static async Task<RoomNav> HubNavAsync(params VmfChunk[] entities)
    {
        VmfDocument library = RoomPropHarness.Library([.. entities.Select(e => (0, e))]);
        IReadOnlyList<LibraryRoom> rooms = RoomLibraryVmf.Split(library);
        VbspContext context = await RoomPropHarness.ContextAsync();
        List<RoomCompileOutcome> delivered = [];
        await RoomLibraryCompiler.CompileAsync(
            rooms,
            new RoomLibraryCompileSettings(VbspOptions.Default, context.Content) { Nav = NavSettings.Default },
            (outcome, _) =>
            {
                delivered.Add(outcome);
                return ValueTask.CompletedTask;
            });
        RoomCompileOutcome hub = Assert.Single(delivered, o => o.Room.Definition.Name == "hub");
        Assert.Null(hub.Error);
        return hub.Compiled!.Nav!.Base;
    }

    /// <summary>How many voxels of the box's column, inside its hull, a player can stand in, with a socket's cap changes applied.</summary>
    private static int WalkableInside(RoomNav nav, IEnumerable<NavCapChange> changes)
    {
        NavVoxelKey[] keys = nav.Columns.Expand(nav.ColumnVoxels);
        foreach (NavCapChange change in changes)
        {
            keys[change.Voxel] = change.Key;
        }

        int n = nav.CellVoxels * nav.CellsX;
        NavRegion region = new(0, 0, 0, n, nav.CellVoxels * nav.CellsY, nav.ColumnVoxels, nav.VoxelSize);
        return Inside.Count(z => (keys[region.Index(Column, Column, z)].Flags & Nav3dLeafFlags.WalkablePlayer) != 0);
    }

    private static IReadOnlyList<NavCapChange> Cap(RoomNav nav, string socket) =>
        nav.SocketData[nav.Sockets.Select((s, i) => (s, i)).Single(p => p.s.Name == socket).i].Capped;

    private static int Socket(RoomDefinition room, string name) =>
        room.Sockets.Select((s, i) => (s, i)).Single(p => p.s.Name == name).i;
}
