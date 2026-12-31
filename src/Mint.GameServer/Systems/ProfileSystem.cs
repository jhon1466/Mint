using System.Text;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Portrait, frame and card background of the player (F-176). Message numbers and the "only if unlocked" rule come from
/// the client's own copy of the server function; formats from the 27/12 captures.
/// </summary>
internal static class ProfileSystem
{
    public const int EditFn = 631, ClientEditFn = 282;                       // Server/ClientEditPlayerInfoRPC
    public const uint AvatarHandle = 131, FrameHandle = 132, BackgroundHandle = 133, TitleHandle = 134; // PlayerState.CurAvatar
    public const string DefaultFrame = "1", DefaultBackground = "1";
    const int RequestAll = 0, SetAvatar = 1, SetFrame = 2, SetBackground = 17,
        QueryBackgrounds = 16, QueryMedals = 18, SetMedal = 19, SetTitle = 20, QueryTitles = 21, ClearTitle = 22;
    const int AvatarChanged = 1, FrameChanged = 2, AvatarList = 4, FrameList = 5, BackgroundList = 11, BackgroundChanged = 12, AllMedals = 13, TitleList = 15, TitleChanged = 16, MedalList = 17, MedalPlaces = 4;

    static int Sex(PlayerProfile player) => player.Sex ?? 0;

    /// <summary>Default portrait of the protagonist chosen, and one for each character owned.</summary>
    public static IReadOnlyList<string> Avatars(GameDataManager data, PlayerProfile player)
    {
        var rows = data.Progression.Avatars;
        var owned = (player.Characters ?? []).Select(c => c.CharacterId);
        return [.. rows.Where(r => r.Value.Automatic && r.Value.Fits(Sex(player))).Select(r => r.Key),
            .. owned.Where(id => rows.TryGetValue(id, out var row) && !row.NeedsSex),
            .. CosmeticSystem.Unlocked(data, player, CosmeticKind.Portrait),
            .. AppearanceSystem.Unlocked(data, player).Where(rows.ContainsKey)]; // the portrait of an outfit has its name
    }

    /// <summary>Portrait in use; the default one if the saved one is no longer valid.</summary>
    public static string Avatar(GameDataManager data, PlayerProfile player)
    {
        var unlocked = Avatars(data, player);
        return player.Avatar is { } saved && unlocked.Contains(saved) ? saved : unlocked.Count > 0 ? unlocked[0] : "None";
    }

    static PlayerCard Card(PlayerProfile player) => player.Events?.Card ?? PlayerCard.Empty;
    static IReadOnlyList<string> Frames(GameDataManager data, PlayerProfile player) => [DefaultFrame, .. CosmeticSystem.Unlocked(data, player, CosmeticKind.Frame)];
    static IReadOnlyList<string> Backgrounds(GameDataManager data, PlayerProfile player) => [DefaultBackground, .. CosmeticSystem.Unlocked(data, player, CosmeticKind.Card)];
    static string? Known(IEnumerable<string> list, string? id) => list.FirstOrDefault(x => x.Equals(id, StringComparison.OrdinalIgnoreCase));
    public static string Frame(GameDataManager data, PlayerProfile player) => Known(Frames(data, player), Card(player).Frame) ?? DefaultFrame;
    public static string Background(GameDataManager data, PlayerProfile player) => Known(Backgrounds(data, player), Card(player).Background) ?? DefaultBackground;
    public static string? Title(GameDataManager data, PlayerProfile player) => Known(CosmeticSystem.OwnedTitles(data, player, DateTimeOffset.UtcNow).Select(t => t.Id), Card(player).Title);
    static IReadOnlyList<string> Medals(GameDataManager data, PlayerProfile player)
    {
        var owned = CosmeticSystem.Unlocked(data, player, CosmeticKind.Medal);
        return [.. Enumerable.Range(0, MedalPlaces).Select(i => Known(owned, Card(player).Medals?.ElementAtOrDefault(i)) ?? "None")];
    }

    static StateRpc Reply(int type, params Wrapper[] values) => new(ClientEditFn, w => w.Int32(type).Wrappers(values));
    static StateRpc MedalsMessage(GameDataManager data, PlayerProfile player) => Reply(AllMedals, Wrapper.Names(CosmeticSystem.Unlocked(data, player, CosmeticKind.Medal)));

    /// <summary>Every list of the profile that an item can make longer.</summary>
    public static IReadOnlyList<Outgoing> Lists(GameDataManager data, PlayerProfile player) =>
    [
        List(data, player), Reply(FrameList, Wrapper.Names(Frames(data, player))), Reply(BackgroundList, Wrapper.Names(Backgrounds(data, player))),
        MedalsMessage(data, player), Reply(TitleList, CosmeticSystem.Titles(data, player, DateTimeOffset.UtcNow)),
    ];

    static Outcome? HandleCard(GameDataManager data, PlayerProfile player, int type, RpcReader args)
    {
        Outcome Save(PlayerCard card, string what, Func<PlayerProfile, IReadOnlyList<Outgoing>> messages)
        {
            var after = player with { Events = (player.Events ?? PlayerEvents.Empty) with { Card = card } };
            return new Outcome(after, what, messages(after));
        }
        switch (type)
        {
            case QueryBackgrounds: return new Outcome(player, "cards sent", [Reply(BackgroundList, Wrapper.Names(Backgrounds(data, player)))]);
            case QueryMedals: return new Outcome(player, "medals sent", [MedalsMessage(data, player), Reply(MedalList, Wrapper.Names(Medals(data, player)))]);
            case QueryTitles: return new Outcome(player, "titles sent", [Reply(TitleList, CosmeticSystem.Titles(data, player, DateTimeOffset.UtcNow))]);
            case ClearTitle: return Save(Card(player) with { Title = null }, "no title", _ => [new StateField(TitleHandle, w => RpcWriter.RawName(w, "None")), Reply(TitleChanged)]);
            case SetFrame or SetBackground or SetTitle:
            {
                string id = ReadName(args);
                var allowed = type == SetFrame ? Frames(data, player) : type == SetBackground ? Backgrounds(data, player) : [.. CosmeticSystem.OwnedTitles(data, player, DateTimeOffset.UtcNow).Select(t => t.Id)];
                if (Known(allowed, id) is not { } known) return Outcome.Refuse($"profile {type}: {id} is not unlocked");
                if (type == SetFrame) return Save(Card(player) with { Frame = known }, $"frame {known}", _ => [Reply(FrameChanged, Wrapper.Name(known))]);
                // The answers of these two only refresh the screen: what is in use travels in PlayerState.CurAvatar.
                if (type == SetBackground) return Save(Card(player) with { Background = known }, $"card {known}", _ => [new StateField(BackgroundHandle, w => RpcWriter.RawName(w, known)), Reply(BackgroundChanged, Wrapper.Name(known))]);
                return Save(Card(player) with { Title = known }, $"title {known}", _ =>
                    [new StateField(TitleHandle, w => RpcWriter.RawName(w, known)), Reply(TitleChanged, Wrapper.Name(known), Wrapper.Int64(0), Wrapper.Int32(-1))]);
            }
            case SetMedal:
            {
                var values = GachaSystem.Values(args);
                if (values.Count != 2 || values[0].Number is < 0 or >= MedalPlaces) return Outcome.Refuse("medal without a place");
                string id = values[1].Word is { Length: > 0 } word ? word : "None";
                string? medal = id == "None" ? id : Known(CosmeticSystem.Unlocked(data, player, CosmeticKind.Medal), id);
                if (medal is null) return Outcome.Refuse($"medal {id} is not unlocked");
                var places = Medals(data, player).Select(m => m == medal ? "None" : m).ToArray(); // one medal, one place
                places[values[0].Number] = medal;
                return Save(Card(player) with { Medals = places }, $"medal {medal}", after => [Reply(MedalList, Wrapper.Names(Medals(data, after)))]);
            }
            default: return null;
        }
    }

    public static StateRpc List(GameDataManager data, PlayerProfile player) =>
        new(ClientEditFn, w => w.Int32(AvatarList).Wrappers(Wrapper.Names(Avatars(data, player))));

    public static IReadOnlyList<Outgoing> Login(GameDataManager data, PlayerProfile player) =>
    [
        new StateRpc(ClientEditFn, w => w.Int32(MedalList).Wrappers(Wrapper.Names(Medals(data, player)))),
        List(data, player),
    ];

    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args)
    {
        if (channel != 4 || function != EditFn) return null;
        int type = args.Int32();
        if (type == RequestAll)
            return new Outcome(player, "profile sent", [new StateRpc(ClientEditFn, w => w.Int32(RequestAll).Wrappers(
                Current(data, player), Wrapper.Names(Avatars(data, player)), Wrapper.Names(Frames(data, player))))]);
        if (HandleCard(data, player, type, args) is { } card) return card;
        if (type != SetAvatar) return Outcome.Refuse($"profile change {type} is not supported yet");
        string id = ReadName(args);
        if (Known(Avatars(data, player), id) is not { } picture) return Outcome.Refuse($"profile picture {id} is not unlocked");
        return new Outcome(player with { Avatar = picture }, $"profile picture {picture}", [Reply(AvatarChanged, Wrapper.Name(picture))]);
    }

    /// <summary>Every official profile message of a female account has to come out equal, bit by bit.</summary>
    internal static bool RunCapture(GameDataManager data, string path, Action<string> log)
    {
        var rows = System.Text.Json.JsonSerializer.Deserialize<List<System.Text.Json.JsonElement>>(File.ReadAllText(path))!;
        var player = new PlayerProfile(1, 1, "", "", Sex: 0, Characters: []);
        var built = new HashSet<string>();
        void Add(Outgoing message)
        {
            var w = new BitWriter();
            ((StateRpc)message).Args(new RpcWriter(w));
            built.Add($"{w.Position}:{Convert.ToHexString(w.ToRawBytes())}");
        }
        foreach (string id in new[] { "1051", "1019", "1033", "1020" })
        {
            player = player with { Characters = [.. player.Characters!, new PlayerCharacter(id, 1)] };
            foreach (var message in Login(data, player)) Add(message);
        }
        var all = new BitWriter();
        new RpcWriter(all).Int32(RequestAll).Wrappers();
        foreach (var message in Handle(data, player, 4, EditFn, new RpcReader(new BitReader(all.ToRawBytes()), all.Position))!.Messages) Add(message);
        int equal = rows.Count(r => built.Contains($"{r[0].GetInt32()}:{r[1].GetString()!.ToUpperInvariant()}"));
        bool male = Avatar(data, player with { Sex = 1 }) == "2" && Avatar(data, player) == "1" && Avatar(data, player with { Avatar = "1019" }) == "1019"
            && Avatar(data, player with { Avatar = "1003" }) == "1";
        log($"profile: {equal}/{rows.Count} official messages equal bit by bit, portraits {(male ? "OK" : "FAIL")}");
        return rows.Count > 0 && equal == rows.Count && male;
    }

    /// <summary>FAvatar: portrait, frame, background, title, custom title value and title index.</summary>
    static Wrapper Current(GameDataManager data, PlayerProfile player)
    {
        var bytes = new List<byte>();
        foreach (string id in new[] { Avatar(data, player), Frame(data, player), Background(data, player), Title(data, player) ?? "None" }) bytes.AddRange(Wrapper.Name(id).Data);
        bytes.AddRange(new byte[8]);
        bytes.AddRange(BitConverter.GetBytes(-1));
        return new Wrapper(38, [.. bytes], "FAvatar");
    }

    static string ReadName(RpcReader args)
    {
        if (!args.Bool()) throw new InvalidDataException("The change has no parameters.");
        var values = CombatSystem.ReadWrappers(args.Raw, args.Raw.Position + args.Left);
        if (values.Count != 1 || values[0] is not { Type: 15, Data: { Length: > 5 } text }) throw new InvalidDataException("The parameter is not one name.");
        return Encoding.UTF8.GetString(text, 4, text.Length - 5);
    }
}
