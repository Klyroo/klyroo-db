# Platforms

## At a glance

| Package | Runs on | Trimming | NativeAOT |
| :--- | :--- | :--- | :--- |
| `Klyroo.DB.Core` | Any .NET 10 or .NET 11 app | `IsTrimmable` | `IsAotCompatible`, verified on linux-x64 |
| `Klyroo.DB` | Blazor Interactive Server, WebAssembly, Auto; .NET MAUI Blazor Hybrid | `IsTrimmable` | Not marked `IsAotCompatible` |
| `Klyroo.DB.Sqlite` | Where `Microsoft.Data.Sqlite` runs: Android, iOS, Mac Catalyst, Windows, Linux, macOS. Not the browser. | `IsTrimmable` | `IsAotCompatible`, verified on linux-x64 |

`examples/AotDbExample` is published with `PublishAot` with the two libraries rooted whole, without a warning, and its checks pass. `examples/WasmTodoExample` is published trimmed and driven in a real browser by `build/verify-browser.mjs`.

## Blazor render modes

| Render mode | Behavior |
| :--- | :--- |
| Interactive Server | One database per circuit, on the server. Requests start from the server. Do not set a storage: it would be on the server too. |
| WebAssembly | One database per app, in the browser, with `BrowserLiveStorage` to work offline. |
| Auto | Register the database in both projects. The two do not share their rows: the WebAssembly one loads its own. |
| Prerendering | The component observes on the server, then again when it is interactive, so the data is loaded twice. To have the rows in the prerendered HTML, `await view.WhenReadyAsync()` in `OnInitializedAsync`; otherwise it shows the loading state. In an app with a WebAssembly client, set the storage in the client project only: there is no JavaScript during prerendering. |
| Static SSR | Shows the rows if you await them. Nothing is live. |

## .NET MAUI

- **Native pages** need `Klyroo.DB.Core`, and `Klyroo.DB.Sqlite` to work offline. `LiveView<T>.ToObservableList()` binds to a `CollectionView`.
- **Blazor Hybrid** pages use `Klyroo.DB` too. Prefer `Klyroo.DB.Sqlite` to the IndexedDB of the web view: the system can empty the latter.
- An app that has both registers the database as a singleton, to share it: `AddKlyrooDB<AppDb>(..., ServiceLifetime.Singleton)`.
- Call `db.Resume()` when the app comes back to the foreground: the system may have cut its connections.

The unit tests of this repository run on plain .NET. It builds no MAUI app, so check yours on each platform.

## Browsers

`BrowserLiveStorage` uses IndexedDB, and the Web Locks API to share the outbox between tabs: a waiting write belongs to the tab that made it, and the next tab to open or to become visible takes the writes of a tab that is gone. With `KlyDbConnection`, a tab that is already open takes them at once. Every browser that Blazor supports has both. Web Locks need HTTPS or `localhost`; on plain HTTP, two tabs open at once could send the same write twice.

A browser can delete the data of a site that is not used for a long time. Ask for `navigator.storage.persist()` if waiting writes matter to you.

## What is retried

Only a transaction that is kept in a storage is sent again. `LiveDbOptions.IsTransient` decides by default:

| Error | Retried |
| :--- | :--- |
| `HttpRequestException` without a status (no network, connection cut), a timeout, an `IOException` | For ever |
| Status 408, 429, 500, 502, 503, 504 | Up to 10 attempts |
| Status 409 and 412, or `m.Conflict()`, in a collection with `OnConflict` | As it [decides](guides.md#resolve-a-conflict) |
| Any other status (400, 401, 403, 404, 409, 422...) and any other exception | No: the write is refused |

The delay goes from one second to `MaxRetryDelay` (five minutes), and `Resume` ends it. A 401 is a refusal by default: refresh the token in a `DelegatingHandler`, before the handler sees it.
