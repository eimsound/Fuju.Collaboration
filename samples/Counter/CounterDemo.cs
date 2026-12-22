using Fuju;
using Fuju.Accessibility;
using Fuju.Collaboration;
using static Fuju.UI;

namespace CounterSample;

/// <summary>
/// The host, and the interfaces of two people side by side. In use each person has their own application: one joins at
/// the host's, the others over a connection to it.
/// </summary>
public sealed class CounterDemo : Component
{
    protected override Node Build()
    {
        // The host and the sessions, as far as they have begun. They end with this component.
        var open = new Stack<IAsyncDisposable>();
        CancellationToken unmounted = Unmounted;
        unmounted.Register(() => End(open));

        // Begun here, on the UI thread, the host and both sessions do their work there.
        Task<(Session Ada, Session Ben)> joining = JoinAsync(open, unmounted);

        // Scrolls where the window is too low for it all: what a host gives as a reason can be of any length.
        return ScrollView(Await(
            _ => joining,
            loading: () => Text("Joining").Padding(24),
            error: e => Text($"Could not join: {e.Message}").Wrap().Padding(24),
            content: people => Row(
                    Person("Ada", "At the host", people.Ada).Grow(1),
                    Person("Ben", "Over a connection", people.Ben).Grow(1))
                .Padding(24)
                .Gap(16)
                .AlignItems(Align.Start)));
    }

    private static async Task<(Session Ada, Session Ben)> JoinAsync(Stack<IAsyncDisposable> open, CancellationToken unmounted)
    {
        try
        {
            var host = new CounterHost();
            open.Push(host);
            Session ada = await host.JoinLocalAsync("ada", unmounted);
            open.Push(ada);

            // The two ends of a connection greet each other, so both start before either is awaited.
            (IConnection hostEnd, IConnection guestEnd) = Connections.Pair();
            Task accepted = host.AcceptAsync(hostEnd, "ben", unmounted);
            Session ben = await Session.JoinAsync(guestEnd, CounterContract.Name, unmounted);
            open.Push(ben);
            await accepted;

            unmounted.ThrowIfCancellationRequested();
            return (ada, ben);
        }
        catch
        {
            End(open); // Joining failed part way, or the component went meanwhile.
            throw;
        }
    }

    private static void End(Stack<IAsyncDisposable> open)
    {
        while (open.TryPop(out IAsyncDisposable? begun))
            _ = begun.DisposeAsync().AsTask();
    }

    private static Node Person(string name, string place, Session session) =>
        Column(
                Column(
                    Text(name).TextStyle(FluentTextStyles.Subtitle),
                    Text(place).TextStyle(FluentTextStyles.Caption).Color(FluentColors.TextFillColorSecondary)),
                new CounterView(session))
            .Role(SemanticRole.Group)
            .AccessibleName(name)
            .Gap(16)
            .Padding(16)
            .AlignItems(Align.Stretch)
            .Background(FluentColors.CardBackgroundFillColorDefault)
            .Border(1, FluentColors.CardStrokeColorDefault)
            .CornerRadius(FluentMetrics.OverlayCornerRadius);
}
