# FAQ

## Troubleshooting

**"The update returned the row it received"**

The lambda of `Update` changed the row in place, or returned it as it was. Views share the rows, so return a copy: `t => t with { Done = true }`.

**Everything renders at each refresh**

Two answers of the server with the same content are not equal. Use a `record`; if it holds a list or an array, whose equality is by reference, set `Comparer` in the options of the collection.

**The view does not follow my search box**

A query reads the variables it captures when a row changes, not when the variable does. Put the text in a `LiveParameter`: see [Search and page](guides.md#search-and-page).

**`KlyLive` starts again at each render**

The query is created in the markup. Keep it in a field.

**"The collection is read-only for this write"**

A collection with a source needs `OnInsert`, `OnUpdate` or `OnDelete` for that kind of write, or a transaction with its own function.

**A `Fetch` that returns `Task<Todo[]>` does not compile**

`Task<T>` is not covariant. Write the lambda with `async` and `await`: `Fetch = async ct => await api.GetTodosAsync(ct)`.

**A row that I inserted disappears after a moment**

The server accepted it and does not return it: `Fetch` filters it out, or reads a replica that is late. Confirm the write with the answer of the server (`m.Confirm(...)`), or return the whole set.

**`BackgroundError` says that stored rows cannot be read**

The row changed shape since they were stored. Raise `SchemaVersion` and give `MigrateRow`: see [Change the shape of a stored row](guides.md#change-the-shape-of-a-stored-row).

**"The file was written by a more recent version of Klyroo.DB.Sqlite"**

An update of the package changed the file, then an older one opened it. An update keeps the rows and the waiting writes; there is no way back. Delete the file, or install the update again.

**`InvalidOperationException` from the storage during prerendering**

`BrowserLiveStorage` needs JavaScript. Set the storage in the WebAssembly project only.

**A row deleted on the server stays in a `DeltaCollectionOptions` collection**

The server did not say it: its answer needs the key in `Deletes`, or every row with `IsSnapshot`.

## Limitations

- A collection is loaded whole and kept in memory. [Load only what changed](guides.md#load-only-what-changed) after the first time, split it by part, or page on the server with Klyroo.Table.
- By default, the last write that the server accepts wins. A conflict is seen only if your API compares versions: see [Resolve a conflict](guides.md#resolve-a-conflict).
- There is no right or full outer join, no union, and no recursive query.
- The storages do not encrypt by themselves: see [Encrypt what is stored](guides.md#encrypt-what-is-stored).

## Questions

**Is it a replacement for EF Core?**

No. EF Core talks to a database from your server. Klyroo.DB keeps, in the client, the rows that your API returns. In Blazor Server, `Fetch` can call EF Core directly: `Fetch = async ct => await context.Todos.AsNoTracking().ToListAsync(ct)`, with a context of its own from an `IDbContextFactory`.

**And for Fluxor, or another state container?**

For the data of the server, yes. For the state of a page (an open panel, a selected tab), a field is simpler than any of them.

**Does it need the rest of Klyroo?**

No. `Klyroo.DB` depends on `Klyroo.DB.Core` and on Blazor, and on no other Klyroo library.
