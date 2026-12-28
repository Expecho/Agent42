---
id: 0173
date: 2026-12-17
status: accepted
tags: [ui, office, sse, presence, svg, privacy, single-replica, no-migration]
supersedes: []
extends: [0013, 0041, 0105, 0106, 0121, 0153, 0165, 0166, 0168]
amends: []
amended_by: [0183, 0184] # partial supersessions: the renderer is three.js; 0184 adds persistence, channel avatars and links
---

# Virtual office: a read-only live view of the user's agents, server-mapped presence signals, no content in labels

## Context
Agent activity exists on four surfaces (chat turns, fleet, canvas, background runs) with no single place that shows what is running. `/office/` is
that place: the user's agents as avatars in an isometric office, driven by real activity. v1 is read-only: deep links only, no share link, no persistence.

## Decision
- **A standalone owner page** `/office/` (`wwwroot/office/`, classic scripts, outside the service worker SHELL like `/fleet/` and `/canvas/`), behind Easy Auth.
  No Bicep, `PublicPaths` or `excludedPaths` change. A plain `#officeLink` in the sidebar footer. No file under `wwwroot/js/` changes.
- **2.5D isometric inline SVG, not Three.js.** Zero dependencies and nothing to vendor (ADR 0083), no WebGL context or render loop on the Android WebView (ADR 0114),
  every avatar a real DOM element (accessible, themeable from `themes.css`, assertable in Playwright), and `prefers-reduced-motion` works from CSS alone.
  `office-scene.js` is the only file that draws and exposes `place / moveTo / setState / remove / setRoom`, so a later 3D renderer can replace it behind that seam (its own ADR).
  Rejected: Three.js now (cost, no capability a read-only view needs), `<canvas>` 2D (loses the DOM hooks), a plain list (kept as the accessible **List** view).
- **The presence contract is `OfficeSignal`**, reported through `IOfficeActivity.Report(userId, signal)` into one in-process `OfficePresenceHub` (per user: last signal
  per avatar, a monotonic seq, bounded subscriber queues, per-user and global caps, an avatar cap). The mapping from event to state and station is computed **on the
  server** (`OfficeFleetMapper`, `OfficeChatMapper`, `OfficeStationMap`) so it is unit-tested in C#.
- **Producers hook where one publish point exists and report through an OPTIONAL `IOfficeActivity? office = null`**, never blocking and never throwing into a run:
  `FleetEventLog.Publish` (an observer, outside the lock), `ChatTurnPump` (`IOfficeTurnObserver`, in `DrainAsync` and after it), `BackgroundRunService` (start and finish),
  `CanvasService.CommitAsync` (after the hub publish). Hosts call `AddOffice()` after `AddCanvasService()`; a host that never does keeps working (a no-op).
- **`/api/office/stream` and `/api/office/snapshot`**, owner-scoped by `GetUserId()`. The stream subscribes first, then builds the snapshot (roster from `IAgentRegistryGrain.GetAllAsync`
  and the canvas agent registry, read-only, projected to id, name and kind, never through `GET /api/agents`, which seeds the research agent), sends `snapshot`, then `signal`
  frames (the client and the stream drop seq at or below the snapshot's), a named `ping` every 15 s (EventSource never exposes SSE comments, so the client watchdog needs a named event),
  and `resnapshot` when a slow subscriber was detached. No `Last-Event-ID`: a reconnect gets a fresh snapshot, which is correct because the state is derived.
- **No content in a signal (ADR 0013).** Labels come from agent names, tool names, fleet event types, canvas widget KIND and fixed words ("Waiting for you", "Failed", an outcome word).
  Never `agent.text`, tool arguments or results, task text, a prompt's question, an error message, a background run's `Title`, canvas widget content. Incognito and eval turns
  (`ephemeral`) produce no signal. `OfficeSignalMapperTests` feed a canary into every forbidden field.
- **Refcount rule.** One avatar can work in several turns: the hub keeps the active turn ids per avatar, shows the most recently updated one, and settles only when the set is empty.
  An alert is sticky until the next turn starts or 10 minutes pass. **A background run is its own avatar** (`bg:{runId}`): its turn is tagged (`OfficeTurnTag.Background`) so the chat mapper
  only relabels it and keeps it `away`; `BackgroundRunService` alone sets start and finish.
- **Plain chats get no avatar** (user decision): a turn with no stored `AgentId` reports nothing.
- **Derived, in-process, single replica (rule 12).** The hub is empty after a restart and never authoritative; a fleet task and the turns die with the process too. During a revision
  overlap a viewer sees only its replica's activity. **v1 limits, decided:** chat and background avatars link to `/` (no conversation deep link exists, adding one is a follow-up plan that
  touches `wwwroot/js/` and bumps `CACHE`); an open canvas question is remembered only by the hub, so after a restart it reappears on its canvas's next write (no snapshot scan); the
  chat-app gateway, scheduled reminders and `/api/agent-run` get no avatar of their own (only turns that go through `ChatTurnRunner` appear: the chat UI's `/api/chat` and background runs).

## Alternatives considered
- One shared event bus for all producers: none exists, and building one would touch every feature for a view. Hooks at the four existing publish points are small and reversible.
- Subscribing the office to `CanvasEventHub` per canvas: it would spend the owner's own live-view subscriber budget.
- Computing the state mapping in the browser: untestable in C# and it would put raw events (with content) on the wire.

## Consequences
- Rule 12 gains the presence hub. A new producer reports through `IOfficeActivity` and adds mapper cases; a new signal field must not carry content.
- **Android measurement not done in this change.** The page was smoke-tested on desktop Chromium against the DevHost demo feed (`Office:DemoFeed`) only; the CPU and smoothness check on
  the companion app's WebView with about 20 avatars is an open follow-up. If it is unacceptable the fallback is teleport-with-fade, not Three.js.
- An expired canvas question returns its asker to idle through a per-process timer; a restart drops the timer.

## Amendment: canvas sub-actors (2026-12-18)

A canvas key's sub-actors (ADR 0166 amendment) each get an avatar under the key's own.

- **A new kind, `canvas-actor`** (`canvas-actor:{agentId}:{actor lower-cased}`), hub-only like a fleet avatar, with a trailing `OfficeSignal.Parent` (the key's `canvas:{agentId}`). The roster keeps one
  only while its parent is still a rostered canvas agent; a missing or unknown parent never appears (so deleting the key's agent removes its actors).
- **Which avatar a change lights.** The widget's `Actor` is its creator's, so a `working` signal targets the actor that made THIS change (`CanvasEvent.WriterActor`), while `waiting`, the
  answer and the expiry always target the creator's (the actor that asked). No actor means the key's own avatar, exactly as before.
- **Hub rules.** At most 8 actor avatars per parent (`MaxActorsPerAgent`), counted over avatars not yet purged: a NEW one over the cap, without a parent, or arriving already retired is dropped
  from presence (its write is never refused); existing ones keep updating. An actor silent for `ActorIdleFor` (10 minutes) is purged, except while `waiting`; a `done` one (a retire) fades after
  `DoneFor` like a finished fleet avatar.
- **`Purge` sends no signal**, so a connected page would keep a silent actor: `office.js` also drops a `canvas-actor` avatar after 11 minutes without one (`ACTOR_IDLE_MS`, not while waiting),
  and fades a `done` one. That page logic has only source-text guards (`OfficePageAssetsTests`), plus the DevHost demo feed.
- **No content (ADR 0013), with one decision.** The avatar `Name` is `"{agent name} / {actor}"`. The actor is agent-supplied text, allowed here only because it is the identity label the agent chose
  (like its name), 24 characters of letters, digits and a few separators, shown to the owner who owns the key; the caption stays the widget KIND. A canary in `CanvasActorServiceTests` feeds title and content.
- Derived and in-process (rule 12): a restart empties them, an actor reappears on its next write.
