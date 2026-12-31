# Concepts

This page explains how Klyroo.DB works and why it is made this way. For steps, see [Getting started](getting-started.md) and [Guides](guides.md).

## The pieces

```text
   server                                 LiveDb                                      screens

   Fetch / Connect  --> source --> LiveCollection<T, TKey>  --> LiveQuery<T> --Observe--> LiveView<T>
                                     server rows                 (a description)           Rows, Changed
   OnInsert, ...    <-- handler <--  + optimistic writes
                                     = visible rows  --------------- each change --------->
                            ^
                            |  LiveTransaction: Open, Pending, then Completed or Failed
                            |
                        ILiveStorage: rows and waiting writes on the device
```

- A **collection** holds the rows the server gave, and, apart, the writes the server has not confirmed. What the app sees is the second applied on the first.
- A **query** describes a result and holds nothing. A **view** is a query that runs.
- A **transaction** is one or several writes, with a state and a result. A single `Insert` makes one too.
- The **database** ties them: one lock, one clock, so that a change that touches two collections is one step for every view.

## How a query follows a change

A view is a chain of operators, and each one keeps the state it needs: a join keeps both sides indexed by their key, a group keeps its rows, an `orderby` keeps a sorted list. When rows change, the collection sends *what changed* down the chain, and each operator turns the change of its input into the change of its output. This is the idea of incremental view maintenance.

So the cost follows the change, not the data. Changing one todo looks up its user by key, finds its place by binary search, and moves it. Three operators cost more than that: a group computes the aggregates of the groups that changed over all of *their* rows, `Skip` and `Take` compare their window, and a `LiveSum` of numbers that are not integers adds the values it kept again, because a `double` that is subtracted does not give the same total.

Three choices follow from .NET:

- **Lambdas, not expression trees.** C# translates `from ... where ... select` to calls of methods named `Where` and `Select`, on any type that has them. `LiveQuery<T>` has them, with delegates as parameters. A query is therefore ordinary compiled code: any method can be called in it, nothing is interpreted, and it runs under NativeAOT. The price is that the library cannot read a predicate, so it cannot turn a `where` into a request; see [the next section](#compared-with-tanstack-db).
- **One evaluation per change and per view.** A transaction that changes both sides of a join gives one result. No view ever shows the new order with the old customer.
- **A parameter is an input like a collection.** A lambda that captures a variable is opaque: nothing says that the variable changed. A `LiveParameter` says it. The `where` that uses it keeps the rows it refused, chooses again among them, and sends the difference: the operators after it do the work of a small change, and the screen sees one step.
- **An operator remembers what it sent.** A lambda that captures a variable can answer differently the second time. The operator compares with what it sent, not with what the lambda would say now, so the view stays coherent.

Rows without an `orderby` come in the order the collection received them. A row keeps its place when it is updated, when the server confirms it, and when its delete is rolled back.

## The life of a write

```text
Insert/Update/Delete      visible in every view, before the method returns
      |
      v
   stored                 only with a storage: from here the write survives a restart
      |
      v
   sent                   after the earlier writes of the same row
      |
      +-- refused ------> undone, TransactionFailed, and the later writes of the row computed again without it
      |
      +-- in conflict --> merged, forced or given up by OnConflict, or kept until the user decides
      |
      v
   accepted
      |
      v
   settled                the server rows replace the optimistic ones, in one step
```

**Settling is the delicate moment.** If the optimistic row goes away before the server row arrives, the old value flashes. If it goes after, an increment can count twice. And a slow answer to a request sent *before* the write must not undo it. The database numbers every event with its own clock. A snapshot carries the time at which it was *requested*: it settles the writes that were accepted before, in the same step, and it leaves alone what was confirmed after. A handler has nothing to do for this, and cannot forget it.

If the rows cannot be loaded after an accepted write, the optimistic row becomes the known state of the server. A write that succeeded is never shown as undone.

**Writes of the same row are sent in order**; the others are sent at the same time. With a storage, all are sent in order, because one can need the row that another inserted.

**A refusal does not take the others with it.** You rename a task, then mark it done, and the name is refused. The second write was computed on the refused name: it is computed again, on the row without it, then sent. This is why the lambda of `Update` can run twice and must be pure. Only a write whose row was never created is given up, with a `DependentTransactionException`.

**A conflict is not a refusal.** The server says that somebody else changed the row, so the edit of the user is still right, on another row. With `OnConflict`, the app receives the row the user started from, theirs, and the one of the server. A decision puts the write on top of the server row, and the later writes are computed again on the result. The write that is sent carries the version of a row the app has seen: a new change on the server is a new conflict, never a silent loss. There is one exception, by design: a delete made after an edit of the same row takes the version the edit led to.

**Two open transactions on the same row** are layered in the order of their last write. The one on top shows its whole row, not only the fields it changed.

## Changes since a cursor

A snapshot repairs everything: a row that was wrong is right after the next one. Changes do not, because the server says each one once. So the cursor of a `DeltaCollectionOptions` moves only when nothing can have been missed:

- **In the storage**, it is saved with the rows of the same answer, all or none. If a row could not be saved or read, if the rows have another `SchemaVersion`, or if two tabs wrote them in turn, the cursor is not trusted, and the next request asks for every row.
- **In memory**, an answer that crosses a write is the difficult case: the server can have read its rows before the write or after it. The row that was written stays, and the cursor stays or goes back, so that the server says it again.

Asking for the same change twice costs a few bytes. That is always the choice here, against a row that would stay wrong.

## Threads

A browser has one thread; a Blazor Server circuit and a MAUI app have many. All the state of a database is behind one lock, which is held for a change and its propagation and never during a request, a storage access or an event. Views give immutable lists, so a render can enumerate `Rows` while another thread writes.

Events are raised outside the lock, one at a time and in order, on the thread that made the change. `LiveComponentBase`, `KlyLive` and `LiveObservableList` go back to the thread of the interface. A handler of your own does it with `InvokeAsync` or `Dispatcher.Dispatch`.

## One database per user

A `LiveDb` holds what one user may see. `AddKlyrooDB` registers it as scoped, which is one per circuit on a server and one per app in WebAssembly. A singleton is right in a MAUI app, which has one user, and a leak of data between users on a server.

## Compared with TanStack DB

[TanStack DB](https://tanstack.com/db/latest) defined this model for JavaScript: collections, live queries, optimistic mutations. Klyroo.DB keeps the model and changes what .NET does better, or needs otherwise:

| | TanStack DB | Klyroo.DB |
| :--- | :--- | :--- |
| Query language | A builder with its own operators (`eq`, `gt`, `coalesce`...) | C# LINQ, any .NET expression |
| Change of a row | A draft that is mutated | `row => row with { ... }` |
| Grouping writes | An ambient transaction in `mutate(() => ...)` | A transaction passed as a parameter, which also works across `await` |
| After a write | The handler must refetch or write back, or the row reverts | Automatic; `Confirm` is an optimization |
| Failure of an earlier write | Later snapshots of the row stay as they were | Later writes are computed again without it |
| A row changed by somebody else | Left to the handler | `OnConflict`, with a merge or a choice of the user that survives a restart |
| Offline writes | A separate package with named functions | The same handlers, with a storage set |
| A search or a page that changes | The query is created again | A `LiveParameter`, and the same view |
| Threads | One | Any |
| Load only what a query needs | On demand, from the predicates of the query | Not available: one collection per part, with `GetOrAddCollection` |
| Sync engines | Electric, PowerSync, Convex and others | `IAsyncEnumerable`, or a `CollectionSource` to write |

The last two lines are real gaps. Reading predicates would need expression trees, which cost the simplicity of the queries and their speed under NativeAOT; Klyroo.Query already sends filters to a server for the case that needs it most, a large list.
