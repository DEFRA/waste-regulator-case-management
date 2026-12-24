# Case framework (backend)

The case management system manages **cases**. Each case type is a state
machine held as configuration in the `caseModuleConfig` collection, so the
engine serves every case type with the same endpoints, rules and timeline.

## Goals

- **Adding a case type is one configuration file.** No code changes.
- It is obvious from reading a case type's configuration which
  **transitions** are allowed from each **state** of the case.

## Building blocks

Defined in `WasteRegulatorCaseManagement/Cases/`:

| Type | Purpose |
| --- | --- |
| `CaseState` | Identifier + display name for a state. `IsTerminal` marks completion states (e.g. accepted/cancelled). `PublishesCompletionEvent` (default `true`) says whether closing a case into a terminal state publishes its completion event. |
| `CaseTransition` | A named action (`accept`, `cancel`) that moves a case from one state to another. |
| `CaseModuleConfig` | A case type: `CaseType`, `DisplayName`, `TemplateVersion`, `InitialStateId`, `States`, `Transitions`, the optional `Reopen` and `SourceSystem` workflows and `CallbackMappings`. Stored in the `caseModuleConfig` collection with the case type as its id. |
| `CaseReopenWorkflow` | A case type's reopen workflow: `FromStateIds`, `ReopenedStateId`, `States` and `Transitions` (see [Reopen workflow](#reopen-workflow)). |
| `CaseSourceSystemWorkflow` | What a change made in the source system does to a case: `States` and `Moves` (see [Source system changes](#source-system-changes)). |
| `CaseModuleConfigLoader` | Startup hosted service: writes the configurations embedded under `Cases/CaseModuleConfigs/` to the database, then loads every case type in the database into the registry. |
| `CaseRegistry` | Lookup of every loaded case type. |
| `ICaseService` | Framework service object that drives state transitions. Resolves the case, validates the request against the type, calls back the source system when a case concludes, persists the change and appends a timeline entry. |
| `Case` | The persisted case: id, case type, state id, terminal flag, submitted-at, last-modified-at, submitted-by (CDP client id), the intake fields (source system id, callback URL, nation, org id, producer type, display data) and the timeline. |
| `ICasePersistence` | Framework-owned MongoDB persistence for `Case`s. |
| `CaseModuleExtensions` | `AddCaseFramework()`. |

> The **state engine** validates progressions and handles the
> corresponding HTTP requests.

## Ingestion API

The framework exposes generic, type-agnostic endpoints for accepting,
listing and progressing cases. They live in `CaseEndpoints` and
are mounted by `MapCaseFrameworkEndpoints()`:

| Method | Route | Description |
| --- | --- | --- |
| `POST` | `/cases` | Submit a new case. Body: `{ "caseType", "sourceSystemId", "completionEvent", "nation", "orgId", "producerType"?, "displayData"? }` — see below. The `caseType` must be a case type in `caseModuleConfig`; the server stamps the case with the type's `InitialState`, the caller's CDP client id and a server-side timestamp. Returns `201 Created` with `Location: /cases/{id}`; a `sourceSystemId` that already has a case of that `caseType` returns that case with `200 OK` and `X-Idempotent-Replay: true`. |
| `POST` | `/cases/source-changes` | Move the case of a submission that changed in the source system. See [Source system changes](#source-system-changes). |
| `GET` | `/cases/search` | Search the caller's nation by organisation name or organisation ID. `search` is required and matched partially, ignoring case, against `displayData.organisationName` and `displayData.organisationReference`. Optional filters: `caseType` (repeatable), `producerType` (repeatable), `relevantYear` (obligation year from display data). Optional ordering: `sort=date` (the default, and the only order search supports) sorts by `submittedAt`, with `dir=asc` or `dir=desc` (default `desc`). Nation comes from the caller's `user:nation` claim. Returns cases in any state, including the reopen states but not [removed ones](#removed-cases), each with the actions its state allows (`availableActions`). Same paged envelope as `GET /cases`. |
| `GET` | `/cases/{id}` | Fetch a single case by id, projected with the actions its current state allows (`availableActions`). They do not depend on the caller: only the case's assignee can apply them. A [removed case](#removed-cases) returns `404`. |
| `GET` | `/cases` | List persisted cases (with the same projection) except [removed ones](#removed-cases), newest first, with filter / search / pagination per RA-93. Query string parameters: `caseType` (repeatable), `stateId` (repeatable), `search` (matched against the start of the case id), `sort` and `dir` (see [Sorting the list](#sorting-the-list)), `page` (1-based, default 1), `pageSize` (default 20, capped at 100). Returns a paged envelope: `{ items, totalCount, page, pageSize }`. |
| `POST` | `/cases/{id}/actions/{actionId}` | Invoke a named action declared by the type's transitions, with an optional body `{ "decision": { field: string }, "actorName", "actorEmail" }` (see below). `409` if the case is in a terminal state, or is not assigned to the caller (title `Not assigned to caller`); `400` for unknown actions, transitions whose from-state does not match, and a decision missing a field the transition requires. |
| `POST` | `/cases/{id}/reopen` | Reopen a closed case through its case type's reopen workflow, with a body `{ "reason", "actorName", "actorEmail" }`. See [Reopening a case](#reopening-a-case). |

These endpoints require authentication via the CDP client id
header (`x-cdp-client-id`) per RA-89/RA-85b.

### Intake fields

Only the Case Intake Processor may create cases or apply source system
changes: `POST /cases` and `POST /cases/source-changes` require the
`CaseIntake` policy, which matches the API-key-verified client id against
`Auth__CaseIntakeClientId` (default `case-intake-processor`). The new case's
`case-created` timeline entry is attributed to `service:<client id>`.

| Field | Required | Notes |
| --- | --- | --- |
| `sourceSystemId` | Yes | Immutable reference to the submission in the source system. Unique per case type: one case of a type per submission. |
| `completionEvent` | Yes | Immutable `{ "eventType": string, "payload": object }` template used to build the SNS completion message when an action moves the case into a terminal state that publishes one (see [Completion events](#completion-events)). String values may use `{{actor.*}}`, `{{decision.*}}` and `{{state.*}}` placeholders (see below). |
| `nation` | Yes | `ENGLAND`, `WALES`, `SCOTLAND` or `N_IRELAND`. |
| `orgId` | Yes | The submitting organisation's id in the source system. |
| `producerType` | No | Stored and returned uninterpreted (for CSoC, `DIRECT_PRODUCER` or `COMPLIANCE_SCHEME`). |
| `displayData` | No | Map of field name to `{ "value": string, "type": "string" \| "number" \| "date" \| "boolean" }`, rendered by the caseworker dashboard. Stored and returned without interpretation. |
| `initialState` | No | Bulk load of existing submissions only: start the case in this state of its case type instead of the initial state, so already-decided cases arrive decided. Any of the type's main or reopen states, such as CSoC `REOPENED`, `CANCELLED_AFTER_REOPEN` or `CLOSED_NO_CHANGE`; any other value returns `400`. A case started in the reopened state is open and not assigned. |
| `createdAt` | No | Bulk load only: ISO 8601 submission time to keep as `submittedAt`, preserving queue order. |
| `closedById` / `closedByName` / `closedAt` | No | Bulk load only: who closed the case in the source system and when, kept as `ClosedById` / `ClosedByName` / `ClosedAt`. Only accepted when the case starts in a terminal state, otherwise `400`. Each can be left out; a blank `closedById` or `closedByName` counts as missing. Leave `closedAt` out when it is not known: it must be a valid date-time. |

The case management service holds a reference to the submission, not its
content: anything else a caseworker needs is fetched from the source system.

### Decisions

A transition can list `requiredDecisionFields` in its case type
configuration; the action is refused with `400` unless the request's
`decision` supplies each of them as a non-blank string. CSoC `cancel`
(from `SUBMITTED` or `REOPENED`) and `close-no-change` require `reason`:

```json
{ "decision": { "reason": "Submitted against the wrong obligation year." } }
```

The decision is stored on the case as `decision` and on the action's
`state-changed` timeline entry as `decision.<field>` details. Reopening the
case clears `decision`; the earlier decision stays on the timeline.

### Completion events

When an action moves a case into a terminal state, the service renders
the stored `completionEvent.payload` template and writes a
**completion envelope** on the `state-changed` audit event in the same Mongo
transaction as the case update ([ADR-0012](adr/0012-case-completion-events.md)).
A background processor then publishes the envelope to the completion SNS topic
(`CaseCompletionEventProcessor:TopicArn`). A reopened case that is closed
again publishes again: CSoC `cancel` from `REOPENED` sends the same event
as any cancel, with `stateId: CANCELLED_AFTER_REOPEN` and `status: Cancelled`.

A terminal state with `"publishesCompletionEvent": false` opts out: the
action closes the case exactly as usual (closure fields set, assignee
cleared, `state-changed` timeline entry and audit event), but no completion
envelope is written, so nothing is sent to the source system. CSoC
`CLOSED_NO_CHANGE` is such a state: the CSoC stays accepted in Waste
Obligations. Reopening a case never sends a completion event.

Placeholders in string values are filled from the acting user (`{{actor.id}}`
from the `x-cdp-user-id` header, and `{{actor.email}}` and `{{actor.name}}`
from the request's `actorEmail` and `actorName`), the decision
(`{{decision.<field>}}`) and the terminal state (`{{state.callbackStatus}}`
resolves to the terminal state's `displayName`).
Missing `decision.*` values become JSON `null` (for example `reason` on accept).
Missing `actor.*` or `state.*` values return `400` and leave the case
non-terminal.

The published JSON envelope includes `eventId`, `caseId`, `caseType`,
`sourceSystemId`, `orgId`, `stateId`, `occurredAt`, `eventType` and the
rendered `payload`. SNS message attributes carry `caseType` and `eventType`.
`eventId` matches the audit outbox document id so consumers can dedupe retries.

CSoC intake typically supplies:

```json
{
  "eventType": "csoc.case.concluded",
  "payload": {
    "status": "{{state.callbackStatus}}",
    "reason": "{{decision.reason}}",
    "user": {
      "id": "{{actor.id}}",
      "email": "{{actor.email}}",
      "name": "{{actor.name}}"
    }
  }
}
```

After cancel, the rendered payload matches what Waste Obligations expects on
`UpdateComplianceDeclarationRequest` (`status`, optional `reason`, `user`).
Publish failures are retried via `dispatches.completion` until
`MaxDispatchAttempts`, then dead-lettered; the case remains concluded.

### Nation scoping

A caseworker sees and acts on only the cases of their own nation. Every route
except the two intake ones, `POST /cases` and `POST /cases/source-changes`, reads the `x-cdp-user-nation` header (claim
`user:nation`, one of the intake `nation` values): a caller without one gets
`403`, and a case in another nation is `404`, so its existence is not revealed.
The list is filtered to the caller's nation before any other filter applies.

## Adding a new case type

Add a JSON file to `WasteRegulatorCaseManagement/Cases/CaseModuleConfigs/`,
for example `CSoC.json`:

```json
{
  "caseType": "CSoC",
  "displayName": "CSoC",
  "templateVersion": "v1",
  "initialStateId": "SUBMITTED",
  "states": [
    { "id": "SUBMITTED", "displayName": "Submitted" },
    { "id": "CANCELLED", "displayName": "Cancelled", "isTerminal": true },
    { "id": "ACCEPTED", "displayName": "Accepted", "isTerminal": true }
  ],
  "transitions": [
    { "actionId": "accept", "displayName": "Accept", "fromStateId": "SUBMITTED", "toStateId": "ACCEPTED" },
    { "actionId": "cancel", "displayName": "Cancel", "fromStateId": "SUBMITTED", "toStateId": "CANCELLED", "requiredDecisionFields": ["reason"] }
  ],
  "reopen": {
    "fromStateIds": ["ACCEPTED", "CLOSED_NO_CHANGE"],
    "reopenedStateId": "REOPENED",
    "states": [
      { "id": "REOPENED", "displayName": "Reopened" },
      { "id": "CANCELLED_AFTER_REOPEN", "displayName": "Cancelled", "isTerminal": true },
      { "id": "CLOSED_NO_CHANGE", "displayName": "Closed with no change", "isTerminal": true, "publishesCompletionEvent": false }
    ],
    "transitions": [
      { "actionId": "cancel", "displayName": "Cancel", "fromStateId": "REOPENED", "toStateId": "CANCELLED_AFTER_REOPEN", "requiredDecisionFields": ["reason"] },
      { "actionId": "close-no-change", "displayName": "Close with no change", "fromStateId": "REOPENED", "toStateId": "CLOSED_NO_CHANGE", "requiredDecisionFields": ["reason"] }
    ]
  },
  "sourceSystem": {
    "states": [
      { "id": "REMOVED", "displayName": "Removed", "isTerminal": true, "publishesCompletionEvent": false }
    ],
    "moves": [
      { "submissionState": "ACCEPTED", "fromStateIds": ["SUBMITTED"], "toStateId": "ACCEPTED" },
      { "submissionState": "CANCELLED", "fromStateIds": ["SUBMITTED"], "toStateId": "CANCELLED" },
      { "submissionState": "CANCELLED", "fromStateIds": ["ACCEPTED", "REOPENED", "CLOSED_NO_CHANGE"], "toStateId": "CANCELLED_AFTER_REOPEN" },
      { "submissionState": "REMOVED", "fromStateIds": ["SUBMITTED", "CANCELLED", "ACCEPTED", "REOPENED", "CANCELLED_AFTER_REOPEN", "CLOSED_NO_CHANGE"], "toStateId": "REMOVED" }
    ]
  }
}
```

`reopen` is optional (see [Reopen workflow](#reopen-workflow)), and so are
`sourceSystem` (see [Source system changes](#source-system-changes)) and
`publishesCompletionEvent` on a state, which defaults to `true`.

Every file in the folder is embedded in the assembly and written to
`caseModuleConfig` at startup, replacing the stored copy, so a deployment
carries its case types with it. Startup fails if the initial state or a
transition names a state the file does not declare: the initial state and
the main transitions use the main `states`. The order of the states is the
order `sort=status` lists cases in (see [Sorting the list](#sorting-the-list)).
Change `templateVersion` whenever a change would render existing cases
inconsistently (see below).

## Reopen workflow

A case type can declare a reopen workflow in `reopen`, next to its main
workflow. A case type without one can't be reopened. The workflow is
separate from the main one: a reopened case offers only the reopen
workflow's actions.

| Field | Meaning |
| --- | --- |
| `reopen.fromStateIds` | The closed states a case can be reopened from |
| `reopen.reopenedStateId` | The open state a case moves to when it is reopened |
| `reopen.states` | The states used only by reopened cases |
| `reopen.transitions` | The actions a reopened case offers and the state each one moves it to |

The engine treats the reopen states and actions as states and actions of
the case type everywhere, after the main ones: the intake starting state,
terminal checks, available actions, the completion event and `sort=status`.

Startup fails, as for the main workflow, when:

- `reopen` leaves out `fromStateIds`, `states` or `transitions`.
- A state id is declared more than once across the main and reopen states
  (ignoring case).
- A `fromStateIds` entry is not a declared state, main or reopen, or is not
  terminal.
- `reopenedStateId` is not one of the reopen states, or is terminal.
- A reopen transition moves from or to a state that is not a reopen state.

### CSoC reopen states

An accepted CSoC case can be reopened, and so can one closed with no change.
A cancelled one can't.

| State | Closed? | Sends a completion event? | Meaning |
| --- | --- | --- | --- |
| `REOPENED` | No | — | Reopened and waiting for a decision |
| `CANCELLED_AFTER_REOPEN` | Yes | Yes, `status: Cancelled` | The CSoC was cancelled after being reopened |
| `CLOSED_NO_CHANGE` | Yes | No | Closed with no change. The CSoC stays accepted |

| Action | From | To | Needs |
| --- | --- | --- | --- |
| `cancel` | `REOPENED` | `CANCELLED_AFTER_REOPEN` | `reason` |
| `close-no-change` | `REOPENED` | `CLOSED_NO_CHANGE` | `reason` |

These actions are applied through `POST /cases/{id}/actions/{actionId}`
like any other: only the case's assignee can apply them, and `accept` on a
reopened case is refused with `400`. Closing it sets the closure
fields and unassigns it, as for any action that completes a case.

### Reopening a case

```
POST /cases/{id}/reopen
  Body: { "reason": "<why>", "actorName": "<display name>", "actorEmail": "<email>" }
  Authorization: a caseworker in the case's nation.
```

| Field | Required | Notes |
| --- | --- | --- |
| `reason` | Yes | Why the case is reopened. Trimmed; blank counts as missing. Recorded on the `reopened` timeline entry only. |
| `actorName` | No | The caseworker's name, recorded on the timeline and as the assignee name. Trimmed, at most 256 characters. |
| `actorEmail` | No | The caseworker's email. Trimmed, at most 320 characters. Checked but not stored. |

Any caseworker in the case's nation can reopen it: a closed case has no
assignee, so there is no assignee check. A reopen, in one save:

- moves the case to `reopenedStateId` (CSoC `REOPENED`), so it is open again;
- clears `closedById`, `closedByName`, `closedAt` and `decision`; the
  earlier closure and decision stay on the timeline;
- assigns the case to the caller: `assignedToId` and `assignedBy` are the
  caller's `user:id`, `assignedToName` is `actorName`, `assignedAt` is now;
- appends one `reopened` timeline entry ("Case reopened") with
  `fromStateId`, `toStateId` and `reason`, and no separate `assigned` entry;
- sends nothing to the source system: no completion envelope is written.

It returns `200 OK` with the reopened case, its `availableActions` being the
reopen workflow's actions from the reopened state. A case closed in
`CLOSED_NO_CHANGE` can be reopened again.

| Status | When |
| --- | --- |
| `200` | Reopened |
| `400` | The case is open; its case type has no reopen workflow; `reason` is missing or blank; `actorName` or `actorEmail` is too long; the body is not a reopen request |
| `401` | No `x-cdp-user-id` (`user:id` claim) |
| `403` | No `x-cdp-user-nation` (`user:nation` claim) |
| `404` | No such case, or the case is in another nation |
| `409` | The case is closed in a state `fromStateIds` does not list (CSoC `CANCELLED` or `CANCELLED_AFTER_REOPEN`); or a concurrent change, so two simultaneous reopens reopen the case once |

A refused reopen leaves the case unchanged and writes no timeline entry.

### Cases created before a reopen workflow

A new case freezes the case type's `reopen` in its template snapshot, like
its states and transitions (see [Engine resolution](#engine-resolution)). A
case whose snapshot has no `reopen`, because it was created before its case
type had one, uses the live case type's reopen workflow, so it can be
reopened, and then closed, in the same way.

## Source system changes

A submission can change in its source system after its case is created: it can
be accepted, cancelled or removed there. The Case Intake Processor passes each
change on, and `sourceSystem` in the case type says what it does to the case.
A case type without one refuses these changes.

| Field | Meaning |
| --- | --- |
| `sourceSystem.states` | The states only the source system can move a case into. A case in one is hidden from caseworkers |
| `sourceSystem.moves[].submissionState` | The submission's new state, as one of the case type's own states |
| `sourceSystem.moves[].fromStateIds` | The states the case can be in for the move to apply |
| `sourceSystem.moves[].toStateId` | The state the case moves to |

The source system's own statuses stay out of this service: the Case Intake
Processor translates them into the case type's states.

Startup fails when:

- `sourceSystem` leaves out `states` or `moves`, or a move leaves out one of
  its fields.
- A state id is declared more than once across the main, reopen and source
  system states (ignoring case).
- A move names a state the case type doesn't declare. `submissionState` must
  match the declared id exactly.
- Two moves for one `submissionState` start from the same state.

For CSoC:

| `submissionState` | The case is in | It moves to |
| --- | --- | --- |
| `ACCEPTED` | `SUBMITTED` | `ACCEPTED` |
| `CANCELLED` | `SUBMITTED` | `CANCELLED` |
| `CANCELLED` | `ACCEPTED`, `REOPENED` or `CLOSED_NO_CHANGE` | `CANCELLED_AFTER_REOPEN` |
| `REMOVED` | Any other state | `REMOVED` |

In any other state the case is left as it is. The moves only go forward, so a
repeated or late change has no effect. A case type whose submissions can go
back to an earlier state would need its own protection against late changes.

### Applying a change

```
POST /cases/source-changes
  Body: { "caseType", "sourceSystemId", "submissionState", "reason"?, "changedById"?, "changedByName"?, "changedAt"? }
  Authorization: the Case Intake Processor only (the `CaseIntake` policy).
```

| Field | Required | Notes |
| --- | --- | --- |
| `caseType` | Yes | The case type of the submission's case. |
| `sourceSystemId` | Yes | The submission's id in the source system, as sent to `POST /cases`. |
| `submissionState` | Yes | A `submissionState` the case type has a move for, spelled exactly as declared. |
| `reason` | No | Why the submission changed. Recorded on the timeline entry, and as the case's decision unless the case is hidden. |
| `changedById` / `changedByName` | No | Who made the change, at most 128 and 256 characters. Without an id, the timeline names the calling service. |
| `changedAt` | No | When the change was made. Now, if missing. |

Whoever the case is assigned to, a move in one save:

- changes the state and clears the assignee;
- replaces `closedById`, `closedByName`, `closedAt` and `decision` with the
  change's own details, unless the case moves to a `sourceSystem` state: a
  removed case keeps its earlier closure;
- appends one `state-changed` timeline entry ("Changed in the source system")
  with `fromStateId`, `toStateId`, the previous assignee and `reason`;
- sends nothing to the source system: no completion envelope is written.

| Status | When |
| --- | --- |
| `200` | Applied, or left as it was with `X-Idempotent-Replay: true` |
| `400` | A required field is missing or blank, a field is too long, the case type is unknown, or it has no move for `submissionState` |
| `401` | No client id, or its API key is wrong |
| `403` | The caller is not the Case Intake Processor |
| `404` | The submission has no case |
| `409` | A concurrent change |

### Removed cases

A case in a `sourceSystem` state, such as CSoC `REMOVED`, is kept in the
database but hidden from caseworkers. `GET /cases` and `GET /cases/search`
leave it out, every `/cases/{id}` route returns `404`, and bulk assign and
unassign report it as `not_found`. `POST /cases` still finds it, so sending the
submission again doesn't create a second case. A case can't be created in one
of these states.

### Cases created before a source system workflow

The moves are always read from the live case type and are not part of the
template snapshot, so they apply to every case, whenever it was created.

## Template versioning (RA-94)

Cases live for a long time. Their state machine and detail
templates evolve. Once a case has been progressed by an assessor under
v1 of a type, the audit history must continue to make sense even after the
team ships v2. The framework solves this by **freezing the template at
submission**.

### Wiring

`ICaseTemplate` is the slice of `CaseModuleConfig` the engine actually
needs at runtime: `States`, `Transitions`, the optional `Reopen` workflow
and a `TemplateVersion` string.

`CaseTemplateSnapshot` is a sealed, frozen `ICaseTemplate` copied from a
live `CaseModuleConfig` via `CaseTemplateSnapshot.Capture(type)`.

### Storage

`Case` carries two new fields:

- `TemplateSnapshot` — the captured `ICaseTemplate` for the version of
  the type that submitted the case.
- `TemplateVersion` — a copy of the snapshot's version string for cheap
  filtering and surfaceing on the wire.

Both are populated by `POST /cases` before the envelope is persisted.

### Engine resolution

`CaseService.ResolveTemplate(caseRecord)` returns the case's
`TemplateSnapshot` if present, otherwise it falls back to the live
`CaseModuleConfig` from the registry. Every engine operation — action validation,
projection of available actions, reopening — runs
against the resolved template, never the live type. As a result, shipping
v2 of a type cannot retroactively change the rules under which an in-flight
v1 case was being progressed.

There are two exceptions. [Source system changes](#source-system-changes)
always use the live type's moves. The other is the reopen workflow. A snapshot captures the type's
`reopen` along with its states and transitions, and a case whose snapshot
has one keeps it. A snapshot with no `reopen`, taken before the type had
one, is resolved with the live type's `reopen` added, without storing it,
so cases created before the reopen workflow can be reopened.

### Wire format

`CaseResponse` includes `templateVersion`. Clients use it (together
with `caseType`) to pick the correct detail template for the case.

## Assignment (RA-95)

Cases can be assigned to a user. Any caseworker in the case's nation can
assign or re-assign it to any user, and can unassign it; authorization
beyond nation is the frontend's responsibility (see ADR-0005).

Only the assignee can apply an action to a case, so two caseworkers cannot
decide the same one. Anyone else gets `409` with the title `Not assigned to
caller`, and the case is unchanged. The check runs after the action itself is
validated, so an unknown action, a concluded case or a missing decision
field still gets its own answer.

An action that completes a case (moves it to a terminal state) also
unassigns it: the assignee fields are cleared, and the case records who
closed it and when (`closedById`, `closedByName`, `closedAt`).
The previous assignee is kept on that `state-changed` timeline entry. A
closed case cannot be assigned or unassigned again unless it is reopened:
a reopen assigns it to the caller (see [Reopening a case](#reopening-a-case)),
and a reopened case can then be assigned, unassigned and reassigned like
any open case.

The assignee's id and name come from the caller, which holds the
caseworker list. This service does not check them against the Accounts
Service: that service is part of the legacy Azure estate being retired, and
Entra ID is not provisioned yet.

### Identity from the BFF

The client id auth handler (`ClientIdAuthenticationHandler`) reads the
caseworker's id from the `x-cdp-user-id` header as the `user:id` claim,
which `Case.Timeline.PerformedById` records. The caseworker's name and
email are not headers: each request that changes a case carries them in its
body as `actorName` and `actorEmail`, recorded as `PerformedByName` and
rendered into completion event payloads. Both are trimmed, a blank value
counts as absent, and a name over `CaseService.MaxActorNameLength` (256)
or an email over `CaseService.MaxActorEmailLength` (320) characters is
refused with 400. Role membership is not part of the
trust contract — see ADR-0005.

### Storage

`Case` gains these nullable fields:

- `AssignedToId` / `AssignedToName` — the current assignee (snapshot of the
  display name so the UI does not have to look the user up again).
- `AssignedAt` — UTC timestamp of the most recent assignment change.
- `AssignedBy` — id of the user who performed the assignment (for audit).
- `ClosedById` / `ClosedByName` — who applied the action that
  closed the case (the caller's `user:id` and the request's `actorName`,
  or the assignee's name when no `actorName` is sent), or who made the
  source system change (`changedById` and `changedByName`).
- `ClosedAt` — UTC timestamp the case was closed. `LastModifiedAt` is not
  a substitute: a note added later moves it.

An action sets the `Closed*` fields; a case created already closed (such as
a migrated one) gets them from the bulk load, or leaves them null. A reopen
clears them, and a
[source system change](#source-system-changes) replaces them, unless it removes the case.

The Mongo collection has an `assigneeAndSubmitted` index for the common
"my work" / "unassigned" list queries.

### List filters

`GET /cases` accepts these extra query parameters:

| Param | Effect |
| --- | --- |
| `assignedTo=self` | only cases assigned to the caller |
| `assignedTo=others` | only cases assigned to someone other than the caller |
| `assignedTo=nobody` | only cases with no assignee |
| `orgId=<orgId>` | only cases of that organisation |
| `producerType=<producerType>` | only cases of that producer type, such as `DIRECT_PRODUCER`; repeat to match any of several |
| `isTerminal=true` | only concluded cases (`false`: only open ones) |

Repeat `assignedTo` to match any of several: `assignedTo=self&assignedTo=nobody`
lists the caller's cases and the unassigned ones. The caller is the
`user:id` claim. `self` and `others` without one, or any other value,
return 400.

A case closed by an action has no assignee, so `assignedTo=self` and
`assignedTo=others` return only open cases, and `assignedTo=nobody`
returns closed cases too unless `isTerminal=false` is also supplied. Cases
closed before this behaviour keep their assignee.

The reopen states are states like any other on the list, with no new
filters:

- `stateId` takes any main or reopen state. `stateId=REOPENED` returns only
  reopened cases; `stateId=REOPENED&stateId=CANCELLED_AFTER_REOPEN&stateId=CLOSED_NO_CHANGE`
  returns every case in the reopen workflow, including ones the bulk load
  created there.
- A reopened case is open, so `isTerminal=false` returns it, and so do
  `assignedTo=self` / `others` once it is assigned (a reopen assigns it to
  the caller) and `assignedTo=nobody` when it has been unassigned. A case
  closed after being reopened, in `CANCELLED_AFTER_REOPEN` or
  `CLOSED_NO_CHANGE`, is returned by `isTerminal=true`.
- A reopened case's `availableActions` are the reopen workflow's actions.

### Sorting the list

`GET /cases` is newest submitted first unless `sort` says otherwise:

| `sort` | Orders by | Default `dir` |
| --- | --- | --- |
| `name` | `displayData.organisationName.value`, ignoring case and accents | `asc` |
| `date` | `submittedAt` | `desc` |
| `status` | the case type's main states and then its reopen states, each in the order the case type declares them | `asc` |
| `assignee` | `assignedToName`, ignoring case and accents | `asc` |

`dir` is `asc` or `desc`. Both parameters ignore case and surrounding spaces.
Any other value is rejected with `400 Bad Request` naming the accepted values.
Under `name` and `assignee`, cases with no value (missing or empty) come last
in either direction. Under every sort but `date`, ties are broken by
`submittedAt`, then by id, whatever `dir` is: newest first when listing only
concluded cases (`isTerminal=true`), otherwise oldest first. Ties under `date`
are broken by id. Either way paging is stable.

For CSoC, `status` ascending is `SUBMITTED` (shown to regulators as Pending),
`CANCELLED`, `ACCEPTED`, `REOPENED`, `CANCELLED_AFTER_REOPEN`,
`CLOSED_NO_CHANGE`, and descending is the reverse.

Closing a case unassigns it, so `assignee` breaks ties by `closedByName` before
submission time. It ignores case and accents and follows `dir`, with cases that
have no `closedByName` last in either direction. Cases with no assignee therefore
list the closed ones by who closed them, then the open ones.

`name` sorts on `organisationNameSortKey`, and `assignee` on
`assignedToNameSortKey` then `closedByNameSortKey`. These keys are worked out
from the names each time a case is written. They are stored only in the `cases`
collection: API responses and audit events leave them out. At startup
`CaseSortKeyBackfill` adds them to cases written before they existed. Until then
those cases sort on the lower-cased name, which ignores case for unaccented
letters only.

### Endpoints

```
POST /cases/{id}/assign
  Body: { "assigneeId": "<userId>", "assigneeName": "<display name>", "actorName": "<display name>" }
  Authorization: a caseworker in the case's nation.

POST /cases/assign
  Body: {
    "caseIds": ["<caseId>"],
    "assigneeId": "<userId>",
    "assigneeName": "<display name>",
    "actorName": "<display name>",
    "onlyIfUnassigned": true
  }
  Authorization: a caseworker in the cases' nation.

POST /cases/{id}/unassign
  Body: (optional) { "actorName": "<display name>" }
  Authorization: a caseworker in the case's nation.

POST /cases/unassign
  Body: {
    "caseIds": ["<caseId>"],
    "actorName": "<display name>"
  }
  Authorization: a caseworker in the cases' nation.
```

`POST /cases/assign` validates the whole payload fail-fast before any case is modified:

- `caseIds` is required and must contain `1` to `CaseService.MaxBulkAssignCount` (100) non-blank ids (trimmed and deduplicated in order), each at most `CaseService.MaxCaseIdLength` (128) characters after trimming.
- `assigneeId` is required, non-blank, and at most `CaseService.MaxAssigneeIdLength` (128) characters after trimming.
- `assigneeName` and `actorName` are optional, trimmed (blank treated as absent), and at most `CaseService.MaxActorNameLength` (256) characters.

It returns `200 OK` with `{ "assigned": [CaseListItemResponse], "failed": [{ "caseId", "reason", "message" }] }`. Each eligible case is written in its own transaction, so partial success is returned when some cases fail. `failed[].reason` is one of:

- `already_assigned` — `onlyIfUnassigned` was `true` and the case already has an assignee.
- `not_found` — the case does not exist, belongs to another nation or was [removed in the source system](#source-system-changes).
- `terminal_state` — the case has concluded (or its template is unavailable).
- `concurrency_conflict` — a concurrent update conflicted with the assignment.

`POST /cases/{id}/assign` and `POST /cases/{id}/unassign` are idempotent: assigning an item to its current assignee or unassigning an already-unassigned item returns the existing state with no audit churn. `POST /cases/assign` is also idempotent for already-assigned cases when `onlyIfUnassigned` is `false`, whereas `onlyIfUnassigned: true` leaves already-assigned cases unchanged and reports them in `failed` with reason `already_assigned`.

`POST /cases/unassign` validates the whole payload fail-fast before any case is modified:

- `caseIds` is required and must contain `1` to `CaseService.MaxBulkUnassignCount` (100) non-blank ids (trimmed and deduplicated in order), each at most `CaseService.MaxCaseIdLength` (128) characters after trimming.
- `actorName` is optional, trimmed (blank treated as absent), and at most `CaseService.MaxActorNameLength` (256) characters.

It returns `200 OK` with `{ "unassigned": [CaseListItemResponse], "failed": [{ "caseId", "reason", "message" }] }`. Each eligible assigned case is written in its own transaction, so partial success is returned when some cases fail. Already-unassigned cases are idempotent no-ops: no database or timeline entry is written and the case is returned in `unassigned`. `failed[].reason` is one of:

- `not_found` — the case does not exist, belongs to another nation or was [removed in the source system](#source-system-changes).
- `terminal_state` — the case has concluded (or its template is unavailable).
- `concurrency_conflict` — a concurrent update conflicted with the unassignment.

## Notes (RA-96)

Caseworkers add free-text notes at any point. A note is not a separate
collection: it is a `note-added` entry on the case timeline (below), with
the trimmed text in `Details["text"]`, so notes and every other action
share one append-only, attributed history.

```
POST /cases/{id}/notes
  Body: { "text": "<note body>", "actorName": "<display name>" }
  Authorization: any authenticated user.

  Validation:
   - `text` required, non-blank, ≤ CaseService.MaxNoteLength (4000)
     characters. Server trims leading/trailing whitespace before storing.

  Returns: the updated CaseResponse, with the new note-added entry first
  in `timeline`.
```

Notes are append-only: there is no edit or delete endpoint.

## Timeline (RA-97)

### Timeline and audit events

`Case.Timeline` (the per-document, append-only list described below) is
the caseworker's history of a case, read with the case. Every create and
replace of a case also writes an `auditEvents` document for the case's
newest timeline entry, with the whole case before and after, in the same
MongoDB transaction (see
[ADR-0010](adr/0010-transactional-audit-events.md)). The audit events are
the outbox from which changes are published to the analytics topic.

When `AnalyticsAuditEventProcessor:ProcessingEnabled` is true, a background
processor polls `auditEvents` and publishes each event not yet sent to the
SNS topic `AnalyticsAuditEventProcessor:TopicArn`, in sequence order. A lease
in `auditEventDispatchLeases` keeps publishing to one instance at a time. The
outcome is recorded on the event under `dispatches.analytics`: `Dispatched`,
or `Failed` with a next attempt time, or `DeadLettered` once
`MaxDispatchAttempts` publishes have failed. A message larger than SNS allows
is sent gzip-compressed and base64-encoded with a `Content-Encoding:
gzip+base64` attribute. Delivery is at least once, so consumers de-duplicate
on `eventId`.

A reopen writes one `reopened` audit event, published to the analytics
topic like the others (`reopened` is one of the event types in
`AnalyticsEventVocabulary`, the ones the topic accepts). It carries no
completion envelope.

Terminal `state-changed` audit events may also carry a `completionEnvelope`
(not those into a state with `publishesCompletionEvent: false`).
When `CaseCompletionEventProcessor:ProcessingEnabled` is true, a separate
processor publishes only those events (filtered by the presence of
`completionEnvelope`) to `CaseCompletionEventProcessor:TopicArn` under
`dispatches.completion`, with the same lease, retry and dead-letter behaviour.

### Mechanism

Every state-changing engine call (`SubmitAsync`,
`ApplyActionAsync`, `ReopenAsync`, `ApplySourceChangeAsync`, `AssignAsync`, `AssignManyAsync`, `UnassignAsync`, `UnassignManyAsync`, `AddNoteAsync`)
automatically appends a `CaseTimelineEntry` to `Case.Timeline` on
success. The framework owns this, so every case type has an identical audit
trail. The submission entry
is the case's birth event: it is appended to the in-memory document
before the single `CreateAsync` call so the new document and its first
audit entry land in storage together.

### Storage

`Case.Timeline` is a `List<CaseTimelineEntry>` persisted inline on
the case document. An entry carries:

| Field | Purpose |
| --- | --- |
| `Id` | Server-generated ULID. |
| `Action` | Stable machine id of the action: `case-created`, `state-changed`, `reopened`, `assigned`, `unassigned`, `note-added`, `callback-failed`. |
| `ActionDisplayName` | Human-readable description (e.g. `Note added`). |
| `Details` | `Dictionary<string, string?>` of contextual fields per action: `caseType`/`stateId`/`templateVersion` (submission); `actionId`/`actionDisplayName`/`fromStateId`/`toStateId`, plus `previousAssigneeId`/`previousAssigneeName` when the action completes the case; `fromStateId`/`toStateId`/`previousAssigneeId`/`previousAssigneeName`, plus `reason` when given (source system change); `fromStateId`/`toStateId`/`reason` (reopened); `assigneeId`/`assigneeName`/`previousAssigneeId`/`previousAssigneeName` (unassigned); `text` (note); `actionId`/`toStateId`/`reason` (callback failed). |
| `PerformedAt` | UTC timestamp from the injected `TimeProvider`, or a source system change's `changedAt`. One applied late can therefore sit below newer entries. |
| `PerformedById` | Snapshot of the actor's user id (`user:id` claim, required — mutations without it are rejected with 401). The two intake endpoints need no user: they record `service:<client id>`, or a source system change's `changedById`. |
| `PerformedByName` | Snapshot of the actor's display name (the request's `actorName`, or a source system change's `changedByName`) at write time. |

### Wire format

`CaseResponse.Timeline` is sorted **reverse-chronologically (newest-first,
RA-568)** so a UI renders the most recent activity at the top of the
timeline without re-sorting.

### Conventions

- **Append-only.** No edit / delete / clear endpoints — the log is the
  audit trail.
- **Failures never write.** Idempotent no-ops (e.g. re-assigning to the
  same user, unassigning an already-unassigned item, re-recording a decision
  that has already been made) and validation / authorization rejections do
  **not** append an entry. This keeps the timeline meaningful.
- **No case-type-specific entry shape.** If a case type needs richer
  details, extend the framework's `Details` keys rather than introducing a parallel
  audit channel.
- **Snapshot identity at write time.** `PerformedById` / `PerformedByName` are
  not live foreign keys — the audit narrative survives directory changes.
