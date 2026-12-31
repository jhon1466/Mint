using Mint.GameServer.Data;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Offline check of the 1.6.0 inventory payload: decodes it the way the client does (HTGame.exe RVA 0x8A41840):
/// header version, CRC, item count, and a stream that must be consumed to exactly NumBits. Field order
/// comes from the 1.6.0 UHT headers (HTItemNetInfo.h, CharacterItemNetInfo.h, ForkItemNetInfo.h).
/// </summary>
internal static class ItemPayloadCheck
{
    // One reliable unpartitioned bunch holds at most 8192 bits; the RPC adds block/argument headers.
    const int MaxPayloadBytes = (8192 - 160) / 8;

    public static bool Run(GameDataManager gameData, Action<string> log)
    {
        bool ok = InventorySystem.MemCrc32("123456789"u8, 0) == 0xCBF43926u; // standard CRC-32 check value
        log($"{(ok ? "PASS" : "FAIL")} item payload CRC-32 reference value");

        // Slots of 1019 with one awakening in the official capture of 27/12: Effect1 and five locked ones.
        const string official = "0110000000000000100001000000000000000000000000000010100010011001100110011010100110110001100010111010001100000000000000000000000000000000000000000001000000000100000000010000000001000000000100000000";
        var slots = new BitWriter();
        InventorySystem.WriteAwakenSlots(slots, InventorySystem.CharacterProgress.Default with { Awaken = 1 });
        var written = new BitReader(slots.ToRawBytes());
        bool same = slots.Position == official.Length && official.All(bit => written.ReadBit() == (bit == '1'));
        log($"{(same ? "PASS" : "FAIL")} awakening slots like the official server");
        ok &= same;

        var characters = gameData.PlayableCharacters;
        int largest = 0, boards = 0;
        for (int start = 0; start < characters.Count; start += 2)
        {
            var batch = characters.Skip(start).Take(2).ToList();
            int first = start;
            byte[] payload = InventorySystem.BuildItemPayload(w =>
            {
                w.WriteUInt16((ushort)batch.Count);
                for (int i = 0; i < batch.Count; i++)
                {
                    var skills = gameData.CharacterAbilities.TryGetValue(batch[i].CharacterId, out var list) ? list : [];
                    InventorySystem.WriteCharacterItemNetInfo(w, batch[i].CharacterId, 1u, (uint)(first + i + 1), 1L,
                        isEquipped: true, skills, InventorySystem.CharacterProgress.Default with { Grid = ModuleSystem.Grid(gameData.Equipment, batch[i].CharacterId, []) });
                }
            });
            boards = Math.Max(boards, payload.Length); // goes in several packets
            ok &= Matches(payload, batch.Select((c, i) => (c.CharacterId, 1u, (uint)(first + i + 1), true)).ToList(), log);
        }
        byte[] forks = InventorySystem.BuildItemPayload(w =>
        {
            w.WriteUInt16(8);
            for (uint i = 1; i <= 8; i++) InventorySystem.WriteForkItemNetInfo(w, new Mint.Database.PlayerFork(InventorySystem.DefaultForkId, i), i, 1L);
        });
        largest = Math.Max(largest, forks.Length);
        ok &= Matches(forks, Enumerable.Range(1, 8)
            .Select(i => (InventorySystem.DefaultForkId, InventorySystem.ForkSolt, (uint)i, false)).ToList(), log);

        bool fits = largest <= MaxPayloadBytes;
        log($"{(ok && fits ? "PASS" : "FAIL")} 1.6.0 item payloads decode exactly ({characters.Count} characters, 8 forks; largest {largest} B, limit {MaxPayloadBytes} B; with board {boards} B)");
        return ok && fits;
    }

    /// <summary>Stacks are written and read back with the client's rules; the largest message must fit one packet.</summary>
    public static bool StacksDecode(IReadOnlyList<Mint.Database.PlayerItem> items, Action<string> log)
    {
        foreach (var batch in items.Chunk(InventorySystem.StacksPerMessage))
        {
            byte[] payload = InventorySystem.BuildItemPayload(w =>
            {
                w.WriteUInt16((ushort)batch.Length);
                foreach (var item in batch) InventorySystem.WriteStackItemNetInfo(w, item);
            });
            if (payload.Length > MaxPayloadBytes ||
                !Matches(payload, batch.Select(i => (i.ItemId, InventorySystem.StackSolt, i.Serial, false)).ToList(), log, forksPerItem: 0))
                return false;
        }
        return true;
    }

    static bool Matches(byte[] payload, List<(string Id, uint Solt, uint Serial, bool IsCharacter)> expected, Action<string> log, int forksPerItem = 1)
    {
        int numBits = BitConverter.ToInt32(payload, 2);
        byte[] data = payload[InventorySystem.ItemPayloadHeaderSize..];
        if (payload[0] != 3 || payload[1] != 0 || numBits < 16 || data.Length != (numBits + 7) / 8 ||
            BitConverter.ToUInt32(payload, 6) != InventorySystem.MemCrc32(data, (uint)numBits))
        {
            log("FAIL item payload header");
            return false;
        }
        var r = new BitReader(data, numBits);
        int count = r.ReadUInt16();
        if (count != expected.Count) return false;
        foreach (var item in expected)
        {
            string id = Name(r);
            uint solt = r.ReadUInt32(), serial = r.ReadUInt32();
            r.ReadBits(64); r.ReadUInt32(); r.ReadBits(64); r.ReadBits(64); // Amount, Durable, CreateTime, ExpireTime
            int characters = r.ReadUInt16();
            for (int i = 0; i < characters; i++) Character(r);
            int forks = r.ReadUInt16();
            for (int i = 0; i < forks; i++)
            {
                r.ReadBits(64); r.ReadUInt32(); r.ReadBit(); r.ReadBits(64); r.ReadUInt32();
            }
            for (int i = 0; i < 4; i++) Empty(r);  // Equipment, Fish, RandomModifyBase, RandomModify
            r.ReadBits(64); r.ReadBits(64); r.ReadBit(); r.ReadUInt32(); // timers, bIsTemporary, IsEquiped
            Text(r);                               // ExtraJsonData
            if (id != item.Id || solt != item.Solt || serial != item.Serial ||
                characters != (item.IsCharacter ? 1 : 0) || forks != (item.IsCharacter ? 0 : forksPerItem))
            {
                log($"FAIL item payload content: {id} {solt}-{serial}");
                return false;
            }
        }
        if (r.Position == numBits) return true;
        log($"FAIL item payload consumed {r.Position} of {numBits} bits");
        return false;
    }

    static void Character(BitReader r)
    {
        r.ReadBits(64); r.ReadBits(64); r.ReadUInt32();    // Level, Breakthrough, ForkItemNetId, Awaken
        for (int i = 0; i < 5; i++) r.ReadUInt32();        // HPPercent, HPMax, Charge, Heterochrome, Satiety
        r.ReadBits(64); r.ReadUInt32(); r.ReadBit(); r.ReadUInt32(); // SatietyChangeTime, SatietyMax, IsDead, EXP
        int skills = r.ReadUInt16();
        for (int i = 0; i < skills; i++) { Name(r); Name(r); r.ReadUInt32(); }
        int rows = r.ReadUInt16();
        if (rows != 7) throw new InvalidDataException($"board of {rows} rows");
        for (int i = 0; i < rows; i++)
        {
            if (r.ReadUInt16() != 7) throw new InvalidDataException("board columns");
            for (int j = 0; j < 7; j++) Slot(r);
        }
        if (r.ReadUInt16() != 1) throw new InvalidDataException("cartridge");
        Slot(r);
        Empty(r);                                          // FileRead
        // The awakening screen only repaints the slots it receives, so the six are always there (E-64).
        if (r.ReadUInt16() != 6) throw new InvalidDataException("the six awakening slots");
        for (int i = 0; i < 6; i++)
            if (r.ReadBit() || !r.ReadBit() || r.ReadBits(8) != 0) throw new InvalidDataException("expected a locked awakening slot");
        Empty(r);                                          // Passive
        Text(r); Text(r); r.ReadUInt32();                  // FStolenAbilityNetInfo
        for (int i = 0; i < 6; i++) Empty(r);              // CityAbility, Appearance, FashionDye, Decoration, Emoji, BreakReward
        r.ReadBits(64); r.ReadBits(64);                    // Chiichan x2, HanielUIStack, ChaosSinsCore
    }

    static void Slot(BitReader r)
    {
        r.ReadUInt32();                                    // State
        if (!r.ReadBit() || r.ReadBits(8) != 0) throw new InvalidDataException("expected an empty slot");
        r.ReadBits(64); r.ReadBit(); r.ReadBits(64); r.ReadUInt32(); // EquipNetID, bFirstStep, Row, Column, NEW
    }

    static void Empty(BitReader r)
    {
        if (r.ReadUInt16() != 0) throw new InvalidDataException("expected an empty array");
    }

    static string Text(BitReader r)
    {
        int length = r.ReadInt32();
        if (length is < 0 or > 512) throw new InvalidDataException($"bad string length {length}");
        return length == 0 ? "" : System.Text.Encoding.UTF8.GetString(r.ReadBytes(length)).TrimEnd('\0');
    }

    static string Name(BitReader r)
    {
        if (r.ReadBit()) throw new InvalidDataException("unexpected hard-coded FName");
        string text = Text(r);
        r.ReadUInt32();
        return text;
    }
}
