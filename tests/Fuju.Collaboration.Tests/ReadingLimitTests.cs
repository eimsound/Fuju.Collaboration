using static Fuju.Collaboration.Tests.CounterRoom;

namespace Fuju.Collaboration.Tests;

/// <summary>A number whose message outgrows what one person's connection carries, while another's still carries it.</summary>
[TestClass]
public sealed class ReadingLimitTests
{
    // Room for the handshake and a small number.
    private const int Narrow = 256;
    private const int TooLong = 1000;

    // The number A had before would pass for the number as it is now, so it goes. A stays, and can still press.
    [TestMethod]
    public async Task ANumberTooLongForOneConnectionIsGoneThereUntilItFitsAgain()
    {
        await using var room = new CounterRoom(codec: new Tally());
        Log<Exception> faults = room.ExpectFaults();
        Person a = await room.JoinAsync("A", maxMessageBytes: Narrow), b = await room.JoinAsync("B");

        room.Turn(TooLong);
        await room.Until(() => a.Sees(null) && b.Sees(TooLong));
        Receipt reply = await Soon(a.Press().Completion);
        Assert.AreEqual(Outcome.Applied, reply.Outcome);
        Assert.IsNull(reply.RequiredVersion, "A cannot wait for a reading its connection does not carry.");
        await room.Until(() => b.Sees(TooLong + 1));
        room.Turn(2);
        await room.Until(() => a.Sees(2) && b.Sees(2));

        CollectionAssert.AreEqual(new int?[] { 0, null, 2 }, a.Shown.Items);
        CollectionAssert.AreEqual(new int?[] { 0, TooLong, TooLong + 1, 2 }, b.Shown.Items);
        Assert.IsEmpty(a.Losses.Items);
        Assert.IsNotEmpty(faults.Items, "The application was not told that A goes without the number.");
    }

    [TestMethod]
    public async Task WhoeverJoinsOrReturnsWhileTheNumberIsTooLongSeesItOnceItFits()
    {
        await using var room = new CounterRoom(codec: new Tally());
        Log<Exception> faults = room.ExpectFaults();
        room.Turn(TooLong);
        Person a = await room.JoinAsync("A", maxMessageBytes: Narrow);
        room.Turn(3);
        await room.Until(() => a.Sees(3));

        await a.Wire.CutAsync();
        await room.Until(() => a.Losses.Items.Length == 1);
        room.Turn(TooLong);
        await room.ReturnAsync(a, Narrow);
        Assert.IsFalse(a.Count.Available, "What A saw before the loss is not the number any more.");
        room.Turn(2);
        await room.Until(() => a.Sees(2));

        CollectionAssert.AreEqual(new int?[] { null, 3, null, 2 }, a.Shown.Items);
        Assert.HasCount(1, a.Losses.Items);
        Assert.IsNotEmpty(faults.Items);
    }

    // Writes a number as that many bytes.
    private sealed class Tally : ICodec<int>
    {
        public string Format => "tally";

        public byte[] Encode(int value) => new byte[value];

        public int Decode(ReadOnlySpan<byte> data) => data.Length;
    }
}
