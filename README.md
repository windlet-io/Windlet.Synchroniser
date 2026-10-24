# Windlet.Synchroniser

The **projector** of Windlet, the platform of Amarcode-Studios that sells GPU workloads by the second
(behavioralstate/spec#55): the one component that writes Windlet's read model. Commands go in through
[Windlet.Api](../Windlet.Api); the components (today [Windlet.Accounting](../Windlet.Accounting)) append events to
KurrentDB and nothing else; this service subscribes to `$all` filtered on the stream prefix `Windlet`, folds the events into
ONE flat Elasticsearch document class in ONE index every account shares, and Windlet.Api's data reader answers the UI's and
the agents' queries from those documents. The components never touch Elasticsearch, and this service never sends a command.
Right after a projection lands it tells the account's open pages what changed over a SignalR hub (`/synchub`, one group per
account), so a page re-reads.

It is Sudio's synchroniser (itself DotQuant's `Synchroniser.Alerts` pattern) without Sudio's film domain, its presence
leases, its agents' keys on the hub and its RabbitMQ change stream: the subscription, the store with its write buffer and
flush-gated checkpoint, the doctype mechanism, the hub for the pages, the health endpoint and the tests of each are kept.

```text
KurrentDB $all (Windlet*) ──▶ Synchroniser.Platform (one SyncroniserServiceBase<PlatformDoc>) ──▶ windlet-platform
                                   │  position stream windlet-platform-position                 one index, every account:
                                   │                                                           _id {partition}:{id}, partition, docType
                                   ├─ the API's data reader reads by id and by search, held to a partition
                                   └─▶ IPublishService.PublishToTenant ──▶ WindletHub /synchub group {account} ──▶ Windlet.Ui
                                       AccountChanged · RegistrationChanged · SupportMessageChanged   (ids + status + event name, never data)
```

## The hub: what the UI is told

Windlet.Ui does not connect to the hub yet: its live channel today is the API's event stream (its instructions: "No channel stands
in for another"), so taking the hub up is a change of the UI's, to be agreed on spec#120. What follows is the contract it
connects to.

A page connects to `/synchub` (SignalR) with the person's Hanko session: the `hanko` cookie when the site and the hub share
a host, else a Bearer header or `access_token` on the query (SignalR's `accessTokenFactory`). It calls
`JoinTenantGroup(accountId)` and listens for the messages by name; `LeaveTenantGroup(accountId)` leaves.

- A connection joins only the group of an account its person may see: their own (the session's subject is the account id),
  or an organisation whose `Account` document names them its owner and is not closed. Any other id joins nothing.
- A message is told only once its document has landed, and only live: a catch-up after a restart tells nothing. Where the
  page reads by a search (the support thread), the partition is refreshed first, so the re-read sees it.
- A message carries the account (`tenantId`), the event's name (`event`), when it applied (`applies`) and at most an id and a
  status: never the event's data, a registration's id (its device code), a user code, a key's hash, an email or a message's
  words. The page re-reads through the API, under the API's rules.

| Message | Told to | When |
|---|---|---|
| `AccountChanged` | the account; for a new organisation also its owner (with the organisation's id) | onboarded, billing identity set, key issued, key revoked, closed |
| `RegistrationChanged` (`status`) | the account that decided | an agent's registration approved, denied, claimed |
| `SupportMessageChanged` (`messageId`, `author` user or support) | the account | a message on its support thread |
| `AccountChanged` (`event` TenantForgottenV1) | the account | the account forgotten: every document of its partition deleted |

Orders, workloads and nodes will tell their own messages when their events exist. Settings: `AllowedOrigins` (the site's
pages: `https://windlet.io`, `https://www.windlet.io`; the dev server on the testbed), `HankoIssuer`, `HankoAudience`
(comma-separated, any one accepted) and `HankoJwksEndpoint`, from the environment; no Hanko issuer = no session is accepted
and nobody joins anything.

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
| `Account` | the account, its id | `IndividualOnboardedV1` (kind individual, email), `OrganisationOnboardedV1` (kind organisation, name, owner, billing identity), `BillingIdentitySetV1` (the whole identity, replaced), `ApiKeyGeneratedV1` (`keyHash`, `keyLabel`, `keyCreatedAt` = `$applies`; a key claimed through a registration is recorded on the account's stream like one minted on the page), `ApiKeyRevokedV1` (the key cleared, the account open), `AccountClosedV1` (`closedAt`, the key cleared) | get-account; the API's key gate and the tenants root (by `keyHash`) |
| `Registration` | `platform-001`, the registration id (the device code: never logged) | `RegistrationRequestedV1` (pending, `userCode`, `agentLabel`, `expiresAt`, `connection`, `credentialLifetime`), `RegistrationApprovedV1`, `RegistrationDeniedV1`, `RegistrationClaimedV1` (`status`, `tenantId` of the account that decided) | get-registration (by `userCode`), the device flow's polling and claim |
| `AdminRegistration` | `platform-001`, the registration id | `AdminRegistrationRequestedV1`, `…ApprovedV1`, `…DeniedV1`, `…ClaimedV1` | the admin lane, when the API has one |
| `Administrator` | `platform-001`, the administrator's id | `AdminKeyIssuedV1` (born with the first key), `AdminKeyRevokedV1` | the admin lane's key gate |
| `Feedback`, `SupportReply` | the account, the message id | `FeedbackSubmittedV1`, `SupportReplyPostedV1`, `SupportReplyPostedV2` (one document per message, written once: an id naming a document of another kind, or an earlier message with other words, is refused and logged) | the support thread, when the API serves it |
| `Order` | the ordering account, the order id | **no event yet** (below) | get-orders, get-workloads, get-usage, get-node's workloads |
| `Node` | the operator's account, the node id | **no event yet** (below) | get-nodes, get-node, the node keys on get-account, the node's key gate |

`Order` and `Node` are in the model (`Model/PlatformDoc.cs`) with the fields the queries read, so the API's reader and the
component that will raise their events have one shape to meet; nothing writes them until the events exist. Usage is not a
document: get-usage is computed at read time from the orders, as the API's in-memory platform computes it now; the cap
will be on the `Account` once an event sets it.

## What the queries need that no event carries yet

The set is a best guess while the UI is built beside it; none of these is invented here.

1. **Nodes**: registered (name, the node key's hash, when), its key revoked, its state changed (registered → up → lost, the
   driver, the devices as reported). The readings themselves are not events: a reading that changes no state appends
   nothing, so the state change and the device set it reports are the facts; how recent a reading is stays the API's.
2. **Orders**: queued (size, the receipt's price per second and currency, the deadline), placed (node id, node name,
   device, attempt), pulling, started (best-peer's job id), and ended as finished, failed, stopped or lost (outcome,
   reason); the stop asked (`JobStopping`). The API's stream already names them (`JobQueued`, `JobPlaced`, `ImagePulling`,
   `ImagePulled`, `JobStarted`, `JobFinished`, `JobFailed`, `JobStopped`, `JobStopping`); no component appends them to
   the store yet.
3. **The spending cap**: an event that sets the account's cap; until then `capAmount` is null and the API uses its default.
4. **An organisation's people**: only its owner (`ownerId`) is known; members come with spec#123's `Collaborating` events.

A key's `last_used_at` is not an event and never will be (it would append on every call); the API keeps it or leaves it out.

## What Windlet.Api's data reader queries

Windlet.Api reads the accounts, their keys and the agents' registrations from this index (`IAccountStore`, its
`DataReader.Elastic/ElasticAccountStore`); its market (orders, nodes) is still in its own memory until spec#127, and the
rows marked so are what its reader will query then. Every search is filtered on `partition.keyword` and
`docType.keyword` unless said otherwise:

| The API needs | It reads |
|---|---|
| `TryGetAccountAsync(tenant)`: get-account, and the key gate | GET `_id` `{tenant}:{tenant}`, `docType` Account; the gate opens with a key when the Account's `keyHash` equals its hash and `closedAt` is null; its `applies` (the stamp of the last fact folded onto it) is how the token endpoint tells, two bounds after a claim, an account that moved past the claim from one whose fold has not reached it |
| `TryFindTenantByApiKeyHashAsync(hash)`: the tenants root, the token endpoint's settle | a search across partitions: `docType` Account, `keyHash.keyword` = hash, no `closedAt`; the answer is the one `partition` the hits name (none, or more than one: no answer), confirmed by a GET of that Account |
| `TryGetRegistrationAsync(id)` | GET `_id` `platform-001:{id}`, `docType` Registration; its `connection` and `credentialLifetime` are the token answer's name and the key's lifetime |
| `TryGetPendingRegistrationByUserCodeAsync(code)` | partition `platform-001`, `docType` Registration, `userCode.keyword` = the normalised code (or, for an 8-symbol one, its `XXXX-XXXX` form), `status.keyword` pending (expired is derived from `expiresAt`) |
| a node's key (spec#127) | `docType` Node, `keyHash.keyword` = hash in the tenant's partition; for the tenants root, the same search across partitions, the answer the Node's `partition` |
| get-orders (`phase`, `limit`), get-workloads (spec#127) | `docType` Order in the tenant's partition, `phase.keyword` (or not ended), newest `queuedAt` first |
| get-usage (spec#127) | the tenant's orders: those with a `startedAt` for the jobs and `spent` (to `endedAt`, or now while live; `outcome` lost = end inferred), and the live ones for `held` (what is left of `deadlineSeconds` at `pricePerSecond`, the whole deadline for one not started yet); the cap: the Account's `capAmount`/`capCurrency` when set, else the API's default (today `Fake.CapAmount` and the menu's currency) |
| get-nodes (spec#127) | `docType` Node in the tenant's partition |
| get-node (spec#127) | the Node by `name.keyword` in the tenant's partition, then its workloads: `docType` Order, `nodeId.keyword` = the node's id, **across partitions** (like the key searches, not held to one; the holder is the order's `partition`, shown opaque to another account) |
| get-menu | not a projection: the menu is the API's configuration |

Every order view also returns `cloud` (the Order's `cloud`, `windlet` for Windlet's own market). Field names are camelCase
as the client maps them; a string is matched exactly on its `.keyword` sub-field.

## Run it

```bash
cd src
dotnet build Windlet.Synchroniser.slnx
dotnet test Windlet.Synchroniser.slnx
cd Synchroniser && dotnet run     # http://localhost:5185/synchub, GET /health (ASPNETCORE_URLS overrides)
```

`appsettings.json` + `appsettings.dev.json` (environment `dev`, which the launch profile sets): a local KurrentDB on `:2113`
and Elasticsearch on `:9200` with the testbed's well-known local defaults. Without `ASPNETCORE_ENVIRONMENT` (an image) only
`appsettings.json` and the environment are read, under the same names; no secret is ever committed. `CatchUpFrom` is 0: every start replays `$all` from the beginning over the index the last
start left (1 resumes from the position stream, 2 starts live).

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

The workspace's lifecycle is [`Windlet.Api/SDLC.md`](https://github.com/Amarcode-Studios/Windlet.Api/blob/main/SDLC.md), with the local testbed `Windlet.Api/TESTBED.md`: every change on
`main`, proven on the testbed and reviewed (`/windlet-review`) before the push, then deployed by
`Windlet.Api/testbed/deploy-prod.sh`. This repository's own rules are [`.github/instructions/general.instructions.md`](.github/instructions/general.instructions.md);
[`CLAUDE.md`](CLAUDE.md) is the assistant's reading of both, with the projection's rules.
