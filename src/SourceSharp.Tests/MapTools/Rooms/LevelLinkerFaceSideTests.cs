//========= Copyright Valve Corporation, All rights reserved. ============//
//
// Inspired by and based on the Half-Life 2 Source SDK 2013 by Valve:
// https://github.com/ValveSoftware/source-sdk-2013
//
//=============================================================================//

using SourceSharp.MapFormats.Bsp;
using SourceSharp.MapFormats.Bsp.Structs;
using SourceSharp.MapGen.Rooms;
using SourceSharp.MapTools.Options;
using SourceSharp.MapTools.Rooms;

using Xunit;

namespace SourceSharp.Tests.MapTools.Rooms;

/// <summary>
/// A linked face's side flag agrees with the node it is filed on, in every
/// face lump the link writes, as vbsp writes it: a face on its node's plane
/// says side 0, one on the node plane's pair says side 1.
/// </summary>
/// <remarks>
/// The engine draws a node's faces only when the eye is on the side the flag
/// names, so a face whose flag disagrees with its plane is culled from the
/// side it faces and drawn from behind. The link files every node on the even
/// half of its plane pair and keeps each face's own orientation; a turned room
/// (90, 180, 270) stores some pairs swapped, which moves a face to the other
/// half of its pair. Before the link set the flag from the face's linked plane
/// it kept the room's flag, so every such face of a turned room was culled from
/// inside the room (the game's level 1 seed 1: 1,063 of 3,312 faces).
/// </remarks>
public sealed class LevelLinkerFaceSideTests(Rooms3x3Fixture fixture) : IClassFixture<Rooms3x3Fixture>
{
    /// <summary>
    /// The 3x3 sample turned whole (each turn) and at random (seeded levels):
    /// no node's face is on the wrong side of it, and each level has faces on
    /// their node's pair plane, so the check met the faces a turn moves.
    /// </summary>
    [Fact]
    public async Task ATurnedRoomsFacesAreOnTheSideTheirNodeSays()
    {
        foreach (string name in (string[])["rooms3x3_turn1", "rooms3x3_turn2", "rooms3x3_turn3", "seed_1", "seed_9"])
        {
            Rooms3x3Case found = Rooms3x3Fixture.Cases.Single(c => c.Name == name);
            LevelGrid level = LevelYaml.Parse(found.Arrangement.LevelYaml(name, Rooms3x3Sample.LibraryFromLevels), name);
            LevelLayout layout = level.ToLayout(n => fixture.Library.Find(n)?.Definition, fixture.Library.CellSize, fixture.Library.Kit);
            Assert.Contains(layout.Rooms, r => r.Placement.Rotation != 0);
            BspData linked = (await LevelLinker.LinkAsync(layout, fixture.Library, fixture.Context(name))).Bsp;

            FaceSideCount count = FaceSideCount.Of(linked, BspLump.Faces);
            Assert.True(count.Wrong == 0, $"{name}: {count}");
            Assert.True(count.OnPair > 0, $"{name}: no face on its node's pair plane ({count})");
        }
    }

    /// <summary>
    /// A level of rooms lit in both ranges, each at a turn: the LDR and the
    /// HDR face lumps (the one an HDR client draws from) both have every face
    /// on the side its node says.
    /// </summary>
    [Fact]
    public async Task BothFaceLumpsOfALitTurnedLevelAreOnTheSideTheirNodeSays()
    {
        VradOptions both = RoomLightHarness.Options with { Range = VradLightingRange.Both };
        RoomLibrary lit = await RoomLightHarness.CompileAsync(LitRoomsFixture.Library, options: both);
        BspData linked = (await RoomLightHarness.LinkAsync(lit, RoomPropHarness.Level("hub@90, other@270", "other@0, hub@180"))).Bsp;

        foreach (BspLump lump in (BspLump[])[BspLump.Faces, BspLump.FacesHdr])
        {
            FaceSideCount count = FaceSideCount.Of(linked, lump);
            Assert.True(count.Wrong == 0, $"{lump}: {count}");
            Assert.True(count.OnPair > 0, $"{lump}: no face on its node's pair plane ({count})");
        }
    }

    /// <summary>How a face lump's node faces stand against their nodes.</summary>
    /// <param name="Faces">The faces some node files.</param>
    /// <param name="OnPair">Of those, the ones on the node plane's pair (side 1 by right).</param>
    /// <param name="Wrong">Of those, the ones whose side flag disagrees, or on a plane neither the node's nor its pair.</param>
    private readonly record struct FaceSideCount(int Faces, int OnPair, int Wrong)
    {
        /// <summary>Reads every node's faces from <paramref name="lump"/>, independently of the linker.</summary>
        public static FaceSideCount Of(BspData bsp, BspLump lump)
        {
            ReadOnlySpan<DFace> faces = BspStructView.As<DFace>(bsp[lump]);
            ReadOnlySpan<DNode> nodes = BspStructView.As<DNode>(bsp[BspLump.Nodes]);
            Assert.False(faces.IsEmpty, $"{lump} is empty");
            int total = 0, onPair = 0, wrong = 0;
            foreach (DNode node in nodes)
            {
                for (int f = node.FirstFace; f < node.FirstFace + node.NumFaces; f++)
                {
                    DFace face = faces[f];
                    total++;
                    if (face.PlaneNum == node.PlaneNum)
                    {
                        wrong += face.Side == 0 ? 0 : 1;
                    }
                    else if (face.PlaneNum == (node.PlaneNum ^ 1))
                    {
                        onPair++;
                        wrong += face.Side == 1 ? 0 : 1;
                    }
                    else
                    {
                        wrong++;
                    }
                }
            }

            return new FaceSideCount(total, onPair, wrong);
        }
    }
}
