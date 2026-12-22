using System.Text.Json.Serialization;
using Fuju.Testing;
using static Fuju.Fluent.FluentUI;
using static Fuju.UI;

namespace Fuju.Collaboration.Tests;

/// <summary>Two people edit one text, each in a draft of their own, and the host compares versions before it writes.</summary>
[TestClass]
public sealed partial class DraftSubmissionTests
{
    private static readonly ICodec<Rename> Renames = Codecs.Json(DraftShapes.Default.Rename, "rename/1");

    [TestMethod]
    public void ADraftOfAnOlderTextReplacesNothingAndIsKept()
    {
        string name = "Plan";
        Host host = null!;
        Task<Session[]> joining = null!;
        TextDraft adas = null!, bens = null!;

        // Made and pressed in the window, all of it works on the UI thread, as in an application.
        using UITest ui = UITest.Mount(() =>
        {
            host = new Host("names/1");
            host.Expose("name", Codecs.String, () => name, _ => true).On("rename", Renames, _ => true, (by, wanted) =>
            {
                if (by.Version == 0 || by.Version != wanted.Version)
                    return Decision.Reject("It has been changed since.");
                name = wanted.Text;
                return Decision.Done;
            });
            joining = Task.WhenAll(host.JoinLocalAsync("ada"), host.JoinLocalAsync("ben"));
            return Row(Button("Save", () => adas.Submit()).TestId("ada"), Button("Save", () => bens.Submit()).TestId("ben"));
        });
        Session[] people = ui.Await(joining);
        adas = Draft(people[0]);
        bens = Draft(people[1]);

        // Both write from the same text. Ada's is there first, and Ben submits without having looked at it.
        adas.Text = "Ada's plan";
        bens.Text = "Ben's plan";
        Assert.AreEqual(Outcome.Applied, Save("ada", adas));
        ui.RunUntil(() => bens.Latest == "Ada's plan");
        Assert.AreEqual(Outcome.Rejected, Save("ben", bens));
        Assert.AreEqual("Ada's plan", name);
        Assert.AreEqual(("Ben's plan", true), (bens.Text, bens.HasConflict));

        // Ben has looked by now and still wants their own. But the host has changed the text itself and told nobody yet.
        bens.Rebase();
        name = "The host's plan";
        Assert.AreEqual(Outcome.Rejected, Save("ben", bens));
        Assert.AreEqual("The host's plan", name);
        ui.RunUntil(() => bens.Latest == "The host's plan");
        Assert.AreEqual(("Ben's plan", true), (bens.Text, bens.HasConflict));

        foreach (Session session in people)
            ui.Await(session.DisposeAsync().AsTask());
        ui.Await(host.DisposeAsync().AsTask());

        Outcome Save(string person, TextDraft draft)
        {
            ui.Click(person);
            ui.RunUntil(() => draft.Answer is not null);
            return draft.Answer!.Value.Outcome;
        }
    }

    private static TextDraft Draft(Session session)
    {
        Reading<string> reading = session.Watch("name", Codecs.String);
        var draft = new TextDraft((text, version) => session.Send("name", "rename", Renames, new Rename(version, text)));
        draft.Load(reading.Version, reading.Value);
        reading.Changed += () => draft.Receive(reading.Version, reading.Value);
        return draft;
    }

    private sealed record Rename(long Version, string Text);

    [JsonSerializable(typeof(Rename))]
    private sealed partial class DraftShapes : JsonSerializerContext;
}
