# Windlet.Synchroniser: the rules every change is held to

Windlet.Synchroniser is the projector: the only writer of Windlet's read model and of the change stream that tells what changed. How a change
gets from a requirement to production, for the five Windlet repositories together, is the workspace's lifecycle,
[`Windlet.Api/SDLC.md`](https://git.dotquant.io/amarcode-studios/Windlet.Api/src/branch/main/SDLC.md); these are the rules of this
repository's own that it holds every change to, and what its reviewer reads with it.

## Design rules

- This service is the only writer of Windlet's read model: it sends no command. A component appends events; the API reads
  the documents.
- Every state change is told: a fold that changed a document ends by telling the change stream, in one append, what a page
  or an agent must re-read, once the document has landed and, where its reader searches, is searchable; never a secret. The
  change stream is the one way a page, an agent or a node hears a change.
- The market's facts are told as data on the change stream (`IChangeStream`, the RabbitMQ stream
  `windlet-changes` the API serves as the account's events), live once the document is searchable, and after a restart
  from the stream's own checkpoint (`windlet-changes-position`, moved only once the broker holds the event), never "live
  only": what a node
  must act on is addressed to it, and another account's node is opaque to the orderer (no node name, no device, the
  source `windlet-node`). Each fact is told once more to the reserved tenant `admin-001` (the admin feed), with the ordering
  account and the node's id added and never the order's args; no account's id is ever `admin-001`. A change to the account
  itself is told to it as `AccountChanged` (the event's name, unversioned, and when, never its data), never a `price.` setting,
  a change to one of its nodes but its state as `NodeChanged` (the node's name and the event's name, never its key), and a
  change to a workspace's people as `WorkspaceChanged` (the workspace's id and the event's name, never an email) to the workspace,
  each person it concerns and the accounts an invitation is for, looked up by its email only when someone will hear it: an event past the change stream's checkpoint.
  Another account's order moving on a node (placed, a node fact, a stop, an end, requeued off it; never its metering, landings,
  port or output) is `NodeChanged` to the node's account, never naming the order; an
  order's fold with no fact of its own is `OrderChanged` (the order's id and the event's name); a registration decided or claimed
  is `RegistrationChanged` (its status and the agent's label, never its id nor its code); an object stored or deleted, an object's or
  an output's own keep set, or a model's tag or name, is `StorageChanged` (the event's name, never the key nor the model).
  All one event tells goes in one append: a second append at the same position is taken as told already.
- ONE document class (`PlatformDoc`), flat, in ONE index every account shares; an entity is a `DocType` value and the
  fields it needs, never a second class or a second index without the reason written in the README. Every document lives
  in a partition (the account, or `platform-001` for what belongs to nobody yet) and is stored under `{partition}:{id}`.
- Whatever a projection needs is ON THE EVENT; the only lookups are into this read model, through the store, buffer
  first. A fact about a document never declared is a gap, logged, never a document made from half a history. An event
  that a query needs and no component raises is named in the README and on the slice's issue, never invented here.
- Catching up folds exactly as live does (the store's contract in `Core/DocumentRepo`), and every start replays the whole
  history over the index the last start left. A document an outside reader acts on as it stands (what the API's key gate
  and device flow read, a workspace's people, the platform's settings and an account's own) waits in the write buffer for the hand-over to live (`HeldUntilLive`), so a replayed key the store
  has since taken back never reads as live in between; so does the delete of a document a later event may make again (`DeleteHeldUntilLive`: a member removed who came back).
- No secret in a document or a log: a key is a hash, a registration's id (a device code) is never logged. No secret in
  any file of the repository: the host reads the environment, and `appsettings.dev.json` holds only the testbed's local
  defaults.

## Build

- Contracts (the event's POCO, copied from the component's shape) → Platform (the DocType's fields, the fold) → Tests
  (the fold through `ProcessEventAppeared` over the in-memory store; the store's behaviour over the fake Elasticsearch; a
  fold that reads what the history wrote, through `CatchUpFoldTests`) → README (the doctype table, the events, what the
  API reads).
- A change to the store is proven over the fake Elasticsearch and over a local one where it answers
  (`CatchUpFoldTests`, a throwaway replica-less index, deleted after); a change to a fold, on the workspace testbed too
  (`Windlet.Api/TESTBED.md`): the accounts lane, on an event recorded after the restart.
- A failing count is never reported as passing.

## Logs

- Logs leave the host twice: the console stays one readable line for people (`kubectl logs`, the testbed), and `AddShippedLogs` sends the same lines over OTLP to the log store when `OTEL_EXPORTER_OTLP_ENDPOINT` is set (the IaC sets it, with `OTEL_SERVICE_NAME` and `service.namespace=windlet`); unset, nothing ships. The store's format never touches the console. Lines outlive the pod for 90 days: read them with `get-log-summary` and `list-log-lines`.
