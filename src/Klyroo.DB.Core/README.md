# Klyroo.DB.Core

The engine of [Klyroo.DB](https://github.com/klyroo/klyroo-db): client collections kept in sync with your API, live LINQ queries over them, optimistic writes and an offline outbox. It has no dependency and no UI, and is marked trimmable and AOT compatible. It is enough for a native .NET MAUI, WPF or console app; Blazor apps add `Klyroo.DB`.

## Install

```bash
dotnet add package Klyroo.DB.Core --prerelease
```

## Use

```csharp
using Klyroo.DB;

await using var db = new LiveDb();
var users = db.AddCollection(new CollectionOptions<User, int>("users", u => u.Id));
var todos = db.AddCollection(new CollectionOptions<Todo, int>("todos", t => t.Id));

users.InsertRange([new(1, "Ana"), new(2, "Bruno")]);
todos.InsertRange([new(1, "Buy milk", 1), new(2, "Call the bank", 2)]);

var query = from t in todos
            where !t.Done
            join u in users on t.UserId equals u.Id
            orderby u.Name descending
            select $"{t.Title} ({u.Name})";

using var open = query.Observe();
Console.WriteLine(string.Join(", ", open.Rows));

todos.Update(2, t => t with { Done = true });
users.Update(1, u => u with { Name = "Anna" });
Console.WriteLine(string.Join(", ", open.Rows));

public sealed record User(int Id, string Name);

public sealed record Todo(int Id, string Title, int UserId, bool Done = false);
```

It prints:

```text
Call the bank (Bruno), Buy milk (Ana)
Buy milk (Anna)
```

These collections live in the app. `QueryCollectionOptions` fills one from an API and sends its writes with your handlers, and `StreamCollectionOptions` follows a server push.

See the [repository README](https://github.com/klyroo/klyroo-db#readme) for the other packages, and the [documentation](https://github.com/klyroo/klyroo-db/tree/main/docs) for guides and concepts.
