/* Agent 42 — the account avatar at the right end of the top bar (.pagebar) on /canvas/, /fleet/ and /office/ (ADR 0169 carried over to the other shells). A classic script, like the
   pages that load it: it fills <span id="account"> with the same avatar the chat topbar shows (initials from /.auth/me) and a small
   menu with Settings (the chat's dialog, opened by /?settings=1), Usage (the chat's dashboard, /?usage=1) and Sign out. Sign out stays hidden when the host has no sign-in
   (provider_name "none": DevHost, self-host). */
(function () {
  var host = document.getElementById("account");
  if (!host) return;

  function claim(entry, names) {
    var claims = Array.isArray(entry.user_claims) ? entry.user_claims : [];
    for (var i = 0; i < names.length; i++) {
      for (var j = 0; j < claims.length; j++) {
        var typ = String(claims[j].typ);
        if ((typ === names[i] || typ.endsWith("/" + names[i])) && claims[j].val) return String(claims[j].val);
      }
    }
    return "";
  }

  function initialsOf(text) {
    var words = String(text || "").split("@")[0].split(/[\s._-]+/).filter(Boolean);
    if (!words.length) return "";
    var letters = words.length === 1 ? words[0].slice(0, 1) : words[0].slice(0, 1) + words[words.length - 1].slice(0, 1);
    return letters.toUpperCase();
  }

  function el(tag, cls, text) {
    var e = document.createElement(tag);
    if (cls) e.className = cls;
    if (text) e.textContent = text;
    return e;
  }

  var btn = el("button", "account__btn");
  btn.type = "button";
  btn.setAttribute("aria-haspopup", "menu");
  btn.setAttribute("aria-expanded", "false");
  btn.setAttribute("aria-label", "Account menu");
  btn.title = "Account";
  var avatar = el("span", "account__avatar");
  avatar.setAttribute("aria-hidden", "true");
  avatar.innerHTML = '<svg width="16" height="16" viewBox="0 0 16 16" fill="none"><circle cx="8" cy="5.6" r="2.6" stroke="currentColor" stroke-width="1.4"/><path d="M2.8 14c.6-2.6 2.6-4 5.2-4s4.6 1.4 5.2 4" stroke="currentColor" stroke-width="1.4" stroke-linecap="round"/></svg>';
  btn.append(avatar);

  var list = el("div", "account__list");
  list.setAttribute("role", "menu");
  list.hidden = true;
  var who = el("div", "account__who");
  who.hidden = true;
  var settings = el("a", "account__item", "Settings");
  settings.href = "/?settings=1";
  settings.setAttribute("role", "menuitem");
  var usage = el("a", "account__item", "Usage");
  usage.href = "/?usage=1";
  usage.setAttribute("role", "menuitem");
  var signOut = el("a", "account__item", "Sign out");
  signOut.href = "/.auth/logout?post_logout_redirect_uri=/";
  signOut.setAttribute("role", "menuitem");
  signOut.hidden = true;
  list.append(who, settings, usage, signOut);
  host.append(btn, list);

  function setOpen(open) {
    list.hidden = !open;
    btn.setAttribute("aria-expanded", String(open));
  }
  btn.addEventListener("click", function () { setOpen(list.hidden); });
  document.addEventListener("click", function (e) { if (!list.hidden && !host.contains(e.target)) setOpen(false); });
  host.addEventListener("keydown", function (e) {
    if (e.key === "Escape" && !list.hidden) { e.stopPropagation(); setOpen(false); btn.focus(); }
  });

  function apply(entry) {
    signOut.hidden = false;
    if (entry.unknown) return;
    var name = claim(entry, ["name"]);
    var email = claim(entry, ["preferred_username", "emailaddress", "email"]) || entry.user_id || "";
    var label = name || email;
    var initials = initialsOf(label);
    if (initials) { avatar.textContent = initials; avatar.classList.add("has-initials"); }
    if (label) {
      who.hidden = false;
      who.textContent = "";
      who.append(el("strong", "", label));
      if (name && email && email !== name) who.append(el("span", "", email));
      btn.title = "Account: " + label;
      btn.setAttribute("aria-label", "Account menu for " + label);
    }
  }

  fetch("/.auth/me", { headers: { Accept: "application/json" }, credentials: "same-origin" })
    .then(function (res) { return res.ok ? res.json() : { unknown: true }; })
    .then(function (body) {
      var entry = Array.isArray(body) ? body[0] : body;
      if (entry && entry.provider_name === "none") return;
      apply(entry && typeof entry === "object" ? entry : { unknown: true });
    })
    .catch(function () { apply({ unknown: true }); });
})();
