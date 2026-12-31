using Mint.Database;
using Mint.GameServer.Systems;

namespace Mint.GameServer.World;

public sealed partial class WorldServer
{
    /// <summary>Account that is in the world now.</summary>
    internal string? OnlinePlayer => _replicationOptions?.PlayerUid is { } uid && Live is { InitialSyncComplete: true } ? uid : null;

    const int SilentMs = 60_000;
    /// <summary>
    /// Session of the client that is playing. The server keeps those of earlier connections, so it is the newest one,
    /// and only while the client still talks (F-187).
    /// </summary>
    WorldSession? Live => _sessions.Values.MaxBy(s => s.Order) is { } newest && Environment.TickCount64 - newest.LastInputMs < SilentMs ? newest : null;

    /// <summary>
    /// A change ordered from outside the game. The connected client gets the same messages as if it had asked for it;
    /// for an account that is not playing it is only stored.
    /// </summary>
    internal async Task<(bool Ok, string Text, bool Live)> ChangeAccountAsync(string uid, string what, Func<PlayerProfile, Func<string, uint>, Outcome> decide)
    {
        if (_replicationOptions is not { GameData: { } data, Database: { } database }) return (false, "el servidor no tiene datos", false);
        if (database.FindPlayer(uid) is not { } before) return (false, "esa cuenta no existe", false);
        var session = _replicationOptions.PlayerUid == uid ? Live : null;
        if (session is { InitialSyncComplete: false }) return (false, "la cuenta está entrando al mundo; espera unos segundos", false);

        // Nobody reads the serials of characters when the account is not playing.
        Func<string, uint> serialOf = session is null ? _ => 0u : session.SerialOf;
        Outcome? decided = null;
        Outcome Decide(PlayerProfile player)
        {
            try { return decided = decide(player, serialOf); }
            catch (Exception ex) when (ex is ArgumentException or OverflowException or InvalidDataException)
            {
                return decided = Outcome.Refuse(ex.Message);
            }
        }
        if (session is not null) await ApplyAsync(session, what, Decide);
        else
            database.Update(uid, player => Decide(player).Player is null ? player
                : AccountSystem.AfterChange(data, player, decided!, Random.Shared).Player ?? player);

        if (decided?.Player is null) return (false, decided?.Description ?? "no se hizo nada", false);
        if (ReferenceEquals(database.FindPlayer(uid), before)) return (false, "el servidor rechazó el cambio; mira el registro", false);
        if (session is null) log($"GM {what}: {decided.Description}");
        return (true, decided.Description, session is not null);
    }

    /// <summary>Teams ordered from outside the game.</summary>
    /// <param name="decide">The new teams, or null and why not.</param>
    internal async Task<(bool Ok, string Text, bool Live)> ChangeTeamsAsync(string uid, Func<FormationSystem.State, (FormationSystem.State? Next, string Text)> decide)
    {
        if (_replicationOptions.Database is not { } database) return (false, "el servidor no tiene datos", false);
        if (database.FindPlayer(uid) is not { } player) return (false, "esa cuenta no existe", false);
        var session = _replicationOptions.PlayerUid == uid ? Live : null;
        if (session is { InitialSyncComplete: false }) return (false, "la cuenta está entrando al mundo; espera unos segundos", false);
        if (session is { Trial: not null }) return (false, "está usando personajes prestados en una misión: termina esa parte antes de cambiar el equipo", false);
        var previous = session?.Formations ?? (player.Formations is { Count: > 0 } saved ? new FormationSystem.State(saved, player.ActiveFormation)
            : new FormationSystem.State([new PlayerFormation("", [.. player.Formation ?? []])], 0));
        var (next, text) = decide(previous);
        if (next is null) return (false, text, false);
        try { database.SetFormations(uid, next.Formations, next.Active); }
        catch (ArgumentException) { return (false, "el equipo no es válido: personajes sin repetir, de la cuenta, y al menos uno en el equipo activo", false); }
        if (session is not null) await ShowFormationsAsync(session, previous, next, $"GM {text}");
        else log($"GM {text}");
        return (true, text, session is not null);
    }

    /// <summary>For the offline check: the current player enters the world and its packets go to <paramref name="endpoint"/>.</summary>
    internal async Task EnterForCheckAsync(System.Net.Sockets.UdpClient udp, System.Net.IPEndPoint endpoint)
    {
        _udp = udp;
        var state = new ControlSessionState(1, 1, 1, new byte[16]);
        _connected[endpoint] = new byte[20];
        _controlStates[endpoint] = state;
        await SendInitialReplicationAsync(endpoint, state, CancellationToken.None);
    }
}
