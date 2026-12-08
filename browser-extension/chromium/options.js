"use strict";

const DEFAULTS = {
  intercept: true,
  cancelBrowserDownload: true,
  interceptAllTypes: true,
  sendDocsAndImages: false,
  notifications: true,
  browserFallback: true
};

const KEYS = Object.keys(DEFAULTS);
const savedEl = document.getElementById("saved");
let savedTimer = null;

function flashSaved() {
  savedEl.classList.remove("hidden");
  if (savedTimer) clearTimeout(savedTimer);
  savedTimer = setTimeout(() => savedEl.classList.add("hidden"), 1200);
}

// Load current values.
chrome.storage.local.get(DEFAULTS).then((values) => {
  for (const key of KEYS) {
    const el = document.getElementById(key);
    if (el) el.checked = Boolean(values[key]);
  }
});

// Persist on change.
for (const key of KEYS) {
  const el = document.getElementById(key);
  if (!el) continue;
  el.addEventListener("change", () => {
    chrome.storage.local.set({ [key]: el.checked }).then(flashSaved);
  });
}

// Desktop-app status readout, so this page can answer "is it actually connected?" without the user
// having to open the popup.
const hostStateEl = document.getElementById("host-state");
const openSetupBtn = document.getElementById("open-setup");

const HOST_STATE_TEXT = {
  ready: "Installed and connected.",
  starting: "Installed, but not responding yet — it may still be starting.",
  missing: "Not installed on this PC. Downloads are handled by your browser."
};

function renderHostState(state) {
  if (hostStateEl) hostStateEl.textContent = HOST_STATE_TEXT[state] || HOST_STATE_TEXT.missing;
}

chrome.runtime.sendMessage({ type: "getStatus" }, (res) => {
  if (chrome.runtime.lastError) {
    renderHostState("missing");
    return;
  }
  renderHostState(res && res.state ? res.state : "missing");
});

if (openSetupBtn) {
  openSetupBtn.addEventListener("click", () => {
    chrome.runtime.sendMessage({ type: "openWelcome" }, () => void chrome.runtime.lastError);
  });
}

chrome.storage.onChanged.addListener((changes, area) => {
  if (area === "session" && changes.hostState) renderHostState(changes.hostState.newValue);
});

// Theme segmented control (System / Light / Dark). theme.js applies + persists via PDMTheme.
const themeSeg = document.getElementById("theme-seg");

function markTheme(value) {
  themeSeg.querySelectorAll("[data-theme-value]").forEach((b) => {
    b.classList.toggle("active", b.dataset.themeValue === value);
  });
}

chrome.storage.local.get({ theme: "system" }).then(({ theme }) => markTheme(theme));

themeSeg.addEventListener("click", (e) => {
  const btn = e.target.closest("[data-theme-value]");
  if (!btn) return;
  const value = btn.dataset.themeValue;
  window.PDMTheme.set(value).then(flashSaved);
  markTheme(value);
});

// "Use my browser sign-in for downloads". Backed by Chrome's optional permissions (session-access.js),
// so the checkbox always shows what the browser actually allows.
const sessionBox = document.getElementById("sessionAccess");
const sessionStateEl = document.getElementById("sessionAccessState");

async function renderSessionAccess() {
  const on = await window.PDMSessionAccess.query();
  sessionBox.checked = on;
  sessionStateEl.textContent = on
    ? "On: downloads that need your sign-in go to PDM."
    : "Off: downloads that need your sign-in are left to your browser.";
}

sessionBox.addEventListener("change", async () => {
  const wanted = sessionBox.checked;
  const ok = wanted ? await window.PDMSessionAccess.request() : await window.PDMSessionAccess.revoke();
  await renderSessionAccess();
  if (ok) flashSaved();
});

window.PDMSessionAccess.onChange(() => { renderSessionAccess(); });
renderSessionAccess();

// Arriving from the "click to let PDM use your sign-in" notification or the popup: bring the option
// into view and mark it, so the user lands on exactly what they were asked about.
if (location.hash === "#signin") {
  const section = document.getElementById("signin");
  section.classList.add("group--focus");
  section.scrollIntoView({ block: "center" });
}
