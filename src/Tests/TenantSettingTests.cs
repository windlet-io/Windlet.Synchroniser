using Windlet.Synchroniser.Contracts.Events.Accounting;
using Windlet.Synchroniser.Core;
using Windlet.Synchroniser.Platform;
using Windlet.Synchroniser.Platform.Model;
using Windlet.Synchroniser.Tests.Fakes;

namespace Windlet.Synchroniser.Tests;

/// <summary>
/// An account's own settings (Windlet.Ui#47 decision 9, Windlet.Ui#34's automatic node upgrades first): one document per setting in the
/// account's partition, the latest value its person or agent set, and the account told once it is searchable.
/// </summary>
public class TenantSettingTests
{
    private const string Tenant = "a8a1eb85-5c30-49b4-a240-98856a5c56c6";
    private const string Upgrades = "node.upgrades";
    private static readonly DateTime T0 = new(2026, 10, 31, 10, 0, 0, DateTimeKind.Utc);

    private FakePlatformStore _store = null!;
    private RecordingLogger _log = null!;
    private FakeChangeStream _stream = null!;
    private SynchroniserService _sut = null!;

    [SetUp]
    public void Setup()
    {
        _store = new FakePlatformStore();
        _log = new RecordingLogger();
        _stream = new FakeChangeStream();
        _sut = new SynchroniserService(_store, Events.Params(_store, "Windlet.Synchroniser.Platform"), _log, _stream);
        _sut.StartLiveProcessing();
        var (data, meta) = Events.Of(new IndividualOnboardedV1 { Email = "ada@example.com", OnboardedAt = T0.AddDays(-1) }, Tenant, Tenant, T0.AddDays(-1));
        _sut.ProcessEventAppeared(nameof(IndividualOnboardedV1), data, meta);
        _store.MadeSearchable.Clear();
        _stream.Appended.Clear();
    }

    private void Set(string value, DateTime at, string name = Upgrades, string tenant = Tenant)
    {
        var evt = new TenantSettingSetV1 { Name = name, Value = value, SetAt = at };
        var (data, meta) = Events.Of(evt, tenant, tenant, at, new Dictionary<string, string> { ["sender-id"] = tenant, ["sender-kind"] = "agent" });
        _sut.ProcessEventAppeared(nameof(TenantSettingSetV1), data, meta);
    }

    [Test]
    public void A_price_an_administrator_set_is_told_on_the_admin_feed_and_never_on_the_accounts_stream()
    {
        var changes = new FakeChangeStream();
        var sut = new SynchroniserService(_store, Events.Params(_store, "Windlet.Synchroniser.Platform"), _log, changes);
        sut.StartLiveProcessing();
        var evt = new TenantSettingSetV1 { Name = "price.small.consumer.base", Value = "20000", SetAt = T0 };
        var (data, meta) = Events.Of(evt, Tenant, Tenant, T0, new Dictionary<string, string> { ["sender-id"] = "admin-1", ["sender-kind"] = "admin" });
        sut.ProcessEventAppeared(nameof(TenantSettingSetV1), data, meta);

        var told = changes.Appended.Single();
        Assert.That(changes.Appended.Where(t => t.TenantId == Tenant), Is.Empty, "a price is told to the account nowhere, not even as AccountChanged");
        Assert.Multiple(() =>
        {
            Assert.That(told.Envelope["type"]!.GetValue<string>(), Is.EqualTo("AccountPriceSet"));
            Assert.That(told.TenantId, Is.EqualTo(SynchroniserService.AdminFeed));
            Assert.That(told.Envelope["data"]!["account"]!.GetValue<string>(), Is.EqualTo(Tenant));
            Assert.That(told.Envelope["data"]!["name"]!.GetValue<string>(), Is.EqualTo("price.small.consumer.base"));
            Assert.That(told.Envelope["data"]!["value"]!.GetValue<string>(), Is.EqualTo("20000"));
            Assert.That(told.Envelope["data"]!["set_by"]!.GetValue<string>(), Is.EqualTo("admin-1"));
        });
    }

    [Test]
    public void An_accounts_own_value_of_a_platform_setting_an_administrator_set_is_told_on_the_admin_feed_as_a_setting()
    {
        var changes = new FakeChangeStream();
        var sut = new SynchroniserService(_store, Events.Params(_store, "Windlet.Synchroniser.Platform"), _log, changes);
        sut.StartLiveProcessing();
        var evt = new TenantSettingSetV1 { Name = "registry.quota_bytes", Value = "107374182400", SetAt = T0 };
        var (data, meta) = Events.Of(evt, Tenant, Tenant, T0, new Dictionary<string, string> { ["sender-id"] = "admin-1", ["sender-kind"] = "admin" });
        sut.ProcessEventAppeared(nameof(TenantSettingSetV1), data, meta);

        Assert.That(changes.Appended.Where(c => c.TenantId == Tenant).Select(c => c.Envelope["type"]!.GetValue<string>()), Is.EqualTo(new[] { "AccountChanged" }),
            "the account hears that a setting moved, never as AccountSettingSet");
        Assert.That(changes.Positions, Has.Count.EqualTo(1), "both in one append");
        var told = changes.Appended.Single(c => c.TenantId == SynchroniserService.AdminFeed);
        Assert.Multiple(() =>
        {
            Assert.That(told.Envelope["type"]!.GetValue<string>(), Is.EqualTo("AccountSettingSet"), "Windlet.Ui#47 slice 2");
            Assert.That(told.TenantId, Is.EqualTo(SynchroniserService.AdminFeed));
            Assert.That(told.Envelope["data"]!["account"]!.GetValue<string>(), Is.EqualTo(Tenant));
            Assert.That(told.Envelope["data"]!["name"]!.GetValue<string>(), Is.EqualTo("registry.quota_bytes"));
            Assert.That(told.Envelope["data"]!["value"]!.GetValue<string>(), Is.EqualTo("107374182400"));
            Assert.That(told.Envelope["data"]!["set_by"]!.GetValue<string>(), Is.EqualTo("admin-1"));
        });
        Assert.That(_store[SynchroniserService.TenantSettingId("registry.quota_bytes"), Tenant].SettingValue, Is.EqualTo("107374182400"));
    }

    [TestCase("registry.quota_bytes")]
    [TestCase("storage.keep_days")]
    public void An_accounts_own_value_is_told_whoever_sent_it(string name)
    {
        var changes = new FakeChangeStream();
        var sut = new SynchroniserService(_store, Events.Params(_store, "Windlet.Synchroniser.Platform"), _log, changes);
        sut.StartLiveProcessing();
        var (data, meta) = Events.Of(new TenantSettingSetV1 { Name = name, Value = "default", SetAt = T0 }, Tenant, Tenant, T0,
            new Dictionary<string, string> { ["sender-id"] = "platform", ["sender-kind"] = "system" });
        sut.ProcessEventAppeared(nameof(TenantSettingSetV1), data, meta);

        Assert.That(changes.Appended.Where(c => c.TenantId == SynchroniserService.AdminFeed).Select(c => c.Envelope["type"]!.GetValue<string>()), Is.EqualTo(new[] { "AccountSettingSet" }),
            "the platform's credential with no administrator named sets it too");
    }

    [Test]
    public void A_setting_that_is_no_price_nor_a_platform_setting_tells_the_admin_feed_nothing_whoever_sent_it()
    {
        var changes = new FakeChangeStream();
        var sut = new SynchroniserService(_store, Events.Params(_store, "Windlet.Synchroniser.Platform"), _log, changes);
        sut.StartLiveProcessing();
        var (data, meta) = Events.Of(new TenantSettingSetV1 { Name = Upgrades, Value = "automatic", SetAt = T0 }, Tenant, Tenant, T0);
        sut.ProcessEventAppeared(nameof(TenantSettingSetV1), data, meta);
        var (byAdmin, adminMeta) = Events.Of(new TenantSettingSetV1 { Name = Upgrades, Value = "manual", SetAt = T0.AddMinutes(1) }, Tenant, Tenant, T0.AddMinutes(1),
            new Dictionary<string, string> { ["sender-id"] = "admin-1", ["sender-kind"] = "admin" });
        sut.ProcessEventAppeared(nameof(TenantSettingSetV1), byAdmin, adminMeta);

        Assert.That(changes.Appended.Where(c => c.TenantId == SynchroniserService.AdminFeed), Is.Empty, "node.upgrades is the account's own, even sent on an administrator's behalf");
        Assert.That(changes.Appended.Select(c => (c.TenantId, c.Envelope["type"]!.GetValue<string>(), c.Envelope["data"]!["event"]!.GetValue<string>())),
            Is.EqualTo(new[] { (Tenant, "AccountChanged", "TenantSettingSet"), (Tenant, "AccountChanged", "TenantSettingSet") }),
            "the account's page and agents hear each setting it holds move (Windlet.Ui#136)");
    }

    [Test]
    public void A_setting_is_one_document_in_the_accounts_partition_holding_its_latest_value()
    {
        Set("automatic", T0);
        Set("manual", T0.AddMinutes(1));

        var doc = _store[SynchroniserService.TenantSettingId(Upgrades), Tenant];
        Assert.That((doc.DocType, doc.Name, doc.SettingValue, doc.SenderId, doc.SenderKind, doc.Applies, doc.TenantId),
            Is.EqualTo((DocTypes.TenantSetting, (string?)Upgrades, (string?)"manual", (string?)Tenant, (string?)"agent", T0.AddMinutes(1), (string?)Tenant)));
        Assert.That(_store[Tenant, Tenant].DocType, Is.EqualTo(DocTypes.Account), "the account's own document is not written over");
    }

    [Test]
    public void The_account_is_told_once_the_setting_is_searchable()
    {
        var searchableWhenTold = new List<string[]>();
        _stream.OnAppend = (_, _) => searchableWhenTold.Add(_store.MadeSearchable.ToArray());

        Set("automatic", T0);

        var told = _stream.Appended.Single().Envelope;
        Assert.That((_stream.Appended.Single().TenantId, told["type"]!.GetValue<string>(), told["data"]!["event"]!.GetValue<string>(), told["time"]!.GetValue<string>()),
            Is.EqualTo((Tenant, "AccountChanged", "TenantSettingSet", T0.ToString("O"))));
        Assert.That(searchableWhenTold.Single(), Does.Contain(Tenant));
    }

    [Test]
    public void A_message_holding_the_settings_id_is_not_written_over()
    {
        var id = SynchroniserService.TenantSettingId(Upgrades);
        var (data, meta) = Events.Of(new FeedbackSubmittedV1 { FeedbackId = id, Message = "hello" }, Tenant, Tenant, T0);
        _sut.ProcessEventAppeared(nameof(FeedbackSubmittedV1), data, meta);
        _stream.Appended.Clear();

        Set("automatic", T0.AddMinutes(1));

        var doc = _store[id, Tenant];
        Assert.That((doc.DocType, doc.Message, doc.SettingValue), Is.EqualTo((DocTypes.Feedback, (string?)"hello", (string?)null)));
        Assert.That(_stream.Appended, Is.Empty);
    }

    [Test]
    public void A_setting_for_an_account_never_onboarded_is_not_projected()
    {
        Set("automatic", T0, tenant: "never-onboarded");

        Assert.That(_store.TryGet(SynchroniserService.TenantSettingId(Upgrades), "never-onboarded", out _), Is.False);
        Assert.That(_stream.Appended, Is.Empty);
    }
}
