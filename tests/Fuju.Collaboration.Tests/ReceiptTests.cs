using static Fuju.Collaboration.Tests.CounterRoom;

namespace Fuju.Collaboration.Tests;

/// <summary>
/// Someone with several requests open at once can tell which of them a receipt is for, however it ended. The session's
/// event says so just as the request's own task does.
/// </summary>
[TestClass]
public sealed class ReceiptTests
{
    private const string Other = "other";
    private const string Set = "set";

    // Two objects with an operation of the same name, two operations of one object, and one of them twice.
    private static readonly (string Target, string Action)[] Asked = [(Target, Add), (Other, Add), (Target, Set), (Target, Add)];

    // All four are on their way before the first answer comes, and the host says yes and no in turn.
    [TestMethod]
    public async Task TheHostsYesAndNoEachFindTheirRequest()
    {
        await using var room = Open();
        Person a = await room.JoinAsync("A");
        a.Wire.ToHost.Hold();
        Request[] requests = AskAll(a);
        a.Wire.ToHost.Release();
        await CheckAsync(room, a, requests, Outcome.Applied, Outcome.Rejected);
    }

    // Without a number the names are all there is to go by.
    [TestMethod]
    public async Task ARequestThatWasNeverSentIsKnownByItsTargetAndAction()
    {
        await using var room = Open();
        Person a = await room.JoinAsync("A");
        await a.Wire.CutAsync();
        await room.Until(() => a.Losses.Items.Length == 1);

        Request[] requests = AskAll(a);
        Assert.IsTrue(requests.All(request => request.Number == 0 && request.Completion.IsCompleted));
        await CheckAsync(room, a, requests, Outcome.Rejected);
    }

    // The host carries them out and its answers are lost. There is nobody left to ask what became of them when the host
    // refuses to have A back, or when A leaves.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RequestsLeftOpenAtTheEndAreEachReportedAsUnknown(bool isRefused)
    {
        await using var room = Open();
        Person a = await room.JoinAsync("A");
        a.Wire.ToGuest.Hold();
        Request[] requests = AskAll(a);
        if (isRefused)
        {
            await a.Wire.CutAsync();
            await room.Until(() => a.Losses.Items.Length == 1);
            Assert.IsEmpty(a.Receipts.Items, "A may still come back and ask.");
            room.Host.Forget("A");
            await room.RefuseAsync("A", wire => a.Session.ReconnectAsync(wire));
        }
        else
        {
            await a.Session.DisposeAsync();
        }
        await CheckAsync(room, a, requests, Outcome.Unknown);
    }

    private static CounterRoom Open()
    {
        var room = new CounterRoom { Rule = (by, _) => InTurn(by) };
        room.Number.On(Set, Codecs.Int32, _ => true, (by, _) => InTurn(by));
        room.Host.Expose(Other, Codecs.Int32, () => 0, _ => true).On(Add, Codecs.Int32, _ => true, (by, _) => InTurn(by));
        return room;

        static Decision InTurn(Invocation by) => by.Number % 2 == 1 ? Decision.Done : Decision.Reject();
    }

    private static Request[] AskAll(Person who) =>
        [.. Asked.Select(asked => who.Session.Send(asked.Target, asked.Action, Codecs.Int32, 1))];

    // The outcomes are those of the requests in order, starting over when there are fewer.
    private static async Task CheckAsync(CounterRoom room, Person who, Request[] requests, params Outcome[] outcomes)
    {
        Receipt[] receipts = await Soon(Task.WhenAll(requests.Select(request => request.Completion)));
        for (int i = 0; i < requests.Length; i++)
        {
            Assert.AreEqual(
                (requests[i].Number, Asked[i].Target, Asked[i].Action, outcomes[i % outcomes.Length]),
                (receipts[i].Number, receipts[i].Target, receipts[i].Action, receipts[i].Outcome));
        }

        await room.Until(() => who.Receipts.Items.Length >= receipts.Length);
        CollectionAssert.AreEquivalent(receipts, who.Receipts.Items);
    }
}
