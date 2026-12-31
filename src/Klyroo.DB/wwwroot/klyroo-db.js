// The browser side of Klyroo.DB: the IndexedDB storage of BrowserLiveStorage, and the events of KlyDbConnection.

const done = (request) => new Promise((resolve, reject) => {
  request.onsuccess = () => resolve(request.result);
  request.onerror = () => reject(request.error);
});

const committed = (transaction) => new Promise((resolve, reject) => {
  transaction.oncomplete = () => resolve();
  transaction.onabort = transaction.onerror = () => reject(transaction.error);
});

export async function open(name) {
  // A new property of a record needs no other version of the database: a record without it is at version 0. Keep it so while you can. Another version waits
  // until every tab with the last release of the app is closed, and neither rows nor writes would load meanwhile.
  const request = indexedDB.open(`klyroo-db:${name}`, 1);
  request.onupgradeneeded = () => {
    // seq keeps the order of the first write; the unique indexes find a record by its own key.
    const rows = request.result.createObjectStore("rows", { keyPath: "seq", autoIncrement: true });
    rows.createIndex("collection", "collection");
    rows.createIndex("key", ["collection", "key"], { unique: true });
    request.result.createObjectStore("transactions", { keyPath: "seq", autoIncrement: true }).createIndex("id", "id", { unique: true });
  };
  const db = await done(request);

  // Each tab holds a lock for as long as it lives. A waiting transaction whose owner no longer holds its lock is free to take.
  const prefix = `klyroo-db:${name}:`;
  const owner = prefix + crypto.randomUUID();
  let release = () => { };
  if (navigator.locks) {
    await new Promise((acquired) => {
      navigator.locks.request(owner, () => {
        acquired();
        return new Promise((resolve) => { release = resolve; });
      });
    });
  }

  const upsert = async (store, index, key, record) => {
    const seq = await done(store.index(index).getKey(key));
    store.put(seq === undefined ? record : { ...record, seq });
  };

  const claim = async () => {
    const alive = navigator.locks ? new Set((await navigator.locks.query()).held.map((lock) => lock.name)) : new Set();
    const transaction = db.transaction("transactions", "readwrite");
    const store = transaction.objectStore("transactions");
    const mine = (await done(store.getAll())).filter((record) => record.owner === owner || !alive.has(record.owner));
    for (const record of mine) store.put({ ...record, owner });
    await committed(transaction);
    return `[${mine.map((record) => record.json).join(",")}]`;
  };

  return {
    async loadRows(collection) {
      const store = db.transaction("rows").objectStore("rows");
      const records = await done(store.index("collection").getAll(collection));
      return JSON.stringify(records.map(({ key, json, version = 0 }) => ({ key, json, version })));
    },

    async saveRows(collection, upserts, deletes) {
      const transaction = db.transaction("rows", "readwrite");
      const finished = committed(transaction);
      const store = transaction.objectStore("rows");
      for (const key of deletes) {
        const seq = await done(store.index("key").getKey([collection, key]));
        if (seq !== undefined) store.delete(seq);
      }
      await Promise.all(JSON.parse(upserts).map((row) => upsert(store, "key", [collection, row.key], { collection, ...row })));
      await finished;
    },

    // One tab at a time, so that two tabs opened together do not take the same transaction.
    loadTransactions: () => navigator.locks ? navigator.locks.request(`${prefix}claim`, claim) : claim(),

    async saveTransaction(id, json) {
      const transaction = db.transaction("transactions", "readwrite");
      const finished = committed(transaction);
      await upsert(transaction.objectStore("transactions"), "id", id, { id, json, owner });
      await finished;
    },

    async removeTransaction(id) {
      const transaction = db.transaction("transactions", "readwrite");
      const finished = committed(transaction);
      const store = transaction.objectStore("transactions");
      const seq = await done(store.index("id").getKey(id));
      if (seq !== undefined) store.delete(seq);
      await finished;
    },

    async clear() {
      const transaction = db.transaction(["rows", "transactions"], "readwrite");
      transaction.objectStore("rows").clear();
      transaction.objectStore("transactions").clear();
      await committed(transaction);
    },

    close() {
      db.close();
      release();
    },
  };
}

export function listen(component, refreshOnFocus) {
  const resume = () => component.invokeMethodAsync("OnResume");
  const onVisible = () => { if (document.visibilityState === "visible") resume(); };
  window.addEventListener("online", resume);
  if (refreshOnFocus) document.addEventListener("visibilitychange", onVisible);
  return {
    dispose() {
      window.removeEventListener("online", resume);
      document.removeEventListener("visibilitychange", onVisible);
    },
  };
}
