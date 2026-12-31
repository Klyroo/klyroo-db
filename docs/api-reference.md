# Klyroo.DB API reference

> Generated from the compiled assemblies and their XML documentation. Do not edit by hand.

## Klyroo.DB.Core

Classes (30) · Records (4) · Structs (2) · Interfaces (3) · Enums (6)

### Classes

#### `CollectionOptions<T, TKey>`

`Klyroo.DB` · class

Describes a collection. This class on its own makes a local collection, whose rows live in the app: a selection, a draft, a preference. `QueryCollectionOptions` loads the rows from an API, `StreamCollectionOptions` receives them from a server push, and a class of your own can override `CollectionOptions.CreateSource` for anything else.

| Constructor | Description |
| :--- | :--- |
| `CollectionOptions<T, TKey>()` | Creates empty options. |
| `CollectionOptions<T, TKey>(string name, Func<T, TKey> key)` | Creates options with the two members every collection needs. |

| Property | Type | Description |
| :--- | :--- | :--- |
| `Comparer` (init) | `IEqualityComparer<T>?` | Tells whether two versions of a row are the same. The default is the equality of the type, which compares a record by value. Set it for a class without equality, or for a record that holds a list: otherwise every refresh renders every row again. |
| `IdleTimeout` (init) | `TimeSpan` | How long the synchronization goes on after the last view is disposed, so that going back to a page does not load again. The rows stay in memory after that, and are refreshed when a view observes them again. The default is five minutes. |
| `Key` (required init) | `Func<T, TKey>` | The key of a row. It must not change during the life of the row; create it on the client with `Guid.CreateVersion7` when you can. |
| `KeyText` (init) | `Func<TKey, string>?` | The text of a key in the storage, unique per key. The default is the invariant text of the key. |
| `MigrateRow` (init) | `Func<int, JsonElement, T>?` | Makes a row of today from one that an earlier version of the app stored: it receives the version and the JSON. It runs at startup, once per stored row and per row of a waiting write, and the result is stored with the current version. Throw when the row cannot be migrated: `CollectionOptions.SchemaMismatchPolicy` then decides. Keep it pure: it can run inside the lock of the database. |
| `Name` (required init) | `string` | The name of the collection, unique in its database. It also names the rows in the storage, so keep it stable between releases. |
| `OnConflict` (init) | `Func<LiveConflict<T, TKey>, CancellationToken, Task<ConflictResolution<T>>>?` | Decides what to do when the server refuses a write because somebody else changed the row: the handler threw `MutationContext.Conflict`, or an `HttpRequestException` with the status 409 or 412. The rows are loaded again first, unless the handler gave them. Without it, such an answer is a refusal like another: the write is rolled back, and `TransactionFailed` says it. |
| `OnDelete` (init) | `Func<MutationContext<T, TKey>, CancellationToken, Task>?` | Sends deleted rows to the server. See `MutationContext`. |
| `OnInsert` (init) | `Func<MutationContext<T, TKey>, CancellationToken, Task>?` | Sends inserted rows to the server. See `MutationContext`. |
| `OnUpdate` (init) | `Func<MutationContext<T, TKey>, CancellationToken, Task>?` | Sends updated rows to the server. See `MutationContext`. |
| `PersistWith` (init) | `JsonTypeInfo<T>?` | Keeps the rows, and the writes that wait for the server, in `LiveDbOptions.Storage`. Give the source-generated type information of the row: `AppJsonContext.Default.Todo`. Without a storage it does nothing. |
| `SchemaMismatchPolicy` (init) | `StoredSchemaMismatchPolicy` | What becomes of a stored row that cannot be read: it has another version and there is no `CollectionOptions.MigrateRow`, the migration throws, or the JSON is not the one of a row. The default is `StoredSchemaMismatchPolicy.Keep`. |
| `SchemaVersion` (init) | `int` | The version of the shape of the rows in the storage. Raise it when a release of the app changes the row in a way that the JSON of the last one cannot be read, and give `CollectionOptions.MigrateRow`. The default is 0, which is also the version of what was stored before you set it. |
| `VersionTag` (init) | `Func<T, string?>?` | The version of a row as the server gave it: an ETag, a `rowversion`, a number. A handler sends the one of `LiveMutation.VersionTag` in `If-Match`, so that the server can refuse a change made on an old row. With it, a write waits until the rows are loaded after the write of the same row before it, whose version it needs. |

#### `CollectionSource<T, TKey>`

`Klyroo.DB` · class

Feeds a collection with the rows of a server, a device or a file. Derive from it to connect a sync engine.

#### `CollectionSync<T, TKey>`

`Klyroo.DB` · class

What a `CollectionSource` writes to.

| Property | Type | Description |
| :--- | :--- | :--- |
| `TimeProvider` | `TimeProvider` | The clock of the database, for delays. |

| Method | Returns | Description |
| :--- | :--- | :--- |
| `Apply(SyncBatch<T, TKey> batch)` | `void` | Applies changes pushed by the server, in one step. |
| `BeginSnapshot()` | `SyncPoint` | Call it before you ask the server for a snapshot, and give the result to `CollectionSync.Replace`. |
| `Fail(Exception error)` | `void` | Reports that the server cannot be reached. The rows stay; the status becomes `LiveStatus.Error` only if nothing was loaded yet. |
| `MarkReady()` | `void` | Says that the first load is done. `CollectionSync.Replace` and `CollectionSync.Apply` do it too. |
| `Replace(IEnumerable<T> rows, SyncPoint point)` | `void` | Replaces the rows by a complete snapshot: a row that is missing from it is deleted. Local writes that reached the server before `point` are part of the snapshot and stop being optimistic in the same change; rows written after it are kept. |

#### `ConflictResolution<T>`

`Klyroo.DB` · class

A decision about a `LiveConflict`, which creates it.

| Property | Type | Description |
| :--- | :--- | :--- |
| `Kind` | `ConflictResolutionKind` | The decision. |
| `Row` | `T` | The row to send, for `ConflictResolutionKind.Merge`. The default value otherwise. |

#### `DeltaCollectionOptions<T, TKey>`

`Klyroo.DB` · class · inherits `CollectionOptions<T, TKey>`

A collection loaded once, then by its changes: each request says how far the last answer went, and receives what changed since. With a storage, that place is kept with the rows, so an app that starts again asks only for what it missed. The API must know the deleted rows; without that, use `QueryCollectionOptions`.

| Property | Type | Description |
| :--- | :--- | :--- |
| `FetchChanges` (required init) | `Func<string?, CancellationToken, Task<SyncBatch<T, TKey>?>>` | Loads what changed since a cursor, the `SyncBatch.Cursor` of the last answer. The first argument is `null` when there is none: return every row, as `QueryCollectionOptions.Fetch` does. When the cursor is too old for the server, return every row too, with `SyncBatch.IsSnapshot`. Throw when the request fails; `null` is also an error. |
| `RefetchInterval` (init) | `TimeSpan?` | Asks for the changes at this interval while a view observes the collection. The default is never. |
| `Retries` (init) | `int` | How many times a failed request is sent again, after one, two, then four seconds. The default is 3. |

#### `DependentTransactionException`

`Klyroo.DB` · class · inherits `Exception`

A write was given up because it changes a row whose insert was refused.

| Constructor | Description |
| :--- | :--- |
| `DependentTransactionException(Exception? innerException)` | A write was given up because it changes a row whose insert was refused. |

#### `EncodedLiveStorage`

`Klyroo.DB` · class

Passes the rows and the waiting writes of another storage through an `ILiveStorageCodec`: `new EncodedLiveStorage(new SqliteLiveStorage(path), codec)`.

| Constructor | Description |
| :--- | :--- |
| `EncodedLiveStorage(ILiveStorage storage, ILiveStorageCodec codec)` | Passes the rows and the waiting writes of another storage through an `ILiveStorageCodec`: `new EncodedLiveStorage(new SqliteLiveStorage(path), codec)`. |

| Property | Type | Description |
| :--- | :--- | :--- |
| `AcceptsPlain` (init) | `bool` | Whether rows and writes stored without a codec are read, then encoded in their place: what an app has on its devices when it starts to use one. The default is `true`. With `false` they cannot be read, so nobody can add a row to the storage without the key. |

| Method | Returns | Description |
| :--- | :--- | :--- |
| `ClearAsync(CancellationToken cancellationToken)` | `ValueTask` | Deletes everything. |
| `DisposeAsync()` | `ValueTask` | Closes the storage it writes to. |
| `LoadRowsAsync(string collection, CancellationToken cancellationToken)` | `ValueTask<IReadOnlyList<StoredRow>>` | Reads the rows of a collection. |
| `LoadTransactionsAsync(CancellationToken cancellationToken)` | `ValueTask<IReadOnlyList<StoredTransaction>>` | Reads the transactions that wait for the server. When several instances share the storage, each transaction goes to one of them only. |
| `RemoveTransactionAsync(Guid id, CancellationToken cancellationToken)` | `ValueTask` | Removes a transaction that the server accepted or refused. |
| `SaveRowsAsync(string collection, IReadOnlyList<StoredRow> upserts, IReadOnlyList<string> deletes, CancellationToken cancellationToken)` | `ValueTask` | Writes and deletes rows of a collection, all or none. |
| `SaveTransactionAsync(StoredTransaction transaction, CancellationToken cancellationToken)` | `ValueTask` | Adds a transaction, or replaces the one with the same id without changing its place. |

#### `LiveCollection<T, TKey>`

`Klyroo.DB` · class · inherits `LiveQuery<T>`

A typed set of rows with a key, kept in sync with a server or local to the app. It is also a query: use it in a `from` clause, or call `LiveQuery.Observe`. Writes show at once and are rolled back if the server refuses them. Every member can be called from any thread.

| Property | Type | Description |
| :--- | :--- | :--- |
| `Conflicts` | `IReadOnlyList<LiveConflict<T, TKey>>` | The writes that the server refused because somebody else changed the row, and that wait for the user, oldest first. `PendingTransactionsChanged` is raised when the list changes. |
| `Count` | `int` | The number of rows, optimistic changes included. |
| `Error` | `Exception?` | The error of the last load or refresh, or `null` when it succeeded. |
| `LastSyncedAt` | `DateTimeOffset?` | When the source last sent data, or `null`. |
| `Name` | `string` | The name of the collection, unique in its database. |
| `Status` | `LiveStatus` | Where the collection stands with its data. |
| `this[TKey key]` | `T` | The row with a key, optimistic changes included. |

| Method | Returns | Description |
| :--- | :--- | :--- |
| `ApplyFromServer(SyncBatch<T, TKey> batch)` | `void` | Writes rows that come from the server by another way than the source of the collection: the answer of a request, a push notification. No handler is called and nothing is sent. |
| `Contains(TKey key)` | `bool` | Whether a row exists, optimistic changes included. |
| `Delete(TKey key, LiveTransaction? transaction = null)` | `LiveTransaction` | Removes a row. It disappears at once. |
| `DeleteRange(IEnumerable<TKey> keys, LiveTransaction? transaction = null)` | `LiveTransaction` | Removes rows, in one transaction. |
| `Insert(T row, LiveTransaction? transaction = null)` | `LiveTransaction` | Adds a row. It is visible at once. |
| `InsertRange(IEnumerable<T> rows, LiveTransaction? transaction = null)` | `LiveTransaction` | Adds rows, in one transaction. |
| `IsPending(TKey key)` | `bool` | Whether the row has a change that the server has not accepted yet. |
| `PreloadAsync(CancellationToken cancellationToken = default)` | `Task` | Starts the synchronization and waits for the first load. |
| `RefreshAsync(CancellationToken cancellationToken = default)` | `Task` | Asks the source for the current rows and waits for them. |
| `TryGet(TKey key, out T row)` | `bool` | Finds a row by its key, optimistic changes included. |
| `Update(TKey key, Func<T, T> change, LiveTransaction? transaction = null)` | `LiveTransaction` | Changes a row: `todos.Update(id, t => t with { Done = true })`. The change is visible at once. The lambda returns a new row and leaves the one it receives alone, because views share it. |
| `UpdateRange(IEnumerable<TKey> keys, Func<T, T> change, LiveTransaction? transaction = null)` | `LiveTransaction` | Changes rows, in one transaction. |

#### `LiveConflict<T, TKey>`

`Klyroo.DB` · class

A write that the server refused because the row changed since the user read it. `CollectionOptions.OnConflict` receives it, and `LiveCollection.Conflicts` lists those that wait for the user. It does not change: a later version of the server makes another one.

| Property | Type | Description |
| :--- | :--- | :--- |
| `Base` | `T` | The row that the user changed. The default value for an insert. |
| `IsDeletedOnServer` | `bool` | Whether the server no longer has the row. |
| `Key` | `TKey` | The key of the row. |
| `Kind` | `MutationKind` | What the user did to the row. |
| `Local` | `T` | The row as the user wants it. The default value for a delete. |
| `Server` | `T` | The row as the server has it, or the last one known when it could not be loaded. The default value when the server has none. |
| `Transaction` | `LiveTransaction` | The transaction of the write. Its `LiveTransaction.Error` is the answer of the server, and `LiveTransaction.Attempts` says how many times it was sent. |

| Method | Returns | Description |
| :--- | :--- | :--- |
| `AcceptServer()` | `ConflictResolution<T>` | Gives the write up: the row becomes the one of the server. The other rows of the transaction are still sent; one with no other row is `TransactionState.RolledBack`. |
| `DeferToUser()` | `ConflictResolution<T>` | Keeps the write for later: the row stays as the user made it, the transaction is `TransactionState.Conflicted`, and the conflict is in `LiveCollection.Conflicts`, across restarts when the collection is stored. Later writes of the same row wait with it, and the others go on. |
| `ForceLocal()` | `ConflictResolution<T>` | Sends the write again as it is, on top of `LiveConflict.Server`: `LiveMutation.Original` and its `LiveMutation.VersionTag` are then those of the server. What the other person changed is lost. An update of a row that is deleted becomes an insert when the collection has `OnInsert`. If the API reads the version in the row itself, use `LiveConflict.Merge` with the one of the server. |
| `Merge(T row)` | `ConflictResolution<T>` | Sends another row, made from both: `c.Merge(c.Server! with { Title = c.Local!.Title })`. |
| `Resolve(ConflictResolution<T> resolution)` | `LiveTransaction` | Decides for a conflict that waits: `conflict.Resolve(conflict.ForceLocal())`. The write is sent when no other row of its transaction waits. |

#### `LiveConflictException`

`Klyroo.DB` · class · inherits `Exception`

The server refused a write because somebody else changed the row. A handler throws the one of `MutationContext.Conflict`; a transaction with its own function can throw one of its own. An `HttpRequestException` with the status 409 or 412 has the same meaning.

| Constructor | Description |
| :--- | :--- |
| `LiveConflictException(string? message = null, Exception? innerException = null)` | The server refused a write because somebody else changed the row. A handler throws the one of `MutationContext.Conflict`; a transaction with its own function can throw one of its own. An `HttpRequestException` with the status 409 or 412 has the same meaning. |

#### `LiveDb`

`Klyroo.DB` · class

The client database of an app: a set of collections that live queries can join and transactions can span. Derive from it to declare the collections, as with a `DbContext`. Create one per user: in Blazor Server, one per circuit, never a singleton.

| Constructor | Description |
| :--- | :--- |
| `LiveDb(LiveDbOptions? options = null)` | Creates a database. |

| Property | Type | Description |
| :--- | :--- | :--- |
| `Collections` | `IReadOnlyDictionary<string, ILiveCollection>` | The collections, by name. |
| `PendingTransactions` | `IReadOnlyList<LiveTransaction>` | The transactions the server has not accepted yet, in the order they were committed. Use it to show "3 changes waiting". |

| Event | Type | Description |
| :--- | :--- | :--- |
| `BackgroundError` | `EventHandler<Exception>?` | Raised for an error that no caller can receive: the storage, the lambda of a query, an event handler. Log it. |
| `PendingTransactionsChanged` | `EventHandler?` | Raised when `LiveDb.PendingTransactions` changes, when one of them will be sent again, and when a conflict starts to wait for the user or ends. |
| `TransactionFailed` | `EventHandler<LiveTransaction>?` | Raised when a transaction fails, after its changes were rolled back. Show it to the user: the change they made has just disappeared. |

| Method | Returns | Description |
| :--- | :--- | :--- |
| `AddCollection<T, TKey>(CollectionOptions<T, TKey> options)` | `LiveCollection<T, TKey>` | Adds a collection. It loads nothing until a view observes it. |
| `BeginTransaction(Func<LiveTransaction, CancellationToken, Task>? persist = null)` | `LiveTransaction` | Starts a transaction. Pass it to `Insert`, `Update` and `Delete`: the changes are visible at once, and nothing is sent before `LiveTransaction.CommitAsync`. Dispose it, so that a transaction left without a commit is rolled back. |
| `ClearStorageAsync()` | `Task` | Rolls back the waiting transactions, empties the storage and stops using it. Call it when the user signs out, then dispose the database: the rows still in memory belong to that user. |
| `CreateParameter<T>(T value)` | `LiveParameter<T>` | Creates a value that queries follow: a search, a page. See `LiveParameter`. |
| `Debounce(TimeSpan quietPeriod, Func<LiveTransaction, CancellationToken, Task>? persist = null)` | `LiveDebouncer` | Creates a debouncer: writes that follow each other closely, as the user types or drags, are visible at once and sent as one transaction. |
| `Dispose()` | `void` | Like `LiveDb.DisposeAsync`, without waiting for the end. |
| `DisposeAsync()` | `ValueTask` | Stops the collections and the views. The writes already sent are awaited, so that closing a page or a circuit does not lose them; the durable ones that wait stay in the storage. A handler of an event must not block on it, because it waits for the events to end. |
| `GetOrAddCollection<T, TKey>(string name, Func<string, CollectionOptions<T, TKey>> create)` | `LiveCollection<T, TKey>` | Gives the collection of a name, and creates it the first time. Use it for data that is loaded by part, with the part in the name: the messages of one conversation, the tasks of one project. |
| `Resume()` | `void` | Says that the connection may be back: waiting transactions are sent now, and the observed collections are loaded again. In a browser, it also takes the writes that a closed tab left. Call it when the network returns and when the app comes back to the foreground. |

#### `LiveDbOptions`

`Klyroo.DB` · class

The settings of a `LiveDb`.

| Property | Type | Description |
| :--- | :--- | :--- |
| `MaxRetryDelay` (get, set) | `TimeSpan` | The longest delay between two attempts. The first is one second, and it doubles each time. The default is five minutes. |
| `ShouldRetry` (get, set) | `Func<Exception, int, bool>` | Tells whether a durable transaction that failed must be sent again, from its error and the number of attempts so far. The others wait behind it, so say no to an error that will not go away. The default is `LiveDbOptions.IsTransient`. A transaction that is not durable is never sent again. |
| `Storage` (get, set) | `ILiveStorage?` | Where the collections that set `CollectionOptions.PersistWith` keep their rows and their waiting writes. The default is nowhere. The database disposes it. |
| `TimeProvider` (get, set) | `TimeProvider` | The clock used for delays and dates. Replace it in tests. |

| Method | Returns | Description |
| :--- | :--- | :--- |
| `static IsTransient(Exception error, int attempts)` | `bool` | The default of `LiveDbOptions.ShouldRetry`. No answer at all (no network, a timeout) is retried for ever. An answer that asks to come back later (408, 429, 500, 502, 503, 504) is retried ten times. Anything else is a refusal. |

#### `LiveDebouncer`

`Klyroo.DB` · class

Groups writes that follow each other closely into one transaction: each one is visible at once, and the server receives the net result when the user pauses. Create one per field or per page with `LiveDb.Debounce`.

| Method | Returns | Description |
| :--- | :--- | :--- |
| `Dispose()` | `void` | Sends what is waiting, then stops. |
| `FlushAsync()` | `Task` | Sends now what is waiting. |
| `Run(Action<LiveTransaction> write)` | `LiveTransaction` | Writes, and starts the quiet period again: `typing.Run(tx => notes.Update(id, n => n with { Text = text }, tx))`. |

#### `LiveGroup<TKey, T>`

`Klyroo.DB` · class

The rows of a query that share a key, as `group … by … into g` gives them. It is an immutable list, so every LINQ aggregate works on it: `g.Count`, `g.Sum(o => o.Total)`, `g.Max(o => o.Date)`. When a row changes, only the groups it leaves or joins are computed again.

| Property | Type | Description |
| :--- | :--- | :--- |
| `Count` | `int` | The number of rows. A group always has at least one. |
| `Key` | `TKey` | Gets the key of the `IGrouping`. |
| `this[int index]` | `T` | The row at a position, in the order of the query. |

| Method | Returns | Description |
| :--- | :--- | :--- |
| `GetEnumerator()` | `IEnumerator<T>` | Returns an enumerator that iterates through the collection. |

#### `LiveMutation`

`Klyroo.DB` · class

The net change of one row in a transaction. Several writes of the same row are merged: an insert then an update is one insert, an insert then a delete is nothing.

| Property | Type | Description |
| :--- | :--- | :--- |
| `Collection` | `string` | The name of the collection. |
| `KeyObject` | `object` | The key of the row, boxed. The typed one is on `LiveMutation`. |
| `Kind` | `MutationKind` | What the mutation does. |

#### `LiveMutation<T, TKey>`

`Klyroo.DB` · class · inherits `LiveMutation`

The net change of one row in a transaction.

| Property | Type | Description |
| :--- | :--- | :--- |
| `Key` | `TKey` | The key of the row. |
| `KeyObject` | `object` | The key of the row, boxed. The typed one is on `LiveMutation`. |
| `Modified` | `T` | The row after the transaction. The default value for a delete. |
| `Original` | `T` | The row before the transaction. The default value for an insert. |
| `VersionTag` | `string?` | The version of the row that was changed, from `CollectionOptions.VersionTag`: send it in `If-Match`. `null` for an insert, and without that option. |

#### `LiveObservableList<T>`

`Klyroo.DB` · class · inherits `ReadOnlyObservableCollection<T>`

The rows of a `LiveView` as an observable list, to bind to a `CollectionView` of .NET MAUI or an `ItemsControl` of WPF. Rows are inserted, moved, replaced and removed one by one, so the control keeps its scroll position and its animations; a change of most of the list is one reset.

| Method | Returns | Description |
| :--- | :--- | :--- |
| `Dispose()` | `void` | Stops the updates. The list keeps its last content. |

#### `LiveParameter<T>`

`Klyroo.DB` · class

A value that queries follow: the text of a search box, a page, a selected project. Create it with `LiveDb.CreateParameter`, give it to `LiveQuery.Where`, `Skip` or `Take`, and set `LiveParameter.Value`: the views that use it go from the old rows to the new ones in one step, and stay the same views.

| Property | Type | Description |
| :--- | :--- | :--- |
| `Db` | `LiveDb` | The database whose queries can use it. |
| `Value` (get, set) | `T` | The value. When it is set to a different one, the views are up to date before the setter returns. It can be set from any thread, and not from the lambda of a query. |

#### `LiveQuery<T>`

`Klyroo.DB` · class

A query over the collections of a `LiveDb`, written with the LINQ operators or with the C# query syntax. A query is a description: it holds no rows and costs nothing until `LiveQuery.Observe` turns it into a `LiveView`. It can be kept in a field, shared, and used as the source of another query.

| Property | Type | Description |
| :--- | :--- | :--- |
| `Db` | `LiveDb` | The database the query reads. |

| Method | Returns | Description |
| :--- | :--- | :--- |
| `Concat(LiveQuery<T> second)` | `LiveQuery<T>` | Puts the rows of another query after those of this one. A row that is in both comes twice. |
| `Distinct()` | `LiveQuery<T>` | Keeps one row of each set of equal rows, the first in the order of the query. |
| `GroupBy<TKey>(Func<T, TKey> keySelector)` | `LiveQuery<LiveGroup<TKey, T>>` | Groups the rows that have the same key. |
| `GroupBy<TKey, TElement>(Func<T, TKey> keySelector, Func<T, TElement> elementSelector)` | `LiveQuery<LiveGroup<TKey, TElement>>` | Groups a value of the rows that have the same key. |
| `GroupJoin<TInner, TKey, TResult>(LiveQuery<TInner> inner, Func<T, TKey> outerKeySelector, Func<TInner, TKey> innerKeySelector, Func<T, IReadOnlyList<TInner>, TResult> resultSelector)` | `LiveQuery<TResult>` | Gives each row the list of the rows of another query that have the same key: a customer with its orders. This is `join … into` in the query syntax. |
| `Join<TInner, TKey, TResult>(LiveQuery<TInner> inner, Func<T, TKey> outerKeySelector, Func<TInner, TKey> innerKeySelector, Func<T, TInner, TResult> resultSelector)` | `LiveQuery<TResult>` | Pairs each row with every row of another query that has the same key. A null key matches nothing. |
| `LeftJoin<TInner, TKey, TResult>(LiveQuery<TInner> inner, Func<T, TKey> outerKeySelector, Func<TInner, TKey> innerKeySelector, Func<T, TInner, TResult> resultSelector)` | `LiveQuery<TResult>` | Like `LiveQuery.Join`, and keeps the rows that match nothing: the result selector then receives the default value. |
| `LiveAny()` | `LiveScalar<bool>` | Whether there is a row, as a live value. Unlike `LiveQuery.LiveCount`, it does not change with each row. |
| `LiveCount()` | `LiveScalar<int>` | The number of rows, as a live value. |
| `LiveFirst()` | `LiveScalar<T>` | The first row in the order of the query, as a live value: `orders.OrderByDescending(o => o.Date).LiveFirst()` is the last order. |
| `LiveSum<TValue>(Func<T, TValue> selector)` | `LiveScalar<TValue>` | The sum of a value of the rows, as a live value. |
| `Observe()` | `LiveView<T>` | Starts the query. The view holds the current rows at once and follows every change until it is disposed. |
| `OrderBy<TValue>(Func<T, TValue> keySelector, IComparer<TValue>? comparer = null)` | `OrderedLiveQuery<T>` | Sorts the rows by a value, smallest first. It replaces an earlier order; add a second criterion with `ThenBy`. |
| `OrderByDescending<TValue>(Func<T, TValue> keySelector, IComparer<TValue>? comparer = null)` | `OrderedLiveQuery<T>` | Sorts the rows by a value, largest first. It replaces an earlier order; add a second criterion with `ThenBy`. |
| `Select<TResult>(Func<T, TResult> selector)` | `LiveQuery<TResult>` | Turns each row into another value. A change that gives an equal value goes no further, so a narrow record avoids useless renders. |
| `SelectMany<TResult>(Func<T, IEnumerable<TResult>> selector)` | `LiveQuery<TResult>` | Gives one row per element of a list that each row holds: `posts.SelectMany(p => p.Tags)`. |
| `SelectMany<TElement, TResult>(Func<T, IEnumerable<TElement>> collectionSelector, Func<T, TElement, TResult> resultSelector)` | `LiveQuery<TResult>` | Pairs each row with the elements of a list that it holds: `from p in posts from tag in p.Tags select …`. To pair the rows of two collections, use `Join`. |
| `Skip(int count)` | `LiveQuery<T>` | Leaves out the first rows. |
| `Skip<TValue>(LiveParameter<TValue> parameter, Func<TValue, int> count)` | `LiveQuery<T>` | Leaves out the first rows, as many as a value that changes says: `Skip(page, p => p * 20)`. |
| `Take(int count)` | `LiveQuery<T>` | Keeps the first rows. When one of them goes away, the next row takes the free place. |
| `Take<TValue>(LiveParameter<TValue> parameter, Func<TValue, int> count)` | `LiveQuery<T>` | Keeps the first rows, as many as a value that changes says: `Take(shown, n => n)` for a "show more" button. |
| `ToList()` | `IReadOnlyList<T>` | Runs the query once on the rows that are loaded now, without following them and without starting a synchronization. |
| `Union(LiveQuery<T> second)` | `LiveQuery<T>` | Like `LiveQuery.Concat`, and keeps one row of each set of equal rows. |
| `Where(Func<T, bool> predicate)` | `LiveQuery<T>` | Keeps the rows that match a condition. After `GroupBy`, it is the `having` of SQL. |
| `Where<TValue>(LiveParameter<TValue> parameter, Func<T, TValue, bool> predicate)` | `LiveQuery<T>` | Keeps the rows that match a condition on a value that changes: `Where(search, (t, text) => t.Title.Contains(text))`. When the parameter changes, the condition runs again on the rows of this query, and the view goes to the new result in one step. |

#### `LiveScalar<T>`

`Klyroo.DB` · class

One value computed from a query: a count, a sum, the first row. It is a description, like `LiveQuery`, until `LiveScalar.Observe` turns it into a `LiveValue`.

| Method | Returns | Description |
| :--- | :--- | :--- |
| `Observe()` | `LiveValue<T>` | Starts to follow the value. It is right at once for the rows that are loaded, and changes with them until it is disposed. |

#### `LiveStorageJsonContext`

`Klyroo.DB` · class · inherits `JsonSerializerContext`

The JSON of the records of a storage, without reflection.

| Property | Type | Description |
| :--- | :--- | :--- |
| `Boolean` | `JsonTypeInfo<bool>` | Defines the source generated JSON serialization contract metadata for a given type. |
| `DateTimeOffset` | `JsonTypeInfo<DateTimeOffset>` | Defines the source generated JSON serialization contract metadata for a given type. |
| `static Default` | `LiveStorageJsonContext` | The default `JsonSerializerContext` associated with a default `JsonSerializerOptions` instance. |
| `Guid` | `JsonTypeInfo<Guid>` | Defines the source generated JSON serialization contract metadata for a given type. |
| `Int32` | `JsonTypeInfo<int>` | Defines the source generated JSON serialization contract metadata for a given type. |
| `IReadOnlyListStoredMutation` | `JsonTypeInfo<IReadOnlyList<StoredMutation>>` | Defines the source generated JSON serialization contract metadata for a given type. |
| `MutationKind` | `JsonTypeInfo<MutationKind>` | Defines the source generated JSON serialization contract metadata for a given type. |
| `StoredMutation` | `JsonTypeInfo<StoredMutation>` | Defines the source generated JSON serialization contract metadata for a given type. |
| `StoredRow` | `JsonTypeInfo<StoredRow>` | Defines the source generated JSON serialization contract metadata for a given type. |
| `StoredRowArray` | `JsonTypeInfo<StoredRow[]>` | Defines the source generated JSON serialization contract metadata for a given type. |
| `StoredTransaction` | `JsonTypeInfo<StoredTransaction>` | Defines the source generated JSON serialization contract metadata for a given type. |
| `StoredTransactionArray` | `JsonTypeInfo<StoredTransaction[]>` | Defines the source generated JSON serialization contract metadata for a given type. |
| `String` | `JsonTypeInfo<string>` | Defines the source generated JSON serialization contract metadata for a given type. |

#### `LiveTransaction`

`Klyroo.DB` · class

A set of writes that succeed or fail together. `Insert`, `Update` and `Delete` return one each; `LiveDb.BeginTransaction` starts one that covers several rows and collections.

| Property | Type | Description |
| :--- | :--- | :--- |
| `Attempts` | `int` | How many times it was sent. |
| `CreatedAt` | `DateTimeOffset` | When the transaction was created. |
| `Error` | `Exception?` | Why the transaction failed or is in conflict, or the last error of one that will be sent again. |
| `Id` | `Guid` | Identifies the transaction, and stays the same when it is sent again: use it as an idempotency key. |
| `IsDurable` | `bool` | Whether the transaction survives a restart of the app until the server accepts it. |
| `Mutations` | `IReadOnlyList<LiveMutation>` | The net change of each row, in the order of the first write of each. |
| `Persisted` | `Task` | Completes when the server accepted the transaction and its rows are in the collections. It fails with the error of the handler, and is canceled by `LiveTransaction.Rollback`. While the transaction is `TransactionState.Conflicted`, it waits for the user. An app need not await it: `TransactionFailed` reports every failure. |
| `State` | `TransactionState` | Where the transaction stands. |
| `Stored` | `Task` | Completes when a durable transaction is written in the storage: from then on it survives a restart. At once when it is not durable. |

| Method | Returns | Description |
| :--- | :--- | :--- |
| `CommitAsync()` | `Task` | Sends the transaction to the server. |
| `Dispose()` | `void` | Rolls the transaction back if it was not committed. |
| `Rollback()` | `bool` | Undoes the changes, before the commit or while the transaction waits for the server. A request already sent is canceled, but the server may have received it: the collections are then loaded again. |

#### `LiveValue<T>`

`Klyroo.DB` · class

A value kept up to date. A change of a row costs what the change costs: the other rows are not read again.

| Property | Type | Description |
| :--- | :--- | :--- |
| `Error` | `Exception?` | The error of the first collection that has one, or of a lambda of the query. With `LiveStatus.Ready`, the rows are those of the last load that succeeded. |
| `Status` | `LiveStatus` | `LiveStatus.Ready` when every collection of the query was loaded, `LiveStatus.Error` when one could not be, and `LiveStatus.Loading` otherwise. |
| `Value` | `T` | The value now. While `LiveValue.Status` is `LiveStatus.Loading`, it is the one of the rows that are there: 0 for a count, usually. |

| Event | Type | Description |
| :--- | :--- | :--- |
| `Changed` | `EventHandler?` | Raised after the value, the status or the error changed, and not when a change of the rows gives an equal value. It is raised as `Changed` is. |

| Method | Returns | Description |
| :--- | :--- | :--- |
| `Dispose()` | `void` | Stops following the rows. `LiveValue.Value` stays as it is. |
| `WhenReadyAsync(CancellationToken cancellationToken = default)` | `Task` | Waits until every collection of the query was loaded once. |

#### `LiveView<T>`

`Klyroo.DB` · class

The rows of a query, kept up to date. A change of a collection updates the rows it concerns and does not run the query again, so the cost follows the size of the change and not the size of the data.

| Property | Type | Description |
| :--- | :--- | :--- |
| `Count` | `int` | The number of rows. |
| `Error` | `Exception?` | The error of the first collection that has one, or of a lambda of the query. With `LiveStatus.Ready`, the rows are those of the last load that succeeded. |
| `Rows` | `ReadOnlyCollection<T>` | The rows now, in the order of the query. The list never changes: a change gives another list, so a component can compare references and a loop is safe on any thread. |
| `Status` | `LiveStatus` | `LiveStatus.Ready` when every collection of the query was loaded, `LiveStatus.Error` when one could not be, and `LiveStatus.Loading` otherwise. |

| Event | Type | Description |
| :--- | :--- | :--- |
| `Changed` | `EventHandler<LiveViewChangedEventArgs<T>>?` | Raised after the rows, the status or the error changed, outside the lock, on the thread that made the change. Events come one at a time and in order. Read `LiveView.Rows` for the current state: it can already be more recent than the event. |

| Method | Returns | Description |
| :--- | :--- | :--- |
| `Dispose()` | `void` | Stops the view. `LiveView.Rows` keeps its last content. |
| `ToObservableList(SynchronizationContext? context = null)` | `LiveObservableList<T>` | Gives a list for the native controls of .NET MAUI and WPF: it raises a collection event per row, on the thread of the interface. Call it on that thread. |
| `WhenReadyAsync(CancellationToken cancellationToken = default)` | `Task` | Waits until every collection of the query was loaded once. |

#### `LiveViewChangedEventArgs<T>`

`Klyroo.DB` · class · inherits `EventArgs`

The argument of `Changed`.

| Property | Type | Description |
| :--- | :--- | :--- |
| `Changes` | `IReadOnlyList<RowChange<T>>` | The rows that changed, each once. Empty when only the status or the error of the view changed. |

#### `MemoryLiveStorage`

`Klyroo.DB` · class

A storage in memory, for tests: give the same instance to two databases, one after the other, to simulate a restart of the app.

| Property | Type | Description |
| :--- | :--- | :--- |
| `Transactions` | `IReadOnlyList<StoredTransaction>` | The transactions that wait for the server. |

| Method | Returns | Description |
| :--- | :--- | :--- |
| `ClearAsync(CancellationToken cancellationToken)` | `ValueTask` | Deletes everything. |
| `DisposeAsync()` | `ValueTask` | Keeps the content, so that another database can read it. |
| `LoadRowsAsync(string collection, CancellationToken cancellationToken)` | `ValueTask<IReadOnlyList<StoredRow>>` | Reads the rows of a collection. |
| `LoadTransactionsAsync(CancellationToken cancellationToken)` | `ValueTask<IReadOnlyList<StoredTransaction>>` | Reads the transactions that wait for the server. When several instances share the storage, each transaction goes to one of them only. |
| `RemoveTransactionAsync(Guid id, CancellationToken cancellationToken)` | `ValueTask` | Removes a transaction that the server accepted or refused. |
| `SaveRowsAsync(string collection, IReadOnlyList<StoredRow> upserts, IReadOnlyList<string> deletes, CancellationToken cancellationToken)` | `ValueTask` | Writes and deletes rows of a collection, all or none. |
| `SaveTransactionAsync(StoredTransaction transaction, CancellationToken cancellationToken)` | `ValueTask` | Adds a transaction, or replaces the one with the same id without changing its place. |

#### `MutationContext<T, TKey>`

`Klyroo.DB` · class

What a handler receives: the mutations of one kind that a transaction made in the collection.

| Property | Type | Description |
| :--- | :--- | :--- |
| `Keys` | `IEnumerable<TKey>` | The keys of the rows. |
| `Mutations` | `IReadOnlyList<LiveMutation<T, TKey>>` | The mutations. There is always at least one, and several after `InsertRange` or in a transaction. |
| `Rows` | `IEnumerable<T>` | The rows after the change, or before it for a delete. |
| `Transaction` | `LiveTransaction` | The transaction. Send its `LiveTransaction.Id` as an idempotency key: a durable write can be sent twice. |

| Method | Returns | Description |
| :--- | :--- | :--- |
| `Confirm()` | `void` | Says that the server stored exactly what was sent, so the rows need not be loaded again. |
| `Confirm(params IEnumerable<T> rows)` | `void` | Gives the rows as the server stored them, with the values it computed, so they need not be loaded again. For an insert, they replace the inserted rows, even under another key. In a handler that makes one request per row, call it after each: if a later one fails and the transaction is sent again, the rows already confirmed are not. |
| `Conflict(params IEnumerable<T> rows)` | `LiveConflictException` | Says that the server refused the write because somebody else changed the row. Throw the result: `throw m.Conflict(await answer.Content.ReadFromJsonAsync<Todo>(ct))`. |

#### `OrderedLiveQuery<T>`

`Klyroo.DB` · class · inherits `LiveQuery<T>`

A sorted query, which `OrderedLiveQuery.ThenBy` sorts further.

| Method | Returns | Description |
| :--- | :--- | :--- |
| `ThenBy<TValue>(Func<T, TValue> keySelector, IComparer<TValue>? comparer = null)` | `OrderedLiveQuery<T>` | Sorts the rows that are equal so far by another value, smallest first. |
| `ThenByDescending<TValue>(Func<T, TValue> keySelector, IComparer<TValue>? comparer = null)` | `OrderedLiveQuery<T>` | Sorts the rows that are equal so far by another value, largest first. |

#### `QueryCollectionOptions<T, TKey>`

`Klyroo.DB` · class · inherits `CollectionOptions<T, TKey>`

A collection loaded by a request: the usual REST, gRPC or EF Core case. The request returns every row of the collection, and runs again after a write, on `ILiveCollection.RefreshAsync`, at an interval, and when the connection comes back.

| Property | Type | Description |
| :--- | :--- | :--- |
| `Fetch` (required init) | `Func<CancellationToken, Task<IEnumerable<T>?>>` | Loads the rows: `async ct => await http.GetFromJsonAsync<Todo[]>("todos", ct)`. The result is the whole collection, so a row that is missing from it is deleted. Throw when the request fails; `null` is also an error. |
| `RefetchInterval` (init) | `TimeSpan?` | Loads again at this interval while a view observes the collection. The default is never. |
| `Retries` (init) | `int` | How many times a failed request is sent again, after one, two, then four seconds. The default is 3. |

#### `StreamCollectionOptions<T, TKey>`

`Klyroo.DB` · class · inherits `CollectionOptions<T, TKey>`

A collection pushed by a server over one long connection: SignalR streaming, server-sent events, gRPC streaming, a WebSocket. Anything that gives an `IAsyncEnumerable` fits. When the stream ends or fails, it is opened again after a growing delay.

| Property | Type | Description |
| :--- | :--- | :--- |
| `Connect` (required init) | `Func<CancellationToken, IAsyncEnumerable<SyncBatch<T, TKey>>>` | Opens the stream: `ct => hub.StreamAsync<SyncBatch<Todo, Guid>>("Todos", ct)`. Send a snapshot first on every connection, even an empty one, then every change, those of this client included. |
| `MaxReconnectDelay` (init) | `TimeSpan` | The longest delay before the stream is opened again. The default is 30 seconds. |

### Records

#### `StoredMutation`

`Klyroo.DB` · record

The change of one row in a storage.

| Constructor | Description |
| :--- | :--- |
| `StoredMutation(string Collection, MutationKind Kind, string? Original, string? Modified)` | The change of one row in a storage. |

| Property | Type | Description |
| :--- | :--- | :--- |
| `Collection` (init) | `string` | The name of the collection. |
| `IsConflicted` (init) | `bool` | Whether the server refused the change because somebody else changed the row, and the user has not decided yet. |
| `Kind` (init) | `MutationKind` | What it does. |
| `Modified` (init) | `string?` | The row after, as JSON. |
| `Original` (init) | `string?` | The row before, as JSON. |
| `Server` (init) | `string?` | With `StoredMutation.IsConflicted`, the row of the server, as JSON. `null` when the server has none. |
| `Version` (init) | `int` | The `CollectionOptions.SchemaVersion` of the collection when the change was written. See `StoredRow.Version`. |

#### `StoredRow`

`Klyroo.DB` · record

A row in a storage.

| Constructor | Description |
| :--- | :--- |
| `StoredRow(string Key, string Json)` | A row in a storage. |

| Property | Type | Description |
| :--- | :--- | :--- |
| `Json` (init) | `string` | The row. |
| `Key` (init) | `string` | The text of its key. |
| `Version` (init) | `int` | The `CollectionOptions.SchemaVersion` of the collection when the row was written. A storage gives it back as it was; a row without one is at version 0. |

#### `StoredTransaction`

`Klyroo.DB` · record

A transaction in a storage.

| Constructor | Description |
| :--- | :--- |
| `StoredTransaction(Guid Id, DateTimeOffset CreatedAt, IReadOnlyList<StoredMutation> Mutations)` | A transaction in a storage. |

| Property | Type | Description |
| :--- | :--- | :--- |
| `CreatedAt` (init) | `DateTimeOffset` | When it was created. |
| `Id` (init) | `Guid` | Its id. |
| `Mutations` (init) | `IReadOnlyList<StoredMutation>` | Its changes. |

#### `SyncBatch<T, TKey>`

`Klyroo.DB` · record

Changes sent by a server. It is a plain record, so it can be the message of a SignalR stream, of server-sent events or of a queue.

| Property | Type | Description |
| :--- | :--- | :--- |
| `Cursor` (init) | `string?` | How far the changes go, in the words of the server: `DeltaCollectionOptions` gives it back with the next request. Without one, the next request asks for every row. The other collections do not use it. |
| `Deletes` (init) | `IReadOnlyList<TKey>` | The keys of the rows that were deleted. |
| `IsSnapshot` (init) | `bool` | Whether `SyncBatch.Upserts` holds every row, so that the others are deleted. The first message of a connection should be a snapshot. |
| `Upserts` (init) | `IReadOnlyList<T>` | The rows that were added or changed, complete. |

### Structs

#### `RowChange<T>`

`Klyroo.DB` · struct

The change of one row of a view.

| Constructor | Description |
| :--- | :--- |
| `RowChange<T>(RowChangeKind Kind, object Key, T Previous, T Current)` | The change of one row of a view. |

| Property | Type | Description |
| :--- | :--- | :--- |
| `Current` (init) | `T` | The row now. The default value when it was removed. |
| `Key` (init) | `object` | The identity of the row in the view: the key of the collection, or an object with a value equality for a join or a group. |
| `Kind` (init) | `RowChangeKind` | What happened. |
| `Previous` (init) | `T` | The row before. The default value when it was added. |

#### `SyncPoint`

`Klyroo.DB` · struct

A point in time of a database, taken before a snapshot is requested. It tells which local writes the snapshot already contains.

### Interfaces

#### `ILiveCollection`

`Klyroo.DB` · interface

What every collection offers, whatever its row type.

| Property | Type | Description |
| :--- | :--- | :--- |
| `Count` | `int` | The number of rows, optimistic changes included. |
| `Error` | `Exception?` | The error of the last load or refresh, or `null` when it succeeded. |
| `LastSyncedAt` | `DateTimeOffset?` | When the source last sent data, or `null`. |
| `Name` | `string` | The name of the collection, unique in its database. |
| `Status` | `LiveStatus` | Where the collection stands with its data. |

| Method | Returns | Description |
| :--- | :--- | :--- |
| `PreloadAsync(CancellationToken cancellationToken = default)` | `Task` | Starts the synchronization and waits for the first load. |
| `RefreshAsync(CancellationToken cancellationToken = default)` | `Task` | Asks the source for the current rows and waits for them. |

#### `ILiveStorage`

`Klyroo.DB` · interface

Keeps rows and waiting transactions on the device. `Klyroo.DB.Sqlite` has one for MAUI and desktop apps, `Klyroo.DB` one for the browser. The database calls it from one operation at a time.

| Method | Returns | Description |
| :--- | :--- | :--- |
| `ClearAsync(CancellationToken cancellationToken)` | `ValueTask` | Deletes everything. |
| `LoadRowsAsync(string collection, CancellationToken cancellationToken)` | `ValueTask<IReadOnlyList<StoredRow>>` | Reads the rows of a collection. |
| `LoadTransactionsAsync(CancellationToken cancellationToken)` | `ValueTask<IReadOnlyList<StoredTransaction>>` | Reads the transactions that wait for the server. When several instances share the storage, each transaction goes to one of them only. |
| `RemoveTransactionAsync(Guid id, CancellationToken cancellationToken)` | `ValueTask` | Removes a transaction that the server accepted or refused. |
| `SaveRowsAsync(string collection, IReadOnlyList<StoredRow> upserts, IReadOnlyList<string> deletes, CancellationToken cancellationToken)` | `ValueTask` | Writes and deletes rows of a collection, all or none. |
| `SaveTransactionAsync(StoredTransaction transaction, CancellationToken cancellationToken)` | `ValueTask` | Adds a transaction, or replaces the one with the same id without changing its place. |

#### `ILiveStorageCodec`

`Klyroo.DB` · interface

Changes what a storage keeps of each row, to encrypt or to compress it. Give it to an `EncodedLiveStorage`. The library has no codec of its own, because where the key of an app is kept depends on its platform: the guide "Encrypt what is stored" has one to copy.

| Method | Returns | Description |
| :--- | :--- | :--- |
| `DecodeAsync(ReadOnlyMemory<byte> payload, string context, CancellationToken cancellationToken)` | `ValueTask<byte[]>` | Gives back what `ILiveStorageCodec.EncodeAsync` received. When it throws, because the key is another one for example, the row or the write is one that cannot be read: `CollectionOptions.SchemaMismatchPolicy` decides. |
| `EncodeAsync(ReadOnlyMemory<byte> payload, string context, CancellationToken cancellationToken)` | `ValueTask<byte[]>` | Encodes a payload before it is stored. When it throws, nothing is stored and `BackgroundError` says why. |

### Enums

#### `ConflictResolutionKind`

`Klyroo.DB` · enum

What becomes of a write that the server refused because somebody else changed the row.

| Value | Description |
| :--- | :--- |
| `AcceptServer` | The write is given up, and the row of the server stays. |
| `ForceLocal` | The write is sent again as it is, on top of the row of the server. |
| `Merge` | Another row is sent, made from both. |
| `DeferToUser` | The write waits, until `LiveConflict.Resolve` is called. |

#### `LiveStatus`

`Klyroo.DB` · enum

Where a collection, or a view of several collections, stands with its data.

| Value | Description |
| :--- | :--- |
| `Idle` | Nothing has asked for the data yet: a collection starts with its first view or with `ILiveCollection.PreloadAsync`. |
| `Loading` | The first load is running. |
| `Ready` | The data was loaded at least once. It stays `Ready` when a later refresh fails: `ILiveCollection.Error` then says why. |
| `Error` | The first load failed and there is nothing to show. |

#### `MutationKind`

`Klyroo.DB` · enum

What a mutation does to a row.

| Value | Description |
| :--- | :--- |
| `Insert` | Adds a row. |
| `Update` | Changes a row. |
| `Delete` | Removes a row. |

#### `RowChangeKind`

`Klyroo.DB` · enum

What happened to a row of a view.

| Value | Description |
| :--- | :--- |
| `Added` | The row entered the view: it was inserted, or it now matches the query. |
| `Updated` | The row changed, or moved to another place. |
| `Removed` | The row left the view. |

#### `StoredSchemaMismatchPolicy`

`Klyroo.DB` · enum

What becomes of what is in the storage and that the app can no longer read. In every case `BackgroundError` says it.

| Value | Description |
| :--- | :--- |
| `Keep` | It stays in the storage, out of the way: a version of the app that can read it may come back. The rows come from the server again, and a waiting write is not sent. |
| `DiscardRows` | The rows are deleted from the storage. Waiting writes are kept there, as with `StoredSchemaMismatchPolicy.Keep`: they are the only copy of what the user did. |
| `DiscardRowsAndWrites` | The rows are deleted from the storage, and the waiting writes with them. What the user did offline is lost. |

#### `TransactionState`

`Klyroo.DB` · enum

Where a transaction stands.

| Value | Description |
| :--- | :--- |
| `Open` | It accepts writes, which are visible in this app only. |
| `Pending` | It was committed, and waits for the server. |
| `Completed` | The server accepted it. |
| `Failed` | The server refused it, and its changes were rolled back. See `LiveTransaction.Error`. |
| `RolledBack` | The app rolled it back, or gave all of it up in a conflict. |
| `Conflicted` | The server refused it because somebody else changed a row, and the user has not decided yet: see `LiveCollection.Conflicts`. Its changes stay visible, and nothing is sent. |

## Klyroo.DB

Components (3) · Static classes and extensions (1) · Classes (2)

### Components

#### `KlyDbConnection`

`Klyroo.DB` · component · inherits `ComponentBase`

Calls `LiveDb.Resume` when the browser is online again, when the user comes back to the page and when a tab that had waiting writes is gone, so that these writes leave at once and the rows are fresh. Put it once in the layout, in an interactive render mode. It shows nothing.

| Parameter | Type | Description |
| :--- | :--- | :--- |
| `Db` | `LiveDb` | The database. |
| `RefreshOnFocus` | `bool` | Whether to load again when the page becomes visible. The default is true. |

| Method | Returns | Description |
| :--- | :--- | :--- |
| `OnResume()` | `void` | Called by the script. |

#### `KlyLive<T>`

`Klyroo.DB` · component · inherits `LiveComponentBase`

Shows the rows of a live query. When they change, only this component renders, not the page around it.

| Parameter | Type | Description |
| :--- | :--- | :--- |
| `ChildContent` | `RenderFragment<IReadOnlyList<T>>?` | The content, from the rows. |
| `Empty` | `RenderFragment?` | Shown when there is no row. By default, the content with an empty list. |
| `Failed` | `RenderFragment<Exception>?` | Shown when the first load failed. Rows that were loaded before an error stay on screen. |
| `Loading` | `RenderFragment?` | Shown during the first load. |
| `Query` | `LiveQuery<T>` | The query. Another instance starts another view, so keep the query in a field: written in the markup, it would be a new one at each render of the page. |

Also accepts the parameters of `LiveComponentBase`.

#### `LiveComponentBase`

`Klyroo.DB` · component · inherits `ComponentBase`

The base of a component that shows live queries: it renders when their rows change, and stops them when it is removed. Call `LiveComponentBase.Observe` in `OnInitialized`.

### Static classes and extensions

#### `KlyrooDbServiceCollectionExtensions`

`Klyroo.DB` · service

Registers a `LiveDb` in the dependency injection container.

| Method | Returns | Description |
| :--- | :--- | :--- |
| `static AddKlyrooDB<TDb>(IServiceCollection services, Action<IServiceProvider, LiveDbOptions>? configure = null, ServiceLifetime lifetime = Scoped)` | `IServiceCollection` | Registers a database, unless it already is. Its constructor receives a `LiveDbOptions` and any service. Errors that no caller can receive, and failed transactions, are written to the log. |

### Classes

#### `BrowserLiveStorage`

`Klyroo.DB` · class

Keeps the rows and the waiting writes of a `LiveDb` in the IndexedDB of the browser. For Blazor WebAssembly, and for a .NET MAUI Blazor Hybrid app that does not use `Klyroo.DB.Sqlite`. Several tabs can share it: a waiting write is sent by the tab that made it, or by the next one to open or to resume when that tab is gone.

| Constructor | Description |
| :--- | :--- |
| `BrowserLiveStorage(IJSRuntime js, string name)` | Keeps the rows and the waiting writes of a `LiveDb` in the IndexedDB of the browser. For Blazor WebAssembly, and for a .NET MAUI Blazor Hybrid app that does not use `Klyroo.DB.Sqlite`. Several tabs can share it: a waiting write is sent by the tab that made it, or by the next one to open or to resume when that tab is gone. |

| Method | Returns | Description |
| :--- | :--- | :--- |
| `ClearAsync(CancellationToken cancellationToken)` | `ValueTask` | Deletes everything. |
| `DisposeAsync()` | `ValueTask` | Closes the storage. |
| `LoadRowsAsync(string collection, CancellationToken cancellationToken)` | `ValueTask<IReadOnlyList<StoredRow>>` | Reads the rows of a collection. |
| `LoadTransactionsAsync(CancellationToken cancellationToken)` | `ValueTask<IReadOnlyList<StoredTransaction>>` | Reads the transactions that wait for the server. When several instances share the storage, each transaction goes to one of them only. |
| `RemoveTransactionAsync(Guid id, CancellationToken cancellationToken)` | `ValueTask` | Removes a transaction that the server accepted or refused. |
| `SaveRowsAsync(string collection, IReadOnlyList<StoredRow> upserts, IReadOnlyList<string> deletes, CancellationToken cancellationToken)` | `ValueTask` | Writes and deletes rows of a collection, all or none. |
| `SaveTransactionAsync(StoredTransaction transaction, CancellationToken cancellationToken)` | `ValueTask` | Adds a transaction, or replaces the one with the same id without changing its place. |

#### `LiveScope`

`Klyroo.DB` · class

The views of a component: it renders the component when one of them changes, and disposes them together. `LiveComponentBase` has one; create one yourself in a component that already has another base class: `new LiveScope(() => InvokeAsync(StateHasChanged))`.

| Constructor | Description |
| :--- | :--- |
| `LiveScope(Func<Task> render)` | The views of a component: it renders the component when one of them changes, and disposes them together. `LiveComponentBase` has one; create one yourself in a component that already has another base class: `new LiveScope(() => InvokeAsync(StateHasChanged))`. |

| Method | Returns | Description |
| :--- | :--- | :--- |
| `Dispose()` | `void` | Disposes the views. |
| `Observe<T>(LiveQuery<T> query)` | `LiveView<T>` | Observes a query until the scope is disposed. |
| `Observe<T>(LiveScalar<T> scalar)` | `LiveValue<T>` | Observes a count, a sum or another value until the scope is disposed. |
| `Observe<T>(ref LiveView<T>? view, LiveQuery<T> query)` | `void` | Observes another query in place of a view, when the query itself changes: another order, another join. For a value that changes, a search or a page, a `LiveParameter` keeps the view. The old view is disposed. |

## Klyroo.DB.Sqlite

Classes (1)

### Classes

#### `SqliteLiveStorage`

`Klyroo.DB.Sqlite` · class

Keeps the rows and the waiting writes of a `LiveDb` in a SQLite file. Use one file per user, and one database at a time per file.

| Constructor | Description |
| :--- | :--- |
| `SqliteLiveStorage(string path)` | Creates a storage. The file is created on first use, with its folder. |

| Property | Type | Description |
| :--- | :--- | :--- |
| `Path` | `string` | The path of the file. |

| Method | Returns | Description |
| :--- | :--- | :--- |
| `ClearAsync(CancellationToken cancellationToken)` | `ValueTask` | Deletes everything. |
| `DisposeAsync()` | `ValueTask` | Closes the file. |
| `LoadRowsAsync(string collection, CancellationToken cancellationToken)` | `ValueTask<IReadOnlyList<StoredRow>>` | Reads the rows of a collection. |
| `LoadTransactionsAsync(CancellationToken cancellationToken)` | `ValueTask<IReadOnlyList<StoredTransaction>>` | Reads the transactions that wait for the server. When several instances share the storage, each transaction goes to one of them only. |
| `RemoveTransactionAsync(Guid id, CancellationToken cancellationToken)` | `ValueTask` | Removes a transaction that the server accepted or refused. |
| `SaveRowsAsync(string collection, IReadOnlyList<StoredRow> upserts, IReadOnlyList<string> deletes, CancellationToken cancellationToken)` | `ValueTask` | Writes and deletes rows of a collection, all or none. |
| `SaveTransactionAsync(StoredTransaction transaction, CancellationToken cancellationToken)` | `ValueTask` | Adds a transaction, or replaces the one with the same id without changing its place. |
