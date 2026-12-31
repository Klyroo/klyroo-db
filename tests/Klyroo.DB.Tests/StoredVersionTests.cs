using System.Text.Json;
using System.Text.Json.Serialization;
using Klyroo.DB.Sqlite;
using Microsoft.Data.Sqlite;

namespace Klyroo.DB.Tests;

/// <summary>A contact as a first release of an app stored it, and as the next one knows it.</summary>
public sealed record ContactV0(int Id, string Name);

public sealed record Contact(int Id, string First, string Last);

[JsonSerializable(typeof(ContactV0))]
[JsonSerializable(typeof(Contact))]
internal sealed partial class ContactJson : JsonSerializerContext;

public sealed class StoredVersionTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("klyroo-db-").FullName;
    private readonly MemoryLiveStorage _memory = new();
    private readonly List<Exception> _errors = [];

    private string File => Path.Combine(_folder, "app.db");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private LiveDb Open(ILiveStorage storage)
    {
        var db = new LiveDb(new() { Storage = storage });
        db.BackgroundError += (_, e) => _errors.Add(e);
        return db;
    }

    /// <summary>The file that Klyroo.DB.Sqlite 0.1.0-preview.4 writes: its tables, its user_version, and the JSON of its records, without a version.</summary>
    private void WriteFileOfPreview4()
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = File, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS Rows (Seq INTEGER PRIMARY KEY, Collection TEXT NOT NULL, Key TEXT NOT NULL, Json TEXT NOT NULL, UNIQUE (Collection, Key));
            CREATE TABLE IF NOT EXISTS Transactions (Seq INTEGER PRIMARY KEY AUTOINCREMENT, Id TEXT NOT NULL UNIQUE, Json TEXT NOT NULL);
            PRAGMA user_version = 1;
            INSERT INTO Rows (Collection, Key, Json) VALUES ('contacts', '2', '{"Id":2,"Name":"Bo Diaz"}'), ('contacts', '1', '{"Id":1,"Name":"Ana Lee"}');
            INSERT INTO Transactions (Id, Json) VALUES
                ('019b0000-0000-7000-8000-000000000001', '{"id":"019b0000-0000-7000-8000-000000000001","createdAt":"2026-12-31T10:00:00+00:00","mutations":[{"collection":"contacts","kind":"Update","original":"{\u0022Id\u0022:1,\u0022Name\u0022:\u0022Ana Lee\u0022}","modified":"{\u0022Id\u0022:1,\u0022Name\u0022:\u0022Ana Kim\u0022}"}]}'),
                ('019b0000-0000-7000-8000-000000000002', '{"id":"019b0000-0000-7000-8000-000000000002","createdAt":"2026-12-31T10:01:00+00:00","mutations":[{"collection":"contacts","kind":"Insert","original":null,"modified":"{\u0022Id\u0022:3,\u0022Name\u0022:\u0022Cy Roe\u0022}"}]}');
            """;
        command.ExecuteNonQuery();
    }

    private static Contact Split(int version, JsonElement json)
    {
        Assert.Equal(0, version);
        var old = json.Deserialize(ContactJson.Default.ContactV0)!;
        return old.Name.Split(' ') is [var first, var last] ? new(old.Id, first, last) : throw new FormatException($"No last name: {old.Name}");
    }

    private static QueryCollectionOptions<Contact, int> Contacts(
        List<string> log, Func<bool> online, Func<int, JsonElement, Contact>? migrate, StoredSchemaMismatchPolicy policy = default, int version = 1)
    {
        return new()
        {
            Name = "contacts",
            Key = c => c.Id,
            PersistWith = ContactJson.Default.Contact,
            SchemaVersion = version,
            MigrateRow = migrate,
            SchemaMismatchPolicy = policy,
            Retries = 0,
            Fetch = _ => online() ? Task.FromResult<IEnumerable<Contact>?>([]) : throw new HttpRequestException("offline"),
            OnInsert = Send,
            OnUpdate = Send,
        };

        Task Send(MutationContext<Contact, int> m, CancellationToken cancellationToken)
        {
            if (!online())
                throw new HttpRequestException("offline");
            log.AddRange(m.Mutations.Select(x => $"{x.Kind} {x.Original?.Last} > {x.Modified?.Last}"));
            m.Confirm();
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task A_file_of_the_last_release_opens_with_its_rows_and_its_waiting_writes()
    {
        WriteFileOfPreview4();
        await using (var storage = new SqliteLiveStorage(File))
        {
            // Without a change of the rows: what a collection that sets no version reads.
            Assert.Equal([new StoredRow("2", """{"Id":2,"Name":"Bo Diaz"}"""), new StoredRow("1", """{"Id":1,"Name":"Ana Lee"}""")],
                await storage.LoadRowsAsync("contacts", Wait.Token));
            Assert.Equal(2, (await storage.LoadTransactionsAsync(Wait.Token)).Count);
        }

        var log = new List<string>();
        var online = false;
        await using (var db = Open(new SqliteLiveStorage(File)))
        {
            var contacts = db.AddCollection(Contacts(log, () => online, Split));
            using var view = contacts.OrderBy(c => c.Id).Observe();
            await view.WhenReadyAsync(Wait.Token).Soon();
            Assert.Equal([new Contact(1, "Ana", "Kim"), new Contact(2, "Bo", "Diaz"), new Contact(3, "Cy", "Roe")], view.Rows);
            Assert.Equal(["019b0000-0000-7000-8000-000000000001", "019b0000-0000-7000-8000-000000000002"], db.PendingTransactions.Select(t => t.Id.ToString()));
            await contacts.Update(2, c => c with { Last = "Dean" }).Stored.Soon();
        }
        await using (var storage = new SqliteLiveStorage(File))
        {
            Assert.Equal([new StoredRow("2", """{"Id":2,"First":"Bo","Last":"Diaz"}""") { Version = 1 }, new StoredRow("1", """{"Id":1,"First":"Ana","Last":"Lee"}""") { Version = 1 }],
                await storage.LoadRowsAsync("contacts", Wait.Token));
            Assert.Equal([0, 0, 1], (await storage.LoadTransactionsAsync(Wait.Token)).Select(t => t.Mutations[0].Version));
        }

        online = true;
        await using (var db = Open(new SqliteLiveStorage(File)))
        {
            var contacts = db.AddCollection(Contacts(log, () => online, Split));
            await db.RestoreAsync().Soon();
            await Task.WhenAll(db.PendingTransactions.Select(t => t.Persisted)).Soon();
        }
        Assert.Equal(["Update Lee > Kim", "Insert  > Roe", "Update Diaz > Dean"], log);
        await using (var storage = new SqliteLiveStorage(File))
            Assert.Empty(await storage.LoadTransactionsAsync(Wait.Token));
        Assert.Empty(_errors);
    }

    [Theory]
    [InlineData(StoredSchemaMismatchPolicy.Keep, 2, 2)]
    [InlineData(StoredSchemaMismatchPolicy.DiscardRows, 1, 2)]
    [InlineData(StoredSchemaMismatchPolicy.DiscardRowsAndWrites, 1, 1)]
    public async Task The_policy_decides_for_what_cannot_be_migrated(StoredSchemaMismatchPolicy policy, int rows, int transactions)
    {
        await _memory.SaveRowsAsync("contacts", [new("1", """{"Id":1,"Name":"Ana Lee"}"""), new("2", """{"Id":2,"Name":"Bo"}""")], [], Wait.Token);
        await _memory.SaveTransactionAsync(new(Guid.NewGuid(), default, [new("contacts", MutationKind.Insert, null, """{"Id":3,"Name":"Cy"}""")]), Wait.Token);
        await _memory.SaveTransactionAsync(new(Guid.NewGuid(), default, [new("contacts", MutationKind.Insert, null, """{"Id":4,"Name":"Di Fox"}""")]), Wait.Token);
        await using var db = Open(_memory);
        var contacts = db.AddCollection(Contacts([], () => false, Split, policy));
        using var view = contacts.OrderBy(c => c.Id).Observe();
        await view.WhenReadyAsync(Wait.Token).Soon();

        Assert.Equal([new Contact(1, "Ana", "Lee"), new Contact(4, "Di", "Fox")], view.Rows);
        Assert.Single(db.PendingTransactions);
        await Wait.Until(() => _errors.Count == 2);
        Assert.All(_errors, e => Assert.IsType<FormatException>(Assert.IsType<InvalidDataException>(e).InnerException));
        await Wait.Until(() => _memory.Transactions.Count == transactions);
        Assert.Equal(rows, (await _memory.LoadRowsAsync("contacts", Wait.Token)).Count);
    }

    [Fact]
    public async Task Rows_of_another_version_are_not_read_as_if_they_were_of_this_one()
    {
        // Both would deserialize without an error, with the wrong content.
        await _memory.SaveRowsAsync("contacts", [new("1", """{"Id":1,"Name":"Ana Lee"}""") { Version = 1 }, new("2", """{"Id":2,"Name":"Bo"}""") { Version = 3 }], [], Wait.Token);
        await using var db = Open(_memory);
        var contacts = db.AddCollection(new CollectionOptions<Contact, int>("contacts", c => c.Id) { PersistWith = ContactJson.Default.Contact, SchemaVersion = 2 });
        await contacts.PreloadAsync(Wait.Token).Soon();
        Assert.Equal(0, contacts.Count);
        var error = Assert.IsType<InvalidDataException>(Assert.Single(_errors));
        Assert.StartsWith("2 stored rows of the collection \"contacts\" cannot be read. The first one is 1", error.Message, StringComparison.Ordinal);
        Assert.Equal(2, (await _memory.LoadRowsAsync("contacts", Wait.Token)).Count);
    }

    [Fact]
    public async Task A_migration_can_change_the_key()
    {
        await _memory.SaveRowsAsync("contacts", [new("1", """{"Id":1,"Name":"Ana Lee"}"""), new("2", """{"Id":2,"Name":"Bo Diaz"}""")], [], Wait.Token);
        await using var db = Open(_memory);
        var contacts = db.AddCollection(new CollectionOptions<Contact, int>("contacts", c => c.Id)
        {
            PersistWith = ContactJson.Default.Contact,
            SchemaVersion = 1,
            MigrateRow = (version, json) => Split(version, json) with { Id = json.GetProperty("Id").GetInt32() + 1 },
        });
        await contacts.PreloadAsync(Wait.Token).Soon();
        Assert.Equal([2, 3], contacts.ToList().Select(c => c.Id));
        Assert.Equal(["2", "3"], (await _memory.LoadRowsAsync("contacts", Wait.Token)).Select(r => r.Key).Order());
        Assert.Empty(_errors);
    }

    [Fact]
    public void A_storage_of_a_more_recent_release_is_refused()
    {
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = File, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version = 99";
            command.ExecuteNonQuery();
        }
        var storage = new SqliteLiveStorage(File);
        Assert.Throws<InvalidOperationException>(() => storage.LoadRowsAsync("contacts", Wait.Token).AsTask().GetAwaiter().GetResult());
    }
}
