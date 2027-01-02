# Changelog

All notable changes to this project are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to
[Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Fixed

- A refresh that fails, and a write whose rows cannot be loaded again, end after `LiveView.Error` holds the error. They could end just before it.

## [0.2.0-preview.1]

### Added

- Versions of stored rows: `CollectionOptions.SchemaVersion`, `MigrateRow` for the rows and the waiting writes of an earlier release of the app, and `SchemaMismatchPolicy` (`StoredSchemaMismatchPolicy`) for those that cannot be read. `StoredRow` and `StoredMutation` have a `Version`.
- Conflicts: `CollectionOptions.OnConflict` decides for a write that the server refused with 409, 412 or `MutationContext.Conflict` because somebody else changed the row. It receives a `LiveConflict<T, TKey>` with the three rows, and returns a `ConflictResolution<T>`: accept the server, force the local row, merge, or leave it to the user. In the last case the transaction is `TransactionState.Conflicted`, also after a restart, until `LiveConflict.Resolve`; `LiveCollection.Conflicts` lists them.
- `CollectionOptions.VersionTag` and `LiveMutation.VersionTag`, the version to send in `If-Match`. A write takes the version that the write before it led to.
- `LiveConflictException`, for a transaction with its own function.
- `EncodedLiveStorage` and `ILiveStorageCodec`, to encrypt or compress what any storage keeps. What is already stored in clear is read, then encoded in its place. The guide has an AES-GCM codec.
- `LiveParameter<T>`, from `LiveDb.CreateParameter`, for a value that queries follow: `Where`, `Skip` and `Take` have an overload that takes one. When it is set, the views go to the new rows in one step, and stay the same views.
- Live values: `LiveQuery<T>.LiveCount`, `LiveAny`, `LiveSum` and `LiveFirst` give a `LiveScalar<T>`, which `Observe` turns into a `LiveValue<T>`. `LiveComponentBase` and `LiveScope` observe them too.
- `LiveQuery<T>.Concat`, `Union` and `SelectMany`, the second `from` of a query over a list that the row holds.
- `DeltaCollectionOptions<T, TKey>`, a collection that asks its server for what changed since a cursor (`FetchChanges`, `SyncBatch.Cursor`). The cursor is kept in the storage with the rows, so an app that starts again asks only for what it missed.

### Changed

- A handler that calls `Confirm` after each row, then fails, is not given the confirmed rows again when the transaction is sent again.
- **Breaking:** `TransactionState` has a new value, `Conflicted`. A `switch` without a default case must handle it.
- `SqliteLiveStorage` writes the version 2 of its file. A file of 0.1.0-preview.4 is upgraded when it is opened, with its rows and its waiting writes. The IndexedDB storage needs no upgrade.
- **Breaking:** 0.1.0-preview.4 cannot open a SQLite file after this release has opened it.
- **Breaking:** an `ILiveStorage` of your own must store and give back `StoredRow.Version`. `StoredMutation.Version` is in the JSON of `LiveStorageJsonContext`.
- The stored rows of a collection that cannot be read are reported to `BackgroundError` in one error, with their number, instead of one error each.

### Fixed

- In a browser, a write that waited when the user left the page was not sent, nor shown, until the page was hidden and shown again. The browser can keep the page that was left for its Back button, and the new page took it for another open tab. With `KlyDbConnection` in the layout, the writes of a tab now move to another one as soon as the first is gone.
- After a restart, the refusal of a write before the rows were loaded also gave up the later writes of the same row.

## [0.1.0-preview.4]

The first release. It has the version of the other Klyroo packages.

### Added

- `Klyroo.DB.Core`: `LiveDb` and typed collections (`LiveCollection<T, TKey>`) filled by a request (`QueryCollectionOptions`), by an `IAsyncEnumerable` of changes (`StreamCollectionOptions`), by the app (`CollectionOptions`) or by a source of your own (`CollectionSource`).
- Live queries in the C# LINQ syntax (`Where`, `Select`, `Join`, `LeftJoin`, `GroupJoin`, `GroupBy`, `Distinct`, `OrderBy`, `ThenBy`, `Skip`, `Take`) that update the rows a change concerns. `QueryFuzzTests` compares every operator with LINQ to Objects after random changes.
- Optimistic `Insert`, `Update` and `Delete`, transactions over several rows and collections, a debouncer, rollback of refused writes with the later writes of the row computed again, and a change from the optimistic row to the server row in one step.
- An outbox for offline apps: rows and waiting writes in an `ILiveStorage`, sent in order with a stable id, retried after a growing delay, and restored at the next start.
- `Klyroo.DB`: `AddKlyrooDB`, `LiveComponentBase`, `LiveScope`, `KlyLive`, `KlyDbConnection`, and `BrowserLiveStorage` on IndexedDB, with waiting writes owned by one tab at a time.
- `Klyroo.DB.Sqlite`: `SqliteLiveStorage` for .NET MAUI and desktop apps.
- `LiveView<T>.ToObservableList()` for the native lists of .NET MAUI and WPF.
