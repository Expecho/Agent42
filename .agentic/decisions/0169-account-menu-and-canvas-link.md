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
1. **An avatar button at the right end of the chat topbar** (`#userMenuBtn`, `js/usermenu.js`) opens a menu with **Settings**
   (the existing `#openProfileBtn`, still wired by `profile.js`) and **Sign out** (the plain Easy Auth link of ADR 0090,
   moved from the footer, not reimplemented). The topbar is always visible, also while the sidebar is collapsed or the drawer
   is closed, which the sidebar header is not.
2. **Identity comes from `/.auth/me`.** Under `Auth:Mode=entra` (ADR 0145) it answers the user: the `name` claim (else the
   username or email) gives the initials and the menu heading. **Easy Auth in production does not serve it** (the platform
   answers 404, no token store, measured in `plan-android-companion-app`), but it does have a sign-out, so any answer that is
   not an explicit empty list keeps **Sign out** visible with a generic avatar. A host with no sign-in (DevHost, self-host,
   ADR 0127) maps `/.auth/me` to `[]` (`MapNoAuthMe`, unreachable behind Easy Auth, which intercepts `/.auth/*`), and the menu
   then hides Sign out. Unmeasured until deploy: that Easy Auth still answers 404 and not 200 for `/.auth/me`.
3. **The footer's Settings slot becomes a plain link to `/canvas/`** (`#canvasLink`), like the fleet link: no JS module. The
   Canvas page already links back (`#chatLink`, now labelled "Chat").
4. Keyboard: the button has `aria-haspopup="menu"` and `aria-expanded`; opening focuses the first item; Escape closes and
   returns focus to the button; arrows move; Tab and an outside click close it.

## Consequences
- Under Easy Auth the avatar is generic (no identity without a token store); post-deploy check: the menu shows Sign out.
- No picture: neither Easy Auth nor the entra shim exposes one without a Graph call, so the avatar shows initials.
- `PwaAssetsTests.Sidebar_HasASignOutLinkToEasyAuthLogout` (ADR 0090) now finds the link in the account menu.
- Fleet and the other sub-pages are unchanged.
