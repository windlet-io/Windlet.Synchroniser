using Windlet.Synchroniser.Contracts.Events.Accounting;
using Windlet.Synchroniser.Core;
using Windlet.Synchroniser.Platform;
using Windlet.Synchroniser.Platform.Model;
using Windlet.Synchroniser.Tests.Fakes;

namespace Windlet.Synchroniser.Tests;

/// <summary>An account's own model key: one document per provider in the account's partition, gone once cleared, and the ciphertext never told.</summary>
public class ModelProviderKeyTests
{
    private const string Tenant = "a8a1eb85-5c30-49b4-a240-98856a5c56c6";
    private const string Ciphertext = "the-ciphertext";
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

    private void Set(DateTime at)
    {
        var (data, meta) = Events.Of(new ModelProviderKeySetV1 { Provider = "openai", KeyCiphertext = Ciphertext, KeyHint = "1234", SetAt = at }, Tenant, Tenant, at);
        _sut.ProcessEventAppeared(nameof(ModelProviderKeySetV1), data, meta);
    }

    private PlatformDoc? Held() => _store.TryGet(SynchroniserService.ModelKeyId("openai"), Tenant, out var doc) ? doc : null;

    [Test]
    public void The_key_is_one_document_in_the_accounts_partition_and_the_account_is_told_without_it()
    {
        Set(T0);

        var doc = Held();
        Assert.Multiple(() =>
        {
            Assert.That(doc?.DocType, Is.EqualTo(DocTypes.ModelKey));
            Assert.That(doc?.Name, Is.EqualTo("openai"));
            Assert.That(doc?.ModelKeyCiphertext, Is.EqualTo(Ciphertext));
            Assert.That(doc?.ModelKeyHint, Is.EqualTo("1234"));
            Assert.That(doc?.Applies, Is.EqualTo(T0));
            Assert.That(_stream.Appended.Select(t => (t.TenantId, t.Envelope["type"]!.GetValue<string>())), Is.EqualTo(new[] { (Tenant, "AccountChanged") }));
            Assert.That(_stream.Appended.Select(t => t.Envelope.ToJsonString()), Has.None.Contain(Ciphertext));
        });
    }

    [Test]
    public void Cleared_it_is_gone()
    {
        Set(T0);
        var (data, meta) = Events.Of(new ModelProviderKeyClearedV1 { Provider = "openai", ClearedAt = T0.AddMinutes(1) }, Tenant, Tenant, T0.AddMinutes(1));
        _sut.ProcessEventAppeared(nameof(ModelProviderKeyClearedV1), data, meta);

        Assert.That(Held(), Is.Null);
    }

    [Test]
    public void Clearing_what_it_does_not_hold_or_on_an_account_never_declared_tells_nobody()
    {
        void Clear(string account)
        {
            var (data, meta) = Events.Of(new ModelProviderKeyClearedV1 { Provider = "openai", ClearedAt = T0.AddMinutes(1) }, account, account, T0.AddMinutes(1));
            _sut.ProcessEventAppeared(nameof(ModelProviderKeyClearedV1), data, meta);
        }

        Clear(Tenant);
        Clear("b8a1eb85-5c30-49b4-a240-98856a5c56c7");

        Assert.That(_stream.Appended, Is.Empty);
    }

    [Test]
    public void A_closed_account_keeps_no_key_in_the_read_model()
    {
        Set(T0);
        var (data, meta) = Events.Of(new AccountClosedV1 { Reason = "left", ClosedAt = T0.AddMinutes(1) }, Tenant, Tenant, T0.AddMinutes(1));
        _sut.ProcessEventAppeared(nameof(AccountClosedV1), data, meta);

        Assert.That(Held(), Is.Null);
    }
}
