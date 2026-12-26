using System.IO.Pipes;
using System.Net.WebSockets;
using Fuju;
using Fuju.Collaboration;
using static Fuju.UI;

namespace BoardSample;

/// <summary>
/// The application. Started without arguments it keeps the board, and Ada works on it: <c>dotnet run</c>. Started again
/// with --join it is Ben's, and joins the board from a process of its own: <c>dotnet run --no-build -- --join</c>. The two
/// can be started in either order, and each can be closed and started again while the other runs.
/// </summary>
[Main]
public sealed class BoardApp : App
{
    protected override bool QuitsWithLastWindow => true;

    // Side by side, since both are on one screen.
    protected override Window MainWindow() => Environment.GetCommandLineArgs().Contains("--join")
        ? new("Ben's board", new Size(520, 640), () => new GuestDesk(LocalLink.ConnectAsync)) { MinSize = new Size(440, 560), Position = new Point(620, 80) }
        : new("Ada's board", new Size(520, 640), () => new HostDesk()) { MinSize = new Size(440, 560), Position = new Point(80, 80) };
}

/// <summary>
/// Ada's window. The board is kept here, so it can be used before Ben comes and after Ben has gone. When it is open more
/// than once, Ben joins the first one, and another only after that one is closed.
/// </summary>
public sealed partial class HostDesk : Component
{
    [State] public partial string Status { get; private set; } = "";

    protected override Node Build()
    {
        CancellationToken closed = Unmounted;

        // Created here, on the UI thread, the host and the session do their work there.
        Host host = BoardModel.CreateHost();
        var people = new Participants("ada", "Ada");
        host.SharePresence(people, person => person == "ben" ? "Ben" : null);
        Task<Session> joining = host.JoinLocalAsync("ada", closed);
        closed.Register(() =>
        {
            if (joining.IsCompletedSuccessfully)
                _ = joining.Result.DisposeAsync().AsTask();
            _ = host.DisposeAsync().AsTask();
        });

        _ = WelcomeBenAsync(host, closed);
        return LocalLink.Desk(() => Status, Await(
            _ => joining,
            loading: () => Text("Opening the board"),
            error: e => Text($"Could not open the board: {e.Message}").Wrap(),
            content: ada => new BoardView(ada, people)));
    }

    // Lets one Ben in after another, until the window closes.
    private async Task WelcomeBenAsync(Host host, CancellationToken closed)
    {
        // Kept from one Ben to the next, so that no other window comes in between.
        using FileStream name = await TakeNameAsync(closed);
        while (!closed.IsCancellationRequested)
        {
            var left = new TaskCompletionSource();
            host.Disconnected += Left;
            try
            {
                using NamedPipeServerStream pipe = LocalLink.Listen();

                // The pipe first. Its end removes the name, which must not be another window's by then.
                using CancellationTokenRegistration release = closed.Register(() =>
                {
                    pipe.Dispose();
                    name.Dispose();
                });
                Status = "Ben is not here. To join as Ben, start the application again with --join.";
                await pipe.WaitForConnectionAsync(closed);

                // Someone who connects and says nothing does not keep Ben out for good.
                using var patience = CancellationTokenSource.CreateLinkedTokenSource(closed);
                patience.CancelAfter(TimeSpan.FromSeconds(10));
                await host.AcceptAsync(LocalLink.Connect(pipe, isServer: true), "ben", patience.Token);
                Status = "Ben is here.";
                await left.Task.WaitAsync(closed);
            }
            catch (Exception exception)
            {
                if (closed.IsCancellationRequested)
                    return;
                Status = $"Ben could not join: {exception.Message}";
                await Task.Delay(LocalLink.RetryDelay, closed);
            }
            finally
            {
                host.Disconnected -= Left;

                // Whoever comes next is a Ben who starts anew. The host would keep the name for the one before.
                host.Forget("ben");
            }

            void Left(string person)
            {
                if (person == "ben")
                    left.TrySetResult();
            }
        }
    }

    // Says why Ben cannot join here, and tries again, until no other window has the name.
    private async Task<FileStream> TakeNameAsync(CancellationToken closed)
    {
        while (true)
        {
            try
            {
                return LocalLink.TakeName();
            }
            catch (Exception exception)
            {
                Status = exception is IOException
                    ? "Ada's board is already open in another window, and Ben joins that one. Close it to let Ben join this one."
                    : $"Ben cannot join: {exception.Message}";
            }

            await Task.Delay(LocalLink.RetryDelay, closed);
        }
    }
}

/// <summary>Ben's window. It looks for Ada's board until it finds it, and again whenever the connection is lost.</summary>
/// <param name="connect">Connects to Ada's board, or throws when it cannot be reached now.</param>
/// <param name="clock">The clock for the pause before trying again. Defaults to the system clock.</param>
public sealed partial class GuestDesk(Func<CancellationToken, Task<IConnection>> connect, TimeProvider? clock = null) : Component
{
    [State] public partial string Status { get; private set; } = "";

    /// <summary>The newest session. It stays when its connection is lost, so that the last picture does.</summary>
    [State] public partial Session? Joined { get; private set; }

    protected override Node Build()
    {
        var people = new Participants("ben", "Ben");
        _ = JoinAdaAsync(people, Unmounted);

        // One view for as long as the window is open, whichever session it shows: what Ben is typing belongs to him.
        return LocalLink.Desk(() => Status, Show(() => Joined is not null, () => new BoardView(() => Joined!, people)));
    }

    private async Task JoinAdaAsync(Participants people, CancellationToken closed)
    {
        Status = "Looking for Ada's board.";
        while (!closed.IsCancellationRequested)
        {
            try
            {
                Session ben = await JoinOnceAsync(closed);
                using CancellationTokenRegistration leave = closed.Register(() => _ = ben.DisposeAsync().AsTask());
                var lost = new TaskCompletionSource();
                ben.Disconnected += () => lost.TrySetResult();
                if (!ben.IsConnected)
                    lost.TrySetResult();

                // First the new session, then the end of the one before: the view must not find itself without a title,
                // which is how it looks when Ada no longer lets Ben read it.
                Session? before = Joined;
                Joined = ben;
                if (before is not null)
                    await before.DisposeAsync();
                try
                {
                    await ben.SharePresenceAsync(people, closed);
                }
                catch (ChannelException)
                {
                    // The board works without the others' pointers. Often it only means that the connection is lost.
                }

                Status = "On Ada's board.";
                await lost.Task.WaitAsync(closed);
                Status = "The connection to Ada's board is lost. Trying again.";
            }
            catch (Exception exception)
            {
                if (closed.IsCancellationRequested)
                    return;
                Status = exception switch
                {
                    TimeoutException => "Ada's board is not open. Start the application without --join to open it.",
                    OperationCanceledException =>
                        "Ada's board does not answer, trying again. Ben may already be on it in another window: close that one to join here.",
                    _ => $"Could not join Ada's board, trying again: {exception.Message}",
                };
            }

            await Task.Delay(LocalLink.RetryDelay, clock ?? TimeProvider.System, closed);
        }
    }

    // While one Ben is on the board, the system may still connect another window, and nobody answers there. An attempt ends
    // after as long as Ada's window waits for a guest who says nothing. Only joining has this limit, the session has none.
    private async Task<Session> JoinOnceAsync(CancellationToken closed)
    {
        IConnection connection = await connect(closed);
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(closed);
        patience.CancelAfter(TimeSpan.FromSeconds(10));
        return await Session.JoinAsync(connection, BoardModel.Contract, patience.Token);
    }
}

/// <summary>
/// The connection between the two processes: a named pipe that only the same user on the same computer can open. It
/// carries bytes, and a WebSocket on it makes them messages.
/// </summary>
internal static class LocalLink
{
    private const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;

    private static readonly string s_name = $"board-{Environment.UserName}";

    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Takes the pipe's name for one window, or fails at once. It is taken while the file is open, and the system closes
    /// the file with the process, however that ends. The pipe itself does not keep others out on macOS and Linux: there,
    /// whoever listens last has the name.
    /// </summary>
    /// <exception cref="IOException">Another window has the name.</exception>
    public static FileStream TakeName() =>
        new(Path.Combine(Path.GetTempPath(), $"{s_name}.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    /// <summary>Listens for one guest. Only for the window that has the name.</summary>
    public static NamedPipeServerStream Listen() =>
        new(s_name, PipeDirection.InOut, maxNumberOfServerInstances: 1, PipeTransmissionMode.Byte, Options);

    /// <exception cref="TimeoutException">Nobody listens.</exception>
    public static async Task<IConnection> ConnectAsync(CancellationToken cancellationToken)
    {
        var pipe = new NamedPipeClientStream(".", s_name, PipeDirection.InOut, Options);
        try
        {
            await pipe.ConnectAsync(TimeSpan.FromMilliseconds(100), cancellationToken);
            return Connect(pipe, isServer: false);
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    public static IConnection Connect(Stream pipe, bool isServer) =>
        Connections.FromWebSocket(WebSocket.CreateFromStream(pipe, new WebSocketCreationOptions { IsServer = isServer }));

    /// <summary>What both windows look like: how the connection is, and the board below.</summary>
    public static Node Desk(Func<string> status, Node board) =>
        Column(
                Text(status)
                    .TextStyle(FluentTextStyles.Caption)
                    .Color(FluentColors.TextFillColorSecondary)
                    .Wrap()
                    .LiveRegion()
                    .Padding(16, 8)
                    .TestId("status"),

                // The board comes and goes, so the space below the status belongs to a box that stays.
                Stack(board).AlignItems(Align.Stretch).Grow())
            .AlignItems(Align.Stretch);
}
