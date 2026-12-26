// How the phone and PDM talk, so the relay between them cannot read anything.
// The PC's half is src/PDM.PhoneLinks/PhoneLinkCrypto.cs; tests/PDM.PhoneLinks.Tests checks that the
// two agree. No dependencies: Web Crypto only, so this file also runs in Node for the tests.
//
// Pairing: the QR code holds the PC's one-time public key and a secret. The phone makes its own key
// pair, and both sides work out the same keys from the two (ECDH P-256, then HKDF-SHA256 with the
// secret as salt). The secret stays after the # in the address, which browsers never send to a server,
// so the relay cannot take the PC's or the phone's place. A photo of an old code is useless too: it
// works once, and it does not contain the phone's private key.

const PREFIX = "pdm-send-v1";
const encoder = new TextEncoder();
const decoder = new TextDecoder();

/** Seconds a link may wait for the PC. The first is the default. */
export const EXPIRY_CHOICES = [
  { seconds: 24 * 3600, label: "24 hours" },
  { seconds: 3600, label: "1 hour" },
  { seconds: 3 * 24 * 3600, label: "3 days" },
  { seconds: 7 * 24 * 3600, label: "7 days" }
];

export function toBase64Url(bytes) {
  let text = "";
  for (const b of new Uint8Array(bytes)) text += String.fromCharCode(b);
  return btoa(text).replaceAll("+", "-").replaceAll("/", "_").replace(/=+$/, "");
}

export function fromBase64Url(text) {
  return Uint8Array.from(atob(text.replaceAll("-", "+").replaceAll("_", "/")), c => c.charCodeAt(0));
}

/** 96 random bits: a link or pairing id. */
export function newId() {
  return toBase64Url(crypto.getRandomValues(new Uint8Array(12)));
}

/** Reads the part after # of a pairing address, or returns null when it is not one. */
export function parsePairingCode(hash) {
  const match = /^#?p1\.([\w-]{22})\.([\w-]{16})\.([\w-]{22})\.([\w-]{87})$/.exec(hash ?? "");
  return match && { box: match[1], id: match[2], secret: match[3], pcKey: match[4] };
}

/** The phone's half of pairing: its public key, and the keys it now shares with the PC. */
export async function createPhoneKeys(code) {
  const pair = await crypto.subtle.generateKey({ name: "ECDH", namedCurve: "P-256" }, false, ["deriveBits"]);
  const publicKey = toBase64Url(await crypto.subtle.exportKey("raw", pair.publicKey));
  return { publicKey, ...(await deriveKeys(pair.privateKey, code, publicKey)) };
}

/** Exported for the tests, which play the PC's part. */
export async function deriveKeys(privateKey, code, phoneKey, otherKey = code.pcKey) {
  const other = await crypto.subtle.importKey("raw", fromBase64Url(otherKey), { name: "ECDH", namedCurve: "P-256" }, false, []);
  const shared = await crypto.subtle.deriveBits({ name: "ECDH", public: other }, privateKey, 256);
  const material = await crypto.subtle.importKey("raw", shared, "HKDF", false, ["deriveBits", "deriveKey"]);

  // Both public keys are part of every derived key, so swapping one gives keys that match nothing.
  const hkdf = purpose => ({
    name: "HKDF",
    hash: "SHA-256",
    salt: fromBase64Url(code.secret),
    info: encoder.encode([PREFIX, purpose, code.box, code.id, code.pcKey, phoneKey].join("|"))
  });
  const aes = { name: "AES-GCM", length: 256 };
  return {
    // Not extractable: the page can use these keys but never read them out.
    linkKey: await crypto.subtle.deriveKey(hkdf("link"), material, aes, false, ["encrypt", "decrypt"]),
    replyKey: await crypto.subtle.deriveKey(hkdf("reply"), material, aes, false, ["encrypt", "decrypt"]),
    token: toBase64Url(await crypto.subtle.deriveBits(hkdf("token"), material, 256))
  };
}

/** Encrypts an object. `context` ties the result to one box, phone and message. */
export async function seal(key, context, value) {
  const iv = crypto.getRandomValues(new Uint8Array(12));
  const sealed = await crypto.subtle.encrypt(
    { name: "AES-GCM", iv, additionalData: aad(context) }, key, encoder.encode(JSON.stringify(value)));
  const out = new Uint8Array(iv.length + sealed.byteLength);
  out.set(iv);
  out.set(new Uint8Array(sealed), iv.length);
  return toBase64Url(out);
}

/** Decrypts what `seal` or the PC made. Throws when it was changed or made with another key. */
export async function open(key, context, data) {
  const bytes = fromBase64Url(data);
  const plain = await crypto.subtle.decrypt(
    { name: "AES-GCM", iv: bytes.subarray(0, 12), additionalData: aad(context) }, key, bytes.subarray(12));
  return JSON.parse(decoder.decode(plain));
}

function aad(context) {
  return encoder.encode([PREFIX, ...context].join("|"));
}

/** Finds the link in shared text. Apps often share "Look at this: https://..." as plain text. */
export function findLink(...texts) {
  for (const text of texts) {
    const match = /https?:\/\/[^\s<>"']+/i.exec(text ?? "");
    if (!match) continue;
    // Punctuation after the link belongs to the sentence, not to the link.
    const candidate = match[0].replace(/[.,;:!?]+$/, "");
    try {
      const url = new URL(candidate);
      if (url.hostname) return url.href;
    } catch {
      // Not a real address; look in the next text.
    }
  }
  return null;
}

/** Talks to the relay. `base` is empty on the website and a full address in the tests. */
export class Relay {
  constructor(base = "") {
    this.base = `${base}/relay/v1`;
  }

  answerPairing(code, body) {
    return this.#call(`/${code.box}/pair/${code.id}`, { method: "POST", body: JSON.stringify(body) });
  }

  pairingState(code) {
    return this.#call(`/${code.box}/pair/${code.id}`);
  }

  sendLink(pc, body) {
    return this.#call(`/${pc.box}/links`, { method: "POST", headers: this.#phone(pc), body: JSON.stringify(body) });
  }

  linkStates(pc, ids) {
    return this.#call(`/${pc.box}/links?ids=${ids.join(",")}`, { headers: this.#phone(pc) });
  }

  #phone(pc) {
    return { "X-PDM-Phone": pc.id, Authorization: `Bearer ${pc.token}` };
  }

  async #call(path, options = {}) {
    let response;
    try {
      response = await fetch(this.base + path, { cache: "no-store", ...options });
    } catch {
      throw new RelayError("offline");
    }
    const body = await response.json().catch(() => ({}));
    if (!response.ok) throw new RelayError(body.error ?? "server_error");
    return body;
  }
}

export class RelayError extends Error {
  constructor(code) {
    super(code);
    this.code = code;
  }
}

/**
 * Pairs with the PC behind `code` and returns what to remember about it. `replaces` is this phone's
 * earlier pairing with the same PC, if any, so PDM does not list the phone twice.
 */
export async function pair(relay, code, phoneName, { replaces, wait = ms => new Promise(r => setTimeout(r, ms)) } = {}) {
  const keys = await createPhoneKeys(code);
  await relay.answerPairing(code, {
    key: keys.publicKey,
    data: await seal(keys.linkKey, ["pair", code.box, code.id], { name: phoneName, replaces })
  });

  for (let attempt = 0; attempt < 40; attempt++) {
    const { state, reply } = await relay.pairingState(code);
    if (state === "done") {
      // Only the PC that showed the code can have made this, so the pairing is confirmed both ways.
      const { name } = await open(keys.replyKey, ["reply", code.box, code.id], reply);
      return { id: code.id, box: code.box, name, token: keys.token, linkKey: keys.linkKey };
    }
    await wait(attempt < 10 ? 500 : 1500);
  }
  throw new RelayError("pc_offline");
}

/** Encrypts and sends one link. Pass the same `id` again to retry without sending it twice. */
export async function sendLink(relay, pc, url, ttl, id = newId()) {
  const now = Date.now();
  const data = await seal(pc.linkKey, ["link", pc.box, pc.id, id], { url, sent: now, expires: now + ttl * 1000 });
  const { state, expires } = await relay.sendLink(pc, { id, ttl, data });
  return { id, state, expires };
}
