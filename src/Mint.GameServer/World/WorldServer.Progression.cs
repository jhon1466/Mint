using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.Systems;
using Mint.Protocol.World;

namespace Mint.GameServer.World;

/// <summary>Account requests in the world: upgrades and shops. Decided on stored data, saved, then sent (F-158).</summary>
public sealed partial class WorldServer
{
    /// <returns>False if no system handles the function (the router then logs it once).</returns>
    /// <summary>Server_MainformReady: the main screen is up.</summary>
    internal const int MainScreenFn = 516;

    async Task<bool> HandleRequestAsync(WorldSession session, int channel, int function, RpcReader args)
    {
        if (channel == 3 && function == CharacterLoadedFn)
        {
            session.CharacterLoaded.TrySetResult();
            return true;
        }
        if (_replicationOptions is not { GameData: { } data, Database: { } database, PlayerUid: { } uid })
            return false;
        if (channel > PlayerStateChannel)
        {
            if (function is WeaponSystem.CheckEquipFn or WeaponSystem.TimeDilationFn) return await HandleWeaponAsync(session, channel, function, args);
            if (function != AbilitySystem.PerfectDodgeFn || !args.Bool()) return false; // every official report has bWeakEffect
            await PerfectDodgeAsync(session, channel);
            return true;
        }
        if (channel == PlayerStateChannel && function == MainScreenFn)
        {
            await OpenHouseAsync(session, data);
            return true;
        }
        if (channel == 3 && function == HybridClock.PauseFn)
        {
            if (HybridClock.ReadPause(args.Raw, args.Left) is { } stop) session.Clock.Set(stop, ServerClock);
            return true;
        }
        if (channel == 3 && function == BalanceSystem.FightDataFn)
        {
            await MeetEnemiesAsync(session, BalanceSystem.ReadTargets(args.Raw, args.Left));
            return true;
        }
        if (channel == 3 && function is GotOnFn or GettingOffFn or GotOffFn)
        {
            if (function == GotOnFn)
            {
                args.Enum(2); // the way of getting on
                session.Vehicle = args.Name();
            }
            else await LeaveVehicleAsync(session);
            return true;
        }
        if (CombatSystem.Summon(channel, function, args) is { } summoned)
        {
            await SendOutgoingAsync(session, summoned, CancellationToken.None);
            return true;
        }
        if (channel == 3 && function == CombatSystem.HitFn)
        {
            await HandleHitAsync(session, args);
            return true;
        }
        if (CombatSystem.Spawn(channel, function, args.Raw, args.Left) is { } spawn)
        {
            if (spawn.Spawned is { } guid)
            {
                session.Battle.Respawned(guid);
                session.Balance.Forget(guid);
                log($"[{session.Endpoint}] enemies {guid[..8]} {(spawn.Reply is null ? "reported" : "allowed")} (fn={function})");
            }
            if (spawn.Reply is { } reply) await SendOutgoingAsync(session, [reply], CancellationToken.None);
            return true;
        }
        if (function == TutorialSystem.SetGaitFn && channel == PlayerStateChannel)
        {
            if (args.Left == 7)
                {
                int start = args.Raw.Position;
                session.Stamina.Gait = (int)(args.Raw.ReadBits(4) >> 1);
                args.Raw.Position = start;
            }
            if (TutorialSystem.Echo(channel, function, args) is not { } echo) return false;
            await SendOutgoingAsync(session, [echo], CancellationToken.None);
            return true;
        }
        if (channel == PlayerStateChannel && function == RestFn)
        {
            if (args.Int32() == ArrivedAtTeleport) await RecoverPartyAsync(session);
            return true;
        }
        if (channel == PlayerStateChannel && function == StatisticsFn)
        {
            // What the player did in the web community: zeros in the three official logins (F-208).
            await SendOutgoingAsync(session, [new StateRpc(ClientStatisticsFn, w =>
            {
                for (int i = 0; i < 2; i++) { w.Raw.WriteBit(true); w.Raw.WriteBytes(new byte[40]); }
            })], CancellationToken.None);
            return true;
        }
        if (channel == PlayerStateChannel && function == TutorialSystem.UnloadLayerFn)
        {
            // The film ends and the client asks to take its layers away. Only those that are on get an answer (F-205).
            string asset = args.Actor();
            bool onlyLoaded = args.Bool();
            if (data.World.LayerNames.TryGetValue(asset, out string? layer) && session.Layers.ContainsKey(layer))
                await SendOutgoingAsync(session, [QuestSystem.Layer(layer, onlyLoaded ? QuestSystem.LayerUnloaded : QuestSystem.LayerInactive)], CancellationToken.None);
            return true;
        }
        if (channel == 3 && function == ExplorationSystem.UnlockChestFn)
        {
            string actor = args.Actor();
            if (data.World.ByActor.TryGetValue(actor, out var chest)) await UnlockChestAsync(session, chest);
            else log($"[{session.Endpoint}] unknown chest {actor}");
            return true;
        }
        if (channel == 3 && function is 164 or 171 or 173 or 179)
        {
            // Server_ChangeToDrone, Server_RestoreFromDrone, Server_SetDroneLocationAndRotation, Server_SwitchDronePossession.
            log($"[{session.Endpoint}] drone RPC fn={function} argBits={args.Left}");
            if (function == ChangeToDroneFn) await OpenDroneAsync(session, args.Vector(), args.Rotator(), CancellationToken.None);
            else if (function == RestoreFromDroneFn) await CloseDroneAsync(session, CancellationToken.None);
            return true;
        }
        if (channel == 3 && function == ChangeToSpectatorFn)
        {
            await ToggleSpectatorAsync(session, args.Vector(), args.Rotator(), CancellationToken.None);
            return true;
        }
        if (channel == PlayerStateChannel && function == AccountSystem.SexChangeFn)
        {
            // Not through ApplyAsync: this session still has the old character, and the client is already leaving it.
            bool changed = false;
            if (_replicationOptions is { GameData: { } tables, Database: { } accounts, PlayerUid: { } owner })
                accounts.Update(owner, p => AccountSystem.ChangeSex(tables, p, DateTimeOffset.UtcNow) is { } other && (changed = true) ? other : p);
            log($"[{session.Endpoint}] protagonist change {(changed ? "saved: seen on the next entry" : "refused: 24 hours between changes")}");
            return true;
        }
        // Server_ChangeSpectatorTransform: the client has already moved its own camera.
        if (channel == 3 && function == ChangeSpectatorTransformFn) return true;
        if (channel == PlayerStateChannel && function == WorldBossSystem.CommonFn && await ClaimBoxAsync(session, data, args)) return true;
        if (channel == PlayerStateChannel && function == WorldFlagSystem.CommonFn) EndScenes(session, args);
        return await ApplyAsync(session, RpcNames.Describe(channel, function), player =>
            WorldFlagSystem.Handle(data, player, channel, function, args, DateTimeOffset.UtcNow, Random.Shared)
            ?? (channel == PlayerStateChannel
                ? ProgressionSystem.Handle(data, player, function, args, session.CharacterOf, session.SerialOf, Random.Shared)
                    ?? ModuleSystem.Handle(data, player, function, args, session.CharacterOf, session.SerialOf, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Random.Shared)
                    ?? ShopSystem.Handle(data, player, function, args, DateTimeOffset.UtcNow, Random.Shared)
                : null)
            ?? CraftSystem.Handle(data, player, channel, function, args)
            ?? GachaSystem.Handle(data, player, channel, function, args, DateTimeOffset.Now, Random.Shared)
            ?? ForkLotterySystem.Handle(data, player, channel, function, args, DateTimeOffset.Now, Random.Shared)
            ?? LikeabilitySystem.Handle(data, player, channel, function, args, DateTimeOffset.Now, Random.Shared)
            ?? RunVehicle(session, data, player, channel, function, args)
            ?? QuickBarSystem.Handle(data, player, channel, function, args, FightClock(session), session.ItemReady, session.Pukaland,
                (item, amount, parameters) => UseOnCharacter(session, data, player, item, amount, parameters))
            ?? MusicSystem.Handle(data, player, channel, function, args)
            ?? FallingSystem.Handle(data, player, channel, function, args, session.Position)
            ?? TutorialSystem.Handle(data, player, channel, function, args)
            ?? HandOverSystem.Handle(data, player, channel, function, args, Random.Shared)
            ?? ExplorationSystem.Handle(data, player, channel, function, args, session.TakenStones, Random.Shared)
            ?? AchievementSystem.Handle(data, player, channel, function, args)
            ?? EventSystem.Handle(data, player, channel, function, args, DateTimeOffset.UtcNow, Random.Shared)
            ?? CityEventSystem.Handle(data, player, channel, function, args, session.ItemReady, Environment.TickCount64)
            ?? CityStaminaSystem.Handle(data, player, channel, function, args, DateTimeOffset.UtcNow)
            ?? DriveTaxi(session, data, player, channel, function, args)
            ?? Deliver(session, OrderSystem.Handle(data, player, channel, function, args, session.Delivery, DateTimeOffset.UtcNow, Random.Shared))
            ?? FishWithNet(session, data, player, channel, function, args)
            ?? RunStore(session, data, player, channel, function, args)
            ?? RunRace(session, data, player, channel, function, args)
            ?? RunLesson(session, data, player, channel, function, args)
            ?? RunClone(session, data, player, channel, function, args)
            ?? RunPhoto(session, data, player, channel, function, args)
            ?? RunVision(session, data, player, channel, function, args)
            ?? RunAbyss(session, data, player, channel, function, args)
            ?? StoreSystem.Handle(data, player, channel, function, args, DateTimeOffset.UtcNow, Random.Shared)
            ?? Fish(session, data, player, channel, function, args)
            ?? PlayClaw(session, data, player, channel, function, args)
            ?? PlayPark(session, data, player, channel, function, args)
            ?? (channel == 4 && function == HomeSystem.BesideFn ? HomeSystem.Beside(player, args, session.Room, session.Position is { } here ? (here.X, here.Y, here.Z) : null) : null)
            ?? Inhabit(session, HomeSystem.Handle(data, player, channel, function, args, session.Room, DateTimeOffset.UtcNow, Random.Shared))
            ?? TycoonSystem.Handle(data, player, channel, function, args, Random.Shared)
            ?? MapMarkSystem.Handle(data, player, channel, function, args)
            ?? RedPointSystem.Handle(player, channel, function, args)
            ?? DailySystem.Handle(data, player, channel, function, args, DateTimeOffset.UtcNow)
            ?? ProfileSystem.Handle(data, player, channel, function, args)
            ?? CosmeticSystem.Handle(data, player, channel, function, args)
            ?? AppearanceSystem.Handle(data, player, channel, function, args)
            ?? MailSystem.Handle(data, player, channel, function, args, DateTimeOffset.UtcNow, Random.Shared)
            ?? QuestSystem.Handle(data, player, channel, function, args, Random.Shared));
    }

    Outcome? DriveTaxi(WorldSession session, GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args)
    {
        if (TaxiSystem.Handle(data, player, channel, function, args, session.Taxi, DateTimeOffset.UtcNow) is not { } step) return null;
        bool looking = step.Ride.Phase == TaxiSystem.Phase.Waiting && step.Ride.Number != session.Taxi.Number;
        session.Taxi = step.Ride;
        if (looking) _ = FindTaxiOrderAsync(session, data, step.Ride.Number);
        return step.Outcome;
    }

    Outcome? Fish(WorldSession session, GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args)
    {
        if (FishingSystem.Handle(data, player, channel, function, args, session.Fishing, DateTimeOffset.UtcNow, Random.Shared) is not { } step) return null;
        bool thrown = step.Line.Phase == FishingSystem.Phase.Waiting && step.Line.Number != session.Fishing.Number;
        session.Fishing = step.Line;
        if (thrown) _ = BiteAsync(session, data, step.Line);
        return step.Outcome;
    }

    Outcome? PlayClaw(WorldSession session, GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args)
    {
        if (ClawSystem.Handle(data, player, channel, function, args, session.Claw, DateTimeOffset.UtcNow, Random.Shared) is not { } step) return null;
        session.Claw = step.Playing;
        return step.Outcome;
    }

    Outcome? PlayPark(WorldSession session, GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args)
    {
        var was = session.Pukaland;
        if (PukalandSystem.Handle(data, player, channel, function, args, was, session.Position, DateTimeOffset.UtcNow, Random.Shared) is not { } step) return null;
        session.Pukaland = step.Playing;
        if (step.Playing is { } game && (was?.Token != game.Token || was.Over != game.Over || was.Armed != game.Armed)) _ = FitParkAsync(session);
        return step.Outcome;
    }

    Outcome? FishWithNet(WorldSession session, GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args)
    {
        var was = session.NetFishing;
        if (NetFishingSystem.Handle(data, player, channel, function, args, was, session.Position, DateTimeOffset.UtcNow, Random.Shared) is not { } step) return null;
        session.NetFishing = step.Round;
        if (function == NetFishingSystem.EnterFn && step.Round is { } round && !ReferenceEquals(round, was)) _ = PlayNetFishingAsync(session, data, round.Ends);
        if (was is not null && step.Round is null) _ = LendToolsAsync(session, []);
        return step.Outcome;
    }

    Outcome? RunStore(WorldSession session, GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args)
    {
        var was = session.Store;
        if (StoreOnlineSystem.Handle(data, player, channel, function, args, was, ServerClock, Random.Shared) is not { } step) return null;
        session.Store = step.Game;
        if (step.Game is { Over: false } game && !ReferenceEquals(game, was)) _ = PlayStoreAsync(session, data, game);
        return step.Outcome;
    }

    Outcome? RunRace(WorldSession session, GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args)
    {
        var before = session.Race?.Step;
        if (RacingSystem.Handle(data, player, channel, function, args, session.Race, long.TryParse(_replicationOptions.PlayerUid, out long role) ? role : 0, DateTimeOffset.UtcNow, Random.Shared) is not { } step) return null;
        session.Race = step.Race;
        if (step.Race is { } race && race.Step != before)
        {
            if (race.Step == RacingSystem.Step.Transfering) _ = WaitForStartAsync(session, race, session.Arrivals);
            if (race.Step == RacingSystem.Step.Ready) _ = CountDownAsync(session, race);
        }
        return step.Outcome;
    }

    /// <summary>Dungeon where the player is (F-253). It stays here because a weekly boss opens another connection.</summary>
    CloneSystem.Run? _clone;

    /// <summary>Requests of the garage; the test drive goes to a level of its own, like a dungeon.</summary>
    Outcome? RunVehicle(WorldSession session, GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args)
    {
        if (QuickBarSystem.VehicleRequest(channel, function, args) is not var (type, values)) return null;
        return type == VehicleSystem.TestDriveRequest ? FollowClone(session, data, (_clone, _clone?.Number), CloneSystem.TestDrive(data, player, GachaSystem.Name(values, 0), _clone))
            : QuickBarSystem.OfVehicle(data, player, type, values);
    }

    Outcome? RunClone(WorldSession session, GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args)
    {
        var before = (_clone, _clone?.Number);
        return CloneSystem.Handle(data, player, channel, function, args, _clone, (long)session.RoleId, ServerClock, DateTimeOffset.UtcNow, Random.Shared) is { } step
            ? FollowClone(session, data, before, step) : null;
    }

    Outcome FollowClone(WorldSession session, GameDataManager data, (CloneSystem.Run?, int?) before, (CloneSystem.Run? Run, Outcome Outcome) step)
    {
        var (was, attempt) = before;
        _clone = step.Run;
        // Starting over in the haunted house leaves the game that was being played.
        if (step.Run is { House: true, Step: CloneSystem.Step.Entering } again && again.Number != attempt && session.Pukaland is { Over: false } played)
        {
            session.Pukaland = played with { Over = true, Armed = false };
            _ = FitParkAsync(session);
        }
        if (step.Run is { Visit: true } visit && !ReferenceEquals(was, visit) && session.Position is { } at && step.Outcome.Player is { } entering)
            step = step with { Outcome = step.Outcome with { Player = CloneSystem.From(entering, FormattableString.Invariant($"{at.X:F6},{at.Y:F6},{at.Z:F6}|0.000000,0.000000,0.000000|1.000000,1.000000,1.000000")) } };
        if (step.Run is { Step: CloneSystem.Step.Entering } run && step.Outcome.Player is not null && (!ReferenceEquals(was, run) || run.Number != attempt)
            && run.Clone.Map.Length == 0 | run.Clone.Map.Equals(session.Map, StringComparison.OrdinalIgnoreCase)) _ = StandInsideAsync(session, data, run, session.Arrivals);
        return step.Outcome;
    }

    Outcome? RunVision(WorldSession session, GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args)
    {
        var now = DateTimeOffset.UtcNow;
        if (WorldBossSystem.Handle(data, player, channel, function, args, session.Visits, [.. session.Layers.Keys], now) is { } door)
        {
            if (function == WorldBossSystem.EnterFn && door.Player is not null && session.Visits.Inside is { } id) session.VisionGameplay = new(id, Guid.NewGuid());
            return door;
        }
        if (VisionSystem.Handle(data, player, channel, function, args, session.VisionGameplay, now, Random.Shared) is not { } step) return null;
        session.VisionGameplay = step.State;
        if (channel == 4 && function == VisionSystem.ExitGameplayFn && step.Outcome.Player is not null && WorldBossSystem.Left(data, player, session.Visits, now) is { Count: > 0 } gone)
            return step.Outcome with { Messages = [.. step.Outcome.Messages, .. gone] };
        return step.Outcome;
    }

    Outcome? RunPhoto(WorldSession session, GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args)
    {
        if (PhotoSystem.Handle(data, player, channel, function, args, session.Photo) is not { } step) return null;
        session.Photo = step.State;
        return step.Outcome;
    }

    Outcome? RunAbyss(WorldSession session, GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args)
    {
        var was = session.Abyss;
        var party = session.Party;
        if (AbyssSystem.Handle(data, player, channel, function, args, was, ServerClock, DateTimeOffset.UtcNow, Random.Shared) is not { } step) return null;
        var run = session.Abyss = step.Run;
        bool rest = run is { Rest: true };
        if (run is not null) run.Rest = false;
        if (run is not null && was is null) _ = WatchAbyssAsync(session, data);
        if (!party.SequenceEqual(session.Party) || rest) session.AbyssTeamChange = rest;
        if (was is not null && run is null) _ = CloseAbyssAsync(session, data, session.Arrivals);
        var outcome = step.Outcome;
        return outcome.Player is { } after ? outcome with { Player = AbyssSystem.Mark(after, run is not null) } : outcome;
    }

    async Task ChangeAbyssTeamAsync(WorldSession session, bool rest)
    {
        try
        {
            await ApplyPartyAsync(session);
            await RefreshPartyStatsAsync(session, CancellationToken.None);
            if (rest) await RecoverPartyAsync(session);
        }
        catch (Exception ex) { log($"[{session.Endpoint}] abyss team: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>The clock of the abyss, while the player is inside.</summary>
    async Task WatchAbyssAsync(WorldSession session, GameDataManager data)
    {
        try
        {
            while (session.Abyss is { } run && IsConnected(session))
            {
                if (run is { Fighting: true, Paused: false }) await ApplyAsync(session, "abyss", player => AbyssSystem.Tick(data, player, run, ServerClock, DateTimeOffset.UtcNow, Random.Shared));
                await Task.Delay(500);
            }
        }
        catch (Exception ex) { log($"[{session.Endpoint}] abyss: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>The floor of the arena stays until the player stands outside; fifteen seconds at most.</summary>
    async Task CloseAbyssAsync(WorldSession session, GameDataManager data, int arrivals)
    {
        try
        {
            for (int i = 0; i < 75 && session.Arrivals == arrivals; i++) await Task.Delay(200);
            if (IsConnected(session) && session.Abyss is null) await SendOutgoingAsync(session, AbyssSystem.Close(data), CancellationToken.None);
        }
        catch (Exception ex) { log($"[{session.Endpoint}] abyss exit: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>The enemies come out when the client starts the fight, or three seconds after the player stands inside.</summary>
    bool InClone(WorldSession session, PlayerProfile player) => _clone is { } run && run.Clone.Map.Length > 0 && CloneSystem.Of(player).Inside == run.Clone.Id
        && run.Clone.Map.Equals(session.Map, StringComparison.OrdinalIgnoreCase);
    bool InLesson(WorldSession session, PlayerProfile player) => _lesson is { } lesson && TeachSystem.Of(player).Inside.Equals(lesson.Lesson.Id, StringComparison.OrdinalIgnoreCase) && InLessons(session);

    /// <summary>Which dungeon this map is. It goes with the first state of the world: when the main screen opens, the client
    /// asks once (UIActivedCallback, 0x8858920) and without an answer its logic actor never starts (E-86).</summary>
    IReadOnlyList<Outgoing> PlaceState(WorldSession session) => _replicationOptions.GetPlayerProfile() is not { } player ? []
        : InClone(session, player) ? [CloneSystem.StateProperty(_clone!)]
        : InLesson(session, player) ? [TeachSystem.StateProperty(_lesson!)] : [];

    /// <summary>The haunted house starts as soon as its screen is up: it needs neither the menus nor the wait of the enemies,
    /// which left the player standing for seven seconds (E-87). Without this call StandInsideAsync starts it later, as before.</summary>
    async Task OpenHouseAsync(WorldSession session, GameDataManager data)
    {
        if (_clone is not { House: true, Step: CloneSystem.Step.Entering } run || _replicationOptions.GetPlayerProfile() is not { } player || !InClone(session, player)) return;
        if (session.Trial is { } lent)
        {
            await SendOutgoingAsync(session, [QuestSystem.TrialNotice(lent.TrialId)], CancellationToken.None);
            session.LoanTold = true;
        }
        run.Arrived = true;
        await ApplyAsync(session, "dungeon", p => CloneSystem.Begin(p, data, run, (long)session.RoleId, ServerClock));
    }

    async Task StandInsideAsync(WorldSession session, GameDataManager data, CloneSystem.Run run, int? arrivals)
    {
        try
        {
            int attempt = run.Number;
            for (int i = 0; i < 75 && session.Arrivals == arrivals; i++) await Task.Delay(200);
            if (!ReferenceEquals(_clone, run) || run.Number != attempt) return;
            run.Arrived = true;
            await Task.Delay(3000);
            if (IsConnected(session) && ReferenceEquals(_clone, run) && run.Number == attempt)
                await ApplyAsync(session, "dungeon", player => CloneSystem.Begin(player, data, run, (long)session.RoleId, ServerClock));
        }
        catch (Exception ex) { log($"[{session.Endpoint}] dungeon: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>Enemies of a dungeon that fell. The second form of a boss waits for the client to darken the screen; six seconds at most.</summary>
    async Task CountCloneAsync(WorldSession session, GameDataManager data, int fallen)
    {
        if (_clone is not { } run) return;
        await ApplyAsync(session, "dungeon", player => CloneSystem.Defeated(data, player, run, fallen, (long)session.RoleId, ServerClock, Random.Shared));
        if (run.Step == CloneSystem.Step.Changing) _ = ChangeFormAsync(session, data, run);
    }

    async Task ChangeFormAsync(WorldSession session, GameDataManager data, CloneSystem.Run run)
    {
        try
        {
            int attempt = run.Number;
            await Task.Delay(6000);
            if (IsConnected(session) && ReferenceEquals(_clone, run) && run.Number == attempt) await ApplyAsync(session, "dungeon", player => CloneSystem.NextEnemies(player, data, run, (long)session.RoleId));
        }
        catch (Exception ex) { log($"[{session.Endpoint}] dungeon: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>The vehicle comes when the client says that it finished the transfer; at most fifteen seconds later.</summary>
    async Task WaitForStartAsync(WorldSession session, RacingSystem.Race race, int arrivals)
    {
        try
        {
            for (int i = 0; i < 75 && session.Arrivals == arrivals; i++) await Task.Delay(200);
            if (IsConnected(session) && ReferenceEquals(session.Race, race)) await ApplyAsync(session, "race start", player => RacingSystem.Arrive(player, race));
        }
        catch (Exception ex) { log($"[{session.Endpoint}] race start: {ex.GetType().Name}: {ex.Message}"); }
    }

    async Task CountDownAsync(WorldSession session, RacingSystem.Race race)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(RacingSystem.ReadySeconds));
            if (IsConnected(session) && ReferenceEquals(session.Race, race)) await ApplyAsync(session, "race countdown", player => RacingSystem.Go(player, race, DateTimeOffset.UtcNow, FightClock(session)));
        }
        catch (Exception ex) { log($"[{session.Endpoint}] race countdown: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>Customers of the round, second by second.</summary>
    async Task PlayStoreAsync(WorldSession session, GameDataManager data, StoreOnlineSystem.Game game)
    {
        try
        {
            while (true)
            {
                await Task.Delay(1000);
                if (!IsConnected(session) || game.Over || !ReferenceEquals(session.Store, game)) return;
                await ApplyAsync(session, "store round", player =>
                {
                    if (game.Over || !ReferenceEquals(session.Store, game)) return null;
                    var messages = new List<Outgoing>();
                    var after = StoreOnlineSystem.Tick(data, player, game, ServerClock, Random.Shared, messages);
                    return messages.Count == 0 ? null : new Outcome(after, $"store round: {game.Clients.Count} customers, {game.Income} so far{(game.Over ? ", over" : "")}", messages);
                });
            }
        }
        catch (Exception ex) { log($"[{session.Endpoint}] store round: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>The stores sell every minute.</summary>
    async Task SellAsync(WorldSession session)
    {
        if (_replicationOptions.GameData is { } data)
            await ApplyAsync(session, "stores", player => StoreSystem.Of(player).Brands.Count == 0 ? null : StoreSystem.Tick(data, player, DateTimeOffset.UtcNow, Random.Shared));
    }

    /// <summary>The pawn of the player gets the three tools, or gives them back.</summary>
    async Task LendToolsAsync(WorldSession session, IReadOnlyList<(string Package, string Object, int Input)> tools)
    {
        try
        {
            foreach (var (component, state) in session.Abilities)
            {
                bool playing = state.Pawn == session.ActivePawnGuid;
                var granted = playing ? tools.Select(t => new AbilitySystem.Granted(t.Package[(t.Package.LastIndexOf('/') + 1)..], t.Input, session.PlacedGuid(t.Package + "." + t.Object))).ToList() : [];
                var exports = playing ? tools.Where(t => session.MustExport(-1, session.PlacedGuid(t.Package + "." + t.Object))).Select(t => (t.Package, t.Object)).ToList() : [];
                if (state.Lend(granted.Count > 0 ? session.AllocateAbilityHandles(granted.Count) : 0, granted) is { } write) await SendAbilityFieldsAsync(session, component, state, write, exports);
            }
        }
        catch (Exception ex) { log($"[{session.Endpoint}] fishing tools: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>More fish come every few seconds until the minute ends or none is left.</summary>
    async Task PlayNetFishingAsync(WorldSession session, GameDataManager data, DateTimeOffset ends)
    {
        try
        {
            var pawn = session.FormationPawns.FirstOrDefault(p => p.ActorGuid == session.ActivePawnGuid);
            if (pawn is not null) await LendToolsAsync(session, NetFishingSystem.Tools(data, pawn.CharacterId));
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(data.NetFishing.Every));
                if (!IsConnected(session) || DateTimeOffset.UtcNow >= ends || session.NetFishing is not { } now || now.Ends != ends) return;
                NetFishingSystem.Round? more = null;
                await ApplyAsync(session, "net fishing", player =>
                {
                    if (session.NetFishing is not { } round || round.Ends != ends) return null;
                    more = NetFishingSystem.Spawn(data, NetFishingSystem.Of(player), round, Random.Shared);
                    if (more.Alive.Count == round.Alive.Count) more = null; else session.NetFishing = more;
                    return null;
                });
                if (more is not null) await SendOutgoingAsync(session, [NetFishingSystem.Fish(more)], CancellationToken.None);
            }
        }
        catch (Exception ex) { log($"[{session.Endpoint}] net fishing: {ex.GetType().Name}: {ex.Message}"); }
    }

    async Task ThrowAsync(WorldSession session, int tool)
    {
        try
        {
            if (session.NetFishing is not { } round) return;
            var (at, seconds) = NetFishingSystem.Throw(round, tool, session.View, session.Position);
            log($"[{session.Endpoint}] net fishing: tool {tool} to {at.X:0} {at.Y:0}{(session.View is null ? " (view unknown)" : "")}");
            await Task.Delay(TimeSpan.FromSeconds(seconds));
            if (IsConnected(session) && session.NetFishing is not null) await SendOutgoingAsync(session, [NetFishingSystem.Landed(at)], CancellationToken.None);
        }
        catch (Exception ex) { log($"[{session.Endpoint}] net fishing: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>The fish bites after the wait of the place, unless the player threw again or left.</summary>
    async Task BiteAsync(WorldSession session, GameDataManager data, FishingSystem.Line line)
    {
        try
        {
            var (min, max) = data.Fishing.Waits[line.Place];
            await Task.Delay(TimeSpan.FromSeconds(min + Random.Shared.NextDouble() * (max - min)));
            if (!IsConnected(session)) return;
            await ApplyAsync(session, "bite", player =>
            {
                if (FishingSystem.Bite(player, session.Fishing, line.Number) is not { } step) return null;
                session.Fishing = step.Line;
                return step.Outcome;
            });
        }
        catch (Exception ex) { log($"[{session.Endpoint}] bite: {ex.GetType().Name}: {ex.Message}"); }
    }

    static Outcome? Inhabit(WorldSession session, (string Room, Outcome Outcome)? step)
    {
        if (step is not { } s) return null;
        session.Room = s.Room;
        if (s.Room.Length == 0) session.CameraLeft = true;
        return s.Outcome;
    }

    static Outcome? Deliver(WorldSession session, (OrderSystem.Job Job, Outcome Outcome)? step)
    {
        if (step is not { } s) return null;
        session.Delivery = s.Job;
        return s.Outcome;
    }

    /// <summary>The cargo arrives when the van is at its place.</summary>
    Task CheckDeliveryAsync(WorldSession session)
    {
        if (session.Delivery.Phase != OrderSystem.Phase.Driving || session.Position is not { } at || _replicationOptions?.GameData is not { } data) return Task.CompletedTask;
        return ApplyAsync(session, "delivery", player => Deliver(session, OrderSystem.Arrive(data, player, session.Delivery, (at.X, at.Y), DateTimeOffset.UtcNow, Random.Shared)));
    }

    /// <summary>The order arrives after the wait of the settings of the game.</summary>
    async Task FindTaxiOrderAsync(WorldSession session, GameDataManager data, int number)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(data.Taxi.Wait));
            if (!IsConnected(session) || session.Position is not { } at) return;
            await ApplyAsync(session, "taxi order", player =>
            {
                if (session.Taxi.Number != number || TaxiSystem.Match(data, player, session.Taxi, (at.X, at.Y), Random.Shared) is not { } found) return null;
                session.Taxi = found.Ride;
                return found.Outcome;
            });
        }
        catch (Exception ex) { log($"[{session.Endpoint}] taxi order: {ex.GetType().Name}: {ex.Message}"); }
    }

    const int RestFn = 853, ArrivedAtTeleport = 7, HealVoiceFn = 367, StatisticsFn = 759, ClientStatisticsFn = 407;

    /// <summary>The team recovers its health at a teleport point. Official answer: who was healed, and their health (F-208).</summary>
    async Task RecoverPartyAsync(WorldSession session)
    {
        var healed = session.Battle.Recover(session.FormationPawns.Select(p => p.CharacterId));
        if (healed.Count == 0) return;
        await SendOutgoingAsync(session, [HealVoice(healed)], CancellationToken.None);
        foreach (string id in healed) await SendHealthAsync(session, id, _replicationOptions.GetCharacterStats(id).Hp);
        log($"[{session.Endpoint}] health recovered: {string.Join(", ", healed)}");
    }

    const double HealsNear = 1500, HealsHigh = 800;

    /// <summary>Standing next to an open teleport point also heals, without using it (E-144).</summary>
    async Task RestNearTeleportAsync(WorldSession session)
    {
        if (session.InFight || session.Position is not { } at || session.Map != QuestSystem.BigWorld || _replicationOptions.GameData is not { } data || _replicationOptions.GetPlayerProfile() is not { } player) return;
        if (session.FormationPawns.All(p => _replicationOptions.GetCharacterStats(p.CharacterId).Hp is var max && session.Battle.HealthOf(p.CharacterId, max) >= max)) return;
        bool near = (player.Teleports ?? []).Any(t => t.Unlocked != 0 && data.TeleportPoints.GetValueOrDefault(t.PointId) is { } point &&
            Math.Abs(point.ReliveZ - at.Z) < HealsHigh && Math.Pow(point.ReliveX - at.X, 2) + Math.Pow(point.ReliveY - at.Y, 2) < HealsNear * HealsNear);
        if (near) await RecoverPartyAsync(session);
    }

    internal static StateRpc HealVoice(IReadOnlyList<string> characterIds) => new(HealVoiceFn, w =>
    {
        w.Raw.WriteBit(true);
        w.Raw.WriteUInt16((ushort)characterIds.Count);
        foreach (string id in characterIds) RpcWriter.RawName(w.Raw, id);
        w.Bool(false);
    });

    /// <summary>Decides on the stored account, saves, and sends the result.</summary>
    /// <returns>False if there was nothing to decide.</returns>
    async Task<bool> ApplyAsync(WorldSession session, string what, Func<PlayerProfile, Outcome?> decide)
    {
        if (_replicationOptions is not { GameData: { } data, Database: { } database, PlayerUid: { } uid }) return false;
        Outcome? outcome = null;
        try
        {
            // The whole decision runs inside the database lock, so two requests can never spend the same items.
            database.Update(uid, player =>
            {
                outcome = decide(player);
                if (outcome is not null) outcome = AccountSystem.AfterChange(data, player, outcome, Random.Shared);
                return outcome?.Player ?? player;
            }, () => outcome is { Step: true });
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or ArgumentException or OverflowException)
        {
            log($"[{session.Endpoint}] {what} not understood: {ex.Message}");
            return true;
        }
        if (outcome is null) return false;
        if (outcome.Player is null)
        {
            // The client repeats a report several times a second until it is answered.
            if (session.LastRefusal != outcome.Description) log($"[{session.Endpoint}] {what} refused: {outcome.Description}");
            session.LastRefusal = outcome.Description;
            if (outcome.Messages.Count > 0) await SendOutgoingAsync(session, outcome.Messages, CancellationToken.None);
            return true;
        }
        log($"[{session.Endpoint}] {outcome.Description}");
        // A transfer that comes with another team is for the characters of that team: the ones of now are about to leave (E-61).
        List<TransferOrder> after = QuestSystem.Trial(data, outcome.Player)?.TrialId == session.Trial?.TrialId ? []
            : [.. outcome.Messages.OfType<TransferOrder>().Where(o => !Leaves(o))];
        await SendOutgoingAsync(session, after.Count == 0 ? outcome.Messages : [.. outcome.Messages.Where(m => m is not TransferOrder o || !after.Contains(o))], CancellationToken.None);
        if (_replicationOptions.AccountChanged is { } changed) await changed(uid, CancellationToken.None);
        if (outcome.ChangedCharacter is not null) { await RefreshPartyStatsAsync(session, CancellationToken.None); await FitBornEffectsAsync(session); }
        await WelcomeCharactersAsync(session, outcome.Player);
        await FollowStoryAsync(session);
        await SendOutgoingAsync(session, after, CancellationToken.None);
        if (session.AbyssTeamChange is { } rest)
        {
            session.AbyssTeamChange = null;
            await SendPartyItemsAsync(session, CancellationToken.None);
            _ = ChangeAbyssTeamAsync(session, rest);
        }
        return true;
    }

    /// <summary>Characters won while playing: the client gets them, and their pawns if they joined the team.</summary>
    async Task WelcomeCharactersAsync(WorldSession session, PlayerProfile player)
    {
        var known = _replicationOptions.GameData!.Characters;
        List<PlayerCharacter> gained;
        lock (session.StoryLock)
        {
            var met = session.Meet((player.Characters ?? []).Select(c => known.GetValueOrDefault(c.CharacterId)).OfType<CharacterConfig>()).Select(c => c.CharacterId).ToHashSet();
            gained = (player.Characters ?? []).Where(c => met.Contains(c.CharacterId) || session.Returned.Remove(c.CharacterId)).ToList();
        }
        if (gained.Count == 0) return;
        await SendOutgoingAsync(session, [.. gained.Select(c => new ItemNotice(ItemAdded, c, Wrapper.Int32(0))), ProfileSystem.List(_replicationOptions.GameData!, player)], CancellationToken.None);
        log($"[{session.Endpoint}] new characters: {string.Join(", ", gained.Select(c => c.CharacterId))}");
        var formations = _replicationOptions.GetFormations();
        if (formations.Formations[formations.Active].Characters.SequenceEqual(session.Formations.Formations[session.Formations.Active].Characters)) return;
        session.Formations = formations;
        await SendFormationsAsync(session, CancellationToken.None);
        await SendPartyItemsAsync(session, CancellationToken.None);
        _ = ApplyPartyAsync(session);
    }

    async Task HandleHitAsync(WorldSession session, RpcReader args)
    {
        (double Time, List<CombatSystem.Hit> Hits) attack;
        int begin = args.Raw.Position, size = args.Left;
        try { attack = CombatSystem.ReadHits(args.Raw, size); }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            args.Raw.Position = begin; // whole message, so that the case can be repeated without the game
            var copy = new BitWriter();
            for (int i = 0; i < size; i++) copy.WriteBit(args.Raw.ReadBit());
            log($"[{session.Endpoint}] hit not understood: {ex.Message} ({size} bits) {Convert.ToHexString(copy.ToRawBytes())}");
            return;
        }
        if (attack.Hits.Count == 0)
        {
            try { if (CombatSystem.ReadKey(args.Raw, args.Left) is { } key) await ConfirmKeysAsync(session, session.ActivePawnGuid, [key]); }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException) { }
            return;
        }
        var guard = LessonGuard(session);
        var quests = QuestsInProgress();
        bool dungeon = _clone is not null || session.Abyss is not null || InLessons(session);
        float? Story(CombatSystem.Hit h) => _replicationOptions.GameData?.Balance is { } tables ? CombatSystem.StoryLoss(tables, h, session.Battle.MaxOf(h.Source), quests, dungeon) : null;
        var results = attack.Hits.Select(h => session.Battle.Apply(h, Story(h), Environment.TickCount64, guard)).OfType<CombatSystem.Result>().ToList();
        await SendOutgoingAsync(session, [new ControllerRpc(CombatSystem.HitResultFn, w =>
            CombatSystem.WriteResult(w.Raw, attack.Hits[0].Index, attack.Hits[0].Source, attack.Time, results))], CancellationToken.None);
        // The client takes health only from what it controls itself; its own characters wait for the property (F-176).
        foreach (var own in results.Where(r => r.Target.CharacterId is not null).GroupBy(r => r.Target.CharacterId!).Select(g => g.Last()))
            await SendHealthAsync(session, own.Target.CharacterId!, own.Health);
        await UnbalanceAsync(session, attack.Hits, results);
        await AddEnergyAsync(session, attack.Hits);
        await AddRingAsync(session, attack.Hits);
        await AddGaugeAsync(session, attack.Hits, results);
        await RaiseHitsAsync(session, attack.Hits, results);
        if (Stolen(session, attack.Hits) is { } steal) await StealAsync(session, steal);
        int dead = results.Count(r => r.DeadState == 2);
        if (dead == 0) return;
        // Helpers called by a boss do not count for the quest: the official one only moves when the boss falls (F-221).
        int targets = results.Count(r => r.DeadState == 2 && !r.Target.Summoned);
        log($"[{session.Endpoint}] {dead} enemies defeated{(targets < dead ? $", {dead - targets} of them helpers" : "")}");
        var fallen = results.Where(r => r.DeadState == 2 && !r.Target.Summoned)
            .Select(r => new FallenEnemy(r.Target.Guid ?? "", session.Battle.MaxOf(r.Target) ?? 0)).ToList();
        if (InLessons(session))
        {
            if (targets > 0) await DefeatedInLessonAsync(session, targets);
            return;
        }
        if (targets > 0 && _replicationOptions.GameData is { } visionData)
        {
            if (fallen.Count > 0) await ApplyAsync(session, "vision", player => VisionSystem.Defeated(visionData, player, fallen, DateTimeOffset.UtcNow, Random.Shared));
            foreach (string guid in fallen.Select(f => f.Spawner).Where(g => g.Length > 0).Distinct())
            {
                if (visionData.World.BossBoxes.TryGetValue(guid, out var box)) await LeaveBoxAsync(session, box);
                if (visionData.World.GuardedBy.TryGetValue(guid, out var chest) && session.Battle.Fallen(guid) >= chest.GuardCount) await UnlockChestAsync(session, chest);
            }
        }
        // What they leave on the ground (F-348); dungeons and the abyss pay at their end.
        if (_replicationOptions.GameData is { } lootData && _clone is null && session.Abyss is null)
            foreach (var target in results.Where(r => r.DeadState == 2 && !r.Target.Summoned).Select(r => r.Target))
            {
                var enemy = new FallenEnemy(target.Guid ?? "", session.Battle.MaxOf(target) ?? 0);
                if (_replicationOptions.GetPlayerProfile() is not { } finder || ExplorationSystem.Drop(lootData, finder, enemy, target, session.TakenStones, Random.Shared) is not { } loot) { log($"[{session.Endpoint}] enemy of {enemy.Spawner} leaves nothing"); continue; }
                log($"[{session.Endpoint}] an enemy leaves {loot.Said}");
                await SendOutgoingAsync(session, [loot.Message], CancellationToken.None);
            }
        await ApplyAsync(session, "defeat", player =>
        {
            var counted = WorldBossSystem.Defeated(_replicationOptions.GameData!, DailySystem.Defeated(_replicationOptions.GameData!, player, dead, DateTimeOffset.UtcNow), fallen);
            return (targets == 0 ? null : QuestSystem.Defeated(_replicationOptions.GameData!, counted, fallen, Random.Shared))
                ?? (ReferenceEquals(counted, player) ? null : new Outcome(counted, "daily task: enemies", []));
        });
        if (targets > 0 && _replicationOptions.GameData is { } tables) await CountCloneAsync(session, tables, targets);
        if (targets > 0 && _replicationOptions.GameData is { } abyss && session.Abyss is { } level)
            await ApplyAsync(session, "abyss", player => AbyssSystem.Defeated(abyss, player, level, targets, ServerClock, DateTimeOffset.UtcNow, Random.Shared));
    }

    /// <summary>Time for the record, which goes by the other connection, to arrive before the notice. The value is Mint's.</summary>
    const int ChestNoticeMs = 100;

    async Task UnlockChestAsync(WorldSession session, Collectible chest)
    {
        bool unlocked = false;
        await ApplyAsync(session, "chest", player =>
        {
            var outcome = ExplorationSystem.Unlock(player, chest);
            unlocked = outcome is not null;
            return outcome;
        });
        if (unlocked && chest.Cell.Length > 0) _ = NoticeAsync();
        async Task NoticeAsync()
        {
            try
            {
                await Task.Delay(ChestNoticeMs);
                await SendOutgoingAsync(session, [ExplorationSystem.UnlockNotice(chest)], CancellationToken.None);
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or ObjectDisposedException) { log($"[{session.Endpoint}] {chest.Id}: notice not sent"); }
        }
    }

    void SpendStamina(WorldSession session, float cost)
    {
        if (session.Stamina.Spend(cost, FightMs(session), (cost == StaminaSystem.DodgeCost ? DodgePart() : 1) * _replicationOptions.Meals.StaminaCost(Environment.TickCount64))) _ = RefillStaminaAsync(session);
    }
    float DodgePart() => _replicationOptions.GameData is { } data ? HomeSystem.DodgeCost(data, _replicationOptions.GetPlayerProfile()) : 1;

    /// <summary>Sends the stamina ten times a second until it is full, like the official server.</summary>
    async Task RefillStaminaAsync(WorldSession session)
    {
        try
        {
            float sent = -1;
            while (true)
            {
                session.Stamina.Refill = _replicationOptions.Meals.StaminaRefill(Environment.TickCount64);
                var (value, full) = session.Stamina.Tick(FightMs(session));
                if (value != sent)
                {
                    var o = session.Control.ReserveActorPacket();
                    await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, ActorPropertyPacket.Create(
                        session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory, PlayerStateChannel, session.NextReliableSequence(PlayerStateChannel),
                        [(StaminaSystem.CurrentHandle, w => w.WriteUInt32(BitConverter.SingleToUInt32Bits(value)))], JitterClock(), o.FrameTime), CancellationToken.None);
                    sent = value;
                }
                if (full) return;
                await Task.Delay(100);
                if (!IsConnected(session)) { session.Stamina.Stop(); return; }
            }
        }
        catch (Exception ex)
        {
            session.Stamina.Stop();
            log($"[{session.Endpoint}] stamina: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Street items around the player, renewed every 200 s as in the capture (F-193).</summary>
    async Task RefreshStreetItemsAsync(WorldSession session)
    {
        try
        {
            for (int wait = 10; ; wait = 200)
            {
                await Task.Delay(TimeSpan.FromSeconds(wait));
                if (IsGone(session)) return;
                if (session.Position is not { } at) continue;
                await ApplyAsync(session, "street items", p => WorldFlagSystem.Refresh(_replicationOptions.GameData!, p, at, DateTimeOffset.UtcNow, Random.Shared));
            }
        }
        catch (Exception ex) { log($"[{session.Endpoint}] street items: {ex.GetType().Name}: {ex.Message}"); }
    }

    Task SendHealthAsync(WorldSession session, string characterId, float health) => SendComponentValueAsync(session, characterId, HealthHandle, health);

    async Task SendComponentValueAsync(WorldSession session, string characterId, uint handle, float value)
    {
        if (session.FormationPawns.FirstOrDefault(p => p.CharacterId.Equals(characterId, StringComparison.OrdinalIgnoreCase)) is not { } pawn ||
            !session.PawnSubobjects.TryGetValue(pawn.ActorGuid, out var guids)) return;
        var o = session.Control.ReserveActorPacket();
        await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, ActorPropertyPacket.CreateSubobject(
            session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory, pawn.ChannelIndex,
            session.NextReliableSequence(pawn.ChannelIndex), guids.AbilitySystem, pawn.ActorGuid, "AbilitySystemComponent",
            [(handle, w => w.WriteUInt32(BitConverter.SingleToUInt32Bits(value)))], JitterClock(), o.FrameTime), CancellationToken.None);
    }

    /// <summary>What a quest change brings besides its messages: the lent character and the objectives that only take time.</summary>
    async Task FollowStoryAsync(WorldSession session)
    {
        if (_replicationOptions is not { GameData: { } data } || _replicationOptions.GetPlayerProfile() is not { } player) return;
        // On the way into a lesson or out of it, the team changes with the map.
        bool inside = TeachSystem.Of(player).Inside.Length > 0;
        if (inside != InLessons(session) || player.Sandbox && !inside) return;
        TrialTeam? trial, previous;
        lock (session.StoryLock) // one task sees the change, and never with an older account than another
        {
            player = _replicationOptions.GetPlayerProfile() ?? player;
            (trial, previous) = (QuestSystem.Trial(data, player), session.Trial);
            if (trial is not null) session.Meet(trial.Characters.Select(c => data.Characters.GetValueOrDefault(c.CharacterId)).OfType<CharacterConfig>());
            session.Trial = trial;
        }
        if (trial?.TrialId != previous?.TrialId)
        {
            var owned = (player.Characters ?? []).Select(c => c.CharacterId).ToHashSet();
            var before = previous?.Characters.Select(c => c.CharacterId).ToHashSet() ?? [];
            lock (session.StoryLock) foreach (var lent in trial?.Characters ?? []) session.Returned.Remove(lent.CharacterId);
            var touched = before.Union(trial?.Characters.Select(c => c.CharacterId) ?? []).ToList();
            session.Battle.Recover(touched);
            var messages = new List<Outgoing>();
            foreach (var lent in trial?.Characters ?? [])
                if (!owned.Contains(lent.CharacterId) && !before.Contains(lent.CharacterId))
                    messages.Add(new ItemNotice(ItemAdded, new PlayerCharacter(lent.CharacterId), Wrapper.Int32(LentReason)));
            // The level shown for a character of the player that is also lent changes at the start and at the end.
            foreach (string id in touched.Where(owned.Contains))
                messages.Add(new ItemNotice(ItemLevel, new PlayerCharacter(id), Wrapper.Int32(_replicationOptions.GetCharacterProgress(id).Level)));
            messages.Add(trial is null ? QuestSystem.TrialEnded() : QuestSystem.TrialNotice(trial.TrialId));
            await SendOutgoingAsync(session, messages, CancellationToken.None);
            log($"[{session.Endpoint}] story team: {(trial is null ? "own team" : string.Join(", ", trial.Characters.Select(c => c.CharacterId)))}");
            await SendPartyItemsAsync(session, CancellationToken.None);
            _ = ChangeLentTeamAsync(session, before);
        }
        await FitStoryEffectsAsync(session);
        if (player.Sandbox) return;
        ScheduleTimers(session, data, player, TimeSpan.Zero);
        if (QuestSystem.Pending(data, player, "ROLE_LEVEL").Any(p => (player.Quests!.First(q => q.QuestId == p.Quest.Id)).Progress.GetValueOrDefault(p.Objective.Id) < Math.Min(player.RoleLevel, p.Objective.Amount)))
            await ApplyAsync(session, "account level", p => QuestSystem.Report(data, p, "ROLE_LEVEL", p.RoleLevel, Random.Shared, add: false));
        // Accounts that read the chat before Mint counted these steps (F-310).
        if (QuestSystem.Pending(data, player, "CHAT_END").Any(p => p.Objective.Targets.Any(t => LikeabilitySystem.WasRead(data, player, t))))
            await ApplyAsync(session, "phone chat", p => QuestSystem.FollowChats(data, new Outcome(p, "", []), Random.Shared) is { Description.Length: > 0 } read ? read : null);
    }

    const int ItemAdded = 1, ItemLevel = 10;
    /// <summary>EHTOutputPathType of the official notices of a lent character: Add_TrialCharacter and Cost_TrialCharacter.</summary>
    const int LentReason = 68, GivenBackReason = 2037;

    async Task ChangeLentTeamAsync(WorldSession session, IReadOnlySet<string> previous)
    {
        try
        {
            await ApplyPartyAsync(session);
            await RefreshPartyStatsAsync(session, CancellationToken.None); // pawns that stay may have another level now
            var owned = (_replicationOptions.GetPlayerProfile()?.Characters ?? []).Select(c => c.CharacterId).ToHashSet();
            var returned = previous.Where(id => !session.Party.Contains(id) && !owned.Contains(id)).ToList();
            lock (session.StoryLock) session.Returned.UnionWith(returned);
            await SendOutgoingAsync(session, [.. returned.Select(id => ProgressionSystem.Removal(new PlayerCharacter(id), GivenBackReason))], CancellationToken.None);
        }
        catch (Exception ex) { log($"[{session.Endpoint}] lent team failed: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>CONVOY objectives end when the client says so (a box that the player enters, a talk that ends) or, at most, after the time in the quest table (F-334).</summary>
    void ScheduleTimers(WorldSession session, GameDataManager data, PlayerProfile player, TimeSpan extra)
    {
        foreach (var (quest, objective) in QuestSystem.Pending(data, player, "CONVOY").ToList())
        {
            string key = $"{quest.Id}/{objective.Id}";
            lock (session.Timers) if (!session.Timers.Add(key)) continue;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(objective.Seconds) + extra);
                    lock (session.Timers) session.Timers.Remove(key);
                    if (!IsConnected(session)) return;
                    await ApplyAsync(session, "timed objective", p => QuestSystem.Report(data, p, "CONVOY", objective.Amount, Random.Shared, quest.Id));
                }
                catch (Exception ex) { log($"[{session.Endpoint}] timed objective {key}: {ex.GetType().Name}: {ex.Message}"); }
            });
        }
    }

    /// <summary>False once the client has opened another connection. Sessions of the offline checks are never registered.</summary>
    /// <summary>Closed, or replaced by a newer one of the same player (which could come from another port).</summary>
    bool IsGone(WorldSession session) => !IsConnected(session) || Environment.TickCount64 - session.LastInputMs > ClientGoneMs ||
        _sessions.Values.Any(s => s.Order > session.Order);

    bool IsConnected(WorldSession session) => !_sessions.TryGetValue(session.Endpoint, out var current) || ReferenceEquals(current, session);

    async Task SendOutgoingAsync(WorldSession session, IReadOnlyList<Outgoing> messages, CancellationToken ct)
    {
        foreach (var message in messages)
        {
            if (message is LayerRpc change)
            {
                if (change.Action is QuestSystem.LayerActive or QuestSystem.LayerLoaded) session.Layers[change.Layer] = true;
                else session.Layers.TryRemove(change.Layer, out _);
            }
            if (message is StateRpc rpc)
            {
                await SendStateRpcAsync(session, rpc, ct);
            }
            else if (message is ControllerRpc controller)
            {
                var o = session.Control.ReserveActorPacket();
                var packet = ActorRpcPacket.Create(session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory,
                    3, session.NextReliableSequence(3), controller.Function, CharacterSystem.PlayerControllerFunctionCount,
                    w => controller.Args(new RpcWriter(w)), JitterClock(), o.FrameTime, firstPresenceBit: false);
                await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, packet, ct);
            }
            else if (message is StateField field)
            {
                var block = new BitWriter();
                ActorPropertyPacket.WriteActorContentBlock(block, [(field.Handle, field.Write)]);
                await SendStateBlockAsync(session, block, ct);
            }
            else if (message is ObjectRpc named)
            {
                string path = $"{named.Package}.{named.Object}";
                ulong guid = session.PlacedGuid(path);
                bool export = session.MustExport(PlayerStateChannel, guid);
                var o = session.Control.ReserveActorPacket();
                await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, ActorRpcPacket.Create(session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory, PlayerStateChannel,
                    session.NextReliableSequence(PlayerStateChannel), named.Function, CharacterSystem.PlayerStateFunctionCount, w => named.Args(new RpcWriter(w), guid), JitterClock(), o.FrameTime,
                    firstPresenceBit: false, pathExport: export ? w => WriteObjectPath(w, session, path) : null), ct);
            }
            else if (message is SceneOrder scene) await BeginSceneAsync(session, scene, ct);
            else if (message is PawnActorReply act)
            {
                if (session.FormationPawns.FirstOrDefault(p => p.ActorGuid == session.ActivePawnGuid) is not { } pawn) continue;
                ulong guid = act.Target.Guid != 0 ? act.Target.Guid : session.PlacedGuid(act.Target.Key(act.Target.Path.Count));
                bool export = act.Target.Path.Count > 0 && session.MustExport(pawn.ChannelIndex, guid);
                var o = session.Control.ReserveActorPacket();
                await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, ActorRpcPacket.Create(session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory,
                    pawn.ChannelIndex, session.NextReliableSequence(pawn.ChannelIndex), act.Function, CharacterSystem.PawnFunctionCount,
                    w => act.Args(new RpcWriter(w), guid), JitterClock(), o.FrameTime, firstPresenceBit: false,
                    pathExport: export ? w => act.Target.Export(w, session.PlacedGuid) : null), ct);
            }
            else if (message is ActorReply about)
            {
                ulong guid = about.Target.Guid != 0 ? about.Target.Guid : session.PlacedGuid(about.Target.Key(about.Target.Path.Count));
                bool export = about.Target.Path.Count > 0 && session.MustExport(about.Channel, guid);
                var o = session.Control.ReserveActorPacket();
                var packet = ActorRpcPacket.Create(session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory, about.Channel,
                    session.NextReliableSequence(about.Channel), about.Function,
                    about.Channel == 3 ? CharacterSystem.PlayerControllerFunctionCount : CharacterSystem.PlayerStateFunctionCount,
                    w => about.Args(new RpcWriter(w), guid), JitterClock(), o.FrameTime, firstPresenceBit: false,
                    pathExport: export ? w => about.Target.Export(w, session.PlacedGuid) : null);
                await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, packet, ct);
            }
            else if (message is PawnLook look)
            {
                if (session.FormationPawns.FirstOrDefault(p => p.CharacterId == look.CharacterId) is not { } pawn) continue;
                var o = session.Control.ReserveActorPacket();
                await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, ActorPropertyPacket.Create(
                    session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory, pawn.ChannelIndex,
                    session.NextReliableSequence(pawn.ChannelIndex), [(look.Handle, w => WriteFName(w, look.Appearance))], JitterClock(), o.FrameTime), ct);
            }
            else if (message is PawnDye tint)
            {
                if (session.FormationPawns.FirstOrDefault(p => p.CharacterId == tint.CharacterId) is not { } pawn) continue;
                var o = session.Control.ReserveActorPacket();
                await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, ActorPropertyPacket.Create(
                    session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory, pawn.ChannelIndex,
                    session.NextReliableSequence(pawn.ChannelIndex), [(AppearanceSystem.DyeHandle, w => w.WriteInt32(tint.Dye))], JitterClock(), o.FrameTime), ct);
            }
            else if (message is PawnDecorations dec)
            {
                if (session.FormationPawns.FirstOrDefault(p => p.CharacterId == dec.CharacterId) is not { } pawn) continue;
                var o = session.Control.ReserveActorPacket();
                await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, ActorPropertyPacket.Create(
                    session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory, pawn.ChannelIndex,
                    session.NextReliableSequence(pawn.ChannelIndex), [(AppearanceSystem.DecorationHandle, w => AppearanceSystem.WritePawnDecorations(w, dec.Decorations))], JitterClock(), o.FrameTime), ct);
            }
            else if (message is CharacterAwakenNotice changed)
            {
                uint serial = session.SerialOf(changed.CharacterId);
                if (serial == 0) continue;
                StateRpc awakenRpc = changed.Function == 238
                    ? new(238, w => w.ItemId(1u, serial).Int32(changed.Level).Name(changed.Effect).Awards([]))
                    : new(changed.Function, w => w.ItemId(1u, serial).Int32(changed.Level).Name(changed.Effect));
                await SendStateRpcAsync(session, awakenRpc, ct);
            }
            else if (message is CharacterLevelNotice raised)
            {
                uint serial = session.SerialOf(raised.CharacterId);
                if (serial == 0) continue;
                await SendStateRpcAsync(session, new(243, w => w.ItemId(1u, serial).Int32(raised.From).Int32(raised.To).Int32(raised.FromExp).Int32(0).EmptyArray()), ct);
            }
            else if (message is TransferOrder order)
                await SendTransferAsync(session, order, ct);
            else if (message is ComponentRpc component)
                await SendAchievementRpcAsync(session, component, export: false, ct);
            else if (message is PlayerComponentRpc owned)
            {
                bool export = owned.Component != PlayerComponent.Inventory && session.MustExport(PlayerStateChannel, owned.Component.Guid);
                var o = session.Control.ReserveActorPacket();
                await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, ActorRpcPacket.Create(session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory,
                    PlayerStateChannel, session.NextReliableSequence(PlayerStateChannel), owned.Function, owned.Component.FunctionCount,
                    w => owned.Args(new RpcWriter(w)), JitterClock(), o.FrameTime, subobjectGuid: owned.Component.Guid,
                    subobjectExport: export ? (owned.Component.Guid, CharacterSystem.PlayerStateGuid, owned.Component.Name) : null,
                    firstPresenceBit: false), ct);
            }
            else if (message is ItemNotice { Type: ProgressionSystem.Remove, Parameters: var why } && !(why.Length == 1 && why[0].Number >= ProgressionSystem.FirstCost))
                log($"[{session.Endpoint}] item removal failed: the client ignores reason {(why.Length > 0 ? why[0].Number : 0)}");
            else if (message is ItemNotice notice)
                await InventorySystem.SendInventoryNotifyBatchAsync(_udp!, session.Endpoint, session.Control, 3, parts => session.NextReliableSequence(3, parts),
                    CharacterSystem.InventoryComponentGuid, notice.Type, w => WriteItem(w, session, notice.Item), JitterClock, ct, notice.Parameters);
        }
    }

    async Task SendStateRpcAsync(WorldSession session, StateRpc rpc, CancellationToken ct)
    {
        await SendStateBlockAsync(session, ActorRpcPacket.Block(rpc.Function, CharacterSystem.PlayerStateFunctionCount, w => rpc.Args(new RpcWriter(w))), ct);
    }

    async Task SendStateBlockAsync(WorldSession session, BitWriter block, CancellationToken ct)
    {
        int parts = ActorRpcPacket.Parts(block), sequence = session.NextReliableSequence(PlayerStateChannel, parts);
        for (int part = 0; part < parts; part++)
        {
            var o = session.Control.ReserveActorPacket();
            var packet = ActorRpcPacket.CreatePart(session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory,
                PlayerStateChannel, (sequence + part) & 0x3FF, block, part, JitterClock(), o.FrameTime);
            await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, packet, ct);
        }
    }

    /// <summary>The order goes to the state component of the pawn that the player controls, which gets its NetGUID with the first one.</summary>
    async Task SendTransferAsync(WorldSession session, TransferOrder order, CancellationToken ct)
    {
        if (_replicationOptions is { GameData: { } doors } && _replicationOptions.GetPlayerProfile() is { } traveller && WorldBossSystem.Sent(doors, traveller, session.Visits, order.Id, DateTimeOffset.UtcNow) is { Count: > 0 } gone)
            await SendOutgoingAsync(session, gone, ct);
        bool leaving = Leaves(order);
        if (!leaving && !order.Silent)
            lock (session.HeldTransfers)
                if (session.PartyGate.CurrentCount == 0)
                {
                    session.HeldTransfers.Add(order);
                    log($"[{session.Endpoint}] transfer to {order.Id} waits for the new team");
                    return;
                }
        if (leaving && !order.Point.Level.Equals(QuestSystem.BigWorld, StringComparison.OrdinalIgnoreCase) && _replicationOptions.GameData?.World.Levels.ContainsKey(order.Point.Level) != true)
        {
            log($"[{session.Endpoint}] {order.Point.Level} is not a map of this version; the player stays"); // the city would load again (E-32)
            return;
        }
        if (!order.Silent) await SendTransferOrderAsync(session, order, ct);
        session.Transferred(leaving);
        if (_replicationOptions is not { Database: { } database, PlayerUid: { } uid }) return;
        if (!leaving)
        {
            database.SaveTransform(uid, order.Point.Transform);
            // A trip from the map ends at a teleport point, and those heal (E-144).
            if (order.LoadingType == TutorialSystem.MapTravelLoading) await RecoverPartyAsync(session);
            return;
        }
        database.SaveMap(uid, order.Point.Level.Equals(QuestSystem.BigWorld, StringComparison.OrdinalIgnoreCase) ? null : order.Point.Level, order.Point.Transform);
        log($"[{session.Endpoint}] changing map: {session.Map} -> {order.Point.Level}");
        if (_replicationOptions.ChangeMap is not { } change) return;
        // The official server gives the client about 0.15 s with the order before the change (0x45D on the gate).
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(150, ct); await change(uid, ct); }
            catch (Exception ex) { log($"[{session.Endpoint}] change of map: {ex.GetType().Name}: {ex.Message}"); }
        }, CancellationToken.None);
    }

    /// <summary>The order goes to another map: every character is made again there.</summary>
    bool Leaves(TransferOrder order) => !order.Point.Level.Equals(QuestSystem.MapOf(_replicationOptions.GetPlayerProfile()), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// After a team change. The client keeps the state of a transfer in the character that got the order; if that one is removed
    /// before it arrives, the new one never gets its controls back (E-61). Another change that has begun meanwhile sends them.
    /// </summary>
    async Task SendHeldTransfersAsync(WorldSession session, CancellationToken ct)
    {
        List<TransferOrder> held;
        lock (session.HeldTransfers) { held = [.. session.HeldTransfers]; session.HeldTransfers.Clear(); }
        foreach (var order in held)
        {
            try { await SendTransferAsync(session, order, ct); }
            catch (Exception ex) { log($"[{session.Endpoint}] transfer to {order.Id} failed: {ex.GetType().Name}: {ex.Message}"); }
        }
    }

    async Task SendTransferOrderAsync(WorldSession session, TransferOrder order, CancellationToken ct)
    {
        if (session.FormationPawns.FirstOrDefault(p => p.ActorGuid == session.ActivePawnGuid) is not { } pawn)
        {
            log($"[{session.Endpoint}] transfer to {order.Id} not sent: no character in control");
            return;
        }
        await SendStateAsync(session, pawn, w => TutorialSystem.WriteOrder(w, order, (float)FightClock(session)), ct);
        log($"[{session.Endpoint}] sent to {order.Id} ({order.Point.Transform.Split('|')[0]})");
    }

    /// <summary>The client has asked to open a chest (170) or a safe (130): nobody has to do it for it.</summary>
    static void EndScenes(WorldSession session, RpcReader args)
    {
        int start = args.Raw.Position;
        try
        {
            args.HottaText(out int type, 15);
            if (type == ExplorationSystem.OpenChestType && args.Actor() is var actor) session.Scenes.TryRemove(actor, out _);
            else if (type == WorldFlagSystem.OpenSafeType) foreach (string safe in session.Scenes.Keys.Where(k => k.StartsWith("BP_WorldSafeBox_", StringComparison.OrdinalIgnoreCase))) session.Scenes.TryRemove(safe, out _);
        }
        catch (InvalidDataException) { }
        args.Raw.Position = start;
    }

    /// <summary>Scene of a chest. If the client never asks to open it, it opens anyway: a chest must not stay shut.</summary>
    async Task BeginSceneAsync(WorldSession session, SceneOrder scene, CancellationToken ct)
    {
        if (session.FormationPawns.FirstOrDefault(p => p.ActorGuid == session.ActivePawnGuid) is { } pawn)
            await SendStateAsync(session, pawn, w => ExplorationSystem.WriteScene(w, scene.Seconds, (float)FightClock(session)), ct);
        var entry = new WorldSession.Scene(Environment.TickCount64, scene.Seconds);
        session.Scenes[scene.Actor] = entry;
        _ = EndSceneAsync(session, scene, entry);
    }

    async Task EndSceneAsync(WorldSession session, SceneOrder scene, WorldSession.Scene entry)
    {
        try
        {
            await Task.Delay((int)(scene.Seconds * 1000) + SceneMarginMs);
            if (!session.Scenes.TryRemove(new KeyValuePair<string, WorldSession.Scene>(scene.Actor, entry)) || !IsConnected(session)) return;
            await ApplyAsync(session, "end of a scene", scene.Finish);
        }
        catch (Exception ex) { log($"[{session.Endpoint}] scene of {scene.Actor} failed: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>How long the server waits for the request after the scene (shorter in the checks).</summary>
    internal int SceneMarginMs { get; set; } = 2500;

    async Task SendStateAsync(WorldSession session, FormationPawnEntry pawn, Action<BitWriter> write, CancellationToken ct)
    {
        bool known = session.StateComponents.TryGetValue(pawn.ActorGuid, out ulong component);
        if (!known) session.StateComponents[pawn.ActorGuid] = component = session.AllocateDynamicGuid();
        var o = session.Control.ReserveActorPacket();
        var packet = ActorRpcPacket.Create(session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory,
            pawn.ChannelIndex, session.NextReliableSequence(pawn.ChannelIndex), TutorialSystem.EnterStateToClientFn, TutorialSystem.StateFunctionCount,
            write, JitterClock(), o.FrameTime, subobjectGuid: component,
            subobjectExport: known ? null : (component, pawn.ActorGuid, TutorialSystem.StateComponentName), firstPresenceBit: false);
        await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, packet, ct);
    }

    /// <summary>The component gets its NetGUID with the first message (an empty popup): without it the client cannot claim.</summary>
    async Task SendAchievementRpcAsync(WorldSession session, ComponentRpc rpc, bool export, CancellationToken ct)
    {
        var o = session.Control.ReserveActorPacket();
        var packet = ActorRpcPacket.Create(session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory,
            PlayerStateChannel, session.NextReliableSequence(PlayerStateChannel), rpc.Function, AchievementSystem.FunctionCount,
            w => rpc.Args(new RpcWriter(w)), JitterClock(), o.FrameTime, subobjectGuid: CharacterSystem.AchievementComponentGuid,
            subobjectExport: export ? (CharacterSystem.AchievementComponentGuid, CharacterSystem.PlayerStateGuid, "AchievementComponent") : null,
            firstPresenceBit: false);
        await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, packet, ct);
    }

    /// <summary>Clocks of the player: how long is left for the daily tasks and the rest (F-356).</summary>
    async Task SendClocksAsync(WorldSession session, CancellationToken ct)
    {
        var now = DateTime.UtcNow + ServerTime.Offset(DateTime.UtcNow);
        var o = session.Control.ReserveActorPacket();
        await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, ActorPropertyPacket.CreateSubobject(session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory,
            PlayerStateChannel, session.NextReliableSequence(PlayerStateChannel), ClockSystem.Component, CharacterSystem.PlayerStateGuid, ClockSystem.Name,
            [(ClockSystem.Handle, w => ClockSystem.Write(w, now))], JitterClock(), o.FrameTime), ct);
    }

    /// <summary>Gives the next moments each time that one of the clocks ends, while the player is in this map.</summary>
    async Task KeepClocksAsync(WorldSession session, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                var now = DateTime.UtcNow + ServerTime.Offset(DateTime.UtcNow);
                await Task.Delay(ClockSystem.At(now).Min(c => c.Next) - now + TimeSpan.FromSeconds(1), ct);
                if (IsGone(session)) return;
                await SendClocksAsync(session, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException) { log($"[{session.Endpoint}] clocks: {ex.Message}"); }
    }

    /// <summary>What follows entering: quests that the account can start now. Those in progress were told before (F-217).</summary>
    async Task SendQuestsAsync(WorldSession session, CancellationToken ct)
    {
        if (_replicationOptions is not { GameData: { } data, Database: { } database, PlayerUid: { } uid } ||
            _replicationOptions.GetPlayerProfile() is not { } entering) return;
        await SendOutgoingAsync(session, [NoticeSystem.Beside()], ct);
        await SendClocksAsync(session, ct);
        _ = KeepClocksAsync(session, ct);
        await SendOutgoingAsync(session, ProfileSystem.Login(data, entering), ct);
        await SendOutgoingAsync(session, CosmeticSystem.Login(data, entering), ct);
        await SendOutgoingAsync(session, GachaSystem.Login(data, entering), ct);
        await SendOutgoingAsync(session, OpActivitySystem.Login(data, entering, DateTimeOffset.UtcNow), ct);
        await SendOutgoingAsync(session, HomeSystem.Refresh(data, entering, DateTimeOffset.UtcNow).Messages, ct);
        await SendOutgoingAsync(session, [LikeabilitySystem.Login(data, entering)], ct);
        if (VehicleSystem.Owned(data, entering).Count > 0) await SendOutgoingAsync(session, [VehicleSystem.List(data, entering)], ct);
        await SendOutgoingAsync(session, [QuickBarSystem.Bar(entering)], ct);
        await SendOutgoingAsync(session, ModuleSystem.Login(entering), ct);
        bool inside = InClone(session, entering);
        if (!inside)
        {
            if (_clone is { Clone.Kind: "AdvVision", Step: not CloneSystem.Step.Won } left)
                entering = database.Update(uid, p => VisionSystem.Abandon(data, p, left.Clone.Id, left.Node.Level, DateTimeOffset.UtcNow));
            if (CloneSystem.Of(entering).Inside.Length > 0)
                entering = database.Update(uid, p => p with { Events = EventSystem.Of(p) with { Clones = CloneSystem.Of(p) with { Inside = "" } } });
            _clone = null;
        }
        await SendOutgoingAsync(session, CloneSystem.Login(entering, _clone, DateTimeOffset.UtcNow), ct);
        if (inside) _ = StandInsideAsync(session, data, _clone!, null);
        await SendOutgoingAsync(session, AbyssSystem.Login(data, entering, DateTimeOffset.UtcNow), ct);
        bool taught = InLesson(session, entering);
        if (!taught) _lesson = null;
        await SendOutgoingAsync(session, TeachSystem.Login(entering, _lesson), ct);
        if (taught) _ = StandInLessonAsync(session, data, _lesson!, null);
        if (entering.Sandbox) return;
        var messages = new List<Outgoing>();
        database.Update(uid, player =>
        {
            var updated = QuestSystem.StartPending(data, player, messages);
            if (messages.Count == 0 || updated.Quests?.Count == player.Quests?.Count) updated = player;
            // What a quest asks for may be in the bag since before (E-67).
            if (QuestSystem.FollowItems(data, updated, new Outcome(updated, "", []), Random.Shared).Messages.Count == 0) return updated;
            var step = AccountSystem.AfterChange(data, updated, new Outcome(updated, "", []), Random.Shared);
            log($"[{session.Endpoint}] items of a quest already in the bag: {step.Description}");
            messages.AddRange(step.Messages);
            return step.Player!;
        });
        if (_replicationOptions.GetPlayerProfile() is { } placed) messages.AddRange(SceneSystem.Login(data, placed, DateTimeOffset.UtcNow));
        if (_replicationOptions.GetPlayerProfile() is { TutorialSkipped: false } story)
        {
            messages.InsertRange(0, QuestSystem.Layers(data, story));
            if (!taught && !session.LoanTold && session.Trial is { } lent) messages.Add(QuestSystem.TrialNotice(lent.TrialId));
        }
        await SendAchievementRpcAsync(session, new ComponentRpc(AchievementSystem.PopupFn, w => w.EmptyArray()), export: true, ct);
        var now = DateTimeOffset.UtcNow;
        database.Update(uid, player => EventSystem.SignToday(data, MailSystem.Deliver(data, player, now), now));
        messages.AddRange(EventSystem.Login(data, _replicationOptions.GetPlayerProfile()!, now));
        messages.AddRange(TycoonSystem.Login(data, _replicationOptions.GetPlayerProfile()!, now));
        var today = DailySystem.Today(_replicationOptions.GetPlayerProfile()!, now);
        messages.Add(DailySystem.Activation(0, today.Activation));
        messages.Add(DailySystem.Record(today.Rewards));
        await SendOutgoingAsync(session, messages, ct);
        if (_replicationOptions.AccountChanged is { } changed) await changed(uid, ct);
        ScheduleTimers(session, data, _replicationOptions.GetPlayerProfile()!, TimeSpan.FromSeconds(10)); // the map may still be loading
        log($"[{session.Endpoint}] {_replicationOptions.GetPlayerProfile()?.Quests?.Count ?? 0} quests in progress sent");
        if (QuestSystem.Astray(data, _replicationOptions.GetPlayerProfile()!) is not null) _ = ReturnToQuestAsync(session, data);
    }

    /// <summary>To the place where the quest in progress begins, once the client is in the map.</summary>
    async Task ReturnToQuestAsync(WorldSession session, GameDataManager data)
    {
        try
        {
            for (int i = 0; i < 75 && session.Arrivals == 0; i++) await Task.Delay(200);
            await Task.Delay(3000);
            if (IsConnected(session))
                await ApplyAsync(session, "quest", player => QuestSystem.Astray(data, player) is { } order ? new Outcome(player, "to the place where the quest begins", [order]) : null);
        }
        catch (Exception ex) { log($"[{session.Endpoint}] place of the quest: {ex.GetType().Name}: {ex.Message}"); }
    }

    void WriteItem(BitWriter w, WorldSession session, object? item)
    {
        w.WriteUInt16((ushort)(item is null ? 0 : 1));
        switch (item)
        {
            case PlayerItem stack: InventorySystem.WriteStackItemNetInfo(w, stack); break;
            case CoolingItem cooling: InventorySystem.WriteStackItemNetInfo(w, cooling.Item, cooling.ReadyAt); break;
            case PlayerFork fork:
                InventorySystem.WriteForkItemNetInfo(w, fork, fork.CharacterId is { } owner ? session.SerialOf(owner) : 0, DateTime.UtcNow.Ticks);
                break;
            case PlayerModule module:
                ModuleSystem.WriteItem(w, module, module.CharacterId is { } bearer ? session.SerialOf(bearer) : 0);
                break;
            case PlayerCharacter or BoardedCharacter:
                var (c, grid) = item is BoardedCharacter boarded ? (boarded.Character, boarded.Grid) : ((PlayerCharacter)item, null);
                var progress = _replicationOptions.GetCharacterProgress(c.CharacterId);
                InventorySystem.WriteCharacterItemNetInfo(w, c.CharacterId, 1u, session.SerialOf(c.CharacterId), DateTime.UtcNow.Ticks,
                    session.FormationPawns.Any(p => p.CharacterId == c.CharacterId),
                    _replicationOptions.GameData?.CharacterAbilities.GetValueOrDefault(c.CharacterId) ?? [],
                    grid is null ? progress : progress with { Grid = grid });
                break;
        }
    }

    /// <summary>Level, attributes and Fork of the party pawns after an upgrade.</summary>
    async Task RefreshPartyStatsAsync(WorldSession session, CancellationToken ct)
    {
        foreach (var pawn in session.FormationPawns)
        {
            if (!session.PawnSubobjects.TryGetValue(pawn.ActorGuid, out var guids)) continue;
            var progress = _replicationOptions.GetCharacterProgress(pawn.CharacterId);
            var stats = _replicationOptions.GetCharacterStats(pawn.CharacterId);
            string forkId = _replicationOptions.GetFork(pawn.CharacterId)?.ForkId ?? InventorySystem.DefaultForkId;

            var o = session.Control.ReserveActorPacket();
            await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, ActorPropertyPacket.Create(
                session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory, pawn.ChannelIndex,
                session.NextReliableSequence(pawn.ChannelIndex),
                [(53u, w => w.WriteInt32(progress.Level)), (103u, w => WriteFName(w, forkId))], JitterClock(), o.FrameTime), ct);

            foreach (var (guid, name, fields) in new (ulong, string, IReadOnlyList<(uint, Action<BitWriter>)>)[]
            {
                (guids.Attributes, "AttributeSet", AttributeFields(stats, all: true)),
                (guids.CharacterAttributes, "HTCharacterAttributeSet", ForkFields(progress.ForkSerial ?? 0)),
                (guids.AbilitySystem, "AbilitySystemComponent", [.. PanelFields(stats, session.Battle.HealthOf(pawn.CharacterId, stats.Hp), session.Energy.Of(pawn.CharacterId, stats.ChargeMax)), .. RingField(session, pawn.CharacterId)]),
            })
            {
                o = session.Control.ReserveActorPacket();
                await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, ActorPropertyPacket.CreateSubobject(
                    session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory, pawn.ChannelIndex,
                    session.NextReliableSequence(pawn.ChannelIndex), guid, pawn.ActorGuid, name, fields, JitterClock(), o.FrameTime), ct);
            }
        }
    }
}
