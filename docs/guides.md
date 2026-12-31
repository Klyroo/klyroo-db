# Guides

Recipes for specific tasks. [Getting started](getting-started.md) comes first if you have not used the library yet.

## Load a collection from an API

```csharp
Todos = AddCollection(new QueryCollectionOptions<Todo, Guid>
{
    Name = "todos",
    Key = t => t.Id,
    Fetch = async ct => await http.GetFromJsonAsync<Todo[]>("api/todos", ct),
    RefetchInterval = TimeSpan.FromMinutes(1),
});
```

`Fetch` returns **every** row of the collection: a row that is missing from the answer is deleted. Throw when the request fails, never return a part of the rows. It runs when the first view observes the collection, at `RefetchInterval` while one does, after a write, on `db.Todos.RefreshAsync()`, and on `db.Resume()`. A failed request is sent again three times (`Retries`).

A collection without a handler is read-only: a write throws at once, and names the option to set.

If a row holds a list, or if it is a class without equality, set `Comparer`. Otherwise two answers with the same content look different, and every refresh renders everything.

## Receive changes from the server

A stream collection takes an `IAsyncEnumerable` of `SyncBatch`, a plain record that serializes as it is. With SignalR:

```csharp
Todos = AddCollection(new StreamCollectionOptions<Todo, Guid>
{
    Name = "todos",
    Key = t => t.Id,
    Connect = ct => hub.StreamAsync<SyncBatch<Todo, Guid>>("WatchTodos", ct),
    OnUpdate = async (m, ct) => await hub.InvokeAsync("Save", m.Rows, ct),
});
```

On each connection, the server first sends a batch with `IsSnapshot = true` and every row, even when there is none. It then sends each change in `Upserts` and `Deletes`, the changes of this client included. When the stream ends, it is opened again after a delay that grows up to `MaxReconnectDelay`.

To add a push to a collection that uses `Fetch`, write what arrives with `ApplyFromServer`:

```csharp
hub.On<Todo>("TodoChanged", todo => db.Todos.ApplyFromServer(new() { Upserts = [todo] }));
```

For a sync engine with its own protocol, see [Write a source](#write-a-source).

## Write a query

Every collection is a LINQ source. Join, group and nest:

```csharp
// Each open project with its late tasks.
var late = from p in db.Projects
           where !p.Archived
           join t in db.Tasks.Where(t => t.Due < today).OrderBy(t => t.Due) on p.Id equals t.ProjectId into tasks
           where tasks.Count > 0
           orderby p.Name
           select new ProjectLine(p.Id, p.Name, tasks);

// Hours per person, the busiest first.
var hours = from t in db.Tasks
            group t by t.UserId into g
            join u in db.Users on g.Key equals u.Id
            orderby g.Sum(t => t.Hours) descending
            select new PersonLine(u.Name, g.Count, g.Sum(t => t.Hours));

// Tasks with their owner, if they have one.
var all = db.Tasks.LeftJoin(db.Users, t => t.UserId, u => u.Id, (t, u) => new TaskLine(t.Id, t.Title, u?.Name ?? "Nobody"));

// How many posts have each tag, for a post that holds a list of tags.
var tags = from p in db.Posts
           from tag in p.Tags
           group p by tag into g
           orderby g.Count descending
           select new TagLine(g.Key, g.Count);

// What the search finds: the projects by name, then the tasks.
var found = db.Projects.OrderBy(p => p.Name).Select(p => new Hit("Project", p.Name))
    .Concat(db.Tasks.Select(t => new Hit("Task", t.Title)))
    .Where(search, (hit, text) => hit.Title.Contains(text, StringComparison.OrdinalIgnoreCase));
```

- A second `from` reads a list that the row holds. For two collections, use `join`.
- `Concat` needs two queries of the same type: give it to them with `select`. `Union` does the same and removes the equal rows. `search` is a [parameter](#search-and-page).
- A group is a `LiveGroup<TKey, T>`, a read-only list, so any LINQ aggregate works on it.
- `Where` after `GroupBy` is the `having` of SQL.
- A `null` key joins nothing.
- `orderby` gives an `OrderedLiveQuery<T>`, which adds `ThenBy` and `ThenByDescending`.
- `query.ToList()` runs a query once, on the rows that are loaded.
- Select records rather than anonymous types with lists inside: when a new result equals the old one, nothing renders.

## Search and page

The lambdas of a query run when a **row** changes. They do not know that a variable they capture has changed, so put the value in a `LiveParameter<T>` and give it to `Where`, `Skip` or `Take`:

```razor
@inherits LiveComponentBase
@inject AppDb Db

<input value="@_filter.Value.Search" @oninput="e => _filter.Value = _filter.Value with { Search = (string)e.Value!, Page = 0 }" />
<p>@_found.Value tasks</p>
<ul>
    @foreach (var task in _tasks.Rows)
    {
        <li @key="task.Id">@task.Title</li>
    }
</ul>
<button @onclick="() => _filter.Value = _filter.Value with { Page = _filter.Value.Page + 1 }">Next</button>

@code {
    private sealed record Filter(Guid ProjectId, string Search = "", int Page = 0);

    private LiveParameter<Filter> _filter = default!;
    private LiveView<TaskRow> _tasks = default!;
    private LiveValue<int> _found = default!;

    [Parameter] public Guid ProjectId { get; set; }

    protected override void OnInitialized()
    {
        _filter = Db.CreateParameter(new Filter(ProjectId));
        var found = Db.Tasks.Where(_filter, (t, f) => t.ProjectId == f.ProjectId && t.Title.Contains(f.Search, StringComparison.CurrentCultureIgnoreCase));
        _tasks = Observe(found.OrderBy(t => t.Title).Skip(_filter, f => f.Page * 20).Take(20));
        _found = Observe(found.LiveCount());
    }

    protected override void OnParametersSet()
    {
        if (_filter.Value.ProjectId != ProjectId)
            _filter.Value = new(ProjectId);
    }
}
```

When the parameter is set, the view goes from the old rows to the new ones in one step: nothing is loaded, the list is never empty in between, and the rows that stay are not rendered again as new ones. Only the views that use the parameter are computed.

Put the values that change together in one record, as here. A new search goes back to the first page: with two parameters, the third page of the new search would exist for a moment.

When the query itself changes, another `orderby` for example, observe another one: `Observe(ref _tasks, query)` starts the new view, then disposes the old one. It works for a search too, and costs more.

## Show a count or a sum

```csharp
var open = db.Todos.Where(t => !t.Done);

_count = Observe(open.LiveCount());                                             // LiveValue<int>
_late = Observe(open.Where(t => t.Due < today).LiveAny());                      // bool
_hours = Observe(open.LiveSum(t => t.Hours));                                   // the type of Hours
_next = Observe(open.OrderBy(t => t.Due).LiveFirst());                          // Todo?, null when there is none
```

Read `_count.Value`. A row that changes costs that row, not a new count, and nothing renders when the value stays the same: a menu that shows `LiveAny` ignores the thousand rows behind it. The smallest or the largest is the `LiveFirst` of an order. For a value per group, use `group by`: see [Write a query](#write-a-query).

`LiveCount()` and the others return a `LiveScalar<T>`, which describes the value as a `LiveQuery<T>` describes rows. In a component, `Observe` disposes the value with it. Elsewhere, call `LiveCount().Observe()`, handle `Changed`, and dispose it.

## Render a list without its page

`KlyLive` observes a query and renders alone when the rows change:

```razor
<KlyLive Query="_late" Context="tasks">
    <Loading><KlySpinner /></Loading>
    <Failed Context="error">@error.Message</Failed>
    <Empty>Nothing is late.</Empty>
    <ChildContent>
        <Virtualize Items="tasks.ToArray()" Context="task">
            <p @key="task.Id">@task.Title</p>
        </Virtualize>
    </ChildContent>
</KlyLive>

@code {
    private LiveQuery<TaskRow> _late = default!;

    protected override void OnInitialized() => _late = Db.Tasks.Where(t => t.Due < DateTime.Today);
}
```

Keep the query in a field. Written in the markup, it would be another query at each render of the page.

In a component that already has a base class, use a `LiveScope`: `_live = new LiveScope(() => InvokeAsync(StateHasChanged))`, then `_live.Observe(query)`, and dispose it with the component.

## React to the changes in code

A view raises `Changed` with what happened to each row, for a sound, a notification or a chart that animates:

```csharp
view.Changed += (_, e) =>
{
    foreach (RowChange<Order> change in e.Changes)
    {
        if (change.Kind == RowChangeKind.Added)
            Notify($"New order: {change.Current!.Number}");
    }
};
```

The argument is a `LiveViewChangedEventArgs<T>`. `Changes` is empty when only the status changed: `view.Status` is a `LiveStatus`, `Loading`, then `Ready` or `Error`. It stays `Ready` when a later refresh fails, with the reason in `view.Error`.

Every collection of a database is also an `ILiveCollection`, whatever its row type, for a page that shows the state of the synchronization:

```csharp
foreach (ILiveCollection collection in db.Collections.Values)
    Console.WriteLine($"{collection.Name}: {collection.Status}, {collection.Count} rows, {collection.LastSyncedAt}");
```

## Tell the user that a write was refused

The row goes back to what it was, so say why. Once, in the layout:

```csharp
protected override void OnInitialized() => Db.TransactionFailed += OnFailed;

private void OnFailed(object? sender, LiveTransaction transaction) =>
    _ = InvokeAsync(() => _toaster.Add(transaction.Error!.Message));
```

`AddKlyrooDB` also writes each failure to the log. To wait for the answer in one place, before you leave a page for example, `await db.Todos.Insert(todo).Persisted`: it throws the error of the handler.

`transaction.State` is a `TransactionState`: `Open`, `Pending`, then `Completed`, `Failed` or `RolledBack`; and `Conflicted` while it waits for the user, see [Resolve a conflict](#resolve-a-conflict). `db.Todos.IsPending(id)` says whether a row still waits for the server, and `db.PendingTransactions` lists what waits.

## Resolve a conflict

The user edits a row offline, and somebody else changes it meanwhile. By default the last write that the server accepts wins. To see the conflict instead, the server must compare versions: the write says which one it was made on, and the server answers 412 (or 409) when it has another.

```csharp
public sealed record Memo(Guid Id, string Title, string Text, string Version);

// in the options of the collection
VersionTag = n => n.Version,
OnUpdate = async (m, ct) =>
{
    foreach (var mutation in m.Mutations)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, $"api/memos/{mutation.Key}");
        request.Content = JsonContent.Create(mutation.Modified!, AppJson.Default.Memo);
        request.Headers.IfMatch.Add(new($"\"{mutation.VersionTag}\""));
        request.Headers.Add("Idempotency-Key", $"{m.Transaction.Id}/{mutation.Key}");
        using var answer = await http.SendAsync(request, ct);
        answer.EnsureSuccessStatusCode();   // 412: OnConflict decides
        m.Confirm((await answer.Content.ReadFromJsonAsync(AppJson.Default.Memo, ct))!);
    }
},
OnConflict = MergeOrAsk,
```

`OnConflict` receives the three rows, `Base`, `Local` and `Server`, and returns what to do. Here, the changes of two different fields are merged, and the user decides for the rest:

```csharp
private static Task<ConflictResolution<Memo>> MergeOrAsk(LiveConflict<Memo, Guid> conflict, CancellationToken cancellationToken)
{
    if (conflict is not { Kind: MutationKind.Update, IsDeletedOnServer: false })
        return Task.FromResult(conflict.DeferToUser());
    var (before, mine, theirs) = (conflict.Base!, conflict.Local!, conflict.Server!);
    // Both changed the same field: only the user can choose.
    if (BothChanged(m => m.Title) || BothChanged(m => m.Text))
        return Task.FromResult(conflict.DeferToUser());
    // The row of the server, with the fields that the user changed.
    return Task.FromResult(conflict.Merge(theirs with
    {
        Title = mine.Title == before.Title ? theirs.Title : mine.Title,
        Text = mine.Text == before.Text ? theirs.Text : mine.Text,
    }));

    bool BothChanged(Func<Memo, string> field) => field(mine) != field(before) && field(theirs) != field(before);
}
```

| Decision | The write |
| :--- | :--- |
| `conflict.AcceptServer()` | Is given up |
| `conflict.ForceLocal()` | Is sent again as it is, on the version of the server |
| `conflict.Merge(row)` | Is sent again with this row. Start from `conflict.Server`, to have its version |
| `conflict.DeferToUser()` | Waits for the user, across restarts when the collection is stored |

A write that waits is `TransactionState.Conflicted`. The user still sees the row as they left it, the later writes of that row wait with it, and the others leave. `Conflicts` lists them, and `db.PendingTransactionsChanged` says when to read it again:

```razor
@inherits LiveComponentBase

@foreach (var conflict in Notes.Conflicts)
{
    <p>
        You wrote "@conflict.Local?.Text", and somebody else "@conflict.Server?.Text".
        <button @onclick="() => conflict.Resolve(conflict.ForceLocal())">Keep mine</button>
        <button @onclick="() => conflict.Resolve(conflict.AcceptServer())">Keep theirs</button>
    </p>
}

@code {
    [Parameter, EditorRequired] public LiveCollection<Memo, Guid> Notes { get; set; } = default!;

    protected override void OnInitialized() => Notes.Db.PendingTransactionsChanged += OnPendingChanged;

    private void OnPendingChanged(object? sender, EventArgs e) => _ = InvokeAsync(StateHasChanged);

    protected override void Dispose(bool disposing)
    {
        Notes.Db.PendingTransactionsChanged -= OnPendingChanged;
        base.Dispose(disposing);
    }
}
```

What to know:

- A server that does not answer 409 or 412 can still report one: throw a `LiveConflictException` in the handler. `Kind` of the answer, a `ConflictResolutionKind`, says which of the four was chosen, for a log.
- Without `OnConflict`, a 409 or a 412 stays a refusal: the write is undone, and `TransactionFailed` says it.
- Set `VersionTag` even if the version travels in the row and not in `If-Match`: it gives the version of an accepted write to the next write of the row.
- Confirm a write with the row of the answer, as above. Without it, a write restored after a restart can be in conflict with the one before it, and `OnConflict` is asked.
- `throw m.Conflict(row)` gives the row of the server when its answer contains it, and saves a request.
- On the server, look for the `Idempotency-Key` **before** the version, and record it only for a write you accept. Otherwise a write whose answer was lost is in conflict with itself when it is sent again.

## Avoid the request after a write

After a handler returns, a collection with a `Fetch` loads its rows again, to have what the server computed. When the answer of the write already contains it, confirm it:

```csharp
OnInsert = async (m, ct) =>
{
    var answer = await http.PostAsJsonAsync("api/todos", m.Rows, ct);
    answer.EnsureSuccessStatusCode();
    m.Confirm((await answer.Content.ReadFromJsonAsync<Todo[]>(ct))!);
},
OnDelete = async (m, ct) =>
{
    foreach (var id in m.Keys)
        (await http.DeleteAsync($"api/todos/{id}", ct)).EnsureSuccessStatusCode();
    m.Confirm();   // the server did exactly that
},
```

Give every row of the write. The confirmed rows can have other keys than the inserted ones, when the server creates the keys. Keys made on the client with `Guid.CreateVersion7()` are simpler: a row can then be changed again before the first answer.

## Write several rows as one

```csharp
using var tx = db.BeginTransaction();
db.Projects.Insert(project, tx);
db.Tasks.InsertRange(tasks, tx);
await tx.CommitAsync();
```

The writes are visible at once, and nothing is sent before the commit. If the transaction is disposed without a commit, they are undone: an "edit then cancel" page needs nothing more. Each collection sends its part with its own handlers. To send everything in one request:

```csharp
using var tx = db.BeginTransaction(async (t, ct) =>
{
    var tasks = t.Mutations.OfType<LiveMutation<TaskRow, Guid>>().Select(m => m.Modified);
    (await http.PostAsJsonAsync("api/import", tasks, ct)).EnsureSuccessStatusCode();
});
```

Such a transaction is not kept in an offline storage, because a lambda cannot be stored.

## Save while the user types

```csharp
private LiveDebouncer _typing = default!;

protected override void OnInitialized() => _typing = Db.Debounce(TimeSpan.FromMilliseconds(500));

private void OnInput(string text) => _typing.Run(tx => Db.Notes.Update(NoteId, n => n with { Text = text }, tx));
```

Every key is visible in every view at once. The server receives one update, half a second after the last key. Dispose the debouncer with the page: it sends what it holds.

## Load a large set by part

A collection is loaded whole. When the whole is too large, make one collection per part, named after it:

```csharp
public LiveCollection<Message, Guid> MessagesOf(Guid conversation) =>
    GetOrAddCollection($"messages/{conversation}", name => new QueryCollectionOptions<Message, Guid>
    {
        Name = name,
        Key = m => m.Id,
        Fetch = async ct => await http.GetFromJsonAsync<Message[]>($"api/conversations/{conversation}/messages", ct),
    });
```

Each part loads when a view observes it, and stops five minutes after the last one (`IdleTimeout`). Its rows stay in memory for the life of the database.

## Load only what changed

With `Fetch`, each refresh brings every row. When the rows are many and change little, let the server say what changed since the last time:

```csharp
Tasks = AddCollection(new DeltaCollectionOptions<TaskRow, Guid>
{
    Name = "tasks",
    Key = t => t.Id,
    FetchChanges = async (since, ct) => await http.GetFromJsonAsync($"api/tasks/changes?since={since}", AppJson.Default.SyncBatchTaskRowGuid, ct),
    RefetchInterval = TimeSpan.FromMinutes(1),
});
```

`AppJson` is a source-generated context, as in [Work offline](#work-offline), with `[JsonSerializable(typeof(SyncBatch<TaskRow, Guid>))]`. The answer is a `SyncBatch`, with a `Cursor` that says how far it goes. The library gives it back as `since`:

```json
{ "upserts": [{ "id": "…", "title": "…" }], "deletes": ["…"], "cursor": "18" }
```

With a storage and `PersistWith`, the cursor is kept with the rows. An app that opens the next morning shows its rows at once, and asks only for what it missed.

The API makes it work. It must:

- **Return every row when there is no cursor**, and also when the cursor is too old for it, then with `isSnapshot: true`.
- **Remember what was deleted.** A row that is gone cannot say so: keep its key and the number of its deletion for as long as a cursor can be old.
- **Never skip a change.** Sending one twice is harmless. A date is a weak cursor, because a transaction that takes long commits with a date that another client has already passed; use a number of the database that follows the commits, or go back a little each time.
- **Include the writes of this app**, those it accepted before the request.
- **Answer a write that comes twice with the row as it is now**, not with a copy of its first answer, if the handler confirms with it.

Raise `SchemaVersion` when a new property of the row has its value on the server: the rows on the device do not have it, and since they did not change, the server would not send them. With another version, they are all loaded again.

If the server also pushes, let the message call `db.Tasks.RefreshAsync()` rather than `ApplyFromServer`: nothing says whether a pushed row is older than the last answer.

## Work offline

Give the database a storage, and each collection to keep the source-generated JSON type of its rows:

```csharp
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]   // the names of the JSON of an API: title, not Title
[JsonSerializable(typeof(Todo))]
public sealed partial class AppJson : JsonSerializerContext;

// in AppDb
PersistWith = AppJson.Default.Todo,
```

In .NET MAUI, native or Blazor Hybrid, with `Klyroo.DB.Sqlite`:

```csharp
builder.Services.AddSingleton(services => new AppDb(
    new() { Storage = new SqliteLiveStorage(Path.Combine(FileSystem.AppDataDirectory, "app.db")) },
    services.GetRequiredService<HttpClient>()));

// in App.xaml.cs, or wherever you hold the database
Connectivity.Current.ConnectivityChanged += (_, e) =>
{
    if (e.NetworkAccess == NetworkAccess.Internet)
        db.Resume();
};
```

In Blazor WebAssembly:

```csharp
builder.Services.AddKlyrooDB<AppDb>((services, options) =>
    options.Storage = new BrowserLiveStorage(services.GetRequiredService<IJSRuntime>(), "app"));
```

```razor
@* once, in the layout: resumes when the browser is online again or the page visible again *@
<KlyDbConnection Db="Db" />
```

The browser also needs a service worker to load the app itself without a network: `dotnet new blazorwasm --pwa` has one.

What you get:

- At startup, the views show the rows of the last run at once, then the ones of the server.
- A write is first stored, then sent. Without a network it waits, is retried after a growing delay or on `Resume`, and survives a restart. Stored writes leave one by one, in the order they were made.
- An error that is not a matter of connection is a refusal: the write is rolled back and the next one leaves. To keep an edit that somebody else's change made obsolete, see [Resolve a conflict](#resolve-a-conflict). `LiveDbOptions.ShouldRetry` decides, and [`IsTransient`](platforms.md#what-is-retried) is the default.

What the server must do: **accept the same write twice**. A connection can be cut after the server has stored a write and before the app knows. Make handlers idempotent (a `PUT` by id), or send the id of the transaction, which stays the same:

```csharp
request.Headers.Add("Idempotency-Key", m.Transaction.Id.ToString());
```

Use one storage per user, with the id of the user in the file name or the storage name, and when a user signs out:

```csharp
await db.ClearStorageAsync();
```

It drops the writes that still wait, so check `db.PendingTransactions` first and warn the user.

## Change the shape of a stored row

A new property with a default value needs nothing: the rows of the last release are read, and the property has its default. When the old JSON no longer fits, raise `SchemaVersion` and say how to make a row of today from an old one:

```csharp
// The row of the last release, kept to read it. Add it to AppJson with [JsonSerializable].
public sealed record PersonV0(int Id, string Name);

// in the options of the collection
PersistWith = AppJson.Default.Person,
SchemaVersion = 1,
MigrateRow = (version, json) =>
{
    var old = json.Deserialize(AppJson.Default.PersonV0)!;
    var names = old.Name.Split(' ', 2);
    return new(old.Id, names[0], names.ElementAtOrDefault(1) ?? "");
},
```

What was stored before you set `SchemaVersion` has the version 0. The writes that still wait are migrated too, so a change made offline with the last release is sent with the new shape. After several releases, `switch` on `version`: an app can come from any of them.

`SchemaMismatchPolicy`, a `StoredSchemaMismatchPolicy`, decides for what cannot be read, because `MigrateRow` is missing or throws, or because the user went back to an older release:

| Policy | Rows | Waiting writes |
| :--- | :--- | :--- |
| `Keep` (default) | Stay in the storage, and come from the server | Stay in the storage, not sent |
| `DiscardRows` | Deleted | Stay in the storage, not sent |
| `DiscardRowsAndWrites` | Deleted | Deleted: what the user did offline is lost |

In every case, `db.BackgroundError` says it. In a collection without a server, `DiscardRows` deletes the only copy.

## Encrypt what is stored

An `EncodedLiveStorage` passes the content of the rows and of the waiting writes through a codec of yours, before another storage writes it. This one encrypts:

```csharp
/// <summary>Encrypts with AES-GCM. A payload is a random nonce, the tag, then the encrypted JSON.</summary>
public sealed class AesGcmCodec(byte[] key) : ILiveStorageCodec
{
    private const int Nonce = 12;
    private const int Tag = 16;

    public ValueTask<byte[]> EncodeAsync(ReadOnlyMemory<byte> payload, string context, CancellationToken cancellationToken)
    {
        var stored = new byte[Nonce + Tag + payload.Length];
        var nonce = stored.AsSpan(0, Nonce);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, Tag);
        aes.Encrypt(nonce, payload.Span, stored.AsSpan(Nonce + Tag), stored.AsSpan(Nonce, Tag), Encoding.UTF8.GetBytes(context));
        return new(stored);
    }

    public ValueTask<byte[]> DecodeAsync(ReadOnlyMemory<byte> payload, string context, CancellationToken cancellationToken)
    {
        if (payload.Length < Nonce + Tag)
            throw new CryptographicException("The payload is too short.");
        var stored = payload.Span;
        var json = new byte[stored.Length - Nonce - Tag];
        using var aes = new AesGcm(key, Tag);
        aes.Decrypt(stored[..Nonce], stored[(Nonce + Tag)..], stored.Slice(Nonce, Tag), json, Encoding.UTF8.GetBytes(context));
        return new(json);
    }
}
```

```csharp
Storage = new EncodedLiveStorage(new SqliteLiveStorage(path), new AesGcmCodec(key)),
```

The library gives the place for the cipher, and leaves the key to you. Make 32 random bytes once with `RandomNumberGenerator.GetBytes(32)`, and keep them where the platform keeps secrets: `SecureStorage` in .NET MAUI, the credential store of the system on a desktop. A key in the code of the app protects nothing.

- **An app that is already installed** needs nothing more: what was stored in clear is read, then encrypted in its place. Once every device has passed by, set `AcceptsPlain = false`, so that a row added without the key is refused.
- **What stays in clear**: the names of the collections, the keys of the rows, and the kind and date of each write. If a key says too much, give its hash with `KeyText`.
- **A lost key** makes the rows unreadable. They come from the server again, but the writes that waited are lost to the user: [the policy](#change-the-shape-of-a-stored-row) decides what becomes of them. To change the key, let the codec try both.
- **SQLite** can keep the old text of a row in the free pages of the file, until it uses them again. If that matters when you start to encrypt, begin with a new file once `db.PendingTransactions` is empty.
- **In a browser**, `AesGcm` is not available. The methods of a codec are asynchronous so that yours can call the Web Crypto API. Know what it is worth there: a script that runs in the page can do what the page does.

A codec that compresses has the same shape. To do both, put one storage in the other, and compress first: `new EncodedLiveStorage(new EncodedLiveStorage(sqlite, encryption), compression)`.

## Bind a native .NET MAUI list

`Klyroo.DB.Core` is enough. A view gives an observable list that updates row by row, on the thread that asked for it:

```csharp
public sealed class TodosViewModel : IDisposable
{
    private readonly LiveView<Todo> _view;

    public TodosViewModel(AppDb db)
    {
        _view = (from t in db.Todos where !t.Done orderby t.Title select t).Observe();
        Todos = _view.ToObservableList();
    }

    public LiveObservableList<Todo> Todos { get; }

    public void Dispose()
    {
        Todos.Dispose();
        _view.Dispose();
    }
}
```

```xml
<CollectionView ItemsSource="{Binding Todos}" />
```

Create the view model on the main thread, as MAUI does for a page.

## Show a view in a Klyroo.Table list

`Rows` is another list after each change, and the same one in between, which is what `KlyDataList` expects of `Items`:

```razor
<KlyDataList TItem="Todo" Items="_open.Rows" Schema="_schema">
    ...
</KlyDataList>
```

The user searches, filters and sorts with Klyroo.Table, and the list follows the collection. Outside Blazor, run a `DataListRequest` of Klyroo.Query on a view with `schema.ExecuteInMemory(view.Rows, request)`.

## Write a source

A source feeds a collection for as long as a view observes it. This one follows a file of the device:

```csharp
public sealed class FileCollectionOptions<T, TKey> : CollectionOptions<T, TKey> where TKey : notnull
{
    public required string Path { get; init; }

    public required JsonTypeInfo<T[]> Json { get; init; }

    protected override CollectionSource<T, TKey> CreateSource() => new FileSource<T, TKey>(this);
}

public sealed class FileSource<T, TKey>(FileCollectionOptions<T, TKey> options) : CollectionSource<T, TKey> where TKey : notnull
{
    protected override async Task RunAsync(CollectionSync<T, TKey> sync, CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                SyncPoint point = sync.BeginSnapshot();   // before the read
                await using var file = File.OpenRead(options.Path);
                sync.Replace(await JsonSerializer.DeserializeAsync(file, options.Json, cancellationToken) ?? [], point);
            }
            catch (Exception error) when (error is IOException or JsonException)
            {
                sync.Fail(error);
            }
            await Task.Delay(TimeSpan.FromSeconds(1), sync.TimeProvider, cancellationToken);
        }
    }
}
```

`CollectionSync<T, TKey>` is where a source writes: `Replace` for a whole set, `Apply` for a `SyncBatch` of changes, `Fail` when the server cannot be reached. The `SyncPoint` says when the set was asked for, which tells the collection which local writes it already contains.

Override `RefreshAsync` when the source can load on demand: the collection awaits it after a write. Override `Resume` to connect again at once when the network is back.

## Write a storage

`ILiveStorage` keeps two things: the rows of each collection (`StoredRow`, a key, its JSON and its version) and the writes that wait (`StoredTransaction`, with one `StoredMutation` per row and its `MutationKind`). `LiveStorageJsonContext` serializes them without reflection. The database makes one call at a time, so a storage needs no lock of its own.

Read `SqliteLiveStorage` first: it is short, and shows the rules that matter. A transaction that is saved again keeps its place, a save returns when the data is safe, and every property of a record comes back as it was given.

## Test

The library has no static state, so a test makes a database, and no server is needed:

```csharp
[Fact]
public async Task Finishing_a_todo_removes_it_from_the_list()
{
    await using var db = new LiveDb();
    var todos = db.AddCollection(new CollectionOptions<Todo, Guid>("todos", t => t.Id));
    var todo = new Todo(Guid.NewGuid(), "a");
    todos.Insert(todo);
    using var open = todos.Where(t => !t.Done).Observe();

    todos.Update(todo.Id, t => t with { Done = true });

    Assert.Empty(open.Rows);
}
```

`new LiveDbOptions { TimeProvider = fake }` controls every delay, and one `MemoryLiveStorage` given to two databases, one after the other, plays a restart.
