using Fuju;
using Fuju.Accessibility;
using Fuju.Collaboration;
using Fuju.Typography;
using static Fuju.Collaboration.PresenceUI;
using static Fuju.UI;

namespace BoardSample;

/// <summary>
/// One person's interface to the board, the same where the host runs and at a guest: a number everyone adds to, a
/// position only they move, a title they edit in a draft of their own, and rows in which the others' pointers show and
/// whose part of the list can be followed.
/// </summary>
/// <remarks>
/// It belongs to a window and not to a session. When a new session takes the place of one that lost its connection, the
/// view goes on with the new one: what the person is typing, the focus and the place in the list are the window's own.
/// </remarks>
/// <param name="session">
/// Gives the person's newest session, joined on the UI thread. The view follows it, as it follows all state, so a session
/// is disposed after another has taken its place and not before. Sessions are all the view knows of the host.
/// </param>
/// <param name="people">Who is here. The person at this window is <see cref="Participants.Local"/>.</param>
public sealed partial class BoardView(Func<Session> session, Participants people) : Component
{
    private static readonly int[] s_rows = [.. Enumerable.Range(1, 200)];

    /// <summary>Creates the view of a person whose session is never replaced.</summary>
    public BoardView(Session session, Participants people) : this(() => session, people)
    {
    }

    /// <summary>Tells the person of a press that did not go as asked; empty when there is none. The next press clears it.</summary>
    [State] public partial string Problem { get; private set; } = "";

    // What the newest session shows. Follow keeps it, and sets it before anything reads it.
    [State] private partial Readings Now { get; set; } = null!;

    protected override Node Build()
    {
        var draft = new TextDraft((text, basisVersion) => BoardModel.Rename(Now.Session, text, basisVersion));
        Follow(draft);

        string place = BoardModel.PlaceOf(session().Participant); // The person has one name in all their sessions.
        Node page = Column(
                Header(),
                Row(
                        Number("Everyone's count", () => Now.Count, "count",
                            Ask("Add 1", () => Now.Count, BoardModel.Count, BoardModel.Add).TestId("add")),
                        // In a narrow window the card with two buttons is the wider one.
                        Number("Your position", () => Now.Position, "position",
                                Ask("Next", () => Now.Position, place, BoardModel.Next).TestId("next"),
                                Ask("Reset", () => Now.Position, place, BoardModel.Reset).TestId("reset"))
                            .MinWidth(224))
                    .Gap(12),
                Show(() => Problem.Length > 0, () => Text(() => Problem)
                    .TextStyle(FluentTextStyles.Caption)
                    .Color(FluentColors.SystemFillColorCritical)
                    .Wrap()
                    .LiveRegion()
                    .TestId("problem")),
                TitleEditor(draft),
                Rows(people.CurrentWindow()).Grow())
            .Gap(12)
            .Padding(new Insets(16, 8, 16, 16))
            .AlignItems(Align.Stretch);

        // The pointers lie over everything and take part in nothing.
        return Stack(page, Pointers(() => people.Marks(ColorOf))).AlignItems(Align.Stretch);
    }

    private Node Header() =>
        Row(
                Text(() => Now.Title.Available ? Now.Title.Value : "–")
                    .TextStyle(FluentTextStyles.Subtitle)
                    .MaxLines(1)
                    .Role(SemanticRole.Heading)
                    .Grow()
                    .TestId("board-title"),
                Show(() => !Now.Session.IsConnected, () => Text("Not connected")
                    .Color(FluentColors.SystemFillColorCaution)
                    .LiveRegion()
                    .TestId("offline")),
                For(() => people.All, person => person.Id, Member))
            .Gap(16)
            .AlignItems(Align.Center);

    private Node Member(Participant person) =>
        Row(
                Stack().Width(10).Height(10).CornerRadius(5).Background(ColorOf(person)),
                Text(() => person == people.Local ? $"{person.Name} (you)" : person.IsConnected ? person.Name : $"{person.Name}, away"))
            .Gap(6)
            .AlignItems(Align.Center)
            .TestId($"member:{person.Id}");

    private static Node Number(string label, Func<Reading<int>> value, string id, params ReadOnlySpan<Node> buttons) =>
        Card(Column(
                Text(label).TextStyle(FluentTextStyles.Caption).Color(FluentColors.TextFillColorSecondary),
                Row(
                        Text(() => value().Available ? $"{value().Value}" : "–")
                            .TextStyle(FluentTextStyles.Title)
                            .FontFeatures(FontFeatures.TabularFigures)
                            .MaxLines(1)
                            .Grow()
                            .TestId(id),
                        Row(buttons).Gap(8))
                    .Gap(8)
                    .AlignItems(Align.Center))
            .AlignItems(Align.Stretch)).Grow();

    // Asks for a step, not for a value, and every press counts, whoever else presses. So the button is not given a task to
    // wait for: until that ended it would take no other press.
    private Node Ask(string label, Func<Reading<int>> value, string target, string action) =>
        Button(label, () => Press(label, target, action))
            .Enabled(() => Now.Session.IsConnected && value().Available);

    private async void Press(string label, string target, string action)
    {
        Problem = "";
        Receipt receipt = await Now.Session.Send(target, action, Codecs.Int32, 1).Completion;

        // Of quick presses, one that did nothing must not hide one that may have changed the number.
        if (receipt.Outcome == Outcome.Applied || (receipt.Outcome == Outcome.Rejected && Problem.Length > 0))
            return;

        string reason = receipt.Reason is { } words ? $" {words}" : "";
        Problem = receipt.Outcome switch
        {
            Outcome.Rejected => $"\u201c{label}\u201d was not done.{reason}",
            Outcome.Failed => $"\u201c{label}\u201d went wrong.{reason} Look at the number before you press again.",
            _ => "The connection was lost before the answer. Look at the numbers before you press again.",
        };
    }

    private static Node TitleEditor(TextDraft draft) =>
        Card(Column(
                Row(
                        TextField(() => draft.Text, text => draft.Text = text)
                            .Header("Title")
                            .OnFocusChanged(isIn => draft.IsEditing = isIn)
                            .Enabled(() => draft.HasValue)
                            .Grow()
                            .TestId("title"),
                        AccentButton("Save", draft.Submit)
                            .Enabled(() => draft.CanSubmit && !draft.HasConflict)
                            .TestId("save"),
                        Button("Discard", draft.Discard)
                            .Enabled(() => draft.HasConflict || (draft.HasChanges && !draft.IsWaiting))
                            .TestId("discard"))
                    .Gap(8)
                    .AlignItems(Align.End),
                Row(
                        Text(() => Note(draft))
                            .TextStyle(FluentTextStyles.Caption)
                            .Color(() => draft.HasConflict ? FluentColors.SystemFillColorCaution : FluentColors.TextFillColorSecondary)
                            .Wrap()
                            .LiveRegion()
                            .Grow()
                            .TestId("title-note"),
                        // Only someone who has seen the other title may write over it.
                        Show(() => draft.HasConflict, () => Button("Keep mine", draft.Rebase).TestId("keep")))
                    .Gap(8)
                    .AlignItems(Align.Center))
            .Gap(8)
            .AlignItems(Align.Stretch));

    private static string Note(TextDraft draft) => draft switch
    {
        { HasConflict: true } => $"Someone changed the title to \u201c{draft.Latest}\u201d. Yours is not saved.",
        { IsWaiting: true } => "Saving",
        { Answer: { Outcome: Outcome.Rejected or Outcome.Failed } answer } => $"Not saved. {answer.Reason}",
        { Answer.Outcome: Outcome.Unknown, HasChanges: true } =>
            "The connection was lost before the answer. Look at the title before you save again.",
        { HasChanges: true } => "Only you see this until you save.",
        _ => "Everyone sees the title.",
    };

    private Node Rows(SharedWindow window) =>
        Card(Column(
                Row(
                        Text("Rows").TextStyle(FluentTextStyles.BodyStrong),
                        Text(() => Following(window))
                            .TextStyle(FluentTextStyles.Caption)
                            .Color(FluentColors.TextFillColorSecondary)
                            .MaxLines(1)
                            .Grow()
                            .TestId("following"),
                        // The board is for two, so there is one other person to follow. A toggle keeps the keyboard focus
                        // when it is pressed; a button that went away or were disabled then would lose it.
                        For(() => people.All.Where(person => person != people.Local), person => person.Id, person =>
                            ToggleButton($"Follow {person.Name}", () => window.Following == person, follows =>
                            {
                                if (follows)
                                    window.Follow(person);
                                else
                                    window.StopFollowing();
                            }).TestId("follow")),
                        Button("Stop", window.StopFollowing)
                            .Enabled(() => window.Following is not null)
                            .AccessibleName("Stop following")
                            .TestId("stop"))
                    .Gap(8)
                    .AlignItems(Align.Center),
                // An item's name is its number, so a pointer or a view means the same row in windows of any size.
                List(() => s_rows, row => row, row =>
                        Text($"Row {row}")
                            .Padding(12, 8)
                            .Border(new Insets(0, 0, 0, 1), FluentColors.DividerStrokeColorDefault)
                            .SharedItem(row)
                            .TestId($"row:{row}"))
                    .SharedArea(people, "rows")
                    .AccessibleName("Rows")
                    .Grow()
                    .TestId("rows"))
            .Gap(8)
            .AlignItems(Align.Stretch));

    private string Following(SharedWindow window)
    {
        string? name = window.Following?.Name;
        return window.FollowStatus switch
        {
            FollowStatus.Following => $"Following {name} until you scroll",
            FollowStatus.Opening => $"Waiting for {name}",
            FollowStatus.Unavailable => $"{name} shows no rows",
            FollowStatus.FollowingOthers => $"{name} is following someone",
            FollowStatus.Disconnected => $"{name} is away",
            _ => people.Local is { Followers.Count: > 0 } local
                ? $"{string.Join(", ", local.Followers.Select(person => person.Name))} follows you"
                : "You scroll on your own",
        };
    }

    // Goes on with the newest session and hands the draft its title. A title goes when the person may no longer read it,
    // and the draft with it. It also goes when its session is disposed, but by the time this runs another session has
    // taken the place of that one, and it is the other's title that counts.
    private void Follow(TextDraft draft)
    {
        Readings? now = null;
        bool isLoaded = false;
        Effect.Start(() =>
        {
            Session newest = session();
            if (now?.Session != newest)
            {
                now?.Dispose();
                Now = now = new Readings(newest);
                isLoaded = false;
            }

            bool isConnected = newest.IsConnected;
            if (!now.Title.TryRead(out string? text, out long version))
                draft.Revoke();
            else if (isConnected && !isLoaded)
                draft.Load(version, text); // At first, and when the connection or the title is back.
            else
                draft.Receive(version, text);
            if (!isConnected)
                draft.Disconnect();
            isLoaded = isConnected && version != 0;
        });
        Unmounted.Register(() => now?.Dispose());
    }

    /// <summary>What a person may read in one session.</summary>
    private sealed class Readings(Session session) : IDisposable
    {
        public Session Session { get; } = session;

        public Reading<int> Count { get; } = session.Watch(BoardModel.Count, Codecs.Int32);

        public Reading<int> Position { get; } = session.Watch(BoardModel.PlaceOf(session.Participant), Codecs.Int32);

        public Reading<string> Title { get; } = session.Watch(BoardModel.Title, Codecs.String);

        public void Dispose()
        {
            Count.Dispose();
            Position.Dispose();
            Title.Dispose();
        }
    }

    private static Node Card(Node content) =>
        content
            .Padding(12)
            .Background(FluentColors.CardBackgroundFillColorDefault)
            .Border(1, FluentColors.CardStrokeColorDefault)
            .CornerRadius(FluentMetrics.OverlayCornerRadius);

    // By who they are, so that a person has one colour in every window.
    private static Color ColorOf(Participant person) => person.Id == "ada" ? Color.Hex(0x8764B8) : Color.Hex(0x038387);
}
