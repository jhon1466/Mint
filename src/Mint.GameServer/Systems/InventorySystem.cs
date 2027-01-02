using System.Net;
using System.Net.Sockets;
using System.Text;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Populates UHTInventoryComponent (NetGUID=10) via AHottaPlayerController::ClientInventoryNotifyMessage
/// (ch3 fn=126 of 287, verified in HTGame.exe 1.5.5 and official s2c-015761.bin).
/// </summary>
internal static class InventorySystem
{
    /// <summary>
    /// Live-calibrated against HT-latest29.dec.log (fn=126 hit ClientDestroySpawn at local_idx=25 -> base=101):
    /// ClientInventoryNotifyMessage is at local_idx=32 -> 101 + 32 = 133 (of 294 total on BP_PlayerControllerBase_C).
    /// </summary>
    public const int ClientInventoryNotifyMessageFn = 136;
    public const int PlayerControllerFunctionCount = CharacterSystem.PlayerControllerFunctionCount;
    public const int NotifyItemTypeMax = 77; // ENotifyItemType::MAX (1.6.0; 75 in 1.5.5)
    public const int NotifyItemAdd = 1;           // ENotifyItemType::NOTIFY_ITEM_ADD
    public const int NotifyInitItems = 3;         // ENotifyItemType::NOTIFY_INIT_ITEMS
    public const int NotifyInitCharacter = 4;     // ENotifyItemType::NOTIFY_INIT_CHARACTER
    public const int NotifyEquipCharacter = 5;    // ENotifyItemType::NOTIFY_EQUIP_CHARACTER
    public const int NotifyUnequipCharacter = 6;  // ENotifyItemType::NOTIFY_UNEQUIP_CHARACTER
    /// <summary>UniqueId.solt of Mint's Fork items (characters use solt 1); serial = character serial.</summary>
    public const uint ForkSolt = 2;
    /// <summary>UniqueId.solt of stackable items and currency; serial = <see cref="PlayerItem.Serial"/>.</summary>
    public const uint StackSolt = 3;
    /// <summary>Fork given to every character; the official account equips it on two characters (F-131).</summary>
    public const string DefaultForkId = "fork_wuhuakuang";
    /// <summary>
    /// Sends all owned playable characters as real FHTItemNetInfo entries into UHTInventoryComponent (NetGUID=10)
    /// using NOTIFY_INIT_ITEMS (3) for the full roster and NOTIFY_EQUIP_CHARACTER (5, matching official s2c-015761.bin)
    /// for the 4 active party members so UHTUI_CharacterInfo (C) and ChangeCharacterByIndex (1/2/3/4) have real items.
    /// </summary>
    public static async Task SendInitialCharacterInventoryAsync(
        UdpClient udp,
        IPEndPoint endpoint,
        ControlSessionState state,
        int playerControllerChannel,
        Func<int, int> reserve, // numbers of the channel, taken when each message leaves (E-41)
        ulong inventoryComponentGuid,
        IReadOnlyList<CharacterConfig> ownedCharacters,
        int partySize, // the first partySize characters are the active team
        Func<int> getJitterClockMs,
        CancellationToken ct,
        IReadOnlyDictionary<string, IReadOnlyList<CharacterSkillConfig>>? characterAbilities = null,
        Func<string, CharacterProgress>? getProgress = null,
        IReadOnlyList<PlayerFork>? forks = null,
        IReadOnlyList<PlayerItem>? items = null,
        IReadOnlyList<PlayerModule>? modules = null)
    {
        // Saved level/breakthrough/awaken/exp per character (Mint.Database); defaults keep the old values.
        CharacterProgress Progress(string cid) => getProgress?.Invoke(cid) ?? CharacterProgress.Default;
        uint SerialOf(string? cid)
        {
            for (int i = 0; i < ownedCharacters.Count; i++)
                if (ownedCharacters[i].CharacterId == cid) return (uint)(i + 1);
            return 0;
        }
        // Without a database every character carries the default Fork with its own serial.
        forks ??= ownedCharacters.Select((c, i) => new PlayerFork(DefaultForkId, (uint)(i + 1), c.CharacterId)).ToList();
        const int batchSize = 1; // two characters with many abilities do not fit in one packet (F-220)
        long nowTicks = DateTime.UtcNow.Ticks;

        // 1) NOTIFY_EQUIP_CHARACTER (5) FIRST, like the official server: the client queues the equip
        // (HTInventoryComponent::ModifyCharacterEquipped "item is null, queued") and applies it when
        // the character items arrive below. Without this the characters are never marked equipped.
        int equippedCount = Math.Min(partySize, ownedCharacters.Count);
        for (int i = 0; i < equippedCount; i++)
        {
            int idx = i;
            await SendInventoryNotifyBatchAsync(
                udp, endpoint, state, playerControllerChannel, reserve,
                inventoryComponentGuid, NotifyEquipCharacter,
                w =>
                {
                    w.WriteUInt16(1);
                    string cid = ownedCharacters[idx].CharacterId;
                    IReadOnlyList<CharacterSkillConfig> skills = characterAbilities is not null && characterAbilities.TryGetValue(cid, out var list) ? list : [];
                    WriteCharacterItemNetInfo(w, cid, 1u, (uint)(idx + 1), nowTicks, isEquipped: true, skills, Progress(cid));
                },
                getJitterClockMs, ct);
        }

        // 2) NOTIFY_INIT_ITEMS (3): initialize all owned playable characters (resolves the equip queue)
        for (int start = 0; start < ownedCharacters.Count; start += batchSize)
        {
            int count = Math.Min(batchSize, ownedCharacters.Count - start);
            int batchStart = start;
            await SendInventoryNotifyBatchAsync(
                udp, endpoint, state, playerControllerChannel, reserve,
                inventoryComponentGuid, NotifyInitItems,
                w =>
                {
                    w.WriteUInt16((ushort)count);
                    for (int i = 0; i < count; i++)
                    {
                        int idx = batchStart + i;
                        string cid = ownedCharacters[idx].CharacterId;
                        IReadOnlyList<CharacterSkillConfig> skills = characterAbilities is not null && characterAbilities.TryGetValue(cid, out var list) ? list : [];
                        WriteCharacterItemNetInfo(w, cid, 1u, (uint)(idx + 1), nowTicks, isEquipped: idx < partySize, skills, Progress(cid));
                    }
                },
                getJitterClockMs, ct);
        }

        // 3) NOTIFY_INIT_CHARACTER (4): one call per party member (character state/HP/roster init).
        int initCount = Math.Min(partySize, ownedCharacters.Count);
        for (int i = 0; i < initCount; i++)
        {
            int idx = i;
            await SendInventoryNotifyBatchAsync(
                udp, endpoint, state, playerControllerChannel, reserve,
                inventoryComponentGuid, NotifyInitCharacter,
                w =>
                {
                    w.WriteUInt16(1);
                    string cid = ownedCharacters[idx].CharacterId;
                    IReadOnlyList<CharacterSkillConfig> skills = characterAbilities is not null && characterAbilities.TryGetValue(cid, out var list) ? list : [];
                    WriteCharacterItemNetInfo(w, cid, 1u, (uint)(idx + 1), nowTicks, isEquipped: true, skills, Progress(cid));
                },
                getJitterClockMs, ct);
        }

        // 4) NOTIFY_INIT_ITEMS (3): the Forks (official sends them right after the character items; each
        //    character's ForkItemNetId points at its Fork and the Fork's CharacterNetID points back, F-131).
        foreach (var batch in forks.Chunk(8))
        {
            await SendInventoryNotifyBatchAsync(
                udp, endpoint, state, playerControllerChannel, reserve,
                inventoryComponentGuid, NotifyInitItems,
                w =>
                {
                    w.WriteUInt16((ushort)batch.Length);
                    foreach (var fork in batch) WriteForkItemNetInfo(w, fork, SerialOf(fork.CharacterId), nowTicks);
                },
                getJitterClockMs, ct);
        }

        // 5) NOTIFY_INIT_ITEMS (3): materials and currency.
        foreach (var batch in (items ?? []).Chunk(StacksPerMessage))
        {
            await SendInventoryNotifyBatchAsync(
                udp, endpoint, state, playerControllerChannel, reserve,
                inventoryComponentGuid, NotifyInitItems,
                w =>
                {
                    w.WriteUInt16((ushort)batch.Length);
                    foreach (var item in batch) WriteStackItemNetInfo(w, item);
                },
                getJitterClockMs, ct);
        }

        foreach (var batch in (modules ?? []).Chunk(StacksPerMessage))
        {
            await SendInventoryNotifyBatchAsync(
                udp, endpoint, state, playerControllerChannel, reserve,
                inventoryComponentGuid, NotifyInitItems,
                w =>
                {
                    w.WriteUInt16((ushort)batch.Length);
                    foreach (var module in batch) ModuleSystem.WriteItem(w, module, SerialOf(module.CharacterId));
                },
                getJitterClockMs, ct);
        }
    }

    /// <summary>Tells the client that a character joined or left the active party.</summary>
    public static Task SendPartyChangeAsync(UdpClient udp, WorldSession session, ulong inventoryComponentGuid,
        string characterId, bool equipped, IReadOnlyList<CharacterSkillConfig> skills, CharacterProgress progress,
        Func<int> getJitterClockMs, CancellationToken ct) =>
        SendInventoryNotifyBatchAsync(udp, session.Endpoint, session.Control, 3, parts => session.NextReliableSequence(3, parts),
            inventoryComponentGuid, equipped ? NotifyEquipCharacter : NotifyUnequipCharacter,
            w =>
            {
                w.WriteUInt16(1);
                WriteCharacterItemNetInfo(w, characterId, 1u, session.SerialOf(characterId), DateTime.UtcNow.Ticks, equipped, skills, progress);
            },
            getJitterClockMs, ct);

    /// <summary>Sends one inventory notification. A character with its board takes several packets (F-245).</summary>
    /// <param name="reserve">Takes that many reliable sequences in a row and returns the first.</param>
    internal static async Task SendInventoryNotifyBatchAsync(
        UdpClient udp,
        IPEndPoint endpoint,
        ControlSessionState state,
        int playerControllerChannel,
        Func<int, int> reserve,
        ulong inventoryComponentGuid,
        int notifyType,
        Action<BitWriter> writeItems,
        Func<int> getJitterClockMs,
        CancellationToken ct,
        Wrapper[]? parameters = null)
    {
        var block = ActorRpcPacket.Block(ClientInventoryNotifyMessageFn, PlayerControllerFunctionCount, w =>
        {
            // param[0]: pInventory
            w.WriteBit(true);
            w.WritePackedUInt64(inventoryComponentGuid);
            // param[1]: NotifyType (ENotifyItemType)
            w.WriteBit(true);
            w.WriteBits((uint)notifyType, 7); // fixed width: SerializeInt would drop the top bit of types above 12 (F-157)
            // param[2]: ItemPayload (1.6.0: TArray<uint8>; 1.5.5 sent TArray<FHTItemNetInfo> directly)
            w.WriteBit(true);
            byte[] payload = BuildItemPayload(writeItems);
            w.WriteUInt16(checked((ushort)payload.Length));
            w.WriteBytes(payload);
            // param[3]: Parameters
            if (parameters is null) w.WriteBit(false);
            else new RpcWriter(w).Wrappers(parameters);
        });
        int parts = ActorRpcPacket.Parts(block), sequence = reserve(parts);
        for (int part = 0; part < parts; part++)
        {
            var outgoing = state.ReserveActorPacket();
            byte[] packet = ActorRpcPacket.CreatePart(state.BasisPacket, outgoing.Sequence, outgoing.ClientAck, outgoing.ClientHistory,
                playerControllerChannel, (sequence + part) & 0x3FF, block, part, getJitterClockMs(), outgoing.FrameTime);
            state.TrackReliablePacket(outgoing.Sequence, packet, Environment.TickCount64);
            await udp.SendAsync(packet, endpoint, ct);
            await Task.Delay(2, ct);
        }
    }

    /// <summary>
    /// 1.6.0 item payload, read from the client's deserializer (HTGame.exe RVA 0x8A41840, F-149):
    /// u8 version=3, u8 compressed (0 = raw), i32 NumBits, u32 CRC, then the bit stream
    /// [u16 count][FHTItemNetInfo...] padded to a byte. The CRC is UE's FCrc::MemCrc32 over the
    /// padded bytes seeded with NumBits. The client rejects the message unless exactly NumBits are consumed.
    /// </summary>
    internal static byte[] BuildItemPayload(Action<BitWriter> writeItems)
    {
        var items = new BitWriter();
        writeItems(items);
        byte[] data = items.ToRawBytes();
        int length = (items.Position + 7) / 8;
        var payload = new byte[ItemPayloadHeaderSize + length];
        payload[0] = ItemPayloadVersion;
        payload[1] = 0; // not compressed
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(2), items.Position);
        data.AsSpan(0, length).CopyTo(payload.AsSpan(ItemPayloadHeaderSize));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(6),
            MemCrc32(payload.AsSpan(ItemPayloadHeaderSize), unchecked((uint)items.Position)));
        return payload;
    }

    internal const int ItemPayloadHeaderSize = 10;
    internal const byte ItemPayloadVersion = 3;

    /// <summary>FCrc::MemCrc32 (reflected 0xEDB88320, seed and result inverted).</summary>
    internal static uint MemCrc32(ReadOnlySpan<byte> data, uint seed)
    {
        uint crc = ~seed;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }

    internal static void WriteCharacterItemNetInfo(BitWriter w, string itemId, uint solt, uint serial, long createTimeTicks, bool isEquipped,
        IReadOnlyList<CharacterSkillConfig> skills, CharacterProgress progress)
    {
        WriteFName(w, itemId);     // [0] ItemId
        w.WriteUInt32(solt);       // [1] UniqueId.solt
        w.WriteUInt32(serial);     // [1] UniqueId.serial
        w.WriteUInt64(1ul);        // [2] Amount
        w.WriteInt32(0);           // [3] Durable
        w.WriteUInt64(unchecked((ulong)createTimeTicks)); // [4] CreateTime
        w.WriteUInt64(0ul);        // [5] ExpireTime

        // [6..7] CharacterNetInfo (1 real FCharacterItemNetInfo, all 40 fields verified in HTGame.exe 1.5.5 + s2c-015761.bin)
        w.WriteUInt16(1);
        w.WriteInt32(progress.Level);        // [0] CharacterLevel (Mint.Database)
        w.WriteInt32(progress.Breakthrough); // [1] BreakthroughLevel
        uint forkSerial = progress.ForkSerial ?? serial;
        w.WriteUInt32(forkSerial == 0 ? 0 : ForkSolt); // [2] ForkItemNetId.solt  (equipped Fork item, F-131)
        w.WriteUInt32(forkSerial); // [2] ForkItemNetId.serial
        w.WriteInt32(progress.Awaken);       // [3] AwakenLevel
        WriteSingle(w, 1.0f);      // [4] SaveHPPercent
        WriteSingle(w, progress.HpMax);  // [5] SaveHPMax
        WriteSingle(w, 100.0f);    // [6] SaveCharge
        WriteSingle(w, 0.0f);      // [7] SaveHeterochrome
        WriteSingle(w, 0.0f);      // [8] SaveSatiety (E-144)
        w.WriteDouble(0.0);        // [9] SaveSatietyChangeTime
        WriteSingle(w, 100.0f);    // [10] SaveSatietyMaxValue
        w.WriteBit(false);         // [11] SaveIsDead
        w.WriteInt32(progress.Exp);          // [12] Exp
        // [13..14] SkillLevelData (verified 100% bit-exact in official 1.5.5 pkt#71: uint16 count, [FName SkillId, FName SkillTag, int32 Level])
        w.WriteUInt16((ushort)skills.Count);
        foreach (var skill in skills)
        {
            WriteFName(w, skill.SkillId);
            WriteFName(w, skill.SkillTag);
            w.WriteInt32(progress.Abilities?.GetValueOrDefault(skill.SkillId, progress.SkillLevel) ?? progress.SkillLevel);
        }
        ModuleSystem.WriteGrid(w, progress.Grid); // [15..18] EquipmentSlots, EquipCoreSlots
        w.WriteUInt16(0);          // [19..20] FileRead
        WriteAwakenSlots(w, progress); // [21..22] AwakenEffectDataLists
        var passives = (progress.Abilities ?? NoAbilities).Where(a => a.Value > 0 && PlayerCharacter.IsPassiveAbility(a.Key)).Select(a => a.Key).ToList();
        w.WriteUInt16((ushort)passives.Count); // [23..24] PassiveSkillData
        foreach (string id in passives) WriteFName(w, id);
        // StolenAbility (1.6.0 FStolenAbilityNetInfo: two soft class paths, net-serialized as FString)
        w.WriteInt32(0);           //   AbilityClass = ""
        w.WriteInt32(0);           //   TargetAvatarClass = ""
        WriteSingle(w, 0.0f);      //   TargetAtk = 0.0f
        var city = (progress.Abilities ?? NoAbilities).Where(a => a.Value > 0 && PlayerCharacter.IsCityAbility(a.Key)).ToList();
        w.WriteUInt16((ushort)city.Count); // [26..27] CityAbilityLevelData
        foreach (var (id, level) in city) { WriteFName(w, id); w.WriteInt32(level); }
        AppearanceSystem.WriteEquipped(w, progress.Outfit, progress.Glide, progress.Dye); // [28..31] AppearanceEquipData, FashionDyeDataArray (F-185)
        AppearanceSystem.WriteDecorations(w, progress.Decorations); // [32..33] DecorationEquipData, DecorationEmojiEquipData (1.6.0)
        w.WriteUInt16((ushort)(progress.BreakRewards?.Count ?? 0)); // [34..35] BreakRewardGetLevels
        foreach (int level in progress.BreakRewards ?? []) w.WriteInt32(level);
        w.WriteInt32(0);           // [36] ChiichanRewardCount
        w.WriteInt32(0);           // [37] ChiichanDailyMaxFons
        w.WriteInt32(0);           // [38] HanielUIStack
        w.WriteInt32(0);           // [39] ChaosSinsCore

        w.WriteUInt16(0);          // [8..9] ForkNetInfo
        w.WriteUInt16(0);          // [10..11] EquipmentNetInfo
        w.WriteUInt16(0);          // [12..13] FishNetInfo
        w.WriteUInt16(0);          // [14..15] RandomModifyBaseData
        w.WriteUInt16(0);          // [16..17] RandomModifyData
        w.WriteDouble(0.0);        // [18] ShortcutUseTimer
        w.WriteUInt64(0ul);        // [19] CanUseUtcTimeTicks
        w.WriteBit(progress.Lent); // [20] bIsTemporary: 1 in every lent character of the official captures (F-317)
        w.WriteInt32(isEquipped ? 1 : 0); // [21] IsEquiped
        w.WriteInt32(0);           // [22] ExtraJsonData ("")
    }

    /// <summary>FHTItemNetInfo for a Fork: header, no CharacterNetInfo, one ForkItemNetInfo, empty tail
    /// (layout verified against 104 official Fork items, capture 28/11, F-131).</summary>
    internal static void WriteForkItemNetInfo(BitWriter w, PlayerFork fork, uint characterSerial, long createTimeTicks)
    {
        WriteFName(w, fork.ForkId); // ItemId
        w.WriteUInt32(ForkSolt);   // UniqueId.solt
        w.WriteUInt32(fork.Serial);     // UniqueId.serial
        w.WriteUInt64(1ul);        // Amount
        w.WriteInt32(0);           // Durable
        w.WriteUInt64(unchecked((ulong)createTimeTicks)); // CreateTime
        w.WriteUInt64(0ul);        // ExpireTime
        w.WriteUInt16(0);          // CharacterNetInfo (empty)
        w.WriteUInt16(1);          // ForkNetInfo: 1 x FForkItemNetInfo
        w.WriteInt32(fork.Level);  //   StrengthenLevel
        w.WriteInt32(fork.Breakthrough); // BreakthroughLevel
        w.WriteInt32(fork.Star);   //   StarLevel
        w.WriteBit(fork.Locked);        //   IsLocked
        w.WriteUInt32(characterSerial == 0 ? 0u : 1u); // CharacterNetID.solt (characters use solt 1)
        w.WriteUInt32(characterSerial); // CharacterNetID.serial
        w.WriteInt32(fork.Exp);    //   Exp
        w.WriteUInt16(0);          // EquipmentNetInfo
        w.WriteUInt16(0);          // FishNetInfo
        w.WriteUInt16(0);          // RandomModifyBaseData
        w.WriteUInt16(0);          // RandomModifyData
        w.WriteDouble(0.0);        // ShortcutUseTimer
        w.WriteUInt64(0ul);        // CanUseUtcTimeTicks
        w.WriteBit(false);         // bIsTemporary
        w.WriteInt32(0);           // IsEquiped (official Forks send 0)
        w.WriteInt32(0);           // ExtraJsonData ("")
    }

    /// <summary>FHTItemNetInfo for a stack: header and empty lists (109 official stacks, currency included, F-153).</summary>
    internal static void WriteStackItemNetInfo(BitWriter w, PlayerItem item, double readyAt = 0)
    {
        WriteFName(w, item.ItemId);
        w.WriteUInt32(StackSolt);
        w.WriteUInt32(item.Serial);
        w.WriteUInt64(checked((ulong)item.Amount));
        w.WriteInt32(0);           // Durable
        w.WriteUInt64((ulong)DateTimeOffset.FromUnixTimeSeconds(item.ObtainedUnixSeconds).UtcTicks); // CreateTime
        w.WriteUInt64(0ul);        // ExpireTime
        for (int i = 0; i < 3; i++) w.WriteUInt16(0); // Character, Fork, Equipment
        w.WriteUInt16((ushort)(item.Weight > 0 ? 1 : 0)); // FFishItemNetInfo
        if (item.Weight > 0) WriteFishNetInfo(w, item);
        for (int i = 0; i < 2; i++) w.WriteUInt16(0); // RandomModifyBase, RandomModify
        w.WriteDouble(readyAt);    // ShortcutUseTimer
        w.WriteUInt64(0ul);        // CanUseUtcTimeTicks
        w.WriteBit(false);         // bIsTemporary
        w.WriteInt32(item.Equipped); // IsEquiped
        w.WriteInt32(0);           // ExtraJsonData ("")
    }

    /// <summary>Fields in the order of the struct: the item payload writes every struct field by field (F-149).</summary>
    static void WriteFishNetInfo(BitWriter w, PlayerItem fish)
    {
        WriteSingle(w, fish.Weight);
        WriteSingle(w, fish.Life?.Food ?? 0);       // FishSatiety
        WriteSingle(w, fish.Life?.MostHealth ?? 0); // FishHP
        WriteSingle(w, fish.Life?.Health ?? 0);     // FishCurHP
        w.WriteBit(fish.Locked);
        w.WriteUInt64(0ul);        // ItemDestroyStamp
        bool swims = fish.Life is { At.Count: 10 };
        w.WriteBits(swims ? 2u : 0u, 2); // FishItemState: in the bag or in an aquarium
        foreach (double v in swims ? fish.Life!.At! : [0.0, 0, 0, 1, 0, 0, 0, 1, 1, 1]) w.WriteDouble(v); // FishTankTransform: rotation, place, scale
        WriteFName(w, swims ? fish.Life!.Tank : "None"); // FishTankID
    }

    /// <summary>Stacks per message: item ids reach about 60 characters and the message must fit one packet.</summary>
    internal const int StacksPerMessage = 6;

    static void WriteSingle(BitWriter w, float value) =>
        w.WriteUInt32(BitConverter.SingleToUInt32Bits(value));

    static void WriteFName(BitWriter w, string name) => RpcWriter.RawName(w, name);
    static readonly IReadOnlyDictionary<string, int> NoAbilities = new Dictionary<string, int>();

    /// <summary>
    /// The official server always sends the six slots, the locked ones without a name (E-64). With an empty list the
    /// awakening screen has nothing to repaint and keeps the icons of the last character seen.
    /// </summary>
    internal static void WriteAwakenSlots(BitWriter w, CharacterProgress progress)
    {
        var effects = progress.Effects;
        w.WriteUInt16((ushort)effects.Count);
        foreach (var (unlocked, id) in effects)
        {
            w.WriteBit(unlocked);
            if (unlocked) WriteFName(w, id);
            else { w.WriteBit(true); w.WriteBits(0ul, 8); } // hard-coded None
        }
    }

    /// <summary>FAwakenEffectData of a notification: the official server always sends all six slots.</summary>
    /// <remarks>Slot N holds the effect chosen for awakening N; the client stops at the first locked one (F-298).</remarks>
    internal static IReadOnlyList<(bool Unlocked, string Id)> AwakenEffectData(int awaken, IReadOnlyList<int>? slots = null) =>
        (slots ?? Enumerable.Range(1, PlayerCharacter.EffectCount)).Select((effect, i) => (i < awaken, effect == 0 ? "None" : $"Effect{effect}")).ToList();

    /// <summary>Per-character progression written into FCharacterItemNetInfo.</summary>
    /// <param name="ForkSerial">Equipped Fork; 0 = none, null = the default Fork that shares the character's serial.</param>
    internal readonly record struct CharacterProgress(int Level, int Breakthrough, int Awaken, int Exp,
        uint? ForkSerial = null, float HpMax = 10000f, int SkillLevel = 10,
        IReadOnlyDictionary<string, int>? Abilities = null, IReadOnlyList<int>? BreakRewards = null,
        string? Outfit = null, string? Glide = null, IReadOnlyList<WornDecoration>? Decorations = null, ModuleGrid? Grid = null,
        IReadOnlyList<int>? EffectSlots = null, bool Lent = false, int Dye = -1)
    {
        public IReadOnlyList<(bool Unlocked, string Id)> Effects => AwakenEffectData(Awaken, EffectSlots);

        // Level 60, breakthrough 6 for players without a database row.
        public static readonly CharacterProgress Default = new(60, 6, 0, 0);

        public static CharacterProgress From(PlayerCharacter c, uint forkSerial, float hpMax) =>
            new(c.Level, c.BreakthroughLevel, c.AwakenLevel, (int)Math.Clamp(c.Exp, 0, int.MaxValue), forkSerial, hpMax, c.SkillLevel, c.Abilities, c.BreakthroughRewards, c.Outfit, c.Glide,
                EffectSlots: c.EffectSlots());
    }
}
