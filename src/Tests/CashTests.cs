using KurrentDB.Client;
using Windlet.Synchroniser.Contracts.Events.Accounting;
using Windlet.Synchroniser.Core;
using Windlet.Synchroniser.Platform;
using Windlet.Synchroniser.Platform.Model;
using Windlet.Synchroniser.Tests.Fakes;

namespace Windlet.Synchroniser.Tests;

/// <summary>
/// An account's cash (spec#203): one flat Cash document holding the balance in whole millionths and one document per fact, each fact told
/// on the account's stream and the admin feed. The balance is a sum, so what every start replays over the last index must add nothing.
/// </summary>
public class CashTests
{
    private const string Tenant = "be9e0176-d898-40a0-b558-eaa6f748b6aa";
    private const string Admin = "9a1b2c3d-0000-4000-8000-00000000ad01";
    private static readonly DateTime T0 = new(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc);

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
        _sut = new SynchroniserService(_store, _hub, Events.Params(_store, "Windlet.Synchroniser.Platform"), _log, _stream);
        _sut.StartLiveProcessing();
        _store.Index(new PlatformDoc { Id = Tenant, DocType = DocTypes.Account, TenantId = Tenant }, Tenant);
        _store.MadeSearchable.Clear();
    }

    private Task Grant(string grantId, long amount, DateTime at, ulong position, string tenant = Tenant, ulong? prepare = null)
    {
        var (data, meta) = Events.Of(new CashGrantedV1 { GrantId = grantId, Amount = amount, Reason = "beta credit", At = at }, tenant, tenant, at,
            new Dictionary<string, string> { ["sender-id"] = Admin, ["sender-kind"] = "admin" });
        return _sut.FoldAsync(nameof(CashGrantedV1), at, data.GetRawText(), meta.GetRawText(), default, new Position(position, prepare ?? position));
    }

    [Test]
    public async Task Each_grant_adds_to_the_one_cash_document_and_is_a_document_of_its_own()
    {
        await Grant("g-1", 25_000_000, T0, 100);
        await Grant("g-2", 1, T0.AddMinutes(1), 200);

        var cash = _store[SynchroniserService.CashId, Tenant];
        var first = _store[SynchroniserService.CashFactId("CashGranted", "g-1"), Tenant];
        var second = _store[SynchroniserService.CashFactId("CashGranted", "g-2"), Tenant];
        Assert.Multiple(() =>
        {
            Assert.That((cash.DocType, cash.CashBalance, cash.CashPosition, cash.Applies), Is.EqualTo((DocTypes.Cash, (long?)25_000_001, (long?)200, T0.AddMinutes(1))));
            Assert.That((first.DocType, first.CashFactType, first.CashRef, first.CashAmount, first.CashBalance, first.Reason, first.SenderId, first.SenderKind, first.Applies),
                Is.EqualTo((DocTypes.CashFact, (string?)"CashGranted", (string?)"g-1", (long?)25_000_000, (long?)25_000_000, (string?)"beta credit", (string?)Admin, (string?)"admin", T0)));
            Assert.That(second.CashBalance, Is.EqualTo(25_000_001));
            Assert.That(string.CompareOrdinal(first.CashKey, second.CashKey), Is.Negative, "history pages by this key, so its order is the facts' order");
            Assert.That(_store[Tenant, Tenant].DocType, Is.EqualTo(DocTypes.Account), "the account's own document is not written over");
        });
    }

    [Test]
    public async Task What_a_start_replays_over_the_last_index_adds_nothing_and_what_it_had_not_reached_adds_once()
    {
        await Grant("g-1", 25_000_000, T0, 100);
        await Grant("g-2", 1_000_000, T0.AddMinutes(1), 200);
        await Grant("g-1", 25_000_000, T0, 100);
        await Grant("g-2", 1_000_000, T0.AddMinutes(1), 200);
        Assert.That(_store[SynchroniserService.CashId, Tenant].CashBalance, Is.EqualTo(26_000_000));

        await Grant("g-3", 3_000_000, T0.AddMinutes(2), 300);
        Assert.That(_store[SynchroniserService.CashId, Tenant].CashBalance, Is.EqualTo(29_000_000));
    }

    [Test]
    public async Task Two_facts_of_one_append_share_a_commit_position_and_each_adds_once()
    {
        await Grant("g-1", 25_000_000, T0, 500, prepare: 480);
        await Grant("g-2", 1_000_000, T0, 500, prepare: 500);
        Assert.That(_store[SynchroniserService.CashId, Tenant].CashBalance, Is.EqualTo(26_000_000));
        Assert.That(_store[SynchroniserService.CashFactId("CashGranted", "g-2"), Tenant].CashBalance, Is.EqualTo(26_000_000));

        await Grant("g-1", 25_000_000, T0, 500, prepare: 480);
        await Grant("g-2", 1_000_000, T0, 500, prepare: 500);
        Assert.That(_store[SynchroniserService.CashId, Tenant].CashBalance, Is.EqualTo(26_000_000));
    }

    [Test]
    public async Task A_stop_between_the_facts_document_and_the_cash_document_adds_the_fact_once_when_it_comes_again()
    {
        await Grant("g-1", 25_000_000, T0, 100);
        _store.Index(new PlatformDoc { Id = SynchroniserService.CashFactId("CashGranted", "g-2"), DocType = DocTypes.CashFact, TenantId = Tenant, CashBalance = 26_000_000, CashAmount = 1_000_000 }, Tenant);

        await Grant("g-2", 1_000_000, T0.AddMinutes(1), 200);

        Assert.That(_store[SynchroniserService.CashId, Tenant].CashBalance, Is.EqualTo(26_000_000));
    }

    [Test]
    public async Task A_grant_is_told_on_the_accounts_stream_and_with_who_gave_it_on_the_admin_feed_once_searchable()
    {
        var searchableWhenTold = new List<string[]>();
        _stream.OnAppend = (_, _) => searchableWhenTold.Add(_store.MadeSearchable.ToArray());

        await Grant("g-1", 25_000_000, T0, 100);

        var account = _stream.Appended.Single(t => t.TenantId == Tenant).Envelope;
        var feed = _stream.Appended.Single(t => t.TenantId == SynchroniserService.AdminFeed).Envelope;
        Assert.Multiple(() =>
        {
            Assert.That(_stream.Appended, Has.Count.EqualTo(2));
            Assert.That((account["type"]!.GetValue<string>(), account["correlationid"]!.GetValue<string>()), Is.EqualTo(("CashGranted", "g-1")));
            Assert.That(account["data"]!.ToJsonString(), Is.EqualTo("""{"grant_id":"g-1","amount":25000000,"balance":25000000,"reason":"beta credit"}"""), "an account never reads who the administrator was");
            Assert.That(feed["type"]!.GetValue<string>(), Is.EqualTo("CashGranted"));
            Assert.That(feed["data"]!.ToJsonString(), Is.EqualTo($$"""{"grant_id":"g-1","amount":25000000,"balance":25000000,"reason":"beta credit","account":"{{Tenant}}","granted_by":"{{Admin}}"}"""));
            Assert.That(searchableWhenTold.First(), Does.Contain(Tenant), "searchable before the stream hears it");
            Assert.That(_hub.Told.Select(t => t.Message).OfType<AccountChanged>().Single().Event, Is.EqualTo(nameof(CashGrantedV1)));
        });
    }

    [Test]
    public async Task A_fact_a_replay_skips_is_still_offered_to_the_stream_with_the_balance_it_left()
    {
        await Grant("g-1", 25_000_000, T0, 100);
        await Grant("g-2", 1_000_000, T0.AddMinutes(1), 200);
        _stream.Appended.Clear();
        _stream.Positions.Clear();
        _hub.Told.Clear();

        await Grant("g-1", 25_000_000, T0, 100);

        Assert.Multiple(() =>
        {
            Assert.That(_stream.Appended.Select(t => t.Envelope["data"]!["balance"]!.GetValue<long>()), Is.EqualTo(new[] { 25_000_000L, 25_000_000L }));
            Assert.That(_stream.Positions.First(), Is.EqualTo(new Position(100, 100)), "the stream's own checkpoint decides whether it tells it again");
            Assert.That(_hub.Told, Is.Empty, "a catch-up tells the hub nothing");
        });
    }

    [Test]
    public async Task An_account_never_declared_takes_no_cash()
    {
        await Grant("g-1", 25_000_000, T0, 100, tenant: "c0ffee00-d898-40a0-b558-eaa6f748b6ab");

        Assert.Multiple(() =>
        {
            Assert.That(_stream.Appended, Is.Empty);
            Assert.That(_store.OfType(DocTypes.Cash), Is.Empty);
        });
    }

    [Test]
    public async Task A_fact_that_names_another_document_of_the_accounts_partition_is_not_written_over_it()
    {
        _store.Index(new PlatformDoc { Id = SynchroniserService.CashId, DocType = DocTypes.Feedback, TenantId = Tenant }, Tenant);

        await Grant("g-1", 25_000_000, T0, 100);

        Assert.That(_store[SynchroniserService.CashId, Tenant].DocType, Is.EqualTo(DocTypes.Feedback));
        Assert.That(_stream.Appended, Is.Empty);
    }

    [Test]
    public void The_cash_document_waits_for_the_head_of_a_replay_as_what_an_outside_reader_acts_on_does()
    {
        var repo = new TestablePlatformRepo();

        Assert.That(repo.Holds(new PlatformDoc { Id = SynchroniserService.CashId, DocType = DocTypes.Cash }), Is.True);
    }

    private sealed class TestablePlatformRepo() : PlatformDocumentRepo(new FakeElasticsearch().Client, "windlet-platform", 3_600_000, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance)
    {
        public bool Holds(PlatformDoc doc) => HeldUntilLive(doc);
    }
}
