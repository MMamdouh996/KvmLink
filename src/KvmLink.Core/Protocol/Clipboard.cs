using KvmLink.Core.Net;

namespace KvmLink.Core.Protocol;

/// <summary>Clipboard content as named byte blocks. Only the tray looks inside; the agents pass it on unread.</summary>
public sealed class ClipPayload
{
    public const string Text = "text", Html = "html", Rtf = "rtf", Png = "png", FilesZip = "files";

    public Dictionary<string, byte[]> Items { get; } = new();

    public byte[] Serialize()
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(Items.Count);
        foreach (var (name, data) in Items) { w.Write(name); w.Write(data.Length); w.Write(data); }
        w.Flush();
        return ms.ToArray();
    }

    public static ClipPayload Deserialize(byte[] blob)
    {
        using var r = new BinaryReader(new MemoryStream(blob));
        var p = new ClipPayload();
        int count = r.ReadInt32();
        if (count is < 0 or > 16) throw new InvalidDataException("Bad clipboard item count");
        for (int i = 0; i < count; i++)
        {
            var name = r.ReadString();
            int len = r.ReadInt32();
            if (len < 0 || len > r.BaseStream.Length - r.BaseStream.Position) throw new InvalidDataException("Bad clipboard item length");
            p.Items[name] = r.ReadBytes(len);
        }
        return p;
    }
}

/// <summary>Sends clipboard content in small pieces, so keyboard and mouse messages slip in between.</summary>
public sealed class ClipSender
{
    private const int ChunkSize = 32 * 1024;
    private int _lastId;

    /// <summary>A newer call makes an older one that is still running stop.</summary>
    public async Task SendAsync(SecureChannel ch, byte[] blob, CancellationToken ct)
    {
        int id = Interlocked.Increment(ref _lastId);
        await ch.SendAsync(new ClipBeginMsg((uint)id, blob.Length), ct);
        for (int pos = 0; pos < blob.Length && Volatile.Read(ref _lastId) == id; pos += ChunkSize)
            await ch.SendAsync(new ClipChunkMsg((uint)id, blob.AsSpan(pos, Math.Min(ChunkSize, blob.Length - pos)).ToArray()), ct);
    }
}

/// <summary>Puts received pieces together again. Used from one reader loop.</summary>
public sealed class ClipAssembler(int maxBytes)
{
    private uint _id;
    private int _length = -1;
    private MemoryStream? _data;

    /// <summary>False when the announced content is over the local size limit (it is then ignored).</summary>
    public bool Begin(ClipBeginMsg m)
    {
        _id = m.Id;
        bool ok = m.Length > 0 && m.Length <= maxBytes;
        _length = ok ? m.Length : -1;
        _data = ok ? new MemoryStream() : null; // grows with what really arrives
        return ok;
    }

    /// <summary>Returns the whole content when the last piece arrived, otherwise null.</summary>
    public byte[]? Add(ClipChunkMsg m)
    {
        if (_data is null || m.Id != _id) return null;
        if (_data.Length + m.Data.Length > _length) { _data = null; return null; }
        _data.Write(m.Data);
        if (_data.Length < _length) return null;
        var all = _data.ToArray();
        _data = null;
        return all;
    }
}
