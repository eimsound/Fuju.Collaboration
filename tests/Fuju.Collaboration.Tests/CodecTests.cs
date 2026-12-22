using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fuju.Collaboration.Tests;

/// <summary>
/// The built-in formats as the other end meets them, on another system or in another version: a name always means the
/// same bytes, and what is not a value is refused rather than guessed at.
/// </summary>
[TestClass]
public sealed partial class CodecTests
{
    private static readonly ICodec<Step> Steps = Codecs.Json(Shapes.Default.Step, "step/1");

    [TestMethod]
    public void AFormatKeepsItsNameAndItsBytes()
    {
        Check(Codecs.Boolean, "bool8", false, "00");
        Check(Codecs.Boolean, "bool8", true, "01");
        Check(Codecs.Int32, "int32-le", 0x01020304, "04030201");
        Check(Codecs.Int64, "int64-le", 0x0102030405060708, "0807060504030201");
        Check(Codecs.Double, "float64-le", 0.1, "9A9999999999B93F");
        Check(Codecs.String, "utf-8", "\uFEFFé😀", "EFBBBFC3A9F09F9880"); // A byte order mark is neither added nor taken away.

        static void Check<T>(ICodec<T> codec, string format, T value, string bytes)
        {
            Assert.AreEqual(format, codec.Format);
            Assert.AreEqual(bytes, Convert.ToHexString(codec.Encode(value)));
            Assert.AreEqual(value, codec.Decode(Convert.FromHexString(bytes)));
        }
    }

    [TestMethod]
    public void WhatIsNotAValueIsRefused()
    {
        Check(Codecs.Boolean, [], [2], [0, 1]);
        Check(Codecs.Int32, new byte[3], new byte[5]);
        Check(Codecs.Int64, new byte[7], new byte[9]);
        Check(Codecs.Double, new byte[7], new byte[9]);
        Check(Codecs.String, [(byte)'a', 0xFF]);
        Check(Steps, "{"u8.ToArray(), "null"u8.ToArray());
        Assert.Throws<ArgumentException>(() => Codecs.String.Encode("a\uD83D")); // Half a surrogate pair.
        Assert.ThrowsExactly<ArgumentNullException>(() => Steps.Encode(null!));

        static void Check<T>(ICodec<T> codec, params byte[][] refused)
        {
            foreach (byte[] data in refused)
                Assert.ThrowsExactly<FormatException>(() => codec.Decode(data), $"{codec.Format} {Convert.ToHexString(data)}");
        }
    }

    [TestMethod]
    public void BytesAreCopiedBothWays()
    {
        byte[] mine = [1, 2, 3];
        byte[] sent = Codecs.Bytes.Encode(mine);
        byte[] received = Codecs.Bytes.Decode(sent);
        mine[0] = 9;
        sent[1] = 9;
        Assert.AreEqual(("bytes", "010903", "010203"), (Codecs.Bytes.Format, Convert.ToHexString(sent), Convert.ToHexString(received)));
    }

    [TestMethod]
    public void JsonNeedsNoReflection()
    {
        Assert.IsFalse(JsonSerializer.IsReflectionEnabledByDefault, "With reflection to fall back on, this test shows nothing.");
        byte[] json = """{"Amount":1}"""u8.ToArray();
        Assert.AreEqual("step/1", Steps.Format);
        CollectionAssert.AreEqual(json, Steps.Encode(new Step(1)));
        Assert.AreEqual(new Step(1), Steps.Decode(json));
    }

    private sealed record Step(int Amount);

    [JsonSerializable(typeof(Step))]
    private sealed partial class Shapes : JsonSerializerContext;
}
