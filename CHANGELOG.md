# Changelog

All notable changes to this project are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to
[Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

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
