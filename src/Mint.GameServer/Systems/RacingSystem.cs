using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.Gate;
using Bytes = Mint.GameServer.Systems.VehicleSystem.Bytes;

namespace Mint.GameServer.Systems;

/// <summary>
/// Races against the teams of the city (F-252). The rivals, the check points and the finish line run in the game itself; the server
/// takes the player from one step to the next, keeps the result and pays the stars. The result follows the code of the official
/// server that the game still has (RVA 0x8554570); the order of the steps is deduced from what each one asks.
/// Races between players need other players and are refused.
/// </summary>
internal static class RacingSystem
{
    public const int RequestFn = 520, MessageFn = 181, ProcessFn = 185, ResultFn = 180, EnterFn = 636, ExitFn = 660, EnteredFn = 284, LeftFn = 293, BigBattleFn = 777, ResetFn = 216;
    // Messages of the client.
    const int ActiveRacer = 0, SequenceEnded = 1, Quit = 2, ManagerReady = 3, StartPlace = 5, VehicleReady = 7, Prepared = 9, Finished = 0xD, Cleaned = 0x10, Restart = 0x11,
        Start = 0x12, LeaveResult = 0x13, FleetAward = 0x1F, RestartReady = 0x20, VictoryShown = 0x21;
    const int StartNext = 3, EndedForRestart = 11;
    const int PveMode = 1, StaminaReason = 0x87;
    const string TransferId = "RaceTransform";
    /// <summary>ERacingPlayerProcess.</summary>
    internal enum Step { None, Loading, Loaded, Transfering, TransferEnd, SpawnVehicle, BigBattlePrepare, Preparing, Sequence, Ready, Gaming, Result, End }
    /// <summary>Seconds of the countdown (DA_Racing, RacingPVEReadyTime).</summary>
    public const double ReadySeconds = 4;

    /// <summary>The race that is being run. It lives with the session.</summary>
    internal sealed class Race(string racer, string vehicle, bool quest)
    {
        public string Racer => racer;
        public string Vehicle => vehicle;
        public bool Quest => quest;
        public Step Step { get; set; } = Step.Loading;
        public DateTimeOffset Began { get; set; }
        /// <summary>Start of the player as the client gave it, to be sent back as it is.</summary>
        public Wrapper? Place { get; set; }
    }

    public static PlayerRacing Of(PlayerProfile player) => EventSystem.Of(player).Racing ?? PlayerRacing.Empty;
    static PlayerProfile With(PlayerProfile player, PlayerRacing racing) => player with { Events = EventSystem.Of(player) with { Racing = racing } };
    static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
    static RacerResult? ResultOf(PlayerProfile player, string racer) => Of(player).Results.FirstOrDefault(r => Same(r.Racer, racer));
    static bool Beaten(PlayerProfile player, string racer) => ResultOf(player, racer) is { Beaten: true };

    // --- what is open

    static bool IsOpen(PlayerProfile player, FleetInfo fleet) => fleet.Level >= 0 && (player.Sandbox || player.RoleLevel >= fleet.Level);

    /// <summary>ERacerActiveState: the first of each team is known; the next ones, when the one before is beaten.</summary>
    static int State(GameDataManager data, PlayerProfile player, RacerInfo racer)
    {
        if (Beaten(player, racer.Id)) return 2;
        if (racer.First) return 1;
        int at = data.Racing.RacerList.FindIndex(r => ReferenceEquals(r, racer));
        return data.Racing.RacerList.Take(at).LastOrDefault(r => r.Fleet == racer.Fleet) is { } before && Beaten(player, before.Id) ? 1 : 0;
    }

    /// <summary>Stars achieved against a team.</summary>
    public static int FleetStars(GameDataManager data, PlayerProfile player, string fleet) =>
        data.Racing.RacerList.Where(r => Same(r.Fleet, fleet)).Sum(r => System.Numerics.BitOperations.PopCount((uint)(ResultOf(player, r.Id)?.Stars ?? 0)));

    static int AwardState(GameDataManager data, PlayerProfile player, FleetInfo fleet, int index) =>
        (Of(player).Awards.GetValueOrDefault(fleet.Id) >> index & 1) != 0 ? 2 : FleetStars(data, player, fleet.Id) >= fleet.Awards[index].Stars ? 1 : 0;

    /// <summary>Teams with a star reward that waits.</summary>
    public static IEnumerable<string> Ready(GameDataManager data, PlayerProfile player) => Of(player).Results.Count == 0 ? [] :
        data.Racing.Fleets.Values.Where(f => Enumerable.Range(0, f.Awards.Count).Any(i => AwardState(data, player, f, i) == 1)).Select(f => f.Id);

    public const string RacerTable = "RacerDataRec", FleetTable = "FleetDataRec", StarsTable = "FleetStarsDataRec", InviteTable = "RacingInviteModeRec";
    public static readonly IReadOnlySet<string> Tables = new HashSet<string> { RacerTable, FleetTable, StarsTable, InviteTable };

    public static List<RecordValue[]>? Rows(string table, PlayerProfile player, GameDataManager? data) => data is null ? null : table switch
    {
        RacerTable => [.. data.Racing.RacerList.Select(r => new RecordValue[] { RecordValue.Wide(r.Id), State(data, player, r), RecordValue.Single(ResultOf(player, r.Id)?.Best ?? 0), ResultOf(player, r.Id)?.Stars ?? 0 })],
        FleetTable => [.. data.Racing.Fleets.Values.Select(f => new RecordValue[] { RecordValue.Wide(f.Id), IsOpen(player, f) ? 1 : 0 })],
        StarsTable => [.. data.Racing.Fleets.Values.SelectMany(f => f.Awards.Select((_, i) => new RecordValue[] { RecordValue.Wide(f.Id), i, AwardState(data, player, f, i) }))],
        InviteTable => [.. data.Racing.Invites.Select(i => new RecordValue[] { RecordValue.Wide(i.Id), Beaten(player, i.Racer) ? 1 : 0 })],
        _ => null,
    };

    // --- messages

    static StateRpc Message(int type, params Wrapper[] values) => new(MessageFn, w => w.Int32(type).Wrappers(values));
    static StateRpc Process(Step step, params Wrapper[] values) => new(ProcessFn, w =>
    {
        w.Raw.WriteBit(step != Step.None);
        if (step != Step.None) w.Raw.WriteBits((ulong)step, 4);
        w.Wrappers(values);
    });

    static Outcome Go(PlayerProfile player, Race race, Step step, string what, params Wrapper[] values)
    {
        race.Step = step;
        return new Outcome(player, what, [Process(step, values)]);
    }

    /// <summary>FTransform: turn, place and size, all in double precision.</summary>
    internal const byte PlaceType = 23;
    internal static double[] Numbers(Wrapper place)
    {
        double[] v = [.. Enumerable.Range(0, place.Data.Length / 8).Select(i => BitConverter.ToDouble(place.Data, i * 8))];
        return v.Length == 10 && v.All(x => double.IsFinite(x) && Math.Abs(x) < 1e8) ? v : throw new InvalidDataException("That is not a place.");
    }

    /// <summary>Null: not a message of the races.</summary>
    public static (Race? Race, Outcome Outcome)? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args, Race? race, long role, DateTimeOffset now, Random random)
    {
        if (channel == 3 && function == ResetFn)
            return (race, race?.Step == Step.Gaming ? new Outcome(player, "back to the track", []) : Outcome.Refuse("no race is being run"));
        if (channel != 4) return null;
        switch (function)
        {
            case EnterFn: return (race, new Outcome(player, "race of a quest: in", [new StateRpc(EnteredFn, _ => { })]));
            case ExitFn: return (race, new Outcome(player, "race of a quest: out", [new StateRpc(LeftFn, _ => { })]));
            case BigBattleFn: return (race, Outcome.Refuse("races between players need other players"));
            case RequestFn: break;
            default: return null;
        }
        int type = args.Int32();
        IReadOnlyList<Wrapper> values = args.Bool() ? CombatSystem.ReadNamedWrappers(args.Raw, args.Raw.Position + args.Left) : [];
        string Word(int i) => i < values.Count ? values[i].Word : "";
        bool Flag(int i) => i < values.Count && values[i].Number != 0;
        (Race?, Outcome)? No(string why) => (race, Outcome.Refuse($"race message {type}: {why}"));
        bool At(Step step) => race?.Step == step;
        switch (type)
        {
            case ActiveRacer:
                return data.Racing.Racers.ContainsKey(Word(0)) ? (race, new Outcome(player, $"rival {Word(0)} looked at", [])) : No($"rival {Word(0)} does not exist");
            case Start:
            {
                if (Refusal(data, player, Word(0), Word(1), Flag(2)) is { } why) return No(why);
                var next = new Race(data.Racing.Racers[Word(0)].Id, Word(1), Flag(2));
                return (next, Go(player, next, Step.Loading, $"race against {next.Racer} with {next.Vehicle}{(next.Quest ? " (quest)" : "")}",
                    Wrapper.Enum(PveMode), Wrapper.Name(next.Racer), Wrapper.Name(next.Vehicle), Wrapper.Bool(next.Quest)));
            }
            case ManagerReady when At(Step.Loading): return (race, Go(player, race!, Step.Loaded, "race: track loaded"));
            case StartPlace when At(Step.Loaded):
            {
                if (values.LastOrDefault(v => v.Type is 23 or 38) is not { } place) return No("no start");
                var p = Numbers(place);
                race!.Place = place;
                var outcome = Go(player, race, Step.Transfering, "race: to the start", Wrapper.Enum(PveMode), place);
                string level = data.Racing.Tracks.GetValueOrDefault(data.Racing.Racers[race.Racer].Track)?.Level is { Length: > 0 } own && own != "None" ? own : QuestSystem.MapOf(player);
                string where = FormattableString.Invariant($"{p[4]:F6},{p[5]:F6},{p[6]:F6}|{WorldTables.Rotator(p[0], p[1], p[2], p[3])}|1.000000,1.000000,1.000000");
                return (race, outcome with { Messages = [.. outcome.Messages, new TransferOrder(TransferId, 0, new TransferPoint(level, where))] });
            }
            case VehicleReady when At(Step.SpawnVehicle): return (race, Go(player, race!, Step.Preparing, "race: vehicle ready"));
            case Prepared when At(Step.Preparing): return (race, Go(player, race!, Step.Sequence, "race: everything ready"));
            case SequenceEnded when At(Step.Sequence): return (race, Go(player, race!, Step.Ready, "race: countdown"));
            case Finished when At(Step.Gaming): return (race, Finish(data, player, race!, values, role, now, random));
            case VictoryShown: return (race, new Outcome(player, "race: victory scene", []));
            case Quit or LeaveResult when race is not null && race.Step is not (Step.None or Step.End): return (race, Go(player, race, Step.End, "race: left"));
            case Cleaned: return (null, race is null ? new Outcome(player, "race: nothing left", []) : Go(player, race, Step.None, "race: over"));
            case Restart:
            {
                if (Refusal(data, player, Word(0), Word(1), race?.Quest ?? false) is { } why) return No(why);
                return (new Race(data.Racing.Racers[Word(0)].Id, Word(1), race?.Quest ?? false) { Step = Step.End }, new Outcome(player, $"race against {Word(0)}: again", [Message(EndedForRestart)]));
            }
            case RestartReady when race is not null:
                return (race, new Outcome(player, "race: next start", [Message(StartNext, Wrapper.Bool(true), Wrapper.Name(race.Racer), Wrapper.Name(race.Vehicle), Wrapper.Bool(race.Quest))]));
            case FleetAward: return (race, Award(data, player, Word(0), random));
            case ManagerReady or StartPlace or VehicleReady or Prepared or SequenceEnded or Finished or Quit or LeaveResult or RestartReady: return No($"not now ({race?.Step.ToString() ?? "no race"})");
            default: return No("races between players and tracks made by players need the online service");
        }
    }

    /// <summary>The player stands at the start: the vehicle comes.</summary>
    public static Outcome? Arrive(PlayerProfile player, Race race)
    {
        if (race.Step != Step.Transfering || race.Place is not { } place) return null;
        race.Step = Step.SpawnVehicle;
        return new Outcome(player, "race: at the start", [Process(Step.TransferEnd), Process(Step.SpawnVehicle, Wrapper.Enum(PveMode), place)]);
    }

    /// <summary>The countdown ends.</summary>
    /// <param name="clock">Clock of the player. The client measures the race from this value, which only the server can set (0x8562140, F-345).</param>
    public static Outcome? Go(PlayerProfile player, Race race, DateTimeOffset now, double clock)
    {
        if (race.Step != Step.Ready) return null;
        race.Began = now;
        var outcome = Go(player, race, Step.Gaming, "race: go");
        return outcome with { Messages = [StartTime((float)clock), .. outcome.Messages] };
    }

    static StateRpc StartTime(float seconds) => EventSystem.Property(("RacingGameStartWorldTimeSeconds", w => w.WriteUInt32(BitConverter.SingleToUInt32Bits(seconds))));

    /// <summary>FConsumeCommonStaminaResult: its own fields go one after another, but the items of its list as named properties (0x8426EE0, F-345).</summary>
    internal static Wrapper Paid(int spent, IReadOnlyList<RewardSystem.Reward> rewards) => new(38, new VehicleSystem.Bytes()
        .Byte((byte)(spent > 0 ? 1 : 0)).Byte((byte)(rewards.Count > 0 ? 1 : 0)).Int(spent)
        .Raw(GachaSystem.Join(rewards, r => new VehicleSystem.Bytes().Name("ItemID", r.ItemId)
            .Tag("Amount", new VehicleSystem.Bytes().Raw(BitConverter.GetBytes((long)r.Amount)), "Int64Property", 0).Text("None"))).ToArray(), "FConsumeCommonStaminaResult");

    /// <summary>The checks of the official server (0x853E6E0).</summary>
    static string? Refusal(GameDataManager data, PlayerProfile player, string id, string vehicle, bool quest)
    {
        if (!data.Racing.Racers.TryGetValue(id, out var racer)) return $"rival {id} does not exist";
        if (!player.Sandbox && State(data, player, racer) == 0) return $"rival {id} is still closed";
        if (!data.Racing.Tracks.TryGetValue(racer.Track, out var track)) return $"track {racer.Track} does not exist";
        if (!quest && data.Racing.Fleets.TryGetValue(racer.Fleet, out var fleet) && !IsOpen(player, fleet)) return $"team {racer.Fleet} is closed";
        if (track.LentVehicles.Contains(vehicle, StringComparer.OrdinalIgnoreCase)) return null;
        var keys = (player.Items ?? []).Select(i => data.Progression.Vehicles.GetValueOrDefault(i.ItemId)).OfType<VehicleInfo>().Where(v => Same(v.VehicleId, vehicle)).ToList();
        if (keys.Count == 0) return $"vehicle {vehicle} is not owned";
        if (racer.LimitKey is not ("" or "None") && !keys.Any(k => Same(k.ItemId, racer.LimitKey))) return $"only {racer.LimitKey} can race here";
        return keys.Any(k => data.Racing.KeyTypes.Contains(k.KeyType)) ? null : $"vehicle {vehicle} cannot race";
    }

    static bool Met(RaceStar star, float seconds, float ahead, string vehicle) =>
        (star.Ahead is not { } metres || metres * 100 <= ahead) && (star.Seconds is not { } limit || seconds <= limit)
        && (star.Vehicles.Count == 0 || star.Vehicles.Contains(vehicle, StringComparer.OrdinalIgnoreCase));

    static Outcome Finish(GameDataManager data, PlayerProfile player, Race race, IReadOnlyList<Wrapper> values, long role, DateTimeOffset now, Random random)
    {
        float Real(int i) => i < values.Count && values[i].Data.Length == 4 && BitConverter.ToSingle(values[i].Data) is var v && float.IsFinite(v) ? v : 0;
        bool won = values.Count > 0 && values[0].Number != 0;
        int rank = values.Count > 1 ? (int)values[1].Number : 0;
        var (seconds, ahead) = (Real(2), Real(4));
        // The race cannot last longer than since its start: a client without the start counts from the login.
        if ((now - race.Began).TotalSeconds is var real && seconds > real + 5) seconds = (float)real;
        var racer = data.Racing.Racers[race.Racer];
        var track = data.Racing.Tracks[racer.Track];
        bool cheat = track.LeastSeconds > 0 && (now - race.Began).TotalSeconds < track.LeastSeconds;
        if (cheat) won = false;

        var was = ResultOf(player, racer.Id) ?? new RacerResult(racer.Id, false, 0, 0);
        int fresh = 0, stamina = 0;
        if (won)
            for (int i = 0; i < racer.Stars.Count; i++)
                if ((was.Stars >> i & 1) == 0 && Met(racer.Stars[i], seconds, ahead, race.Vehicle)) { fresh |= 1 << i; stamina += racer.Stars[i].Stamina; }
        bool record = !cheat && seconds > 0 && (was.Best <= 0 || seconds < was.Best);
        var result = was with { Beaten = was.Beaten || won, Best = record ? seconds : was.Best, Stars = was.Stars | fresh };
        bool next = won && !was.Beaten && data.Racing.RacerList.SkipWhile(r => !ReferenceEquals(r, racer)).Skip(1).Any(r => r.Fleet == racer.Fleet);

        var messages = new List<Outgoing>();
        var after = With(player, Of(player) with { Results = [.. Of(player).Results.Where(r => !Same(r.Racer, racer.Id)), result] });
        int spent = 0;
        IReadOnlyList<RewardSystem.Reward> rewards = [];
        if (stamina > 0)
        {
            (after, spent, rewards) = CityStaminaSystem.Consume(data, after, CityStaminaSystem.City, CityStaminaSystem.CostOf(data, after, stamina), now, messages);
            if (rewards.Count > 0) after = RewardSystem.Apply(data, after, rewards);
            ProgressionSystem.AddStacks(messages, player, after, StaminaReason);
        }
        string counted = "";
        if (QuestSystem.Report(data, after, "RACE_PVE", 1, random, what: won ? [racer.Id, racer.Id + WorldTables.Won] : [racer.Id]) is { Player: { } reported } quest)
        {
            after = reported;
            messages.AddRange(quest.Messages);
            counted = "; " + quest.Description;
        }

        var listed = values.FirstOrDefault(v => v is { Type: 36, TypeName: { } name } && name.Contains("RacingPlayerRankInfo", StringComparison.Ordinal));
        var drivers = listed is null ? null : RaceRanks.Read(listed.Data);
        bool unread = drivers is null;
        drivers ??= [RaceRanks.Alone(role, race.Vehicle, rank, true, seconds)];
        if (record) drivers = [.. drivers.Select(d => d.Role != 0 && d.Role == role ? d with { Record = true } : d)];
        if (won) messages.Add(EventSystem.Property(("RacingPVESuccessed", w => w.WriteBit(true))));
        messages.Add(new StateRpc(ResultFn, w =>
        {
            w.Raw.WriteBit(true);
            w.Raw.WriteBits(PveMode, 4);
            w.Bool(won).Bool(true).Name(racer.Track).Int32(rank);
            w.Raw.WriteBit(seconds != 0);
            if (seconds != 0) w.Raw.WriteUInt32(BitConverter.SingleToUInt32Bits(seconds));
            RaceRanks.Write(w, drivers);
            w.Wrappers(Wrapper.Name(racer.Id), Wrapper.Name(stamina > 0 ? CityStaminaSystem.City : "None"), Paid(spent, rewards),
                Wrapper.Bool(next), Wrapper.Int32(result.Stars), Wrapper.Int32(fresh), Wrapper.Bool(record));
        }));
        race.Step = Step.Result;
        messages.Add(Process(Step.Result, Wrapper.Bool(won)));
        return new Outcome(after, FormattableString.Invariant($"race against {racer.Id}: {(cheat ? "too fast to be true" : won ? "won" : "lost")}, place {rank}, {seconds:F2} s, {ahead / 100:F0} m ahead, stars {Convert.ToString(result.Stars, 2)}, {spent} stamina{(unread ? $"; the list of drivers was not understood: {(listed is null ? "none" : Convert.ToHexString(listed.Data.AsSpan(0, Math.Min(listed.Data.Length, 900))))}" : "")}{counted}"), messages);
    }

    /// <summary>The button only says the team (RVA 0x9B6AA90): every star reward of it that waits is given at once.</summary>
    static Outcome Award(GameDataManager data, PlayerProfile player, string id, Random random)
    {
        if (!data.Racing.Fleets.TryGetValue(id, out var fleet)) return Outcome.Refuse($"team {id} does not exist");
        var ready = Enumerable.Range(0, fleet.Awards.Count).Where(i => AwardState(data, player, fleet, i) == 1).ToList();
        if (ready.Count == 0) return Outcome.Refuse($"team {id} has no reward that waits");
        var rewards = new List<RewardSystem.Reward>();
        int taken = Of(player).Awards.GetValueOrDefault(fleet.Id);
        foreach (int index in ready)
        {
            if (RewardSystem.Resolve(data, fleet.Awards[index].Drop, player.RoleLevel, AppraisalSystem.Current(data, player), random) is not { Count: > 0 } some) return Outcome.Refuse($"drop {fleet.Awards[index].Drop} is not known");
            rewards.AddRange(some);
            taken |= 1 << index;
        }
        var all = RewardSystem.Merge(rewards);
        var noted = With(player, Of(player) with { Awards = new Dictionary<string, int>(Of(player).Awards) { [fleet.Id] = taken } });
        return EventSystem.Give(data, player, noted, all, $"rewards {string.Join(", ", ready)} of {fleet.Id}: {string.Join(", ", all.Select(r => $"{r.ItemId} x{r.Amount}"))}", _ => []);
    }
}
