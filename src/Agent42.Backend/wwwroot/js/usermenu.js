/* Agent 42 — the account menu (ADR 0169): an avatar at the right end of the chat topbar whose dropdown holds Settings and Sign out. */

import { signOutLink, userAvatar, userMenu, userMenuBtn, userMenuList, userMenuWho } from "./dom.js";

// Who is signed in, from /.auth/me. Entra mode (ADR 0145) answers the user. Easy Auth in production has no token store, so it
// answers 200 (reported) or 404 with no identity: generic avatar, but it HAS a sign-out. Sign out is therefore hidden ONLY for the
// explicit marker a host with no sign-in (DevHost, self-host, ADR 0127) answers (MapNoAuthMe: provider_name "none"); an empty
// list, an error or any other answer keeps it.
const NO_AUTH = "none";

async function fetchIdentity() {
  try {
    const res = await fetch("/.auth/me", { headers: { Accept: "application/json" }, credentials: "same-origin" });
    if (!res.ok) return { unknown: true };
    const body = await res.json();
    const entry = Array.isArray(body) ? body[0] : body;
    if (entry && entry.provider_name === NO_AUTH) return null;
    return entry && typeof entry === "object" ? entry : { unknown: true };
  } catch { return { unknown: true }; }
}

function claim(entry, ...types) {
  const claims = Array.isArray(entry.user_claims) ? entry.user_claims : [];
  for (const t of types) {
    const hit = claims.find((c) => c.typ === t || String(c.typ).endsWith("/" + t));
    if (hit?.val) return String(hit.val);
  }
  return "";
}

// "Peter Bons" -> "PB"; "peter.bons@x.nl" -> "PB"; one word -> its first letter.
export function initialsOf(text) {
  const base = (text || "").split("@")[0];
  const words = base.split(/[\s._-]+/).filter(Boolean);
  if (words.length === 0) return "";
  const letters = words.length === 1 ? words[0].slice(0, 1) : words[0].slice(0, 1) + words[words.length - 1].slice(0, 1);
  return letters.toUpperCase();
}

function applyIdentity(entry) {
  signOutLink.hidden = false;
  if (entry.unknown) return;
  const name = claim(entry, "name");
  const email = claim(entry, "preferred_username", "emailaddress", "email") || entry.user_id || "";
  const label = name || email;
  const initials = initialsOf(label);
  if (initials) {
    userAvatar.textContent = initials;
    userAvatar.classList.add("has-initials");
  }
  if (label) {
    userMenuWho.hidden = false;
    userMenuWho.textContent = "";
    const strong = document.createElement("strong");
    strong.textContent = label;
    userMenuWho.append(strong);
    if (name && email && email !== name) {
      const small = document.createElement("span");
      small.textContent = email;
      userMenuWho.append(small);
    }
    userMenuBtn.title = "Account: " + label;
    userMenuBtn.setAttribute("aria-label", "Account menu for " + label);
  }
}

function items() {
  return [...userMenuList.querySelectorAll('[role="menuitem"]')].filter((el) => !el.hidden);
}

function setOpen(open, { restoreFocus = false } = {}) {
  userMenuList.hidden = !open;
  userMenuBtn.setAttribute("aria-expanded", String(open));
  if (open) items()[0]?.focus();
  else if (restoreFocus) userMenuBtn.focus();
}

export function wireUserMenu() {
  userMenuBtn.addEventListener("click", () => setOpen(userMenuList.hidden));
  // A choice closes the menu; the item's own behaviour (profile.js opens Settings, the link navigates) still runs.
  userMenuList.addEventListener("click", (e) => { if (e.target.closest('[role="menuitem"]')) setOpen(false); });
  document.addEventListener("click", (e) => { if (!userMenuList.hidden && !userMenu.contains(e.target)) setOpen(false); });
  userMenu.addEventListener("keydown", (e) => {
    if (e.key === "Escape" && !userMenuList.hidden) {
      e.stopPropagation();
      setOpen(false, { restoreFocus: true });
      return;
    }
    if (e.key === "Tab" && !userMenuList.hidden) { setOpen(false); return; }
    const list = items();
    const at = list.indexOf(document.activeElement);
    if (e.key === "ArrowDown" || e.key === "ArrowUp") {
      e.preventDefault();
      if (userMenuList.hidden) { setOpen(true); return; }
      const step = e.key === "ArrowDown" ? 1 : -1;
      list[(at + step + list.length) % list.length]?.focus();
    }
  });
  void fetchIdentity().then((entry) => { if (entry) applyIdentity(entry); });
}
