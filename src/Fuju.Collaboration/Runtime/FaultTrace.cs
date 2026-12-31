using System.Diagnostics;
using System.Text;

namespace Fuju.Collaboration;

/// <summary>What the library writes to <see cref="Trace"/> when the application does not listen.</summary>
internal static class FaultTrace
{
    /// <summary>
    /// Writes the types of an exception and of its causes, and where they were thrown. Their text can quote what the other
    /// side sent, so it is left out. An exception that was never thrown is the library's own: its text quotes nothing, and
    /// is written.
    /// </summary>
    internal static void Write(string source, Exception exception)
    {
        var text = new StringBuilder(source).Append(": ");
        Exception? cause = exception;
        if (exception.StackTrace is null)
        {
            text.AppendLine(exception.Message);
            cause = exception.InnerException;
        }

        for (; cause is not null; cause = cause.InnerException)
            text.Append(cause.GetType()).AppendLine().AppendLine(cause.StackTrace);
        try
        {
            Trace.WriteLine(text.ToString());
        }
        catch (Exception)
        {
            // A listener of the application's failed as well: there is no one left to tell.
        }
    }
}
