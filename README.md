# Windlet.Synchroniser

The **projector** of Windlet, the platform of Amarcode-Studios that sells GPU workloads by the second
(amarcode-studios/Windlet.Ui#2): the one component that writes Windlet's read model. Commands go in through
[Windlet.Api](../Windlet.Api); the components ([Windlet.Accounting](../Windlet.Accounting) and
[Windlet.Market](../Windlet.Market)) append events to
KurrentDB and nothing else; this service subscribes to `$all` filtered on the stream prefix `Windlet`, folds the events into
ONE flat Elasticsearch document class in ONE index every account shares, and Windlet.Api's data reader answers the UI's and
the agents' queries from those documents. The components never touch Elasticsearch, and this service never sends a command.
Once a projection lands, and is searchable where its reader searches, it tells what changed on a RabbitMQ stream
(`windlet-changes`, amarcode-studios/Windlet.Ui#24) that Windlet.Api serves as each account's BEST event stream: the market's facts,
and a change to the account itself (`AccountChanged`), to one of its nodes (`NodeChanged`), to a workspace's people
(`WorkspaceChanged`), to an order with no fact of its own (`OrderChanged`), to a registration (`RegistrationChanged`) or to its
storage (`StorageChanged`), so an open page or an agent re-reads. That stream is the one way a page or an agent hears a change.

It is Sudio's synchroniser (itself DotQuant's `Synchroniser.Alerts` pattern) without Sudio's film domain, its presence
leases and its push channel to the pages: the subscription, the store with its write buffer and flush-gated checkpoint, the doctype
mechanism, the change stream, the health endpoint and the tests of each are kept.

```text
KurrentDB $all (Windlet*) ──▶ Synchroniser.Platform (one SyncroniserServiceBase<PlatformDoc>) ──▶ windlet-platform
                                   │  position stream windlet-platform-position                 one index, every account:
                                   │                                                           _id {partition}:{id}, partition, docType
                                   ├─ the API's data reader reads by id and by search, held to a partition
                                   └─▶ IChangeStream ──▶ RabbitMQ stream windlet-changes ──▶ Windlet.Api's /events/stream ──▶ Windlet.Ui, agents, nodes
                                       the market's facts, AccountChanged · WorkspaceChanged · NodeChanged · OrderChanged ·
                                       RegistrationChanged · StorageChanged as CloudEvents, one message per account that reads it
```

## One index, and why

Elasticsearch is shared with DotQuant and Sudio and near its shard limit, so Windlet takes **one index**,
`windlet-platform` (`windlet-platform-dev` on the testbed), never one per account as Sudio does. The store's shared mode
(`Partitioning.SharedIndex` in `Core/DocumentRepo`) keeps the per-account isolation the per-tenant indexes gave:

- every document carries `partition`: the account's id, lowercased, or `platform-001` for what belongs to nobody yet;
- every document is stored under `_id` = `{partition}:{id}`, so an id a client minted (a support message's) can never land
  on another account's document;
- every search the projection makes is held to one partition (a `partition.keyword` filter), and forgetting an account
  (`TenantForgottenV1`) deletes its partition by query, after a refresh so the last writes go too, never the index;
- the index is created with its mapping (`DocumentRepo.Mappings`): dates, numbers and flags by their C# types, no date or
  number detection, so a message that reads "2026-10-23" cannot make `message` a date field for every account.

No second index is needed today: the read model is a few thousand small documents per active account at most, and the one
cross-account read (a node's workloads, below) is a term query on the same index.

## The doctypes and the events that feed them

| DocType | Partition, id | Fed by (Windlet.Accounting's streams) | What it answers |
|---|---|---|---|
| `Account` | the account, its id | `IndividualOnboardedV1` (kind individual, email), `WorkspaceOnboardedV1` (kind workspace, name, owner), `WorkspaceHandedOverV1` (the new owner), `WorkspaceClosedV1` (`closingJson`: the people, invitations and invited accounts its close takes out and tells, kept before its first removal so a close tried again after a failed write takes out and tells the same; ids only), `BillingIdentitySetV1` (the whole identity, replaced), `ApiKeyGeneratedV1` (`keyHash`, `keyLabel`, `keyCreatedAt` = `$applies`; a key claimed through a registration is recorded on the account's stream like one minted on the page), `ApiKeyGeneratedV2` (`keyId`, `hash`, `keyLabel`: a key beside those it holds, in `apiKeysJson` with its hash in `keyHashes`), `ApiKeyRevokedV2` (`keyId`: that one gone, `default` being the one a V1 left in `keyHash`, the others standing), `ApiKeyRevokedV1` (the key cleared, the account open), `AccountClosedV1` (`closedAt`, the key cleared) | get-account; the API's key gate and the tenants root (by `keyHash` or `keyHashes`) |
| `Member` | the workspace, `member:` and the person's id | Collaborating's `WorkspaceCreatedV1` (the owner, role owner), `MemberJoinedV1` and `MemberAdmittedV1` (their role), `WorkspaceHandedOverV1` (the roles swapped), `MemberRoleSetV1` (the owner's setting), gone on `MemberRemovedV1`, `MemberLeftV1`, `WorkspaceClosedV1`; held until live, as the gate's documents are | the gates, by id on every request |
| `Membership` | the person, `membership:` and the workspace's id | the same facts, the person's copy with the workspace's name and their role; a lane's person in a real workspace has none once caught up (TestAccounts); held until live | list-workspaces |
| `Directory` | `platform-001`, `directory:`, the provider, `:` and the directory's own id (Windlet.Ui#41) | `DirectoryConnectedV1` (`workspaceId`; the first workspace keeps it), gone on `DirectoryDisconnectedV1` and `WorkspaceClosedV1`; the workspace's `Account` carries the same as `directoryProvider`, `directoryId`, `directoryConnectedAt`; held until live | a directory sign-in, by id |
| `Identity` | `platform-001`, `identity:` and the SHA-256 of `provider, directory and subject, joined by a bar` | `MemberIdentityLinkedV1` (`memberId`, the account it signs in to; the first keeps it); held until live | a directory sign-in, by id |
| `RemovedMember` | the workspace, `removed-member:` and the person's id | `MemberRemovedV1` (`email`, the one they had there), gone on `MemberJoinedV1` and `MemberAdmittedV1`; held until live | a directory sign-in, which lets them back in only once they are invited again |
| `Invitation` | `platform-001`, the invitation's id | `MemberInvitedV1` (pending, `email`, `name`, `role`, `invitedBy`, `invitedByEmail`, `expiresAt`, the sender), then `MemberJoinedV1` (accepted), `InvitationDeclinedV1` (declined), `InvitationCancelledV1` (cancelled), `WorkspaceClosedV1` (closed, those still pending), `InvitationEmailedV1` (`emailedAt`), `InvitationEmailRejectedV1` (`emailError`, the provider's status only); expired is derived from `expiresAt`; held until live | list-invitations by email, list-workspace-members |
| `Registration` | `platform-001`, the registration id (the device code: never logged) | `RegistrationRequestedV1` (pending, `userCode`, `agentLabel`, `expiresAt`, `connection`, `credentialLifetime`), `RegistrationApprovedV1`, `RegistrationDeniedV1`, `RegistrationClaimedV1` (`status`, `tenantId` of the account that decided) | get-registration (by `userCode`), the device flow's polling and claim |
| `AdminRegistration` | `platform-001`, the registration id | `AdminRegistrationRequestedV1`, `…ApprovedV1`, `…DeniedV1`, `…ClaimedV1` | the admin device flow and get-admin-registration |
| `Administrator` | `platform-001`, the administrator's id | `AdminKeyIssuedV1` (born with the first key), `AdminKeyRevokedV1` | the admin lane's key gate |
| `PlatformSetting` | `platform-001`, the setting's name (`registry.quota_bytes`) | `PlatformSettingSetV1`: `name`, `settingValue` (text), `senderId` and `senderKind` (who set it, the event's metadata sender, Windlet.Ui#48), `applies` (when) | get-platform-settings, get-registry (Windlet.Ui#47) |
| `TenantSetting` | the account, `setting:` and the setting's name (`setting:node.upgrades`) | `TenantSettingSetV1`: `name`, `settingValue` (text), `senderId` and `senderKind` (the event's metadata sender), `applies` (when); held until live, as the gate's documents are; a `price.` name is told on the admin feed as `AccountPriceSet` and a platform setting the account holds its own value of (`registry.quota_bytes`, `storage.keep_days`) as `AccountSettingSet` | get-settings, the node's report-readings answer (Windlet.Ui#47 decision 9, Windlet.Ui#34), get-registry's quota and get-account-settings (Windlet.Ui#47 decision 8), get-account-prices (Windlet.Ui#94) |
| `Template` | the account, `template:` and the template's name (`template:our-trainer`) | `TemplateSavedV1`: `name`, `templateJson` (the template as one JSON object, as the API wrote it), `senderId` and `senderKind`, `applies`; written over when the name is saved again, gone on `TemplateRemovedV1` and when a person's account closes | an account's own training template (windlet-io/Windlet.Ui#24): the account is told the event's name and when; held until live, its delete too |
| `ModelKey` | the account, `model-key:` and the provider (`model-key:openai`) | `ModelProviderKeySetV1`: `name` (the provider), `modelKeyCiphertext`, `modelKeyHint` (its last four characters), `senderId` and `senderKind`, `applies`; gone on `ModelProviderKeyClearedV1` and `AccountClosedV1` | a person's own key for the Console: the account is told the event's name and when, never the ciphertext |
| `Cash` | the account, `cash` | Windlet.Accounting's `WindletAccounting-Funding-<id>`: each money fact (`CashGrantedV1`, `CashBoughtV1`, `CashTakenBackV1`, which takes away and can leave it below zero, `CashRestoredV1`, `CashDrawnV1`, cash the funding process manager drew for what the account used, which also takes away and can leave it below zero) adds to `cashBalance`, in whole millionths of the menu's currency; `cashPosition` and `cashPreparePosition` are the store's position of the last fact it added, so what a start replays over the last index adds nothing (held for the hand-over like an account's). The fact's own document is written first, so a stop between the two adds it once. `cashCustomerRef` is the provider's customer from the last purchase, never served: the edge opens the payment portal with it | get-cash, the edge's `start-top-up` and `open-payment-portal` |
| `CashFact` | the account, `cash:`, its type and what it is for (`cash:CashGranted:<grant id>`, `cash:CashBought:<payment>`, `cash:CashTakenBack:<reversal>`, `cash:CashRestored:<reversal>`, `cash:CashDrawn:<what it was drawn for>`) | the same facts, one document each: `cashFactType`, `cashRef`, `cashAmount` (what it changed the balance by, below zero when it took), `cashBalance` (what it left the balance at), `cashPaymentRef` (the payment a reversal reverses), `cashBoughtBy` (who started a purchase), `reason`, `senderId` and `senderKind` (never served to an account), `applies`, and `cashKey`, its time and reference as text that sorts as the facts do | get-cash-history, the edge's `grant-cash`, which refuses a grant id used for another amount, and its `refund-cash`, which reads a payment and what was taken back from it |
| `Feedback`, `SupportReply` | the account, the message id | `FeedbackSubmittedV1`, `FeedbackSubmittedV2` (its context and trail as `ContextJson`, `TrailJson`), `SupportReplyPostedV1`, `V2`, `V3` (who answered is `SenderId`), `SupportReplyEmailedV1`, `SupportReplyEmailRejectedV1` (`SupportEmail`: pending, sent, refused, or closed when the account closed first). One document per message, written once: an id naming a document of another kind, or an earlier message with other words, is refused and logged | `get-support-thread`, `get-account-support-thread`, `list-feedbacks`, `list-unsent-support-replies` |
| `SupportThread` | the account, `support-thread` | every message above (who spoke last, since when someone waits, the counts, the last words and page), `AccountClosedV1` (which tells the admin feed `SupportThreadClosed` when someone waited, and also ends what waited for its email: an answer's `SupportEmail` goes from pending to closed) | `list-open-support-threads`, one search with no cap to hit |
| `Order` | the ordering account, the order id | Windlet.Market's `WindletMarket-Ordering-<order>`: `JobQueuedV1` (queued: size, image, args, deadline, floors, price, currency, sender, and on any version the agent key it was sent with, `senderKey` and `senderKeyLabel`, from the event's `sender-key` and `sender-key-label` metadata, Windlet.Ui#184, null on one taken before) and `JobQueuedV2` (the same, with the host memory floor), `JobQueuedV3` (the same, with `diskBytes` and the `inputs` as named; `InputsResolvedV1` holds the objects they expanded to, and `InputsResolvedV2` the same with each one's own store, Windlet.Ui#288, never told on the stream), `JobQueuedV4` (the same, with `imageBytes`, the image's layers as the platform's registry holds them, Windlet.Ui#62, and the disk when there is one), `JobQueuedV6` (the same, with `network` and `sites`, what the order may reach, Windlet.Ui#104, told in the `JobPlaced` its node hears), `JobQueuedV7` (the same, with `port`, also told in the `JobPlaced`, and `endpoint`, the address the gateway answers it at, Windlet.Ui#104), `JobQueuedV8` (the same, with `land`, what its job moves into /land reaches the account's storage, also told in the `JobPlaced`, Windlet.Ui#108), `JobQueuedV9` (an order by an offer or a filter, Windlet.Ui#141: no size, `asked` and `acceptedJson`, the offers it accepts at their queued prices, its `pricePerSecond` the highest of them; told in `JobQueued`, `JobPlaced` and a requeue's `JobQueued` with `asked` in place of `size` and a receipt of `asked`, `accepted`, `price_per_second` and `currency`, every price 0 on a node of the orderer's own account, Windlet.Ui#173; another account's node is told `JobPlaced` without `accepted`, only the offer it was placed as), `JobQueuedV10` and `JobQueuedV11` (the same as `JobQueuedV8` by size and `JobQueuedV9` by an offer or a filter, with the size's node floors, Windlet.Ui#167: `imageRoomFloorBytes` and `downloadFloorBytesPerSecond`, kept for market-pm's placement and never told to the ordering account; an order with no floor is still `V8` or `V9`), `ResultLandedV1` (one file of /land stored: `landedCount`, `landedBytes` and the position of the last it added, so one delivered again adds nothing; told to the ordering account as `ResultLanded` with its name, bytes, sha256 and key and the order's `landed_count` and `landed_bytes` so far, whatever the order's phase, and to the admin feed without the name, key or hash; `ResultLandedV2` the same for a file its node wrote to the account's own store, keeping that store as `landedStore` and telling the account it as `store` with no key, and the admin feed neither, Windlet.Ui#288), `JobListeningV1` (`listeningAt`, its job first answered on its port; told once as `JobListening` with the port and the endpoint, to its account and the admin feed and never to its node), `JobPlacedV1` and `JobPlacedV2` (node id, name, its account, device; the second with the disk), `JobPlacedV3` (an order by an offer or a filter placed as one of its offers, Windlet.Ui#142: `offer`, `model` and its `pricePerSecond`, which its receipt then names; `acceptedJson` keeps each offer's `model` and `device_names`, which no receipt carries), `OutputsStoredV1`, `OutputListedV1`, `OutputFailedV1` and `OutputForgottenV1`, `OutputExpiredV1` (forgotten, with its reason, Windlet.Ui#248), `OutputKeepSetV1` (its own `keepDays` or `keepUntil`, told as `OrderChanged` and `StorageChanged`), `OrderNamedV1` (what it is for in its sender's words, from run-job's `Name`, Windlet.Ui#281: `orderName`, told as `OrderChanged`), `JobHeldToNodeV1` (the one node of its account the order runs on, the node whose own disk is the account's store, Windlet.Ui#288: `heldToNode`, told as `OrderChanged`), `OutputFileNamedV1` (the name a person gave one file of its stored output, Windlet.Ui#252: `outputNamesJson`, an array of `Path` and `Name` in path order, a null name removing the file's entry and no entry left null; told as `OrderChanged` and `StorageChanged`), `OrderResultsSetV1` (results a person or their agent set on the ended order, Windlet.Ui#271: `resultsBytes` and `resultsSetAt`, both null once cleared by 0 bytes; counted in the account's storage and told as `OrderChanged` and `StorageChanged`) (`outputState`: pending from the end of a run that started and finished, was stopped, or failed by a node's `JobFailed` saying `output_follows`, then stored with its bytes and its full listing, failed with its reason, or forgotten; `OutputsStoredV2` and `OutputListedV2` the same with `outputArchive`, the archive's name under the order, `output.tar` or `output.tar.gz`, and each file's `Offset`, where its bytes begin in an `output.tar`, so get-job-output answers one file's byte range, Windlet.Ui#247; null on one stored as `V1`; `OutputsStoredV3` the same as `V2` for an output its node wrote to the account's own store, with `outputStore`, that store, and `outputSha256`, the archive's SHA-256, both null on one in the platform's storage: the platform holds no copy of it, Windlet.Ui#288), an `InputsFetched` fact (its objects, bytes and seconds), `JobStoppingV1` (`stoppingSince`), `NodeFactReportedV1` (the node's own fact: ImagePulling → pulling, JobStarted → running with `startedAt` and `job`, JobFinished/JobFailed/JobStopped → ended, JobFinished's `exit_code` as `exitCode`), `JobRequeuedV1` (its node failed it before its job started: queued again as the next `attempt`, off the node, the attempt kept in `attemptsJson` with its reason, when and the node's id, `requeuedAt`; the node told a `JobStopping` kept to it, the account a `JobQueued` with the attempt and the reason; an order by an offer or a filter loses its `offer` and `model` and is priced at its highest accepted offer again, and is told so even when the requeue is delivered again after its next placement), `JobFailedV1` and `JobStoppedV1` (the market's end: no node in time, its node lost → outcome lost, a stop never confirmed), `RunMeteredV1` (Windlet.Ui#94: the end metered, `meteredSeconds`, `billedSeconds`, `billedMillionths` and `meteredCause`, told to the ordering account as `RunMetered` with what it was billed and why and never the node, to the admin feed with the account and the node as every order's fact, and never to the node's operator), Windlet.Accounting's `CashDrawnV1` of kind compute (Windlet.Ui#96: `drawnMillionths`, the cash drawn for it, set and never added, so a replay changes nothing; the order's page is told it changed, and a draw for an order never declared marks nothing) | get-orders, get-workloads, get-usage, get-node's workloads |
| `StorageObject` | the account, the SHA-256 of the key (the key in `name`) | Windlet.Accounting's `ObjectStoredV1` (its `objectBytes` and `storedAt`; a key stored again is the same document, with no keep of its own), `ObjectKeepSetV1` (its own `keepDays` or `keepUntil`, Windlet.Ui#248), `ObjectDeletedV1` (the document is removed) | get-storage, get-object-url and the inputs of run-job |
| `Model` | the account, `model:` and the SHA-256 of the model's prefix (the prefix in `name`) | Windlet.Accounting's `ModelTagAddedV1`, `ModelTagRemovedV1` (its `modelTagsJson`, the tags held in order) and `ModelNameSetV1` (its `modelName`, with `modelNamed` once one was set or given back), each for its `modelAnchor`, the order or upload the folder was stored by: a fact for another anchor starts the document again (Windlet.Ui#276) | get-models, get-storage's file names and name-model |
| `Memory` | the workspace, `memory:`, the SHA-256 of the issue's URL in lower case and the `memoryId`; a refusal's `memory-refused:`, the same hash and the attempt's | Windlet.Memorising's `WindletMemorising-Memorising-<key>`, one stream per workspace and issue (Windlet.Ui#277): `MemoryRememberedV1` (`status` live, `memoryProject`, `memoryIssue`, `memoryKind`, the content in `message`, `memoryTags` as `|a|b|`, `memoryChangeJson`, `memorySupersedes`, `createdAt`, the sender and its key's label; the one it supersedes gets `memorySupersededBy` and `status` superseded; folded again over the index it is left as it stands, its link and its telling replayed all the same), `MemoryForgottenV1` (`status` forgotten, `memoryReason`, its content, tags and change cleared; spliced out of its chain as the aggregate does, the memory it corrected superseded by what corrected it, or live again), `MemoryRefusedV1` (a document of its own, `status` refused, `memoryId` the one its remember named, `memoryCommand`, `memoryField`, `memoryReason`; never content); each told as `MemoryChanged` on the workspace's stream | recall-memories |
| `Node` | the operator's account, the node id | Windlet.Market's `WindletMarket-Hosting-<node>`: `NodeSettingSetV1` (what its account set), `NodeRegisteredV1` (name, `keyHash`, `keyCreatedAt`), `NodeKeyReplacedV1`, `NodeKeyRevokedV1`, `NodeStateChangedV1` (registered, up, lost), `NodeIdledV1` (`idleSince`, the event's `Since`: since when the node has been open with nothing to run, Windlet.Ui#204) and `NodeIdleEndedV1` (`idleSince` null again); `idleSince` is also cleared, in the same write and the same telling, by `NodeClosedV1`, `NodeRetiredV1` and a `NodeStateChangedV1` to any state but up; a node of the fleet or of an account: `NodeOnboardingStartedV1` (no key, `status` onboarding, `tokenHash` and `expiresAt`, replaced while onboarding, and `broughtOnBy`, the `sender-id` of the first one whose `sender-kind` is person or agent, kept from then on, null while none was, as for an administrator's, Windlet.Ui#223), `NodeOnboardedV1` (`keyHash`, `onboardedAt`; the token gone), `NodeOpenedV1` and `NodeClosedV1` (`status` open, closed), `NodeRetiredV1` (`status` retired, `retiredAt`, no key; a key it held keeps `keyCreatedAt` and gets `keyRevokedAt`); a node registered on an account has no `status` until closed or retired; a node's readings are Windlet.Telemetry's, never folded here (an older `NodeReadingsReportedV1` folds nothing) | get-nodes, get-node, the node keys on get-account, the node's key gate, get-menu's offer |

**A person's account that closes leaves nothing else in the read model** (Windlet.Ui#72). `AccountClosedV1` on a person's account stamps the Account document closed, which stays for the gates to read, and removes every other document of the account's partition (its settings, its stored objects, its model key's hint), but for what is not the close's to remove: the Market's `Order` and `Node` documents, which the Market's own facts end; a workspace's `Membership`, which the workspace's facts remove; its conversation with support (`SupportThread`, `Feedback`, `SupportReply`), which the close stamps closed and the administrators still read; and its `Cash` and `CashFact` documents, since money still moves after a close (a last run is drawn, a payment refunded) and each fact folds onto them. One read of at most 10000 documents; at that cap the rest go on the next start's replay, said in the log. It tells nothing more than the account's own `AccountChanged`. A workspace's account keeps everything: `WorkspaceClosedV1` reads, tells and removes its people.


Usage is not a document: get-usage is computed at read time from the orders. The cap will be on the `Account` once an event
sets it.

## The change stream: what the account's event stream carries

The change stream is the one way a page, an agent or a node hears a change: a fold that changed a document ends by telling it,
in one append, what they must re-read, and the reader re-reads through the API, under the API's rules. A message is told once
its document has landed; where the reader finds it by a search (an order, a node, a workspace's people, the support thread, the
cash history, the storage), the partition is made searchable first, so the re-read sees it. A refusal or a gap tells nothing.

Every fact of the market that a person, an agent or a node reads is appended to the RabbitMQ stream
`windlet-changes` (24 h, 512 MiB, 16 MiB segments, declared by writer and reader alike), one message per account that
reads it: body `{tenantId, event}` with the CloudEvent (source `io.windlet.platform`, `correlationid` the order, `time` the
event's), header `x-stream-filter-value` the account. Windlet.Api reads it filtered to the account and serves the stream
offset as the event's id. `JobQueued`, `JobPlaced`, `JobStopping`, `JobFailed`, `JobStopped`, `OutputsStored` (`order`, `bytes`, the first 100 `files`, `files_truncated`, `seconds`), `OutputFailed` (`order`, `reason`), `OutputForgotten` (`order`), `OutputExpired` (`order`, `reason`, Windlet.Ui#248) and `NodeStateChanged` are the
market's; `JobQueued` and `JobPlaced` carry `disk_bytes`, `JobQueued` the `inputs` as named, and the `JobPlaced` of an order that asked for a network its `network` and `sites`, which its node opens to them, and of one that asked for a port its `port`, while `JobListening` (`job`, `order`, `port`, `endpoint`) tells the account and the admin feed, never the node, the address once its job answers (Windlet.Ui#104); a node's own facts are re-told with the order's correlation, verbatim when the node is the account's own, else with the node opaque (source `windlet-node`, no `peer`, no `device`). A placement, a stop and the market's end of
an order are addressed to the node (`windletnode` = its id); when the node is another account's, the ordering account's copy
is not addressed and a copy kept to the node (`windletaudience: node`) goes on the node's account. A `JobPlaced` carries
what the node runs: the image, the args, the device, the size's floors, and `host_memory_bytes`, the host memory its node caps
the order's container at, when the order was queued with one (`JobQueuedV2`). A change to the account itself (onboarded, its
billing identity set, a key issued or revoked, a model provider key set or cleared, one of its settings set but a `price.` one,
handed over, closed, forgotten) is told to the account as `AccountChanged` (`event`, the event's name without its version, such
as `ApiKeyGenerated`, correlated by the account; never the event's data), in the same append as anything else the event tells,
so its open pages and its agents re-read what it moved (Windlet.Ui#136); it is not told to the admin feed, a `price.` setting is not
told to the account at all. A workspace's memories (Windlet.Ui#277) are told to the workspace as `MemoryChanged` (`event`, MemoryRemembered, MemoryForgotten or MemoryRefused, `memory_id`, `issue`, `status`, and a refusal's `field` and `reason`; correlated by the issue's key; never the content), once its partition is searchable, and recall-memories reads them again. A change to a workspace's people (opened, an invitation made, answered or withdrawn, its email sent
or refused, a member joined, admitted by the directory, removed or gone, a directory connected or disconnected, a hand-over, a close) is told as `WorkspaceChanged` (`workspace`, its id, and
`event`, the event's name without its version, correlated by the workspace; never an email, a role or a name) to the workspace's
stream, to each person it concerns and to the accounts holding an invited email, in one append, after the workspace's own
`AccountChanged` when it opens or is handed over; who holds the email is looked up only when someone will hear it (a fact
past the stream's checkpoint, `IChangeStream.Tells`; nobody when the stream is off), the write buffers first: a search Elasticsearch did not answer
fails the event, which is tried again (so a close looks up before it takes its people out), and one it refused is logged, and the
invited alone are not told. A change
to one of the account's nodes but its state (registered, a key replaced or revoked, onboarding started, onboarded, opened,
closed, retired, a setting set, idled, its idleness ended) is told to the node's account as `NodeChanged` (`node`, its name, and `event`, the event's name without its
version, correlated by the node's id; never its key's hash or label, never addressed to the node), so its host pages re-read;
its state is `NodeStateChanged`, above. When another account's order moves on the node (placed, a node fact, a stop asked, an end,
requeued off it; never its metering, its landings, its port or its output, which are the renter's), the node's account is
told `NodeChanged` too, in the order's append before the admin feed's copy, with the order's event: neither the order nor its account, since the node's own copy is kept to the node and its person re-reads get-node. A
fold of an order that tells no fact of its own (`InputsResolvedV1`, `OutputListedV1`, a node fact that is no CloudEvent) tells
the ordering account `OrderChanged` (`order`, `event`, correlated by the order), so its order page and its agent re-read
get-order. An agent's registration approved, denied or claimed tells the account that decided `RegistrationChanged` (`status`,
`agent`, the label it gave itself, and `event`, correlated by the account; never the registration's id, its device code, nor the
code it showed), so the approving page sees the agent take its key; an object stored or deleted, or an object's or an output's own keep set (Windlet.Ui#248), or a model's tag added or taken off or its name set (`ModelTagAdded`, `ModelTagRemoved`, `ModelNameSet`, Windlet.Ui#276), tells the account
`StorageChanged` (`event`, correlated by the account; never the object's key nor the model), so its agent re-reads get-storage or get-models. A message on
the support thread is told as `FeedbackSubmitted` (the person's) or `SupportReplyPosted` (ours), `message_id` and `author`,
correlated by the message, to the account and, with `account` added, to the admin feed; never its words. What came of an
answer's email (`SupportReplyEmailed`, `SupportReplyEmailRejected`: `account`, `message_id`, `email`) and a closed account's
thread leaving the inbox (`SupportThreadClosed`) are told to the admin feed alone. Every one of the market's facts is told once more, as the last message of the same append, to the reserved tenant `admin-001` (the admin
feed Windlet.Api's admin lane reads): source `io.windlet.platform`, the data as it was before another account's node was made
opaque, with `account` (the ordering account) and `node_id` (once placed) added and `args` never present, and no `windletnode` or
`windletaudience`. `NodeStateChanged` on it carries `node_id` too, for every node whatever its account, and `NodeRegistered`
(`node_id`, `node`, `owner`: `{kind: "fleet"}` for `FleetTenantId`, else `{kind: "hosted", account}`) is told there alone, as is `NodeStatusChanged` (`node_id`, `node`, `status`: onboarding, onboarded, open, closed, retired) for a
node's lifecycle (a node idled or idle no longer keeps its status, so the feed hears neither), and `PlatformSettingSet` (`name`, `value`, `set_by`, correlated by the setting's name) once a platform setting's
document is searchable, `AccountPriceSet` (`account`, `name`, `value`, `set_by`) for an account's `price.` setting, `AccountSettingSet` (the same fields) for any other setting an administrator set on an account, its own value of a platform setting such as `registry.quota_bytes` (Windlet.Ui#47), `AdminKeyIssued` and `AdminKeyRevoked` (`admin`, correlated by the administrator) once the key or its revoke is searchable, and `AdminRegistrationChanged` (`status`, `agent`, `event`, correlated by the administrator who decided or claimed it) when an administrator's registration is approved, denied or claimed, never its id, its code or an email (Windlet.Ui#164). `CashGranted` (`grant_id`, `amount`, `balance`, `reason`, correlated by the grant's id, in whole millionths) is told to the account and, with `account` and `granted_by` added, to the feed. So are `CashBought` (`payment_ref`, `amount` before tax, `currency`, `balance`, `kind`, `bought_by`, correlated by the payment; `customer_ref` and `invoice_ref` to the account alone, `account` on the feed alone), `CashTakenBack` (`ref`, `payment_ref`, `amount`, `balance`, `reason`) and `CashRestored` (`ref`, `amount`, `balance`, `reason`), each correlated by its reversal, and `CashDrawn` (`ref`, `kind`, `amount` as drawn, above zero, `currency`, `balance`, correlated by what it was drawn for, the order's id for kind compute). No reading is ever
on it. Its copies are told from the change stream's checkpoint on, as every fact is: a fact at or before the checkpoint is not told again, so the feed has no backfill, and a fact recorded after the checkpoint but before this change was deployed is told on the first replay, late, with its old time (a node registered in that gap reaches the feed as `NodeRegistered` late; every node registered earlier is seen through get-fleet, never the stream). Not written when
`BUS_LINK` is empty; held in memory (10 000 at most once live) and retried while the broker is away.

The stream has its own checkpoint, the position stream `windlet-changes-position`: the store's position of the last event
whose messages the broker confirmed. The replay every start makes offers each fact again, and the stream tells those after
the checkpoint, so what the market decided while this service was down reaches the stream once it is back, in order, and
nothing at or before the checkpoint is told twice. With no checkpoint yet, the first is the store's end as that first
start finds it (what came before was told live by the build before, or by nobody). What the replay tells waits until the projection is live (the
hand-over flushed its writes and the index is refreshed), so a fact reaches a reader once its document is searchable, as a
live one does. A fact may be told twice: a stop within a second of the broker's confirmation
(the checkpoint is saved every second) or a publish retried after a lost confirmation appends it again, at a new offset,
which is the id Windlet.Api's reader gives it; the message's own id (`MessageId`, made from the event's position) is the
same both times. An
event dropped from a full queue (10 000 waiting once live; the replay's wait unbounded), and every event after it, stops
the checkpoint there; once the broker holds what waited,
the service stops, and its next start tells them again from there, in order.

## What the queries need that no event carries yet

1. **The spending cap**: an event that sets the account's cap; until then `capAmount` is null and the API uses its default.

A key's `last_used_at` is not an event and never will be (it would append on every call); the API leaves it out.

## What Windlet.Api's data reader queries

Windlet.Api reads the accounts, their keys and the agents' registrations, the administrators' keys and their agents' registrations (`IAccountStore`, its
`DataReader.Elastic/ElasticAccountStore`) and the orders and nodes (`IMarketStore`, its `ElasticMarketStore`) from this
index. Every search is filtered on `docType.keyword`, and on `partition.keyword` unless said otherwise:

| The API needs | It reads |
|---|---|
| `TryGetAccountAsync(tenant)`: get-account, and the key gate | GET `_id` `{tenant}:{tenant}`, `docType` Account; the gate opens with a key when the Account's `keyHash`, or a hash in its `apiKeysJson`, equals its hash and `closedAt` is null; its `applies` (the stamp of the last fact folded onto it) is how the token endpoint tells, two bounds after a claim, an account that moved past the claim from one whose fold has not reached it |
| `TryFindTenantByApiKeyHashAsync(hash)`: the tenants root, the token endpoint's settle | a search across partitions: `docType` Account, `keyHash.keyword` or `keyHashes.keyword` = hash, no `closedAt`; the answer is the one `partition` the hits name (none, or more than one: no answer), confirmed by a GET of that Account |
| `TryGetRegistrationAsync(id)` | GET `_id` `platform-001:{id}`, `docType` Registration; its `connection` and `credentialLifetime` are the token answer's name and the key's lifetime |
| `TryGetPendingRegistrationByUserCodeAsync(code)` | partition `platform-001`, `docType` Registration, `userCode.keyword` = the normalised code (or, for an 8-symbol one, its `XXXX-XXXX` form), `status.keyword` pending (expired is derived from `expiresAt`) |
| `TryGetAdminRegistrationAsync(id)` | GET `_id` `platform-001:{id}`, `docType` AdminRegistration; its `adminId` and `email` are the approver the admin key is issued to |
| `TryGetPendingAdminRegistrationByUserCodeAsync(code)` | partition `platform-001`, `docType` AdminRegistration, `userCode.keyword` as for a Registration, `status.keyword` pending |
| `TryFindAdministratorByKeyHashAsync(hash)`: the admin lane's key gate | partition `platform-001`, `docType` Administrator, `keyHash.keyword` = hash; the hit confirmed by a GET of `platform-001:{id}` (the search lags a refresh) |
| `TryGetAdministratorsAsync()`: get-administrators | partition `platform-001`, `docType` Administrator with a `keyHash.keyword` (a revoked one keeps its document, keyless), up to 200 |
| `TryGetPlatformSettingsAsync()`: get-platform-settings, get-registry | partition `platform-001`, `docType` PlatformSetting, up to 200; a setting with no document holds the API's catalogue default |
| `TryListObjectsAsync(account, prefix, after, limit)`, `TryGetObjectAsync(account, key)`: get-storage, get-object-url and run-job's inputs | the account's partition, `docType` StorageObject, `name.keyword` the key (a key is at most 256 bytes, the index's `ignore_above`) |
| `TryListKeptAsync(everything, accounts, most)`: list-expiring-storage (Windlet.Ui#248) | `docType` StorageObject, and Order with `outputState.keyword` stored, that hold a `keepUntil`, a `keepDays` above 0, or whose `partition.keyword` is an account with a `storage.keep_days` of its own; when is due is worked out in the API, never ranged or sorted on `storedAt`, `outputAt` or `keepUntil`, which an index made before them maps as text |
| `TryListModelFactsAsync(account, models)`: get-models, get-storage's file names, tag-model, untag-model, name-model (Windlet.Ui#276) | the account's partition, `docType` Model, terms on `id.keyword` of the prefixes listed, `model:` and the SHA-256 of each, a thousand at a time; never a term on `name.keyword`, since a prefix may pass its `ignore_above` |
| `TryGetTemplatesAsync(account)`: get-templates, get-training-runs, and save-template's and remove-template's answers (windlet-io/Windlet.Ui#24) | the account's partition, `docType` Template, up to 200 |
| `TryGetAccountValuesAsync(setting)`: the accounts' own value of a setting | partition any, `docType` TenantSetting, `name.keyword` = the setting |
| `TryGetObjectBytesAsync(account)`, `TryGetOutputBytesAsync(account)`: the account's usage | a sum of `objectBytes` over its StorageObjects, and of `outputBytes` over its Orders whose `outputState.keyword` is stored |
| `TryGetPendingOutputOrdersAsync()`: get-market-board, get-menu | every Order with `outputState.keyword` pending |
| a node's key | a search across partitions: `docType` Node, `keyHash.keyword` = hash; the one hit confirmed by a GET of `{partition}:{id}` (the search lags a refresh), the account its `partition` |
| an order, by id (run-job's duplicate check, stop-job, a node's facts) | a search across partitions: `docType` Order, `id.keyword` = the id; the ordering account is its `partition` |
| get-orders (`phase`, `limit`), get-workloads | `docType` Order in the tenant's partition, `phase.keyword` (or not ended), newest `queuedAt` first |
| get-usage | the tenant's orders (up to 10 000): those with a `startedAt` for the jobs and `spent` (to `endedAt`, or now while live; `outcome` lost = end inferred), and the live ones for `held` (what is left of `deadlineSeconds` at `pricePerSecond`, the whole deadline for one not started yet); the cap: the Account's `capAmount`/`capCurrency` when set, else the API's `SpendingCapAmount` and the menu's currency |
| get-nodes | `docType` Node in the tenant's partition |
| a workspace member's open-node, close-node, retire-node, and onboard-node again (Windlet.Ui#223) | the Node by `name.keyword` in the workspace's partition: its `broughtOnBy` against the member, and for onboard-node its `status` |
| `TryGetCashAsync(tenant)`: get-cash, and `cashCustomerRef` for start-top-up and open-payment-portal, never served | GET `_id` `{tenant}:cash`, `docType` Cash; no document is an account that never held any |
| `TryGetCashFactAsync(tenant, type, ref)`: grant-cash's check of a grant id, refund-cash's of a purchase and of what came back | GET `_id` `{tenant}:cash:{type}:{ref}`, `docType` CashFact |
| `TryGetCashTakenBackAsync(tenant, payment)`: refund-cash's sum of what left a payment | `docType` CashFact in the tenant's partition, `cashFactType.keyword` CashTakenBack, `cashPaymentRef.keyword` the payment |
| `TryGetCashHistoryAsync(tenant, from, to, after, limit)`: get-cash-history | `docType` CashFact in the tenant's partition, newest `cashKey.keyword` first, below `after`, `applies` in the range |
| get-node | the Node by `name.keyword` in the tenant's partition, then its workloads: `docType` Order, `nodeId.keyword` = the node's id, **across partitions** (the holder is the order's `partition`, shown opaque to another account) |
| the onboarding claim (`POST /api/best/auth/node-onboarding`) | the Node by `name.keyword` in the fleet's partition (`FleetTenantId`): its `status`, `tokenHash` and `expiresAt`, then its `keyHash` once claimed |
| get-fleet, get-fleet-node (the admin lane) | every `docType` Node across partitions (the fleet's and those registered on an account), or one by `id.keyword` across partitions or by `name.keyword` in a partition, with its key's `keyLabel`, `keyCreatedAt` and `keyRevokedAt`; every live Order with a `nodeId`, across partitions, for the orders on each node; and a node's workloads as get-node reads them |
| get-market-board (market-pm's) | every live Order across partitions with its floors (`memoryBytes`, `computeApi`, `computeVersion`, `hostMemoryBytes`), its `diskBytes` and `imageBytes` (the image's layers as the platform's registry holds them, Windlet.Ui#62), its `network` and `sitesJson` (Windlet.Ui#104), its node floors (`imageRoomFloorBytes`, `downloadFloorBytesPerSecond`, served as `image_room_floor_bytes` and `download_floor_bytes_per_second`, Windlet.Ui#167), where it is placed and since when; every Node with a `keyHash`, across partitions; the pending outputs |
| get-menu | the menu is the API's configuration; whether a size is offered and available now is read from the Nodes holding a `keyHash` and the live Orders with a `nodeId`, across partitions |
| recall-memories (a workspace's route) | `docType` Memory in the workspace's partition, filtered on `status.keyword` (live unless asked), `memoryProject.keyword`, `memoryIssue.keyword`, `memoryKind.keyword` and a `memoryTags.keyword` wildcard `*|tag|*`, sorted by `createdAt` then `id.keyword`, a page at a time after the last one's instant and id |
| list-memory-projects (a workspace's route) | `docType` Memory in the workspace's partition, a terms aggregation on `memoryProject.keyword` with a `status.keyword` live filter under each bucket; a refusal has no project |

Every order view also returns `cloud` (the Order's `cloud`, `windlet` for Windlet's own market) and its `attempt` with the
attempts before it (`attemptsJson`, never their nodes to an account); get-market-board reads the nodes from there
(`tried_nodes`) and `requeuedAt`. Field names are camelCase
as the client maps them; a string is matched exactly on its `.keyword` sub-field.

## Run it

```bash
cd src
dotnet build Windlet.Synchroniser.slnx
dotnet test Windlet.Synchroniser.slnx
cd Synchroniser && dotnet run     # GET http://localhost:5185/health (ASPNETCORE_URLS overrides)
```

`appsettings.json` + `appsettings.dev.json` (environment `dev`, which the launch profile sets): a local KurrentDB on `:2113`,
Elasticsearch on `:9200` and RabbitMQ on `:5672` (`BUS_LINK`, the change stream) with the testbed's well-known local defaults. Without `ASPNETCORE_ENVIRONMENT` (an image) only
`appsettings.json` and the environment are read, under the same names; no secret is ever committed. `FleetTenantId` (default
`fleet-001`) is the account that owns the platform's own nodes; Windlet.Api's setting of the same name must say the same. `CatchUpFrom` is 0: every start replays `$all` from the beginning over the index the last
start left (1 resumes from the position stream, 2 starts live). While it does, what the API's gate lets a key in by and
its device flow mints a key from (the Account, Administrator, Node, Registration and AdminRegistration documents), a
workspace's people (Member, Membership, Invitation; the deletes of the first two too, `DeleteHeldUntilLive`, so a replayed removal never puts out someone who came back), and the
platform's settings it serves every account (PlatformSetting), an account's own (TenantSetting) a person's own model key (ModelKey, its delete too) and an account's own training templates (Template, their deletes too), stay in the write buffer and land only at the hand-over to
live (`PlatformDocumentRepo.HeldUntilLive`): the index keeps them as the last start left them, so a replayed key that was
later revoked or replaced never reads as live in between (Windlet.Ui#28), nor a setting's value an administrator replaced
(Windlet.Ui#47). An answer (SupportReply) is held too, so a rebuild never offers market-pm an email already sent. The other documents flush on the interval as before.

The tests need nothing: the folds run over an in-memory store (`PlatformTests`), the store over a fake Elasticsearch
(`DocumentRepoTests`, `SharedIndexTests`), the subscription's dispatch (`FoldAsync`: what is passed over, a lane's old account
skipped, a fold the store could not serve tried again, backing off to every 30 seconds, until it lands, so no later event
moves the checkpoint past it; a fold the store refuses as it is logged and passed at once) in `DispatchTests`, and the catch-up runs the real
service over the real store twice
(`CatchUpFoldTests`): over the fake, and over a local Elasticsearch wherever one answers on loopback, in one throwaway
replica-less index deleted after each test.

The local gate, the one CI runs: build and test in Release, ending in `GATE GREEN`:

```bash
pwsh scripts/gate.ps1        # or scripts/gate.sh
```

## How it is built and shipped

The workspace's lifecycle is [`Windlet.Api/SDLC.md`](https://git.dotquant.io/amarcode-studios/Windlet.Api/src/branch/main/SDLC.md), with the local testbed `Windlet.Api/TESTBED.md`: every change on
`main`, proven on the testbed and reviewed (`/windlet-review`) before the push, then deployed by
`Windlet.Api/testbed/deploy-prod.sh`. This repository's own rules are [`.github/instructions/general.instructions.md`](.github/instructions/general.instructions.md);
[`CLAUDE.md`](CLAUDE.md) is the assistant's reading of both, with the projection's rules.
