using System.Globalization;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.Systems;
using Mint.Protocol.World;

namespace Mint.GameServer.World;

public sealed record WorldReplicationOptions
{
    public string PlayerBlueprint { get; init; } = "/Game/Blueprints/Character/Player/Player_075_Oneiroi.Player_075_Oneiroi_C";
    public string PlayerName { get; init; } = "Mint";
    public string SpawnTransform { get; init; } = "-94186.600000,164739.610000,4185.551300|0.000000,-45.000000,0.000000|1.000000,1.000000,1.000000";
    public GameDataManager? GameData { get; init; }
    long _playerRoleId;

    public ulong PlayerRoleId => unchecked((ulong)System.Threading.Interlocked.Read(ref _playerRoleId));

    public void SetPlayerRoleId(ulong roleId)
    {
        if (roleId == 0 || roleId > long.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(roleId), "Player role ID must be a nonzero signed 64-bit value.");
        System.Threading.Interlocked.Exchange(ref _playerRoleId, (long)roleId);
    }

    /// <summary>Persistent store; when set, roster/formation come from the logged-in player's row.</summary>
    public PlayerDatabase? Database { get; set; }
    volatile string? _playerUid;
    public string? PlayerUid => _playerUid;
    /// <summary>Told after the account changed in the world, so the gate can update the client's records.</summary>
    public Func<string, CancellationToken, Task>? AccountChanged { get; set; }
    public Func<string, CancellationToken, Task>? MenusOpened { get; set; }
    /// <summary>Asks the gate to take the client to the map saved in the account.</summary>
    public Func<string, CancellationToken, Task>? ChangeMap { get; set; }
    /// <summary>Level where the player is, and its package.</summary>
    public string EntryMap => QuestSystem.MapOf(GetPlayerProfile()) is var map && (map == QuestSystem.BigWorld || GameData?.World.Levels.ContainsKey(map) == true) ? map : QuestSystem.BigWorld;
    public LevelInfo EntryLevel => GameData?.World.Levels.GetValueOrDefault(EntryMap) ?? new LevelInfo(ActorSpawnPacket.WelcomeMapPath, true);
    public void SetPlayerUid(string uid) => _playerUid = uid;

    IReadOnlyList<CharacterConfig> GetDefaultCharacters() =>
        GameData is { PlayableCharacters.Count: > 0 } gd
            ? gd.PlayableCharacters
            : [new CharacterConfig("1075", "Oneiroi", PlayerBlueprint)];

    /// <summary>Persisted player row (roster seeded on first use), or null without a database/login.</summary>
    public PlayerProfile? GetPlayerProfile()
    {
        if (Database is null || PlayerUid is not { } uid) return null;
        var defaults = GetDefaultCharacters().Select(c => c.CharacterId).ToList();
        return Database.EnsureRoster(uid, defaults, sandboxForkId: InventorySystem.DefaultForkId);
    }

    /// <summary>
    /// Owned characters: the one that was being played, the others of the saved formation in party order, then the rest.
    /// The first one is the pawn the player controls on entering (E-20).
    /// Callers treat the first four entries as the party.
    /// </summary>
    public IReadOnlyList<CharacterConfig> GetOwnedCharacters()
    {
        var defaults = GetDefaultCharacters();
        if (GetPlayerProfile() is not { } profile) return defaults;
        var byId = defaults.ToDictionary(c => c.CharacterId, StringComparer.Ordinal);
        if (GameData is not null)
            foreach (var (id, cfg) in GameData.Characters) byId.TryAdd(id, cfg);
        IReadOnlyList<string> formation = profile.Formation ?? [];
        if (GetTrial() is { } trial) formation = trial.Party(formation);
        if (profile.ActiveCharacterId is { } played && formation.Contains(played)) formation = [played, .. formation.Where(id => id != played)];
        var ordered = formation
            .Concat((profile.Characters ?? []).Select(c => c.CharacterId).Where(id => !formation.Contains(id)))
            .Where(byId.ContainsKey).Select(id => byId[id]).ToList();
        return ordered.Count > 0 ? ordered : defaults;
    }

    /// <summary>Team lent by the story quest in progress. It is not part of the account.</summary>
    public TrialTeam? GetTrial() => GameData is not null && GetPlayerProfile() is { } player ? QuestSystem.Trial(GameData, player) : null;

    /// <summary>Place where the player enters, at the height of the feet.</summary>
    string EntryTransform => QuestSystem.Entry(GameData, GetPlayerProfile(), SpawnTransform);
    public ActorSpawnTransform EntryPlace => ParseTransform(EntryTransform);
    /// <summary>The official server opens the pawns 82.17 above the place it saved (F-204).</summary>
    internal ActorSpawnTransform PawnPlace => EntryPlace is var at ? at with { Z = at.Z + 82.17 } : at;

    /// <summary>Lent and not of the player. One that is also theirs shares its item here, so it is only marked in a map of its own, where the inventory is written again on the way out.</summary>
    internal bool IsTemporary(string characterId) => GetTrial()?.Of(characterId) is not null && GetPlayerProfile() is { } player
        && (player.Characters?.All(c => c.CharacterId != characterId) != false || CloneSystem.InHouse(player) || TeachSystem.Of(player).Inside.Length > 0);

    PlayerCharacter? Progression(string characterId) =>
        // A lent character has its own level, even if the player also owns that one.
        GetTrial()?.Of(characterId) is { } lent
            ? new PlayerCharacter(characterId, lent.Level, BreakthroughLevel: lent.Breakthrough, AwakenLevel: lent.Awaken,
                Abilities: lent.Skills?.Where(a => GameData!.Progression.Abilities.ContainsKey((characterId, a.Key)) || GameData.CharacterAbilities.GetValueOrDefault(characterId)?.Any(s => s.SkillId.Equals(a.Key, StringComparison.OrdinalIgnoreCase)) == true)
                    .ToDictionary(StringComparer.OrdinalIgnoreCase))
            : GetPlayerProfile()?.Characters?.FirstOrDefault(c => c.CharacterId == characterId);

    /// <summary>Saved teams of the logged-in player; without a database, the default party as the only team.</summary>
    internal FormationSystem.State GetFormations()
    {
        if (GetPlayerProfile() is { Formations: { Count: > 0 } saved } profile)
            return new FormationSystem.State(saved, profile.ActiveFormation);
        return new FormationSystem.State(
            [new PlayerFormation("", GetPlayerProfile()?.Formation is { Count: > 0 } team ? team : GetOwnedCharacters().Take(PlayerDatabase.MaxFormationSize).Select(c => c.CharacterId).ToList())], 0);
    }

    /// <summary>Stores the teams. Returns false (and keeps the previous ones) if the database rejects them.</summary>
    internal bool SaveFormations(FormationSystem.State state)
    {
        if (Database is null || PlayerUid is not { } uid) return true;
        try { Database.SetFormations(uid, state.Formations, state.Active); return true; }
        catch (ArgumentException) { return false; }
    }

    /// <summary>Saved progression of one owned character (level 60 when there is no player row).</summary>
    /// <summary>Level of one ability of a character, own or lent.</summary>
    public int GetCharacterAbilityLevel(string characterId, string abilityId) => Progression(characterId)?.AbilityLevel(abilityId) ?? 1;

    internal InventorySystem.CharacterProgress GetCharacterProgress(string characterId)
    {
        var saved = Progression(characterId);
        var progress = saved is null
            ? InventorySystem.CharacterProgress.Default
            : InventorySystem.CharacterProgress.From(saved, GetFork(characterId)?.Serial ?? 0, 0);
        var fitted = GetTrial()?.Of(characterId) is null ? ModuleSystem.Fitted(GetPlayerProfile(), characterId) : [];
        return progress with
        {
            HpMax = GetCharacterStats(characterId).Hp,
            Lent = IsTemporary(characterId),
            Dye = AppearanceSystem.DyeOf(GetPlayerProfile()?.Events, characterId, progress.Outfit),
            Grid = GameData is null ? null : ModuleSystem.Grid(GameData.Equipment, characterId, fitted),
            Decorations = GetPlayerProfile()?.Events?.Decorations?.Where(d => d.CharacterId == characterId).ToList(),
        };
    }

    /// <summary>Weapon carried by a character. A lent one brings its own, without a place in the bag (serial 0).</summary>
    public PlayerFork? GetFork(string characterId) =>
        GetTrial()?.Of(characterId) is { } lent ? Gear(lent).Fork : GetPlayerProfile()?.Forks?.FirstOrDefault(f => f.CharacterId == characterId);

    TrialGear Gear(TrialCharacter lent) => GameData?.Equipment.Trial(lent.CharacterId, lent.Fork, lent.Board, lent.Core) ?? TrialGear.Empty;

    /// <summary>What the team has eaten.</summary>
    internal Meals Meals { get; } = new();

    /// <summary>Effects that the character is born with: awakenings, passives, weapon and modules (F-368).</summary>
    internal IReadOnlyList<CharacterKits.Effect> GetBornEffects(string characterId)
    {
        if (GameData is not { } data || Progression(characterId) is not { } saved) return [];
        var progress = InventorySystem.CharacterProgress.From(saved, 0, 0);
        var fork = GetFork(characterId);
        string? pack = fork is not null && data.Progression.Forks.TryGetValue(fork.ForkId, out var info) ? $"{info.StarPack}_{fork.Star}" : null;
        var (suit, pieces) = AttributeSystem.Suit(data, GetTrial()?.Of(characterId) is { } lent ? Gear(lent).Modules : ModuleSystem.Fitted(GetPlayerProfile(), characterId));
        return data.Kits.Born(characterId, progress.Effects.Where(e => e.Unlocked && e.Id != "None").Select(e => e.Id[^1] - '0'), saved.AwakenLevel,
            (saved.Abilities ?? []).Where(a => a.Value > 0 && PlayerCharacter.IsPassiveAbility(a.Key)).Select(a => a.Key).Order(StringComparer.OrdinalIgnoreCase), pack, suit, pieces);
    }

    /// <summary>The totals also count what those effects change; the attributes do not, as in the official server (F-368).</summary>
    public CharacterStats GetCharacterStats(string characterId)
    {
        var stats = GetOwnStats(characterId);
        if (GameData is null) return stats;
        var added = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        int star = GetFork(characterId)?.Star ?? 1;
        foreach (var mod in GetBornEffects(characterId).SelectMany(e => e.Mods).Where(m => m.By is null && m.Of is null))
            added[mod.Attribute] = added.GetValueOrDefault(mod.Attribute) + (mod.Curve is { } curve && mod.Value == 0 ? curve[Math.Clamp(star, 1, curve.Count) - 1] : mod.Value);
        float Get(string name) => added.GetValueOrDefault(name);
        return stats with
        {
            Hp = stats.Hp + stats.BaseHp * Get("HPMaxUp") + Get("HPMaxAdd"),
            Atk = stats.Atk + stats.BaseAtk * Get("AtkUp") + Get("AtkAdd"),
            Def = stats.Def + stats.BaseDef * Get("DefUp") + Get("DefAdd"),
        };
    }

    /// <summary>Attributes at the saved level and breakthrough, with weapon and modules (E-25).</summary>
    CharacterStats GetOwnStats(string characterId)
    {
        var saved = Progression(characterId);
        return GameData?.GetCharacterStats(characterId, saved?.Level ?? 60, saved?.BreakthroughLevel ?? 6) is { } own
            ? Meals.Fit(AttributeSystem.Total(GameData, characterId, own, GetFork(characterId),
                GetTrial()?.Of(characterId) is { } lent ? Gear(lent).Modules : ModuleSystem.Fitted(GetPlayerProfile(), characterId), [.. HomeSystem.Attributes(GameData, GetPlayerProfile()), .. TycoonSystem.Attributes(GameData, GetPlayerProfile())]), Environment.TickCount64)
            : new CharacterStats(5900f, 251f, 354f, 100f); // character without rows in the game data
    }

    /// <summary>Menus and features open for the player: all of them in a sandbox account.</summary>
    public IReadOnlyList<string> GetUnlockedFunctions() =>
        GameData is null ? [] : GetPlayerProfile() is { Sandbox: false } player
            ? FunctionUnlockSystem.UnlockedFunctions(GameData, player) : GameData.FunctionUnlockIds;

    public IReadOnlyList<string> GetSubmittedQuests() => GetFinishedQuests().Quests;

    /// <summary>The names of the finished quests and, only if they are too many for one list, how far each line of chapters is done.</summary>
    public (IReadOnlyList<string> Quests, IReadOnlyList<(int Index, float Progress)> Lines) GetFinishedQuests()
    {
        if (GameData is null) return ([], []);
        if (GetPlayerProfile() is not { Sandbox: false } player) return (GameData.PrologueSubmittedQuests, []);
        // The client looks for a finished quest by name in this list, and the map uses it to place characters: whoever
        // the player talks to in q110001_0 only appears if q100007 is in it (F-173). All of them go, in as many bunches as
        // needed: the towers, for example, ask for q110042 before they show their button (F-353).
        List<string> all = [.. FunctionUnlockSystem.SkippedPrologueQuests(GameData).Where(id => QuestSystem.IsDone(player, id))
            .Concat(Enumerable.Reverse(player.CompletedQuests ?? [])).Distinct(StringComparer.OrdinalIgnoreCase)];
        if (all.Count <= MaxSubmittedQuests) return (all, []);
        var (lines, covered) = QuestSnapshot.Chapters(GameData, all.ToHashSet(StringComparer.OrdinalIgnoreCase));
        return ([.. all.Where(q => !covered.Contains(q)).Take(MaxSubmittedQuests)], lines);
    }

    /// <summary>The engine rejects longer arrays (net.MaxRepArraySize).</summary>
    public const int MaxSubmittedQuests = 2048;

    /// <summary>Records the controlled character after a successful switch.</summary>
    public void SaveActiveCharacter(string characterId)
    {
        if (Database is null || PlayerUid is not { } uid) return;
        try { Database.SetActiveCharacter(uid, characterId); } catch (ArgumentException) { }
    }

    public IReadOnlyList<ActorSpawnDefinition> CreateInitialActors()
    {
        // The controlled pawn is the first formation member (the saved party leader).
        var leader = Database is not null ? GetOwnedCharacters().FirstOrDefault() : null;
        var (playerClassPath, playerDefaultPath) = ParseBlueprint(leader?.BlueprintPath ?? PlayerBlueprint);
        var transform = PawnPlace;
        string map = EntryLevel.Package;

        return
        [
            new(3, 118, 2, 101, 103, 105,
                "/Game/Blueprints/Share/Character/Player/BP_PlayerControllerBase.BP_PlayerControllerBase_C",
                "/Game/Blueprints/Share/Character/Player/BP_PlayerControllerBase.Default__BP_PlayerControllerBase_C",
                map),
            new(4, 118, 4, 107, 109, 105,
                "/Game/Blueprints/Share/Character/Player/BP_PlayerStateBase.BP_PlayerStateBase_C",
                "/Game/Blueprints/Share/Character/Player/BP_PlayerStateBase.Default__BP_PlayerStateBase_C",
                map),
            new(5, 118, 6, 111, 113, 105, playerClassPath, playerDefaultPath, map, transform),
            new(6, 118, 8, 115, 117, 105,
                "/Game/Blueprints/GameMode/BP_GameStateBase.BP_GameStateBase_C",
                "/Game/Blueprints/GameMode/BP_GameStateBase.Default__BP_GameStateBase_C",
                map),
        ];
    }

    /// <summary>Creates bench party member pawn definitions (ch8..ch10) for a 4-character formation.</summary>
    public IReadOnlyList<(ActorSpawnDefinition Actor, string CharacterId, uint Serial)> CreateBenchFormationActors(int baseReliable)
    {
        var owned = GetOwnedCharacters();
        var transform = PawnPlace;
        string map = EntryLevel.Package;
        var result = new List<(ActorSpawnDefinition, string, uint)>();
        var formations = GetFormations();
        IReadOnlyList<string> own = formations.Formations[formations.Active].Characters;
        int count = Math.Min(owned.Count, (GetTrial()?.Party(own) ?? own).Count);
        count = Math.Min(count, PlayerDatabase.MaxFormationSize);
        for (int i = 1; i < count; i++)
        {
            var (cls, def) = ParseBlueprint(owned[i].BlueprintPath);
            int channel = 7 + i; // ch8, ch9, ch10
            ulong actorGuid = (ulong)(10 + i * 2); // 12, 14, 16
            ulong classGuid = (ulong)(127 + i * 4); // 131, 135, 139
            ulong archGuid = classGuid + 2; // 133, 137, 141
            var actor = new ActorSpawnDefinition(channel, baseReliable, actorGuid, classGuid, archGuid, 105, cls, def, map, transform);
            result.Add((actor, owned[i].CharacterId, (uint)(i + 1)));
        }
        return result;
    }

    /// <summary>A party member pawn spawned after login, with NetGUIDs allocated by the session.</summary>
    public ActorSpawnDefinition CreatePartyActor(CharacterConfig character, int channel, int reliableSequence,
        ulong actorGuid, ulong classGuid, ulong archetypeGuid)
    {
        var (cls, def) = ParseBlueprint(character.BlueprintPath);
        return new ActorSpawnDefinition(channel, reliableSequence, actorGuid, classGuid, archetypeGuid, 105, cls, def,
            EntryLevel.Package, PawnPlace);
    }

    static (string ClassPath, string DefaultObjectPath) ParseBlueprint(string blueprint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(blueprint);
        int separator = blueprint.LastIndexOf('.');
        if (separator <= 0 || separator == blueprint.Length - 1)
            throw new InvalidDataException("PlayerBlueprint must have the form /Game/Package.Asset_Class");
        string package = blueprint[..separator];
        string className = blueprint[(separator + 1)..];
        return (blueprint, $"{package}.Default__{className}");
    }

    internal static ActorSpawnTransform ParseTransform(string value)
    {
        var groups = value.Split('|');
        if (groups.Length != 3) throw new InvalidDataException("SpawnTransform must contain position|rotation|scale");
        var position = ParseGroup(groups[0], "position");
        var rotation = ParseGroup(groups[1], "rotation");
        var scale = ParseGroup(groups[2], "scale");
        return new ActorSpawnTransform(position[0], position[1], position[2], rotation[0], rotation[1], rotation[2],
            scale[0], scale[1], scale[2]);
    }

    static double[] ParseGroup(string group, string name)
    {
        var values = group.Split(',');
        if (values.Length != 3 || values.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException($"SpawnTransform {name} must contain three values");
        return values.Select(value => double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture)).ToArray();
    }
}
