# How Windlet.Synchroniser is built and shipped

> Written 2026-10-23, when the projector started from a copy of Sudio's synchroniser and took the lifecycle of Windlet.Api
> and Windlet.Accounting with it: every change on `main`, reviewed and proven locally before the push, and the push is the
> release. This is the one place the lifecycle is written down. Open work of any kind (a task, a bug, an owner decision,
> the plan of a feature) is an issue on the Behavioralstate board (behavioralstate/spec, the `windlet-01` epic #55 and its
> slices), never a file.

## 1. Intake — a request becomes a plan before it becomes code

- Requests arrive from the owner, from the API's builder (what a query needs to read, as a comment on the slice's issue)
  and from the builders of the components whose events land here. Ambiguity is resolved by reading the live system and
  the spec, never by guessing.
- Anything spanning more than one repository gets an issue on the board: the problem; the outcome from the agent's
  side; numbered decisions; changes by repository; the order in slices; what waits on the owner. The issue IS the plan:
  no plan, task list or TODO document is kept as a file, in any repository, because a file of open work goes stale the
  day after it is written and then reads as true. When the feature is live the issue closes, and the principles it
  established move into this file or the README.
- **Status**: Backlog when it cannot start yet; Ready when it can be picked up; In progress once work starts; In
  review from the review pass until the push (§4); Done when it closes.

## 2. Design rules every change is held to

- This service is the only writer of Windlet's read model: it sends no command. A component appends events; the API reads
  the documents.
- Every state change is told: a fold that changed a document tells the owning account's group on the hub (`/synchub`) once
  the document has landed, ids and a status only, never data and never a secret. The hub opens an account's group only to a
  Hanko session that may see that account.
- ONE document class (`PlatformDoc`), flat, in ONE index every account shares; an entity is a `DocType` value and the
  fields it needs, never a second class or a second index without the reason written in the README. Every document lives
  in a partition (the account, or `platform-001` for what belongs to nobody yet) and is stored under `{partition}:{id}`.
- Whatever a projection needs is ON THE EVENT; the only lookups are into this read model, through the store, buffer
  first. A fact about a document never declared is a gap, logged, never a document made from half a history. An event
  that a query needs and no component raises is named in the README and on the slice's issue, never invented here.
- Catching up folds exactly as live does (the store's contract in `Core/DocumentRepo`), and every start replays the whole
  history over the index the last start left.
- No secret in a document or a log: a key is a hash, a registration's id (a device code) is never logged. No secret in
  any file of the repository: the host reads the environment, and `appsettings.dev.json` holds only the testbed's local
  defaults.

## 3. Build — tests first, in a fixed order

- Contracts (the event's POCO, copied from the component's shape) → Platform (the DocType's fields, the fold) → Tests
  (the fold through `ProcessEventAppeared` over the in-memory store; the store's behaviour over the fake Elasticsearch; a
  fold that reads what the history wrote, through `CatchUpFoldTests`) → README (the doctype table, the events, what the
  API reads).
- A change to the store is proven over the fake Elasticsearch and over a local one where it answers
  (`CatchUpFoldTests`, a throwaway replica-less index, deleted after).
- A failing count is never reported as passing.

## 4. Ship — review, prove, push to `main`

- **Every change is made on `main`.** No feature branches, no pull requests: one commit per piece of work, the subject
  one plain sentence saying what changed and why, no type prefix. A commit that finishes an issue says so in its body
  and ends with the Claude Code attribution line. `main` stays protected against deletion and force-pushes.
- **Before the push, two gates, in this order; nothing is pushed while either is open.**
  1. **The local gate**: `scripts/gate.ps1` (or `scripts/gate.sh`) builds and tests the solution in Release and must end
     in `GATE GREEN`. CI runs the same script on the push. A projector has no manifest, so there is no `best-validate`
     here: that is the API's gate.
  2. **The review**: `/workspace-review` with this repository as its argument, a reviewer that has not seen the
     conversation reading everything `main` holds that `origin/main` does not. The author's session verifies each
     finding and fixes it on `main` with a test, or sets it aside with its reason; nothing is dropped silently. Work
     changed after the review is reviewed again, for what is new. The local gate then runs on the head that is pushed.
- **The push is the release**: `git push origin main`, a fast-forward. The first push of this repository is on the
  owner's word.
- CI (`.github/workflows/ci.yaml`) runs the gate on every push to `main`, then builds the image
  `ghcr.io/amarcode-studios/windlet-synchroniser:<sha>`, pushes it to GHCR and opens the pull request on DotQuant.Iac
  that moves `upcloud/windlet/synchroniser/base/deployment.yaml` to it. The owner merges that pull request and Argo CD
  deploys it to the `windlet` namespace.

## 5. Verify, then close the loop

- After a push the API's builder reads the documents through the data reader; what a query cannot read is a comment on
  the slice's issue, answered here.
- A slice's issue closes when every "done when" line on it holds and the gate of every repository it touched is green.

## 6. What we do not do

- No release versions: the sha is the version. No staging: the tests and the local Elasticsearch are the testbed.
- No force-pushes, no skipped hooks, no push with an unfixed review finding or a red gate.
- No feature branches, no pull requests on this repository.
- No open work kept as a document, no `TODO` in the code: an issue on the board.
- No index per account, no nested document, no command sent, no message on the hub that carries data or a secret.
