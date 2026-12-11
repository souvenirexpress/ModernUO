using System;
using System.Buffers;
using Server.Accounting;
using Server.Mobiles;
using Server.Network;

namespace Server.Engines.ImageWorld;

// Map32 and its native files stay immutable. Each temporary map uses its own
// patched land blocks, one player, and one frozen movement mask until logout.
public static class PictureRegionSystem
{
    private const int First = 33;
    private const string ReturnTag = "Abadoria.TestPicture.";
    private static readonly Slot[] Slots = new Slot[4];

    private sealed class Slot(Map map)
    {
        public readonly Map Map = map;
        public Mobile Owner;
        public ImageWorldGeometry Geometry;
        public long NextUse;
    }

    internal static unsafe void Register()
    {
        if (!ImageWorldSystem.StartEnabled || Environment.GetEnvironmentVariable("ABADORIA_TEST_PICTURES") != "true")
        {
            return;
        }

        for (var i = 0; i < Slots.Length; i++)
        {
            var id = First + i;
            if (Map.Maps[id] != null)
            {
                throw new InvalidOperationException("Test picture map already registered.");
            }
            var map = new Map(id, id, ImageWorldGeometry.MapId, 256, 256, 0, $"Testbild{id}", MapRules.TrammelRules);
            Map.Maps[id] = map;
            Map.AllMaps.Add(map);
            Slots[i] = new Slot(map);
        }
        EventSink.Disconnected += Leave;
        IncomingExtendedCommandPackets.RegisterExtended(0x82, true, &Receive);
    }

    public static bool IsPreview(Map map) =>
        map != null && (uint)(map.MapID - First) < Slots.Length && Slots[map.MapID - First]?.Map == map;

    public static bool CheckMovement(Mobile player, Map map, Point3D from, Direction direction, out int z)
    {
        var slot = Slots[map.MapID - First];
        var to = from;
        Server.Movement.Movement.Offset(direction, ref to);
        z = from.Z;
        return slot.Owner == player && slot.Geometry != null && slot.Geometry.TryStep(from, to.X - from.X, to.Y - from.Y, out z);
    }

    internal static void Leave(Mobile player)
    {
        if (Slots[0] == null || player?.Account is not Account account)
        {
            return;
        }
        foreach (var slot in Slots)
        {
            if (slot.Owner == player)
            {
                slot.Owner = null;
                slot.Geometry = null;
            }
        }

        var key = ReturnTag + player.Serial.Value;
        var saved = account.GetTag(key);
        if (IsPreview(player.Map))
        {
            var target = ImageWorldSystem.Geometry.Start;
            if (saved?.Split(',') is [var a, var b] && int.TryParse(a, out var x) && int.TryParse(b, out var y) &&
                ImageWorldSystem.Geometry.TryCell(x, y, out var z))
            {
                target = new Point3D(x, y, z);
            }
            player.MoveToWorld(target, ImageWorldSystem.SceneMap);
        }
        if (saved != null)
        {
            account.RemoveTag(key);
        }
    }

    private static void Receive(NetState state, SpanReader reader)
    {
        if (state.Mobile is not PlayerMobile player || player.Account is not Account account || reader.Remaining == 0)
        {
            return;
        }
        var op = reader.ReadByte();
        if (op == 0 && reader.Remaining == 0 && IsPreview(player.Map))
        {
            Leave(player);
            return;
        }

        if (op != 1 || reader.Remaining != ImageWorldGeometry.PictureBytes || player.Map != ImageWorldSystem.SceneMap ||
            !ImageWorldSystem.Geometry.Contains(player.Location) || !player.Alive || player.Holding != null)
        {
            state.Send(new byte[] { 0xBF, 0, 6, 0, 0x82, 1 });
            return;
        }
        var now = Environment.TickCount64;
        foreach (var slot in Slots)
        {
            if (slot.Owner != null || slot.NextUse > now)
            {
                continue;
            }
            slot.NextUse = now + 3000;
            var geometry = ImageWorldGeometry.FromPicture(reader.Buffer[reader.Position..]);
            if (geometry == null)
            {
                state.Send(new byte[] { 0xBF, 0, 6, 0, 0x82, 1 });
                return;
            }

            for (var bx = 0; bx < 32; bx++)
            {
                for (var by = 0; by < 32; by++)
                {
                    var block = new LandTile[64];
                    for (var i = 0; i < block.Length; i++)
                    {
                        var open = geometry.TryCell(bx * 8 + i % 8, by * 8 + i / 8, out var z);
                        block[i] = new LandTile((short)(open ? 3 : 0xA8), (sbyte)z);
                    }
                    slot.Map.Tiles.SetLandBlock(bx, by, block);
                }
            }

            account.SetTag(ReturnTag + player.Serial.Value, $"{player.X},{player.Y}");
            slot.Owner = player;
            slot.Geometry = geometry;
            player.MoveToWorld(geometry.Start, slot.Map);
            return; // Normal map change packet acknowledges success.
        }
        state.Send(new byte[] { 0xBF, 0, 6, 0, 0x82, 2 });
    }
}
