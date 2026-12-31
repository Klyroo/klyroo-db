# Klyroo.DB

A client database for .NET apps: typed collections kept in sync with your API, live LINQ queries over them, writes that show at once, and an outbox that works offline, in Blazor, .NET MAUI or any .NET app.

[![CI](https://github.com/klyroo/klyroo-db/actions/workflows/ci.yml/badge.svg)](https://github.com/klyroo/klyroo-db/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/klyroo/klyroo-db/blob/main/LICENSE) [![Docs](https://img.shields.io/badge/docs-db.klyroo.xyz-2563eb)](https://db.klyroo.xyz/) [![Discord](https://img.shields.io/badge/discord-join%20the%20community-5865F2?logo=discord&logoColor=white)](https://klyroo.xyz/discord/)

**[Documentation](https://db.klyroo.xyz/)** · [Getting started](docs/getting-started.md) · [Guides](docs/guides.md) · [Concepts](docs/concepts.md) · [Contributing](CONTRIBUTING.md) · **[Discord](https://klyroo.xyz/discord/)**

A screen usually needs data from several endpoints, joined, filtered and sorted, and it must react when the user changes something. Klyroo.DB loads each kind of row once into a collection. Screens then ask for what they show with a LINQ query, and the query follows every change: a write of the user, a refresh, a push from the server.

```csharp
var open = from todo in db.Todos
           where !todo.Done
           join user in db.Users on todo.UserId equals user.Id
           orderby todo.CreatedAt descending
           select new TodoLine(todo.Id, todo.Title, user.Name);

using var view = open.Observe();                              // view.Rows is always up to date
db.Todos.Update(id, t => t with { Done = true });             // gone from view.Rows at once, sent to the API, back if it is refused
```

The ideas come from [TanStack DB](https://tanstack.com/db/latest). The library is not a port: it is built on what .NET already has, which is LINQ, records, `IAsyncEnumerable`, dependency injection and real threads. [Concepts](docs/concepts.md#compared-with-tanstack-db) lists the differences.

## Features

- **Live LINQ queries**: `where`, `select`, `join`, `join ... into`, `LeftJoin`, `group by`, `orderby`, `Distinct`, `Concat`, `Union`, `SelectMany`, `Skip` and `Take`, in the C# query syntax or with methods. A change updates the rows it concerns; the query does not run again. So do a search and a page (`LiveParameter`), a count and a sum (`LiveCount`, `LiveSum`).
- **Optimistic writes**: `Insert`, `Update` and `Delete` show at once, are sent by your handlers, and are rolled back when the server refuses them. The switch from the optimistic row to the server row is one step, so nothing flickers.
- **Transactions**: writes to several rows and collections that succeed or fail together, with one request if you want one, and a debouncer for text fields and sliders.
- **Any source**: a request (`Fetch`), a request for what changed since the last one (`FetchChanges`), a server push (`IAsyncEnumerable`, so SignalR, server-sent events or gRPC), rows that stay in the app, or a source of your own.
- **Offline**: rows are there at startup without a network, and writes wait on the device, across restarts, until the server takes them. SQLite for .NET MAUI and desktop, IndexedDB for the browser, encrypted if you give a cipher.
- **Conflicts**: when somebody else changed the row, merge the two, choose one, or let the user decide later. An offline edit is not lost.
- **Blazor and native .NET MAUI**: a base component, a `KlyLive` component, and an observable list for `CollectionView`.
- **Safe on every host**: thread-safe for Blazor Server and MAUI, no reflection, and checked with NativeAOT and trimming.

## Packages

| Package | Description |
| :--- | :--- |
| [`Klyroo.DB.Core`](https://www.nuget.org/packages/Klyroo.DB.Core) | Collections, live queries, transactions, sources and the outbox. No dependency. Enough for a native .NET MAUI, WPF or console app. |
| [`Klyroo.DB`](https://www.nuget.org/packages/Klyroo.DB) | Blazor: `AddKlyrooDB`, `LiveComponentBase`, `KlyLive`, `KlyDbConnection` and the IndexedDB storage. Depends on `Klyroo.DB.Core`. |
| [`Klyroo.DB.Sqlite`](https://www.nuget.org/packages/Klyroo.DB.Sqlite) | The SQLite storage, for .NET MAUI (native or Blazor Hybrid) and desktop apps. Depends on `Klyroo.DB.Core` and `Microsoft.Data.Sqlite`. |

## Prerequisites

- **The .NET 10 or .NET 11 SDK**, and an app that targets `net10.0` or `net11.0`.
- **`Klyroo.DB`** needs a Blazor app with an interactive render mode (Interactive Server, WebAssembly, Auto or .NET MAUI Blazor Hybrid).
- **Rows that are records**, or other immutable types with an equality: views share the rows and compare them.

To build this repository you need the .NET 11 SDK. See [Contributing](CONTRIBUTING.md).

## Installation

The packages are prereleases, so every command needs `--prerelease`.

```bash
dotnet add package Klyroo.DB --prerelease          # Blazor (brings Klyroo.DB.Core)
dotnet add package Klyroo.DB.Core --prerelease     # native .NET MAUI, WPF, console
dotnet add package Klyroo.DB.Sqlite --prerelease   # offline on a device
```

## Quick start

Declare the collections in a class, as with a `DbContext`:

```csharp
using System.Net.Http.Json;
using Klyroo.DB;

public sealed record Todo(Guid Id, string Title, bool Done, DateTimeOffset CreatedAt);

public sealed class AppDb : LiveDb
{
    public AppDb(LiveDbOptions options, HttpClient http) : base(options)
    {
        Todos = AddCollection(new QueryCollectionOptions<Todo, Guid>
        {
            Name = "todos",
            Key = t => t.Id,
            Fetch = async ct => await http.GetFromJsonAsync<Todo[]>("api/todos", ct),
            OnInsert = async (m, ct) =>
            {
                foreach (var todo in m.Rows)
                    (await http.PostAsJsonAsync("api/todos", todo, ct)).EnsureSuccessStatusCode();
            },
            OnUpdate = async (m, ct) =>
            {
                foreach (var todo in m.Rows)
                    (await http.PutAsJsonAsync($"api/todos/{todo.Id}", todo, ct)).EnsureSuccessStatusCode();
            },
        });
    }

    public LiveCollection<Todo, Guid> Todos { get; }
}
```

Register it in `Program.cs`:

```csharp
builder.Services.AddKlyrooDB<AppDb>();
```

And use it in a component:

```razor
@using Klyroo.DB
@inherits LiveComponentBase
@inject AppDb Db

<button @onclick="Add">Add</button>

@if (_open.Status == LiveStatus.Loading)
{
    <p>Loading...</p>
}
<ul>
    @foreach (var todo in _open.Rows)
    {
        <li @key="todo.Id">
            @todo.Title
            <button @onclick="() => Db.Todos.Update(todo.Id, t => t with { Done = true })">Done</button>
        </li>
    }
</ul>

@code {
    private LiveView<Todo> _open = default!;

    protected override void OnInitialized() =>
        _open = Observe(from t in Db.Todos where !t.Done orderby t.CreatedAt select t);

    private void Add() => Db.Todos.Insert(new(Guid.CreateVersion7(), "New todo", false, DateTimeOffset.UtcNow));
}
```

The component renders when the rows change and stops the query when it is removed. There is no loading code, no refresh after a write and no `StateHasChanged`.

`examples/WasmTodoExample` is the same app with an offline storage, and `examples/AotDbExample` a console app published with NativeAOT.

## When not to use it

- **One list, on the server, too large to load.** [Klyroo.Table](https://github.com/klyroo/klyroo-table) with [Klyroo.Query](https://github.com/klyroo/klyroo-query) pages, sorts and filters in the database. Klyroo.DB keeps the rows of a collection in memory; it is at ease with tens of thousands of them, not with millions.
- **Static server rendering only.** Nothing is live there.

The two work together: `<KlyDataList Items="_view.Rows" ...>` shows a live view with the search, filters and sort of Klyroo.Table. See [the guide](docs/guides.md#show-a-view-in-a-klyrootable-list).

## Documentation

| | |
| :--- | :--- |
| [Getting started](docs/getting-started.md) | Step-by-step first integration |
| [Guides](docs/guides.md) | Task-oriented recipes |
| [Concepts](docs/concepts.md) | How the library works, and why |
| [API reference](docs/api-reference.md) | Every public type and member |
| [Platforms](docs/platforms.md) | Render modes, .NET MAUI, NativeAOT, browsers |
| [FAQ](docs/faq.md) | Troubleshooting and limitations |

## Klyroo ecosystem

Klyroo is a family of independent .NET libraries that compose. Each one has its own repository, versions and releases.

| Library | Description |
| :--- | :--- |
| [Klyroo.UI](https://github.com/klyroo/klyroo-ui) | Accessible Blazor components for the web and .NET MAUI Blazor Hybrid, styled with Tailwind CSS v4 |
| [Klyroo.Query](https://github.com/klyroo/klyroo-query) | Typed query model, URL state sync, and IQueryable / EF Core execution |
| **[Klyroo.DB](https://github.com/klyroo/klyroo-db)** | Client collections with live LINQ queries, optimistic writes and an offline outbox |
| [Klyroo.Table](https://github.com/klyroo/klyroo-table) | Data lists with table and card-grid layouts, filters, selection and actions |
| [Klyroo.Form](https://github.com/klyroo/klyroo-form) | Schema-driven forms, validation and wizards |
| [Klyroo.Charts](https://github.com/klyroo/klyroo-charts) | Composable charts from one typed definition, for Blazor, native .NET MAUI and SVG files |
| [Klyroo.Dashboard](https://github.com/klyroo/klyroo-dashboard) | Dashboard controller, filters and Blazor blocks: stats, gauges, charts, tables and feeds |
| [Klyroo.Display](https://github.com/klyroo/klyroo-display) | Code highlighting, secret and file list components, media player controls and file preview |
| [Klyroo.Spreadsheet](https://github.com/klyroo/klyroo-spreadsheet) | Import wizard for CSV, TSV, Excel and pasted data, with column and value mapping |
| [Klyroo.Agent](https://github.com/klyroo/klyroo-agent) | Bridge that lets AI agents read and act on Klyroo forms, dashboards and imports |
| [Klyroo.Hotkey](https://github.com/klyroo/klyroo-hotkey) | Server-side .NET client for Hotkey cloud browsers, human handoffs and signed webhooks |
| [Klyroo.Stack](https://github.com/klyroo/klyroo-stack) | Meta-package, MCP documentation server and `dotnet new` templates |

## Contributing

**Join the community on [Discord](https://klyroo.xyz/discord/)**: ask for help, or show what you build with Klyroo.

A contribution of any size helps, from a typo in a guide to a new source. [CONTRIBUTING.md](CONTRIBUTING.md) goes from a fresh clone to an open pull request, with a map of the code. Please follow the [code of conduct](CODE_OF_CONDUCT.md), and report security issues privately as described in [SECURITY.md](SECURITY.md).

## License

[MIT](LICENSE)
