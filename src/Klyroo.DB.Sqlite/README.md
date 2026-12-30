# Klyroo.DB.Sqlite

The SQLite storage of [Klyroo.DB](https://github.com/klyroo/klyroo-db), for .NET MAUI (native or Blazor Hybrid) and desktop apps. The rows of the last run are there at startup without a network, and the writes made offline wait on the device, across restarts, until the server accepts them.

## Install

```bash
dotnet add package Klyroo.DB.Sqlite --prerelease
```

## Use

```csharp
using System.Text.Json.Serialization;
using Klyroo.DB;
using Klyroo.DB.Sqlite;

var file = Path.Combine(Path.GetTempPath(), "todos.db");   // FileSystem.AppDataDirectory in .NET MAUI

await using var db = new LiveDb(new() { Storage = new SqliteLiveStorage(file) });
var todos = db.AddCollection(new CollectionOptions<Todo, Guid>("todos", t => t.Id) { PersistWith = AppJson.Default.Todo });
await todos.PreloadAsync();

Console.WriteLine($"{todos.Count} todos from the last runs");
todos.Insert(new(Guid.CreateVersion7(), "Buy milk"));

public sealed record Todo(Guid Id, string Title);

[JsonSerializable(typeof(Todo))]
public sealed partial class AppJson : JsonSerializerContext;
```

Each run prints one more. Use one file per user, and `db.ClearStorageAsync()` when a user signs out. The file is not encrypted.

[Work offline](https://github.com/klyroo/klyroo-db/blob/main/docs/guides.md#work-offline) has the whole setup, and what your API must accept.
