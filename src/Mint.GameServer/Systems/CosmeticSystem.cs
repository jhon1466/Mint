using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Items that the game uses as soon as they arrive and that unlock something of the account: portraits, frames, cards, medals,
/// titles, wallpapers and phone cases (F-321). The item stays in the account as the proof of the unlock, like the outfits, and
/// is never shown in the bag. Lists and answers come from the client's own copy of the server functions
/// (RVA 0x844A500, 0x8434CF0 and 0x84CA4C0).
/// </summary>
internal static class CosmeticSystem
{
    public const int ThemeRequestFn = 707, ThemeReplyFn = 339; // Server/ClientMobileSettingCommonRPC
    const int ChangeTheme = 1, ChangeShell = 2, ResetShell = 3, TypeBits = 3;
    public const string DefaultTheme = "DefaultTheme";
    static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;

    public static bool IsUnlock(GameDataManager data, string itemId) =>
        data.Progression.Items.TryGetValue(itemId, out var item) && (item.Unlock is not null || item.Type != "FASHION" && item.Uses?.Any(u => u.Kind == ItemUseKind.Dye) == true);

    /// <summary>Dyes of each outfit that the account can wear.</summary>
    public static IReadOnlyDictionary<string, List<int>> Dyes(GameDataManager data, PlayerProfile player) =>
        (player.Items ?? []).SelectMany(i => data.Progression.Items.GetValueOrDefault(i.ItemId)?.Uses ?? []).Where(u => u.Kind == ItemUseKind.Dye)
            .GroupBy(u => u.Target, Ids).ToDictionary(g => g.Key, g => g.SelectMany(u => u.Dyes!).Distinct().Order().ToList(), Ids);

    /// <summary>FUnlockedFashionDyeData: outfit, dye and dyes unlocked.</summary>
    static void WriteDyes(BitWriter w, IReadOnlyDictionary<string, List<int>> dyes)
    {
        w.WriteUInt16((ushort)dyes.Count);
        foreach (var (outfit, ids) in dyes) { RpcWriter.RawName(w, outfit); w.WriteInt32(-1); w.WriteUInt16((ushort)ids.Count); foreach (int id in ids) w.WriteInt32(id); }
    }

    /// <summary>What the bag of the client never holds.</summary>
    public static bool Hidden(GameDataManager data, string itemId) => IsUnlock(data, itemId) || AppearanceSystem.IsAppearanceItem(data, itemId);

    static IEnumerable<(CosmeticUnlock Unlock, PlayerItem Item)> All(GameDataManager data, PlayerProfile player) =>
        (player.Items ?? []).Where(i => i.Amount > 0).Select(i => (data.Progression.Items.GetValueOrDefault(i.ItemId)?.Unlock!, i)).Where(u => u.Item1 is not null);

    public static IReadOnlyList<string> Unlocked(GameDataManager data, PlayerProfile player, CosmeticKind kind) =>
        [.. All(data, player).Where(u => u.Unlock.Kind == kind).Select(u => u.Unlock.Id).Distinct(Ids)];

    static StateRpc Properties(GameDataManager data, PlayerProfile player)
    {
        var chosen = player.Events?.Phone ?? PlayerPhone.Empty;
        return new StateRpc(AppearanceSystem.PropertiesFn, w => AppearanceSystem.WriteProperties(w.Raw, CharacterSystem.PlayerStateGuid,
            [("UnlockedMenuTheme", [DefaultTheme, .. Unlocked(data, player, CosmeticKind.Theme)]), ("UnlockedMobileShell", Unlocked(data, player, CosmeticKind.Shell))],
            [("CurMenuThemeID", v => RpcWriter.RawName(v, chosen.Theme ?? DefaultTheme)), .. chosen.Shells.Count == 0 && player.Events?.Phone is null ? new (string, Action<BitWriter>)[0] : [("CurMobileShellData", v => WriteShells(v, chosen))],
                .. Dyes(data, player) is { Count: > 0 } dyes ? new (string, Action<BitWriter>)[] { ("UnlockedFashionDyeDataArray", v => WriteDyes(v, dyes)) } : []]));
    }

    static void WriteShells(BitWriter w, PlayerPhone phone)
    {
        w.WriteUInt16((ushort)phone.Shells.Count);
        foreach (var (character, shell) in phone.Shells) { RpcWriter.RawName(w, character); RpcWriter.RawName(w, shell); }
    }

    public static IReadOnlyList<Outgoing> Login(GameDataManager data, PlayerProfile player) => [.. ProfileSystem.Lists(data, player), Properties(data, player)];

    /// <summary>Tells the client what an account has just unlocked; null when nothing changed.</summary>
    public static IReadOnlyList<Outgoing>? Changed(GameDataManager data, PlayerProfile before, PlayerProfile after)
    {
        static List<string> Keys(GameDataManager data, PlayerProfile p) => [.. All(data, p).Select(u => u.Unlock.Kind + ":" + u.Unlock.Id), .. Dyes(data, p).Select(d => d.Key + ":" + string.Join(",", d.Value))];
        return Keys(data, before).SequenceEqual(Keys(data, after)) ? null : Login(data, after);
    }

    /// <summary>
    /// "Use" on an unlock that an older Mint left in the bag: it leaves the bag and what it unlocks is told again.
    /// </summary>
    public static Outcome? Use(GameDataManager data, PlayerProfile player, PlayerItem item, long amount, IReadOnlyList<Wrapper> parameters) =>
        !IsUnlock(data, item.ItemId) ? null : new Outcome(player, $"{item.ItemId} unlocked again",
        [
            new PlayerComponentRpc(PlayerComponent.Inventory, QuickBarSystem.UsedFn, w => w.Name(item.ItemId).Int64(amount).Wrappers([.. parameters]).Bool(true).Int32(QuickBarSystem.UseReason)),
            ProgressionSystem.Removal(item, QuickBarSystem.UseReason),
            .. Login(data, player),
        ]);

    /// <summary>Wallpaper and phone case. The names of the request are looked up among what the account has.</summary>
    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args)
    {
        if (channel != 4 || function != ThemeRequestFn) return null;
        int type = args.Enum(TypeBits);
        var values = GachaSystem.Values(args);
        var names = values.Select(v => v.Word).Where(n => n.Length > 0).ToList();
        var phone = player.Events?.Phone ?? PlayerPhone.Empty;
        Outcome Save(PlayerPhone changed, string what, params Wrapper[] answer)
        {
            var after = player with { Events = (player.Events ?? PlayerEvents.Empty) with { Phone = changed } };
            return new Outcome(after, what, [Properties(data, after), new StateRpc(ThemeReplyFn, w => w.Enum(type, TypeBits).Wrappers(answer))]);
        }
        switch (type)
        {
            case ChangeTheme:
                string theme = names.LastOrDefault() ?? "";
                if (Unlocked(data, player, CosmeticKind.Theme).Append(DefaultTheme).FirstOrDefault(t => Ids.Equals(t, theme)) is not { } known) return Outcome.Refuse($"wallpaper \"{theme}\" is not unlocked");
                return Save(phone with { Theme = known }, $"wallpaper {known}", Wrapper.Name(known));
            case ChangeShell or ResetShell:
                var shells = new Dictionary<string, string>(phone.Shells);
                string character = names.FirstOrDefault(n => (player.Characters ?? []).Any(c => c.CharacterId == n)) ?? "";
                if (character == "") return Outcome.Refuse($"phone case without a character ({string.Join(", ", names)})");
                string shell = "None";
                if (type == ResetShell) shells.Remove(character);
                else if (Unlocked(data, player, CosmeticKind.Shell).FirstOrDefault(s => names.Contains(s, Ids)) is { } owned) shells[character] = shell = owned;
                else return Outcome.Refuse($"phone case {string.Join(", ", names)} is not unlocked");
                var changed = phone with { Shells = shells };
                return Save(changed, $"phone case of {character}: {shell}", ShellList(changed), Wrapper.Name(shell));
            default: return Outcome.Refuse($"phone request {type} is not known");
        }
    }

    static Wrapper ShellList(PlayerPhone phone)
    {
        var bytes = new VehicleSystem.Bytes().Int(phone.Shells.Count);
        foreach (var (character, shell) in phone.Shells) bytes.Text(character).Text(shell);
        return new Wrapper(36, bytes.ToArray(), "FMobileShellData");
    }

    /// <summary>FTitleSystemRecord: id, when it ends (UTC ticks, 0 never), value written in it and variant.</summary>
    public static Wrapper Titles(GameDataManager data, PlayerProfile player, DateTimeOffset now)
    {
        var titles = OwnedTitles(data, player, now);
        var bytes = new VehicleSystem.Bytes().Int(titles.Count);
        foreach (var (id, ends) in titles) bytes.Text(id).Raw(BitConverter.GetBytes(ServerTime.Local(ends))).Raw(new byte[8]).Int(-1);
        return new Wrapper(36, bytes.ToArray(), "FTitleSystemRecord");
    }

    public static IReadOnlyList<(string Id, long Ends)> OwnedTitles(GameDataManager data, PlayerProfile player, DateTimeOffset now) =>
        [.. All(data, player).Where(u => u.Unlock.Kind == CosmeticKind.Title)
            .Select(u => (u.Unlock.Id, u.Unlock.Hours > 0 ? DateTimeOffset.FromUnixTimeSeconds(u.Item.ObtainedUnixSeconds).AddHours(u.Unlock.Hours).UtcTicks : 0L))
            .Where(t => t.Item2 == 0 || t.Item2 > now.UtcTicks).DistinctBy(t => t.Id, Ids)];
}
