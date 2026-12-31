---
name: klyroo-db
description: Klyroo client database for .NET, Blazor and MAUI. Typed collections synced with an API, live LINQ queries, optimistic writes, transactions and an offline outbox.
---

# Klyroo.DB Skill

- Use `Klyroo.DB.Core` in native .NET MAUI, WPF and console apps, `Klyroo.DB` in Blazor (`AddKlyrooDB<AppDb>()`), and `Klyroo.DB.Sqlite` for an offline storage on a device.
- Declare collections in a class derived from `LiveDb`, with `AddCollection(new QueryCollectionOptions<Row, Key> { Name, Key, Fetch, OnInsert, OnUpdate, OnDelete })`. `Fetch` returns every row, and throws on a failure.
- Rows are immutable records. Change one with `db.Todos.Update(id, t => t with { Done = true })`; the lambda must be pure, because it can run again.
- Query with C# LINQ over the collections (`from t in db.Todos where !t.Done orderby t.Title select t`) and `Observe()`. Do not call `StateHasChanged` or fetch after a write.
- In a component, inherit `LiveComponentBase` and call `Observe(query)` in `OnInitialized`, or `Observe(ref _view, query)` when the query itself changes, its order for example. Never create a query in the markup of `KlyLive`: keep it in a field.
- A query does not see a captured variable change. For a search, a page or a component parameter, use `var filter = db.CreateParameter(new Filter(...))`, `query.Where(filter, (row, f) => ...)`, `.Skip(filter, f => ...)`, `.Take(filter, f => ...)`, and set `filter.Value`. Values that change together go in one record.
- For a number on the screen, observe `query.LiveCount()`, `LiveAny()`, `LiveSum(selector)` or `LiveFirst()` and read `.Value`, rather than the rows.
- When the API can say what changed since a cursor, deletions included, use `DeltaCollectionOptions` with `FetchChanges`. Otherwise `QueryCollectionOptions` with `Fetch`.
- Do not await writes to update the screen. Handle `db.TransactionFailed` once to tell the user about a refusal.
- For offline use, set `PersistWith` (source-generated `JsonTypeInfo`) on the collection and `LiveDbOptions.Storage`, and make the API idempotent with `m.Transaction.Id`.
- For rows that several people edit, set `VersionTag`, send `mutation.VersionTag` in `If-Match`, and set `OnConflict` (`AcceptServer`, `ForceLocal`, `Merge`, `DeferToUser`). Show `collection.Conflicts` and call `conflict.Resolve(...)`.
- When the shape of a stored row changes, raise `SchemaVersion` and set `MigrateRow`.
- To encrypt what is stored, wrap the storage: `new EncodedLiveStorage(storage, codec)`, with an `ILiveStorageCodec` written in the app.
- Register the database as scoped. A singleton is only right in an app with one user, such as .NET MAUI.
