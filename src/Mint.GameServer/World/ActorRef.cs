using System.Text;
using Mint.Protocol.World;

namespace Mint.GameServer.World;

/// <summary>A placed actor as the client named it: by path (outermost object first) or by a NetGUID that Mint gave it.</summary>
internal sealed record ActorRef(ulong Guid, IReadOnlyList<(string Name, uint Checksum)> Path)
{
    public string Key(int parts) => string.Join('.', Path.Take(parts).Select(p => p.Name));

    /// <summary>Package-map export (F-190): NetGUID, flags 7 (path, do not load, checksum), the outer objects, name and checksum.</summary>
    public void Export(BitWriter w, Func<string, ulong> guidOf)
    {
        for (int parts = Path.Count; parts > 0; parts--)
        {
            w.WritePackedUInt64(guidOf(Key(parts)));
            w.WriteByte(7);
        }
        w.WritePackedUInt64(0);
        foreach (var (name, checksum) in Path)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(name + "\0");
            w.WriteInt32(bytes.Length);
            w.WriteBytes(bytes);
            w.WriteUInt32(checksum);
        }
    }
}
