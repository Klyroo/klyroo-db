using System.Text.Json;
using System.Text.Json.Serialization;

namespace Klyroo.DB.Tests;

/// <summary>The examples of docs/guides.md, compiled and run. Change both together.</summary>
public sealed partial class GuideTests
{
    // ---- Change the shape of a stored row ----

    public sealed record PersonV0(int Id, string Name);

    public sealed record Person(int Id, string FirstName, string LastName);

    [JsonSerializable(typeof(Person))]
    [JsonSerializable(typeof(PersonV0))]
    public sealed partial class AppJson : JsonSerializerContext;

    [Fact]
    public async Task Change_the_shape_of_a_stored_row()
    {
        var storage = new MemoryLiveStorage();
        await storage.SaveRowsAsync("people", [new("1", """{"Id":1,"Name":"Ana Lee"}"""), new("2", """{"Id":2,"Name":"Bo"}""")], [], Wait.Token);
        await using var db = new LiveDb(new() { Storage = storage });
        var people = db.AddCollection(new CollectionOptions<Person, int>("people", p => p.Id)
        {
            PersistWith = AppJson.Default.Person,
            SchemaVersion = 1,
            MigrateRow = (version, json) =>
            {
                var old = json.Deserialize(AppJson.Default.PersonV0)!;
                var names = old.Name.Split(' ', 2);
                return new(old.Id, names[0], names.ElementAtOrDefault(1) ?? "");
            },
        });
        await people.PreloadAsync(Wait.Token).Soon();
        Assert.Equal([new Person(1, "Ana", "Lee"), new Person(2, "Bo", "")], people.ToList());
    }
}
