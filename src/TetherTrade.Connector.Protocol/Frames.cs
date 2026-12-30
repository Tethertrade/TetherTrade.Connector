using System.Buffers.Binary;
using System.Text;

namespace TetherTrade.Connector.Protocol;

/// <summary>The frame types of protocol 1 (docs/protocol.md). Frames of the handshake use stream id 0.</summary>
public enum FrameType : byte
{
    Hello = 1,
    Challenge = 2,
    Proof = 3,
    Welcome = 4,
    /// <summary>relay to agent: open a stream to a host and a port.</summary>
    Open = 5,
    Opened = 6,
    Refused = 7,
    Data = 8,
    /// <summary>Credit: the receiver says how many more bytes it can take on a stream.</summary>
    Window = 9,
    /// <summary>Half close: the sender will send no more bytes.</summary>
    Fin = 10,
    /// <summary>Abort a stream.</summary>
    Rst = 11,
    Ping = 12,
    Pong = 13,
    /// <summary>Drain: no new streams, reconnect after the time given.</summary>
    GoAway = 14,
    /// <summary>relay to agent: a person asked this agent to make a new identity key now (only to an agent whose hello offered <see cref="AgentFeatures.RotateKey"/>).</summary>
    RotateRequest = 15,
    /// <summary>agent to relay: the new public key, signed with the old (and with the new, to show the agent holds it). Only when the relay's welcome offered <see cref="AgentFeatures.RotateKey"/>.</summary>
    RotateKey = 16,
    /// <summary>relay to agent: what became of a <see cref="RotateKey"/> (<see cref="RotateOutcome"/>).</summary>
    RotateResult = 17,
}

/// <summary>What the relay tells an agent about the key it offered (<see cref="FrameType.RotateResult"/>).</summary>
public enum RotateOutcome : byte
{
    /// <summary>The platform has the new key and refuses the old one from now on: the agent switches to the new key.</summary>
    Rotated = 0,
    /// <summary>The platform did not take the key (not a valid P-256 key, a signature that does not verify, a key another agent has, the old key again): nothing changed, the agent keeps its key and forgets the new one.</summary>
    Refused = 1,
    /// <summary>The platform has another key for this agent than the one that signed: nothing changed (a stale or repeated rotation).</summary>
    Changed = 2,
    /// <summary>The platform could not do it now (its key store was out of reach): nothing changed, try again later.</summary>
    Unavailable = 3,
}

/// <summary>Why an agent did not open a stream.</summary>
public enum RefusalReason : byte
{
    /// <summary>The target is not in the agent's allowlist.</summary>
    Denied = 1,
    /// <summary>The agent could not connect (refused, no route).</summary>
    Unreachable = 2,
    /// <summary>The name did not resolve.</summary>
    Dns = 3,
    /// <summary>The agent did not connect in time.</summary>
    Timeout = 4,
    /// <summary>The agent's limit of streams or of opens a second.</summary>
    Busy = 5,
    /// <summary>The request was not understood.</summary>
    Protocol = 6,
}

/// <summary>Why a stream was aborted.</summary>
public enum ResetReason : byte
{
    Closed = 0,
    Timeout = 1,
    Error = 2,
    Shutdown = 3,
    Revoked = 4,
    /// <summary>The peer sent more than the credit it had been given.</summary>
    Protocol = 5,
}

/// <summary>Why a session is being drained.</summary>
public enum GoAwayReason : byte
{
    /// <summary>The relay is being deployed: reconnect.</summary>
    Drain = 1,
    /// <summary>The same agent key connected elsewhere.</summary>
    Takeover = 2,
    /// <summary>The connector or the agent was revoked: do not reconnect.</summary>
    Revoked = 3,
    /// <summary>The agent is too old for the relay.</summary>
    UpdateRequired = 4,
    /// <summary>The organization's plan allows no more agents.</summary>
    Plan = 5,
    Protocol = 6,
    /// <summary>The relay does not know this agent.</summary>
    Unknown = 7,
    Shutdown = 8,
}

/// <summary>One frame: <c>type (1) flags (1) stream id (4) length (4)</c> and a payload of at most <see cref="MaxPayload"/> bytes.</summary>
public readonly record struct Frame(FrameType Type, uint StreamId, ReadOnlyMemory<byte> Payload, byte Flags = 0)
{
    public const int HeaderSize = 10;
    /// <summary>The most a frame carries (32 KiB). The hello may be larger, up to <see cref="MaxControlPayload"/>.</summary>
    public const int MaxPayload = 32 * 1024;
    public const int MaxControlPayload = 256 * 1024;

    public static Frame Control(FrameType type, ReadOnlyMemory<byte> payload) => new(type, 0, payload);

    /// <summary>The frame as bytes, header first (one WebSocket message).</summary>
    public byte[] ToBytes()
    {
        var bytes = new byte[HeaderSize + Payload.Length];
        bytes[0] = (byte)Type;
        bytes[1] = Flags;
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(2), StreamId);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(6), (uint)Payload.Length);
        Payload.Span.CopyTo(bytes.AsSpan(HeaderSize));
        return bytes;
    }

    /// <summary>Reads one frame from a complete message. The payload is a copy: the caller may reuse the buffer.</summary>
    public static Frame Parse(ReadOnlySpan<byte> message)
    {
        if (message.Length < HeaderSize) throw new ProtocolViolationException("A frame is shorter than its header.");
        var type = (FrameType)message[0];
        if (type is < FrameType.Hello or > FrameType.RotateResult) throw new ProtocolViolationException($"Unknown frame type {message[0]}.");
        var streamId = BinaryPrimitives.ReadUInt32BigEndian(message[2..]);
        var length = BinaryPrimitives.ReadUInt32BigEndian(message[6..]);
        if (length != message.Length - HeaderSize) throw new ProtocolViolationException("A frame's length does not match its message.");
        var max = type is FrameType.Hello or FrameType.Welcome or FrameType.Challenge ? MaxControlPayload : MaxPayload;
        if (length > max) throw new ProtocolViolationException("A frame is larger than the protocol allows.");
        return new Frame(type, streamId, message[HeaderSize..].ToArray(), message[1]);
    }
}

/// <summary>The peer broke the protocol (a malformed frame, credit that was not given, a stream id it may not use).</summary>
public sealed class ProtocolViolationException(string message) : IOException(message);

/// <summary>The small binary payloads of the frames that are not JSON.</summary>
internal static class Payloads
{
    public static byte[] Window(uint credit) { var b = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, credit); return b; }
    public static uint ReadWindow(ReadOnlySpan<byte> p) => p.Length == 4 ? BinaryPrimitives.ReadUInt32BigEndian(p) : throw new ProtocolViolationException("A window frame is not four bytes.");

    public static byte[] WithReason(byte reason, string? text)
    {
        var shown = text is { Length: > 200 } ? text[..200] : text;
        var t = shown is null ? [] : Encoding.UTF8.GetBytes(shown);
        var b = new byte[1 + t.Length]; b[0] = reason; t.CopyTo(b, 1); return b;
    }

    public static (byte Reason, string Text) ReadReason(ReadOnlySpan<byte> p) =>
        p.Length == 0 ? ((byte)0, "") : (p[0], Encoding.UTF8.GetString(p[1..]));

    public static byte[] GoAway(GoAwayReason reason, TimeSpan reconnectAfter)
    {
        var b = new byte[5]; b[0] = (byte)reason;
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(1), (uint)Math.Clamp(reconnectAfter.TotalMilliseconds, 0, uint.MaxValue));
        return b;
    }

    public static byte[] RotateResult(RotateOutcome outcome, string? text) => WithReason((byte)outcome, text);

    public static (RotateOutcome Outcome, string Text) ReadRotateResult(ReadOnlySpan<byte> p)
    {
        if (p.Length == 0) throw new ProtocolViolationException("A rotate result is empty.");
        var (outcome, text) = ReadReason(p);
        return (Enum.IsDefined((RotateOutcome)outcome) ? (RotateOutcome)outcome : throw new ProtocolViolationException("A rotate result names an outcome that does not exist."), text);
    }

    public static (GoAwayReason Reason, TimeSpan After) ReadGoAway(ReadOnlySpan<byte> p) =>
        p.Length == 5 ? ((GoAwayReason)p[0], TimeSpan.FromMilliseconds(BinaryPrimitives.ReadUInt32BigEndian(p[1..]))) : (GoAwayReason.Protocol, TimeSpan.Zero);
}
