# CLAUDE.md

How Windlet is built and shipped is [`Windlet.Api/SDLC.md`](https://github.com/Amarcode-Studios/Windlet.Api/blob/main/SDLC.md), the one lifecycle of the six
Windlet repositories, with the local testbed `Windlet.Api/TESTBED.md`; this repository's own rules are
[`.github/instructions/general.instructions.md`](.github/instructions/general.instructions.md). Read both before changing anything, and keep them the current rule when a change moves the process. What the projector is, what it
projects and how to run it is [`README.md`](README.md). In short:

- Every change is made on `main`, one commit per piece of work, the subject one plain sentence saying what changed and
  why, with no type prefix; the one prefix is `Review:` on a commit that answers the review. Commits end with `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`. No branch, no
  pull request. Open work is an issue on the Behavioralstate board (behavioralstate/spec, epic #55), never a plan file or
  a `TODO`.
- Three gates before every push, in this order: the local gate, `scripts/gate.ps1` (or `scripts/gate.sh`), builds and
  tests in Release and must end in `GATE GREEN`; the testbed's lanes for this repository (`Windlet.Api/TESTBED.md`), after
  `Windlet.Api/testbed/restart-component.ps1 synchroniser`; then the review, `/windlet-review`, every finding fixed on `main`
  with a test or set aside with its reason. The gates run again on the head that is pushed; after the push,
  `Windlet.Api/testbed/deploy-prod.sh synchroniser` deploys it to windlet.io.
- The read model is ONE flat class, `Synchroniser.Platform/Model/PlatformDoc`, in ONE index every account shares
  (`Partitioning.SharedIndex`): never a nested object or a list of objects (sub-data is one `*Json` string field), never a
  second document class, never an index per account. A new entity is a `DocTypes` value and its fields. The store stamps
  `Partition` and stores a document under `{partition}:{id}`; a fold never sets either.
- Adding a projection step: (1) the event's POCO in `Contracts/Events/<Category>.cs`, in the component's shape, only what
  a projection reads; (2) a handler in `SynchroniserService.CreateHandlers()`: `EventContext.From(metadata)` → `ToEvent<T>()`
  → load the document to fold onto (`Load` checks its `DocType`) or make it → set flat fields → `Indexer.Index(doc,
  partition)` → tell the account's group; (3) a test in `Tests/PlatformTests.cs` through `Send(evt, correlationId, tenant)`, and in
  `Tests/CatchUpFoldTests.cs` when the fold reads what an earlier event wrote; (4) the README's doctype table and, when the
  API reads a new field, its "What Windlet.Api's data reader queries".
- The account is the partition: `tenant-id`, else the stream's `$correlationId` (both name the account on every event of
  an account's stream, a claimed key's included). What belongs to nobody yet is in `platform-001`. A fact for a document
  never declared is logged and skipped; an event a query needs that no component raises is named in the README, never
  invented.
- THE RULE, every state change is told: a fold that changed a document ends with
  `_publisherService.PublishToTenant(account, message, LiveProcessingStarted)` to the owning account's group (a message type in
  `Core/IPublishService.cs`; the type's name is the SignalR method the page listens for). Ids, a status, the event's name and
  when, nothing else (`PlatformTests` pins the message types' properties); where the page reads by a search, the partition is
  made searchable first (`Indexer.WaitForIndex`, live only). A refusal or a gap tells nothing. The market's facts, and a change to the account
  itself as `AccountChanged`, to one of its nodes (or another account's order on it) as `NodeChanged`, to a workspace's people as `WorkspaceChanged`, to an
  order with no fact of its own as `OrderChanged`, to a registration as `RegistrationChanged` and to its storage as `StorageChanged`, are also told on the change stream (`IChangeStream`, `windlet-changes`): every fact is offered with its store
  position, replay included, and the stream tells what is after its own checkpoint (`ChangeQueue`), so a restart tells on
  from where telling stopped; all an event tells goes in one append. What a node must act on is
  addressed to it (`windletnode`, and `windletaudience: node` on another account's copy), and the orderer's copy of a
  fact about another account's node names neither the node nor its device. The hub (`Hubs/WindletHub.cs`)
  joins a connection only to its own account's group or a workspace it is a member of; never widen it without a test.
- Every read a fold depends on goes through the store (`TryGet`, `Find`, and `FindEverywhere` for who an invitation is for,
  every partition and every buffer), the write buffer first: never `MyElasticClient` around it. Who an invitation is for decides
  no document, only says who to tell, and is looked up only when someone will hear it (live, or past the change stream's
  checkpoint); an unanswered search tries the fold again, so a fold whose writes change what it reads (a close) looks up first. `CatchUpFrom` is 0 everywhere: every start replays the whole history, and what the key gate reads (accounts,
  administrators, nodes, registrations, a workspace's people) and the platform's and an account's settings wait in the buffer for the hand-over (`HeldUntilLive`), never a catch-up flush.
- No secret anywhere: a key is its hash, a registration id (a device code) never reaches a log line, the settings come from
  the environment, and `appsettings.dev.json` holds only the testbed's local defaults. No release and no version bump
  unasked.
