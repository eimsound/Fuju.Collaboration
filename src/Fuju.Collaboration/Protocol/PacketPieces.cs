using System.Buffers;

namespace Fuju.Collaboration;

/// <summary>
/// A long packet of the application on its way out: its message in pieces, each a message of its own, so that other
/// packets can go between them. A piece is a byte that says where it belongs and the next bytes of the packet's message.
/// </summary>
/// <remarks>The first byte of a whole packet is the version of <see cref="PacketFormat"/>, which is never one of these.</remarks>
internal sealed class PacketCutter(Packet packet, int size)
{
    internal const byte First = 0xFD;
    internal const byte Middle = 0xFE;
    internal const byte Last = 0xFF;

    /// <summary>
    /// The length of a piece. A packet up to this length goes out whole. It is what another packet may have to wait for,
    /// about a hundredth of a second on a connection of ten megabits.
    /// </summary>
    internal const int PieceBytes = 16 * 1024;

    private byte[]? _message;
    private int _sent;

    /// <summary>The length of the piece that <see cref="Next"/> cuts.</summary>
    internal int NextBytes => Math.Min(PieceBytes, size - _sent + 1);

    /// <summary>The next piece is the last one.</summary>
    internal bool IsAtLast => size - _sent < PieceBytes;

    internal byte[] Next()
    {
        _message ??= PacketFormat.Write(packet);
        byte[] piece = new byte[NextBytes];
        piece[0] = _sent == 0 ? First : IsAtLast ? Last : Middle;
        _message.AsSpan(_sent, piece.Length - 1).CopyTo(piece.AsSpan(1));
        _sent += piece.Length - 1;
        return piece;
    }
}

/// <summary>
/// Puts the pieces that arrive together again. There is one unfinished packet at a time, and never more of it than a
/// message of the connection may have. One that is not finished before the next one begins was taken back by the other side.
/// </summary>
internal sealed class PacketJoiner(int maxMessageBytes)
{
    private ArrayBufferWriter<byte>? _message;

    internal static bool IsPiece(ReadOnlySpan<byte> message) => !message.IsEmpty && message[0] >= PacketCutter.First;

    /// <summary>The packet if this was its last piece.</summary>
    /// <exception cref="InvalidDataException">The pieces do not make a message of the application.</exception>
    internal Packet? Add(ReadOnlySpan<byte> piece)
    {
        if (piece[0] == PacketCutter.First)
            _message = new ArrayBufferWriter<byte>(PacketCutter.PieceBytes);
        if (_message is null || piece.Length == 1 || piece.Length - 1 > maxMessageBytes - _message.WrittenCount)
            throw new InvalidDataException("The piece belongs to no packet, or makes it too long.");
        _message.Write(piece[1..]);
        if (piece[0] != PacketCutter.Last)
            return null;

        Packet packet = PacketFormat.Read(_message.WrittenSpan);
        _message = null;
        return Link.IsOfApplication(packet)
            ? packet
            : throw new InvalidDataException("Only the messages of the application come in pieces.");
    }
}
