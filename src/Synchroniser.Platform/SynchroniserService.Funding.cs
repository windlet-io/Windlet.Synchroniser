using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using KurrentDB.Client;
using Microsoft.Extensions.Logging;
using Windlet.Synchroniser.Contracts.Events.Accounting;
using Windlet.Synchroniser.Core;
using Windlet.Synchroniser.Platform.Model;

namespace Windlet.Synchroniser.Platform;

public partial class SynchroniserService
{
    /// <summary>The id of an account's one Cash document in its partition.</summary>
    public const string CashId = "cash";

    /// <summary>The id of one fact of an account's cash in its partition: its type and what it is for, so a replayed fact is the same document.</summary>
    public static string CashFactId(string type, string reference) => $"cash:{type}:{reference}";

    /// <summary>
    /// What get-cash-history pages by: the fact's time, then what it is for, so the order of the text is the order of the facts,
    /// and two facts of one instant still each have their own place.
    /// </summary>
    public static string CashKey(DateTime at, string reference) => $"{at.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss.fffffff", CultureInfo.InvariantCulture)}:{reference}";

    /// <summary>An administrator gave the account cash (spec#203): told to the account as what it can read, to the administrators with who gave it.</summary>
    private void HandleCashGrantedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<CashGrantedV1>();
        if (string.IsNullOrWhiteSpace(e.GrantId)) { Logger.LogError("{Event} names no grant: not projected", nameof(CashGrantedV1)); return; }
        FoldCash(ctx, nameof(CashGrantedV1), "CashGranted", e.GrantId, e.Amount, e.Reason, At(e.At, ctx), (account, balance) =>
        {
            JsonObject Told() => new() { ["grant_id"] = e.GrantId, ["amount"] = e.Amount, ["balance"] = balance, ["reason"] = e.Reason };
            var admin = Told();
            admin["account"] = account;
            admin["granted_by"] = ctx.SenderId;
            var at = At(e.At, ctx);
            return [new AccountEvent(account, Envelope("CashGranted", Told(), e.GrantId, at, node: null, nodeOnly: false)), new AccountEvent(AdminFeed, Envelope("CashGranted", admin, e.GrantId, at, node: null, nodeOnly: false))];
        });
    }

    /// <summary>
    /// A payment the provider confirmed (spec#203): told to the account with its references, to the administrators without the customer's, the cash before
    /// tax. Its Cash document keeps the customer, where the portal opens.
    /// </summary>
    private void HandleCashBoughtV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<CashBoughtV1>();
        if (string.IsNullOrWhiteSpace(e.PaymentRef)) { Logger.LogError("{Event} names no payment: not projected", nameof(CashBoughtV1)); return; }
        var at = At(e.At, ctx);
        FoldCash(ctx, nameof(CashBoughtV1), "CashBought", e.PaymentRef, e.Amount, null, at, (account, balance) =>
        {
            JsonObject Told() => new() { ["payment_ref"] = e.PaymentRef, ["amount"] = e.Amount, ["currency"] = e.Currency, ["balance"] = balance, ["kind"] = e.Kind, ["bought_by"] = e.BoughtBy };
            var own = Told();
            own["customer_ref"] = e.CustomerRef;
            own["invoice_ref"] = e.InvoiceRef;
            var admin = Told();
            admin["account"] = account;
            return [new AccountEvent(account, Envelope("CashBought", own, e.PaymentRef, at, node: null, nodeOnly: false)), new AccountEvent(AdminFeed, Envelope("CashBought", admin, e.PaymentRef, at, node: null, nodeOnly: false))];
        }, doc => doc.CashBoughtBy = e.BoughtBy, Text(e.CustomerRef));
    }

    /// <summary>Cash the provider says left an account (spec#203), told as what it took and the balance it left, which can be below zero.</summary>
    private void HandleCashTakenBackV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<CashTakenBackV1>();
        if (string.IsNullOrWhiteSpace(e.Ref)) { Logger.LogError("{Event} names no reversal: not projected", nameof(CashTakenBackV1)); return; }
        var at = At(e.At, ctx);
        FoldCash(ctx, nameof(CashTakenBackV1), "CashTakenBack", e.Ref, -e.Amount, e.Reason, at, (account, balance) =>
        {
            JsonObject Told() => new() { ["ref"] = e.Ref, ["payment_ref"] = e.PaymentRef, ["amount"] = e.Amount, ["balance"] = balance, ["reason"] = e.Reason };
            var admin = Told();
            admin["account"] = account;
            return [new AccountEvent(account, Envelope("CashTakenBack", Told(), e.Ref, at, node: null, nodeOnly: false)), new AccountEvent(AdminFeed, Envelope("CashTakenBack", admin, e.Ref, at, node: null, nodeOnly: false))];
        }, doc => doc.CashPaymentRef = e.PaymentRef);
    }

    /// <summary>Cash taken back that came back (spec#203), told under the Ref it was taken back by.</summary>
    private void HandleCashRestoredV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<CashRestoredV1>();
        if (string.IsNullOrWhiteSpace(e.Ref)) { Logger.LogError("{Event} names no reversal: not projected", nameof(CashRestoredV1)); return; }
        var at = At(e.At, ctx);
        FoldCash(ctx, nameof(CashRestoredV1), "CashRestored", e.Ref, e.Amount, e.Reason, at, (account, balance) =>
        {
            JsonObject Told() => new() { ["ref"] = e.Ref, ["amount"] = e.Amount, ["balance"] = balance, ["reason"] = e.Reason };
            var admin = Told();
            admin["account"] = account;
            return [new AccountEvent(account, Envelope("CashRestored", Told(), e.Ref, at, node: null, nodeOnly: false)), new AccountEvent(AdminFeed, Envelope("CashRestored", admin, e.Ref, at, node: null, nodeOnly: false))];
        });
    }

    /// <summary>
    /// Cash the platform drew for what the account used (spec#203), told as what it took and the balance it left, which can be below zero.
    /// A compute draw also marks its order drawn, set and never added so every delivery leaves it the same, and only an order the account
    /// holds: a draw for an order never declared takes the cash and makes no order.
    /// </summary>
    private void HandleCashDrawnV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<CashDrawnV1>();
        if (string.IsNullOrWhiteSpace(e.Ref)) { Logger.LogError("{Event} names nothing it was drawn for: not projected", nameof(CashDrawnV1)); return; }
        var at = At(e.At, ctx);
        FoldCash(ctx, nameof(CashDrawnV1), "CashDrawn", e.Ref, -e.Amount, null, at, (account, balance) =>
        {
            JsonObject Told() => new() { ["ref"] = e.Ref, ["kind"] = e.Kind, ["amount"] = e.Amount, ["currency"] = e.Currency, ["balance"] = balance };
            var admin = Told();
            admin["account"] = account;
            return [new AccountEvent(account, Envelope("CashDrawn", Told(), e.Ref, at, node: null, nodeOnly: false)), new AccountEvent(AdminFeed, Envelope("CashDrawn", admin, e.Ref, at, node: null, nodeOnly: false))];
        });
        if (e.Kind != "compute") return;
        var owner = AccountOf(ctx);
        if (!_dataReader.TryGet(e.Ref, owner, out var order) || order.DocType != DocTypes.Order)
        {
            Logger.LogWarning("{Event} for an order never declared: {Id} (partition {Partition}); the cash is folded, no order is marked", nameof(CashDrawnV1), e.Ref, owner);
            return;
        }
        order.DrawnMillionths = e.Amount;
        order.Applies = at;
        Indexer.Index(order, owner);
        TellOrder(order, nameof(CashDrawnV1));
    }

    /// <summary>
    /// One fact of an account's cash: a document of its own for the history, then the account's one Cash document, which adds it to the
    /// balance. Every start replays the whole history over the index the last start left, where the balance already holds what it replays,
    /// so the Cash document keeps the store's position of the last fact it added and adds only what comes after: one write says both, so
    /// a stop between the two documents adds the fact once when it comes again. What a replay skips is still offered to the change
    /// stream, which tells what is past its own checkpoint, with the balance that fact left. An account never declared takes none.
    /// </summary>
    private void FoldCash(EventContext ctx, string eventName, string type, string reference, long amount, string? reason, DateTime at, Func<string, long, IReadOnlyList<AccountEvent>> told, Action<PlatformDoc>? detail = null, string? customerRef = null)
    {
        var account = AccountOf(ctx);
        if (!Load(account, account, DocTypes.Account, eventName, out _)) return;
        var factId = CashFactId(type, reference);
        var fact = _dataReader.TryGet(factId, account, out var heldFact) ? heldFact : null;
        var cash = _dataReader.TryGet(CashId, account, out var heldCash) ? heldCash : null;
        if (fact is not null && fact.DocType != DocTypes.CashFact || cash is not null && cash.DocType != DocTypes.Cash)
        {
            Logger.LogError("{Event} names a document of another kind in the account's partition: not projected over it", eventName);
            return;
        }

        // The whole position: the events of one append share a commit position and differ by their prepare position.
        var position = Recorded;
        long balance;
        if (position is { } here && AddedUpTo(cash) is { } added && added >= here)
        {
            if (fact?.CashBalance is not { } left)
            {
                Logger.LogError("{Event} was added to the balance and has no document: not told", eventName);
                return;
            }
            balance = left;
        }
        else
        {
            balance = (cash?.CashBalance ?? 0) + amount;
            var factDoc = new PlatformDoc
            {
                Id = factId, DocType = DocTypes.CashFact, CorrelationId = ctx.CorrelationId, TenantId = account, Applies = at,
                CashFactType = type, CashRef = reference, CashAmount = amount, CashBalance = balance, CashKey = type == "CashRestored" ? $"{CashKey(at, reference)}:restored" : CashKey(at, reference), Reason = Text(reason),
                SenderId = ctx.SenderId, SenderKind = ctx.SenderKind
            };
            detail?.Invoke(factDoc);
            Indexer.Index(factDoc, account);
            Indexer.Index(new PlatformDoc
            {
                Id = CashId, DocType = DocTypes.Cash, CorrelationId = ctx.CorrelationId, TenantId = account, Applies = at,
                CashBalance = balance, CashCustomerRef = customerRef ?? cash?.CashCustomerRef,
                CashPosition = (long?)position?.CommitPosition ?? cash?.CashPosition,
                CashPreparePosition = (long?)position?.PreparePosition ?? cash?.CashPreparePosition
            }, account);
            if (LiveProcessingStarted) Indexer.WaitForIndex(account);
            // Its own fact goes on the account's stream below, which is what the cash shown follows: the hub alone here.
            _publisherService.PublishToTenant(account, new AccountChanged { TenantId = account, Event = eventName, Applies = at }, LiveProcessingStarted);
        }
        _changes.Append(Recorded, told(account, balance));
    }

    private static Position? AddedUpTo(PlatformDoc? cash) =>
        cash is { CashPosition: { } commit, CashPreparePosition: { } prepare } ? new Position((ulong)commit, (ulong)prepare) : null;
}
