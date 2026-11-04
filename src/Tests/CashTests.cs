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

    private Task Fold<T>(T e, string name, DateTime at, ulong position, string tenant = Tenant) where T : class
    {
        var (data, meta) = Events.Of(e, tenant, tenant, at, new Dictionary<string, string> { ["sender-id"] = "payment-webhook", ["sender-kind"] = "system" });
        return _sut.FoldAsync(name, at, data.GetRawText(), meta.GetRawText(), default, new Position(position, position));
    }

    private Task Bought(string payment, long amount, DateTime at, ulong position, string customer = "cus_1") => Fold(new CashBoughtV1
    {
        PaymentRef = payment, Amount = amount, Currency = "EUR", Kind = "top-up", CustomerRef = customer, InvoiceRef = "in_1", BoughtBy = "person-1", At = at
    }, nameof(CashBoughtV1), at, position);

    private Task TakenBack(string reference, string payment, long amount, DateTime at, ulong position) => Fold(new CashTakenBackV1
    {
        Ref = reference, PaymentRef = payment, Amount = amount, Reason = "the dispute was opened", At = at
    }, nameof(CashTakenBackV1), at, position);

    [Test]
    public async Task A_taking_and_its_restoring_in_one_second_keep_two_places_in_the_history_in_their_order()
    {
        await TakenBack("re_1", "pay_1", 5_000_000, T0, 100);
        await Restored("re_1", 5_000_000, T0, 200);

        var taken = _store[SynchroniserService.CashFactId("CashTakenBack", "re_1"), Tenant];
        var restored = _store[SynchroniserService.CashFactId("CashRestored", "re_1"), Tenant];
        Assert.That(string.CompareOrdinal(taken.CashKey, restored.CashKey), Is.Negative, "history pages by this key below the last it served, so a shared one would lose a fact");
    }

    private Task Restored(string reference, long amount, DateTime at, ulong position) => Fold(new CashRestoredV1
    {
        Ref = reference, Amount = amount, Reason = "the dispute was won", At = at
    }, nameof(CashRestoredV1), at, position);

    [Test]
    public async Task A_purchase_adds_what_it_bought_before_tax_keeps_who_bought_it_and_the_customer_on_the_cash_document()
    {
        await Bought("pay_1", 50_000_000, T0, 100);

        var cash = _store[SynchroniserService.CashId, Tenant];
        var fact = _store[SynchroniserService.CashFactId("CashBought", "pay_1"), Tenant];
        Assert.Multiple(() =>
        {
            Assert.That((cash.CashBalance, cash.CashCustomerRef), Is.EqualTo(((long?)50_000_000, (string?)"cus_1")));
            Assert.That((fact.CashFactType, fact.CashRef, fact.CashAmount, fact.CashBalance, fact.CashBoughtBy, fact.SenderKind), Is.EqualTo(((string?)"CashBought", (string?)"pay_1", (long?)50_000_000, (long?)50_000_000, (string?)"person-1", (string?)"system")));
        });
    }

    [Test]
    public async Task A_purchase_is_told_to_the_account_with_its_references_and_on_the_feed_without_the_customers()
    {
        await Bought("pay_1", 50_000_000, T0, 100);

        var account = _stream.Appended.Single(t => t.TenantId == Tenant).Envelope;
        var feed = _stream.Appended.Single(t => t.TenantId == SynchroniserService.AdminFeed).Envelope;
        Assert.Multiple(() =>
        {
            Assert.That((account["type"]!.GetValue<string>(), account["correlationid"]!.GetValue<string>()), Is.EqualTo(("CashBought", "pay_1")));
            Assert.That(account["data"]!.ToJsonString(), Is.EqualTo("""{"payment_ref":"pay_1","amount":50000000,"currency":"EUR","balance":50000000,"kind":"top-up","bought_by":"person-1","customer_ref":"cus_1","invoice_ref":"in_1"}"""));
            Assert.That(feed["data"]!.ToJsonString(), Is.EqualTo($$"""{"payment_ref":"pay_1","amount":50000000,"currency":"EUR","balance":50000000,"kind":"top-up","bought_by":"person-1","account":"{{Tenant}}"}"""));
        });
    }

    [Test]
    public async Task Cash_taken_back_can_leave_the_balance_below_zero_and_a_restoration_adds_it_back_each_told()
    {
        await Bought("pay_1", 50_000_000, T0, 100);
        await Fold(new CashGrantedV1 { GrantId = "g-1", Amount = 1, At = T0 }, nameof(CashGrantedV1), T0, 150);
        await TakenBack("dp_1", "pay_1", 60_000_000, T0.AddMinutes(1), 200);

        var taken = _store[SynchroniserService.CashFactId("CashTakenBack", "dp_1"), Tenant];
        Assert.Multiple(() =>
        {
            Assert.That(_store[SynchroniserService.CashId, Tenant].CashBalance, Is.EqualTo(-9_999_999));
            Assert.That((taken.CashAmount, taken.CashBalance, taken.CashPaymentRef, taken.Reason), Is.EqualTo(((long?)-60_000_000, (long?)-9_999_999, (string?)"pay_1", (string?)"the dispute was opened")));
            Assert.That(_store[SynchroniserService.CashId, Tenant].CashCustomerRef, Is.EqualTo("cus_1"), "a later fact keeps the customer");
        });
        await Restored("dp_1", 60_000_000, T0.AddMinutes(2), 300);

        Assert.That(_store[SynchroniserService.CashId, Tenant].CashBalance, Is.EqualTo(50_000_001));
        var told = _stream.Appended.Where(t => t.TenantId == Tenant).Select(t => t.Envelope).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(told.Select(e => e["type"]!.GetValue<string>()), Is.EqualTo(new[] { "CashBought", "CashGranted", "CashTakenBack", "CashRestored" }));
            Assert.That(told[2]["data"]!.ToJsonString(), Is.EqualTo("""{"ref":"dp_1","payment_ref":"pay_1","amount":60000000,"balance":-9999999,"reason":"the dispute was opened"}"""));
            Assert.That(told[3]["data"]!.ToJsonString(), Is.EqualTo("""{"ref":"dp_1","amount":60000000,"balance":50000001,"reason":"the dispute was won"}"""));
            Assert.That(_stream.Appended.Where(t => t.TenantId == SynchroniserService.AdminFeed).Select(t => t.Envelope["data"]!["account"]!.GetValue<string>()).Distinct(), Is.EqualTo(new[] { Tenant }));
        });
    }

    [Test]
    public async Task What_a_start_replays_of_the_money_facts_adds_nothing_and_the_customer_stays()
    {
        await Bought("pay_1", 50_000_000, T0, 100);
        await TakenBack("re_1", "pay_1", 20_000_000, T0.AddMinutes(1), 200);
        await Restored("re_1", 20_000_000, T0.AddMinutes(2), 300);

        await Bought("pay_1", 50_000_000, T0, 100);
        await TakenBack("re_1", "pay_1", 20_000_000, T0.AddMinutes(1), 200);
        await Restored("re_1", 20_000_000, T0.AddMinutes(2), 300);

        var cash = _store[SynchroniserService.CashId, Tenant];
        Assert.Multiple(() =>
        {
            Assert.That((cash.CashBalance, cash.CashCustomerRef), Is.EqualTo(((long?)50_000_000, (string?)"cus_1")));
            Assert.That(_store[SynchroniserService.CashFactId("CashTakenBack", "re_1"), Tenant].CashBalance, Is.EqualTo(30_000_000));
        });
    }

    [Test]
    public async Task A_money_fact_on_an_account_never_declared_or_naming_nothing_is_not_projected()
    {
        await Fold(new CashBoughtV1 { PaymentRef = "pay_1", Amount = 1, At = T0 }, nameof(CashBoughtV1), T0, 100, tenant: "c0ffee00-d898-40a0-b558-eaa6f748b6ab");
        await Fold(new CashBoughtV1 { PaymentRef = "", Amount = 1, At = T0 }, nameof(CashBoughtV1), T0, 200);
        await Fold(new CashTakenBackV1 { Ref = "", Amount = 1, At = T0 }, nameof(CashTakenBackV1), T0, 300);
        await Fold(new CashRestoredV1 { Ref = "", Amount = 1, At = T0 }, nameof(CashRestoredV1), T0, 400);

        Assert.That(_store.OfType(DocTypes.Cash), Is.Empty);
        Assert.That(_stream.Appended, Is.Empty);
    }

    private const string Order = "4f1e9c2a-0000-4000-8000-0000000000a1";

    private Task Drawn(string reference, long amount, DateTime at, ulong position, string kind = "compute")
    {
        var (data, meta) = Events.Of(new CashDrawnV1 { Ref = reference, Kind = kind, Amount = amount, Currency = "EUR", At = at }, Tenant, Tenant, at,
            new Dictionary<string, string> { ["sender-id"] = "system:funding-pm", ["sender-kind"] = "system" });
        return _sut.FoldAsync(nameof(CashDrawnV1), at, data.GetRawText(), meta.GetRawText(), default, new Position(position, position));
    }

    private void AnOrder() =>
        _store.Index(new PlatformDoc { Id = Order, DocType = DocTypes.Order, TenantId = Tenant, CorrelationId = Order, Phase = "ended", Applies = T0 }, Tenant);

    [Test]
    public async Task A_draw_takes_its_amount_from_the_balance_and_is_a_fact_that_took()
    {
        await Bought("pay_1", 50_000_000, T0, 100);
        await Drawn(Order, 1_250_000, T0.AddMinutes(1), 200);

        var fact = _store[SynchroniserService.CashFactId("CashDrawn", Order), Tenant];
        Assert.Multiple(() =>
        {
            Assert.That(_store[SynchroniserService.CashId, Tenant].CashBalance, Is.EqualTo(48_750_000));
            Assert.That((fact.DocType, fact.CashFactType, fact.CashRef, fact.CashAmount, fact.CashBalance, fact.SenderId, fact.SenderKind),
                Is.EqualTo((DocTypes.CashFact, (string?)"CashDrawn", (string?)Order, (long?)-1_250_000, (long?)48_750_000, (string?)"system:funding-pm", (string?)"system")));
            Assert.That(_hub.Told.Select(t => t.Message).OfType<AccountChanged>().Select(m => m.Event), Does.Contain(nameof(CashDrawnV1)));
        });
    }

    [Test]
    public async Task A_draw_is_told_to_the_account_and_with_the_account_on_the_admin_feed()
    {
        await Drawn(Order, 1_250_000, T0, 100);

        var account = _stream.Appended.Single(t => t.TenantId == Tenant).Envelope;
        var feed = _stream.Appended.Single(t => t.TenantId == SynchroniserService.AdminFeed).Envelope;
        Assert.Multiple(() =>
        {
            Assert.That((account["type"]!.GetValue<string>(), account["correlationid"]!.GetValue<string>()), Is.EqualTo(("CashDrawn", Order)));
            Assert.That(account["data"]!.ToJsonString(), Is.EqualTo($$"""{"ref":"{{Order}}","kind":"compute","amount":1250000,"currency":"EUR","balance":-1250000}"""));
            Assert.That(feed["type"]!.GetValue<string>(), Is.EqualTo("CashDrawn"));
            Assert.That(feed["data"]!.ToJsonString(), Is.EqualTo($$"""{"ref":"{{Order}}","kind":"compute","amount":1250000,"currency":"EUR","balance":-1250000,"account":"{{Tenant}}"}"""));
        });
    }

    [Test]
    public async Task A_replayed_draw_takes_nothing_more_and_leaves_its_order_drawn_the_same()
    {
        AnOrder();
        await Bought("pay_1", 50_000_000, T0, 100);
        await Drawn(Order, 1_250_000, T0.AddMinutes(1), 200);
        await Bought("pay_1", 50_000_000, T0, 100);
        await Drawn(Order, 1_250_000, T0.AddMinutes(1), 200);

        Assert.Multiple(() =>
        {
            Assert.That(_store[SynchroniserService.CashId, Tenant].CashBalance, Is.EqualTo(48_750_000));
            Assert.That(_store[Order, Tenant].DrawnMillionths, Is.EqualTo(1_250_000));
        });
    }

    [Test]
    public async Task A_compute_draw_marks_its_order_drawn_and_tells_the_orders_page()
    {
        AnOrder();
        await Drawn(Order, 1_250_000, T0.AddMinutes(1), 100);

        var order = _store[Order, Tenant];
        Assert.Multiple(() =>
        {
            Assert.That((order.DocType, order.DrawnMillionths, order.Phase), Is.EqualTo((DocTypes.Order, (long?)1_250_000, (string?)"ended")));
            var told = _hub.Told.Select(t => t.Message).OfType<OrderChanged>().Single();
            Assert.That((told.OrderId, told.Event), Is.EqualTo((Order, nameof(CashDrawnV1))));
        });
    }

    [Test]
    public async Task A_draw_for_an_order_never_declared_takes_the_cash_and_makes_no_order()
    {
        await Drawn(Order, 1_250_000, T0, 100);

        Assert.Multiple(() =>
        {
            Assert.That(_store[SynchroniserService.CashId, Tenant].CashBalance, Is.EqualTo(-1_250_000));
            Assert.That(_store.OfType(DocTypes.Order), Is.Empty, "no phantom order");
            Assert.That(_hub.Told.Select(t => t.Message).OfType<OrderChanged>(), Is.Empty);
        });
    }

    [Test]
    public async Task A_draw_can_leave_the_balance_below_zero()
    {
        await Fold(new CashGrantedV1 { GrantId = "g-1", Amount = 1_000_000, At = T0 }, nameof(CashGrantedV1), T0, 100);
        await Drawn(Order, 3_000_000, T0.AddMinutes(1), 200);

        Assert.That(_store[SynchroniserService.CashId, Tenant].CashBalance, Is.EqualTo(-2_000_000));
        Assert.That(_store[SynchroniserService.CashFactId("CashDrawn", Order), Tenant].CashBalance, Is.EqualTo(-2_000_000));
    }

    [Test]
    public async Task A_draw_naming_nothing_is_not_projected()
    {
        AnOrder();
        await Drawn("", 1_000_000, T0, 100);

        Assert.Multiple(() =>
        {
            Assert.That(_store.OfType(DocTypes.Cash), Is.Empty);
            Assert.That(_stream.Appended, Is.Empty);
            Assert.That(_store[Order, Tenant].DrawnMillionths, Is.Null);
        });
    }

    private sealed class TestablePlatformRepo() : PlatformDocumentRepo(new FakeElasticsearch().Client, "windlet-platform", 3_600_000, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance)
    {
        public bool Holds(PlatformDoc doc) => HeldUntilLive(doc);
    }
}
