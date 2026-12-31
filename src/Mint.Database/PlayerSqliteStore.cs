using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Mint.Database;

/// <summary>
/// SQLite persistence for one game mode. Each aggregate is stored in normalized tables and every
/// write of a player is one transaction. The old JSON store is only read during the first migration.
/// </summary>
internal sealed class PlayerSqliteStore(string path)
{
    private const int SupportedSchemaVersion = 1;
    private readonly string _path = path;

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS meta (
            key TEXT NOT NULL PRIMARY KEY,
            value TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS players (
            uid TEXT NOT NULL PRIMARY KEY,
            account_order INTEGER NOT NULL UNIQUE,
            entity_id INTEGER NOT NULL UNIQUE,
            obj_id INTEGER NOT NULL,
            transform TEXT NOT NULL,
            blueprint TEXT NOT NULL,
            tutorial_skipped INTEGER NOT NULL CHECK (tutorial_skipped IN (0, 1)),
            role_level INTEGER NOT NULL,
            role_exp INTEGER NOT NULL,
            active_character_id TEXT NULL,
            active_formation INTEGER NOT NULL,
            sandbox INTEGER NOT NULL CHECK (sandbox IN (0, 1)),
            next_item_serial INTEGER NOT NULL,
            sex INTEGER NULL,
            name TEXT NULL,
            avatar TEXT NULL,
            tracked_quest TEXT NULL
        );
        CREATE TABLE IF NOT EXISTS teleports (
            uid TEXT NOT NULL,
            point_id TEXT NOT NULL,
            ordinal INTEGER NOT NULL,
            unlocked INTEGER NOT NULL,
            PRIMARY KEY (uid, point_id),
            FOREIGN KEY (uid) REFERENCES players(uid) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS characters (
            uid TEXT NOT NULL,
            character_id TEXT NOT NULL,
            ordinal INTEGER NOT NULL,
            level INTEGER NOT NULL,
            exp INTEGER NOT NULL,
            breakthrough_level INTEGER NOT NULL,
            awaken_level INTEGER NOT NULL,
            obtained_unix_seconds INTEGER NOT NULL,
            skill_level INTEGER NOT NULL,
            PRIMARY KEY (uid, character_id),
            FOREIGN KEY (uid) REFERENCES players(uid) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS character_appearance (
            uid TEXT NOT NULL,
            character_id TEXT NOT NULL,
            outfit TEXT NULL,
            glide TEXT NULL,
            PRIMARY KEY (uid, character_id),
            FOREIGN KEY (uid, character_id) REFERENCES characters(uid, character_id) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS character_energy (
            uid TEXT NOT NULL,
            character_id TEXT NOT NULL,
            energy REAL NOT NULL,
            PRIMARY KEY (uid, character_id),
            FOREIGN KEY (uid, character_id) REFERENCES characters(uid, character_id) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS character_awaken_effects (
            uid TEXT NOT NULL,
            character_id TEXT NOT NULL,
            level INTEGER NOT NULL,
            effect INTEGER NOT NULL,
            PRIMARY KEY (uid, character_id, level),
            FOREIGN KEY (uid, character_id) REFERENCES characters(uid, character_id) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS character_abilities (
            uid TEXT NOT NULL,
            character_id TEXT NOT NULL,
            ability_id TEXT NOT NULL,
            level INTEGER NOT NULL,
            PRIMARY KEY (uid, character_id, ability_id),
            FOREIGN KEY (uid, character_id) REFERENCES characters(uid, character_id) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS character_breakthrough_rewards (
            uid TEXT NOT NULL,
            character_id TEXT NOT NULL,
            ordinal INTEGER NOT NULL,
            stage INTEGER NOT NULL,
            PRIMARY KEY (uid, character_id, ordinal),
            FOREIGN KEY (uid, character_id) REFERENCES characters(uid, character_id) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS items (
            uid TEXT NOT NULL,
            item_id TEXT NOT NULL,
            ordinal INTEGER NOT NULL,
            amount INTEGER NOT NULL,
            serial INTEGER NOT NULL,
            obtained_unix_seconds INTEGER NOT NULL,
            PRIMARY KEY (uid, item_id),
            FOREIGN KEY (uid) REFERENCES players(uid) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS unique_items (
            uid TEXT NOT NULL,
            serial INTEGER NOT NULL,
            ordinal INTEGER NOT NULL,
            item_id TEXT NOT NULL,
            amount INTEGER NOT NULL,
            obtained_unix_seconds INTEGER NOT NULL,
            weight REAL NOT NULL,
            locked INTEGER NOT NULL,
            equipped INTEGER NOT NULL,
            PRIMARY KEY (uid, serial),
            FOREIGN KEY (uid) REFERENCES players(uid) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS fish_life (
            uid TEXT NOT NULL,
            serial INTEGER NOT NULL,
            state TEXT NOT NULL,
            PRIMARY KEY (uid, serial),
            FOREIGN KEY (uid) REFERENCES players(uid) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS modules (
            uid TEXT NOT NULL,
            serial INTEGER NOT NULL,
            ordinal INTEGER NOT NULL,
            state TEXT NOT NULL,
            PRIMARY KEY (uid, serial),
            FOREIGN KEY (uid) REFERENCES players(uid) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS forks (
            uid TEXT NOT NULL,
            serial INTEGER NOT NULL,
            ordinal INTEGER NOT NULL,
            fork_id TEXT NOT NULL,
            character_id TEXT NULL,
            level INTEGER NOT NULL,
            breakthrough INTEGER NOT NULL,
            star INTEGER NOT NULL,
            exp INTEGER NOT NULL,
            obtained_unix_seconds INTEGER NOT NULL,
            PRIMARY KEY (uid, serial),
            FOREIGN KEY (uid) REFERENCES players(uid) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS locked_forks (
            uid TEXT NOT NULL,
            serial INTEGER NOT NULL,
            PRIMARY KEY (uid, serial),
            FOREIGN KEY (uid) REFERENCES players(uid) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS formations (
            uid TEXT NOT NULL,
            formation_index INTEGER NOT NULL,
            name TEXT NOT NULL,
            persistent INTEGER NOT NULL,
            PRIMARY KEY (uid, formation_index),
            FOREIGN KEY (uid) REFERENCES players(uid) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS formation_members (
            uid TEXT NOT NULL,
            formation_index INTEGER NOT NULL,
            member_index INTEGER NOT NULL,
            character_id TEXT NOT NULL,
            PRIMARY KEY (uid, formation_index, member_index),
            FOREIGN KEY (uid, formation_index) REFERENCES formations(uid, formation_index) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS quests (
            uid TEXT NOT NULL,
            quest_id TEXT NOT NULL,
            ordinal INTEGER NOT NULL,
            accepted_unix_seconds INTEGER NOT NULL,
            PRIMARY KEY (uid, quest_id),
            FOREIGN KEY (uid) REFERENCES players(uid) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS quest_progress (
            uid TEXT NOT NULL,
            quest_id TEXT NOT NULL,
            objective_id TEXT NOT NULL,
            progress INTEGER NOT NULL,
            PRIMARY KEY (uid, quest_id, objective_id),
            FOREIGN KEY (uid, quest_id) REFERENCES quests(uid, quest_id) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS completed_quests (
            uid TEXT NOT NULL,
            ordinal INTEGER NOT NULL,
            quest_id TEXT NOT NULL,
            PRIMARY KEY (uid, ordinal),
            FOREIGN KEY (uid) REFERENCES players(uid) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS collected (
            uid TEXT NOT NULL,
            ordinal INTEGER NOT NULL,
            item_key TEXT NOT NULL,
            PRIMARY KEY (uid, ordinal),
            FOREIGN KEY (uid) REFERENCES players(uid) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS obtained (
            uid TEXT NOT NULL,
            item_key TEXT NOT NULL,
            amount INTEGER NOT NULL,
            PRIMARY KEY (uid, item_key),
            FOREIGN KEY (uid) REFERENCES players(uid) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS achievements (
            uid TEXT NOT NULL,
            achievement_id TEXT NOT NULL,
            ordinal INTEGER NOT NULL,
            progress INTEGER NOT NULL,
            achieved_ticks INTEGER NOT NULL,
            claimed INTEGER NOT NULL,
            repeated INTEGER NOT NULL,
            PRIMARY KEY (uid, achievement_id),
            FOREIGN KEY (uid) REFERENCES players(uid) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS daily (
            uid TEXT NOT NULL PRIMARY KEY,
            day INTEGER NOT NULL,
            activation INTEGER NOT NULL,
            rewards INTEGER NOT NULL,
            FOREIGN KEY (uid) REFERENCES players(uid) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS daily_progress (
            uid TEXT NOT NULL,
            activity_key TEXT NOT NULL,
            progress INTEGER NOT NULL,
            PRIMARY KEY (uid, activity_key),
            FOREIGN KEY (uid) REFERENCES daily(uid) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS daily_claimed (
            uid TEXT NOT NULL,
            ordinal INTEGER NOT NULL,
            activity_key TEXT NOT NULL,
            PRIMARY KEY (uid, ordinal),
            FOREIGN KEY (uid) REFERENCES daily(uid) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS mails (
            uid TEXT NOT NULL,
            ordinal INTEGER NOT NULL,
            mail_id TEXT NOT NULL,
            sent_unix_seconds INTEGER NOT NULL,
            is_read INTEGER NOT NULL,
            is_received INTEGER NOT NULL,
            PRIMARY KEY (uid, ordinal),
            FOREIGN KEY (uid) REFERENCES players(uid) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS mail_marks (
            uid TEXT NOT NULL,
            mail_id TEXT NOT NULL,
            starred INTEGER NOT NULL,
            deleted INTEGER NOT NULL,
            PRIMARY KEY (uid, mail_id),
            FOREIGN KEY (uid) REFERENCES players(uid) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS purchases (
            uid TEXT NOT NULL,
            goods_id TEXT NOT NULL,
            period_start_unix_seconds INTEGER NOT NULL,
            ordinal INTEGER NOT NULL,
            amount INTEGER NOT NULL,
            PRIMARY KEY (uid, goods_id, period_start_unix_seconds),
            FOREIGN KEY (uid) REFERENCES players(uid) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS finished_guides (
            uid TEXT NOT NULL,
            ordinal INTEGER NOT NULL,
            guide_id TEXT NOT NULL,
            PRIMARY KEY (uid, ordinal),
            FOREIGN KEY (uid) REFERENCES players(uid) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS world_flags (
            uid TEXT NOT NULL,
            flag_id TEXT NOT NULL,
            reset_unix_seconds INTEGER NOT NULL,
            detail TEXT,
            PRIMARY KEY (uid, flag_id),
            FOREIGN KEY (uid) REFERENCES players(uid) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS player_map (
            uid TEXT NOT NULL PRIMARY KEY,
            level_name TEXT NOT NULL,
            FOREIGN KEY (uid) REFERENCES players(uid) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS gacha_boards (
            uid TEXT NOT NULL,
            pool TEXT NOT NULL,
            cell TEXT NOT NULL,
            is_super INTEGER NOT NULL,
            since_s INTEGER NOT NULL,
            total INTEGER NOT NULL,
            tens INTEGER NOT NULL,
            chosen TEXT,
            chase_id TEXT,
            chase_module TEXT,
            chase_rolled INTEGER NOT NULL,
            PRIMARY KEY (uid, pool),
            FOREIGN KEY (uid) REFERENCES players(uid) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS gacha_modules (
            uid TEXT NOT NULL,
            module_id TEXT NOT NULL,
            rolls INTEGER NOT NULL,
            paid INTEGER NOT NULL,
            seen INTEGER NOT NULL,
            PRIMARY KEY (uid, module_id),
            FOREIGN KEY (uid) REFERENCES players(uid) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS gacha_history (
            uid TEXT NOT NULL,
            ordinal INTEGER NOT NULL,
            is_fork INTEGER NOT NULL,
            item_id TEXT NOT NULL,
            dice INTEGER NOT NULL,
            cell INTEGER NOT NULL,
            items TEXT NOT NULL,
            pool TEXT NOT NULL,
            module_id TEXT NOT NULL,
            ticks INTEGER NOT NULL,
            PRIMARY KEY (uid, ordinal),
            FOREIGN KEY (uid) REFERENCES players(uid) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS gacha_forks (
            uid TEXT NOT NULL PRIMARY KEY,
            since_a INTEGER NOT NULL,
            since_s INTEGER NOT NULL,
            since_up INTEGER NOT NULL,
            total INTEGER NOT NULL,
            selected TEXT,
            FOREIGN KEY (uid) REFERENCES players(uid) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS likeability (
            uid TEXT NOT NULL PRIMARY KEY,
            keepsakes TEXT NOT NULL,
            gift_day INTEGER NOT NULL,
            game_day INTEGER NOT NULL,
            game_hour INTEGER NOT NULL,
            announced TEXT,
            FOREIGN KEY (uid) REFERENCES players(uid) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS likeability_roles (
            uid TEXT NOT NULL,
            role_id TEXT NOT NULL COLLATE NOCASE,
            value INTEGER NOT NULL,
            level INTEGER NOT NULL,
            gifts INTEGER NOT NULL,
            rewards INTEGER NOT NULL,
            PRIMARY KEY (uid, role_id),
            FOREIGN KEY (uid) REFERENCES players(uid) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS likeability_chats (
            uid TEXT NOT NULL,
            ordinal INTEGER NOT NULL,
            chat_id TEXT NOT NULL,
            items TEXT NOT NULL,
            is_read INTEGER NOT NULL,
            flag INTEGER NOT NULL,
            ticks INTEGER NOT NULL,
            closed INTEGER NOT NULL,
            PRIMARY KEY (uid, ordinal),
            FOREIGN KEY (uid) REFERENCES players(uid) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS likeability_pending (
            uid TEXT NOT NULL,
            ordinal INTEGER NOT NULL,
            item_id TEXT NOT NULL,
            notice INTEGER NOT NULL,
            game_day INTEGER NOT NULL,
            due_unix_seconds INTEGER NOT NULL,
            PRIMARY KEY (uid, ordinal),
            FOREIGN KEY (uid) REFERENCES players(uid) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS claimed_events (
            uid TEXT PRIMARY KEY REFERENCES players(uid) ON DELETE CASCADE,
            state TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS quick_bar (
            uid TEXT NOT NULL PRIMARY KEY,
            slot INTEGER NOT NULL,
            FOREIGN KEY (uid) REFERENCES players(uid) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS quick_bar_items (
            uid TEXT NOT NULL,
            slot INTEGER NOT NULL,
            item_id TEXT NOT NULL,
            PRIMARY KEY (uid, slot),
            FOREIGN KEY (uid) REFERENCES players(uid) ON DELETE CASCADE
        );
        """;

    private static readonly string[] ChildTables =
    [
        "teleports", "character_abilities", "character_breakthrough_rewards", "character_appearance", "character_energy", "character_awaken_effects", "characters", "items", "unique_items", "fish_life", "modules", "locked_forks", "forks",
        "formation_members", "formations", "quest_progress", "quests", "completed_quests", "collected", "obtained",
        "achievements", "daily_progress", "daily_claimed", "daily", "mails", "mail_marks", "purchases", "finished_guides", "world_flags", "player_map",
        "gacha_boards", "gacha_modules", "gacha_history", "gacha_forks",
        "likeability", "likeability_roles", "likeability_chats", "likeability_pending",
        "quick_bar", "quick_bar_items", "claimed_events"
    ];

    public void EnsureSchema()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using (var meta = Command(connection, transaction, "CREATE TABLE IF NOT EXISTS meta (key TEXT NOT NULL PRIMARY KEY, value TEXT NOT NULL)"))
            meta.ExecuteNonQuery();
        using (var read = Command(connection, transaction, "SELECT value FROM meta WHERE key = 'schema_version'"))
        {
            if (read.ExecuteScalar() is string version && (!int.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) || parsed != SupportedSchemaVersion))
                throw new InvalidDataException($"Unsupported player database schema version {version}.");
        }
        using (var schema = Command(connection, transaction, SchemaSql))
            schema.ExecuteNonQuery();
        using (var version = Command(connection, transaction, "INSERT INTO meta(key, value) VALUES('schema_version', @value) ON CONFLICT(key) DO NOTHING", ("@value", SupportedSchemaVersion.ToString(CultureInfo.InvariantCulture))))
            version.ExecuteNonQuery();
        using (var next = Command(connection, transaction, "INSERT INTO meta(key, value) VALUES('next_entity_id', @value) ON CONFLICT(key) DO NOTHING", ("@value", PlayerDatabase.FirstEntityId.ToString(CultureInfo.InvariantCulture))))
            next.ExecuteNonQuery();
        transaction.Commit();
    }

    public (ulong NextEntityId, List<KeyValuePair<string, PlayerProfile>> Players) LoadAll()
    {
        EnsureSchema();
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        ulong next = ReadNextEntityId(connection, transaction);
        var uids = new List<string>();
        using (var ids = Command(connection, transaction, "SELECT uid FROM players ORDER BY account_order, uid"))
        using (var reader = ids.ExecuteReader())
            while (reader.Read()) uids.Add(reader.GetString(0));
        var players = new List<KeyValuePair<string, PlayerProfile>>(uids.Count);
        foreach (string uid in uids)
            if (LoadPlayer(connection, transaction, uid) is { } player)
                players.Add(new(uid, player));
        transaction.Commit();
        return (next, players);
    }

    public void ImportAll(IReadOnlyDictionary<string, PlayerProfile> players, ulong nextEntityId)
    {
        EnsureSchema();
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using (var clear = Command(connection, transaction, "DELETE FROM players"))
            clear.ExecuteNonQuery();
        int order = 0;
        foreach (var (uid, saved) in players)
        {
            var player = Normalize(saved);
            InsertPlayerRow(connection, transaction, uid, order++, player);
            InsertChildren(connection, transaction, uid, player);
        }
        SetNextEntityId(connection, transaction, nextEntityId);
        transaction.Commit();
    }

    public void InsertPlayer(string uid, PlayerProfile player, ulong nextEntityId)
    {
        EnsureSchema();
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var normalized = Normalize(player);
        int order;
        using (var command = Command(connection, transaction, "SELECT COALESCE(MAX(account_order), -1) + 1 FROM players"))
            order = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        InsertPlayerRow(connection, transaction, uid, order, normalized);
        InsertChildren(connection, transaction, uid, normalized);
        SetNextEntityId(connection, transaction, nextEntityId);
        transaction.Commit();
    }

    public void SaveTransform(string uid, string transform)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using (var update = Command(connection, transaction, "UPDATE players SET transform = @transform WHERE uid = @uid", ("@uid", uid), ("@transform", transform)))
            if (update.ExecuteNonQuery() != 1) throw new InvalidDataException($"Player {uid} does not exist in {_path}.");
        transaction.Commit();
    }

    public void SavePlayer(string uid, PlayerProfile player)
    {
        EnsureSchema();
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var normalized = Normalize(player);
        using (var update = Command(connection, transaction, """
            UPDATE players SET entity_id = @entity, obj_id = @obj, transform = @transform, blueprint = @blueprint,
                tutorial_skipped = @tutorial, role_level = @level, role_exp = @exp, active_character_id = @active_character,
                active_formation = @active_formation, sandbox = @sandbox, next_item_serial = @next_serial, sex = @sex,
                name = @name, avatar = @avatar, tracked_quest = @tracked
            WHERE uid = @uid
            """,
            ("@uid", uid), ("@entity", ToLong(normalized.EntityId)), ("@obj", ToLong(normalized.ObjId)),
            ("@transform", normalized.Transform), ("@blueprint", normalized.Blueprint), ("@tutorial", normalized.TutorialSkipped),
            ("@level", normalized.RoleLevel), ("@exp", normalized.RoleExp), ("@active_character", normalized.ActiveCharacterId),
            ("@active_formation", normalized.ActiveFormation), ("@sandbox", normalized.Sandbox),
            ("@next_serial", normalized.NextItemSerial), ("@sex", normalized.Sex), ("@name", normalized.Name),
            ("@avatar", normalized.Avatar), ("@tracked", normalized.TrackedQuest)))
        {
            if (update.ExecuteNonQuery() != 1) throw new InvalidDataException($"Player {uid} does not exist in {_path}.");
        }
        DeleteChildren(connection, transaction, uid);
        InsertChildren(connection, transaction, uid, normalized);
        transaction.Commit();
    }

    public void DeletePlayer(string uid, string backupPath)
    {
        EnsureSchema();
        Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
        using var connection = Open();
        using (var check = Command(connection, null, "SELECT 1 FROM players WHERE uid = @uid", ("@uid", uid)))
        {
            if (check.ExecuteScalar() is null) return;
        }
        using (var destination = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backupPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
        {
            destination.Open();
            connection.BackupDatabase(destination);
        }
        using var transaction = connection.BeginTransaction();
        using (var delete = Command(connection, transaction, "DELETE FROM players WHERE uid = @uid", ("@uid", uid)))
        {
            if (delete.ExecuteNonQuery() != 1) throw new InvalidDataException($"Player {uid} does not exist in {_path}.");
        }
        transaction.Commit();
    }

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString());
        connection.Open();
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;";
        pragma.ExecuteNonQuery();
        return connection;
    }

    private SqliteConnection Open() => Open(_path);

    private static void InsertPlayerRow(SqliteConnection connection, SqliteTransaction transaction, string uid, int order, PlayerProfile player)
    {
        using var insert = Command(connection, transaction, """
            INSERT INTO players(uid, account_order, entity_id, obj_id, transform, blueprint, tutorial_skipped, role_level, role_exp,
                active_character_id, active_formation, sandbox, next_item_serial, sex, name, avatar, tracked_quest)
            VALUES(@uid, @order, @entity, @obj, @transform, @blueprint, @tutorial, @level, @exp, @active_character, @active_formation,
                @sandbox, @next_serial, @sex, @name, @avatar, @tracked)
            """,
            ("@uid", uid), ("@order", order), ("@entity", ToLong(player.EntityId)), ("@obj", ToLong(player.ObjId)),
            ("@transform", player.Transform), ("@blueprint", player.Blueprint), ("@tutorial", player.TutorialSkipped),
            ("@level", player.RoleLevel), ("@exp", player.RoleExp), ("@active_character", player.ActiveCharacterId),
            ("@active_formation", player.ActiveFormation), ("@sandbox", player.Sandbox), ("@next_serial", player.NextItemSerial),
            ("@sex", player.Sex), ("@name", player.Name), ("@avatar", player.Avatar), ("@tracked", player.TrackedQuest));
        insert.ExecuteNonQuery();
    }

    private static void InsertChildren(SqliteConnection connection, SqliteTransaction transaction, string uid, PlayerProfile player)
    {
        int ordinal = 0;
        foreach (var teleport in player.Teleports ?? [])
            Execute(connection, transaction, "INSERT INTO teleports(uid, point_id, ordinal, unlocked) VALUES(@uid, @point, @ordinal, @unlocked)",
                ("@uid", uid), ("@point", teleport.PointId), ("@ordinal", ordinal++), ("@unlocked", teleport.Unlocked));

        foreach (var character in player.Characters ?? [])
        {
            Execute(connection, transaction, """
                INSERT INTO characters(uid, character_id, ordinal, level, exp, breakthrough_level, awaken_level, obtained_unix_seconds, skill_level)
                VALUES(@uid, @character, @ordinal, @level, @exp, @breakthrough, @awaken, @obtained, @skill)
                """,
                ("@uid", uid), ("@character", character.CharacterId), ("@ordinal", ordinal++), ("@level", character.Level),
                ("@exp", character.Exp), ("@breakthrough", character.BreakthroughLevel), ("@awaken", character.AwakenLevel),
                ("@obtained", character.ObtainedUnixSeconds), ("@skill", character.SkillLevel));
            if (character.Energy > 0)
                Execute(connection, transaction, "INSERT INTO character_energy(uid, character_id, energy) VALUES(@uid, @character, @energy)",
                    ("@uid", uid), ("@character", character.CharacterId), ("@energy", (double)character.Energy));
            for (int i = 0; i < (character.AwakenEffects?.Count ?? 0); i++)
                Execute(connection, transaction, "INSERT INTO character_awaken_effects(uid, character_id, level, effect) VALUES(@uid, @character, @level, @effect)",
                    ("@uid", uid), ("@character", character.CharacterId), ("@level", i + 1), ("@effect", character.AwakenEffects![i]));
            if (character.Outfit is not null || character.Glide is not null)
                Execute(connection, transaction, "INSERT INTO character_appearance(uid, character_id, outfit, glide) VALUES(@uid, @character, @outfit, @glide)",
                    ("@uid", uid), ("@character", character.CharacterId), ("@outfit", character.Outfit), ("@glide", character.Glide));
            if (character.Abilities is not null)
                foreach (var (ability, level) in character.Abilities)
                    Execute(connection, transaction, "INSERT INTO character_abilities(uid, character_id, ability_id, level) VALUES(@uid, @character, @ability, @level)",
                        ("@uid", uid), ("@character", character.CharacterId), ("@ability", ability), ("@level", level));
            if (character.BreakthroughRewards is not null)
                for (int i = 0; i < character.BreakthroughRewards.Count; i++)
                    Execute(connection, transaction, "INSERT INTO character_breakthrough_rewards(uid, character_id, ordinal, stage) VALUES(@uid, @character, @ordinal, @stage)",
                        ("@uid", uid), ("@character", character.CharacterId), ("@ordinal", i), ("@stage", character.BreakthroughRewards[i]));
        }

        ordinal = 0;
        // Two fish of one species are two items, so what has a state of its own goes by serial and not by item id (E-24).
        foreach (var item in player.Items ?? [])
            if (item.Weight > 0 || item.Locked || item.Equipped != 0)
                Execute(connection, transaction, """
                    INSERT INTO unique_items(uid, serial, ordinal, item_id, amount, obtained_unix_seconds, weight, locked, equipped)
                    VALUES(@uid, @serial, @ordinal, @item, @amount, @obtained, @weight, @locked, @equipped)
                    """, ("@uid", uid), ("@serial", item.Serial), ("@ordinal", ordinal++), ("@item", item.ItemId), ("@amount", item.Amount),
                    ("@obtained", item.ObtainedUnixSeconds), ("@weight", item.Weight), ("@locked", item.Locked), ("@equipped", item.Equipped));
            else Execute(connection, transaction, "INSERT INTO items(uid, item_id, ordinal, amount, serial, obtained_unix_seconds) VALUES(@uid, @item, @ordinal, @amount, @serial, @obtained)",
                ("@uid", uid), ("@item", item.ItemId), ("@ordinal", ordinal++), ("@amount", item.Amount), ("@serial", item.Serial), ("@obtained", item.ObtainedUnixSeconds));

        foreach (var fish in (player.Items ?? []).Where(i => i.Life is not null))
            Execute(connection, transaction, "INSERT INTO fish_life(uid, serial, state) VALUES(@uid, @serial, @state)",
                ("@uid", uid), ("@serial", fish.Serial), ("@state", System.Text.Json.JsonSerializer.Serialize(fish.Life)));

        ordinal = 0;
        foreach (var module in player.Modules ?? [])
            Execute(connection, transaction, "INSERT INTO modules(uid, serial, ordinal, state) VALUES(@uid, @serial, @ordinal, @state)",
                ("@uid", uid), ("@serial", module.Serial), ("@ordinal", ordinal++), ("@state", System.Text.Json.JsonSerializer.Serialize(module)));

        ordinal = 0;
        foreach (var fork in player.Forks ?? [])
            Execute(connection, transaction, """
                INSERT INTO forks(uid, serial, ordinal, fork_id, character_id, level, breakthrough, star, exp, obtained_unix_seconds)
                VALUES(@uid, @serial, @ordinal, @fork, @character, @level, @breakthrough, @star, @exp, @obtained)
                """,
                ("@uid", uid), ("@serial", fork.Serial), ("@ordinal", ordinal++), ("@fork", fork.ForkId), ("@character", fork.CharacterId),
                ("@level", fork.Level), ("@breakthrough", fork.Breakthrough), ("@star", fork.Star), ("@exp", fork.Exp), ("@obtained", fork.ObtainedUnixSeconds));
        foreach (var fork in (player.Forks ?? []).Where(f => f.Locked))
            Execute(connection, transaction, "INSERT INTO locked_forks(uid, serial) VALUES(@uid, @serial)", ("@uid", uid), ("@serial", fork.Serial));

        for (int formationIndex = 0; formationIndex < (player.Formations?.Count ?? 0); formationIndex++)
        {
            var formation = player.Formations![formationIndex];
            Execute(connection, transaction, "INSERT INTO formations(uid, formation_index, name, persistent) VALUES(@uid, @index, @name, @persistent)",
                ("@uid", uid), ("@index", formationIndex), ("@name", formation.Name), ("@persistent", formation.Persistent));
            for (int member = 0; member < formation.Characters.Count; member++)
                Execute(connection, transaction, "INSERT INTO formation_members(uid, formation_index, member_index, character_id) VALUES(@uid, @formation, @member, @character)",
                    ("@uid", uid), ("@formation", formationIndex), ("@member", member), ("@character", formation.Characters[member]));
        }

        ordinal = 0;
        foreach (var quest in player.Quests ?? [])
        {
            Execute(connection, transaction, "INSERT INTO quests(uid, quest_id, ordinal, accepted_unix_seconds) VALUES(@uid, @quest, @ordinal, @accepted)",
                ("@uid", uid), ("@quest", quest.QuestId), ("@ordinal", ordinal++), ("@accepted", quest.AcceptedUnixSeconds));
            foreach (var (objective, progress) in quest.Progress)
                Execute(connection, transaction, "INSERT INTO quest_progress(uid, quest_id, objective_id, progress) VALUES(@uid, @quest, @objective, @progress)",
                    ("@uid", uid), ("@quest", quest.QuestId), ("@objective", objective), ("@progress", progress));
        }

        ordinal = 0;
        foreach (string quest in player.CompletedQuests ?? [])
            Execute(connection, transaction, "INSERT INTO completed_quests(uid, ordinal, quest_id) VALUES(@uid, @ordinal, @quest)", ("@uid", uid), ("@ordinal", ordinal++), ("@quest", quest));

        ordinal = 0;
        foreach (string item in player.Collected ?? [])
            Execute(connection, transaction, "INSERT INTO collected(uid, ordinal, item_key) VALUES(@uid, @ordinal, @item)", ("@uid", uid), ("@ordinal", ordinal++), ("@item", item));

        if (player.Obtained is not null)
            foreach (var (key, amount) in player.Obtained)
                Execute(connection, transaction, "INSERT INTO obtained(uid, item_key, amount) VALUES(@uid, @item, @amount)", ("@uid", uid), ("@item", key), ("@amount", amount));

        ordinal = 0;
        foreach (var achievement in player.Achievements ?? [])
            Execute(connection, transaction, """
                INSERT INTO achievements(uid, achievement_id, ordinal, progress, achieved_ticks, claimed, repeated)
                VALUES(@uid, @id, @ordinal, @progress, @ticks, @claimed, @repeated)
                """,
                ("@uid", uid), ("@id", achievement.Id), ("@ordinal", ordinal++), ("@progress", achievement.Progress),
                ("@ticks", achievement.AchievedTicks), ("@claimed", achievement.Claimed), ("@repeated", achievement.Repeated));

        if (player.Daily is { } daily)
        {
            Execute(connection, transaction, "INSERT INTO daily(uid, day, activation, rewards) VALUES(@uid, @day, @activation, @rewards)",
                ("@uid", uid), ("@day", daily.Day), ("@activation", daily.Activation), ("@rewards", daily.Rewards));
            if (daily.Progress is not null)
                foreach (var (key, progress) in daily.Progress)
                    Execute(connection, transaction, "INSERT INTO daily_progress(uid, activity_key, progress) VALUES(@uid, @key, @progress)",
                        ("@uid", uid), ("@key", key), ("@progress", progress));
            ordinal = 0;
            foreach (string claim in daily.Claimed ?? [])
                Execute(connection, transaction, "INSERT INTO daily_claimed(uid, ordinal, activity_key) VALUES(@uid, @ordinal, @key)", ("@uid", uid), ("@ordinal", ordinal++), ("@key", claim));
        }

        ordinal = 0;
        foreach (var mail in player.Mails ?? [])
            Execute(connection, transaction, "INSERT INTO mails(uid, ordinal, mail_id, sent_unix_seconds, is_read, is_received) VALUES(@uid, @ordinal, @mail, @sent, @read, @received)",
                ("@uid", uid), ("@ordinal", ordinal++), ("@mail", mail.MailId), ("@sent", mail.SentUnixSeconds), ("@read", mail.Read), ("@received", mail.Received));
        foreach (var mail in (player.Mails ?? []).Where(m => m.Starred || m.Deleted))
            Execute(connection, transaction, "INSERT INTO mail_marks(uid, mail_id, starred, deleted) VALUES(@uid, @mail, @starred, @deleted)",
                ("@uid", uid), ("@mail", mail.MailId), ("@starred", mail.Starred), ("@deleted", mail.Deleted));

        ordinal = 0;
        foreach (var purchase in player.Purchases ?? [])
            Execute(connection, transaction, "INSERT INTO purchases(uid, goods_id, period_start_unix_seconds, ordinal, amount) VALUES(@uid, @goods, @period, @ordinal, @amount)",
                ("@uid", uid), ("@goods", purchase.GoodsId), ("@period", purchase.PeriodStartUnixSeconds), ("@ordinal", ordinal++), ("@amount", purchase.Amount));

        ordinal = 0;
        foreach (string guide in player.FinishedGuides ?? [])
            Execute(connection, transaction, "INSERT INTO finished_guides(uid, ordinal, guide_id) VALUES(@uid, @ordinal, @guide)", ("@uid", uid), ("@ordinal", ordinal++), ("@guide", guide));

        if (player.Map is { } map)
            Execute(connection, transaction, "INSERT INTO player_map(uid, level_name) VALUES(@uid, @map)", ("@uid", uid), ("@map", map));
        foreach (var (flag, state) in player.WorldFlags ?? [])
            Execute(connection, transaction, "INSERT INTO world_flags(uid, flag_id, reset_unix_seconds, detail) VALUES(@uid, @flag, @reset, @detail)",
                ("@uid", uid), ("@flag", flag), ("@reset", state.ResetUnixSeconds), ("@detail", state.Detail));
        if (player.Gacha is { } gacha) InsertGacha(connection, transaction, uid, gacha);
        if (player.Events is { } events)
            Execute(connection, transaction, "INSERT INTO claimed_events(uid, state) VALUES(@uid, @state)", ("@uid", uid), ("@state", System.Text.Json.JsonSerializer.Serialize(events)));
        if (player.QuickBar is { } bar)
        {
            Execute(connection, transaction, "INSERT INTO quick_bar(uid, slot) VALUES(@uid, @slot)", ("@uid", uid), ("@slot", bar.Slot));
            foreach (var item in bar.Items)
                Execute(connection, transaction, "INSERT INTO quick_bar_items(uid, slot, item_id) VALUES(@uid, @slot, @item)", ("@uid", uid), ("@slot", item.Slot), ("@item", item.ItemId));
        }
        if (player.Likeability is { } likeability) InsertLikeability(connection, transaction, uid, likeability);
    }

    private static void DeleteChildren(SqliteConnection connection, SqliteTransaction transaction, string uid)
    {
        foreach (string table in ChildTables)
            Execute(connection, transaction, $"DELETE FROM {table} WHERE uid = @uid", ("@uid", uid));
    }

    private PlayerProfile? LoadPlayer(SqliteConnection connection, SqliteTransaction transaction, string uid)
    {
        ulong entityId, objId;
        string transform, blueprint;
        bool tutorialSkipped, sandbox;
        int roleLevel, activeFormation, nextItemSerial;
        long roleExp;
        string? activeCharacterId, name, avatar, trackedQuest;
        int? sex;

        using (var command = Command(connection, transaction, """
            SELECT entity_id, obj_id, transform, blueprint, tutorial_skipped, role_level, role_exp, active_character_id,
                active_formation, sandbox, next_item_serial, sex, name, avatar, tracked_quest
            FROM players WHERE uid = @uid
            """, ("@uid", uid)))
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read()) return null;
            entityId = ToUlong(reader.GetInt64(0));
            objId = ToUlong(reader.GetInt64(1));
            transform = reader.GetString(2);
            blueprint = reader.GetString(3);
            tutorialSkipped = reader.GetInt64(4) != 0;
            roleLevel = checked((int)reader.GetInt64(5));
            roleExp = reader.GetInt64(6);
            activeCharacterId = reader.IsDBNull(7) ? null : reader.GetString(7);
            activeFormation = checked((int)reader.GetInt64(8));
            sandbox = reader.GetInt64(9) != 0;
            nextItemSerial = checked((int)reader.GetInt64(10));
            sex = reader.IsDBNull(11) ? null : checked((int)reader.GetInt64(11));
            name = reader.IsDBNull(12) ? null : reader.GetString(12);
            avatar = reader.IsDBNull(13) ? null : reader.GetString(13);
            trackedQuest = reader.IsDBNull(14) ? null : reader.GetString(14);
        }

        var formations = ReadFormations(connection, transaction, uid);
        int active = formations.Count > 0 ? Math.Clamp(activeFormation, 0, formations.Count - 1) : activeFormation;
        var formation = formations.Count > 0 ? formations[active].Characters.ToList() : [];
        var player = new PlayerProfile(
            entityId, objId, transform, blueprint,
            TutorialSkipped: tutorialSkipped,
            Teleports: ReadTeleports(connection, transaction, uid),
            RoleLevel: roleLevel,
            RoleExp: roleExp,
            Characters: ReadCharacters(connection, transaction, uid),
            Formation: formation,
            ActiveCharacterId: activeCharacterId,
            Formations: formations,
            ActiveFormation: active,
            Sandbox: sandbox,
            Items: ReadItems(connection, transaction, uid),
            Forks: ReadForks(connection, transaction, uid),
            NextItemSerial: checked((uint)nextItemSerial),
            Purchases: ReadPurchases(connection, transaction, uid),
            Quests: ReadQuests(connection, transaction, uid),
            CompletedQuests: ReadStrings(connection, transaction, uid, "completed_quests", "quest_id"),
            TrackedQuest: trackedQuest,
            Collected: ReadStrings(connection, transaction, uid, "collected", "item_key"),
            Obtained: ReadObtained(connection, transaction, uid),
            Achievements: ReadAchievements(connection, transaction, uid),
            Daily: ReadDaily(connection, transaction, uid),
            Mails: ReadMails(connection, transaction, uid),
            Sex: sex,
            Name: name,
            FinishedGuides: ReadStrings(connection, transaction, uid, "finished_guides", "guide_id"),
            Avatar: avatar,
            WorldFlags: ReadWorldFlags(connection, transaction, uid),
            Map: ReadMap(connection, transaction, uid),
            Gacha: ReadGacha(connection, transaction, uid),
            Likeability: ReadLikeability(connection, transaction, uid),
            QuickBar: ReadQuickBar(connection, transaction, uid),
            Events: ReadEvents(connection, transaction, uid),
            Modules: ReadModules(connection, transaction, uid));
        return Normalize(player);
    }

    private static List<PlayerTeleport> ReadTeleports(SqliteConnection connection, SqliteTransaction transaction, string uid)
    {
        var result = new List<PlayerTeleport>();
        using var command = Command(connection, transaction, "SELECT point_id, unlocked FROM teleports WHERE uid = @uid ORDER BY ordinal", ("@uid", uid));
        using var reader = command.ExecuteReader();
        while (reader.Read()) result.Add(new PlayerTeleport(reader.GetString(0), checked((int)reader.GetInt64(1))));
        return result;
    }

    private static List<PlayerCharacter> ReadCharacters(SqliteConnection connection, SqliteTransaction transaction, string uid)
    {
        var rows = new List<(string Id, int Level, long Exp, int Breakthrough, int Awaken, long Obtained, int Skill)>();
        using (var command = Command(connection, transaction, """
            SELECT character_id, level, exp, breakthrough_level, awaken_level, obtained_unix_seconds, skill_level
            FROM characters WHERE uid = @uid ORDER BY ordinal
            """, ("@uid", uid)))
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                rows.Add((reader.GetString(0), checked((int)reader.GetInt64(1)), reader.GetInt64(2), checked((int)reader.GetInt64(3)),
                    checked((int)reader.GetInt64(4)), reader.GetInt64(5), checked((int)reader.GetInt64(6))));

        var result = new List<PlayerCharacter>(rows.Count);
        foreach (var row in rows)
        {
            Dictionary<string, int>? abilities = null;
            using (var ability = Command(connection, transaction, "SELECT ability_id, level FROM character_abilities WHERE uid = @uid AND character_id = @character ORDER BY ability_id", ("@uid", uid), ("@character", row.Id)))
            using (var reader = ability.ExecuteReader())
                while (reader.Read()) (abilities ??= []).Add(reader.GetString(0), checked((int)reader.GetInt64(1)));
            List<int>? rewards = null;
            using (var reward = Command(connection, transaction, "SELECT stage FROM character_breakthrough_rewards WHERE uid = @uid AND character_id = @character ORDER BY ordinal", ("@uid", uid), ("@character", row.Id)))
            using (var reader = reward.ExecuteReader())
                while (reader.Read()) (rewards ??= []).Add(checked((int)reader.GetInt64(0)));
            string? outfit = null, glide = null;
            using (var look = Command(connection, transaction, "SELECT outfit, glide FROM character_appearance WHERE uid = @uid AND character_id = @character", ("@uid", uid), ("@character", row.Id)))
            using (var reader = look.ExecuteReader())
                if (reader.Read()) (outfit, glide) = (reader.IsDBNull(0) ? null : reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
            float energy = 0;
            using (var charge = Command(connection, transaction, "SELECT energy FROM character_energy WHERE uid = @uid AND character_id = @character", ("@uid", uid), ("@character", row.Id)))
                if (charge.ExecuteScalar() is double value) energy = (float)value;
            List<int>? effects = null;
            using (var effect = Command(connection, transaction, "SELECT effect FROM character_awaken_effects WHERE uid = @uid AND character_id = @character ORDER BY level", ("@uid", uid), ("@character", row.Id)))
            using (var reader = effect.ExecuteReader())
                while (reader.Read()) (effects ??= []).Add(checked((int)reader.GetInt64(0)));
            result.Add(new PlayerCharacter(row.Id, row.Level, row.Exp, row.Breakthrough, row.Awaken, row.Obtained, row.Skill, abilities, rewards, outfit, glide, energy, effects));
        }
        return result;
    }

    private static List<PlayerItem> ReadItems(SqliteConnection connection, SqliteTransaction transaction, string uid)
    {
        var result = new List<PlayerItem>();
        using var command = Command(connection, transaction, """
            SELECT item_id, amount, serial, obtained_unix_seconds, 0.0, 0, 0, ordinal, NULL FROM items WHERE uid = @uid
            UNION ALL SELECT i.item_id, i.amount, i.serial, i.obtained_unix_seconds, i.weight, i.locked, i.equipped, i.ordinal, l.state
                FROM unique_items i LEFT JOIN fish_life l ON l.uid = i.uid AND l.serial = i.serial WHERE i.uid = @uid
            ORDER BY 8
            """, ("@uid", uid));
        using var reader = command.ExecuteReader();
        while (reader.Read())
            result.Add(new PlayerItem(reader.GetString(0), reader.GetInt64(1), checked((uint)reader.GetInt64(2)), reader.GetInt64(3),
                (float)reader.GetDouble(4), reader.GetInt64(5) != 0, reader.GetInt32(6),
                reader.IsDBNull(8) ? null : System.Text.Json.JsonSerializer.Deserialize<FishLife>(reader.GetString(8))));
        return result;
    }

    private static List<PlayerModule>? ReadModules(SqliteConnection connection, SqliteTransaction transaction, string uid)
    {
        var result = new List<PlayerModule>();
        using var command = Command(connection, transaction, "SELECT state FROM modules WHERE uid = @uid ORDER BY ordinal", ("@uid", uid));
        using var reader = command.ExecuteReader();
        while (reader.Read())
            result.Add(System.Text.Json.JsonSerializer.Deserialize<PlayerModule>(reader.GetString(0))
                ?? throw new InvalidDataException("Empty module in the player database."));
        return result.Count > 0 ? result : null;
    }

    private static List<PlayerFork> ReadForks(SqliteConnection connection, SqliteTransaction transaction, string uid)
    {
        var result = new List<PlayerFork>();
        using var command = Command(connection, transaction, """
            SELECT fork_id, serial, character_id, level, breakthrough, star, exp, obtained_unix_seconds,
                EXISTS(SELECT 1 FROM locked_forks l WHERE l.uid = forks.uid AND l.serial = forks.serial)
            FROM forks WHERE uid = @uid ORDER BY ordinal
            """, ("@uid", uid));
        using var reader = command.ExecuteReader();
        while (reader.Read())
            result.Add(new PlayerFork(reader.GetString(0), checked((uint)reader.GetInt64(1)), reader.IsDBNull(2) ? null : reader.GetString(2),
                checked((int)reader.GetInt64(3)), checked((int)reader.GetInt64(4)), checked((int)reader.GetInt64(5)), checked((int)reader.GetInt64(6)), reader.GetInt64(7), reader.GetInt64(8) != 0));
        return result;
    }

    private static List<PlayerFormation> ReadFormations(SqliteConnection connection, SqliteTransaction transaction, string uid)
    {
        var rows = new List<(int Index, string Name, bool Persistent)>();
        using (var command = Command(connection, transaction, "SELECT formation_index, name, persistent FROM formations WHERE uid = @uid ORDER BY formation_index", ("@uid", uid)))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) rows.Add((checked((int)reader.GetInt64(0)), reader.GetString(1), reader.GetInt64(2) != 0));
        var result = new List<PlayerFormation>(rows.Count);
        foreach (var row in rows)
        {
            var characters = new List<string>();
            using (var members = Command(connection, transaction, "SELECT character_id FROM formation_members WHERE uid = @uid AND formation_index = @index ORDER BY member_index", ("@uid", uid), ("@index", row.Index)))
            using (var reader = members.ExecuteReader())
                while (reader.Read()) characters.Add(reader.GetString(0));
            result.Add(new PlayerFormation(row.Name, characters, row.Persistent));
        }
        return result;
    }

    private static List<PlayerQuest>? ReadQuests(SqliteConnection connection, SqliteTransaction transaction, string uid)
    {
        var rows = new List<(string Id, long Accepted)>();
        using (var command = Command(connection, transaction, "SELECT quest_id, accepted_unix_seconds FROM quests WHERE uid = @uid ORDER BY ordinal", ("@uid", uid)))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) rows.Add((reader.GetString(0), reader.GetInt64(1)));
        if (rows.Count == 0) return null;
        var result = new List<PlayerQuest>(rows.Count);
        foreach (var row in rows)
        {
            var progress = new Dictionary<string, int>();
            using (var command = Command(connection, transaction, "SELECT objective_id, progress FROM quest_progress WHERE uid = @uid AND quest_id = @quest", ("@uid", uid), ("@quest", row.Id)))
            using (var reader = command.ExecuteReader())
                while (reader.Read()) progress[reader.GetString(0)] = checked((int)reader.GetInt64(1));
            result.Add(new PlayerQuest(row.Id, progress, row.Accepted));
        }
        return result;
    }

    private static void InsertGacha(SqliteConnection connection, SqliteTransaction transaction, string uid, PlayerGacha gacha)
    {
        foreach (var b in gacha.Boards ?? [])
            Execute(connection, transaction, """
                INSERT INTO gacha_boards(uid, pool, cell, is_super, since_s, total, tens, chosen, chase_id, chase_module, chase_rolled)
                VALUES(@uid, @pool, @cell, @super, @since, @total, @tens, @chosen, @chase, @chaseModule, @rolled)
                """, ("@uid", uid), ("@pool", b.Pool), ("@cell", b.Cell), ("@super", b.Super), ("@since", b.SinceS), ("@total", b.Total), ("@tens", b.Tens),
                ("@chosen", b.Chosen), ("@chase", b.Chase?.ChaseId), ("@chaseModule", b.Chase?.ModuleId), ("@rolled", b.Chase?.Rolled ?? 0));
        foreach (var m in gacha.Modules ?? [])
            Execute(connection, transaction, "INSERT INTO gacha_modules(uid, module_id, rolls, paid, seen) VALUES(@uid, @module, @rolls, @paid, @seen)",
                ("@uid", uid), ("@module", m.ModuleId), ("@rolls", m.Rolls), ("@paid", m.Paid), ("@seen", m.Seen));
        int ordinal = 0;
        foreach (var p in gacha.History ?? [])
            Execute(connection, transaction, """
                INSERT INTO gacha_history(uid, ordinal, is_fork, item_id, dice, cell, items, pool, module_id, ticks)
                VALUES(@uid, @ordinal, @fork, @item, @dice, @cell, @items, @pool, @module, @ticks)
                """, ("@uid", uid), ("@ordinal", ordinal++), ("@fork", p.Fork), ("@item", p.ItemId), ("@dice", p.Dice), ("@cell", p.Cell),
                ("@items", string.Join(',', p.Items)), ("@pool", p.Pool), ("@module", p.Module), ("@ticks", p.Ticks));
        if (gacha.Forks is { } f)
            Execute(connection, transaction, "INSERT INTO gacha_forks(uid, since_a, since_s, since_up, total, selected) VALUES(@uid, @a, @s, @up, @total, @selected)",
                ("@uid", uid), ("@a", f.SinceA), ("@s", f.SinceS), ("@up", f.SinceUp), ("@total", f.Total), ("@selected", f.Selected));
    }

    private static void InsertLikeability(SqliteConnection connection, SqliteTransaction transaction, string uid, PlayerLikeability state)
    {
        Execute(connection, transaction, "INSERT INTO likeability(uid, keepsakes, gift_day, game_day, game_hour, announced) VALUES(@uid, @keepsakes, @giftDay, @day, @hour, @announced)",
            ("@uid", uid), ("@keepsakes", string.Join(',', state.Keepsakes ?? [])), ("@giftDay", state.GiftDay), ("@day", state.Day), ("@hour", state.Hour), ("@announced", state.Announced));
        foreach (var r in state.Roles ?? [])
            Execute(connection, transaction, "INSERT INTO likeability_roles(uid, role_id, value, level, gifts, rewards) VALUES(@uid, @role, @value, @level, @gifts, @rewards)",
                ("@uid", uid), ("@role", r.RoleId), ("@value", r.Value), ("@level", r.Level), ("@gifts", r.Gifts), ("@rewards", r.Rewards));
        int ordinal = 0;
        foreach (var c in state.Chats ?? [])
            Execute(connection, transaction, "INSERT INTO likeability_chats(uid, ordinal, chat_id, items, is_read, flag, ticks, closed) VALUES(@uid, @ordinal, @chat, @items, @read, @flag, @ticks, @closed)",
                ("@uid", uid), ("@ordinal", ordinal++), ("@chat", c.ChatId), ("@items", string.Join(',', c.Items)), ("@read", c.Read), ("@flag", c.Flag), ("@ticks", c.Ticks), ("@closed", c.Closed));
        ordinal = 0;
        foreach (var p in state.Pending ?? [])
            Execute(connection, transaction, "INSERT INTO likeability_pending(uid, ordinal, item_id, notice, game_day, due_unix_seconds) VALUES(@uid, @ordinal, @item, @notice, @day, @due)",
                ("@uid", uid), ("@ordinal", ordinal++), ("@item", p.ItemId), ("@notice", p.Notice), ("@day", p.Day), ("@due", p.DueUnixSeconds));
    }

    private static PlayerLikeability? ReadLikeability(SqliteConnection connection, SqliteTransaction transaction, string uid)
    {
        List<T> Read<T>(string sql, Func<SqliteDataReader, T> row) => ReadRows(connection, transaction, uid, sql, row);
        static string[] Ids(string text) => text.Split(',', StringSplitOptions.RemoveEmptyEntries);
        var state = Read("SELECT keepsakes, gift_day, game_day, game_hour, announced FROM likeability WHERE uid = @uid",
            r => new PlayerLikeability(Keepsakes: Ids(r.GetString(0)), GiftDay: r.GetInt64(1), Day: Int(r, 2), Hour: Int(r, 3), Announced: Text(r, 4))).FirstOrDefault();
        return state is null ? null : state with
        {
            Roles = Read("SELECT role_id, value, level, gifts, rewards FROM likeability_roles WHERE uid = @uid ORDER BY rowid",
                r => new LikeabilityRole(r.GetString(0), Int(r, 1), Int(r, 2), Int(r, 3), Int(r, 4))),
            Chats = Read("SELECT chat_id, items, is_read, flag, ticks, closed FROM likeability_chats WHERE uid = @uid ORDER BY ordinal",
                r => new LikeabilityChat(r.GetString(0), Ids(r.GetString(1)), r.GetInt64(2) != 0, Int(r, 3), r.GetInt64(4), r.GetInt64(5) != 0)),
            Pending = Read("SELECT item_id, notice, game_day, due_unix_seconds FROM likeability_pending WHERE uid = @uid ORDER BY ordinal",
                r => new LikeabilityPush(r.GetString(0), r.GetInt64(1) != 0, Int(r, 2), r.GetInt64(3))),
        };
    }

    static List<T> ReadRows<T>(SqliteConnection connection, SqliteTransaction transaction, string uid, string sql, Func<SqliteDataReader, T> row)
    {
        var list = new List<T>();
        using var command = Command(connection, transaction, sql, ("@uid", uid));
        using var reader = command.ExecuteReader();
        while (reader.Read()) list.Add(row(reader));
        return list;
    }
    static int Int(SqliteDataReader r, int column) => checked((int)r.GetInt64(column));
    static string? Text(SqliteDataReader r, int column) => r.IsDBNull(column) ? null : r.GetString(column);

    private static PlayerGacha? ReadGacha(SqliteConnection connection, SqliteTransaction transaction, string uid)
    {
        List<T> Read<T>(string sql, Func<SqliteDataReader, T> row) => ReadRows(connection, transaction, uid, sql, row);
        var boards = Read("SELECT pool, cell, is_super, since_s, total, tens, chosen, chase_id, chase_module, chase_rolled FROM gacha_boards WHERE uid = @uid ORDER BY rowid",
            r => new GachaBoard(r.GetString(0), r.GetString(1), r.GetInt64(2) != 0, Int(r, 3), Int(r, 4), Int(r, 5), Text(r, 6),
                Text(r, 7) is { } chase ? new GachaChase(chase, Text(r, 8) ?? "", Int(r, 9)) : null));
        var modules = Read("SELECT module_id, rolls, paid, seen FROM gacha_modules WHERE uid = @uid ORDER BY rowid",
            r => new GachaModule(r.GetString(0), Int(r, 1), Int(r, 2), r.GetInt64(3) != 0));
        var history = Read("SELECT is_fork, item_id, dice, cell, items, pool, module_id, ticks FROM gacha_history WHERE uid = @uid ORDER BY ordinal",
            r => new GachaPull(r.GetInt64(0) != 0, r.GetString(1), Int(r, 2), Int(r, 3), r.GetString(4).Split(',', StringSplitOptions.RemoveEmptyEntries), r.GetString(5), r.GetString(6), r.GetInt64(7)));
        var forks = Read("SELECT since_a, since_s, since_up, total, selected FROM gacha_forks WHERE uid = @uid",
            r => new GachaForks(Int(r, 0), Int(r, 1), Int(r, 2), Int(r, 3), Text(r, 4))).FirstOrDefault();
        return boards.Count + modules.Count + history.Count == 0 && forks is null ? null
            : new PlayerGacha(boards.Count > 0 ? boards : null, modules.Count > 0 ? modules : null, history.Count > 0 ? history : null, forks);
    }

    private static PlayerEvents? ReadEvents(SqliteConnection connection, SqliteTransaction transaction, string uid)
    {
        using var command = Command(connection, transaction, "SELECT state FROM claimed_events WHERE uid = @uid", ("@uid", uid));
        return command.ExecuteScalar() is string state ? System.Text.Json.JsonSerializer.Deserialize<PlayerEvents>(state) : null;
    }

    private static PlayerQuickBar? ReadQuickBar(SqliteConnection connection, SqliteTransaction transaction, string uid)
    {
        int slot;
        using (var command = Command(connection, transaction, "SELECT slot FROM quick_bar WHERE uid = @uid", ("@uid", uid)))
        {
            if (command.ExecuteScalar() is not long saved) return null;
            slot = checked((int)saved);
        }
        var items = new List<QuickBarItem>();
        using var read = Command(connection, transaction, "SELECT slot, item_id FROM quick_bar_items WHERE uid = @uid ORDER BY slot", ("@uid", uid));
        using var reader = read.ExecuteReader();
        while (reader.Read()) items.Add(new QuickBarItem(checked((int)reader.GetInt64(0)), reader.GetString(1)));
        return new PlayerQuickBar(slot, items);
    }

    private static string? ReadMap(SqliteConnection connection, SqliteTransaction transaction, string uid)
    {
        using var command = Command(connection, transaction, "SELECT level_name FROM player_map WHERE uid = @uid", ("@uid", uid));
        return command.ExecuteScalar() as string;
    }

    private static Dictionary<string, WorldFlag>? ReadWorldFlags(SqliteConnection connection, SqliteTransaction transaction, string uid)
    {
        var result = new Dictionary<string, WorldFlag>(StringComparer.OrdinalIgnoreCase);
        using var command = Command(connection, transaction, "SELECT flag_id, reset_unix_seconds, detail FROM world_flags WHERE uid = @uid ORDER BY rowid", ("@uid", uid));
        using var reader = command.ExecuteReader();
        while (reader.Read()) result[reader.GetString(0)] = new WorldFlag(reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetString(2));
        return result.Count == 0 ? null : result;
    }

    private static List<string>? ReadStrings(SqliteConnection connection, SqliteTransaction transaction, string uid, string table, string column)
    {
        var result = new List<string>();
        using var command = Command(connection, transaction, $"SELECT {column} FROM {table} WHERE uid = @uid ORDER BY ordinal", ("@uid", uid));
        using var reader = command.ExecuteReader();
        while (reader.Read()) result.Add(reader.GetString(0));
        return result.Count == 0 ? null : result;
    }

    private static Dictionary<string, long>? ReadObtained(SqliteConnection connection, SqliteTransaction transaction, string uid)
    {
        Dictionary<string, long>? result = null;
        using var command = Command(connection, transaction, "SELECT item_key, amount FROM obtained WHERE uid = @uid ORDER BY item_key", ("@uid", uid));
        using var reader = command.ExecuteReader();
        while (reader.Read()) (result ??= []).Add(reader.GetString(0), reader.GetInt64(1));
        return result;
    }

    private static List<PlayerAchievement>? ReadAchievements(SqliteConnection connection, SqliteTransaction transaction, string uid)
    {
        var result = new List<PlayerAchievement>();
        using var command = Command(connection, transaction, """
            SELECT achievement_id, progress, achieved_ticks, claimed, repeated FROM achievements WHERE uid = @uid ORDER BY ordinal
            """, ("@uid", uid));
        using var reader = command.ExecuteReader();
        while (reader.Read())
            result.Add(new PlayerAchievement(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3) != 0, reader.GetInt64(4) != 0));
        return result.Count == 0 ? null : result;
    }

    private static PlayerDaily? ReadDaily(SqliteConnection connection, SqliteTransaction transaction, string uid)
    {
        long day;
        int activation, rewards;
        using (var command = Command(connection, transaction, "SELECT day, activation, rewards FROM daily WHERE uid = @uid", ("@uid", uid)))
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read()) return null;
            day = reader.GetInt64(0);
            activation = checked((int)reader.GetInt64(1));
            rewards = checked((int)reader.GetInt64(2));
        }
        Dictionary<string, int>? progress = null;
        using (var command = Command(connection, transaction, "SELECT activity_key, progress FROM daily_progress WHERE uid = @uid ORDER BY activity_key", ("@uid", uid)))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) (progress ??= []).Add(reader.GetString(0), checked((int)reader.GetInt64(1)));
        List<string>? claimed = null;
        using (var command = Command(connection, transaction, "SELECT activity_key FROM daily_claimed WHERE uid = @uid ORDER BY ordinal", ("@uid", uid)))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) (claimed ??= []).Add(reader.GetString(0));
        return new PlayerDaily(day, activation, rewards, progress, claimed);
    }

    private static List<PlayerMail>? ReadMails(SqliteConnection connection, SqliteTransaction transaction, string uid)
    {
        var result = new List<PlayerMail>();
        using var command = Command(connection, transaction, "SELECT m.mail_id, sent_unix_seconds, is_read, is_received, COALESCE(k.starred, 0), COALESCE(k.deleted, 0) FROM mails m LEFT JOIN mail_marks k ON k.uid = m.uid AND k.mail_id = m.mail_id WHERE m.uid = @uid ORDER BY ordinal", ("@uid", uid));
        using var reader = command.ExecuteReader();
        while (reader.Read()) result.Add(new PlayerMail(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2) != 0, reader.GetInt64(3) != 0, reader.GetInt64(4) != 0, reader.GetInt64(5) != 0));
        return result.Count == 0 ? null : result;
    }

    private static List<PlayerPurchase>? ReadPurchases(SqliteConnection connection, SqliteTransaction transaction, string uid)
    {
        var result = new List<PlayerPurchase>();
        using var command = Command(connection, transaction, "SELECT goods_id, amount, period_start_unix_seconds FROM purchases WHERE uid = @uid ORDER BY ordinal", ("@uid", uid));
        using var reader = command.ExecuteReader();
        while (reader.Read()) result.Add(new PlayerPurchase(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2)));
        return result.Count == 0 ? null : result;
    }

    private static ulong ReadNextEntityId(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = Command(connection, transaction, "SELECT value FROM meta WHERE key = 'next_entity_id'");
        if (command.ExecuteScalar() is not string value || !ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong next))
            throw new InvalidDataException("Player database has no valid next_entity_id.");
        return next;
    }

    private static void SetNextEntityId(SqliteConnection connection, SqliteTransaction transaction, ulong nextEntityId)
    {
        Execute(connection, transaction, "UPDATE meta SET value = @value WHERE key = 'next_entity_id'", ("@value", nextEntityId.ToString(CultureInfo.InvariantCulture)));
    }

    private static PlayerProfile Normalize(PlayerProfile player)
    {
        var formations = player.Formations is { Count: > 0 }
            ? player.Formations.Select(f => f with { Characters = f.Characters ?? [] }).ToList()
            : player.Formation is { Count: > 0 } ? [new PlayerFormation("", player.Formation, true)] : [];
        int active = formations.Count > 0 ? Math.Clamp(player.ActiveFormation, 0, formations.Count - 1) : 0;
        var formation = formations.Count > 0 ? formations[active].Characters : [];
        return player with { Formations = formations, ActiveFormation = active, Formation = formation };
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] arguments)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in arguments) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction transaction, string sql, params (string Name, object? Value)[] arguments)
    {
        using var command = Command(connection, transaction, sql, arguments);
        command.ExecuteNonQuery();
    }

    private static long ToLong(ulong value) => checked((long)value);
    private static ulong ToUlong(long value) => checked((ulong)value);
}
