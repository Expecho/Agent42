---
id: 0169
date: 2026-12-14
status: accepted
tags: [frontend, pwa, auth, canvas, sidebar]
supersedes: []
extends: [0090, 0166, 0041]
amends: []
---

# Account menu in the topbar; the sidebar footer links to Canvas

## Context
The sidebar footer held four icon buttons: fleet, Settings, Usage and Sign out. Canvas (ADR 0166) had a back arrow to the
chat but no way in from the chat app, and the account actions (Settings, Sign out) sat among page links.

## Decision
1. **An avatar button at the right end of the chat topbar** (`#userMenuBtn`, `src/Agent42.Backend/wwwroot/js/usermenu.js`) opens a menu with **Settings**
   (the existing `#openProfileBtn`, still wired by `profile.js`) and **Sign out** (the plain Easy Auth link of ADR 0090,
   moved from the footer, not reimplemented). The topbar is always visible, also while the sidebar is collapsed or the drawer
   is closed, which the sidebar header is not.
2. **Identity comes from `/.auth/me`.** Under `Auth:Mode=entra` (ADR 0145) it answers the user: the `name` claim (else the
   username or email) gives the initials and the menu heading. **Easy Auth in production has no token store, so it
   gives no identity**: it answered 404 in an earlier measurement (`plan-android-companion-app`), but after deploy the user
   reported **HTTP 200** (the body, most likely `[]`, was not captured). It does have a sign-out, so **Sign out stays visible
   with a generic avatar for every answer except one explicit marker**. The first version of this ADR hid Sign out on an empty
   list and assumed 404 for Easy Auth; that hid it in prod. A host with no sign-in (DevHost, self-host, ADR 0127) maps
   `/.auth/me` to `[{"provider_name":"none"}]` (`MapNoAuthMe`, never produced by Easy Auth or entra mode), and only that
   marker hides Sign out. The `[]`/404 uncertainty is exactly why the signal is a marker and not an absence.
   **Measured in prod after that fix:** a signed-in request to `/.auth/me` is NOT intercepted by Easy Auth, it reaches the
   app, and `MapNoAuthMe` answered `[{"provider_name":"none"}]`, so Sign out was still hidden. `MapNoAuthMe` is therefore
   request-aware: when the request carries the Easy Auth identity headers (`X-MS-CLIENT-PRINCIPAL-ID`/`-NAME`/the blob,
   parsed by `CurrentUser.GetPresentedIdentity`, the existing parser) it answers an `aad` entry with the caller's own name and
   username only (a malformed blob gives an entry without claims, never the marker); only a header-less request gets the
   marker. It echoes the caller's own presented headers and grants nothing (Easy Auth strips forged ones; the worst case is
   cosmetic initials), so initials now work in prod too.
3. **The footer's Settings slot becomes a plain link to `/canvas/`** (`#canvasLink`), like the fleet link: no JS module. The
   Canvas page already links back (`#chatLink`, now labelled "Chat").
4. Keyboard: the button has `aria-haspopup="menu"` and `aria-expanded`; opening focuses the first item; Escape closes and
   returns focus to the button; arrows move; Tab and an outside click close it.

## Consequences
- Under Easy Auth the avatar is generic (no identity without a token store); post-deploy check: the menu shows Sign out (fixed by the marker above after the first version hid it).
- No picture: neither Easy Auth nor the entra shim exposes one without a Graph call, so the avatar shows initials.
- `PwaAssetsTests.Sidebar_HasASignOutLinkToEasyAuthLogout` (ADR 0090) now finds the link in the account menu.
- Fleet and the other sub-pages are unchanged.
