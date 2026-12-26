// Two jobs: receive links from the phone's Share menu, and open the page without a connection.
import { values } from "./store.js";
import { findLink } from "./protocol.js";

const CACHE = "pdm-send-1";
const SHELL = ["/send/", "/send/app.js", "/send/protocol.js", "/send/store.js", "/send/style.css",
  "/send/manifest.webmanifest", "/send/icon-192.png"];

self.addEventListener("install", event => {
  event.waitUntil(caches.open(CACHE).then(cache => cache.addAll(SHELL)).then(() => self.skipWaiting()));
});

self.addEventListener("activate", event => {
  event.waitUntil((async () => {
    for (const name of await caches.keys()) {
      if (name.startsWith("pdm-send-") && name !== CACHE) await caches.delete(name);
    }
    await self.clients.claim();
  })());
});

self.addEventListener("fetch", event => {
  const url = new URL(event.request.url);
  if (url.origin !== location.origin) return;

  // The Share menu posts the link here. It is answered on the phone and never reaches a server.
  if (event.request.method === "POST" && url.pathname === "/send/share") {
    event.respondWith(receiveShare(event.request));
    return;
  }

  if (event.request.method === "GET" && url.pathname.startsWith("/send/")) {
    event.respondWith(fromNetworkOrCache(event.request));
  }
});

async function receiveShare(request) {
  const form = await request.formData();
  const link = findLink(form.get("url"), form.get("text"), form.get("title"));

  // Any website can post a form here too. The page sends without asking only when it runs as the
  // installed app and brings this one-time number back, which a website cannot know.
  const nonce = crypto.randomUUID();
  await values.set("shared", { link, nonce });
  return Response.redirect(`/send/?shared=${nonce}`, 303);
}

async function fromNetworkOrCache(request) {
  const cache = await caches.open(CACHE);
  try {
    const response = await fetch(request);
    if (response.ok) await cache.put(request, response.clone());
    return response;
  } catch (error) {
    const saved = await cache.match(request, { ignoreSearch: true });
    if (saved) return saved;
    throw error;
  }
}
