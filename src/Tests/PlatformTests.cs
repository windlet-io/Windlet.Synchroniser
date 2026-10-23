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
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Synchroniser.Platform;
using Synchroniser.Platform.Model;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// ONE projection, ONE store: every Synion stream folded into the tenant's platform index, each entity told apart by DocType —
/// the document the API reads and the message the tenant's page receives.
/// </summary>
public class PlatformTests
{
    private const string Tenant = "be9e0176-d898-40a0-b558-eaa6f748b6aa";
    private const string Project = "208bb13f-c8a0-4b2c-a4b9-06dc68d1f2fa";
    private const string Capture = "asset://capture/40e8efe2-57fb-487b-9b9c-2d46f7e8c873";
    private static readonly DateTime T0 = new(2026, 9, 8, 12, 0, 0, DateTimeKind.Utc);

    private FakePlatformStore _store = null!;
    private FakePublisher _hub = null!;
    private SynchroniserService _sut = null!;

    [SetUp]
    public void Setup()
    {
        _store = new FakePlatformStore(); _hub = new FakePublisher();
        _sut = new SynchroniserService(_store, _hub, Events.Params(_store, "Synchroniser.Platform"), NullLogger.Instance);
    }

    private void Send(object evt, string correlationId, string? tenant = Tenant, DateTime? at = null, IReadOnlyDictionary<string, string>? metadata = null)
    {
        var (data, meta) = Events.Of(evt, correlationId, tenant, at ?? T0, metadata);
        _sut.ProcessEventAppeared(evt.GetType().Name, data, meta);
    }

    private PlatformDoc Doc(string id, string tenant = Tenant) => _store[id, tenant];
    private IEnumerable<T> Messages<T>() => _hub.TenantMessages.Select(m => m.Message).OfType<T>();

    // ── Transcripts (2026-09-16) ──────────────────────────────────────────────

    [Test]
    public void A_transcript_is_one_asset_that_names_its_parent_and_a_parent_purged_without_it_dates_it_for_the_janitor()
    {
        const string transcriptId = "7a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d"; const string transcript = "asset://transcript/" + transcriptId;
        Send(new TranscriptionRequestedV1 { TenantId = Tenant, ProjectId = Project, SourceAssetId = Capture, TranscriptAssetId = transcript, StorageKey = $"{Tenant}/{Project}/transcript/{transcriptId}", Language = "en", RequestedAt = T0 }, transcriptId);
        var pending = Doc(transcript);
        Assert.That((pending.DocType, pending.Kind, pending.Source, pending.Status, pending.ProjectId, pending.SourceAssetId, pending.ContentType, pending.Language),
            Is.EqualTo((DocTypes.Asset, "transcript", "generator", "pending", Project, Capture, "application/json", "en")));
        Assert.That(Messages<AssetChanged>().Last().Kind, Is.EqualTo("transcript"));

        Send(new AssetTranscribedV1 { TranscriptAssetId = transcript, SourceAssetId = Capture, ContentType = "application/json", Bytes = 4_321, Language = "en", DurationMs = 734_000, Segments = 12, Characters = 980, TranscribedAt = T0.AddSeconds(40) }, transcriptId);
        var ready = Doc(transcript);
        var facts = Flat.Parse<TranscriptFacts>(ready.TranscriptJson)!;
        Assert.That((ready.Status, ready.Bytes, ready.DurationSeconds, ready.Characters, facts.DurationMs, facts.Segments, facts.Characters), Is.EqualTo(("ready", 4_321L, (int?)734, (int?)980, (int?)734_000, 12, 980)));
        Assert.That(ready.TranscriptJson, Does.Not.Contain("Text"), "the words are in storage, never in the document");
        Assert.That(ready.CaptionsBytes, Is.Null, "a V1 transcript has no subtitle track");

        const string failedId = "8a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d"; const string failed = "asset://transcript/" + failedId;
        Send(new TranscriptionRequestedV1 { TenantId = Tenant, ProjectId = Project, SourceAssetId = Capture, TranscriptAssetId = failed, StorageKey = "k", RequestedAt = T0 }, failedId);
        Send(new TranscriptionFailedV1 { TranscriptAssetId = failed, SourceAssetId = Capture, Reason = "NO_AUDIO: the asset carries no audio stream; there is nothing to transcribe.", FailedAt = T0.AddSeconds(5) }, failedId);
        Assert.That((Doc(failed).Status, Doc(failed).LastError), Is.EqualTo(("failed", (string?)"NO_AUDIO: the asset carries no audio stream; there is nothing to transcribe.")));

        // The parent goes WITHOUT its transcript on the same purge (the backstop case): the transcript is dated for the janitor at the purge time.
        Send(new UploadRequestedV1 { AssetId = Capture, Kind = "capture", ContentType = "video/webm", Bytes = 10, StorageKey = "k", UploadUrl = "u", UploadUrlExpiresAt = T0.AddHours(1), RequestedAt = T0 }, Project);
        var purgedAt = T0.AddDays(2);
        Send(new AssetPurgedV1 { AssetId = Capture, StorageKey = "k", Bytes = 10, Reason = "recording-unused", PurgedAt = purgedAt }, Project);
        Assert.That(Doc(transcript).ExpiresAt, Is.EqualTo(purgedAt), "brought forward to the purge");
        Assert.That(Doc(failed).ExpiresAt, Is.EqualTo(purgedAt), "a failed transcript has no bytes but is dated all the same: the janitor skips what has no storage key to remove");
        Assert.That(Messages<AssetChanged>().Count(m => m.AssetId == transcript && m.Event == nameof(AssetPurgedV1)), Is.EqualTo(1), "the page hears the transcript's expiry move");

        // The normal case: the transcript's own AssetPurgedV1 (the Composer purged the set) folds purgedAt, and nothing is dated twice.
        Send(new AssetPurgedV1 { AssetId = transcript, StorageKey = $"{Tenant}/{Project}/transcript/{transcriptId}", Bytes = 4_321, Reason = "source-removed", PurgedAt = purgedAt }, Project);
        Assert.That(Doc(transcript).PurgedAt, Is.EqualTo(purgedAt));
    }

    /// <summary>A transcript written with its subtitle track beside it (2026-10-07, Synion.Docs#29): V2 folds V1's facts and the track's size.</summary>
    [Test]
    public void A_transcript_with_its_subtitle_track_says_the_tracks_size_and_one_with_no_timed_words_says_none()
    {
        foreach (var (id, captions, expected) in new[] { ("9a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d", 812L, (long?)812), ("9b1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d", 0L, null) })
        {
            var transcript = "asset://transcript/" + id;
            Send(new TranscriptionRequestedV1 { TenantId = Tenant, ProjectId = Project, SourceAssetId = Capture, TranscriptAssetId = transcript, StorageKey = $"{Tenant}/{Project}/transcript/{id}", Language = "en", RequestedAt = T0 }, id);
            Send(new AssetTranscribedV2 { TranscriptAssetId = transcript, SourceAssetId = Capture, ContentType = "application/json", Bytes = 4_321, Language = "en", DurationMs = 734_000, Segments = 12, Characters = 980, TranscribedAt = T0.AddSeconds(30), CaptionsBytes = captions }, id);
            var ready = Doc(transcript);
            Assert.That((ready.Status, ready.Bytes, ready.Characters, ready.CaptionsBytes), Is.EqualTo(("ready", 4_321L, (int?)980, expected)), id);
            Assert.That(Flat.Parse<TranscriptFacts>(ready.TranscriptJson)!.Segments, Is.EqualTo(12));
            Assert.That(Messages<AssetChanged>().Last(m => m.AssetId == transcript).Event, Is.EqualTo(nameof(AssetTranscribedV2)), "the page hears it");
        }
    }

    /// <summary>A script written from what is said as well (2026-10-16, Sudio.Docs#30): V2 folds as V1, and keeps the transcript it was written from.</summary>
    [Test]
    public void A_script_written_from_what_is_said_keeps_the_transcript_it_was_written_from()
    {
        const string script = "6ddde0d6-039d-4b7e-8b81-fc284261c80d";
        const string transcript = "asset://transcript/9d1e2f3a-4b5c-4d6e-8f70-0a1b2c3d4e5f";
        Send(new ScriptRequestedV2 { TenantId = Tenant, ProjectId = Project, CaptureId = Capture, Intent = "Turn the demo into a tutorial", Language = "en", Tone = "calm", RequestedAt = T0, TranscriptAssetId = transcript.ToUpperInvariant() }, script);
        var doc = Doc(script);
        Assert.That((doc.Status, doc.CaptureId, doc.SourceAssetId, doc.Intent), Is.EqualTo(("pending", Capture, (string?)transcript, "Turn the demo into a tutorial")));
        Send(new ScriptDraftedV1 { Model = "gpt-4o-mini", DraftedAt = T0.AddSeconds(9), Scenes = [new Scene { Index = 0, Title = "Open", InMs = 1700, OutMs = 14700, Narration = "Meet the ledger." }] }, script);
        Assert.That((Doc(script).Status, Doc(script).SourceAssetId), Is.EqualTo(("ready", (string?)transcript)));
    }

    /// <summary>What the provider heard (2026-10-16, Sudio.Docs#30): V3 folds V2's facts and the heard length, which measures the handling's work.</summary>
    [Test]
    public void A_transcript_says_what_its_provider_heard_beside_the_recordings_length()
    {
        const string id = "9c1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d";
        var transcript = "asset://transcript/" + id;
        Send(new TranscriptionRequestedV1 { TenantId = Tenant, ProjectId = Project, SourceAssetId = Capture, TranscriptAssetId = transcript, StorageKey = $"{Tenant}/{Project}/transcript/{id}", Language = "en", RequestedAt = T0 }, id);
        Send(new AssetTranscribedV3 { TranscriptAssetId = transcript, SourceAssetId = Capture, ContentType = "application/json", Bytes = 4_321, Language = "en", DurationMs = 734_000, HeardMs = 214_000, Segments = 12, Characters = 980, TranscribedAt = T0.AddSeconds(30), CaptionsBytes = 812 }, id);
        var ready = Doc(transcript);
        var facts = Flat.Parse<TranscriptFacts>(ready.TranscriptJson)!;
        Assert.That((ready.Status, ready.DurationSeconds, facts.DurationMs, facts.HeardMs, ready.CaptionsBytes), Is.EqualTo(("ready", (int?)734, (int?)734_000, (int?)214_000, (long?)812)));
        Assert.That(Messages<AssetChanged>().Last(m => m.AssetId == transcript).Event, Is.EqualTo(nameof(AssetTranscribedV3)), "the page hears it");
    }

    // ── Storyboards (2026-10-04) ──────────────────────────────────────────────

    private const string Storyboard = "6b8e2f4a-1c3d-4e5f-8a9b-0c1d2e3f4a5b";
    private const string Board = "asset://storyboard/" + Storyboard;
    private const string BoardProduction = "7c9f3a5b-2d4e-4f6a-9b0c-1d2e3f4a5b6c";

    private static string PanelKey(int index) => $"{Tenant}/{Project}/storyboard/{Storyboard}/panel-{index}.png";
    private static PlannedPanel Panel(int index, string shows) => new() { Index = index, Shows = shows, StorageKey = PanelKey(index) };
    private StoryboardFacts BoardFacts() => Flat.Parse<StoryboardFacts>(Doc(Board).StoryboardJson)!;

    private void StartBoard(params PlannedPanel[] panels) => Send(new StoryboardDesignToBeSupervisedStartedV1
    {
        ProjectId = Project, ProductionId = BoardProduction, Title = "Signing in", Provider = "openai", Model = "gpt-5-nano",
        Style = new StyleFacts { Preset = "hitchcock" }, Panels = [.. panels], StartedAt = T0
    }, Storyboard);

    /// <summary>
    /// APPROVALS AND COMMENTS (2026-10-21, Sudio.Docs#127): each panel and the board say when they were approved and by whom (the sender),
    /// each panel its comments; a new version's panels left as they were carry them from the earlier board, the others carry nothing.
    /// </summary>
    [Test]
    public void A_board_folds_its_approvals_and_comments_and_a_new_version_carries_them_for_the_panels_it_left_as_they_were()
    {
        StartBoard(Panel(0, "The login page"), Panel(1, "The dashboard"), Panel(2, "The settings"));
        var ana = new Dictionary<string, string> { ["sender-id"] = "ana-id", ["sender-kind"] = "page" };
        Send(new StoryboardPanelsApprovedV1 { Indexes = [0, 1], Approved = true, At = T0.AddMinutes(1) }, Storyboard, metadata: ana);
        Send(new StoryboardPanelCommentedV1 { Index = 0, Text = "Bigger button.", At = T0.AddMinutes(2) }, Storyboard, metadata: ana);
        Send(new StoryboardPanelCommentedV1 { Index = 0, Text = "Bigger button.", At = T0.AddMinutes(2) }, Storyboard, metadata: ana);
        Send(new StoryboardPanelCommentedV1 { Index = 2, Text = "Not this page.", At = T0.AddMinutes(3) }, Storyboard, metadata: ana);
        Send(new StoryboardPanelsApprovedV1 { Indexes = [1], Approved = false, At = T0.AddMinutes(4) }, Storyboard, metadata: ana);
        Send(new StoryboardApprovedV1 { Approved = true, At = T0.AddMinutes(5) }, Storyboard, metadata: ana);
        var board = BoardFacts();
        Assert.That(board.Panels.Select(p => (p.ApprovedAt, p.ApprovedBy)), Is.EqualTo(new[] { ((DateTime?)T0.AddMinutes(1), (string?)"ana-id"), (null, null), (null, null) }), "approved by whom, one taken back");
        Assert.That(board.Panels[0].Comments!.Select(c => (c.Text, c.By)), Is.EqualTo(new[] { ("Bigger button.", (string?)"ana-id") }), "a redelivery is kept once");
        Assert.That((board.ApprovedAt, board.ApprovedBy), Is.EqualTo(((DateTime?)T0.AddMinutes(5), (string?)"ana-id")));

        // A new version keeps panel 0 as it was (now its panel 1) and rewrites panel 2: the first carries its approval and comment, the other nothing.
        const string next = "9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d";
        Send(new StoryboardDesignToBeSupervisedStartedV1
        {
            ProjectId = Project, ProductionId = BoardProduction, Title = "Signing in", Provider = "openai", Model = "gpt-5-nano",
            Style = new StyleFacts { Preset = "hitchcock" }, Panels = [Panel(0, "A new first page"), Panel(1, "The login page"), Panel(2, "Other settings")], StartedAt = T0.AddMinutes(10)
        }, next);
        Send(new StoryboardPanelsCarriedV1 { FromStoryboardId = Storyboard, Panels = [new CarriedPanelV1 { Index = 1, FromIndex = 0 }, new CarriedPanelV1 { Index = 2, FromIndex = 1 }], At = T0.AddMinutes(10) }, next);
        var version = Flat.Parse<StoryboardFacts>(Doc("asset://storyboard/" + next).StoryboardJson)!;
        Assert.That(version.Panels.Select(p => (p.ApprovedBy, p.Comments?.Count ?? 0)), Is.EqualTo(new[] { ((string?)null, 0), ("ana-id", 1), (null, 0) }),
            "the panel left as it was carries both; a panel whose approval was taken back carries none; the new and the rewritten carry nothing");
        Assert.That(version.ApprovedAt, Is.Null, "a new version is a board not yet approved");
    }

    /// <summary>
    /// A CHANGE OF PANELS IN PLACE (2026-10-23, Sudio.Docs#144): the one board document changes panel by panel. Every panel it does not touch
    /// keeps its words, its picture and its picture's id; a panel keeps its id (by its place) wherever it moves; a picture no longer shown is
    /// dated for the janitor. Begun on a board from before places and ids, as the boards already drawn are.
    /// </summary>
    [Test]
    public void A_change_of_panels_changes_the_one_board_in_place_panel_by_panel_and_every_other_picture_keeps_its_address()
    {
        StartBoard(Panel(0, "The login page"), Panel(1, "The dashboard"), Panel(2, "The settings"));
        foreach (var i in new[] { 0, 1, 2 })
            Send(new StoryboardPanelDrawnV1 { Index = i, StorageKey = PanelKey(i), ContentType = "image/png", Bytes = 100 + i, Width = 1536, Height = 1024, DrawnAt = T0.AddSeconds(30 + i), Provider = "openai" }, Storyboard);
        Send(new StoryboardDesignCompletedV1 { CompletedAt = T0.AddMinutes(1) }, Storyboard);
        // A board drawn before places and ids were kept.
        var old = BoardFacts();
        foreach (var p in old.Panels) (p.Slot, p.PanelId) = (null, null);
        _store.Docs[_store.Docs.Single(d => d.Value.Id == Board).Key].StoryboardJson = Flat.Json(old);
        var ana = new Dictionary<string, string> { ["sender-id"] = "ana-id", ["sender-kind"] = "page" };
        Send(new StoryboardPanelsApprovedV1 { Indexes = [0, 1], Approved = true, At = T0.AddMinutes(2) }, Storyboard, metadata: ana);
        Send(new StoryboardApprovedV1 { Approved = true, At = T0.AddMinutes(2) }, Storyboard, metadata: ana);

        // New words for panel 2: that panel alone, its approval and the board's cleared, every picture as it was.
        Send(new StoryboardPanelsWrittenV1 { Panels = [new PanelWordsV1 { Index = 1, Shows = "The dashboard, full of receipts", Words = "" }], At = T0.AddMinutes(3) }, Storyboard);
        var board = BoardFacts();
        Assert.That(board.Panels.Select(p => (p.Shows, p.ApprovedBy, p.AssetId)), Is.EqualTo(new[] { ("The login page", (string?)"ana-id", (string?)Panel0Image), ("The dashboard, full of receipts", null, Panel1Image), ("The settings", null, Panel2Image) }));
        Assert.That((board.ApprovedAt, board.Revision, board.ChangedAt, Doc(Board).Status), Is.EqualTo(((DateTime?)null, 1, (DateTime?)T0.AddMinutes(3), "ready")));
        var ids = board.Panels.Select(p => p.PanelId).ToList();
        Assert.That(ids, Is.All.Not.Null, "the panels of a board from before take their ids at its first change");
        Assert.That(ids, Is.Unique);
        Send(new StoryboardPanelsWrittenV1 { Panels = [new PanelWordsV1 { Index = 1, Shows = "The dashboard, full of receipts", Words = "" }], At = T0.AddMinutes(3) }, Storyboard);
        Assert.That(BoardFacts().Revision, Is.EqualTo(1), "told twice: nothing changes");

        // Panel 3 drawn again: pending at revision 1 under its new key, the picture it replaces dated for the janitor, the board being drawn again.
        var r1 = $"{Tenant}/{Project}/storyboard/{Storyboard}/panel-2-r1.png";
        Send(new StoryboardPanelsRedrawnV1 { Provider = "openai", Model = "gpt-image-1", Panels = [new RedrawnPanelV1 { Index = 2, Revision = 1, StorageKey = r1, Shows = "The settings, dark mode", Camera = "close up" }], At = T0.AddMinutes(4) }, Storyboard);
        board = BoardFacts();
        var redrawn = board.Panels[2];
        Assert.That((redrawn.Status, redrawn.Revision, redrawn.StorageKey, redrawn.AssetId, redrawn.Shows, redrawn.Camera), Is.EqualTo(("pending", 1, (string?)r1, (string?)null, "The settings, dark mode", (string?)"close up")));
        Assert.That((Doc(Board).Status, board.Supervised, board.Drawing, board.Drawn, Flat.Parse<HandlingFacts>(Doc(Board).HandlingJson)!.Command), Is.EqualTo(("pending", true, (int?)1, 2, "draw-panels")));
        Assert.That(Doc(Panel2Image).ExpiresAt, Is.EqualTo(T0.AddMinutes(4)), "the picture it no longer shows goes with the janitor");
        Assert.That((Doc(Panel0Image).ExpiresAt, Doc(Panel1Image).ExpiresAt), Is.EqualTo(((DateTime?)null, (DateTime?)null)), "every other picture stays");
        Send(new StoryboardPanelDrawnV1 { Index = 2, StorageKey = r1, ContentType = "image/png", Bytes = 999, Width = 1536, Height = 1024, DrawnAt = T0.AddMinutes(5), Provider = "openai" }, Storyboard);
        Send(new StoryboardDesignCompletedV1 { CompletedAt = T0.AddMinutes(5) }, Storyboard);
        board = BoardFacts();
        Assert.That((board.Panels[2].Status, board.Panels[2].AssetId, board.Drawn, board.Drawing, board.Supervised, Doc(Board).Status), Is.EqualTo(("ready", (string?)Doc(board.Panels[2].AssetId!).Id, 3, (int?)null, false, "ready")));
        Assert.That(board.Panels[2].AssetId, Is.Not.EqualTo(Panel2Image), "the redraw is an image of its own");
        Assert.That(Doc(board.Panels[2].AssetId!).StorageKey, Is.EqualTo(r1));

        // The settings panel first: every panel renumbered by its position, each keeping its id.
        Send(new StoryboardPanelsMovedV1 { Indexes = [2], To = 0, At = T0.AddMinutes(6) }, Storyboard);
        board = BoardFacts();
        Assert.That(board.Panels.Select(p => (p.Index, p.Slot, p.PanelId)), Is.EqualTo(new[] { (0, (int?)2, ids[2]), (1, 0, ids[0]), (2, 1, ids[1]) }));
        Assert.That(board.Panels.Select(p => p.AssetId).Skip(1), Is.EqualTo(new[] { Panel0Image, Panel1Image }), "moved, not redrawn");

        // The login panel removed: its picture dated, the rest renumbered.
        Send(new StoryboardPanelsRemovedV1 { Indexes = [0], At = T0.AddMinutes(7) }, Storyboard);
        board = BoardFacts();
        Assert.That((board.Panels.Select(p => (p.Index, p.Slot)), board.Drawn), Is.EqualTo((new[] { (0, (int?)2), (1, 1) }, 2)));
        Assert.That(Doc(Panel0Image).ExpiresAt, Is.EqualTo(T0.AddMinutes(7)));

        // A panel added in the middle at the next place never used: pending, its own id, the board drawn again for it.
        Send(new StoryboardPanelAddedV1 { Provider = "openai", Model = "gpt-image-1", Index = 3, Position = 1, Shows = "The receipt, approved", Timing = "3 s", StorageKey = PanelKey(3), At = T0.AddMinutes(8) }, Storyboard);
        board = BoardFacts();
        Assert.That(board.Panels.Select(p => (p.Index, p.Slot, p.Status)), Is.EqualTo(new[] { (0, (int?)2, "ready"), (1, 3, "pending"), (2, 1, "ready") }));
        Assert.That(board.Panels[1].PanelId, Is.Not.Null.And.Not.AnyOf(ids.ToArray()));
        Assert.That((Doc(Board).Status, board.Drawing, board.Revision), Is.EqualTo(("pending", (int?)1, 5)), "five changes: the words, the redraw, the move, the removal, the panel added");
        Assert.That(Messages<AssetChanged>().Where(m => m.AssetId == Board).Select(m => m.Event).TakeLast(6), Is.EqualTo(new[]
        {
            nameof(StoryboardPanelsRedrawnV1), nameof(StoryboardPanelDrawnV1), nameof(StoryboardDesignCompletedV1), nameof(StoryboardPanelsMovedV1), nameof(StoryboardPanelsRemovedV1), nameof(StoryboardPanelAddedV1)
        }), "the page hears every change");
    }

    /// <summary>The review of slice B: what a change folds when it is told twice, fails, or follows a board that changed; and an old board's ids.</summary>
    [Test]
    public void A_change_told_twice_changes_nothing_a_failed_redraw_counts_true_and_a_version_carries_from_the_earlier_boards_positions()
    {
        StartBoard(Panel(0, "The login page"), Panel(1, "The dashboard"), Panel(2, "The settings"));
        // A board from before places and ids takes them at the next fold it meets, whatever it is.
        var old = BoardFacts();
        foreach (var p in old.Panels) (p.Slot, p.PanelId) = (null, null);
        _store.Docs[_store.Docs.Single(d => d.Value.Id == Board).Key].StoryboardJson = Flat.Json(old);
        foreach (var i in new[] { 0, 1, 2 })
            Send(new StoryboardPanelDrawnV1 { Index = i, StorageKey = PanelKey(i), ContentType = "image/png", Bytes = 100, Width = 1536, Height = 1024, DrawnAt = T0.AddSeconds(30 + i), Provider = "openai" }, Storyboard);
        Assert.That(BoardFacts().Panels.Select(p => (p.Slot, p.PanelId is not null)), Is.EqualTo(new[] { ((int?)0, true), (1, true), (2, true) }));
        Send(new StoryboardDesignCompletedV1 { CompletedAt = T0.AddMinutes(1) }, Storyboard);
        var told = Messages<AssetChanged>().Count();
        Send(new StoryboardDesignCompletedV1 { CompletedAt = T0.AddMinutes(1) }, Storyboard);
        Assert.That(Messages<AssetChanged>().Count(), Is.EqualTo(told), "the end told twice: nothing written, nothing told");

        // The login panel moved last, then a panel drawn again that fails: counted true, the board ready again, its drawing over.
        Send(new StoryboardPanelsMovedV1 { Indexes = [0], To = 2, At = T0.AddMinutes(2) }, Storyboard);
        Send(new StoryboardPanelsRedrawnV1 { Provider = "openai", Panels = [new RedrawnPanelV1 { Index = 1, Revision = 1, StorageKey = "k-r1", Shows = "The dashboard again" }], At = T0.AddMinutes(3) }, Storyboard);
        Send(new StoryboardPanelFailedV1 { Index = 1, Reason = "PROVIDER_RATE_LIMITED: slow down", FailedAt = T0.AddMinutes(3) }, Storyboard);
        Assert.That((BoardFacts().Drawn, BoardFacts().Failed, BoardFacts().Panels[0].Status), Is.EqualTo((2, 1, "failed")), "the dashboard panel, now first, failed; the other two drawn");
        Assert.That(Flat.Parse<HandlingFacts>(Doc(Board).HandlingJson)!.Steps.Last().Index, Is.EqualTo(0), "the step names the panel by its position on the page");
        Send(new StoryboardDesignFailedV1 { Reason = "NO_PANEL_DRAWN: x", FailedAt = T0.AddMinutes(3) }, Storyboard);
        Assert.That(BoardFacts().Drawing, Is.Null, "a round that failed is over");

        // Added and removed, each told twice: once.
        var added = new StoryboardPanelAddedV1 { Provider = "openai", Index = 3, Position = 0, Shows = "The receipt", StorageKey = PanelKey(3), At = T0.AddMinutes(4) };
        Send(added, Storyboard);
        Send(added, Storyboard);
        Send(new StoryboardPanelsRemovedV1 { Indexes = [2], At = T0.AddMinutes(5) }, Storyboard);
        Send(new StoryboardPanelsRemovedV1 { Indexes = [2], At = T0.AddMinutes(5) }, Storyboard);
        var board = BoardFacts();
        Assert.That((board.Panels.Select(p => p.Slot), board.Revision), Is.EqualTo((new int?[] { 3, 1, 0 }, 4)), "the move, the redraw, the panel added, the removal: four changes");

        // A design kept from this board names its panels by their position here (KeepFromPanel), never their place.
        var ana = new Dictionary<string, string> { ["sender-id"] = "ana-id", ["sender-kind"] = "page" };
        Send(new StoryboardPanelsApprovedV1 { Indexes = [0], Approved = true, At = T0.AddMinutes(6) }, Storyboard, metadata: ana);
        const string next = "9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d";
        Send(new StoryboardDesignToBeSupervisedStartedV1 { ProjectId = Project, ProductionId = BoardProduction, Title = "Signing in", Provider = "openai", Model = "m", Style = new StyleFacts { Preset = "hitchcock" },
            Panels = [Panel(0, "The login page")], StartedAt = T0.AddMinutes(7) }, next);
        Send(new StoryboardPanelsCarriedV1 { FromStoryboardId = Storyboard, Panels = [new CarriedPanelV1 { Index = 0, FromIndex = 2 }], At = T0.AddMinutes(7) }, next);
        Assert.That(Flat.Parse<StoryboardFacts>(Doc("asset://storyboard/" + next).StoryboardJson)!.Panels[0].ApprovedBy, Is.EqualTo("ana-id"),
            "position 2 of the earlier board is the login panel (place 0), approved by Ana");
    }

    private void OwnOpenAiKey()
    {
        Send(new IndividualOnboardedV1 { Email = "x@y.z", License = "Beta", LicenseExpiration = T0.AddYears(1), BillingStart = T0, Features = [] }, Tenant, tenant: Tenant);
        Send(new ModelProviderKeySetV1 { Provider = "openai", KeyCiphertext = "AAAAopenaicipher", KeyHint = "WXYZ", SetAt = T0 }, Tenant);
    }

    [Test]
    public void A_storyboard_starts_as_one_pending_asset_of_its_production_with_every_panel_pending()
    {
        Send(new StoryboardDesignToBeSupervisedStartedV1
        {
            ProjectId = Project.ToUpperInvariant(), ProductionId = BoardProduction.ToUpperInvariant(), Title = "Signing in", Provider = "openai", Model = "gpt-5-nano",
            Style = new StyleFacts { Preset = "hitchcock" },
            Panels = [new PlannedPanel { Index = 0, Shows = "The sign-in page, empty.", Words = "Open the site.", Camera = "Wide, eye level", Timing = "3 s", StorageKey = PanelKey(0) },
                      new PlannedPanel { Index = 1, Shows = "The email field, focused.", Words = " ", StorageKey = PanelKey(1) },
                      new PlannedPanel { Index = 2, Shows = "The dashboard.", StorageKey = PanelKey(2) }],
            StartedAt = T0
        }, Storyboard);

        var doc = Doc(Board);
        Assert.That((doc.DocType, doc.Kind, doc.Source, doc.Status, doc.Name, doc.ProjectId, doc.ProductionId, doc.CorrelationId, doc.TenantId, doc.CreatedAt, doc.Bytes),
            Is.EqualTo((DocTypes.Asset, "storyboard", "generator", "pending", "Signing in", Project.ToUpperInvariant(), BoardProduction, Storyboard, Tenant, (DateTime?)T0, 0L)),
            "the production is spelled lowercased, as the Api matches it; the project stays as the edge stamped it (the production's own), which the archive folds match exactly");
        var board = Flat.Parse<StoryboardFacts>(doc.StoryboardJson)!;
        Assert.That((board.Title, board.Provider, board.Model, board.Style.Preset, board.Style.Directions, board.Style.Samples, board.Supervised, board.Drawn, board.Failed),
            Is.EqualTo(("Signing in", "openai", "gpt-5-nano", (string?)"hitchcock", (string?)null, 0, true, 0, 0)), "the supervisor drives it from here");
        Assert.That(board.Panels.Select(p => (p.Index, p.Status, p.StorageKey)), Is.EqualTo(new[] { (0, "pending", PanelKey(0)), (1, "pending", PanelKey(1)), (2, "pending", PanelKey(2)) }));
        var first = board.Panels[0];
        Assert.That((first.Shows, first.Words, first.Camera, first.Timing, first.ContentType, first.Bytes, first.Width, first.Height, first.Reason),
            Is.EqualTo(("The sign-in page, empty.", (string?)"Open the site.", (string?)"Wide, eye level", (string?)"3 s", (string?)null, (long?)null, (int?)null, (int?)null, (string?)null)));
        Assert.That((board.Panels[1].Words, board.Panels[2].Words), Is.EqualTo(((string?)null, (string?)null)), "blank words are no words: nothing to print in quotes under the picture");

        var told = Messages<AssetChanged>().Single();
        Assert.That((told.AssetId, told.Kind, told.Status, told.ProjectId, told.ProductionId, told.Event),
            Is.EqualTo((Board, "storyboard", "pending", (string?)Project.ToUpperInvariant(), (string?)BoardProduction, nameof(StoryboardDesignToBeSupervisedStartedV1))), "the production page hears its board by the production's id");
        Assert.That(System.Text.Json.JsonSerializer.Serialize(told), Does.Not.Contain("panel-").And.Not.Contain("Signing in"), "ids and a status: never a storage key, never the words");
    }

    // A drawn panel's picture is an image asset whose id is derived from (storyboard, index): SHA-256 of "{storyboard}:panel:{index}",
    // version-4 and RFC 4122 bits, as the Generator derives a scene's narration asset. Computed apart from the code, to pin the recipe.
    private const string Panel0Image = "asset://image/86f788ce-08c5-4b2b-8f3c-6bd120c10a23";
    private const string Panel1Image = "asset://image/1b821d8b-ab60-427c-b3ff-92d1ebebacba";
    private const string Panel2Image = "asset://image/992b64a0-f41c-452e-a3da-b9e4605208ca";
    private IEnumerable<PlatformDoc> BoardPictures() => _store.Docs.Values.Where(d => d.DocType == DocTypes.Asset && d.SourceAssetId == Board);

    [Test]
    public void A_drawn_panel_reads_ready_and_its_picture_becomes_an_image_asset_made_from_the_board()
    {
        OwnOpenAiKey();
        StartBoard(Panel(0, "The sign-in page."), Panel(1, "The email field."), Panel(2, "The dashboard."));

        Send(new StoryboardPanelDrawnV1 { Index = 1, StorageKey = PanelKey(1), ContentType = "image/png", Bytes = 1_200_000, Width = 1536, Height = 1024, DrawnAt = T0.AddSeconds(30), Provider = "openai", OwnKey = true }, Storyboard);
        var board = BoardFacts();
        var drawn = board.Panels[1];
        Assert.That((drawn.Status, drawn.ContentType, drawn.Bytes, drawn.Width, drawn.Height, drawn.StorageKey, drawn.Reason, drawn.AssetId),
            Is.EqualTo(("ready", (string?)"image/png", (long?)1_200_000, (int?)1536, (int?)1024, PanelKey(1), (string?)null, (string?)Panel1Image)));
        Assert.That((board.Panels[0].Status, board.Panels[0].AssetId, board.Panels[2].Status, board.Drawn, board.Failed, board.Supervised), Is.EqualTo(("pending", (string?)null, "pending", 1, 0, true)));
        Assert.That((Doc(Board).Status, Doc(Board).Bytes, Doc(Board).Applies), Is.EqualTo(("pending", 0L, T0.AddSeconds(30))), "the board fills in while pending, and keeps no bytes of its own: the picture carries them, counted once");

        // The picture is an IMAGE made FROM the board, as a render's poster is made from its render: dated with it, purged by its key, Derived of it.
        var picture = Doc(Panel1Image);
        Assert.That((picture.DocType, picture.Kind, picture.Source, picture.Status, picture.SourceAssetId, picture.StorageKey, picture.ContentType, picture.Bytes, picture.Width, picture.Height),
            Is.EqualTo((DocTypes.Asset, "image", "storyboard", "ready", (string?)Board, PanelKey(1), (string?)"image/png", 1_200_000L, (int?)1536, (int?)1024)));
        Assert.That((picture.ProjectId, picture.ProductionId, picture.CorrelationId, picture.TenantId, picture.Name, picture.CreatedAt, picture.ReadyAt, picture.ExpiresAt),
            Is.EqualTo(((string?)Project, (string?)BoardProduction, Storyboard, (string?)Tenant, (string?)"Signing in — panel 2", (DateTime?)T0.AddSeconds(30), (DateTime?)T0.AddSeconds(30), (DateTime?)null)));

        Send(new StoryboardPanelDrawnV1 { Index = 0, StorageKey = PanelKey(0), ContentType = "image/png", Bytes = 800_000, Width = 1536, Height = 1024, DrawnAt = T0.AddSeconds(35), Provider = "openai", OwnKey = true }, Storyboard);
        Assert.That((BoardFacts().Drawn, BoardFacts().Panels[0].AssetId, Doc(Panel0Image).Bytes, Doc(Board).Bytes), Is.EqualTo((2, (string?)Panel0Image, 800_000L, 0L)));

        // The same panel again, or a panel the board never planned: a gap, logged. No second picture, nothing overwritten, the counts true.
        Send(new StoryboardPanelDrawnV1 { Index = 1, StorageKey = PanelKey(1), ContentType = "image/png", Bytes = 999, Width = 1536, Height = 1024, DrawnAt = T0.AddSeconds(40), Provider = "openai", OwnKey = true }, Storyboard);
        Send(new StoryboardPanelDrawnV1 { Index = 7, StorageKey = PanelKey(7), ContentType = "image/png", Bytes = 5, Width = 1536, Height = 1024, DrawnAt = T0.AddSeconds(41), Provider = "openai", OwnKey = true }, Storyboard);
        Assert.That(BoardPictures().Select(d => d.Id), Is.EquivalentTo(new[] { Panel0Image, Panel1Image }));
        Assert.That((Doc(Panel1Image).Bytes, Doc(Panel1Image).ReadyAt, BoardFacts().Drawn, BoardFacts().Panels.Count, Doc(Board).Bytes), Is.EqualTo((1_200_000L, (DateTime?)T0.AddSeconds(30), 2, 3, 0L)));

        var key = Flat.Parse<Dictionary<string, ModelProviderKeyEntry>>(Doc(Tenant).ModelProviderKeysJson)!["openai"];
        Assert.That((key.LastOkAt, key.LastFailure), Is.EqualTo(((DateTime?)T0.AddSeconds(35), (string?)null)), "a panel drawn with the account's own key: the key works");
        Assert.That(Messages<AssetChanged>().Where(m => m.AssetId == Board).Select(m => (m.Event, m.Status, m.ProductionId)),
            Is.EqualTo(new[] { (nameof(StoryboardDesignToBeSupervisedStartedV1), "pending", (string?)BoardProduction), (nameof(StoryboardPanelDrawnV1), "pending", BoardProduction), (nameof(StoryboardPanelDrawnV1), "pending", BoardProduction) }),
            "one push per panel that landed, none for a gap");
        Assert.That(Messages<AssetChanged>().Where(m => m.Kind == "image").Select(m => (m.AssetId, m.Status, m.ProductionId, m.Event)),
            Is.EqualTo(new[] { (Panel1Image, "ready", (string?)BoardProduction, nameof(StoryboardPanelDrawnV1)), (Panel0Image, "ready", BoardProduction, nameof(StoryboardPanelDrawnV1)) }), "each picture is told too");
        Assert.That(Messages<AssetChanged>().Any(m => System.Text.Json.JsonSerializer.Serialize(m).Contains("panel-")), Is.False, "never a storage key on the hub");
    }

    [Test]
    public void A_boards_pictures_are_dated_with_its_production_and_one_drawn_after_the_archive_takes_the_boards_date()
    {
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Acme Cloud", Purpose = "other", StartedAt = T0 }, Project);
        Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "Getting started", Purpose = "tutorial", StartedAt = T0 }, BoardProduction);
        StartBoard(Panel(0, "One."), Panel(1, "Two."), Panel(2, "Three."));
        Send(new StoryboardPanelDrawnV1 { Index = 0, StorageKey = PanelKey(0), ContentType = "image/png", Bytes = 900_000, Width = 1536, Height = 1024, DrawnAt = T0.AddMinutes(1) }, Storyboard);

        // The production is archived while the board is still being drawn: the board and the picture it has are dated (no kind or source is skipped).
        var archivedAt = T0.AddMinutes(2);
        var expires = archivedAt.Add(SynchroniserService.ArchivedAssetRetention);
        Send(new ProductionArchivedV1 { ArchivedAt = archivedAt }, BoardProduction);
        Assert.That((Doc(Board).ExpiresAt, Doc(Panel0Image).ExpiresAt), Is.EqualTo(((DateTime?)expires, (DateTime?)expires)));

        // A picture drawn AFTER the archive takes the board's date: the archive could not date what did not exist yet.
        Send(new StoryboardPanelDrawnV1 { Index = 1, StorageKey = PanelKey(1), ContentType = "image/png", Bytes = 800_000, Width = 1536, Height = 1024, DrawnAt = T0.AddMinutes(3) }, Storyboard);
        Assert.That(Doc(Panel1Image).ExpiresAt, Is.EqualTo(expires));

        // The board drew its cast sheet, and a newer version follows that sheet (Sudio.Docs#42): its picture is the version's too.
        Send(new StoryboardCastSheetToBeDrawnV1 { StorageKey = CastKey, Cast = "Tomas: a man of 60.", StartedAt = T0 }, Storyboard);
        Send(new StoryboardCastSheetDrawnV1 { StorageKey = CastKey, ContentType = "image/png", Bytes = 700_000, Width = 1536, Height = 1024, DrawnAt = T0.AddMinutes(3), Provider = "openai", OwnKey = true }, Storyboard);
        const string version = "7c9f3a5b-2d4e-4f6a-9b0c-1d2e3f4a5b6c";
        Send(new StoryboardDesignToBeSupervisedStartedV1
        {
            ProjectId = Project, ProductionId = BoardProduction, Title = "Signing in", Provider = "openai", Model = "gpt-5-nano",
            Style = new StyleFacts { Preset = "hitchcock" }, Panels = [new PlannedPanel { Index = 0, Shows = "One.", StorageKey = $"{Tenant}/{Project}/storyboard/{version}/panel-0.png" }], StartedAt = T0.AddMinutes(4)
        }, version);
        Send(new StoryboardCastSheetGivenV1 { StorageKey = CastKey, ContentType = "image/png", AssetId = CastImage, GivenAt = T0.AddMinutes(4) }, version);

        // A purge of the board takes its pictures as Derived: the backstop brings their dates forward, but for the sheet the version still
        // shows. One drawn after it is the janitor's at once, as a late poster is.
        var purgedAt = T0.AddDays(1);
        Send(new AssetPurgedV1 { AssetId = Board, StorageKey = "", Bytes = 0, Reason = "removed", PurgedAt = purgedAt }, Project);
        Assert.That((Doc(Panel0Image).ExpiresAt, Doc(Panel1Image).ExpiresAt), Is.EqualTo(((DateTime?)purgedAt, (DateTime?)purgedAt)));
        Assert.That(Doc(CastImage).ExpiresAt, Is.EqualTo(expires), "the cast sheet the version follows keeps the archive's date, nothing sooner");
        Assert.That(Doc(Board).PurgedAt, Is.EqualTo(purgedAt), "the board reads removed");
        Send(new StoryboardPanelDrawnV1 { Index = 2, StorageKey = PanelKey(2), ContentType = "image/png", Bytes = 700_000, Width = 1536, Height = 1024, DrawnAt = purgedAt.AddMinutes(1) }, Storyboard);
        Assert.That(Doc(Panel2Image).ExpiresAt, Is.EqualTo(purgedAt.AddMinutes(1)));
    }

    [Test]
    public void A_board_started_after_its_production_was_archived_is_dated_with_it_and_so_are_its_pictures()
    {
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Acme Cloud", Purpose = "other", StartedAt = T0.AddHours(-1) }, Project);
        Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "Getting started", Purpose = "tutorial", StartedAt = T0.AddHours(-1) }, BoardProduction);

        // The archive lands while the Generator is still handing the jobs to the provider: no board exists for it to date.
        var archivedAt = T0.AddMinutes(-1);
        var expires = archivedAt.Add(SynchroniserService.ArchivedAssetRetention);
        Send(new ProductionArchivedV1 { ArchivedAt = archivedAt }, BoardProduction);

        // The board that starts after it is dated as a render completed after the archive is, and each picture takes the board's date.
        StartBoard(Panel(0, "One."), Panel(1, "Two."));
        Assert.That((Doc(Board).Status, Doc(Board).ExpiresAt), Is.EqualTo(("pending", (DateTime?)expires)));
        Send(new StoryboardPanelDrawnV1 { Index = 0, StorageKey = PanelKey(0), ContentType = "image/png", Bytes = 900_000, Width = 1536, Height = 1024, DrawnAt = T0.AddMinutes(1) }, Storyboard);
        Assert.That((Doc(Panel0Image).ExpiresAt, Doc(Board).ExpiresAt), Is.EqualTo(((DateTime?)expires, (DateTime?)expires)), "its file comes due for the janitor");
        Assert.That(Doc(BoardProduction).Status, Is.EqualTo("archived"), "and the board does not reopen the video");
    }

    [Test]
    public void A_board_started_after_its_account_was_closed_is_dated_with_its_closed_production_and_so_are_its_pictures()
    {
        Send(new IndividualOnboardedV1 { Email = "x@y.z", License = "Beta", LicenseExpiration = T0.AddYears(1), BillingStart = T0.AddHours(-1), Features = [] }, Tenant);
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Acme Cloud", Purpose = "other", StartedAt = T0.AddHours(-1) }, Project);
        Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "Getting started", Purpose = "tutorial", StartedAt = T0.AddHours(-1) }, BoardProduction);

        // The closure archives the account's productions and dates the files it finds; the board is not among them yet.
        var closedAt = T0.AddMinutes(-1);
        var expires = closedAt.Add(SynchroniserService.ArchivedAssetRetention);
        Send(new AccountClosedV1 { Reason = "test run cleanup", ClosedAt = closedAt }, Tenant, at: closedAt);

        // Started after it, the board is dated by its production, archived at the closing — as a render completed after a closure is.
        StartBoard(Panel(0, "One."), Panel(1, "Two."));
        Assert.That(Doc(Board).ExpiresAt, Is.EqualTo(expires));
        Send(new StoryboardPanelDrawnV1 { Index = 0, StorageKey = PanelKey(0), ContentType = "image/png", Bytes = 900_000, Width = 1536, Height = 1024, DrawnAt = T0.AddMinutes(1) }, Storyboard);
        Assert.That((Doc(Panel0Image).ExpiresAt, Doc(Board).ExpiresAt), Is.EqualTo(((DateTime?)expires, (DateTime?)expires)), "its file comes due for the janitor");
    }

    // The cast sheet (2026-10-05, #52): the cast drawn once before the panels, its picture an image asset made from the board (derived
    // from "{storyboard}:cast" by the panel pictures' recipe, computed apart to pin it), or brought by the person, or given up.
    private const string CastImage = "asset://image/b7ed542f-d560-4e12-93f9-8d65289375f6";
    private static string CastKey => $"{Tenant}/{Project}/storyboard/{Storyboard}/cast.png";

    [Test]
    public void A_cast_sheet_pends_on_the_board_then_becomes_an_image_asset_made_from_it_and_a_purge_leaves_the_cast_without_a_key()
    {
        OwnOpenAiKey();
        StartBoard(Panel(0, "Tomas opens the laptop."), Panel(1, "Tomas closes it."));
        Send(new StoryboardCastSheetToBeDrawnV1 { StorageKey = CastKey, Cast = "Tomas: a man of 60, white hair in a low ponytail.", StartedAt = T0 }, Storyboard);
        var board = BoardFacts();
        Assert.That((board.Cast, board.CastSheet!.Status, board.CastSheet.StorageKey, board.CastSheet.AssetId, board.Drawn), Is.EqualTo(((string?)"Tomas: a man of 60, white hair in a low ponytail.", "pending", (string?)CastKey, (string?)null, 0)));
        Assert.That((Doc(Board).Status, board.Panels.All(p => p.Status == "pending")), Is.EqualTo(("pending", true)), "the panels wait");
        Assert.That(Messages<AssetChanged>().Last().Event, Is.EqualTo(nameof(StoryboardCastSheetToBeDrawnV1)), "the page hears the cast pend");

        Send(new StoryboardCastSheetDrawnV1 { StorageKey = CastKey, ContentType = "image/png", Bytes = 700_000, Width = 1536, Height = 1024, DrawnAt = T0.AddSeconds(20), Provider = "openai", OwnKey = true }, Storyboard);
        var sheet = BoardFacts().CastSheet!;
        Assert.That((sheet.Status, sheet.StorageKey, sheet.ContentType, sheet.Bytes, sheet.Width, sheet.Height, sheet.AssetId, sheet.Reason),
            Is.EqualTo(("ready", (string?)CastKey, (string?)"image/png", (long?)700_000, (int?)1536, (int?)1024, (string?)CastImage, (string?)null)));
        var picture = Doc(CastImage);
        Assert.That((picture.DocType, picture.Kind, picture.Source, picture.Status, picture.SourceAssetId, picture.StorageKey, picture.Bytes, picture.Width, picture.Height, picture.Name, picture.ProductionId, picture.ReadyAt),
            Is.EqualTo((DocTypes.Asset, "image", "storyboard", "ready", (string?)Board, CastKey, 700_000L, (int?)1536, (int?)1024, (string?)"Signing in — cast", (string?)BoardProduction, (DateTime?)T0.AddSeconds(20))),
            "an image made FROM the board, as a panel's picture is: listed, dated with the board, and nameable by the next design");
        Assert.That((BoardFacts().Drawn, Doc(Board).Status, Doc(Board).Bytes), Is.EqualTo((0, "pending", 0L)), "the sheet is not a panel: nothing counted, the board still pending");
        var key = Flat.Parse<Dictionary<string, ModelProviderKeyEntry>>(Doc(Tenant).ModelProviderKeysJson)!["openai"];
        Assert.That((key.LastOkAt, key.LastFailure), Is.EqualTo(((DateTime?)T0.AddSeconds(20), (string?)null)), "drawn with the account's own key: the key works");
        Assert.That(Messages<AssetChanged>().Where(m => m.Kind == "image").Select(m => (m.AssetId, m.Status, m.Event)), Is.EqualTo(new[] { (CastImage, "ready", nameof(StoryboardCastSheetDrawnV1)) }));

        // The same again, or drawn when nothing pends: a gap, logged; nothing overwritten.
        Send(new StoryboardCastSheetDrawnV1 { StorageKey = CastKey, ContentType = "image/png", Bytes = 5, Width = 1, Height = 1, DrawnAt = T0.AddSeconds(25) }, Storyboard);
        Assert.That((BoardFacts().CastSheet!.Bytes, Doc(CastImage).Bytes), Is.EqualTo(((long?)700_000, 700_000L)));

        // The panels then fill in as ever, and the board completes.
        Send(new StoryboardPanelDrawnV1 { Index = 0, StorageKey = PanelKey(0), ContentType = "image/png", Bytes = 900_000, Width = 1536, Height = 1024, DrawnAt = T0.AddMinutes(1), Provider = "openai", OwnKey = true }, Storyboard);
        Send(new StoryboardPanelFailedV1 { Index = 1, Reason = "PROVIDER_REFUSED_REQUEST: reword it.", FailedAt = T0.AddMinutes(1), Provider = "openai", OwnKey = true }, Storyboard);
        Send(new StoryboardDesignCompletedV1 { CompletedAt = T0.AddMinutes(1) }, Storyboard);
        Assert.That((Doc(Board).Status, BoardFacts().Drawn, BoardFacts().Failed, BoardFacts().CastSheet!.Status), Is.EqualTo(("ready", 1, 1, "ready")));

        // The janitor purged the sheet's picture: the cast's words stay, the key goes, the panels are untouched.
        _hub.TenantMessages.Clear();
        var purgedAt = T0.AddDays(31);
        Send(new AssetPurgedV1 { AssetId = CastImage, StorageKey = CastKey, Bytes = 700_000, Reason = "archived", PurgedAt = purgedAt }, Project);
        var after = BoardFacts();
        Assert.That((after.CastSheet!.Status, after.CastSheet.StorageKey, after.CastSheet.AssetId, after.Cast, after.Panels[0].Status, after.Panels[0].StorageKey),
            Is.EqualTo(("purged", (string?)null, (string?)CastImage, (string?)"Tomas: a man of 60, white hair in a low ponytail.", "ready", (string?)PanelKey(0))));
        Assert.That(Doc(Board).StoryboardJson, Does.Not.Contain(CastKey));
        Assert.That(Messages<AssetChanged>().Select(m => (m.AssetId, m.Event)), Is.EqualTo(new[] { (CastImage, nameof(AssetPurgedV1)), (Board, nameof(AssetPurgedV1)) }), "the picture and its board are both told");
    }

    [Test]
    public void A_script_a_look_or_a_transcript_that_met_the_accounts_own_key_refused_records_it_on_the_key()
    {
        // Sudio.Docs#1: the writer, the look designer and the transcriber raise ModelProviderKeyRefusedV1 in their own streams; it is the key's state.
        OwnOpenAiKey();
        Send(new ModelProviderKeyRefusedV1 { Provider = "openai", Reason = "PROVIDER_KEY_INVALID: the account's own key for script writing was refused.", RefusedAt = T0.AddMinutes(3) }, "5c1d2e3f-4a5b-4c6d-8e7f-9a0b1c2d3e4f");
        var key = Flat.Parse<Dictionary<string, ModelProviderKeyEntry>>(Doc(Tenant).ModelProviderKeysJson)!["openai"];
        Assert.That((key.LastFailure, key.LastFailureAt), Is.EqualTo(((string?)"PROVIDER_KEY_INVALID", (DateTime?)T0.AddMinutes(3))));
        Assert.That(Messages<TenantProfileChanged>().Any(m => m.Event == nameof(ModelProviderKeyRefusedV1)), Is.True, "the account page hears it");

        // A key the account never set is nobody's state: nothing is invented for it.
        Send(new ModelProviderKeyRefusedV1 { Provider = "elevenlabs", Reason = "PROVIDER_KEY_INVALID: x", RefusedAt = T0.AddMinutes(4) }, "5c1d2e3f-4a5b-4c6d-8e7f-9a0b1c2d3e4f");
        Assert.That(Flat.Parse<Dictionary<string, ModelProviderKeyEntry>>(Doc(Tenant).ModelProviderKeysJson)!.ContainsKey("elevenlabs"), Is.False);
    }

    [Test]
    public void An_outcome_on_a_key_replaced_since_leaves_the_new_key_alone()
    {
        // Sudio.Docs#114: a call made with the old key, refused after the person set a new one, names the old key in its metadata.
        OwnOpenAiKey();
        ModelProviderKeyEntry Key() => Flat.Parse<Dictionary<string, ModelProviderKeyEntry>>(Doc(Tenant).ModelProviderKeysJson)!["openai"];
        var old = new Dictionary<string, string> { ["key-id-openai"] = SynchroniserService.KeyId("AAAAopenaicipher") };
        Send(new ModelProviderKeySetV1 { Provider = "openai", KeyCiphertext = "BBBBnewcipher", KeyHint = "ABCD", SetAt = T0.AddMinutes(1) }, Tenant);
        Send(new ModelProviderKeyRefusedV1 { Provider = "openai", Reason = "PROVIDER_KEY_INVALID: x", RefusedAt = T0.AddMinutes(2) }, "5c1d2e3f-4a5b-4c6d-8e7f-9a0b1c2d3e4f", metadata: old);
        Assert.That(Key().LastFailure, Is.Null, "the old key's refusal is not the new key's state");

        // The new key's own refusal is; and an old key's success does not clear it.
        var current = new Dictionary<string, string> { ["key-id-openai"] = SynchroniserService.KeyId("BBBBnewcipher") };
        Send(new ModelProviderKeyRefusedV1 { Provider = "openai", Reason = "PROVIDER_KEY_INVALID: x", RefusedAt = T0.AddMinutes(3) }, "5c1d2e3f-4a5b-4c6d-8e7f-9a0b1c2d3e4f", metadata: current);
        StartBoard(Panel(0, "One."), Panel(1, "Two."));
        Send(new StoryboardPanelDrawnV1 { Index = 0, StorageKey = PanelKey(0), ContentType = "image/png", Bytes = 1, Width = 1, Height = 1, DrawnAt = T0.AddMinutes(4), Provider = "openai", OwnKey = true }, Storyboard, metadata: old);
        Assert.That((Key().LastFailure, Key().LastFailureAt), Is.EqualTo(((string?)"PROVIDER_KEY_INVALID", (DateTime?)T0.AddMinutes(3))));
        Send(new StoryboardPanelDrawnV1 { Index = 1, StorageKey = PanelKey(1), ContentType = "image/png", Bytes = 1, Width = 1, Height = 1, DrawnAt = T0.AddMinutes(5), Provider = "openai", OwnKey = true }, Storyboard, metadata: current);
        Assert.That((Key().LastFailure, Key().LastOkAt), Is.EqualTo(((string?)null, (DateTime?)T0.AddMinutes(5))), "the new key working clears it");
    }

    [Test]
    public void A_cast_sheet_given_up_reads_failed_with_the_reason_and_the_key_is_judged_only_by_a_key_level_code_and_one_brought_reads_given()
    {
        OwnOpenAiKey();
        StartBoard(Panel(0, "One."), Panel(1, "Two."));
        Send(new StoryboardCastSheetToBeDrawnV1 { StorageKey = CastKey, Cast = "Tomas.", StartedAt = T0 }, Storyboard);
        Send(new StoryboardCastSheetFailedV1 { Reason = "PROVIDER_REFUSED_REQUEST: OpenAI refused to draw this.", FailedAt = T0.AddSeconds(20), Provider = "openai", OwnKey = true }, Storyboard);
        var sheet = BoardFacts().CastSheet!;
        Assert.That((sheet.Status, sheet.Reason, sheet.StorageKey, sheet.AssetId, BoardFacts().Cast), Is.EqualTo(("failed", (string?)"PROVIDER_REFUSED_REQUEST: OpenAI refused to draw this.", (string?)null, (string?)null, (string?)"Tomas.")), "the cast's words stay: the panels followed them");
        Assert.That(_store.Docs.ContainsKey(CastImage), Is.False, "no picture");
        var key = Flat.Parse<Dictionary<string, ModelProviderKeyEntry>>(Doc(Tenant).ModelProviderKeysJson)!["openai"];
        Assert.That(key.LastFailure, Is.Null, "a refused drawing says nothing about the key");

        // Failed before any job (the provider would not take it at the start): the sheet exists on the board only through its failure, and a key-level code is the key's state.
        const string other = "6b8e2f4a-1c3d-4e5f-8a9b-0c1d2e3f4a5c";
        Send(new StoryboardDesignToBeSupervisedStartedV1 { ProjectId = Project, ProductionId = BoardProduction, Title = "Again", Provider = "openai", Model = "m", Style = new StyleFacts { Preset = "minimal" }, Panels = [new PlannedPanel { Index = 0, Shows = "x", StorageKey = "k0" }], StartedAt = T0 }, other);
        Send(new StoryboardCastSheetFailedV1 { Reason = "PROVIDER_QUOTA_EXCEEDED: the OpenAI account's credit is used up.", FailedAt = T0.AddSeconds(1), Provider = "openai", OwnKey = true }, other);
        var otherBoard = Flat.Parse<StoryboardFacts>(Doc("asset://storyboard/" + other).StoryboardJson)!;
        Assert.That((otherBoard.CastSheet!.Status, otherBoard.CastSheet.Reason), Is.EqualTo(("failed", (string?)"PROVIDER_QUOTA_EXCEEDED: the OpenAI account's credit is used up.")));
        key = Flat.Parse<Dictionary<string, ModelProviderKeyEntry>>(Doc(Tenant).ModelProviderKeysJson)!["openai"];
        Assert.That((key.LastFailure, key.LastFailureAt), Is.EqualTo(((string?)"PROVIDER_QUOTA_EXCEEDED", (DateTime?)T0.AddSeconds(1))));

        // A sheet the person brought: given, naming their image; nothing drawn, nothing counted.
        const string brought = "6b8e2f4a-1c3d-4e5f-8a9b-0c1d2e3f4a5d";
        Send(new StoryboardDesignToBeSupervisedStartedV1 { ProjectId = Project, ProductionId = BoardProduction, Title = "Brought", Provider = "openai", Model = "m", Style = new StyleFacts { Preset = "minimal" }, Panels = [new PlannedPanel { Index = 0, Shows = "x", StorageKey = "k0" }], StartedAt = T0 }, brought);
        Send(new StoryboardCastSheetGivenV1 { StorageKey = $"{Tenant}/{Project}/image/tomas", ContentType = "image/jpeg", AssetId = "ASSET://image/aaaaaaaa-0000-4000-8000-00000000000a", Cast = "Tomas, from his photo.", GivenAt = T0 }, brought);
        var given = Flat.Parse<StoryboardFacts>(Doc("asset://storyboard/" + brought).StoryboardJson)!;
        Assert.That((given.Cast, given.CastSheet!.Status, given.CastSheet.StorageKey, given.CastSheet.ContentType, given.CastSheet.AssetId, given.CastSheet.Bytes),
            Is.EqualTo(((string?)"Tomas, from his photo.", "given", (string?)$"{Tenant}/{Project}/image/tomas", (string?)"image/jpeg", (string?)"asset://image/aaaaaaaa-0000-4000-8000-00000000000a", (long?)null)));
        Assert.That(_store.Docs.Values.Count(d => d.DocType == DocTypes.Asset && d.SourceAssetId == "asset://storyboard/" + brought), Is.Zero, "the person's own image, no picture made from the board");

        // The person's image purged (it is theirs, made from no board): every board following it forgets the key and reads purged; the words stay (Copilot's round).
        const string theirs = "asset://image/aaaaaaaa-0000-4000-8000-00000000000a";
        Send(new UploadRequestedV1 { AssetId = theirs, Kind = "image", ContentType = "image/jpeg", Bytes = 10, StorageKey = $"{Tenant}/{Project}/image/tomas", UploadUrl = "u", UploadUrlExpiresAt = T0.AddHours(1), RequestedAt = T0 }, Project);
        _hub.TenantMessages.Clear();
        Send(new AssetPurgedV1 { AssetId = theirs, StorageKey = $"{Tenant}/{Project}/image/tomas", Bytes = 10, Reason = "archived", PurgedAt = T0.AddDays(31) }, Project);
        var after = Flat.Parse<StoryboardFacts>(Doc("asset://storyboard/" + brought).StoryboardJson)!;
        Assert.That((after.CastSheet!.Status, after.CastSheet.StorageKey, after.CastSheet.AssetId, after.Cast), Is.EqualTo(("purged", (string?)null, (string?)theirs, (string?)"Tomas, from his photo.")));
        Assert.That(Flat.Parse<StoryboardFacts>(Doc(Board).StoryboardJson)!.CastSheet!.Status, Is.EqualTo("failed"), "a board that does not follow it is untouched");
        Assert.That(Messages<AssetChanged>().Select(m => (m.AssetId, m.Event)), Is.EqualTo(new[] { (theirs, nameof(AssetPurgedV1)), ("asset://storyboard/" + brought, nameof(AssetPurgedV1)) }), "the picture and the board that followed it are told");
    }

    [Test]
    public void A_purged_picture_leaves_its_panel_reading_purged_with_no_key_and_its_words_and_the_others_untouched()
    {
        StartBoard(Panel(0, "One."), new PlannedPanel { Index = 1, Shows = "Two.", Words = "Sign in.", Camera = "Close-up", Timing = "2 s", StorageKey = PanelKey(1) }, Panel(2, "Three."));
        Send(new StoryboardPanelDrawnV1 { Index = 0, StorageKey = PanelKey(0), ContentType = "image/png", Bytes = 900_000, Width = 1536, Height = 1024, DrawnAt = T0.AddMinutes(1) }, Storyboard);
        Send(new StoryboardPanelDrawnV1 { Index = 1, StorageKey = PanelKey(1), ContentType = "image/png", Bytes = 800_000, Width = 1536, Height = 1024, DrawnAt = T0.AddMinutes(2) }, Storyboard);
        Send(new StoryboardPanelFailedV1 { Index = 2, Reason = "PROVIDER_FAILED: the image came back empty.", FailedAt = T0.AddMinutes(3) }, Storyboard);
        Send(new StoryboardDesignCompletedV1 { CompletedAt = T0.AddMinutes(3) }, Storyboard);
        _hub.TenantMessages.Clear();

        // The janitor purged one picture (the Composer records it on the project's stream): its panel forgets the key, as a render forgets a purged poster's.
        var purgedAt = T0.AddDays(31);
        Send(new AssetPurgedV1 { AssetId = Panel1Image, StorageKey = PanelKey(1), Bytes = 800_000, Reason = "archived", PurgedAt = purgedAt }, Project);
        var board = BoardFacts();
        var gone = board.Panels[1];
        Assert.That((gone.Status, gone.StorageKey, gone.Shows, gone.Words, gone.Camera, gone.Timing, gone.AssetId),
            Is.EqualTo(("purged", (string?)null, "Two.", (string?)"Sign in.", (string?)"Close-up", (string?)"2 s", (string?)Panel1Image)), "nothing signs a picture that is gone; the words stay");
        Assert.That(Doc(Board).StoryboardJson, Does.Not.Contain(PanelKey(1)));
        Assert.That((board.Panels[0].Status, board.Panels[0].StorageKey, board.Panels[2].Status, board.Panels[2].StorageKey), Is.EqualTo(("ready", (string?)PanelKey(0), "failed", (string?)PanelKey(2))), "the other panels are untouched");
        Assert.That((Doc(Board).Status, board.Drawn, board.Failed, Doc(Panel1Image).PurgedAt), Is.EqualTo(("ready", 2, 1, (DateTime?)purgedAt)));
        Assert.That(Messages<AssetChanged>().Select(m => (m.AssetId, m.Event)), Is.EqualTo(new[] { (Panel1Image, nameof(AssetPurgedV1)), (Board, nameof(AssetPurgedV1)) }), "the picture and its board are both told");
    }

    [Test]
    public void A_failed_panel_reads_failed_with_its_reason_and_a_key_level_reason_with_the_accounts_own_key_is_the_credentials_state()
    {
        OwnOpenAiKey();
        StartBoard(Panel(0, "One."), Panel(1, "Two."), Panel(2, "Three."), Panel(3, "Four."));
        Dictionary<string, ModelProviderKeyEntry> Keys() => Flat.Parse<Dictionary<string, ModelProviderKeyEntry>>(Doc(Tenant).ModelProviderKeysJson)!;
        const string refused = "PROVIDER_REFUSED_REQUEST: the provider's content policy refused the drawing.";
        const string quota = "PROVIDER_QUOTA_EXCEEDED: the OpenAI account has no credit left.";

        // A key-level code with the platform's key is not this account's credential; a panel-level code with the account's key says nothing of the key.
        Send(new StoryboardPanelFailedV1 { Index = 0, Reason = "PROVIDER_KEY_INVALID: refused.", FailedAt = T0.AddSeconds(5), Provider = "openai", OwnKey = false }, Storyboard);
        Send(new StoryboardPanelFailedV1 { Index = 1, Reason = refused, FailedAt = T0.AddSeconds(6), Provider = "openai", OwnKey = true }, Storyboard);
        var board = BoardFacts();
        Assert.That((board.Panels[1].Status, board.Panels[1].Reason, board.Failed, board.Drawn), Is.EqualTo(("failed", (string?)refused, 2, 0)));
        Assert.That(Keys()["openai"].LastFailure, Is.Null);

        // A key-level code with the account's own key fails every panel still pending at once: each says why, and the key carries the state.
        Send(new StoryboardPanelFailedV1 { Index = 2, Reason = quota, FailedAt = T0.AddSeconds(7), Provider = "openai", OwnKey = true }, Storyboard);
        Send(new StoryboardPanelFailedV1 { Index = 3, Reason = quota, FailedAt = T0.AddSeconds(7), Provider = "openai", OwnKey = true }, Storyboard);
        board = BoardFacts();
        Assert.That(board.Panels.Select(p => p.Status), Is.All.EqualTo("failed"));
        Assert.That((board.Failed, board.Panels[3].Reason, board.Supervised, Doc(Board).Status), Is.EqualTo((4, (string?)quota, true, "pending")), "the panels failed; the board's own end is the Generator's next fact");
        Assert.That((Keys()["openai"].LastFailure, Keys()["openai"].LastFailureAt, Keys()["openai"].Ciphertext), Is.EqualTo(((string?)"PROVIDER_QUOTA_EXCEEDED", (DateTime?)T0.AddSeconds(7), "AAAAopenaicipher")));
        Assert.That(Messages<TenantProfileChanged>().Last().Event, Is.EqualTo(nameof(StoryboardPanelFailedV1)), "the account page hears its key's state change");

        // A panel already failed does not fail twice: its reason and the count stay true.
        Send(new StoryboardPanelFailedV1 { Index = 3, Reason = "DESIGN_ABANDONED: past the deadline.", FailedAt = T0.AddMinutes(15), Provider = "openai", OwnKey = true }, Storyboard);
        Assert.That((BoardFacts().Failed, BoardFacts().Panels[3].Reason), Is.EqualTo((4, (string?)quota)));
        Assert.That(_hub.TenantMessages.Any(m => System.Text.Json.JsonSerializer.Serialize(m.Message).Contains("cipher")), Is.False, "never a secret on the wire");
    }

    [Test]
    public void A_board_with_a_panel_drawn_completes_ready_and_the_supervisor_lets_go()
    {
        StartBoard(Panel(0, "One."), Panel(1, "Two."));
        Send(new StoryboardPanelDrawnV1 { Index = 0, StorageKey = PanelKey(0), ContentType = "image/png", Bytes = 900_000, Width = 1536, Height = 1024, DrawnAt = T0.AddSeconds(30) }, Storyboard);
        Send(new StoryboardPanelFailedV1 { Index = 1, Reason = "PROVIDER_FAILED: the image came back empty.", FailedAt = T0.AddSeconds(31) }, Storyboard);
        Send(new StoryboardDesignCompletedV1 { CompletedAt = T0.AddSeconds(32) }, Storyboard);

        var doc = Doc(Board); var board = BoardFacts();
        Assert.That((doc.Status, doc.ReadyAt, doc.LastError, doc.Bytes, doc.Applies), Is.EqualTo(("ready", (DateTime?)T0.AddSeconds(32), (string?)null, 0L, T0.AddSeconds(32))), "the board's bytes are its pictures', counted on them");
        Assert.That((board.Supervised, board.Drawn, board.Failed, board.Panels[0].Status, board.Panels[1].Status), Is.EqualTo((false, 1, 1, "ready", "failed")), "a board with a picture is ready; the panel that failed still says why");
        var told = Messages<AssetChanged>().Last();
        Assert.That((told.Event, told.Status, told.ProductionId), Is.EqualTo((nameof(StoryboardDesignCompletedV1), "ready", (string?)BoardProduction)));
    }

    [Test]
    public void A_board_with_no_panel_drawn_fails_with_the_generators_reason_and_the_supervisor_lets_go()
    {
        const string abandoned = "DESIGN_ABANDONED: no picture after 15 minutes.";
        StartBoard(Panel(0, "One."), Panel(1, "Two."));
        Send(new StoryboardPanelFailedV1 { Index = 0, Reason = abandoned, FailedAt = T0.AddMinutes(15) }, Storyboard);
        Send(new StoryboardPanelFailedV1 { Index = 1, Reason = abandoned, FailedAt = T0.AddMinutes(15) }, Storyboard);
        Send(new StoryboardDesignFailedV1 { Reason = "NO_PANEL_DRAWN: " + abandoned, FailedAt = T0.AddMinutes(15) }, Storyboard);

        var doc = Doc(Board); var board = BoardFacts();
        Assert.That((doc.Status, doc.LastError, doc.ReadyAt, doc.Bytes), Is.EqualTo(("failed", (string?)("NO_PANEL_DRAWN: " + abandoned), (DateTime?)null, 0L)));
        Assert.That((board.Supervised, board.Drawn, board.Failed), Is.EqualTo((false, 0, 2)));
        Assert.That((Messages<AssetChanged>().Last().Event, Messages<AssetChanged>().Last().Status), Is.EqualTo((nameof(StoryboardDesignFailedV1), "failed")));

        // A board this index never saw start has no document to fold onto: a gap, logged and skipped — never a phantom asset.
        const string never = "8d0a4b6c-3e5f-4a7b-8c9d-2e3f4a5b6c7d";
        _hub.TenantMessages.Clear();
        Send(new StoryboardDesignFailedV1 { Reason = "STYLE_UNAVAILABLE: a sample could not be read.", FailedAt = T0 }, never);
        Send(new StoryboardPanelDrawnV1 { Index = 0, StorageKey = "k", ContentType = "image/png", Bytes = 1, Width = 1, Height = 1, DrawnAt = T0 }, never);
        Assert.That(_store.Docs.Keys.Any(k => k.Contains(never)), Is.False);
        Assert.That(_hub.TenantMessages, Is.Empty);
    }

    // ── The handling a person waits for (2026-10-08, Synion.Docs#83) ──────────

    private HandlingFacts HandlingOf(string id) => Flat.Parse<HandlingFacts>(Doc("asset://storyboard/" + id).HandlingJson)!;
    private const string StudioHistory = "history://design-storyboard/synion-pencil";

    /// <summary>A studio-drawn board with a cast, ended at its last panel: the waits, the sheet and the panels at these seconds from T0.</summary>
    private void StudioBoard(string id, int waiting, int settingUp, int sheet, int[] panels, bool complete = true, int? planned = null)
    {
        Send(new StoryboardDesignToBeSupervisedStartedV1
        {
            ProjectId = Project, ProductionId = BoardProduction, Title = "Tomas leaves", Provider = "synion", Model = "synion-pencil",
            Style = new StyleFacts { Preset = "hitchcock" }, Panels = [.. Enumerable.Range(0, planned ?? panels.Length).Select(i => new PlannedPanel { Index = i, Shows = $"shot {i}", StorageKey = $"k/{id}/{i}" })], StartedAt = T0
        }, id);
        Send(new StoryboardCastSheetToBeDrawnV1 { StorageKey = $"k/{id}/cast", Cast = "Tomas: a man of 60.", StartedAt = T0 }, id);
        Send(new StoryboardWaitingForGpuV1 { At = T0.AddSeconds(waiting) }, id);
        Send(new StoryboardStudioSettingUpV1 { At = T0.AddSeconds(settingUp) }, id);
        Send(new StoryboardCastSheetDrawnV1 { StorageKey = $"k/{id}/cast", ContentType = "image/png", Bytes = 1, Width = 1024, Height = 1024, DrawnAt = T0.AddSeconds(sheet), Provider = "synion" }, id);
        for (var i = 0; i < panels.Length; i++)
            Send(new StoryboardPanelDrawnV1 { Index = i, StorageKey = $"k/{id}/{i}", ContentType = "image/png", Bytes = 1, Width = 1344, Height = 768, DrawnAt = T0.AddSeconds(panels[i]), Provider = "synion" }, id);
        if (complete) Send(new StoryboardDesignCompletedV1 { CompletedAt = T0.AddSeconds(panels[^1]) }, id);
    }

    [Test]
    public void A_film_is_one_asset_its_clips_each_a_clip_asset_made_from_it_its_handling_its_own_and_a_purged_clip_keeps_its_words()
    {
        // 2026-10-08, Synion.Docs#60: a film shot from a keyframe board, one clip per keyframe, what the Renderer cuts (#61).
        const string film = "33333333-3333-4333-8333-333333333333", keyframes = "44444444-4444-4444-8444-444444444444";
        Send(new FilmToBeShotStartedV1
        {
            ProjectId = Project, ProductionId = BoardProduction, FromKeyframesId = keyframes, Title = "Missed Flight", Provider = "synion", Model = "synion-clip-quick", Quality = "quick",
            Clips = [new PlannedClip { Index = 0, Shows = "He runs.", Words = "I can make it.", Seconds = 3, StorageKey = $"k/{film}/clip-0.mp4" },
                     new PlannedClip { Index = 1, Shows = "The gate closes.", Seconds = 2.5, StorageKey = $"k/{film}/clip-1.mp4" }],
            StartedAt = T0
        }, film);
        var doc = Doc("asset://film/" + film);
        Assert.That((doc.Kind, doc.Status, doc.SourceAssetId, Flat.Parse<HandlingFacts>(doc.HandlingJson)!.Command), Is.EqualTo(("film", "pending", "asset://storyboard/" + keyframes, "shoot-film")));
        Send(new FilmWaitingForGpuV1 { At = T0.AddSeconds(2) }, film);
        Send(new FilmStudioSettingUpV1 { At = T0.AddSeconds(30) }, film);
        Send(new FilmStillShootingV1 { At = T0.AddSeconds(70) }, film);
        Assert.That(Flat.Parse<HandlingFacts>(Doc("asset://film/" + film).HandlingJson)!.Still!.Event, Is.EqualTo(nameof(FilmStillShootingV1)));
        Send(new FilmClipShotV1 { Index = 0, StorageKey = $"k/{film}/clip-0.mp4", ContentType = "video/mp4", Bytes = 900_000, Width = 1152, Height = 768, DurationMs = 3_041, ShotAt = T0.AddSeconds(90) }, film);
        Send(new FilmClipFailedV1 { Index = 1, Reason = "PROVIDER_FAILED: boom.", FailedAt = T0.AddSeconds(120) }, film);
        Send(new FilmCompletedV1 { Shot = 1, Failed = 1, CompletedAt = T0.AddSeconds(120) }, film);

        doc = Doc("asset://film/" + film);
        var facts = Flat.Parse<FilmFacts>(doc.FilmJson)!;
        Assert.That((doc.Status, facts.Shot, facts.Failed, facts.Supervised, facts.DerivedFrom), Is.EqualTo(("ready", 1, 1, false, keyframes)));
        var clip = facts.Clips[0];
        Assert.That((clip.Status, clip.DurationMs, clip.Width, clip.AssetId!.StartsWith("asset://clip/"), facts.Clips[1].Status, facts.Clips[1].Reason),
            Is.EqualTo(("ready", (long?)3_041, (int?)1152, true, "failed", "PROVIDER_FAILED: boom.")));
        var asset = Doc(clip.AssetId);
        Assert.That((asset.Kind, asset.Source, asset.SourceAssetId, asset.StorageKey, asset.ContentType, asset.DurationSeconds), Is.EqualTo(("clip", "film", doc.Id, $"k/{film}/clip-0.mp4", "video/mp4", (int?)3)),
            "a clip asset made from the film, what the Renderer cuts scenes from");
        var h = Flat.Parse<HandlingFacts>(doc.HandlingJson)!;
        Assert.That((h.Status, h.Steps.Select(s => s.Event)), Is.EqualTo(("completed", new[] { nameof(FilmToBeShotStartedV1), nameof(FilmWaitingForGpuV1), nameof(FilmStudioSettingUpV1), nameof(FilmClipShotV1), nameof(FilmClipFailedV1), nameof(FilmCompletedV1) })));
        Assert.That(Flat.Parse<List<HandlingRun>>(Doc("history://shoot-film/synion-clip-quick", SynchroniserService.PlatformTenantId).HistoryJson)!, Has.Count.EqualTo(1), "its own command's run");

        Send(new AssetPurgedV1 { AssetId = clip.AssetId, StorageKey = clip.StorageKey!, Bytes = 900_000, Reason = "expired", PurgedAt = T0.AddDays(30) }, Project);
        clip = Flat.Parse<FilmFacts>(Doc("asset://film/" + film).FilmJson)!.Clips[0];
        Assert.That((clip.Status, clip.StorageKey, clip.Shows), Is.EqualTo(("purged", (string?)null, "He runs.")), "its words stay, the key goes");
    }

    [Test]
    public void A_film_based_on_an_earlier_one_names_it_and_its_kept_clips_are_shot_at_the_start_but_never_a_measure()
    {
        // 2026-10-08, the owner: shoot only the missing clips. The kept clip is a clip asset of THIS film, read as kept; the run counts
        // only the clip the studio shot, so the next film of one clip is estimated by it.
        const string film = "77777777-7777-4777-8777-777777777777", earlier = "88888888-8888-4888-8888-888888888888";
        Send(new FilmToBeShotStartedV1
        {
            ProjectId = Project, ProductionId = BoardProduction, FromKeyframesId = "66666666-6666-4666-8666-666666666666", Title = "Missed Flight", Provider = "synion", Model = "synion-clip-quick", Quality = "quick",
            BasedOnFilmId = earlier, StartedAt = T0,
            Clips = [new PlannedClip { Index = 0, Kept = true, Shows = "He runs.", Seconds = 3, StorageKey = $"k/{film}/clip-0.mp4" }, new PlannedClip { Index = 1, Shows = "The gate closes.", Seconds = 3, StorageKey = $"k/{film}/clip-1.mp4" }]
        }, film);
        Send(new FilmClipShotV1 { Index = 0, StorageKey = $"k/{film}/clip-0.mp4", ContentType = "video/mp4", Bytes = 900_000, Width = 1152, Height = 768, DurationMs = 3_000, ShotAt = T0 }, film);
        Send(new FilmClipShotV1 { Index = 1, StorageKey = $"k/{film}/clip-1.mp4", ContentType = "video/mp4", Bytes = 900_000, Width = 1152, Height = 768, DurationMs = 3_000, ShotAt = T0.AddSeconds(90) }, film);
        Send(new FilmCompletedV1 { Shot = 2, Failed = 0, CompletedAt = T0.AddSeconds(90) }, film);

        var facts = Flat.Parse<FilmFacts>(Doc("asset://film/" + film).FilmJson)!;
        Assert.That((facts.BasedOn, facts.Shot, facts.Clips.Select(c => (c.Kept, c.Status))), Is.EqualTo(((string?)earlier, 2, new[] { (true, "ready"), (false, "ready") })));
        Assert.That(Doc(facts.Clips[0].AssetId!).SourceAssetId, Is.EqualTo("asset://film/" + film), "the copy is this film's own clip");
        var run = Flat.Parse<List<HandlingRun>>(Doc("history://shoot-film/synion-clip-quick", SynchroniserService.PlatformTenantId).HistoryJson)!.Single();
        Assert.That((run.Size, run.Steps.Where(s => s.Key.StartsWith("clip#")).Select(s => s.Key)), Is.EqualTo((1, new[] { "clip#1" })), "the studio shot one clip: that is the run");
    }

    [Test]
    public void A_film_the_person_stopped_is_no_run_either()
    {
        const string film = "99999999-9999-4999-8999-999999999999";
        Send(new FilmToBeShotStartedV1
        {
            ProjectId = Project, ProductionId = BoardProduction, FromKeyframesId = "66666666-6666-4666-8666-666666666666", Title = "Missed Flight", Provider = "synion", Model = "synion-clip-quick", Quality = "quick",
            StartedAt = T0, Clips = [new PlannedClip { Index = 0, Shows = "He runs.", Seconds = 3, StorageKey = $"k/{film}/clip-0.mp4" }, new PlannedClip { Index = 1, Shows = "The gate.", Seconds = 3, StorageKey = $"k/{film}/clip-1.mp4" }]
        }, film);
        Send(new FilmClipShotV1 { Index = 0, StorageKey = $"k/{film}/clip-0.mp4", ContentType = "video/mp4", Bytes = 1, Width = 1152, Height = 768, DurationMs = 3_000, ShotAt = T0.AddSeconds(60) }, film);
        Send(new FilmClipFailedV1 { Index = 1, Reason = "FILM_STOPPED: you stopped the film.", FailedAt = T0.AddSeconds(70) }, film);
        Send(new FilmCompletedV1 { Shot = 1, Failed = 1, CompletedAt = T0.AddSeconds(70) }, film);
        Assert.That(() => Doc("history://shoot-film/synion-clip-quick", SynchroniserService.PlatformTenantId), Throws.TypeOf<KeyNotFoundException>());
    }

    [Test]
    public void A_film_completed_with_clips_given_up_on_is_no_run_for_the_next_films_estimate()
    {
        // Copilot's review of Synion.Synchroniser#21: storyboard-pm abandoned it with a clip shot, so it completed with the rest given up on;
        // its time is the deadline's, not the studio's, and must not teach the next film how long a shoot takes.
        const string film = "55555555-5555-4555-8555-555555555555";
        Send(new FilmToBeShotStartedV1
        {
            ProjectId = Project, ProductionId = BoardProduction, FromKeyframesId = "66666666-6666-4666-8666-666666666666", Title = "Missed Flight", Provider = "synion", Model = "synion-clip-fine", Quality = "fine",
            Clips = [new PlannedClip { Index = 0, Shows = "He runs.", Seconds = 3, StorageKey = $"k/{film}/clip-0.mp4" }, new PlannedClip { Index = 1, Shows = "The gate closes.", Seconds = 3, StorageKey = $"k/{film}/clip-1.mp4" }],
            StartedAt = T0
        }, film);
        Send(new FilmClipShotV1 { Index = 0, StorageKey = $"k/{film}/clip-0.mp4", ContentType = "video/mp4", Bytes = 900_000, Width = 1920, Height = 1080, DurationMs = 3_000, ShotAt = T0.AddMinutes(50) }, film);
        Send(new FilmClipFailedV1 { Index = 1, Reason = "FILM_ABANDONED: not shot within 60 minutes", FailedAt = T0.AddMinutes(60) }, film);
        Send(new FilmCompletedV1 { Shot = 1, Failed = 1, CompletedAt = T0.AddMinutes(60) }, film);

        Assert.That(Flat.Parse<HandlingFacts>(Doc("asset://film/" + film).HandlingJson)!.Status, Is.EqualTo("completed"));
        Assert.That(() => Doc("history://shoot-film/synion-clip-fine", SynchroniserService.PlatformTenantId), Throws.TypeOf<KeyNotFoundException>(), "a film given up on is not a run: no history is written");
    }

    [Test]
    public void A_keyframe_board_names_the_pencil_board_it_was_made_from_and_is_estimated_only_by_its_own_runs()
    {
        // 2026-10-08, Synion.Docs#59: a film's keyframes, made from a ready pencil board, are the derive-keyframes command's handling.
        StudioBoard("11111111-1111-4111-8111-111111111111", waiting: 3, settingUp: 8, sheet: 40, panels: [50, 60]);
        const string keyframes = "22222222-2222-4222-8222-222222222222";
        Send(new StoryboardDesignToBeSupervisedStartedV1
        {
            ProjectId = Project, ProductionId = BoardProduction, Title = "Tomas leaves", Provider = "synion", Model = "synion-keyframe", Imagined = true,
            Style = new StyleFacts { Preset = "realistic" }, Panels = [.. Enumerable.Range(0, 2).Select(i => new PlannedPanel { Index = i, Shows = $"shot {i}", StorageKey = $"k/{keyframes}/{i}" })], StartedAt = T0
        }, keyframes);
        Send(new StoryboardKeyframesDerivedV1 { FromStoryboardId = "11111111-1111-4111-8111-111111111111", DerivedAt = T0 }, keyframes);
        var board = Flat.Parse<StoryboardFacts>(Doc("asset://storyboard/" + keyframes).StoryboardJson)!;
        var h = HandlingOf(keyframes);
        Assert.That(Doc("asset://storyboard/" + keyframes).SourceAssetId, Is.EqualTo("asset://storyboard/11111111-1111-4111-8111-111111111111"), "made from the pencil board, as a read can ask");
        Assert.That((board.DerivedFrom, h.Command, h.Estimate), Is.EqualTo(("11111111-1111-4111-8111-111111111111", "derive-keyframes", (HandlingEstimate?)null)),
            "a pencil board's run says nothing of how long keyframes take");
        Assert.That(Messages<AssetChanged>().Last().Event, Is.EqualTo(nameof(StoryboardKeyframesDerivedV1)), "the page hears it");
        Send(new StoryboardCastSheetGivenV1 { StorageKey = "k/photo.jpg", ContentType = "image/jpeg", AssetId = "asset://image/abc", Cast = "Tomas: the traveller", GivenAt = T0 }, keyframes);
        Send(new StoryboardWaitingForGpuV1 { At = T0.AddSeconds(2) }, keyframes);
        // Told again later (a replayed fold): no news, nothing estimated or written again (Copilot's review of Synion.Synchroniser#20).
        var told = Messages<AssetChanged>().Count();
        var before = Doc("asset://storyboard/" + keyframes).HandlingJson;
        Send(new StoryboardKeyframesDerivedV1 { FromStoryboardId = "11111111-1111-4111-8111-111111111111", DerivedAt = T0 }, keyframes);
        Assert.That((Messages<AssetChanged>().Count(), Doc("asset://storyboard/" + keyframes).HandlingJson), Is.EqualTo((told, before)));
        foreach (var i in new[] { 0, 1 })
            Send(new StoryboardPanelDrawnV1 { Index = i, StorageKey = $"k/{keyframes}/{i}", ContentType = "image/png", Bytes = 1, Width = 1536, Height = 864, DrawnAt = T0.AddSeconds(30 + i * 10), Provider = "synion" }, keyframes);
        Send(new StoryboardDesignCompletedV1 { CompletedAt = T0.AddSeconds(40) }, keyframes);
        Assert.That(Flat.Parse<List<HandlingRun>>(Doc("history://derive-keyframes/synion-keyframe", SynchroniserService.PlatformTenantId).HistoryJson)!, Has.Count.EqualTo(1), "kept as its own command's run");
        Assert.That(Flat.Parse<List<HandlingRun>>(Doc(StudioHistory, SynchroniserService.PlatformTenantId).HistoryJson)!, Has.Count.EqualTo(1), "the pencil boards' history holds only the pencil board");
        Assert.That(Flat.Parse<StoryboardFacts>(Doc("asset://storyboard/11111111-1111-4111-8111-111111111111").StoryboardJson)!.DerivedFrom, Is.Null, "a board designed itself");
    }

    [Test]
    public void A_change_of_panels_names_what_it_changes_and_one_that_drew_nothing_is_marked_so()
    {
        // 2026-10-09, the owner: write-panels and the others are new versions of a board; the version says what it changes, and one that
        // drew nothing is not one of the day's boards a design is held to.
        const string version = "33333333-3333-4333-8333-333333333333";
        Send(new StoryboardDesignToBeSupervisedStartedV1
        {
            ProjectId = Project, ProductionId = BoardProduction, Title = "Tomas leaves", Provider = "openai", Model = "gpt-image-2.5-flare", Imagined = true,
            Style = new StyleFacts { Preset = "minimal" }, Panels = [.. Enumerable.Range(0, 2).Select(i => new PlannedPanel { Index = i, Shows = $"shot {i}", StorageKey = $"k/{version}/{i}" })], StartedAt = T0
        }, version);
        Send(new StoryboardPanelsChangedV1 { Kind = "write-panels", FromStoryboardId = "11111111-1111-4111-8111-111111111111", Draws = 0, ChangedAt = T0 }, version);
        var doc = Doc("asset://storyboard/" + version);
        var board = Flat.Parse<StoryboardFacts>(doc.StoryboardJson)!;
        Assert.That((board.Change!.Kind, board.Change.From, board.Change.Draws, doc.DrawsNothing), Is.EqualTo(("write-panels", "11111111-1111-4111-8111-111111111111", 0, (bool?)true)));
        Assert.That((HandlingOf(version).Command, HandlingOf(version).Estimate), Is.EqualTo(("write-panels", (HandlingEstimate?)null)), "its own command's handling, never estimated by a board's drawing");
        Assert.That(Messages<AssetChanged>().Last().Event, Is.EqualTo(nameof(StoryboardPanelsChangedV1)), "the page hears it");
        var told = Messages<AssetChanged>().Count();
        Send(new StoryboardPanelsChangedV1 { Kind = "write-panels", FromStoryboardId = "11111111-1111-4111-8111-111111111111", Draws = 0, ChangedAt = T0 }, version);
        Assert.That(Messages<AssetChanged>().Count(), Is.EqualTo(told), "told twice: no news");

        const string drawn = "44444444-4444-4444-8444-444444444444";
        Send(new StoryboardDesignToBeSupervisedStartedV1
        {
            ProjectId = Project, ProductionId = BoardProduction, Title = "Tomas leaves", Provider = "openai", Model = "gpt-image-2.5-flare", Imagined = true,
            Style = new StyleFacts { Preset = "minimal" }, Panels = [new PlannedPanel { Index = 0, Shows = "shot 0", StorageKey = $"k/{drawn}/0" }], StartedAt = T0
        }, drawn);
        Send(new StoryboardPanelsChangedV1 { Kind = "draw-panels", FromStoryboardId = version, Draws = 1, ChangedAt = T0 }, drawn);
        Assert.That(Doc("asset://storyboard/" + drawn).DrawsNothing, Is.False, "a change that draws counts as a board a day");
    }

    [Test]
    public void What_holds_from_one_panel_to_the_next_is_kept_on_each_panel_and_a_steering_folds_nothing()
    {
        // 2026-10-09, the owner: the panels' words did not connect; the Generator records what holds from panel to panel beside the start.
        const string board = "55555555-5555-4555-8555-555555555555";
        Send(new StoryboardDesignToBeSupervisedStartedV1
        {
            ProjectId = Project, ProductionId = BoardProduction, Title = "Tomas leaves", Provider = "openai", Model = "gpt-image-2.5-flare", Imagined = true,
            Style = new StyleFacts { Preset = "minimal" }, Panels = [.. Enumerable.Range(0, 2).Select(i => new PlannedPanel { Index = i, Shows = $"shot {i}", StorageKey = $"k/{board}/{i}" })], StartedAt = T0
        }, board);
        Send(new StoryboardContinuityV1 { Panels = [new PanelContinuity { Index = 1, Continuity = "Same platform; Tomas still faces screen-left." }], At = T0 }, board);
        var panels = Flat.Parse<StoryboardFacts>(Doc("asset://storyboard/" + board).StoryboardJson)!.Panels;
        Assert.That((panels[0].Continuity, panels[1].Continuity), Is.EqualTo(((string?)null, "Same platform; Tomas still faces screen-left.")));
        Assert.That(Messages<AssetChanged>().Last().Event, Is.EqualTo(nameof(StoryboardContinuityV1)), "the page hears it");
        // Sudio.Docs#128: each panel's role and module, onto the panel it names.
        Send(new StoryboardModulesV1 { Panels = [new PanelModuleFacts { Index = 0, Role = "explain", Module = "leaving" }, new PanelModuleFacts { Index = 1, Role = "act", Module = "leaving" }, new PanelModuleFacts { Index = 7, Role = "act" }], At = T0 }, board);
        panels = Flat.Parse<StoryboardFacts>(Doc("asset://storyboard/" + board).StoryboardJson)!.Panels;
        Assert.That(panels.Select(p => (p.Role, p.Module)), Is.EqualTo(new[] { ((string?)"explain", (string?)"leaving"), ("act", "leaving") }));
        // What it says replaces what was there, a blank clearing it; the same said again is no change and tells nobody.
        Send(new StoryboardModulesV1 { Panels = [new PanelModuleFacts { Index = 0, Role = " ", Module = "arriving" }], At = T0 }, board);
        panels = Flat.Parse<StoryboardFacts>(Doc("asset://storyboard/" + board).StoryboardJson)!.Panels;
        Assert.That(panels.Select(p => (p.Role, p.Module)), Is.EqualTo(new[] { ((string?)null, (string?)"arriving"), ("act", "leaving") }));
        var heard = Messages<AssetChanged>().Count();
        Send(new StoryboardModulesV1 { Panels = [new PanelModuleFacts { Index = 1, Role = "act", Module = "leaving" }], At = T0 }, board);
        Assert.That(Messages<AssetChanged>().Count(), Is.EqualTo(heard), "nothing changed, nothing told");
        var told = Messages<AssetChanged>().Count();
        Send(new StoryboardSteeredV1 { ProductionId = BoardProduction, Kind = "write-panels", Request = "Keep the pictures.", SteeredAt = T0 }, board);
        Assert.That(Messages<AssetChanged>().Count(), Is.EqualTo(told), "a steering is the brief's, noted through the Composer");
    }

    [Test]
    public void A_designs_handling_is_its_steps_in_order_a_check_reading_it_still_going_says_when_and_the_page_hears_every_one()
    {
        StudioBoard(Storyboard, waiting: 5, settingUp: 70, sheet: 100, panels: [110, 120], complete: false);
        // A check read it still drawing: no step, the time it was read, and the page hears it.
        Send(new StoryboardStillDrawingV1 { At = T0.AddSeconds(150) }, Storyboard);
        var h = HandlingOf(Storyboard);
        Assert.That((h.Command, h.Status, h.StartedAt, h.Still!.Event, h.Still.At, h.Estimate), Is.EqualTo(("design-storyboard", "running", T0, nameof(StoryboardStillDrawingV1), T0.AddSeconds(150), (HandlingEstimate?)null)),
            "the first board of its drawer: nothing to estimate from, and none made up");
        Assert.That(Messages<AssetChanged>().Last().Event, Is.EqualTo(nameof(StoryboardStillDrawingV1)), "the page hears that it is being checked");
        // An older reading arriving late is no news: nothing written, nothing told (Copilot's review).
        var told = Messages<AssetChanged>().Count();
        Send(new StoryboardStillDrawingV1 { At = T0.AddSeconds(140) }, Storyboard);
        Assert.That((HandlingOf(Storyboard).Still!.At, Messages<AssetChanged>().Count()), Is.EqualTo((T0.AddSeconds(150), told)));
        // Told twice (a replayed fold): kept once, and not written again.
        Send(new StoryboardWaitingForGpuV1 { At = T0.AddSeconds(5) }, Storyboard);
        Assert.That(Messages<AssetChanged>().Count(), Is.EqualTo(told), "a replayed wait is no news");
        Send(new StoryboardDesignCompletedV1 { CompletedAt = T0.AddSeconds(160) }, Storyboard);
        h = HandlingOf(Storyboard);
        Assert.That(h.Steps.Select(s => (s.Event, s.At, s.Index, s.Key)), Is.EqualTo(new (string, DateTime, int?, string?)[]
        {
            (nameof(StoryboardDesignToBeSupervisedStartedV1), T0, null, nameof(StoryboardDesignToBeSupervisedStartedV1)),
            (nameof(StoryboardCastSheetToBeDrawnV1), T0, null, nameof(StoryboardCastSheetToBeDrawnV1)),
            (nameof(StoryboardWaitingForGpuV1), T0.AddSeconds(5), null, nameof(StoryboardWaitingForGpuV1)),
            (nameof(StoryboardStudioSettingUpV1), T0.AddSeconds(70), null, nameof(StoryboardStudioSettingUpV1)),
            (nameof(StoryboardCastSheetDrawnV1), T0.AddSeconds(100), null, "sheet"),
            (nameof(StoryboardPanelDrawnV1), T0.AddSeconds(110), 0, "panel#1"),
            (nameof(StoryboardPanelDrawnV1), T0.AddSeconds(120), 1, "panel#2"),
            (nameof(StoryboardDesignCompletedV1), T0.AddSeconds(160), null, nameof(StoryboardDesignCompletedV1)),
        }));
        Assert.That((h.Status, h.EndedAt, h.Still, h.Estimate), Is.EqualTo(("completed", (DateTime?)T0.AddSeconds(160), (HandlingStill?)null, (HandlingEstimate?)null)));
        Assert.That(Messages<AssetChanged>().Where(m => m.AssetId == Board).Select(m => m.Event), Does.Contain(nameof(StoryboardWaitingForGpuV1)).And.Contain(nameof(StoryboardStudioSettingUpV1)));
    }

    [Test]
    public void A_completed_design_is_a_run_of_its_drawer_and_the_next_board_is_estimated_from_the_runs_it_is_still_like()
    {
        StudioBoard("11111111-1111-4111-8111-111111111111", waiting: 3, settingUp: 8, sheet: 40, panels: [50, 60]);     // warm: a minute
        StudioBoard("22222222-2222-4222-8222-222222222222", waiting: 3, settingUp: 500, sheet: 540, panels: [560, 580]);  // cold: the image pulled first
        var runs = Flat.Parse<List<HandlingRun>>(Doc(StudioHistory, SynchroniserService.PlatformTenantId).HistoryJson)!;
        Assert.That(runs.Select(r => (r.Shape, r.Size, r.Seconds)), Is.EqualTo(new[] { ("sheet", 2, 60), ("sheet", 2, 580) }), "in the platform's partition: how long the studio takes is the same for every account");
        Assert.That(runs[1].Steps.Select(st => (st.Key, st.At)), Is.EqualTo(new[] { (nameof(StoryboardDesignToBeSupervisedStartedV1), 0), (nameof(StoryboardCastSheetToBeDrawnV1), 0),
            (nameof(StoryboardWaitingForGpuV1), 3), (nameof(StoryboardStudioSettingUpV1), 500), ("sheet", 540), ("panel#1", 560), ("panel#2", 580), (nameof(StoryboardDesignCompletedV1), 580) }));

        const string next = "33333333-3333-4333-8333-333333333333";
        Send(new StoryboardDesignToBeSupervisedStartedV1
        {
            ProjectId = Project, ProductionId = BoardProduction, Title = "Again", Provider = "synion", Model = "synion-pencil", Style = new StyleFacts { Preset = "hitchcock" },
            Panels = [new PlannedPanel { Index = 0, Shows = "a", StorageKey = "k0" }, new PlannedPanel { Index = 1, Shows = "b", StorageKey = "k1" }], StartedAt = T0
        }, next);
        Send(new StoryboardCastSheetToBeDrawnV1 { StorageKey = "kc", Cast = "Tomas.", StartedAt = T0 }, next);
        var e = HandlingOf(next).Estimate!;
        Assert.That((e.Runs, e.TypicalSeconds, e.UpToSeconds, e.RemainingSeconds, e.Longer, e.At), Is.EqualTo((2, 320, 580, (int?)320, false, T0)), "at the start: like both");
        Send(new StoryboardWaitingForGpuV1 { At = T0.AddSeconds(3) }, next);
        Send(new StoryboardStillWaitingForGpuV1 { At = T0.AddSeconds(33) }, next);
        e = HandlingOf(next).Estimate!;
        Assert.That((e.RemainingSeconds, e.Longer, e.At), Is.EqualTo(((int?)547, false, T0.AddSeconds(33))), "30 s into the wait: the warm run waited 5 s, so only the cold start is like it — 580 - 3 - 30 left");
        Send(new StoryboardStillWaitingForGpuV1 { At = T0.AddSeconds(600) }, next);
        Send(new StoryboardWaitingForGpuV1 { At = T0.AddSeconds(3) }, next);
        e = HandlingOf(next).Estimate!;
        Assert.That(e.At, Is.EqualTo(T0.AddSeconds(600)), "a replayed step never rewinds the estimate to its old moment (Copilot's review)");
        Assert.That((e.RemainingSeconds, e.Longer), Is.EqualTo(((int?)null, true)), "waited longer than any run it is like: longer than usual, no number made up");
        Assert.That(HandlingOf(next).Still!.At, Is.EqualTo(T0.AddSeconds(600)));
        Send(new StoryboardStudioSettingUpV1 { At = T0.AddSeconds(610) }, next);
        Assert.That(HandlingOf(next).Still, Is.Null, "a step is newer than the last reading");
        Assert.That(HandlingOf(next).Estimate!.RemainingSeconds, Is.EqualTo(66), "a new step is compared from where it starts: both runs stayed in the set-up longer than 0 s, 52 and 80 s were left after it, the middle is 66");
    }

    [Test]
    public void The_studios_drawer_is_estimated_only_from_runs_that_told_the_gpu_wait()
    {
        // The owner, 2026-10-08: the studio's boards from before the waits were told (every panel reported at the end, the weights read
        // from a slow disk) say nothing of how long one takes now. Such a run is kept, and not read.
        const string before = "66666666-6666-4666-8666-666666666666";
        Send(new StoryboardDesignToBeSupervisedStartedV1
        {
            ProjectId = Project, ProductionId = BoardProduction, Title = "Before", Provider = "synion", Model = "synion-pencil", Style = new StyleFacts { Preset = "hitchcock" },
            Panels = [new PlannedPanel { Index = 0, Shows = "a", StorageKey = "kb0" }, new PlannedPanel { Index = 1, Shows = "b", StorageKey = "kb1" }], StartedAt = T0
        }, before);
        Send(new StoryboardCastSheetToBeDrawnV1 { StorageKey = "kbc", Cast = "Tomas.", StartedAt = T0 }, before);
        Send(new StoryboardCastSheetDrawnV1 { StorageKey = "kbc", ContentType = "image/png", Bytes = 1, Width = 1, Height = 1, DrawnAt = T0.AddSeconds(1400), Provider = "synion" }, before);
        foreach (var i in new[] { 0, 1 }) Send(new StoryboardPanelDrawnV1 { Index = i, StorageKey = $"kb{i}", ContentType = "image/png", Bytes = 1, Width = 1, Height = 1, DrawnAt = T0.AddSeconds(1400), Provider = "synion" }, before);
        Send(new StoryboardDesignCompletedV1 { CompletedAt = T0.AddSeconds(1400) }, before);
        Assert.That(Flat.Parse<List<HandlingRun>>(Doc(StudioHistory, SynchroniserService.PlatformTenantId).HistoryJson)!, Has.Count.EqualTo(1), "kept");

        StudioBoard("77777777-7777-4777-8777-777777777777", waiting: 3, settingUp: 8, sheet: 40, panels: [50, 60], complete: false);
        Assert.That(HandlingOf("77777777-7777-4777-8777-777777777777").Estimate, Is.Null, "a run from before the waits is not read: none to read yet");
        Send(new StoryboardDesignCompletedV1 { CompletedAt = T0.AddSeconds(60) }, "77777777-7777-4777-8777-777777777777");

        StudioBoard("88888888-8888-4888-8888-888888888888", waiting: 3, settingUp: 8, sheet: 40, panels: [50, 60], complete: false);
        var e = HandlingOf("88888888-8888-4888-8888-888888888888").Estimate!;
        Assert.That((e.Runs, e.TypicalSeconds, e.UpToSeconds), Is.EqualTo((1, 60, 60)), "only the run that told the wait");
    }

    [Test]
    public void A_providers_board_tells_the_panels_going_out_after_the_sheet_as_a_step()
    {
        // Copilot's review of Synion.Synchroniser#18: the panels that waited for the sheet go to the provider with it, a step of its own.
        StartBoard(Panel(0, "Tomas opens the laptop."));
        Send(new StoryboardCastSheetToBeDrawnV1 { StorageKey = CastKey, Cast = "Tomas.", StartedAt = T0 }, Storyboard);
        Send(new StoryboardCastSheetDrawnV1 { StorageKey = CastKey, ContentType = "image/png", Bytes = 1, Width = 1, Height = 1, DrawnAt = T0.AddSeconds(20), Provider = "openai", OwnKey = true }, Storyboard);
        Send(new StoryboardPanelsSubmittedV1 { SubmittedAt = T0.AddSeconds(21) }, Storyboard);
        Assert.That(HandlingOf(Storyboard).Steps.Select(s => (s.Event, s.At)).Last(), Is.EqualTo((nameof(StoryboardPanelsSubmittedV1), T0.AddSeconds(21))));
        Assert.That(Messages<AssetChanged>().Last().Event, Is.EqualTo(nameof(StoryboardPanelsSubmittedV1)));
    }

    [Test]
    public void A_design_that_failed_or_was_given_up_is_no_run_and_a_board_from_before_the_handlings_is_left_as_it_is()
    {
        StudioBoard("44444444-4444-4444-8444-444444444444", waiting: 3, settingUp: 8, sheet: 40, panels: [50], complete: false);
        Send(new StoryboardDesignFailedV1 { Reason = "NO_PANEL_DRAWN: x.", FailedAt = T0.AddSeconds(60) }, "44444444-4444-4444-8444-444444444444");
        Assert.That(HandlingOf("44444444-4444-4444-8444-444444444444").Status, Is.EqualTo("failed"));
        const string abandoned = "55555555-5555-4555-8555-555555555555";
        StudioBoard(abandoned, waiting: 3, settingUp: 8, sheet: 40, panels: [50], complete: false, planned: 2);
        Send(new StoryboardPanelFailedV1 { Index = 1, Reason = "DESIGN_ABANDONED: past its 30-minute deadline.", FailedAt = T0.AddMinutes(30) }, abandoned);
        Send(new StoryboardDesignCompletedV1 { CompletedAt = T0.AddMinutes(30) }, abandoned);
        Assert.That(HandlingOf(abandoned).Status, Is.EqualTo("completed"), "the person's handling ended");
        Assert.That(_store.Docs.Values.Any(d => d.DocType == DocTypes.HandlingHistory), Is.False, "neither says how long a board takes");

        // A board started before the handlings: nothing to step or to say it on, and no harm done.
        StartBoard(Panel(0, "x"));
        Doc(Board).HandlingJson = null;
        var told = Messages<AssetChanged>().Count();
        Send(new StoryboardStillDrawingV1 { At = T0.AddSeconds(40) }, Storyboard);
        Send(new StoryboardPanelDrawnV1 { Index = 0, StorageKey = PanelKey(0), ContentType = "image/png", Bytes = 1, Width = 1, Height = 1, DrawnAt = T0.AddSeconds(50) }, Storyboard);
        Assert.That((Doc(Board).HandlingJson, BoardFacts().Drawn, Messages<AssetChanged>().Count() > told), Is.EqualTo(((string?)null, 1, true)), "the still is not told; the panel is, as before");
    }

    // ── Rehearsals (2026-10-04): the recording's walk with no video; a board's panels are drawn from its frames ──

    private const string RehearsalId = "9e1f5c7d-4a6b-4c8d-9e0f-3a4b5c6d7e8f";
    private const string Rehearsal = "asset://rehearsal/" + RehearsalId;
    private const string Frame0 = "asset://image/0a1b2c3d-1111-4222-8333-444444444444";
    private const string Frame1 = "asset://image/1a2b3c4d-1111-4222-8333-444444444444";

    private void Rehearse(string asset = Rehearsal, string id = RehearsalId) => Send(new WalkthroughRehearsalRequestedV1
    {
        TenantId = Tenant, ProjectId = Project, AssetId = asset, StartUrl = "https://synion.io/", Viewport = "desktop", Width = 1280, Height = 720, RequestedAt = T0,
        Steps = [new WalkthroughStep { Index = 0, Kind = "navigate", Url = "https://synion.io/" }, new WalkthroughStep { Index = 1, Kind = "click", Text = "Sign in" },
                 new WalkthroughStep { Index = 2, Kind = "upload", Text = "Choose file", FileAssetId = "asset://file/e1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c60" }]
    }, id);

    [Test]
    public void A_rehearsal_is_an_asset_with_no_file_whose_steps_are_marked_and_whose_frames_are_images_as_a_recordings_are()
    {
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Acme Cloud", Purpose = "other", StartedAt = T0 }, Project);
        _hub.TenantMessages.Clear();
        Rehearse();
        var pending = Doc(Rehearsal);
        Assert.That((pending.DocType, pending.Kind, pending.Source, pending.Status, pending.ProjectId, pending.CorrelationId, pending.SourceUrl, pending.Width, pending.Height, pending.CreatedAt),
            Is.EqualTo((DocTypes.Asset, "rehearsal", "capturer", "pending", (string?)Project, RehearsalId, (string?)"https://synion.io/", (int?)1280, (int?)720, (DateTime?)T0)));
        Assert.That((pending.StorageKey, pending.ContentType, pending.Bytes), Is.EqualTo(((string?)null, (string?)null, 0L)), "it has no file");
        var asked = Flat.Parse<List<StepEntry>>(pending.StepsJson)!;
        Assert.That((asked.Select(s => s.Kind), asked[1].Text, asked[2].FileAssetId), Is.EqualTo((new[] { "navigate", "click", "upload" }, "Sign in", "asset://file/e1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c60")), "the steps as a recording keeps them");

        Send(new WalkthroughRehearsedV1
        {
            AssetId = Rehearsal, DurationMs = 9_400, RehearsedAt = T0.AddSeconds(12),
            Marks = [new StepMark { Index = 0, Kind = "navigate", AtMs = 0, PageTitle = "Synion", PageUrl = "https://synion.io/", Headings = ["What it does"], FrameAssetId = Frame0, FrameBytes = 41_000 },
                     new StepMark { Index = 1, Kind = "click", AtMs = 4200, Box = new StepBox { X = 10, Y = 20, Width = 100, Height = 30 }, PageTitle = "Sign in", PageUrl = "https://synion.io/sign-in", FrameAssetId = Frame1, FrameBytes = 38_000 },
                     new StepMark { Index = 2, Kind = "upload", AtMs = 7100 }]
        }, RehearsalId);
        var ready = Doc(Rehearsal);
        Assert.That((ready.Status, ready.ReadyAt, ready.DurationSeconds, ready.LastError, ready.StorageKey, ready.ContentType, ready.Bytes),
            Is.EqualTo(("ready", (DateTime?)T0.AddSeconds(12), (int?)9, (string?)null, (string?)null, (string?)null, 0L)), "ready, and still no file");
        var steps = Flat.Parse<List<StepEntry>>(ready.StepsJson)!;
        Assert.That((steps[0].AtMs, steps[0].PageTitle, steps[0].PageUrl, steps[0].Headings![0], steps[0].FrameAssetId), Is.EqualTo(((int?)0, "Synion", "https://synion.io/", "What it does", Frame0)));
        Assert.That((steps[1].AtMs, steps[1].Box!.Width, steps[1].PageTitle, steps[1].FrameAssetId, steps[1].Text), Is.EqualTo(((int?)4200, 100, "Sign in", Frame1, "Sign in")), "the page a panel says it was drawn from");
        Assert.That((steps[2].AtMs, steps[2].FrameAssetId, steps[2].FileAssetId), Is.EqualTo(((int?)7100, (string?)null, "asset://file/e1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c60")));

        // Each frame is the image asset a recording's frame is: the project's, the capturer's, ready, under the frame key, made from nothing.
        var image = Doc(Frame1);
        Assert.That((image.DocType, image.Kind, image.Source, image.Status, image.ContentType, image.Bytes, image.StorageKey, image.ProjectId),
            Is.EqualTo((DocTypes.Asset, "image", "capturer", "ready", "image/png", 38_000L, $"{Tenant}/{Project}/image/1a2b3c4d-1111-4222-8333-444444444444", Project)));
        Assert.That((image.CorrelationId, image.SourceUrl, image.Width, image.Height, image.SourceAssetId, image.CreatedAt, image.ReadyAt),
            Is.EqualTo((RehearsalId, (string?)"https://synion.io/sign-in", (int?)1280, (int?)720, (string?)null, (DateTime?)T0.AddSeconds(12), (DateTime?)T0.AddSeconds(12))), "the rehearsal's correlation id");
        Assert.That(Doc(Frame0).Bytes, Is.EqualTo(41_000L));

        Assert.That(Messages<AssetChanged>().Select(m => (m.AssetId, m.Kind, m.Status, m.ProjectId, m.Event)),
            Is.EqualTo(new[] { (Rehearsal, "rehearsal", "pending", (string?)Project, nameof(WalkthroughRehearsalRequestedV1)), (Rehearsal, "rehearsal", "ready", Project, nameof(WalkthroughRehearsedV1)) }), "told as a recording is");

        // The project's archive dates it and its frames with every other asset; the janitor's purge of it removes no file and leaves the frames their own date.
        var expires = T0.AddDays(1).Add(SynchroniserService.ArchivedAssetRetention);
        Send(new ProjectArchivedV1 { ArchivedAt = T0.AddDays(1) }, Project);
        Assert.That((Doc(Rehearsal).ExpiresAt, Doc(Frame0).ExpiresAt, Doc(Frame1).ExpiresAt), Is.EqualTo(((DateTime?)expires, (DateTime?)expires, (DateTime?)expires)));
        Send(new AssetPurgedV1 { AssetId = Rehearsal, StorageKey = "", Bytes = 0, Reason = "archived", PurgedAt = expires }, Project);
        Assert.That((Doc(Rehearsal).PurgedAt, Doc(Frame0).PurgedAt, Doc(Frame0).ExpiresAt), Is.EqualTo(((DateTime?)expires, (DateTime?)null, (DateTime?)expires)));
    }

    [Test]
    public void A_failed_rehearsal_names_the_step_that_failed_and_keeps_the_steps_that_ran_and_their_frames()
    {
        Rehearse();
        Send(new WalkthroughRehearsalFailedV1
        {
            AssetId = Rehearsal, Reason = "TARGET_NOT_FOUND: no visible element with that text.", FailedStep = 2, FailedAt = T0.AddSeconds(20),
            Marks = [new StepMark { Index = 0, Kind = "navigate", AtMs = 0, PageTitle = "Synion", PageUrl = "https://synion.io/", FrameAssetId = Frame0, FrameBytes = 41_000 },
                     new StepMark { Index = 1, Kind = "click", AtMs = 4200, Box = new StepBox { X = 10, Y = 20, Width = 100, Height = 30 } }]
        }, RehearsalId);

        var doc = Doc(Rehearsal);
        Assert.That((doc.Status, doc.LastError, doc.ReadyAt, doc.StorageKey), Is.EqualTo(("failed", (string?)"STEP_2: TARGET_NOT_FOUND: no visible element with that text.", (DateTime?)null, (string?)null)), "the words a failed recording reads");
        var steps = Flat.Parse<List<StepEntry>>(doc.StepsJson)!;
        Assert.That((steps[0].AtMs, steps[0].PageTitle, steps[0].FrameAssetId, steps[1].AtMs, steps[1].Box!.Width), Is.EqualTo(((int?)0, "Synion", Frame0, (int?)4200, 100)), "the steps that ran, to fix the one that did not");
        Assert.That((steps[2].AtMs, steps[2].Kind), Is.EqualTo(((int?)null, "upload")), "the step that failed never landed");
        var image = Doc(Frame0);
        Assert.That((image.Kind, image.Source, image.Status, image.Bytes, image.ProjectId, image.CorrelationId), Is.EqualTo(("image", "capturer", "ready", 41_000L, Project, RehearsalId)));
        var told = Messages<AssetChanged>().Last();
        Assert.That((told.AssetId, told.Kind, told.Status, told.Event), Is.EqualTo((Rehearsal, "rehearsal", "failed", nameof(WalkthroughRehearsalFailedV1))));

        // A walk that never reached a step names none: the recorder's reason alone, no marks, no frames.
        const string unreachedId = "0f2a6d8e-5b7c-4d9e-8f1a-4b5c6d7e8f9a"; const string unreached = "asset://rehearsal/" + unreachedId;
        Rehearse(unreached, unreachedId);
        Send(new WalkthroughRehearsalFailedV1 { AssetId = unreached, Reason = "SITE_UNREACHABLE: the start page did not answer.", FailedAt = T0.AddSeconds(5) }, unreachedId);
        Assert.That((Doc(unreached).Status, Doc(unreached).LastError), Is.EqualTo(("failed", (string?)"SITE_UNREACHABLE: the start page did not answer.")));

        // A rehearsal this index never saw asked for has no document to fold onto: a gap, logged and skipped — its frames with it.
        const string never = "asset://rehearsal/1a3b7e9f-6c8d-4e0f-9a2b-5c6d7e8f9a0b";
        _hub.TenantMessages.Clear();
        Send(new WalkthroughRehearsedV1 { AssetId = never, DurationMs = 1, RehearsedAt = T0, Marks = [new StepMark { Index = 0, Kind = "navigate", FrameAssetId = Frame1, FrameBytes = 1 }] }, "1a3b7e9f-6c8d-4e0f-9a2b-5c6d7e8f9a0b");
        Assert.That((_store.Docs.Keys.Any(k => k.Contains(never) || k.Contains(Frame1)), _hub.TenantMessages.Count), Is.EqualTo((false, 0)));
    }

    /// <summary>
    /// What the page offered to click after a step (2026-10-04) rides its mark into the step, as its headings do: a rehearsal's and a
    /// recording's, ready or failed. A mark written before the member replays with none.
    /// </summary>
    [Test]
    public void A_mark_carries_what_the_page_offered_to_click_into_its_step_rehearsed_or_recorded_and_an_older_mark_carries_none()
    {
        StepMark[] marks = [new() { Index = 0, Kind = "navigate", AtMs = 0, PageTitle = "Synion", Headings = ["What it does"], Clickable = ["Sign in", "Pricing"] }, new() { Index = 1, Kind = "click", AtMs = 4200 }];
        void Carried(string asset, string what)
        {
            var steps = Flat.Parse<List<StepEntry>>(Doc(asset).StepsJson)!;
            Assert.That((steps[0].Clickable, steps[0].Headings, steps[1].Clickable, steps[1].AtMs), Is.EqualTo((new[] { "Sign in", "Pricing" }, new[] { "What it does" }, (List<string>?)null, (int?)4200)), what);
            Assert.That(Doc(asset).StepsJson, Does.Contain("\"Headings\":[\"What it does\"],\"Clickable\":[\"Sign in\",\"Pricing\"]"), what);
        }

        Rehearse();
        Send(new WalkthroughRehearsedV1 { AssetId = Rehearsal, DurationMs = 9_400, RehearsedAt = T0.AddSeconds(12), Marks = [.. marks] }, RehearsalId);
        Carried(Rehearsal, "a rehearsal");

        const string failedId = "2b4c8f0a-7d9e-4f1a-8b3c-6d7e8f9a0b1c"; const string failed = "asset://rehearsal/" + failedId;
        Rehearse(failed, failedId);
        Send(new WalkthroughRehearsalFailedV1 { AssetId = failed, Reason = "TARGET_NOT_FOUND: no visible element with that text.", FailedStep = 2, FailedAt = T0.AddSeconds(20), Marks = [.. marks] }, failedId);
        Carried(failed, "a failed rehearsal: what could be clicked is how the step that failed gets fixed");

        const string capturedId = "3c5d9a1b-8e0f-4a2b-9c4d-7e8f9a0b1c2d"; const string captured = "asset://capture/" + capturedId;
        const string brokenId = "4d6e0b2c-9f1a-4b3c-8d5e-8f9a0b1c2d3e"; const string broken = "asset://capture/" + brokenId;
        void Record(string asset, string id) => Send(new WalkthroughRequestedV1
        {
            TenantId = Tenant, ProjectId = Project, AssetId = asset, StartUrl = "https://synion.io/", Width = 1280, Height = 720, StorageKey = "k", RequestedAt = T0,
            Steps = [new WalkthroughStep { Index = 0, Kind = "navigate", Url = "https://synion.io/" }, new WalkthroughStep { Index = 1, Kind = "click", Text = "Sign in" }]
        }, id);
        Record(captured, capturedId);
        Send(new WalkthroughRecordedV1 { AssetId = captured, ContentType = "video/webm", Bytes = 288_000, DurationMs = 16_000, RecordedAt = T0.AddSeconds(30), Marks = [.. marks] }, capturedId);
        Carried(captured, "a recording");
        Record(broken, brokenId);
        Send(new WalkthroughFailedV1 { AssetId = broken, Reason = "TARGET_NOT_FOUND: no visible element with that text.", FailedStep = 1, FailedAt = T0.AddSeconds(20), Marks = [.. marks] }, brokenId);
        Carried(broken, "a failed recording");

        // The event as the recorder wrote it before the member: the mark has its headings and nothing to click, and the document says nothing of it.
        const string olderId = "5e7f1c3d-0a2b-4c4d-9e6f-9a0b1c2d3e4f"; const string older = "asset://rehearsal/" + olderId;
        Rehearse(older, olderId);
        var before = System.Text.Json.JsonDocument.Parse($$"""
            {"AssetId":"{{older}}","DurationMs":9400,"RehearsedAt":"2026-09-08T12:00:12Z",
             "Marks":[{"Index":0,"Kind":"navigate","AtMs":0,"Box":null,"PageTitle":"Synion","PageUrl":"https://synion.io/","Headings":["What it does"],"FrameAssetId":null,"FrameBytes":0}]}
            """).RootElement;
        _sut.ProcessEventAppeared(nameof(WalkthroughRehearsedV1), before, Events.Of(new { }, olderId, Tenant, T0).Metadata);
        var replayed = Flat.Parse<List<StepEntry>>(Doc(older).StepsJson)!;
        Assert.That((Doc(older).Status, replayed[0].Headings, replayed[0].Clickable), Is.EqualTo(("ready", new[] { "What it does" }, (List<string>?)null)));
        Assert.That(Doc(older).StepsJson, Does.Not.Contain("Clickable"));
    }

    [Test]
    public void A_board_drawn_from_frames_names_each_panels_still_and_its_page_and_an_imagined_board_says_so_and_names_none()
    {
        const string uploaded = "asset://image/2b3c4d5e-1111-4222-8333-444444444444";
        Send(new StoryboardDesignToBeSupervisedStartedV1
        {
            ProjectId = Project, ProductionId = BoardProduction, Title = "Signing in", Provider = "openai", Model = "gpt-5-nano", Style = new StyleFacts { Preset = "minimal" },
            Panels = [new PlannedPanel { Index = 0, Shows = "The landing page.", StorageKey = PanelKey(0), FrameAssetId = Frame0.ToUpperInvariant(), PageUrl = "https://synion.io/", PageTitle = "Synion" },
                      new PlannedPanel { Index = 1, Shows = "The person's own sketch.", StorageKey = PanelKey(1), FrameAssetId = uploaded, PageUrl = " " }],
            StartedAt = T0
        }, Storyboard);
        var board = BoardFacts();
        Assert.That((board.Imagined, board.Supervised, board.Style.Preset), Is.EqualTo((false, true, (string?)"minimal")));
        Assert.That(board.Panels.Select(p => (p.FrameAssetId, p.PageUrl, p.PageTitle, p.Status)),
            Is.EqualTo(new[] { ((string?)Frame0, (string?)"https://synion.io/", (string?)"Synion", "pending"), (uploaded, null, null, "pending") }),
            "the still by its id as documents spell it; a page only where the still is a step's frame");
        Assert.That(Doc(Board).StoryboardJson, Does.Contain("\"Imagined\":false").And.Contain("\"FrameAssetId\":\"" + Frame0 + "\"").And.Contain("\"PageUrl\":\"https://synion.io/\"").And.Contain("\"PageTitle\":\"Synion\""), "the names the Api reads");
        Assert.That(System.Text.Json.JsonSerializer.Serialize(Messages<AssetChanged>().Single()), Does.Not.Contain("synion.io").And.Not.Contain(Frame0), "ids and a status: never where a panel came from");

        // A drawn panel keeps where it came from.
        Send(new StoryboardPanelDrawnV1 { Index = 0, StorageKey = PanelKey(0), ContentType = "image/png", Bytes = 900_000, Width = 1536, Height = 1024, DrawnAt = T0.AddSeconds(30) }, Storyboard);
        Assert.That((BoardFacts().Panels[0].Status, BoardFacts().Panels[0].FrameAssetId, BoardFacts().Panels[0].PageTitle, BoardFacts().Imagined), Is.EqualTo(("ready", (string?)Frame0, (string?)"Synion", false)));

        // A board of an idea, at the person's asking: imagined, and no panel names a frame or a page.
        const string ideaId = "2b4c8f0a-7d9e-4f1a-8b3c-6d7e8f9a0b1c";
        Send(new StoryboardDesignToBeSupervisedStartedV1
        {
            ProjectId = Project, ProductionId = BoardProduction, Title = "An ad idea", Provider = "openai", Model = "gpt-5-nano", Style = new StyleFacts { Preset = "hitchcock" }, Imagined = true,
            Panels = [new PlannedPanel { Index = 0, Shows = "A lighthouse at dusk.", StorageKey = "k0" }, new PlannedPanel { Index = 1, Shows = "A ship turning.", StorageKey = "k1" }],
            StartedAt = T0
        }, ideaId);
        var idea = Flat.Parse<StoryboardFacts>(Doc("asset://storyboard/" + ideaId).StoryboardJson)!;
        Assert.That((idea.Imagined, idea.Panels.Count, idea.Panels.All(p => p.FrameAssetId is null && p.PageUrl is null && p.PageTitle is null)), Is.EqualTo((true, 2, true)));
        Assert.That(Doc("asset://storyboard/" + ideaId).StoryboardJson, Does.Contain("\"Imagined\":true").And.Not.Contain("FrameAssetId").And.Not.Contain("PageUrl").And.Not.Contain("PageTitle"));
    }

    /// <summary>
    /// A start event written before `Imagined` and the panel's frame existed (a local store holds them: the lane never shipped) still
    /// replays: the board reads not imagined, its panels name no frame and no page, and nothing else about it moved.
    /// </summary>
    [Test]
    public void A_start_event_from_before_frames_replays_as_a_board_not_imagined_whose_panels_name_no_frame()
    {
        var older = System.Text.Json.JsonDocument.Parse($$"""
            {"ProjectId":"{{Project}}","ProductionId":"{{BoardProduction}}","Title":"Signing in","Provider":"openai","Model":"gpt-5-nano",
             "Style":{"Preset":"hitchcock","Directions":null,"Samples":0},
             "Panels":[{"Index":0,"Shows":"The sign-in page, empty.","Words":"Open the site.","Camera":null,"Timing":"3 s","StorageKey":"{{PanelKey(0)}}"},
                       {"Index":1,"Shows":"The dashboard.","Words":null,"Camera":null,"Timing":null,"StorageKey":"{{PanelKey(1)}}"}],
             "StartedAt":"2026-09-08T12:00:00Z"}
            """).RootElement;
        _sut.ProcessEventAppeared(nameof(StoryboardDesignToBeSupervisedStartedV1), older, Events.Of(new { }, Storyboard, Tenant, T0).Metadata);

        var doc = Doc(Board); var board = BoardFacts();
        Assert.That((doc.Kind, doc.Status, doc.ProductionId, doc.CreatedAt, board.Title, board.Style.Preset, board.Supervised, board.Imagined),
            Is.EqualTo(("storyboard", "pending", (string?)BoardProduction, (DateTime?)T0, "Signing in", (string?)"hitchcock", true, false)));
        Assert.That(board.Panels.Select(p => (p.Index, p.Shows, p.Words, p.Timing, p.Status, p.StorageKey, p.FrameAssetId, p.PageUrl, p.PageTitle)),
            Is.EqualTo(new[] { (0, "The sign-in page, empty.", (string?)"Open the site.", (string?)"3 s", "pending", (string?)PanelKey(0), (string?)null, (string?)null, (string?)null),
                               (1, "The dashboard.", null, null, "pending", PanelKey(1), null, null, null) }));

        // And its later facts fold onto it as they always did.
        Send(new StoryboardPanelDrawnV1 { Index = 0, StorageKey = PanelKey(0), ContentType = "image/png", Bytes = 900_000, Width = 1536, Height = 1024, DrawnAt = T0.AddSeconds(30) }, Storyboard);
        Assert.That((BoardFacts().Drawn, BoardFacts().Panels[0].Status, BoardFacts().Panels[0].AssetId), Is.EqualTo((1, "ready", (string?)Panel0Image)));
    }

    /// <summary>
    /// The storyboard's streams, the rehearsal's among them, reach this projection and the sibling platform's never do. The
    /// subscription is filtered SERVER-side on the stream prefix (Core); nothing downstream filters again, so a same-named event on
    /// the sibling's stream would fold if the prefix ever went. The code's default and the shipped settings both name it.
    /// </summary>
    [Test]
    public void The_storyboard_streams_are_inside_the_projections_stream_prefix_and_the_sibling_platforms_are_not()
    {
        var shipped = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory).AddJsonFile("appsettings.json", optional: false).Build().Get<Contracts.Settings>()!;
        Assert.That((new Contracts.Settings().StreamPrefix, shipped.StreamPrefix), Is.EqualTo(("Synion", "Synion")), "an empty prefix would read the whole shared store");
        bool Read(string stream) => stream.StartsWith(shipped.StreamPrefix, StringComparison.Ordinal);   // what StreamFilter.Prefix lets through
        Assert.That(new[] { $"SynionGenerator-Storyboarding-{Storyboard}", $"SynionCapturer-Rehearsing-{RehearsalId}", $"SynionAccounting-Sharing-{Storyboard}", $"SynionAccounting-ManagingIndividual-{Tenant}" }.All(Read), Is.True);
        Assert.That(Read($"Accounting-ManagingIndividual-{Tenant}"), Is.False, "the sibling platform's account stream (category Accounting) is never read");
    }

    // ── Project ───────────────────────────────────────────────────────────────

    [Test]
    public void A_project_is_folded_from_its_stream_and_the_tenant_hears_every_change()
    {
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Synion — what a visitor sees", Purpose = "demo", StartedAt = T0 }, Project);
        Send(new FootageChosenV1 { CaptureId = Capture, ChosenAt = T0.AddMinutes(1) }, Project);
        Send(new ScriptChosenV1 { ScriptId = "6dcde0d6-039d-4b7e-8b81-fc284261c80d", ChosenAt = T0.AddMinutes(2) }, Project);
        Send(new NarrationChosenV1 { NarrationId = "8600bf7b-491c-4cc3-bfc1-1930e755ff42", ChosenAt = T0.AddMinutes(3) }, Project);
        var doc = Doc(Project);
        Assert.That((doc.DocType, doc.Name, doc.Purpose, doc.Status, doc.FootageAssetId, doc.ScriptId, doc.NarrationId), Is.EqualTo((DocTypes.Project, "Synion — what a visitor sees", "demo", "active", (string?)null, (string?)null, (string?)null)), "a composition aimed at the project (before productions) lands on its legacy production, never on the project");
        Assert.That((doc.UpdatedAt, doc.Applies), Is.EqualTo(((DateTime?)T0.AddMinutes(3), T0.AddMinutes(3))));
        var video = Doc(SynchroniserService.LegacyProductionId(Project));
        Assert.That((video.FootageAssetId, video.ScriptId, video.NarrationId, video.Preset), Is.EqualTo((Capture, "6dcde0d6-039d-4b7e-8b81-fc284261c80d", "8600bf7b-491c-4cc3-bfc1-1930e755ff42", "clean")));

        Send(new ScriptChosenV1 { ScriptId = "7a1e5d2c-3b4f-4c6d-8e9f-0a1b2c3d4e5f", ChosenAt = T0.AddMinutes(4) }, Project);
        Assert.That(Doc(SynchroniserService.LegacyProductionId(Project)).NarrationId, Is.Null, "a take belongs to one script");
        Send(new ProjectArchivedV1 { ArchivedAt = T0.AddMinutes(5) }, Project);
        Assert.That((Doc(Project).Status, Doc(Project).ArchivedAt), Is.EqualTo(("archived", (DateTime?)T0.AddMinutes(5))));

        Assert.That(_hub.TenantMessages.Select(m => m.TenantId).Distinct().Single(), Is.EqualTo(Tenant));
        var last = (ProjectChanged)_hub.TenantMessages.Last().Message;
        Assert.That((last.ProjectId, last.Event), Is.EqualTo((Project, nameof(ProjectArchivedV1))));
        Assert.That(Messages<ProjectChanged>().Any(m => m.GetType().GetProperty("Name") is not null), Is.False, "ids and event names only — never the project's name");
    }

    [Test]
    public void A_fact_for_a_project_never_started_or_without_a_tenant_is_logged_and_skipped()
    {
        Send(new FootageChosenV1 { CaptureId = Capture, ChosenAt = T0 }, Project);
        Send(new FootageChosenV1 { CaptureId = Capture, ChosenAt = T0 }, Project, tenant: null);
        Assert.That(_store.Docs, Is.Empty);
        Assert.That(_hub.TenantMessages, Is.Empty);
    }

    [Test]
    public void A_fact_aimed_at_one_kind_of_document_never_folds_onto_another_with_the_same_id()
    {
        // The same id under another DocType (a script here): the project fold must refuse it — partition by DocType, in C#, after the fetch.
        Send(new ScriptRequestedV1 { TenantId = Tenant, ProjectId = "p", CaptureId = Capture, Intent = "x", RequestedAt = T0 }, Project);
        Send(new FootageChosenV1 { CaptureId = Capture, ChosenAt = T0 }, Project);
        Assert.That((Doc(Project).DocType, Doc(Project).FootageAssetId), Is.EqualTo((DocTypes.Script, (string?)null)));
        Assert.That(Messages<ProjectChanged>(), Is.Empty);
    }

    // ── Productions (one video of a project) and the brand kit ───────────────

    private const string Production = "5c1d9e2a-7b3f-4a8c-9d0e-1f2a3b4c5d6e";

    [Test]
    public void A_production_is_its_own_document_inside_the_project_and_the_composition_lands_on_it()
    {
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Acme Cloud", Purpose = "other", StartedAt = T0 }, Project);
        Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "Getting started", Purpose = "tutorial", StartedAt = T0.AddMinutes(1) }, Production);
        var doc = Doc(Production);
        Assert.That((doc.DocType, doc.ProjectId, doc.Name, doc.Purpose, doc.Status, doc.Preset, doc.StartedAt), Is.EqualTo((DocTypes.Production, Project, "Getting started", "tutorial", "draft", "clean", (DateTime?)T0.AddMinutes(1))));
        Assert.That(Doc(Project).UpdatedAt, Is.EqualTo(T0.AddMinutes(1)), "the project hears of its new production");

        Send(new FootageChosenV1 { CaptureId = Capture, ChosenAt = T0.AddMinutes(2) }, Production);
        Send(new ScriptChosenV1 { ScriptId = "6dcde0d6-039d-4b7e-8b81-fc284261c80d", ChosenAt = T0.AddMinutes(3) }, Production);
        Send(new IntroChosenV1 { IntroAssetId = "asset://clip/8d3e2f1b-4c5d-4e6f-9a0b-1c2d3e4f5a6b", ChosenAt = T0.AddMinutes(4) }, Production);
        doc = Doc(Production);
        Assert.That((doc.FootageAssetId, doc.ScriptId, doc.IntroAssetId, doc.UpdatedAt), Is.EqualTo((Capture, "6dcde0d6-039d-4b7e-8b81-fc284261c80d", "asset://clip/8d3e2f1b-4c5d-4e6f-9a0b-1c2d3e4f5a6b", (DateTime?)T0.AddMinutes(4))));
        Assert.That((Doc(Project).FootageAssetId, Doc(Project).UpdatedAt), Is.EqualTo(((string?)null, (DateTime?)T0.AddMinutes(4))), "the project carries no composition, only the bump");

        var pushes = Messages<ProductionChanged>().ToList();
        Assert.That(pushes.Select(m => m.Event), Is.EqualTo(new[] { nameof(ProductionStartedV1), nameof(FootageChosenV1), nameof(ScriptChosenV1), nameof(IntroChosenV1) }));
        Assert.That((pushes.Last().ProjectId, pushes.Last().ProductionId), Is.EqualTo((Project, Production)));
        Assert.That(Messages<ProjectChanged>().Count(m => m.Event == nameof(IntroChosenV1)), Is.EqualTo(1), "the project page re-reads too");

        // What the render draws over the footage: the event carries the whole setting, so the fold REPLACES.
        Assert.That((Doc(Production).Captions, Doc(Production).Emphasis), Is.EqualTo((false, false)), "a production draws nothing over its footage until it is asked to");
        Send(new OverlaysSetV1 { Captions = true, Emphasis = true, SetAt = T0.AddMinutes(5) }, Production);
        Assert.That((Doc(Production).Captions, Doc(Production).Emphasis, Doc(Production).UpdatedAt), Is.EqualTo((true, true, (DateTime?)T0.AddMinutes(5))));
        Send(new OverlaysSetV1 { Captions = true, Emphasis = false, SetAt = T0.AddMinutes(6) }, Production);
        Assert.That((Doc(Production).Captions, Doc(Production).Emphasis), Is.EqualTo((true, false)), "the whole setting replaces: what the event does not say is OFF, never merged from before");

        // A supporting asset in a named role (2026-09-18): one entry per role; the event's replaces it; the last one detached clears the row.
        Send(new AssetAttachedV1 { Role = "watermark", AssetId = "asset://image/b1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5e", Corner = "top-right", Scale = 0.12, Opacity = 0.85, AttachedAt = T0.AddMinutes(7) }, Production);
        Send(new AssetAttachedV1 { Role = "watermark", AssetId = "asset://image/c1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5e", Corner = "bottom-left", Scale = 0.2, Opacity = 0.5, AttachedAt = T0.AddMinutes(8) }, Production);
        var attached = Flat.Parse<List<AttachmentEntry>>(Doc(Production).AttachmentsJson)!;
        Assert.That(attached.Select(a => (a.Role, a.AssetId, a.Corner, a.Scale, a.Opacity)), Is.EqualTo(new[] { ("watermark", "asset://image/c1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5e", "bottom-left", 0.2, 0.5) }), "one per role: the second replaced the first");
        Assert.That(Messages<ProductionChanged>().Last().Event, Is.EqualTo(nameof(AssetAttachedV1)), "the production page hears it");
        Send(new AssetDetachedV1 { Role = "watermark", DetachedAt = T0.AddMinutes(9) }, Production);
        Assert.That((Doc(Production).AttachmentsJson, Doc(Production).UpdatedAt), Is.EqualTo(((string?)null, (DateTime?)T0.AddMinutes(9))));
    }

    [Test]
    public void The_brief_lands_whole_on_the_production_and_a_new_one_replaces_it()
    {
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Acme Cloud", Purpose = "other", StartedAt = T0 }, Project);
        Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "Getting started", Purpose = "tutorial", StartedAt = T0.AddMinutes(1), BasedOn = "9c3a7f4e-5d6b-4e8f-a0b1-2c3d4e5f6a7b", Language = "it", Audience = "enterprise", Client = "Acme" }, Production);
        Assert.That((Doc(Production).BriefJson, Doc(Production).BasedOn), Is.EqualTo(((string?)null, (string?)"9c3a7f4e-5d6b-4e8f-a0b1-2c3d4e5f6a7b")), "no brief until recorded; the lineage from the start");
        Assert.That((Doc(Production).Language, Doc(Production).Audience, Doc(Production).Client), Is.EqualTo(("it", "enterprise", "Acme")), "what the video varies (start-production.Variant, 2026-09-18), flat, from the start");

        Send(new BriefRecordedV1
        {
            Request = "A tutorial of the keys page for new developers.", Summary = "Goal: create a key. Look clean, no music.",
            Decisions = [new BriefDecisionV1 { At = T0.AddMinutes(2), Text = "Warm look: clean felt cold." }], RecordedAt = T0.AddMinutes(3)
        }, Production);
        var brief = Flat.Parse<BriefFacts>(Doc(Production).BriefJson)!;
        Assert.That((brief.Request, brief.Summary, brief.RecordedAt, brief.Decisions.Count), Is.EqualTo(("A tutorial of the keys page for new developers.", "Goal: create a key. Look clean, no music.", T0.AddMinutes(3), 1)));
        Assert.That((brief.Decisions[0].At, brief.Decisions[0].Text), Is.EqualTo((T0.AddMinutes(2), "Warm look: clean felt cold.")));
        Assert.That(Doc(Production).UpdatedAt, Is.EqualTo(T0.AddMinutes(3)));
        Assert.That(Messages<ProductionChanged>().Last().Event, Is.EqualTo(nameof(BriefRecordedV1)), "the page re-reads");

        Send(new BriefRecordedV1 { Request = "A tutorial of the keys page for new developers.", Summary = "Goal: create a key. Look warm, no music.", Decisions = [], RecordedAt = T0.AddMinutes(4) }, Production);
        brief = Flat.Parse<BriefFacts>(Doc(Production).BriefJson)!;
        Assert.That((brief.Summary, brief.Decisions.Count), Is.EqualTo(("Goal: create a key. Look warm, no music.", 0)), "the whole brief replaces; nothing is merged from before");

        // The wire says "oldest first" and nothing upstream sorts: Briefs.Normalise keeps the agent's order, and a real
        // brief of 20 decisions arrived on 2026-09-17 with its last three out of order. The fold is where it is made true.
        // Equal instants keep the order they were sent in (OrderBy is stable), which is the only sensible reading of a tie.
        Send(new BriefRecordedV1
        {
            Request = "A tutorial of the keys page for new developers.", Summary = "Goal: create a key.",
            Decisions =
            [
                new BriefDecisionV1 { At = T0.AddMinutes(30), Text = "third" },
                new BriefDecisionV1 { At = T0.AddMinutes(10), Text = "first" },
                new BriefDecisionV1 { At = T0.AddMinutes(20), Text = "second, a" },
                new BriefDecisionV1 { At = T0.AddMinutes(20), Text = "second, b" }
            ],
            RecordedAt = T0.AddMinutes(31)
        }, Production);
        brief = Flat.Parse<BriefFacts>(Doc(Production).BriefJson)!;
        Assert.That(brief.Decisions.Select(x => x.Text), Is.EqualTo(new[] { "first", "second, a", "second, b", "third" }),
            "oldest first, and a tie keeps the order the agent sent");
        Assert.That(brief.TargetSeconds, Is.Null, "a V1 brief asks no length");

        // The brief with the video's target length (Sudio.Docs#127): the same whole brief, its length beside it.
        Send(new BriefRecordedV2
        {
            Request = "A tutorial of the keys page for new developers.", Summary = "Goal: create a key.", TargetSeconds = 60,
            Decisions = [new BriefDecisionV1 { At = T0.AddMinutes(40), Text = "One minute at most." }], RecordedAt = T0.AddMinutes(41)
        }, Production);
        brief = Flat.Parse<BriefFacts>(Doc(Production).BriefJson)!;
        Assert.That((brief.TargetSeconds, brief.Decisions.Single().Text, brief.RecordedAt, Doc(Production).UpdatedAt), Is.EqualTo(((int?)60, "One minute at most.", T0.AddMinutes(41), T0.AddMinutes(41))));
        Assert.That(Messages<ProductionChanged>().Last().Event, Is.EqualTo(nameof(BriefRecordedV2)), "the page re-reads");
        Send(new BriefRecordedV1 { Request = "A tutorial of the keys page for new developers.", Summary = "Goal: create a key.", Decisions = [], RecordedAt = T0.AddMinutes(42) }, Production);
        Assert.That(Flat.Parse<BriefFacts>(Doc(Production).BriefJson)!.TargetSeconds, Is.Null, "a whole brief replaces the one before, its length too");
    }

    [Test]
    public void A_render_goes_stale_when_the_composition_moves_under_it_and_the_next_render_clears_it()
    {
        const string render = "asset://render/cccccccc-0000-4000-8000-000000000001";
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Acme Cloud", Purpose = "other", StartedAt = T0 }, Project);
        Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "Getting started", Purpose = "tutorial", StartedAt = T0.AddMinutes(1) }, Production);
        Send(new FootageChosenV1 { CaptureId = Capture, ChosenAt = T0.AddMinutes(2) }, Production);
        Assert.That((Doc(Production).Status, Doc(Production).RendersStale), Is.EqualTo(("draft", false)), "nothing to be stale against yet");

        Send(new RenderRequestedV1 { TenantId = Tenant, ProjectId = Project, ProductionId = Production, AssetId = render, FootageAssetId = Capture, Preset = "clean", StorageKey = $"{Tenant}/{Project}/render/1", RequestedAt = T0.AddMinutes(3) }, "cccccccc-0000-4000-8000-000000000001");
        Send(new RenderCompletedV1 { AssetId = render, ContentType = "video/mp4", Bytes = 1234, DurationSeconds = 12, CompletedAt = T0.AddMinutes(4) }, "cccccccc-0000-4000-8000-000000000001");
        Assert.That((Doc(Production).Status, Doc(Production).RendersStale), Is.EqualTo(("rendered", false)), "the render is a cut of what the production says");

        Send(new IntroChosenV1 { IntroAssetId = "asset://clip/8d3e2f1b-4c5d-4e6f-9a0b-1c2d3e4f5a6b", ChosenAt = T0.AddMinutes(5) }, Production);
        Assert.That((Doc(Production).Status, Doc(Production).RendersStale), Is.EqualTo(("rendered", true)),
            "the composition moved: the newest render is now a cut of something else, and a person handed it gets the old video");

        const string second = "asset://render/cccccccc-0000-4000-8000-000000000002";
        Send(new RenderRequestedV1 { TenantId = Tenant, ProjectId = Project, ProductionId = Production, AssetId = second, FootageAssetId = Capture, Preset = "clean", StorageKey = $"{Tenant}/{Project}/render/2", RequestedAt = T0.AddMinutes(6) }, "cccccccc-0000-4000-8000-000000000002");
        Send(new RenderCompletedV1 { AssetId = second, ContentType = "video/mp4", Bytes = 2345, DurationSeconds = 17, CompletedAt = T0.AddMinutes(7) }, "cccccccc-0000-4000-8000-000000000002");
        Assert.That(Doc(Production).RendersStale, Is.False, "rendering again caught it up — even though the status was already rendered");
        Assert.That(Doc(second).CaptionsBytes, Is.Null, "a cut with no words carries no subtitle track, not an empty one");

        const string voiced = "asset://render/cccccccc-0000-4000-8000-000000000003";
        Send(new RenderRequestedV1 { TenantId = Tenant, ProjectId = Project, ProductionId = Production, AssetId = voiced, FootageAssetId = Capture, Preset = "clean", StorageKey = $"{Tenant}/{Project}/render/3", RequestedAt = T0.AddMinutes(8) }, "cccccccc-0000-4000-8000-000000000003");
        Send(new RenderCompletedV1 { AssetId = voiced, ContentType = "video/mp4", Bytes = 3456, DurationSeconds = 17, CaptionsBytes = 412, CompletedAt = T0.AddMinutes(9) }, "cccccccc-0000-4000-8000-000000000003");
        Assert.That(Doc(voiced).CaptionsBytes, Is.EqualTo(412), "a scripted cut carries its track beside the video, under the same asset");

        // The cut's cards: the whole list, in playing order, and the one at the start still reads as the intro.
        Send(new CardsPlacedV1 { PlacedAt = T0.AddMinutes(10), Placements = [
            new PlacedCardV1 { AssetId = "asset://clip/8d3e2f1b-4c5d-4e6f-9a0b-1c2d3e4f5a6b", At = "start" },
            new PlacedCardV1 { AssetId = "asset://clip/9e4f3a2c-5d6e-4f7a-8b9c-0d1e2f3a4b5c", At = "after-scene", SceneIndex = 1 } ] }, Production);
        var cards = Flat.Parse<List<PlacedCardEntry>>(Doc(Production).PlacementsJson)!;
        Assert.That(cards.Select(c => (c.At, c.SceneIndex)), Is.EqualTo(new[] { ("start", (int?)null), ("after-scene", (int?)1) }));
        Assert.That(Doc(Production).IntroAssetId, Is.EqualTo("asset://clip/8d3e2f1b-4c5d-4e6f-9a0b-1c2d3e4f5a6b"), "the card at the start is still the intro");

        Send(new CardsPlacedV1 { PlacedAt = T0.AddMinutes(11), Placements = [] }, Production);
        Assert.That(Doc(Production).PlacementsJson, Is.Null, "an empty list clears the row rather than leaving a stale one");
        Assert.That(Doc(Production).IntroAssetId, Is.Null);
    }

    // ── the cut of a film (2026-10-08, Synion.Docs#61) ─────────────────────────

    private const string CutFilm = "20d20c28-89c6-41ea-a932-2590ce937c83";

    [Test]
    public void The_clips_a_film_cut_keeps_land_on_the_production_replaced_whole_and_move_its_revision_on()
    {
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Acme Cloud", Purpose = "other", StartedAt = T0 }, Project);
        Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "Missed Flight", Purpose = "marketing", StartedAt = T0.AddMinutes(1) }, Production);
        Assert.That((Doc(Production).CutFilmId, Doc(Production).CutClipsJson), Is.EqualTo(((string?)null, (string?)null)), "never chosen: every clip of the newest film");
        Send(new FilmClipsChosenV1 { FilmId = CutFilm, Clips = [0, 1, 3], ChosenAt = T0.AddMinutes(2) }, Production);
        Assert.That((Doc(Production).CutFilmId, Doc(Production).CutClipsJson, Doc(Production).Revision), Is.EqualTo((CutFilm, "[0,1,3]", (int?)1)));
        Send(new FilmClipsChosenV1 { FilmId = CutFilm, Clips = [0, 3], ChosenAt = T0.AddMinutes(3) }, Production);
        Assert.That((Doc(Production).CutClipsJson, Doc(Production).Revision, Doc(Production).UpdatedAt), Is.EqualTo(("[0,3]", (int?)2, (DateTime?)T0.AddMinutes(3))), "the whole choice, replaced");
        Assert.That(Messages<ProductionChanged>().Count(m => m.Event == nameof(FilmClipsChosenV1)), Is.EqualTo(2), "the page hears each choice");
    }

    // ── transitions and motion (2026-10-16) ─────────────────────────────────────

    [Test]
    public void Transitions_and_motion_land_on_the_production_replaced_whole_and_move_its_revision_on()
    {
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Acme Cloud", Purpose = "other", StartedAt = T0 }, Project);
        Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "Checkout", Purpose = "tutorial", StartedAt = T0.AddMinutes(1) }, Production);
        var doc = Doc(Production);
        Assert.That((doc.Transition, doc.TransitionMs, doc.SceneTransitionsJson, doc.Motion, doc.SceneMotionsJson), Is.EqualTo(((string?)null, (int?)null, (string?)null, (string?)null, (string?)null)),
            "never set: the Renderer keeps its own");

        Send(new TransitionsSetV1 { Transition = "crossfade", DurationMs = 800, Scenes = [new SceneTransition { Index = 1, Transition = "fade-black", DurationMs = 1500 }, new SceneTransition { Index = 3, Transition = "cut", DurationMs = 0 }], SetAt = T0.AddMinutes(2) }, Production);
        doc = Doc(Production);
        Assert.That((doc.Transition, doc.TransitionMs, doc.Revision, doc.UpdatedAt), Is.EqualTo(((string?)"crossfade", (int?)800, (int?)1, (DateTime?)T0.AddMinutes(2))));
        Assert.That(doc.SceneTransitionsJson, Is.EqualTo("""[{"Index":1,"Transition":"fade-black","DurationMs":1500},{"Index":3,"Transition":"cut","DurationMs":0}]"""));
        Send(new TransitionsSetV1 { Transition = "cut", DurationMs = 0, Scenes = [], SetAt = T0.AddMinutes(3) }, Production);
        doc = Doc(Production);
        Assert.That((doc.Transition, doc.TransitionMs, doc.SceneTransitionsJson, doc.Revision), Is.EqualTo(((string?)"cut", (int?)0, (string?)null, (int?)2)), "the whole setting replaces; no scene of its own clears the row");
        Send(new TransitionsSetV1 { Transition = null, DurationMs = 1000, Scenes = [new SceneTransition { Index = 2, Transition = "crossfade", DurationMs = 1000 }], SetAt = T0.AddMinutes(4) }, Production);
        Assert.That((Doc(Production).Transition, Doc(Production).TransitionMs), Is.EqualTo(((string?)null, (int?)1000)), "only scenes given: the production's own is not said");

        Send(new MotionSetV1 { Motion = "zoom-in", Scenes = [new SceneMotion { Index = 0, Motion = "none" }, new SceneMotion { Index = 2, Motion = "pan-left" }], SetAt = T0.AddMinutes(5) }, Production);
        doc = Doc(Production);
        Assert.That((doc.Motion, doc.SceneMotionsJson, doc.Revision, doc.UpdatedAt), Is.EqualTo(((string?)"zoom-in", (string?)"""[{"Index":0,"Motion":"none"},{"Index":2,"Motion":"pan-left"}]""", (int?)4, (DateTime?)T0.AddMinutes(5))));
        Send(new MotionSetV1 { Motion = "zoom-out", Scenes = [], SetAt = T0.AddMinutes(6) }, Production);
        Assert.That((Doc(Production).Motion, Doc(Production).SceneMotionsJson), Is.EqualTo(((string?)"zoom-out", (string?)null)));

        Assert.That(Messages<ProductionChanged>().Count(m => m.Event is nameof(TransitionsSetV1) or nameof(MotionSetV1)), Is.EqualTo(5), "the page hears each one");
        Assert.That(Doc(Project).UpdatedAt, Is.EqualTo(T0.AddMinutes(6)), "the project hears of it too");
    }

    [Test]
    public void A_render_made_stale_by_a_transition_reads_stale()
    {
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Acme Cloud", Purpose = "other", StartedAt = T0 }, Project);
        Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "Checkout", Purpose = "tutorial", StartedAt = T0.AddMinutes(1) }, Production);
        const string id = "eeeeeeee-0000-4000-8000-0000000000c1"; const string asset = "asset://render/" + id;
        Send(new RenderRequestedV1 { TenantId = Tenant, ProjectId = Project, ProductionId = Production, AssetId = asset, FootageAssetId = Capture, Preset = "clean", StorageKey = $"{Tenant}/{Project}/render/{id}", RequestedAt = T0.AddMinutes(2) }, id);
        Send(new RenderCompletedV1 { AssetId = asset, ContentType = "video/mp4", Bytes = 1, DurationSeconds = 9, CompletedAt = T0.AddMinutes(3) }, id);
        Assert.That((Doc(Production).Status, Doc(Production).RendersStale), Is.EqualTo(("rendered", false)));
        Send(new MotionSetV1 { Motion = "zoom-in", SetAt = T0.AddMinutes(4) }, Production);
        Assert.That(Doc(Production).RendersStale, Is.True, "the render is a cut of something else now");
    }

    [Test]
    public void A_film_cut_is_a_render_of_the_production_whose_footage_is_the_film()
    {
        const string renderId = "dddddddd-0000-4000-8000-0000000000f1";
        var asset = "asset://render/" + renderId;
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Acme Cloud", Purpose = "other", StartedAt = T0 }, Project);
        Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "Missed Flight", Purpose = "marketing", StartedAt = T0.AddMinutes(1) }, Production);
        Send(new FilmClipsChosenV1 { FilmId = CutFilm, Clips = [0, 1, 3], ChosenAt = T0.AddMinutes(2) }, Production);
        Send(new FilmCutRequestedV1
        {
            TenantId = Tenant, ProjectId = Project, ProductionId = Production, AssetId = asset, FootageAssetId = "asset://film/" + CutFilm, Preset = "clean",
            StorageKey = $"{Tenant}/{Project}/render/{renderId}", RequestedAt = T0.AddMinutes(3), Revision = 1, FilmId = CutFilm, Clips = [0, 1, 3],
            Scenes = [new ScenePlan { Index = 0, OutMs = 3040 }, new ScenePlan { Index = 1, OutMs = 2040 }, new ScenePlan { Index = 2, OutMs = 4040 }]
        }, renderId);
        var render = Doc(asset);
        Assert.That((render.Kind, render.Status, render.ProductionId, render.FootageAssetId, render.SceneCount, render.Revision), Is.EqualTo(("render", "pending", Production, "asset://film/" + CutFilm, (int?)3, (int?)1)));
        Assert.That(Messages<AssetChanged>().Any(m => m.Event == nameof(FilmCutRequestedV1)), Is.True, "the page hears it");
        var waiting = Flat.Parse<HandlingFacts>(Doc(asset).HandlingJson)!;
        Assert.That((waiting.Command, waiting.Status, waiting.Steps.Single().Event, waiting.Estimate), Is.EqualTo(("cut-film", Handlings.Running, nameof(FilmCutRequestedV1), (HandlingEstimate?)null)),
            "the person waits for the cut like a film; the first one has nothing to be estimated by");
        Send(new RenderCompletedV1 { AssetId = asset, ContentType = "video/mp4", Bytes = 1234, DurationSeconds = 10, CompletedAt = T0.AddMinutes(4) }, renderId);
        Assert.That(Doc(asset).Status, Is.EqualTo("ready"));
        Assert.That(Flat.Parse<HandlingFacts>(Doc(asset).HandlingJson)!.Status, Is.EqualTo(Handlings.Completed));

        // The next cut is estimated from that one: a minute, three clips.
        const string nextId = "dddddddd-0000-4000-8000-0000000000f2";
        Send(new FilmCutRequestedV1
        {
            TenantId = Tenant, ProjectId = Project, ProductionId = Production, AssetId = "asset://render/" + nextId, FootageAssetId = "asset://film/" + CutFilm, Preset = "clean",
            StorageKey = $"{Tenant}/{Project}/render/{nextId}", RequestedAt = T0.AddMinutes(10), Revision = 1, FilmId = CutFilm, Clips = [0, 1, 3],
            Scenes = [new ScenePlan { Index = 0, OutMs = 3040 }, new ScenePlan { Index = 1, OutMs = 2040 }, new ScenePlan { Index = 2, OutMs = 4040 }]
        }, nextId);
        var estimate = Flat.Parse<HandlingFacts>(Doc("asset://render/" + nextId).HandlingJson)!.Estimate!;
        Assert.That((estimate.Runs, estimate.TypicalSeconds, estimate.RemainingSeconds), Is.EqualTo((1, 60, (int?)60)));
        Send(new RenderFailedV1 { AssetId = "asset://render/" + nextId, Reason = "RENDER_FAILED: x", FailedAt = T0.AddMinutes(11) }, nextId);
        Assert.That(Flat.Parse<HandlingFacts>(Doc("asset://render/" + nextId).HandlingJson)!.Status, Is.EqualTo(Handlings.Failed), "a failed cut ends its handling, and teaches nothing");
        Assert.That((Doc(Production).Status, Doc(Production).RendersStale), Is.EqualTo(("rendered", false)), "a cut of the production as it stands, as any render");
    }

    /// <summary>A film cut with a voice (2026-10-19, Synion.Docs#61 slice 2): learnt before the Renderer raises it, its script and take on the render.</summary>
    [Test]
    public void A_voiced_film_cut_is_a_render_of_the_production_naming_its_script_and_take()
    {
        const string renderId = "dddddddd-0000-4000-8000-0000000000f3";
        const string script = "eeeeeeee-0000-4000-8000-0000000000a1", take = "eeeeeeee-0000-4000-8000-0000000000b1";
        var asset = "asset://render/" + renderId;
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Acme Cloud", Purpose = "other", StartedAt = T0 }, Project);
        Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "Missed Flight", Purpose = "marketing", StartedAt = T0.AddMinutes(1) }, Production);
        Send(new FilmCutRequestedV2
        {
            TenantId = Tenant, ProjectId = Project, ProductionId = Production, AssetId = asset, FootageAssetId = "asset://film/" + CutFilm, Preset = "clean",
            StorageKey = $"{Tenant}/{Project}/render/{renderId}", RequestedAt = T0.AddMinutes(3), Revision = 2, FilmId = CutFilm, Clips = [0, 1],
            ScriptId = script, NarrationId = take,
            Scenes = [new ScenePlan { Index = 0, OutMs = 3040 }, new ScenePlan { Index = 1, OutMs = 2040 }]
        }, renderId);
        var render = Doc(asset);
        Assert.That((render.Kind, render.Status, render.FootageAssetId, render.ScriptId, render.NarrationId, render.SceneCount), Is.EqualTo(("render", "pending", "asset://film/" + CutFilm, script, take, (int?)2)));
        Assert.That(Messages<AssetChanged>().Any(m => m.Event == nameof(FilmCutRequestedV2)), Is.True, "the page hears it");
        var waiting = Flat.Parse<HandlingFacts>(render.HandlingJson)!;
        Assert.That((waiting.Command, waiting.Steps.Single().Event), Is.EqualTo(("cut-film", nameof(FilmCutRequestedV2))), "waited for like any cut");
    }

    [Test]
    public void A_render_of_the_production_is_waited_for_like_any_command_estimated_from_the_renders_before_it()
    {
        // Synion.Docs#83, slice C: render-production has a handling of its own, ended by the render's end, and its history is not the film cuts'.
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Acme Cloud", Purpose = "other", StartedAt = T0 }, Project);
        Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "Checkout", Purpose = "tutorial", StartedAt = T0.AddMinutes(1) }, Production);
        const string first = "eeeeeeee-0000-4000-8000-0000000000a1", second = "eeeeeeee-0000-4000-8000-0000000000a2";
        RenderOf(Production, first, 1, T0.AddMinutes(2));
        var done = Flat.Parse<HandlingFacts>(Doc("asset://render/" + first).HandlingJson)!;
        Assert.That((done.Command, done.Status, done.Steps.Select(s => s.Event)), Is.EqualTo(("render-production", Handlings.Completed, new[] { nameof(RenderRequestedV2), nameof(RenderCompletedV1) })),
            "requested, then ready: the steps are the render's own events");

        Send(new RenderRequestedV2 { TenantId = Tenant, ProjectId = Project, ProductionId = Production, AssetId = "asset://render/" + second, FootageAssetId = Capture, Preset = "clean", StorageKey = $"{Tenant}/{Project}/render/{second}", RequestedAt = T0.AddMinutes(10), Revision = 1 }, second);
        var waiting = Flat.Parse<HandlingFacts>(Doc("asset://render/" + second).HandlingJson)!;
        Assert.That((waiting.Command, waiting.Status, waiting.Estimate!.Runs, waiting.Estimate.TypicalSeconds, waiting.Estimate.RemainingSeconds), Is.EqualTo(("render-production", Handlings.Running, 1, 40, (int?)40)),
            "estimated from the render before it (40 s), never from a film cut");
        Send(new RenderFailedV1 { AssetId = "asset://render/" + second, Reason = "RENDER_FAILED: x", FailedAt = T0.AddMinutes(11) }, second);
        Assert.That(Flat.Parse<HandlingFacts>(Doc("asset://render/" + second).HandlingJson)!.Status, Is.EqualTo(Handlings.Failed));
        Assert.That(Flat.Parse<List<HandlingRun>>(Doc("history://render-production/renderer", SynchroniserService.PlatformTenantId).HistoryJson)!.Count, Is.EqualTo(1), "a failed render teaches nothing");

        // Every start of the Synchroniser replays the events from the first onto the documents it holds: the same render ends again, and is kept once.
        RenderOf(Production, first, 1, T0.AddMinutes(2));
        Assert.That(Flat.Parse<List<HandlingRun>>(Doc("history://render-production/renderer", SynchroniserService.PlatformTenantId).HistoryJson)!.Count, Is.EqualTo(1), "a replay keeps no run twice");
    }

    [Test]
    public void A_render_requested_with_its_marks_kinds_reads_as_any_render()
    {
        // Sudio.Docs#17: RenderRequestedV3 carries what the Renderer needs to tick a typed step twice; the document is V2's.
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Acme Cloud", Purpose = "other", StartedAt = T0 }, Project);
        Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "Checkout", Purpose = "tutorial", StartedAt = T0.AddMinutes(1) }, Production);
        const string id = "eeeeeeee-0000-4000-8000-0000000000b3"; const string asset = "asset://render/" + id;
        Send(new RenderRequestedV3 { TenantId = Tenant, ProjectId = Project, ProductionId = Production, AssetId = asset, FootageAssetId = Capture, Preset = "clean", StorageKey = $"{Tenant}/{Project}/render/{id}", RequestedAt = T0.AddMinutes(2), Revision = 1 }, id);
        var doc = Doc(asset);
        Assert.That((doc.Kind, doc.Status, doc.ProductionId, doc.Revision), Is.EqualTo(("render", "pending", Production, (int?)1)));
        Assert.That(Flat.Parse<HandlingFacts>(doc.HandlingJson)!.Steps.Single().Event, Is.EqualTo(nameof(RenderRequestedV3)));
        Send(new RenderCompletedV1 { AssetId = asset, ContentType = "video/mp4", Bytes = 1, DurationSeconds = 9, CompletedAt = T0.AddMinutes(3) }, id);
        Assert.That(Doc(asset).Status, Is.EqualTo("ready"));
    }

    [Test]
    public void A_render_requested_with_its_scenes_looks_reads_as_any_render()
    {
        // Sudio.Docs#120: RenderRequestedV4 names each scene's look for the Renderer; the document is V3's.
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Acme Cloud", Purpose = "other", StartedAt = T0 }, Project);
        Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "Checkout", Purpose = "tutorial", StartedAt = T0.AddMinutes(1) }, Production);
        const string id = "eeeeeeee-0000-4000-8000-0000000000b4"; const string asset = "asset://render/" + id;
        Send(new RenderRequestedV4 { TenantId = Tenant, ProjectId = Project, ProductionId = Production, AssetId = asset, FootageAssetId = Capture, Preset = "clean", StorageKey = $"{Tenant}/{Project}/render/{id}", RequestedAt = T0.AddMinutes(2), Revision = 1 }, id);
        var doc = Doc(asset);
        Assert.That((doc.Kind, doc.Status, doc.ProductionId, doc.Revision), Is.EqualTo(("render", "pending", Production, (int?)1)));
        Assert.That(Flat.Parse<HandlingFacts>(doc.HandlingJson)!.Steps.Single().Event, Is.EqualTo(nameof(RenderRequestedV4)));
        Send(new RenderCompletedV1 { AssetId = asset, ContentType = "video/mp4", Bytes = 1, DurationSeconds = 9, CompletedAt = T0.AddMinutes(3) }, id);
        Assert.That(Doc(asset).Status, Is.EqualTo("ready"));
    }

    [Test]
    public void A_voice_take_is_waited_for_on_its_script_and_ends_with_its_last_scene()
    {
        // Sudio.Docs#115: narrate-script's handling on the script it voices, apart from the writer's; a step per scene as each ends.
        const string script = "6dcde0d6-039d-4b7e-8b81-fc284261c8aa", take = "7e1a2b3c-4d5e-4f6a-8b9c-0d1e2f3a4b5c", next = "7e1a2b3c-4d5e-4f6a-8b9c-0d1e2f3a4b5d";
        const string v0 = "asset://narration/aa000000-1111-4222-8333-444444444440", v1 = "asset://narration/aa000000-1111-4222-8333-444444444441";
        const string w0 = "asset://narration/bb000000-1111-4222-8333-444444444440", w1 = "asset://narration/bb000000-1111-4222-8333-444444444441";
        Send(new ScriptRequestedV1 { TenantId = Tenant, ProjectId = Project, CaptureId = Capture, Intent = "x", RequestedAt = T0 }, script);
        Send(new NarrationRequestedV1 { TenantId = Tenant, ProjectId = Project, ScriptId = script, Voice = "warm", Language = "en", RequestedAt = T0.AddMinutes(1),
            Scenes = [new PlannedScene { Index = 0, Text = new string('a', 120), AssetId = v0, StorageKey = "k0" }, new PlannedScene { Index = 1, Text = new string('b', 80), AssetId = v1, StorageKey = "k1" }] }, take);
        HandlingFacts Take() => Flat.Parse<HandlingFacts>(Doc(script).TakeHandlingJson)!;
        Assert.That((Doc(script).TakeId, Take().Command, Take().Status, Take().Planned), Is.EqualTo((take, "narrate-script", Handlings.Running, (int?)2)));
        Assert.That(Flat.Parse<HandlingFacts>(Doc(script).HandlingJson)!.Command, Is.EqualTo("draft-script"), "the writer's handling is its own");

        Assert.That(Take().Shape, Is.EqualTo("platform"), "the studio's voice, whichever provider the platform runs");
        Send(new SceneNarratedV1 { SceneIndex = 1, AssetId = v1, ContentType = "audio/wav", Bytes = 1, DurationMs = 2000, NarratedAt = T0.AddMinutes(1).AddSeconds(4), Provider = "openai" }, take);
        Assert.That((Take().Status, Take().Steps.Last().Index, Take().Steps.Last().Key), Is.EqualTo((Handlings.Running, (int?)1, "Scene1")), "one scene of two, whichever landed first: still running");
        Send(new SceneNarratedV1 { SceneIndex = 0, AssetId = v0, ContentType = "audio/wav", Bytes = 1, DurationMs = 2000, NarratedAt = T0.AddMinutes(1).AddSeconds(9), Provider = "openai" }, take);
        Assert.That((Take().Status, Take().Steps.Select(s => s.Key)), Is.EqualTo((Handlings.Completed, new[] { nameof(NarrationRequestedV1), "Scene1", "Scene2" })), "over after its last scene");

        // The next take is estimated from that one (9 s, two hundred characters), and again as each scene lands.
        Send(new NarrationRequestedV1 { TenantId = Tenant, ProjectId = Project, ScriptId = script, Voice = "warm", Language = "en", RequestedAt = T0.AddMinutes(5),
            Scenes = [new PlannedScene { Index = 0, Text = new string('a', 120), AssetId = w0, StorageKey = "k2" }, new PlannedScene { Index = 1, Text = new string('b', 80), AssetId = w1, StorageKey = "k3" }] }, next);
        Assert.That((Doc(script).TakeId, Take().Estimate!.Runs, Take().Estimate!.RemainingSeconds), Is.EqualTo((next, 1, (int?)9)));
        Send(new SceneNarratedV1 { SceneIndex = 0, AssetId = w0, ContentType = "audio/wav", Bytes = 1, DurationMs = 2000, NarratedAt = T0.AddMinutes(5).AddSeconds(3) }, next);
        Assert.That((Take().Estimate!.At, Take().Estimate!.RemainingSeconds), Is.EqualTo((T0.AddMinutes(5).AddSeconds(3), (int?)5)), "the first scene landed: the run had 5 s left after its first");

        // A scene copied (free, instant) or failed ends the take, completed, but says nothing of how long speaking takes: not kept.
        Send(new SceneNarrationReusedV1 { SceneIndex = 1, AssetId = w1, ContentType = "audio/wav", Bytes = 1, DurationMs = 2000, ReusedAt = T0.AddMinutes(5).AddSeconds(4), SourceAssetId = v1 }, next);
        Assert.That(Take().Status, Is.EqualTo(Handlings.Completed));
        HandlingRun[] Runs() => Flat.Parse<List<HandlingRun>>(Doc("history://narrate-script/generator", SynchroniserService.PlatformTenantId).HistoryJson)!.ToArray();
        Assert.That(Runs().Select(r => (r.Shape, r.Size, r.Seconds)), Is.EqualTo(new[] { ("platform", 2, 9) }));

        // A take of which nothing was spoken failed and teaches nothing; a scene on its own profile is spoken by that profile's provider.
        const string third = "7e1a2b3c-4d5e-4f6a-8b9c-0d1e2f3a4b5e", x0 = "asset://narration/cc000000-1111-4222-8333-444444444440", x1 = "asset://narration/cc000000-1111-4222-8333-444444444441";
        Send(new NarrationRequestedV1 { TenantId = Tenant, ProjectId = Project, ScriptId = script, Voice = "warm", Language = "en", RequestedAt = T0.AddMinutes(7),
            Scenes = [new PlannedScene { Index = 0, Text = "a", AssetId = x0, StorageKey = "k4", Profile = new ProviderVoice { Provider = "ElevenLabs", VoiceId = "v" } }, new PlannedScene { Index = 1, Text = "b", AssetId = x1, StorageKey = "k5" }] }, third);
        Assert.That(Take().Shape, Is.EqualTo("elevenlabs+platform"));
        Send(new SceneNarrationFailedV1 { SceneIndex = 0, AssetId = x0, Reason = "PROVIDER_FAILED: x", FailedAt = T0.AddMinutes(7).AddSeconds(1) }, third);
        Send(new SceneNarrationFailedV1 { SceneIndex = 1, AssetId = x1, Reason = "PROVIDER_FAILED: x", FailedAt = T0.AddMinutes(7).AddSeconds(2) }, third);
        Assert.That((Take().Status, Runs().Length), Is.EqualTo((Handlings.Failed, 1)));

        // A scene of an EARLIER take landing late is not the newest take's.
        Send(new SceneNarratedV1 { SceneIndex = 1, AssetId = w1, ContentType = "audio/wav", Bytes = 1, DurationMs = 1, NarratedAt = T0.AddMinutes(8) }, next);
        Assert.That(Take().Steps.Count(s => s.At == T0.AddMinutes(8)), Is.EqualTo(0));
    }

    private void RenderOf(string production, string renderId, int? revision, DateTime at)
    {
        var asset = "asset://render/" + renderId;
        Send(new RenderRequestedV2 { TenantId = Tenant, ProjectId = Project, ProductionId = production, AssetId = asset, FootageAssetId = Capture, Preset = "clean", StorageKey = $"{Tenant}/{Project}/render/{renderId}", RequestedAt = at, Revision = revision }, renderId);
        Send(new RenderCompletedV1 { AssetId = asset, ContentType = "video/mp4", Bytes = 1234, DurationSeconds = 12, CompletedAt = at.AddSeconds(40) }, renderId);
    }

    [Test]
    public void A_render_cut_from_a_read_behind_the_last_change_leaves_the_production_stale_and_a_cut_of_it_as_it_stands_clears_it()
    {
        // A customer's report (2026-09-22): choose-narration and render-production sent in the same second. The edge read the production
        // before the new take reached it, and the cut of the PREVIOUS take came back ready while rendersStale said false.
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Acme Cloud", Purpose = "other", StartedAt = T0 }, Project);
        Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "Getting started", Purpose = "tutorial", StartedAt = T0.AddMinutes(1) }, Production);
        Assert.That(Doc(Production).Revision, Is.Null, "nothing composed yet");
        Send(new FootageChosenV1 { CaptureId = Capture, ChosenAt = T0.AddMinutes(2) }, Production);
        Assert.That(Doc(Production).Revision, Is.EqualTo(1), "every composition event moves it on");

        RenderOf(Production, "dddddddd-0000-4000-8000-000000000001", revision: 1, T0.AddMinutes(3));
        Assert.That(Doc("asset://render/dddddddd-0000-4000-8000-000000000001").Revision, Is.EqualTo(1), "the render records what it is a cut of");
        Assert.That(Messages<AssetChanged>().Any(m => m.Event == nameof(RenderRequestedV2)), Is.True, "the page hears the V2 like the V1");
        Assert.That((Doc(Production).Status, Doc(Production).RendersStale), Is.EqualTo(("rendered", false)));

        Send(new NarrationChosenV1 { NarrationId = "0dc56329-7d07-4b6a-a24e-577c027685ec", ChosenAt = T0.AddMinutes(5) }, Production);
        Assert.That((Doc(Production).Revision, Doc(Production).RendersStale), Is.EqualTo(((int?)2, true)));
        RenderOf(Production, "dddddddd-0000-4000-8000-000000000002", revision: 1, T0.AddMinutes(5));
        Assert.That(Doc(Production).RendersStale, Is.True, "a cut of revision 1 is not a cut of revision 2, however recently it finished");

        RenderOf(Production, "dddddddd-0000-4000-8000-000000000003", revision: 2, T0.AddMinutes(7));
        Assert.That(Doc(Production).RendersStale, Is.False, "a cut of the production as it stands clears it");

        // A render requested before revisions existed records none, and clears the flag as every render did.
        Send(new OverlaysSetV1 { Captions = true, Emphasis = false, SetAt = T0.AddMinutes(9) }, Production);
        Assert.That((Doc(Production).Revision, Doc(Production).RendersStale), Is.EqualTo(((int?)3, true)));
        const string legacy = "asset://render/dddddddd-0000-4000-8000-000000000004";
        Send(new RenderRequestedV1 { TenantId = Tenant, ProjectId = Project, ProductionId = Production, AssetId = legacy, FootageAssetId = Capture, Preset = "clean", StorageKey = "k", RequestedAt = T0.AddMinutes(10) }, "dddddddd-0000-4000-8000-000000000004");
        Send(new RenderCompletedV1 { AssetId = legacy, ContentType = "video/mp4", Bytes = 1, CompletedAt = T0.AddMinutes(11) }, "dddddddd-0000-4000-8000-000000000004");
        Assert.That((Doc(legacy).Revision, Doc(Production).RendersStale), Is.EqualTo(((int?)null, false)));
    }

    [Test]
    public void A_revised_scene_moves_every_open_production_that_chose_the_script_and_a_rendered_one_reads_stale()
    {
        // The same customer's second report: revise-scene rewrote the words of a chosen script under a rendered production, and
        // rendersStale stayed false — the page gave no hint the video was out of date.
        const string script = "6dcde0d6-039d-4b7e-8b81-fc284261c80d", another = "7a1e5d2c-3b4f-4c6d-8e9f-0a1b2c3d4e5f";
        const string draft = "6c1d9e2a-7b3f-4a8c-9d0e-1f2a3b4c5d6e", movedOn = "7c1d9e2a-7b3f-4a8c-9d0e-1f2a3b4c5d6e", closed = "8c1d9e2a-7b3f-4a8c-9d0e-1f2a3b4c5d6e";
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Acme Cloud", Purpose = "other", StartedAt = T0 }, Project);
        Send(new ScriptRequestedV1 { TenantId = Tenant, ProjectId = Project, CaptureId = Capture, Intent = "Show a newcomer the keys page", Language = "en", Tone = "calm", RequestedAt = T0 }, script);
        Send(new ScriptDraftedV1 { Model = "gpt-4o-mini", DraftedAt = T0.AddSeconds(9), Scenes = [new Scene { Index = 0, Title = "Open", InMs = 0, OutMs = 4000, Narration = "We open the site." }] }, script);
        Send(new ScriptSubmittedV1 { TenantId = Tenant, ProjectId = Project, CaptureId = Capture, Intent = "x", SubmittedAt = T0, Scenes = [new Scene { Index = 0, Title = "t", InMs = 0, OutMs = 4000, Narration = "n" }] }, another);
        foreach (var production in new[] { Production, draft, movedOn, closed })
        {
            Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "v", Purpose = "tutorial", StartedAt = T0.AddMinutes(1) }, production);
            Send(new FootageChosenV1 { CaptureId = Capture, ChosenAt = T0.AddMinutes(2) }, production);
            Send(new ScriptChosenV1 { ScriptId = script, ChosenAt = T0.AddMinutes(3) }, production);
        }
        Send(new ScriptChosenV1 { ScriptId = another, ChosenAt = T0.AddMinutes(4) }, movedOn);
        Send(new ProductionArchivedV1 { ArchivedAt = T0.AddMinutes(4) }, closed);
        Assert.That(Flat.Parse<List<string>>(Doc(script).ChosenByJson), Is.EqualTo(new[] { Production, draft, movedOn, closed }), "the script remembers who chose it");
        Assert.That(Flat.Parse<List<string>>(Doc(another).ChosenByJson), Is.EqualTo(new[] { movedOn }));

        RenderOf(Production, "eeeeeeee-0000-4000-8000-000000000001", revision: 2, T0.AddMinutes(5));
        Assert.That((Doc(Production).Status, Doc(Production).RendersStale), Is.EqualTo(("rendered", false)));
        var (draftAt, movedAt, closedAt) = (Doc(draft).Revision, Doc(movedOn).Revision, Doc(closed).Revision);

        Send(new SceneRevisedV1 { SceneIndex = 0, Narration = "This is the keys page.", RevisedAt = T0.AddMinutes(10) }, script);
        Assert.That((Doc(Production).Revision, Doc(Production).RendersStale, Doc(Production).UpdatedAt), Is.EqualTo(((int?)3, true, (DateTime?)T0.AddMinutes(10))),
            "the words the render draws and the track says have changed: the render is a cut of the old ones");
        Assert.That((Doc(draft).Revision, Doc(draft).RendersStale), Is.EqualTo((draftAt + 1, false)), "nothing to be stale against, but its next render is a cut of the new words");
        Assert.That((Doc(movedOn).Revision, Doc(closed).Revision), Is.EqualTo((movedAt, closedAt)), "a production that chose another script since, or was closed, is left alone");
        Assert.That(Messages<ProductionChanged>().Where(m => m.Event == nameof(SceneRevisedV1)).Select(m => m.ProductionId), Is.EqualTo(new[] { Production, draft }), "each production's page hears it");

        RenderOf(Production, "eeeeeeee-0000-4000-8000-000000000002", revision: 2, T0.AddMinutes(11));
        Assert.That(Doc(Production).RendersStale, Is.True, "a render queued before the revision and finished after it is a cut of the old words");
        RenderOf(Production, "eeeeeeee-0000-4000-8000-000000000003", revision: 3, T0.AddMinutes(13));
        Assert.That(Doc(Production).RendersStale, Is.False);
    }

    [Test]
    public void Choosing_or_dropping_the_intro_moves_the_start_card_the_render_reads()
    {
        // synion.io, 2026-09-19, production c2fc704d: a start card and an end card were placed, then choose-intro named a
        // NEW opening card. The aggregate folds that into the start slot; the projection wrote introAssetId and left the
        // list alone, so get-production said two things at once and the render opened on the old card.
        const string old = "asset://clip/7114fb73-2773-4aed-adf6-5834206338bf", fresh = "asset://clip/df83ffd4-95ef-4248-ab16-a54ba60ba2ea", end = "asset://clip/813476ee-dcbc-4e0d-ae31-003d5e00e73d";
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Acme Cloud", Purpose = "tutorial", StartedAt = T0 }, Project);
        Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "Expenses", Purpose = "tutorial", StartedAt = T0.AddMinutes(1) }, Production);
        Send(new CardsPlacedV1 { PlacedAt = T0.AddMinutes(2), Placements = [new PlacedCardV1 { AssetId = old, At = "start" }, new PlacedCardV1 { AssetId = end, At = "end" }] }, Production);
        List<(string, string)> Cards() => (Flat.Parse<List<PlacedCardEntry>>(Doc(Production).PlacementsJson) ?? []).Select(c => (c.At, c.AssetId)).ToList();

        Send(new IntroChosenV1 { IntroAssetId = fresh, ChosenAt = T0.AddMinutes(3) }, Production);
        Assert.That(Doc(Production).IntroAssetId, Is.EqualTo(fresh));
        Assert.That(Cards(), Is.EqualTo(new[] { ("start", fresh), ("end", end) }), "one slot: the list the render reads opens on the card just chosen, and the end card stays");

        Send(new IntroDroppedV1 { DroppedAt = T0.AddMinutes(4) }, Production);
        Assert.That(Doc(Production).IntroAssetId, Is.Null);
        Assert.That(Cards(), Is.EqualTo(new[] { ("end", end) }), "dropping the intro takes the start card out and nothing else");

        Send(new IntroChosenV1 { IntroAssetId = fresh, ChosenAt = T0.AddMinutes(5) }, Production);
        Assert.That(Cards(), Is.EqualTo(new[] { ("start", fresh), ("end", end) }), "and it plays first again");

        Send(new CardsPlacedV1 { PlacedAt = T0.AddMinutes(6), Placements = [] }, Production);
        Send(new IntroDroppedV1 { DroppedAt = T0.AddMinutes(7) }, Production);
        Assert.That(Doc(Production).PlacementsJson, Is.Null, "nothing left is no row, never an empty list");
    }

    [Test]
    public void A_project_made_before_productions_reads_its_video_as_a_production_of_its_own()
    {
        // Before 2026-09-09 one project was one video: the composition and the renders were aimed at the project itself.
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Acme Cloud", Purpose = "tutorial", StartedAt = T0 }, Project);
        Send(new FootageChosenV1 { CaptureId = Capture, ChosenAt = T0.AddMinutes(2) }, Project);
        Send(new ScriptChosenV1 { ScriptId = "6dcde0d6-039d-4b7e-8b81-fc284261c80d", ChosenAt = T0.AddMinutes(3) }, Project);
        var legacy = SynchroniserService.LegacyProductionId(Project);
        Assert.That(legacy, Does.Match("^[0-9a-f]{8}-[0-9a-f]{4}-5[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$"), "a UUID like any production id");
        Assert.That((SynchroniserService.LegacyProductionId(Project.ToUpperInvariant()), SynchroniserService.LegacyProductionId(Production)), Is.EqualTo((legacy, SynchroniserService.LegacyProductionId(Production))).And.Not.EqualTo((legacy, legacy)), "stable per project, different per project");
        var video = Doc(legacy);
        Assert.That((video.DocType, video.ProjectId, video.Name, video.Purpose, video.Status, video.StartedAt, video.FootageAssetId, video.ScriptId, video.UpdatedAt),
            Is.EqualTo((DocTypes.Production, Project, "Acme Cloud", "tutorial", "draft", (DateTime?)T0, Capture, "6dcde0d6-039d-4b7e-8b81-fc284261c80d", (DateTime?)T0.AddMinutes(3))), "the video before productions, named and dated like its project");
        Assert.That((Doc(Project).FootageAssetId, Doc(Project).ScriptId, Doc(Project).UpdatedAt), Is.EqualTo(((string?)null, (string?)null, (DateTime?)T0.AddMinutes(3))), "the project carries no composition, only the bump");
        Assert.That(Messages<ProductionChanged>().Select(m => (m.Event, m.ProductionId)), Is.EqualTo(new[] { (nameof(FootageChosenV1), legacy), (nameof(ScriptChosenV1), legacy) }));

        const string asset = "asset://render/a0000000-0000-4000-8000-000000000009";
        Send(new RenderRequestedV1 { TenantId = Tenant, ProjectId = Project, ProductionId = "", AssetId = asset, FootageAssetId = Capture, Preset = "clean", StorageKey = "k", RequestedAt = T0.AddMinutes(5) }, "a0000000-0000-4000-8000-000000000009");
        Send(new RenderCompletedV1 { AssetId = asset, ContentType = "video/mp4", Bytes = 1000, CompletedAt = T0.AddMinutes(6) }, "a0000000-0000-4000-8000-000000000009");
        Assert.That(Doc(asset).ProductionId, Is.EqualTo(legacy), "a render that named no production is of the video before productions");
        Assert.That(Doc(legacy).Status, Is.EqualTo("rendered"));
        Assert.That(Messages<AssetChanged>().Last(m => m.AssetId == asset).ProductionId, Is.EqualTo(legacy));
    }

    [Test]
    public void An_archived_production_reads_archived_and_only_ITS_renders_are_dated_for_expiry()
    {
        const string other = "7e2f0a1b-3c4d-4e5f-8a9b-0c1d2e3f4a5b";
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Acme Cloud", Purpose = "other", StartedAt = T0 }, Project);
        Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "one", Purpose = "tutorial", StartedAt = T0 }, Production);
        Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "two", Purpose = "demo", StartedAt = T0 }, other);
        string Render(string id, string production, int minute)
        {
            var asset = $"asset://render/{id}";
            Send(new RenderRequestedV1 { TenantId = Tenant, ProjectId = Project, ProductionId = production, AssetId = asset, FootageAssetId = Capture, Preset = "clean", StorageKey = "k", RequestedAt = T0.AddMinutes(minute) }, id);
            Send(new RenderCompletedV1 { AssetId = asset, ContentType = "video/mp4", Bytes = 1000, CompletedAt = T0.AddMinutes(minute + 1) }, id);
            return asset;
        }
        var mine = Render("a0000000-0000-4000-8000-000000000011", Production, 1);
        var theirs = Render("a0000000-0000-4000-8000-000000000012", other, 3);

        Send(new ProductionArchivedV1 { ArchivedAt = T0.AddMinutes(10) }, Production);
        var doc = Doc(Production);
        Assert.That((doc.Status, doc.ArchivedAt, doc.UpdatedAt), Is.EqualTo(("archived", (DateTime?)T0.AddMinutes(10), (DateTime?)T0.AddMinutes(10))));
        Assert.That(Doc(mine).ExpiresAt, Is.EqualTo(T0.AddMinutes(10).Add(SynchroniserService.ArchivedAssetRetention)), "the archived video's render expires");
        Assert.That((Doc(theirs).ExpiresAt, Doc(other).Status), Is.EqualTo(((DateTime?)null, "rendered")), "the other production and its render are untouched");
        Assert.That((Doc(Project).Status, Doc(Project).UpdatedAt), Is.EqualTo(("active", (DateTime?)T0.AddMinutes(10))), "the project only hears of it");
        Assert.That(Messages<ProductionChanged>().Last().Event, Is.EqualTo(nameof(ProductionArchivedV1)));
        Assert.That(Messages<AssetChanged>().Count(m => m.Event == nameof(ProductionArchivedV1)), Is.EqualTo(1));

        var late = Render("a0000000-0000-4000-8000-000000000013", Production, 20);
        Assert.That(Doc(Production).Status, Is.EqualTo("archived"), "a render queued before the archive and completed after it does not reopen the video");
        Assert.That(Doc(late).ExpiresAt, Is.EqualTo(T0.AddMinutes(10).Add(SynchroniserService.ArchivedAssetRetention)), "and it is dated like the others");
    }

    /// <summary>
    /// A project's archive dates the assets it finds and does not archive its productions (Synion.Docs#7). A render whose request lands
    /// in the projection AFTER the archive (requested before it, the Renderer's event committed after the archive's) is not among the
    /// assets the archive found, so it kept no date: its file and its poster (purged with it) were never purged. Render completion
    /// looks at the project's archive too.
    /// </summary>
    [Test]
    public void A_render_the_project_archive_could_not_see_is_dated_when_it_completes()
    {
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Acme Cloud", Purpose = "other", StartedAt = T0 }, Project);
        Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "one", Purpose = "tutorial", StartedAt = T0 }, Production);
        Send(new ProjectArchivedV1 { ArchivedAt = T0.AddMinutes(10) }, Project);
        Assert.That(Doc(Production).Status, Is.Not.EqualTo("archived"), "the project's archive does not archive its productions");

        const string id = "a0000000-0000-4000-8000-000000000031";
        const string asset = $"asset://render/{id}";
        Send(new RenderRequestedV1 { TenantId = Tenant, ProjectId = Project, ProductionId = Production, AssetId = asset, FootageAssetId = Capture, Preset = "clean", StorageKey = "k", RequestedAt = T0.AddMinutes(1) }, id);
        Assert.That(Doc(asset).ExpiresAt, Is.Null, "the archive could not date a render it never saw");

        Send(new RenderCompletedV1 { AssetId = asset, ContentType = "video/mp4", Bytes = 1000, CompletedAt = T0.AddMinutes(20) }, id);
        Assert.That(Doc(asset).ExpiresAt, Is.EqualTo(T0.AddMinutes(10).Add(SynchroniserService.ArchivedAssetRetention)), "dated by the project's archive when it completes");
    }

    [Test]
    public void The_projects_own_video_closes_like_any_production_when_the_project_records_it()
    {
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Acme Cloud", Purpose = "tutorial", StartedAt = T0 }, Project);
        Send(new FootageChosenV1 { CaptureId = Capture, ChosenAt = T0.AddMinutes(1) }, Project);
        const string asset = "asset://render/a0000000-0000-4000-8000-000000000021";
        Send(new RenderRequestedV1 { TenantId = Tenant, ProjectId = Project, ProductionId = "", AssetId = asset, FootageAssetId = Capture, Preset = "clean", StorageKey = "k", RequestedAt = T0.AddMinutes(2) }, "a0000000-0000-4000-8000-000000000021");
        Send(new RenderCompletedV1 { AssetId = asset, ContentType = "video/mp4", Bytes = 1000, CompletedAt = T0.AddMinutes(3) }, "a0000000-0000-4000-8000-000000000021");
        // Stamped with the derived production id (the early Composer) or with the project id: both close the project's video.
        Send(new LegacyVideoArchivedV1 { ArchivedAt = T0.AddMinutes(10) }, SynchroniserService.LegacyProductionId(Project));
        var video = Doc(SynchroniserService.LegacyProductionId(Project));
        Assert.That((video.Status, video.ArchivedAt), Is.EqualTo(("archived", (DateTime?)T0.AddMinutes(10))));
        Assert.That(Doc(asset).ExpiresAt, Is.EqualTo(T0.AddMinutes(10).Add(SynchroniserService.ArchivedAssetRetention)));
        Assert.That(Doc(Project).Status, Is.EqualTo("active"), "the project stays open");
        Assert.That(Messages<ProductionChanged>().Last().Event, Is.EqualTo(nameof(LegacyVideoArchivedV1)));
    }

    [Test]
    public void A_rename_changes_the_name_on_the_document_the_pages_read_and_nothing_else()
    {
        const string other = "208bb13f-c8a0-4b2c-a4b9-06dc68d1f2fb";
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Acme Cloud", Purpose = "tutorial", StartedAt = T0 }, Project);
        Send(new BrandSetV1 { Accent = "#2563eb", SetAt = T0.AddMinutes(1) }, Project);
        Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "Getting started", Purpose = "tutorial", StartedAt = T0 }, Production);
        Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "The other one", Purpose = "demo", StartedAt = T0 }, other);

        Send(new ProjectRenamedV1 { Name = "Acme Platform", RenamedAt = T0.AddMinutes(10) }, Project);
        Send(new ProductionRenamedV1 { Name = "Creating your first key", RenamedAt = T0.AddMinutes(11) }, Production);

        var project = Doc(Project);
        Assert.That((project.Name, project.UpdatedAt, project.Accent, project.Status), Is.EqualTo(("Acme Platform", (DateTime?)T0.AddMinutes(11), "#2563eb", "active")), "the name, and the brand kit and the status untouched");
        var production = Doc(Production);
        Assert.That((production.Name, production.UpdatedAt, production.Purpose, production.Status), Is.EqualTo(("Creating your first key", (DateTime?)T0.AddMinutes(11), "tutorial", "draft")));
        Assert.That(Doc(other).Name, Is.EqualTo("The other one"), "the project's other videos keep their own names");
        Assert.That(Messages<ProjectChanged>().Any(m => m.Event == nameof(ProjectRenamedV1)), Is.True, "the open pages hear it");
        Assert.That(Messages<ProductionChanged>().Last().Event, Is.EqualTo(nameof(ProductionRenamedV1)));
    }

    [Test]
    public void Renaming_a_project_renames_the_video_it_carried_before_productions_existed()
    {
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Acme Cloud", Purpose = "tutorial", StartedAt = T0 }, Project);
        Send(new ProjectRenamedV1 { Name = "No video yet", RenamedAt = T0.AddMinutes(5) }, Project);
        Assert.That(_store.TryGet(SynchroniserService.LegacyProductionId(Project), Tenant, out _), Is.False, "a rename does not conjure a video the project never had");

        // The composition on the PROJECT's stream is what makes the derived video exist; it took the project's name.
        Send(new FootageChosenV1 { CaptureId = Capture, ChosenAt = T0.AddMinutes(6) }, Project);
        var legacy = SynchroniserService.LegacyProductionId(Project);
        Assert.That(Doc(legacy).Name, Is.EqualTo("No video yet"));

        Send(new ProjectRenamedV1 { Name = "Acme Platform", RenamedAt = T0.AddMinutes(10) }, Project);
        Assert.That(Doc(legacy).Name, Is.EqualTo("Acme Platform"), "it has always taken the project's name, so it follows it");
        Assert.That(Doc(legacy).UpdatedAt, Is.EqualTo(T0.AddMinutes(10)));
    }

    [Test]
    public void A_composition_element_for_a_production_never_started_is_logged_and_skipped()
    {
        Send(new FootageChosenV1 { CaptureId = Capture, ChosenAt = T0 }, Production);
        Assert.That(_store.Docs, Is.Empty);
        Assert.That(_hub.TenantMessages, Is.Empty);
    }

    [Test]
    public void The_brand_kit_lands_on_the_project_as_a_whole()
    {
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Acme Cloud", Purpose = "other", StartedAt = T0 }, Project);
        Send(new BrandSetV1 { BaseUrl = "https://acme.example/", Accent = "#2563eb", LogoAssetId = "asset://image/b1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5e", Tagline = "Cloud for the rest of us", Address = "1 Main Street", Telephone = "+44 20 7946 0000", Email = "hello@acme.example", SetAt = T0.AddMinutes(1) }, Project);
        var doc = Doc(Project);
        Assert.That((doc.BaseUrl, doc.Accent, doc.LogoAssetId, doc.Tagline, doc.Address, doc.Telephone, doc.Email), Is.EqualTo(("https://acme.example/", "#2563eb", "asset://image/b1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5e", "Cloud for the rest of us", "1 Main Street", "+44 20 7946 0000", "hello@acme.example")));
        Send(new BrandSetV1 { BaseUrl = "https://acme.example/", Accent = "#ff8800", SetAt = T0.AddMinutes(2) }, Project);
        doc = Doc(Project);
        Assert.That((doc.Accent, doc.Tagline, doc.Email, doc.UpdatedAt), Is.EqualTo(("#ff8800", (string?)null, (string?)null, (DateTime?)T0.AddMinutes(2))), "the event is the whole kit: what it lacks is cleared");
        Assert.That(((ProjectChanged)_hub.TenantMessages.Last().Message).Event, Is.EqualTo(nameof(BrandSetV1)));
    }

    [Test]
    public void A_render_is_of_a_production_and_only_a_newer_render_of_the_SAME_production_supersedes_it()
    {
        const string other = "7e2f0a1b-3c4d-4e5f-8a9b-0c1d2e3f4a5b";
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Acme Cloud", Purpose = "other", StartedAt = T0 }, Project);
        Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "one", Purpose = "tutorial", StartedAt = T0 }, Production);
        Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "two", Purpose = "demo", StartedAt = T0 }, other);
        string Render(string id, string production, int minute)
        {
            var asset = $"asset://render/{id}";
            Send(new RenderRequestedV1 { TenantId = Tenant, ProjectId = Project, ProductionId = production, AssetId = asset, FootageAssetId = Capture, Preset = "clean", StorageKey = "k", RequestedAt = T0.AddMinutes(minute) }, id);
            Send(new RenderCompletedV1 { AssetId = asset, ContentType = "video/mp4", Bytes = 1000, CompletedAt = T0.AddMinutes(minute + 1) }, id);
            return asset;
        }
        var r1 = Render("a0000000-0000-4000-8000-000000000001", Production, 1);
        var r2 = Render("a0000000-0000-4000-8000-000000000002", other, 3);
        Assert.That((Doc(r1).ProductionId, Doc(r1).ExpiresAt), Is.EqualTo((Production, (DateTime?)null)), "a render of another production supersedes nothing here");
        var r3 = Render("a0000000-0000-4000-8000-000000000003", Production, 5);
        Assert.That(Doc(r1).ExpiresAt, Is.EqualTo(T0.AddMinutes(6).Add(SynchroniserService.SupersededRenderRetention)), "superseded by the newer render of ITS production");
        Assert.That((Doc(r2).ExpiresAt, Doc(r3).ExpiresAt), Is.EqualTo(((DateTime?)null, (DateTime?)null)));
        Assert.That(Messages<AssetChanged>().Last(m => m.AssetId == r3).ProductionId, Is.EqualTo(Production));
        Assert.That((Doc(Production).Status, Doc(other).Status), Is.EqualTo(("rendered", "rendered")), "a production with a ready render reads rendered");
        Assert.That(Messages<ProductionChanged>().Count(m => m.Event == nameof(RenderCompletedV1) && m.ProductionId == Production), Is.EqualTo(1), "told once, not on every later render");
    }

    // ── Assets ────────────────────────────────────────────────────────────────

    [Test]
    public void An_upload_is_declared_pending_with_its_url_then_ready_without_it_and_an_archive_dates_every_asset()
    {
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "n", Purpose = "demo", StartedAt = T0 }, Project);
        const string image = "asset://image/b1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5e";
        Send(new UploadRequestedV1 { AssetId = image, Kind = "image", ContentType = "image/png", Bytes = 8090, StorageKey = $"{Tenant}/{Project}/image/b1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5e", UploadUrl = "https://signed/put", UploadUrlExpiresAt = T0.AddMinutes(15), RequestedAt = T0.AddSeconds(1) }, Project);
        var pending = Doc(image);
        Assert.That((pending.DocType, pending.Status, pending.Source, pending.ProjectId, pending.UploadUrl, pending.FileName), Is.EqualTo((DocTypes.Asset, "pending", "upload", Project, "https://signed/put", (string?)null)));
        const string file = "asset://file/e1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c60";
        Send(new UploadRequestedV1 { AssetId = file, Kind = "file", ContentType = "text/csv", Bytes = 2048, StorageKey = $"{Tenant}/{Project}/file/e1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c60", UploadUrl = "https://signed/put2", UploadUrlExpiresAt = T0.AddMinutes(15), RequestedAt = T0.AddSeconds(1), FileName = "expenses-sample.csv" }, Project);
        Assert.That((Doc(file).Kind, Doc(file).FileName), Is.EqualTo(("file", "expenses-sample.csv")), "a file keeps the name the chooser will show (2026-09-16)");
        Assert.That(Doc(Project).UpdatedAt, Is.EqualTo(T0.AddSeconds(1)), "the project's own asset events bump it too");
        Send(new UploadRejectedV1 { AssetId = image, Reason = "NOT_FOUND: nothing was uploaded to the signed URL yet.", RejectedAt = T0.AddMinutes(1) }, Project);
        Assert.That(Doc(image).LastError, Does.StartWith("NOT_FOUND"));
        // Declared again (2026-09-22: a lapsed URL, a PUT the store refused): the SAME record, a fresh URL, the re-declared size, the old rejection gone.
        Send(new UploadUrlRenewedV1 { AssetId = image, ContentType = "image/png", Bytes = 8091, UploadUrl = "https://signed/put-again", UploadUrlExpiresAt = T0.AddMinutes(31), RenewedAt = T0.AddMinutes(16) }, Project);
        var renewed = Doc(image);
        Assert.That((renewed.Status, renewed.UploadUrl, renewed.UploadUrlExpiresAt, renewed.Bytes, renewed.LastError, renewed.CreatedAt, renewed.StorageKey),
            Is.EqualTo(("pending", "https://signed/put-again", (DateTime?)T0.AddMinutes(31), 8091L, (string?)null, T0.AddSeconds(1), $"{Tenant}/{Project}/image/b1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5e")));
        Assert.That(Doc(Project).UpdatedAt, Is.EqualTo(T0.AddMinutes(16)), "the project hears the renewal");
        Assert.That(Messages<AssetChanged>().Count(m => m.AssetId == image && m.Event == nameof(UploadUrlRenewedV1)), Is.EqualTo(1), "the page hears it too — without the URL");
        Send(new AssetUploadedV1 { AssetId = image, ContentType = "image/png", Bytes = 8090, ReadyAt = T0.AddMinutes(2), Width = 1200, Height = 800 }, Project);
        var ready = Doc(image);
        Assert.That((ready.Status, ready.UploadUrl, ready.LastError, ready.ReadyAt), Is.EqualTo(("ready", (string?)null, (string?)null, (DateTime?)T0.AddMinutes(2))));
        Assert.That((ready.Width, ready.Height, ready.DurationSeconds, ready.HasAudio), Is.EqualTo(((int?)1200, (int?)800, (int?)null, (bool?)null)), "what the Composer measured off the bytes rides the event and lands here (2026-09-18); an image has no length and nothing to hear");

        Send(new AssetImportedV1 { AssetId = "asset://audio/c1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5f", Kind = "audio", ContentType = "audio/mpeg", Bytes = 1000, StorageKey = "k", SourceUrl = "https://x/music.mp3", ReadyAt = T0.AddMinutes(3), DurationMs = 183_400, HasAudio = true }, Project);
        var imported = Doc("asset://audio/c1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5f");
        Assert.That((imported.DurationSeconds, imported.Width, imported.HasAudio), Is.EqualTo(((int?)183, (int?)null, (bool?)true)), "an import is measured like an upload: the length rounded to the second, a frame it has none of left null");
        Send(new ProjectArchivedV1 { ArchivedAt = T0.AddMinutes(10) }, Project);
        Assert.That(_store.OfType(DocTypes.Asset).Select(a => a.ExpiresAt), Has.All.EqualTo(T0.AddMinutes(10).Add(SynchroniserService.ArchivedAssetRetention)));
        Assert.That(Doc(Project).Status, Is.EqualTo("archived"));
        Assert.That(Messages<ProjectChanged>().Count(m => m.Event == nameof(ProjectArchivedV1)), Is.EqualTo(1), "the project once");
        Assert.That(Messages<AssetChanged>().Count(m => m.Event == nameof(ProjectArchivedV1)), Is.EqualTo(3), "one push per asset whose expiry changed: the image, the file, the audio");

        var msgs = Messages<AssetChanged>().ToList();
        Assert.That(msgs.Select(m => (m.AssetId, m.Status, m.Event)).First(), Is.EqualTo((image, "pending", nameof(UploadRequestedV1))));
        Assert.That(msgs.Any(m => m.GetType().GetProperty("UploadUrl") is not null), Is.False, "a signed URL never travels on the hub");
    }

    /// <summary>A recording uploaded WITH its own recorder's steps (2026-09-18) reads exactly like a Synion recording: the same steps field, moment and box per step, no frame; and says how many steps fell past the measured end.</summary>
    [Test]
    public void An_uploaded_recording_brings_its_own_steps_and_says_how_many_fell_past_the_end()
    {
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "n", Purpose = "demo", StartedAt = T0 }, Project);
        const string own = "asset://capture/a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d";
        List<ImportedStep> declared =
        [
            new() { Index = 0, Kind = "navigate", AtMs = 0, Url = "https://ledger.example.com/", PageTitle = "Ledger" },
            new() { Index = 1, Kind = "click", AtMs = 3200, Text = "Export", Box = new StepBox { X = 40, Y = 80, Width = 120, Height = 32 } },
            new() { Index = 2, Kind = "click", AtMs = 20_000, Text = "Save" }
        ];
        Send(new UploadRequestedV1 { AssetId = own, Kind = "capture", ContentType = "video/mp4", Bytes = 4096, StorageKey = "k", UploadUrl = "https://signed/put", UploadUrlExpiresAt = T0.AddMinutes(15), RequestedAt = T0, Steps = declared }, Project);
        var pending = Flat.Parse<List<StepEntry>>(Doc(own).StepsJson)!;
        Assert.That(pending.Select(s => (s.Kind, s.AtMs, s.FrameAssetId)), Is.EqualTo(new[] { ("navigate", (int?)0, (string?)null), ("click", (int?)3200, null), ("click", (int?)20_000, null) }), "shown while pending, as a walkthrough's script is; no frame, Synion kept none");
        Assert.That((pending[1].Box!.X, pending[1].Box.Width, pending[0].PageTitle, pending[0].Url), Is.EqualTo((40, 120, "Ledger", "https://ledger.example.com/")));

        Send(new AssetUploadedV1 { AssetId = own, ContentType = "video/mp4", Bytes = 4096, ReadyAt = T0.AddMinutes(2), DurationMs = 14_640, Width = 1280, Height = 720, HasAudio = true, Steps = declared.Take(2).ToList(), StepsDropped = 1 }, Project);
        var ready = Doc(own);
        Assert.That((ready.Status, ready.DurationSeconds, ready.StepsDropped), Is.EqualTo(("ready", (int?)15, (int?)1)), "the steps that fit replaced the list; the one past the end is counted, not a refusal");
        Assert.That(Flat.Parse<List<StepEntry>>(ready.StepsJson)!.Select(s => s.Index), Is.EqualTo(new[] { 0, 1 }));

        const string plain = "asset://capture/b1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d";
        Send(new UploadRequestedV1 { AssetId = plain, Kind = "capture", ContentType = "video/mp4", Bytes = 4096, StorageKey = "k2", UploadUrl = "https://signed/put2", UploadUrlExpiresAt = T0.AddMinutes(15), RequestedAt = T0 }, Project);
        Send(new AssetUploadedV1 { AssetId = plain, ContentType = "video/mp4", Bytes = 4096, ReadyAt = T0.AddMinutes(2), DurationMs = 14_640 }, Project);
        Assert.That((Doc(plain).StepsJson, Doc(plain).StepsDropped), Is.EqualTo(((string?)null, (int?)null)), "an upload without steps reads as it always did");

        const string fetched = "asset://capture/c1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d";
        Send(new AssetImportedV1 { AssetId = fetched, Kind = "capture", ContentType = "video/mp4", Bytes = 8192, StorageKey = "k3", SourceUrl = "https://cdn.example.com/rec.mp4", ReadyAt = T0.AddMinutes(3), DurationMs = 5000, Steps = declared.Take(2).ToList(), StepsDropped = 1 }, Project);
        Assert.That((Flat.Parse<List<StepEntry>>(Doc(fetched).StepsJson)!.Count, Doc(fetched).StepsDropped), Is.EqualTo((2, (int?)1)), "an import lands ready with its fitted steps in one fold");
    }

    [Test]
    public void A_rehearsal_for_a_production_s_board_names_it_and_keeps_the_board()
    {
        // Sudio.Docs#51: the board drawn from the walk rides the rehearsal; the lane reads it from the rehearsal's document.
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "n", Purpose = "demo", StartedAt = T0 }, Project);
        const string rehearsal = "asset://rehearsal/8a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d";
        Send(new WalkthroughRehearsalRequestedV2
        {
            TenantId = Tenant, ProjectId = Project, ProductionId = BoardProduction, AssetId = rehearsal, StartUrl = "https://synion.io/", Width = 1280, Height = 720, RequestedAt = T0,
            Steps = [new WalkthroughStep { Index = 0, Kind = "click", Text = "Pricing" }],
            Board = new RehearsalBoard { Title = "Pricing", Panels = [new RehearsalBoardPanel { Step = 1, Words = "Open the pricing." }] }
        }, "8a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d", metadata: new Dictionary<string, string> { ["sender-id"] = "ana-id", ["sender-kind"] = "page" });
        var doc = Doc(rehearsal);
        Assert.That((doc.SenderId, doc.SenderKind), Is.EqualTo(("ana-id", "page")), "production-pm draws the board on behalf of who asked for the rehearsal");
        Assert.That((doc.Kind, doc.Status, doc.ForProductionId, doc.ProductionId), Is.EqualTo(("rehearsal", "pending", BoardProduction, (string?)null)));
        Assert.That(Flat.Parse<RehearsalBoard>(doc.BoardJson)!.Panels.Single().Words, Is.EqualTo("Open the pricing."));
        Assert.That(Flat.Parse<HandlingFacts>(doc.HandlingJson)!.Command, Is.EqualTo("rehearse-walkthrough"), "waited for as any rehearsal");
    }

    [Test]
    public void A_recording_for_a_production_names_it_and_stays_the_project_s_when_the_production_is_archived()
    {
        // Sudio.Docs#140: the V2 recording events carry the production the recording was asked for. It lands on the capture as
        // ForProductionId, never ProductionId: archiving that production must not date the footage of the project's library.
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "n", Purpose = "demo", StartedAt = T0 }, Project);
        Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "Holiday", Purpose = "tutorial", StartedAt = T0 }, BoardProduction);
        const string capture = "asset://capture/6d1f0c2e-3b4a-4c5d-8e6f-7a8b9c0d1e2f";
        Send(new WalkthroughRequestedV2 { TenantId = Tenant, ProjectId = Project, ProductionId = BoardProduction, AssetId = capture, StartUrl = "https://synion.io/", Width = 1280, Height = 720, StorageKey = "k",
            RequestedAt = T0, Steps = [new WalkthroughStep { Index = 0, Kind = "click", Text = "Sign in" }] }, "6d1f0c2e-3b4a-4c5d-8e6f-7a8b9c0d1e2f");
        Assert.That((Doc(capture).Status, Doc(capture).ForProductionId, Doc(capture).ProductionId), Is.EqualTo(("pending", BoardProduction, (string?)null)));
        Assert.That(Flat.Parse<HandlingFacts>(Doc(capture).HandlingJson)!.Steps.Single().Event, Is.EqualTo(nameof(WalkthroughRequestedV2)));
        Send(new WalkthroughRecordedV2 { AssetId = capture, ProjectId = Project, ProductionId = BoardProduction, ContentType = "video/webm", Bytes = 10, DurationMs = 34_000, RecordedAt = T0.AddSeconds(40),
            Marks = [new StepMark { Index = 0, Kind = "click", AtMs = 1200 }] }, "6d1f0c2e-3b4a-4c5d-8e6f-7a8b9c0d1e2f");
        Assert.That((Doc(capture).Status, Doc(capture).DurationSeconds, Flat.Parse<HandlingFacts>(Doc(capture).HandlingJson)!.Status), Is.EqualTo(("ready", (int?)34, Handlings.Completed)));
        Assert.That(Flat.Parse<List<StepEntry>>(Doc(capture).StepsJson)!.Single().AtMs, Is.EqualTo(1200), "the marks fold as a V1 recording's do");

        Send(new FootageChosenV1 { CaptureId = capture, ChosenAt = T0.AddSeconds(45) }, BoardProduction);
        Assert.That((Doc(BoardProduction).FootageAssetId, Doc(BoardProduction).FootageChosenAt), Is.EqualTo((capture, (DateTime?)T0.AddSeconds(45))), "when the footage was chosen: a later choice is the person's");

        Send(new ProductionArchivedV1 { ArchivedAt = T0.AddDays(1) }, BoardProduction);
        Assert.That(Doc(capture).ExpiresAt, Is.Null, "the footage stays the project's");
    }

    [Test]
    public void A_recording_a_rehearsal_and_a_transcript_are_each_waited_for_like_any_command()
    {
        // Synion.Docs#83, slice C: each has its command's handling, estimated from the runs of the same command before it.
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "n", Purpose = "demo", StartedAt = T0 }, Project);
        WalkthroughStep[] steps = [new() { Index = 0, Kind = "click", Text = "Sign in" }, new() { Index = 1, Kind = "click", Text = "Pricing" }];
        const string Second = "asset://capture/51f9f0f3-68ac-4c8c-8cad-3e57f8f9d984";
        Send(new WalkthroughRequestedV1 { TenantId = Tenant, ProjectId = Project, AssetId = Capture, StartUrl = "https://synion.io/", Width = 1280, Height = 720, StorageKey = "k", RequestedAt = T0, Steps = [.. steps] }, "40e8efe2-57fb-487b-9b9c-2d46f7e8c873");
        var recording = Flat.Parse<HandlingFacts>(Doc(Capture).HandlingJson)!;
        Assert.That((recording.Command, recording.Status, recording.Steps.Single().Event, recording.Estimate), Is.EqualTo(("record-walkthrough", Handlings.Running, nameof(WalkthroughRequestedV1), (HandlingEstimate?)null)), "the first recording has nothing to be estimated by");
        Send(new WalkthroughRecordedV1 { AssetId = Capture, ContentType = "video/webm", Bytes = 10, DurationMs = 9000, RecordedAt = T0.AddSeconds(50) }, "40e8efe2-57fb-487b-9b9c-2d46f7e8c873");
        Assert.That(Flat.Parse<HandlingFacts>(Doc(Capture).HandlingJson)!.Status, Is.EqualTo(Handlings.Completed));
        Send(new WalkthroughRequestedV1 { TenantId = Tenant, ProjectId = Project, AssetId = Second, StartUrl = "https://synion.io/", Width = 1280, Height = 720, StorageKey = "k2", RequestedAt = T0.AddMinutes(5), Steps = [.. steps] }, "51f9f0f3-68ac-4c8c-8cad-3e57f8f9d984");
        var next = Flat.Parse<HandlingFacts>(Doc(Second).HandlingJson)!.Estimate!;
        Assert.That((next.Runs, next.RemainingSeconds), Is.EqualTo((1, (int?)50)), "the recording before it, of as many steps, took 50 s");
        Send(new WalkthroughFailedV1 { AssetId = Second, Reason = "TIMEOUT: x", FailedStep = 1, FailedAt = T0.AddMinutes(6) }, "51f9f0f3-68ac-4c8c-8cad-3e57f8f9d984");
        Assert.That(Flat.Parse<HandlingFacts>(Doc(Second).HandlingJson)!.Status, Is.EqualTo(Handlings.Failed));

        const string rehearsal = "asset://rehearsal/9c1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d";
        Send(new WalkthroughRehearsalRequestedV1 { TenantId = Tenant, ProjectId = Project, AssetId = rehearsal, StartUrl = "https://synion.io/", Width = 1280, Height = 720, RequestedAt = T0.AddMinutes(7), Steps = [.. steps] }, "9c1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d");
        Assert.That(Flat.Parse<HandlingFacts>(Doc(rehearsal).HandlingJson)!.Command, Is.EqualTo("rehearse-walkthrough"), "a rehearsal is its own command: never estimated by recordings");
        Send(new WalkthroughRehearsedV1 { AssetId = rehearsal, DurationMs = 7000, RehearsedAt = T0.AddMinutes(8) }, "9c1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d");
        Assert.That(Flat.Parse<HandlingFacts>(Doc(rehearsal).HandlingJson)!.Status, Is.EqualTo(Handlings.Completed));

        const string transcriptId = "ab1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d"; const string transcript = "asset://transcript/" + transcriptId;
        Send(new TranscriptionRequestedV1 { TenantId = Tenant, ProjectId = Project, SourceAssetId = Capture, TranscriptAssetId = transcript, StorageKey = "t", Language = "en", RequestedAt = T0.AddMinutes(9) }, transcriptId);
        Assert.That(Flat.Parse<HandlingFacts>(Doc(transcript).HandlingJson)!.Command, Is.EqualTo("transcribe-asset"));
        Send(new AssetTranscribedV2 { TranscriptAssetId = transcript, SourceAssetId = Capture, ContentType = "application/json", Bytes = 1, Language = "en", DurationMs = 9000, Segments = 1, Characters = 9, TranscribedAt = T0.AddMinutes(9).AddSeconds(12) }, transcriptId);
        var done = Flat.Parse<HandlingFacts>(Doc(transcript).HandlingJson)!;
        Assert.That((done.Status, done.Steps.Select(s => s.Event)), Is.EqualTo((Handlings.Completed, new[] { nameof(TranscriptionRequestedV1), nameof(AssetTranscribedV2) })));
        Assert.That(Flat.Parse<List<HandlingRun>>(Doc("history://transcribe-asset/generator", SynchroniserService.PlatformTenantId).HistoryJson)!.Single().Seconds, Is.EqualTo(12));

        // A render with its subtitle track is READ from the track, in seconds: never estimated from transcripts that were listened to.
        const string renderId = "cd1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d"; const string render = "asset://render/" + renderId;
        Send(new RenderRequestedV2 { TenantId = Tenant, ProjectId = Project, AssetId = render, FootageAssetId = Capture, Preset = "clean", StorageKey = "r", RequestedAt = T0.AddMinutes(10), Revision = 1 }, renderId);
        Send(new RenderCompletedV1 { AssetId = render, ContentType = "video/mp4", Bytes = 9, DurationSeconds = 9, CaptionsBytes = 120, CompletedAt = T0.AddMinutes(11) }, renderId);
        const string trackId = "ef1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d"; const string read = "asset://transcript/" + trackId;
        Send(new TranscriptionRequestedV1 { TenantId = Tenant, ProjectId = Project, SourceAssetId = render, TranscriptAssetId = read, StorageKey = "t2", Language = "en", RequestedAt = T0.AddMinutes(12) }, trackId);
        var fromTrack = Flat.Parse<HandlingFacts>(Doc(read).HandlingJson)!;
        Assert.That((fromTrack.Shape, fromTrack.Estimate!.Runs), Is.EqualTo(("track", 1)), "a kind with no run of its own reads them all");
        Send(new AssetTranscribedV2 { TranscriptAssetId = read, SourceAssetId = render, ContentType = "application/json", Bytes = 1, Language = "en", DurationMs = 9000, Segments = 1, Characters = 9, TranscribedAt = T0.AddMinutes(12).AddSeconds(1) }, trackId);
        Assert.That(Flat.Parse<List<HandlingRun>>(Doc("history://transcribe-asset/generator", SynchroniserService.PlatformTenantId).HistoryJson)!.Select(r => (r.Shape, r.Seconds)),
            Is.EqualTo(new[] { ("heard", 12), ("track", 1) }), "each kept under its own kind, so the next of each is estimated by its own");

        // A script written over the recording: draft-script's handling, estimated from the scripts before it over as many steps.
        const string script = "5c1d2e3f-4a5b-4c6d-8e7f-9a0b1c2d3e4f", secondScript = "5c1d2e3f-4a5b-4c6d-8e7f-9a0b1c2d3e50";
        Send(new ScriptRequestedV1 { TenantId = Tenant, ProjectId = Project, CaptureId = Capture, Intent = "x", RequestedAt = T0.AddMinutes(20) }, script);
        Assert.That(Flat.Parse<HandlingFacts>(Doc(script).HandlingJson)!.Command, Is.EqualTo("draft-script"));
        Send(new ScriptDraftedV1 { Scenes = [new Scene { Index = 0, Title = "t", InMs = 0, OutMs = 4000, Narration = "n" }], Model = "m", DraftedAt = T0.AddMinutes(20).AddSeconds(18) }, script);
        Assert.That(Flat.Parse<HandlingFacts>(Doc(script).HandlingJson)!.Status, Is.EqualTo(Handlings.Completed));
        Send(new ScriptRequestedV1 { TenantId = Tenant, ProjectId = Project, CaptureId = Capture, Intent = "y", RequestedAt = T0.AddMinutes(30) }, secondScript);
        var guess = Flat.Parse<HandlingFacts>(Doc(secondScript).HandlingJson)!.Estimate!;
        Assert.That((guess.Runs, guess.RemainingSeconds), Is.EqualTo((1, (int?)18)), "the script before it, over the same two steps, took 18 s");
        Send(new ScriptFailedV1 { Reason = "MODEL_UNAVAILABLE: x", FailedAt = T0.AddMinutes(31) }, secondScript);
        Assert.That(Flat.Parse<HandlingFacts>(Doc(secondScript).HandlingJson)!.Status, Is.EqualTo(Handlings.Failed));
    }

    /// <summary>The proof sheet (2026-09-18): an image of the project made FROM the capture — pending, then ready with its size — and the capture names the newest one made.</summary>
    [Test]
    public void A_proof_sheet_is_an_image_that_follows_its_capture_and_the_capture_names_the_newest()
    {
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "n", Purpose = "demo", StartedAt = T0 }, Project);
        Send(new WalkthroughRequestedV1 { TenantId = Tenant, ProjectId = Project, AssetId = Capture, StartUrl = "https://synion.io/", Width = 1280, Height = 720, StorageKey = "k", RequestedAt = T0, Steps = [new WalkthroughStep { Index = 0, Kind = "click", Text = "Sign in" }] }, "40e8efe2-57fb-487b-9b9c-2d46f7e8c873");
        const string proof = "7b1c2d3e-4f5a-4b6c-8d7e-0f1a2b3c4d5e"; const string sheet = "asset://image/" + proof;
        Send(new ProofRequestedV1 { TenantId = Tenant, ProjectId = Project, AssetId = sheet, CaptureId = Capture, StorageKey = $"{Tenant}/{Project}/image/{proof}", RequestedAt = T0.AddMinutes(1) }, proof);
        var pending = Doc(sheet);
        Assert.That((pending.DocType, pending.Kind, pending.Source, pending.Status, pending.SourceAssetId, pending.ProjectId), Is.EqualTo((DocTypes.Asset, "image", "proof", "pending", Capture, Project)), "its parent is the recording: removed with it");
        Assert.That(Doc(Capture).ProofAssetId, Is.Null, "a sheet still being cut is not yet the capture's proof");

        Send(new ProofMadeV1 { AssetId = sheet, CaptureId = Capture, ContentType = "image/jpeg", Bytes = 84_000, Width = 1280, Height = 360, Marks = 1, MadeAt = T0.AddMinutes(2) }, proof);
        var ready = Doc(sheet);
        Assert.That((ready.Status, ready.ContentType, ready.Bytes, ready.Width, ready.Height, ready.ReadyAt), Is.EqualTo(("ready", "image/jpeg", 84_000L, (int?)1280, (int?)360, (DateTime?)T0.AddMinutes(2))));
        Assert.That(Doc(Capture).ProofAssetId, Is.EqualTo(sheet), "whoever reads the recording finds its sheet");
        Assert.That(Messages<AssetChanged>().Count(m => m.Event == nameof(ProofMadeV1)), Is.EqualTo(2), "the sheet and the capture: both pages hear it");

        const string failed = "asset://image/8b1c2d3e-4f5a-4b6c-8d7e-0f1a2b3c4d5e";
        Send(new ProofRequestedV1 { TenantId = Tenant, ProjectId = Project, AssetId = failed, CaptureId = Capture, StorageKey = "k2", RequestedAt = T0.AddMinutes(3) }, "8b1c2d3e-4f5a-4b6c-8d7e-0f1a2b3c4d5e");
        Send(new ProofFailedV1 { AssetId = failed, CaptureId = Capture, Reason = "PROOF_FAILED: the engine could not cut the sheet from this recording.", FailedAt = T0.AddMinutes(4) }, "8b1c2d3e-4f5a-4b6c-8d7e-0f1a2b3c4d5e");
        Assert.That((Doc(failed).Status, Doc(failed).LastError), Is.EqualTo(("failed", (string?)"PROOF_FAILED: the engine could not cut the sheet from this recording.")));
        Assert.That(Doc(Capture).ProofAssetId, Is.EqualTo(sheet), "a failed sheet never replaces a good one");
    }

    [Test]
    public void A_walkthrough_becomes_a_capture_with_its_steps_marked_and_one_image_per_frame()
    {
        const string frame = "asset://image/ffffffff-1111-4222-8333-444444444444";
        Send(new WalkthroughRequestedV1
        {
            TenantId = Tenant, ProjectId = Project, AssetId = Capture, StartUrl = "https://synion.io/", Width = 1280, Height = 720, StorageKey = "k", RequestedAt = T0,
            Steps = [new WalkthroughStep { Index = 0, Kind = "navigate", Url = "https://synion.io/" }, new WalkthroughStep { Index = 1, Kind = "click", Text = "Sign in" }, new WalkthroughStep { Index = 2, Kind = "pause", Seconds = 1 }, new WalkthroughStep { Index = 3, Kind = "upload", Text = "Choose file", FileAssetId = "asset://file/e1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c60" }]
        }, "40e8efe2-57fb-487b-9b9c-2d46f7e8c873");
        Assert.That(Doc(Capture).Status, Is.EqualTo("pending"));
        Assert.That(Flat.Parse<List<StepEntry>>(Doc(Capture).StepsJson)!.Select(s => s.Kind), Is.EqualTo(new[] { "navigate", "click", "pause", "upload" }));
        Assert.That(Flat.Parse<List<StepEntry>>(Doc(Capture).StepsJson)![3].FileAssetId, Is.EqualTo("asset://file/e1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c60"), "the upload step names the file it handed over (2026-09-16); the file's key never lands here");

        Send(new WalkthroughRecordedV1
        {
            AssetId = Capture, ContentType = "video/webm", Bytes = 288_000, DurationMs = 16_000, RecordedAt = T0.AddSeconds(30),
            Marks = [new StepMark { Index = 0, Kind = "navigate", AtMs = 0, PageTitle = "Synion", PageUrl = "https://synion.io/", Headings = ["What it does"], FrameAssetId = frame, FrameBytes = 41_000 },
                     new StepMark { Index = 1, Kind = "click", AtMs = 4200, Box = new StepBox { X = 10, Y = 20, Width = 100, Height = 30 } }]
        }, "40e8efe2-57fb-487b-9b9c-2d46f7e8c873");
        var capture = Doc(Capture);
        Assert.That((capture.Status, capture.ContentType, capture.DurationSeconds, capture.SourceUrl), Is.EqualTo(("ready", "video/webm", (int?)16, "https://synion.io/")));
        var steps = Flat.Parse<List<StepEntry>>(capture.StepsJson)!;
        Assert.That((steps[1].AtMs, steps[1].Box!.Width, steps[0].Headings![0], steps[0].FrameAssetId, steps[2].AtMs), Is.EqualTo(((int?)4200, 100, "What it does", frame, (int?)null)));
        var image = Doc(frame);
        Assert.That((image.DocType, image.Kind, image.Source, image.Status, image.ContentType, image.Bytes, image.StorageKey, image.ProjectId), Is.EqualTo((DocTypes.Asset, "image", "capturer", "ready", "image/png", 41_000L, $"{Tenant}/{Project}/image/ffffffff-1111-4222-8333-444444444444", Project)));

        // A walkthrough the browser could not perform: the agent reads WHICH step failed, the way the Capturer's aggregate says it.
        const string bad = "asset://capture/bad00000-1111-4222-8333-444444444444";
        Send(new WalkthroughRequestedV1 { TenantId = Tenant, ProjectId = Project, AssetId = bad, StartUrl = "https://synion.io/", Width = 1280, Height = 720, StorageKey = "k2", RequestedAt = T0, Steps = [new WalkthroughStep { Index = 0, Kind = "navigate", Url = "https://synion.io/" }] }, "bad00000-1111-4222-8333-444444444444");
        Send(new WalkthroughFailedV1 { AssetId = bad, Reason = "TARGET_NOT_FOUND: no visible element with that text.", FailedStep = 2, FailedAt = T0.AddSeconds(20) }, "bad00000-1111-4222-8333-444444444444");
        Assert.That((Doc(bad).Status, Doc(bad).LastError), Is.EqualTo(("failed", (string?)"STEP_2: TARGET_NOT_FOUND: no visible element with that text.")));
    }

    [Test]
    public void An_intro_card_is_a_clip_asset_of_the_project_pending_then_ready_and_the_project_chooses_and_drops_it()
    {
        const string card = "asset://clip/8d3e2f1b-4c5d-4e6f-9a0b-1c2d3e4f5a6b";
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Intro", Purpose = "tutorial", StartedAt = T0 }, Project);
        Send(new CardRequestedV1 { TenantId = Tenant, ProjectId = Project, AssetId = card, Look = "broadside", Title = "set up your api key.", Subtitle = "in two minutes", Kicker = "Synion tutorial", Brand = "dotQuant", Width = 1280, Height = 720, StorageKey = $"{Tenant}/{Project}/clip/8d3e2f1b-4c5d-4e6f-9a0b-1c2d3e4f5a6b", RequestedAt = T0.AddSeconds(5) }, "8d3e2f1b-4c5d-4e6f-9a0b-1c2d3e4f5a6b");
        var pending = Doc(card);
        Assert.That((pending.DocType, pending.Kind, pending.Source, pending.Status, pending.Look, pending.Name, pending.ProjectId, pending.Width), Is.EqualTo((DocTypes.Asset, "clip", "designer", "pending", "broadside", "set up your api key.", Project, (int?)1280)));
        Assert.That(Doc(Project).UpdatedAt, Is.EqualTo(T0.AddSeconds(5)), "the project page lists what changed");

        Send(new CardDesignedV1 { AssetId = card, ContentType = "video/mp4", Bytes = 375_436, DurationMs = 5_000, DesignedAt = T0.AddSeconds(20) }, "8d3e2f1b-4c5d-4e6f-9a0b-1c2d3e4f5a6b");
        var ready = Doc(card);
        Assert.That((ready.Status, ready.ContentType, ready.Bytes, ready.DurationSeconds, ready.ReadyAt), Is.EqualTo(("ready", "video/mp4", 375_436L, (int?)5, (DateTime?)T0.AddSeconds(20))));

        Send(new IntroChosenV1 { IntroAssetId = card, ChosenAt = T0.AddSeconds(30) }, Project);
        Assert.That(Doc(SynchroniserService.LegacyProductionId(Project)).IntroAssetId, Is.EqualTo(card), "chosen on the project (before productions) = on its legacy production");
        Send(new IntroDroppedV1 { DroppedAt = T0.AddSeconds(40) }, Project);
        Assert.That(Doc(SynchroniserService.LegacyProductionId(Project)).IntroAssetId, Is.Null);

        const string bad = "asset://clip/bad00000-4c5d-4e6f-9a0b-1c2d3e4f5a6b";
        Send(new CardRequestedV1 { TenantId = Tenant, ProjectId = Project, AssetId = bad, Look = "broadside", Title = "x", StorageKey = "k", RequestedAt = T0 }, "bad00000-4c5d-4e6f-9a0b-1c2d3e4f5a6b");
        Send(new CardDesignFailedV1 { AssetId = bad, Reason = "RENDER_FAILED: the engine exited 1.", FailedAt = T0.AddSeconds(9) }, "bad00000-4c5d-4e6f-9a0b-1c2d3e4f5a6b");
        Assert.That((Doc(bad).Status, Doc(bad).LastError), Is.EqualTo(("failed", (string?)"RENDER_FAILED: the engine exited 1.")));
        Assert.That(Messages<AssetChanged>().Count(m => m.AssetId == card), Is.EqualTo(2), "one push per card fact");
        // Waited for like every command (Synion.Docs#83, slice C): design-card's handling, ended by the card's end; the failed one estimated from the one before.
        Assert.That((Flat.Parse<HandlingFacts>(Doc(card).HandlingJson)!.Command, Flat.Parse<HandlingFacts>(Doc(card).HandlingJson)!.Status), Is.EqualTo(("design-card", Handlings.Completed)));
        Assert.That(Flat.Parse<HandlingFacts>(Doc(bad).HandlingJson)!.Status, Is.EqualTo(Handlings.Failed));
    }

    [Test]
    public void A_narration_take_is_one_pending_asset_per_scene_each_ready_with_its_measured_length_and_a_render_records_its_cut()
    {
        const string take = "9c00d219-73a3-4f7f-b5ea-9de7850062b8"; const string script = "6dcde0d6-039d-4b7e-8b81-fc284261c80d";
        const string voice0 = "asset://narration/08d2be84-715a-457d-9748-b25081e90c82"; const string voice1 = "asset://narration/18d2be84-715a-457d-9748-b25081e90c82";
        Send(new NarrationRequestedV1
        {
            TenantId = Tenant, ProjectId = Project, ScriptId = script, Voice = "warm", Language = "en", RequestedAt = T0,
            Scenes = [new PlannedScene { Index = 0, Text = "We open the site.", AssetId = voice0, StorageKey = $"{Tenant}/{Project}/narration/08d2be84-715a-457d-9748-b25081e90c82" }, new PlannedScene { Index = 1, Text = "Then we sign in.", AssetId = voice1, StorageKey = "k1" }]
        }, take);
        var facts0 = Flat.Parse<NarrationFacts>(Doc(voice0).NarrationJson)!;
        Assert.That((Doc(voice0).Status, facts0.NarrationId, facts0.ScriptId, facts0.SceneIndex, facts0.Voice, facts0.Characters, facts0.DurationMs), Is.EqualTo(("pending", take, script, 0, "warm", "We open the site.".Length, (int?)null)));
        Assert.That(_store.Docs.Values.Where(d => d.Kind == "narration").All(d => d.Characters is > 0), Is.True, "characters are flat on the document: the account's activity sums them");
        Send(new SceneNarratedV1 { SceneIndex = 1, AssetId = voice1, ContentType = "audio/wav", Bytes = 242_444, DurationMs = 5050, NarratedAt = T0.AddSeconds(20) }, take);
        Send(new SceneNarrationFailedV1 { SceneIndex = 0, AssetId = voice0, Reason = "PROVIDER_FAILED: HTTP 429.", FailedAt = T0.AddSeconds(21) }, take);
        Assert.That((Doc(voice1).Status, Doc(voice1).DurationSeconds, Flat.Parse<NarrationFacts>(Doc(voice1).NarrationJson)!.DurationMs), Is.EqualTo(("ready", (int?)5, (int?)5050)));
        Assert.That((Doc(voice0).Status, Doc(voice0).LastError), Is.EqualTo(("failed", (string?)"PROVIDER_FAILED: HTTP 429.")));
        Assert.That(Messages<AssetChanged>().Count(m => m.Kind == "narration" && m.NarrationId == take), Is.EqualTo(4), "two pending, one ready, one failed");

        const string render = "219e990c-bc8b-4d2c-b3f2-67e6be874f36"; const string renderAsset = "asset://render/" + render;
        Send(new RenderRequestedV1 { TenantId = Tenant, ProjectId = Project, AssetId = renderAsset, FootageAssetId = Capture, Preset = "clean", StorageKey = "k", RequestedAt = T0, ScriptId = script, NarrationId = take, Scenes = [new ScenePlan { Index = 0, InMs = 0, OutMs = 4000 }, new ScenePlan { Index = 1, InMs = 4000, OutMs = 9000 }] }, render);
        Assert.That(Doc(renderAsset).Status, Is.EqualTo("pending"), "RenderSubmittedV1 is not folded: submitted reads as pending, the job id is not the asset's fact");
        Send(new RenderCompletedV1 { AssetId = renderAsset, ContentType = "video/mp4", Bytes = 990_567, CompletedAt = T0.AddSeconds(40), DurationSeconds = 38 }, render);
        var r = Doc(renderAsset);
        Assert.That((r.Status, r.Kind, r.Source, r.SceneCount, r.ScriptId, r.NarrationId, r.DurationSeconds, r.FootageAssetId), Is.EqualTo(("ready", "render", "renderer", (int?)2, script, take, (int?)38, Capture)));
        Assert.That(r.ExpiresAt, Is.Null, "the newest ready render never expires on its own");

        // A NEWER render of the same project supersedes it: the old one is dated for the janitor, a day on.
        const string render2 = "319e990c-bc8b-4d2c-b3f2-67e6be874f36"; const string renderAsset2 = "asset://render/" + render2;
        Send(new RenderRequestedV1 { TenantId = Tenant, ProjectId = Project, AssetId = renderAsset2, FootageAssetId = Capture, Preset = "clean", StorageKey = "k2", RequestedAt = T0.AddMinutes(5) }, render2);
        Send(new RenderCompletedV1 { AssetId = renderAsset2, ContentType = "video/mp4", Bytes = 1_000_000, CompletedAt = T0.AddMinutes(6), DurationSeconds = 40 }, render2);
        Assert.That(Doc(renderAsset).ExpiresAt, Is.EqualTo(T0.AddMinutes(6).Add(SynchroniserService.SupersededRenderRetention)), "superseded: expires a day after the newer render completed");
        Assert.That(Doc(renderAsset2).ExpiresAt, Is.Null);
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "n", Purpose = "demo", StartedAt = T0 }, Project);
        Send(new ProjectArchivedV1 { ArchivedAt = T0.AddMinutes(7) }, Project);
        Assert.That(Doc(renderAsset).ExpiresAt, Is.EqualTo(T0.AddMinutes(6).Add(SynchroniserService.SupersededRenderRetention)), "the archive never pushes an expiry back");
        Assert.That(Doc(renderAsset2).ExpiresAt, Is.EqualTo(T0.AddMinutes(7).Add(SynchroniserService.ArchivedAssetRetention)));
        Assert.That(Messages<AssetChanged>().Count(m => m.AssetId == renderAsset && m.Event == nameof(RenderCompletedV1)), Is.EqualTo(2), "the superseded render is announced too (its expiry changed)");

        // The janitor removed the bytes: the document stays, purgedAt is set, the tenant hears of it.
        // The Composer recorded the purge on the PROJECT's stream (the janitor asked): the asset is named in the data, the tenant in the metadata.
        Send(new AssetPurgedV1 { AssetId = renderAsset, StorageKey = "k", Bytes = 990_567, Reason = "superseded", PurgedAt = T0.AddDays(1).AddMinutes(10) }, Project, tenant: Tenant);
        Assert.That((Doc(renderAsset).PurgedAt, Doc(renderAsset).Status), Is.EqualTo(((DateTime?)T0.AddDays(1).AddMinutes(10), "ready")));
        Assert.That(Messages<AssetChanged>().Last().Event, Is.EqualTo(nameof(AssetPurgedV1)));
    }

    // ── Scripts ───────────────────────────────────────────────────────────────

    [Test]
    public void A_script_is_drafted_with_word_budgets_and_a_revision_touches_one_scene()
    {
        const string script = "6dcde0d6-039d-4b7e-8b81-fc284261c80d";
        Send(new ScriptRequestedV1 { TenantId = Tenant, ProjectId = Project, CaptureId = Capture, Intent = "Show a newcomer the symbol page", Language = "en", Tone = "calm", RequestedAt = T0 }, script);
        Assert.That((Doc(script).DocType, Doc(script).Status), Is.EqualTo((DocTypes.Script, "pending")));
        Send(new ScriptDraftedV1 { Model = "gpt-4o-mini", DraftedAt = T0.AddSeconds(9), Scenes = [new Scene { Index = 1, Title = "Sign in", InMs = 4000, OutMs = 9000, Narration = "Then we sign in.", Role = "action", Module = "sign-in" }, new Scene { Index = 0, Title = "Open", InMs = 0, OutMs = 4000, Narration = "We open the site.", Caption = "We open synion.io.", EmphasisStep = 0, Role = "explanation", Module = "sign-in" }] }, script);
        var doc = Doc(script);
        var scenes = Flat.Parse<List<SceneEntry>>(doc.ScenesJson)!;
        Assert.That((doc.Status, doc.ReadyAt, scenes.Select(s => s.Index).ToArray(), scenes[0].WordBudget, scenes[1].WordBudget), Is.EqualTo(("ready", (DateTime?)T0.AddSeconds(9), new[] { 0, 1 }, 10, 12)), "5 s × 2.5 = 12.5 rounds to even, like the writer");
        Send(new SceneRevisedV1 { SceneIndex = 0, Narration = "This is the symbol page.", RevisedAt = T0.AddMinutes(1) }, script);
        scenes = Flat.Parse<List<SceneEntry>>(Doc(script).ScenesJson)!;
        Assert.That((scenes[0].Narration, scenes[0].Title, scenes[1].Narration), Is.EqualTo(("This is the symbol page.", "Open", "Then we sign in.")));
        Assert.That(Messages<ScriptChanged>().Select(m => m.Event), Is.EqualTo(new[] { nameof(ScriptRequestedV1), nameof(ScriptDraftedV1), nameof(SceneRevisedV1) }));
        // A DRAFTED script folds through its own path (2026-09-22): the caption and the module halves must survive it too, or a
        // walkthrough the studio's own writer produced would read as plain scenes while a submitted one reads as modules.
        Assert.That(scenes.Select(x => (x.Caption, x.Role, x.Module)), Is.EqualTo(new[] { ((string?)"We open synion.io.", (string?)"explanation", (string?)"sign-in"), (null, "action", "sign-in") }));
        Assert.That(SynchroniserService.WordBudget(0, 1000), Is.EqualTo(6), "never below six words");
    }

    [Test]
    public void A_submitted_script_is_ready_in_one_fold_with_its_word_budgets()
    {
        const string script = "7a1e5d2c-3b4f-4c6d-8e9f-0a1b2c3d4e5f";
        Send(new ScriptSubmittedV1 { TenantId = Tenant, ProjectId = Project, CaptureId = Capture, Intent = "Brought in with the video", Language = "it", Tone = "warm", SubmittedAt = T0,
            Scenes = [new Scene { Index = 1, Title = "Copy the key", InMs = 6000, OutMs = 14000, Narration = "Copy it into the SDK config." }, new Scene { Index = 0, Title = "Open settings", InMs = 0, OutMs = 6000, Narration = "Open settings and create a key.", EmphasisStep = 2, EmphasisSteps = [2, 4, 5] }] }, script);
        var doc = Doc(script);
        var scenes = Flat.Parse<List<SceneEntry>>(doc.ScenesJson)!;
        Assert.That((doc.DocType, doc.Status, doc.ReadyAt, doc.CaptureId, doc.Language, doc.Tone, doc.Intent), Is.EqualTo((DocTypes.Script, "ready", (DateTime?)T0, Capture, "it", "warm", "Brought in with the video")), "no pending step: the agent handed it over finished");
        Assert.That((scenes.Select(s => s.Index).ToArray(), scenes[0].WordBudget, scenes[1].WordBudget, scenes[0].EmphasisStep), Is.EqualTo((new[] { 0, 1 }, 15, 20, (int?)2)), "ordered by index, budgets as for a drafted script");
        Assert.That((scenes[0].EmphasisSteps, scenes[1].EmphasisSteps), Is.EqualTo((new List<int> { 2, 4, 5 }, (List<int>?)null)), "a scene that marks several steps says them all (2026-09-18); one that marks none or one says nothing new");
        Assert.That(Messages<ScriptChanged>().Select(m => m.Event), Is.EqualTo(new[] { nameof(ScriptSubmittedV1) }));
    }

    [Test]
    public void A_render_brought_in_as_is_makes_its_production_rendered_when_the_bytes_land_and_retires_the_earlier_cut()
    {
        const string render = "asset://render/c1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5f";
        const string earlier = "asset://render/d1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c60";
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Acme Cloud", Purpose = "other", StartedAt = T0 }, Project);
        Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "Made elsewhere", Purpose = "tutorial", StartedAt = T0.AddMinutes(1) }, Production);
        Send(new RenderRequestedV1 { TenantId = Tenant, ProjectId = Project, ProductionId = Production, AssetId = earlier, FootageAssetId = Capture, Preset = "clean", StorageKey = "k/earlier", RequestedAt = T0.AddMinutes(2) }, "11111111-0000-4000-8000-000000000001");
        Send(new RenderCompletedV1 { AssetId = earlier, ContentType = "video/mp4", Bytes = 10, CompletedAt = T0.AddMinutes(3), DurationSeconds = 30 }, "11111111-0000-4000-8000-000000000001");

        Send(new UploadRequestedV1 { AssetId = render, Kind = "render", ContentType = "video/mp4", Bytes = 8192, StorageKey = Tenant + "/" + Project + "/render/c1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5f", UploadUrl = "https://store.test/put", UploadUrlExpiresAt = T0.AddMinutes(20), RequestedAt = T0.AddMinutes(5), ProductionId = Production }, Project);
        var pending = Doc(render);
        Assert.That((pending.Kind, pending.Source, pending.Status, pending.ProductionId, pending.ProjectId), Is.EqualTo(("render", "upload", "pending", Production, Project)), "a render of the production, brought in: source says so");
        Send(new PresetChosenV1 { Preset = "warm", ChosenAt = T0.AddMinutes(5).AddSeconds(30) }, Production);
        Assert.That(Doc(Production).RendersStale, Is.True, "the composition moved under the earlier cut");

        Send(new AssetUploadedV1 { AssetId = render, ContentType = "video/mp4", Bytes = 8192, ReadyAt = T0.AddMinutes(6) }, Project);
        var ready = Doc(render);
        Assert.That((ready.Status, ready.ReadyAt, ready.DurationSeconds, ready.CaptionsBytes, ready.UploadUrl), Is.EqualTo(("ready", (DateTime?)T0.AddMinutes(6), (int?)null, (long?)null, (string?)null)), "ready; an event carrying no measurement (one from before 2026-09-18, or a header the prober could not read) leaves the length unknown, and no captions were written");
        Assert.That((Doc(Production).Status, Doc(Production).RendersStale, Doc(Production).UpdatedAt), Is.EqualTo(("rendered", false, (DateTime?)T0.AddMinutes(6))), "the production reads rendered and fresh exactly as after a Renderer's cut");
        Assert.That(Doc(earlier).ExpiresAt, Is.EqualTo(T0.AddMinutes(6).Add(SynchroniserService.SupersededRenderRetention)), "the earlier cut of the same production is retired");
        Assert.That(Messages<ProductionChanged>().Last().Event, Is.EqualTo(nameof(AssetUploadedV1)), "the page hears which fact did it");

        // An ordinary upload (a capture) never touches the production.
        Send(new UploadRequestedV1 { AssetId = Capture, Kind = "capture", ContentType = "video/mp4", Bytes = 1, StorageKey = "k/c", UploadUrl = "u", UploadUrlExpiresAt = T0.AddHours(1), RequestedAt = T0.AddMinutes(7) }, Project);
        Assert.That(Doc(Capture).ProductionId, Is.Null);
    }

    /// <summary>
    /// What an asset is to the people who use it (describe-asset, 2026-09-18) lands on the asset document whole, whichever
    /// component made the asset; tags are a real array so the store can be asked for them by term.
    /// </summary>
    [Test]
    public void A_description_replaces_the_assets_name_tags_language_audience_and_key_whole()
    {
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Acme Cloud", Purpose = "other", StartedAt = T0 }, Project);
        Send(new UploadRequestedV1 { AssetId = Capture, Kind = "capture", ContentType = "video/mp4", Bytes = 1, StorageKey = "k/c", UploadUrl = "u", UploadUrlExpiresAt = T0.AddHours(1), RequestedAt = T0.AddMinutes(1) }, Project);
        Send(new AssetDescribedV1 { AssetId = Capture.ToUpperInvariant(), Name = "The checkout, step two", Tags = ["checkout", "pricing"], Language = "it", Audience = "enterprise", Key = "checkout-step-2", DescribedAt = T0.AddMinutes(2) }, Project);
        var doc = Doc(Capture);
        Assert.That((doc.Name, doc.Language, doc.Audience, doc.ModuleKey, doc.Applies), Is.EqualTo(("The checkout, step two", "it", "enterprise", "checkout-step-2", T0.AddMinutes(2))));
        Assert.That(doc.Tags, Is.EqualTo(new[] { "checkout", "pricing" }));
        Assert.That(Messages<ProjectChanged>().Last().AssetId, Is.EqualTo(Capture), "the project page hears it");

        Send(new AssetDescribedV1 { AssetId = Capture, Name = "The checkout, step two", Tags = [], Language = null, Audience = "enterprise", Key = null, DescribedAt = T0.AddMinutes(3) }, Project);
        doc = Doc(Capture);
        Assert.That((doc.Tags, doc.Language, doc.ModuleKey, doc.Name), Is.EqualTo(((string[]?)null, (string?)null, (string?)null, "The checkout, step two")), "replaced whole: what the event does not carry is gone");

        Send(new AssetDescribedV1 { AssetId = "asset://render/99999999-9999-4999-8999-999999999999", Name = "Never seen", DescribedAt = T0.AddMinutes(4) }, Project);
        Assert.That(_store.TryGet("asset://render/99999999-9999-4999-8999-999999999999", Tenant, out _), Is.False, "a description of an asset the store has not seen is dropped, not conjured");

        // V2 (2026-10-16, Sudio.Docs#118): the person's words too, replaced whole like the rest; a later V1 carries none.
        Send(new AssetDescribedV2 { AssetId = Capture, Name = "Checkout", Description = "The new checkout flow, recorded on staging.", Tags = ["checkout"], DescribedAt = T0.AddMinutes(5) }, Project);
        doc = Doc(Capture);
        Assert.That((doc.Name, doc.Description, doc.Tags), Is.EqualTo(("Checkout", "The new checkout flow, recorded on staging.", new[] { "checkout" })));
        Send(new AssetDescribedV1 { AssetId = Capture, Name = "Checkout", DescribedAt = T0.AddMinutes(6) }, Project);
        Assert.That(Doc(Capture).Description, Is.Null, "replaced whole: a V1 has no description");
    }

    /// <summary>
    /// A subtitle track attached to a brought-in render (attach-captions, 2026-09-18) is an asset of its own, made FROM the
    /// render like a transcript is, and when its bytes land the RENDER reads captioned — the same field a scripted cut's
    /// track sets — so every reader of captions, from captionsUrl to the words pass, needs nothing new.
    /// </summary>
    [Test]
    public void A_track_attached_to_a_brought_in_render_puts_the_captions_on_the_render_when_its_bytes_land()
    {
        const string render = "asset://render/c1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5f";
        const string track = "asset://captions/f1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c62";
        const string key = Tenant + "/" + Project + "/render/c1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5f";
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Acme Cloud", Purpose = "other", StartedAt = T0 }, Project);
        Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "Made elsewhere", Purpose = "tutorial", StartedAt = T0.AddMinutes(1) }, Production);
        Send(new UploadRequestedV1 { AssetId = render, Kind = "render", ContentType = "video/mp4", Bytes = 8192, StorageKey = key, UploadUrl = "u", UploadUrlExpiresAt = T0.AddMinutes(20), RequestedAt = T0.AddMinutes(2), ProductionId = Production }, Project);
        Send(new AssetUploadedV1 { AssetId = render, ContentType = "video/mp4", Bytes = 8192, ReadyAt = T0.AddMinutes(3) }, Project);
        Assert.That(Doc(render).CaptionsBytes, Is.Null, "brought in without words");

        Send(new UploadRequestedV1 { AssetId = track, Kind = "captions", ContentType = "application/x-subrip", Bytes = 154, StorageKey = key + ".srt", UploadUrl = "u2", UploadUrlExpiresAt = T0.AddMinutes(30), RequestedAt = T0.AddMinutes(4), ForAssetId = render.ToUpperInvariant() }, Project);
        var declared = Doc(track);
        Assert.That((declared.Kind, declared.Source, declared.Status, declared.SourceAssetId, declared.StorageKey, declared.ProductionId), Is.EqualTo(("captions", "upload", "pending", render, key + ".srt", (string?)null)), "made FROM the render, under its own .srt key; not a render of anything");
        Assert.That(Doc(render).CaptionsBytes, Is.Null, "declared is not landed");

        Send(new AssetUploadedV1 { AssetId = track, ContentType = "application/x-subrip", Bytes = 154, ReadyAt = T0.AddMinutes(5) }, Project);
        Assert.That((Doc(track).Status, Doc(track).DurationSeconds), Is.EqualTo(("ready", (int?)null)), "a text file, unmeasured");
        Assert.That((Doc(render).CaptionsBytes, Doc(render).Applies), Is.EqualTo(((long?)154, T0.AddMinutes(5))), "the render now has a track, as if the Renderer had written it");
        Assert.That((Doc(Production).Status, Doc(Production).RendersStale), Is.EqualTo(("rendered", false)), "the production is untouched by it");
        Assert.That(Messages<ProductionChanged>().Last().AssetId, Is.EqualTo(render), "the production page hears the render changed");

        // The render's purge dates the track for the janitor if the Api ever missed it as Derived (the transcript backstop).
        Send(new AssetPurgedV1 { AssetId = render, StorageKey = key, Bytes = 8192, PurgedAt = T0.AddDays(40) }, Project);
        Assert.That(Doc(track).ExpiresAt, Is.EqualTo(T0.AddDays(40)));
    }


    [Test]
    public void A_failed_walkthrough_keeps_the_steps_that_ran_and_their_frames()
    {
        const string capture = "asset://capture/5ba1c0de-1111-4222-8333-444444444444";
        const string frame = "asset://image/aaaabbbb-1111-4222-8333-444444444444";
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Remundo", Purpose = "other", StartedAt = T0 }, Project);
        Send(new WalkthroughRequestedV1
        {
            TenantId = Tenant, ProjectId = Project, AssetId = capture, StartUrl = "https://dev.example.test/expenses", Width = 1280, Height = 720, StorageKey = "k", RequestedAt = T0,
            Steps = [new WalkthroughStep { Index = 0, Kind = "navigate", Url = "https://dev.example.test/expenses" },
                     new WalkthroughStep { Index = 1, Kind = "upload", Text = "Upload Receipt", FileAssetId = "asset://file/e1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c60" },
                     new WalkthroughStep { Index = 2, Kind = "click", Text = "+ Add Item" }]
        }, "5ba1c0de-1111-4222-8333-444444444444");

        Send(new WalkthroughFailedV1
        {
            AssetId = capture, Reason = "TARGET_NOT_FOUND: no visible element with that text.", FailedStep = 2, FailedAt = T0.AddMinutes(1),
            Marks = [new StepMark { Index = 0, Kind = "navigate", AtMs = 0, PageTitle = "Remundo", PageUrl = "https://dev.example.test/expenses", FrameAssetId = frame, FrameBytes = 51_000 },
                     new StepMark { Index = 1, Kind = "upload", AtMs = 4_300, Box = new StepBox { X = 10, Y = 20, Width = 100, Height = 30 } }]
        }, "5ba1c0de-1111-4222-8333-444444444444");

        var doc = Doc(capture);
        Assert.That((doc.Status, doc.LastError), Is.EqualTo(("failed", "STEP_2: TARGET_NOT_FOUND: no visible element with that text.")));
        var steps = Flat.Parse<List<StepEntry>>(doc.StepsJson)!;
        Assert.That((steps[0].AtMs, steps[0].PageTitle, steps[0].FrameAssetId), Is.EqualTo(((int?)0, "Remundo", frame)), "the page each step left behind, on a failure too");
        Assert.That((steps[1].AtMs, steps[1].Box!.Width, steps[1].FileAssetId), Is.EqualTo(((int?)4_300, 100, "asset://file/e1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c60")));
        Assert.That(steps[2].AtMs, Is.Null, "the step that failed never landed");

        var image = Doc(frame);
        Assert.That((image.Kind, image.Source, image.Status, image.Bytes, image.ProjectId), Is.EqualTo(("image", "capturer", "ready", 51_000L, Project)),
            "the frame's bytes were always in storage; now the fact that names them is too");
    }

    // ── Sessions ──────────────────────────────────────────────────────────────

    [Test]
    public void A_held_session_keeps_its_room_link_only_while_the_room_is_open()
    {
        const string session = "5e5e5e5e-1111-4222-8333-444444444444";
        Send(new SessionRequestedV1 { TenantId = Tenant, ProjectId = Project, Origin = "https://app.remundo.io", RequestedAt = T0, RoomExpiresAt = T0.AddMinutes(15), RoomUrl = "wss://synion.io/rooms/x/token" }, session);
        Assert.That((Doc(session).DocType, Doc(session).Status, Doc(session).RoomUrl), Is.EqualTo((DocTypes.Session, "pending", "wss://synion.io/rooms/x/token")));
        Send(new SessionHandedOverV1 { StorageKey = $"{Tenant}/sessions/{session}.bin", Bytes = 812, HandedOverAt = T0.AddMinutes(2), ExpiresAt = T0.AddHours(12) }, session);
        var doc = Doc(session);
        Assert.That((doc.Status, doc.RoomUrl, doc.ReadyAt, doc.ExpiresAt), Is.EqualTo(("ready", (string?)null, (DateTime?)T0.AddMinutes(2), (DateTime?)T0.AddHours(12))));
        Send(new SessionDroppedV1 { DroppedAt = T0.AddHours(1) }, session);
        Assert.That(Doc(session).Status, Is.EqualTo("dropped"));
        var last = (SessionChanged)_hub.TenantMessages.Last().Message;
        Assert.That((last.SessionId, last.Status, last.Event), Is.EqualTo((session, "dropped", nameof(SessionDroppedV1))));
        Assert.That(Messages<SessionChanged>().Any(m => m.GetType().GetProperty("StorageKey") is not null), Is.False, "where the encrypted session lives is nobody's business");
    }

    [Test]
    public void A_session_the_site_signed_out_reads_expired_with_the_moment_it_was_found()
    {
        const string session = "5e5e5e5e-1111-4222-8333-555555555555";
        Send(new SessionRequestedV1 { TenantId = Tenant, ProjectId = Project, Origin = "https://app.remundo.io", RequestedAt = T0, RoomExpiresAt = T0.AddMinutes(15) }, session);
        Send(new SessionHandedOverV1 { StorageKey = $"{Tenant}/sessions/{session}.bin", Bytes = 812, HandedOverAt = T0.AddMinutes(2), ExpiresAt = T0.AddHours(12) }, session);
        Send(new SessionSignedOutV1 { SignedOutAt = T0.AddHours(1), PageUrl = "https://app.remundo.io/login" }, session);
        var doc = Doc(session);
        Assert.That((doc.Status, doc.SignedOutAt, doc.ReadyAt), Is.EqualTo(("expired", (DateTime?)T0.AddHours(1), (DateTime?)T0.AddMinutes(2))));
        var last = (SessionChanged)_hub.TenantMessages.Last().Message;
        Assert.That((last.SessionId, last.Status, last.Event), Is.EqualTo((session, "expired", nameof(SessionSignedOutV1))), "the page and the console hear it at once");
    }

    // ── UserProfile ───────────────────────────────────────────────────────────

    [Test]
    public void An_account_is_its_own_tenant_and_a_key_comes_and_goes()
    {
        Send(new IndividualOnboardedV1 { Email = "owner@example.com", License = "Beta", LicenseExpiration = T0.AddYears(1), BillingStart = T0, Features = ["Walkthrough recording", "API access (BEST)"] }, Tenant, tenant: null);
        var doc = Doc(Tenant);
        Assert.That((doc.DocType, doc.Id, doc.LicenseName, doc.Email, doc.Hash), Is.EqualTo((DocTypes.UserProfile, Tenant, "Beta", "owner@example.com", (string?)null)));
        Assert.That(Flat.Parse<List<string>>(doc.FeaturesJson), Is.EqualTo(new[] { "Walkthrough recording", "API access (BEST)" }));
        Send(new ApiKeyGeneratedV1 { Hash = new string('a', 64), Label = "Claude Desktop on Riccardo's laptop", GeneratedAt = T0.AddMinutes(1) }, Tenant);
        Assert.That((Doc(Tenant).Hash, Doc(Tenant).ApiKeyLabel, Doc(Tenant).ApiKeyGeneratedAt), Is.EqualTo(((string?)new string('a', 64), "Claude Desktop on Riccardo's laptop", (DateTime?)T0.AddMinutes(1))));
        Send(new ApiKeyRevokedV1 { RevokedAt = T0.AddMinutes(2) }, Tenant);
        Assert.That((Doc(Tenant).Hash, Doc(Tenant).ApiKeyLabel, Doc(Tenant).ApiKeyGeneratedAt), Is.EqualTo(((string?)null, "", (DateTime?)null)));
        Assert.That(_hub.TenantMessages.Select(m => m.TenantId).Distinct().Single(), Is.EqualTo(Tenant), "the stream key names the group when the command carried no tenant metadata");
        Assert.That(Messages<TenantProfileChanged>().Count(), Is.EqualTo(3));
        Assert.That(Messages<TenantProfileChanged>().Any(m => m.GetType().GetProperty("Hash") is not null), Is.False);
    }

    [Test]
    public void The_account_keeps_its_youtube_channel_and_its_publishing_defaults_and_the_tenant_hears_each_change()
    {
        Send(new IndividualOnboardedV1 { Email = "x@y.z", License = "Beta", LicenseExpiration = T0.AddYears(1), BillingStart = T0, Features = [] }, Tenant, tenant: Tenant);
        Send(new YouTubeConnectedV1 { ChannelId = "UCa1b2c3d4e5f6g7h8i9j0k1", ChannelTitle = "Synion Studio", TokenCiphertext = "AAAAbase64ciphertext", Scope = "upload readonly", ConnectedAt = T0.AddMinutes(1) }, Tenant);
        var doc = Doc(Tenant);
        Assert.That((doc.YouTubeChannelId, doc.YouTubeChannelTitle, doc.YouTubeConnectedAt, doc.YouTubeTokenCiphertext, doc.Applies), Is.EqualTo(("UCa1b2c3d4e5f6g7h8i9j0k1", "Synion Studio", (DateTime?)T0.AddMinutes(1), "AAAAbase64ciphertext", T0.AddMinutes(1))));
        Assert.That((doc.YouTubePrivacy, doc.YouTubeCategoryId), Is.EqualTo(((string?)null, (string?)null)), "no defaults until set: the Api answers the platform defaults");
        Send(new YouTubeDefaultsSetV1 { Privacy = "unlisted", CategoryId = "27", SetAt = T0.AddMinutes(2) }, Tenant);
        Assert.That((Doc(Tenant).YouTubePrivacy, Doc(Tenant).YouTubeCategoryId), Is.EqualTo(("unlisted", "27")));
        Send(new YouTubeDisconnectedV1 { DisconnectedAt = T0.AddMinutes(3) }, Tenant);
        Assert.That((Doc(Tenant).YouTubeChannelId, Doc(Tenant).YouTubeTokenCiphertext, Doc(Tenant).YouTubePrivacy), Is.EqualTo(((string?)null, (string?)null, "unlisted")), "a disconnect drops the channel and the token; the defaults are the account's");
        Assert.That(Messages<TenantProfileChanged>().Select(m => m.Event), Is.EqualTo(new[] { nameof(IndividualOnboardedV1), nameof(YouTubeConnectedV1), nameof(YouTubeDefaultsSetV1), nameof(YouTubeDisconnectedV1) }));
        Assert.That(Messages<TenantProfileChanged>().Any(m => m.GetType().GetProperty("YouTubeTokenCiphertext") is not null), Is.False, "never a secret on the wire");
    }

    // 2026-09-22: the credential's state comes from the voice's own facts, folded onto the account.
    [Test]
    public void A_key_level_failure_with_the_accounts_own_key_becomes_the_credentials_state_and_a_success_clears_it()
    {
        Send(new IndividualOnboardedV1 { Email = "x@y.z", License = "Beta", LicenseExpiration = T0.AddYears(1), BillingStart = T0, Features = [] }, Tenant, tenant: Tenant);
        Send(new ModelProviderKeySetV1 { Provider = "elevenlabs", KeyCiphertext = "AAAAelevencipher", KeyHint = "GEOR", SetAt = T0.AddMinutes(1) }, Tenant);
        const string take = "9c00d219-73a3-4f7f-b5ea-9de7850062b9";
        const string v0 = "asset://narration/08d2be84-715a-457d-9748-b25081e90c92"; const string v1 = "asset://narration/18d2be84-715a-457d-9748-b25081e90c92"; const string v2 = "asset://narration/28d2be84-715a-457d-9748-b25081e90c92";
        Send(new NarrationRequestedV1 { TenantId = Tenant, ProjectId = Project, ScriptId = "6dcde0d6-039d-4b7e-8b81-fc284261c80e", Voice = "natural", Language = "en", RequestedAt = T0.AddMinutes(2),
            Scenes = [new PlannedScene { Index = 0, Text = "One.", AssetId = v0, StorageKey = "k0" }, new PlannedScene { Index = 1, Text = "Two.", AssetId = v1, StorageKey = "k1" }, new PlannedScene { Index = 2, Text = "Three.", AssetId = v2, StorageKey = "k2" }] }, take);
        Dictionary<string, ModelProviderKeyEntry> Keys() => Flat.Parse<Dictionary<string, ModelProviderKeyEntry>>(Doc(Tenant).ModelProviderKeysJson)!;
        Assert.That((Keys()["elevenlabs"].LastFailure, Keys()["elevenlabs"].LastOkAt), Is.EqualTo(((string?)null, (DateTime?)null)), "a key never used has no state yet");

        // The platform's key refused: not this account's credential.
        Send(new SceneNarrationFailedV1 { SceneIndex = 0, AssetId = v0, Reason = "PROVIDER_KEY_INVALID: refused.", FailedAt = T0.AddMinutes(3), Provider = "elevenlabs", OwnKey = false }, take);
        Assert.That(Keys()["elevenlabs"].LastFailure, Is.Null, "the platform's key's outcome is not written on the account");
        // A scene-level code with the account's key: says nothing about the key.
        Send(new SceneNarrationFailedV1 { SceneIndex = 1, AssetId = v1, Reason = "PROVIDER_RATE_LIMITED: slow down.", FailedAt = T0.AddMinutes(4), Provider = "elevenlabs", OwnKey = true }, take);
        Assert.That(Keys()["elevenlabs"].LastFailure, Is.Null, "a rate limit is the scene's bad luck");
        // The quota, with the account's own key: the credential's state.
        Send(new SceneNarrationFailedV1 { SceneIndex = 2, AssetId = v2, Reason = "PROVIDER_QUOTA_EXCEEDED: the ElevenLabs account's character quota is used up.", FailedAt = T0.AddMinutes(5), Provider = "elevenlabs", OwnKey = true }, take);
        Assert.That((Keys()["elevenlabs"].LastFailure, Keys()["elevenlabs"].LastFailureAt, Keys()["elevenlabs"].Ciphertext), Is.EqualTo(((string?)"PROVIDER_QUOTA_EXCEEDED", (DateTime?)T0.AddMinutes(5), "AAAAelevencipher")), "the code, when, and the key itself untouched");
        Assert.That(Flat.Parse<NarrationFacts>(Doc(v2).NarrationJson)!.Provider, Is.EqualTo("elevenlabs"), "the asset says who spoke");
        Assert.That(Messages<TenantProfileChanged>().Last().Event, Is.EqualTo(nameof(SceneNarrationFailedV1)), "the account page hears its credential's state change");

        // The next success with the account's key clears it.
        const string take2 = "9c00d219-73a3-4f7f-b5ea-9de7850062ba"; const string w0 = "asset://narration/38d2be84-715a-457d-9748-b25081e90c92";
        Send(new NarrationRequestedV1 { TenantId = Tenant, ProjectId = Project, ScriptId = "6dcde0d6-039d-4b7e-8b81-fc284261c80e", Voice = "natural", Language = "en", RequestedAt = T0.AddMinutes(6), Scenes = [new PlannedScene { Index = 0, Text = "One.", AssetId = w0, StorageKey = "w0" }] }, take2);
        Send(new SceneNarratedV1 { SceneIndex = 0, AssetId = w0, ContentType = "audio/wav", Bytes = 1000, DurationMs = 900, NarratedAt = T0.AddMinutes(7), Provider = "elevenlabs", OwnKey = true }, take2);
        Assert.That((Keys()["elevenlabs"].LastFailure, Keys()["elevenlabs"].LastFailureAt, Keys()["elevenlabs"].LastOkAt), Is.EqualTo(((string?)null, (DateTime?)null, (DateTime?)T0.AddMinutes(7))));
        Assert.That(Flat.Parse<NarrationFacts>(Doc(w0).NarrationJson)!.Provider, Is.EqualTo("elevenlabs"));

        // A key cleared since is left alone; a provider with no key entry too.
        Send(new ModelProviderKeyClearedV1 { Provider = "elevenlabs", ClearedAt = T0.AddMinutes(8) }, Tenant);
        Send(new SceneNarrationFailedV1 { SceneIndex = 0, AssetId = w0, Reason = "PROVIDER_KEY_INVALID: refused.", FailedAt = T0.AddMinutes(9), Provider = "elevenlabs", OwnKey = true }, take2);
        Assert.That(Doc(Tenant).ModelProviderKeysJson, Is.Null, "nothing is written for a key that is gone");
        Assert.That(_hub.TenantMessages.Any(m => System.Text.Json.JsonSerializer.Serialize(m.Message).Contains("cipher")), Is.False, "never a secret on the wire");
    }

    // 2026-09-22, slice C: the speech's identity on every scene; a copied scene is ready at once and billed nothing.
    [Test]
    public void A_scene_copied_from_speech_the_project_already_holds_is_ready_at_once_billed_nothing_and_says_where_it_came_from()
    {
        const string take = "9c00d219-73a3-4f7f-b5ea-9de7850062d0"; const string v0 = "asset://narration/58d2be84-715a-457d-9748-b25081e90c92"; const string v1 = "asset://narration/68d2be84-715a-457d-9748-b25081e90c92";
        Send(new NarrationRequestedV1 { TenantId = Tenant, ProjectId = Project, ScriptId = "6dcde0d6-039d-4b7e-8b81-fc284261c80e", Voice = "neutral", Language = "en", RequestedAt = T0,
            Scenes = [new PlannedScene { Index = 0, Text = "Welcome to the expenses page.", AssetId = v0, StorageKey = "k0", AudioHash = "h0" }, new PlannedScene { Index = 1, Text = "Click Add expense.", AssetId = v1, StorageKey = "k1", AudioHash = "h1" }] }, take);
        Assert.That((Doc(v0).AudioHash, Doc(v0).CharactersBilled, Flat.Parse<NarrationFacts>(Doc(v0).NarrationJson)!.AudioHash), Is.EqualTo(((string?)"h0", (int?)"Welcome to the expenses page.".Length, (string?)"h0")), "the identity is flat (the edge searches it) and in the facts; until the scene lands every character stands to be billed");

        Send(new SceneNarrationReusedV1 { SceneIndex = 0, AssetId = v0, SourceAssetId = "asset://narration/aaaa1111-0000-4000-8000-000000000001", ContentType = "audio/wav", Bytes = 90_000, DurationMs = 2100, ReusedAt = T0.AddSeconds(2) }, take);
        var copied = Doc(v0); var facts = Flat.Parse<NarrationFacts>(copied.NarrationJson)!;
        Assert.That((copied.Status, copied.Bytes, copied.DurationSeconds, copied.ReadyAt, copied.CharactersBilled, copied.Characters), Is.EqualTo(("ready", 90_000L, (int?)2, (DateTime?)T0.AddSeconds(2), (int?)0, (int?)"Welcome to the expenses page.".Length)), "ready with the source's bytes and length; the characters are still the scene's, but none were billed");
        Assert.That((facts.ReusedFrom, facts.CharactersBilled, facts.DurationMs, facts.AudioHash), Is.EqualTo(((string?)"asset://narration/aaaa1111-0000-4000-8000-000000000001", (int?)0, (int?)2100, (string?)"h0")));
        Assert.That(Messages<AssetChanged>().Last(m => m.AssetId == v0).Event, Is.EqualTo(nameof(SceneNarrationReusedV1)), "the page hears it land");

        Send(new SceneNarratedV1 { SceneIndex = 1, AssetId = v1, ContentType = "audio/wav", Bytes = 60_000, DurationMs = 1500, NarratedAt = T0.AddSeconds(9), Provider = "openai" }, take);
        Assert.That((Doc(v1).Status, Doc(v1).CharactersBilled, Flat.Parse<NarrationFacts>(Doc(v1).NarrationJson)!.ReusedFrom), Is.EqualTo(("ready", (int?)"Click Add expense.".Length, (string?)null)), "a scene the voice was asked for is billed whole");
        // Should a copied scene ever be voiced afterwards, the purchase stands: billed whole, the copy provenance gone.
        Send(new SceneNarratedV1 { SceneIndex = 0, AssetId = v0, ContentType = "audio/wav", Bytes = 70_000, DurationMs = 2000, NarratedAt = T0.AddSeconds(12), Provider = "openai" }, take);
        Assert.That((Doc(v0).CharactersBilled, Flat.Parse<NarrationFacts>(Doc(v0).NarrationJson)!.ReusedFrom), Is.EqualTo(((int?)"Welcome to the expenses page.".Length, (string?)null)));
    }

    // Synion.Docs#10 (2026-10-07): every scene of a take showed the TAKE's voice and profile, so a scene voiced by the account's default
    // or by its own profile said the wrong voice and the wrong provider. The scene's own, as the Generator resolves it.
    [Test]
    public void A_narration_scene_says_the_voice_and_profile_it_spoke_with_and_a_copy_says_who_spoke_it()
    {
        const string take = "9c00d219-73a3-4f7f-b5ea-9de7850062e0";
        const string own = "asset://narration/78d2be84-715a-457d-9748-b25081e90c92", plain = "asset://narration/88d2be84-715a-457d-9748-b25081e90c92";
        var speed = new ProviderVoice { Provider = "openai", VoiceId = "alloy", ModelId = "gpt-4o-mini-tts", ProfileKey = "speed" };
        Send(new NarrationRequestedV1 { TenantId = Tenant, ProjectId = Project, ScriptId = "6dcde0d6-039d-4b7e-8b81-fc284261c80e", Voice = "neutral", Language = "en", RequestedAt = T0,
            Scenes = [new PlannedScene { Index = 0, Text = "One.", AssetId = own, StorageKey = "k0", Voice = "warm", Profile = speed },
                      new PlannedScene { Index = 1, Text = "Two.", AssetId = plain, StorageKey = "k1" }] }, take);
        NarrationFacts Facts(string id) => Flat.Parse<NarrationFacts>(Doc(id).NarrationJson)!;
        Assert.That((Facts(own).Voice, Facts(own).Provider, Facts(own).Profile, Facts(own).VoiceId, Facts(own).Model),
            Is.EqualTo(((string?)"warm", (string?)"openai", (string?)"speed", (string?)"alloy", (string?)"gpt-4o-mini-tts")), "the scene's own");
        Assert.That((Facts(plain).Voice, Facts(plain).Provider, Facts(plain).Profile), Is.EqualTo(((string?)"neutral", (string?)null, (string?)null)), "no say of its own: the take's");

        // A copy names who spoke the source, when the source is in this index.
        const string source = "asset://narration/a8d2be84-715a-457d-9748-b25081e90c92", earlier = "9c00d219-73a3-4f7f-b5ea-9de7850062e1";
        Send(new NarrationRequestedV1 { TenantId = Tenant, ProjectId = Project, ScriptId = "6dcde0d6-039d-4b7e-8b81-fc284261c80e", Voice = "neutral", Language = "en", RequestedAt = T0,
            Scenes = [new PlannedScene { Index = 0, Text = "Two.", AssetId = source, StorageKey = "ks" }] }, earlier);
        Send(new SceneNarratedV1 { SceneIndex = 0, AssetId = source, ContentType = "audio/wav", Bytes = 10, DurationMs = 900, NarratedAt = T0.AddSeconds(5), Provider = "openai" }, earlier);
        Send(new SceneNarrationReusedV1 { SceneIndex = 1, AssetId = plain, SourceAssetId = source, ContentType = "audio/wav", Bytes = 10, DurationMs = 900, ReusedAt = T0.AddSeconds(6) }, take);
        Assert.That(Facts(plain).Provider, Is.EqualTo("openai"), "the copy says who spoke it");
        // Flat too, for the activity's split by provider (2026-10-07, Synion.Docs#11): the speech made and the copy alike.
        Assert.That((Doc(source).SpeechProvider, Doc(plain).SpeechProvider), Is.EqualTo(((string?)"openai", (string?)"openai")));
        Assert.That(Doc(own).SpeechProvider, Is.Null, "a scene still pending says nothing yet");
    }

    // 2026-09-22: the voice hierarchy on the documents — the scene's say, the production's, the account's default — each folded where it lives.
    [Test]
    public void The_voice_hierarchy_is_folded_where_each_level_lives_scene_production_and_account()
    {
        // The account's default, and how a removed profile takes the default with it.
        Send(new IndividualOnboardedV1 { Email = "x@y.z", License = "Beta", LicenseExpiration = T0.AddYears(1), BillingStart = T0, Features = [] }, Tenant, tenant: Tenant);
        Send(new VoiceProfileSetV1 { Key = "george-uk", Name = "George", Provider = "elevenlabs", VoiceId = "JBFq", SetAt = T0.AddMinutes(1) }, Tenant);
        Send(new DefaultVoiceSetV1 { Profile = "george-uk", SetAt = T0.AddMinutes(2) }, Tenant);
        Assert.That((Doc(Tenant).DefaultVoiceProfile, Doc(Tenant).DefaultVoice), Is.EqualTo(((string?)"george-uk", (string?)null)));
        Send(new DefaultVoiceSetV1 { Voice = "warm", SetAt = T0.AddMinutes(3) }, Tenant);
        Assert.That((Doc(Tenant).DefaultVoiceProfile, Doc(Tenant).DefaultVoice), Is.EqualTo(((string?)null, (string?)"warm")), "the whole decision each time");
        Send(new DefaultVoiceSetV1 { Profile = "george-uk", SetAt = T0.AddMinutes(4) }, Tenant);
        Send(new VoiceProfileRemovedV1 { Key = "george-uk", RemovedAt = T0.AddMinutes(5) }, Tenant);
        Assert.That(Doc(Tenant).DefaultVoiceProfile, Is.Null, "a removed profile goes with the default that named it");

        // The account's default project (2026-10-15, Sudio.Docs#66): set, then cleared; the account page and the guided start read it.
        Send(new DefaultProjectSetV1 { ProjectId = Project, SetAt = T0.AddMinutes(6) }, Tenant);
        Assert.That(Doc(Tenant).DefaultProjectId, Is.EqualTo(Project));
        Send(new DefaultProjectSetV1 { ProjectId = null, SetAt = T0.AddMinutes(7) }, Tenant);
        Assert.That(Doc(Tenant).DefaultProjectId, Is.Null, "none clears it");

        // The production's voice.
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "n", Purpose = "demo", StartedAt = T0 }, Project);
        Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "v", Purpose = "demo", StartedAt = T0.AddMinutes(6) }, Production);
        Send(new VoiceChosenV1 { Profile = "george-uk", ChosenAt = T0.AddMinutes(7) }, Production);
        Assert.That((Doc(Production).VoiceProfile, Doc(Production).Voice), Is.EqualTo(((string?)"george-uk", (string?)null)));
        Send(new VoiceChosenV1 { ChosenAt = T0.AddMinutes(8) }, Production);
        Assert.That((Doc(Production).VoiceProfile, Doc(Production).Voice, Doc(Production).UpdatedAt), Is.EqualTo(((string?)null, (string?)null, (DateTime?)T0.AddMinutes(8))), "neither = cleared");

        // The scene's say, on submission and by revision, and "none".
        const string script = "6dcde0d6-039d-4b7e-8b81-fc284261c80f";
        Send(new ScriptSubmittedV1 { TenantId = Tenant, ProjectId = Project, CaptureId = Capture, Language = "en", SubmittedAt = T0.AddMinutes(9),
            Scenes = [new Scene { Index = 0, Title = "a", InMs = 0, OutMs = 3000, Narration = "One.", Profile = "george-uk" }, new Scene { Index = 1, Title = "b", InMs = 3000, OutMs = 6000, Narration = "Two.", Voice = "warm" }, new Scene { Index = 2, Title = "c", InMs = 6000, OutMs = 9000, Narration = "Three." }] }, script);
        List<SceneEntry> Scenes() => Flat.Parse<List<SceneEntry>>(Doc(script).ScenesJson)!;
        Assert.That(Scenes().Select(s => (s.Voice, s.Profile)), Is.EqualTo(new[] { ((string?)null, (string?)"george-uk"), ("warm", null), (null, null) }));
        Send(new SceneRevisedV1 { SceneIndex = 2, Voice = "deep", RevisedAt = T0.AddMinutes(10) }, script);
        Send(new SceneRevisedV1 { SceneIndex = 0, VoiceCleared = true, RevisedAt = T0.AddMinutes(11) }, script);
        Send(new SceneRevisedV1 { SceneIndex = 1, Narration = "Two, quickly.", RevisedAt = T0.AddMinutes(12) }, script);
        Assert.That(Scenes().Select(s => (s.Voice, s.Profile, s.Narration)), Is.EqualTo(new[] { ((string?)null, (string?)null, "One."), ("warm", null, "Two, quickly."), ("deep", null, "Three.") }), "said = replaced; cleared = nothing; words alone leave the voice be");
    }

    // 2026-09-22: the words the render draws beside the words the voice reads, and the two halves of a module.
    [Test]
    public void A_scene_records_the_caption_it_draws_and_which_half_of_a_module_it_is()
    {
        const string script = "6dcde0d6-039d-4b7e-8b81-fc284261c810";
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "p", StartedAt = T0 }, Project);
        Send(new ScriptSubmittedV1 { TenantId = Tenant, ProjectId = Project, CaptureId = Capture, Language = "en", SubmittedAt = T0.AddMinutes(1), Scenes =
        [
            new Scene { Index = 0, Title = "Write in", InMs = 0, OutMs = 3000, Narration = "Write to support at example dot com.", Caption = "Write to support@example.com." },
            new Scene { Index = 1, Title = "The tab", InMs = 3000, OutMs = 3500, Narration = "Key metrics puts valuation side by side.", Role = "explanation", Module = "key-metrics" },
            new Scene { Index = 2, Title = "The tab", InMs = 3000, OutMs = 7000, Narration = "", Role = "action", Module = "key-metrics" }
        ] }, script);
        List<SceneEntry> Scenes() => Flat.Parse<List<SceneEntry>>(Doc(script).ScenesJson)!;
        Assert.That(Scenes().Select(s => (s.Caption, s.Role, s.Module)), Is.EqualTo(new[]
        {
            ((string?)"Write to support@example.com.", (string?)null, (string?)null),
            (null, "explanation", "key-metrics"),
            (null, "action", "key-metrics")
        }), "the readable form is kept beside the spoken one, and each half of a module says which it is and which module");

        Send(new SceneRevisedV1 { SceneIndex = 0, Caption = "Write to support@example.com, please.", RevisedAt = T0.AddMinutes(2) }, script);
        Assert.That((Scenes()[0].Caption, Scenes()[0].Narration), Is.EqualTo(("Write to support@example.com, please.", "Write to support at example dot com.")), "a caption alone is a revision, and it does not touch the words the voice reads");
        Send(new SceneRevisedV1 { SceneIndex = 0, CaptionCleared = true, RevisedAt = T0.AddMinutes(3) }, script);
        Assert.That(Scenes()[0].Caption, Is.Null, "cleared hands the drawing back to the narration");
        Send(new SceneRevisedV1 { SceneIndex = 0, Narration = "Write to us.", RevisedAt = T0.AddMinutes(4) }, script);
        Assert.That((Scenes()[0].Narration, Scenes()[0].Caption), Is.EqualTo(("Write to us.", (string?)null)), "words alone leave the caption be");
    }

    // 2026-09-22: one sentence in one voice, as a narration asset of its project.
    [Test]
    public void A_voice_preview_is_a_narration_asset_that_says_it_is_a_preview_and_a_copied_one_bills_nothing()
    {
        const string preview = "7d2e4f6a-8b1c-4d3e-9f0a-1b2c3d4e5f60"; const string asset = "asset://narration/78d2be84-715a-457d-9748-b25081e90c92";
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "p", StartedAt = T0 }, Project);
        Send(new VoicePreviewRequestedV1 { TenantId = Tenant, ProjectId = Project, Text = "Welcome to the expenses walkthrough.", Voice = "warm", Language = "en", AssetId = asset, StorageKey = "p0", AudioHash = "h9", RequestedAt = T0.AddMinutes(1) }, preview);
        var doc = Doc(asset);
        Assert.That((doc.Kind, doc.Status, doc.Preview, doc.ProjectId, doc.AudioHash, doc.Characters), Is.EqualTo(("narration", "pending", (bool?)true, Project, (string?)"h9", (int?)"Welcome to the expenses walkthrough.".Length)), "a narration in every way, and it says it belongs to no script");
        Assert.That(Flat.Parse<NarrationFacts>(doc.NarrationJson)!.ScriptId, Is.Empty, "a preview belongs to no script");

        Send(new VoicePreviewedV1 { AssetId = asset, ContentType = "audio/wav", Bytes = 50_000, DurationMs = 2400, PreviewedAt = T0.AddMinutes(2), Provider = "elevenlabs", OwnKey = true }, preview);
        Assert.That((Doc(asset).Status, Doc(asset).DurationSeconds, Doc(asset).CharactersBilled), Is.EqualTo(("ready", (int?)2, (int?)"Welcome to the expenses walkthrough.".Length)));
        Assert.That(Messages<AssetChanged>().Last(m => m.AssetId == asset).Event, Is.EqualTo(nameof(VoicePreviewedV1)), "the page hears it land");

        const string second = "7d2e4f6a-8b1c-4d3e-9f0a-1b2c3d4e5f61"; const string asset2 = "asset://narration/88d2be84-715a-457d-9748-b25081e90c92";
        Send(new VoicePreviewRequestedV1 { TenantId = Tenant, ProjectId = Project, Text = "Welcome to the expenses walkthrough.", Voice = "warm", Language = "en", AssetId = asset2, StorageKey = "p1", AudioHash = "h9", RequestedAt = T0.AddMinutes(3) }, second);
        Send(new VoicePreviewReusedV1 { AssetId = asset2, SourceAssetId = asset, ContentType = "audio/wav", Bytes = 50_000, DurationMs = 2400, ReusedAt = T0.AddMinutes(4) }, second);
        Assert.That((Doc(asset2).Status, Doc(asset2).CharactersBilled, Flat.Parse<NarrationFacts>(Doc(asset2).NarrationJson)!.ReusedFrom), Is.EqualTo(("ready", (int?)0, (string?)asset)), "the same words in the same voice again are copied, not bought");
        Assert.That((Doc(asset).SpeechProvider, Doc(asset2).SpeechProvider), Is.EqualTo(((string?)"elevenlabs", (string?)"elevenlabs")), "a copied preview says who spoke its source (Synion.Docs#11)");

        const string third = "7d2e4f6a-8b1c-4d3e-9f0a-1b2c3d4e5f62"; const string asset3 = "asset://narration/98d2be84-715a-457d-9748-b25081e90c92";
        Send(new VoicePreviewRequestedV1 { TenantId = Tenant, ProjectId = Project, Text = "Another sentence.", Voice = "warm", Language = "en", AssetId = asset3, StorageKey = "p2", RequestedAt = T0.AddMinutes(5) }, third);
        Send(new VoicePreviewFailedV1 { AssetId = asset3, Reason = "PROVIDER_QUOTA_EXCEEDED: no credits left.", FailedAt = T0.AddMinutes(6), Provider = "elevenlabs", OwnKey = true }, third);
        Assert.That((Doc(asset3).Status, Doc(asset3).LastError), Is.EqualTo(("failed", "PROVIDER_QUOTA_EXCEEDED: no credits left.")));
    }

    // 2026-09-22: the organisation's voice profiles on the account document, whole, provider-agnostic.
    [Test]
    public void The_account_keeps_its_voice_profiles_whole_a_person_approves_them_and_a_take_records_the_one_it_spoke_with()
    {
        Send(new IndividualOnboardedV1 { Email = "x@y.z", License = "Beta", LicenseExpiration = T0.AddYears(1), BillingStart = T0, Features = [] }, Tenant, tenant: Tenant);
        Assert.That(Doc(Tenant).VoiceProfilesJson, Is.Null);
        var knobs = new Dictionary<string, string> { ["stability"] = "0.82", ["similarity_boost"] = "0.78", ["style"] = "0.08", ["use_speaker_boost"] = "true", ["speed"] = "0.94" };
        Send(new VoiceProfileSetV1 { Key = "george-uk", Name = "George", Provider = "elevenlabs", VoiceId = "JBFqnCBsd6RMkjVDRZzb", ModelId = "eleven_multilingual_v2", OutputFormat = "mp3_44100_128", Settings = knobs, Languages = ["en", "en-gb"], Purpose = "Walkthroughs", SetAt = T0.AddMinutes(1) }, Tenant);
        Send(new VoiceProfileSetV1 { Key = "narrator-local", Name = "Alan", Provider = "local-piper", VoiceId = "en_GB-alan-medium", Settings = new() { ["length_scale"] = "1.1" }, SetAt = T0.AddMinutes(2) }, Tenant);
        Dictionary<string, VoiceProfileEntry> Profiles() => Flat.Parse<Dictionary<string, VoiceProfileEntry>>(Doc(Tenant).VoiceProfilesJson)!;
        var george = Profiles()["george-uk"];
        Assert.That((george.Name, george.Provider, george.VoiceId, george.ModelId, george.OutputFormat, george.Status, george.SetAt, george.ApprovedAt), Is.EqualTo(("George", "elevenlabs", "JBFqnCBsd6RMkjVDRZzb", (string?)"eleven_multilingual_v2", (string?)"mp3_44100_128", "draft", T0.AddMinutes(1), (DateTime?)null)));
        Assert.That((george.Settings["stability"], george.Settings.Count, george.Languages, george.Purpose), Is.EqualTo(("0.82", 5, new List<string> { "en", "en-gb" }, (string?)"Walkthroughs")), "the knobs as the provider names them, whole");
        Assert.That((Profiles()["narrator-local"].Provider, Profiles()["narrator-local"].ModelId, Profiles()["narrator-local"].Settings["length_scale"]), Is.EqualTo(("local-piper", (string?)null, "1.1")), "another engine is the same shape");

        Send(new VoiceProfileApprovedV1 { Key = "george-uk", ApprovedAt = T0.AddMinutes(3) }, Tenant);
        Assert.That((Profiles()["george-uk"].Status, Profiles()["george-uk"].ApprovedAt, Profiles()["narrator-local"].Status), Is.EqualTo(("approved", (DateTime?)T0.AddMinutes(3), "draft")));
        Send(new VoiceProfileApprovedV1 { Key = "nobody", ApprovedAt = T0.AddMinutes(4) }, Tenant);
        Assert.That(Profiles().Count, Is.EqualTo(2), "an approval of an unknown key changes nothing");
        // A change comes as the WHOLE profile again: a draft, whatever it was.
        knobs["stability"] = "0.9";
        Send(new VoiceProfileSetV1 { Key = "george-uk", Name = "George", Provider = "elevenlabs", VoiceId = "JBFqnCBsd6RMkjVDRZzb", ModelId = "eleven_multilingual_v2", OutputFormat = "mp3_44100_128", Settings = knobs, Languages = ["en", "en-gb"], Purpose = "Walkthroughs", SetAt = T0.AddMinutes(5) }, Tenant);
        Assert.That((Profiles()["george-uk"].Status, Profiles()["george-uk"].ApprovedAt, Profiles()["george-uk"].Settings["stability"]), Is.EqualTo(("draft", (DateTime?)null, "0.9")), "the fold REPLACES: a changed profile is a draft again");
        Send(new VoiceProfileRemovedV1 { Key = "narrator-local", RemovedAt = T0.AddMinutes(6) }, Tenant);
        Assert.That(Profiles().Keys, Is.EqualTo(new[] { "george-uk" }));
        Assert.That(Doc(Tenant).Applies, Is.EqualTo(T0.AddMinutes(6)));
        Assert.That(Messages<TenantProfileChanged>().Select(m => m.Event).Skip(1), Is.EqualTo(new[] { nameof(VoiceProfileSetV1), nameof(VoiceProfileSetV1), nameof(VoiceProfileApprovedV1), nameof(VoiceProfileApprovedV1), nameof(VoiceProfileSetV1), nameof(VoiceProfileRemovedV1) }), "the account page hears every change");

        // A take that speaks with a profile records who, which voice and which model on every scene asset.
        const string take = "9c00d219-73a3-4f7f-b5ea-9de7850062c0"; const string v0 = "asset://narration/48d2be84-715a-457d-9748-b25081e90c92";
        Send(new NarrationRequestedV1 { TenantId = Tenant, ProjectId = Project, ScriptId = "6dcde0d6-039d-4b7e-8b81-fc284261c80e", Voice = "warm", Language = "en", RequestedAt = T0.AddMinutes(7),
            Scenes = [new PlannedScene { Index = 0, Text = "One.", AssetId = v0, StorageKey = "k0" }],
            Profile = new ProviderVoice { Provider = "elevenlabs", VoiceId = "JBFqnCBsd6RMkjVDRZzb", ModelId = "eleven_multilingual_v2", ProfileKey = "george-uk", Settings = knobs } }, take);
        var facts = Flat.Parse<NarrationFacts>(Doc(v0).NarrationJson)!;
        Assert.That((facts.Provider, facts.Profile, facts.VoiceId, facts.Model, facts.Voice), Is.EqualTo(("elevenlabs", "george-uk", "JBFqnCBsd6RMkjVDRZzb", "eleven_multilingual_v2", "warm")));
        Assert.That(Doc(v0).NarrationJson, Does.Not.Contain("0.82").And.Not.Contain("stability"), "the knobs stay on the account; the asset records what spoke, not how it was tuned");
    }

    [Test]
    public void The_account_keeps_one_encrypted_key_per_model_provider_and_the_tenant_hears_each_change()
    {
        Send(new IndividualOnboardedV1 { Email = "x@y.z", License = "Beta", LicenseExpiration = T0.AddYears(1), BillingStart = T0, Features = [] }, Tenant, tenant: Tenant);
        Assert.That(Doc(Tenant).ModelProviderKeysJson, Is.Null, "no keys until set");
        Send(new ModelProviderKeySetV1 { Provider = "openai", KeyCiphertext = "AAAAopenaicipher", KeyHint = "WXYZ", SetAt = T0.AddMinutes(1) }, Tenant);
        Send(new ModelProviderKeySetV1 { Provider = "other-voice", KeyCiphertext = "AAAAothercipher", KeyHint = "1234", SetAt = T0.AddMinutes(2) }, Tenant);
        var keys = Flat.Parse<Dictionary<string, ModelProviderKeyEntry>>(Doc(Tenant).ModelProviderKeysJson)!;
        Assert.That(keys.Keys, Is.EquivalentTo(new[] { "openai", "other-voice" }));
        Assert.That((keys["openai"].Ciphertext, keys["openai"].Hint, keys["openai"].SetAt), Is.EqualTo(("AAAAopenaicipher", "WXYZ", T0.AddMinutes(1))));
        Send(new ModelProviderKeySetV1 { Provider = "openai", KeyCiphertext = "AAAAsecondcipher", KeyHint = "ABCD", SetAt = T0.AddMinutes(3) }, Tenant);
        keys = Flat.Parse<Dictionary<string, ModelProviderKeyEntry>>(Doc(Tenant).ModelProviderKeysJson)!;
        Assert.That((keys["openai"].Ciphertext, keys["openai"].Hint, keys.Count), Is.EqualTo(("AAAAsecondcipher", "ABCD", 2)), "a second set supersedes the provider's entry and leaves the other");
        Send(new ModelProviderKeyClearedV1 { Provider = "other-voice", ClearedAt = T0.AddMinutes(4) }, Tenant);
        Assert.That(Flat.Parse<Dictionary<string, ModelProviderKeyEntry>>(Doc(Tenant).ModelProviderKeysJson)!.Keys, Is.EqualTo(new[] { "openai" }));
        Send(new ModelProviderKeyClearedV1 { Provider = "openai", ClearedAt = T0.AddMinutes(5) }, Tenant);
        Assert.That((Doc(Tenant).ModelProviderKeysJson, Doc(Tenant).Applies), Is.EqualTo(((string?)null, T0.AddMinutes(5))), "the last clear leaves no field");
        Assert.That(Messages<TenantProfileChanged>().Select(m => m.Event).Skip(1), Is.EqualTo(new[] { nameof(ModelProviderKeySetV1), nameof(ModelProviderKeySetV1), nameof(ModelProviderKeySetV1), nameof(ModelProviderKeyClearedV1), nameof(ModelProviderKeyClearedV1) }));
        Assert.That(_hub.TenantMessages.Any(m => System.Text.Json.JsonSerializer.Serialize(m.Message).Contains("cipher")), Is.False, "never a secret on the wire");
    }

    /// <summary>The account's feature settings (2026-10-04): only what it set, by feature and name; a clear goes back to the default by leaving.</summary>
    [Test]
    public void A_feature_setting_is_set_then_cleared_back_to_the_default_and_the_tenant_hears_each_change()
    {
        Send(new IndividualOnboardedV1 { Email = "x@y.z", License = "Beta", LicenseExpiration = T0.AddYears(1), BillingStart = T0, Features = [] }, Tenant, tenant: Tenant);
        Dictionary<string, Dictionary<string, string>>? Settings() => Flat.Parse<Dictionary<string, Dictionary<string, string>>>(Doc(Tenant).FeatureSettingsJson);
        Assert.That(Doc(Tenant).FeatureSettingsJson, Is.Null, "nothing set: every setting is its default, which the Api answers");

        Send(new FeatureSettingSetV1 { Feature = "storyboards", Name = "maxPanels", Value = "60", SetAt = T0.AddMinutes(1) }, Tenant);
        Send(new FeatureSettingSetV1 { Feature = "storyboards", Name = "boardsPerDay", Value = "5", SetAt = T0.AddMinutes(2) }, Tenant);
        Assert.That(Settings()!["storyboards"], Is.EquivalentTo(new Dictionary<string, string> { ["maxPanels"] = "60", ["boardsPerDay"] = "5" }));
        Send(new FeatureSettingSetV1 { Feature = "storyboards", Name = "maxPanels", Value = "80", SetAt = T0.AddMinutes(3) }, Tenant);
        Assert.That((Settings()!["storyboards"]["maxPanels"], Settings()!["storyboards"].Count, Doc(Tenant).Applies), Is.EqualTo(("80", 2, T0.AddMinutes(3))), "a second set replaces the value and leaves the other setting");

        Send(new FeatureSettingClearedV1 { Feature = "storyboards", Name = "maxPanels", ClearedAt = T0.AddMinutes(4) }, Tenant);
        Assert.That(Doc(Tenant).FeatureSettingsJson, Is.EqualTo("{\"storyboards\":{\"boardsPerDay\":\"5\"}}"), "a cleared setting leaves: the default is back");
        Send(new FeatureSettingClearedV1 { Feature = "storyboards", Name = "boardsPerDay", ClearedAt = T0.AddMinutes(5) }, Tenant);
        Assert.That((Doc(Tenant).FeatureSettingsJson, Doc(Tenant).Applies), Is.EqualTo(((string?)null, T0.AddMinutes(5))), "an empty feature leaves too, and with none left there is no field");

        Assert.That(Messages<TenantProfileChanged>().Select(m => m.Event).Skip(1),
            Is.EqualTo(new[] { nameof(FeatureSettingSetV1), nameof(FeatureSettingSetV1), nameof(FeatureSettingSetV1), nameof(FeatureSettingClearedV1), nameof(FeatureSettingClearedV1) }));
    }

    [Test]
    public void A_publication_is_folded_from_its_stream_and_the_render_links_out_once_published()
    {
        const string production = "b1000000-0000-4000-8000-000000000001";
        const string render = "asset://render/a0000000-0000-4000-8000-000000000021";
        const string publication = "c1000000-0000-4000-8000-000000000001";
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "P", Purpose = "demo", StartedAt = T0 }, Project);
        Send(new RenderRequestedV1 { TenantId = Tenant, ProjectId = Project, ProductionId = production, AssetId = render, FootageAssetId = Capture, Preset = "clean", StorageKey = "k", RequestedAt = T0.AddMinutes(1) }, "a0000000-0000-4000-8000-000000000021");
        Send(new RenderCompletedV1 { AssetId = render, ContentType = "video/mp4", Bytes = 1000, CompletedAt = T0.AddMinutes(2) }, "a0000000-0000-4000-8000-000000000021");
        _hub.TenantMessages.Clear();

        Send(new PublicationRequestedV1 { TenantId = Tenant, ProjectId = Project, ProductionId = production, AssetId = render, Destination = "youtube", ChannelId = "UCa1b2c3d4e5f6g7h8i9j0k1", Title = "Synion in three minutes", Description = "How it works", Tags = ["synion", "tutorial"], Privacy = "unlisted", CategoryId = "28", RequestedAt = T0.AddMinutes(3) }, publication);
        var doc = Doc(publication);
        Assert.That((doc.DocType, doc.Status, doc.ProjectId, doc.ProductionId, doc.AssetId, doc.Destination, doc.ChannelId, doc.Name, doc.Privacy, doc.CategoryId, doc.CreatedAt),
            Is.EqualTo((DocTypes.Publication, "pending", Project, production, render, "youtube", "UCa1b2c3d4e5f6g7h8i9j0k1", "Synion in three minutes", "unlisted", "28", (DateTime?)T0.AddMinutes(3))));
        Assert.That(Flat.Parse<List<string>>(doc.TagsJson), Is.EqualTo(new[] { "synion", "tutorial" }));
        Assert.That(Doc(render).ExternalUrl, Is.Null);

        Assert.That(Flat.Parse<HandlingFacts>(doc.HandlingJson)!.Command, Is.EqualTo("publish-to-youtube"), "waited for like every command (Synion.Docs#83)");
        Send(new PublicationCompletedV1 { VideoId = "dQw4w9WgXcQ", Url = "https://www.youtube.com/watch?v=dQw4w9WgXcQ", Privacy = "unlisted", CompletedAt = T0.AddMinutes(4) }, publication);
        doc = Doc(publication);
        Assert.That(Flat.Parse<HandlingFacts>(doc.HandlingJson)!.Status, Is.EqualTo(Handlings.Completed));
        Assert.That((doc.Status, doc.ExternalId, doc.ExternalUrl, doc.ReadyAt, doc.Applies), Is.EqualTo(("published", "dQw4w9WgXcQ", "https://www.youtube.com/watch?v=dQw4w9WgXcQ", (DateTime?)T0.AddMinutes(4), T0.AddMinutes(4))));
        Assert.That((Doc(render).ExternalId, Doc(render).ExternalUrl, Doc(render).Status), Is.EqualTo(("dQw4w9WgXcQ", "https://www.youtube.com/watch?v=dQw4w9WgXcQ", "ready")), "the render's row links to the video");

        var pubs = Messages<PublicationChanged>().ToList();
        Assert.That(pubs.Select(m => (m.Event, m.Status, m.PublicationId, m.AssetId, m.ProductionId)), Is.EqualTo(new[] { (nameof(PublicationRequestedV1), "pending", publication, render, production), (nameof(PublicationCompletedV1), "published", publication, render, production) }));
        var stamped = Messages<AssetChanged>().Single(m => m.Event == nameof(PublicationCompletedV1));
        Assert.That((stamped.AssetId, stamped.Kind, stamped.ProductionId), Is.EqualTo((render, "render", production)));
        Assert.That(pubs.Any(m => m.GetType().GetProperty("Url") is not null), Is.False, "ids and status only; the page re-reads for the link");

        const string second = "c1000000-0000-4000-8000-000000000002";
        Send(new PublicationRequestedV1 { TenantId = Tenant, ProjectId = Project, ProductionId = production, AssetId = render, Destination = "youtube", ChannelId = "UCa1b2c3d4e5f6g7h8i9j0k1", Title = "Again", Privacy = "private", CategoryId = "28", RequestedAt = T0.AddMinutes(5) }, second);
        Assert.That(Flat.Parse<HandlingFacts>(Doc(second).HandlingJson)!.Estimate!.Runs, Is.EqualTo(1), "estimated from the upload before it");
        Send(new PublicationFailedV1 { Reason = "UPLOAD_REFUSED: quotaExceeded", FailedAt = T0.AddMinutes(6) }, second);
        Assert.That((Doc(second).Status, Doc(second).LastError), Is.EqualTo(("failed", "UPLOAD_REFUSED: quotaExceeded")));
        Assert.That(Flat.Parse<HandlingFacts>(Doc(second).HandlingJson)!.Status, Is.EqualTo(Handlings.Failed));
        Assert.That(Doc(render).ExternalUrl, Is.EqualTo("https://www.youtube.com/watch?v=dQw4w9WgXcQ"), "a failed retry does not unlink the render");
        Send(new PublicationCompletedV1 { VideoId = "x", Url = "https://www.youtube.com/watch?v=x", Privacy = "private", CompletedAt = T0.AddMinutes(7) }, "c1000000-0000-4000-8000-000000000009");
        Assert.That(_store.Docs.Values.Any(d => d.Id == "c1000000-0000-4000-8000-000000000009"), Is.False, "a completion for a publication never requested is logged and skipped");
    }

    [Test]
    public void A_key_issued_through_an_agent_registration_lands_on_the_tenant_account_not_on_the_registration_id()
    {
        Send(new IndividualOnboardedV1 { Email = "x@y.z", License = "Beta", LicenseExpiration = T0.AddYears(1), BillingStart = T0, Features = [] }, Tenant, tenant: Tenant);
        const string registrationId = "6315f9bc-be19-47c8-b651-c0900920b9e0";
        // ClaimRegistration is addressed to the REGISTRATION: its correlation rides on the account stream's event; tenant-id names the account.
        Send(new ApiKeyGeneratedV1 { Hash = new string('b', 64), Label = "E2E agent", GeneratedAt = T0.AddMinutes(3) }, registrationId, tenant: Tenant);
        Assert.That(Doc(Tenant).Hash, Is.EqualTo(new string('b', 64)));
        Assert.That(_store.Docs.Keys.Any(k => k.Contains(registrationId)), Is.False, "no phantom account under the registration id");
        Assert.That(_hub.TenantMessages.Select(m => m.TenantId).Distinct().Single(), Is.EqualTo(Tenant));
    }

    // ── Registrations ─────────────────────────────────────────────────────────

    [Test]
    public void A_registration_lives_in_the_platform_partition_and_the_tenant_hears_of_it_only_once_named_and_never_its_id()
    {
        const string deviceCode = "f937e6b8-77f6-4439-bace-381fe2395a24";
        Send(new RegistrationRequestedV1 { AgentLabel = "E2E agent", Email = "x@y.z", UserCode = "7HGDC6W7", CreatedAt = T0, ExpiresAt = T0.AddMinutes(15) }, deviceCode, tenant: null);
        var pending = Doc(deviceCode, SynchroniserService.PlatformTenantId);
        Assert.That((pending.DocType, pending.Status, pending.TenantId), Is.EqualTo((DocTypes.Registration, "pending", (string?)null)));
        Assert.That(_hub.TenantMessages, Is.Empty, "no tenant yet — nobody to tell");
        Send(new RegistrationApprovedV1 { TenantId = Tenant, ApprovedAt = T0.AddMinutes(1) }, deviceCode, tenant: Tenant);
        Send(new RegistrationClaimedV1 { TenantId = Tenant, KeyLabel = "E2E agent", ClaimedAt = T0.AddMinutes(2) }, deviceCode, tenant: Tenant);
        var doc = Doc(deviceCode, SynchroniserService.PlatformTenantId);
        Assert.That((doc.Status, doc.TenantId, doc.ApprovedAt, doc.ClaimedAt), Is.EqualTo(("claimed", (string?)Tenant, (DateTime?)T0.AddMinutes(1), (DateTime?)T0.AddMinutes(2))));
        Assert.That(_store.Docs.Keys.Any(k => k.StartsWith(Tenant)), Is.False, "the registration never enters the tenant's partition");
        var msgs = _hub.TenantMessages.Select(m => (m.TenantId, (RegistrationChanged)m.Message)).ToList();
        Assert.That(msgs.Select(m => m.Item2.Status), Is.EqualTo(new[] { "approved", "claimed" }));
        Assert.That(msgs.All(m => m.TenantId == Tenant), Is.True);
        Assert.That(System.Text.Json.JsonSerializer.Serialize(msgs.Select(m => m.Item2)), Does.Not.Contain("f937e6b8").And.Not.Contain("7HGDC6W7"), "neither the device code nor the user code ever travels");
    }

    // ── An administrator's agent (Synion.Docs#93) ─────────────────────────────
    [Test]
    public void An_admin_registration_and_the_administrators_key_live_in_the_platform_partition_and_no_tenant_hears_of_them()
    {
        const string registration = "7a1c9e2d-5b3f-4a8c-9d6e-1f2a3b4c5d6e";
        const string admin = "9a1b2c3d-0000-4000-8000-00000000ad01";
        Send(new AdminRegistrationRequestedV1 { AgentLabel = "Claude Code on the admin laptop", UserCode = "CDFGHJKM", CreatedAt = T0, ExpiresAt = T0.AddMinutes(15) }, registration, tenant: null);
        var pending = Doc(registration, SynchroniserService.PlatformTenantId);
        Assert.That((pending.DocType, pending.Status, pending.TenantId, pending.UserCode, pending.AdminId), Is.EqualTo((DocTypes.AdminRegistration, "pending", (string?)null, (string?)"CDFGHJKM", (string?)null)));
        Send(new AdminRegistrationApprovedV1 { AdminId = admin, AdminEmail = "owner@example.com", ApprovedAt = T0.AddMinutes(1) }, registration, tenant: null, at: T0.AddMinutes(1));
        Send(new AdminKeyIssuedV1 { Hash = "abcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcd", Label = "Claude Code on the admin laptop", Email = "owner@example.com", IssuedAt = T0.AddMinutes(2) }, admin, tenant: null, at: T0.AddMinutes(2));
        Send(new AdminRegistrationClaimedV1 { AdminId = admin, KeyLabel = "Claude Code on the admin laptop", ClaimedAt = T0.AddMinutes(2) }, registration, tenant: null, at: T0.AddMinutes(2));
        var claimed = Doc(registration, SynchroniserService.PlatformTenantId);
        Assert.That((claimed.Status, claimed.AdminId, claimed.Email, claimed.ApprovedAt, claimed.ClaimedAt), Is.EqualTo(("claimed", (string?)admin, (string?)"owner@example.com", (DateTime?)T0.AddMinutes(1), (DateTime?)T0.AddMinutes(2))));
        var holder = Doc(admin, SynchroniserService.PlatformTenantId);
        Assert.That((holder.DocType, holder.AdminId, holder.Hash, holder.ApiKeyLabel, holder.Email, holder.ApiKeyGeneratedAt), Is.EqualTo((DocTypes.Administrator, (string?)admin, (string?)"abcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcd", (string?)"Claude Code on the admin laptop", (string?)"owner@example.com", (DateTime?)T0.AddMinutes(2))));
        Send(new AdminKeyIssuedV1 { Hash = "1111111111111111111111111111111111111111111111111111111111111111", Label = "Second laptop", IssuedAt = T0.AddDays(1) }, admin, tenant: null, at: T0.AddDays(1));
        Assert.That(Doc(admin, SynchroniserService.PlatformTenantId).Hash, Is.EqualTo("1111111111111111111111111111111111111111111111111111111111111111"), "one key: the newest replaces the last");
        Send(new AdminKeyRevokedV1 { RevokedAt = T0.AddDays(2) }, admin, tenant: null, at: T0.AddDays(2));
        Assert.That(Doc(admin, SynchroniserService.PlatformTenantId).Hash, Is.Null, "revoked: opens nothing");
        Assert.That(_store.Docs.Keys.Any(k => k.StartsWith(Tenant)), Is.False, "nothing of it enters a tenant's partition");
        Assert.That(_hub.TenantMessages, Is.Empty, "no tenant is told");
    }

    // ── Shares ────────────────────────────────────────────────────────────────

    [Test]
    public void A_share_is_one_document_in_the_tenants_partition_the_project_is_touched_and_nothing_of_the_link_travels()
    {
        const string share = "3b9f2c7e-6d1a-4f5b-9c8e-2a7d4e1f0b6c";
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Remundo", Purpose = "tutorial", StartedAt = T0 }, Project);
        _hub.TenantMessages.Clear();

        Send(new ProjectSharedV1 { TenantId = Tenant.ToUpperInvariant(), ProjectId = Project.ToUpperInvariant(), Label = "Marta at Acme", SharedAt = T0.AddHours(1), ExpiresAt = T0.AddDays(30) }, share, tenant: null, at: T0.AddHours(1));
        var doc = Doc(share);
        Assert.That((doc.DocType, doc.TenantId, doc.ProjectId, doc.Status, doc.Label), Is.EqualTo((DocTypes.Share, Tenant, Project, "live", "Marta at Acme")), "the owner and the project are spelled lowercased: the Api refuses a share naming another tenant");
        Assert.That((doc.CreatedAt, doc.ExpiresAt, doc.RevokedAt, doc.Applies), Is.EqualTo(((DateTime?)T0.AddHours(1), (DateTime?)T0.AddDays(30), (DateTime?)null, T0.AddHours(1))));
        Assert.That(Doc(Project).UpdatedAt, Is.EqualTo(T0.AddHours(1)), "the project page lists the links it has out");

        var told = _hub.TenantMessages.Select(m => m.Message).ToList();
        var change = told.OfType<ShareChanged>().Single();
        Assert.That((change.TenantId, change.ProjectId, change.ShareId, change.Status, change.Event), Is.EqualTo((Tenant, Project, share, "live", nameof(ProjectSharedV1))));
        Assert.That(told.OfType<ProjectChanged>().Single().Event, Is.EqualTo(nameof(ProjectSharedV1)));
        Assert.That(System.Text.Json.JsonSerializer.Serialize(change), Does.Not.Contain("Marta").And.Not.Contain("http").And.Not.Contain("gt1"), "ids and a status: the label stays behind the Api, the token is never anyone's but the Api's");
        Assert.That(typeof(ShareChanged).GetProperties().Select(p => p.Name), Is.EquivalentTo(new[] { "ProjectId", "ShareId", "Status", "TenantId", "CorrelationId", "Event", "Applies" }));

        Send(new ShareRevokedV1 { TenantId = Tenant, RevokedAt = T0.AddDays(2) }, share, at: T0.AddDays(2));
        doc = Doc(share);
        Assert.That((doc.Status, doc.RevokedAt, doc.Applies, doc.ExpiresAt), Is.EqualTo(("revoked", (DateTime?)T0.AddDays(2), T0.AddDays(2), (DateTime?)T0.AddDays(30))), "revoked is stored; expired never is — the reader derives it");
        var last = (ShareChanged)_hub.TenantMessages.Last(m => m.Message is ShareChanged).Message;
        Assert.That((last.Status, last.Event), Is.EqualTo(("revoked", nameof(ShareRevokedV1))));
        Assert.That(Doc(Project).UpdatedAt, Is.EqualTo(T0.AddDays(2)));
    }

    [Test]
    public void A_share_of_a_project_this_index_never_saw_still_lands_and_a_revocation_of_a_share_never_opened_is_skipped()
    {
        const string share = "3b9f2c7e-6d1a-4f5b-9c8e-2a7d4e1f0b6c";
        Send(new ProjectSharedV1 { TenantId = Tenant, ProjectId = Project, SharedAt = T0, ExpiresAt = T0.AddDays(7) }, share);
        Assert.That((Doc(share).Status, Doc(share).Label), Is.EqualTo(("live", (string?)null)), "no project document to touch is not a reason to lose the share; a blank label is no label");
        Assert.That(Messages<ProjectChanged>(), Is.Empty);

        _store.Docs.Clear(); _hub.TenantMessages.Clear();
        Send(new ShareRevokedV1 { TenantId = Tenant, RevokedAt = T0.AddDays(1) }, share);
        Assert.That(_store.Docs, Is.Empty);
        Assert.That(_hub.TenantMessages, Is.Empty, "a fact for a share never opened is a gap: logged, skipped");

        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Remundo", Purpose = "tutorial", StartedAt = T0 }, share);
        Send(new ShareRevokedV1 { TenantId = Tenant, RevokedAt = T0.AddDays(1) }, share);
        Assert.That(Doc(share).DocType, Is.EqualTo(DocTypes.Project), "a revocation never folds onto another kind of document with the same id");
        Assert.That(Doc(share).Status, Is.EqualTo("active"));
    }

    /// <summary>A board asked for in the realistic preset (Synion.Docs#59) says so on the board, once.</summary>
    [Test]
    public void A_board_asked_for_in_the_realistic_preset_says_it_wants_its_keyframes()
    {
        const string board = "7b1e2f3a-4c5d-4e6f-8a7b-9c0d1e2f3a4b";
        Send(new StoryboardDesignToBeSupervisedStartedV1 { ProjectId = Project, ProductionId = BoardProduction, Title = "The tango story", Provider = "openai", Model = "m", Style = new StyleFacts { Preset = "hitchcock" }, Imagined = true,
            Panels = [new PlannedPanel { Index = 0, Shows = "A doorway at dawn" }], StartedAt = T0 }, board);
        var facts = Flat.Parse<StoryboardFacts>(Doc("asset://storyboard/" + board).StoryboardJson)!;
        Assert.That(facts.KeyframesWanted, Is.False);
        Send(new StoryboardKeyframesWantedV1 { At = T0 }, board);
        Send(new StoryboardKeyframesWantedV1 { At = T0.AddSeconds(1) }, board);
        facts = Flat.Parse<StoryboardFacts>(Doc("asset://storyboard/" + board).StoryboardJson)!;
        Assert.That((facts.KeyframesWanted, facts.Style!.Preset), Is.EqualTo((true, (string?)"hitchcock")), "drawn in pencil; the wish beside it");

        // Sudio.Docs#92: the film of it, wanted once, and when.
        Send(new StoryboardFilmWantedV1 { At = T0.AddMinutes(5) }, board);
        Send(new StoryboardFilmWantedV1 { At = T0.AddMinutes(9) }, board);
        facts = Flat.Parse<StoryboardFacts>(Doc("asset://storyboard/" + board).StoryboardJson)!;
        Assert.That((facts.FilmWanted, Doc("asset://storyboard/" + board).FilmWantedAt), Is.EqualTo((true, (DateTime?)T0.AddMinutes(5))));
    }

    /// <summary>The link sent by email (Sudio.Docs#8): each send the provider took is listed on the share, a refusal is its last error until a later send is taken.</summary>
    [Test]
    public void A_shares_sends_by_email_are_listed_on_it_and_a_refused_one_is_its_last_error_until_a_later_send_is_taken()
    {
        const string share = "3b9f2c7e-6d1a-4f5b-9c8e-2a7d4e1f0b6c";
        Send(new ProjectSharedV1 { TenantId = Tenant, ProjectId = Project, SharedAt = T0, ExpiresAt = T0.AddDays(7) }, share);
        Send(new ShareSentV1 { TenantId = Tenant, To = "marta@acme.example", SendId = "s-1", SentAt = T0.AddMinutes(1) }, share, at: T0.AddMinutes(1));
        Send(new ShareSendRejectedV1 { TenantId = Tenant, To = "nobody@acme.example", SendId = "s-2", Reason = "HTTP 400", RejectedAt = T0.AddMinutes(2) }, share, at: T0.AddMinutes(2));
        Send(new ShareSentV1 { TenantId = Tenant, To = "marta@acme.example", SendId = "s-1", SentAt = T0.AddMinutes(1) }, share, at: T0.AddMinutes(1));   // delivered again after a restart
        var doc = Doc(share);
        List<ShareSendEntry> Sends() => Flat.Parse<List<ShareSendEntry>>(Doc(share).SentToJson) ?? [];
        Assert.That(Sends().Select(x => (x.Email, x.At, x.SendId)), Is.EqualTo(new[] { ("marta@acme.example", T0.AddMinutes(1), "s-1") }), "one flat JSON field, one entry per send however often the fact is delivered");
        Assert.That((doc.LastSendError, doc.Status, doc.UpdatedAt), Is.EqualTo(("nobody@acme.example: HTTP 400", "live", T0.AddMinutes(2))), "a refusal changes nothing of the share but its last error");
        Send(new ShareSentV1 { TenantId = Tenant, To = "ben@acme.example", SendId = "s-3", SentAt = T0.AddMinutes(3) }, share, at: T0.AddMinutes(3));
        doc = Doc(share);
        Assert.That((Sends().Count, doc.LastSendError), Is.EqualTo((2, (string?)null)), "a later send taken clears the error");
        Assert.That(_hub.TenantMessages.Select(m => m.Message).OfType<ShareChanged>().Last().Event, Is.EqualTo(nameof(ShareSentV1)), "the page hears each send");
    }

    /// <summary>A production's video link (2026-10-01): a Share in the tenant's partition, and the key's lookup half leading to it from the platform's.</summary>
    [Test]
    public void A_video_link_is_a_share_in_the_tenants_partition_and_its_key_leads_to_it_from_the_platforms()
    {
        const string share = "4c0a3d8f-7e2b-4a6c-8d9f-3b8e5f2a1c7d";
        const string production = "5d1b4e9a-8f3c-4b7d-9e0a-4c9f6a3b2d8e";
        const string linkId = "Xq9TzR2bWp";
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Remundo", Purpose = "tutorial", StartedAt = T0 }, Project);
        _hub.TenantMessages.Clear();

        Send(new ProductionSharedV1 { TenantId = Tenant.ToUpperInvariant(), ProjectId = Project.ToUpperInvariant(), ProductionId = production.ToUpperInvariant(), LinkId = linkId, SharedAt = T0.AddHours(1) }, share, tenant: null, at: T0.AddHours(1));
        var doc = Doc(share);
        Assert.That((doc.DocType, doc.Kind, doc.TenantId, doc.ProjectId, doc.ProductionId, doc.LinkId, doc.Status), Is.EqualTo((DocTypes.Share, "production", Tenant, Project, production, linkId, "live")));
        Assert.That((doc.CreatedAt, doc.ExpiresAt, doc.Label), Is.EqualTo(((DateTime?)T0.AddHours(1), (DateTime?)null, (string?)null)), "a video link has no expiry and no label");
        var link = Doc(linkId, SynchroniserService.PlatformTenantId);
        Assert.That((link.DocType, link.TenantId, link.ShareId), Is.EqualTo((DocTypes.ShareLink, Tenant, share)), "the public page finds the share from the key alone, without the tenant");
        Assert.That(Doc(Project).UpdatedAt, Is.EqualTo(T0.AddHours(1)));
        var change = Messages<ShareChanged>().Single();
        Assert.That((change.ProjectId, change.ShareId, change.Status, change.Event), Is.EqualTo((Project, share, "live", nameof(ProductionSharedV1))));
        Assert.That(System.Text.Json.JsonSerializer.Serialize(change), Does.Not.Contain(linkId), "the key's lookup half stays behind the Api like everything of a link");

        Send(new ShareRevokedV1 { TenantId = Tenant, RevokedAt = T0.AddDays(1) }, share, at: T0.AddDays(1));
        Assert.That((Doc(share).Status, Doc(share).RevokedAt), Is.EqualTo(("revoked", (DateTime?)T0.AddDays(1))));
        Assert.That(Doc(linkId, SynchroniserService.PlatformTenantId).ShareId, Is.EqualTo(share), "the link document never changes: the share decides");
    }

    /// <summary>A production's storyboard link (2026-10-04): the video link's twin — the same two documents, the Share of kind storyboard.</summary>
    [Test]
    public void A_storyboard_link_is_a_share_of_kind_storyboard_in_the_tenants_partition_and_its_key_leads_to_it_from_the_platforms()
    {
        const string share = "9e1f5a2b-4c6d-4e8f-a0b1-2c3d4e5f6a7b";
        const string production = "5d1b4e9a-8f3c-4b7d-9e0a-4c9f6a3b2d8e";
        const string linkId = "Kd3RmX8vQa";
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Remundo", Purpose = "tutorial", StartedAt = T0 }, Project);
        _hub.TenantMessages.Clear();

        Send(new StoryboardSharedV1 { TenantId = Tenant.ToUpperInvariant(), ProjectId = Project.ToUpperInvariant(), ProductionId = production.ToUpperInvariant(), LinkId = linkId, SharedAt = T0.AddHours(1) }, share, tenant: null, at: T0.AddHours(1));
        var doc = Doc(share);
        Assert.That((doc.DocType, doc.Kind, doc.TenantId, doc.ProjectId, doc.ProductionId, doc.LinkId, doc.Status), Is.EqualTo((DocTypes.Share, "storyboard", Tenant, Project, production, linkId, "live")));
        Assert.That((doc.CreatedAt, doc.ExpiresAt, doc.Label), Is.EqualTo(((DateTime?)T0.AddHours(1), (DateTime?)null, (string?)null)), "a storyboard link has no expiry and no label, like a video link");
        var link = Doc(linkId, SynchroniserService.PlatformTenantId);
        Assert.That((link.DocType, link.TenantId, link.ShareId, link.LinkId), Is.EqualTo((DocTypes.ShareLink, Tenant, share, linkId)), "the public page finds the share from the key alone, without the tenant");
        Assert.That(Doc(Project).UpdatedAt, Is.EqualTo(T0.AddHours(1)));
        var change = Messages<ShareChanged>().Single();
        Assert.That((change.ProjectId, change.ShareId, change.Status, change.Event), Is.EqualTo((Project, share, "live", nameof(StoryboardSharedV1))));
        Assert.That(System.Text.Json.JsonSerializer.Serialize(change), Does.Not.Contain(linkId), "the key's lookup half stays behind the Api like everything of a link");

        // revoke-share already ends it: the share decides, the link document never changes.
        Send(new ShareRevokedV1 { TenantId = Tenant, RevokedAt = T0.AddDays(1) }, share, at: T0.AddDays(1));
        Assert.That((Doc(share).Status, Doc(share).RevokedAt, Doc(share).Kind), Is.EqualTo(("revoked", (DateTime?)T0.AddDays(1), (string?)"storyboard")));
        Assert.That(Doc(linkId, SynchroniserService.PlatformTenantId).ShareId, Is.EqualTo(share));
    }

    /// <summary>A render's poster (2026-10-01): an image made FROM the render; the render names its key and takes a size it never had; a still removed alone is forgotten.</summary>
    [Test]
    public void A_poster_is_an_image_made_from_its_render_which_names_its_key_takes_its_size_and_forgets_it_when_it_goes()
    {
        const string production = "5d1b4e9a-8f3c-4b7d-9e0a-4c9f6a3b2d8e";
        const string renderId = "6e2c5f0b-9a4d-4c8e-8f1b-5d0a7b4c3e9f"; const string render = "asset://render/" + renderId; const string poster = "asset://image/" + renderId;
        var posterKey = $"{Tenant}/{Project}/image/{renderId}";
        Send(new RenderRequestedV2 { TenantId = Tenant, ProjectId = Project, ProductionId = production, AssetId = render, FootageAssetId = Capture, StorageKey = $"{Tenant}/{Project}/render/{renderId}", RequestedAt = T0, Revision = 1 }, renderId);
        Send(new RenderCompletedV1 { AssetId = render, ContentType = "video/mp4", Bytes = 1234, DurationSeconds = 12, CompletedAt = T0.AddMinutes(2) }, renderId);
        Assert.That((Doc(render).Width, Doc(render).PosterStorageKey), Is.EqualTo(((int?)null, (string?)null)), "a Renderer cut is never measured");

        Send(new PosterMadeV1 { TenantId = Tenant, ProjectId = Project, ProductionId = production, AssetId = poster, RenderAssetId = render, StorageKey = posterKey, ContentType = "image/jpeg", Bytes = 61_000, Width = 1280, Height = 720, AtMs = 1000, MadeAt = T0.AddMinutes(3) }, renderId);
        var still = Doc(poster);
        Assert.That((still.DocType, still.Kind, still.Source, still.Status, still.SourceAssetId, still.StorageKey, still.ContentType, still.Bytes, still.Width, still.Height, still.ReadyAt),
            Is.EqualTo((DocTypes.Asset, "image", "poster", "ready", render, posterKey, "image/jpeg", 61_000L, (int?)1280, (int?)720, (DateTime?)T0.AddMinutes(3))), "made FROM the render: the render's purge takes it as Derived");
        Assert.That((Doc(render).PosterStorageKey, Doc(render).Width, Doc(render).Height), Is.EqualTo((posterKey, (int?)1280, (int?)720)));
        Assert.That(Messages<AssetChanged>().Count(m => m.Event == nameof(PosterMadeV1)), Is.EqualTo(2), "the still and the render: both pages hear it");

        // A brought-in render was measured when its bytes landed: it keeps its own size; its still is scaled and only named.
        const string adoptedId = "7f3d6a1c-0b5e-4d9f-9a2c-6e1b8c5d4f0a"; const string adopted = "asset://render/" + adoptedId;
        Send(new UploadRequestedV1 { AssetId = adopted, Kind = "render", ProductionId = production, ContentType = "video/mp4", Bytes = 9000, StorageKey = "k-adopted", UploadUrl = "u", UploadUrlExpiresAt = T0.AddHours(1), RequestedAt = T0.AddMinutes(4) }, Project);
        Send(new AssetUploadedV1 { AssetId = adopted, ContentType = "video/mp4", Bytes = 9000, ReadyAt = T0.AddMinutes(5), DurationMs = 14_640, Width = 1920, Height = 1080 }, Project);
        Send(new PosterMadeV1 { TenantId = Tenant, ProjectId = Project, ProductionId = production, AssetId = "asset://image/" + adoptedId, RenderAssetId = adopted, StorageKey = "k-adopted-still", ContentType = "image/jpeg", Bytes = 70_000, Width = 1280, Height = 720, AtMs = 1000, MadeAt = T0.AddMinutes(6) }, adoptedId);
        Assert.That((Doc(adopted).PosterStorageKey, Doc(adopted).Width, Doc(adopted).Height), Is.EqualTo(("k-adopted-still", (int?)1920, (int?)1080)));

        // The still removed on its own: the render forgets it, so the janitor's list finds the render again.
        Send(new AssetPurgedV1 { AssetId = poster, StorageKey = posterKey, Bytes = 61_000, Reason = "removed", PurgedAt = T0.AddDays(1) }, Project);
        Assert.That((Doc(poster).PurgedAt, Doc(render).PosterStorageKey), Is.EqualTo(((DateTime?)T0.AddDays(1), (string?)null)));
        Assert.That(Doc(poster).ExpiresAt, Is.Null, "a still of a living render has no date of its own: it goes with the render");

        // A still that lands after its render was purged is an orphan: dated for the janitor at once, and the dead render names nothing.
        Send(new AssetPurgedV1 { AssetId = render, StorageKey = $"{Tenant}/{Project}/render/{renderId}", Bytes = 1234, Reason = "superseded", PurgedAt = T0.AddDays(2) }, Project);
        Send(new PosterMadeV1 { TenantId = Tenant, ProjectId = Project, ProductionId = production, AssetId = poster, RenderAssetId = render, StorageKey = posterKey, ContentType = "image/jpeg", Bytes = 61_000, Width = 1280, Height = 720, AtMs = 1000, MadeAt = T0.AddDays(2).AddMinutes(1) }, renderId);
        Assert.That((Doc(poster).ExpiresAt, Doc(render).PosterStorageKey), Is.EqualTo(((DateTime?)T0.AddDays(2).AddMinutes(1), (string?)null)));
        const string strayId = "8a4e7b2d-1c6f-4e0a-8b3d-7f2c9d6e5a1b";
        Send(new PosterMadeV1 { TenantId = Tenant, ProjectId = Project, AssetId = "asset://image/" + strayId, RenderAssetId = "asset://render/" + strayId, StorageKey = "k-stray", ContentType = "image/jpeg", Bytes = 1, Width = 1280, Height = 720, AtMs = 1000, MadeAt = T0.AddDays(3) }, strayId);
        Assert.That(Doc("asset://image/" + strayId).ExpiresAt, Is.EqualTo(T0.AddDays(3)), "a still of a render this index never saw is the janitor's at once too");
    }

    /// <summary>A moment the person chose (choose-poster, 2026-10-16): the still replaced under the same asset and key, its new size; the render learns the moment.</summary>
    [Test]
    public void A_chosen_poster_replaces_the_still_keeps_when_it_was_first_made_and_tells_the_render_its_moment()
    {
        const string production = "5d1b4e9a-8f3c-4b7d-9e0a-4c9f6a3b2d8e";
        const string renderId = "6e2c5f0b-9a4d-4c8e-8f1b-5d0a7b4c3e9f"; const string render = "asset://render/" + renderId; const string poster = "asset://image/" + renderId;
        var posterKey = $"{Tenant}/{Project}/image/{renderId}";
        Send(new RenderRequestedV2 { TenantId = Tenant, ProjectId = Project, ProductionId = production, AssetId = render, FootageAssetId = Capture, StorageKey = $"{Tenant}/{Project}/render/{renderId}", RequestedAt = T0, Revision = 1 }, renderId);
        Send(new RenderCompletedV1 { AssetId = render, ContentType = "video/mp4", Bytes = 1234, DurationSeconds = 12, CompletedAt = T0.AddMinutes(2) }, renderId);
        Send(new PosterMadeV1 { TenantId = Tenant, ProjectId = Project, ProductionId = production, AssetId = poster, RenderAssetId = render, StorageKey = posterKey, ContentType = "image/jpeg", Bytes = 61_000, Width = 1280, Height = 720, AtMs = 1000, MadeAt = T0.AddMinutes(3) }, renderId);
        Assert.That(Doc(render).PosterAtMs, Is.EqualTo(1000), "a made poster names its moment too");

        Send(new PosterChosenV1 { TenantId = Tenant, ProjectId = Project, ProductionId = production, AssetId = poster, RenderAssetId = render, StorageKey = posterKey, ContentType = "image/jpeg", Bytes = 58_000, Width = 1280, Height = 720, AtMs = 7_250, ChosenAt = T0.AddHours(1) }, renderId);
        var still = Doc(poster);
        Assert.That((still.Source, still.StorageKey, still.Bytes, still.CreatedAt, still.ReadyAt, still.UpdatedAt, still.ExpiresAt),
            Is.EqualTo(("poster", posterKey, 58_000L, (DateTime?)T0.AddMinutes(3), (DateTime?)T0.AddHours(1), (DateTime?)T0.AddHours(1), (DateTime?)null)), "the same image, its new size; first made when it was made");
        Assert.That((Doc(render).PosterStorageKey, Doc(render).PosterAtMs), Is.EqualTo((posterKey, (int?)7_250)));
        Assert.That(Messages<AssetChanged>().Count(m => m.Event == nameof(PosterChosenV1)), Is.EqualTo(2), "the still and the render: the production page hears it");
        Send(new AssetPurgedV1 { AssetId = poster, StorageKey = posterKey, Bytes = 58_000, Reason = "removed", PurgedAt = T0.AddHours(2) }, Project);
        Assert.That((Doc(render).PosterStorageKey, Doc(render).PosterAtMs), Is.EqualTo(((string?)null, (int?)null)), "a poster removed alone leaves no moment behind either");

        // A render with no poster yet gets the chosen one as its first.
        const string adoptedId = "7f3d6a1c-0b5e-4d9f-9a2c-6e1b8c5d4f0a"; const string adopted = "asset://render/" + adoptedId;
        Send(new UploadRequestedV1 { AssetId = adopted, Kind = "render", ProductionId = production, ContentType = "video/mp4", Bytes = 9000, StorageKey = "k-adopted", UploadUrl = "u", UploadUrlExpiresAt = T0.AddHours(1), RequestedAt = T0.AddMinutes(4) }, Project);
        Send(new AssetUploadedV1 { AssetId = adopted, ContentType = "video/mp4", Bytes = 9000, ReadyAt = T0.AddMinutes(5), DurationMs = 14_640, Width = 1920, Height = 1080 }, Project);
        Send(new PosterChosenV1 { TenantId = Tenant, ProjectId = Project, ProductionId = production, AssetId = "asset://image/" + adoptedId, RenderAssetId = adopted, StorageKey = "k-adopted-still", ContentType = "image/jpeg", Bytes = 70_000, Width = 1280, Height = 720, AtMs = 3_000, ChosenAt = T0.AddMinutes(6) }, adoptedId);
        Assert.That((Doc("asset://image/" + adoptedId).CreatedAt, Doc(adopted).PosterStorageKey, Doc(adopted).PosterAtMs), Is.EqualTo(((DateTime?)T0.AddMinutes(6), "k-adopted-still", (int?)3_000)));
    }

    // ── Support thread ────────────────────────────────────────────────────────

    [Test]
    public void A_support_thread_is_one_document_per_message_with_the_context_that_came_with_it()
    {
        const string feedback = "aaaaaaaa-0000-4000-8000-00000000f001";
        const string reply = "aaaaaaaa-0000-4000-8000-00000000f002";
        Send(new IndividualOnboardedV1 { Email = "owner@example.com", License = "Beta", BillingStart = T0, Features = ["API access (BEST)"] }, Tenant);

        Send(new FeedbackSubmittedV1
        {
            FeedbackId = feedback,
            Message = "The render opened on the wrong card.",
            Page = "/tenants/" + Tenant + "/projects/" + Project,
            Email = "owner@example.com",
            Context = new Dictionary<string, string> { ["appVersion"] = "ad69e73", ["look"] = "psycho", ["projectId"] = Project },
            Trail = ["13:59:41 download render"],
            SubmittedAt = T0.AddMinutes(1)
        }, Tenant);

        var doc = Doc(feedback);
        Assert.That((doc.DocType, doc.TenantId, doc.Email, doc.Message, doc.Page), Is.EqualTo((DocTypes.Feedback, Tenant, "owner@example.com", "The render opened on the wrong card.", "/tenants/" + Tenant + "/projects/" + Project)));
        Assert.That((doc.CreatedAt, doc.Applies), Is.EqualTo(((DateTime?)T0.AddMinutes(1), T0.AddMinutes(1))));
        Assert.That(Flat.Parse<Dictionary<string, string>>(doc.ContextJson)!["appVersion"], Is.EqualTo("ad69e73"), "the context travels as one flat JSON field");
        Assert.That(Flat.Parse<List<string>>(doc.TrailJson), Is.EqualTo(new[] { "13:59:41 download render" }));
        Assert.That(Doc(Tenant).DocType, Is.EqualTo(DocTypes.UserProfile), "the account's own document is untouched: a message is never folded onto the profile");

        Send(new SupportReplyPostedV1 { ReplyId = reply, Message = "Choose another card and render again.", AuthorEmail = "support@example.com", Email = "owner@example.com", PostedAt = T0.AddMinutes(2) }, Tenant);
        var answer = Doc(reply);
        Assert.That((answer.DocType, answer.TenantId, answer.Message, answer.SupportAuthorEmail), Is.EqualTo((DocTypes.SupportReply, Tenant, "Choose another card and render again.", "support@example.com")));

        var pushes = Messages<SupportMessageChanged>().ToList();
        Assert.That(pushes.Select(m => (m.MessageId, m.Author, m.Event)), Is.EqualTo(new[]
        {
            (feedback, "user", nameof(FeedbackSubmittedV1)),
            (reply, "support", nameof(SupportReplyPostedV1))
        }), "one push per message, ids and author only");
        Assert.That(pushes.Any(m => m.GetType().GetProperty("Message") is not null), Is.False, "the words never travel on the hub");
    }

    [Test]
    public void An_administrators_answer_is_the_same_reply_document_naming_which_administrator_answered()
    {
        const string feedback = "aaaaaaaa-0000-4000-8000-00000000f011";
        const string reply = "aaaaaaaa-0000-4000-8000-00000000f012";
        const string admin = "9a1b2c3d-0000-4000-8000-00000000ad01";
        Send(new IndividualOnboardedV1 { Email = "owner@example.com", License = "Beta", BillingStart = T0, Features = ["API access (BEST)"] }, Tenant);
        Send(new FeedbackSubmittedV1 { FeedbackId = feedback, Message = "Where is my render?", Page = "/projects", Email = "owner@example.com", SubmittedAt = T0.AddMinutes(1) }, Tenant);
        Send(new SupportReplyPostedV2 { ReplyId = reply, Message = "Rendering again now.", AuthorId = admin, AuthorEmail = "support@example.com", Email = "owner@example.com", PostedAt = T0.AddMinutes(2) }, Tenant);

        var answer = Doc(reply);
        Assert.That((answer.DocType, answer.TenantId, answer.Message, answer.SupportAuthorEmail, answer.SupportAuthorId),
            Is.EqualTo((DocTypes.SupportReply, Tenant, "Rendering again now.", "support@example.com", admin)), "one document per message, in the account's partition, the administrator on it");
        Assert.That((answer.CreatedAt, answer.Applies), Is.EqualTo(((DateTime?)T0.AddMinutes(2), T0.AddMinutes(2))));
        Assert.That(Doc(Tenant).DocType, Is.EqualTo(DocTypes.UserProfile), "the account's own document is untouched");
        Assert.That(Messages<SupportMessageChanged>().Select(m => (m.MessageId, m.Author, m.Event)).Last(), Is.EqualTo((reply, "support", nameof(SupportReplyPostedV2))), "the drawer is told as for any answer");
    }

    [Test]
    public void A_message_with_no_id_is_skipped()
    {
        Send(new IndividualOnboardedV1 { Email = "owner@example.com", License = "Beta", BillingStart = T0, Features = [] }, Tenant);
        Send(new FeedbackSubmittedV1 { Message = "no id", SubmittedAt = T0.AddMinutes(1) }, Tenant);
        Assert.That(Messages<SupportMessageChanged>(), Is.Empty);
    }

    [Test]
    public void A_card_carries_the_recipe_it_was_made_from()
    {
        const string card = "aaaaaaaa-0000-4000-8000-0000000000c1";
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Intro review", Purpose = "demo", StartedAt = T0 }, Project);
        Send(new CardRequestedV1
        {
            TenantId = Tenant, ProjectId = Project, AssetId = $"asset://clip/{card}", Look = "capsule",
            Title = "Set it up in a minute.", Subtitle = "The agent does the rest.", Kicker = "Synion tutorial",
            Brand = "Synion", Accent = "#6d28d9", LogoAssetId = "asset://image/bbbbbbbb-0000-4000-8000-000000000001",
            Width = 1280, Height = 720, StorageKey = $"{Tenant}/{Project}/clip/{card}", RequestedAt = T0.AddMinutes(1)
        }, card);

        var doc = Doc($"asset://clip/{card}");
        Assert.That((doc.Kind, doc.Source, doc.Status, doc.Look, doc.Name), Is.EqualTo(("clip", "designer", "pending", "capsule", "Set it up in a minute.")));
        var facts = Flat.Parse<CardFacts>(doc.CardJson)!;
        Assert.That((facts.Look, facts.Title, facts.Subtitle, facts.Kicker, facts.Brand, facts.Accent, facts.LogoAssetId),
            Is.EqualTo(("capsule", "Set it up in a minute.", "The agent does the rest.", "Synion tutorial", "Synion", "#6d28d9", "asset://image/bbbbbbbb-0000-4000-8000-000000000001")),
            "the whole recipe: without it a rendered card is a black box an agent cannot vary");
    }

    [Test]
    public void A_card_made_of_nothing_but_a_title_carries_no_empty_recipe_fields()
    {
        const string card = "aaaaaaaa-0000-4000-8000-0000000000c2";
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Intro review", Purpose = "demo", StartedAt = T0 }, Project);
        Send(new CardRequestedV1
        {
            TenantId = Tenant, ProjectId = Project, AssetId = $"asset://clip/{card}", Look = "broadside", Title = "Just a title",
            Subtitle = "", Kicker = "", Brand = "", Width = 1280, Height = 720,
            StorageKey = $"{Tenant}/{Project}/clip/{card}", RequestedAt = T0.AddMinutes(1)
        }, card);

        var facts = Flat.Parse<CardFacts>(Doc($"asset://clip/{card}").CardJson)!;
        Assert.That((facts.Subtitle, facts.Kicker, facts.Brand, facts.Accent, facts.LogoAssetId), Is.EqualTo(((string?)null, (string?)null, (string?)null, (string?)null, (string?)null)),
            "an empty string is not a fact: an absent field says the card was made without one");
        Assert.That(facts.Options, Is.Null, "and a card that adjusted nothing carries no options block: every decision was the look's own");
    }

    [Test]
    public void A_card_carries_the_adjustments_it_was_made_with_and_only_those()
    {
        const string card = "aaaaaaaa-0000-4000-8000-0000000000c3";
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Intro review", Purpose = "demo", StartedAt = T0 }, Project);
        Send(new CardRequestedV1
        {
            TenantId = Tenant, ProjectId = Project, AssetId = $"asset://clip/{card}", Look = "spotlight", Title = "Watch it happen.",
            Width = 1280, Height = 720, StorageKey = $"{Tenant}/{Project}/clip/{card}", RequestedAt = T0.AddMinutes(1),
            LogoPosition = "top-left", TextScale = 1.2
        }, card);

        var facts = Flat.Parse<CardFacts>(Doc($"asset://clip/{card}").CardJson)!;
        Assert.That(facts.Options, Is.Not.Null);
        Assert.That((facts.Options!.LogoPosition, facts.Options.TextScale), Is.EqualTo(("top-left", 1.2)));
        Assert.That((facts.Options.LogoScale, facts.Options.TextAlign, facts.Options.DurationSeconds), Is.EqualTo(((double?)null, (string?)null, (int?)null)),
            "what was not overridden stays absent: the look's own decision is not a value this card chose, and BasedOn must not copy one");
    }

    [Test]
    public void A_look_of_the_platforms_own_is_pending_then_ready_and_carries_the_brief_it_answered()
    {
        const string look = "b7c1d2e3-4f50-4a6b-8c9d-0e1f2a3b4c5d";
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Paper", Purpose = "tutorial", StartedAt = T0 }, Project);
        Send(new LookRequestedV1
        {
            TenantId = Tenant, ProjectId = Project, Name = "paper", Brief = "Cream paper and a thin rule, quiet and editorial.",
            StorageKey = $"{Tenant}/{Project}/look/{look}", PreviewKey = $"{Tenant}/{Project}/look/{look}.png",
            Accent = "#2563eb", RequestedAt = T0.AddSeconds(5)
        }, look);

        var pending = Doc(look);
        Assert.That((pending.DocType, pending.Status, pending.Name, pending.ProjectId, pending.Accent), Is.EqualTo((DocTypes.Look, "pending", "paper", Project, "#2563eb")));
        Assert.That(pending.StorageKey, Is.EqualTo($"{Tenant}/{Project}/look/{look}"), "the composition's bytes, in the platform-wide layout");
        var asked = Flat.Parse<LookFacts>(pending.LookJson)!;
        Assert.That((asked.Brief, asked.PreviewKey, asked.Headline), Is.EqualTo(("Cream paper and a thin rule, quiet and editorial.", $"{Tenant}/{Project}/look/{look}.png", (string?)null)));
        Assert.That(Doc(Project).UpdatedAt, Is.EqualTo(T0.AddSeconds(5)), "the project page lists what changed");

        Send(new LookDesignedV1 { Headline = "Cream paper with a thin rule.", Own = "Logo bottom-right, words centred, five seconds.", Bytes = 7_792, PreviewBytes = 80_375, Model = "gpt-4o", DesignedAt = T0.AddSeconds(60) }, look);
        var ready = Doc(look);
        Assert.That((ready.Status, ready.Bytes, ready.ReadyAt), Is.EqualTo(("ready", 7_792L, (DateTime?)T0.AddSeconds(60))));
        var made = Flat.Parse<LookFacts>(ready.LookJson)!;
        Assert.That((made.Headline, made.Own, made.Model), Is.EqualTo(("Cream paper with a thin rule.", "Logo bottom-right, words centred, five seconds.", "gpt-4o")));
        Assert.That(made.Brief, Is.EqualTo("Cream paper and a thin rule, quiet and editorial."), "the brief it answered is still there to read beside what it became");

        const string refused = "c8d2e3f4-5061-4b7c-9d0e-1f2a3b4c5d6e";
        Send(new LookRequestedV1 { TenantId = Tenant, ProjectId = Project, Name = "neon", Brief = "Neon on black.", StorageKey = "k", PreviewKey = "k.png", RequestedAt = T0 }, refused);
        Send(new LookDesignFailedV1 { Reason = "COMPOSITION_REFUSED: the engine rendered it and found 1 contrast error(s).", FailedAt = T0.AddSeconds(30) }, refused);
        Assert.That((Doc(refused).Status, Doc(refused).LastError), Is.EqualTo(("failed", (string?)"COMPOSITION_REFUSED: the engine rendered it and found 1 contrast error(s).")));
        Assert.That((Flat.Parse<HandlingFacts>(Doc(look).HandlingJson)!.Command, Flat.Parse<HandlingFacts>(Doc(look).HandlingJson)!.Status), Is.EqualTo(("design-look", Handlings.Completed)), "waited for like every command (Synion.Docs#83)");
        Assert.That(Flat.Parse<HandlingFacts>(Doc(refused).HandlingJson)!.Status, Is.EqualTo(Handlings.Failed));

        Assert.That(Messages<LookChanged>().Count(m => m.LookId == look), Is.EqualTo(2), "one push per look fact: the page follows without a reload");
        Assert.That(Messages<LookChanged>().Last(m => m.LookId == look).Status, Is.EqualTo("ready"));
    }

    [Test]
    public void Closing_an_account_takes_it_off_the_admin_list_closes_its_work_and_dates_every_file_now()
    {
        var closed = T0.AddDays(11);
        Send(new IndividualOnboardedV1 { License = "Beta", BillingStart = T0, LicenseExpiration = T0.AddYears(1), Features = [], Email = "e2e@example.com" }, Tenant);
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Ledgerline", Purpose = "demo", StartedAt = T0 }, Project);
        Send(new AssetImportedV1 { AssetId = "asset://image/aaaaaaaa-1111-4111-8111-111111111111", Kind = "image", ContentType = "image/png", Bytes = 100, StorageKey = "k/1", SourceUrl = "https://example.com/a.png", ReadyAt = T0 }, Project);

        Send(new FeedbackSubmittedV1 { FeedbackId = "fb-1", Email = "e2e@example.com", Message = "the lane said something", Page = "/projects", SubmittedAt = T0 }, Tenant);
        Send(new SupportReplyPostedV1 { ReplyId = "rep-1", Message = "and we answered", AuthorEmail = "support@synion.io", Email = "e2e@example.com", PostedAt = T0.AddHours(1) }, Tenant);

        Assert.That(Doc(Tenant).ClosedAt, Is.Null, "an account is open until it is closed");

        Send(new AccountClosedV1 { Reason = "test run cleanup", ClosedAt = closed }, Tenant, at: closed);

        var profile = Doc(Tenant);
        Assert.That(profile.ClosedAt, Is.EqualTo(closed), "closed: the admin list filters it out on this");
        Assert.That((profile.Hash, profile.ApiKeyLabel, profile.ApiKeyGeneratedAt), Is.EqualTo(((string?)null, string.Empty, (DateTime?)null)),
            "the key goes with it: a closed account must not keep spending");
        Assert.That(Doc(Project).Status, Is.EqualTo("archived"));

        var asset = Doc("asset://image/aaaaaaaa-1111-4111-8111-111111111111");
        Assert.That(asset.ExpiresAt, Is.EqualTo(closed),
            "due NOW, not in thirty days: closing is deliberate, and the janitor is what deletes");
        Assert.That(asset.PurgedAt, Is.Null,
            "and the projector deletes no bytes — dropping the record first would strand every file it names");
    }
}
