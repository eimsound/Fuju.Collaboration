namespace Fuju.Collaboration;

/// <summary>Brings a request's receipt back to the state that shows it.</summary>
internal static class RequestAnswer
{
    /// <summary>
    /// Calls <paramref name="conclude"/> with the request and its receipt once it is answered: at once if it is already,
    /// else on the UI thread, where the request was made. A request that ends without a receipt is unknown.
    /// </summary>
    /// <remarks>
    /// The whole request tells whose answer it is, its number does not: every session counts from 1, and a request refused
    /// on the spot has 0.
    /// </remarks>
    internal static async void Follow(Request request, Action<Request, Receipt> conclude)
    {
        Receipt receipt;
        try
        {
            receipt = await request.Completion;
        }
        catch (OperationCanceledException)
        {
            receipt = new Receipt(request.Number, Outcome.Unknown); // The session closed.
        }
        catch
        {
            conclude(request, new Receipt(request.Number, Outcome.Unknown));
            throw; // To the application's handler of unhandled exceptions: a session answers every request.
        }

        conclude(request, receipt);
    }
}
