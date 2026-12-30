// Drives the published examples/WasmTodoExample in a real browser: offline writes, reloads, tabs and refusals, on IndexedDB and Web Locks.
//
//   dotnet publish examples/WasmTodoExample -c Release -o artifacts/wasm
//   node build/verify-browser.mjs <path of the playwright module> artifacts/wasm/wwwroot [chromium|firefox|webkit]
import { createRequire } from "node:module";
import fs from "node:fs";
import http from "node:http";
import path from "node:path";

const [, , playwrightPath, root, engine = "chromium"] = process.argv;
const playwright = createRequire(import.meta.url)(path.resolve(playwrightPath));
const types = { ".html": "text/html", ".js": "text/javascript", ".wasm": "application/wasm", ".json": "application/json", ".css": "text/css" };

// ---- The server: the files of the app, and an API that can be down or refuse ----

const rows = new Map();
const log = [];
let up = true;
let refuse = false;

function api(request, response, id) {
  if (!up) return request.socket.destroy();
  let body = "";
  request.on("data", chunk => (body += chunk));
  request.on("end", () => {
    const row = body ? JSON.parse(body) : null;
    if (request.method !== "GET") log.push(`${request.method} ${row ? row.title + (row.done ? "!" : "") : id}`);
    if (refuse && request.method === "PUT") return response.writeHead(400).end();
    if (request.method === "PUT") rows.set(id, row);
    if (request.method === "DELETE") rows.delete(id);
    response.writeHead(200, { "content-type": "application/json" });
    response.end(request.method === "GET" ? JSON.stringify([...rows.values()]) : "");
  });
}

const server = http.createServer((request, response) => {
  const { pathname } = new URL(request.url, "http://localhost");
  if (pathname.startsWith("/api/todos")) return api(request, response, pathname.split("/")[3]);
  let file = path.join(root, path.normalize(pathname));
  if (!fs.existsSync(file) || fs.statSync(file).isDirectory()) file = path.join(root, "index.html");
  response.writeHead(200, { "content-type": types[path.extname(file)] ?? "application/octet-stream" });
  fs.createReadStream(file).pipe(response);
});
await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));

// ---- The page ----

const browser = await playwright[engine].launch();
const context = await browser.newContext();
const errors = [];
let failures = 0;

function check(name, ok, actual) {
  if (!ok) failures++;
  console.log(ok ? "ok  " : "FAIL", name, ok ? "" : JSON.stringify(actual));
}

async function open() {
  const page = await context.newPage();
  page.setDefaultTimeout(60_000);
  page.on("pageerror", error => errors.push(String(error)));
  page.on("console", message => {
    // A request that fails because the API is down is part of the test.
    if (message.type() === "error" && !/Failed to load resource|ERR_|NetworkError|api\/todos/.test(message.text())) errors.push(message.text().slice(0, 600));
  });
  await page.goto(`http://127.0.0.1:${server.address().port}/`);
  return page;
}

const titles = page => page.locator("li span").allTextContents();
const summary = (page, text) => page.locator("#summary", { hasText: text }).waitFor();
const same = (actual, expected) => actual.join() === expected.join();

/** Waits for something the page cannot tell, without a fixed delay: a busy machine takes long to start the app. */
async function until(condition) {
  for (const end = Date.now() + 60_000; Date.now() < end; await new Promise(resolve => setTimeout(resolve, 50))) {
    if (await condition()) return true;
  }
  return false;
}

/** The number of writes that are safe in IndexedDB. */
const stored = page => page.evaluate(async () => {
  const settled = request => new Promise((resolve, reject) => { request.onsuccess = () => resolve(request.result); request.onerror = () => reject(request.error); });
  const db = await settled(indexedDB.open((await indexedDB.databases())[0].name));
  const count = await settled(db.transaction("transactions").objectStore("transactions").count());
  db.close();
  return count;
});

async function add(page, title) {
  await page.getByLabel("New todo").fill(title);
  await page.getByRole("button", { name: "Add" }).click();
}

try {
  let page = await open();
  await page.locator("#empty").waitFor();
  await add(page, "milk");
  await add(page, "bread");
  await summary(page, "2 open, 0 waiting");
  check("writes reach the server", rows.size === 2, [...rows.values()]);

  up = false;
  await add(page, "offline");
  await page.locator("li", { hasText: "milk" }).getByRole("checkbox").check();
  await page.getByRole("button", { name: "Delete bread" }).click();
  await summary(page, "1 open, 3 waiting");
  check("writes show while the API is down", same(await titles(page), ["milk", "offline"]), await titles(page));
  await until(async () => (await stored(page)) === 3);

  const second = await open();
  await until(async () => (await titles(second)).length === 2);
  await second.waitForTimeout(500);
  const seen = [await second.locator("#summary").textContent(), await titles(second)];
  check("a second tab shows the stored rows and leaves the writes to their tab", seen[0].includes("0 waiting") && same(seen[1], ["milk", "bread"]), seen);
  await second.close();

  await page.reload();
  await summary(page, "1 open, 3 waiting");
  await until(async () => (await titles(page)).length === 2);
  check("a reload keeps rows and writes", same(await titles(page), ["milk", "offline"]), await titles(page));

  const before = log.length;
  up = true;
  await page.evaluate(() => window.dispatchEvent(new Event("online")));
  await summary(page, "1 open, 0 waiting");
  const sent = log.slice(before).map(entry => entry.replace(/[0-9a-f-]{36}/, "id"));
  check("the writes leave in order, once", same(sent, ["PUT offline", "PUT milk!", "DELETE id"]), sent);

  const other = { id: "00000000-0000-0000-0000-000000000001", title: "from elsewhere", done: false, createdAt: "2030-01-01T00:00:00Z" };
  rows.set(other.id, other);
  await page.evaluate(() => document.dispatchEvent(new Event("visibilitychange")));
  await page.locator("li", { hasText: other.title }).waitFor();
  check("coming back to the page refreshes the rows", true);

  refuse = true;
  await add(page, "bad");
  await page.getByRole("alert").waitFor();
  check("a refused write is rolled back and told", !(await titles(page)).includes("bad"), await titles(page));
  refuse = false;
  await page.reload();
  await summary(page, "2 open, 0 waiting");
  check("a refused write is not sent again after a reload", log.at(-1) === "PUT bad", log);

  const isSent = title => [...rows.values()].some(row => row.title === title);
  const leave = async (closing, title) => {
    up = false;
    await add(closing, title);
    await until(async () => (await stored(closing)) === 1);
    await closing.close();
    up = true;
  };
  await leave(page, "orphan");
  page = await open();
  check("the next tab sends the write of a closed one", await until(() => isSent("orphan")), log);

  const another = await open();
  await another.locator("li").first().waitFor();
  await leave(another, "left");
  check("a tab that was already open sends it when it becomes visible", await until(async () => {
    await page.evaluate(() => document.dispatchEvent(new Event("visibilitychange")));
    return isSent("left");
  }), log);
  check("each write was sent once", log.filter(entry => /orphan|left/.test(entry)).length === 2, log);

  check("no error in the console", errors.length === 0, errors);
} catch (error) {
  failures++;
  console.log("FAIL", error.message, JSON.stringify({ errors, log }));
}

await browser.close();
server.close();
console.log(engine, failures ? "failed" : "passed");
process.exit(failures ? 1 : 0);
