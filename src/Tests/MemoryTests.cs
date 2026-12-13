using System.Security.Cryptography;
using System.Text;
using NUnit.Framework;
using Windlet.Synchroniser.Contracts.Events.Memorising;
using Windlet.Synchroniser.Platform;
using Windlet.Synchroniser.Platform.Model;
using Windlet.Synchroniser.Tests.Fakes;

namespace Windlet.Synchroniser.Tests;

/// <summary>Windlet.Memorising's facts (Windlet.Ui#277): one document per memory in the workspace's partition, its status following its chain, each told as MemoryChanged.</summary>
public class MemoryTests
{
    private const string Workspace = "ws-team";
    private const string Key = "f049e904-2683-58c0-9acf-df12520c6ec5";
    private const string Issue = "https://git.example.org/team/app/issues/12";
    private const string First = "0f8e7d6c-5b4a-4392-8170-6f5e4d3c2b1a";
    private const string Second = "1a2b3c4d-5e6f-4a8b-9c0d-1e2f3a4b5c6d";
    private static readonly DateTime T0 = new(2026, 12, 13, 9, 0, 0, DateTimeKind.Utc);

    private FakePlatformStore _store = null!;
    private FakeChangeStream _stream = null!;
    private RecordingLogger _log = null!;
    private SynchroniserService _sut = null!;

    [SetUp]
    public void Setup()
    {
        _store = new FakePlatformStore();
        _stream = new FakeChangeStream();
        _log = new RecordingLogger();
        _sut = new SynchroniserService(_store, Events.Params(_store, "Windlet.Synchroniser.Platform"), _log, _stream);
        _sut.StartLiveProcessing();
    }

    private void Send(object evt, int seconds = 0, string? tenant = Workspace)
    {
        var (data, meta) = Events.Of(evt, Key, tenant, T0.AddSeconds(seconds),
            new Dictionary<string, string> { ["sender-id"] = "acct-ada", ["sender-kind"] = "agent", ["sender-key-label"] = "laptop" });
        _sut.ProcessEventAppeared(evt.GetType().Name, data, meta);
    }

    private static MemoryRememberedV1 Remembered(string id, string? supersedes = null, string content = "Kept the parser pure: the clock is passed in.") => new()
    {
        MemoryId = id, Project = "windlet", Issue = Issue, Change = ["0123456789abcdef0123456789abcdef01234567"], Kind = "reasoning", Content = content,
        Tags = ["testing", "deploy-local"], Supersedes = supersedes
    };

    private static string IssueHash => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Issue))).ToLowerInvariant();
    private PlatformDoc Memory(string id) => _store["memory:" + IssueHash + ":" + id, Workspace];
    private List<(string TenantId, string Type, string? Event)> Told => _stream.Told.ToList();

    [Test]
    public void A_memory_is_one_document_in_the_workspaces_partition_with_who_wrote_it_and_is_told()
    {
        Send(Remembered(First));
        var doc = Memory(First);
        Assert.Multiple(() =>
        {
            Assert.That((doc.DocType, doc.TenantId, doc.Status, doc.MemoryId, doc.MemoryProject, doc.MemoryIssue, doc.MemoryKind),
                Is.EqualTo((DocTypes.Memory, Workspace, "live", First, "windlet", Issue, "reasoning")));
            Assert.That((doc.Message, doc.MemoryTags, doc.MemoryChangeJson), Is.EqualTo(("Kept the parser pure: the clock is passed in.", "|testing|deploy-local|", "[\"0123456789abcdef0123456789abcdef01234567\"]")));
            Assert.That((doc.SenderId, doc.SenderKind, doc.SenderKeyLabel, doc.CreatedAt), Is.EqualTo(("acct-ada", "agent", "laptop", (DateTime?)T0)));
            Assert.That(Told, Is.EqualTo(new[] { (Workspace, "MemoryChanged", (string?)"MemoryRemembered") }));
        });
        var told = _stream.Appended.Single().Envelope;
        Assert.That(told["data"]!.ToJsonString(), Does.Not.Contain("parser"), "the content is read back by recall-memories, never told");
        Assert.That((told["data"]!["memory_id"]!.GetValue<string>(), told["data"]!["status"]!.GetValue<string>(), told["correlationid"]!.GetValue<string>()), Is.EqualTo((First, "live", Key)));
    }

    [Test]
    public void A_correction_supersedes_the_memory_it_names_and_forgetting_it_brings_that_one_back()
    {
        Send(Remembered(First));
        Send(Remembered(Second, supersedes: First, content: "Corrected: the clock is a parameter of the handler."), 1);
        Assert.That((Memory(First).Status, Memory(First).MemorySupersededBy, Memory(Second).Status, Memory(Second).MemorySupersedes),
            Is.EqualTo(("superseded", Second, "live", First)));

        Send(new MemoryForgottenV1 { MemoryId = Second, Issue = Issue, Reason = "wrong after all", Supersedes = First }, 2);
        Assert.That((Memory(Second).Status, Memory(Second).MemoryReason, Memory(Second).MemorySupersedes), Is.EqualTo(("forgotten", "wrong after all", (string?)null)));
        Assert.That((Memory(First).Status, Memory(First).MemorySupersededBy, Memory(First).UpdatedAt), Is.EqualTo(("live", (string?)null, (DateTime?)T0.AddSeconds(2))));
        Assert.That(Told.Select(t => t.Event), Is.EqualTo(new[] { "MemoryRemembered", "MemoryRemembered", "MemoryForgotten" }));
    }

    [Test]
    public void Forgetting_the_middle_of_a_chain_links_its_neighbours()
    {
        const string third = "2b3c4d5e-6f7a-4b8c-9d0e-1f2a3b4c5d6e";
        Send(Remembered(First));
        Send(Remembered(Second, supersedes: First), 1);
        Send(Remembered(third, supersedes: Second), 2);
        Send(new MemoryForgottenV1 { MemoryId = Second, Issue = Issue, Reason = "noise", Supersedes = First, SupersededBy = third }, 3);
        Assert.That((Memory(First).Status, Memory(First).MemorySupersededBy, Memory(third).MemorySupersedes, Memory(third).Status),
            Is.EqualTo(("superseded", third, First, "live")));
    }

    [Test]
    public void A_refusal_is_a_document_of_its_own_and_tells_the_field_and_reason_never_a_memory_over_it()
    {
        Send(Remembered(First));
        Send(new MemoryRefusedV1 { Subject = First, Issue = Issue, Command = "remember", Field = "MemoryId", Reason = "MemoryId is used by another memory: memories are immutable.", Attempt = "ab12" }, 1);
        var refusal = _store["memory-refused:" + IssueHash + ":ab12", Workspace];
        Assert.That((refusal.DocType, refusal.Status, refusal.MemoryId, refusal.MemoryField, refusal.MemoryCommand, refusal.Message),
            Is.EqualTo((DocTypes.Memory, "refused", First, "MemoryId", "remember", (string?)null)));
        Assert.That(Memory(First).Status, Is.EqualTo("live"), "the memory the refusal names stands");
        var told = _stream.Appended.Last().Envelope["data"]!;
        Assert.That((told["event"]!.GetValue<string>(), told["field"]!.GetValue<string>(), told["status"]!.GetValue<string>()), Is.EqualTo(("MemoryRefused", "MemoryId", "refused")));
    }

    [Test]
    public void A_memory_folded_again_keeps_its_document_and_is_told_again_and_one_with_no_workspace_is_not_projected()
    {
        Send(Remembered(First));
        Send(Remembered(Second, supersedes: First), 1);
        Send(Remembered(First), 2);
        Assert.That((Memory(First).Status, Memory(First).CreatedAt), Is.EqualTo(("superseded", (DateTime?)T0)), "a replay over the index keeps what it holds");
        Assert.That(Told.Select(t => t.Event), Is.EqualTo(new[] { "MemoryRemembered", "MemoryRemembered", "MemoryRemembered" }), "told again, for a stream whose checkpoint is behind");

        Send(Remembered("3c4d5e6f-7a8b-4c9d-8e0f-1a2b3c4d5e6f"), 3, tenant: null);
        Assert.That(_store.OfType(DocTypes.Memory).Count(), Is.EqualTo(2));
        Assert.That(Told, Has.Count.EqualTo(3), "a gap tells nothing");
    }

    [Test]
    public void A_replay_over_the_index_the_last_start_left_relinks_the_chain_as_it_was()
    {
        const string third = "2b3c4d5e-6f7a-4b8c-9d0e-1f2a3b4c5d6e";
        void History()
        {
            Send(Remembered(First));
            Send(Remembered(Second, supersedes: First), 1);
            Send(new MemoryForgottenV1 { MemoryId = Second, Issue = Issue, Reason = "wrong", Supersedes = First }, 2);
            Send(Remembered(third, supersedes: First), 3);
        }
        History();
        var before = (Memory(First).Status, Memory(First).MemorySupersededBy, Memory(Second).Status, Memory(third).Status);
        Assert.That(before, Is.EqualTo(("superseded", third, "forgotten", "live")));

        _sut = new SynchroniserService(_store, Events.Params(_store, "Windlet.Synchroniser.Platform"), _log, _stream);
        _sut.StartLiveProcessing();
        History();
        Assert.That((Memory(First).Status, Memory(First).MemorySupersededBy, Memory(Second).Status, Memory(third).Status), Is.EqualTo(before));
        Assert.That(Memory(Second).Message, Is.Null, "a forgotten memory stays without its content");
    }

    [Test]
    public void A_forgotten_memory_keeps_why_it_went_but_not_what_it_said()
    {
        Send(Remembered(First, content: "the key is sk-live-123"));
        Send(new MemoryForgottenV1 { MemoryId = First, Issue = Issue, Reason = "a secret was written" }, 1);
        var doc = Memory(First);
        Assert.That((doc.Status, doc.MemoryReason, doc.Message, doc.MemoryTags, doc.MemoryChangeJson, doc.MemoryKind, doc.MemoryIssue),
            Is.EqualTo(("forgotten", "a secret was written", (string?)null, (string?)null, (string?)null, "reasoning", Issue)));
    }

    [Test]
    public void Forgetting_a_memory_never_folded_is_logged_and_tells_nothing()
    {
        Send(new MemoryForgottenV1 { MemoryId = First, Issue = Issue, Reason = "gone" });
        Assert.That(_store.OfType(DocTypes.Memory), Is.Empty);
        Assert.That(Told, Is.Empty);
    }
}
