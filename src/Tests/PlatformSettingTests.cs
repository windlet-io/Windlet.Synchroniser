using Windlet.Synchroniser.Contracts.Events.Accounting;
using Windlet.Synchroniser.Platform;
using Windlet.Synchroniser.Platform.Model;
using Windlet.Synchroniser.Tests.Fakes;

namespace Windlet.Synchroniser.Tests;

/// <summary>
/// The platform's settings (Windlet.Ui#47): one document per setting in the platform's partition, the latest value an
/// administrator set, and the admin feed told once it is searchable. No account hears of it.
/// </summary>
public class PlatformSettingTests
{
    private const string Platform = SynchroniserService.PlatformTenantId;
    private const string Admin = "9a1b2c3d-0000-4000-8000-00000000ad01";
    private const string Quota = "registry.quota_bytes";
    private static readonly DateTime T0 = new(2026, 10, 28, 10, 0, 0, DateTimeKind.Utc);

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
        _store.MadeSearchable.Clear();
    }

    private void Set(string value, DateTime at, string name = Quota)
    {
        var evt = new PlatformSettingSetV1 { Name = name, Value = value, SetAt = at };
        var (data, meta) = Events.Of(evt, Platform, null, at, new Dictionary<string, string> { ["sender-id"] = Admin, ["sender-kind"] = "admin" });
        _sut.ProcessEventAppeared(nameof(PlatformSettingSetV1), data, meta);
    }

    [Test]
    public void A_setting_is_one_document_in_the_platforms_partition_holding_its_latest_value()
    {
        Set("107374182400", T0);
        Set("53687091200", T0.AddMinutes(1));

        var doc = _store[Quota, Platform];
        Assert.That((doc.DocType, doc.Name, doc.SettingValue, doc.SenderId, doc.SenderKind, doc.Applies, doc.TenantId),
            Is.EqualTo((DocTypes.PlatformSetting, (string?)Quota, (string?)"53687091200", (string?)Admin, (string?)"admin", T0.AddMinutes(1), (string?)null)));
    }

    [Test]
    public void The_admin_feed_is_told_each_setting_once_it_is_searchable_and_no_account_is()
    {
        var searchableWhenTold = new List<string[]>();
        _stream.OnAppend = (_, _) => searchableWhenTold.Add(_store.MadeSearchable.ToArray());

        Set("107374182400", T0);

        var told = _stream.Appended.Single();
        Assert.Multiple(() =>
        {
            Assert.That(told.TenantId, Is.EqualTo(SynchroniserService.AdminFeed));
            Assert.That(told.Envelope["type"]!.GetValue<string>(), Is.EqualTo("PlatformSettingSet"));
            Assert.That(told.Envelope["correlationid"]!.GetValue<string>(), Is.EqualTo(Quota));
            Assert.That(told.Envelope["data"]!.ToJsonString(), Is.EqualTo($$"""{"name":"{{Quota}}","value":"107374182400","set_by":"{{Admin}}"}"""));
            Assert.That(searchableWhenTold.Single(), Does.Contain(Platform), "searchable before the feed hears it");
            Assert.That(_stream.Appended.Select(t => t.TenantId), Is.All.EqualTo(SynchroniserService.AdminFeed), "no account hears a platform setting");
        });
    }

    [Test]
    public void The_admin_feed_is_told_a_revoked_admin_key_once_it_is_searchable_and_no_hash_goes_with_it()
    {
        _store.Index(new PlatformDoc { Id = Admin, DocType = DocTypes.Administrator, AdminId = Admin, KeyHash = new string('c', 64) }, Platform);
        _store.MadeSearchable.Clear();
        var searchableWhenTold = new List<string[]>();
        _stream.OnAppend = (_, _) => searchableWhenTold.Add(_store.MadeSearchable.ToArray());

        var (data, meta) = Events.Of(new AdminKeyRevokedV1 { RevokedAt = T0 }, Admin, null, T0);
        _sut.ProcessEventAppeared(nameof(AdminKeyRevokedV1), data, meta);

        var told = _stream.Appended.Single();
        Assert.Multiple(() =>
        {
            Assert.That(_store[Admin, Platform].KeyHash, Is.Null);
            Assert.That(told.TenantId, Is.EqualTo(SynchroniserService.AdminFeed));
            Assert.That(told.Envelope["type"]!.GetValue<string>(), Is.EqualTo("AdminKeyRevoked"));
            Assert.That(told.Envelope["correlationid"]!.GetValue<string>(), Is.EqualTo(Admin));
            Assert.That(told.Envelope["data"]!.ToJsonString(), Is.EqualTo($$"""{"admin":"{{Admin}}"}"""));
            Assert.That(searchableWhenTold.Single(), Does.Contain(Platform), "searchable before the feed hears it");
            Assert.That(_stream.Appended.Select(t => t.TenantId), Is.All.EqualTo(SynchroniserService.AdminFeed), "no account hears an administrator's key");
        });
    }

    [Test]
    public void A_setting_that_names_another_document_of_the_platforms_partition_is_not_written_over_it()
    {
        _store.Index(new PlatformDoc { Id = "admin-1", DocType = DocTypes.Administrator, AdminId = "admin-1" }, Platform);

        Set("1", T0, name: "admin-1");

        Assert.That(_store["admin-1", Platform].DocType, Is.EqualTo(DocTypes.Administrator));
        Assert.That(_stream.Appended, Is.Empty);
    }
}
