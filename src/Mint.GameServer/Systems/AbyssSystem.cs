using System.Text;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;
using Bytes = Mint.GameServer.Systems.VehicleSystem.Bytes;

namespace Mint.GameServer.Systems;

/// <summary>
/// The abyss (F-254): two teams, one for each half, against waves of enemies with a common clock. The client asks for every step and
/// clears its own enemies; the server keeps the clock, the conditions, the stars and the prizes. Stars, conditions, waves and
/// result follow the code of the official server that the game still has (RVA 0x834C1E0, 0x835D160, 0x8342940, 0x880B070, 0x88149B0).
/// </summary>
internal static class AbyssSystem
{
    public const int RequestFn = 552, ReplyFn = 203, PointsFn = 356, SubmitFn = 860, SubmittedFn = 359, ReadFn = 809, PoolFn = 118, SpawnFn = 130, StateFn = 255;
    // What the client asks.
    const int Enter = 1, TakePrizes = 2, Spawn = 3, FirstTeam = 4, AgainHalf = 5, AgainLevel = 6, SceneReady = 7, Next = 8, Buy = 9, Sell = 10, Pause = 11, Leave = 12, InPlace = 13,
        StartSecond = 14, LoadSecond = 15, UnloadFirst = 16, FilmOver = 17, Choose = 18, ForceLeave = 19, ReadPrizes = 20, Forget = 21, AskState = 22, EnterLines = 23;
    // What the server answers.
    const int PrizesTaken = 2, StageChanged = 4, WaveChanged = 5, EnemiesOut = 6, HalfOver = 7, Result = 10, Conditions = 11, TimeReset = 12, SceneBegins = 14, SceneChanges = 15, SceneStays = 16,
        NextReady = 17, Bought = 18, Sold = 19, Checked = 22, Left = 23, Forgotten = 24;
    const int SaveData = 0x55, AbyssKind = 8, TeamSize = 4, Reason = 0x16;
    public const string FirstLayer = "W_Unload_Abyss_Battle_001", SecondLayer = "W_Unload_Abyss_Battle_002", Start = "Abyss_Battle_Born", Outside = "Abyss_Station_LeaveClone";
    const string Common = "Abyss_Common", Package = "/Script/HTGame";
    static readonly string[] Stages = ["None", "FirstHalf", "SecondHalf"], States = ["ConditionState_Normal", "ConditionState_Failed", "ConditionState_Success"];

    // MonsterSpawnManagerArray of the arena, read from the map: wave N comes out of the spawner N.
    static readonly uint[][] Spawners =
    [
        [0x924EF021, 0x4F339589, 0xAABC0B8C, 0xE76FE10E], [0x64E959FB, 0x4DBA11CA, 0x7F2DB1AE, 0x9366D4F5], [0xFE378B56, 0x4B65E9DA, 0xE3532DA8, 0x3DE2BB37],
        [0x72769DE2, 0x406C47AF, 0x9BFBBABA, 0x308C2FDB], [0x27B0079D, 0x464114B0, 0x02630FB2, 0xCF960BA9], [0x13711EF2, 0x40F7A663, 0x7DEC36AE, 0x64B24715],
        [0x35A767AA, 0x4F8CDBDC, 0xF367BC84, 0xDC187238], [0x9500DEBE, 0x4EDD79B7, 0x398887BA, 0xB96563F7], [0xAD62D9B4, 0x487058D9, 0xF8B7D087, 0x929C490C],
        [0x71FC6503, 0x480C6762, 0x0E39319B, 0x2BBD2516],
    ];

    // Official calendar: turns of fourteen days; Abyss_16 opened with the first one.
    static readonly DateTime FirstTurn = new(2026, 12, 16, 21, 0, 0, DateTimeKind.Utc);
    static readonly TimeSpan Turn = TimeSpan.FromDays(14);
    const int FirstSeason = 16, FirstEvent = 910000;

    /// <summary>The level being played. It does not outlive the connection.</summary>
    internal sealed class Run(AbyssSeason season, AbyssLevel level, IReadOnlyList<PlayerAbyssTeam> teams)
    {
        public AbyssSeason Season => season;
        public AbyssLevel Level => level;
        public IReadOnlyList<PlayerAbyssTeam> Teams => teams;
        public string Id { get; } = Guid.NewGuid().ToString("N").ToUpperInvariant();
        /// <summary>0 between fights, or the half in progress.</summary>
        public int Stage { get; set; }
        /// <summary>The half that is being played or was the last one.</summary>
        public int Half { get; set; } = 1;
        /// <summary>Half whose place is loaded.</summary>
        public int Scene { get; set; } = 1;
        public bool Changing { get; set; }
        public bool Fighting { get; set; }
        public bool Paused { get; set; }
        public bool Over { get; set; }
        public bool Won { get; set; }
        public bool Again { get; set; }
        public int Wave { get; set; }
        public int Fallen { get; set; }
        /// <summary>Seconds left while the clock is stopped; <see cref="Ends"/> while it runs.</summary>
        public double Seconds { get; set; } = level.Seconds;
        public double HalfSeconds { get; set; } = level.Seconds;
        public double Ends { get; set; }
        /// <summary>0 undecided, 1 failed, 2 fulfilled.</summary>
        public Dictionary<int, int> Conditions { get; } = level.Conditions.ToDictionary(c => c.Index, _ => 0);
        public IReadOnlyList<PlayerAbyssTeam> OldTeams { get; set; } = [];
        public int OldStars { get; set; }
        public int NewStars { get; set; }
        public bool Choosing { get; set; }
        /// <summary>The party has to be healed: a new attempt.</summary>
        public bool Rest { get; set; }
        public IReadOnlyList<string> Waves => Half == 2 ? level.Second : level.First;
        /// <summary>Who fights now.</summary>
        public IReadOnlyList<string> Party => [.. teams.Where(t => t.Half == Half).SelectMany(t => t.Members.OrderBy(m => m.Slot).Select(m => m.Character))];
    }

    static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
    public static PlayerAbyss Of(PlayerProfile player) => EventSystem.Of(player).Abyss ?? PlayerAbyss.Empty;
    static PlayerProfile With(PlayerProfile player, PlayerAbyss abyss) => player with { Events = EventSystem.Of(player) with { Abyss = abyss } };

    // --- seasons

    static long TurnOf(DateTimeOffset now) => (long)Math.Floor((now.UtcDateTime - FirstTurn) / Turn);
    /// <summary>After the last season of the tables they start again from the first one.</summary>
    static string SeasonOf(GameDataManager data, long turn)
    {
        int count = data.Abyss.Seasons.Count(s => !s.Value.Always);
        return count == 0 ? "" : $"Abyss_{((FirstSeason - 1 + turn) % count + count) % count + 1}";
    }
    public static bool Open(GameDataManager data, string season, DateTimeOffset now) =>
        data.Abyss.Seasons.TryGetValue(season, out var s) && (s.Always || Same(season, SeasonOf(data, TurnOf(now))));

    /// <summary>What the account has in a season. A season that comes back starts from nothing.</summary>
    static PlayerAbyssSeason In(GameDataManager data, PlayerProfile player, string season, DateTimeOffset now)
    {
        var s = data.Abyss.Seasons[season];
        long turn = s.Always ? 0 : TurnOf(now);
        return Of(player).Seasons.FirstOrDefault(x => Same(x.Id, season) && x.Turn == turn) ?? new(s.Id, turn, s.Points, 0, [], []);
    }
    static PlayerProfile Keep(PlayerProfile player, PlayerAbyssSeason season) =>
        With(player, Of(player) with { Seasons = [.. Of(player).Seasons.Where(s => !Same(s.Id, season.Id)), season] });
    static PlayerAbyssSeason Keep(PlayerAbyssSeason season, PlayerAbyssLevel level) =>
        season with { Levels = [.. season.Levels.Where(l => l.Id != level.Id).Append(level).OrderBy(l => l.Id)] };
    static PlayerAbyssLevel LevelOf(PlayerAbyssSeason season, int id) => season.Levels.FirstOrDefault(l => l.Id == id) ?? new(id, [], [], 0);
    static bool Passed(PlayerAbyssLevel level) => level.Pass.Count > 0 || level.Stars > 0;
    static int Stars(PlayerAbyssSeason season) => season.Levels.Sum(l => System.Numerics.BitOperations.PopCount((uint)l.Stars));

    /// <summary>For the tasks: the level was won, now or in an older turn.</summary>
    public static bool Passed(PlayerProfile player, string season, int level) => Of(player).Won.Contains($"{season}/{level}", StringComparer.OrdinalIgnoreCase);

    // --- what travels

    static StateRpc Message(int type, params Wrapper[] values) => new(ReplyFn, w => w.Enum(type, 5).Wrappers(values));
    static Bytes Stage(this Bytes b, int stage) => b.Text("EAbyssFightStage::" + Stages[stage]);
    static Bytes Bool(this Bytes b, bool value) => b.Byte(value ? (byte)1 : (byte)0);

    static Bytes Write(PlayerAbyssMember m) => new Bytes().Tag("Index", new Bytes().Int(m.Slot), "IntProperty", 0).Tag("ItemID", new Bytes().Text(m.Character), "NameProperty", 0).Text("None");
    static Bytes Many<T>(IReadOnlyList<T> values, Func<T, Bytes> write)
    {
        var bytes = new Bytes().Int(values.Count);
        foreach (var value in values) bytes.Append(write(value));
        return bytes;
    }
    /// <summary>FAbyssCloneCharacterData by itself.</summary>
    static Bytes Plain(PlayerAbyssTeam t) => Many(t.Members, Write).Text(t.Card).Stage(t.Half);
    /// <summary>The same inside another structure: with the names of its fields.</summary>
    static Bytes Named(PlayerAbyssTeam t) => new Bytes().Tag("CharacterItemArray", Many(t.Members, Write), "ArrayProperty", 1, "StructProperty", 1, "AbyssCloneCharacterItemData", 1, Package, 0)
        .Tag("SupportItemID", new Bytes().Text(t.Card), "NameProperty", 0)
        .Tag("FightStage", new Bytes().Stage(t.Half), "EnumProperty", 2, "EAbyssFightStage", 1, Package, 0, "ByteProperty", 0).Text("None");
    internal static Wrapper Teams(IReadOnlyList<PlayerAbyssTeam> teams) => new(36, Many(teams, Plain).ToArray(), "FAbyssCloneCharacterData");

    static Wrapper Data(Run run, double clock)
    {
        var b = new Bytes().Text(run.Season.Id).Int(run.Level.Id).Text("EAbyssCloneCharacterPosition::None").Stage(run.Stage).Stage(0)
            .Bool(run.Fighting).Bool(true).Float((float)(run.Fighting && !run.Paused ? run.Ends : clock + run.Seconds)).Bool(run.Won).Text(run.Id).Bool(run.Again).Bool(run.Paused).Int(run.Wave)
            .Int(0).Int(run.Conditions.Count);
        foreach (var (index, state) in run.Conditions) b.Int(index).Text(States[state]);
        b.Append(Many(run.OldTeams, Named)).Int(run.OldStars).Append(Many(run.Choosing ? run.Teams : [], Named)).Int(run.NewStars).Float(0).Float(0);
        return new(38, b.ToArray(), "FAbyssGamePlayData");
    }

    static Wrapper Save(string season, int level, bool inside) =>
        new(38, new Bytes().Text(season).Int(level).Byte(inside ? (byte)AbyssKind : (byte)0).Text("None").Int(inside ? 1 : 0).ToArray(), "FCloneSaveData");
    static StateRpc State(Run? run) => OpActivitySystem.HottaMessage(StateFn, SaveData, run is null ? Save("None", -1, false) : Save(run.Season.Id, run.Level.Id, true));

    static Wrapper LevelData(PlayerAbyssLevel l) =>
        new(38, new Bytes().Int(l.Id).Append(Many(l.Team, Named)).Append(Many(l.Pass, Named)).Int(l.Stars).Bool(false).ToArray(), "FAbyssCloneLevelData");

    /// <summary>PlayerState.AbyssCloneDataArray: the season that is always open and the one of the turn.</summary>
    static StateRpc All(GameDataManager data, PlayerProfile player, DateTimeOffset now) => EventSystem.Property(("AbyssCloneDataArray", w => WriteSeasons(w, Seasons(data, player, now))));
    internal static IReadOnlyList<PlayerAbyssSeason> Seasons(GameDataManager data, PlayerProfile player, DateTimeOffset now) =>
        [.. data.Abyss.Seasons.Keys.Where(s => Open(data, s, now)).OrderBy(s => data.Abyss.Seasons[s].Always ? 0 : 1).Select(s => In(data, player, s, now))];
    internal static void WriteSeasons(BitWriter w, IReadOnlyList<PlayerAbyssSeason> seasons)
    {
        void Name(string name) { if (name is "" or "None") { w.WriteBit(true); w.WriteByte(0); } else RpcWriter.RawName(w, name); }
        void Teams(IReadOnlyList<PlayerAbyssTeam> teams)
        {
            w.WriteUInt16((ushort)teams.Count);
            foreach (var team in teams)
            {
                w.WriteUInt16((ushort)team.Members.Count);
                foreach (var m in team.Members) { w.WriteInt32(m.Slot); Name(m.Character); }
                Name(team.Card);
                w.WriteBits((ulong)team.Half, 2);
            }
        }
        w.WriteUInt16((ushort)seasons.Count);
        foreach (var s in seasons)
        {
            Name(s.Id);
            w.WriteInt32(s.Points);
            w.WriteInt32(s.Taken);
            w.WriteInt32(0);
            w.WriteUInt16((ushort)s.Levels.Count);
            foreach (var l in s.Levels)
            {
                w.WriteInt32(l.Id);
                Teams(l.Team);
                Teams(l.Pass);
                w.WriteInt32(l.Stars);
                w.WriteBit(false);
            }
            w.WriteUInt16(0);
            w.WriteUInt16((ushort)s.Cards.Count);
            foreach (string card in s.Cards) Name(card);
            w.WriteBit(false);
        }
    }

    // --- what the client sends

    /// <summary>Reader of values saved by the engine.</summary>
    sealed class Saved(byte[] data)
    {
        int _at;
        ReadOnlySpan<byte> Take(int size)
        {
            if (size < 0 || size > data.Length - _at) throw new InvalidDataException($"The team is cut at {_at}.");
            _at += size;
            return data.AsSpan(_at - size, size);
        }
        public int Int() => BitConverter.ToInt32(Take(4));
        public int Count(int most) => Int() is >= 0 and var n && n <= most ? n : throw new InvalidDataException("Too many values.");
        public string Text() => Int() switch
        {
            0 => "",
            > 0 and var n => Encoding.UTF8.GetString(Take(n))[..^1],
            var n and > -1024 => Encoding.Unicode.GetString(Take(-n * 2))[..^1],
            _ => throw new InvalidDataException("Text length."),
        };
        void Type(int depth)
        {
            if (depth > 8) throw new InvalidDataException("Type depth.");
            Text();
            for (int i = Count(8); i > 0; i--) Type(depth + 1);
        }
        /// <summary>Fields with their names until "None".</summary>
        public Dictionary<string, Saved> Fields()
        {
            var fields = new Dictionary<string, Saved>(StringComparer.OrdinalIgnoreCase);
            while (Text() is var name && name is not ("None" or ""))
            {
                Type(0);
                int size = Int();
                byte flags = Take(1)[0];
                if ((flags & 1) != 0) Int();
                if ((flags & 2) != 0) Take(16);
                fields[name] = new Saved(Take(size).ToArray());
            }
            return fields;
        }
    }

    internal static List<PlayerAbyssTeam> ReadTeams(byte[] data)
    {
        var teams = new List<PlayerAbyssTeam>();
        var r = new Saved(data);
        for (int i = r.Count(4); i > 0; i--)
        {
            var members = new List<PlayerAbyssMember>();
            for (int k = r.Count(8); k > 0; k--)
            {
                var f = r.Fields();
                members.Add(new(f.TryGetValue("Index", out var slot) ? slot.Int() : 0, f.TryGetValue("ItemID", out var id) ? id.Text() : "None"));
            }
            string card = r.Text();
            int half = Array.IndexOf(Stages, r.Text().Split("::")[^1]);
            teams.Add(new([.. members.Where(m => m.Character is not ("" or "None"))], card.Length == 0 ? "None" : card, half));
        }
        return teams;
    }

    static string? Wrong(GameDataManager data, PlayerProfile player, PlayerAbyssSeason saved, AbyssLevel level, List<PlayerAbyssTeam> teams)
    {
        if (level.ThreeLines) return "the level of three lines has another arena";
        if (level.First.Concat(level.OnlyHalf ? [] : level.Second).FirstOrDefault(p => data.Abyss.Enemies.GetValueOrDefault(p) == 0) is { } empty) return $"no enemies in {empty}";
        if (data.Abyss.Seasons[saved.Id].Levels.Where(l => l.Id < level.Id).FirstOrDefault(l => !Passed(LevelOf(saved, l.Id))) is { } before) return $"level {before.Id} comes first";
        var fighting = teams.Where(t => t.Members.Count > 0).ToList();
        foreach (int half in level.OnlyHalf ? new[] { 1 } : [1, 2])
            if (fighting.Count(t => t.Half == half) != 1) return $"half {half} has no team";
        if (fighting.Any(t => t.Members.Count > TeamSize)) return "the team is too big";
        var who = fighting.SelectMany(t => t.Members).Select(m => m.Character).ToList();
        if (who.Distinct(StringComparer.OrdinalIgnoreCase).Count() != who.Count) return "a character is in both teams";
        if (!player.Sandbox && who.FirstOrDefault(id => (player.Characters ?? []).All(c => !Same(c.CharacterId, id))) is { } missing) return $"{missing} is not in the account";
        var cards = fighting.Select(t => t.Card).Where(c => c != "None").ToList();
        if (cards.Distinct(StringComparer.OrdinalIgnoreCase).Count() != cards.Count) return "a card is used twice";
        if (cards.FirstOrDefault(c => !saved.Cards.Contains(c, StringComparer.OrdinalIgnoreCase)) is { } card) return $"card {card} is not bought";
        return saved.Levels.Where(l => l.Id != level.Id).FirstOrDefault(l => l.Team.Any(t => cards.Contains(t.Card, StringComparer.OrdinalIgnoreCase))) is { } other ? $"a card is in use in level {other.Id}" : null;
    }

    // --- requests

    /// <summary>Null: not a message of the abyss.</summary>
    public static (Run? Run, Outcome Outcome)? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args, Run? run, double clock, DateTimeOffset now, Random random)
    {
        if (channel != 4) return null;
        if (function == SubmitFn) return (run, Submit(data, player, args.Int32(), now, random));
        if (function == ReadFn) return (run, new Outcome(player, "abyss events read", []));
        if (function != RequestFn) return null;
        int type = args.Enum(5);
        var values = args.Left > 0 && args.Bool() ? CombatSystem.ReadNamedWrappers(args.Raw, args.Raw.Position + args.Left) : [];
        string Word(int i) => i < values.Count ? values[i].Word : "";
        int Value(int i) => i < values.Count ? (int)values[i].Number : 0;
        (Run?, Outcome) No(string why) => (run, Outcome.Refuse($"abyss message {type}: {why}"));
        (Run?, Outcome) Yes(string what, params Outgoing[] messages) => (run, new Outcome(player, what, messages));
        bool known = data.Abyss.Seasons.TryGetValue(Word(0), out var season) && (EventSystem.Unlocked(data, player, "Abyss") || player.Sandbox) && Open(data, Word(0), now);
        switch (type)
        {
            case Enter or Next:
            {
                var level = season?.Levels.FirstOrDefault(l => l.Id == Value(1));
                string? why = type == Next && run is null ? "the player is not inside" : !known || level is null ? $"{Word(0)} {Value(1)} is not open" : null;
                var teams = values.FirstOrDefault(v => v.Type == 36 && v.TypeName == "FAbyssCloneCharacterData") is { } list ? ReadTeams(list.Data) : [];
                var saved = why is null ? In(data, player, season!.Id, now) : null;
                why ??= Wrong(data, player, saved!, level!, teams);
                if (why is not null) return Yes($"abyss {Word(0)} {Value(1)}: {why}", Message(Checked, Wrapper.Bool(false), Wrapper.Name(Word(0)), Wrapper.Int32(Value(1))));
                teams = [.. teams.Where(t => t.Members.Count > 0)];
                var next = new Run(season!, level!, teams) { Scene = run?.Scene ?? 1 };
                var after = Keep(player, Keep(saved!, LevelOf(saved!, level!.Id) with { Team = teams }));
                var all = All(data, after, now);
                return (next, new Outcome(after, $"abyss {season!.Id}, level {level.Id}", type == Next
                    ? [all, Message(NextReady, Save(season.Id, level.Id, true), Data(next, clock), Teams(teams))]
                    : [all, Message(Checked, Wrapper.Bool(true), Wrapper.Name(season.Id), Wrapper.Int32(level.Id)), .. Scene(data, 1)]));
            }
            case TakePrizes: return !known ? No($"{Word(0)} is not open") : (run, Prizes(data, player, season!, now, random));
            case Buy or Sell: return !known ? No($"{Word(0)} is not open") : (run, Trade(data, player, season!, Word(1), type == Buy, run, now));
            case Forget:
            {
                if (!known) return No($"{Word(0)} is not open");
                var saved = In(data, player, season!.Id, now);
                if (saved.Levels.All(l => l.Id != Value(1))) return No($"level {Value(1)} has nothing to forget");
                if (run is not null && Same(run.Season.Id, season.Id) && run.Level.Id == Value(1)) return No("the player is in that level");
                var after = Keep(player, saved with { Levels = [.. saved.Levels.Where(l => l.Id != Value(1))] });
                return (run, new Outcome(after, $"abyss {season.Id}, level {Value(1)}: forgotten", [All(data, after, now), Message(Forgotten, Wrapper.Name(season.Id), Wrapper.Int32(Value(1)))]));
            }
            case ReadPrizes: return Yes("abyss prizes seen");
            case EnterLines: return Yes($"abyss {Word(0)} {Value(1)}: the level of three lines has another arena", Message(Checked, Wrapper.Bool(false), Wrapper.Name(Word(0)), Wrapper.Int32(Value(1))));
        }
        if (run is null) return No("the player is not inside");
        string at = $"abyss {run.Season.Id}, level {run.Level.Id}";
        switch (type)
        {
            case AskState: return Yes(at + ": state", State(run));
            case FilmOver or InPlace: return Yes($"{at}: {(type == InPlace ? "in place" : "film over")}");
            case FirstTeam when run is { Fighting: false, Over: false, Stage: 0, Half: 1 }: return Yes(at + ": first team", [.. ChangeStage(run, 1, clock)]);
            case Spawn when !run.Fighting && !run.Over && !Halfway(run) && !run.Changing && run.Scene == run.Half: return Yes($"{at}: fight, half {run.Half}", [.. Fight(run, clock)]);
            case LoadSecond when run.Half == 2 || Halfway(run):
                run.Scene = 2;
                return Yes(at + ": second place", [.. Scene(data, 2)]);
            case UnloadFirst when run.Scene == 2: return Yes(at + ": first place taken away", Layer(data, FirstLayer, QuestSystem.LayerInactive));
            case StartSecond when Halfway(run):
                run.Half = 2;
                run.HalfSeconds = run.Seconds;
                run.Scene = 2;
                return Yes(at + ": second team", [.. ChangeStage(run, 2, clock), .. Fight(run, clock)]);
            case Pause:
                if (run is { Fighting: true, Paused: false }) { run.Seconds = Math.Max(0, run.Ends - clock); run.Paused = true; }
                return Yes(at + ": clock stopped", Message(Conditions, Data(run, clock)));
            case AgainHalf: return Yes($"{at}: half {run.Half} again", [.. Restart(data, run, run.Half, clock)]);
            case AgainLevel when run.Scene == 2:
                run.Changing = true;
                (run.Fighting, run.Paused) = (false, false);
                return Yes(at + ": back to the first place", [Message(SceneChanges), .. Scene(data, 1)]);
            case AgainLevel: return Yes(at + ": again", [Message(SceneStays), .. Restart(data, run, 1, clock)]);
            case SceneReady when run.Changing: return Yes(at + ": again", [.. Restart(data, run, 1, clock), Layer(data, SecondLayer, QuestSystem.LayerInactive)]);
            case Choose when run.Choosing:
            {
                run.Choosing = false;
                if (Value(2) == 0) return Yes(at + ": the older result stays");
                var saved = In(data, player, run.Season.Id, now);
                var after = Keep(player, Keep(saved, LevelOf(saved, run.Level.Id) with { Pass = run.Teams, Stars = run.NewStars }));
                return (run, new Outcome(after, $"{at}: the new result, {System.Numerics.BitOperations.PopCount((uint)run.NewStars)} stars", [All(data, after, now)]));
            }
            case Leave or ForceLeave:
            {
                var messages = new List<Outgoing> { State(null), Message(Left) };
                // Leaving by the door, the client asks for its own transfer; thrown out, it does not.
                if (type == ForceLeave && TutorialSystem.Transfer(data, Outside, 0) is { } way) messages.Add(way);
                return (null, new Outcome(player, "out of the abyss", messages));
            }
            default: return No($"not now (half {run.Half}, stage {run.Stage})");
        }
    }

    static StateRpc Layer(GameDataManager data, string layer, int action) => QuestSystem.Layer(data.World.LayerNames[layer], action);
    static IEnumerable<Outgoing> Scene(GameDataManager data, int half) =>
        [Layer(data, half == 1 ? FirstLayer : SecondLayer, QuestSystem.LayerActive), Message(SceneBegins, Wrapper.Enum(half))];
    /// <summary>The place of the abyss is taken away once the player is outside.</summary>
    public static IReadOnlyList<Outgoing> Close(GameDataManager data) => [Layer(data, FirstLayer, QuestSystem.LayerInactive), Layer(data, SecondLayer, QuestSystem.LayerInactive)];

    static bool Halfway(Run run) => run is { Half: 1, Stage: 0, Fighting: false, Over: false, Changing: false, Wave: > 0 } && !run.Level.OnlyHalf;

    static IEnumerable<Outgoing> ChangeStage(Run run, int stage, double clock)
    {
        if (run.Stage == stage) return [];
        var message = Message(StageChanged, Data(run, clock), Wrapper.Enum(stage));
        run.Stage = stage;
        return [message];
    }

    // --- the fight

    static IEnumerable<Outgoing> Fight(Run run, double clock)
    {
        var messages = new List<Outgoing>(ChangeStage(run, run.Half, clock));
        (run.Fighting, run.Paused, run.Wave) = (true, false, 0);
        run.Ends = clock + run.Seconds;
        messages.AddRange(NextWave(run, clock));
        messages.Add(Message(EnemiesOut, Data(run, clock)));
        return messages;
    }

    static IEnumerable<Outgoing> NextWave(Run run, double clock)
    {
        run.Wave++;
        run.Fallen = 0;
        var spawner = Spawners[(run.Wave - 1) % Spawners.Length];
        string group = run.Waves[run.Wave - 1];
        void Id(RpcWriter w) { w.Raw.WriteBit(true); foreach (uint part in spawner) w.Raw.WriteUInt32(part); }
        return
        [
            Message(WaveChanged, Data(run, clock)),
            new ControllerRpc(PoolFn, w => { Id(w); w.Name(group).EmptyArray(); }),
            new ControllerRpc(SpawnFn, w => { Id(w); w.Raw.WriteBit(true); w.Raw.WriteBit(true); w.Raw.WriteBit(false); }), // no fade
        ];
    }

    static IEnumerable<Outgoing> Restart(GameDataManager data, Run run, int half, double clock)
    {
        var messages = new List<Outgoing>();
        if (half == 1) (run.Seconds, run.HalfSeconds) = (run.Level.Seconds, run.Level.Seconds);
        else run.Seconds = run.HalfSeconds;
        (run.Half, run.Scene, run.Changing, run.Fighting, run.Paused, run.Over, run.Won, run.Wave, run.Fallen) = (half, half, false, false, false, false, false, 0, 0);
        (run.Again, run.Rest, run.Choosing, run.OldTeams, run.OldStars, run.NewStars) = (true, true, false, [], 0, 0);
        foreach (var c in run.Level.Conditions) run.Conditions[c.Index] = c.Left > 0 && run.Seconds <= c.Left ? 1 : 0;
        messages.AddRange(ChangeStage(run, half, clock));
        messages.Add(Message(TimeReset));
        messages.Add(Message(Conditions, Data(run, clock)));
        if (TutorialSystem.Transfer(data, Start, 0) is { } way) messages.Add(way);
        return messages;
    }

    /// <summary>The clock: conditions that are lost and the end of the time. Null: nothing changes.</summary>
    public static Outcome? Tick(GameDataManager data, PlayerProfile player, Run run, double clock, DateTimeOffset now, Random random)
    {
        if (run is not { Fighting: true, Paused: false }) return null;
        if (clock >= run.Ends) return Finish(data, player, run, false, [], clock, now, random);
        bool changed = false;
        foreach (var c in run.Level.Conditions.Where(c => c.Left > 0 && run.Conditions[c.Index] == 0 && run.Ends + 1 - clock <= c.Left)) { run.Conditions[c.Index] = 1; changed = true; }
        return changed ? new Outcome(player, $"abyss {run.Season.Id}, level {run.Level.Id}: a star is lost", [Message(Conditions, Data(run, clock))]) : null;
    }

    /// <summary>Enemies that fell. Null: the wave is not finished.</summary>
    public static Outcome? Defeated(GameDataManager data, PlayerProfile player, Run run, int count, double clock, DateTimeOffset now, Random random)
    {
        if (!run.Fighting) return null;
        run.Fallen += count;
        if (run.Fallen < data.Abyss.Enemies.GetValueOrDefault(run.Waves[run.Wave - 1])) return null;
        if (clock >= run.Ends && !run.Paused) return Tick(data, player, run, clock, now, random);
        if (run.Wave < run.Waves.Count)
        {
            var next = NextWave(run, clock).ToList();
            return new Outcome(player, $"abyss {run.Season.Id}, level {run.Level.Id}: wave {run.Wave}", next);
        }
        if (!run.Paused) run.Seconds = run.Ends - clock;
        var over = Message(HalfOver, Data(run, clock), Wrapper.Bool(true));
        if (run.Half == 2 || run.Level.OnlyHalf) return Finish(data, player, run, true, [over], clock, now, random);
        (run.Fighting, run.Paused) = (false, false); // the clock waits for the second half
        return new Outcome(player, FormattableString.Invariant($"abyss {run.Season.Id}, level {run.Level.Id}: first half over, {run.Seconds:F0} s left"), [over, .. ChangeStage(run, 0, clock)]);
    }

    static Outcome Finish(GameDataManager data, PlayerProfile player, Run run, bool won, List<Outgoing> messages, double clock, DateTimeOffset now, Random random)
    {
        string at = $"abyss {run.Season.Id}, level {run.Level.Id}";
        if (!won) run.Seconds = 0;
        (run.Fighting, run.Paused, run.Over, run.Won) = (false, false, true, won);
        foreach (var c in run.Level.Conditions.Where(c => run.Conditions[c.Index] == 0)) run.Conditions[c.Index] = won && (c.Left <= 0 || run.Seconds + 1 > c.Left) ? 2 : 1;
        messages.Add(Message(Conditions, Data(run, clock)));
        var after = player;
        var saved = In(data, player, run.Season.Id, now);
        var level = LevelOf(saved, run.Level.Id);
        var extra = new List<Outgoing>();
        string text = won ? "" : "time over";
        if (won)
        {
            int stars = run.Conditions.Where(c => c.Value == 2).Aggregate(0, (mask, c) => mask | 1 << c.Key);
            bool first = !Passed(level);
            if (first) level = level with { Pass = run.Teams, Stars = stars };
            else (run.OldTeams, run.OldStars, run.NewStars, run.Choosing) = (level.Pass, level.Stars, stars, true);
            after = Keep(player, Keep(saved, level));
            text = $"won with {System.Numerics.BitOperations.PopCount((uint)stars)} stars";
            string key = $"{run.Season.Id}/{run.Level.Id}";
            if (!Passed(after, run.Season.Id, run.Level.Id)) after = With(after, Of(after) with { Won = [.. Of(after).Won, key] });
            extra.Add(All(data, after, now));
            if (first && data.Abyss.FirstPrizes.TryGetValue(run.Level.Drop, out var prize))
            {
                var given = EventSystem.Give(data, after, after, [.. prize.Select(x => new RewardSystem.Reward(x.Item, x.Amount))], "first victory", _ => []);
                after = given.Player!;
                extra.AddRange(given.Messages);
            }
            if (QuestSystem.Report(data, after, "ABYSS_COMPLETED", 1, random, what: [key]) is { Player: { } reported } quest)
            {
                after = reported;
                extra.AddRange(quest.Messages);
                text += "; " + quest.Description;
            }
        }
        messages.Add(Message(Result, Data(run, clock), LevelData(level)));
        messages.AddRange(ChangeStage(run, 0, clock));
        return new Outcome(after, $"{at}: {text}", [.. messages, .. extra]);
    }

    // --- prizes, cards and tasks

    /// <summary>Some season that is open has stars whose prize was not taken.</summary>
    public static bool HasPrizes(GameDataManager data, PlayerProfile player, DateTimeOffset now) => data.Abyss.Seasons.Values.Where(s => Open(data, s.Id, now)).Any(season =>
        In(data, player, season.Id, now) is var saved && season.Prizes.Any(p => p.Stars <= Stars(saved) && (saved.Taken >> p.Index & 1) == 0));
    /// <summary>Some task of the page of the event waits for its reward.</summary>
    public static bool HasTasks(GameDataManager data, PlayerProfile player) => Rows(data, player).Any(r => r.State == 2);

    static Outcome Prizes(GameDataManager data, PlayerProfile player, AbyssSeason season, DateTimeOffset now, Random random)
    {
        var saved = In(data, player, season.Id, now);
        int stars = Stars(saved);
        var ready = season.Prizes.Where(p => p.Stars <= stars && (saved.Taken >> p.Index & 1) == 0).ToList();
        if (ready.Count == 0) return Outcome.Refuse($"{season.Id}: {stars} stars have nothing to claim");
        var noted = saved with { Taken = ready.Aggregate(saved.Taken, (mask, p) => mask | 1 << p.Index) };
        return EventSystem.Pay(data, player, Keep(player, noted), [.. ready.Select(p => p.Drop)], $"abyss {season.Id}: prizes of {string.Join(", ", ready.Select(p => p.Stars))} stars", random,
            after => [Message(PrizesTaken, Wrapper.Name(season.Id), Wrapper.Int32(noted.Taken)), All(data, after, now)]);
    }

    static Outcome Trade(GameDataManager data, PlayerProfile player, AbyssSeason season, string card, bool buy, Run? run, DateTimeOffset now)
    {
        if (!season.Cards.TryGetValue(card, out var price)) return Outcome.Refuse($"{season.Id} does not sell {card}");
        var saved = In(data, player, season.Id, now);
        bool has = saved.Cards.Contains(card, StringComparer.OrdinalIgnoreCase);
        if (has == buy) return Outcome.Refuse($"{card} is {(buy ? "already bought" : "not in the account")}");
        if (buy && saved.Points < price.Price) return Outcome.Refuse($"{card} costs {price.Price} and there are {saved.Points}");
        if (!buy && run is not null && run.Teams.Any(t => Same(t.Card, card))) return Outcome.Refuse($"{card} is in use");
        var after = Keep(player, saved with
        {
            Points = saved.Points + (buy ? -price.Price : price.Back),
            Cards = buy ? [.. saved.Cards, card] : [.. saved.Cards.Where(c => !Same(c, card))],
            Levels = buy ? saved.Levels : [.. saved.Levels.Select(l => l with { Team = [.. l.Team.Select(t => Same(t.Card, card) ? t with { Card = "None" } : t)] })],
        });
        int points = In(data, after, season.Id, now).Points;
        return new Outcome(after, $"abyss {season.Id}: {card} {(buy ? "bought" : "given back")}, {points} points",
            [new StateRpc(PointsFn, w => w.Name(season.Id).Int32(points)), All(data, after, now), Message(buy ? Bought : Sold, Wrapper.Name(season.Id), Wrapper.Name(card))]);
    }

    const int TaskType = 10;
    public static IEnumerable<(string Id, long Done, long Amount, int State, int Type, int Refresh)> Rows(GameDataManager data, PlayerProfile player) => data.Abyss.Tasks.Select(t =>
    {
        int done = Done(data, player, t.Task);
        return (t.Task.Id, (long)done, (long)t.Task.Amount, EventSystem.IsSubmitted(player, t.Task.Id) ? 3 : done >= t.Task.Amount ? 2 : 1, TaskType, 0);
    });
    static int Done(GameDataManager data, PlayerProfile player, GuideTask task) => Math.Clamp(GuideTasks.Count(player, task, data), 0, task.Amount);

    static Outcome Submit(GameDataManager data, PlayerProfile player, int group, DateTimeOffset now, Random random)
    {
        var ready = data.Abyss.Tasks.Where(t => t.Group == group && !EventSystem.IsSubmitted(player, t.Task.Id) && Done(data, player, t.Task) >= t.Task.Amount).Select(t => t.Task).ToList();
        if (ready.Count == 0) return Outcome.Refuse($"abyss tasks of group {group} have nothing to claim");
        var noted = player with { Events = EventSystem.Of(player) with { Submitted = [.. EventSystem.Of(player).Submitted ?? [], .. ready.Select(t => t.Id)] } };
        bool all = data.Abyss.Tasks.All(t => EventSystem.IsSubmitted(noted, t.Task.Id));
        if (all) noted = With(noted, Of(noted) with { AwardTime = now.UtcTicks });
        return EventSystem.Pay(data, player, noted, [.. ready.Select(t => t.DropId)], $"abyss tasks {string.Join(", ", ready.Select(t => t.Id))}", random,
            _ => all ? [new StateRpc(SubmittedFn, w => w.Int64(ServerTime.Local(now.UtcTicks)))] : []);
    }

    // --- entering the world

    public static IReadOnlyList<Outgoing> Login(GameDataManager data, PlayerProfile player, DateTimeOffset now) => data.Abyss.Seasons.Count == 0 ? []
        : [All(data, player, now), .. Of(player).AwardTime == 0 ? Array.Empty<Outgoing>() : [EventSystem.Property(("AbyssCommonAwardTime", w => w.WriteUInt64((ulong)ServerTime.Local(Of(player).AwardTime))))]];

    /// <summary>An account that was closed in the arena comes back to the station: the arena is not in the world without its layers.</summary>
    public static PlayerProfile Out(GameDataManager data, PlayerProfile player)
    {
        if (!Of(player).Inside) return player;
        var outside = With(player, Of(player) with { Inside = false });
        return data.World.Transfers.TryGetValue(Outside, out var door) ? outside with { Map = null, Transform = door.Transform } : outside;
    }
    public static PlayerProfile Mark(PlayerProfile player, bool inside) => Of(player).Inside == inside ? player : With(player, Of(player) with { Inside = inside });

    /// <summary>The season of the turn and the next two, as events of the limited tab.</summary>
    public static IEnumerable<OpActivitySystem.Event> Events(GameDataManager data, DateTimeOffset now)
    {
        if (data.Abyss.Seasons.Count < 2) return [];
        long turn = TurnOf(now);
        return Enumerable.Range(0, 3).Select(next =>
        {
            string season = SeasonOf(data, turn + next), title = $"Abismo {season.Split('_')[^1]}";
            var open = FirstTurn + Turn * (turn + next);
            long close = (open + Turn).AddSeconds(-1).Ticks;
            return new OpActivitySystem.Event(FirstEvent + (int)(((turn + next) % 10000 + 10000) % 10000), next == 0 ? 2 : 1, "Abyss", title, title, title, 12, open.Ticks, close, close, "AbyssActivity", season,
                OpActivitySystem.Saved("OpActivitySaveData_Abyss", new Bytes().Append(OpActivitySystem.Flag("bRead", false))));
        });
    }
}
