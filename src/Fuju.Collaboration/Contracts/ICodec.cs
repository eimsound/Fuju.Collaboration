namespace Fuju.Collaboration;

/// <summary>Writes values of one type as bytes and reads them back, in a format that both ends know by its name.</summary>
/// <remarks>
/// <para>
/// The same codec serves a reading, an operation's argument and a channel's messages. <see cref="Codecs"/> has the
/// usual ones; an application implements the interface for a format of its own.
/// </para>
/// <para>
/// A codec keeps nothing between calls: it may be called from any thread, and from several at once. Data to decode
/// comes from the other end, so <see cref="Decode"/> checks it rather than trusting it.
/// </para>
/// </remarks>
/// <typeparam name="T">The type of the values.</typeparam>
public interface ICodec<T>
{
    /// <summary>
    /// The name of the format, by which the two ends tell whether they read the same bytes alike. It stays as it is for
    /// as long as the bytes keep their meaning, and changes when they do.
    /// </summary>
    string Format { get; }

    /// <summary>Writes a value.</summary>
    /// <param name="value">The value.</param>
    /// <returns>
    /// An array of its own, which neither the codec nor the caller changes afterwards, so that it can wait for several
    /// receivers without being copied.
    /// </returns>
    /// <exception cref="ArgumentException">The format cannot carry the value.</exception>
    byte[] Encode(T value);

    /// <summary>Reads a value from exactly the bytes <see cref="Encode"/> wrote for it.</summary>
    /// <param name="data">The bytes. The value keeps no part of them, so their memory can be used again at once.</param>
    /// <returns>The value.</returns>
    /// <exception cref="FormatException">The bytes are not a value in this format.</exception>
    T Decode(ReadOnlySpan<byte> data);
}
