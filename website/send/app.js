import { EXPIRY_CHOICES, findLink, newId, pair, parsePairingCode, Relay, sendLink } from "./protocol.js";
import { links, pcs, values } from "./store.js";

const $ = id => document.getElementById(id);
const relay = new Relay();
const installed = matchMedia("(display-mode: standalone)").matches;
const isApple = /iPhone|iPad|iPod/.test(navigator.userAgent);

const PROBLEMS = {
  offline: "No connection. Check your internet and try again.",
  pc_offline: "Your PC did not answer. Keep the code open in PDM and scan it again.",
  code_expired: "This code was already used or has expired. Show a new one in PDM and scan it.",
  unknown_pc: "This code no longer works. Show a new one in PDM and scan it.",
  not_paired: "This phone was removed in PDM. Pair it again to send links.",
  slow_down: "That was a lot at once. Wait a minute and try again.",
  too_many_waiting: "Too many links are already waiting for this PC. Turn it on to receive them first."
};
const describe = error => PROBLEMS[error.code] ?? "Something went wrong. Please try again.";

let pairedPcs = [];
let installPrompt;
let statusTimer;

// ---- Starting ------------------------------------------------------------------------------------

async function start() {
  // Before anything can fail: take the pairing secret and shared links out of the address bar, and so
  // out of the browser's history.
  const { hash } = location;
  const nonce = new URLSearchParams(location.search).get("shared");
  if (hash || nonce) history.replaceState(null, "", "/send/");

  if (!globalThis.crypto?.subtle || !globalThis.indexedDB) {
    notify("This browser is too old to encrypt links. Try Chrome or Safari.", "error");
    return;
  }

  if ("serviceWorker" in navigator) {
    navigator.serviceWorker.register("/send/sw.js", { type: "module", scope: "/send/" }).catch(() => {});
  }

  buildChoices();
  await refreshPcs();

  const code = parsePairingCode(hash);
  if (code) {
    await pairWith(code);
  } else if (hash.startsWith("#p")) {
    notify("This pairing code is not complete. Scan it again.", "error");
  }

  await showPcs();
  await showLinks();

  if (nonce) {
    await receiveShared(nonce);
  } else if (hash.startsWith("#share=")) {
    // Any website can link here, so this only fills the box. Sending takes a tap.
    offerLink(findLink(decode(hash.slice("#share=".length))));
  }
}

function decode(text) {
  try {
    return decodeURIComponent(text);
  } catch {
    return text;
  }
}

function buildChoices() {
  for (const { seconds, label } of EXPIRY_CHOICES) $("expiry").add(new Option(label, seconds));
  values.get("expiry").then(saved => {
    if (EXPIRY_CHOICES.some(c => c.seconds === saved)) $("expiry").value = saved;
  });
}

// ---- Pairing -------------------------------------------------------------------------------------

async function pairWith(code) {
  $("pairing").hidden = false;
  try {
    const replaces = pairedPcs.find(p => p.box === code.box)?.id;
    const pc = await pair(relay, code, await phoneName(), { replaces });
    await pcs.save({ ...pc, added: Date.now() });
    if (replaces) await pcs.remove(replaces);
    await values.set("pc", pc.id);
    navigator.storage?.persist?.(); // ask the browser not to clear the pairing to save space
    notify(`Paired with ${pc.name}.`, "good");
  } catch (error) {
    notify(describe(error), "error");
  } finally {
    $("pairing").hidden = true;
  }
}

async function phoneName() {
  if (/iPhone/.test(navigator.userAgent)) return "iPhone";
  if (/iPad/.test(navigator.userAgent)) return "iPad";
  try {
    const { model } = await navigator.userAgentData.getHighEntropyValues(["model"]);
    if (model) return model.slice(0, 40);
  } catch {
    // Not offered by this browser.
  }
  return /Android/.test(navigator.userAgent) ? "Android phone" : "Phone";
}

async function refreshPcs() {
  pairedPcs = (await pcs.all()).sort((a, b) => a.added - b.added);
}

async function showPcs() {
  await refreshPcs();
  const paired = pairedPcs.length > 0;
  $("unpaired").hidden = paired;
  $("sender").hidden = !paired;
  $("pcs-section").hidden = !paired;
  $("iphone").hidden = !isApple || installed;

  $("pc").replaceChildren(...pairedPcs.map(p => new Option(p.name, p.id)));
  const last = await values.get("pc");
  if (pairedPcs.some(p => p.id === last)) $("pc").value = last;

  $("pcs").replaceChildren(...pairedPcs.map(pc => {
    const item = $("pc-item").content.cloneNode(true);
    item.querySelector(".name").textContent = pc.name;
    const remove = item.querySelector(".remove");
    remove.setAttribute("aria-label", `Remove ${pc.name}`);
    remove.onclick = async () => {
      if (!confirm(`Remove ${pc.name}? To send links to it again, you need to scan a new code.`)) return;
      await pcs.remove(pc.id);
      await showPcs();
    };
    return item;
  }));
}

// ---- Sending -------------------------------------------------------------------------------------

async function send(url, id = newId()) {
  const pc = pairedPcs.find(p => p.id === $("pc").value);
  if (!pc) return false;

  const ttl = Number($("expiry").value);
  const link = { id, url, pc: pc.id, sent: Date.now(), expires: Date.now() + ttl * 1000, state: "failed" };
  $("send").disabled = true;
  try {
    Object.assign(link, await sendLink(relay, pc, url, ttl, id));
    notify(`Sent to ${pc.name}.`, "good");
    return true;
  } catch (error) {
    notify(describe(error), "error");
    return false;
  } finally {
    $("send").disabled = false;
    await links.save(link);
    await values.set("pc", pc.id);
    await showLinks();
  }
}

/** A link from the phone's Share menu, handed over by the service worker. */
async function receiveShared(nonce) {
  const shared = await values.get("shared");
  await values.remove("shared");
  if (!shared || shared.nonce !== nonce) return;
  if (!shared.link) {
    notify("There was no link in what you shared.", "error");
    return;
  }

  // In the installed app this was a tap on Share → PDM, so it is sent at once. In a browser tab
  // another website may have caused it, so the user confirms. With several PCs the user picks one.
  if (installed && pairedPcs.length === 1) {
    if (!(await send(shared.link))) $("link").value = shared.link;
  } else {
    offerLink(shared.link);
  }
}

function offerLink(link) {
  if (!link) return;
  $("link").value = link;
  if (pairedPcs.length > 0) {
    notify("Check the link, then tap Send.");
    $("send").focus();
  }
}

// ---- Recent links --------------------------------------------------------------------------------

const STATES = {
  waiting: "Waiting for your PC",
  delivered: "Delivered",
  expired: "Expired before your PC was on",
  failed: "Not sent"
};

async function showLinks() {
  const recent = await links.all();
  $("history").hidden = recent.length === 0;
  $("links").replaceChildren(...recent.map(link => {
    const item = $("link-item").content.cloneNode(true);
    item.querySelector(".url").textContent = link.url.replace(/^https?:\/\/(www\.)?/, "");
    const state = item.querySelector(".state");
    state.textContent = STATES[link.state];
    state.classList.add(link.state);
    const again = item.querySelector(".again");
    again.hidden = link.state !== "expired" && link.state !== "failed";
    again.onclick = async () => {
      again.disabled = true;
      // An unsent link keeps its id, in case the relay got it and only the answer was lost.
      if (link.state === "expired") await links.remove(link.id);
      await send(link.url, link.state === "failed" ? link.id : undefined);
    };
    return item;
  }));

  clearTimeout(statusTimer);
  if (recent.some(l => l.state === "waiting") && !document.hidden) {
    const newest = Date.now() - Math.max(...recent.filter(l => l.state === "waiting").map(l => l.sent));
    statusTimer = setTimeout(refreshStates, newest < 60_000 ? 3000 : 30_000);
  }
}

async function refreshStates() {
  const waiting = (await links.all()).filter(l => l.state === "waiting");
  for (const pc of pairedPcs) {
    const mine = waiting.filter(l => l.pc === pc.id);
    if (mine.length === 0) continue;
    try {
      const { states } = await relay.linkStates(pc, mine.map(l => l.id));
      for (const link of mine) {
        if (states[link.id] === "delivered") await links.save({ ...link, state: "delivered" });
        if (states[link.id] === "gone") await links.save({ ...link, state: "expired" });
      }
    } catch (error) {
      if (error.code === "not_paired") notify(describe(error), "error");
    }
  }

  // Also covers a PC that was removed on this phone.
  for (const link of waiting) {
    if (link.expires < Date.now() && !pairedPcs.some(p => p.id === link.pc)) await links.save({ ...link, state: "expired" });
  }
  await showLinks();
}

// ---- Page ----------------------------------------------------------------------------------------

function notify(text, kind = "") {
  $("notice").textContent = text;
  $("notice").className = `notice ${kind}`;
  $("notice").hidden = false;
}

$("form").onsubmit = async event => {
  event.preventDefault();
  const text = $("link").value.trim();
  const link = findLink(text) ?? findLink(`https://${text}`.includes(".") && !text.includes(":") ? `https://${text}` : "");
  if (!link) {
    notify("Paste a link that starts with http:// or https://.", "error");
    $("link").focus();
    return;
  }
  if (link.length > 4000) {
    notify("This link is too long to send.", "error");
    return;
  }
  if (await send(link)) $("link").value = "";
};

$("paste").onclick = async () => {
  try {
    $("link").value = findLink(await navigator.clipboard.readText()) ?? "";
    if (!$("link").value) notify("There is no link in what you copied.", "error");
  } catch {
    notify("Your browser did not allow that. Touch and hold the box, then choose Paste.");
    $("link").focus();
  }
};

$("expiry").onchange = () => values.set("expiry", Number($("expiry").value));
$("pc").onchange = () => values.set("pc", $("pc").value);
$("clear").onclick = async () => {
  await links.clear();
  await showLinks();
};

addEventListener("beforeinstallprompt", event => {
  event.preventDefault();
  installPrompt = event;
  $("install").hidden = false;
});
$("install-button").onclick = async () => {
  await installPrompt?.prompt();
  $("install").hidden = true;
};
addEventListener("appinstalled", () => { $("install").hidden = true; });

document.addEventListener("visibilitychange", () => {
  if (!document.hidden) refreshStates();
});
// A code scanned while this page is already open only changes the part after #.
addEventListener("hashchange", () => { if (location.hash) location.reload(); });

start();
