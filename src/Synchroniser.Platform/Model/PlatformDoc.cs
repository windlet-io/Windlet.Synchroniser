using Contracts;

namespace Synchroniser.Platform.Model;

/// <summary>The DocType discriminator: every entity of the studio lives in the SAME tenant index; readers partition by it.</summary>
public static class DocTypes
{
    public const string Project = "Project";
    /// <summary>One change a person made, in the account's partition (Synion.Docs#98): who sent which command, when, on which project and production.</summary>
    public const string Change = "Change";
    public const string Production = "Production";
    public const string Asset = "Asset";
    public const string Script = "Script";
    public const string Session = "Session";
    public const string UserProfile = "UserProfile";
    public const string Registration = "Registration";
    /// <summary>An administrator's agent asking for an admin key (Synion.Docs#93): the platform partition, like a Registration.</summary>
    public const string AdminRegistration = "AdminRegistration";
    /// <summary>An administrator and the key they hold, by the admin Hanko project's id: the platform partition.</summary>
    public const string Administrator = "Administrator";
    /// <summary>One render put on a video host (Synion.Publisher); id = the publication id (2026-09-10).</summary>
    public const string Publication = "Publication";
    /// <summary>One thing a person told us; id = the feedback id (2026-09-11).</summary>
    public const string Feedback = "Feedback";
    /// <summary>One answer of ours on that thread; id = the reply id (2026-09-11).</summary>
    public const string SupportReply = "SupportReply";
    /// <summary>One look of a platform's own, written from a brief and proved by the engine; id = the look id (design-look, 2026-09-12).</summary>
    public const string Look = "Look";
    /// <summary>One share link of a project (Synion.Accounting's Sharing); id = the share id the caller minted, in the tenant's partition (2026-09-15).</summary>
    public const string Share = "Share";
    /// <summary>
    /// Where a video link's short key leads (2026-10-01): id = the link id, in the PLATFORM's partition, because the public
    /// page must find the share without knowing the tenant. Written once and never changed; the Share document decides.
    /// </summary>
    public const string ShareLink = "ShareLink";
    /// <summary>
    /// How long one command took before (2026-10-08, Synion.Docs#83): id = history://{command}/{drawer}, in the PLATFORM's partition, because
    /// how long the studio takes is the same for every account. Only the Synchroniser reads it, to estimate a handling as it folds it.
    /// </summary>
    public const string HandlingHistory = "HandlingHistory";
    /// <summary>
    /// One person in a shared workspace (2026-10-14, Synion.Docs#94): id = member:{personId}, in the WORKSPACE's partition. The gates
    /// (the BaaS, the Api host, the hub) read this one document by id to let a person act on a workspace that is not their own.
    /// </summary>
    public const string Member = "Member";
    /// <summary>A workspace a person belongs to: id = membership:{workspaceId}, in the PERSON's partition — their list of workspaces.</summary>
    public const string Membership = "Membership";
    /// <summary>
    /// An invitation to a workspace: id = the invitation id, in the PLATFORM's partition, because it is found by the invited EMAIL (the person
    /// may not have an account yet) and by its workspace. Status pending | accepted | declined | cancelled | closed; expired is derived.
    /// </summary>
    public const string Invitation = "Invitation";
}

/// <summary>
/// The ONE document of the Synion read model (the DotQuant `Alert` pattern): one flat class for every entity, one index per
/// tenant (`{tenantId}-platform-dev`), `DocType` telling a project from an asset, a script, a session, the account profile
/// or a registration. Fields are the union of what each entity needs; a field another entity does not use stays at its
/// default. CRITICAL RULE: FLAT — no nested objects or lists; structured sub-data (a capture's steps, a narration's facts,
/// a script's scenes, the account's features) travels as one JSON-string field the Api parses.
/// Ids never collide across types: projects, scripts, sessions and registrations are UUIDs the agent minted, assets are
/// `asset://{kind}/{uuid}`, the profile's id is the tenant id.
/// </summary>
public class PlatformDoc : IDocument
{
    public string Id { get; set; } = string.Empty;
    public string DocType { get; set; } = string.Empty;
    /// <summary>The stream key the fact came from (the command's correlation).</summary>
    public string CorrelationId { get; set; } = string.Empty;
    /// <summary>The tenant that owns the document — for a registration, the tenant that approved it (null while pending).</summary>
    public string? TenantId { get; set; }
    /// <summary>When the last folded fact applied.</summary>
    public DateTime Applies { get; set; }

    // ── shared by several entities ──
    /// <summary>Project: active | archived (documents written before 2026-09-09 read draft = active). Production: draft | rendered | archived. Asset and script: pending | ready | failed. Session: pending | ready | dropped | expired (the site signed it out). Registration: pending | approved | denied | claimed.</summary>
    public string? Status { get; set; }
    /// <summary>Production, asset, script, session: the project they belong to.</summary>
    public string? ProjectId { get; set; }
    /// <summary>Asset (kind render): the production the render is of — made by the Renderer or brought in with adopt-render (2026-09-16); null for renders made before productions existed.</summary>
    public string? ProductionId { get; set; }
    /// <summary>
    /// Asset (kind capture, 2026-10-22, Sudio.Docs#140): the production the recording was asked for, or null. Not ProductionId: a
    /// capture stays the project's library, offered to every production, and is never dated or archived with this one.
    /// </summary>
    public string? ForProductionId { get; set; }
    /// <summary>
    /// Asset (kind rehearsal, 2026-10-22, Sudio.Docs#51): the board drawn from the walk once it is rehearsed, as the agent wrote it (title,
    /// style, cast, request, a step and its words per panel), flat; null for a rehearsal that only looks at pages.
    /// </summary>
    public string? BoardJson { get; set; }
    /// <summary>
    /// Asset (kind storyboard, 2026-10-22, Sudio.Docs#92): when the person wanted the film of the board. Top-level, so the film lane's list
    /// finds a board wanted today however long ago it was drawn; the lane carries it on for a day from then. Null = not wanted.
    /// </summary>
    public DateTime? FilmWantedAt { get; set; }
    /// <summary>Change: who sent the command — a person's id, an administrator's — and how: page | agent | admin. Never an email or a name.</summary>
    public string? SenderId { get; set; }
    public string? SenderKind { get; set; }
    /// <summary>Change: the command (StartProject, RenameProduction…) and the first event it raised.</summary>
    public string? CommandType { get; set; }
    public string? EventType { get; set; }
    public string? LastError { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public DateTime? ReadyAt { get; set; }
    public DateTime? ExpiresAt { get; set; }
    /// <summary>Asset: the janitor removed the bytes (after ExpiresAt); the document stays, the download is gone for good.</summary>
    public DateTime? PurgedAt { get; set; }
    public string? Email { get; set; }

    // ── Project (DocType Project: the platform) and Production (DocType Production: one video of it) ──
    public string? Name { get; set; }
    /// <summary>Production: what the video is for (tutorial, demo...). Project: legacy, from before productions.</summary>
    public string? Purpose { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? ArchivedAt { get; set; }
    /// <summary>Project: the brand kit (set-brand), what every production of the platform shares.</summary>
    public string? BaseUrl { get; set; }
    public string? Accent { get; set; }
    public string? LogoAssetId { get; set; }
    public string? Tagline { get; set; }
    public string? Address { get; set; }
    public string? Telephone { get; set; }
    /// <summary>The composition (production; a project only before 2026-09-09) / what the cut was made from (render asset): footage, music bed, look, script, narration take.</summary>
    public string? FootageAssetId { get; set; }
    /// <summary>Production (2026-10-22, Sudio.Docs#140): when its footage was last chosen, so the process manager never undoes a person's later choice.</summary>
    public DateTime? FootageChosenAt { get; set; }
    public string? MusicAssetId { get; set; }
    public string? Preset { get; set; }
    /// <summary>The production's own voice (2026-09-22, the hierarchy scene > production > account > the studio's): a profile's key, or a Synion voice name; both null = not said.</summary>
    public string? VoiceProfile { get; set; }
    public string? Voice { get; set; }
    public string? ScriptId { get; set; }
    public string? NarrationId { get; set; }
    /// <summary>Production: the card clip that opens the render (choose-intro), or null.</summary>
    public string? IntroAssetId { get; set; }
    /// <summary>
    /// Production: the film whose clips the cut keeps (choose-clips, 2026-10-08) and those clips, a JSON array of their indexes in
    /// panel order. Both null = never chosen: every clip of the newest film. A choice holds for its own film only.
    /// </summary>
    public string? CutFilmId { get; set; }
    public string? CutClipsJson { get; set; }
    /// <summary>
    /// Productions that have a READY render: true once the composition changed after it, so the newest render is no
    /// longer a cut of what the production now says (2026-09-11). Cleared by the next render. An agent that cannot see
    /// this has to compare timestamps it was never told to compare, and a person is handed a video of the old cut.
    /// </summary>
    public bool RendersStale { get; set; }
    /// <summary>
    /// Production: the revision of what a render of it would be cut from (2026-09-25), moved on by every composition event (the
    /// ones that set <see cref="RendersStale"/>) and by every revise-scene of its chosen script. Render asset: the revision the edge
    /// read when it copied the composition (RenderRequestedV2); null on a render requested before revisions existed. A render is
    /// a cut of its production as it stands exactly when the two are equal. The events that move it are fixed: a NEW kind of
    /// event may join them, an existing one never, or a replay renumbers every production against renders that cannot change.
    /// </summary>
    public int? Revision { get; set; }
    /// <summary>Renders: the size of the subtitle track stored beside the video under {storageKey}.srt; 0 or null = the cut had no words (2026-09-11).</summary>
    public long? CaptionsBytes { get; set; }
    /// <summary>Renders: the key of the still a video link's preview and players show (PosterMadeV1, 2026-10-01); null until one is made. The still is an image asset of its own whose SourceAssetId is the render.</summary>
    public string? PosterStorageKey { get; set; }
    /// <summary>Renders: the moment of the video the poster shows, in milliseconds (1 s when made, the person's when chosen: PosterChosenV1, 2026-10-16); null until there is one.</summary>
    public int? PosterAtMs { get; set; }
    /// <summary>Productions: every card the cut carries and where (place-card, 2026-09-11), in playing order, as flat JSON.</summary>
    public string? PlacementsJson { get; set; }
    /// <summary>Productions: the supporting assets in a named role (attach-asset, 2026-09-18) — one per role, the watermark the first — as flat JSON of <see cref="AttachmentEntry"/>.</summary>
    public string? AttachmentsJson { get; set; }
    /// <summary>Productions: what the render draws over the footage (set-overlays, 2026-09-11) — the scene's words, and a mark on the element its emphasisStep clicked.</summary>
    public bool Captions { get; set; }
    public bool Emphasis { get; set; }
    /// <summary>
    /// Productions: how the cut goes from scene to scene (set-transitions, 2026-10-16) — the production's transition and its length
    /// in ms (0 on a cut), and the scenes with their own (the one INTO each, by Index) as flat JSON of <see cref="SceneTransitionEntry"/>.
    /// All null = never set: the Renderer cuts as it always has. Transition null with a length = only scenes were given.
    /// </summary>
    public string? Transition { get; set; }
    public int? TransitionMs { get; set; }
    public string? SceneTransitionsJson { get; set; }
    /// <summary>Productions: the slow move on a picture (set-motion, 2026-10-16), and the scenes with their own as flat JSON of <see cref="SceneMotionEntry"/>. Null = never set.</summary>
    public string? Motion { get; set; }
    public string? SceneMotionsJson { get; set; }
    /// <summary>Productions: the brief (record-brief, 2026-09-16) — a JSON <see cref="BriefFacts"/>: the person's request, the agent's recap, the steering decisions. Null until recorded; the edge refuses a render without it.</summary>
    public string? BriefJson { get; set; }
    /// <summary>Productions: the production this one varies (start-production.BasedOn, 2026-09-16), or null.</summary>
    public string? BasedOn { get; set; }
    /// <summary>Productions (start-production.Variant, 2026-09-18): the client the video is for; Language and Audience reuse the fields below.</summary>
    public string? Client { get; set; }

    // ── Asset (DocType Asset) ──
    /// <summary>capture | image | audio | narration | clip | render | transcript | file | captions (a subtitle track brought in for an adopted render, 2026-09-18) | storyboard (a production's board, 2026-10-04) | rehearsal (a recording's walk with no video: steps, marks and frames, no file, 2026-10-04).</summary>
    public string? Kind { get; set; }
    /// <summary>Asset (kind file, 2026-09-16): the name the person gave the sample — what the target site's chooser shows during a walkthrough, and what the download is saved under.</summary>
    public string? FileName { get; set; }
    /// <summary>
    /// Asset (describe-asset, 2026-09-18): what it is to the people who use it. Name and Language reuse the fields above;
    /// Tags is THE ONE LIST KEPT AS A REAL ARRAY rather than *Json, because it is filtered on (list-assets?tag=) and a
    /// term query needs a keyword; Audience is who it was made for; ModuleKey is the stable slug a production names a
    /// module by, unique within the project.
    /// </summary>
    public string[]? Tags { get; set; }
    public string? Audience { get; set; }
    public string? ModuleKey { get; set; }
    /// <summary>Asset (kind transcript, 2026-09-16; kind captions, 2026-09-18): the asset these words belong to — its parent. When the parent's bytes go, the Api puts this asset on the purge as Derived; if one is ever missed, the AssetPurgedV1 fold brings this one's expiry forward.</summary>
    public string? SourceAssetId { get; set; }
    /// <summary>Transcripts: language, audio length, segment and character counts — a JSON <see cref="TranscriptFacts"/>. The words are in storage, never here.</summary>
    public string? TranscriptJson { get; set; }
    /// <summary>
    /// Storyboards (2026-10-04): the board as a person reads it — a JSON <see cref="StoryboardFacts"/>: the title, who draws it
    /// with which model, the style, whether Synion's supervisor still drives it, the counts, and every panel in order with the
    /// words printed under it, its state, and its picture's key, size and image asset, or the reason it has none. The Api signs
    /// each ready panel's picture at read time.
    /// </summary>
    public string? StoryboardJson { get; set; }
    /// <summary>
    /// A storyboard that drew no panel (2026-10-09): a change of words, a move or a removal, every picture copied. The day's boards a design
    /// is held to (boardsPerDay) count the boards that drew; null on every other document.
    /// </summary>
    public bool? DrawsNothing { get; set; }
    /// <summary>
    /// A production's film (2026-10-08, Synion.Docs#60), as a JSON <see cref="FilmFacts"/>: the keyframe board it is shot from, the model,
    /// and every clip in order with its words, its length, its state and its clip asset. The Api signs each ready clip at read time.
    /// </summary>
    public string? FilmJson { get; set; }
    /// <summary>
    /// What the person waits for (2026-10-08, Synion.Docs#83): the handling of the command that made this document, as a JSON
    /// <see cref="HandlingFacts"/> — its steps in order, when a check last read it still going, and how long the rest is likely to take.
    /// Null on a document from before it.
    /// </summary>
    public string? HandlingJson { get; set; }
    /// <summary>A script's newest voice take (narrate-script, 2026-10-15, Sudio.Docs#115): its NarrationId, and its handling, FLAT, apart from the writer's.</summary>
    public string? TakeId { get; set; }
    public string? TakeHandlingJson { get; set; }
    /// <summary>HandlingHistory: the finished runs, a JSON list of <see cref="HandlingRun"/>, newest last.</summary>
    public string? HistoryJson { get; set; }
    /// <summary>Asset (kind clip, source designer): the look the card was set in; its title is in Name.</summary>
    public string? Look { get; set; }
    /// <summary>
    /// Asset (kind clip): the WHOLE recipe the card was made from — a JSON <see cref="CardFacts"/> (look, title,
    /// subtitle, kicker, brand, accent, logo). Without it a rendered card is a black box: an agent cannot tell two
    /// cards apart, show a person the choice, or change one thing without re-sending everything blind (2026-09-11).
    /// </summary>
    public string? CardJson { get; set; }

    // ── Look (DocType Look): a design system of this platform's own, written from a brief (design-look, 2026-09-12) ──
    /// <summary>
    /// The look as a person reads it — a JSON <see cref="LookFacts"/> (the brief it was asked for in, the writer's
    /// headline and the decisions it makes for itself, the look it reshapes, the frame that proves it). Flat, like
    /// every other list or object in this document; its name is in Name, its state in Status and its composition
    /// under StorageKey.
    /// </summary>
    public string? LookJson { get; set; }
    /// <summary>upload | import | capturer | generator | renderer. A render with source upload was brought in as-is (adopt-render).</summary>
    public string? Source { get; set; }
    public string? ContentType { get; set; }
    /// <summary>Asset: its bytes in storage. A storyboard keeps none of its own: each drawn panel is an image asset carrying its bytes, so storage is counted once (2026-10-04).</summary>
    public long Bytes { get; set; }
    public string? StorageKey { get; set; }
    /// <summary>The signed PUT URL, only while the upload is pending and unexpired (the Api serves it to the requester only).</summary>
    public string? UploadUrl { get; set; }
    public DateTime? UploadUrlExpiresAt { get; set; }
    public string? SourceUrl { get; set; }
    public int? DurationSeconds { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    /// <summary>Uploads and imports (2026-09-18): whether the bytes carry an audio stream, as the Composer's prober read it. Null = not measured.</summary>
    public bool? HasAudio { get; set; }
    /// <summary>Captures: the script as run and, once recorded, each step's mark — a JSON array of <see cref="StepEntry"/>. Since 2026-09-18, also an UPLOADED recording's, from the caller's own recorder; since 2026-10-04 a REHEARSAL's, the same shape.</summary>
    public string? StepsJson { get; set; }
    /// <summary>Captures: the newest READY proof sheet of this recording's marks (proof-marks, 2026-09-18) — an image asset whose SourceAssetId is this capture. Null until one is made.</summary>
    public string? ProofAssetId { get; set; }
    /// <summary>Uploaded recordings (2026-09-18): how many declared steps fell past the measured end and were dropped when the bytes landed. Null = none, or not an upload with steps.</summary>
    public int? StepsDropped { get; set; }
    /// <summary>Narrations: which take, script and scene, the words, the length — a JSON <see cref="NarrationFacts"/>.</summary>
    public string? NarrationJson { get; set; }
    /// <summary>Narrations: the characters converted to voice (the billing unit), FLAT so the account's activity can sum it (2026-09-10).</summary>
    public int? Characters { get; set; }
    /// <summary>Narrations: the characters the provider was ACTUALLY asked to convert — the scene's, or 0 when its audio was copied (2026-09-22). FLAT for the activity's sum. Null on takes from before (billed whole).</summary>
    public int? CharactersBilled { get; set; }
    /// <summary>Narrations: the speech's identity, FLAT (`audioHash.keyword`) so the edge finds the same speech already made ANYWHERE IN THE TENANT (2026-09-22).</summary>
    public string? AudioHash { get; set; }
    /// <summary>Narrations: who spoke it (2026-10-07, Synion.Docs#11), FLAT (`speechProvider.keyword`) so the activity splits a month's characters by provider. Set when the speech is ready; null on narrations folded before it existed.</summary>
    public string? SpeechProvider { get; set; }
    /// <summary>
    /// Narrations: this one is a VOICE PREVIEW (2026-09-22, preview-voice) — one sentence asked of a voice before a script was
    /// bought, belonging to no script. It is a narration in every other way, so a take that speaks those words copies it.
    /// </summary>
    public bool? Preview { get; set; }
    public int? SceneCount { get; set; }

    // ── Script (DocType Script) ──
    public string? CaptureId { get; set; }
    /// <summary>DATA written by the director.</summary>
    public string? Intent { get; set; }
    public string? Language { get; set; }
    public string? Tone { get; set; }
    /// <summary>A JSON array of <see cref="SceneEntry"/>.</summary>
    public string? ScenesJson { get; set; }
    /// <summary>
    /// Scripts: the productions that chose this one (a JSON array of ids, 2026-09-25), so that a revised scene moves each one's
    /// revision on. Read BY ID, which the catch-up cache answers where a search would not. Never cleared: a production that
    /// chose another script since is skipped when read.
    /// </summary>
    public string? ChosenByJson { get; set; }

    // ── Session (DocType Session) ──
    public string? Origin { get; set; }
    /// <summary>The human's room link, only while the room is open; the Api serves it to the signed-in owner only.</summary>
    public string? RoomUrl { get; set; }
    public DateTime? RequestedAt { get; set; }
    public DateTime? RoomExpiresAt { get; set; }
    public DateTime? DroppedAt { get; set; }
    /// <summary>When a walk found the site had signed the session out (Sudio.Docs#123); its Status is then expired.</summary>
    public DateTime? SignedOutAt { get; set; }

    // ── UserProfile (DocType UserProfile, id = tenant id) ──
    public string? LicenseName { get; set; }
    public DateTime? BillingStart { get; set; }
    public DateTime? LicenseExpiration { get; set; }
    /// <summary>A JSON array of strings.</summary>
    public string? FeaturesJson { get; set; }
    public DateTime? ApiKeyGeneratedAt { get; set; }
    /// <summary>SHA-256 hex of the current API key. Never leaves the API.</summary>
    public string? Hash { get; set; }
    /// <summary>Who the current key was issued to (an agent's label), empty for an account-page key.</summary>
    public string? ApiKeyLabel { get; set; }

    /// <summary>Set on an account that has been closed: it leaves the admin list and its files are due for removal.</summary>
    public DateTime? ClosedAt { get; set; }
    public string? ClosedReason { get; set; }

    // ── UserProfile: the YouTube channel (Accounting, 2026-09-10) ──
    public string? YouTubeChannelId { get; set; }
    public string? YouTubeChannelTitle { get; set; }
    public DateTime? YouTubeConnectedAt { get; set; }
    /// <summary>The refresh token, AES-256-GCM under ENCRYPTION_KEY. The Api copies it into publish-to-youtube at the edge; NEVER serves it.</summary>
    public string? YouTubeTokenCiphertext { get; set; }
    public string? YouTubePrivacy { get; set; }
    public string? YouTubeCategoryId { get; set; }

    /// <summary>The account's own model provider keys (2026-09-13), FLAT: a JSON object provider → {Ciphertext, Hint, SetAt}. The ciphertext
    /// is AES-256-GCM under ENCRYPTION_KEY; the Api copies it onto draft-script / narrate-script / design-look at the edge and NEVER serves it.</summary>
    public string? ModelProviderKeysJson { get; set; }
    /// <summary>The organisation's voice profiles (2026-09-22), FLAT: a JSON object key → VoiceProfileEntry. Configuration, served whole; never a credential.</summary>
    public string? VoiceProfilesJson { get; set; }
    /// <summary>The account's default voice (2026-09-22): a profile's key, or a Synion voice name; both null = the studio's voice speaks when nothing finer says.</summary>
    public string? DefaultVoiceProfile { get; set; }
    public string? DefaultVoice { get; set; }
    /// <summary>The account's default project (2026-10-15, Sudio.Docs#66): the guided start uses it without asking; null = ask.</summary>
    public string? DefaultProjectId { get; set; }
    /// <summary>
    /// The account's own settings of a feature (2026-10-04), FLAT: a JSON object feature → name → value as text
    /// (`{"storyboards":{"maxPanels":"60"}}`). Only what the account set: a cleared setting leaves, a feature left with none leaves,
    /// and the Api answers the default for whatever is absent. The catalogue and the bounds are the Api's, never this document's.
    /// </summary>
    public string? FeatureSettingsJson { get; set; }

    // ── Feedback / SupportReply (one document per message, id = the message id; the account is TenantId) ──
    /// <summary>DATA a person wrote, or our answer to them. Rendered escaped, never obeyed.</summary>
    public string? Message { get; set; }
    /// <summary>Feedback: the route they were on when they wrote (a path, never a query string).</summary>
    public string? Page { get; set; }
    /// <summary>Feedback: what was true at that moment — a JSON object of plain key/value pairs (page title, entity in view, build, viewport, look, live connection).</summary>
    public string? ContextJson { get; set; }
    /// <summary>Feedback: what they did just before — a JSON array of strings, oldest first.</summary>
    public string? TrailJson { get; set; }
    /// <summary>SupportReply: who on our side wrote it. Internal: the person is answered by "Synion".</summary>
    public string? SupportAuthorEmail { get; set; }
    /// <summary>SupportReply: the administrator who answered (the admin Hanko project's id), when an administrator did rather than the platform credential.</summary>
    public string? SupportAuthorId { get; set; }

    // ── Publication (DocType Publication, id = the publication id; Name = the title, Status pending | published | failed) ──
    /// <summary>Publication: the render published (asset://render/…). Asset (kind render): the host's page once published.</summary>
    public string? AssetId { get; set; }
    public string? Destination { get; set; }
    public string? ChannelId { get; set; }
    /// <summary>Publication: the text published with the video. Asset (2026-10-16, describe-asset): what it shows or is for, in the person's words.</summary>
    public string? Description { get; set; }
    /// <summary>A JSON array of strings.</summary>
    public string? TagsJson { get; set; }
    public string? Privacy { get; set; }
    public string? CategoryId { get; set; }
    public DateTime? PublishAt { get; set; }
    /// <summary>The host's id of the video and its page (publication once published; the render asset too, so a row links out).</summary>
    public string? ExternalId { get; set; }
    public string? ExternalUrl { get; set; }

    // ── Share (DocType Share, id = the share id; ProjectId, Status live | revoked, CreatedAt, ExpiresAt — expired is DERIVED by readers) ──
    // A production's video link (2026-10-01) is a Share with Kind "production", ProductionId and LinkId, and no ExpiresAt.
    /// <summary>Share: the owner's note on who the link is for. DATA, rendered escaped; the Api never serves it to the guest.</summary>
    public string? Label { get; set; }
    public DateTime? RevokedAt { get; set; }
    /// <summary>Share (kind production) and ShareLink: the lookup half of the video link's key — a hash of the production and the share, which opens nothing without the signature the Api adds at read time.</summary>
    public string? LinkId { get; set; }
    /// <summary>ShareLink: the share the link id leads to.</summary>
    public string? ShareId { get; set; }
    /// <summary>Share: where its link was sent by email and when (Sudio.Docs#8), oldest first, as one flat JSON field (a list of <see cref="ShareSendEntry"/>). The owner's own data: the Api serves it to their reads only, never to a guest.</summary>
    public string? SentToJson { get; set; }
    /// <summary>Share: the last send the mail provider refused for good — the address and the provider's status only; null once a later send is taken.</summary>
    public string? LastSendError { get; set; }

    // ── Registration (DocType Registration, id = the registration id = the device code, platform partition) ──
    public string? UserCode { get; set; }
    public string? AgentLabel { get; set; }
    public DateTime? ApprovedAt { get; set; }
    public DateTime? DeniedAt { get; set; }
    public DateTime? ClaimedAt { get; set; }
    /// <summary>AdminRegistration: the administrator who decided it; Administrator: themselves.</summary>
    public string? AdminId { get; set; }

    // ── Shared workspaces (2026-10-14, Synion.Docs#94) ──
    /// <summary>UserProfile of a workspace's account, Member, Membership: the person who owns the workspace.</summary>
    public string? OwnerId { get; set; }
    /// <summary>Member, Membership, Invitation: the workspace (also the TenantId of a Member or an Invitation).</summary>
    public string? WorkspaceId { get; set; }
    /// <summary>Member, Membership: the person (their account's tenant id).</summary>
    public string? MemberId { get; set; }
    /// <summary>Member, Membership: owner | member.</summary>
    public string? Role { get; set; }
    /// <summary>Invitation: the member who invited, and their email as their account gave it.</summary>
    public string? InvitedBy { get; set; }
    public string? InvitedByEmail { get; set; }
    /// <summary>Invitation: when its email was accepted by the mail provider, or why it was refused for good (the provider's status only).</summary>
    public DateTime? EmailedAt { get; set; }
    public string? EmailError { get; set; }
}

/// <summary>One send of a share's link by email (Sudio.Docs#8), inside SentToJson: the address, when the mail provider took it, and the command that asked (so a redelivered fact lands once).</summary>
public class ShareSendEntry
{
    public string Email { get; set; } = string.Empty;
    public DateTime At { get; set; }
    public string SendId { get; set; } = string.Empty;
}

// ── JSON payloads (never mapped by Elasticsearch: they travel inside a string field) ──

public class StepEntry
{
    public int Index { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string? Text { get; set; }
    public string? Label { get; set; }
    public string? Url { get; set; }
    public int? AtMs { get; set; }
    public StepBoxEntry? Box { get; set; }
    public string? PageTitle { get; set; }
    public string? PageUrl { get; set; }
    public List<string>? Headings { get; set; }
    /// <summary>What the page offered to click after the step (2026-10-04): the texts of its visible links and buttons.</summary>
    public List<string>? Clickable { get; set; }
    public string? FrameAssetId { get; set; }
    /// <summary>upload steps (2026-09-16): the library file the step handed to the site.</summary>
    public string? FileAssetId { get; set; }
}

public class StepBoxEntry
{
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
}

/// <summary>What a card was made from: the recipe behind a rendered clip, carried on CardRequestedV1.</summary>
/// <summary>One card of a production's cut, inside PlacementsJson.</summary>
/// <summary>One provider's key on the account document (inside ModelProviderKeysJson): the ciphertext the edge copies, the hint the page shows.</summary>
public class ModelProviderKeyEntry
{
    public string Ciphertext { get; set; } = string.Empty;
    public string Hint { get; set; } = string.Empty;
    public DateTime SetAt { get; set; }
    /// <summary>The credential's STATE (2026-09-22): the last KEY-level code a provider answered this key with (PROVIDER_KEY_INVALID, PROVIDER_KEY_REVOKED, PROVIDER_QUOTA_EXCEEDED, PROVIDER_KEY_MISSING, PROVIDER_KEY_UNREADABLE), cleared by the next success — so null = not refused since the last successful call (or never used).</summary>
    public string? LastFailure { get; set; }
    public DateTime? LastFailureAt { get; set; }
    /// <summary>When the key last spoke successfully; null = never used yet.</summary>
    public DateTime? LastOkAt { get; set; }
}

/// <summary>A production's brief, whole: what was asked, what the agent made of it, and how it was steered.</summary>
public class BriefFacts
{
    public string Request { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public DateTime RecordedAt { get; set; }
    public List<BriefDecisionEntry> Decisions { get; set; } = [];
    /// <summary>The video's target length in seconds (BriefRecordedV2, Sudio.Docs#127); null when none was asked, and on a V1 brief.</summary>
    public int? TargetSeconds { get; set; }
}

public class BriefDecisionEntry
{
    public DateTime At { get; set; }
    public string Text { get; set; } = string.Empty;
}

/// <summary>One supporting asset of a production and the role the render gives it, inside AttachmentsJson.</summary>
public class AttachmentEntry
{
    public string Role { get; set; } = string.Empty;
    public string AssetId { get; set; } = string.Empty;
    public string Corner { get; set; } = string.Empty;
    public double Scale { get; set; }
    public double Opacity { get; set; }
}

/// <summary>One scene's own transition, inside SceneTransitionsJson: the one INTO the scene at Index, 0 ms on a cut.</summary>
public class SceneTransitionEntry
{
    public int Index { get; set; }
    public string Transition { get; set; } = string.Empty;
    public int DurationMs { get; set; }
}

/// <summary>One scene's own motion, inside SceneMotionsJson.</summary>
public class SceneMotionEntry
{
    public int Index { get; set; }
    public string Motion { get; set; } = string.Empty;
}

public class PlacedCardEntry
{
    public string AssetId { get; set; } = string.Empty;
    public string At { get; set; } = string.Empty;
    public int? SceneIndex { get; set; }
    /// <summary>The opening card carries the voice (2026-09-17): the first sentence starts under it. False on every card placed before that.</summary>
    public bool VoiceFromStart { get; set; }
}

public class CardFacts
{
    public string Look { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? Subtitle { get; set; }
    public string? Kicker { get; set; }
    public string? Brand { get; set; }
    public string? Accent { get; set; }
    public string? LogoAssetId { get; set; }
    /// <summary>What the agent adjusted away from the look's own decisions; null when it adjusted nothing (2026-09-11).</summary>
    public CardOptionFacts? Options { get; set; }
}

/// <summary>
/// The adjustments a card was made with. Only what was OVERRIDDEN is here: a null field means the look's own decision
/// stood, which is what an agent has to know to vary the card (BasedOn copies exactly these).
/// </summary>
public class CardOptionFacts
{
    public string? LogoPosition { get; set; }
    public double? LogoScale { get; set; }
    public string? TextAlign { get; set; }
    public double? TextScale { get; set; }
    public int? DurationSeconds { get; set; }
}

/// <summary>
/// What a look of a platform's own is, beside its name and its state: why it exists (the brief), what the writer
/// says it is, what it decides for itself (which is what design-card's Options would be overriding), the look it
/// reshapes, and where the frame that proves it lies.
/// </summary>
public class LookFacts
{
    public string Brief { get; set; } = string.Empty;
    public string? Headline { get; set; }
    public string? Own { get; set; }
    public string? Accent { get; set; }
    public string? BasedOn { get; set; }
    public string? PreviewKey { get; set; }
    /// <summary>Which model wrote it: a change of writer is readable in the record rather than a mystery in the design.</summary>
    public string? Model { get; set; }
}

public class NarrationFacts
{
    public string NarrationId { get; set; } = string.Empty;
    public string ScriptId { get; set; } = string.Empty;
    public int SceneIndex { get; set; }
    public string Voice { get; set; } = string.Empty;
    public string Language { get; set; } = "en";
    public string Text { get; set; } = string.Empty;
    public int Characters { get; set; }
    public int? DurationMs { get; set; }
    /// <summary>Who spoke this scene (2026-09-22): openai | elevenlabs | …; null before then.</summary>
    public string? Provider { get; set; }
    /// <summary>The organisation's profile the take named (its key), the provider's voice id and model — null for a Synion voice.</summary>
    public string? Profile { get; set; }
    public string? VoiceId { get; set; }
    public string? Model { get; set; }
    /// <summary>The speech's identity (2026-09-22): provider, language, words, voice, model, format and tuning in one hash.</summary>
    public string? AudioHash { get; set; }
    /// <summary>What the provider was asked to convert for this scene: Characters, or 0 when the audio was copied. Null on takes from before.</summary>
    public int? CharactersBilled { get; set; }
    /// <summary>The narration asset this scene's audio was copied from, when it was.</summary>
    public string? ReusedFrom { get; set; }
}

/// <summary>One voice profile on the account document (inside VoiceProfilesJson): the organisation's decisions, whether a person approved them, and when.</summary>
public class VoiceProfileEntry
{
    public string Key { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public string VoiceId { get; set; } = string.Empty;
    public string? ModelId { get; set; }
    public string? OutputFormat { get; set; }
    public Dictionary<string, string> Settings { get; set; } = new();
    public List<string> Languages { get; set; } = [];
    public string? Purpose { get; set; }
    /// <summary>draft | approved — only an approved profile is voiced.</summary>
    public string Status { get; set; } = "draft";
    public DateTime SetAt { get; set; }
    public DateTime? ApprovedAt { get; set; }
}

/// <summary>What a transcript is, without its words: the language heard, the audio minutes spent, how many timed segments and characters the document holds.</summary>
public class TranscriptFacts
{
    public string Language { get; set; } = "und";
    public int? DurationMs { get; set; }
    /// <summary>How much of it the provider heard, and was paid for (2026-10-16, Sudio.Docs#30): its silences are not sent. Null = everything (a transcript made before).</summary>
    public int? HeardMs { get; set; }
    public int Segments { get; set; }
    public int Characters { get; set; }
}

/// <summary>
/// One command's handling as the person waits for it (2026-10-08, Synion.Docs#83): running until its ending event (completed or failed),
/// every event it raised as a step, the latest reading of a check that found it still going, and the estimate read at the latest fact.
/// </summary>
public class HandlingFacts
{
    /// <summary>The command, as the agent sends it: design-storyboard.</summary>
    public string Command { get; set; } = string.Empty;
    /// <summary>The kind of run it is compared with (a transcript read from a subtitle track, or heard); null = one kind. Decided when it began, so its end keeps the run under the same.</summary>
    public string? Shape { get; set; }
    /// <summary>How many parts it ends after, when it ends with the last of them (a voice take: its scenes); null = it ends with its own event.</summary>
    public int? Planned { get; set; }
    /// <summary>The size its run is compared by, when its end cannot work it out again (a voice take: hundreds of characters); null = the end's own.</summary>
    public int? Size { get; set; }
    /// <summary>running | completed | failed.</summary>
    public string Status { get; set; } = "running";
    public DateTime StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    public List<HandlingStep> Steps { get; set; } = [];
    /// <summary>The latest check that read it still going, newer than the last step; null once a step came after it.</summary>
    public HandlingStill? Still { get; set; }
    public HandlingEstimate? Estimate { get; set; }
}

/// <summary>One step: the event that told it (its name, the version and all), when, and the panel it is about.</summary>
public class HandlingStep
{
    public string Event { get; set; } = string.Empty;
    public DateTime At { get; set; }
    public int? Index { get; set; }
    /// <summary>What runs are compared by: the event's name, or the k-th panel to settle (panel#k) and the cast sheet (sheet), whichever way they settled.</summary>
    public string? Key { get; set; }
}

/// <summary>What a check read when nothing else was told: the still event, and when.</summary>
public class HandlingStill
{
    public string Event { get; set; } = string.Empty;
    public DateTime At { get; set; }
}

/// <summary>
/// How long the rest is likely to take, read at <see cref="At"/> from <see cref="Runs"/> finished runs of the same command and drawer:
/// the whole times' middle and longest, and what is left (null and <see cref="Longer"/> once this one is past all the runs it is like).
/// </summary>
public class HandlingEstimate
{
    public DateTime At { get; set; }
    public int Runs { get; set; }
    public int TypicalSeconds { get; set; }
    public int UpToSeconds { get; set; }
    public int? RemainingSeconds { get; set; }
    public bool Longer { get; set; }
}

/// <summary>One finished run: its shape (a storyboard: sheet when the studio drew the people first), its size (the panels), its time and its steps' times, in seconds from the start.</summary>
public class HandlingRun
{
    /// <summary>When its handling began (the command's first event): which run it is, so a replay of the same events keeps it once. Null on runs kept before.</summary>
    public DateTime? StartedAt { get; set; }
    public string Shape { get; set; } = string.Empty;
    public int Size { get; set; }
    public int Seconds { get; set; }
    public List<HandlingRunStep> Steps { get; set; } = [];
}

public class HandlingRunStep
{
    public string Key { get; set; } = string.Empty;
    public int At { get; set; }
}

/// <summary>A change of panels (2026-10-09): the command, the board changed by its storyboard id, and how many panels the change drew.</summary>
public class StoryboardChangeFacts
{
    public string Kind { get; set; } = string.Empty;
    public string? From { get; set; }
    public int Draws { get; set; }
}

/// <summary>A storyboard, whole (2026-10-04): its title, who draws it, the style, the supervisor's flag, the counts, and the panels in order.</summary>
public class StoryboardFacts
{
    public string Title { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public StoryboardStyleFacts Style { get; set; } = new();
    /// <summary>True while Synion's supervisor checks the provider's jobs; false once the board completed or failed.</summary>
    public bool Supervised { get; set; }
    /// <summary>True when the board was drawn from a description, at the person's asking, and no panel names a frame; false when its panels are drawn from stills of the real pages.</summary>
    public bool Imagined { get; set; }
    /// <summary>True when the person asked for the board in the realistic preset (Synion.Docs#59): drawn in pencil, its keyframes made from it once it is ready.</summary>
    public bool KeyframesWanted { get; set; }
    /// <summary>True when the person wants the film of the board (Sudio.Docs#92): its keyframes, the film and the cut follow by themselves.</summary>
    public bool FilmWanted { get; set; }
    public int Drawn { get; set; }
    public int Failed { get; set; }
    public List<StoryboardPanelEntry> Panels { get; set; } = [];
    /// <summary>The recurring people, described once (2026-10-05, #52); null when the design named none, or on a board from before the sheet.</summary>
    public string? Cast { get; set; }
    /// <summary>The cast drawn once as a sheet, or the picture the person brought instead; null when none.</summary>
    public StoryboardCastSheetFacts? CastSheet { get; set; }
    /// <summary>
    /// The pencil board this board's keyframes were made from (2026-10-08, Synion.Docs#59), by its storyboard id; null on a board designed
    /// itself. A keyframe board's cast sheet is the picture that gave its people: the person's photo, or the photograph made from the pencil sheet.
    /// </summary>
    public string? DerivedFrom { get; set; }
    /// <summary>
    /// The change of panels this board is (2026-10-09): the command (write-panels, draw-panels, move-panel, remove-panel, add-panel), the
    /// board it changes and how many panels it drew; null on a board designed whole.
    /// </summary>
    public StoryboardChangeFacts? Change { get; set; }
    /// <summary>When the person approved the board as a whole, and who (the sender's id, Synion.Docs#98); null when not approved (Sudio.Docs#127).</summary>
    public DateTime? ApprovedAt { get; set; }
    public string? ApprovedBy { get; set; }
    /// <summary>
    /// How many times its panels were changed in place (2026-10-23, Sudio.Docs#144), and when last: what a reader asks to know whether the
    /// board changed since it read it. 0 and null on a board never changed.
    /// </summary>
    public int Revision { get; set; }
    public DateTime? ChangedAt { get; set; }
    /// <summary>The panels the drawing under way draws, when it is a change's (panels drawn again, a panel added): what its run is measured by; null otherwise.</summary>
    public int? Drawing { get; set; }
}

/// <summary>
/// The cast sheet (2026-10-05, #52): pending while its job is at the provider (the panels wait), ready once drawn (its picture an image
/// asset made from the board, as a panel's is), given when the person brought it (AssetId names their image), failed with the Generator's
/// reason (the panels then followed the cast's words), purged once its picture was removed.
/// </summary>
public class StoryboardCastSheetFacts
{
    public string Status { get; set; } = "pending";
    public string? StorageKey { get; set; }
    public string? ContentType { get; set; }
    public long? Bytes { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public string? AssetId { get; set; }
    public string? Reason { get; set; }
}

/// <summary>Exactly one of a preset, the person's directions, or their sample images — counted; the images are the person's own assets.</summary>
public class StoryboardStyleFacts
{
    public string? Preset { get; set; }
    public string? Directions { get; set; }
    public int Samples { get; set; }
}

/// <summary>
/// <summary>A film (2026-10-08, Synion.Docs#60): shot by the studio from a ready keyframe board, one clip per keyframe.</summary>
public class FilmFacts
{
    public string Title { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    /// <summary>quick | fine.</summary>
    public string Quality { get; set; } = string.Empty;
    /// <summary>The keyframe board the clips start from, by its storyboard id.</summary>
    public string? DerivedFrom { get; set; }
    /// <summary>True while storyboard-pm checks the shoot; false once it completed or failed.</summary>
    public bool Supervised { get; set; }
    public int Shot { get; set; }
    public int Failed { get; set; }
    public List<FilmClipEntry> Clips { get; set; } = [];
    /// <summary>The earlier film this one shot the missing clips of (2026-10-08); null = a film of its own.</summary>
    public string? BasedOn { get; set; }
}

/// <summary>One clip of a film: its keyframe's words, how long it was asked to last, its state, and once shot its MP4 and clip asset.</summary>
public class FilmClipEntry
{
    public int Index { get; set; }
    /// <summary>Copied from the earlier film, not shot by this one (2026-10-08): its time is no measure of a shoot.</summary>
    public bool Kept { get; set; }
    public string Shows { get; set; } = string.Empty;
    public string? Words { get; set; }
    public string? Camera { get; set; }
    public double Seconds { get; set; }
    /// <summary>pending | ready | failed | purged.</summary>
    public string Status { get; set; } = "pending";
    public string? StorageKey { get; set; }
    public string? ContentType { get; set; }
    public long? Bytes { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public long? DurationMs { get; set; }
    public string? Reason { get; set; }
    /// <summary>The clip asset it is (`asset://clip/{uuid}`, made FROM the film): what the Renderer cuts and the janitor purges.</summary>
    public string? AssetId { get; set; }
}

/// <summary>
/// One panel, 0-based by its position: what it shows and the words printed under it (Words, Camera, Timing are never drawn),
/// its state, and its picture once drawn — or the Generator's `CODE: detail` when it will not be.
/// </summary>
public class StoryboardPanelEntry
{
    /// <summary>Its position on the page, 0-based: renumbered when a panel is moved, removed or added (Sudio.Docs#144).</summary>
    public int Index { get; set; }
    /// <summary>
    /// Its place on the board (2026-10-23, Sudio.Docs#144): where it stood at the start, or the next place never used for a panel added;
    /// what the Generator's events name it by. Null on a board never changed since before it: the place is then the position.
    /// </summary>
    public int? Slot { get; set; }
    /// <summary>Its stable id (name-based on the board and its place): what a page keys it by and an agent names it by. Null on a board from before it.</summary>
    public string? PanelId { get; set; }
    /// <summary>How many times its picture was drawn again: 0 the first drawing. Its picture's key and image asset are this revision's own.</summary>
    public int Revision { get; set; }
    public string Shows { get; set; } = string.Empty;
    public string? Words { get; set; }
    public string? Camera { get; set; }
    public string? Timing { get; set; }
    /// <summary>What holds from the panel before it (2026-10-09): where the main character is and faces, what they hold, the place. Null when it says none.</summary>
    public string? Continuity { get; set; }
    /// <summary>What the panel is to the viewer (Sudio.Docs#128): explain or act; null when not said.</summary>
    public string? Role { get; set; }
    /// <summary>The module it belongs to (Sudio.Docs#128): panels sharing it are shown, moved and removed together; null when none.</summary>
    public string? Module { get; set; }
    /// <summary>pending | ready | failed | purged (its picture was removed: the words stay, the key goes).</summary>
    public string Status { get; set; } = "pending";
    /// <summary>Where the picture is (or will be) stored; null once its picture is purged.</summary>
    public string? StorageKey { get; set; }
    public string? ContentType { get; set; }
    public long? Bytes { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public string? Reason { get; set; }
    /// <summary>Drawn panels: the image asset the picture is (`asset://image/{uuid}`, made FROM the storyboard) — what retention dates and the janitor purges.</summary>
    public string? AssetId { get; set; }
    /// <summary>The still the panel is drawn FROM (`asset://image/{uuid}`: a step's frame of a rehearsal or a recording, or the person's own image); null on an imagined board.</summary>
    public string? FrameAssetId { get; set; }
    /// <summary>Where that still was taken, when it is a step's frame; null otherwise.</summary>
    public string? PageUrl { get; set; }
    public string? PageTitle { get; set; }
    /// <summary>When the person approved this panel, and who (the sender's id); null when not approved (Sudio.Docs#127).</summary>
    public DateTime? ApprovedAt { get; set; }
    public string? ApprovedBy { get; set; }
    /// <summary>The comments on this panel, oldest first; null when none (Sudio.Docs#127).</summary>
    public List<PanelCommentEntry>? Comments { get; set; }
}

/// <summary>A comment on a panel (Sudio.Docs#127): DATA in the person's words, when, and who (the sender's id).</summary>
public class PanelCommentEntry
{
    public string Text { get; set; } = string.Empty;
    public DateTime At { get; set; }
    public string? By { get; set; }
}

public class SceneEntry
{
    public int Index { get; set; }
    public string Title { get; set; } = string.Empty;
    public int InMs { get; set; }
    public int OutMs { get; set; }
    public string Narration { get; set; } = string.Empty;
    public int? EmphasisStep { get; set; }
    /// <summary>Every step the scene marks (2026-09-18), when it marks more than one — steps of the recording THE SCENE is cut from; null otherwise.</summary>
    public List<int>? EmphasisSteps { get; set; }
    /// <summary>The recording this scene is cut from when it is not the script's own CaptureId (2026-09-17); null = the script's capture.</summary>
    public string? CaptureId { get; set; }
    /// <summary>The words the scene's footage holds at ~2.5 words/s (min 6): what the writer aimed at.</summary>
    public int WordBudget { get; set; }
    /// <summary>The scene's own voice (2026-09-22): a Synion voice name, or a profile's key in Profile; null = the scene does not say (the production's, then the account's, then the studio's speaks).</summary>
    public string? Voice { get; set; }
    public string? Profile { get; set; }
    /// <summary>The words the render DRAWS when they differ from the words the voice READS (2026-09-22); null = the caption is the narration.</summary>
    public string? Caption { get; set; }
    /// <summary>Which half of a walkthrough MODULE this scene is (2026-09-22): "explanation" (a still with the words and the highlight) | "action" (the click, silent); null = a plain scene.</summary>
    public string? Role { get; set; }
    /// <summary>The module's stable key, shared by its two halves: what a re-recorded step substitutes by and what a variant keeps.</summary>
    public string? Module { get; set; }
}
