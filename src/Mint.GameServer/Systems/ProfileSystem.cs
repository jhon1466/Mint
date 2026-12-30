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
    public const uint AvatarHandle = 131, FrameHandle = 132, BackgroundHandle = 133; // PlayerState.CurAvatar
    public const string DefaultFrame = "1", DefaultBackground = "1";
    const int RequestAll = 0, SetAvatar = 1, SetFrame = 2, SetBackground = 17;
    const int AvatarChanged = 1, FrameChanged = 2, AvatarList = 4, MedalList = 17;

    static int Sex(PlayerProfile player) => player.Sex ?? 0;

    /// <summary>Default portrait of the protagonist chosen, and one for each character owned.</summary>
    public static IReadOnlyList<string> Avatars(GameDataManager data, PlayerProfile player)
    {
        var rows = data.Progression.Avatars;
        var owned = (player.Characters ?? []).Select(c => c.CharacterId);
        return [.. rows.Where(r => r.Value.Automatic && r.Value.Fits(Sex(player))).Select(r => r.Key),
            .. owned.Where(id => rows.TryGetValue(id, out var row) && !row.NeedsSex),
            .. AppearanceSystem.Unlocked(data, player).Where(rows.ContainsKey)]; // the portrait of an outfit has its name
    }

    /// <summary>Portrait in use; the default one if the saved one is no longer valid.</summary>
    public static string Avatar(GameDataManager data, PlayerProfile player)
    {
        var unlocked = Avatars(data, player);
        return player.Avatar is { } saved && unlocked.Contains(saved) ? saved : unlocked.Count > 0 ? unlocked[0] : "None";
    }

    public static StateRpc List(GameDataManager data, PlayerProfile player) =>
        new(ClientEditFn, w => w.Int32(AvatarList).Wrappers(Wrapper.Names(Avatars(data, player))));

    public static IReadOnlyList<Outgoing> Login(GameDataManager data, PlayerProfile player) =>
    [
        new StateRpc(ClientEditFn, w => w.Int32(MedalList).Wrappers(Wrapper.Names(["None", "None", "None", "None"]))),
        List(data, player),
    ];

    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args)
    {
        if (channel != 4 || function != EditFn) return null;
        int type = args.Int32();
        if (type == RequestAll)
            return new Outcome(player, "profile sent", [new StateRpc(ClientEditFn, w => w.Int32(RequestAll).Wrappers(
                Current(Avatar(data, player)), Wrapper.Names(Avatars(data, player)), Wrapper.Names([DefaultFrame])))]);
        if (type is not (SetAvatar or SetFrame or SetBackground)) return Outcome.Refuse($"profile change {type} is not supported yet");
        string id = ReadName(args);
        var allowed = type == SetAvatar ? Avatars(data, player) : [type == SetFrame ? DefaultFrame : DefaultBackground];
        if (!allowed.Contains(id)) return Outcome.Refuse($"profile picture {id} is not unlocked");
        if (type == SetBackground) return new Outcome(player, "card background unchanged", []);
        int answer = type == SetAvatar ? AvatarChanged : FrameChanged;
        return new Outcome(type == SetAvatar ? player with { Avatar = id } : player, $"profile picture {id}",
            [new StateRpc(ClientEditFn, w => w.Int32(answer).Wrappers(Wrapper.Name(id)))]);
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
    static Wrapper Current(string avatar)
    {
        var bytes = new List<byte>();
        foreach (string id in new[] { avatar, DefaultFrame, DefaultBackground, "None" }) bytes.AddRange(Wrapper.Name(id).Data);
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
