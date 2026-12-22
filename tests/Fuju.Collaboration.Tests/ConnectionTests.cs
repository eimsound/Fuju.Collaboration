using System.IO.Pipelines;
using System.Net.WebSockets;

namespace Fuju.Collaboration.Tests;

/// <summary>
/// What every connection promises, on the pair in memory and on two real WebSockets joined by a stream in memory, and
/// what only a WebSocket can do wrong.
/// </summary>
[TestClass]
public sealed class ConnectionTests
{
    private const int MaxBytes = 100_000;
    private const int Limit = 10_000; // Milliseconds. What goes wrong here mostly waits forever.

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [Timeout(Limit, CooperativeCancellation = true)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task MessagesArriveWholeAndInOrderInMemoryOfTheirOwn(bool webSocket)
    {
        await using var ends = new Ends(webSocket);
        int[] lengths = [1, 0, 4096, 4097, MaxBytes, 3];
        Task sending = Task.Run(async () =>
        {
            // One buffer for all: it is only borrowed until each send completes.
            byte[] buffer = new byte[MaxBytes];
            for (int i = 0; i < lengths.Length; i++)
            {
                buffer.AsSpan().Fill((byte)(i + 1));
                await ends.First.SendAsync(buffer.AsMemory(0, lengths[i]), Token);
            }
            buffer.AsSpan().Fill(99);
        }, Token);

        var received = new List<ReadOnlyMemory<byte>>();
        while (received.Count < lengths.Length)
            received.Add(await ends.Second.ReceiveAsync(Token) ?? throw new AssertFailedException("Closed."));
        await sending;

        for (int i = 0; i < lengths.Length; i++)
        {
            Assert.AreEqual(lengths[i], received[i].Length);
            Assert.IsFalse(received[i].Span.ContainsAnyExcept((byte)(i + 1)), $"Message {i} holds another one's bytes.");
        }
    }

    [TestMethod]
    [Timeout(Limit, CooperativeCancellation = true)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ClosingDeliversWhatWasSentAndThenEndsBothSides(bool webSocket)
    {
        await using var ends = new Ends(webSocket);
        await ends.First.SendAsync(new byte[] { 1 }, Token);
        await ends.First.SendAsync(new byte[] { 2 }, Token);
        Task<ReadOnlyMemory<byte>?> waiting = ends.First.ReceiveAsync(Token).AsTask();
        Task closing = ends.First.DisposeAsync().AsTask();

        CollectionAssert.AreEqual(new byte[] { 1 }, (await ends.Second.ReceiveAsync(Token))?.ToArray());
        CollectionAssert.AreEqual(new byte[] { 2 }, (await ends.Second.ReceiveAsync(Token))?.ToArray());
        Assert.IsNull(await ends.Second.ReceiveAsync(Token));
        Assert.IsNull(await ends.Second.ReceiveAsync(Token));
        Assert.IsNull(await waiting, "Disposing did not wake the receive.");
        await closing;
        await Assert.ThrowsExactlyAsync<IOException>(async () => await ends.First.SendAsync(new byte[] { 3 }, Token));
        await Assert.ThrowsExactlyAsync<IOException>(async () => await ends.Second.SendAsync(new byte[] { 3 }, Token));
    }

    [TestMethod]
    [Timeout(Limit, CooperativeCancellation = true)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ACancelledReceiveLosesNothing(bool webSocket)
    {
        await using var ends = new Ends(webSocket);
        using var cancel = new CancellationTokenSource();
        Task<ReadOnlyMemory<byte>?> receive = ends.Second.ReceiveAsync(cancel.Token).AsTask();
        cancel.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => receive);

        await ends.First.SendAsync(new byte[] { 1 }, Token);
        CollectionAssert.AreEqual(new byte[] { 1 }, (await ends.Second.ReceiveAsync(Token))?.ToArray());
    }

    [TestMethod]
    [Timeout(Limit, CooperativeCancellation = true)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ASendThatFindsNoRoomWaitsAndDisposingWakesIt(bool webSocket)
    {
        await using var ends = new Ends(webSocket);
        // Nobody receives, so sooner or later a send has to wait. What it waits for is bounded.
        Task send = Task.CompletedTask;
        for (int sent = 0; send.IsCompletedSuccessfully; sent++)
        {
            Assert.IsLessThan(100, sent, "The connection takes messages without limit.");
            send = ends.First.SendAsync(new byte[MaxBytes], Token).AsTask();
            await Task.WhenAny(send, Task.Delay(100, Token));
        }

        await ends.First.DisposeAsync();
        await Assert.ThrowsExactlyAsync<IOException>(() => send);
    }

    [TestMethod]
    [Timeout(Limit, CooperativeCancellation = true)]
    public async Task FragmentsMakeOneMessageAndACancelledReceiveBetweenThemLosesNone()
    {
        var (other, socket) = WebSockets();
        await using IConnection connection = Connections.FromWebSocket(socket, maxMessageBytes: 3);
        await other.SendAsync(new byte[] { 1, 2 }, WebSocketMessageType.Binary, endOfMessage: false, Token);
        using (var cancel = new CancellationTokenSource(20))
            await Assert.ThrowsAsync<OperationCanceledException>(async () => await connection.ReceiveAsync(cancel.Token));
        await other.SendAsync(new byte[] { 3 }, WebSocketMessageType.Binary, endOfMessage: false, Token);
        await other.SendAsync(ReadOnlyMemory<byte>.Empty, WebSocketMessageType.Binary, endOfMessage: true, Token);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, (await connection.ReceiveAsync(Token))?.ToArray());

        // The limit counts the whole message, not a fragment. The sender learns what was wrong.
        await other.SendAsync(new byte[] { 1, 2 }, WebSocketMessageType.Binary, endOfMessage: false, Token);
        await other.SendAsync(new byte[] { 3, 4 }, WebSocketMessageType.Binary, endOfMessage: true, Token);
        await Assert.ThrowsExactlyAsync<IOException>(async () => await connection.ReceiveAsync(Token));
        await other.ReceiveAsync(new byte[1], Token);
        Assert.AreEqual(WebSocketCloseStatus.MessageTooBig, other.CloseStatus);
        await other.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, Token);
    }

    [TestMethod]
    [Timeout(Limit, CooperativeCancellation = true)]
    public async Task AConnectionThatBreaksIsNotMistakenForOneThatWasClosed()
    {
        var (socket, other) = WebSockets();
        await using IConnection connection = Connections.FromWebSocket(socket);
        await other.SendAsync(new byte[] { 1 }, WebSocketMessageType.Binary, endOfMessage: true, Token);
        await other.SendAsync(new byte[] { 2 }, WebSocketMessageType.Binary, endOfMessage: false, Token);
        other.Abort();

        CollectionAssert.AreEqual(new byte[] { 1 }, (await connection.ReceiveAsync(Token))?.ToArray());
        await Assert.ThrowsExactlyAsync<IOException>(async () => await connection.ReceiveAsync(Token));
        await Assert.ThrowsExactlyAsync<IOException>(async () => await connection.SendAsync(new byte[] { 3 }, Token));
    }

    private CancellationToken Token => TestContext.CancellationToken;

    private static (WebSocket Server, WebSocket Client) WebSockets()
    {
        Pipe up = new(), down = new();
        return (WebSocket.CreateFromStream(new Duplex(up.Reader, down.Writer), new WebSocketCreationOptions { IsServer = true }),
            WebSocket.CreateFromStream(new Duplex(down.Reader, up.Writer), new WebSocketCreationOptions()));
    }

    private sealed class Ends : IAsyncDisposable
    {
        public Ends(bool webSocket)
        {
            if (webSocket)
            {
                var (server, client) = WebSockets();
                First = Connections.FromWebSocket(server, MaxBytes);
                Second = Connections.FromWebSocket(client, MaxBytes);
            }
            else
            {
                (First, Second) = Connections.Pair(capacity: 2, MaxBytes);
            }
        }

        public IConnection First { get; }

        public IConnection Second { get; }

        // Both at once, as each waits for the other's answer.
        public async ValueTask DisposeAsync() =>
            await Task.WhenAll(First.DisposeAsync().AsTask(), Second.DisposeAsync().AsTask());
    }

    /// <summary>One end of a network connection: what one side writes the other reads, and a write waits while too much is unread.</summary>
    private sealed class Duplex(PipeReader reader, PipeWriter writer) : Stream
    {
        private readonly Stream _in = reader.AsStream();

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _in.ReadAsync(buffer, cancellationToken);

        // Like a web server's, a write that the end of the connection cut short does not fail.
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            await writer.WriteAsync(buffer, cancellationToken);

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                // As with a network stream, whatever is under way ends.
                reader.CancelPendingRead();
                writer.CancelPendingFlush();
                _in.Dispose();
                writer.Complete();
            }
            base.Dispose(disposing);
        }
    }
}
