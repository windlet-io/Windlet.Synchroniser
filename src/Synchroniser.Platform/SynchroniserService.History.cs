using System.Text.Json;
using Core;
using Synchroniser.Platform.Model;

namespace Synchroniser.Platform;

/// <summary>
/// Who did what (Synion.Docs#98). Every command a PERSON sent — on a page, through their agent, or an administrator — is one
/// Change in the account's partition: when, who (the sender's id and kind, never a name or an email: the reader turns the id into
/// a name), which command and the first event it raised, and the project and production it changed. One per command, keyed by
/// its request id, so a render's every step is one change; the steps a machine takes for a person (a board's checks, the note a
/// steering leaves, an invitation's email, the janitor's work) are not changes of theirs. Told live, once searchable.
/// </summary>
public partial class SynchroniserService
{
    private static readonly HashSet<string> MachineSteps = new(StringComparer.Ordinal)
    {
        "CheckStoryboardDesign", "CheckFilmShoot", "AbandonStoryboardDesign", "AbandonFilmShoot", "NoteDecision", "SendInvitationEmail",
        "MakePoster", "TranscribeAsset", "PurgeAsset"
    };
    private static readonly HashSet<string> PersonKinds = new(StringComparer.Ordinal) { "page", "agent", "admin" };

    protected override void Handled(string eventType, JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        if (ctx.TenantId is null || ctx.SenderId is null || ctx.SenderKind is null || !PersonKinds.Contains(ctx.SenderKind)) return;
        var command = Read(metadata, "command-type");
        if (command is not null && MachineSteps.Contains(command)) return;
        if (Read(metadata, "cloudrequest-id") is not { } request) return;
        // The request id is the CALLER's (a CloudEvent's id): with the stream and the command it names one command even when a
        // careless client reuses an id, so a second command is never hidden behind the first.
        var id = $"change:{ctx.CorrelationId}:{command ?? eventType}:{request}";
        // The correlation a change may show is what the dispatch may tell (TellContext): never a secret, never another stream's (an
        // approval's is the registration's device code). A change recorded before that rule is put right when its event is replayed.
        var told = TellContext.CorrelationId;
        if (_dataReader.TryGet(id, ctx.TenantId, out var recorded))
        {
            // One change per command: its later events are steps of it.
            if (recorded.CorrelationId != told)
            {
                recorded.CorrelationId = told;
                Indexer.Index(recorded, ctx.TenantId);
            }
            return;
        }

        // What it changed: the event names its project or production, or the stream's own document does.
        var project = Read(data, "ProjectId")?.ToLowerInvariant();
        var production = Read(data, "ProductionId")?.ToLowerInvariant();
        if (_dataReader.TryGet(ctx.CorrelationId, ctx.TenantId, out var target))
        {
            project ??= target.DocType == DocTypes.Project ? target.Id : target.ProjectId;
            production ??= target.DocType == DocTypes.Production ? target.Id : target.ProductionId;
        }
        Indexer.Index(new PlatformDoc
        {
            Id = id, DocType = DocTypes.Change, CorrelationId = told, TenantId = ctx.TenantId, Applies = ctx.Applies,
            CreatedAt = ctx.Applies, UpdatedAt = ctx.Applies, SenderId = ctx.SenderId, SenderKind = ctx.SenderKind,
            CommandType = command ?? eventType, EventType = eventType, ProjectId = project, ProductionId = production
        }, ctx.TenantId);
        if (LiveProcessingStarted) Indexer.WaitForIndex(ctx.TenantId);
        _publisherService.PublishToTenant(ctx.TenantId,
            new ChangeRecorded { TenantId = ctx.TenantId, Event = eventType, Applies = ctx.Applies, ProjectId = project, ProductionId = production }, LiveProcessingStarted);
    }

    private static string? Read(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String
            && v.GetString() is string s && s.Trim().Length > 0 ? s.Trim() : null;
}
