using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Windlet.Synchroniser.Contracts.Events.Memorising;
using Windlet.Synchroniser.Core;
using Windlet.Synchroniser.Platform.Model;

namespace Windlet.Synchroniser.Platform;

/// <summary>
/// Windlet.Memorising (Windlet.Ui#277): a workspace's memories of an issue, one stream per workspace and issue, folded into ONE document
/// per memory in the workspace's partition, id <c>memory:</c>, the issue's SHA-256 and the MemoryId; a refusal told back is a document of
/// its own, <c>memory-refused:</c>, the issue's SHA-256 and the attempt's hash. Status says which are live: a correction supersedes the
/// memory it names, and a forgotten memory is spliced out of its chain as the aggregate does, the one it corrected live again. Each fold
/// is told as <c>MemoryChanged</c> on the workspace's stream, ids and the status, never the content; recall-memories reads it again.
/// </summary>
public partial class SynchroniserService
{
    public const string MemoryLive = "live";
    public const string MemorySuperseded = "superseded";
    public const string MemoryForgotten = "forgotten";
    public const string MemoryRefused = "refused";

    private void HandleMemoryRememberedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var workspace)) return;
        var e = data.ToEvent<MemoryRememberedV1>();
        var id = MemoryDocId(e.Issue, e.MemoryId);
        // The aggregate records a memory once: the same fact again is a replay over the index the last start left, whose document holds what
        // came after (superseded, or forgotten and its content gone), so it is left as it stands; its link and its telling are replayed all
        // the same, so the facts after it relink the chain as they did, and the change stream tells it when its checkpoint is behind.
        if (!(_dataReader.TryGet(id, workspace, out var held) && held.DocType == DocTypes.Memory))
            Indexer.Index(new PlatformDoc
            {
                Id = id, DocType = DocTypes.Memory, CorrelationId = ctx.CorrelationId, TenantId = workspace, Applies = ctx.Applies, CreatedAt = ctx.Applies,
                UpdatedAt = ctx.Applies, Status = MemoryLive, MemoryId = e.MemoryId, MemoryProject = e.Project, MemoryIssue = e.Issue, MemoryKind = e.Kind,
                Message = e.Content, MemoryTags = e.Tags is { Count: > 0 } ? "|" + string.Join('|', e.Tags) + "|" : null,
                MemoryChangeJson = e.Change is { Count: > 0 } ? Flat.Json(e.Change) : null, MemorySupersedes = Text(e.Supersedes),
                SenderId = ctx.SenderId, SenderKind = ctx.SenderKind, SenderKeyLabel = ctx.SenderKeyLabel
            }, workspace);
        if (Text(e.Supersedes) is { } older)
            Relink(workspace, e.Issue, older, ctx.Applies, doc => doc.MemorySupersededBy = e.MemoryId);
        TellMemory(workspace, ctx, nameof(MemoryRememberedV1), e.MemoryId, e.Issue, MemoryLive);
    }

    private void HandleMemoryForgottenV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var workspace)) return;
        var e = data.ToEvent<MemoryForgottenV1>();
        if (!Load(MemoryDocId(e.Issue, e.MemoryId), workspace, DocTypes.Memory, nameof(MemoryForgottenV1), out var doc)) return;
        doc.Status = MemoryForgotten;
        doc.MemoryReason = e.Reason;
        // Retired, and maybe never meant to be written: what it said is no longer served, only that it was and why it went.
        doc.Message = null;
        doc.MemoryTags = null;
        doc.MemoryChangeJson = null;
        doc.MemorySupersedes = null;
        doc.MemorySupersededBy = null;
        doc.UpdatedAt = doc.Applies = ctx.Applies;
        Indexer.Index(doc, workspace);
        // Spliced out of its chain: what it corrected is corrected by what corrected it, and live again when nothing did.
        if (Text(e.Supersedes) is { } older)
            Relink(workspace, e.Issue, older, ctx.Applies, o => o.MemorySupersededBy = Text(e.SupersededBy));
        if (Text(e.SupersededBy) is { } newer)
            Relink(workspace, e.Issue, newer, ctx.Applies, n => n.MemorySupersedes = Text(e.Supersedes));
        TellMemory(workspace, ctx, nameof(MemoryForgottenV1), e.MemoryId, e.Issue, MemoryForgotten);
    }

    private void HandleMemoryRefusedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var workspace)) return;
        var e = data.ToEvent<MemoryRefusedV1>();
        Indexer.Index(new PlatformDoc
        {
            Id = "memory-refused:" + ObjectId(e.Issue.ToLowerInvariant()) + ":" + e.Attempt, DocType = DocTypes.Memory, CorrelationId = ctx.CorrelationId,
            TenantId = workspace, Applies = ctx.Applies, CreatedAt = ctx.Applies, UpdatedAt = ctx.Applies, Status = MemoryRefused, MemoryId = e.Subject,
            MemoryIssue = e.Issue, MemoryCommand = e.Command, MemoryField = e.Field, MemoryReason = e.Reason,
            SenderId = ctx.SenderId, SenderKind = ctx.SenderKind, SenderKeyLabel = ctx.SenderKeyLabel
        }, workspace);
        TellMemory(workspace, ctx, nameof(MemoryRefusedV1), e.Subject, e.Issue, MemoryRefused, e.Field, e.Reason);
    }

    /// <summary>Another memory of the same issue whose link moved: superseded while something corrects it, else live, a forgotten one left as it is.</summary>
    private void Relink(string workspace, string issue, string memoryId, DateTime at, Action<PlatformDoc> link)
    {
        if (!_dataReader.TryGet(MemoryDocId(issue, memoryId), workspace, out var doc) || doc.DocType != DocTypes.Memory)
        {
            Logger.LogError("A memory of workspace {Workspace} names memory {Memory} of its issue, which it does not hold", workspace, memoryId);
            return;
        }
        link(doc);
        if (doc.Status != MemoryForgotten) doc.Status = doc.MemorySupersededBy is null ? MemoryLive : MemorySuperseded;
        doc.UpdatedAt = doc.Applies = at;
        Indexer.Index(doc, workspace);
    }

    private static string MemoryDocId(string issue, string memoryId) => "memory:" + ObjectId(issue.ToLowerInvariant()) + ":" + memoryId;

    /// <summary>Told once the workspace's memories are searchable, as recall-memories reads them.</summary>
    private void TellMemory(string workspace, EventContext ctx, string eventName, string memoryId, string issue, string status, string? field = null, string? reason = null)
    {
        if (LiveProcessingStarted) Indexer.WaitForIndex(workspace);
        _changes.Append(Recorded, [MemoryChangedOn(workspace, ctx.CorrelationId, eventName, memoryId, issue, status, ctx.Applies, field, reason)]);
    }

    public static AccountEvent MemoryChangedOn(string workspace, string key, string eventName, string memoryId, string issue, string status, DateTime at, string? field = null, string? reason = null)
    {
        var told = new JsonObject { ["event"] = Unversioned(eventName), ["memory_id"] = memoryId, ["issue"] = issue, ["status"] = status };
        if (field is not null) told["field"] = field;
        if (reason is not null) told["reason"] = reason;
        return new(workspace, Envelope("MemoryChanged", told, key, at, node: null, nodeOnly: false));
    }
}
