using KurrentDB.Client;
using Windlet.Synchroniser.Contracts.Events.Accounting;
using Windlet.Synchroniser.Core;
using Windlet.Synchroniser.Platform;
using Windlet.Synchroniser.Platform.Model;
using Windlet.Synchroniser.Tests.Fakes;

namespace Windlet.Synchroniser.Tests;

/// <summary>The support thread: one document per message, one saying where the thread stands, and what is told of them.</summary>
public class SupportTests
{
    private const string Tenant = "tenant-a";
    private const string Admin = "admin-7";
    private static readonly DateTime T0 = new(2026, 11, 2, 9, 0, 0, DateTimeKind.Utc);

    private FakePlatformStore _store = null!;
    private RecordingLogger _log = null!;
    private FakePublisher _hub = null!;
    private FakeChangeStream _stream = null!;
    private SynchroniserService _sut = null!;

    [SetUp]
    public void Setup()
    {
        _store = new FakePlatformStore();
        _log = new RecordingLogger();
        _hub = new FakePublisher();
        _stream = new FakeChangeStream();
        _sut = Service();
        _sut.StartLiveProcessing();
        _store.Index(new PlatformDoc { Id = Tenant, DocType = DocTypes.Account, TenantId = Tenant }, Tenant);
    }

    private SynchroniserService Service() => new(_store, _hub, Events.Params(_store, "Windlet.Synchroniser.Platform"), _log, _stream);

    private Task Fold<T>(T e, DateTime at, ulong position, string sender = Tenant, string kind = "person") where T : class
    {
        var (data, meta) = Events.Of(e, Tenant, Tenant, at, new Dictionary<string, string> { ["sender-id"] = sender, ["sender-kind"] = kind });
        return _sut.FoldAsync(typeof(T).Name, at, data.GetRawText(), meta.GetRawText(), default, new Position(position, position));
    }

    private Task Write(string id, DateTime at, ulong position, string words = "my job never started") =>
        Fold(new FeedbackSubmittedV2 { FeedbackId = id, Message = words, Page = "/orders", Context = new() { ["pageTitle"] = "Orders" }, Trail = ["09:00:00 open orders"] }, at, position);

    private Task Answer(string id, DateTime at, ulong position, string words = "looking now") =>
        Fold(new SupportReplyPostedV3 { ReplyId = id, Message = words }, at, position, Admin, "admin");

    private PlatformDoc Thread => _store[SynchroniserService.SupportThreadId, Tenant];

    [Test]
    public async Task A_message_keeps_its_moment_and_its_sender_and_an_answer_its_administrator_and_its_email_waits()
    {
        await Write("f-1", T0, 100);
        await Answer("r-1", T0.AddMinutes(5), 200);

        var (message, answer) = (_store["f-1", Tenant], _store["r-1", Tenant]);
        Assert.Multiple(() =>
        {
            Assert.That((message.DocType, message.Message, message.Page, message.CreatedAt), Is.EqualTo((DocTypes.Feedback, (string?)"my job never started", (string?)"/orders", (DateTime?)T0)));
            Assert.That(Flat.Parse<Dictionary<string, string>>(message.ContextJson)!["pageTitle"], Is.EqualTo("Orders"));
            Assert.That(Flat.Parse<List<string>>(message.TrailJson), Is.EqualTo(new[] { "09:00:00 open orders" }));
            Assert.That((message.SenderId, message.SenderKind), Is.EqualTo(((string?)Tenant, (string?)"person")));
            Assert.That((answer.DocType, answer.SenderId, answer.SenderKind, answer.SupportEmail), Is.EqualTo((DocTypes.SupportReply, (string?)Admin, (string?)"admin", (string?)"pending")));
            Assert.That(answer.Email, Is.Null, "no address on what the admin lane reads");
        });
    }

    [Test]
    public async Task The_thread_says_who_waits_since_when_and_an_answer_ends_the_wait()
    {
        await Write("f-1", T0, 100, "first");
        await Write("f-2", T0.AddMinutes(1), 200, "second");
        Assert.Multiple(() =>
        {
            Assert.That(Thread.DocType, Is.EqualTo(DocTypes.SupportThread));
            Assert.That((Thread.SupportLastAuthor, Thread.SupportWaitingSince, Thread.SupportLastMessageAt), Is.EqualTo(((string?)"user", (DateTime?)T0, (DateTime?)T0.AddMinutes(1))));
            Assert.That((Thread.SupportMessages, Thread.SupportUnanswered, Thread.Message, Thread.Page), Is.EqualTo(((int?)2, (int?)2, (string?)"second", (string?)"/orders")));
        });

        await Answer("r-1", T0.AddMinutes(2), 300);
        Assert.That(Thread.SupportWaitingKey, Is.Null, "off the inbox");
        Assert.That((Thread.SupportLastAuthor, Thread.SupportWaitingSince, Thread.SupportMessages, Thread.SupportUnanswered, Thread.Page),
            Is.EqualTo(((string?)"support", (DateTime?)null, (int?)3, (int?)0, (string?)null)));

        await Write("f-3", T0.AddMinutes(3), 400);
        Assert.That((Thread.SupportWaitingSince, Thread.SupportUnanswered), Is.EqualTo(((DateTime?)T0.AddMinutes(3), (int?)1)), "the wait starts again at the new message");
        Assert.That(Thread.SupportWaitingKey, Is.EqualTo(SynchroniserService.CashKey(T0.AddMinutes(3), Tenant)));
    }

    [Test]
    public async Task A_replay_over_the_last_starts_index_counts_nothing_twice_and_a_lost_thread_is_built_again()
    {
        await Write("f-1", T0, 100);
        await Answer("r-1", T0.AddMinutes(1), 200);
        await Write("f-2", T0.AddMinutes(2), 300);
        var counted = (Thread.SupportMessages, Thread.SupportUnanswered, Thread.SupportWaitingSince);

        await Write("f-1", T0, 100);
        await Answer("r-1", T0.AddMinutes(1), 200);
        await Write("f-2", T0.AddMinutes(2), 300);
        Assert.That((Thread.SupportMessages, Thread.SupportUnanswered, Thread.SupportWaitingSince), Is.EqualTo(counted));

        _store.Remove(SynchroniserService.SupportThreadId, Tenant);
        await Write("f-1", T0, 100);
        await Answer("r-1", T0.AddMinutes(1), 200);
        await Write("f-2", T0.AddMinutes(2), 300);
        Assert.That((Thread.SupportMessages, Thread.SupportUnanswered, Thread.SupportWaitingSince), Is.EqualTo(counted));
    }

    [Test]
    public async Task A_message_refused_moves_no_thread_and_a_document_where_the_thread_stands_is_not_written_over()
    {
        await Write("f-1", T0, 100, "first");
        await Write("f-1", T0.AddMinutes(1), 200, "other words");
        await Write(Tenant, T0.AddMinutes(2), 300, "over the account");
        Assert.That((Thread.SupportMessages, Thread.Message), Is.EqualTo(((int?)1, (string?)"first")));

        _store.Remove(SynchroniserService.SupportThreadId, Tenant);
        await Write(SynchroniserService.SupportThreadId, T0.AddMinutes(3), 400, "takes its place");
        await Write("f-2", T0.AddMinutes(4), 500);
        Assert.That(Thread.DocType, Is.EqualTo(DocTypes.Feedback));
        Assert.That(_log.Errors.Any(e => e.Contains("where its thread stands")), Is.True);
    }

    [Test]
    public async Task Each_message_is_told_on_the_accounts_stream_and_the_admin_feed_ids_and_author_only()
    {
        await Write("f-1", T0, 100, "my job never started");
        await Answer("r-1", T0.AddMinutes(1), 200, "looking now");

        var own = _stream.Appended.Where(t => t.TenantId == Tenant).Select(t => t.Envelope).ToList();
        var feed = _stream.Appended.Where(t => t.TenantId == SynchroniserService.AdminFeed).Select(t => t.Envelope).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(own.Select(e => e["type"]!.GetValue<string>()), Is.EqualTo(new[] { "FeedbackSubmitted", "SupportReplyPosted" }));
            Assert.That(feed.Select(e => e["type"]!.GetValue<string>()), Is.EqualTo(new[] { "FeedbackSubmitted", "SupportReplyPosted" }));
            Assert.That(own[1]["data"]!.AsObject().Select(p => p.Key), Is.EquivalentTo(new[] { "message_id", "author" }));
            Assert.That(feed[1]["data"]!.AsObject().Select(p => p.Key), Is.EquivalentTo(new[] { "message_id", "author", "account" }));
            Assert.That((feed[1]["data"]!["account"]!.GetValue<string>(), feed[1]["data"]!["author"]!.GetValue<string>()), Is.EqualTo((Tenant, "support")));
            var told = string.Join(' ', _stream.Appended.Select(t => t.Envelope.ToJsonString()));
            Assert.That(told, Does.Not.Contain("my job never started").And.Not.Contain("looking now").And.Not.Contain(Admin));
            Assert.That(_hub.Told.Where(t => t.Message is SupportMessageChanged).Select(t => t.TenantId), Is.EqualTo(new[] { Tenant, Tenant }));
        });
    }

    [Test]
    public async Task What_came_of_the_email_is_on_the_answer_told_to_the_administrators_alone()
    {
        await Answer("r-1", T0, 100);
        await Answer("r-2", T0.AddMinutes(1), 200);
        _stream.Appended.Clear();

        await Fold(new SupportReplyEmailedV1 { ReplyId = "r-1" }, T0.AddMinutes(2), 300, "system:support-email-pm", "system");
        await Fold(new SupportReplyEmailRejectedV1 { ReplyId = "r-2" }, T0.AddMinutes(3), 400, "system:support-email-pm", "system");
        await Fold(new SupportReplyEmailedV1 { ReplyId = "r-unknown" }, T0.AddMinutes(4), 500, "system:support-email-pm", "system");

        Assert.Multiple(() =>
        {
            Assert.That((_store["r-1", Tenant].SupportEmail, _store["r-2", Tenant].SupportEmail), Is.EqualTo(((string?)"sent", (string?)"refused")));
            Assert.That(_stream.Appended.Select(t => (t.TenantId, t.Envelope["type"]!.GetValue<string>())),
                Is.EqualTo(new[] { (SynchroniserService.AdminFeed, "SupportReplyEmailed"), (SynchroniserService.AdminFeed, "SupportReplyEmailRejected") }));
            Assert.That(_log.Errors.Any(e => e.Contains("never declared")), Is.True);
        });
    }

    [Test]
    public async Task A_replay_of_an_answer_keeps_what_came_of_its_email()
    {
        await Answer("r-1", T0, 100);
        await Fold(new SupportReplyEmailedV1 { ReplyId = "r-1" }, T0.AddMinutes(1), 200);
        await Answer("r-1", T0, 100);
        Assert.That(_store["r-1", Tenant].SupportEmail, Is.EqualTo("sent"));
    }

    [Test]
    public async Task An_account_closed_ends_what_waited_for_its_email_and_leaves_what_was_sent()
    {
        await Answer("r-sent", T0, 1);
        await Answer("r-waiting", T0.AddMinutes(1), 2);
        var (emailed, emailedMeta) = Events.Of(new SupportReplyEmailedV1 { ReplyId = "r-sent" }, Tenant, Tenant, T0.AddMinutes(2));
        _sut.ProcessEventAppeared(nameof(SupportReplyEmailedV1), emailed, emailedMeta);

        var (data, meta) = Events.Of(new AccountClosedV1 { Reason = "moving on", ClosedAt = T0.AddDays(1) }, Tenant, Tenant, T0.AddDays(1));
        _sut.ProcessEventAppeared(nameof(AccountClosedV1), data, meta);

        Assert.That(_store["r-waiting", Tenant].SupportEmail, Is.EqualTo("closed"));
        Assert.That(_store["r-sent", Tenant].SupportEmail, Is.EqualTo("sent"));
        Assert.That(ToldClosed(), Is.Zero, "nobody waited: the thread was on no administrator's list");
    }

    [Test]
    public async Task An_account_closed_stamps_its_thread_and_an_account_with_no_thread_makes_none()
    {
        await Write("f-1", T0, 100);
        _stream.Appended.Clear();
        _stream.Positions.Clear();
        var (data, meta) = Events.Of(new AccountClosedV1 { Reason = "moving on", ClosedAt = T0.AddDays(1) }, Tenant, Tenant, T0.AddDays(1));
        _sut.ProcessEventAppeared(nameof(AccountClosedV1), data, meta);
        Assert.That(Thread.ClosedAt, Is.EqualTo(T0.AddDays(1)));
        Assert.That(ToldClosed(), Is.EqualTo(1), "the person waited: the administrators' list loses the thread, so they are told");
        Assert.That(_stream.Appended.Select(t => (t.TenantId, t.Envelope["type"]!.GetValue<string>())),
            Is.EqualTo(new[] { (Tenant, "AccountChanged"), (SynchroniserService.AdminFeed, "SupportThreadClosed") }), "the account hears it closed too (spec#246)");
        Assert.That(_stream.Positions, Has.Count.EqualTo(1), "all one event tells, in one append: a second at its position would be taken as told already");

        _store.Remove(SynchroniserService.SupportThreadId, Tenant);
        _stream.Appended.Clear();
        _sut.ProcessEventAppeared(nameof(AccountClosedV1), data, meta);
        Assert.That(_store.TryGet(SynchroniserService.SupportThreadId, Tenant, out _), Is.False);
        Assert.That(_stream.Appended.Where(t => t.TenantId == SynchroniserService.AdminFeed), Is.Empty, "no thread, nothing for the administrators' list to lose");
    }

    [Test]
    public void An_answer_is_held_until_the_head_and_a_message_is_not()
    {
        var repo = new TestablePlatformRepo();
        Assert.That(repo.Holds(new PlatformDoc { Id = "r-1", DocType = DocTypes.SupportReply }), Is.True);
        Assert.That(repo.Holds(new PlatformDoc { Id = "f-1", DocType = DocTypes.Feedback }), Is.False);
    }

    private int ToldClosed() =>
        _stream.Appended.Count(a => a.TenantId == SynchroniserService.AdminFeed && a.Envelope.ToJsonString().Contains("SupportThreadClosed"));

    private sealed class TestablePlatformRepo() : PlatformDocumentRepo(new FakeElasticsearch().Client, "windlet-platform", 3_600_000, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance)
    {
        public bool Holds(PlatformDoc doc) => HeldUntilLive(doc);
    }
}
