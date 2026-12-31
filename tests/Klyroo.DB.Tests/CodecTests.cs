using System.Security.Cryptography;
using System.Text;
using Klyroo.DB.Sqlite;
using Microsoft.Data.Sqlite;

namespace Klyroo.DB.Tests;

public sealed class CodecTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("klyroo-db-").FullName;
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private readonly MemoryLiveStorage _memory = new();
    private readonly List<Exception> _errors = [];

    private string File => Path.Combine(_folder, "app.db");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private LiveDb Open(ILiveStorage storage)
    {
        var db = new LiveDb(new() { Storage = storage, TimeProvider = new ShortDelays() });
        db.BackgroundError += (_, e) => { lock (_errors) _errors.Add(e); };
        return db;
    }

    private EncodedLiveStorage Encrypted(ILiveStorage? storage = null, byte[]? key = null, bool plain = true) =>
        new(storage ?? _memory, new GuideTests.AesGcmCodec(key ?? _key)) { AcceptsPlain = plain };

    /// <summary>Every text in the file.</summary>
    private List<string> Texts()
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = File, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Json FROM Rows UNION ALL SELECT Json FROM Transactions";
        using var reader = command.ExecuteReader();
        var texts = new List<string>();
        while (reader.Read())
            texts.Add(reader.GetString(0));
        return texts;
    }

    [Fact]
    public async Task An_app_that_starts_to_encrypt_keeps_its_rows_and_its_waiting_writes()
    {
        var server = new FakeServer(new Todo(1, "secret a"), new Todo(2, "secret b"));
        await using (var db = Open(new SqliteLiveStorage(File)))
        {
            var todos = db.AddCollection(server.Collection(persist: true));
            await todos.PreloadAsync(Wait.Token).Soon();
            server.Before = _ => throw new HttpRequestException("offline");
            todos.Update(1, t => t with { Title = "secret c" });
            await todos.Insert(new(3, "secret d")).Stored.Soon();
        }
        Assert.Equal(4, Texts().Count(t => t.Contains("secret", StringComparison.Ordinal)));

        await using (var db = Open(Encrypted(new SqliteLiveStorage(File))))
        {
            var todos = db.AddCollection(server.Collection(persist: true));
            using var view = todos.OrderBy(t => t.Id).Observe();
            await view.WhenReadyAsync(Wait.Token).Soon();
            Assert.Equal(["secret c", "secret b", "secret d"], view.Rows.Select(t => t.Title));
            // Without waiting for them to change.
            await Wait.Until(() => Texts() is { Count: 4 } texts && texts.TrueForAll(t => !t.Contains("secret", StringComparison.Ordinal)));
            await todos.Delete(2).Stored.Soon();
        }
        Assert.DoesNotContain(Texts(), t => t.Contains("secret", StringComparison.Ordinal));

        server.Before = _ => Task.CompletedTask;
        await using (var db = Open(Encrypted(new SqliteLiveStorage(File), plain: false)))
        {
            var todos = db.AddCollection(server.Collection(persist: true));
            await todos.PreloadAsync(Wait.Token).Soon();
            await Wait.Until(() => db.PendingTransactions.Count == 0);
        }
        Assert.Equal(["Update 1 secret c", "Insert 3 secret d", "Delete 2"], server.Log);
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task With_another_key_the_rows_come_from_the_server_and_the_writes_stay()
    {
        var server = new FakeServer(new Todo(1, "a"));
        await using (var db = Open(Encrypted()))
        {
            var todos = db.AddCollection(server.Collection(persist: true));
            await todos.PreloadAsync(Wait.Token).Soon();
            server.Before = r => r == "fetch" ? Task.CompletedTask : throw new HttpRequestException("offline");
            await todos.Update(1, t => t with { Title = "b" }).Stored.Soon();
        }
        await using (var db = Open(Encrypted(key: RandomNumberGenerator.GetBytes(32))))
        {
            var todos = db.AddCollection(server.Collection(persist: true));
            await todos.PreloadAsync(Wait.Token).Soon();
            Assert.Equal("a", todos[1].Title);
            Assert.Empty(db.PendingTransactions);
            await Wait.Until(() => { lock (_errors) return _errors.Count == 2; });
            Assert.All(_errors, e => Assert.IsAssignableFrom<CryptographicException>(Assert.IsType<InvalidDataException>(e).InnerException));
        }
        Assert.Single(_memory.Transactions);
        _errors.Clear();
        server.Before = _ => Task.CompletedTask;
        await using (var db = Open(Encrypted()))
        {
            db.AddCollection(server.Collection(persist: true));
            await db.RestoreAsync().Soon();
            await Wait.Until(() => _memory.Transactions.Count == 0);
        }
        Assert.Equal(["Update 1 b"], server.Log);
    }

    [Fact]
    public async Task A_payload_copied_to_another_row_or_added_without_the_key_is_refused()
    {
        var options = new CollectionOptions<Todo, int>("todos", t => t.Id) { PersistWith = TestJson.Default.Todo };
        await using (var db = Open(Encrypted()))
            await db.AddCollection(options).InsertRange([new(1, "a"), new(2, "b")]).Persisted.Soon();
        var rows = await _memory.LoadRowsAsync("todos", Wait.Token);
        await _memory.SaveRowsAsync("todos", [rows[1] with { Json = rows[0].Json }, new("3", """{"Id":3,"Title":"c"}""")], [], Wait.Token);
        await using (var db = Open(Encrypted(plain: false)))
        {
            var todos = db.AddCollection(options);
            await todos.PreloadAsync(Wait.Token).Soon();
            Assert.Equal([new Todo(1, "a")], todos.ToList());
        }
        Assert.StartsWith("2 stored rows of the collection \"todos\" cannot be read. The first one is 2", Assert.Single(_errors).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_conflict_that_waits_is_encoded_too_and_two_codecs_can_follow_each_other()
    {
        Note[] rows = [new(1, "secret")];
        var options = new QueryCollectionOptions<Note, int>
        {
            Name = "notes",
            Key = n => n.Id,
            PersistWith = NoteJson.Default.Note,
            Fetch = _ => Task.FromResult<IEnumerable<Note>?>(rows),
            OnUpdate = (m, _) => throw m.Conflict(new Note(1, "secret of the server")),
            OnConflict = (c, _) => Task.FromResult(c.DeferToUser()),
        };
        await using (var db = Open(new EncodedLiveStorage(Encrypted(), new Reverse())))
        {
            var notes = db.AddCollection(options);
            await notes.PreloadAsync(Wait.Token).Soon();
            var tx = notes.Update(1, n => n with { Title = "secret of the user" });
            await Wait.Until(() => tx.State == TransactionState.Conflicted);
        }
        var stored = Assert.Single(Assert.Single(_memory.Transactions).Mutations);
        Assert.All([stored.Original, stored.Modified, stored.Server], json => Assert.StartsWith("\"klyroo:1:", json, StringComparison.Ordinal));
        await using (var db = Open(new EncodedLiveStorage(Encrypted(plain: false), new Reverse())))
        {
            var notes = db.AddCollection(options);
            await db.RestoreAsync().Soon();
            var conflict = Assert.Single(notes.Conflicts);
            Assert.Equal(("secret", "secret of the user", "secret of the server"), (conflict.Base!.Title, conflict.Local!.Title, conflict.Server!.Title));
        }
        Assert.Empty(_errors);

        // What the inner one cannot read is not hidden by the outer one.
        await using (var db = Open(new EncodedLiveStorage(Encrypted(key: new byte[32]), new Reverse())))
        {
            var notes = db.AddCollection(options);
            await notes.PreloadAsync(Wait.Token).Soon();
            await Wait.Until(() => { lock (_errors) return _errors.Count == 2; });
            Assert.All(_errors, e => Assert.IsAssignableFrom<CryptographicException>(e.InnerException));
        }
    }

    [Fact]
    public async Task A_codec_that_fails_does_not_keep_the_write_from_the_server()
    {
        var server = new FakeServer(new Todo(1, "a"));
        await using var db = Open(new EncodedLiveStorage(_memory, new Reverse { Fails = true }));
        var todos = db.AddCollection(server.Collection(persist: true));
        await todos.PreloadAsync(Wait.Token).Soon();
        await todos.Update(1, t => t with { Title = "b" }).Persisted.Soon();
        Assert.Equal(["Update 1 b"], server.Log);
        Assert.Empty(_memory.Transactions);
        await Wait.Until(() => { lock (_errors) return _errors.Count >= 2 && _errors.TrueForAll(e => e is NotSupportedException); });
    }

    private sealed class Reverse : ILiveStorageCodec
    {
        public bool Fails { get; init; }

        public async ValueTask<byte[]> EncodeAsync(ReadOnlyMemory<byte> payload, string context, CancellationToken cancellationToken)
        {
            // As the crypto of a browser does, it ends on another turn.
            await Task.Yield();
            return Fails ? throw new NotSupportedException() : [.. Encoding.UTF8.GetBytes(context), 0, .. payload.ToArray().Reverse()];
        }

        public async ValueTask<byte[]> DecodeAsync(ReadOnlyMemory<byte> payload, string context, CancellationToken cancellationToken)
        {
            await Task.Yield();
            var end = payload.Span.IndexOf((byte)0);
            Assert.Equal(context, Encoding.UTF8.GetString(payload.Span[..end]));
            return [.. payload.Span[(end + 1)..].ToArray().Reverse()];
        }
    }
}
