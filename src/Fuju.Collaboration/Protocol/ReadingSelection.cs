using System.Buffers.Binary;
using System.Text;
using System.Text.Unicode;

namespace Fuju.Collaboration;

/// <summary>
/// The targets still watched when joining. A null payload asks for all readings, an empty one for none.
/// Each entry is an eight-byte watch number and a four-byte length followed by that many bytes of UTF-8.
/// </summary>
internal static class ReadingSelection
{
    public const int Limit = 4096;
    private const int Header = sizeof(long) + sizeof(int);
    private static readonly UTF8Encoding Encoding = new(false, true);

    // A session counts the bytes as watches come and go. Only a join needs the actual list.
    internal static int Measure(string target) => checked(Header + Encoding.GetByteCount(target));

    public static byte[] Write(IReadOnlyDictionary<string, long> targets)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(targets.Count, Limit);
        int size = 0;
        foreach (string target in targets.Keys)
            size = checked(size + Measure(target));

        byte[] bytes = new byte[size];
        Span<byte> rest = bytes;
        foreach ((string target, long id) in targets)
        {
            BinaryPrimitives.WriteInt64LittleEndian(rest, id);
            int length = Encoding.GetBytes(target, rest[Header..]);
            BinaryPrimitives.WriteInt32LittleEndian(rest[sizeof(long)..], length);
            rest = rest[(Header + length)..];
        }
        return bytes;
    }

    public static Dictionary<string, long> Read(byte[] data)
    {
        var targets = new Dictionary<string, long>(StringComparer.Ordinal);
        var numbers = new HashSet<long>();
        ReadOnlySpan<byte> rest = data;
        while (!rest.IsEmpty)
        {
            if (rest.Length < Header || targets.Count == Limit)
                throw new InvalidDataException("The list of readings is too long or incomplete.");
            long id = BinaryPrimitives.ReadInt64LittleEndian(rest);
            int length = BinaryPrimitives.ReadInt32LittleEndian(rest[sizeof(long)..]);
            rest = rest[Header..];
            if (id <= 0 || !numbers.Add(id) || length <= 0 || length > rest.Length || !Utf8.IsValid(rest[..length]) ||
                !targets.TryAdd(Encoding.GetString(rest[..length]), id))
                throw new InvalidDataException("A watch has an invalid name or number.");
            rest = rest[length..];
        }
        return targets;
    }
}
