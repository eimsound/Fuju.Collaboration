using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Fuju.Collaboration;

/// <summary>The codecs for truth values, numbers, text, bytes and JSON.</summary>
/// <remarks>
/// None of them carries <see langword="null"/>, except <see cref="Json"/> for a nullable value type: encoding one throws
/// <see cref="ArgumentNullException"/>.
/// </remarks>
public static class Codecs
{
    /// <summary>
    /// <see langword="false"/> or <see langword="true"/> in one byte, 0 or 1. The format is <c>bool8</c>. No other byte
    /// is a value.
    /// </summary>
    public static ICodec<bool> Boolean => BooleanCodec.Instance;

    /// <summary>A 32-bit integer in four bytes, the least significant first. The format is <c>int32-le</c>.</summary>
    public static ICodec<int> Int32 => Int32Codec.Instance;

    /// <summary>A 64-bit integer in eight bytes, the least significant first. The format is <c>int64-le</c>.</summary>
    public static ICodec<long> Int64 => Int64Codec.Instance;

    /// <summary>
    /// A 64-bit floating-point number (IEEE 754) in eight bytes, the least significant first. The format is
    /// <c>float64-le</c>. Every value keeps its bits, infinities and NaN too: whoever uses a number from the other end
    /// refuses those it has no use for.
    /// </summary>
    public static ICodec<double> Double => DoubleCodec.Instance;

    /// <summary>
    /// Text as UTF-8, without a byte order mark. The format is <c>utf-8</c>. Nothing is replaced on the way: text with
    /// half a surrogate pair cannot be encoded, and bytes that are not UTF-8 cannot be decoded.
    /// </summary>
    public static ICodec<string> String => StringCodec.Instance;

    /// <summary>
    /// Bytes as they are. The format is <c>bytes</c>. Both directions copy, so changing one array never changes another.
    /// </summary>
    public static ICodec<byte[]> Bytes => BytesCodec.Instance;

    /// <summary>
    /// JSON, as the serializer the compiler generated for <typeparamref name="T"/> writes it (a
    /// <see cref="System.Text.Json.Serialization.JsonSerializerContext"/>), without reflection.
    /// </summary>
    /// <remarks>
    /// A JSON <c>null</c> is not a value of a reference type here, whether or not the application's type is marked
    /// nullable, since the mark does not exist at run time. To send that there is nothing, use a type that says so.
    /// </remarks>
    /// <typeparam name="T">The type of the values.</typeparam>
    /// <param name="type">How the type is written, from the application's context.</param>
    /// <param name="format">
    /// The name of the format, the same on both ends. Give a new one when the shape changes so that the other end can no
    /// longer read it: <c>note/1</c>, then <c>note/2</c>.
    /// </param>
    /// <exception cref="ArgumentException"><paramref name="format"/> is empty.</exception>
    public static ICodec<T> Json<T>(JsonTypeInfo<T> type, string format)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentException.ThrowIfNullOrWhiteSpace(format);
        return new JsonCodec<T>(type, format);
    }

    private static void Require(ReadOnlySpan<byte> data, int length, string format)
    {
        if (data.Length != length)
            throw new FormatException($"The length in bytes of a value in the format {format} is {length}, not {data.Length}.");
    }

    // Each has its instance in a class of its own, so that an application keeps only those it uses.

    private sealed class BooleanCodec : ICodec<bool>
    {
        public static readonly BooleanCodec Instance = new();

        public string Format => "bool8";

        public byte[] Encode(bool value) => [value ? (byte)1 : (byte)0];

        public bool Decode(ReadOnlySpan<byte> data)
        {
            Require(data, sizeof(bool), Format);
            return data[0] switch
            {
                0 => false,
                1 => true,
                _ => throw new FormatException($"A value in the format {Format} is 0 or 1, not {data[0]}."),
            };
        }
    }

    private sealed class Int32Codec : ICodec<int>
    {
        public static readonly Int32Codec Instance = new();

        public string Format => "int32-le";

        public byte[] Encode(int value)
        {
            var data = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(data, value);
            return data;
        }

        public int Decode(ReadOnlySpan<byte> data)
        {
            Require(data, sizeof(int), Format);
            return BinaryPrimitives.ReadInt32LittleEndian(data);
        }
    }

    private sealed class Int64Codec : ICodec<long>
    {
        public static readonly Int64Codec Instance = new();

        public string Format => "int64-le";

        public byte[] Encode(long value)
        {
            var data = new byte[sizeof(long)];
            BinaryPrimitives.WriteInt64LittleEndian(data, value);
            return data;
        }

        public long Decode(ReadOnlySpan<byte> data)
        {
            Require(data, sizeof(long), Format);
            return BinaryPrimitives.ReadInt64LittleEndian(data);
        }
    }

    private sealed class DoubleCodec : ICodec<double>
    {
        public static readonly DoubleCodec Instance = new();

        public string Format => "float64-le";

        public byte[] Encode(double value)
        {
            var data = new byte[sizeof(double)];
            BinaryPrimitives.WriteDoubleLittleEndian(data, value);
            return data;
        }

        public double Decode(ReadOnlySpan<byte> data)
        {
            Require(data, sizeof(double), Format);
            return BinaryPrimitives.ReadDoubleLittleEndian(data);
        }
    }

    private sealed class StringCodec : ICodec<string>
    {
        public static readonly StringCodec Instance = new();

        private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        public string Format => "utf-8";

        public byte[] Encode(string value)
        {
            ArgumentNullException.ThrowIfNull(value);
            return Strict.GetBytes(value);
        }

        public string Decode(ReadOnlySpan<byte> data)
        {
            try
            {
                return Strict.GetString(data);
            }
            catch (DecoderFallbackException e)
            {
                throw new FormatException("The text is not UTF-8.", e);
            }
        }
    }

    private sealed class BytesCodec : ICodec<byte[]>
    {
        public static readonly BytesCodec Instance = new();

        public string Format => "bytes";

        public byte[] Encode(byte[] value)
        {
            ArgumentNullException.ThrowIfNull(value);
            return value.AsSpan().ToArray();
        }

        public byte[] Decode(ReadOnlySpan<byte> data) => data.ToArray();
    }

    private sealed class JsonCodec<T>(JsonTypeInfo<T> type, string format) : ICodec<T>
    {
        public string Format => format;

        public byte[] Encode(T value)
        {
            if (!typeof(T).IsValueType)
                ArgumentNullException.ThrowIfNull(value);
            return JsonSerializer.SerializeToUtf8Bytes(value, type);
        }

        public T Decode(ReadOnlySpan<byte> data)
        {
            T? value;
            try
            {
                value = JsonSerializer.Deserialize(data, type);
            }
            catch (JsonException e)
            {
                throw new FormatException($"The JSON is not a value in the format {format}.", e);
            }

            if (value is null && !typeof(T).IsValueType)
                throw new FormatException($"The JSON is null, which is not a value in the format {format}.");
            return value!;
        }
    }
}
