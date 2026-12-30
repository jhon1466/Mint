using System.Text;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Bytes = Mint.GameServer.Systems.VehicleSystem.Bytes;

namespace Mint.GameServer.Systems;

/// <summary>
/// Events of the "limited time" tab (F-233). The client has no list of its own: the server describes each one, with its dates
/// and what the account has done. Mint offers those whose system it has, the limited dice boards and Fork lotteries, from its
/// own tables. Two boards at a time for 21 days, as the official calendar.
/// </summary>
internal static class OpActivitySystem
{
    public const int EventFn = 362, RequestFn = 721;
    const int AddMessage = 0, SaveMessage = 5, Waiting = 1;
    internal const int Running = 2;
    const string SaveBase = "OpActivitySaveDataBase", SaveGift = "OpActivitySaveData_LotteryGift", SavePage = "OpActivitySaveData_MonopolyLottery";

    internal sealed record Event(int Id, int State, string Type, string Name, string Title, string Description, int Sort,
        long Open, long Close, long Remove, string Ui, string Custom, byte[] Save);

    static readonly DateTime FirstTurn = new(2026, 12, 22, 22, 30, 0, DateTimeKind.Utc);
    static readonly TimeSpan Turn = TimeSpan.FromDays(21), Gap = TimeSpan.FromMinutes(30);
    /// <summary>Order seen in the official calendar; the other boards follow in the order of the table.</summary>
    static readonly string[] Seen = ["Lottery_Yiluoyi", "Lottery_Nixia", "Lottery_Canhong", "Lottery_Huili"];

    static List<LotteryModule> Boards(GameDataManager data)
    {
        var limited = data.Lottery.Modules.Where(m => m.Activity).ToList();
        return [.. limited.OrderBy(m => Array.FindIndex(Seen, s => s.Equals(m.Id, StringComparison.OrdinalIgnoreCase)) is var i && i < 0 ? Seen.Length : i)];
    }

    /// <summary>The turn that is running and the next one; those whose page was opened are no longer news.</summary>
    public static IReadOnlyList<Event> Current(GameDataManager data, PlayerProfile player, DateTimeOffset now) =>
        [.. All(data, player, now).Select(e => EventSystem.Of(player).Seen?.Contains(e.Id) == true ? e with { Save = Read(e.Save) } : e)];

    /// <summary>The same data with its news flags off, as the official server sends an event that was opened.</summary>
    internal static byte[] Read(byte[] save)
    {
        byte[] read = [.. save];
        foreach (string flag in new[] { "HasUnReadData", "HasUnRead" })
        {
            byte[] tag = Flag(flag, true).ToArray();
            if (read.AsSpan().IndexOf(tag) is >= 0 and var at) read[at + tag.Length - 1] = 0;
        }
        return read;
    }

    /// <summary>What the account is offered: nothing while the menu is locked.</summary>
    public static IReadOnlyList<Event> Offered(GameDataManager data, PlayerProfile player, DateTimeOffset now) =>
        !player.Sandbox && EventSystem.Unlocked(data, player, "Activity") ? Current(data, player, now) : [];

    static IReadOnlyList<Event> All(GameDataManager data, PlayerProfile player, DateTimeOffset now)
    {
        var boards = Boards(data);
        var events = new List<Event>();
        if (NetFishingSystem.Event(data, player, now) is { } fishing) events.Add(fishing);
        events.AddRange(AbyssSystem.Events(data, now));
        if (boards.Count < 2) return events;
        int turns = (boards.Count + 1) / 2;
        long turn = (long)Math.Floor((now.UtcDateTime - FirstTurn) / Turn);
        for (int next = 0; next < 2; next++)
        {
            int k = (int)(((turn + next) % turns + turns) % turns);
            var open = FirstTurn + Turn * (turn + next);
            var pair = boards.Skip(k * 2).Take(2).ToList();
            int state = next == 0 ? Running : Waiting;
            Event Make(int id, string type, string title, int sort, string ui, string custom, byte[] save) =>
                new(id, state, type, title, title, title, sort, open.Ticks, (open + Turn - Gap).Ticks, (open + Turn - Gap).Ticks, ui, custom, save);
            int first = 1 + (int)((turn + next) % 1000 + 1000) % 1000 * 5;
            events.Add(Make(first, "LotteryActivity", string.Join(" / ", pair.Select(m => Title(data, m))), 15, "1", string.Join(",", pair.Select(m => m.Id)), Page(TeachSystem.Page(player, first))));
            for (int i = 0; i < pair.Count; i++)
            {
                events.Add(Make(first + 1 + i, "MonopolyLottery", Title(data, pair[i]), 1 + i, pair[i].Id, pair[i].Id, Gifts(pair[i], player.Gacha)));
                if (data.Lottery.Forks.Keys.FirstOrDefault(f => f.Equals("Fork" + pair[i].Id, StringComparison.OrdinalIgnoreCase)) is { } fork)
                    events.Add(Make(first + 3 + i, "ForkLottery", $"{Title(data, pair[i])}: arco", 1 + i, fork, fork, Saved(SaveBase, new Bytes())));
            }
        }
        return events;
    }

    /// <summary>Name of the character of the board, which is the only S that its guarantee can give.</summary>
    static string Title(GameDataManager data, LotteryModule module) =>
        data.DropGroups.GetValueOrDefault(module.GuaranteeDrop) is not null && RewardSystem.Resolve(data, module.GuaranteeDrop, 1, 1, new Random(0)) is { Count: > 0 } prize
            && data.Progression.Items.GetValueOrDefault(prize[0].ItemId)?.Type == "CHARACTER" && data.Progression.Names.TryGetValue(prize[0].ItemId, out var name)
            ? name : module.Id.Replace("Lottery_", "");

    static byte[] Gifts(LotteryModule module, PlayerGacha? gacha)
    {
        var progress = gacha?.Modules?.FirstOrDefault(m => m.ModuleId == module.Id) ?? new GachaModule(module.Id);
        return Gifts(module.Id, progress.Rolls, [.. module.Gifts.Where(g => g.Rolls <= progress.Paid).OrderBy(g => g.Rolls).Select(g => g.Drop)]);
    }

    internal static byte[] Gifts(string module, int rolls, IReadOnlyList<string> taken) => Saved(SaveGift, new Bytes()
        .Tag("RollCount", new Bytes().Int(rolls), "IntProperty", 0)
        .Tag("CanGetGiftAward", Names(taken), "ArrayProperty", 1, "NameProperty", 0)
        .Tag("HasGetGiftAward", Names(taken), "ArrayProperty", 1, "NameProperty", 0)
        .Tag("ModuleID", new Bytes().Text(module), "NameProperty", 0)
        .Append(Flag("bRead", true)));

    /// <summary>The page of the boards that are running now: its event and the boards, whose characters can be tried there.</summary>
    public static (int Id, IReadOnlyList<string> Boards)? TrialPage(GameDataManager data, DateTimeOffset now) =>
        All(data, new PlayerProfile(0, 0, "", ""), now).FirstOrDefault(e => e is { Type: "LotteryActivity", State: Running }) is { } page ? (page.Id, page.Custom.Split(',')) : null;

    internal static byte[] Page(PlayerTeach? tried = null) => Saved(SavePage, new Bytes().Append(Flag("bCanGetAward", false)).Append(Flag("bIsAwardGet", false)).Append(Flag("HasUnRead", tried?.Paid is not { Count: > 0 }))
        .Tag("FinishedTrialCharacterIDs", Names(tried?.Tried ?? []), "ArrayProperty", 1, "NameProperty", 0)
        .Tag("HasGetTeachAWard", Names(tried?.Paid ?? []), "ArrayProperty", 1, "NameProperty", 0));

    static Bytes Names(IReadOnlyList<string> names)
    {
        var bytes = new Bytes().Int(names.Count);
        foreach (string name in names) bytes.Text(name);
        return bytes;
    }

    /// <summary>A bool keeps its value in the flags of the tag and has no data.</summary>
    internal static Bytes Flag(string name, bool value) => new Bytes().Text(name).Text("BoolProperty").Int(0).Int(0).Byte(value ? (byte)0x10 : (byte)0);

    /// <summary>[size][class][size of its properties][properties, "None"].</summary>
    internal static byte[] Saved(string type, Bytes own)
    {
        byte[] data = own.Tag("Version", new Bytes().Int(1), "IntProperty", 0)
            .Tag("GotRewards", new Bytes().Int(0), "ArrayProperty", 1, "IntProperty", 0)
            .Append(Flag("UseReadRedPoint", true)).Append(Flag("HasUnReadData", true)).Text("None").ToArray();
        byte[] all = new Bytes().Text("/Script/HTGame." + type).Int(data.Length).Raw(data).ToArray();
        return new Bytes().Int(all.Length).Raw(all).ToArray();
    }

    /// <summary>FString: one byte per character, or UTF-16 with a negative length.</summary>
    static Bytes Words(this Bytes bytes, string text)
    {
        if (text.Length == 0) return bytes.Int(0);
        return text.All(char.IsAscii) ? bytes.Text(text) : bytes.Int(-(text.Length + 1)).Raw(Encoding.Unicode.GetBytes(text + "\0"));
    }

    static Bytes Long(this Bytes bytes, long value) => bytes.Raw(BitConverter.GetBytes(value));

    static StateRpc Message(int type, IReadOnlyList<Wrapper> values) => HottaMessage(EventFn, type, [.. values]);

    /// <summary>FHottaRpcMessage of any function: [values][0][type].</summary>
    internal static StateRpc HottaMessage(int function, int type, params Wrapper[] values) => new(function, w =>
    {
        w.Raw.WriteBit(true);
        w.Raw.WriteUInt16((ushort)values.Length);
        foreach (var value in values)
        {
            w.Raw.WriteByte(value.Type);
            if (value.TypeName is { } name) RpcWriter.RawName(w.Raw, name);
            w.Raw.WriteInt32(value.Data.Length);
            w.Raw.WriteBytes(value.Data);
        }
        w.Raw.WriteInt32(0);
        w.Raw.WriteInt32(type);
    });

    internal static StateRpc Add(IReadOnlyList<Event> events) => Message(AddMessage, [.. events.SelectMany(e => (Wrapper[])
    [
        Wrapper.Int32(e.Id), Wrapper.Enum(e.State),
        new Wrapper(38, new Bytes().Int(1).Words(e.Type).Words(e.Name).Words(e.Title).Words(e.Description).Int(e.Sort)
            .Long(e.Open).Long(e.Close).Long(e.Remove).Words(e.Ui).Words(e.Custom).Int(0).ToArray(), "FOpActivityConfig"),
        new Wrapper(36, e.Save, "uint8"),
    ])]);

    internal static StateRpc Save(int id, byte[] save) => Message(SaveMessage, [Wrapper.Int32(id), new Wrapper(36, save, "uint8")]);

    /// <summary>The events when the account enters, five in each message as the official server; none while the menu is locked.</summary>
    public static IReadOnlyList<Outgoing> Login(GameDataManager data, PlayerProfile player, DateTimeOffset now) =>
        [.. Offered(data, player, now).Chunk(5).Select(e => Add(e))];

    /// <summary>What a change adds: the events when their menu opens, or the progress of a board that was rolled.</summary>
    public static void Follow(GameDataManager data, PlayerProfile before, PlayerProfile after, List<Outgoing> messages, DateTimeOffset now)
    {
        if (!EventSystem.Unlocked(data, after, "Activity")) return;
        if (!EventSystem.Unlocked(data, before, "Activity")) { messages.AddRange(Login(data, after, now)); return; }
        if (ReferenceEquals(before.Gacha, after.Gacha) && ReferenceEquals(before.Events?.NetFishing, after.Events?.NetFishing) && ReferenceEquals(before.Events?.Teach, after.Events?.Teach)) return;
        var old = Current(data, before, now).ToDictionary(e => e.Id, e => e.Save);
        messages.AddRange(Current(data, after, now).Where(e => !old.TryGetValue(e.Id, out var was) || !e.Save.AsSpan().SequenceEqual(was)).Select(e => Save(e.Id, e.Save)));
    }
}
