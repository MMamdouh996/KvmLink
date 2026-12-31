using System.Buffers.Binary;
using System.Text.Json;
using KvmLink.Core.Config;

namespace KvmLink.Core.Protocol;

public enum PipeFrameType : byte
{
    /// <summary>Agent -> tray: AgentStatus (JSON).</summary>
    Status = 1,
    /// <summary>Tray -> agent: AgentCommand (JSON).</summary>
    Command = 2,
    /// <summary>Tray -> agent: the user copied something (no content yet).</summary>
    ClipOffer = 3,
    /// <summary>Agent -> tray: send the clipboard content now.</summary>
    ClipRequest = 4,
    /// <summary>Both directions: clipboard content (ClipPayload).</summary>
    ClipData = 5,
    /// <summary>Agent -> tray: list of DiscoveredPeer (JSON).</summary>
    Discovered = 6,
}

/// <summary>Frames on the local agent/tray pipe: [i32 length][type][payload].</summary>
public static class PipeFrame
{
    private const int MaxPayload = (ClipboardSettings.LimitMegabytes + 1) * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(ConfigStore.JsonOptions) { WriteIndented = false };

    public static byte[] ToJson<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Json);
    public static T? FromJson<T>(byte[] data) => JsonSerializer.Deserialize<T>(data, Json);

    /// <summary>Not thread-safe: use one writer at a time.</summary>
    public static async Task WriteAsync(Stream s, PipeFrameType type, byte[] payload, CancellationToken ct)
    {
        var header = new byte[5];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        header[4] = (byte)type;
        await s.WriteAsync(header, ct);
        if (payload.Length > 0) await s.WriteAsync(payload, ct);
        await s.FlushAsync(ct);
    }

    public static async Task<(PipeFrameType Type, byte[] Payload)> ReadAsync(Stream s, CancellationToken ct)
    {
        var header = new byte[5];
        await s.ReadExactlyAsync(header, ct);
        int len = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (len is < 0 or > MaxPayload) throw new InvalidDataException($"Bad pipe frame length {len}");
        var payload = new byte[len];
        await s.ReadExactlyAsync(payload, ct);
        return ((PipeFrameType)header[4], payload);
    }
}
