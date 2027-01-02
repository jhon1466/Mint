using System.Text;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Outfits and gliders (F-185). The client keeps its own list of unlocked appearances; owning the item is not enough:
/// the server has to name each appearance, at login in one property list and later one by one. What is unlocked comes
/// from the items of the account, so outfits given before this existed also count.
/// </summary>
internal static class AppearanceSystem
{
    public const int UnlockFn = 222, RequestFn = 570, PropertiesFn = 501, MessageFn = 211; // ClientAppearanceRpc, ServerAppearanceRpc, ...
    public const string DefaultOutfit = "DefaultFashion", BasicGlide = "Glide_all_Default";
    const int EquipRequest = 1, DyeRequest = 2, DecorationRequest = 6, EmojiRequest = 7, UnlockReason = 32;
    const int NoticeAppearance = 42, NoticeAppearanceDye = 64, NoticeDecorationEquip = 72, NoticeDecorationEmoji = 76,
        OutfitKind = 1, GlideKind = 2; // ENotifyItemType and EAppearanceType

    static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
    static bool IsGlide(string appearance) => appearance.StartsWith("Fashion_Glide_", StringComparison.OrdinalIgnoreCase) || Same(appearance, BasicGlide);

    /// <summary>
    /// Glider of a character that chose none (DT_AppearanceData.IsDefault); 1070 has its own. The official server never names it:
    /// it is not in the unlocked list, nor in the character, nor in its item (F-314).
    /// </summary>
    public static string DefaultGlide(string characterId) => characterId == "1070" ? "Fashion_Glide_1070" : BasicGlide;

    /// <summary>Items that the client never keeps in the bag: they become an appearance.</summary>
    public static bool IsAppearanceItem(GameDataManager data, string itemId) =>
        data.Progression.Items.TryGetValue(itemId, out var item) && item.Type is "FASHION" or "GLIDE" && item.AppearanceId is not null;

    /// <summary>The protagonists share the item and have one appearance each.</summary>
    static string? Of(GameDataManager data, PlayerProfile player, string itemId) =>
        !IsAppearanceItem(data, itemId) ? null
        : player.Sex == 1 && data.Progression.Items[itemId].MaleAppearanceId is { } male ? male : data.Progression.Items[itemId].AppearanceId;

    public static IReadOnlyList<string> Unlocked(GameDataManager data, PlayerProfile player) =>
        [.. (player.Items ?? []).Select(i => Of(data, player, i.ItemId)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Decorations of the account: the item is only the way to get them, the client keeps them in a list (E-22).</summary>
    public static IReadOnlyList<string> Decorations(GameDataManager data, PlayerProfile player) =>
        [.. (player.Items ?? []).Where(i => data.Progression.Items.GetValueOrDefault(i.ItemId)?.Type == "DECORATION")
            .Select(i => data.Progression.Decorations.Keys.FirstOrDefault(k => Same(k, i.ItemId))).OfType<string>().Distinct()];

    static StateRpc DecorationList(GameDataManager data, PlayerProfile player) =>
        new(PropertiesFn, w => WriteProperties(w.Raw, CharacterSystem.PlayerStateGuid, [("UnlockDecorationIds", Decorations(data, player))]));

    /// <summary>Menus that are already open, as in the official login. ClientFunctionUnlock is only for the moment something opens: it shows its banner (E-141).</summary>
    public static StateRpc Menus(IReadOnlyList<string> open) => new(PropertiesFn, w => WriteProperties(w.Raw, CharacterSystem.PlayerStateGuid, [("FunctionUnlockArray", open)]));

    /// <summary>SendReplicatedObjectPropertyArrayToClient with what Mint knows of the account: outfits, and contacts of the phone.</summary>
    public static StateRpc Login(GameDataManager data, PlayerProfile player) =>
        new(PropertiesFn, w => WriteProperties(w.Raw, CharacterSystem.PlayerStateGuid, [("UnlockAppearanceIds", Unlocked(data, player)), ("UnlockDecorationIds", Decorations(data, player))],
            [.. AppraisalSystem.Properties(data, player), .. LikeabilitySystem.Properties(data, player), .. TycoonSystem.Properties(data, player), TaxiSystem.DriverProperty(data, player), .. FishingSystem.Properties(player), .. HomeSystem.Properties(data, player), .. StoreSystem.Properties(data, player), .. PukalandSystem.Properties(player, DateTimeOffset.UtcNow)]));

    /// <summary>
    /// Turns the notices of new appearance items into unlocks. Runs after every change of the account, so it also covers
    /// quest rewards.
    /// </summary>
    public static Outcome AfterChange(GameDataManager data, PlayerProfile before, Outcome outcome)
    {
        if (outcome.Player is not { } after || ReferenceEquals(before.Items, after.Items)) return outcome;
        if (CosmeticSystem.Changed(data, before, after) is { } unlocked)
            outcome = outcome with { Messages = [.. outcome.Messages.Where(m => m is not ItemNotice { Item: PlayerItem item } || !CosmeticSystem.IsUnlock(data, item.ItemId)), .. unlocked] };
        var gained = Unlocked(data, after).Except(Unlocked(data, before), StringComparer.OrdinalIgnoreCase).ToList();
        bool vehicles = !VehicleSystem.Owned(data, after).SequenceEqual(VehicleSystem.Owned(data, before));
        bool decorations = Decorations(data, after).Count != Decorations(data, before).Count;
        bool dice = !GachaSystem.OwnedSkins(data, after).SequenceEqual(GachaSystem.OwnedSkins(data, before));
        if (gained.Count == 0 && !vehicles && !decorations && !dice) return outcome;
        var messages = outcome.Messages.Where(m => m is not ItemNotice { Item: PlayerItem item } || !IsAppearanceItem(data, item.ItemId)).ToList();
        messages.AddRange(gained.Select(Unlock));
        if (gained.Count > 0) messages.Add(ProfileSystem.List(data, after)); // each outfit brings its portrait
        if (vehicles) messages.AddRange([VehicleSystem.List(data, after), .. VehicleSystem.BoughtNotices(data, before, after)]);
        if (decorations) messages.Add(DecorationList(data, after));
        if (dice) messages.AddRange(GachaSystem.Login(data, after));
        return outcome with { Messages = messages };
    }

    internal static StateRpc Unlock(string appearance) =>
        new(UnlockFn, w => w.Default().Wrappers(Wrapper.Name(appearance), Wrapper.Int32(UnlockReason)));

    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args)
    {
        if (channel != 4 || function != RequestFn) return null;
        int type = args.Enum(4);
        if (type is DecorationRequest or EmojiRequest) return Decorate(data, player, args, type);
        if (type == DyeRequest) return Dye(data, player, args);
        if (type != EquipRequest) return Outcome.Refuse($"appearance change {type} is not supported yet");
        if (!args.Bool()) throw new InvalidDataException("The change has no parameters.");
        var values = CombatSystem.ReadWrappers(args.Raw, args.Raw.Position + args.Left);
        if (values.Count < 2) throw new InvalidDataException($"{values.Count} parameters.");
        string characterId = Text(values[0]), wanted = Text(values[1]);
        if (player.Characters?.FirstOrDefault(c => c.CharacterId == characterId) is not { } character) return Outcome.Refuse($"character {characterId} is not owned");

        bool glide = IsGlide(wanted), isDefault = Same(wanted, glide ? DefaultGlide(characterId) : $"Fashion_{characterId}_0");
        string? chosen = isDefault ? null : Unlocked(data, player).FirstOrDefault(a => Same(a, wanted));
        if (!isDefault && chosen is null) return Outcome.Refuse($"{wanted} is not unlocked");
        if (!glide && !wanted.StartsWith($"Fashion_{characterId}_", StringComparison.OrdinalIgnoreCase)) return Outcome.Refuse($"{wanted} does not belong to {characterId}");

        var changed = glide ? character with { Glide = chosen } : character with { Outfit = chosen };
        var after = player with { Characters = player.Characters!.Select(c => c.CharacterId == characterId ? changed : c).ToList() };
        var messages = new List<Outgoing>
        {
            Success,
            new ItemNotice(NoticeAppearance, changed, Wrapper.Enum(glide ? GlideKind : OutfitKind), Wrapper.Name(chosen ?? "None")),
            new PawnLook(characterId, glide ? GlideHandle : OutfitHandle, chosen ?? (glide ? DefaultGlide(characterId) : DefaultOutfit)),
        };
        if (!glide) messages.Add(new PawnDecorations(characterId, ActiveDecorations(characterId, chosen, player.Events?.Decorations)));
        if (!glide && player.Events?.Dyes is { Count: > 0 }) messages.Add(new PawnDye(characterId, DyeOf(player.Events, characterId, chosen)));
        return new Outcome(after, $"{characterId} wears {wanted}", messages);
    }

    /// <summary>
    /// [character, outfit, decoration, on/off], or [character, outfit, decoration, emoji] (client RVA 0x9473CD0 and 0x9474B30).
    /// What a character wears is kept for each outfit; a part of the body holds one decoration.
    /// </summary>
    static Outcome Decorate(GameDataManager data, PlayerProfile player, RpcReader args, int type)
    {
        if (!args.Bool()) throw new InvalidDataException("The change has no parameters.");
        var values = CombatSystem.ReadWrappers(args.Raw, args.Raw.Position + args.Left);
        if (values.Count < 4) throw new InvalidDataException($"{values.Count} parameters.");
        string characterId = Text(values[0]), outfit = Text(values[1]), wanted = Text(values[2]);
        if (player.Characters?.FirstOrDefault(c => c.CharacterId == characterId) is not { } character) return Outcome.Refuse($"character {characterId} is not owned");
        if (Decorations(data, player).FirstOrDefault(d => Same(d, wanted)) is not { } decoration) return Outcome.Refuse($"{wanted} is not unlocked");
        if (!Same(outfit, DefaultOutfit) && !Same(outfit, $"Fashion_{characterId}_0") && !Unlocked(data, player).Any(a => Same(a, outfit)))
            return Outcome.Refuse($"{outfit} is not unlocked");
        var events = player.Events ?? PlayerEvents.Empty;
        var worn = (events.Decorations ?? []).ToList();
        bool Here(WornDecoration d) => d.CharacterId == characterId && Same(d.Outfit, outfit);
        string emoji = "";
        if (type == EmojiRequest)
        {
            int at = worn.FindIndex(d => Here(d) && d.Decoration == decoration);
            if (at < 0) return Outcome.Refuse($"{characterId} does not wear {decoration}");
            emoji = Text(values[3]);
            worn[at] = worn[at] with { Emoji = emoji is "None" ? null : emoji };
        }
        else
        {
            bool on = values[3].Data.Any(b => b != 0);
            string part = data.Progression.Decorations[decoration];
            worn.RemoveAll(d => Here(d) && (d.Decoration == decoration || on && data.Progression.Decorations.GetValueOrDefault(d.Decoration) == part));
            if (on) worn.Add(new WornDecoration(characterId, outfit, decoration));
        }
        var messages = new List<Outgoing>
        {
            Success,
            type == EmojiRequest
                ? new ItemNotice(NoticeDecorationEmoji, character, Wrapper.Name(outfit), Wrapper.Name(decoration), Wrapper.Name(emoji))
                : new ItemNotice(NoticeDecorationEquip, character, Wrapper.Name(outfit), Wrapper.Name(decoration), Wrapper.Bool(On(values))),
            // NOTIFY_APPEARANCE_DYE (64) does not change the item: its handler is empty (0x8A65D50). The decoration UI
            // refreshes on 42 or 64 only (0x947DDE0); 64 repaints it after 72 has changed DecorationEquipData.
            new ItemNotice(NoticeAppearanceDye, character, Wrapper.Name(outfit), Wrapper.Int32(-1)),
        };
        if (MatchesOutfit(characterId, character.Outfit, outfit))
            messages.Add(new PawnDecorations(characterId, ActiveDecorations(characterId, character.Outfit, worn)));
        return new Outcome(player with { Events = events with { Decorations = worn } }, $"{characterId} decorations: {string.Join(", ", worn.Where(Here).Select(d => d.Decoration))}", messages);
    }

    /// <summary>[character, outfit, dye]; -1 is the colour of the outfit itself.</summary>
    static Outcome Dye(GameDataManager data, PlayerProfile player, RpcReader args)
    {
        var values = GachaSystem.Values(args);
        if (values.Count < 3) return Outcome.Refuse($"dye with {values.Count} parameters");
        string characterId = values[0].Word, outfit = values[1].Word;
        int dye = (int)values[2].Number;
        if (player.Characters?.FirstOrDefault(c => c.CharacterId == characterId) is not { } character) return Outcome.Refuse($"character {characterId} is not owned");
        if (Unlocked(data, player).FirstOrDefault(a => Same(a, outfit)) is not { } known) return Outcome.Refuse($"{outfit} is not unlocked");
        if (dye != -1 && !(CosmeticSystem.Dyes(data, player).GetValueOrDefault(known)?.Contains(dye) ?? false)) return Outcome.Refuse($"dye {dye} of {outfit} is not unlocked");
        var events = player.Events ?? PlayerEvents.Empty;
        var dyes = new Dictionary<string, int>(events.Dyes ?? new Dictionary<string, int>()) { [$"{characterId}/{known}"] = dye };
        var messages = new List<Outgoing> { Success, new ItemNotice(NoticeAppearanceDye, character, Wrapper.Name(known), Wrapper.Int32(dye)) };
        if (Same(character.Outfit ?? "", known)) messages.Add(new PawnDye(characterId, dye));
        return new Outcome(player with { Events = events with { Dyes = dyes } }, $"{characterId}: dye {dye} of {known}", messages);
    }

    public static int DyeOf(PlayerEvents? events, string characterId, string? outfit) => outfit is null ? -1 : events?.Dyes?.GetValueOrDefault($"{characterId}/{outfit}", -1) ?? -1;

    static bool On(IReadOnlyList<(byte Type, byte[] Data)> values) => values.Count > 3 && values[3].Data.Any(b => b != 0);

    static bool MatchesOutfit(string characterId, string? equippedOutfit, string outfit) =>
        equippedOutfit is null ? Same(outfit, DefaultOutfit) || Same(outfit, $"Fashion_{characterId}_0") : Same(outfit, equippedOutfit);

    /// <summary>Decorations worn on the character's currently equipped outfit, for the pawn's FashionDyeData.DecorationIDs.</summary>
    public static IReadOnlyList<string> ActiveDecorations(string characterId, string? equippedOutfit, IReadOnlyList<WornDecoration>? worn) =>
        [.. (worn ?? []).Where(d => d.CharacterId == characterId && MatchesOutfit(characterId, equippedOutfit, d.Outfit)).Select(d => d.Decoration).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>UE5 RepLayout TArray&lt;FName&gt; for AHTPlayerCharacter.FashionDyeData.DecorationIDs (handle 98).</summary>
    public static void WritePawnDecorations(BitWriter w, IReadOnlyList<string> decorations)
    {
        w.WriteUInt16((ushort)decorations.Count);
        for (uint i = 0; i < decorations.Count; i++)
        {
            w.WritePackedUInt32(i + 1);
            RpcWriter.RawName(w, decorations[(int)i]);
        }
        w.WritePackedUInt32(0);
    }

    /// <summary>DecorationEquipData [outfit, decorations] and DecorationEmojiEquipData [outfit, decoration, emoji] of a character item.</summary>
    public static void WriteDecorations(BitWriter w, IReadOnlyList<WornDecoration>? worn)
    {
        var outfits = (worn ?? []).GroupBy(d => d.Outfit, StringComparer.OrdinalIgnoreCase).ToList();
        w.WriteUInt16((ushort)outfits.Count);
        foreach (var outfit in outfits)
        {
            RpcWriter.RawName(w, outfit.Key);
            w.WriteUInt16((ushort)outfit.Count());
            foreach (var d in outfit) RpcWriter.RawName(w, d.Decoration);
        }
        var emojis = (worn ?? []).Where(d => d.Emoji is not null).ToList();
        w.WriteUInt16((ushort)emojis.Count);
        foreach (var d in emojis) { RpcWriter.RawName(w, d.Outfit); RpcWriter.RawName(w, d.Decoration); RpcWriter.RawName(w, d.Emoji!); }
    }

    public const uint OutfitHandle = 95, DyeHandle = 96, DecorationHandle = 98, GlideHandle = 102; // pawn: FashionDyeData.FashionID, FashionDyeData.DecorationIDs, GlideFashionID

    internal static StateRpc Success => new(MessageFn, w => w.Text("ui_appearance_equip_success").Default().Name("Common"));

    /// <summary>AppearanceEquipData and FashionDyeDataArray of a character item: only what is not the default.</summary>
    public static void WriteEquipped(BitWriter w, string? outfit, string? glide, int dye = -1)
    {
        string[] worn = [.. new[] { outfit, glide }.OfType<string>()];
        w.WriteUInt16((ushort)worn.Length);
        foreach (string id in worn) RpcWriter.RawName(w, id);
        w.WriteUInt16((ushort)(outfit is null ? 0 : 1));
        if (outfit is null) return;
        RpcWriter.RawName(w, outfit);
        w.WriteInt32(dye); // -1: none
    }

    /// <summary>TArray of {object, properties}; each value is its own bit stream, padded to a byte and not compressed.</summary>
    internal static void WriteProperties(BitWriter w, ulong owner, IReadOnlyList<(string Name, IReadOnlyList<string> Names)> properties,
        IReadOnlyList<(string Name, Action<BitWriter> Value)>? more = null)
    {
        w.WriteBit(true);
        w.WriteUInt16(1);
        w.WriteBits(0, 34);
        w.WritePackedUInt64(owner);
        w.WriteInt32(properties.Count + (more?.Count ?? 0));
        foreach (var (name, names) in properties) WriteProperty(w, name, names);
        foreach (var (name, value) in more ?? []) WriteProperty(w, name, value);
    }

    internal static void WriteProperty(BitWriter w, string name, IReadOnlyList<string> names) => WriteProperty(w, name, value =>
    {
        value.WriteUInt16((ushort)names.Count);
        foreach (string id in names) RpcWriter.RawName(value, id);
    });

    internal static void WriteProperty(BitWriter w, string name, Action<BitWriter> write)
    {
        RpcWriter.RawName(w, name);
        var value = new BitWriter();
        write(value);
        int length = (value.Position + 7) / 8;
        w.WriteInt32(length);
        w.WriteBytes(value.ToRawBytes()[..length]);
        w.WriteInt32(0); // not compressed
    }

    static string Text((byte Type, byte[] Data) value) => value is { Type: 15, Data.Length: > 4 }
        ? Encoding.UTF8.GetString(value.Data, 4, value.Data.Length - 5) : throw new InvalidDataException("The parameter is not a name.");
}

/// <summary>One appearance property of a pawn; only sent if the character is in the world.</summary>
internal sealed record PawnLook(string CharacterId, uint Handle, string Appearance) : Outgoing;

/// <summary>Colour of the outfit that a pawn wears.</summary>
internal sealed record PawnDye(string CharacterId, int Dye) : Outgoing;

/// <summary>Decorations worn on the character's active outfit (FashionDyeData.DecorationIDs, handle 98).</summary>
internal sealed record PawnDecorations(string CharacterId, IReadOnlyList<string> Decorations) : Outgoing;
