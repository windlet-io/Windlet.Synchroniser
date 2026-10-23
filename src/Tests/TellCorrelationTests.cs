using System.Text.Json;
using Contracts.Events.Accounting;
using Core;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Synchroniser.Platform;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// What a told change names as its correlation (Synion.Docs#100), through the real dispatch with the event's stream: the
/// correlationId a command was answered with, and NEVER a secret. A registration's stream is its device code, and a claim records
/// the key on the ACCOUNT's stream under that same correlation: an agent listening on the account must never read it.
/// </summary>
public class TellCorrelationTests
{
    private const string Tenant = "be9e0176-d898-40a0-b558-eaa6f748b6aa";
    private const string DeviceCode = "f937e6b8-77f6-4439-bace-381fe2395a24";
    private const string Production = "b0000000-0000-4000-8000-000000000001";
    private static readonly DateTime T0 = new(2026, 10, 14, 12, 0, 0, DateTimeKind.Utc);

    private FakePlatformStore _store = null!;
    private FakePublisher _hub = null!;
    private SynchroniserService _sut = null!;

    [SetUp]
    public void Setup()
    {
        _store = new FakePlatformStore(); _hub = new FakePublisher();
        _sut = new SynchroniserService(_store, _hub, Events.Params(_store, "Synchroniser.Platform"), NullLogger.Instance);
        Send(new IndividualOnboardedV1 { Email = "x@y.z", License = "Beta", LicenseExpiration = T0.AddYears(1), BillingStart = T0, Features = [] }, Tenant, $"SynionAccounting-ManagingIndividual-{Tenant}");
        _hub.TenantMessages.Clear();
    }

    private void Send(object evt, string correlation, string? stream, Dictionary<string, string>? more = null)
    {
        var meta = new Dictionary<string, string> { ["$correlationId"] = correlation, ["$applies"] = T0.ToString("O"), ["source"] = "test", ["tenant-id"] = Tenant };
        foreach (var (k, v) in more ?? []) meta[k] = v;
        var data = JsonDocument.Parse(JsonSerializer.Serialize(evt)).RootElement;
        _sut.ProcessEventAppeared(evt.GetType().Name, data, JsonDocument.Parse(JsonSerializer.Serialize(meta)).RootElement, stream);
    }

    private IEnumerable<ChangeMessage> Told() => _hub.TenantMessages.Select(m => m.Message).OfType<ChangeMessage>();

    [Test]
    public void A_key_claimed_by_a_registration_lands_on_the_account_and_never_tells_the_device_code()
    {
        // ClaimRegistration is addressed to the registration: the key is recorded on the ACCOUNT's stream under its correlation.
        Send(new ApiKeyGeneratedV1 { Hash = new string('b', 64), Label = "Agent B", GeneratedAt = T0 }, DeviceCode, $"SynionAccounting-ManagingIndividual-{Tenant}");
        Assert.That(Told().Single(), Is.TypeOf<TenantProfileChanged>());
        Assert.That(Told().Single().CorrelationId, Is.Null);
        Assert.That(JsonSerializer.Serialize<object>(_hub.TenantMessages.Single().Message, JsonSerializerOptions.Web), Does.Not.Contain("f937e6b8"));
    }

    [Test]
    public void A_key_the_account_issues_itself_tells_the_account_as_its_correlation()
    {
        Send(new ApiKeyGeneratedV1 { Hash = new string('c', 64), Label = "Account page", GeneratedAt = T0 }, Tenant, $"SynionAccounting-ManagingIndividual-{Tenant}");
        Assert.That(Told().Single().CorrelationId, Is.EqualTo(Tenant));
    }

    [Test]
    public void An_approval_s_history_line_never_tells_the_device_code()
    {
        Send(new RegistrationRequestedV1 { AgentLabel = "Agent B", Email = "x@y.z", UserCode = "7HGDC6W7", CreatedAt = T0, ExpiresAt = T0.AddMinutes(15) }, DeviceCode, $"SynionAccounting-Registering-{DeviceCode}");
        Send(new RegistrationApprovedV1 { TenantId = Tenant, ApprovedAt = T0 }, DeviceCode, $"SynionAccounting-Registering-{DeviceCode}",
            new() { ["sender-id"] = Tenant, ["sender-kind"] = "page", ["cloudrequest-id"] = "req-1", ["command-type"] = "ApproveRegistration" });
        Assert.That(Told().OfType<ChangeRecorded>(), Is.Not.Empty, "the approval is a change of the person's");
        Assert.That(Told().Select(m => m.CorrelationId), Is.All.Null);
    }

    [Test]
    public void An_approval_s_history_document_keeps_no_device_code_and_one_recorded_before_is_put_right_on_replay()
    {
        var sender = new Dictionary<string, string> { ["sender-id"] = Tenant, ["sender-kind"] = "page", ["cloudrequest-id"] = "req-1", ["command-type"] = "ApproveRegistration" };
        Send(new RegistrationRequestedV1 { AgentLabel = "Agent B", Email = "x@y.z", UserCode = "7HGDC6W7", CreatedAt = T0, ExpiresAt = T0.AddMinutes(15) }, DeviceCode, $"SynionAccounting-Registering-{DeviceCode}");
        Send(new RegistrationApprovedV1 { TenantId = Tenant, ApprovedAt = T0 }, DeviceCode, $"SynionAccounting-Registering-{DeviceCode}", sender);
        var change = _store.Docs.Values.Single(d => d.DocType == Synchroniser.Platform.Model.DocTypes.Change);
        Assert.That(change.CorrelationId, Is.Null, "nothing a reader of the history is shown names the code");

        change.CorrelationId = DeviceCode;   // as recorded before the rule
        Send(new RegistrationApprovedV1 { TenantId = Tenant, ApprovedAt = T0 }, DeviceCode, $"SynionAccounting-Registering-{DeviceCode}", sender);
        Assert.That(_store.Docs.Values.Single(d => d.DocType == Synchroniser.Platform.Model.DocTypes.Change).CorrelationId, Is.Null, "the replay at the next start puts it right");
    }

    [Test]
    public void A_change_on_its_own_stream_keeps_its_correlation_in_the_history()
    {
        Send(new ApiKeyGeneratedV1 { Hash = new string('c', 64), Label = "Account page", GeneratedAt = T0 }, Tenant, $"SynionAccounting-ManagingIndividual-{Tenant}",
            new() { ["sender-id"] = Tenant, ["sender-kind"] = "page", ["cloudrequest-id"] = "req-2", ["command-type"] = "GenerateApiKey" });
        Assert.That(_store.Docs.Values.Single(d => d.DocType == Synchroniser.Platform.Model.DocTypes.Change).CorrelationId, Is.EqualTo(Tenant));
    }

    [Test]
    public void A_change_names_its_own_stream_and_a_stream_not_named_names_nothing()
    {
        Assert.That(TellContext.For($"SynionComposer-Composing-{Production}", Meta(Production.ToUpperInvariant())), Is.EqualTo(Production.ToUpperInvariant()));
        Assert.That(TellContext.For($"SynionComposer-Composing-{Production}", Meta(DeviceCode)), Is.Null, "a correlation of another stream");
        Assert.That(TellContext.For($"SynionAccounting-Registering-{DeviceCode}", Meta(DeviceCode)), Is.Null, "a stream keyed by a secret");
        Assert.That(TellContext.For($"SynionAccounting-AdminRegistering-{DeviceCode}", Meta(DeviceCode)), Is.Null);
        Assert.That(TellContext.For(null, Meta(Production)), Is.Null, "fail closed");
        Assert.That(TellContext.For("no-shape", Meta(Production)), Is.Null);
    }

    private static JsonElement Meta(string correlation) => JsonDocument.Parse(JsonSerializer.Serialize(new Dictionary<string, string> { ["$correlationId"] = correlation })).RootElement;
}
