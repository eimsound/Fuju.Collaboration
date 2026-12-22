using System.Text.Json.Serialization;
using Fuju.Collaboration;

namespace BoardSample;

/// <summary>
/// A small board: a number and a title that everybody shares, and for each person a place of their own. Here is what the
/// host's application and a guest's agree on, and the rules the host applies.
/// </summary>
public static class BoardModel
{
    /// <summary>The contract both sides state when a person joins.</summary>
    public const string Contract = "board/1";

    /// <summary>The number everybody sees, an integer.</summary>
    public const string Count = "count";

    /// <summary>Asks for the number to go up. The argument is an integer and always 1.</summary>
    public const string Add = "add";

    /// <summary>The title everybody sees, a text. <see cref="Rename"/> asks for another one.</summary>
    public const string Title = "title";

    /// <summary>How long a title may be.</summary>
    public const int MaxTitleLength = 60;

    /// <summary>Asks for the next step of a place. The argument is an integer and always 1.</summary>
    public const string Next = "next";

    /// <summary>Asks for a place to begin again at zero. The argument is an integer and always 1.</summary>
    public const string Reset = "reset";

    private const string ChangeTitle = "rename";
    private const string WrongStep = "The step is always 1.";

    private static readonly string[] People = ["ada", "ben"];

    private static readonly ICodec<TitleChange> TitleChanges = Codecs.Json(BoardJson.Default.TitleChange, "title-change/1");

    /// <summary>The place of one person, an integer. Nobody else can read it or move it.</summary>
    /// <param name="person">The name the person joins under, "ada" or "ben".</param>
    public static string PlaceOf(string person) => $"place/{person}";

    /// <summary>
    /// Creates the host with everything on the board. Create it on the UI thread if there is one: requests are then
    /// carried out there, one after another.
    /// </summary>
    /// <remarks>
    /// A place belongs to the person and not to a session, so it goes on when they join again. A new session can take the
    /// name once the application has called <see cref="Host.Forget(string)"/> for the one before.
    /// </remarks>
    public static Host CreateHost()
    {
        var host = new Host(Contract);

        int count = 0;
        host.Expose(Count, Codecs.Int32, () => count, canRead: _ => true)
            .On(Add, Codecs.Int32, canInvoke: _ => true, (_, step) => Advance(ref count, step));

        string title = "Our board";
        host.Expose(Title, Codecs.String, () => title, canRead: _ => true)
            .On(ChangeTitle, TitleChanges, canInvoke: _ => true, (call, wanted) =>
            {
                // Zero means that the host cannot tell the version, which is no reason to believe that nothing changed.
                if (call.Version == 0 || call.Version != wanted.BasisVersion)
                    return Decision.Reject("Someone has changed the title since.");
                if (string.IsNullOrWhiteSpace(wanted.Text))
                    return Decision.Reject("The board needs a title.");
                if (wanted.Text.Length > MaxTitleLength)
                    return Decision.Reject($"A title has at most {MaxTitleLength} characters.");
                title = wanted.Text;
                return Decision.Done;
            });

        foreach (string person in People)
        {
            int place = 0;
            host.Expose(PlaceOf(person), Codecs.Int32, () => place, canRead: IsTheirs)
                .On(Next, Codecs.Int32, canInvoke: IsTheirs, (_, step) => Advance(ref place, step))
                .On(Reset, Codecs.Int32, canInvoke: IsTheirs, (_, step) =>
                {
                    if (step != 1)
                        return Decision.Reject(WrongStep);
                    place = 0;
                    return Decision.Done;
                });

            bool IsTheirs(string who) => who == person;
        }

        return host;
    }

    /// <summary>
    /// Asks for another title. The host refuses it when the title has changed since the version it was made from, so that
    /// nobody replaces a title they have not seen. This is what a <see cref="TextDraft"/> sends with.
    /// </summary>
    /// <param name="session">The session of the person who asks.</param>
    /// <param name="text">The new title.</param>
    /// <param name="basisVersion">The version of the title the new one was made from, as the reading gives it.</param>
    public static Request Rename(Session session, string text, long basisVersion) =>
        session.Send(Title, ChangeTitle, TitleChanges, new TitleChange(text, basisVersion));

    // The step comes from another application, so the host checks it, whatever the buttons there send.
    private static Decision Advance(ref int value, int step)
    {
        if (step != 1)
            return Decision.Reject(WrongStep);
        if (value == int.MaxValue)
            return Decision.Reject("It cannot go any higher.");
        value++;
        return Decision.Done;
    }
}

/// <summary>A new title, and the version of the one it was made from.</summary>
internal sealed record TitleChange(string Text, long BasisVersion);

/// <summary>
/// The compiler writes the JSON code, which Native AOT needs. A message without a text or a version is refused before it
/// reaches the rules.
/// </summary>
[JsonSourceGenerationOptions(RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(TitleChange))]
internal sealed partial class BoardJson : JsonSerializerContext;
