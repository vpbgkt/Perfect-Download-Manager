// What the phone remembers: the paired PCs and the last links sent. Kept in this browser only.
// IndexedDB, because it can hold encryption keys without ever exposing their bytes.

const NAME = "pdm-send";
const KEEP_LINKS = 30;

let opening;

function database() {
  return opening ??= new Promise((resolve, reject) => {
    const request = indexedDB.open(NAME, 1);
    request.onupgradeneeded = () => {
      request.result.createObjectStore("pcs", { keyPath: "id" });
      request.result.createObjectStore("links", { keyPath: "id" });
      request.result.createObjectStore("values");
    };
    request.onsuccess = () => resolve(request.result);
    request.onerror = () => reject(request.error);
  });
}

async function run(store, mode, action) {
  const db = await database();
  return new Promise((resolve, reject) => {
    const transaction = db.transaction(store, mode);
    const request = action(transaction.objectStore(store));
    transaction.oncomplete = () => resolve(request?.result);
    transaction.onerror = transaction.onabort = () => reject(transaction.error);
  });
}

export const pcs = {
  all: () => run("pcs", "readonly", s => s.getAll()),
  save: pc => run("pcs", "readwrite", s => s.put(pc)),
  remove: id => run("pcs", "readwrite", s => s.delete(id))
};

export const links = {
  /** Newest first. */
  all: async () => (await run("links", "readonly", s => s.getAll())).sort((a, b) => b.sent - a.sent),
  async save(link) {
    await run("links", "readwrite", s => s.put(link));
    for (const old of (await this.all()).slice(KEEP_LINKS)) await this.remove(old.id);
  },
  remove: id => run("links", "readwrite", s => s.delete(id)),
  clear: () => run("links", "readwrite", s => s.clear())
};

export const values = {
  get: key => run("values", "readonly", s => s.get(key)),
  set: (key, value) => run("values", "readwrite", s => s.put(value, key)),
  remove: key => run("values", "readwrite", s => s.delete(key))
};
