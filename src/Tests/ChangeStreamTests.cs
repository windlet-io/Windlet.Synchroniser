using System.Text.Json;
using Core;
using NUnit.Framework;
using Synchroniser.Hubs;
using Synchroniser.Services;

namespace Tests;

/// <summary>The account's changes for agents (Synion.Docs#100): each told change appended to the stream, as the hub tells it.</summary>
public class ChangeStreamTests
{
    private const string Tenant = "7c1e2d3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f";
    private const string Production = "b0000000-0000-4000-8000-000000000001";

    [Test]
    public void A_change_is_a_persistent_message_its_account_in_the_stream_filter_and_its_data_as_the_hub_writes_it()
    {
        ProductionChanged change;
        using (TellContext.Of(Production))
            change = new ProductionChanged { TenantId = Tenant, ProjectId = "p1", ProductionId = Production, Event = "ProductionRenamedV1", Applies = new DateTime(2026, 10, 14, 10, 0, 0, DateTimeKind.Utc) };
        var (properties, body) = ChangeStreams.Message(Tenant.ToUpperInvariant(), nameof(ProductionChanged), change, "m-1");

        Assert.That((properties.Persistent, properties.ContentType, properties.Headers![ChangeStreams.FilterHeader]), Is.EqualTo((true, "application/json", (object?)Tenant)));
        Assert.That(properties.MessageId, Is.EqualTo("m-1"), "the id given when it was appended: a retried publish sends the same one");
        var json = JsonDocument.Parse(body).RootElement;
        Assert.That(json.GetProperty("type").GetString(), Is.EqualTo("ProductionChanged"));
        var data = json.GetProperty("data");
        Assert.That((data.GetProperty("tenantId").GetString(), data.GetProperty("productionId").GetString(), data.GetProperty("correlationId").GetString(), data.GetProperty("event").GetString()),
            Is.EqualTo((Tenant, Production, Production, "ProductionRenamedV1")), "camelCase, as SignalR sends it to the pages");
    }

    [Test]
    public void The_stream_is_kept_a_day_bounded_in_size()
    {
        var args = ChangeStreams.Arguments();
        Assert.That((args["x-queue-type"], args["x-max-age"]), Is.EqualTo(((object?)"stream", (object?)"24h")));
        Assert.That(args["x-max-length-bytes"], Is.EqualTo(512L * 1024 * 1024));
    }

    [Test]
    public async Task A_presence_change_is_told_to_the_pages_and_appended_for_the_agents()
    {
        var stream = new Appended();
        var lease = new PresenceLease("c1", "6f2a1c4e-1111-4bbb-9ccc-000000000001", PresenceLeases.Page, Tenant, "p1", Production, "renders", DateTime.UtcNow, DateTime.UtcNow);
        await PresenceLeases.TellAsync(new NoClients(), lease, stream);
        var (tenant, type, change) = stream.Seen.Single();
        Assert.That((tenant, type), Is.EqualTo((Tenant, "PresenceChanged")));
        var json = JsonSerializer.SerializeToElement(change, JsonSerializerOptions.Web);
        Assert.That((json.GetProperty("projectId").GetString(), json.GetProperty("productionId").GetString()), Is.EqualTo(("p1", Production)));
        Assert.That(json.TryGetProperty("tab", out _), Is.False, "ids only: where on the page is read with list-presence");
    }

    private sealed class Appended : IChangeStream
    {
        public List<(string Tenant, string Type, object Change)> Seen { get; } = [];
        public void Append(string tenantId, string type, object change) => Seen.Add((tenantId, type, change));
    }

    private sealed class NoClients : Microsoft.AspNetCore.SignalR.IHubClients<Microsoft.AspNetCore.SignalR.IClientProxy>
    {
        public Microsoft.AspNetCore.SignalR.IClientProxy All => throw new NotSupportedException();
        public Microsoft.AspNetCore.SignalR.IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public Microsoft.AspNetCore.SignalR.IClientProxy Client(string connectionId) => throw new NotSupportedException();
        public Microsoft.AspNetCore.SignalR.IClientProxy Clients(IReadOnlyList<string> connectionIds) => throw new NotSupportedException();
        public Microsoft.AspNetCore.SignalR.IClientProxy Group(string groupName) => new Proxy();
        public Microsoft.AspNetCore.SignalR.IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public Microsoft.AspNetCore.SignalR.IClientProxy Groups(IReadOnlyList<string> groupNames) => throw new NotSupportedException();
        public Microsoft.AspNetCore.SignalR.IClientProxy User(string userId) => throw new NotSupportedException();
        public Microsoft.AspNetCore.SignalR.IClientProxy Users(IReadOnlyList<string> userIds) => throw new NotSupportedException();

        private sealed class Proxy : Microsoft.AspNetCore.SignalR.IClientProxy
        {
            public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default) => Task.CompletedTask;
        }
    }
}
