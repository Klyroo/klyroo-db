using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Klyroo.DB;

namespace WasmTodoExample;

public sealed record Todo(Guid Id, string Title, bool Done, DateTimeOffset CreatedAt);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(Todo))]
[JsonSerializable(typeof(Todo[]))]
public sealed partial class AppJson : JsonSerializerContext;

/// <summary>The rows of the app, over a small REST API: GET todos, PUT and DELETE todos/{id}.</summary>
public sealed class AppDb : LiveDb
{
    public AppDb(LiveDbOptions options, HttpClient http) : base(options)
    {
        Todos = AddCollection(new QueryCollectionOptions<Todo, Guid>
        {
            Name = "todos",
            Key = t => t.Id,
            Fetch = async ct => await http.GetFromJsonAsync("api/todos", AppJson.Default.TodoArray, ct),
            OnInsert = Put,
            OnUpdate = Put,
            OnDelete = async (m, ct) =>
            {
                foreach (var id in m.Keys)
                    (await http.DeleteAsync($"api/todos/{id}", ct)).EnsureSuccessStatusCode();
            },
            // Kept on the device, with the writes that wait for the network.
            PersistWith = AppJson.Default.Todo,
        });

        async Task Put(MutationContext<Todo, Guid> m, CancellationToken ct)
        {
            // PUT is idempotent, so a write that is sent twice after a cut does no harm.
            foreach (var row in m.Rows)
                (await http.PutAsJsonAsync($"api/todos/{row.Id}", row, AppJson.Default.Todo, ct)).EnsureSuccessStatusCode();
        }
    }

    public LiveCollection<Todo, Guid> Todos { get; }
}
