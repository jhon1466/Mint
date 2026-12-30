using Mint.Database;

namespace Mint.GameServer.Gate;

/// <summary>
/// Quest/world progress sent as bitsets in 0x671 (<c>quest</c> and <c>BigWorld</c> tables).
/// The mapping quest id → bit index is not in the client data (T-17, F-50). Prologue quests (q1100xx,
/// chapters MP01/MP02) go in <see cref="PrologueQuestBits"/> once known.
/// </summary>
public static class QuestProgress
{
    /// <summary>Bit indices of the prologue quests. Empty until the mapping is known.</summary>
    public static readonly int[] PrologueQuestBits = [];

    /// <summary>
    /// Diagnostic variants used to test whether the client needs quest progress before joining the world
    /// (it retries the login every ~5 s, so each attempt can try one). Not copied from any capture:
    /// they set whole ranges on purpose.
    /// </summary>
    public enum Diagnostic { None, AllQuests, AllQuestsAndWorld }

    /// <summary>Bits covered by the diagnostic "everything completed" state (chunks 0..255).</summary>
    const int DiagnosticBitCount = 256 * 64;

    public static IEnumerable<int> CompletedQuestBits(PlayerProfile player, Diagnostic diag = Diagnostic.None) =>
        diag != Diagnostic.None ? Enumerable.Range(0, DiagnosticBitCount)
        : player.TutorialSkipped ? PrologueQuestBits : [];

    /// <summary>World flag bits (<c>BigWorld</c> table); meaning not decoded yet.</summary>
    public static IEnumerable<int> WorldFlagBits(PlayerProfile player, Diagnostic diag = Diagnostic.None) =>
        diag == Diagnostic.AllQuestsAndWorld ? Enumerable.Range(0, DiagnosticBitCount) : [];
}
