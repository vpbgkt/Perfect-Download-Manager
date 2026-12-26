// Writes tests/PDM.PhoneLinks.Tests/protocol-vector.json: one pairing made by the phone's code, with
// known keys. Both test suites check it, so the phone and PDM cannot drift apart.
// Run by hand after an intended protocol change: node relay/tests/make-vector.mjs
import { writeFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { deriveKeys, newId, seal, toBase64Url } from "../../website/send/protocol.js";

const ecdh = { name: "ECDH", namedCurve: "P-256" };
const random = n => toBase64Url(crypto.getRandomValues(new Uint8Array(n)));
const pc = await crypto.subtle.generateKey(ecdh, true, ["deriveBits"]);
const phone = await crypto.subtle.generateKey(ecdh, true, ["deriveBits"]);
const raw = async key => toBase64Url(await crypto.subtle.exportKey("raw", key));

const code = { box: random(17).slice(0, 22), id: newId(), secret: random(16), pcKey: await raw(pc.publicKey) };
const phoneKey = await raw(phone.publicKey);
const keys = await deriveKeys(phone.privateKey, code, phoneKey);
const linkId = newId();

writeFileSync(fileURLToPath(new URL("../../tests/PDM.PhoneLinks.Tests/protocol-vector.json", import.meta.url)), JSON.stringify({
  note: "Test keys only. Made by relay/tests/make-vector.mjs.",
  ...code,
  pcPrivate: (await crypto.subtle.exportKey("jwk", pc.privateKey)).d,
  phoneKey,
  token: keys.token,
  linkId,
  link: await seal(keys.linkKey, ["link", code.box, code.id, linkId], { url: "https://example.com/ünï?a=1&b=2", sent: 1, expires: 2 }),
  reply: await seal(keys.replyKey, ["reply", code.box, code.id], { name: "Büro PC" })
}, null, 2) + "\n");
