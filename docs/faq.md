# FAQ

## Troubleshooting

**"The update returned the row it received"**

The lambda of `Update` changed the row in place, or returned it as it was. Views share the rows, so return a copy: `t => t with { Done = true }`.

**Everything renders at each refresh**

Two answers of the server with the same content are not equal. Use a `record`; if it holds a list or an array, whose equality is by reference, set `Comparer` in the options of the collection.

**The view does not follow my search box**

A query reads the variables it captures when a row changes, not when the variable does. Observe another query: see [Change a query when a value changes](guides.md#change-a-query-when-a-value-changes).

**`KlyLive` starts again at each render**

The query is created in the markup. Keep it in a field.

**"The collection is read-only for this write"**

A collection with a source needs `OnInsert`, `OnUpdate` or `OnDelete` for that kind of write, or a transaction with its own function.

**A `Fetch` that returns `Task<Todo[]>` does not compile**

`Task<T>` is not covariant. Write the lambda with `async` and `await`: `Fetch = async ct => await api.GetTodosAsync(ct)`.

**A row that I inserted disappears after a moment**

The server accepted it and does not return it: `Fetch` filters it out, or reads a replica that is late. Confirm the write with the answer of the server (`m.Confirm(...)`), or return the whole set.

**`InvalidOperationException` from the storage during prerendering**

`BrowserLiveStorage` needs JavaScript. Set the storage in the WebAssembly project only.

## Limitations

- A collection is loaded whole and kept in memory. Split it by part, or page on the server with Klyroo.Table.
- There is no conflict resolution: the last write that the server accepts wins. Check a version in your API and throw on 409 to refuse a stale one.
- There is no right or full outer join, no union, and no recursive query.
- Stored rows have no schema version. A new property needs a default value; a row that cannot be read is reported to `BackgroundError`, and left in the storage.
- The storages do not encrypt.

## Questions

**Is it a replacement for EF Core?**

No. EF Core talks to a database from your server. Klyroo.DB keeps, in the client, the rows that your API returns. In Blazor Server, `Fetch` can call EF Core directly: `Fetch = async ct => await context.Todos.AsNoTracking().ToListAsync(ct)`, with a context of its own from an `IDbContextFactory`.

**And for Fluxor, or another state container?**

For the data of the server, yes. For the state of a page (an open panel, a selected tab), a field is simpler than any of them.

**Does it need the rest of Klyroo?**

No. `Klyroo.DB` depends on `Klyroo.DB.Core` and on Blazor, and on no other Klyroo library.
