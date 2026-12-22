using System.Buffers.Binary;
using System.Text;
using System.Text.Unicode;

namespace Fuju.Collaboration;

/// <summary>
/// A <see cref="Packet"/> as the bytes of one message, little endian. A byte each for the version of this format, the kind
/// and the outcome. Eight bytes each for the id, the version and the order. Then the target, the name, the actor, the
/// detail and the data, each as its length in four bytes and its bytes, with text in UTF-8.
/// </summary>
/// <remarks>
/// A detail or data that is null has the length -1, which tells it from an empty one. The parts fill the message exactly,
/// so one that was cut, joined to another or damaged in its lengths is recognised.
/// </remarks>
internal static class PacketFormat
{
    private const byte Version = 2;
    private const int NumbersStart = 3;
    private const int PartsStart = NumbersStart + (3 * sizeof(long));
    private const int Parts = 5;

    /// <summary>The length of the message <see cref="Write"/> makes of a packet.</summary>
    internal static long Measure(Packet packet) =>
        PartsStart + (Parts * sizeof(int))
        + (long)Encoding.UTF8.GetByteCount(packet.Target)
        + Encoding.UTF8.GetByteCount(packet.Name)
        + Encoding.UTF8.GetByteCount(packet.Actor)
        + (packet.Detail is null ? 0 : Encoding.UTF8.GetByteCount(packet.Detail))
        + (packet.Data?.Length ?? 0);

    /// <summary>The packet as a message of its own.</summary>
    internal static byte[] Write(Packet packet)
    {
        byte[] message = new byte[Measure(packet)];
        message[0] = Version;
        message[1] = (byte)packet.Kind;
        message[2] = (byte)packet.Outcome;
        Span<byte> numbers = message.AsSpan(NumbersStart);
        BinaryPrimitives.WriteInt64LittleEndian(numbers, packet.Id);
        BinaryPrimitives.WriteInt64LittleEndian(numbers[sizeof(long)..], packet.Version);
        BinaryPrimitives.WriteInt64LittleEndian(numbers[(2 * sizeof(long))..], packet.Order);

        Span<byte> rest = message.AsSpan(PartsStart);
        WriteText(ref rest, packet.Target);
        WriteText(ref rest, packet.Name);
        WriteText(ref rest, packet.Actor);
        WriteText(ref rest, packet.Detail);
        BinaryPrimitives.WriteInt32LittleEndian(rest, packet.Data?.Length ?? -1);
        packet.Data.CopyTo(rest[sizeof(int)..]);
        return message;
    }

    /// <summary>The packet in a message, which keeps nothing of the message's memory.</summary>
    /// <exception cref="InvalidDataException">The message is not a packet in this version of the format.</exception>
    internal static Packet Read(ReadOnlySpan<byte> message)
    {
        if (message.Length < PartsStart)
            throw new InvalidDataException("The message is too short for a packet.");
        if (message[0] != Version)
            throw new InvalidDataException($"The message has version {message[0]} of the packet format. This side reads version {Version}.");
        if (message[1] > (byte)Kind.Publish || message[2] > (byte)Outcome.Failed)
            throw new InvalidDataException("The message has a kind or an outcome that does not exist.");

        ReadOnlySpan<byte> numbers = message[NumbersStart..];
        ReadOnlySpan<byte> rest = message[PartsStart..];
        string target = ReadText(ref rest) ?? throw Missing();
        string name = ReadText(ref rest) ?? throw Missing();
        string actor = ReadText(ref rest) ?? throw Missing();
        string? detail = ReadText(ref rest);
        byte[]? data = ReadPart(ref rest, out ReadOnlySpan<byte> bytes) ? bytes.ToArray() : null;
        if (!rest.IsEmpty)
            throw new InvalidDataException("The message goes on after the packet.");

        return new Packet(
            (Kind)message[1],
            target,
            name,
            actor,
            BinaryPrimitives.ReadInt64LittleEndian(numbers),
            BinaryPrimitives.ReadInt64LittleEndian(numbers[sizeof(long)..]),
            BinaryPrimitives.ReadInt64LittleEndian(numbers[(2 * sizeof(long))..]),
            (Outcome)message[2],
            detail,
            data);
    }

    private static void WriteText(ref Span<byte> rest, string? text)
    {
        int length = text is null ? -1 : Encoding.UTF8.GetBytes(text, rest[sizeof(int)..]);
        BinaryPrimitives.WriteInt32LittleEndian(rest, length);
        rest = rest[(sizeof(int) + Math.Max(length, 0))..];
    }

    private static string? ReadText(ref ReadOnlySpan<byte> rest)
    {
        if (!ReadPart(ref rest, out ReadOnlySpan<byte> bytes))
            return null;
        return Utf8.IsValid(bytes)
            ? Encoding.UTF8.GetString(bytes)
            : throw new InvalidDataException("The message has text that is not UTF-8.");
    }

    // False for a part that is null.
    private static bool ReadPart(ref ReadOnlySpan<byte> rest, out ReadOnlySpan<byte> bytes)
    {
        bytes = default;
        if (rest.Length < sizeof(int))
            throw new InvalidDataException("The message ends inside the packet.");
        int length = BinaryPrimitives.ReadInt32LittleEndian(rest);
        rest = rest[sizeof(int)..];
        if (length == -1)
            return false;
        if (length < 0 || length > rest.Length)
            throw new InvalidDataException("The message has a part of an impossible length.");
        bytes = rest[..length];
        rest = rest[length..];
        return true;
    }

    private static InvalidDataException Missing() => new("The message has no target, name or actor.");
}
