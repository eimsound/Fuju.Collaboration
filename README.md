# Fuju.Collaboration

Share work between native Fuju applications. One host runs the application logic.
Each participant has a local interface, with independent navigation, focus and drafts.
The host can run without a window. A person at the host uses the same operations and
permissions as a remote participant.

## Run the counter

With the .NET 11 SDK, run these commands from the repository root.

```sh
dotnet run --project samples/Counter
dotnet test --project tests/Fuju.Collaboration.Tests
```

The two panels start at zero. Press **Add 1** once in each panel. The host adds
twice, even if both people saw zero when they pressed. Each panel shows 2.
Open **Details** on one side to see how many presses came from that person.
The other panel stays as it was.

## Try two processes

Start Ada's board with `dotnet run --project samples/Board`. In another
terminal on the same computer, under the same user account, run
`dotnet run --no-build --project samples/Board -- --join` for Ben. The two
instances exchange WebSocket messages over a local named pipe.

1. Press **Add 1** in both windows. Both counts advance. Press **Next**
   in each window, then **Reset** in Ben's. Ada keeps her position.
2. Edit **Title** in both windows and save in one. The other window keeps
   its draft and shows the new title. **Discard** takes the shared title.
   **Keep mine** bases the draft on the new version for the next **Save**.
3. In Ben's window choose **Follow Ada** and scroll Ada's list. Ben follows
   the same rows. Scroll Ben's list to take control again.

The [board model](samples/Board/BoardModel.cs) runs in Ada's process and takes
one guest at a time. Ben can close and rejoin with his position intact while
Ada keeps the board open. If the connection breaks while Ben's window stays
open, his draft stays in that window. Restarting Ada's process creates an
empty board. The sample gives Ben a fresh session on each join. Use
`ReconnectAsync` in an application that needs to resolve outstanding requests
after a disconnect.

## Publish a reading and accept an operation

A target identifies one particular object for its lifetime. Give a replacement
a new target even when it has the same display name. The host decides separately
who can see the target and who can invoke each operation.

```csharp
using Fuju.Collaboration;

int value = 0;
await using var host = new Host("counter/1");
using var counter = host.Expose("total", Codecs.Int32, () => value,
    who => who is "a" or "b")
    .On("add", Codecs.Int32, who => who is "a" or "b", (call, amount) =>
    {
        if (amount != 1)
            return Decision.Reject("Only one step at a time.");
        value = checked(value + amount);
        return Decision.Done;
    });

await using var a = await host.JoinLocalAsync("a");
var (server, client) = Connections.Pair();
Task accepting = host.AcceptAsync(server, "b");
await using var b = await Session.JoinAsync(client, "counter/1");
await accepting;

using var total = b.Watch("total", Codecs.Int32);
Request first = a.Send("total", "add", Codecs.Int32, 1);
Request second = b.Send("total", "add", Codecs.Int32, 1);
Receipt[] answers = await Task.WhenAll(first.Completion, second.Completion);
```

Send the step `1` each time. Computing a new total at the button would lose
one change whenever the two panels started from the same old value. A button
that allows repeated presses should submit synchronously and handle results
through `Session.Completed` or the individual request's `Completion`.
Each receipt includes `Target`, `Action` and `Number`, even when calling a
generated method through a `void` interface. A local refusal before sending
has number zero. Keep the individual request if several such calls need to
be distinguished.

Create a UI host and join UI sessions on the Fuju thread **after the application
has started**, for example in a component's `Build` as in the counter sample.
A field initializer on the application itself runs too early. Without a
synchronization context the host can handle requests on different threads
and session readings do not drive Fuju bindings. This suits a server that
supplies its own change notifications. If readings can change on another
thread, use `total.TryRead(out int number, out long version)` to get the
value and version together. A false return means no reading is available.

Bind text through a function such as
`Text(() => total.Available ? total.Value.ToString() : "—")`. Release the
watch with its view. Share the session across the participant's windows.
External changes to the model can be announced with `counter.Refresh()`.
Use `host.Refresh()` when access rules change.

### Read only what is open

`JoinAsync` and `JoinLocalAsync` load all the readings the participant may
see. For a large project, use `Session.JoinOnDemandAsync` or
`host.JoinLocalOnDemandAsync` instead. The first `Watch` for a target
requests its value. Expect the reading to be unavailable until it arrives.
Windows on the same session share the subscription. Disposing the last
watch removes the local copy. Opening it again starts with a fresh request.
Readings and operation records still in transit for the previous watch
stay out of the new view.

The host sends records for watched targets the participant may read.
An operation on another target still gets a receipt, with no reading
version to wait for. If the original watch ends before the reply arrives,
the receipt has no required version, even if a new watch is already open.
An on-demand session can watch up to 4096 targets.
Their names and subscription numbers must fit in one join message on
the connection used to reconnect.

## Declare a contract in C#

The package includes a source generator. For a project that already has a model,
mark the readings and operations on the model.

```csharp
using Fuju;
using Fuju.Collaboration;

public sealed partial class Tally : Observable
{
    [State, Shared] public partial int Value { get; private set; }
    [Operation] public void Add(int amount) => Value = checked(Value + amount);
}
```

The host registers the model. Both interfaces call the same generated proxy
method. Here `host` and `b` are the host and participant created above.

```csharp
var model = new Tally();
using var published = host.ExposeTally("tally", model,
    canRead: who => who is "a" or "b",
    canInvoke: (who, action) => who == "b" && action == nameof(Tally.Add));
using var tally = b.OpenTally("tally");
Receipt answer = await tally.Add(1).Completion;
```

The host reads the model after an operation. To pick up changes made elsewhere,
call `published.Refresh()` or, on a UI host, keep the handle returned by
`published.Observe()` to track the Fuju state the model reads. Dispose the
handle to stop observing.

An unavailable reading has no value. Guard the view that reads it with
`Show(() => tally.Reading.Available, () => Text(() => tally.Value.ToString()))`.
Keep this guard outside a component that receives only the shared interface.
It covers both the initial wait and the loss of access while the view is open.

To keep the host implementation out of a client, put a `[Shared]` interface
with read-only properties and `void` methods in a shared project. Only the host
needs a class implementing it. For `ICounter` the generator creates
`ExposeCounter`, `OpenCounter` and `CounterProxy`. Calling an operation through
the interface submits it immediately. Calling it on the proxy returns a
`Request`.

The generator supports `bool`, `int`, `long`, `double` and non-null `string`
readings. It groups multiple properties in a single snapshot. Operations
return `void` and take zero arguments or one of those types. A property
setter stays local. Use explicit registration for custom argument types,
application validation or a decision with a reason. [GeneratedTests](tests/Fuju.Collaboration.Tests/GeneratedTests.cs)
shows how to keep an existing model's undo history and use `Invocation.Actor`
to decide which change a participant can undo.

## Interpreting results

| Outcome | Meaning |
| --- | --- |
| Applied | The handler confirmed the action. The value may have stayed the same. |
| Rejected | The action did not run or the handler declined it before changing anything. |
| Failed | The handler failed. It may already have changed the model. |
| Unknown | The host cannot establish the result. Check the current state before deciding what to do next. |

The answer and the reading can arrive separately. When `RequiredVersion` is
present, keep the local pending indication until the reading reaches at least
that version, the watch ends or access is withdrawn. `Recorded` reports the
host's order for visible operations. Mark a gap in the history on
`Disconnected` and when a target becomes unavailable. Rejoining loads
current readings without replaying missed records. A reading represents
the current value and can skip intermediate values. The host gives the handler
the version just before the operation in `Invocation.Version`. This field is
zero in records delivered to participants.

Keep handlers short. For a long-running job, the operation can register the
job and the application can expose progress under a fresh target. Two people
can each open several such jobs, or share control of one by permission. The
application owns the lifetime, cancellation policy and undo history.

[ActivityTests](tests/Fuju.Collaboration.Tests/ActivityTests.cs) shows one
way for the caller to find a new activity without accessing the host model.
The host derives the target from `Invocation.Actor` and `Invocation.Number`.
The caller uses `Session.Participant` and `Request.Number` after acceptance.
Use distinct participation IDs for the lifetime of this host, or include a
fresh identifier in the request if participant names can be reused. Check
access on the host even when a caller already knows a target's name.

### Steps, drags and drafts

For a slider or switch, bind to a `PendingValue<T>` and pass absolute values to
its `Submit` method. This preserves both changes when a user drags from 0 to 5
and back to 0 before the first reply. Use `.OnStep` to send a signed delta
for a keyboard or accessibility step. The host applies the delta to the
current value and enforces the limits.

Use `.OnDrag` to bracket a series of values with begin and end operations.
[EditingTests](tests/Fuju.Collaboration.Tests/EditingTests.cs) groups a drag
by the actor and the number of the begin request. The host closes the edit
on cancellation or disconnect, too. Undoing the drag preserves changes
another person made in the meantime.

For a form, bind to `TextDraft.Text`.
A submission includes the version the draft started from. Before writing,
the host checks `call.Version != 0 && call.Version == draftVersion`. Zero
means the host could not establish the current version. The local
draft survives a rejection. If the person types more while saving, a successful
reply makes the submitted text and its confirmed version the basis of those
edits. A newer reading from someone else can still cause a conflict.
Connect the field's focus to `TextDraft.IsEditing`
to protect an input method's uncommitted text.
Both helpers take a sending function. Call `Load` with the initial reading,
`Receive` on changes, `Disconnect` on connection loss and `Revoke` on lost access.
Call `Load` again when the session returns or access is granted again.
Use `Disconnect` while returning to the same host. Before reusing a helper
for a different target or an unrelated host, call `Revoke` to clear the old
readings, pending requests and feedback. Version numbers belong to a target.
[BoardView](samples/Board/BoardView.cs) shows how to keep a draft through a
disconnect and clear it when the participant loses access.

## Connect applications

Use `Connections.Pair()` for two ends in one process. For a remote client,
`Connections.ConnectAsync` takes a secure WebSocket URI. The server wraps an
accepted WebSocket with `Connections.FromWebSocket`. An application can also
implement `IConnection` for its own reliable, ordered message transport.
Use the same maximum message size at both ends. A reading that exceeds the
limit is unavailable on that connection until it fits again. The host reports
the problem through `Faulted`. The participant stays connected.

An ASP.NET Core endpoint should keep the request open for the lifetime of
the socket. `AcceptAsync` only waits for the participant to join. Register for
`Disconnected` before accepting, or wait for the transport to close. Use
`using Host = Fuju.Collaboration.Host;` if the Web SDK also imports `Host`.
In a windowed application, reference Fuju through the UI project's usual SDK
or packages so its native support and state generator are available.

The application authenticates each connection and assigns a distinct participant
ID to each join. Pass the verified ID to `AcceptAsync`. Use the same contract
name on both sides and change it when the data format or operation semantics
become incompatible.

Give an agent its own participant ID too. Keep any delegation on the host
and record the principal alongside `Invocation.Actor` in application history.
An argument sent by a participant cannot establish who asked for an operation.

On disconnection, keep the session and mark the last readings stale. To resume,
accept a new connection for the same participant and call `ReconnectAsync` on
the existing session. The session checks outstanding numbers without sending
the operations again. If the host refuses to resume, the session drops its
readings and completes outstanding requests with `Unknown`. A fresh join needs
a new session. Completed request details are kept in bounded memory.
An application that can cause external effects must handle its own recovery
across host restarts.

Use `host.Refresh()` after changing access. When a participant loses read
access, the host removes the version and any private reason from queued
replies, preserving the outcome and order. The host cannot recall a packet
it has already handed to the transport.

`host.Forget(id)` ends a participation and frees its ID. A disconnected client
can still hold the last reading until it learns that it cannot return.

## Carry application messages

Declare the same name, codec and delivery mode on both sides. Both ends
must agree on whether the channel uses its own transport. A host can publish
to all subscribers or call `SendTo` for one participant. Share one subscription
across that participant's windows for each channel and target. A second
subscription is refused with `ChannelEnd.Duplicate`. The first stays active.

```csharp
var progress = new SharedChannel<int>("progress", Codecs.Int32, Delivery.Latest);
await using var output = host.Open(progress, "task/1", canSubscribe: who => who == "b");
await using var input = await b.SubscribeAsync(progress, "task/1", n => Console.WriteLine(n));
output.Publish(25);
```

The default `Delivery.Ordered` preserves each message. If a subscription falls
too far behind, it ends. Inspect `ChannelSubscription.End` and subscribe again
when appropriate. `Delivery.Latest` lets a newer queued value replace a waiting
one from the same source. Use separate source keys for independent values.
The capacity of a subscription and the shared connection limit both apply.
The host defaults to 64 messages per subscription and 256 across the
channels on a participant's connection. Each participant has a separate
queue of the same size for readings, records and replies. Each queue also
has a byte limit of four maximum-size messages.
Allow room for bursts even when the receiving application runs quickly.
`output.Backlog("b")` reports how many messages are waiting for B and how
many have been skipped. Participant publishing requires explicit permission
on the host. After a disconnect create new subscriptions.

Use `Codecs.Bytes` for binary messages or implement `ICodec<T>` for a custom
format. For a separate transport from host to subscriber, pass an
`IChannelLink` to the channel. The application authenticates that transport,
identifies the current stream segment and discards expired data before use.
For example, after a jump, label subsequent frames with a new segment number.
Clear the previous buffer on switching segments and check that number again
before handing a queued frame to the application. A subscription number alone
does not distinguish two segments sent over the same subscription.
An application message has no ordering guarantee relative to an operation.
On the session connection, large application messages travel in pieces of
up to 16 KiB. A reply can pass between pieces, and the receiving application
gets the complete message. The connection's maximum message size still
applies to the whole encoded packet. Sharing a connection also shares its
bandwidth.

## Show people and follow one view

`Participants` also works on its own. An application can supply the people
and agents, their selections and a view of the content. This example points
at a place a quarter of the way down an item, even if the local list puts
that item somewhere else.

```csharp
var people = new Participants("ada", "Ada");
Participant helper = people.Add("helper", "Helper", isAgent: true);
using SharedWindow window = people.OpenWindow();
using SharedArea list = window.Share("list");
helper.View = new SharedView(null, AreaView.AtItem("list", "count", y: 0.25));
window.Follow(helper);
AreaView? at = list.Goal;
```

Bind the local view to `Goal`. Report scrolling by the user with
`list.Operated()` before handling it. A programmatic scroll to the goal
should leave following active. Each window can follow a different person.
If the other window is following someone else, the view stays put.
Only the application decides access to the underlying content.

For navigation, call `window.SetPage` for the initial page before offering
follow controls. Set `window.OpenPage` to prepare a page and return the action
that shows it. Mark the window `IsBusy` while a held control or a composition
would be interrupted.

On a page change, call `SetPage` before reporting the new selection.
`window.SetPage(pageId, isPrivate: true)` withholds the entire page.
`.SharedItem(null)` withholds an item and its descendants. A private row at
the start of the viewport leaves the follower at the last public position.
When the page becomes public again, report a fresh selection. Applications
driving the model directly must also set the area's `View` again or create a
new area. Attached nodes do this at layout. When forwarding presence, pass
a visibility check to the host's `Participants` and call `Refresh()` when
permissions change.

Place `PresenceUI.Pointers(() => marks)` last in the window's outer `Stack`.
Each `PointerMark` has a stable key and a tip or selection rectangles in
window coordinates. Recompute them when the content moves. The layer leaves
input and focus with the application. Put the `PresenceUI.StopFollowing`
button outside this layer so it can receive input.

### Attach presence to a session

The host can share its own `Participants` or use an empty set on a server.
In this example the application has already checked the identities of Ada
and Ben. The host chooses the public names.

```csharp
var roster = new Participants("a", "Ada",
    canSee: (who, place) => who == "b" && place.Page != "settings");
using var sharing = host.SharePresence(roster, id => id == "b" ? "Ben" : null);
var guest = new Participants(b.Participant, "Ben");
await using var presence = await b.SharePresenceAsync(guest);
```

Call `sharing.Refresh()` when permissions change. After a successful reconnect,
share presence again. The same participants can keep their windows. Calling
`SharePresenceAsync` again replaces this session's previous presence subscription.

In a Fuju window put `.SharedArea(guest, "list")` on the scrolling node and
`.SharedItem(row.Id)` on each public row. Inside an event handler,
`guest.Follow(person)` follows in the current window. Draw the pointers with
`PresenceUI.Pointers(() => guest.Marks(ColorOf))`, where `ColorOf` supplies a
color for each participant.

To locate a row that has yet to be created, use a list with a key implementing
`IParsable<TKey>` and give the row the same key with `SharedItem`. The list
measures the row and positions the requested point in the same layout,
even for a row taller than the viewport.
For a canvas, supply the functions that read and show its visible rectangle
in content coordinates through `.SharedArea(guest, "board", visible, show)`.

Following ends when the person presses, types, starts composing text,
scrolls, pinches, drops something or activates a control through assistive
technology in a shared area. This includes popups opened from the area.
Moving the pointer, moving a screen reader's focus, momentum and programmatic
scrolling leave following active.

Attached areas report these inputs automatically. If an action outside the
area should also end following, such as a toolbar button that moves the
list, call `listNode.FindSharedArea()?.Operated()` on the affected node.
Keep this call out of handlers that also run when another person updates
the view.

Attach the area before editing starts. An input method already active at
attachment becomes detectable only when it has composition text.
