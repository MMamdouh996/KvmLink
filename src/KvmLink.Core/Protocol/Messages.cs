using KvmLink.Core.Config;

namespace KvmLink.Core.Protocol;

public enum MsgType : byte
{
    Hello = 1,
    Activate = 2,
    Deactivate = 3,
    MouseMove = 4,
    MouseButton = 5,
    MouseWheel = 6,
    Key = 7,
    ReleaseAll = 8,
    SendSas = 9,
    ReturnControl = 10,
    Ping = 11,
    Pong = 12,
    SetExits = 13,
    Text = 14,
    ClipBegin = 15,
    ClipChunk = 16,
    Lock = 17,
    MousePosition = 18,
}

public enum MouseBtn : byte { Left = 1, Right = 2, Middle = 3, X1 = 4, X2 = 5 }

public abstract record Msg;

/// <summary>Exchanged right after the handshake (both directions).</summary>
public sealed record HelloMsg(int Version, string MachineName) : Msg;

/// <summary>Master -> slave: you now own the input. The cursor enters at <paramref name="Edge"/>, <paramref name="Ratio"/> along it
/// (Edge None = centre of the slave's primary monitor). <paramref name="Exits"/> are the edges that lead to another PC.
/// <paramref name="Epoch"/> identifies this activation; mouse moves and returns of an older one are ignored.</summary>
public sealed record ActivateMsg(ScreenEdge Edge, float Ratio, EdgeSet Exits, uint Epoch) : Msg;

/// <summary>Master -> slave: a neighbour came online or went offline while this slave is active.</summary>
public sealed record SetExitsMsg(EdgeSet Exits) : Msg;

public sealed record DeactivateMsg() : Msg;

/// <summary>Total movement since the activation. Because totals are sent instead of steps, a lost, repeated or
/// late UDP packet does no harm: the next one contains everything.</summary>
public sealed record MouseMoveMsg(uint Epoch, uint Seq, int TotalX, int TotalY) : Msg;

/// <summary>Mouse mirroring: put the cursor at this place, as a fraction (0 to 1) of the whole desktop.</summary>
public sealed record MousePositionMsg(float X, float Y) : Msg;

public sealed record MouseButtonMsg(MouseBtn Button, bool Down) : Msg;
public sealed record MouseWheelMsg(int Delta, bool Horizontal) : Msg;

/// <summary>Scan 0 = inject by virtual key.</summary>
public sealed record KeyMsg(ushort Vk, ushort Scan, bool Extended, bool Down) : Msg;

/// <summary>Type this text as Unicode characters (macros).</summary>
public sealed record TextMsg(string Text) : Msg;

public sealed record ReleaseAllMsg() : Msg;

/// <summary>Master -> slave: generate a real Ctrl+Alt+Del on the slave.</summary>
public sealed record SendSasMsg() : Msg;

/// <summary>Master -> slave: show the lock screen.</summary>
public sealed record LockMsg() : Msg;

/// <summary>Slave -> master: the cursor left through an exit edge, <paramref name="Ratio"/> along it.</summary>
public sealed record ReturnControlMsg(ScreenEdge Edge, float Ratio, uint Epoch) : Msg;

/// <summary>Master -> slave, over TCP and (as a probe) over UDP.</summary>
public sealed record PingMsg(long Ticks) : Msg;

/// <summary><paramref name="LastUdp"/> = highest UDP packet number that reached the slave; tells the master whether UDP works.</summary>
public sealed record PongMsg(long Ticks, ulong LastUdp) : Msg;

/// <summary>Clipboard transfer (both directions): one ClipBegin, then ClipChunks with the same id until Length bytes arrived.</summary>
public sealed record ClipBeginMsg(uint Id, int Length) : Msg;
public sealed record ClipChunkMsg(uint Id, byte[] Data) : Msg;

public static class MsgCodec
{
    public const int ProtocolVersion = 3;

    public static byte[] Encode(Msg msg)
    {
        using var ms = new MemoryStream(32);
        using var w = new BinaryWriter(ms);
        switch (msg)
        {
            case HelloMsg m: w.Write((byte)MsgType.Hello); w.Write(m.Version); w.Write(m.MachineName); break;
            case ActivateMsg m: w.Write((byte)MsgType.Activate); w.Write((byte)m.Edge); w.Write(m.Ratio); w.Write((byte)m.Exits); w.Write(m.Epoch); break;
            case SetExitsMsg m: w.Write((byte)MsgType.SetExits); w.Write((byte)m.Exits); break;
            case DeactivateMsg: w.Write((byte)MsgType.Deactivate); break;
            case MouseMoveMsg m: w.Write((byte)MsgType.MouseMove); w.Write(m.Epoch); w.Write(m.Seq); w.Write(m.TotalX); w.Write(m.TotalY); break;
            case MouseButtonMsg m: w.Write((byte)MsgType.MouseButton); w.Write((byte)m.Button); w.Write(m.Down); break;
            case MouseWheelMsg m: w.Write((byte)MsgType.MouseWheel); w.Write(m.Delta); w.Write(m.Horizontal); break;
            case KeyMsg m: w.Write((byte)MsgType.Key); w.Write(m.Vk); w.Write(m.Scan); w.Write(m.Extended); w.Write(m.Down); break;
            case TextMsg m: w.Write((byte)MsgType.Text); w.Write(m.Text); break;
            case ReleaseAllMsg: w.Write((byte)MsgType.ReleaseAll); break;
            case SendSasMsg: w.Write((byte)MsgType.SendSas); break;
            case LockMsg: w.Write((byte)MsgType.Lock); break;
            case MousePositionMsg m: w.Write((byte)MsgType.MousePosition); w.Write(m.X); w.Write(m.Y); break;
            case ReturnControlMsg m: w.Write((byte)MsgType.ReturnControl); w.Write((byte)m.Edge); w.Write(m.Ratio); w.Write(m.Epoch); break;
            case PingMsg m: w.Write((byte)MsgType.Ping); w.Write(m.Ticks); break;
            case PongMsg m: w.Write((byte)MsgType.Pong); w.Write(m.Ticks); w.Write(m.LastUdp); break;
            case ClipBeginMsg m: w.Write((byte)MsgType.ClipBegin); w.Write(m.Id); w.Write(m.Length); break;
            case ClipChunkMsg m: w.Write((byte)MsgType.ClipChunk); w.Write(m.Id); w.Write(m.Data.Length); w.Write(m.Data); break;
            default: throw new ArgumentException($"Unknown message {msg.GetType().Name}");
        }
        w.Flush();
        return ms.ToArray();
    }

    public static Msg Decode(byte[] data)
    {
        using var r = new BinaryReader(new MemoryStream(data));
        var type = (MsgType)r.ReadByte();
        return type switch
        {
            MsgType.Hello => new HelloMsg(r.ReadInt32(), r.ReadString()),
            MsgType.Activate => new ActivateMsg((ScreenEdge)r.ReadByte(), r.ReadSingle(), (EdgeSet)r.ReadByte(), r.ReadUInt32()),
            MsgType.SetExits => new SetExitsMsg((EdgeSet)r.ReadByte()),
            MsgType.Deactivate => new DeactivateMsg(),
            MsgType.MouseMove => new MouseMoveMsg(r.ReadUInt32(), r.ReadUInt32(), r.ReadInt32(), r.ReadInt32()),
            MsgType.MouseButton => new MouseButtonMsg((MouseBtn)r.ReadByte(), r.ReadBoolean()),
            MsgType.MouseWheel => new MouseWheelMsg(r.ReadInt32(), r.ReadBoolean()),
            MsgType.Key => new KeyMsg(r.ReadUInt16(), r.ReadUInt16(), r.ReadBoolean(), r.ReadBoolean()),
            MsgType.Text => new TextMsg(r.ReadString()),
            MsgType.ReleaseAll => new ReleaseAllMsg(),
            MsgType.SendSas => new SendSasMsg(),
            MsgType.Lock => new LockMsg(),
            MsgType.MousePosition => new MousePositionMsg(r.ReadSingle(), r.ReadSingle()),
            MsgType.ReturnControl => new ReturnControlMsg((ScreenEdge)r.ReadByte(), r.ReadSingle(), r.ReadUInt32()),
            MsgType.Ping => new PingMsg(r.ReadInt64()),
            MsgType.Pong => new PongMsg(r.ReadInt64(), r.ReadUInt64()),
            MsgType.ClipBegin => new ClipBeginMsg(r.ReadUInt32(), r.ReadInt32()),
            MsgType.ClipChunk => new ClipChunkMsg(r.ReadUInt32(), ReadBlock(r)),
            _ => throw new InvalidDataException($"Unknown message type {(byte)type}"),
        };
    }

    private static byte[] ReadBlock(BinaryReader r)
    {
        int len = r.ReadInt32();
        if (len < 0 || len > r.BaseStream.Length - r.BaseStream.Position) throw new InvalidDataException("Bad block length");
        return r.ReadBytes(len);
    }
}
