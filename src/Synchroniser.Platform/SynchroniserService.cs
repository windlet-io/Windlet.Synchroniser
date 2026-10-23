using System.Runtime.CompilerServices;
using System.Text.Json;
using Contracts.Events.Accounting;
using Contracts.Events.Capturing;
using Contracts.Events.Composing;
using Contracts.Events.Designing;
using Contracts.Events.Filming;
using Contracts.Events.Narrating;
using Contracts.Events.Publishing;
using Contracts.Events.Rendering;
using Contracts.Events.ScreenWriting;
using Contracts.Events.Storyboarding;
using Contracts.Events.Transcribing;
using Core;
using Microsoft.Extensions.Logging;
using Synchroniser.Platform.Model;

[assembly: InternalsVisibleTo("Tests")]

namespace Synchroniser.Platform;

/// <summary>
/// THE Synion projection (the DotQuant `Synchroniser.Alerts` pattern): one service, one flat <see cref="PlatformDoc"/>, one
/// index per tenant, every event of every Synion stream folded into the document it names — a Project, an Asset, a Script,
/// a Production, a Session, the tenant's UserProfile, a Registration — told apart by <c>DocType</c>. After each fold the owning tenant's
/// SignalR group is told what changed (ids, status, event name; never data, never a secret). Facts a handler needs must
/// be ON THE EVENT; the only lookups are into this same read model (load the document to fold onto, list a project's
/// assets to expire them).
/// </summary>
public partial class SynchroniserService : SyncroniserServiceBase<PlatformDoc>
{
    /// <summary>Documents that belong to nobody yet (a pending registration) live in the platform tenant's partition — the sibling platform's convention.</summary>
    public const string PlatformTenantId = "platform-001";
    public static readonly TimeSpan ArchivedAssetRetention = TimeSpan.FromDays(30);
    /// <summary>A render superseded by a newer ready render of the same project keeps its bytes this long (an agent that just read its downloadUrl can still fetch), then the janitor takes them.</summary>
    public static readonly TimeSpan SupersededRenderRetention = TimeSpan.FromHours(24);
    public const double WordsPerSecond = 2.5;
    private const string FrameContentType = "image/png";

    private readonly IPlatformDataReader _dataReader;
    private readonly IPublishService _publisherService;

    public SynchroniserService(IPlatformDataReader dataReader, IPublishService publisherService, SyncroniserParams<PlatformDoc> p, ILogger logger) : base(p, logger)
    {
        _dataReader = dataReader;
        _publisherService = publisherService;
    }

    public static int WordBudget(int inMs, int outMs) => Math.Max(6, (int)Math.Round((outMs - inMs) / 1000.0 * WordsPerSecond));

    protected override Dictionary<string, Action<JsonElement, JsonElement>> CreateHandlers() => new()
    {
        // ── Composing (Synion.Composer): the project (the platform: life, brand kit) and its uploads / imports ──
        { nameof(ProjectStartedV1), HandleProjectStartedV1 },
        { nameof(ProjectArchivedV1), HandleProjectArchivedV1 },
        { nameof(ProjectRenamedV1), HandleProjectRenamedV1 },
        { nameof(BrandSetV1), (d, m) => FoldProject<BrandSetV1>(d, m, (doc, e) => { doc.BaseUrl = e.BaseUrl; doc.Accent = e.Accent; doc.LogoAssetId = e.LogoAssetId; doc.Tagline = e.Tagline; doc.Address = e.Address; doc.Telephone = e.Telephone; doc.Email = e.Email; doc.UpdatedAt = e.SetAt; }) },
        // ── Producing (Synion.Composer): one video of the project; the composition, one element per event ──
        { nameof(ProductionStartedV1), HandleProductionStartedV1 },
        { nameof(ProductionArchivedV1), HandleProductionArchivedV1 },
        { nameof(ProductionRenamedV1), (d, m) => FoldComposition<ProductionRenamedV1>(d, m, (doc, e) => { doc.Name = e.Name; doc.UpdatedAt = e.RenamedAt; }) },
        { nameof(LegacyVideoArchivedV1), HandleLegacyVideoArchivedV1 },
        { nameof(FootageChosenV1), (d, m) => FoldComposition<FootageChosenV1>(d, m, (doc, e) => { doc.FootageAssetId = e.CaptureId; doc.FootageChosenAt = e.ChosenAt; doc.UpdatedAt = e.ChosenAt; }) },
        { nameof(MusicChangedV1), (d, m) => FoldComposition<MusicChangedV1>(d, m, (doc, e) => { doc.MusicAssetId = e.MusicAssetId; doc.UpdatedAt = e.ChangedAt; }) },
        { nameof(MusicDroppedV1), (d, m) => FoldComposition<MusicDroppedV1>(d, m, (doc, e) => { doc.MusicAssetId = null; doc.UpdatedAt = e.DroppedAt; }) },
        { nameof(PresetChosenV1), (d, m) => FoldComposition<PresetChosenV1>(d, m, (doc, e) => { doc.Preset = e.Preset; doc.UpdatedAt = e.ChosenAt; }) },
        { nameof(VoiceChosenV1), (d, m) => FoldComposition<VoiceChosenV1>(d, m, (doc, e) => { doc.VoiceProfile = e.Profile; doc.Voice = e.Voice; doc.UpdatedAt = e.ChosenAt; }) },
        { nameof(ScriptChosenV1), (d, m) => FoldComposition<ScriptChosenV1>(d, m, (doc, e) => { doc.ScriptId = e.ScriptId; doc.NarrationId = null; doc.UpdatedAt = e.ChosenAt; }, then: ChosenBy) },
        { nameof(NarrationChosenV1), (d, m) => FoldComposition<NarrationChosenV1>(d, m, (doc, e) => { doc.NarrationId = e.NarrationId; doc.UpdatedAt = e.ChosenAt; }) },
        { nameof(NarrationDroppedV1), (d, m) => FoldComposition<NarrationDroppedV1>(d, m, (doc, e) => { doc.NarrationId = null; doc.UpdatedAt = e.DroppedAt; }) },
        // The clips of a film the cut keeps (2026-10-08): the whole choice, replaced.
        { nameof(FilmClipsChosenV1), (d, m) => FoldComposition<FilmClipsChosenV1>(d, m, (doc, e) => { doc.CutFilmId = e.FilmId; doc.CutClipsJson = Flat.Json(e.Clips); doc.UpdatedAt = e.ChosenAt; }) },
        // choose-intro and a card placed at the start are ONE slot said two ways (the aggregate folds them so). Until
        // 2026-09-19 these two wrote introAssetId and left the list alone: a production that had a start card kept
        // showing it after choose-intro, place-card of the same clip then raised nothing (the aggregate already had it),
        // and the render - which reads the list - opened on the old card while rendersStale said false.
        { nameof(IntroChosenV1), (d, m) => FoldComposition<IntroChosenV1>(d, m, (doc, e) => { doc.IntroAssetId = e.IntroAssetId; StartCard(doc, e.IntroAssetId); doc.UpdatedAt = e.ChosenAt; }) },
        { nameof(IntroDroppedV1), (d, m) => FoldComposition<IntroDroppedV1>(d, m, (doc, e) => { doc.IntroAssetId = null; StartCard(doc, null); doc.UpdatedAt = e.DroppedAt; }) },
        { nameof(CardsPlacedV1), (d, m) => FoldComposition<CardsPlacedV1>(d, m, (doc, e) =>
            {
                // The whole list, in playing order: the fold replaces. An empty list clears the row rather than leaving a stale one.
                doc.PlacementsJson = e.Placements.Count == 0 ? null
                    : Flat.Json(e.Placements.Select(p => new PlacedCardEntry { AssetId = p.AssetId, At = p.At, SceneIndex = p.SceneIndex, VoiceFromStart = p.VoiceFromStart }).ToList());
                doc.IntroAssetId = e.Placements.FirstOrDefault(p => p.At == "start")?.AssetId;
                doc.UpdatedAt = e.PlacedAt;
            }) },
        { nameof(OverlaysSetV1), (d, m) => FoldComposition<OverlaysSetV1>(d, m, (doc, e) => { doc.Captions = e.Captions; doc.Emphasis = e.Emphasis; doc.UpdatedAt = e.SetAt; }) },
        // How the cut goes from scene to scene, and the move on its pictures (2026-10-16): the whole setting, replaced; no scene of its own clears the row.
        { nameof(TransitionsSetV1), (d, m) => FoldComposition<TransitionsSetV1>(d, m, (doc, e) =>
            {
                doc.Transition = e.Transition;
                doc.TransitionMs = e.DurationMs;
                doc.SceneTransitionsJson = e.Scenes.Count == 0 ? null
                    : Flat.Json(e.Scenes.Select(s => new SceneTransitionEntry { Index = s.Index, Transition = s.Transition, DurationMs = s.DurationMs }).ToList());
                doc.UpdatedAt = e.SetAt;
            }) },
        { nameof(MotionSetV1), (d, m) => FoldComposition<MotionSetV1>(d, m, (doc, e) =>
            {
                doc.Motion = e.Motion;
                doc.SceneMotionsJson = e.Scenes.Count == 0 ? null : Flat.Json(e.Scenes.Select(s => new SceneMotionEntry { Index = s.Index, Motion = s.Motion }).ToList());
                doc.UpdatedAt = e.SetAt;
            }) },
        // A supporting asset in a named role (2026-09-18): one entry per role, the event's replaces it; detaching the last one clears the row.
        { nameof(AssetAttachedV1), (d, m) => FoldComposition<AssetAttachedV1>(d, m, (doc, e) =>
            {
                var held = (Flat.Parse<List<AttachmentEntry>>(doc.AttachmentsJson) ?? []).Where(a => a.Role != e.Role).ToList();
                held.Add(new AttachmentEntry { Role = e.Role, AssetId = e.AssetId, Corner = e.Corner, Scale = e.Scale, Opacity = e.Opacity });
                doc.AttachmentsJson = Flat.Json(held.OrderBy(a => a.Role, StringComparer.Ordinal).ToList());
                doc.UpdatedAt = e.AttachedAt;
            }) },
        { nameof(AssetDetachedV1), (d, m) => FoldComposition<AssetDetachedV1>(d, m, (doc, e) =>
            {
                var held = (Flat.Parse<List<AttachmentEntry>>(doc.AttachmentsJson) ?? []).Where(a => a.Role != e.Role).ToList();
                doc.AttachmentsJson = held.Count == 0 ? null : Flat.Json(held);
                doc.UpdatedAt = e.DetachedAt;
            }) },
        // The brief, whole: the fold replaces (the stream is its history). A brief changes what the video is about, so the stale flag applies like any composition fact.
        { nameof(BriefRecordedV1), (d, m) => FoldComposition<BriefRecordedV1>(d, m, (doc, e) => FoldBrief(doc, e.Request, e.Summary, e.Decisions, null, e.RecordedAt)) },
        // The same whole brief with the video's target length (2026-10-21, Sudio.Docs#127).
        { nameof(BriefRecordedV2), (d, m) => FoldComposition<BriefRecordedV2>(d, m, (doc, e) => FoldBrief(doc, e.Request, e.Summary, e.Decisions, e.TargetSeconds, e.RecordedAt)) },
        { nameof(UploadRequestedV1), HandleUploadRequestedV1 },
        { nameof(UploadUrlRenewedV1), HandleUploadUrlRenewedV1 },
        { nameof(AssetUploadedV1), HandleAssetUploadedV1 },
        { nameof(AssetDescribedV1), HandleAssetDescribedV1 },
        { nameof(AssetDescribedV2), HandleAssetDescribedV2 },
        { nameof(UploadRejectedV1), HandleUploadRejectedV1 },
        { nameof(AssetImportedV1), HandleAssetImportedV1 },
        { nameof(ImportFailedV1), HandleImportFailedV1 },
        // ── Capturing (Synion.Capturer): captures with their frames, held sessions ──
        { nameof(WalkthroughRequestedV1), HandleWalkthroughRequestedV1 },
        { nameof(WalkthroughRecordedV1), HandleWalkthroughRecordedV1 },
        // For a production (2026-10-22, Sudio.Docs#140): the same facts, and the production the recording was asked for.
        { nameof(WalkthroughRequestedV2), HandleWalkthroughRequestedV2 },
        { nameof(WalkthroughRecordedV2), HandleWalkthroughRecordedV2 },
        { nameof(WalkthroughFailedV1), HandleWalkthroughFailedV1 },
        // A rehearsal (Rehearsing, 2026-10-04): the recording's walk with no video, as an asset of its own kind with no file; a storyboard's panels are drawn from its frames.
        { nameof(WalkthroughRehearsalRequestedV1), HandleWalkthroughRehearsalRequestedV1 },
        // For a production's board (2026-10-22, Sudio.Docs#51): the same rehearsal, with the production and the board drawn from it.
        { nameof(WalkthroughRehearsalRequestedV2), HandleWalkthroughRehearsalRequestedV2 },
        { nameof(WalkthroughRehearsedV1), HandleWalkthroughRehearsedV1 },
        { nameof(WalkthroughRehearsalFailedV1), HandleWalkthroughRehearsalFailedV1 },
        // ── Designing (Synion.Designer): intro cards, clip assets of the project ──
        { nameof(CardRequestedV1), HandleCardRequestedV1 },
        { nameof(CardDesignedV1), HandleCardDesignedV1 },
        { nameof(CardDesignFailedV1), HandleCardDesignFailedV1 },
        { nameof(LookRequestedV1), HandleLookRequestedV1 },
        { nameof(LookDesignedV1), HandleLookDesignedV1 },
        { nameof(LookDesignFailedV1), HandleLookDesignFailedV1 },
        { nameof(SessionRequestedV1), HandleSessionRequestedV1 },
        { nameof(SessionHandedOverV1), (d, m) => FoldSession<SessionHandedOverV1>(d, m, (doc, e) => { doc.Status = "ready"; doc.ReadyAt = e.HandedOverAt; doc.ExpiresAt = e.ExpiresAt; doc.RoomUrl = null; }, e => e.HandedOverAt) },
        { nameof(SessionDroppedV1), (d, m) => FoldSession<SessionDroppedV1>(d, m, (doc, e) => { doc.Status = "dropped"; doc.DroppedAt = e.DroppedAt; doc.RoomUrl = null; }, e => e.DroppedAt) },
        // The site ended the login (Sudio.Docs#123): expired, as one that ran out, and the moment it was found.
        { nameof(SessionSignedOutV1), (d, m) => FoldSession<SessionSignedOutV1>(d, m, (doc, e) => { doc.Status = "expired"; doc.SignedOutAt = e.SignedOutAt; doc.RoomUrl = null; }, e => e.SignedOutAt) },
        // ── ScreenWriting (Synion.ScreenWriter) ──
        { nameof(ScriptRequestedV1), HandleScriptRequestedV1 },
        { nameof(ScriptRequestedV2), HandleScriptRequestedV2 },
        { nameof(ScriptSubmittedV1), HandleScriptSubmittedV1 },
        { nameof(ScriptDraftedV1), (d, m) => FoldScript<ScriptDraftedV1>(d, m, (doc, e) =>
            {
                doc.ScenesJson = Flat.Json(e.Scenes.OrderBy(s => s.Index).Select(s => new SceneEntry { Index = s.Index, Title = s.Title, InMs = s.InMs, OutMs = s.OutMs, Narration = s.Narration, EmphasisStep = s.EmphasisStep, EmphasisSteps = s.EmphasisSteps is { Count: > 1 } ? s.EmphasisSteps : null, CaptureId = s.CaptureId, WordBudget = WordBudget(s.InMs, s.OutMs), Voice = s.Voice, Profile = s.Profile, Caption = s.Caption, Role = s.Role, Module = s.Module }).ToList());
                doc.Status = "ready"; doc.ReadyAt = e.DraftedAt; doc.UpdatedAt = e.DraftedAt; doc.LastError = null;
                EndHandling(doc, ScreenWriter, nameof(ScriptDraftedV1), e.DraftedAt, Handlings.Completed, StepsOfCapture(doc));
            }) },
        { nameof(ScriptFailedV1), (d, m) => FoldScript<ScriptFailedV1>(d, m, (doc, e) =>
            {
                doc.Status = "failed"; doc.LastError = e.Reason; doc.UpdatedAt = e.FailedAt;
                EndHandling(doc, ScreenWriter, nameof(ScriptFailedV1), e.FailedAt, Handlings.Failed, StepsOfCapture(doc));
            }) },
        { nameof(SceneRevisedV1), (d, m) => FoldScript<SceneRevisedV1>(d, m, (doc, e) =>
            {
                var scenes = Flat.Parse<List<SceneEntry>>(doc.ScenesJson) ?? [];
                var scene = scenes.FirstOrDefault(s => s.Index == e.SceneIndex);
                if (scene is not null)
                {
                    if (e.Title is not null) scene.Title = e.Title;
                    if (e.Narration is not null) scene.Narration = e.Narration;
                    // The scene's own voice (2026-09-22): said = replaced; cleared = the scene says nothing again; neither = untouched.
                    if (e.VoiceCleared) { scene.Voice = null; scene.Profile = null; }
                    else if (e.Voice is not null || e.Profile is not null) { scene.Voice = e.Voice; scene.Profile = e.Profile; }
                    // The words the render DRAWS, the same three ways (2026-09-22): cleared hands the drawing back to the narration.
                    if (e.CaptionCleared) scene.Caption = null;
                    else if (e.Caption is not null) scene.Caption = e.Caption;
                }
                doc.ScenesJson = Flat.Json(scenes); doc.UpdatedAt = e.RevisedAt;
            }, then: ReviseProductionsOf) },
        // ── Narrating (Synion.Generator) ──
        { nameof(NarrationRequestedV1), HandleNarrationRequestedV1 },
        { nameof(SceneNarratedV1), HandleSceneNarratedV1 },
        { nameof(SceneNarrationReusedV1), HandleSceneNarrationReusedV1 },
        { nameof(SceneNarrationFailedV1), HandleSceneNarrationFailedV1 },
        // ── Previewing (Synion.Generator, 2026-09-22): one sentence in one voice, as a narration asset of its project ──
        { nameof(VoicePreviewRequestedV1), HandleVoicePreviewRequestedV1 },
        { nameof(VoicePreviewedV1), HandleVoicePreviewedV1 },
        { nameof(VoicePreviewReusedV1), HandleVoicePreviewReusedV1 },
        { nameof(VoicePreviewFailedV1), HandleVoicePreviewFailedV1 },
        // ── Transcribing (Synion.Generator, 2026-09-16): the words heard in one asset, as one transcript asset that names its parent ──
        { nameof(TranscriptionRequestedV1), HandleTranscriptionRequestedV1 },
        { nameof(AssetTranscribedV1), HandleAssetTranscribedV1 },
        { nameof(AssetTranscribedV2), HandleAssetTranscribedV2 },
        { nameof(AssetTranscribedV3), HandleAssetTranscribedV3 },
        { nameof(TranscriptionFailedV1), HandleTranscriptionFailedV1 },
        // ── Storyboarding (Synion.Generator, 2026-10-04): a production's board as one asset; its panels fill in while Synion's supervisor checks the provider's jobs ──
        { nameof(StoryboardDesignToBeSupervisedStartedV1), HandleStoryboardDesignToBeSupervisedStartedV1 },
        { nameof(StoryboardPanelDrawnV1), HandleStoryboardPanelDrawnV1 },
        { nameof(StoryboardPanelFailedV1), HandleStoryboardPanelFailedV1 },
        { nameof(StoryboardDesignCompletedV1), HandleStoryboardDesignCompletedV1 },
        { nameof(StoryboardDesignFailedV1), HandleStoryboardDesignFailedV1 },
        // The cast sheet (2026-10-05, #52): the cast drawn once before the panels, or brought. StoryboardPanelsSubmittedV1 (the panels'
        // jobs after the sheet) is a step of the design's handling (2026-10-08, Copilot's review of Synion.Synchroniser#18), nothing more.
        { nameof(StoryboardPanelsSubmittedV1), (d, m) => StoryboardStepped(m, nameof(StoryboardPanelsSubmittedV1), d.ToEvent<StoryboardPanelsSubmittedV1>().SubmittedAt) },
        { nameof(StoryboardCastSheetToBeDrawnV1), HandleStoryboardCastSheetToBeDrawnV1 },
        { nameof(StoryboardCastSheetDrawnV1), HandleStoryboardCastSheetDrawnV1 },
        { nameof(StoryboardCastSheetFailedV1), HandleStoryboardCastSheetFailedV1 },
        { nameof(StoryboardCastSheetGivenV1), HandleStoryboardCastSheetGivenV1 },
        // A film's keyframes made from a ready pencil board (2026-10-08, Synion.Docs#59): the board names it, and its handling is its own command's.
        { nameof(StoryboardKeyframesDerivedV1), HandleStoryboardKeyframesDerivedV1 },
        // A change of panels (2026-10-09, the owner): the version names what it changes, and one that drew nothing is marked so.
        { nameof(StoryboardPanelsChangedV1), HandleStoryboardPanelsChangedV1 },
        // A change of panels on the board's own stream (2026-10-23, Sudio.Docs#144): the one board document changes in place, panel by panel.
        { nameof(StoryboardPanelsWrittenV1), HandleStoryboardPanelsWrittenV1 },
        { nameof(StoryboardPanelsRedrawnV1), HandleStoryboardPanelsRedrawnV1 },
        { nameof(StoryboardPanelsMovedV1), HandleStoryboardPanelsMovedV1 },
        { nameof(StoryboardPanelsRemovedV1), HandleStoryboardPanelsRemovedV1 },
        { nameof(StoryboardPanelAddedV1), HandleStoryboardPanelAddedV1 },
        // What holds from one panel to the next (2026-10-09): on each panel that says it.
        { nameof(StoryboardContinuityV1), HandleStoryboardContinuityV1 },
        { nameof(StoryboardModulesV1), HandleStoryboardModulesV1 },
        // The person's approvals and comments (2026-10-21, Sudio.Docs#127), and what a new version carries of them.
        { nameof(StoryboardPanelsApprovedV1), HandleStoryboardPanelsApprovedV1 },
        { nameof(StoryboardApprovedV1), HandleStoryboardApprovedV1 },
        { nameof(StoryboardPanelCommentedV1), HandleStoryboardPanelCommentedV1 },
        { nameof(StoryboardPanelsCarriedV1), HandleStoryboardPanelsCarriedV1 },
        { nameof(StoryboardKeyframesWantedV1), HandleStoryboardKeyframesWantedV1 },
        { nameof(StoryboardFilmWantedV1), HandleStoryboardFilmWantedV1 },
        // The person's words for the brief (2026-10-09): noted by storyboard-pm through the Composer, so nothing is folded here.
        { nameof(StoryboardSteeredV1), (_, _) => { } },
        // The steps of a long design as they happen (2026-10-08, Synion.Docs#83): the studio's waits, and a check that read it still going.
        { nameof(StoryboardWaitingForGpuV1), (d, m) => StoryboardStepped(m, nameof(StoryboardWaitingForGpuV1), d.ToEvent<StoryboardWaitingForGpuV1>().At) },
        { nameof(StoryboardStudioSettingUpV1), (d, m) => StoryboardStepped(m, nameof(StoryboardStudioSettingUpV1), d.ToEvent<StoryboardStudioSettingUpV1>().At) },
        { nameof(StoryboardStillWaitingForGpuV1), (d, m) => StoryboardStill(m, nameof(StoryboardStillWaitingForGpuV1), d.ToEvent<StoryboardStillWaitingForGpuV1>().At) },
        { nameof(StoryboardStudioStillSettingUpV1), (d, m) => StoryboardStill(m, nameof(StoryboardStudioStillSettingUpV1), d.ToEvent<StoryboardStudioStillSettingUpV1>().At) },
        { nameof(StoryboardStillDrawingV1), (d, m) => StoryboardStill(m, nameof(StoryboardStillDrawingV1), d.ToEvent<StoryboardStillDrawingV1>().At) },
        // ── Filming (Synion.Generator, 2026-10-08, Synion.Docs#60): a production's film shot from its keyframes, one clip per keyframe ──
        { nameof(FilmToBeShotStartedV1), HandleFilmToBeShotStartedV1 },
        { nameof(FilmClipShotV1), HandleFilmClipShotV1 },
        { nameof(FilmClipFailedV1), HandleFilmClipFailedV1 },
        { nameof(FilmCompletedV1), HandleFilmCompletedV1 },
        { nameof(FilmFailedV1), HandleFilmFailedV1 },
        { nameof(FilmWaitingForGpuV1), (d, m) => FilmStepped(m, nameof(FilmWaitingForGpuV1), d.ToEvent<FilmWaitingForGpuV1>().At) },
        { nameof(FilmStudioSettingUpV1), (d, m) => FilmStepped(m, nameof(FilmStudioSettingUpV1), d.ToEvent<FilmStudioSettingUpV1>().At) },
        { nameof(FilmStillWaitingForGpuV1), (d, m) => FilmStill(m, nameof(FilmStillWaitingForGpuV1), d.ToEvent<FilmStillWaitingForGpuV1>().At) },
        { nameof(FilmStudioStillSettingUpV1), (d, m) => FilmStill(m, nameof(FilmStudioStillSettingUpV1), d.ToEvent<FilmStudioStillSettingUpV1>().At) },
        { nameof(FilmStillShootingV1), (d, m) => FilmStill(m, nameof(FilmStillShootingV1), d.ToEvent<FilmStillShootingV1>().At) },
        // ── Rendering (Synion.Renderer); RenderSubmittedV1 is deliberately not folded: submitted reads as pending, the job id is not the asset's fact ──
        { nameof(RenderRequestedV1), (d, m) => { var e = d.ToEvent<RenderRequestedV1>(); FoldRenderRequested(e, m, revision: null, RenderHandling(e, nameof(RenderRequestedV1))); } },
        // What the render is a cut OF (2026-09-25): the production's revision the edge read. Raised instead of V1 from then on.
        { nameof(RenderRequestedV2), (d, m) => { var e = d.ToEvent<RenderRequestedV2>(); FoldRenderRequested(e, m, e.Revision, RenderHandling(e, nameof(RenderRequestedV2))); } },
        // The kinds of the marks (2026-10-15, Sudio.Docs#17) are the Renderer's to play: the document is V2's.
        { nameof(RenderRequestedV3), (d, m) => { var e = d.ToEvent<RenderRequestedV3>(); FoldRenderRequested(e, m, e.Revision, RenderHandling(e, nameof(RenderRequestedV3))); } },
        // Each scene's look (2026-10-16, Sudio.Docs#120) is the Renderer's to draw: the document is V3's.
        { nameof(RenderRequestedV4), (d, m) => { var e = d.ToEvent<RenderRequestedV4>(); FoldRenderRequested(e, m, e.Revision, RenderHandling(e, nameof(RenderRequestedV4))); } },
        // A film cut (2026-10-08) is a render of the production whose footage is the film: the same document, the film as its footage.
        { nameof(FilmCutRequestedV1), HandleFilmCutRequestedV1 },
        { nameof(FilmCutRequestedV2), HandleFilmCutRequestedV2 },
        { nameof(RenderCompletedV1), HandleRenderCompletedV1 },
        { nameof(RenderFailedV1), HandleRenderFailedV1 },
        { nameof(ProofRequestedV1), HandleProofRequestedV1 },
        { nameof(ProofMadeV1), HandleProofMadeV1 },
        { nameof(ProofFailedV1), HandleProofFailedV1 },
        // A render's poster (Postering, 2026-10-01): the still a video link's preview and players show.
        { nameof(PosterMadeV1), HandlePosterMadeV1 },
        // The moment the person chose for it (choose-poster, 2026-10-16): the still replaced under the same asset and key.
        { nameof(PosterChosenV1), HandlePosterChosenV1 },
        // ── Composing: the janitor asked the project to purge an expired asset; the Composer deleted the bytes and recorded it ──
        { nameof(AssetPurgedV1), HandleAssetPurgedV1 },
        // ── Accounting (Synion.Accounting): the tenant's profile and agent registrations ──
        { nameof(IndividualOnboardedV1), HandleIndividualOnboardedV1 },
        { nameof(ApiKeyGeneratedV1), HandleApiKeyGeneratedV1 },
        { nameof(ApiKeyRevokedV1), HandleApiKeyRevokedV1 },
        { nameof(AccountClosedV1), HandleAccountClosedV1 },
        { nameof(YouTubeConnectedV1), (d, m) => FoldProfile<YouTubeConnectedV1>(d, m, (doc, e) => { doc.YouTubeChannelId = e.ChannelId; doc.YouTubeChannelTitle = e.ChannelTitle; doc.YouTubeConnectedAt = e.ConnectedAt; doc.YouTubeTokenCiphertext = e.TokenCiphertext; }, e => e.ConnectedAt) },
        { nameof(YouTubeDisconnectedV1), (d, m) => FoldProfile<YouTubeDisconnectedV1>(d, m, (doc, e) => { doc.YouTubeChannelId = null; doc.YouTubeChannelTitle = null; doc.YouTubeConnectedAt = null; doc.YouTubeTokenCiphertext = null; }, e => e.DisconnectedAt) },
        { nameof(YouTubeDefaultsSetV1), (d, m) => FoldProfile<YouTubeDefaultsSetV1>(d, m, (doc, e) => { doc.YouTubePrivacy = e.Privacy; doc.YouTubeCategoryId = e.CategoryId; }, e => e.SetAt) },
        // A component met the account's own key refused (Sudio.Docs#1): the key's state, so the edge runs the next of its features on the platform's key.
        { nameof(ModelProviderKeyRefusedV1), (d, m) => { if (!Tenant(m, out _, out var tenant)) return; var e = d.ToEvent<ModelProviderKeyRefusedV1>(); RecordProviderOutcome(tenant, e.Provider, ownKey: true, e.Reason, e.RefusedAt, nameof(ModelProviderKeyRefusedV1), m); } },
        { nameof(ModelProviderKeySetV1), (d, m) => FoldProfile<ModelProviderKeySetV1>(d, m, (doc, e) => doc.ModelProviderKeysJson = WithProviderKey(doc.ModelProviderKeysJson, e.Provider, new ModelProviderKeyEntry { Ciphertext = e.KeyCiphertext, Hint = e.KeyHint, SetAt = e.SetAt }), e => e.SetAt) },
        { nameof(ModelProviderKeyClearedV1), (d, m) => FoldProfile<ModelProviderKeyClearedV1>(d, m, (doc, e) => doc.ModelProviderKeysJson = WithProviderKey(doc.ModelProviderKeysJson, e.Provider, null), e => e.ClearedAt) },
        // Feature settings (2026-10-04): the account's own value of a feature's setting, as text; a clear goes back to the default by leaving.
        { nameof(FeatureSettingSetV1), (d, m) => FoldProfile<FeatureSettingSetV1>(d, m, (doc, e) => doc.FeatureSettingsJson = WithFeatureSetting(doc.FeatureSettingsJson, e.Feature, e.Name, e.Value), e => e.SetAt) },
        { nameof(FeatureSettingClearedV1), (d, m) => FoldProfile<FeatureSettingClearedV1>(d, m, (doc, e) => doc.FeatureSettingsJson = WithFeatureSetting(doc.FeatureSettingsJson, e.Feature, e.Name, null), e => e.ClearedAt) },
        // Voice profiles (2026-09-22): set = the WHOLE profile as a draft (the fold replaces); approved; removed.
        { nameof(VoiceProfileSetV1), (d, m) => FoldProfile<VoiceProfileSetV1>(d, m, (doc, e) => doc.VoiceProfilesJson = WithVoiceProfile(doc.VoiceProfilesJson, e.Key, new VoiceProfileEntry
            { Key = e.Key, Name = e.Name, Provider = e.Provider, VoiceId = e.VoiceId, ModelId = e.ModelId, OutputFormat = e.OutputFormat, Settings = e.Settings, Languages = e.Languages, Purpose = e.Purpose, Status = "draft", SetAt = e.SetAt, ApprovedAt = null }), e => e.SetAt) },
        { nameof(VoiceProfileApprovedV1), (d, m) => FoldProfile<VoiceProfileApprovedV1>(d, m, (doc, e) =>
            {
                var profiles = Flat.Parse<Dictionary<string, VoiceProfileEntry>>(doc.VoiceProfilesJson);
                if (profiles is not null && profiles.TryGetValue(e.Key, out var p)) { p.Status = "approved"; p.ApprovedAt = e.ApprovedAt; doc.VoiceProfilesJson = Flat.Json(profiles); }
            }, e => e.ApprovedAt) },
        { nameof(VoiceProfileRemovedV1), (d, m) => FoldProfile<VoiceProfileRemovedV1>(d, m, (doc, e) => { doc.VoiceProfilesJson = WithVoiceProfile(doc.VoiceProfilesJson, e.Key, null); if (doc.DefaultVoiceProfile == e.Key) doc.DefaultVoiceProfile = null; }, e => e.RemovedAt) },
        { nameof(DefaultProjectSetV1), (d, m) => FoldProfile<DefaultProjectSetV1>(d, m, (doc, e) => doc.DefaultProjectId = e.ProjectId, e => e.SetAt) },
        { nameof(DefaultVoiceSetV1), (d, m) => FoldProfile<DefaultVoiceSetV1>(d, m, (doc, e) => { doc.DefaultVoiceProfile = e.Profile; doc.DefaultVoice = e.Voice; }, e => e.SetAt) },
        // ── Accounting (Synion.Accounting): a project shared by link, one Share document per link in the tenant's partition ──
        { nameof(ProjectSharedV1), HandleProjectSharedV1 },
        { nameof(ProductionSharedV1), HandleProductionSharedV1 },
        { nameof(StoryboardSharedV1), HandleStoryboardSharedV1 },
        { nameof(ShareRevokedV1), (d, m) => FoldShare<ShareRevokedV1>(d, m, (doc, e) => { doc.Status = "revoked"; doc.RevokedAt = e.RevokedAt; doc.UpdatedAt = e.RevokedAt; }, e => e.RevokedAt) },
        // The link sent by email (Sudio.Docs#8): each send taken is listed on the share, a send refused for good is its last error until one is taken.
        { nameof(ShareSentV1), (d, m) => FoldShare<ShareSentV1>(d, m, (doc, e) =>
            {
                // Once per send: a fact delivered again after a restart (the checkpoint is flush-gated) finds its SendId already listed.
                var sends = Flat.Parse<List<ShareSendEntry>>(doc.SentToJson) ?? [];
                if (sends.Any(x => x.SendId == e.SendId)) return;   // already folded: nothing changes, not even a later error
                sends.Add(new ShareSendEntry { Email = e.To, At = e.SentAt, SendId = e.SendId });
                doc.SentToJson = Flat.Json(sends); doc.LastSendError = null; doc.UpdatedAt = e.SentAt;
            }, e => e.SentAt) },
        { nameof(ShareSendRejectedV1), (d, m) => FoldShare<ShareSendRejectedV1>(d, m, (doc, e) => { doc.LastSendError = $"{e.To}: {e.Reason}"; doc.UpdatedAt = e.RejectedAt; }, e => e.RejectedAt) },
        // ── Publishing (Synion.Publisher): a render put on a video host ──
        { nameof(PublicationRequestedV1), HandlePublicationRequestedV1 },
        { nameof(PublicationCompletedV1), HandlePublicationCompletedV1 },
        { nameof(PublicationFailedV1), (d, m) => FoldPublication<PublicationFailedV1>(d, m, (doc, e) => { doc.Status = "failed"; doc.LastError = e.Reason; doc.UpdatedAt = e.FailedAt; EndHandling(doc, Publisher, nameof(PublicationFailedV1), e.FailedAt, Handlings.Failed, MinutesOf(doc)); }, e => e.FailedAt) },
        // ── Support (Accounting): the thread on an account — their message and our answer ──
        { nameof(FeedbackSubmittedV1), HandleFeedbackSubmittedV1 },
        { nameof(SupportReplyPostedV1), HandleSupportReplyPostedV1 },
        { nameof(SupportReplyPostedV2), HandleSupportReplyPostedV2 },
        { nameof(RegistrationRequestedV1), HandleRegistrationRequestedV1 },
        { nameof(RegistrationApprovedV1), (d, m) => FoldRegistration<RegistrationApprovedV1>(d, m, (doc, e) => { doc.Status = "approved"; doc.TenantId = e.TenantId; doc.ApprovedAt = e.ApprovedAt; }, e => e.ApprovedAt) },
        { nameof(RegistrationDeniedV1), (d, m) => FoldRegistration<RegistrationDeniedV1>(d, m, (doc, e) => { doc.Status = "denied"; doc.TenantId = e.TenantId; doc.DeniedAt = e.DeniedAt; }, e => e.DeniedAt) },
        { nameof(RegistrationClaimedV1), (d, m) => FoldRegistration<RegistrationClaimedV1>(d, m, (doc, e) => { doc.Status = "claimed"; doc.TenantId = e.TenantId; doc.ClaimedAt = e.ClaimedAt; }, e => e.ClaimedAt) },
        // An administrator's agent (Synion.Docs#93): the request and the key, both in the platform partition, nobody's tenant.
        { nameof(AdminRegistrationRequestedV1), HandleAdminRegistrationRequestedV1 },
        { nameof(AdminRegistrationApprovedV1), (d, m) => FoldAdminRegistration<AdminRegistrationApprovedV1>(d, m, (doc, e) => { doc.Status = "approved"; doc.AdminId = e.AdminId; doc.Email = e.AdminEmail; doc.ApprovedAt = e.ApprovedAt; }, e => e.ApprovedAt) },
        { nameof(AdminRegistrationDeniedV1), (d, m) => FoldAdminRegistration<AdminRegistrationDeniedV1>(d, m, (doc, e) => { doc.Status = "denied"; doc.AdminId = e.AdminId; doc.DeniedAt = e.DeniedAt; }, e => e.DeniedAt) },
        { nameof(AdminRegistrationClaimedV1), (d, m) => FoldAdminRegistration<AdminRegistrationClaimedV1>(d, m, (doc, e) => { doc.Status = "claimed"; doc.AdminId = e.AdminId; doc.ClaimedAt = e.ClaimedAt; }, e => e.ClaimedAt) },
        { nameof(AdminKeyIssuedV1), HandleAdminKeyIssuedV1 },
        { nameof(AdminKeyRevokedV1), HandleAdminKeyRevokedV1 },
        // ── Shared workspaces (Synion.Docs#94): the workspace's account profile, its people, the invitations ──
        { nameof(WorkspaceOnboardedV1), HandleWorkspaceOnboardedV1 },
        { nameof(WorkspaceCreatedV1), HandleWorkspaceCreatedV1 },
        { nameof(MemberInvitedV1), HandleMemberInvitedV1 },
        { nameof(MemberJoinedV1), HandleMemberJoinedV1 },
        { nameof(InvitationDeclinedV1), HandleInvitationDeclinedV1 },
        { nameof(InvitationCancelledV1), HandleInvitationCancelledV1 },
        { nameof(MemberRemovedV1), HandleMemberRemovedV1 },
        { nameof(MemberLeftV1), HandleMemberLeftV1 },
        { nameof(WorkspaceClosedV1), HandleWorkspaceClosedV1 },
        { nameof(WorkspaceHandedOverV1), HandleWorkspaceHandedOverV1 },
        // The invitation's email (Synion.Docs#96): its outcome on the Invitation document, the workspace's members page told.
        { nameof(InvitationEmailedV1), HandleInvitationEmailedV1 },
        { nameof(InvitationEmailRejectedV1), HandleInvitationEmailRejectedV1 },
    };

    // ── Project ───────────────────────────────────────────────────────────────

    private void HandleProjectStartedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<ProjectStartedV1>();
        var tenant = ctx.TenantId ?? e.TenantId.ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(tenant)) { Logger.LogError("ProjectStartedV1 {Id} carries no tenant", ctx.CorrelationId); return; }
        var doc = new PlatformDoc
        {
            Id = ctx.CorrelationId, DocType = DocTypes.Project, CorrelationId = ctx.CorrelationId, TenantId = tenant, Applies = e.StartedAt,
            Name = e.Name, Purpose = string.IsNullOrWhiteSpace(e.Purpose) ? "other" : e.Purpose,
            Status = "active", StartedAt = e.StartedAt, UpdatedAt = e.StartedAt // a platform is active (open) or archived; "draft" was the word when a project was one video
        };
        Indexer.Index(doc, tenant);
        TellProject(doc, nameof(ProjectStartedV1), e.StartedAt);
        Logger.LogDebug("{Event} '{Id}' (index: '{Index}')", nameof(ProjectStartedV1), doc.Id, Indexer.IndexName);
    }

    /// <summary>The project closes and every asset of it is dated for expiry (a janitor removes the bytes, not this component). One push per document changed.</summary>
    private void HandleProjectArchivedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<ProjectArchivedV1>();
        if (Load(ctx.CorrelationId, tenant, DocTypes.Project, nameof(ProjectArchivedV1), out var project))
        {
            project.Status = "archived"; project.ArchivedAt = e.ArchivedAt; project.UpdatedAt = e.ArchivedAt; project.Applies = e.ArchivedAt;
            Indexer.Index(project, tenant);
            TellProject(project, nameof(ProjectArchivedV1), e.ArchivedAt);
        }
        var expires = e.ArchivedAt.Add(ArchivedAssetRetention);
        var assets = _dataReader.GetAssetsByProject(ctx.CorrelationId, tenant);
        // An expiry is only ever brought forward: a render already superseded (24 h) is not given 30 days back by the archive.
        foreach (var asset in assets) { asset.ExpiresAt = asset.ExpiresAt is { } x && x < expires ? x : expires; asset.Applies = e.ArchivedAt; }
        if (assets.Count > 0) Indexer.IndexMany(assets, tenant);
        foreach (var asset in assets) TellAsset(asset, tenant, nameof(ProjectArchivedV1), e.ArchivedAt);
    }

    /// <summary>Load the project, apply the fact, index, tell the tenant. A fact for a project never started is a gap: logged, skipped.</summary>
    private void FoldProject<TEvent>(JsonElement data, JsonElement metadata, Action<PlatformDoc, TEvent> apply, string? assetId = null)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        if (!Load(ctx.CorrelationId, tenant, DocTypes.Project, typeof(TEvent).Name, out var doc)) return;
        apply(doc, data.ToEvent<TEvent>());
        doc.Applies = doc.UpdatedAt ?? ctx.Applies;
        Indexer.Index(doc, tenant);
        TellProject(doc, typeof(TEvent).Name, doc.Applies, assetId);
    }

    /// <summary>The project's own asset events bump its UpdatedAt as well as writing the asset: the project page lists what changed.</summary>
    private void TouchProject(EventContext ctx, string tenant, string eventName, DateTime at, string? assetId)
    {
        if (!_dataReader.TryGet(ctx.CorrelationId, tenant, out var project) || project.DocType != DocTypes.Project) return;
        project.UpdatedAt = at; project.Applies = at;
        Indexer.Index(project, tenant);
        TellProject(project, eventName, at, assetId);
    }

    // ── Production ────────────────────────────────────────────────────────────

    /// <summary>One video inside a project: its own document, the project's UpdatedAt bumped (the project page lists its productions).</summary>
    private void HandleProductionStartedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<ProductionStartedV1>();
        var tenant = ctx.TenantId ?? e.TenantId.ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(tenant)) { Logger.LogError("ProductionStartedV1 {Id} carries no tenant", ctx.CorrelationId); return; }
        var doc = new PlatformDoc
        {
            Id = ctx.CorrelationId, DocType = DocTypes.Production, CorrelationId = ctx.CorrelationId, TenantId = tenant, Applies = e.StartedAt,
            ProjectId = e.ProjectId, Name = e.Name, Purpose = string.IsNullOrWhiteSpace(e.Purpose) ? "other" : e.Purpose, Preset = "clean",
            Status = "draft", StartedAt = e.StartedAt, UpdatedAt = e.StartedAt,
            BasedOn = string.IsNullOrWhiteSpace(e.BasedOn) ? null : e.BasedOn,
            // What the video varies (2026-09-18): flat, filtered on by list-productions. The composition a variant starts with
            // arrives as the ordinary composition events, re-raised by the Composer, and folds below like any other.
            Language = string.IsNullOrWhiteSpace(e.Language) ? null : e.Language, Audience = string.IsNullOrWhiteSpace(e.Audience) ? null : e.Audience, Client = string.IsNullOrWhiteSpace(e.Client) ? null : e.Client
        };
        Indexer.Index(doc, tenant);
        TellProduction(doc, nameof(ProductionStartedV1), e.StartedAt);
        TouchProject(ctx with { CorrelationId = e.ProjectId }, tenant, nameof(ProductionStartedV1), e.StartedAt, null);
        Logger.LogDebug("{Event} '{Id}' (index: '{Index}')", nameof(ProductionStartedV1), doc.Id, Indexer.IndexName);
    }

    /// <summary>
    /// One video closes: the production reads archived, its renders (the assets made FOR it) are dated for expiry like an archived
    /// project's library (only ever brought forward), the project hears of it. The project and its other productions are untouched.
    /// </summary>
    private void HandleProductionArchivedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<ProductionArchivedV1>();
        if (!Load(ctx.CorrelationId, tenant, DocTypes.Production, nameof(ProductionArchivedV1), out var production)) return;
        CloseProduction(production, tenant, e.ArchivedAt, nameof(ProductionArchivedV1), ctx);
    }

    /// <summary>
    /// The project renamed. The video it carried BEFORE productions existed takes the project's name (that is where the
    /// derived document got it), so it is renamed with it; the project's real productions have names of their own and keep them.
    /// </summary>
    private void HandleProjectRenamedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<ProjectRenamedV1>();
        if (!Load(ctx.CorrelationId, tenant, DocTypes.Project, nameof(ProjectRenamedV1), out var project)) return;
        project.Name = e.Name; project.UpdatedAt = e.RenamedAt; project.Applies = e.RenamedAt;
        Indexer.Index(project, tenant);
        TellProject(project, nameof(ProjectRenamedV1), e.RenamedAt, null);
        // Only one that already exists: renaming a project must not conjure a video the project never had.
        if (!_dataReader.TryGet(LegacyProductionId(project.Id), tenant, out var video) || video.DocType != DocTypes.Production) return;
        video.Name = e.Name; video.UpdatedAt = e.RenamedAt; video.Applies = e.RenamedAt;
        Indexer.Index(video, tenant);
        TellProduction(video, nameof(ProjectRenamedV1), e.RenamedAt);
    }

    /// <summary>The project's own video (before productions) closed: the same closing, on the legacy Production document the project stands behind.</summary>
    private void HandleLegacyVideoArchivedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<LegacyVideoArchivedV1>();
        // The fact is the project's; a correlation that names the derived production instead (an early stamp) resolves to its project.
        var projectId = _dataReader.TryGet(ctx.CorrelationId, tenant, out var named) && named.DocType == DocTypes.Production && named.CorrelationId is { Length: > 0 } owner ? owner : ctx.CorrelationId;
        if (!Load(projectId, tenant, DocTypes.Project, nameof(LegacyVideoArchivedV1), out var project)) return;
        var video = LegacyProduction(project, tenant, e.ArchivedAt, out _);
        CloseProduction(video, tenant, e.ArchivedAt, nameof(LegacyVideoArchivedV1), ctx);
    }

    /// <summary>
    /// A brief lands WHOLE on its production (V1, and V2 with the target length). Its decisions oldest first, because that is what
    /// the wire promises (get-production: "the steering decisions, oldest first"). Nothing upstream sorts: Briefs.Normalise keeps
    /// whatever order the agent sent, and on 2026-09-17 a real brief of 20 decisions arrived with its last three out of order.
    /// OrderBy is stable, so two decisions taken in the same instant keep the order the agent gave them.
    /// </summary>
    private static void FoldBrief(PlatformDoc doc, string request, string summary, IEnumerable<BriefDecisionV1> decisions, int? targetSeconds, DateTime recordedAt)
    {
        doc.BriefJson = Flat.Json(new BriefFacts
        {
            Request = request, Summary = summary, RecordedAt = recordedAt, TargetSeconds = targetSeconds,
            Decisions = decisions.OrderBy(x => x.At).Select(x => new BriefDecisionEntry { At = x.At, Text = x.Text }).ToList()
        });
        doc.UpdatedAt = recordedAt;
    }

    private void CloseProduction(PlatformDoc production, string tenant, DateTime archivedAt, string eventName, EventContext ctx)
    {
        production.Status = "archived"; production.ArchivedAt = archivedAt; production.UpdatedAt = archivedAt; production.Applies = archivedAt;
        Indexer.Index(production, tenant);
        TellProduction(production, eventName, archivedAt);
        var expires = archivedAt.Add(ArchivedAssetRetention);
        var renders = production.ProjectId is { Length: > 0 } projectId
            ? _dataReader.GetAssetsByProject(projectId, tenant).Where(a => string.Equals(a.ProductionId, production.Id, StringComparison.OrdinalIgnoreCase) && a.PurgedAt is null).ToList()
            : [];
        foreach (var asset in renders) { asset.ExpiresAt = asset.ExpiresAt is { } x && x < expires ? x : expires; asset.Applies = archivedAt; }
        if (renders.Count > 0) Indexer.IndexMany(renders, tenant);
        foreach (var asset in renders) TellAsset(asset, tenant, eventName, archivedAt);
        if (production.ProjectId is { Length: > 0 } project) TouchProject(ctx with { CorrelationId = project }, tenant, eventName, archivedAt, null);
    }

    /// <summary>
    /// A composition element lands on the PRODUCTION it names; a production's project hears of it too. Before productions (2026-09-09)
    /// the same facts were aimed at the project itself (one project was one video): they land on THE VIDEO BEFORE PRODUCTIONS, a
    /// production document made for the project on the first such fact (<see cref="LegacyProductionId"/>), so old streams read like new
    /// ones and no reader knows the difference (owner, 2026-09-10: "do the projector fold").
    /// </summary>
    /// <summary>
    /// The card that opens the cut, in the list the render reads: the one at the start is replaced (or taken out), every
    /// other placement stays where it is, and the start plays first. A production composed before placements has no list
    /// at all and keeps none - its intro is read from introAssetId, as it always was.
    /// </summary>
    private static void StartCard(PlatformDoc doc, string? assetId)
    {
        var held = Flat.Parse<List<PlacedCardEntry>>(doc.PlacementsJson);
        if (held is null) return;
        var cards = held.Where(c => c.At != "start").ToList();
        if (assetId is not null) cards.Insert(0, new PlacedCardEntry { AssetId = assetId, At = "start" });
        doc.PlacementsJson = cards.Count == 0 ? null : Flat.Json(cards);
    }

    private void FoldComposition<TEvent>(JsonElement data, JsonElement metadata, Action<PlatformDoc, TEvent> apply, Action<PlatformDoc, string>? then = null)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        if (!_dataReader.TryGet(ctx.CorrelationId, tenant, out var found) || found.DocType is not (DocTypes.Production or DocTypes.Project))
        {
            Logger.LogError("{Event} for a Production never started: {Id} (tenant {Tenant})", typeof(TEvent).Name, ctx.CorrelationId, tenant);
            return;
        }
        var doc = found.DocType == DocTypes.Project ? LegacyProduction(found, tenant, ctx.Applies, out _) : found;
        apply(doc, data.ToEvent<TEvent>());
        // The composition moved. If this video already has a render, that render is now a cut of something else —
        // say so, rather than leaving an agent to compare timestamps nobody told it to compare.
        doc.Revision = (doc.Revision ?? 0) + 1;
        if (doc.Status == "rendered") doc.RendersStale = true;
        doc.Applies = doc.UpdatedAt ?? ctx.Applies;
        Indexer.Index(doc, tenant);
        TellProduction(doc, typeof(TEvent).Name, doc.Applies);
        if (doc.ProjectId is { Length: > 0 } project) TouchProject(ctx with { CorrelationId = project }, tenant, typeof(TEvent).Name, doc.Applies, null);
        then?.Invoke(doc, tenant);
    }

    /// <summary>
    /// The script a production chose remembers it (2026-09-25), so a revised scene finds every production whose cut it changes.
    /// Nothing a page shows moved, so nothing is pushed: the production itself was just told.
    /// </summary>
    private void ChosenBy(PlatformDoc production, string tenant)
    {
        if (production.ScriptId is not { Length: > 0 } scriptId) return;
        if (!_dataReader.TryGet(scriptId.Trim().ToLowerInvariant(), tenant, out var script) || script.DocType != DocTypes.Script) return;
        var chosenBy = Flat.Parse<List<string>>(script.ChosenByJson) ?? [];
        if (chosenBy.Contains(production.Id, StringComparer.OrdinalIgnoreCase)) return;
        chosenBy.Add(production.Id);
        script.ChosenByJson = Flat.Json(chosenBy);
        Indexer.Index(script, tenant);
    }

    /// <summary>
    /// A revised scene changes the cut of every production that chose the script (2026-09-25, a customer's report): its words are
    /// what the render draws and what the subtitle track says. Each open production that still has the script moves its revision
    /// on and, when it has a render, reads stale. Until then revise-scene touched only the script, and a video rewritten under
    /// its render said the render was a cut of it.
    /// </summary>
    private void ReviseProductionsOf(PlatformDoc script, string tenant)
    {
        var at = script.UpdatedAt ?? script.Applies;
        foreach (var id in Flat.Parse<List<string>>(script.ChosenByJson) ?? [])
        {
            if (!_dataReader.TryGet(id, tenant, out var production) || production.DocType != DocTypes.Production) continue;
            if (!string.Equals(production.ScriptId, script.Id, StringComparison.OrdinalIgnoreCase) || production.Status == "archived") continue;
            production.Revision = (production.Revision ?? 0) + 1;
            if (production.Status == "rendered") production.RendersStale = true;
            production.UpdatedAt = at; production.Applies = at;
            Indexer.Index(production, tenant);
            TellProduction(production, nameof(SceneRevisedV1), at);
        }
    }

    /// <summary>
    /// The production a project made before productions existed stands for: its one video. Keyed by a UUID derived from the project id
    /// (a document id is unique in the tenant index, so it cannot BE the project id), named and dated like the project, its purpose the
    /// purpose start-project carried then. Made on first use; the same document ever after.
    /// </summary>
    private PlatformDoc LegacyProduction(PlatformDoc project, string tenant, DateTime at, out bool created)
    {
        var id = LegacyProductionId(project.Id);
        created = false;
        if (_dataReader.TryGet(id, tenant, out var existing) && existing.DocType == DocTypes.Production) return existing;
        created = true;
        return new PlatformDoc
        {
            Id = id, DocType = DocTypes.Production, CorrelationId = project.Id, TenantId = tenant, Applies = at,
            ProjectId = project.Id, Name = project.Name, Purpose = string.IsNullOrWhiteSpace(project.Purpose) ? "other" : project.Purpose, Preset = "clean",
            Status = "draft", StartedAt = project.StartedAt, UpdatedAt = at
        };
    }

    /// <summary>A stable UUID (v5-shaped) for "the video before productions" of a project: the same input, the same id, on every replay.</summary>
    public static string LegacyProductionId(string projectId)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("synion:legacy-production:" + projectId.Trim().ToLowerInvariant()));
        var b = hash[..16];
        b[6] = (byte)((b[6] & 0x0f) | 0x50); // version 5
        b[8] = (byte)((b[8] & 0x3f) | 0x80); // RFC 4122 variant
        var hex = Convert.ToHexString(b).ToLowerInvariant();
        return $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..]}";
    }

    // ── Asset: uploads and imports (Composing) ────────────────────────────────

    private void HandleUploadRequestedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<UploadRequestedV1>();
        PutAsset(new PlatformDoc
        {
            Id = e.AssetId, CorrelationId = ctx.CorrelationId, TenantId = tenant, ProjectId = ctx.CorrelationId, Kind = e.Kind, Source = "upload", Status = "pending", ContentType = e.ContentType,
            Bytes = e.Bytes, StorageKey = e.StorageKey, UploadUrl = e.UploadUrl, UploadUrlExpiresAt = e.UploadUrlExpiresAt, CreatedAt = e.RequestedAt,
            // A render brought in as-is (adopt-render, 2026-09-16) names the production it IS; every other upload has none.
            ProductionId = string.IsNullOrWhiteSpace(e.ProductionId) ? null : e.ProductionId,
            // A file (2026-09-16) carries the name the chooser shows and the download is saved under; every other kind is named by the studio.
            FileName = string.IsNullOrWhiteSpace(e.FileName) ? null : e.FileName,
            // A subtitle track brought in for a render (attach-captions, 2026-09-18) names the render it belongs to, the way a
            // transcript names its source: Derived, so the purge of the render takes it and the backstop dates it.
            SourceAssetId = string.IsNullOrWhiteSpace(e.ForAssetId) ? null : e.ForAssetId.Trim().ToLowerInvariant(),
            // A recording brought in with its own recorder's steps (2026-09-18) shows them while pending, as a walkthrough shows its script.
            StepsJson = ImportedSteps(e.Steps)
        }, tenant, nameof(UploadRequestedV1), e.RequestedAt);
        TouchProject(ctx, tenant, nameof(UploadRequestedV1), e.RequestedAt, e.AssetId);
    }

    /// <summary>
    /// The same pending upload declared again (2026-09-22): the agent's way back after a lapsed URL or a PUT the store refused.
    /// The record is the SAME asset — a fresh URL and expiry, the type and size as re-declared, the old rejection wiped (it spoke
    /// of the old declaration). Nothing else moves: not the kind, not the key, not the production, not createdAt.
    /// </summary>
    private void HandleUploadUrlRenewedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<UploadUrlRenewedV1>();
        if (!LoadAsset(e.AssetId, tenant, nameof(UploadUrlRenewedV1), out var doc)) return;
        if (doc.Status != "pending") return;   // only a pending upload has a URL to renew; a later fact already stands
        doc.UploadUrl = e.UploadUrl; doc.UploadUrlExpiresAt = e.UploadUrlExpiresAt; doc.ContentType = e.ContentType; doc.Bytes = e.Bytes; doc.LastError = null; doc.UpdatedAt = e.RenewedAt;
        PutAsset(doc, tenant, nameof(UploadUrlRenewedV1), e.RenewedAt);
        TouchProject(ctx, tenant, nameof(UploadUrlRenewedV1), e.RenewedAt, e.AssetId);
    }

    private void HandleAssetUploadedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<AssetUploadedV1>();
        if (!LoadAsset(e.AssetId, tenant, nameof(AssetUploadedV1), out var doc)) return;
        doc.Status = "ready"; doc.ContentType = e.ContentType; doc.Bytes = e.Bytes; doc.ReadyAt = e.ReadyAt; doc.UploadUrl = null; doc.UploadUrlExpiresAt = null; doc.LastError = null;
        Measure(doc, e.DurationMs, e.Width, e.Height, e.HasAudio);
        // The steps that FIT the measured length replace the declared list (2026-09-18); the count dropped is said, so the caller learns it without a refusal.
        if (e.Steps is not null) { doc.StepsJson = ImportedSteps(e.Steps); doc.StepsDropped = e.StepsDropped > 0 ? e.StepsDropped : null; }
        PutAsset(doc, tenant, nameof(AssetUploadedV1), e.ReadyAt);
        TouchProject(ctx, tenant, nameof(AssetUploadedV1), e.ReadyAt, e.AssetId);
        // A brought-in render (adopt-render) is a finished video of its production the moment the bytes match: the same two
        // folds a Renderer-made cut gets — the earlier cut is dated for expiry, the production reads rendered. Its length
        // and frame are what the Composer measured off the bytes (2026-09-18); its captions stay unknown.
        if (doc.Kind == "render" && !string.IsNullOrWhiteSpace(doc.ProductionId))
        {
            SupersedeEarlierRenders(doc, tenant, e.ReadyAt);
            MarkProductionRendered(doc, tenant, e.ReadyAt, nameof(AssetUploadedV1));
        }
        // A subtitle track brought in for a render (attach-captions, 2026-09-18) lands under the render's own .srt key, so
        // the render now HAS captions exactly as a scripted cut has: captionsUrl, the YouTube track and the words pass
        // all read captionsBytes on the render and never learn who wrote the file. The production page hears it.
        if (doc.Kind == "captions" && !string.IsNullOrWhiteSpace(doc.SourceAssetId) && LoadAsset(doc.SourceAssetId, tenant, nameof(AssetUploadedV1), out var render))
        {
            render.CaptionsBytes = e.Bytes;
            PutAsset(render, tenant, nameof(AssetUploadedV1), e.ReadyAt);
            if (!string.IsNullOrWhiteSpace(render.ProductionId) && _dataReader.TryGet(render.ProductionId, tenant, out var production) && production.DocType == DocTypes.Production)
                TellProduction(production, nameof(AssetUploadedV1), e.ReadyAt, render.Id);
        }
    }

    /// <summary>
    /// What an asset is to the people who use it (describe-asset, 2026-09-18): the event carries the
    /// WHOLE description, so this replaces. `tags` is the one list kept as a real array rather than `*Json` — it is
    /// FILTERED on (`list-assets?tag=`), and a term query needs a keyword, not a string of JSON. The asset can be of any
    /// kind and made by any component; a description of an asset the store has not seen yet is dropped and logged like
    /// any other fold on a missing document.
    /// </summary>
    private void HandleAssetDescribedV1(JsonElement data, JsonElement metadata)
    {
        var e = data.ToEvent<AssetDescribedV1>();
        Describe(metadata, new AssetDescribedV2 { AssetId = e.AssetId, Name = e.Name, Tags = e.Tags, Language = e.Language, Audience = e.Audience, Key = e.Key, DescribedAt = e.DescribedAt }, nameof(AssetDescribedV1));
    }

    /// <summary>V1 with a description in the person's words (2026-10-16): replaced whole like the rest; a V1 carries none.</summary>
    private void HandleAssetDescribedV2(JsonElement data, JsonElement metadata) => Describe(metadata, data.ToEvent<AssetDescribedV2>(), nameof(AssetDescribedV2));

    private void Describe(JsonElement metadata, AssetDescribedV2 e, string eventName)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var assetId = e.AssetId.Trim().ToLowerInvariant();
        if (!LoadAsset(assetId, tenant, eventName, out var doc)) return;
        doc.Name = e.Name; doc.Description = e.Description; doc.Tags = e.Tags.Count > 0 ? e.Tags.ToArray() : null; doc.Language = e.Language; doc.Audience = e.Audience; doc.ModuleKey = e.Key;
        PutAsset(doc, tenant, eventName, e.DescribedAt);
        TouchProject(ctx, tenant, eventName, e.DescribedAt, assetId);
    }

    private void HandleUploadRejectedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<UploadRejectedV1>();
        if (!LoadAsset(e.AssetId, tenant, nameof(UploadRejectedV1), out var doc)) return;
        doc.LastError = e.Reason;
        PutAsset(doc, tenant, nameof(UploadRejectedV1), e.RejectedAt);
        TouchProject(ctx, tenant, nameof(UploadRejectedV1), e.RejectedAt, e.AssetId);
    }

    private void HandleAssetImportedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<AssetImportedV1>();
        var doc = new PlatformDoc
        {
            Id = e.AssetId, CorrelationId = ctx.CorrelationId, TenantId = tenant, ProjectId = ctx.CorrelationId, Kind = e.Kind, Source = "import", Status = "ready", ContentType = e.ContentType,
            Bytes = e.Bytes, StorageKey = e.StorageKey, SourceUrl = e.SourceUrl, CreatedAt = e.ReadyAt, ReadyAt = e.ReadyAt,
            StepsJson = ImportedSteps(e.Steps), StepsDropped = e.StepsDropped > 0 ? e.StepsDropped : null
        };
        Measure(doc, e.DurationMs, e.Width, e.Height, e.HasAudio);
        PutAsset(doc, tenant, nameof(AssetImportedV1), e.ReadyAt);
        TouchProject(ctx, tenant, nameof(AssetImportedV1), e.ReadyAt, e.AssetId);
    }

    /// <summary>
    /// The measurements an upload's or import's event carries (2026-09-18): the Composer's prober read them off the stored
    /// bytes. Each is written only when the event says it, so an older event, a file or a header the prober could not read
    /// leaves what the document had — null, which every reader already takes as "unmeasured".
    /// </summary>
    /// <summary>An uploaded recording's own steps (2026-09-18) as the same <see cref="StepEntry"/> a Synion recording's marks fold to — moment, box, page — with no frame, because Synion kept none. Null when none.</summary>
    private static string? ImportedSteps(List<ImportedStep>? steps) => steps is not { Count: > 0 } ? null
        : Flat.Json(steps.OrderBy(s => s.Index).Select(s => new StepEntry
        {
            Index = s.Index, Kind = s.Kind, AtMs = s.AtMs, Text = s.Text, Label = s.Label, Url = s.Url, PageTitle = s.PageTitle, PageUrl = s.PageUrl,
            Box = s.Box is { } b ? new StepBoxEntry { X = b.X, Y = b.Y, Width = b.Width, Height = b.Height } : null
        }).ToList());

    private static void Measure(PlatformDoc doc, int? durationMs, int? width, int? height, bool? hasAudio)
    {
        if (durationMs is { } ms) doc.DurationSeconds = (int)Math.Round(ms / 1000.0);
        if (width is { } w) doc.Width = w;
        if (height is { } h) doc.Height = h;
        if (hasAudio is { } a) doc.HasAudio = a;
    }

    private void HandleImportFailedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<ImportFailedV1>();
        PutAsset(new PlatformDoc
        {
            Id = e.AssetId, CorrelationId = ctx.CorrelationId, TenantId = tenant, ProjectId = ctx.CorrelationId, Kind = e.Kind, Source = "import", Status = "failed", SourceUrl = e.SourceUrl,
            LastError = e.Reason, CreatedAt = e.FailedAt
        }, tenant, nameof(ImportFailedV1), e.FailedAt);
        TouchProject(ctx, tenant, nameof(ImportFailedV1), e.FailedAt, e.AssetId);
    }

    // ── Asset: captures and frames (Capturing) ────────────────────────────────

    private void HandleWalkthroughRequestedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<WalkthroughRequestedV1>();
        RequestCapture(ctx, tenant, e.AssetId, e.ProjectId, null, e.StorageKey, e.StartUrl, e.Width, e.Height, e.Steps, e.RequestedAt, nameof(WalkthroughRequestedV1));
    }

    private void HandleWalkthroughRequestedV2(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<WalkthroughRequestedV2>();
        RequestCapture(ctx, tenant, e.AssetId, e.ProjectId, e.ProductionId, e.StorageKey, e.StartUrl, e.Width, e.Height, e.Steps, e.RequestedAt, nameof(WalkthroughRequestedV2));
    }

    private void RequestCapture(EventContext ctx, string tenant, string assetId, string projectId, string? productionId, string storageKey, string startUrl, int width, int height,
        List<WalkthroughStep> steps, DateTime requestedAt, string eventName) =>
        PutAsset(new PlatformDoc
        {
            Id = assetId, CorrelationId = ctx.CorrelationId, TenantId = tenant, ProjectId = projectId, ForProductionId = productionId, Kind = "capture", Source = "capturer", Status = "pending",
            StorageKey = storageKey, SourceUrl = startUrl, Width = width, Height = height, StepsJson = AskedSteps(steps), CreatedAt = requestedAt,
            // Waited for like every command (Synion.Docs#83, slice C): estimated from the recordings before it of about as many steps.
            HandlingJson = Flat.Json(BeginHandling(RecordWalkthrough, Capturer, eventName, requestedAt, steps.Count))
        }, tenant, eventName, requestedAt);

    private const string RecordWalkthrough = "record-walkthrough", RehearseWalkthrough = "rehearse-walkthrough", Capturer = "capturer";

    /// <summary>The steps a walk has, the size its runs are compared by.</summary>
    private static int StepCount(PlatformDoc doc) => Flat.Parse<List<StepEntry>>(doc.StepsJson)?.Count ?? 0;

    /// <summary>The script as asked, before any step ran: what a pending recording, and a pending rehearsal, shows.</summary>
    private static string AskedSteps(List<WalkthroughStep> steps) =>
        Flat.Json(steps.Select(s => new StepEntry { Index = s.Index, Kind = s.Kind, Text = s.Text, Label = s.Label, Url = s.Url, FileAssetId = string.IsNullOrWhiteSpace(s.FileAssetId) ? null : s.FileAssetId }).ToList());

    /// <summary>The capture is ready with a mark per step, and every frame the recorder kept becomes an image asset of the project.</summary>
    private void HandleWalkthroughRecordedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<WalkthroughRecordedV1>();
        RecordCapture(ctx, tenant, e.AssetId, e.ContentType, e.Bytes, e.DurationMs, e.Marks, e.RecordedAt, nameof(WalkthroughRecordedV1));
    }

    private void HandleWalkthroughRecordedV2(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<WalkthroughRecordedV2>();
        RecordCapture(ctx, tenant, e.AssetId, e.ContentType, e.Bytes, e.DurationMs, e.Marks, e.RecordedAt, nameof(WalkthroughRecordedV2));
    }

    private void RecordCapture(EventContext ctx, string tenant, string assetId, string contentType, long bytes, int durationMs, List<StepMark> marks, DateTime recordedAt, string eventName)
    {
        if (!LoadAsset(assetId, tenant, eventName, out var doc)) return;
        ApplyMarks(doc, marks);
        doc.Status = "ready"; doc.ContentType = contentType; doc.Bytes = bytes; doc.DurationSeconds = (int)Math.Round(durationMs / 1000.0);
        doc.ReadyAt = recordedAt; doc.LastError = null;
        EndHandling(doc, Capturer, eventName, recordedAt, Handlings.Completed, StepCount(doc));
        PutAsset(doc, tenant, eventName, recordedAt);
        IndexFrames(marks, doc, ctx.CorrelationId, tenant, recordedAt);
    }

    /// <summary>
    /// The marks the recorder took, folded onto the steps: when each landed, where, and the frame kept after it. Shared by a
    /// finished recording and a FAILED one (2026-09-16) — a failure that keeps nothing leaves the agent guessing at the page
    /// that broke the script.
    /// </summary>
    private static void ApplyMarks(PlatformDoc doc, IEnumerable<StepMark> marks)
    {
        var steps = Flat.Parse<List<StepEntry>>(doc.StepsJson) ?? [];
        foreach (var mark in marks)
        {
            var step = steps.FirstOrDefault(s => s.Index == mark.Index);
            if (step is null) { step = new StepEntry { Index = mark.Index, Kind = mark.Kind }; steps.Add(step); }
            step.AtMs = mark.AtMs;
            step.Box = mark.Box is { } b ? new StepBoxEntry { X = b.X, Y = b.Y, Width = b.Width, Height = b.Height } : null;
            step.PageTitle = mark.PageTitle; step.PageUrl = mark.PageUrl; step.Headings = mark.Headings; step.Clickable = mark.Clickable; step.FrameAssetId = mark.FrameAssetId;
        }
        doc.StepsJson = Flat.Json(steps.OrderBy(s => s.Index).ToList());
    }

    /// <summary>
    /// Every frame the recorder kept becomes an image asset of the project — a failed run's frames too: its bytes are already in
    /// storage, only the fact was missing. A rehearsal's frames come through here as well (2026-10-04): the same asset, the same key.
    /// </summary>
    private void IndexFrames(IEnumerable<StepMark> marks, PlatformDoc capture, string correlationId, string tenant, DateTime at)
    {
        var frames = marks.Where(m => !string.IsNullOrWhiteSpace(m.FrameAssetId)).Select(m => new PlatformDoc
        {
            Id = m.FrameAssetId!, DocType = DocTypes.Asset, CorrelationId = correlationId, TenantId = tenant, Applies = at, ProjectId = capture.ProjectId, Kind = "image", Source = "capturer",
            Status = "ready", ContentType = FrameContentType, Bytes = m.FrameBytes, StorageKey = $"{tenant}/{capture.ProjectId}/image/{m.FrameAssetId!["asset://image/".Length..]}",
            SourceUrl = m.PageUrl, Width = capture.Width, Height = capture.Height, CreatedAt = at, ReadyAt = at
        }).ToList();
        if (frames.Count > 0) Indexer.IndexMany(frames, tenant);
    }

    private void HandleWalkthroughFailedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<WalkthroughFailedV1>();
        if (!LoadAsset(e.AssetId, tenant, nameof(WalkthroughFailedV1), out var doc)) return;
        doc.Status = "failed"; doc.LastError = WalkError(e.Reason, e.FailedStep);
        // …and everything the recorder DID see (2026-09-16): the steps that ran, with the frame kept after each, so the page
        // that broke the script can be looked at instead of guessed at.
        ApplyMarks(doc, e.Marks);
        EndHandling(doc, Capturer, nameof(WalkthroughFailedV1), e.FailedAt, Handlings.Failed, StepCount(doc));
        PutAsset(doc, tenant, nameof(WalkthroughFailedV1), e.FailedAt);
        IndexFrames(e.Marks, doc, ctx.CorrelationId, tenant, e.FailedAt);
    }

    /// <summary>The same reading the Capturer's aggregate gives the agent: the failing step named first, then the browser's reason.</summary>
    private static string WalkError(string reason, int? failedStep) => failedStep is { } step ? $"STEP_{step}: {reason}" : reason;

    // ── Asset: rehearsals (Rehearsing, 2026-10-04) ────────────────────────────

    /// <summary>
    /// A rehearsal is the recording's walk with NO video: the same steps on an asset of its own kind, pending. It has no file, so
    /// it never gets a storage key, a content type or bytes; what it keeps is its steps and, once walked, their marks and frames.
    /// </summary>
    private void HandleWalkthroughRehearsalRequestedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<WalkthroughRehearsalRequestedV1>();
        RequestRehearsal(ctx, tenant, e.AssetId, e.ProjectId, null, null, e.StartUrl, e.Width, e.Height, e.Steps, e.RequestedAt, nameof(WalkthroughRehearsalRequestedV1));
    }

    private void HandleWalkthroughRehearsalRequestedV2(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<WalkthroughRehearsalRequestedV2>();
        RequestRehearsal(ctx, tenant, e.AssetId, e.ProjectId, e.ProductionId, Flat.Json(e.Board), e.StartUrl, e.Width, e.Height, e.Steps, e.RequestedAt, nameof(WalkthroughRehearsalRequestedV2));
    }

    private void RequestRehearsal(EventContext ctx, string tenant, string assetId, string projectId, string? productionId, string? board, string startUrl, int width, int height,
        List<WalkthroughStep> steps, DateTime requestedAt, string eventName) =>
        PutAsset(new PlatformDoc
        {
            Id = assetId, CorrelationId = ctx.CorrelationId, TenantId = tenant, ProjectId = projectId, ForProductionId = productionId, BoardJson = board, Kind = "rehearsal", Source = "capturer",
            Status = "pending", SourceUrl = startUrl, Width = width, Height = height, StepsJson = AskedSteps(steps), CreatedAt = requestedAt,
            // Who asked (Sudio.Docs#51): production-pm draws a production's board from it on their behalf.
            SenderId = ctx.SenderId, SenderKind = ctx.SenderKind,
            HandlingJson = Flat.Json(BeginHandling(RehearseWalkthrough, Capturer, eventName, requestedAt, steps.Count))
        }, tenant, eventName, requestedAt);

    /// <summary>Every step walked: ready with a mark per step and how long the walk took, and each frame kept is an image asset of the project, exactly as a recording's are.</summary>
    private void HandleWalkthroughRehearsedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<WalkthroughRehearsedV1>();
        if (!LoadAsset(e.AssetId, tenant, nameof(WalkthroughRehearsedV1), out var doc)) return;
        ApplyMarks(doc, e.Marks);
        doc.Status = "ready"; doc.DurationSeconds = (int)Math.Round(e.DurationMs / 1000.0); doc.ReadyAt = e.RehearsedAt; doc.LastError = null;
        EndHandling(doc, Capturer, nameof(WalkthroughRehearsedV1), e.RehearsedAt, Handlings.Completed, StepCount(doc));
        PutAsset(doc, tenant, nameof(WalkthroughRehearsedV1), e.RehearsedAt);
        IndexFrames(e.Marks, doc, ctx.CorrelationId, tenant, e.RehearsedAt);
    }

    /// <summary>The walk stopped at a step: failed in the words a failed recording reads, with the steps that ran and their frames, so the steps can be fixed and rehearsed again.</summary>
    private void HandleWalkthroughRehearsalFailedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<WalkthroughRehearsalFailedV1>();
        if (!LoadAsset(e.AssetId, tenant, nameof(WalkthroughRehearsalFailedV1), out var doc)) return;
        doc.Status = "failed"; doc.LastError = WalkError(e.Reason, e.FailedStep);
        ApplyMarks(doc, e.Marks);
        EndHandling(doc, Capturer, nameof(WalkthroughRehearsalFailedV1), e.FailedAt, Handlings.Failed, StepCount(doc));
        PutAsset(doc, tenant, nameof(WalkthroughRehearsalFailedV1), e.FailedAt);
        IndexFrames(e.Marks, doc, ctx.CorrelationId, tenant, e.FailedAt);
    }

    // ── Asset: intro cards (Designing) ────────────────────────────────────────

    private void HandleCardRequestedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<CardRequestedV1>();
        PutAsset(new PlatformDoc
        {
            Id = e.AssetId, CorrelationId = ctx.CorrelationId, TenantId = tenant, ProjectId = e.ProjectId, Kind = "clip", Source = "designer", Status = "pending", StorageKey = e.StorageKey,
            // Waited for like every command (Synion.Docs#83, slice C): estimated from the cards designed before it.
            HandlingJson = Flat.Json(BeginHandling(DesignCard, Designer, nameof(CardRequestedV1), e.RequestedAt, 0)),
            Look = e.Look, Name = e.Title, Width = e.Width, Height = e.Height, CreatedAt = e.RequestedAt,
            // The recipe travels with the card: what it was set in, and in what words (2026-09-11).
            CardJson = Flat.Json(new CardFacts
            {
                Look = e.Look, Title = e.Title,
                Subtitle = string.IsNullOrWhiteSpace(e.Subtitle) ? null : e.Subtitle,
                Kicker = string.IsNullOrWhiteSpace(e.Kicker) ? null : e.Kicker,
                Brand = string.IsNullOrWhiteSpace(e.Brand) ? null : e.Brand,
                Accent = e.Accent, LogoAssetId = e.LogoAssetId,
                // Only what was overridden: a card that adjusted nothing carries no options block at all, so the
                // recipe reads as "this look, these words" and BasedOn copies exactly what was chosen.
                Options = e.LogoPosition is null && e.LogoScale is null && e.TextAlign is null && e.TextScale is null && e.DurationSeconds is null
                    ? null
                    : new CardOptionFacts { LogoPosition = e.LogoPosition, LogoScale = e.LogoScale, TextAlign = e.TextAlign, TextScale = e.TextScale, DurationSeconds = e.DurationSeconds }
            })
        }, tenant, nameof(CardRequestedV1), e.RequestedAt);
        TouchProject(ctx with { CorrelationId = e.ProjectId }, tenant, nameof(CardRequestedV1), e.RequestedAt, e.AssetId);
    }

    private void HandleCardDesignedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<CardDesignedV1>();
        if (!LoadAsset(e.AssetId, tenant, nameof(CardDesignedV1), out var doc)) return;
        doc.Status = "ready"; doc.ContentType = e.ContentType; doc.Bytes = e.Bytes; doc.DurationSeconds = (int)Math.Round(e.DurationMs / 1000.0); doc.ReadyAt = e.DesignedAt; doc.LastError = null;
        EndHandling(doc, Designer, nameof(CardDesignedV1), e.DesignedAt, Handlings.Completed, 0);
        PutAsset(doc, tenant, nameof(CardDesignedV1), e.DesignedAt);
        if (doc.ProjectId is { } project) TouchProject(ctx with { CorrelationId = project }, tenant, nameof(CardDesignedV1), e.DesignedAt, e.AssetId);
    }

    // ── Look: a design system of the platform's own (Styling, 2026-09-12) ────

    private const string DesignCard = "design-card", DesignLook = "design-look", Designer = "designer";

    private void HandleLookRequestedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<LookRequestedV1>();
        PutLook(new PlatformDoc
        {
            Id = ctx.CorrelationId, CorrelationId = ctx.CorrelationId, TenantId = tenant, ProjectId = e.ProjectId,
            Name = e.Name, Status = "pending", StorageKey = e.StorageKey, Accent = e.Accent, CreatedAt = e.RequestedAt,
            LookJson = Flat.Json(new LookFacts { Brief = e.Brief, Accent = e.Accent, BasedOn = e.BasedOn, PreviewKey = e.PreviewKey }),
            HandlingJson = Flat.Json(BeginHandling(DesignLook, Designer, nameof(LookRequestedV1), e.RequestedAt, 0))
        }, tenant, nameof(LookRequestedV1), e.RequestedAt);
        TouchProject(ctx with { CorrelationId = e.ProjectId }, tenant, nameof(LookRequestedV1), e.RequestedAt, null);
    }

    private void HandleLookDesignedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<LookDesignedV1>();
        if (!Load(ctx.CorrelationId, tenant, DocTypes.Look, nameof(LookDesignedV1), out var doc)) return;
        // The whole of what the look IS travels in one flat field; the writer's two lines join the brief it answered.
        var facts = Flat.Parse<LookFacts>(doc.LookJson) ?? new LookFacts();
        facts.Headline = e.Headline; facts.Own = e.Own; facts.Model = e.Model;
        doc.LookJson = Flat.Json(facts);
        doc.Status = "ready"; doc.Bytes = e.Bytes; doc.ReadyAt = e.DesignedAt; doc.LastError = null;
        EndHandling(doc, Designer, nameof(LookDesignedV1), e.DesignedAt, Handlings.Completed, 0);
        PutLook(doc, tenant, nameof(LookDesignedV1), e.DesignedAt);
        if (doc.ProjectId is { } project) TouchProject(ctx with { CorrelationId = project }, tenant, nameof(LookDesignedV1), e.DesignedAt, null);
    }

    private void HandleLookDesignFailedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<LookDesignFailedV1>();
        if (!Load(ctx.CorrelationId, tenant, DocTypes.Look, nameof(LookDesignFailedV1), out var doc)) return;
        doc.Status = "failed"; doc.LastError = e.Reason;
        EndHandling(doc, Designer, nameof(LookDesignFailedV1), e.FailedAt, Handlings.Failed, 0);
        PutLook(doc, tenant, nameof(LookDesignFailedV1), e.FailedAt);
        if (doc.ProjectId is { } project) TouchProject(ctx with { CorrelationId = project }, tenant, nameof(LookDesignFailedV1), e.FailedAt, null);
    }

    private void HandleCardDesignFailedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<CardDesignFailedV1>();
        if (!LoadAsset(e.AssetId, tenant, nameof(CardDesignFailedV1), out var doc)) return;
        doc.Status = "failed"; doc.LastError = e.Reason;
        EndHandling(doc, Designer, nameof(CardDesignFailedV1), e.FailedAt, Handlings.Failed, 0);
        PutAsset(doc, tenant, nameof(CardDesignFailedV1), e.FailedAt);
        if (doc.ProjectId is { } project) TouchProject(ctx with { CorrelationId = project }, tenant, nameof(CardDesignFailedV1), e.FailedAt, e.AssetId);
    }

    // ── Asset: narrations (Narrating) ─────────────────────────────────────────

    private void HandleNarrationRequestedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<NarrationRequestedV1>();
        var docs = e.Scenes.Select(s =>
        {
            // The voice EACH SCENE speaks with (2026-10-07, Synion.Docs#10), as the Generator resolves it: the scene's own voice and profile,
            // else the take's. Until then every scene showed the take's, so one voiced by the account's default or by its own profile said the
            // wrong voice and the wrong provider.
            var profile = s.Profile ?? e.Profile;
            return new PlatformDoc
            {
                Id = s.AssetId.Trim().ToLowerInvariant(), DocType = DocTypes.Asset, CorrelationId = ctx.CorrelationId, TenantId = tenant, Applies = e.RequestedAt, ProjectId = e.ProjectId,
                Kind = "narration", Source = "generator", Status = "pending", StorageKey = s.StorageKey,
                // Who, which voice, which model, so the asset says what made it. Until the scene lands, the provider stands to be asked for
                // every character (2026-09-22): a copy sets CharactersBilled to 0 when it arrives.
                NarrationJson = Flat.Json(new NarrationFacts { NarrationId = ctx.CorrelationId, ScriptId = e.ScriptId, SceneIndex = s.Index, Voice = s.Voice ?? e.Voice, Language = e.Language, Text = s.Text, Characters = s.Text.Length,
                    Provider = profile?.Provider, Profile = profile?.ProfileKey, VoiceId = profile?.VoiceId, Model = profile?.ModelId, AudioHash = s.AudioHash, CharactersBilled = s.Text.Length }),
                Characters = s.Text.Length, CharactersBilled = s.Text.Length, AudioHash = s.AudioHash, NarrationId = ctx.CorrelationId, ScriptId = e.ScriptId, CreatedAt = e.RequestedAt
            };
        }).ToList();
        if (docs.Count > 0) Indexer.IndexMany(docs, tenant);
        foreach (var d in docs) TellAsset(d, tenant, nameof(NarrationRequestedV1), e.RequestedAt);
        BeginTake(e, tenant, ctx.CorrelationId);
    }

    private const string NarrateScript = "narrate-script", Narrator = "generator";

    /// <summary>
    /// A voice take is waited for like every command (2026-10-15, Sudio.Docs#115): its handling lives on the SCRIPT it voices, apart from
    /// the writer's, begun by the request and ended when the last planned scene has ended. Estimated from the takes before it of about as
    /// many hundred characters, by the providers that speak them.
    /// </summary>
    private void BeginTake(NarrationRequestedV1 e, string tenant, string narrationId)
    {
        if (e.Scenes.Count == 0 || string.IsNullOrWhiteSpace(e.ScriptId) || !Load(e.ScriptId.Trim().ToLowerInvariant(), tenant, DocTypes.Script, nameof(NarrationRequestedV1), out var script)) return;
        var size = Hundreds(e.Scenes.Sum(s => s.Text.Length));
        var handling = BeginHandling(NarrateScript, Narrator, nameof(NarrationRequestedV1), e.RequestedAt, size, TakeShape(e));
        handling.Planned = e.Scenes.Count; handling.Size = size;
        script.TakeId = narrationId; script.TakeHandlingJson = Flat.Json(handling);
        Indexer.Index(script, tenant);
        TellScript(script, nameof(NarrationRequestedV1), e.RequestedAt);
    }

    /// <summary>A scene of a take ended (spoken, copied or failed): a step of the take, and the take's end when it was the last planned scene.</summary>
    private void TakeStep(PlatformDoc scene, string tenant, string eventName, DateTime at)
    {
        if (Flat.Parse<NarrationFacts>(scene.NarrationJson) is not { ScriptId: { Length: > 0 } scriptId, NarrationId: { Length: > 0 } take } facts) return;
        if (!_dataReader.TryGet(scriptId.Trim().ToLowerInvariant(), tenant, out var script) || script.DocType != DocTypes.Script || !string.Equals(script.TakeId, take, StringComparison.Ordinal)) return;
        if (Flat.Parse<HandlingFacts>(script.TakeHandlingJson) is not { Status: Handlings.Running } h) return;
        // Scenes land in any order: a step is keyed by how many have landed, so a run is compared at "the second scene landed".
        var landed = h.Steps.Where(s => s.Index is not null).Select(s => s.Index).Distinct().Count();
        if (!Handlings.Step(h, eventName, at, facts.SceneIndex, $"Scene{landed + 1}")) return;
        if (h.Planned is { } planned && landed + 1 >= planned)
        {
            // A take of which no scene was spoken failed; one with some scenes failed or copied is over, its scenes say which. Only a take
            // whose every scene was SPOKEN says how long speaking its size takes: a copy is free and instant, a failure ends at any time.
            var scenes = h.Steps.Where(s => s.Index is not null).ToList();
            var ended = scenes.Any(s => s.Event != nameof(SceneNarrationFailedV1)) ? Handlings.Completed : Handlings.Failed;
            Handlings.Close(h, at, ended);
            if (scenes.All(s => s.Event == nameof(SceneNarratedV1))) KeepRun(h, Narrator, at, h.Size ?? 0);
        }
        else
        {
            var (_, runs) = HistoryOf(NarrateScript, Narrator);
            h.Estimate = Handlings.Estimate(h, Handlings.Nearest(runs, h.Shape ?? string.Empty, h.Size ?? 0), at);
        }
        script.TakeHandlingJson = Flat.Json(h); script.Applies = at;
        Indexer.Index(script, tenant);
        TellScript(script, eventName, at);
    }

    /// <summary>A length of text in hundreds of characters, the size voice takes are compared by.</summary>
    private static int Hundreds(int characters) => (int)Math.Round(characters / 100.0);

    /// <summary>Who speaks a take: each scene's own profile's provider, else the take's, else the platform's voice; several, in order.</summary>
    private static string TakeShape(NarrationRequestedV1 e) => string.Join("+",
        e.Scenes.Select(s => (s.Profile?.Provider ?? e.Profile?.Provider)?.Trim().ToLowerInvariant() is { Length: > 0 } p ? p : "platform").Distinct().Order(StringComparer.Ordinal));

    private void HandleSceneNarratedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out _, out var tenant)) return;
        var e = data.ToEvent<SceneNarratedV1>();
        if (!LoadAsset(e.AssetId, tenant, nameof(SceneNarratedV1), out var doc)) return;
        var facts = Flat.Parse<NarrationFacts>(doc.NarrationJson) ?? new NarrationFacts();
        facts.DurationMs = e.DurationMs; facts.Provider = e.Provider ?? facts.Provider;
        // The voice WAS asked for this scene: billed whole, and no copy provenance stands (a scene once copied and then voiced anew is a purchase).
        facts.CharactersBilled = facts.Characters; facts.ReusedFrom = null;
        doc.Status = "ready"; doc.ContentType = e.ContentType; doc.Bytes = e.Bytes; doc.DurationSeconds = (int)Math.Round(e.DurationMs / 1000.0);
        doc.ReadyAt = e.NarratedAt; doc.LastError = null; doc.CharactersBilled = facts.Characters; doc.NarrationJson = Flat.Json(facts); doc.SpeechProvider = facts.Provider;
        PutAsset(doc, tenant, nameof(SceneNarratedV1), e.NarratedAt);
        TakeStep(doc, tenant, nameof(SceneNarratedV1), e.NarratedAt);
        RecordProviderOutcome(tenant, e.Provider, e.OwnKey, null, e.NarratedAt, nameof(SceneNarratedV1), metadata);
    }

    /// <summary>The scene's audio was COPIED from the same speech already in the project (2026-09-22): ready at once, its own bytes and length, nothing billed — and it says where it came from.</summary>
    private void HandleSceneNarrationReusedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out _, out var tenant)) return;
        var e = data.ToEvent<SceneNarrationReusedV1>();
        if (!LoadAsset(e.AssetId, tenant, nameof(SceneNarrationReusedV1), out var doc)) return;
        var facts = Flat.Parse<NarrationFacts>(doc.NarrationJson) ?? new NarrationFacts();
        facts.DurationMs = e.DurationMs; facts.CharactersBilled = 0; facts.ReusedFrom = e.SourceAssetId;
        // A copy is the source's speech: it says who spoke it (2026-10-07, Synion.Docs#10), when this index holds the source.
        if (facts.Provider is null && _dataReader.TryGet(e.SourceAssetId.Trim().ToLowerInvariant(), tenant, out var source) && Flat.Parse<NarrationFacts>(source.NarrationJson) is { Provider: { Length: > 0 } spoke })
            facts.Provider = spoke;
        doc.Status = "ready"; doc.ContentType = e.ContentType; doc.Bytes = e.Bytes; doc.DurationSeconds = (int)Math.Round(e.DurationMs / 1000.0);
        doc.ReadyAt = e.ReusedAt; doc.LastError = null; doc.CharactersBilled = 0; doc.NarrationJson = Flat.Json(facts); doc.SpeechProvider = facts.Provider;
        PutAsset(doc, tenant, nameof(SceneNarrationReusedV1), e.ReusedAt);
        TakeStep(doc, tenant, nameof(SceneNarrationReusedV1), e.ReusedAt);
    }

    // ── Asset: voice previews (Previewing, 2026-09-22) ────────────────────────

    /// <summary>
    /// One sentence asked of a voice becomes a NARRATION asset of its project, pending: the same kind, the same key shape and the
    /// same identity a take's scene has, so the edge finds it for a later take — and it says it is a preview, so a reader can tell
    /// it from a scene of a script (it belongs to none).
    /// </summary>
    private void HandleVoicePreviewRequestedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<VoicePreviewRequestedV1>();
        var doc = new PlatformDoc
        {
            Id = e.AssetId.Trim().ToLowerInvariant(), DocType = DocTypes.Asset, CorrelationId = ctx.CorrelationId, TenantId = tenant, Applies = e.RequestedAt, ProjectId = e.ProjectId,
            Kind = "narration", Source = "generator", Status = "pending", StorageKey = e.StorageKey, Preview = true,
            NarrationJson = Flat.Json(new NarrationFacts { NarrationId = ctx.CorrelationId, SceneIndex = 0, Voice = e.Voice, Language = e.Language, Text = e.Text, Characters = e.Text.Length,
                Provider = e.Profile?.Provider, Profile = e.Profile?.ProfileKey, VoiceId = e.Profile?.VoiceId, Model = e.Profile?.ModelId, AudioHash = e.AudioHash, CharactersBilled = e.Text.Length }),
            Characters = e.Text.Length, CharactersBilled = e.Text.Length, AudioHash = e.AudioHash, NarrationId = ctx.CorrelationId, CreatedAt = e.RequestedAt
        };
        Indexer.Index(doc, tenant);
        TellAsset(doc, tenant, nameof(VoicePreviewRequestedV1), e.RequestedAt);
    }

    private void HandleVoicePreviewedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out _, out var tenant)) return;
        var e = data.ToEvent<VoicePreviewedV1>();
        if (!LoadAsset(e.AssetId, tenant, nameof(VoicePreviewedV1), out var doc)) return;
        var facts = Flat.Parse<NarrationFacts>(doc.NarrationJson) ?? new NarrationFacts();
        facts.DurationMs = e.DurationMs; facts.Provider = e.Provider ?? facts.Provider; facts.CharactersBilled = facts.Characters; facts.ReusedFrom = null;
        doc.Status = "ready"; doc.ContentType = e.ContentType; doc.Bytes = e.Bytes; doc.DurationSeconds = (int)Math.Round(e.DurationMs / 1000.0);
        doc.ReadyAt = e.PreviewedAt; doc.LastError = null; doc.CharactersBilled = facts.Characters; doc.NarrationJson = Flat.Json(facts); doc.SpeechProvider = facts.Provider;
        PutAsset(doc, tenant, nameof(VoicePreviewedV1), e.PreviewedAt);
        RecordProviderOutcome(tenant, e.Provider, e.OwnKey, null, e.PreviewedAt, nameof(VoicePreviewedV1), metadata);
    }

    /// <summary>The tenant already held these words in this voice: a copy under the preview's own key, nothing billed, and it says where it came from.</summary>
    private void HandleVoicePreviewReusedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out _, out var tenant)) return;
        var e = data.ToEvent<VoicePreviewReusedV1>();
        if (!LoadAsset(e.AssetId, tenant, nameof(VoicePreviewReusedV1), out var doc)) return;
        var facts = Flat.Parse<NarrationFacts>(doc.NarrationJson) ?? new NarrationFacts();
        facts.DurationMs = e.DurationMs; facts.CharactersBilled = 0; facts.ReusedFrom = e.SourceAssetId;
        // A copy is the source's speech: it says who spoke it, as a copied scene does (2026-10-07, Synion.Docs#11).
        if (facts.Provider is null && _dataReader.TryGet(e.SourceAssetId.Trim().ToLowerInvariant(), tenant, out var source) && Flat.Parse<NarrationFacts>(source.NarrationJson) is { Provider: { Length: > 0 } spoke })
            facts.Provider = spoke;
        doc.Status = "ready"; doc.ContentType = e.ContentType; doc.Bytes = e.Bytes; doc.DurationSeconds = (int)Math.Round(e.DurationMs / 1000.0);
        doc.ReadyAt = e.ReusedAt; doc.LastError = null; doc.CharactersBilled = 0; doc.NarrationJson = Flat.Json(facts); doc.SpeechProvider = facts.Provider;
        PutAsset(doc, tenant, nameof(VoicePreviewReusedV1), e.ReusedAt);
    }

    private void HandleVoicePreviewFailedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out _, out var tenant)) return;
        var e = data.ToEvent<VoicePreviewFailedV1>();
        if (!LoadAsset(e.AssetId, tenant, nameof(VoicePreviewFailedV1), out var doc)) return;
        doc.Status = "failed"; doc.LastError = e.Reason;
        if (e.Provider is not null) { var facts = Flat.Parse<NarrationFacts>(doc.NarrationJson) ?? new NarrationFacts(); facts.Provider = e.Provider; doc.NarrationJson = Flat.Json(facts); }
        PutAsset(doc, tenant, nameof(VoicePreviewFailedV1), e.FailedAt);
        RecordProviderOutcome(tenant, e.Provider, e.OwnKey, e.Reason, e.FailedAt, nameof(VoicePreviewFailedV1), metadata);
    }

    private void HandleSceneNarrationFailedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out _, out var tenant)) return;
        var e = data.ToEvent<SceneNarrationFailedV1>();
        if (!LoadAsset(e.AssetId, tenant, nameof(SceneNarrationFailedV1), out var doc)) return;
        doc.Status = "failed"; doc.LastError = e.Reason;
        if (e.Provider is not null) { var facts = Flat.Parse<NarrationFacts>(doc.NarrationJson) ?? new NarrationFacts(); facts.Provider = e.Provider; doc.NarrationJson = Flat.Json(facts); }
        PutAsset(doc, tenant, nameof(SceneNarrationFailedV1), e.FailedAt);
        RecordProviderOutcome(tenant, e.Provider, e.OwnKey, e.Reason, e.FailedAt, nameof(SceneNarrationFailedV1), metadata);
        TakeStep(doc, tenant, nameof(SceneNarrationFailedV1), e.FailedAt);
    }

    /// <summary>The codes that speak of the KEY, not the scene — the Generator's SpeechFailures.KeyLevel, plus the studio's own "unreadable".</summary>
    private static readonly HashSet<string> KeyLevelCodes = new(["PROVIDER_KEY_MISSING", "PROVIDER_KEY_INVALID", "PROVIDER_KEY_REVOKED", "PROVIDER_QUOTA_EXCEEDED", "PROVIDER_KEY_UNREADABLE"], StringComparer.Ordinal);

    /// <summary>
    /// The credential's state, folded onto the account document (2026-09-22): a KEY-level failure made with
    /// the account's OWN key is written beside that provider's key entry; a success with it clears the failure and dates the last
    /// good call. The platform's key's outcomes are not the account's business; a key cleared since is left alone; a scene-level
    /// code (a rate limit, a voice not found) says nothing about the key. No component writes another's stream: this is a fold.
    /// </summary>
    private void RecordProviderOutcome(string tenant, string? provider, bool ownKey, string? reason, DateTime at, string eventName, JsonElement metadata)
    {
        if (!ownKey || string.IsNullOrWhiteSpace(provider)) return;
        var code = reason is null ? null : reason.Split(':', 2)[0].Trim();
        if (code is not null && !KeyLevelCodes.Contains(code)) return;
        if (!Load(tenant, tenant, DocTypes.UserProfile, eventName, out var profile)) return;
        var keys = Flat.Parse<Dictionary<string, ModelProviderKeyEntry>>(profile.ModelProviderKeysJson);
        if (keys is null || !keys.TryGetValue(provider, out var entry)) return;
        // The key it was about (Sudio.Docs#114): a call made with a key replaced since says nothing of the new one. An event from before
        // the components named their key carries none, and is the key's as ever.
        if (KeyIdOf(metadata, provider) is { } used && !string.Equals(used, KeyId(entry.Ciphertext), StringComparison.Ordinal))
        {
            Logger.LogInformation("{Event} for tenant {Tenant}: about a {Provider} key replaced since; the key set now keeps its state", eventName, tenant, provider);
            return;
        }
        if (code is null) { entry.LastOkAt = at; entry.LastFailure = null; entry.LastFailureAt = null; }
        else { entry.LastFailure = code; entry.LastFailureAt = at; }
        profile.ModelProviderKeysJson = Flat.Json(keys);
        profile.Applies = at;
        Indexer.Index(profile, tenant);
        TellProfile(tenant, eventName, at);
    }

    /// <summary>The own key an outcome was about: the command's key-id-&lt;provider&gt; metadata, as each component's mapper names it.</summary>
    private static string? KeyIdOf(JsonElement metadata, string provider) =>
        metadata.ValueKind == JsonValueKind.Object && metadata.TryGetProperty($"key-id-{provider.Trim().ToLowerInvariant()}", out var v) && v.ValueKind == JsonValueKind.String
            && v.GetString() is { Length: > 0 } id ? id : null;

    /// <summary>A key's id: the first 16 hex of the SHA-256 of its ciphertext, as the components' mappers name it.</summary>
    internal static string KeyId(string ciphertext) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(ciphertext)))[..16].ToLowerInvariant();

    // ── Asset: renders (Rendering) ────────────────────────────────────────────

    /// <summary>
    /// A film cut (2026-10-08) is a render of the production whose footage is the film: the same document, the film as its footage, and
    /// the person waits for it like a film (Synion.Docs#83): its handling, estimated from the cuts before it of about as many clips.
    /// </summary>
    private void HandleFilmCutRequestedV1(JsonElement data, JsonElement metadata) => FoldFilmCut(data.ToEvent<FilmCutRequestedV1>(), metadata, nameof(FilmCutRequestedV1));

    /// <summary>A film cut with a voice (2026-10-19, Synion.Docs#61 slice 2): the same render, its script and take named on it as any render's are.</summary>
    private void HandleFilmCutRequestedV2(JsonElement data, JsonElement metadata) => FoldFilmCut(data.ToEvent<FilmCutRequestedV2>(), metadata, nameof(FilmCutRequestedV2));

    private void FoldFilmCut(FilmCutRequestedV1 e, JsonElement metadata, string eventName)
    {
        var handling = Handlings.Begin(CutFilm, e.RequestedAt);
        Handlings.Step(handling, eventName, e.RequestedAt);
        var (_, runs) = HistoryOf(CutFilm, CutBy);
        handling.Estimate = Handlings.Estimate(handling, Handlings.Nearest(runs, string.Empty, e.Clips.Count), e.RequestedAt);
        FoldRenderRequested(e, metadata, e.Revision, handling);
    }

    private const string CutFilm = "cut-film", CutBy = "renderer", RenderProduction = "render-production";

    /// <summary>
    /// A render of the production (Synion.Docs#83, slice C): the person waits for render-production's handling like any other command's,
    /// estimated from the renders before it of about as many scenes. It ends where every render ends (<see cref="RenderEnded"/>), and a
    /// completed one is kept as a run the next renders are estimated by.
    /// </summary>
    private HandlingFacts RenderHandling(RenderRequestedV1 e, string eventName) => BeginHandling(RenderProduction, CutBy, eventName, e.RequestedAt, e.Scenes?.Count ?? 0);

    /// <summary>A render's end ends its handling when it has one (every render since 2026-10-15, a film cut before), and a completed one is kept as a run the next are estimated by.</summary>
    private void RenderEnded(PlatformDoc doc, string eventName, DateTime at, string status) => EndHandling(doc, CutBy, eventName, at, status, doc.SceneCount ?? 0);

    /// <summary>
    /// The handling of a command whose one asset is made in one go (Synion.Docs#83, slice C): begun by the request, its first step the request's
    /// event, and how long the rest is likely to take read from the same command's runs by <paramref name="by"/> of about the same size.
    /// </summary>
    private HandlingFacts BeginHandling(string command, string by, string eventName, DateTime at, int size, string? shape = null)
    {
        var handling = Handlings.Begin(command, at);
        handling.Shape = shape;
        Handlings.Step(handling, eventName, at);
        var (_, runs) = HistoryOf(command, by);
        handling.Estimate = Handlings.Estimate(handling, Handlings.Nearest(runs, shape ?? string.Empty, size), at);
        return handling;
    }

    /// <summary>The asset's end ends its command's handling, and a completed one is kept as a run the next of the same command are estimated by.</summary>
    private void EndHandling(PlatformDoc doc, string by, string eventName, DateTime at, string status, int size)
    {
        if (Flat.Parse<HandlingFacts>(doc.HandlingJson) is not { Status: Handlings.Running } h) return;
        Handlings.End(h, eventName, at, status);
        doc.HandlingJson = Flat.Json(h);
        if (status == Handlings.Completed) KeepRun(h, by, at, size);
    }

    /// <summary>A completed handling kept as a run the next of the same command are estimated by.</summary>
    private void KeepRun(HandlingFacts h, string by, DateTime at, int size)
    {
        var (history, runs) = HistoryOf(h.Command, by);
        Handlings.Keep(runs, Handlings.RunOf(h, h.Shape ?? string.Empty, size));
        history.HistoryJson = Flat.Json(runs); history.Applies = at; history.UpdatedAt = at;
        Indexer.Index(history, PlatformTenantId);
    }

    private void FoldRenderRequested(RenderRequestedV1 e, JsonElement metadata, int? revision, HandlingFacts? handling = null)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        // A render requested before productions existed names no production: it is of the project's video before productions.
        var productionId = e.ProductionId;
        if (string.IsNullOrWhiteSpace(productionId) && _dataReader.TryGet(e.ProjectId, tenant, out var project) && project.DocType == DocTypes.Project)
        {
            var legacy = LegacyProduction(project, tenant, e.RequestedAt, out var created);
            if (created) { Indexer.Index(legacy, tenant); TellProduction(legacy, e.GetType().Name, e.RequestedAt); }
            productionId = legacy.Id;
        }
        PutAsset(new PlatformDoc
        {
            Id = e.AssetId, CorrelationId = ctx.CorrelationId, TenantId = tenant, ProjectId = e.ProjectId, ProductionId = productionId, Kind = "render", Source = "renderer", Status = "pending", StorageKey = e.StorageKey,
            FootageAssetId = e.FootageAssetId, MusicAssetId = e.MusicAssetId, Preset = e.Preset, ScriptId = e.ScriptId, NarrationId = e.NarrationId,
            SceneCount = e.Scenes is { Count: > 0 } s ? s.Count : null, CreatedAt = e.RequestedAt, Revision = revision,
            HandlingJson = handling is null ? null : Flat.Json(handling)
        }, tenant, e.GetType().Name, e.RequestedAt);
    }

    // ── Asset: the proof sheet of a recording's marks (Proofing, 2026-09-18) ──

    /// <summary>The sheet is an IMAGE of the project made from the capture: SourceAssetId names its parent, as a transcript's does, so it goes when the recording goes.</summary>
    private void HandleProofRequestedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<ProofRequestedV1>();
        PutAsset(new PlatformDoc
        {
            Id = e.AssetId, CorrelationId = ctx.CorrelationId, TenantId = tenant, ProjectId = e.ProjectId, Kind = "image", Source = "proof", Status = "pending", StorageKey = e.StorageKey,
            SourceAssetId = e.CaptureId, CreatedAt = e.RequestedAt
        }, tenant, nameof(ProofRequestedV1), e.RequestedAt);
    }

    /// <summary>Ready, with its size — and the capture now names it, so whoever reads the recording finds the sheet. The newest made wins.</summary>
    private void HandleProofMadeV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out _, out var tenant)) return;
        var e = data.ToEvent<ProofMadeV1>();
        if (!LoadAsset(e.AssetId, tenant, nameof(ProofMadeV1), out var doc)) return;
        doc.Status = "ready"; doc.ContentType = e.ContentType; doc.Bytes = e.Bytes; doc.Width = e.Width; doc.Height = e.Height; doc.ReadyAt = e.MadeAt; doc.LastError = null;
        PutAsset(doc, tenant, nameof(ProofMadeV1), e.MadeAt);
        if (!string.IsNullOrWhiteSpace(e.CaptureId) && LoadAsset(e.CaptureId, tenant, nameof(ProofMadeV1), out var capture))
        {
            capture.ProofAssetId = e.AssetId;
            PutAsset(capture, tenant, nameof(ProofMadeV1), e.MadeAt);
        }
    }

    private void HandleProofFailedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out _, out var tenant)) return;
        var e = data.ToEvent<ProofFailedV1>();
        if (!LoadAsset(e.AssetId, tenant, nameof(ProofFailedV1), out var doc)) return;
        doc.Status = "failed"; doc.LastError = e.Reason;
        PutAsset(doc, tenant, nameof(ProofFailedV1), e.FailedAt);
    }

    // ── Asset: a render's poster (Postering, 2026-10-01) ──────────────────────

    /// <summary>
    /// The still is an IMAGE of the project made FROM the render (SourceAssetId), so the render's purge takes it as Derived. The
    /// render names its key, and gets a size if it had none: the Renderer's own cuts are never measured, and their still is the
    /// video's own frame. Made once; there is no pending state and no failure to fold.
    /// </summary>
    private void HandlePosterMadeV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<PosterMadeV1>();
        PutPoster(ctx, tenant, new PosterChosenV1
        {
            TenantId = e.TenantId, ProjectId = e.ProjectId, ProductionId = e.ProductionId, AssetId = e.AssetId, RenderAssetId = e.RenderAssetId, StorageKey = e.StorageKey,
            ContentType = e.ContentType, Bytes = e.Bytes, Width = e.Width, Height = e.Height, AtMs = e.AtMs, ChosenAt = e.MadeAt
        }, nameof(PosterMadeV1), null);
    }

    /// <summary>
    /// A moment the person chose (2026-10-16): the same still, cut again, under the same asset and key. It is folded exactly as a
    /// made one, except that the image keeps the date it was first made, and the render learns the new moment.
    /// </summary>
    private void HandlePosterChosenV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<PosterChosenV1>();
        var made = _dataReader.TryGet(e.AssetId.Trim().ToLowerInvariant(), tenant, out var still) && still.DocType == DocTypes.Asset && still.PurgedAt is null ? still.CreatedAt : null;
        PutPoster(ctx, tenant, e, nameof(PosterChosenV1), made);
    }

    /// <summary>The poster's image doc and its render's names (made or chosen: the fields are the same, the time is <see cref="PosterChosenV1.ChosenAt"/>).</summary>
    private void PutPoster(EventContext ctx, string tenant, PosterChosenV1 e, string eventName, DateTime? firstMade)
    {
        // A still that lands after its render is gone (purged while it was being cut, or a render this index never saw) is an
        // orphan: it is dated for the janitor at once — the render's purge already ran its Derived set — and names nothing.
        var known = LoadAsset(e.RenderAssetId, tenant, eventName, out var render);
        var orphan = !known || render.PurgedAt is not null;
        PutAsset(new PlatformDoc
        {
            Id = e.AssetId, CorrelationId = ctx.CorrelationId, TenantId = tenant, ProjectId = e.ProjectId, Kind = "image", Source = "poster", Status = "ready",
            StorageKey = e.StorageKey, ContentType = e.ContentType, Bytes = e.Bytes, Width = e.Width, Height = e.Height,
            SourceAssetId = e.RenderAssetId.Trim().ToLowerInvariant(), CreatedAt = firstMade ?? e.ChosenAt, ReadyAt = e.ChosenAt, UpdatedAt = e.ChosenAt,
            ExpiresAt = orphan ? e.ChosenAt : null
        }, tenant, eventName, e.ChosenAt);
        if (orphan) return;
        render.PosterStorageKey = e.StorageKey;
        render.PosterAtMs = e.AtMs;
        if (render.Width is null || render.Height is null) { render.Width = e.Width; render.Height = e.Height; }
        PutAsset(render, tenant, eventName, e.ChosenAt);
    }

    /// <summary>A poster removed on its own leaves its render without one: the render forgets the key, and the janitor makes it again.</summary>
    private void ForgetPoster(PlatformDoc poster, string tenant, DateTime purgedAt)
    {
        if (poster.Source != "poster" || string.IsNullOrWhiteSpace(poster.SourceAssetId)) return;
        if (!LoadAsset(poster.SourceAssetId, tenant, nameof(AssetPurgedV1), out var render) || render.PosterStorageKey != poster.StorageKey) return;
        render.PosterStorageKey = null;
        render.PosterAtMs = null;
        PutAsset(render, tenant, nameof(AssetPurgedV1), purgedAt);
    }

    /// <summary>A storyboard's picture removed leaves its panel without one: the panel reads purged and forgets the key, so nothing signs a picture that is gone. Its words stay.</summary>
    private void ForgetPanelPicture(PlatformDoc picture, string tenant, DateTime purgedAt)
    {
        if (picture.Source != "storyboard" || string.IsNullOrWhiteSpace(picture.SourceAssetId)) return;
        if (!LoadAsset(picture.SourceAssetId, tenant, nameof(AssetPurgedV1), out var doc)) return;
        var board = Flat.Parse<StoryboardFacts>(doc.StoryboardJson);
        if (board is null) return;
        var panel = board.Panels.FirstOrDefault(p => string.Equals(p.AssetId, picture.Id, StringComparison.OrdinalIgnoreCase));
        if (panel is not null) { panel.Status = "purged"; panel.StorageKey = null; }
        // The cast sheet's picture (2026-10-05, #52) goes the same way: the cast's words stay, the key goes.
        else if (board.CastSheet is { } sheet && string.Equals(sheet.AssetId, picture.Id, StringComparison.OrdinalIgnoreCase)) { sheet.Status = "purged"; sheet.StorageKey = null; }
        else return;
        PutStoryboard(doc, board, tenant, nameof(AssetPurgedV1), purgedAt);
    }

    private void HandleRenderCompletedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out _, out var tenant)) return;
        var e = data.ToEvent<RenderCompletedV1>();
        if (!LoadAsset(e.AssetId, tenant, nameof(RenderCompletedV1), out var doc)) return;
        doc.Status = "ready"; doc.ContentType = e.ContentType; doc.Bytes = e.Bytes; doc.DurationSeconds = e.DurationSeconds; doc.ReadyAt = e.CompletedAt; doc.LastError = null;
        doc.CaptionsBytes = e.CaptionsBytes > 0 ? e.CaptionsBytes : null;   // a cut with no words carries no track, not an empty one
        RenderEnded(doc, nameof(RenderCompletedV1), e.CompletedAt, Handlings.Completed);
        // A render queued before its production or its project was archived and completed after it is dated like the others: the archive's retention.
        DateWithArchivedOwners(doc, tenant);
        PutAsset(doc, tenant, nameof(RenderCompletedV1), e.CompletedAt);
        SupersedeEarlierRenders(doc, tenant, e.CompletedAt);
        MarkProductionRendered(doc, tenant, e.CompletedAt);
    }

    /// <summary>
    /// An asset made FOR a production or a project that is already archived (by its own archive, or by its account's closing) is dated as
    /// the archive dated the ones it found: the archive could not date what did not exist yet. Both are looked at (Synion.Docs#7): a
    /// project's archive dates the assets it finds but does not archive its productions, so a render queued before it and completed after it
    /// kept no date, and its file and poster were never purged. The earliest date wins; only ever brought forward.
    /// </summary>
    private void DateWithArchivedOwners(PlatformDoc asset, string tenant)
    {
        foreach (var (id, type) in new[] { (asset.ProductionId, DocTypes.Production), (asset.ProjectId, DocTypes.Project) })
        {
            if (string.IsNullOrWhiteSpace(id) || !_dataReader.TryGet(id, tenant, out var owner) || owner.DocType != type || owner.Status != "archived" || owner.ArchivedAt is not { } archivedAt) continue;
            var expires = archivedAt.Add(ArchivedAssetRetention);
            asset.ExpiresAt = asset.ExpiresAt is { } x && x < expires ? x : expires;
        }
    }

    /// <summary>A production with a READY render reads `rendered` (it stays so: a later composition change is a new cut of a finished video, not a return to draft).</summary>
    private void MarkProductionRendered(PlatformDoc render, string tenant, DateTime at, string eventName = nameof(RenderCompletedV1))
    {
        if (string.IsNullOrWhiteSpace(render.ProductionId) || !_dataReader.TryGet(render.ProductionId, tenant, out var production) || production.DocType != DocTypes.Production) return;
        if (production.Status == "archived") return; // a render that lands after the archive (queued before it) does not reopen the video
        // A render clears the staleness the composition set only when it is a cut of the production AS IT STANDS (2026-09-25): one
        // stamped from a read the last change had not reached yet, or queued before a revise-scene, carries an earlier revision and
        // leaves the production stale. Until then any render cleared it, so a cut of the previous take read fresh. A render from
        // before revisions (none recorded) clears it as every render did.
        var stale = render.Revision is { } cut && cut != (production.Revision ?? 0);
        if (production.Status == "rendered" && production.RendersStale == stale) return;
        production.Status = "rendered"; production.RendersStale = stale; production.UpdatedAt = at; production.Applies = at;
        Indexer.Index(production, tenant);
        TellProduction(production, eventName, at, render.Id);
    }

    /// <summary>
    /// A new ready render supersedes the SAME PRODUCTION's earlier ready renders (two productions of one project are two videos: one never
    /// supersedes the other): they are dated for expiry <see cref="SupersededRenderRetention"/> on (the janitor removes the bytes then).
    /// A read-model rule like the archive's — the Renderer's aggregate knows one render, the read model knows them all. Only ever brings
    /// an expiry FORWARD, never pushes one back. Renders made before productions existed share the project's legacy production id.
    /// </summary>
    private void SupersedeEarlierRenders(PlatformDoc newest, string tenant, DateTime completedAt)
    {
        if (string.IsNullOrWhiteSpace(newest.ProjectId)) return;
        var expires = completedAt.Add(SupersededRenderRetention);
        var earlier = _dataReader.GetAssetsByProject(newest.ProjectId, tenant)
            .Where(a => a.Kind == "render" && a.Id != newest.Id && a.Status == "ready" && a.PurgedAt is null && (a.ExpiresAt is null || a.ExpiresAt > expires))
            .Where(a => string.Equals(a.ProductionId, newest.ProductionId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (earlier.Count == 0) return;
        foreach (var a in earlier) { a.ExpiresAt = expires; a.Applies = completedAt; }
        Indexer.IndexMany(earlier, tenant);
        foreach (var a in earlier) TellAsset(a, tenant, nameof(RenderCompletedV1), completedAt);
    }

    // ── Purging (PurgeAsset on the project, asked by the janitor) ─────────────

    private void HandleAssetPurgedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out _, out var tenant)) return;
        var e = data.ToEvent<AssetPurgedV1>();
        if (!LoadAsset(e.AssetId, tenant, nameof(AssetPurgedV1), out var doc)) return;
        doc.PurgedAt = e.PurgedAt;
        PutAsset(doc, tenant, nameof(AssetPurgedV1), e.PurgedAt);
        ExpireDerivedOf(doc, tenant, e.PurgedAt);
        ForgetPoster(doc, tenant, e.PurgedAt);
        ForgetPanelPicture(doc, tenant, e.PurgedAt);
        ForgetFilmClip(doc, tenant, e.PurgedAt);
        ForgetGivenCastPicture(doc, tenant, e.PurgedAt);
    }

    /// <summary>
    /// A picture the person brought as a cast sheet (2026-10-05, #52) is their own image, made from no board: when it is purged, every
    /// board of its project that follows it (castSheet given, naming it) reads purged and forgets the key, as a board forgets a drawn
    /// sheet's. The cast's words stay. Purges are rare and a project's boards are few: they are read, not indexed.
    /// </summary>
    private void ForgetGivenCastPicture(PlatformDoc picture, string tenant, DateTime purgedAt)
    {
        if (picture.Kind != "image" || picture.Source == "storyboard" || string.IsNullOrWhiteSpace(picture.ProjectId)) return;
        foreach (var doc in _dataReader.GetAssetsByProject(picture.ProjectId, tenant).Where(a => a.Kind == "storyboard" && a.PurgedAt is null).ToList())
        {
            var board = Flat.Parse<StoryboardFacts>(doc.StoryboardJson);
            if (board?.CastSheet is not { Status: "given" } sheet || !string.Equals(sheet.AssetId, picture.Id, StringComparison.OrdinalIgnoreCase)) continue;
            sheet.Status = "purged"; sheet.StorageKey = null;
            PutStoryboard(doc, board, tenant, nameof(AssetPurgedV1), purgedAt);
        }
    }

    /// <summary>
    /// The backstop (2026-09-16): a transcript goes in the SAME purge as its parent — the Api lists it as Derived and the
    /// Composer records one AssetPurgedV1 for it too, so this normally finds nothing. If a parent was ever purged without
    /// its transcript (one that landed after the purge, an older path), the transcript's expiry is brought forward to the
    /// purge time and the janitor's next pass takes it. An expiry is only ever brought forward, never pushed back.
    /// </summary>
    private void ExpireDerivedOf(PlatformDoc parent, string tenant, DateTime purgedAt)
    {
        if (string.IsNullOrWhiteSpace(parent.ProjectId)) return;
        var assets = _dataReader.GetAssetsByProject(parent.ProjectId, tenant);
        // A storyboard removed on its own (2026-10-23, Sudio.Docs#42) takes its pictures, never what was made FROM it (its keyframes, their
        // film): those stand on their own. A picture another board of its production still shows stays (a version following its cast
        // sheet shows that picture as its own); the edge left it off Derived for the same reason.
        var shown = parent.Kind == "storyboard"
            ? assets.Where(a => a.Kind == "storyboard" && a.PurgedAt is null && a.Id != parent.Id && string.Equals(a.ProductionId, parent.ProductionId, StringComparison.OrdinalIgnoreCase))
                .Select(a => Flat.Parse<StoryboardFacts>(a.StoryboardJson)).OfType<StoryboardFacts>()
                .SelectMany(b => b.Panels.Select(p => p.StorageKey).Append(b.CastSheet?.StorageKey)).OfType<string>().ToHashSet(StringComparer.Ordinal)
            : [];
        var derived = assets
            .Where(a => string.Equals(a.SourceAssetId, parent.Id, StringComparison.OrdinalIgnoreCase) && a.PurgedAt is null && (a.ExpiresAt is null || a.ExpiresAt > purgedAt)
                && (parent.Kind != "storyboard" || (a.Kind == "image" && (a.StorageKey is null || !shown.Contains(a.StorageKey)))))
            .ToList();
        foreach (var a in derived) { a.ExpiresAt = purgedAt; PutAsset(a, tenant, nameof(AssetPurgedV1), purgedAt); }
        if (derived.Count > 0) Logger.LogInformation("{Count} asset(s) made from purged {Parent} were dated for the janitor", derived.Count, parent.Id);
    }

    // ── Asset: transcripts (Transcribing) ────────────────────────────────────

    private void HandleTranscriptionRequestedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<TranscriptionRequestedV1>();
        var doc = new PlatformDoc
        {
            Id = e.TranscriptAssetId.Trim().ToLowerInvariant(), DocType = DocTypes.Asset, CorrelationId = ctx.CorrelationId, TenantId = tenant, Applies = e.RequestedAt,
            ProjectId = e.ProjectId, Kind = "transcript", Source = "generator", Status = "pending", StorageKey = e.StorageKey, ContentType = "application/json",
            SourceAssetId = e.SourceAssetId.Trim().ToLowerInvariant(), Language = e.Language, CreatedAt = e.RequestedAt,
            TranscriptJson = Flat.Json(new TranscriptFacts { Language = e.Language ?? "und" })
        };
        // Waited for like every command (Synion.Docs#83, slice C): estimated from the transcripts before it of the same kind and about as many
        // minutes of sound. A render with its subtitle track is READ from the track in seconds; anything else is listened to, for minutes.
        var known = _dataReader.TryGet(doc.SourceAssetId, tenant, out var source) && source.DocType == DocTypes.Asset;
        var shape = known && source.CaptionsBytes > 0 ? ReadFromTrack : Heard;
        doc.HandlingJson = Flat.Json(BeginHandling(TranscribeAsset, Transcriber, nameof(TranscriptionRequestedV1), e.RequestedAt, known ? Minutes(source.DurationSeconds) : 0, shape));
        PutAsset(doc, tenant, nameof(TranscriptionRequestedV1), e.RequestedAt);
    }

    private const string TranscribeAsset = "transcribe-asset", Transcriber = "generator", ReadFromTrack = "track", Heard = "heard";

    /// <summary>A length in whole minutes, the size transcripts are compared by: a minute's sound takes about as long as the next minute's.</summary>
    private static int Minutes(int? seconds) => (int)Math.Round((seconds ?? 0) / 60.0);

    private void HandleAssetTranscribedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out _, out var tenant)) return;
        var e = data.ToEvent<AssetTranscribedV1>();
        Transcribed(tenant, e.TranscriptAssetId, e.ContentType, e.Bytes, e.Language, e.DurationMs, e.Segments, e.Characters, e.TranscribedAt, null, nameof(AssetTranscribedV1));
    }

    /// <summary>A transcript with its subtitle track beside it (2026-10-07, Synion.Docs#29): V1's facts and the track's size, which serves captionsUrl.</summary>
    private void HandleAssetTranscribedV2(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out _, out var tenant)) return;
        var e = data.ToEvent<AssetTranscribedV2>();
        // A transcript with no timed segments writes no track: no size, not an empty one.
        Transcribed(tenant, e.TranscriptAssetId, e.ContentType, e.Bytes, e.Language, e.DurationMs, e.Segments, e.Characters, e.TranscribedAt, e.CaptionsBytes > 0 ? e.CaptionsBytes : null, nameof(AssetTranscribedV2));
    }

    /// <summary>A transcript with what the provider heard beside it (2026-10-16, Sudio.Docs#30): its silences were not sent, nor paid for.</summary>
    private void HandleAssetTranscribedV3(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out _, out var tenant)) return;
        var e = data.ToEvent<AssetTranscribedV3>();
        Transcribed(tenant, e.TranscriptAssetId, e.ContentType, e.Bytes, e.Language, e.DurationMs, e.Segments, e.Characters, e.TranscribedAt, e.CaptionsBytes > 0 ? e.CaptionsBytes : null, nameof(AssetTranscribedV3), Math.Max(0, e.HeardMs));
    }

    /// <param name="heardMs">What the provider heard (V3); null = all of it, as every transcript before.</param>
    private void Transcribed(string tenant, string transcriptAssetId, string contentType, long bytes, string language, int durationMs, int segments, int characters, DateTime at, long? captionsBytes, string eventName, int? heardMs = null)
    {
        if (!LoadAsset(transcriptAssetId, tenant, eventName, out var doc)) return;
        doc.Status = "ready"; doc.ContentType = contentType; doc.Bytes = bytes; doc.DurationSeconds = (int)Math.Round(durationMs / 1000.0);
        doc.Language = language; doc.Characters = characters; doc.ReadyAt = at; doc.LastError = null; doc.CaptionsBytes = captionsBytes;
        doc.TranscriptJson = Flat.Json(new TranscriptFacts { Language = language, DurationMs = durationMs, HeardMs = heardMs, Segments = segments, Characters = characters });
        // Measured as the request was (by the recording's minutes), so a run's estimate compares like with like.
        EndHandling(doc, Transcriber, eventName, at, Handlings.Completed, Minutes(doc.DurationSeconds));
        PutAsset(doc, tenant, eventName, at);
    }

    private void HandleTranscriptionFailedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out _, out var tenant)) return;
        var e = data.ToEvent<TranscriptionFailedV1>();
        if (!LoadAsset(e.TranscriptAssetId, tenant, nameof(TranscriptionFailedV1), out var doc)) return;
        doc.Status = "failed"; doc.LastError = e.Reason;
        EndHandling(doc, Transcriber, nameof(TranscriptionFailedV1), e.FailedAt, Handlings.Failed, 0);
        PutAsset(doc, tenant, nameof(TranscriptionFailedV1), e.FailedAt);
    }

    // ── Asset: storyboards (Storyboarding, 2026-10-04) ───────────────────────

    /// <summary>The asset a storyboard IS: the stream key (the storyboard id the agent minted) under its kind.</summary>
    private static string StoryboardAssetId(string storyboardId) => $"asset://storyboard/{storyboardId.Trim().ToLowerInvariant()}";

    /// <summary>
    /// The image a drawn panel IS: a uuid derived from the storyboard and the panel's place — SHA-256 of "{storyboard}:panel:{index}",
    /// version-4 and RFC 4122 bits, the recipe the Generator names a scene's narration asset by — so a replay names the same asset.
    /// </summary>
    private static string PanelImageAssetId(string storyboardId, int index) => DerivedImageAssetId($"{storyboardId.Trim().ToLowerInvariant()}:panel:{index}");

    /// <summary>A panel's picture at a revision (2026-10-23, Sudio.Docs#144): the first drawing keeps the recipe above, each redraw is an image of its own.</summary>
    private static string PanelImageAssetId(string storyboardId, int index, int revision) =>
        revision <= 0 ? PanelImageAssetId(storyboardId, index) : DerivedImageAssetId($"{storyboardId.Trim().ToLowerInvariant()}:panel:{index}:r{revision}");

    /// <summary>
    /// A panel's stable id (2026-10-23, Sudio.Docs#144): name-based on the board and the panel's place, by the recipe its pictures are named
    /// by, so a replay names the same panel. What a page keys a panel by and an agent names it by: it never changes with the panel's position.
    /// </summary>
    private static string PanelIdOf(string storyboardId, int place) => DerivedImageAssetId($"{storyboardId.Trim().ToLowerInvariant()}:panel-id:{place}")["asset://image/".Length..];

    /// <summary>A panel's place on the board: its own, or its position on a board never changed since before places were kept.</summary>
    private static int PlaceOf(StoryboardPanelEntry panel) => panel.Slot ?? panel.Index;
    private static StoryboardPanelEntry? PanelAtPlace(StoryboardFacts board, int place) => board.Panels.FirstOrDefault(p => PlaceOf(p) == place);

    /// <summary>The image the cast sheet IS (2026-10-05, #52): derived from "{storyboard}:cast" by the same recipe, so a replay names the same asset.</summary>
    private static string CastSheetImageAssetId(string storyboardId) => DerivedImageAssetId($"{storyboardId.Trim().ToLowerInvariant()}:cast");

    private static string DerivedImageAssetId(string seed)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(seed));
        hash[6] = (byte)((hash[6] & 0x0F) | 0x40); // version 4 shape
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80); // RFC 4122 variant
        var hex = Convert.ToHexStringLower(hash.AsSpan(0, 16));
        return $"asset://image/{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..32]}";
    }

    /// <summary>
    /// A production's board, planned and handed to the provider: ONE asset document, pending, every panel pending with the words
    /// printed under it and the key its picture will land under. Synion's supervisor drives it from here (supervised). The
    /// production is spelled lowercased, as the Api matches it; the project stays as the edge stamped it (the production's own), so
    /// the folds that date the production's renders date the board and its pictures too. A panel drawn from a frame names the
    /// still and the page it was taken on; a board of an idea says it was imagined and names none.
    /// </summary>
    private void HandleStoryboardDesignToBeSupervisedStartedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<StoryboardDesignToBeSupervisedStartedV1>();
        var doc = new PlatformDoc
        {
            Id = StoryboardAssetId(ctx.CorrelationId), CorrelationId = ctx.CorrelationId, TenantId = tenant,
            ProjectId = e.ProjectId, ProductionId = e.ProductionId.Trim().ToLowerInvariant(),
            Kind = "storyboard", Source = "generator", Status = "pending", Name = e.Title, CreatedAt = e.StartedAt,
            // Who started the design (Synion.Docs#98): the process manager that supervises it names them on every check, even
            // one that adopts the design from this document after a restart.
            SenderId = ctx.SenderId, SenderKind = ctx.SenderKind,
            StoryboardJson = Flat.Json(new StoryboardFacts
            {
                Title = e.Title, Provider = e.Provider, Model = e.Model, Supervised = true, Imagined = e.Imagined,
                Style = new StoryboardStyleFacts { Preset = Said(e.Style?.Preset), Directions = Said(e.Style?.Directions), Samples = e.Style?.Samples ?? 0 },
                Panels = (e.Panels ?? []).OrderBy(p => p.Index).Select(p => new StoryboardPanelEntry
                    {
                        Index = p.Index, Slot = p.Index, PanelId = PanelIdOf(ctx.CorrelationId, p.Index), Shows = p.Shows, Words = Said(p.Words), Camera = Said(p.Camera), Timing = Said(p.Timing), Status = "pending", StorageKey = p.StorageKey,
                        FrameAssetId = Said(p.FrameAssetId)?.Trim().ToLowerInvariant(), PageUrl = Said(p.PageUrl), PageTitle = Said(p.PageTitle)
                    }).ToList()
            })
        };
        // Started after its production was archived (the archive landed while the Generator was handing the jobs over), the board
        // is dated as a render completed after the archive is, and each picture then takes the board's date.
        DateWithArchivedOwners(doc, tenant);
        // What the person waits for from here (2026-10-08, Synion.Docs#83): the design's handling, its first step this one.
        var handling = Handlings.Begin(DesignStoryboard, e.StartedAt);
        Handlings.Step(handling, nameof(StoryboardDesignToBeSupervisedStartedV1), e.StartedAt);
        Estimated(doc, Flat.Parse<StoryboardFacts>(doc.StoryboardJson)!, handling, e.StartedAt);
        PutAsset(doc, tenant, nameof(StoryboardDesignToBeSupervisedStartedV1), e.StartedAt);
    }

    /// <summary>
    /// A panel's picture is in storage: it becomes an IMAGE asset made FROM the board (SourceAssetId names its parent), as a render's
    /// poster is made from its render — retention dates it with its project or production and the janitor purges it by its key. The
    /// panel reads ready and names it, the board counts it and keeps no bytes of its own (the picture carries them, so storage is
    /// counted once), and a success with the account's own key is the key's state.
    /// </summary>
    private void HandleStoryboardPanelDrawnV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<StoryboardPanelDrawnV1>();
        if (!LoadPendingPanel(ctx, tenant, e.Index, nameof(StoryboardPanelDrawnV1), out var doc, out var board, out var panel)) return;
        if (!string.IsNullOrWhiteSpace(e.StorageKey)) panel.StorageKey = e.StorageKey;
        var picture = new PlatformDoc
        {
            Id = PanelImageAssetId(ctx.CorrelationId, e.Index, panel.Revision), CorrelationId = ctx.CorrelationId, TenantId = tenant, ProjectId = doc.ProjectId, ProductionId = doc.ProductionId,
            Kind = "image", Source = "storyboard", Status = "ready", Name = $"{board.Title} — panel {panel.Index + 1}", StorageKey = panel.StorageKey,
            ContentType = e.ContentType, Bytes = e.Bytes, Width = e.Width, Height = e.Height, SourceAssetId = doc.Id, CreatedAt = e.DrawnAt, ReadyAt = e.DrawnAt,
            // Drawn after the board was dated (its production or project archived, the account closed, while panels were still being
            // drawn) it is dated with the board: the archive could not date what did not exist yet. Drawn after the board was purged it
            // is an orphan, the janitor's at once, as a late poster is.
            ExpiresAt = doc.PurgedAt is not null ? e.DrawnAt : doc.ExpiresAt
        };
        PutAsset(picture, tenant, nameof(StoryboardPanelDrawnV1), e.DrawnAt);
        panel.Status = "ready"; panel.ContentType = e.ContentType; panel.Bytes = e.Bytes; panel.Width = e.Width; panel.Height = e.Height; panel.AssetId = picture.Id;
        board.Drawn++;
        // The step names the panel by its position on the page, as the page numbers it (its place is the events' own).
        Stepped(doc, board, nameof(StoryboardPanelDrawnV1), e.DrawnAt, panel.Index, PanelKey(board));
        PutStoryboard(doc, board, tenant, nameof(StoryboardPanelDrawnV1), e.DrawnAt);
        RecordProviderOutcome(tenant, e.Provider, e.OwnKey, null, e.DrawnAt, nameof(StoryboardPanelDrawnV1), metadata);
    }

    /// <summary>A panel will not be drawn: it reads failed with the Generator's reason, the board counts it, and a KEY-level reason with the account's own key is the key's state.</summary>
    private void HandleStoryboardPanelFailedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<StoryboardPanelFailedV1>();
        if (!LoadPendingPanel(ctx, tenant, e.Index, nameof(StoryboardPanelFailedV1), out var doc, out var board, out var panel)) return;
        panel.Status = "failed"; panel.Reason = e.Reason;
        board.Failed++;
        Stepped(doc, board, nameof(StoryboardPanelFailedV1), e.FailedAt, panel.Index, PanelKey(board));
        PutStoryboard(doc, board, tenant, nameof(StoryboardPanelFailedV1), e.FailedAt);
        RecordProviderOutcome(tenant, e.Provider, e.OwnKey, e.Reason, e.FailedAt, nameof(StoryboardPanelFailedV1), metadata);
    }

    // ── the cast sheet (2026-10-05, #52) ──────────────────────────────────────

    /// <summary>The cast is being drawn once, before the panels: the board records the cast's words and the sheet pending under its key.</summary>
    private void HandleStoryboardCastSheetToBeDrawnV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<StoryboardCastSheetToBeDrawnV1>();
        if (!LoadStoryboard(ctx, tenant, nameof(StoryboardCastSheetToBeDrawnV1), out var doc, out var board)) return;
        board.Cast = Said(e.Cast) ?? board.Cast;
        board.CastSheet = new StoryboardCastSheetFacts { Status = "pending", StorageKey = Said(e.StorageKey) };
        Stepped(doc, board, nameof(StoryboardCastSheetToBeDrawnV1), e.StartedAt);
        PutStoryboard(doc, board, tenant, nameof(StoryboardCastSheetToBeDrawnV1), e.StartedAt);
    }

    /// <summary>
    /// The cast sheet's picture is in storage: an IMAGE asset made FROM the board, as a panel's picture is (dated with it, purged by its
    /// key), named on the board so another design can follow the same people; a success with the account's own key is the key's state.
    /// </summary>
    private void HandleStoryboardCastSheetDrawnV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<StoryboardCastSheetDrawnV1>();
        if (!LoadStoryboard(ctx, tenant, nameof(StoryboardCastSheetDrawnV1), out var doc, out var board)) return;
        if (board.CastSheet is not { Status: "pending" } sheet)
        {
            Logger.LogError("{Event} for {Id}, whose cast sheet is {State}: not folded", nameof(StoryboardCastSheetDrawnV1), doc.Id, board.CastSheet?.Status ?? "not planned");
            return;
        }
        var picture = new PlatformDoc
        {
            Id = CastSheetImageAssetId(ctx.CorrelationId), CorrelationId = ctx.CorrelationId, TenantId = tenant, ProjectId = doc.ProjectId, ProductionId = doc.ProductionId,
            Kind = "image", Source = "storyboard", Status = "ready", Name = $"{board.Title} — cast", StorageKey = e.StorageKey,
            ContentType = e.ContentType, Bytes = e.Bytes, Width = e.Width, Height = e.Height, SourceAssetId = doc.Id, CreatedAt = e.DrawnAt, ReadyAt = e.DrawnAt,
            ExpiresAt = doc.PurgedAt is not null ? e.DrawnAt : doc.ExpiresAt
        };
        PutAsset(picture, tenant, nameof(StoryboardCastSheetDrawnV1), e.DrawnAt);
        sheet.Status = "ready"; sheet.StorageKey = e.StorageKey; sheet.ContentType = e.ContentType; sheet.Bytes = e.Bytes; sheet.Width = e.Width; sheet.Height = e.Height; sheet.AssetId = picture.Id; sheet.Reason = null;
        Stepped(doc, board, nameof(StoryboardCastSheetDrawnV1), e.DrawnAt, key: SheetKey);
        PutStoryboard(doc, board, tenant, nameof(StoryboardCastSheetDrawnV1), e.DrawnAt);
        RecordProviderOutcome(tenant, e.Provider, e.OwnKey, null, e.DrawnAt, nameof(StoryboardCastSheetDrawnV1), metadata);
    }

    /// <summary>The cast sheet will not be had: it reads failed with the Generator's reason (the panels followed the cast's words), and a KEY-level reason with the account's own key is the key's state.</summary>
    private void HandleStoryboardCastSheetFailedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<StoryboardCastSheetFailedV1>();
        if (!LoadStoryboard(ctx, tenant, nameof(StoryboardCastSheetFailedV1), out var doc, out var board)) return;
        // Failed before any job (the provider would not take it at the start): the sheet exists on the board only through this failure.
        var sheet = board.CastSheet ??= new StoryboardCastSheetFacts();
        if (sheet.Status is "ready" or "given" or "purged")
        {
            Logger.LogError("{Event} for {Id}, whose cast sheet is {State}: not folded", nameof(StoryboardCastSheetFailedV1), doc.Id, sheet.Status);
            return;
        }
        sheet.Status = "failed"; sheet.Reason = e.Reason; sheet.StorageKey = null;
        Stepped(doc, board, nameof(StoryboardCastSheetFailedV1), e.FailedAt, key: SheetKey);
        PutStoryboard(doc, board, tenant, nameof(StoryboardCastSheetFailedV1), e.FailedAt);
        RecordProviderOutcome(tenant, e.Provider, e.OwnKey, e.Reason, e.FailedAt, nameof(StoryboardCastSheetFailedV1), metadata);
    }

    /// <summary>The person brought the cast sheet: the board names their image and follows it; nothing was drawn or billed for it.</summary>
    private void HandleStoryboardCastSheetGivenV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<StoryboardCastSheetGivenV1>();
        if (!LoadStoryboard(ctx, tenant, nameof(StoryboardCastSheetGivenV1), out var doc, out var board)) return;
        board.Cast = Said(e.Cast) ?? board.Cast;
        board.CastSheet = new StoryboardCastSheetFacts { Status = "given", StorageKey = Said(e.StorageKey), ContentType = Said(e.ContentType), AssetId = Said(e.AssetId)?.Trim().ToLowerInvariant() };
        Stepped(doc, board, nameof(StoryboardCastSheetGivenV1), e.GivenAt);
        PutStoryboard(doc, board, tenant, nameof(StoryboardCastSheetGivenV1), e.GivenAt);
    }

    /// <summary>
    /// The board is a film's keyframes made from a ready pencil board (2026-10-08, Synion.Docs#59): it names that board, and what the person
    /// waits for is the derivation, whose runs are a history of their own: a keyframe board is never estimated by the pencil boards'.
    /// </summary>
    private void HandleStoryboardKeyframesDerivedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<StoryboardKeyframesDerivedV1>();
        if (!LoadStoryboard(ctx, tenant, nameof(StoryboardKeyframesDerivedV1), out var doc, out var board)) return;
        var from = Said(e.FromStoryboardId)?.Trim().ToLowerInvariant();
        var h = Flat.Parse<HandlingFacts>(doc.HandlingJson);
        // Told twice (a replayed fold): no news, so nothing is estimated again at the old moment and nothing is written (Copilot's review of
        // Synion.Synchroniser#20), as a replayed step is not.
        if (board.DerivedFrom == from && (h is null || h.Command == DeriveKeyframes)) return;
        board.DerivedFrom = from;
        // Made FROM the pencil board, as a panel's picture is made from its board: the parent named where a read can ask for it (the
        // production's plan and its link are pencil boards: a keyframe board never stands in for them).
        if (from is not null) doc.SourceAssetId = StoryboardAssetId(from);
        if (h is { Status: Handlings.Running } && h.Command != DeriveKeyframes)
        {
            h.Command = DeriveKeyframes;
            Estimated(doc, board, h, e.DerivedAt);
        }
        PutStoryboard(doc, board, tenant, nameof(StoryboardKeyframesDerivedV1), e.DerivedAt);
    }

    /// <summary>No panel pending and at least one drawn: the board is ready, and nobody needs to check the provider for it any more.</summary>
    private void HandleStoryboardDesignCompletedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<StoryboardDesignCompletedV1>();
        if (!LoadStoryboard(ctx, tenant, nameof(StoryboardDesignCompletedV1), out var doc, out var board)) return;
        // A change's round told twice is no news: the board is ready already and its run was kept.
        if (doc.Status == "ready" && !board.Supervised) return;
        doc.Status = "ready"; doc.ReadyAt = e.CompletedAt; doc.LastError = null; board.Supervised = false;
        Ended(doc, board, nameof(StoryboardDesignCompletedV1), e.CompletedAt, Handlings.Completed);
        board.Drawing = null;
        PutStoryboard(doc, board, tenant, nameof(StoryboardDesignCompletedV1), e.CompletedAt);
    }

    /// <summary>Nothing drawn: the board failed with the Generator's words, and nobody needs to check the provider for it any more.</summary>
    private void HandleStoryboardDesignFailedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<StoryboardDesignFailedV1>();
        if (!LoadStoryboard(ctx, tenant, nameof(StoryboardDesignFailedV1), out var doc, out var board)) return;
        doc.Status = "failed"; doc.LastError = e.Reason; board.Supervised = false;
        Ended(doc, board, nameof(StoryboardDesignFailedV1), e.FailedAt, Handlings.Failed);
        board.Drawing = null;
        PutStoryboard(doc, board, tenant, nameof(StoryboardDesignFailedV1), e.FailedAt);
    }

    /// <summary>
    /// A change of panels (2026-10-09, the owner): the version names the command and the board it changes, and one that drew nothing is
    /// marked so (DrawsNothing), so the day's boards a design is held to are the ones that drew. Its handling is its own command's, as a
    /// derivation's is: a change of words is ready in a second and says nothing of how long a board takes to draw.
    /// </summary>
    private void HandleStoryboardPanelsChangedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<StoryboardPanelsChangedV1>();
        if (!LoadStoryboard(ctx, tenant, nameof(StoryboardPanelsChangedV1), out var doc, out var board)) return;
        var kind = Said(e.Kind)?.Trim().ToLowerInvariant();
        if (kind is null) return;
        var from = Said(e.FromStoryboardId)?.Trim().ToLowerInvariant();
        var draws = Math.Max(e.Draws, 0);
        var h = Flat.Parse<HandlingFacts>(doc.HandlingJson);
        // Told twice (a replayed fold): no news, nothing estimated or written again.
        if (board.Change is { } was && was.Kind == kind && was.From == from && was.Draws == draws && (h is null || h.Command == kind)) return;
        board.Change = new StoryboardChangeFacts { Kind = kind, From = from, Draws = draws };
        doc.DrawsNothing = draws == 0;
        if (h is { Status: Handlings.Running } && h.Command != kind)
        {
            h.Command = kind;
            Estimated(doc, board, h, e.ChangedAt);
        }
        PutStoryboard(doc, board, tenant, nameof(StoryboardPanelsChangedV1), e.ChangedAt);
    }

    /// <summary>What holds from one panel to the next (2026-10-09, the owner): each panel that says it keeps it, shown under its description.</summary>
    /// <summary>The board was asked for in the realistic preset (Synion.Docs#59): it says so, and the platform's list of boards due keyframes reads it.</summary>
    private void HandleStoryboardKeyframesWantedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<StoryboardKeyframesWantedV1>();
        if (!LoadStoryboard(ctx, tenant, nameof(StoryboardKeyframesWantedV1), out var doc, out var board) || board.KeyframesWanted) return;
        board.KeyframesWanted = true;
        PutStoryboard(doc, board, tenant, nameof(StoryboardKeyframesWantedV1), e.At);
    }

    /// <summary>The film of the board is wanted (Sudio.Docs#92): the board says so, and when, and the film lane reads it.</summary>
    private void HandleStoryboardFilmWantedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<StoryboardFilmWantedV1>();
        if (!LoadStoryboard(ctx, tenant, nameof(StoryboardFilmWantedV1), out var doc, out var board) || board.FilmWanted) return;
        (board.FilmWanted, doc.FilmWantedAt) = (true, e.At);
        PutStoryboard(doc, board, tenant, nameof(StoryboardFilmWantedV1), e.At);
    }

    /// <summary>Each panel's role and module (Sudio.Docs#128), onto the panel it names.</summary>
    private void HandleStoryboardModulesV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<StoryboardModulesV1>();
        if (!LoadStoryboard(ctx, tenant, nameof(StoryboardModulesV1), out var doc, out var board)) return;
        var changed = false;
        foreach (var said in e.Panels)
        {
            if (PanelAtPlace(board, said.Index) is not { } panel) continue;
            var (role, module) = (Said(said.Role)?.Trim(), Said(said.Module)?.Trim());
            if (panel.Role == role && panel.Module == module) continue;
            (panel.Role, panel.Module) = (role, module);
            changed = true;
        }
        if (changed) PutStoryboard(doc, board, tenant, nameof(StoryboardModulesV1), e.At);
    }

    private void HandleStoryboardContinuityV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<StoryboardContinuityV1>();
        if (!LoadStoryboard(ctx, tenant, nameof(StoryboardContinuityV1), out var doc, out var board)) return;
        var changed = false;
        foreach (var held in e.Panels)
        {
            var text = Said(held.Continuity)?.Trim();
            if (PanelAtPlace(board, held.Index) is not { } panel || text is null || panel.Continuity == text) continue;
            panel.Continuity = text;
            changed = true;
        }
        if (changed) PutStoryboard(doc, board, tenant, nameof(StoryboardContinuityV1), e.At);
    }

    private void HandleStoryboardPanelsApprovedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<StoryboardPanelsApprovedV1>();
        if (!LoadStoryboard(ctx, tenant, nameof(StoryboardPanelsApprovedV1), out var doc, out var board)) return;
        foreach (var panel in board.Panels.Where(p => e.Indexes.Contains(PlaceOf(p))))
            (panel.ApprovedAt, panel.ApprovedBy) = e.Approved ? (e.At, ctx.SenderId) : ((DateTime?)null, (string?)null);
        PutStoryboard(doc, board, tenant, nameof(StoryboardPanelsApprovedV1), e.At);
    }

    private void HandleStoryboardApprovedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<StoryboardApprovedV1>();
        if (!LoadStoryboard(ctx, tenant, nameof(StoryboardApprovedV1), out var doc, out var board)) return;
        (board.ApprovedAt, board.ApprovedBy) = e.Approved ? (e.At, ctx.SenderId) : ((DateTime?)null, (string?)null);
        PutStoryboard(doc, board, tenant, nameof(StoryboardApprovedV1), e.At);
    }

    private void HandleStoryboardPanelCommentedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<StoryboardPanelCommentedV1>();
        if (!LoadStoryboard(ctx, tenant, nameof(StoryboardPanelCommentedV1), out var doc, out var board)) return;
        if (PanelAtPlace(board, e.Index) is not { } panel || Said(e.Text)?.Trim() is not { Length: > 0 } text) return;
        // A redelivery is the same comment at the same instant: kept once.
        if (panel.Comments?.Any(c => c.At == e.At && c.Text == text) == true) return;
        (panel.Comments ??= []).Add(new PanelCommentEntry { Text = text, At = e.At, By = ctx.SenderId });
        PutStoryboard(doc, board, tenant, nameof(StoryboardPanelCommentedV1), e.At);
    }

    /// <summary>
    /// A new version's panels left as they were carry the earlier board's approvals and comments (Sudio.Docs#127): read off the earlier
    /// board's document, panel by panel. A panel the version changed carries neither: its approval is cleared, its comments answered.
    /// </summary>
    private void HandleStoryboardPanelsCarriedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<StoryboardPanelsCarriedV1>();
        if (!LoadStoryboard(ctx, tenant, nameof(StoryboardPanelsCarriedV1), out var doc, out var board)) return;
        if (!LoadAsset(StoryboardAssetId(e.FromStoryboardId), tenant, nameof(StoryboardPanelsCarriedV1), out var earlierDoc)) return;
        var earlier = Flat.Parse<StoryboardFacts>(earlierDoc.StoryboardJson) ?? new StoryboardFacts();
        var changed = false;
        foreach (var carried in e.Panels)
        {
            // The earlier panel by its position on that board, as the edge read it (KeepFromPanel), never its place: the two differ once it changed.
            if (PanelAtPlace(board, carried.Index) is not { } panel || earlier.Panels.FirstOrDefault(p => p.Index == carried.FromIndex) is not { } from) continue;
            if (from.ApprovedAt is null && (from.Comments is null || from.Comments.Count == 0)) continue;
            (panel.ApprovedAt, panel.ApprovedBy, panel.Comments) = (from.ApprovedAt, from.ApprovedBy, from.Comments is { Count: > 0 } c ? [.. c] : null);
            changed = true;
        }
        if (changed) PutStoryboard(doc, board, tenant, nameof(StoryboardPanelsCarriedV1), e.At);
    }

    // ── A change of panels on the board's own stream (2026-10-23, Sudio.Docs#144) ──────────────────────────────────────────────────────
    // The ONE board document changes in place, panel by panel, and the page hears AssetChanged: every panel it does not touch keeps its
    // words, its picture and its picture's address. A panel whose words or picture change reads as not approved (its comments stay), and the
    // board approved as a whole does too. The board counts its revision and when it changed, for the readers that ask.

    /// <summary>write-panels: each part sent onto its panel (an empty one clears it). Told twice, nothing changes and nothing is written.</summary>
    private void HandleStoryboardPanelsWrittenV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<StoryboardPanelsWrittenV1>();
        if (!LoadStoryboard(ctx, tenant, nameof(StoryboardPanelsWrittenV1), out var doc, out var board)) return;
        var changed = false;
        foreach (var w in e.Panels)
        {
            if (PanelAtPlace(board, w.Index) is not { } panel) continue;
            var was = (panel.Shows, panel.Words, panel.Camera, panel.Timing, panel.Continuity, panel.Role, panel.Module);
            if (Said(w.Shows)?.Trim() is { } shows) panel.Shows = shows;
            (panel.Words, panel.Camera, panel.Timing, panel.Continuity, panel.Role, panel.Module) =
                (PartOf(w.Words, panel.Words), PartOf(w.Camera, panel.Camera), PartOf(w.Timing, panel.Timing), PartOf(w.Continuity, panel.Continuity), PartOf(w.Role, panel.Role), PartOf(w.Module, panel.Module));
            if (was == (panel.Shows, panel.Words, panel.Camera, panel.Timing, panel.Continuity, panel.Role, panel.Module)) continue;
            (panel.ApprovedAt, panel.ApprovedBy) = (null, null);
            changed = true;
        }
        if (!changed) return;
        ChangedInPlace(board, e.At);
        PutStoryboard(doc, board, tenant, nameof(StoryboardPanelsWrittenV1), e.At);
    }

    /// <summary>A part as a change sends it: null leaves the panel's as it is, a blank one clears it.</summary>
    private static string? PartOf(string? sent, string? was) => sent is null ? was : Said(sent)?.Trim();

    /// <summary>
    /// draw-panels: each panel pending again at its new revision, under its new key, with its words as drawn; the picture it replaces is
    /// dated for the janitor (no event: the read model knows which picture a panel shows). The board is being drawn again: the supervisor
    /// checks it, and the page waits for this round alone. Told twice (the revision kept already), nothing changes.
    /// </summary>
    private void HandleStoryboardPanelsRedrawnV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<StoryboardPanelsRedrawnV1>();
        if (!LoadStoryboard(ctx, tenant, nameof(StoryboardPanelsRedrawnV1), out var doc, out var board)) return;
        var drawing = 0;
        foreach (var r in e.Panels)
        {
            if (PanelAtPlace(board, r.Index) is not { } panel || panel.Revision >= r.Revision) continue;
            RetirePicture(panel, tenant, e.At);
            if (panel.Status == "ready") board.Drawn--;
            else if (panel.Status == "failed") board.Failed--;
            (panel.Revision, panel.StorageKey, panel.Status, panel.Reason) = (r.Revision, r.StorageKey, "pending", null);
            (panel.Shows, panel.Words, panel.Camera, panel.Timing, panel.Continuity, panel.Role, panel.Module) =
                (r.Shows, Said(r.Words), Said(r.Camera), Said(r.Timing), Said(r.Continuity)?.Trim(), Said(r.Role)?.Trim(), Said(r.Module)?.Trim());
            (panel.ApprovedAt, panel.ApprovedBy) = (null, null);
            drawing++;
        }
        if (drawing == 0) return;
        DrawingAgain(doc, board, e.Provider, e.Model, drawing, "draw-panels", nameof(StoryboardPanelsRedrawnV1), e.At);
        PutStoryboard(doc, board, tenant, nameof(StoryboardPanelsRedrawnV1), e.At);
    }

    /// <summary>move-panel: the panels moved, in their order, the first at position To among the panels left; every panel renumbered by its position.</summary>
    private void HandleStoryboardPanelsMovedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<StoryboardPanelsMovedV1>();
        if (!LoadStoryboard(ctx, tenant, nameof(StoryboardPanelsMovedV1), out var doc, out var board)) return;
        var moved = e.Indexes.Select(i => PanelAtPlace(board, i)).OfType<StoryboardPanelEntry>().ToList();
        if (moved.Count == 0) return;
        var rest = board.Panels.Where(p => !moved.Contains(p)).ToList();
        rest.InsertRange(Math.Clamp(e.To, 0, rest.Count), moved);
        // Told twice, the order is as it was: nothing written.
        if (rest.SequenceEqual(board.Panels)) return;
        board.Panels = rest;
        Renumber(board);
        ChangedInPlace(board, e.At);
        PutStoryboard(doc, board, tenant, nameof(StoryboardPanelsMovedV1), e.At);
    }

    /// <summary>remove-panel: the panels off the board, their pictures dated for the janitor; the rest renumbered by their position.</summary>
    private void HandleStoryboardPanelsRemovedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<StoryboardPanelsRemovedV1>();
        if (!LoadStoryboard(ctx, tenant, nameof(StoryboardPanelsRemovedV1), out var doc, out var board)) return;
        var gone = e.Indexes.Select(i => PanelAtPlace(board, i)).OfType<StoryboardPanelEntry>().ToList();
        if (gone.Count == 0) return;
        foreach (var panel in gone)
        {
            RetirePicture(panel, tenant, e.At);
            if (panel.Status == "ready") board.Drawn--;
            else if (panel.Status == "failed") board.Failed--;
        }
        board.Panels = [.. board.Panels.Where(p => !gone.Contains(p))];
        Renumber(board);
        ChangedInPlace(board, e.At);
        PutStoryboard(doc, board, tenant, nameof(StoryboardPanelsRemovedV1), e.At);
    }

    /// <summary>add-panel: the new panel at its position, pending under its key, at its own place and id; the board is being drawn again, for that panel.</summary>
    private void HandleStoryboardPanelAddedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<StoryboardPanelAddedV1>();
        if (!LoadStoryboard(ctx, tenant, nameof(StoryboardPanelAddedV1), out var doc, out var board)) return;
        if (PanelAtPlace(board, e.Index) is not null) return;   // told twice
        board.Panels.Insert(Math.Clamp(e.Position, 0, board.Panels.Count), new StoryboardPanelEntry
        {
            Slot = e.Index, PanelId = PanelIdOf(ctx.CorrelationId, e.Index), Shows = e.Shows, Words = Said(e.Words), Camera = Said(e.Camera), Timing = Said(e.Timing),
            Continuity = Said(e.Continuity)?.Trim(), Role = Said(e.Role)?.Trim(), Module = Said(e.Module)?.Trim(), Status = "pending", StorageKey = e.StorageKey,
            FrameAssetId = Said(e.FrameAssetId)?.Trim().ToLowerInvariant(), PageUrl = Said(e.PageUrl), PageTitle = Said(e.PageTitle)
        });
        Renumber(board);
        DrawingAgain(doc, board, e.Provider, e.Model, 1, "add-panel", nameof(StoryboardPanelAddedV1), e.At);
        PutStoryboard(doc, board, tenant, nameof(StoryboardPanelAddedV1), e.At);
    }

    /// <summary>The board changed in place: its revision and when, so a reader knows it changed since it read it; approved as a whole, it no longer is.</summary>
    private static void ChangedInPlace(StoryboardFacts board, DateTime at) { board.Revision++; board.ChangedAt = at; board.ApprovedAt = null; board.ApprovedBy = null; }

    /// <summary>A change draws again: the board pending and supervised, by who draws now, and a handling of its own for this round, measured by the panels it draws.</summary>
    private void DrawingAgain(PlatformDoc doc, StoryboardFacts board, string provider, string model, int panels, string command, string eventName, DateTime at)
    {
        doc.Status = "pending"; doc.LastError = null;
        board.Supervised = true; board.Drawing = panels;
        if (Said(provider) is { } who) board.Provider = who;
        if (Said(model) is { } with) board.Model = with;
        ChangedInPlace(board, at);
        var handling = Handlings.Begin(command, at);
        Handlings.Step(handling, eventName, at);
        Estimated(doc, board, handling, at);
    }

    /// <summary>
    /// Each panel keeps its place and its id before a change: on a board from before them, the place is the position it had (never yet
    /// renumbered), and the id is named from it, as a board started since names its own.
    /// </summary>
    private static void KeepPlaces(StoryboardFacts board, string storyboardId)
    {
        foreach (var panel in board.Panels)
        {
            panel.Slot ??= panel.Index;
            panel.PanelId ??= PanelIdOf(storyboardId, panel.Slot.Value);
        }
    }

    private static void Renumber(StoryboardFacts board)
    {
        for (var i = 0; i < board.Panels.Count; i++) board.Panels[i].Index = i;
    }

    /// <summary>
    /// The picture a panel no longer shows (drawn again, or the panel removed) is dated for the janitor, as a superseded render is: no event,
    /// the read model knows which picture a panel shows. Only ever brought forward.
    /// </summary>
    private void RetirePicture(StoryboardPanelEntry panel, string tenant, DateTime at)
    {
        if (string.IsNullOrWhiteSpace(panel.AssetId) || !LoadAsset(panel.AssetId, tenant, nameof(StoryboardPanelsRedrawnV1), out var picture)) return;
        panel.AssetId = null; panel.ContentType = null; panel.Bytes = null; panel.Width = null; panel.Height = null;
        if (picture.PurgedAt is not null || picture.ExpiresAt is { } x && x <= at) return;
        picture.ExpiresAt = at; picture.Applies = at;
        PutAsset(picture, tenant, nameof(StoryboardPanelsRedrawnV1), at);
    }

    private bool LoadStoryboard(EventContext ctx, string tenant, string eventName, out PlatformDoc doc, out StoryboardFacts board)
    {
        board = null!;
        if (!LoadAsset(StoryboardAssetId(ctx.CorrelationId), tenant, eventName, out doc)) return false;
        board = Flat.Parse<StoryboardFacts>(doc.StoryboardJson) ?? new StoryboardFacts();
        // A board from before places and ids takes them at whatever fold it meets next (Sudio.Docs#144), written with that fold.
        KeepPlaces(board, ctx.CorrelationId);
        return true;
    }

    /// <summary>The panel a fact names, still pending. One the board never planned, or one already drawn or failed, is a gap: logged, and the counts and the size stay true.</summary>
    private bool LoadPendingPanel(EventContext ctx, string tenant, int index, string eventName, out PlatformDoc doc, out StoryboardFacts board, out StoryboardPanelEntry panel)
    {
        panel = null!;
        if (!LoadStoryboard(ctx, tenant, eventName, out doc, out board)) return false;
        var found = PanelAtPlace(board, index);
        if (found is { Status: "pending" }) { panel = found; return true; }
        Logger.LogError("{Event} for panel {Index} of {Id}, which is {State}: not folded", eventName, index, doc.Id, found?.Status ?? "not planned");
        return false;
    }

    private void PutStoryboard(PlatformDoc doc, StoryboardFacts board, string tenant, string eventName, DateTime at)
    {
        doc.StoryboardJson = Flat.Json(board);
        PutAsset(doc, tenant, eventName, at);
    }

    // ── the handling a person waits for (2026-10-08, Synion.Docs#83) ─────────

    private const string DesignStoryboard = "design-storyboard";
    private const string DeriveKeyframes = "derive-keyframes";
    private const string SheetKey = "sheet";

    /// <summary>The k-th panel to settle, drawn or failed (they land in any order): what runs are compared by. Read after the board counted it.</summary>
    private static string PanelKey(StoryboardFacts board) => $"panel#{board.Drawn + board.Failed}";

    /// <summary>A step of the studio's own job (its waits): the board's handling takes it and the page hears it.</summary>
    private void StoryboardStepped(JsonElement metadata, string eventName, DateTime at)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        if (!LoadStoryboard(ctx, tenant, eventName, out var doc, out var board)) return;
        if (!Stepped(doc, board, eventName, at)) return;
        PutStoryboard(doc, board, tenant, eventName, at);
    }

    /// <summary>
    /// A check read the design still going (2026-10-08): no new step, the time it was read and the estimate read again, and the page hears
    /// it, so the person sees the wait is watched. A board from before the handlings has nothing to say it on.
    /// </summary>
    private void StoryboardStill(JsonElement metadata, string eventName, DateTime at)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        if (!LoadStoryboard(ctx, tenant, eventName, out var doc, out var board)) return;
        // A reading older than the one kept, or one after the end, is no news: nothing estimated, written or told (Copilot's review).
        if (Flat.Parse<HandlingFacts>(doc.HandlingJson) is not { } h || !Handlings.Still(h, eventName, at)) return;
        Estimated(doc, board, h, at);
        PutStoryboard(doc, board, tenant, eventName, at);
    }

    /// <summary>
    /// A fact of the design as its handling's next step, and the estimate read again at it; false when it was no new step (told twice: the
    /// estimate is not read again at the replay's old moment, Copilot's review). A board from before the handlings is left as it is.
    /// </summary>
    private bool Stepped(PlatformDoc doc, StoryboardFacts board, string eventName, DateTime at, int? index = null, string? key = null)
    {
        if (Flat.Parse<HandlingFacts>(doc.HandlingJson) is not { } h || !Handlings.Step(h, eventName, at, index, key)) return false;
        Estimated(doc, board, h, at);
        return true;
    }

    /// <summary>
    /// The design's ending event: its handling over, and a completed one kept as a run the next boards of its drawer are estimated by. A board
    /// that failed, or that was given up at its deadline, says nothing of how long a board takes and is not kept.
    /// </summary>
    private void Ended(PlatformDoc doc, StoryboardFacts board, string eventName, DateTime at, string status)
    {
        if (Flat.Parse<HandlingFacts>(doc.HandlingJson) is not { } h || h.Status != Handlings.Running) return;
        Handlings.End(h, eventName, at, status);
        doc.HandlingJson = Flat.Json(h);
        var abandoned = board.Panels.Any(p => Abandoned(p.Reason)) || Abandoned(board.CastSheet?.Reason);
        if (status != Handlings.Completed || abandoned) return;
        var (history, runs) = HistoryOf(h.Command, board.Model);
        Handlings.Keep(runs, Handlings.RunOf(h, ShapeOf(board), board.Drawing ?? board.Panels.Count));
        history.HistoryJson = Flat.Json(runs); history.Applies = at; history.UpdatedAt = at;
        Indexer.Index(history, PlatformTenantId);
    }

    private static bool Abandoned(string? reason) => reason?.StartsWith("DESIGN_ABANDONED", StringComparison.Ordinal) == true;

    /// <summary>A board's shape as runs are compared by: whether the studio draws the people first (a sheet adds its own step).</summary>
    private static string ShapeOf(StoryboardFacts board) => board.Drawing is null && board.CastSheet is { Status: not "given" } ? SheetKey : string.Empty;

    /// <summary>
    /// The estimate read at this fact from the runs of the same command and drawer, nearest shape first; then the handling on the document.
    /// The studio's own drawer is compared only with the runs that told the GPU wait (the owner, 2026-10-08): its boards from before that
    /// reported every panel at the end, and before the weights were baked into the image took up to 23 minutes, so neither says how long
    /// one takes now. A provider's board has no such wait and reads all of its runs.
    /// </summary>
    private void Estimated(PlatformDoc doc, StoryboardFacts board, HandlingFacts h, DateTime at)
    {
        var (_, runs) = HistoryOf(h.Command, board.Model);
        var like = string.Equals(board.Provider, StudioDrawer, StringComparison.OrdinalIgnoreCase)
            ? runs.Where(r => r.Steps.Any(s => s.Key == nameof(StoryboardWaitingForGpuV1))).ToList()
            : runs;
        h.Estimate = Handlings.Estimate(h, Handlings.Nearest(like, ShapeOf(board), board.Drawing ?? board.Panels.Count), at);
        doc.HandlingJson = Flat.Json(h);
    }

    /// <summary>The provider name of the studio's own drawer (Synion.Generator's Shoots.Provider).</summary>
    private const string StudioDrawer = "synion";

    /// <summary>The history of one command and drawer, in the platform's partition: the document (new when there is none yet) and its runs.</summary>
    private (PlatformDoc Doc, List<HandlingRun> Runs) HistoryOf(string command, string drawer)
    {
        var id = $"history://{command}/{drawer}".Trim().ToLowerInvariant();
        if (_dataReader.TryGet(id, PlatformTenantId, out var found) && found.DocType == DocTypes.HandlingHistory)
            return (found, Flat.Parse<List<HandlingRun>>(found.HistoryJson) ?? []);
        return (new PlatformDoc { Id = id, DocType = DocTypes.HandlingHistory, CorrelationId = id, TenantId = PlatformTenantId, Kind = command, Name = drawer }, []);
    }

    /// <summary>Optional words as said: blank is nothing said.</summary>
    private static string? Said(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;

    private void HandleRenderFailedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out _, out var tenant)) return;
        var e = data.ToEvent<RenderFailedV1>();
        if (!LoadAsset(e.AssetId, tenant, nameof(RenderFailedV1), out var doc)) return;
        doc.Status = "failed"; doc.LastError = e.Reason;
        RenderEnded(doc, nameof(RenderFailedV1), e.FailedAt, Handlings.Failed);
        PutAsset(doc, tenant, nameof(RenderFailedV1), e.FailedAt);
    }

    // ── Script (ScreenWriting) ────────────────────────────────────────────────

    private void HandleScriptRequestedV1(JsonElement data, JsonElement metadata) => ScriptRequested(data.ToEvent<ScriptRequestedV1>(), null, metadata, nameof(ScriptRequestedV1));

    /// <summary>A script written from what is SAID as well (2026-10-16, Sudio.Docs#30): as V1, the transcript it was given kept as its source.</summary>
    private void HandleScriptRequestedV2(JsonElement data, JsonElement metadata)
    {
        var e = data.ToEvent<ScriptRequestedV2>();
        ScriptRequested(e, string.IsNullOrWhiteSpace(e.TranscriptAssetId) ? null : e.TranscriptAssetId.Trim().ToLowerInvariant(), metadata, nameof(ScriptRequestedV2));
    }

    private void ScriptRequested(ScriptRequestedV1 e, string? transcriptAssetId, JsonElement metadata, string eventName)
    {
        var ctx = EventContext.From(metadata);
        var tenant = ctx.TenantId ?? e.TenantId.ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(tenant)) { Logger.LogError("{Event} {Id} carries no tenant", eventName, ctx.CorrelationId); return; }
        var doc = new PlatformDoc
        {
            Id = ctx.CorrelationId, DocType = DocTypes.Script, CorrelationId = ctx.CorrelationId, TenantId = tenant, Applies = e.RequestedAt,
            ProjectId = e.ProjectId, CaptureId = e.CaptureId, Intent = e.Intent, Language = string.IsNullOrWhiteSpace(e.Language) ? "en" : e.Language,
            Tone = e.Tone, Status = "pending", ScenesJson = "[]", CreatedAt = e.RequestedAt, UpdatedAt = e.RequestedAt,
            // The transcript the writer read beside the steps: what this script was written from.
            SourceAssetId = transcriptAssetId
        };
        // Waited for like every command (Synion.Docs#83, slice C): estimated from the scripts before it written over about as many steps.
        doc.HandlingJson = Flat.Json(BeginHandling(DraftScript, ScreenWriter, eventName, e.RequestedAt, StepsOfCapture(doc)));
        Indexer.Index(doc, tenant);
        TellScript(doc, eventName, e.RequestedAt);
    }

    private const string DraftScript = "draft-script", ScreenWriter = "screenwriter";

    /// <summary>The steps of the recording a script is written over, the size its runs are compared by; 0 when the recording is not read.</summary>
    private int StepsOfCapture(PlatformDoc script) =>
        !string.IsNullOrWhiteSpace(script.CaptureId) && _dataReader.TryGet(script.CaptureId.Trim().ToLowerInvariant(), script.TenantId, out var capture) && capture.DocType == DocTypes.Asset ? StepCount(capture) : 0;

    /// <summary>A script handed over finished (submit-script, 2026-09-16): the document is created READY in one fold, word budgets as for a drafted one.</summary>
    private void HandleScriptSubmittedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<ScriptSubmittedV1>();
        var tenant = ctx.TenantId ?? e.TenantId.ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(tenant)) { Logger.LogError("ScriptSubmittedV1 {Id} carries no tenant", ctx.CorrelationId); return; }
        var doc = new PlatformDoc
        {
            Id = ctx.CorrelationId, DocType = DocTypes.Script, CorrelationId = ctx.CorrelationId, TenantId = tenant, Applies = e.SubmittedAt,
            ProjectId = e.ProjectId, CaptureId = e.CaptureId, Intent = e.Intent, Language = string.IsNullOrWhiteSpace(e.Language) ? "en" : e.Language,
            Tone = e.Tone, Status = "ready", CreatedAt = e.SubmittedAt, ReadyAt = e.SubmittedAt, UpdatedAt = e.SubmittedAt,
            ScenesJson = Flat.Json(e.Scenes.OrderBy(s => s.Index).Select(s => new SceneEntry { Index = s.Index, Title = s.Title, InMs = s.InMs, OutMs = s.OutMs, Narration = s.Narration, EmphasisStep = s.EmphasisStep, EmphasisSteps = s.EmphasisSteps is { Count: > 1 } ? s.EmphasisSteps : null, CaptureId = s.CaptureId, WordBudget = WordBudget(s.InMs, s.OutMs), Voice = s.Voice, Profile = s.Profile, Caption = s.Caption, Role = s.Role, Module = s.Module }).ToList())
        };
        Indexer.Index(doc, tenant);
        TellScript(doc, nameof(ScriptSubmittedV1), e.SubmittedAt);
    }

    private void FoldScript<TEvent>(JsonElement data, JsonElement metadata, Action<PlatformDoc, TEvent> apply, Action<PlatformDoc, string>? then = null)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        if (!Load(ctx.CorrelationId, tenant, DocTypes.Script, typeof(TEvent).Name, out var doc)) return;
        apply(doc, data.ToEvent<TEvent>());
        doc.Applies = doc.UpdatedAt ?? ctx.Applies;
        Indexer.Index(doc, tenant);
        TellScript(doc, typeof(TEvent).Name, doc.Applies);
        then?.Invoke(doc, tenant);
    }

    // ── Session (Capturing) ───────────────────────────────────────────────────

    private void HandleSessionRequestedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<SessionRequestedV1>();
        var tenant = ctx.TenantId ?? e.TenantId.ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(tenant)) { Logger.LogError("SessionRequestedV1 {Id} carries no tenant", ctx.CorrelationId); return; }
        var doc = new PlatformDoc
        {
            Id = ctx.CorrelationId, DocType = DocTypes.Session, CorrelationId = ctx.CorrelationId, TenantId = tenant, Applies = e.RequestedAt,
            ProjectId = e.ProjectId, Origin = e.Origin, Status = "pending", RoomUrl = e.RoomUrl, RequestedAt = e.RequestedAt, RoomExpiresAt = e.RoomExpiresAt
        };
        Indexer.Index(doc, tenant);
        TellSession(doc, nameof(SessionRequestedV1), e.RequestedAt);
    }

    private void FoldSession<TEvent>(JsonElement data, JsonElement metadata, Action<PlatformDoc, TEvent> apply, Func<TEvent, DateTime> appliesOf)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        if (!Load(ctx.CorrelationId, tenant, DocTypes.Session, typeof(TEvent).Name, out var doc)) return;
        var e = data.ToEvent<TEvent>();
        apply(doc, e);
        doc.Applies = appliesOf(e);
        Indexer.Index(doc, tenant);
        TellSession(doc, typeof(TEvent).Name, doc.Applies);
    }

    // ── UserProfile (Accounting: ManagingIndividual, id = the tenant) ─────────

    private void HandleIndividualOnboardedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<IndividualOnboardedV1>();
        var tenant = AccountOf(ctx);
        var doc = new PlatformDoc
        {
            Id = tenant, DocType = DocTypes.UserProfile, CorrelationId = tenant, TenantId = tenant, Applies = ctx.Applies == default ? e.BillingStart : ctx.Applies,
            LicenseName = e.License, BillingStart = e.BillingStart, LicenseExpiration = e.LicenseExpiration,
            Email = string.IsNullOrWhiteSpace(e.Email) ? null : e.Email, FeaturesJson = Flat.Json(e.Features ?? []), ApiKeyLabel = string.Empty
        };
        Indexer.Index(doc, tenant);
        TellProfile(tenant, nameof(IndividualOnboardedV1), doc.Applies);
        Logger.LogDebug("{Event} '{Id}' (index: '{Index}')", nameof(IndividualOnboardedV1), doc.Id, Indexer.IndexName);
    }

    private void HandleApiKeyGeneratedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<ApiKeyGeneratedV1>();
        var tenant = AccountOf(ctx);
        if (!Load(tenant, tenant, DocTypes.UserProfile, nameof(ApiKeyGeneratedV1), out var doc)) return;
        var at = e.GeneratedAt != default ? e.GeneratedAt : ctx.Applies;
        doc.Hash = e.Hash; doc.ApiKeyLabel = e.Label ?? string.Empty; doc.ApiKeyGeneratedAt = at; doc.Applies = at;
        Indexer.Index(doc, tenant);
        TellProfile(tenant, nameof(ApiKeyGeneratedV1), at);
        _publisherService.EndAgentConnections(tenant, LiveProcessingStarted);   // the key it replaced opens nothing any more
    }

    private void HandleApiKeyRevokedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<ApiKeyRevokedV1>();
        var tenant = AccountOf(ctx);
        if (!Load(tenant, tenant, DocTypes.UserProfile, nameof(ApiKeyRevokedV1), out var doc)) return;
        doc.Hash = null; doc.ApiKeyLabel = string.Empty; doc.ApiKeyGeneratedAt = null; doc.Applies = e.RevokedAt;
        Indexer.Index(doc, tenant);
        TellProfile(tenant, nameof(ApiKeyRevokedV1), e.RevokedAt);
        _publisherService.EndAgentConnections(tenant, LiveProcessingStarted);
    }

    /// <summary>
    /// The account is closed, and everything it holds follows in ONE place: the profile leaves the admin list, every
    /// project closes, and every asset becomes due for removal AT ONCE — not on the thirty-day clock an archive
    /// starts, because closing is deliberate. The janitor does the deleting, as it does for everything else; the docs
    /// stay so it can still find the files. Nothing here deletes bytes: an order that dropped the record first would
    /// strand every file it names, with nothing left that knows where they are.
    /// </summary>
    private void HandleAccountClosedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<AccountClosedV1>();
        var tenant = AccountOf(ctx);

        if (Load(tenant, tenant, DocTypes.UserProfile, nameof(AccountClosedV1), out var profile))
        {
            _publisherService.EndAgentConnections(tenant, LiveProcessingStarted);
            profile.ClosedAt = e.ClosedAt; profile.ClosedReason = e.Reason;
            profile.Hash = null; profile.ApiKeyLabel = string.Empty; profile.ApiKeyGeneratedAt = null;
            profile.Applies = e.ClosedAt;
            Indexer.Index(profile, tenant);
            TellProfile(tenant, nameof(AccountClosedV1), e.ClosedAt);
        }

        var projects = _dataReader.GetByTenant(DocTypes.Project, tenant)
            .Where(p => !string.Equals(p.Status, "archived", StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var p in projects) { p.Status = "archived"; p.ArchivedAt = e.ClosedAt; p.UpdatedAt = e.ClosedAt; p.Applies = e.ClosedAt; }
        if (projects.Count > 0) Indexer.IndexMany(projects, tenant);

        var productions = _dataReader.GetByTenant(DocTypes.Production, tenant)
            .Where(p => !string.Equals(p.Status, "archived", StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var p in productions) { p.Status = "archived"; p.ArchivedAt = e.ClosedAt; p.UpdatedAt = e.ClosedAt; p.Applies = e.ClosedAt; }
        if (productions.Count > 0) Indexer.IndexMany(productions, tenant);

        // Due NOW: an expiry is only ever brought forward, so a file already dated sooner keeps its own date.
        var assets = _dataReader.GetByTenant(DocTypes.Asset, tenant)
            .Where(a => a.PurgedAt is null && (a.ExpiresAt is null || a.ExpiresAt > e.ClosedAt)).ToList();
        foreach (var a in assets) { a.ExpiresAt = e.ClosedAt; a.Applies = e.ClosedAt; }
        if (assets.Count > 0) Indexer.IndexMany(assets, tenant);

        // What the account SAID needs no stamp: the studio's support view asks whether the ACCOUNT is closed, which is
        // true of messages written before any of this existed as well. One rule, in one place.
        Logger.LogInformation("Account {Tenant} closed: {Projects} project(s) and {Productions} production(s) archived, {Assets} file(s) due for removal",
            tenant, projects.Count, productions.Count, assets.Count);
    }

    /// <summary>The account's voice profiles as one JSON object (2026-09-22): the entry REPLACES the key's (a set is the whole profile) or removes it (null); no entries = no field.</summary>
    private static string? WithVoiceProfile(string? json, string key, VoiceProfileEntry? entry)
    {
        var profiles = Flat.Parse<Dictionary<string, VoiceProfileEntry>>(json) ?? new Dictionary<string, VoiceProfileEntry>(StringComparer.Ordinal);
        if (entry is null) profiles.Remove(key); else profiles[key] = entry;
        return profiles.Count == 0 ? null : Flat.Json(profiles);
    }

    /// <summary>The account's provider keys are one flat JSON object: a set puts (or replaces) the provider's entry, a clear removes it; no keys left = no field.</summary>
    private static string? WithProviderKey(string? json, string provider, ModelProviderKeyEntry? entry)
    {
        var keys = Flat.Parse<Dictionary<string, ModelProviderKeyEntry>>(json) ?? new Dictionary<string, ModelProviderKeyEntry>(StringComparer.Ordinal);
        if (entry is null) keys.Remove(provider); else keys[provider] = entry;
        return keys.Count == 0 ? null : Flat.Json(keys);
    }

    /// <summary>The account's feature settings are one flat JSON object feature → name → value: a set puts (or replaces) the value, a clear removes the name, a feature left with none goes; none left = no field.</summary>
    private static string? WithFeatureSetting(string? json, string feature, string name, string? value)
    {
        var features = Flat.Parse<Dictionary<string, Dictionary<string, string>>>(json) ?? new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        if (!features.TryGetValue(feature, out var settings)) features[feature] = settings = new Dictionary<string, string>(StringComparer.Ordinal);
        if (value is null) settings.Remove(name); else settings[name] = value;
        if (settings.Count == 0) features.Remove(feature);
        return features.Count == 0 ? null : Flat.Json(features);
    }

    /// <summary>A fact about the account folded onto its profile; the tenant hears TenantProfileChanged. The ciphertext lands here and only the Api reads it.</summary>
    private void FoldProfile<TEvent>(JsonElement data, JsonElement metadata, Action<PlatformDoc, TEvent> apply, Func<TEvent, DateTime> appliesOf)
    {
        var ctx = EventContext.From(metadata);
        var tenant = AccountOf(ctx);
        if (!Load(tenant, tenant, DocTypes.UserProfile, typeof(TEvent).Name, out var doc)) return;
        var e = data.ToEvent<TEvent>();
        apply(doc, e);
        doc.Applies = appliesOf(e);
        Indexer.Index(doc, tenant);
        TellProfile(tenant, typeof(TEvent).Name, doc.Applies);
    }

    // ── Publication (Synion.Publisher: Publishing, id = the publication id) ──

    private void HandlePublicationRequestedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<PublicationRequestedV1>();
        var tenant = ctx.TenantId ?? e.TenantId.ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(tenant)) { Logger.LogError("PublicationRequestedV1 {Id} carries no tenant", ctx.CorrelationId); return; }
        var doc = new PlatformDoc
        {
            Id = ctx.CorrelationId, DocType = DocTypes.Publication, CorrelationId = ctx.CorrelationId, TenantId = tenant, Applies = e.RequestedAt,
            ProjectId = e.ProjectId, ProductionId = e.ProductionId, AssetId = e.AssetId, Destination = e.Destination, ChannelId = e.ChannelId,
            Name = e.Title, Description = e.Description, TagsJson = Flat.Json(e.Tags ?? []), Privacy = e.Privacy, CategoryId = e.CategoryId, PublishAt = e.PublishAt,
            Status = "pending", CreatedAt = e.RequestedAt, UpdatedAt = e.RequestedAt
        };
        // Waited for like every command (Synion.Docs#83, slice C): estimated from the uploads before it of about as many minutes of video.
        doc.HandlingJson = Flat.Json(BeginHandling(PublishToYouTube, Publisher, nameof(PublicationRequestedV1), e.RequestedAt, MinutesOf(doc)));
        Indexer.Index(doc, tenant);
        TellPublication(doc, nameof(PublicationRequestedV1), e.RequestedAt);
    }

    private const string PublishToYouTube = "publish-to-youtube", Publisher = "publisher";

    /// <summary>The minutes of the render a publication uploads, the size its runs are compared by; 0 when the render is not read.</summary>
    private int MinutesOf(PlatformDoc publication) =>
        !string.IsNullOrWhiteSpace(publication.AssetId) && _dataReader.TryGet(publication.AssetId.Trim().ToLowerInvariant(), publication.TenantId!, out var render) && render.DocType == DocTypes.Asset ? Minutes(render.DurationSeconds) : 0;

    /// <summary>The video is on the host: the publication reads published and the RENDER's row links out (ExternalUrl on the asset, AssetChanged told).</summary>
    private void HandlePublicationCompletedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        if (!Load(ctx.CorrelationId, ctx.TenantId ?? string.Empty, DocTypes.Publication, nameof(PublicationCompletedV1), out var doc)) return;
        var e = data.ToEvent<PublicationCompletedV1>();
        var tenant = doc.TenantId!;
        doc.Status = "published"; doc.ExternalId = e.VideoId; doc.ExternalUrl = e.Url; doc.Privacy = e.Privacy; doc.ReadyAt = e.CompletedAt; doc.UpdatedAt = e.CompletedAt; doc.LastError = null; doc.Applies = e.CompletedAt;
        EndHandling(doc, Publisher, nameof(PublicationCompletedV1), e.CompletedAt, Handlings.Completed, MinutesOf(doc));
        Indexer.Index(doc, tenant);
        TellPublication(doc, nameof(PublicationCompletedV1), e.CompletedAt);
        if (!string.IsNullOrWhiteSpace(doc.AssetId) && _dataReader.TryGet(doc.AssetId, tenant, out var render) && render.DocType == DocTypes.Asset)
        {
            render.ExternalId = e.VideoId; render.ExternalUrl = e.Url; render.Applies = e.CompletedAt;
            Indexer.Index(render, tenant);
            TellAsset(render, tenant, nameof(PublicationCompletedV1), e.CompletedAt);
        }
    }

    private void FoldPublication<TEvent>(JsonElement data, JsonElement metadata, Action<PlatformDoc, TEvent> apply, Func<TEvent, DateTime> appliesOf)
    {
        var ctx = EventContext.From(metadata);
        if (!Load(ctx.CorrelationId, ctx.TenantId ?? string.Empty, DocTypes.Publication, typeof(TEvent).Name, out var doc)) return;
        var e = data.ToEvent<TEvent>();
        apply(doc, e);
        doc.Applies = appliesOf(e);
        Indexer.Index(doc, doc.TenantId!);
        TellPublication(doc, typeof(TEvent).Name, doc.Applies);
    }

    /// <summary>
    /// The account IS the tenant: `tenant-id` when stamped (every Accounting command stamps it), else the stream key. The
    /// `$correlationId` is only a fallback because it is the COMMAND's correlation: a key issued through an agent registration
    /// (ClaimRegistration) lands on the account stream with the registration id as its correlation.
    /// </summary>
    private static string AccountOf(EventContext ctx) => ctx.TenantId ?? ctx.CorrelationId;

    // ── Support thread (Accounting: ManagingIndividual) ───────────────────────
    // ONE DOCUMENT PER MESSAGE, id = the message id the client minted — never the account's own document
    // (the correlation id IS the UserProfile's id, so a fold that forgot to set Id would clobber the profile).
    // Both kinds live in the account's own partition: a person's thread is theirs, and the platform reads
    // across partitions for the admin's inbox, exactly like the janitor's list.

    private void HandleFeedbackSubmittedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<FeedbackSubmittedV1>();
        var tenant = AccountOf(ctx);
        if (string.IsNullOrWhiteSpace(e.FeedbackId)) return;
        var at = e.SubmittedAt != default ? e.SubmittedAt : ctx.Applies;
        Indexer.Index(new PlatformDoc
        {
            Id = e.FeedbackId,
            DocType = DocTypes.Feedback,
            CorrelationId = ctx.CorrelationId,
            TenantId = tenant,
            Applies = at,
            CreatedAt = at,
            Email = string.IsNullOrWhiteSpace(e.Email) ? null : e.Email,
            Message = e.Message,
            Page = string.IsNullOrWhiteSpace(e.Page) ? null : e.Page,
            // The context and the trail are sub-data: they travel as JSON in one flat field each (the index
            // stays flat, and the Api parses them into the typed view the admin renders).
            ContextJson = e.Context is { Count: > 0 } ? Flat.Json(e.Context) : null,
            TrailJson = e.Trail is { Count: > 0 } ? Flat.Json(e.Trail) : null
        }, tenant);
        TellSupport(tenant, e.FeedbackId, "user", nameof(FeedbackSubmittedV1), at);
        Logger.LogInformation("{Event} '{Id}' on account '{Tenant}' ({Context} context, {Trail} trail)", nameof(FeedbackSubmittedV1), e.FeedbackId, tenant, e.Context?.Count ?? 0, e.Trail?.Count ?? 0);
    }

    private void HandleSupportReplyPostedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<SupportReplyPostedV1>();
        var tenant = AccountOf(ctx);
        if (string.IsNullOrWhiteSpace(e.ReplyId)) return;
        var at = e.PostedAt != default ? e.PostedAt : ctx.Applies;
        Indexer.Index(new PlatformDoc
        {
            Id = e.ReplyId,
            DocType = DocTypes.SupportReply,
            CorrelationId = ctx.CorrelationId,
            TenantId = tenant,
            Applies = at,
            CreatedAt = at,
            Email = string.IsNullOrWhiteSpace(e.Email) ? null : e.Email,
            Message = e.Message,
            SupportAuthorEmail = string.IsNullOrWhiteSpace(e.AuthorEmail) ? null : e.AuthorEmail
        }, tenant);
        TellSupport(tenant, e.ReplyId, "support", nameof(SupportReplyPostedV1), at);
        Logger.LogInformation("{Event} '{Id}' on account '{Tenant}'", nameof(SupportReplyPostedV1), e.ReplyId, tenant);
    }

    /// <summary>An administrator's own answer: the same document as the platform's reply, naming which administrator it was.</summary>
    private void HandleSupportReplyPostedV2(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<SupportReplyPostedV2>();
        var tenant = AccountOf(ctx);
        if (string.IsNullOrWhiteSpace(e.ReplyId)) return;
        var at = e.PostedAt != default ? e.PostedAt : ctx.Applies;
        Indexer.Index(new PlatformDoc
        {
            Id = e.ReplyId,
            DocType = DocTypes.SupportReply,
            CorrelationId = ctx.CorrelationId,
            TenantId = tenant,
            Applies = at,
            CreatedAt = at,
            Email = string.IsNullOrWhiteSpace(e.Email) ? null : e.Email,
            Message = e.Message,
            SupportAuthorEmail = string.IsNullOrWhiteSpace(e.AuthorEmail) ? null : e.AuthorEmail,
            SupportAuthorId = string.IsNullOrWhiteSpace(e.AuthorId) ? null : e.AuthorId
        }, tenant);
        TellSupport(tenant, e.ReplyId, "support", nameof(SupportReplyPostedV2), at);
        Logger.LogInformation("{Event} '{Id}' on account '{Tenant}'", nameof(SupportReplyPostedV2), e.ReplyId, tenant);
    }

    /// <summary>One push per message: the drawer re-reads the thread, and the header's dot lights on an answer of ours.</summary>
    private void TellSupport(string tenant, string messageId, string author, string eventName, DateTime applies) =>
        _publisherService.PublishToTenant(tenant, new SupportMessageChanged { TenantId = tenant, MessageId = messageId, Author = author, Event = eventName, Applies = applies }, LiveProcessingStarted);

    // ── Registration (Accounting: Registering, platform partition) ────────────

    private void HandleRegistrationRequestedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<RegistrationRequestedV1>();
        Indexer.Index(new PlatformDoc
        {
            Id = ctx.CorrelationId, DocType = DocTypes.Registration, CorrelationId = ctx.CorrelationId, TenantId = null, Applies = e.CreatedAt,
            Status = "pending", UserCode = e.UserCode, AgentLabel = e.AgentLabel, Email = e.Email, ExpiresAt = e.ExpiresAt, CreatedAt = e.CreatedAt
        }, PlatformTenantId);
        // Nobody to tell yet: a request has no tenant until a human approves it.
    }

    // ── An administrator's agent (Accounting: AdminRegistering, Administering) ────────────────────────
    // The request is one document by its id, the administrator one by theirs, both in the PLATFORM partition: an
    // administrator owns no account, and the admin site reads them on the admin lane. The user code stays on the
    // request document for the edge to check a decision against; it never travels to a tenant.

    private void HandleAdminRegistrationRequestedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<AdminRegistrationRequestedV1>();
        Indexer.Index(new PlatformDoc
        {
            Id = ctx.CorrelationId, DocType = DocTypes.AdminRegistration, CorrelationId = ctx.CorrelationId, TenantId = null, Applies = e.CreatedAt,
            Status = "pending", UserCode = e.UserCode, AgentLabel = e.AgentLabel, ExpiresAt = e.ExpiresAt, CreatedAt = e.CreatedAt
        }, PlatformTenantId);
    }

    private void FoldAdminRegistration<TEvent>(JsonElement data, JsonElement metadata, Action<PlatformDoc, TEvent> apply, Func<TEvent, DateTime> appliesOf)
    {
        var ctx = EventContext.From(metadata);
        if (!Load(ctx.CorrelationId, PlatformTenantId, DocTypes.AdminRegistration, typeof(TEvent).Name, out var doc)) return;
        var e = data.ToEvent<TEvent>();
        apply(doc, e);
        doc.Applies = appliesOf(e);
        Indexer.Index(doc, PlatformTenantId);
    }

    /// <summary>The administrator's document is born with their first key and kept after: one key, the newest hash.</summary>
    private void HandleAdminKeyIssuedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<AdminKeyIssuedV1>();
        var at = e.IssuedAt != default ? e.IssuedAt : ctx.Applies;
        var doc = _dataReader.TryGet(ctx.CorrelationId, PlatformTenantId, out var found) && found.DocType == DocTypes.Administrator
            ? found
            : new PlatformDoc { Id = ctx.CorrelationId, DocType = DocTypes.Administrator, CorrelationId = ctx.CorrelationId, TenantId = null, AdminId = ctx.CorrelationId, CreatedAt = at };
        doc.Hash = e.Hash; doc.ApiKeyLabel = e.Label ?? string.Empty; doc.ApiKeyGeneratedAt = at; doc.Applies = at;
        if (!string.IsNullOrWhiteSpace(e.Email)) doc.Email = e.Email;
        Indexer.Index(doc, PlatformTenantId);
    }

    private void HandleAdminKeyRevokedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        if (!Load(ctx.CorrelationId, PlatformTenantId, DocTypes.Administrator, nameof(AdminKeyRevokedV1), out var doc)) return;
        var e = data.ToEvent<AdminKeyRevokedV1>();
        doc.Hash = null; doc.ApiKeyLabel = string.Empty; doc.Applies = e.RevokedAt;
        Indexer.Index(doc, PlatformTenantId);
    }

    private void FoldRegistration<TEvent>(JsonElement data, JsonElement metadata, Action<PlatformDoc, TEvent> apply, Func<TEvent, DateTime> appliesOf)
    {
        var ctx = EventContext.From(metadata);
        if (!Load(ctx.CorrelationId, PlatformTenantId, DocTypes.Registration, typeof(TEvent).Name, out var doc)) return;
        var e = data.ToEvent<TEvent>();
        apply(doc, e);
        doc.Applies = appliesOf(e);
        Indexer.Index(doc, PlatformTenantId);
        if (!string.IsNullOrWhiteSpace(doc.TenantId))
        {
            var tenant = doc.TenantId.ToLowerInvariant();
            _publisherService.PublishToTenant(tenant, new RegistrationChanged { TenantId = tenant, Status = doc.Status ?? string.Empty, Event = typeof(TEvent).Name, Applies = doc.Applies }, LiveProcessingStarted);
        }
    }

    // ── Share (Accounting: Sharing, id = the share id, tenant partition) ──────

    /// <summary>
    /// One document per share link, in the TENANT's partition (the Api reads it in real time on every guest request and
    /// refuses a document naming another tenant, so TenantId is always the lowercased owner). The project is touched: its
    /// page lists the links it has out. Nothing of the link travels — no token, no URL; the label stays in the document.
    /// </summary>
    private void HandleProjectSharedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<ProjectSharedV1>();
        var tenant = (ctx.TenantId ?? e.TenantId).Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(tenant)) { Logger.LogError("ProjectSharedV1 {Id} carries no tenant", ctx.CorrelationId); return; }
        var doc = new PlatformDoc
        {
            Id = ctx.CorrelationId, DocType = DocTypes.Share, CorrelationId = ctx.CorrelationId, TenantId = tenant, Applies = e.SharedAt,
            ProjectId = e.ProjectId.Trim().ToLowerInvariant(), Label = string.IsNullOrWhiteSpace(e.Label) ? null : e.Label,
            Status = "live", CreatedAt = e.SharedAt, UpdatedAt = e.SharedAt, ExpiresAt = e.ExpiresAt
        };
        Indexer.Index(doc, tenant);
        TellShare(doc, nameof(ProjectSharedV1), e.SharedAt);
        TouchProject(ctx with { CorrelationId = doc.ProjectId }, tenant, nameof(ProjectSharedV1), e.SharedAt, null);
        Logger.LogDebug("{Event} '{Id}' (index: '{Index}')", nameof(ProjectSharedV1), doc.Id, Indexer.IndexName);
    }

    /// <summary>A production's video link (2026-10-01): the link plays the production's newest ready render.</summary>
    private void HandleProductionSharedV1(JsonElement data, JsonElement metadata)
    {
        var e = data.ToEvent<ProductionSharedV1>();
        ShareByLink(EventContext.From(metadata), e.TenantId, e.ProjectId, e.ProductionId, e.LinkId, e.SharedAt, "production", nameof(ProductionSharedV1));
    }

    /// <summary>A production's storyboard link (2026-10-04): the video link's twin; the page shows the production's newest ready storyboard.</summary>
    private void HandleStoryboardSharedV1(JsonElement data, JsonElement metadata)
    {
        var e = data.ToEvent<StoryboardSharedV1>();
        ShareByLink(EventContext.From(metadata), e.TenantId, e.ProjectId, e.ProductionId, e.LinkId, e.SharedAt, "storyboard", nameof(StoryboardSharedV1));
    }

    /// <summary>
    /// A link to what a production shows (its video, its storyboard): the Share document in the tenant's partition, as for a project,
    /// and a ShareLink document in the PLATFORM's partition under the link id — the public page knows only the key, never the tenant.
    /// The ShareLink is written once and never changes: whether the link still works is the Share document's word.
    /// </summary>
    private void ShareByLink(EventContext ctx, string tenantId, string projectId, string productionId, string linkId, DateTime sharedAt, string kind, string eventName)
    {
        var tenant = (ctx.TenantId ?? tenantId).Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(tenant)) { Logger.LogError("{Event} {Id} carries no tenant", eventName, ctx.CorrelationId); return; }
        var doc = new PlatformDoc
        {
            Id = ctx.CorrelationId, DocType = DocTypes.Share, CorrelationId = ctx.CorrelationId, TenantId = tenant, Applies = sharedAt, Kind = kind,
            ProjectId = projectId.Trim().ToLowerInvariant(), ProductionId = productionId.Trim().ToLowerInvariant(), LinkId = linkId,
            Status = "live", CreatedAt = sharedAt, UpdatedAt = sharedAt
        };
        Indexer.Index(doc, tenant);
        Indexer.Index(new PlatformDoc
        {
            Id = linkId, DocType = DocTypes.ShareLink, CorrelationId = ctx.CorrelationId, TenantId = tenant, ShareId = doc.Id, LinkId = linkId,
            CreatedAt = sharedAt, Applies = sharedAt
        }, PlatformTenantId);
        TellShare(doc, eventName, sharedAt);
        TouchProject(ctx with { CorrelationId = doc.ProjectId }, tenant, eventName, sharedAt, null);
        Logger.LogDebug("{Event} '{Id}' (index: '{Index}')", eventName, doc.Id, Indexer.IndexName);
    }

    private void FoldShare<TEvent>(JsonElement data, JsonElement metadata, Action<PlatformDoc, TEvent> apply, Func<TEvent, DateTime> appliesOf)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        tenant = tenant.ToLowerInvariant();
        if (!Load(ctx.CorrelationId, tenant, DocTypes.Share, typeof(TEvent).Name, out var doc)) return;
        var e = data.ToEvent<TEvent>();
        apply(doc, e);
        doc.Applies = appliesOf(e);
        Indexer.Index(doc, tenant);
        TellShare(doc, typeof(TEvent).Name, doc.Applies);
        if (doc.ProjectId is { Length: > 0 } project) TouchProject(ctx with { CorrelationId = project }, tenant, typeof(TEvent).Name, doc.Applies, null);
    }

    private void TellShare(PlatformDoc doc, string eventName, DateTime applies) =>
        _publisherService.PublishToTenant(doc.TenantId!, new ShareChanged { TenantId = doc.TenantId!, ProjectId = doc.ProjectId ?? string.Empty, ShareId = doc.Id, Status = doc.Status ?? string.Empty, Event = eventName, Applies = applies }, LiveProcessingStarted);

    // ── helpers ───────────────────────────────────────────────────────────────

    private bool Tenant(JsonElement metadata, out EventContext ctx, out string tenant)
    {
        ctx = EventContext.From(metadata);
        tenant = ctx.TenantId ?? string.Empty;
        if (tenant.Length > 0) return true;
        Logger.LogError("Event on stream {Id} carries no tenant-id: not projected", ctx.CorrelationId);
        return false;
    }

    /// <summary>Loads the document to fold onto and checks it IS the entity the event names (DocType partitioning happens here, in C#, after the fetch).</summary>
    private bool Load(string id, string tenant, string docType, string eventName, out PlatformDoc doc)
    {
        if (_dataReader.TryGet(id, tenant, out var found) && found.DocType == docType) { doc = found; return true; }
        Logger.LogError("{Event} for a {DocType} never declared: {Id} (tenant {Tenant})", eventName, docType, id, tenant);
        doc = null!;
        return false;
    }

    private bool LoadAsset(string assetId, string tenant, string eventName, out PlatformDoc doc) => Load(assetId.Trim().ToLowerInvariant(), tenant, DocTypes.Asset, eventName, out doc);

    private void PutAsset(PlatformDoc doc, string tenant, string eventName, DateTime applies)
    {
        doc.Id = doc.Id.Trim().ToLowerInvariant(); doc.DocType = DocTypes.Asset; doc.Applies = applies;
        Indexer.Index(doc, tenant);
        TellAsset(doc, tenant, eventName, applies);
    }

    private void PutLook(PlatformDoc doc, string tenant, string eventName, DateTime applies)
    {
        doc.Id = doc.Id.Trim().ToLowerInvariant(); doc.DocType = DocTypes.Look; doc.Applies = applies;
        Indexer.Index(doc, tenant);
        _publisherService.PublishToTenant(tenant, new LookChanged { TenantId = tenant, ProjectId = doc.ProjectId, LookId = doc.Id, Status = doc.Status ?? string.Empty, Event = eventName, Applies = applies }, LiveProcessingStarted);
    }

    private void TellProject(PlatformDoc doc, string eventName, DateTime applies, string? assetId = null) =>
        _publisherService.PublishToTenant(doc.TenantId!, new ProjectChanged { TenantId = doc.TenantId!, ProjectId = doc.Id, AssetId = assetId, Event = eventName, Applies = applies }, LiveProcessingStarted);

    private void TellProduction(PlatformDoc doc, string eventName, DateTime applies, string? assetId = null) =>
        _publisherService.PublishToTenant(doc.TenantId!, new ProductionChanged { TenantId = doc.TenantId!, ProjectId = doc.ProjectId ?? string.Empty, ProductionId = doc.Id, AssetId = assetId, Event = eventName, Applies = applies }, LiveProcessingStarted);

    private void TellAsset(PlatformDoc doc, string tenant, string eventName, DateTime applies) =>
        _publisherService.PublishToTenant(tenant, new AssetChanged { TenantId = tenant, ProjectId = doc.ProjectId, ProductionId = doc.ProductionId, AssetId = doc.Id, Kind = doc.Kind ?? string.Empty, Status = doc.Status ?? string.Empty, NarrationId = doc.NarrationId, Event = eventName, Applies = applies }, LiveProcessingStarted);

    private void TellScript(PlatformDoc doc, string eventName, DateTime applies) =>
        _publisherService.PublishToTenant(doc.TenantId!, new ScriptChanged { TenantId = doc.TenantId!, ProjectId = doc.ProjectId, ScriptId = doc.Id, Status = doc.Status ?? string.Empty, Event = eventName, Applies = applies }, LiveProcessingStarted);

    private void TellSession(PlatformDoc doc, string eventName, DateTime applies) =>
        _publisherService.PublishToTenant(doc.TenantId!, new SessionChanged { TenantId = doc.TenantId!, ProjectId = doc.ProjectId, SessionId = doc.Id, Status = doc.Status ?? string.Empty, Event = eventName, Applies = applies }, LiveProcessingStarted);

    private void TellPublication(PlatformDoc doc, string eventName, DateTime applies) =>
        _publisherService.PublishToTenant(doc.TenantId!, new PublicationChanged { TenantId = doc.TenantId!, ProjectId = doc.ProjectId, ProductionId = doc.ProductionId, AssetId = doc.AssetId, PublicationId = doc.Id, Status = doc.Status ?? string.Empty, Event = eventName, Applies = applies }, LiveProcessingStarted);

    private void TellProfile(string tenant, string eventName, DateTime applies) =>
        _publisherService.PublishToTenant(tenant, new TenantProfileChanged { TenantId = tenant, Event = eventName, Applies = applies }, LiveProcessingStarted);
}
