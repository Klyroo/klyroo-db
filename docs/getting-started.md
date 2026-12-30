# Getting started

This tutorial builds a small todo list: a collection, a live query, a write that shows at once and a write that the server refuses. The first four steps run in a console app with `Klyroo.DB.Core` alone, so you see each step without a user interface. The last one is Blazor.

## 1. Create the project

```bash
dotnet new console -n Todos
cd Todos
dotnet add package Klyroo.DB.Core --prerelease
```

## 2. Declare the collection

A collection holds rows of one type, found by a key. Here a list stands for the server: `Fetch` reads it, and the handlers write to it. Put this at the end of `Program.cs`:

```csharp
public sealed record Todo(Guid Id, string Title, bool Done = false);

public sealed class AppDb : LiveDb
{
    private readonly Dictionary<Guid, Todo> _server = [];

    public AppDb(LiveDbOptions? options = null) : base(options)
    {
        Todos = AddCollection(new QueryCollectionOptions<Todo, Guid>
        {
            Name = "todos",
            Key = t => t.Id,
            Fetch = async ct =>
            {
                await Task.Delay(200, ct);
                return _server.Values.ToArray();
            },
            OnInsert = SaveAsync,
            OnUpdate = SaveAsync,
        });
    }

    public LiveCollection<Todo, Guid> Todos { get; }

    private async Task SaveAsync(MutationContext<Todo, Guid> m, CancellationToken ct)
    {
        await Task.Delay(200, ct);
        foreach (var todo in m.Rows)
        {
            if (todo.Title.Length > 20)
                throw new InvalidOperationException("This title is too long.");
            _server[todo.Id] = todo;
        }
    }
}
```

A row is a `record`: it never changes, a change makes another row, and two rows with the same values are equal. The library relies on the three.

## 3. Observe a query

Put this at the beginning of `Program.cs`:

```csharp
using Klyroo.DB;

await using var db = new AppDb();

var query = from t in db.Todos
            where !t.Done
            orderby t.Title
            select t.Title;

using var open = query.Observe();
open.Changed += (_, _) => Console.WriteLine($"{open.Status}: {string.Join(", ", open.Rows)}");
await open.WhenReadyAsync();
```

`query` is a description and does nothing by itself. `Observe` starts it: the collection loads, and `Changed` is raised each time the rows or the status change.

## 4. Write

```csharp
var milk = new Todo(Guid.CreateVersion7(), "Buy milk");
db.Todos.Insert(milk);
await db.Todos.Insert(new(Guid.CreateVersion7(), "Call Ana")).Persisted;

await db.Todos.Update(milk.Id, t => t with { Done = true }).Persisted;

db.TransactionFailed += (_, tx) => Console.WriteLine($"Refused: {tx.Error!.Message}");
var refused = db.Todos.Insert(new(Guid.CreateVersion7(), "A title that is much too long"));
await Task.WhenAny(refused.Persisted);
await Task.Delay(100);
```

Run it with `dotnet run`:

```text
Ready: 
Ready: Buy milk
Ready: Buy milk, Call Ana
Ready: Call Ana
Ready: A title that is much too long, Call Ana
Ready: Call Ana
Refused: This title is too long.
```

Each write appears in the view before the server has answered. The two inserts and the update then settle without another line, because the row of the server equals the one that is already shown. The last one is taken back.

You never have to await a write. `Persisted` is there when the next step needs the answer of the server, and `TransactionFailed` tells the user about any write that was taken back.

## 5. In Blazor

Add `Klyroo.DB` to a Blazor app, move `Todo` and `AppDb` to their own files, and register the database in `Program.cs`. In an app with a WebAssembly client, register it in both projects.

```csharp
using Klyroo.DB;

builder.Services.AddKlyrooDB<AppDb>();
```

`AppDb` receives its `LiveDbOptions`, and any other service of its constructor such as an `HttpClient`, from the container. There is one database per circuit or per WebAssembly app.

`Components/Pages/Todos.razor`:

```razor
@page "/todos"
@rendermode InteractiveServer
@using Klyroo.DB
@inherits LiveComponentBase
@inject AppDb Db

<h1>Todos (@_open.Count)</h1>

<input @bind="_title" @bind:event="oninput" />
<button @onclick="Add">Add</button>

<ul>
    @foreach (var todo in _open.Rows)
    {
        <li @key="todo.Id">
            <button @onclick="() => Db.Todos.Update(todo.Id, t => t with { Done = true })">Done</button>
            @todo.Title
        </li>
    }
</ul>

@code {
    private LiveView<Todo> _open = default!;
    private string _title = "";

    protected override void OnInitialized() =>
        _open = Observe(from t in Db.Todos where !t.Done orderby t.Title select t);

    private void Add()
    {
        Db.Todos.Insert(new(Guid.CreateVersion7(), _title));
        _title = "";
    }
}
```

`Observe` comes from `LiveComponentBase`: it renders the component when the view changes, and disposes the view with the component.

## Next

- [Load from a real API, receive a server push, work offline](guides.md)
- [What happens between a write and its confirmation](concepts.md#the-life-of-a-write)
