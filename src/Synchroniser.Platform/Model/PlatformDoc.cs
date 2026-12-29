using Windlet.Synchroniser.Contracts;

namespace Windlet.Synchroniser.Platform.Model;

/// <summary>The DocType discriminator: every entity of Windlet lives in the SAME index; readers tell them apart by it.</summary>
public static class DocTypes
{
    /// <summary>An account (a person's or a workspace's): id = the account id, in its own partition. Its billing identity, its one agent key, whether it is closed.</summary>
    public const string Account = "Account";
    /// <summary>An agent's registration (RFC 8628): id = the registration id (the device code), in the PLATFORM's partition, because it belongs to nobody until a person approves it.</summary>
    public const string Registration = "Registration";
    /// <summary>An administrator's agent asking for an admin key: the platform's partition, like a Registration.</summary>
    public const string AdminRegistration = "AdminRegistration";
    /// <summary>An administrator and the key they hold, by their id: the platform's partition.</summary>
    public const string Administrator = "Administrator";
    /// <summary>One message the account wrote to support; id = the feedback id, in the account's partition.</summary>
    public const string Feedback = "Feedback";
    /// <summary>One answer of ours on that thread; id = the reply id, in the account's partition.</summary>
    public const string SupportReply = "SupportReply";
    /// <summary>Where an account's thread stands, what the administrators' inbox reads: id = <c>support-thread</c>, in the account's partition.</summary>
    public const string SupportThread = "SupportThread";
    /// <summary>
    /// One order by size (get-orders, get-workloads, get-usage, a node's workloads): id = the order id, in the ORDERING account's
    /// partition, folded from Windlet.Market's Ordering stream.
    /// </summary>
    public const string Order = "Order";
    /// <summary>
    /// One node an operator registered (get-nodes, get-node, the node's key on get-account and on the node's door): id = the
    /// node's id, in the operator's partition, folded from Windlet.Market's Hosting stream.
    /// </summary>
    public const string Node = "Node";
    /// <summary>
    /// One platform setting an administrator set (get-platform-settings, get-registry): id = the setting's name, in the platform's
    /// partition, folded from Windlet.Accounting's ConfiguringPlatform stream. A setting never set has no document.
    /// </summary>
    public const string PlatformSetting = "PlatformSetting";
    /// <summary>
    /// One object of an account's storage (get-storage, get-object-url, run-job's inputs): id = the key's SHA-256, the key in Name, in the
    /// account's partition, folded from Windlet.Accounting's ManagingAccount stream. A deleted object has no document.
    /// </summary>
    public const string StorageObject = "StorageObject";
    /// <summary>
    /// What an account said of one of its models (Windlet.Ui#276), a folder of its storage: id = <c>model:</c> and the SHA-256 of its prefix, the prefix in
    /// Name, in the account's partition, folded from Windlet.Accounting's ManagingAccount stream. Its tags and name hold for its ModelAnchor alone, the
    /// order or upload it was stored by: a fact for another anchor starts it again. Whether the folder is a model still is the edge's to read.
    /// </summary>
    public const string Model = "Model";
    /// <summary>
    /// One of an account's own settings its person or agent set (get-settings, the node's report-readings answer): id =
    /// <c>setting:</c> and the setting's name, also in Name, in the account's partition, folded from Windlet.Accounting's
    /// ManagingAccount stream. A setting never set has no document.
    /// </summary>
    public const string TenantSetting = "TenantSetting";
    /// <summary>
    /// An account's own key for a model provider: id = <c>model-key:</c> and the provider, also in Name, in the account's partition,
    /// folded from ManagingAccount. Only the edge reads it, and it serves the hint alone; no key held has no document.
    /// </summary>
    public const string ModelKey = "ModelKey";
    /// <summary>
    /// One of an account's own training templates (windlet-io/Windlet.Ui#24): id = <c>template:</c> and its name, also in Name, in the
    /// account's partition, folded from ManagingAccount. One removed has no document.
    /// </summary>
    public const string Template = "Template";
    /// <summary>An account's cash (Windlet.Ui#96): id = <c>cash</c>, in its partition, folded from Windlet.Accounting's Funding stream. An account that never held any has no document.</summary>
    public const string Cash = "Cash";
    /// <summary>One fact of an account's cash (get-cash-history): id = <c>cash:</c>, its type and what it is for, in the account's partition.</summary>
    public const string CashFact = "CashFact";
    /// <summary>One person in a workspace, what the gates read by id: id = <c>member:</c> and the person's id, in the WORKSPACE's partition.</summary>
    public const string Member = "Member";
    /// <summary>The same person's list of workspaces: id = <c>membership:</c> and the workspace's id, in the PERSON's partition.</summary>
    public const string Membership = "Membership";
    /// <summary>One invitation by email: id = the invitation's id, in the PLATFORM's partition, because its person may have no account yet.</summary>
    public const string Invitation = "Invitation";
    /// <summary>Which workspace a company's directory opens (Windlet.Ui#41): id = <c>directory:</c>, the provider, <c>:</c> and the directory's own id, in the PLATFORM's partition. One connected to no workspace has no document.</summary>
    public const string Directory = "Directory";
    /// <summary>Whose account an identity of a directory signs in to: id = <c>identity:</c> and the SHA-256 of the provider, the directory and the provider's id of the person, in the PLATFORM's partition.</summary>
    public const string Identity = "Identity";
    /// <summary>Someone the owner removed, whom the directory alone does not let in again: id = <c>removed-member:</c> and the person's id, in the WORKSPACE's partition, with the email they had there, at which inviting them again lets them back; gone once they are in again.</summary>
    public const string RemovedMember = "RemovedMember";
    /// <summary>
    /// One memory of a workspace's issue (Windlet.Ui#277), or one remember its memories refused: id = <c>memory:</c>, the issue's key and the
    /// MemoryId (a refusal's <c>memory-refused:</c>, the key and its attempt's hash), in the WORKSPACE's partition, folded from Windlet.Memorising.
    /// Status live | superseded | forgotten | refused; the content in Message.
    /// </summary>
    public const string Memory = "Memory";
}

/// <summary>
/// The ONE document of Windlet's read model (the DotQuant `Alert` pattern Sudio's synchroniser keeps): one flat class for
/// every entity, `DocType` telling an account from a registration, an order or a node, in ONE index every account shares
/// (`windlet-platform`), each document in its partition (<see cref="Partition"/>, written by the store). Fields are the
/// union of what each entity needs; a field another entity does not use stays at its default. CRITICAL RULE: FLAT — no
/// nested objects or lists; structured sub-data travels as one JSON-string field the API parses.
/// </summary>
public class PlatformDoc : IPartitionedDocument
{
    public string Id { get; set; } = string.Empty;
    public string DocType { get; set; } = string.Empty;
    /// <summary>The partition the store wrote the document under: the account's id, or `platform-001` for what belongs to nobody yet. A reader filters every search on it.</summary>
    public string? Partition { get; set; }
    /// <summary>The stream key the fact came from (the command's correlation).</summary>
    public string CorrelationId { get; set; } = string.Empty;
    /// <summary>The account that owns the document: for a registration, the account that approved it (null while pending).</summary>
    public string? TenantId { get; set; }
    /// <summary>When the last folded fact applied.</summary>
    public DateTime Applies { get; set; }

    // ── shared by several entities ──
    /// <summary>Registration and AdminRegistration: pending | approved | denied | claimed (expired is derived from ExpiresAt).</summary>
    public string? Status { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? ExpiresAt { get; set; }
    /// <summary>Member, Membership and Invitation: when the last fact changed it.</summary>
    public DateTime? UpdatedAt { get; set; }
    /// <summary>Account: the email the person's sign-in verified (a workspace has none). Registration: the email the agent gave. Administrator: theirs. Feedback, SupportReply: the account's, carried by the event. Member: theirs. Invitation: the one invited, lower case.</summary>
    public string? Email { get; set; }

    // ── Account (DocType Account, id = the account id) ──
    /// <summary>individual | workspace.</summary>
    public string? Kind { get; set; }
    /// <summary>Workspace, and its Member, Membership and Invitation: its name. Node: the name its operator registered it by, unique in the account.</summary>
    public string? Name { get; set; }
    /// <summary>Workspace: its owner, the person who created it or the member they handed it to (their own account id).</summary>
    public string? OwnerId { get; set; }
    /// <summary>
    /// Workspace, once its close began: who the close takes out and tells, as found before its first write ({people, invitations,
    /// invited}: account ids, invitation ids, the accounts an invitation is for), so the close tried again after a write failed
    /// takes out and tells the same, though what it had removed is gone. Ids only, never an email.
    /// </summary>
    public string? ClosingJson { get; set; }
    /// <summary>Workspace: the directory it is entered through (Windlet.Ui#41), microsoft | google and the provider's own id of it, and since when; null with none.</summary>
    public string? DirectoryProvider { get; set; }
    public string? DirectoryId { get; set; }
    public DateTime? DirectoryConnectedAt { get; set; }
    /// <summary>The legal entity the account's invoices name, as it stands now, once it is set.</summary>
    public string? LegalName { get; set; }
    public string? RegistrationNumber { get; set; }
    /// <summary>The address lines, in order: a JSON array of strings (flat).</summary>
    public string? AddressLinesJson { get; set; }
    public string? Country { get; set; }
    public string? BillingEmail { get; set; }
    public string? BillingPostalCode { get; set; }
    public string? BillingState { get; set; }
    public DateTime? BillingSetAt { get; set; }
    /// <summary>Account, Administrator and Node: SHA-256 hex of the current key, the API's gate compares a presented key's hash with it. NEVER served. Null = no key.</summary>
    public string? KeyHash { get; set; }
    /// <summary>Node: what its account has set, the setting's name to its value, as JSON; null while nothing is.</summary>
    public string? NodeSettingsJson { get; set; }
    /// <summary>Who the key was issued to: an agent's label, empty for a key minted on the account page.</summary>
    public string? KeyLabel { get; set; }
    public DateTime? KeyCreatedAt { get; set; }
    /// <summary>Account: the hashes of the keys in <see cref="ApiKeysJson"/>, what the key lookup finds an account by beside <see cref="KeyHash"/>. NEVER served.</summary>
    public List<string>? KeyHashes { get; set; }
    /// <summary>Account: the agent keys added since an account can hold several, each its id, label, hash and when it was made; the one key from before stays in <see cref="KeyHash"/> and reads as <c>default</c>. NEVER served whole.</summary>
    public string? ApiKeysJson { get; set; }
    public DateTime? ClosedAt { get; set; }
    public string? ClosedReason { get; set; }
    /// <summary>The spending cap get-usage reports (amount and currency). No event sets it yet: null = the platform's default.</summary>
    public double? CapAmount { get; set; }
    public string? CapCurrency { get; set; }

    // ── A workspace's people: Member (its partition), Membership (the person's), Invitation (the platform's) ──
    /// <summary>The workspace it is about (also the TenantId of a Member or an Invitation).</summary>
    public string? WorkspaceId { get; set; }
    /// <summary>Member and Membership: the person (their own account id).</summary>
    public string? MemberId { get; set; }
    /// <summary>Member and Membership: owner | member. Invitation: the role they would join with.</summary>
    public string? Role { get; set; }
    /// <summary>Invitation: the member who invited (their own account id), and their email as their account gave it.</summary>
    public string? InvitedBy { get; set; }
    public string? InvitedByEmail { get; set; }
    /// <summary>Invitation: when the mail provider took its email, or what it said refusing the address for good (its status only). Neither: not yet sent.</summary>
    public DateTime? EmailedAt { get; set; }
    public string? EmailError { get; set; }

    // ── Registration / AdminRegistration (platform partition, id = the registration id) ──
    /// <summary>The eight symbols the person types, normalised (upper case, no separator). Never a hash, never a key.</summary>
    public string? UserCode { get; set; }
    public string? AgentLabel { get; set; }
    /// <summary>Registration: the connection's name the agent sent (BEST 0.9.17); null when it sent none.</summary>
    public string? Connection { get; set; }
    /// <summary>Registration: durable or session.</summary>
    public string? CredentialLifetime { get; set; }
    public DateTime? ApprovedAt { get; set; }
    public DateTime? DeniedAt { get; set; }
    public DateTime? ClaimedAt { get; set; }
    /// <summary>AdminRegistration and Administrator: the administrator's id.</summary>
    public string? AdminId { get; set; }

    // ── Cash and CashFact (the account's partition, in whole millionths of the menu's currency, never a double, Windlet.Ui#96) ──
    /// <summary>Cash: what the facts add up to. CashFact: what that fact left it at.</summary>
    public long? CashBalance { get; set; }
    /// <summary>Cash: the store's position of the last fact it added, so what a start replays over this index adds nothing.</summary>
    public long? CashPosition { get; set; }
    public long? CashPreparePosition { get; set; }
    /// <summary>Cash: the provider's customer of the account, from its last purchase, where the edge opens its payment portal; never served.</summary>
    public string? CashCustomerRef { get; set; }
    /// <summary>CashFact: the fact, as the stream tells it (CashGranted, CashBought, CashTakenBack, CashRestored).</summary>
    public string? CashFactType { get; set; }
    /// <summary>CashFact: what it is for, the id it is taken once by (a grant's, a payment's, a reversal's).</summary>
    public string? CashRef { get; set; }
    /// <summary>CashFact: the payment a reversal reverses.</summary>
    public string? CashPaymentRef { get; set; }
    /// <summary>CashFact: who started a purchase; its sender is the system that relayed it.</summary>
    public string? CashBoughtBy { get; set; }
    public long? CashAmount { get; set; }
    /// <summary>CashFact: the fact's time and what it is for, as text that sorts as the facts do; get-cash-history pages by it.</summary>
    public string? CashKey { get; set; }

    // ── PlatformSetting (platform partition, id = the setting's name, also in Name); TenantSetting (the account's, id = setting:<name>) ──
    /// <summary>The setting's value as text, as it was set; Applies is when, SenderId and SenderKind who.</summary>
    public string? SettingValue { get; set; }

    // ── ModelKey (account partition, id = model-key:<provider>, the provider also in Name) ──
    /// <summary>The key, encrypted by Windlet.Accounting; never told on any feed.</summary>
    public string? ModelKeyCiphertext { get; set; }
    /// <summary>The key's last four characters, what the account page shows.</summary>
    public string? ModelKeyHint { get; set; }

    // ── Template (account partition, id = template:<name>, the name also in Name) ──
    /// <summary>The template as one JSON object, as the edge wrote it; Applies is when it was saved, SenderId and SenderKind who.</summary>
    public string? TemplateJson { get; set; }

    // ── Feedback / SupportReply (account partition, id = the message id) ──
    public string? Message { get; set; }
    /// <summary>Feedback: the page the person wrote from.</summary>
    public string? Page { get; set; }
    /// <summary>SupportReply: who on our side wrote it (internal: the person is answered by Windlet).</summary>
    public string? SupportAuthorEmail { get; set; }
    public string? SupportAuthorId { get; set; }
    /// <summary>Feedback: what the person's client could see of that moment, a JSON object of text.</summary>
    public string? ContextJson { get; set; }
    /// <summary>Feedback: what they did just before, a JSON list of text, oldest first.</summary>
    public string? TrailJson { get; set; }
    /// <summary>SupportReply: pending | sent | refused | closed, what came of its email. None on an answer from before answers were emailed.</summary>
    public string? SupportEmail { get; set; }

    // ── SupportThread (account partition): Message and Page are the last message's, ClosedAt the account's ──
    /// <summary>user | support: who spoke last.</summary>
    public string? SupportLastAuthor { get; set; }
    public DateTime? SupportLastMessageAt { get; set; }
    /// <summary>When the oldest message still unanswered was written; none while no one waits.</summary>
    public DateTime? SupportWaitingSince { get; set; }
    /// <summary>What the inbox sorts by, text as a cash fact's key is: an index keeps the mapping it was created with, so a date field added since is no date there.</summary>
    public string? SupportWaitingKey { get; set; }
    public int? SupportMessages { get; set; }
    public int? SupportUnanswered { get; set; }
    /// <summary>The store position of the last message counted (commit and prepare), so a replay over the last start's index does not count it again.</summary>
    public long? SupportPosition { get; set; }
    public long? SupportPreparePosition { get; set; }

    // ── Order (ordering account's partition, id = the order id) ──
    /// <summary>The cloud the order went to (`windlet` for Windlet's own market), as every order view names it.</summary>
    public string? Cloud { get; set; }
    /// <summary>The size from the menu the order names; the hardware never appears on an order.</summary>
    public string? Size { get; set; }
    /// <summary>The offer's or the filter's id an order by an offer or a filter asked for (Windlet.Ui#141); null on an order by size.</summary>
    public string? Asked { get; set; }
    /// <summary>
    /// The offers it accepts, each at its price per second when it was queued, as JSON: <c>[{"offer","model","price_per_second","device_names"}]</c>;
    /// null on an order by size. The device names are what market-pm places it by (Windlet.Ui#142) and never reach a receipt.
    /// </summary>
    public string? AcceptedJson { get; set; }
    /// <summary>The accepted offer an order by an offer or a filter was placed as (Windlet.Ui#142); null until it is, and on an order by size.</summary>
    public string? Offer { get; set; }
    /// <summary>That offer's model's display name, as get-menu shows it.</summary>
    public string? Model { get; set; }
    /// <summary>queued | pulling | running | ended.</summary>
    public string? Phase { get; set; }
    /// <summary>finished | failed | stopped | lost, once ended.</summary>
    public string? Outcome { get; set; }
    public string? Reason { get; set; }
    public int? Attempt { get; set; }
    /// <summary>
    /// The attempts its nodes failed before its job started, oldest first, as JSON: <c>[{"attempt","reason","ended_at","node_id","node","node_tenant_id"}]</c>.
    /// The node's id is for the market's process manager, which never places it there again, and the node is what a redelivery tells
    /// to stop again; an account never reads them.
    /// </summary>
    public string? AttemptsJson { get; set; }
    /// <summary>When it was queued again after its node failed it: its queue wait (market.queue_wait_seconds) counts from here.</summary>
    public DateTime? RequeuedAt { get; set; }
    public int? DeadlineSeconds { get; set; }
    /// <summary>The receipt: the size's price per second and its currency, fixed when the order was placed.</summary>
    public double? PricePerSecond { get; set; }
    public string? Currency { get; set; }
    public DateTime? QueuedAt { get; set; }
    public DateTime? PlacedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    /// <summary>
    /// The order's end, metered (Windlet.Ui#94): the whole seconds it ran, those billed, the amount billed in whole millionths of its
    /// currency, and what ended it (job, client or node). Null on an order that ended before metering, which a bill works out as before.
    /// </summary>
    public long? MeteredSeconds { get; set; }
    public long? BilledSeconds { get; set; }
    public long? BilledMillionths { get; set; }
    public string? MeteredCause { get; set; }
    /// <summary>
    /// The cash drawn from the ordering account for the order (Windlet.Ui#96, CashDrawnV1 of kind compute), in whole millionths of its currency,
    /// set (never added) so a replay changes nothing. Null on an order nothing was drawn for.
    /// </summary>
    public long? DrawnMillionths { get; set; }
    /// <summary>windlet-node's job id once the node started it.</summary>
    public string? Job { get; set; }
    /// <summary>The node it was placed on, by id (names are per account): get-node searches the orders on a node across partitions with it.</summary>
    public string? NodeId { get; set; }
    /// <summary>The node's name and the device, for the node's operator only (get-node's workloads); never on the ordering account's view.</summary>
    public string? NodeName { get; set; }
    public string? Device { get; set; }
    /// <summary>The account of the node it was placed on: the ordering account's own, or another's (whose operator sees it on get-node, the holder opaque).</summary>
    public string? NodeTenantId { get; set; }
    /// <summary>What it runs: the image and its arguments (a JSON array of strings, flat), told to the node it is placed on.</summary>
    public string? Image { get; set; }
    public string? ArgsJson { get; set; }
    /// <summary>
    /// The floors from the size, fixed when it was taken: the device memory, the compute API and version, and the host memory its
    /// node must give it (null when the size has none, or it was taken on JobQueuedV1).
    /// </summary>
    public long? MemoryBytes { get; set; }
    public string? ComputeApi { get; set; }
    public string? ComputeVersion { get; set; }
    public long? HostMemoryBytes { get; set; }
    /// <summary>Order: who placed it, as the edge read the credential. PlatformSetting: who set it, the event's sender (Windlet.Ui#48).</summary>
    public string? SenderId { get; set; }
    public string? SenderKind { get; set; }
    /// <summary>Order: the agent key it was placed with, its id on the account and its label (Windlet.Ui#184); null for a person's, or one taken before.</summary>
    public string? SenderKey { get; set; }
    public string? SenderKeyLabel { get; set; }
    /// <summary>The disk the order keeps on its node, fixed with the size (null on an order taken before disks were asked).</summary>
    public long? DiskBytes { get; set; }
    /// <summary>The order's image's layers as the platform's registry holds them, written by the edge (null when the image is elsewhere): what market-pm holds a node's image bound to.</summary>
    public long? ImageBytes { get; set; }
    /// <summary>Order: the least image a node must be able to pull to be given it, and the least speed its link measured (Windlet.Ui#167), as its size held them when it was taken; null when it had none.</summary>
    public long? ImageRoomFloorBytes { get; set; }
    public long? DownloadFloorBytesPerSecond { get; set; }
    /// <summary>What the order asked to reach (sites; null for no network at all): the node it is placed on must offer it.</summary>
    public string? Network { get; set; }
    /// <summary>The sites the order may reach, as the edge read them when it was taken, a JSON array; null without a network.</summary>
    public string? SitesJson { get; set; }
    /// <summary>The one port the order's job answers on (null when it answers on none): the node it is placed on must offer ports.</summary>
    public int? Port { get; set; }
    /// <summary>The address the gateway answers the order at, as the edge wrote it; null without a port.</summary>
    public string? Endpoint { get; set; }
    /// <summary>Whether what the order's job moves into /land reaches the account's storage as it runs: the node it is placed on must offer it. Null when it did not ask.</summary>
    public bool? Land { get; set; }
    /// <summary>How many files of /land are stored, and their bytes; null until the first. The files are the account's objects under landed/&lt;order&gt;/.</summary>
    public int? LandedCount { get; set; }
    /// <summary>What its job exited with, from its node's JobFinished. Null: it did not finish, or its node said none.</summary>
    public int? ExitCode { get; set; }
    public long? LandedBytes { get; set; }
    /// <summary>The account's own store its node wrote the files of /land to (Windlet.Ui#288), null for the platform's storage.</summary>
    public string? LandedStore { get; set; }
    /// <summary>Order: the store's position of the last file it added, so one delivered again adds nothing.</summary>
    public long? LandedPosition { get; set; }
    public long? LandedPreparePosition { get; set; }
    /// <summary>When the order's job first answered on its port; null until it did.</summary>
    public DateTime? ListeningAt { get; set; }
    /// <summary>The inputs as the renter named them (a JSON array of strings) and the objects they expanded to (a JSON array of key and bytes), fixed at ingest.</summary>
    public string? InputsJson { get; set; }
    public string? ResolvedInputsJson { get; set; }
    /// <summary>What the node told it fetched before the start: objects, bytes and seconds.</summary>
    public int? FetchedObjects { get; set; }
    public long? FetchedBytes { get; set; }
    public int? FetchedSeconds { get; set; }
    /// <summary>none (null) | pending | stored | failed | forgotten: only an order that started and ended finished, stopped, or failed by a node's JobFailed saying output_follows has one.</summary>
    public string? OutputState { get; set; }
    public long? OutputBytes { get; set; }
    public int? OutputFileCount { get; set; }
    /// <summary>The archive's name under orders/&lt;order&gt;/: output.tar (Windlet.Ui#247), whose files say where each begins, or output.tar.gz, null for one stored before it was told.</summary>
    public string? OutputArchive { get; set; }
    /// <summary>The account's own store its node wrote the archive to (Windlet.Ui#288), null for the platform's storage.</summary>
    public string? OutputStore { get; set; }
    /// <summary>With OutputStore: the archive's SHA-256, the node's word.</summary>
    public string? OutputSha256 { get; set; }
    /// <summary>The archive's files as the node listed them, at most 1,000 (a JSON array of path, bytes and, in an output.tar, offset).</summary>
    public string? OutputFilesJson { get; set; }
    public bool? OutputFilesTruncated { get; set; }
    /// <summary>The names people gave files of the output (Windlet.Ui#252), a JSON array of path and name in path order; null when none is named.</summary>
    public string? OutputNamesJson { get; set; }
    /// <summary>The results set on the order (Windlet.Ui#271): the size of the results.md stored beside its output, counted in the account's storage, and when; null when none is set.</summary>
    public long? ResultsBytes { get; set; }
    public DateTime? ResultsSetAt { get; set; }
    public int? OutputSeconds { get; set; }
    public string? OutputReason { get; set; }
    public DateTime? OutputAt { get; set; }
    /// <summary>StorageObject: its size and when it was stored.</summary>
    public long? ObjectBytes { get; set; }
    public string? ObjectUpload { get; set; }
    public DateTime? StoredAt { get; set; }
    /// <summary>Model: the order or upload its facts hold for, its tags held (a JSON array, in order; null when none) and its own name, ModelNamed once one was set or given back.</summary>
    public string? ModelAnchor { get; set; }
    public string? ModelTagsJson { get; set; }
    public string? ModelName { get; set; }
    public bool? ModelNamed { get; set; }
    /// <summary>StorageObject, and an Order's output: its own value of how long it is kept (Windlet.Ui#248), days from when it was stored (0 until deleted) or a moment; neither, the account's or the platform's storage.keep_days, which the edge reads.</summary>
    public int? KeepDays { get; set; }
    public DateTime? KeepUntil { get; set; }
    /// <summary>Order: what it is for, in its sender's words (OrderNamedV1, Windlet.Ui#281); null when it has none.</summary>
    public string? OrderName { get; set; }
    /// <summary>Order: the one node of its account it runs on, the node whose own disk is the account's store (JobHeldToNodeV1, Windlet.Ui#288); null for any.</summary>
    public string? HeldToNode { get; set; }
    /// <summary>When the node was asked to stop it (JobStopping); its JobStopped, or the market after a grace, ends it.</summary>
    public DateTime? StoppingSince { get; set; }

    // ── Node (operator's partition, id = the node id) ──
    /// <summary>registered (never up yet) | up | lost (silent past the bound). Its driver, devices and when it was last heard are
    /// Windlet.Telemetry's, in its own index.</summary>
    public string? State { get; set; }
    public DateTime? RegisteredAt { get; set; }
    public DateTime? KeyRevokedAt { get; set; }
    // A node of the fleet: its Status is onboarding | onboarded | open | closed | retired (NodeStatuses); a node registered on an
    // account has none until it is closed or retired. ExpiresAt is its onboarding token's while it is onboarding.
    /// <summary>The onboarding token's hash, while the node is onboarding: never the token.</summary>
    public string? TokenHash { get; set; }
    /// <summary>The person whose session or agent sent onboard-node first (its sender-id, Windlet.Ui#223): a workspace's member manages the nodes they brought on.
    /// Null for a node registered by its operator, brought on by an administrator, or onboarded before it was kept.</summary>
    public string? BroughtOnBy { get; set; }
    public DateTime? OnboardedAt { get; set; }
    public DateTime? RetiredAt { get; set; }
    /// <summary>Since when the node has been open with nothing to run (NodeIdledV1, Windlet.Ui#204); null once that ended, or it was
    /// closed, retired or no longer up.</summary>
    public DateTime? IdleSince { get; set; }

    // ── Memory (the workspace's partition; Status, Message for its content, CreatedAt when remembered, UpdatedAt when its status last moved) ──
    /// <summary>The MemoryId the agent minted; a refusal's, the one its remember named.</summary>
    public string? MemoryId { get; set; }
    /// <summary>The platform the issue belongs to, a lowercase slug.</summary>
    public string? MemoryProject { get; set; }
    /// <summary>The issue's https URL, as it was sent.</summary>
    public string? MemoryIssue { get; set; }
    /// <summary>reasoning | dropped | review | lesson.</summary>
    public string? MemoryKind { get; set; }
    /// <summary>Its tags between bars, <c>|a|b|</c>, so a search matches one whole; null when none.</summary>
    public string? MemoryTags { get; set; }
    /// <summary>The commits and pull requests it is about: a JSON array; null when none.</summary>
    public string? MemoryChangeJson { get; set; }
    /// <summary>The memory it corrects, and the one that corrects it.</summary>
    public string? MemorySupersedes { get; set; }
    public string? MemorySupersededBy { get; set; }
    /// <summary>Forgotten: why. Refused: the reason told back, with the field and the command it names.</summary>
    public string? MemoryReason { get; set; }
    public string? MemoryField { get; set; }
    public string? MemoryCommand { get; set; }
}
