// Runs the real relay (Cloudflare's local runtime) with the phone's real code against it. The PC's
// part is played here in JavaScript; tests/PDM.PhoneLinks.Tests covers PDM's own code.
import { after, before, test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { unstable_startWorker } from "wrangler";
import { deriveKeys, findLink, newId, open, pair, parsePairingCode, Relay, seal, sendLink, toBase64Url } from "../../website/send/protocol.js";

let worker, base, relay;

before(async () => {
  worker = await unstable_startWorker({
    config: fileURLToPath(new URL("../../wrangler.json", import.meta.url)),
    dev: { persist: false, server: { port: 0 }, inspector: false, logLevel: "error" }
  });
  base = (await worker.url).origin;
  relay = new Relay(base);
});

after(() => worker?.dispose());

const hash = async text => toBase64Url(await crypto.subtle.digest("SHA-256", new TextEncoder().encode(text)));
const secret = bytes => toBase64Url(crypto.getRandomValues(new Uint8Array(bytes)));

/** A stand-in for PDM: one box, its live connection, and the messages that arrived on it. */
class Pc {
  phones = [];
  received = [];
  #waiters = [];

  static async create() {
    const pc = new Pc();
    pc.token = secret(32);
    pc.box = (await hash(pc.token)).slice(0, 22);
    return pc;
  }

  async connect(token = this.token) {
    this.socket = new WebSocket(`${base.replace("http", "ws")}/relay/v1/${this.box}/pc`,
      { headers: { Authorization: `Bearer ${token}` } });
    this.socket.onmessage = e => {
      if (e.data === "pong") return;
      const message = JSON.parse(e.data);
      const i = this.#waiters.findIndex(w => w.type === message.type);
      if (i >= 0) this.#waiters.splice(i, 1)[0].resolve(message);
      else this.received.push(message);
    };
    await new Promise((resolve, reject) => {
      this.socket.onopen = resolve;
      this.socket.onerror = () => reject(new Error("refused"));
    });
    this.send({ type: "phones", phones: this.phones });
    return this.next("links");
  }

  send(message) {
    this.socket.send(JSON.stringify(message));
  }

  next(type) {
    const i = this.received.findIndex(m => m.type === type);
    if (i >= 0) return Promise.resolve(this.received.splice(i, 1)[0]);
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error(`no "${type}" message`)), 5000);
      this.#waiters.push({ type, resolve: m => { clearTimeout(timer); resolve(m); } });
    });
  }

  async close() {
    const closed = new Promise(r => { this.socket.onclose = r; });
    this.socket.close();
    await closed;
  }

  async showCode() {
    this.keys = await crypto.subtle.generateKey({ name: "ECDH", namedCurve: "P-256" }, false, ["deriveBits"]);
    const code = { box: this.box, id: newId(), secret: secret(16),
      pcKey: toBase64Url(await crypto.subtle.exportKey("raw", this.keys.publicKey)) };
    this.send({ type: "pair-open", id: code.id });
    this.send({ type: "phones", phones: this.phones }); // its answer shows the code is open
    await this.next("links");
    return code;
  }

  async acceptPhone(code) {
    const { id, key, data } = await this.next("pair");
    const keys = await deriveKeys(this.keys.privateKey, code, key, key);
    const { name } = await open(keys.linkKey, ["pair", code.box, code.id], data);
    const tokenHash = await hash(keys.token);
    this.phones.push({ id, tokenHash });
    this.send({ type: "pair-done", id, tokenHash, reply: await seal(keys.replyKey, ["reply", code.box, code.id], { name: "Office PC" }) });
    return { name, keys };
  }
}

async function pairedPhone() {
  const pc = await Pc.create();
  await pc.connect();
  const code = await pc.showCode();
  const [phone, accepted] = await Promise.all([pair(relay, code, "My phone"), pc.acceptPhone(code)]);
  return { pc, phone, code, accepted };
}

const read = (accepted, phone, link) => open(accepted.keys.linkKey, ["link", phone.box, phone.id, link.id], link.data);
const failsWith = code => error => (assert.equal(error.code, code), true);

test("a phone pairs, and both sides learn each other's name", async () => {
  const { phone, accepted } = await pairedPhone();
  assert.equal(accepted.name, "My phone");
  assert.equal(phone.name, "Office PC");
});

test("a link reaches the PC at once and shows as delivered after its answer", async () => {
  const { pc, phone, accepted } = await pairedPhone();
  const sent = await sendLink(relay, phone, "https://example.com/page", 3600);
  assert.equal(sent.state, "waiting");

  const { links, waited } = await pc.next("links");
  assert.ok(!waited);
  assert.equal((await read(accepted, phone, links[0])).url, "https://example.com/page");
  assert.ok(!JSON.stringify(links).includes("example.com"), "the relay must only see encrypted data");

  pc.send({ type: "ack", ids: [sent.id] });
  pc.send({ type: "phones", phones: pc.phones });
  assert.deepEqual((await pc.next("links")).links, []);
  assert.deepEqual((await relay.linkStates(phone, [sent.id])).states, { [sent.id]: "delivered" });
});

test("links wait while the PC is off, in order, and are not repeated by a retry", async () => {
  const { pc, phone, accepted } = await pairedPhone();
  await pc.close();
  const id = newId();
  await sendLink(relay, phone, "https://example.com/1", 3600, id);
  await sendLink(relay, phone, "https://example.com/1", 3600, id);
  await sendLink(relay, phone, "https://example.com/2", 3600);

  const { links, waited } = await pc.connect();
  assert.ok(waited);
  assert.deepEqual(await Promise.all(links.map(async l => (await read(accepted, phone, l)).url)),
    ["https://example.com/1", "https://example.com/2"]);
});

test("an expired link is deleted and never delivered", async () => {
  const { pc, phone } = await pairedPhone();
  await pc.close();
  const short = await sendLink(relay, phone, "https://example.com/short", 1);
  const long = await sendLink(relay, phone, "https://example.com/long", 3600);
  await new Promise(r => setTimeout(r, 1500));

  assert.deepEqual((await relay.linkStates(phone, [short.id, long.id])).states, { [short.id]: "gone", [long.id]: "waiting" });
  assert.deepEqual((await pc.connect()).links.map(l => l.id), [long.id]);
});

test("a link cannot wait longer than 7 days", async () => {
  const { phone } = await pairedPhone();
  await assert.rejects(sendLink(relay, phone, "https://example.com/", 7 * 24 * 3600 + 1), failsWith("bad_request"));
  await assert.rejects(sendLink(relay, phone, "https://example.com/", 0), failsWith("bad_request"));
});

test("a pairing code works once", async () => {
  const { code } = await pairedPhone();
  await assert.rejects(pair(relay, code, "Second phone"), failsWith("code_expired"));
});

test("a code the PC closed, or never showed, does not work", async () => {
  const pc = await Pc.create();
  await pc.connect();
  const code = await pc.showCode();
  await assert.rejects(pair(relay, { ...code, id: newId() }, "Phone"), failsWith("code_expired"));
  pc.send({ type: "pair-close", id: code.id });
  pc.send({ type: "phones", phones: [] });
  await pc.next("links");
  // The PC has no phones and no open code now, so the relay kept nothing about it.
  await assert.rejects(pair(relay, code, "Phone"), failsWith("unknown_pc"));
});

test("a removed phone can no longer send, and its waiting links are deleted", async () => {
  const { pc, phone } = await pairedPhone();
  await pc.close();
  await sendLink(relay, phone, "https://example.com/", 3600);

  pc.phones = [];
  assert.deepEqual((await pc.connect()).links, []);
  await assert.rejects(sendLink(relay, phone, "https://example.com/", 3600), failsWith("not_paired"));
});

test("a phone needs its own token, and a PC needs its own box", async () => {
  const { phone } = await pairedPhone();
  await assert.rejects(sendLink(relay, { ...phone, token: secret(32) }, "https://example.com/", 3600), failsWith("not_paired"));

  const pc = await Pc.create();
  await assert.rejects(pc.connect(secret(32)));
  await assert.rejects(relay.pairingState({ box: pc.box, id: newId() }), failsWith("unknown_pc"));
});

test("floods are refused", async () => {
  const { pc, phone } = await pairedPhone();
  await pc.close();
  for (let i = 0; i < 30; i++) await sendLink(relay, phone, `https://example.com/${i}`, 3600);
  await assert.rejects(sendLink(relay, phone, "https://example.com/31", 3600), failsWith("slow_down"));
});

test("a changed or moved message cannot be opened", async () => {
  const { phone, accepted } = await pairedPhone();
  const data = await seal(phone.linkKey, ["link", phone.box, phone.id, "one"], { url: "https://example.com/" });
  await assert.rejects(open(accepted.keys.linkKey, ["link", phone.box, phone.id, "two"], data));
  const changed = (data[20] === "A" ? "B" : "A");
  await assert.rejects(open(accepted.keys.linkKey, ["link", phone.box, phone.id, "one"], data.slice(0, 20) + changed + data.slice(21)));
});

test("the website is still served next to the relay", async () => {
  for (const path of ["/", "/privacy", "/send/"]) {
    const response = await fetch(base + path);
    assert.equal(response.status, 200, path);
    assert.match(response.headers.get("Content-Security-Policy"), /default-src 'self'/);
  }
  assert.equal((await fetch(base + "/no-such-page")).status, 404);
  assert.equal((await fetch(base + "/relay/v1/short")).status, 404);
});

test("links are found inside shared text", () => {
  assert.equal(findLink(null, "Look: https://example.com/a?b=1."), "https://example.com/a?b=1");
  assert.equal(findLink("https://example.com/file.zip", "text"), "https://example.com/file.zip");
  assert.equal(findLink("javascript:alert(1)", "no link here", undefined), null);
  assert.equal(findLink("file:///C:/Windows"), null);
});

test("only a complete pairing code is accepted", () => {
  const code = `#p1.${"a".repeat(22)}.${"b".repeat(16)}.${"c".repeat(22)}.${"d".repeat(87)}`;
  assert.equal(parsePairingCode(code).box, "a".repeat(22));
  assert.equal(parsePairingCode(code.slice(0, -1)), null);
  assert.equal(parsePairingCode(""), null);
});

test("the encryption still matches what PDM was tested with", async () => {
  const vector = JSON.parse(readFileSync(new URL("../../tests/PDM.PhoneLinks.Tests/protocol-vector.json", import.meta.url)));
  const point = Buffer.from(vector.pcKey, "base64url");
  const privateKey = await crypto.subtle.importKey("jwk", {
    kty: "EC", crv: "P-256", d: vector.pcPrivate,
    x: point.subarray(1, 33).toString("base64url"), y: point.subarray(33).toString("base64url")
  }, { name: "ECDH", namedCurve: "P-256" }, false, ["deriveBits"]);

  const keys = await deriveKeys(privateKey, vector, vector.phoneKey, vector.phoneKey);
  assert.equal(keys.token, vector.token);
  assert.equal((await open(keys.linkKey, ["link", vector.box, vector.id, vector.linkId], vector.link)).url, "https://example.com/ünï?a=1&b=2");
  assert.equal((await open(keys.replyKey, ["reply", vector.box, vector.id], vector.reply)).name, "Büro PC");
});
