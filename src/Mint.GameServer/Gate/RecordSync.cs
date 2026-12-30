using Mint.Database;
using Mint.GameServer.Data;
using Mint.Protocol.Gate;

namespace Mint.GameServer.Gate;

/// <summary>What one client knows of the live tables, and the messages that bring it up to date (F-161).</summary>
public sealed class RecordSync
{
    readonly Dictionary<string, List<RecordValue[]>> _known = new(StringComparer.Ordinal);

    readonly Dictionary<string, RecordValue> _properties = new(StringComparer.Ordinal);

    public const string MarksTable = "RedPointServerRec1";

    /// <summary>The marks of the menus wait until those menus are open; 0x671 carries none (E-21).</summary>
    public bool MenusOpen { get; set; }

    /// <param name="player">The state sent in 0x671.</param>
    public RecordSync(PlayerProfile player, GameDataManager? data)
    {
        foreach (var (name, value) in PlayerRecords.Properties(player, data)) _properties[name] = value;
        foreach (string table in PlayerRecords.LiveTables) _known[table] = table == MarksTable ? [] : PlayerRecords.LiveRows(table, player, data);
    }

    /// <summary>Columns that tell one row from another: the first, and also the number of the reward in the stars of a team (F-252).</summary>
    internal static bool SameRow(string table, RecordValue[] a, RecordValue[] b) => a[0].Equals(b[0]) && (table != Systems.RacingSystem.StarsTable || a[1].Equals(b[1]));

    /// <summary>Rows are found by their first column: known ones change cell by cell, new ones go at the end.</summary>
    public List<GateEnvelope> Update(PlayerProfile player, GameDataManager? data)
    {
        var messages = new List<GateEnvelope>();
        foreach (var (name, value) in PlayerRecords.Properties(player, data))
        {
            if (_properties[name].Equals(value)) continue;
            _properties[name] = value;
            messages.Add(new(RecordUpdate.SetProperty, 0, RecordUpdate.Property(player.EntityId, name, value)));
        }
        foreach (var (table, known) in _known)
        {
            if (table == MarksTable && !MenusOpen) continue;
            var rows = PlayerRecords.LiveRows(table, player, data);
            for (int i = known.Count - 1; i >= 0; i--)
            {
                if (rows.Any(r => SameRow(table, r, known[i]))) continue;
                if (table is "BigWorld" or "quest") rows.Add([known[i][0], new RecordValue(RecordType.Raw8, 0)]); // every flag of the chunk is off
                else if (PlayerRecords.ShrinkingTables.Contains(table))
                {
                    messages.Add(new(RecordUpdate.DeleteRow, 0, RecordUpdate.Delete(player.EntityId, table, i)));
                    known.RemoveAt(i);
                }
            }
            foreach (var row in rows)
            {
                int index = known.FindIndex(k => SameRow(table, k, row));
                if (index < 0)
                {
                    messages.Add(new(RecordUpdate.AddRow, 0, RecordUpdate.Row(player.EntityId, table, known.Count, row)));
                    known.Add(row);
                    continue;
                }
                if (table == "AchievementRecord")
                {
                    if (!row.SequenceEqual(known[index])) messages.Add(new(RecordUpdate.SetRow, 0, RecordUpdate.Row(player.EntityId, table, index, row)));
                    known[index] = row;
                    continue;
                }
                for (int column = 1; column < row.Length; column++)
                    if (!row[column].Equals(known[index][column]))
                        messages.Add(new(RecordUpdate.SetCell, 0, RecordUpdate.Cell(player.EntityId, table, index, column, row[column])));
                known[index] = row;
            }
        }
        return messages;
    }
}
