# Mint.Database

`PlayerDatabase` stores the local accounts in one SQLite file per game mode inside the server folder:
`%LOCALAPPDATA%\MintServer\data\players-story.db`, `players-new.db` and `players.db`. `MINT_PLAYER_DB` overrides the path; if a legacy `.json` path is passed, the database is created next to it with a `.db` extension.

On first creation the store imports the matching legacy `players*.json` (schema v1–v3) into SQLite, keeping the old JSON file untouched as a fallback. After that the SQLite file is authoritative. The old JSON reader is only used for that one-time migration.

The schema is normalized into 22 tables: accounts, teleports, characters, character abilities, breakthrough rewards, items, forks, formations/members, quests/progress, completed quests, collected items, obtained counters, achievements, daily/progress/claimed, mails, purchases and finished guides, plus `meta` for the schema version and next entity id. There is no JSON profile blob. Writing an account updates its row and child rows inside one transaction; reading returns the same `PlayerProfile` API as before, with the active formation mirror rebuilt from the normalized rows. Deleting an account creates a SQLite backup (`*.borrada-*.bak`) before removing it. Unsupported schema versions and corrupt databases fail closed instead of being overwritten.

The store is implemented in `PlayerSqliteStore.cs` using `Microsoft.Data.Sqlite`; `PlayerDatabase.cs` keeps the public API and the legacy migration. The file uses SQLite's default transactional journal (no WAL) so copying a `.db` after the server stops is safe. Tests: `db-check <players.json>`, `gm-check`, `world-smoke --offline`, `smoke` and the migration test in `ProgressCheck.Migrate`.
