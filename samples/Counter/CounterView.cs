using Fuju;
using Fuju.Accessibility;
using Fuju.Collaboration;
using Fuju.Typography;
using static Fuju.UI;

namespace CounterSample;

/// <summary>
/// One person's interface, the same for the host and a guest: the number as the host last published it, a button that
/// asks the host to add one, and details that open for this person only. It tells the person when the number may be old,
/// and when a press was refused, went wrong or has an unknown result.
/// </summary>
/// <param name="session">The person's session. It is all the view knows of the host.</param>
public sealed partial class CounterView(Session session) : Component
{
    /// <summary>Whether this person has the details open: state of the view, which no one else sees.</summary>
    [State] public partial bool ShowsDetails { get; set; }

    /// <summary>How many of this person's own requests the host has carried out.</summary>
    [State] public partial int Added { get; set; }

    /// <summary>Tells this person of a press that did not go as asked; empty when there is none. The next press clears it.</summary>
    [State] public partial string Problem { get; set; } = "";

    protected override Node Build()
    {
        string person = session.Participant;
        Reading<int> count = session.Watch(CounterContract.Count, Codecs.Int32);
        session.Completed += OnCompleted;
        Unmounted.Register(() =>
        {
            session.Completed -= OnCompleted;
            count.Dispose();
        });

        return Column(
                Row(
                        Text(() => count.Available ? $"{count.Value}" : "–")
                            .TextStyle(FluentTextStyles.TitleLarge)
                            .FontFeatures(FontFeatures.TabularFigures)
                            .TestId($"count:{person}"),
                        // The last number stays while the connection is gone, so this says that it may be old.
                        Show(() => !session.IsConnected,
                            () => Note(() => count.Available ? "Disconnected. This number may be out of date." : "Disconnected.")
                                .Color(FluentColors.SystemFillColorCaution)
                                .Grow()
                                .TestId($"offline:{person}")))
                    .Gap(12)
                    .AlignItems(Align.Center)
                    .AlignSelf(Align.Stretch),
                AccentButton("Add 1", Add)
                    .Enabled(() => session.IsConnected && count.Available)
                    .TestId($"add:{person}"),
                Show(() => Problem.Length > 0,
                    () => Note(() => Problem).Color(FluentColors.SystemFillColorCritical).TestId($"problem:{person}")),
                Expander("Details", () => Text(() => $"Added by you: {Added}").TestId($"added:{person}"),
                        () => ShowsDetails, open => ShowsDetails = open)
                    .AlignSelf(Align.Stretch)
                    .TestId($"details:{person}"))
            .Gap(12)
            .AlignItems(Align.Start);
    }

    // A screen reader says it when it appears, wherever the person is.
    private static TextNode Note(Func<string> text) =>
        Text(text).TextStyle(FluentTextStyles.Caption).Wrap().LiveRegion();

    // Asks for one more, not for a new value, and does not wait: every press counts, whoever else presses.
    private void Add()
    {
        Problem = "";
        session.Send(CounterContract.Count, CounterContract.Add, Codecs.Int32, 1);
    }

    private void OnCompleted(Receipt receipt)
    {
        if (receipt.Outcome == Outcome.Applied)
        {
            Added++;
            return;
        }

        // Of quick presses, one that did nothing must not hide one that may have changed the number.
        if (receipt.Outcome == Outcome.Rejected && Problem.Length > 0)
            return;

        string reason = receipt.Reason is { } words ? $" {words}" : "";
        Problem = receipt.Outcome switch
        {
            Outcome.Rejected => $"Not added.{reason}",
            Outcome.Failed => $"Adding went wrong.{reason} Check the number.",
            _ => $"It is not known whether 1 was added.{reason} Check the number.",
        };
    }
}
