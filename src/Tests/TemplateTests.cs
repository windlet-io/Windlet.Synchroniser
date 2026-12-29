using Windlet.Synchroniser.Contracts.Events.Accounting;
using Windlet.Synchroniser.Core;
using Windlet.Synchroniser.Platform;
using Windlet.Synchroniser.Platform.Model;
using Windlet.Synchroniser.Tests.Fakes;

namespace Windlet.Synchroniser.Tests;

/// <summary>An account's own training templates (windlet-io/Windlet.Ui#24): one document per name in the account's partition, written over when saved again and gone once removed.</summary>
public class TemplateTests
{
    private const string Tenant = "a8a1eb85-5c30-49b4-a240-98856a5c56c6";
    private const string Json = "{\"name\":\"our-trainer\",\"image\":\"ghcr.io/acme/train:1\"}";
    private static readonly DateTime T0 = new(2026, 11, 2, 10, 0, 0, DateTimeKind.Utc);

    private FakePlatformStore _store = null!;
    private FakeChangeStream _stream = null!;
    private SynchroniserService _sut = null!;

    [SetUp]
    public void Setup()
    {
        _store = new FakePlatformStore();
        _stream = new FakeChangeStream();
        _sut = new SynchroniserService(_store, Events.Params(_store, "Windlet.Synchroniser.Platform"), new RecordingLogger(), _stream);
        _sut.StartLiveProcessing();
        var (data, meta) = Events.Of(new IndividualOnboardedV1 { Email = "ada@example.com", OnboardedAt = T0.AddDays(-1) }, Tenant, Tenant, T0.AddDays(-1));
        _sut.ProcessEventAppeared(nameof(IndividualOnboardedV1), data, meta);
        _stream.Appended.Clear();
    }

    private void Save(DateTime at, string json = Json, string account = Tenant)
    {
        var (data, meta) = Events.Of(new TemplateSavedV1 { Name = "our-trainer", Template = json, SavedAt = at }, account, account, at);
        _sut.ProcessEventAppeared(nameof(TemplateSavedV1), data, meta);
    }

    private void Remove(DateTime at, string account = Tenant)
    {
        var (data, meta) = Events.Of(new TemplateRemovedV1 { Name = "our-trainer", RemovedAt = at }, account, account, at);
        _sut.ProcessEventAppeared(nameof(TemplateRemovedV1), data, meta);
    }

    private PlatformDoc? Held() => _store.TryGet(SynchroniserService.TemplateId("our-trainer"), Tenant, out var doc) ? doc : null;

    [Test]
    public void A_template_is_one_document_in_the_accounts_partition_and_the_account_is_told()
    {
        Save(T0);

        var doc = Held();
        Assert.Multiple(() =>
        {
            Assert.That(doc?.DocType, Is.EqualTo(DocTypes.Template));
            Assert.That(doc?.Name, Is.EqualTo("our-trainer"));
            Assert.That(doc?.TemplateJson, Is.EqualTo(Json));
            Assert.That(doc?.Applies, Is.EqualTo(T0));
            Assert.That(_stream.Appended.Select(t => (t.TenantId, t.Envelope["type"]!.GetValue<string>())), Is.EqualTo(new[] { (Tenant, "AccountChanged") }));
            Assert.That(_stream.Appended.Select(t => t.Envelope.ToJsonString()), Has.None.Contain("ghcr.io"), "the change names the event, never the template");
        });
    }

    [Test]
    public void Saved_again_it_is_written_over_and_removed_it_is_gone()
    {
        Save(T0);
        Save(T0.AddMinutes(1), Json.Replace("train:1", "train:2"));
        Assert.That(Held()?.TemplateJson, Does.Contain("train:2"));

        Remove(T0.AddMinutes(2));
        Assert.Multiple(() =>
        {
            Assert.That(Held(), Is.Null);
            Assert.That(_stream.Appended, Has.Count.EqualTo(3));
        });
    }

    [Test]
    public void Removing_what_it_does_not_hold_or_on_an_account_never_declared_tells_nobody()
    {
        const string never = "b8a1eb85-5c30-49b4-a240-98856a5c56c7";
        Remove(T0);
        Remove(T0, never);
        Save(T0, account: never);

        Assert.Multiple(() =>
        {
            Assert.That(_stream.Appended, Is.Empty);
            Assert.That(_store.TryGet(SynchroniserService.TemplateId("our-trainer"), never, out _), Is.False);
        });
    }

    [Test]
    public void A_closed_persons_account_keeps_no_template_in_the_read_model()
    {
        Save(T0);
        var (data, meta) = Events.Of(new AccountClosedV1 { Reason = "left", ClosedAt = T0.AddMinutes(1) }, Tenant, Tenant, T0.AddMinutes(1));
        _sut.ProcessEventAppeared(nameof(AccountClosedV1), data, meta);

        Assert.That(Held(), Is.Null);
    }
}
