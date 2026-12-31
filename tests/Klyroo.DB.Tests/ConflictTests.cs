using System.Net;
using System.Text.Json.Serialization;
using Klyroo.DB.Sqlite;

namespace Klyroo.DB.Tests;

public sealed record Note(int Id, string Title, string Body = "", int Likes = 0, int Version = 1);

[JsonSerializable(typeof(Note))]
internal sealed partial class NoteJson : JsonSerializerContext;

public sealed class ConflictTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("klyroo-db-").FullName;
    private readonly MemoryLiveStorage _memory = new();
    private readonly List<Exception> _errors = [];

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>A server that refuses a change made on an old version, as an API that reads If-Match does.</summary>
    private sealed class NoteServer(params Note[] rows)
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<int, Note> _rows = rows.ToDictionary(r => r.Id);

        public bool Online { get; set; } = true;

        /// <summary>Whether the answers contain the row: with a conflict, and with an accepted write.</summary>
        public bool Answers { get; init; }

        /// <summary>Whether the connection is cut before the server receives a write.</summary>
        public Func<bool> IsCut { get; set; } = () => false;

        /// <summary>What a write awaits before the server receives it.</summary>
        public Func<Task> BeforeSave { get; set; } = () => Task.CompletedTask;

        public Func<Task> BeforeFetch { get; set; } = () => Task.CompletedTask;

        public List<string> Log { get; } = [];

        public Note? this[int id]
        {
            get
            {
                lock (_gate)
                    return _rows.GetValueOrDefault(id);
            }
        }

        /// <summary>What somebody else does.</summary>
        public void Change(int id, Func<Note, Note> change)
        {
            lock (_gate)
                _rows[id] = change(_rows[id]) with { Version = _rows[id].Version + 1 };
        }

        public void Remove(int id)
        {
            lock (_gate)
                _rows.Remove(id);
        }

        public async Task<IEnumerable<Note>?> FetchAsync(CancellationToken cancellationToken)
        {
            await BeforeFetch();
            if (!Online)
                throw new HttpRequestException("offline");
            lock (_gate)
                return [.. _rows.Values.OrderBy(r => r.Id)];
        }

        public async Task SaveAsync(MutationContext<Note, int> m, CancellationToken cancellationToken)
        {
            await BeforeSave();
            if (!Online || IsCut())
                throw new HttpRequestException("offline");
            var saved = new List<Note>();
            lock (_gate)
            {
                foreach (var mutation in m.Mutations)
                {
                    var current = _rows.GetValueOrDefault(mutation.Key);
                    Log.Add($"{mutation.Kind} {mutation.Key} {mutation.Modified?.Title}/{mutation.Modified?.Body} if {mutation.VersionTag ?? "new"}");
                    if (current?.Version.ToString() != mutation.VersionTag)
                    {
                        throw Answers && current is not null ? m.Conflict(current)
                            : new HttpRequestException("412", null, HttpStatusCode.PreconditionFailed);
                    }
                }
                foreach (var mutation in m.Mutations)
                {
                    if (mutation.Kind == MutationKind.Delete)
                        _rows.Remove(mutation.Key);
                    else
                        saved.Add(_rows[mutation.Key] = mutation.Modified! with { Version = (_rows.GetValueOrDefault(mutation.Key)?.Version ?? 0) + 1 });
                }
            }
            if (Answers)
                m.Confirm(saved);
        }

        public QueryCollectionOptions<Note, int> Collection(Func<LiveConflict<Note, int>, ConflictResolution<Note>>? onConflict) => new()
        {
            Name = "notes",
            Key = n => n.Id,
            Fetch = FetchAsync,
            Retries = 0,
            OnInsert = SaveAsync,
            OnUpdate = SaveAsync,
            OnDelete = SaveAsync,
            PersistWith = NoteJson.Default.Note,
            VersionTag = n => n.Version.ToString(),
            OnConflict = onConflict is null ? null : (c, _) => Task.FromResult(onConflict(c)),
        };
    }

    private LiveDb Open(ILiveStorage? storage = null, TimeProvider? time = null)
    {
        var db = new LiveDb(new() { Storage = storage, TimeProvider = time ?? new ShortDelays() });
        db.BackgroundError += (_, e) => { lock (_errors) _errors.Add(e); };
        return db;
    }

    private static ConflictResolution<Note> MergeTitle(LiveConflict<Note, int> c) => c.Merge(c.Server! with { Title = c.Local!.Title });

    [Fact]
    public async Task Without_an_answer_a_conflict_is_a_refusal()
    {
        var server = new NoteServer(new Note(1, "a"));
        await using var db = Open();
        var notes = db.AddCollection(server.Collection(null));
        await notes.PreloadAsync(Wait.Token).Soon();
        server.Change(1, n => n with { Body = "theirs" });
        var tx = notes.Update(1, n => n with { Title = "mine" });
        await Assert.ThrowsAsync<HttpRequestException>(() => tx.Persisted.Soon());
        Assert.Equal(TransactionState.Failed, tx.State);
        Assert.Equal("a", notes[1].Title);
        Assert.Empty(notes.Conflicts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_merge_keeps_both_changes_and_shows_no_state_in_between(bool answers)
    {
        var server = new NoteServer(new Note(1, "a"), new Note(2, "b")) { Answers = answers };
        LiveConflict<Note, int>? seen = null;
        await using var db = Open();
        var notes = db.AddCollection(server.Collection(c => MergeTitle(seen = c)));
        using var view = notes.Observe();
        await view.WhenReadyAsync(Wait.Token).Soon();
        var states = Wait.Record(view, n => $"{n.Title}{n.Body}");
        server.Change(1, n => n with { Body = "-theirs" });
        var sent = new TaskCompletionSource();
        server.BeforeSave = () => sent.Task;

        var tx = notes.Update(1, n => n with { Title = "mine" });
        sent.SetResult();
        await tx.Persisted.Soon();

        Assert.Equal(["a,b", "mine,b", "mine-theirs,b"], states);
        Assert.Equal(new Note(1, "mine", "-theirs", Version: 3), server[1]);
        Assert.Equal(server[1], notes[1]);
        Assert.Equal(["Update 1 mine/ if 1", "Update 1 mine/-theirs if 2"], server.Log);
        Assert.Equal(TransactionState.Completed, tx.State);
        Assert.Equal((new Note(1, "a"), new Note(1, "mine"), new Note(1, "a", "-theirs", Version: 2), false), (seen!.Base, seen.Local, seen.Server, seen.IsDeletedOnServer));
        Assert.Empty(notes.Conflicts);
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task Accepting_the_server_gives_the_write_up_and_computes_the_next_one_on_its_row()
    {
        var server = new NoteServer(new Note(1, "a"));
        var asked = new TaskCompletionSource();
        var options = server.Collection(null);
        await using var db = Open();
        var notes = db.AddCollection(new QueryCollectionOptions<Note, int>
        {
            Name = "notes",
            Key = n => n.Id,
            Fetch = server.FetchAsync,
            OnUpdate = server.SaveAsync,
            VersionTag = options.VersionTag,
            OnConflict = async (c, _) => { await asked.Task; return c.AcceptServer(); },
        });
        using var view = notes.Observe();
        await view.WhenReadyAsync(Wait.Token).Soon();
        server.Change(1, n => n with { Title = "theirs" });
        var first = notes.Update(1, n => n with { Title = "mine" });
        var second = notes.Update(1, n => n with { Body = "b" });
        asked.SetResult();
        await second.Persisted.Soon();
        Assert.Equal(TransactionState.RolledBack, first.State);
        Assert.True(first.Persisted.IsCanceled);
        Assert.Equal(new Note(1, "theirs", "b", Version: 3), server[1]);
        Assert.Equal(server[1], notes[1]);
    }

    [Fact]
    public async Task Forcing_sends_the_same_row_on_the_version_of_the_server()
    {
        var server = new NoteServer(new Note(1, "a"), new Note(2, "b"), new Note(3, "c"), new Note(4, "d"));
        await using var db = Open();
        var asked = new List<int>();
        var notes = db.AddCollection(server.Collection(c => { asked.Add(c.Key); return c.ForceLocal(); }));
        await notes.PreloadAsync(Wait.Token).Soon();
        server.Change(1, n => n with { Body = "theirs" });
        await notes.Update(1, n => n with { Title = "mine" }).Persisted.Soon();
        // Updated here, deleted there: it is created again.
        server.Remove(2);
        await notes.Update(2, n => n with { Title = "back" }).Persisted.Soon();
        server.Change(3, n => n with { Body = "theirs" });
        await notes.Delete(3).Persisted.Soon();
        // Deleted on both sides: nobody is asked, and nothing is sent.
        server.Remove(4);
        var both = notes.Delete(4);
        await both.Persisted.Soon();

        Assert.Equal((new Note(1, "mine", Version: 3), new Note(2, "back"), null), (server[1], server[2], server[3]));
        Assert.Equal([1, 2, 3], asked);
        Assert.Equal(TransactionState.Completed, both.State);
        Assert.Equal(["mine", "back"], notes.ToList().OrderBy(n => n.Id).Select(n => n.Title));
        Assert.Contains("Insert 2 back/ if new", server.Log);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_deferred_conflict_survives_a_restart_and_blocks_only_its_row(bool sqlite)
    {
        ILiveStorage Storage() => sqlite ? new SqliteLiveStorage(Path.Combine(_folder, "app.db")) : _memory;
        var server = new NoteServer(new Note(1, "a"), new Note(2, "b"));
        await using (var db = Open(Storage()))
        {
            var notes = db.AddCollection(server.Collection(c => c.DeferToUser()));
            using var view = notes.OrderBy(n => n.Id).Observe();
            await view.WhenReadyAsync(Wait.Token).Soon();
            server.Change(1, n => n with { Body = "theirs" });
            var changes = 0;
            db.PendingTransactionsChanged += (_, _) => Interlocked.Increment(ref changes);

            var conflicted = notes.Update(1, n => n with { Title = "mine" });
            await Wait.Until(() => conflicted.State == TransactionState.Conflicted);
            await Wait.Until(() => changes >= 2);
            var sameRow = notes.Update(1, n => n with { Likes = 1 });
            // A later write of another row is not held, even behind one that is.
            await notes.Update(2, n => n with { Title = "b1" }).Persisted.Soon();

            Assert.Equal(["mine", "b1"], view.Rows.Select(n => n.Title));
            Assert.Equal([conflicted, sameRow], db.PendingTransactions);
            Assert.Equal((TransactionState.Pending, 0), (sameRow.State, sameRow.Attempts));
            Assert.IsType<HttpRequestException>(conflicted.Error);
            Assert.False(conflicted.Persisted.IsCompleted);
            Assert.True(notes.IsPending(1));

            // The conflict follows the server.
            server.Change(1, n => n with { Body = "theirs again" });
            await notes.RefreshAsync(Wait.Token).Soon();
            Assert.Equal("theirs again", Assert.Single(notes.Conflicts).Server!.Body);
            await sameRow.Stored.Soon();
        }

        server.Online = false;
        await using (var db = Open(Storage()))
        {
            var notes = db.AddCollection(server.Collection(_ => throw new InvalidOperationException("Asked again.")));
            using var view = notes.OrderBy(n => n.Id).Observe();
            await view.WhenReadyAsync(Wait.Token).Soon();
            Assert.Equal([new Note(1, "mine", Likes: 1), new Note(2, "b1", Version: 2)], view.Rows);
            var conflict = Assert.Single(notes.Conflicts);
            Assert.Equal((new Note(1, "a"), new Note(1, "mine"), new Note(1, "a", "theirs again", Version: 3)), (conflict.Base, conflict.Local, conflict.Server));
            Assert.Equal(TransactionState.Conflicted, conflict.Transaction.State);
            Assert.IsType<LiveConflictException>(conflict.Transaction.Error);
        }

        // Decided offline, sent by the next run.
        await using (var db = Open(Storage()))
        {
            var notes = db.AddCollection(server.Collection(_ => throw new InvalidOperationException("Asked again.")));
            await db.RestoreAsync().Soon();
            var conflict = Assert.Single(notes.Conflicts);
            var transaction = conflict.Resolve(MergeTitle(conflict));
            Assert.Empty(notes.Conflicts);
            Assert.Throws<InvalidOperationException>(() => conflict.Resolve(conflict.ForceLocal()));
            await Wait.Until(() => transaction.Error is HttpRequestException { StatusCode: null });
        }
        server.Online = true;
        await using (var db = Open(Storage()))
        {
            // The later write no longer has its lambda, and the row changed under it: only the app can say what it meant.
            var notes = db.AddCollection(server.Collection(c => c.Merge(c.Server! with { Likes = c.Server.Likes + c.Local!.Likes - c.Base!.Likes })));
            await notes.PreloadAsync(Wait.Token).Soon();
            await Wait.Until(() => db.PendingTransactions.Count == 0);
            Assert.Equal(new Note(1, "mine", "theirs again", Likes: 1, Version: 5), server[1]);
            Assert.Equal(server[1], notes[1]);
        }
        Assert.Empty(_errors);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_later_writes_of_a_row_leave_once_its_conflict_is_resolved(bool accept)
    {
        var server = new NoteServer(new Note(1, "a"));
        await using var db = Open(_memory);
        var notes = db.AddCollection(server.Collection(c => c.DeferToUser()));
        using var view = notes.Observe();
        await view.WhenReadyAsync(Wait.Token).Soon();
        server.Change(1, n => n with { Title = "theirs" });
        var first = notes.Update(1, n => n with { Title = "mine" });
        await Wait.Until(() => first.State == TransactionState.Conflicted);
        var second = notes.Update(1, n => n with { Likes = n.Likes + 1 });
        var conflict = Assert.Single(notes.Conflicts);
        Assert.Same(first, conflict.Resolve(accept ? conflict.AcceptServer() : conflict.ForceLocal()));
        await second.Persisted.Soon();
        Assert.Equal(new Note(1, accept ? "theirs" : "mine", Likes: 1, Version: accept ? 3 : 4), server[1]);
        Assert.Equal(accept ? TransactionState.RolledBack : TransactionState.Completed, first.State);
        await Wait.Until(() => _memory.Transactions.Count == 0);
    }

    [Fact]
    public async Task Resolving_as_soon_as_the_conflict_is_told_sends_the_write_once()
    {
        var server = new NoteServer(new Note(1, "a"));
        await using var db = Open(_memory);
        var notes = db.AddCollection(server.Collection(c => c.DeferToUser()));
        await notes.PreloadAsync(Wait.Token).Soon();
        db.PendingTransactionsChanged += (_, _) =>
        {
            foreach (var conflict in notes.Conflicts)
                conflict.Resolve(MergeTitle(conflict));
        };
        for (var i = 0; i < 20; i++)
        {
            server.Change(1, n => n with { Body = $"{i}" });
            await notes.Update(1, n => n with { Title = $"mine {i}", Version = n.Version }).Persisted.Soon();
        }
        Assert.Equal(server.Log.Count, server.Log.Distinct().Count());
        Assert.Equal(("mine 19", "19"), (server[1]!.Title, server[1]!.Body));
    }

    [Fact]
    public async Task An_error_of_the_app_loses_nothing()
    {
        var server = new NoteServer(new Note(1, "a"));
        await using var db = Open();
        var notes = db.AddCollection(server.Collection(_ => throw new FormatException("bug")));
        await notes.PreloadAsync(Wait.Token).Soon();
        server.Change(1, n => n with { Body = "theirs" });
        var tx = notes.Update(1, n => n with { Title = "mine" });
        await Wait.Until(() => tx.State == TransactionState.Conflicted);
        Assert.IsType<FormatException>(Assert.Single(_errors));
        var conflict = Assert.Single(notes.Conflicts);
        Assert.Throws<ArgumentException>(() => conflict.Merge(new(2, "other")));
        // To leave it for later again changes nothing.
        conflict.Resolve(conflict.DeferToUser());
        Assert.Same(conflict, Assert.Single(notes.Conflicts));
        Assert.True(tx.Rollback());
        Assert.Empty(notes.Conflicts);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tx.Persisted.Soon());
        Assert.Equal("a", notes[1].Title);
        Assert.Empty(db.PendingTransactions);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task The_app_is_not_in_conflict_with_itself(bool answers, bool durable)
    {
        var server = new NoteServer(new Note(1, "a"), new Note(2, "b")) { Answers = answers };
        await using var db = Open(durable ? _memory : null);
        var notes = db.AddCollection(server.Collection(c => throw new InvalidOperationException($"Conflict with {c.Server}")));
        using var view = notes.Observe();
        await view.WhenReadyAsync(Wait.Token).Soon();
        LiveTransaction? last = null;
        for (var i = 0; i < 10; i++)
        {
            last = notes.Update(1, n => n with { Likes = n.Likes + 1 });
            _ = notes.Update(2, n => n with { Title = $"b{i}" });
        }
        var delete = notes.Delete(2);
        await Task.WhenAll(last!.Persisted, delete.Persisted).Soon();
        Assert.Equal(new Note(1, "a", Likes: 10, Version: 11), server[1]);
        Assert.Null(server[2]);
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task Writes_of_a_row_made_before_a_restart_follow_the_answers_of_the_server()
    {
        var server = new NoteServer(new Note(1, "a")) { Answers = true };
        await using (var db = Open(_memory))
        {
            var notes = db.AddCollection(server.Collection(null));
            await notes.PreloadAsync(Wait.Token).Soon();
            server.Online = false;
            notes.Update(1, n => n with { Title = "b" });
            notes.Update(1, n => n with { Likes = 1 });
            await notes.Update(1, n => n with { Body = "c" }).Stored.Soon();
        }
        server.Online = true;
        await using (var db = Open(_memory))
        {
            var notes = db.AddCollection(server.Collection(c => throw new InvalidOperationException($"Conflict with {c.Server}")));
            await notes.PreloadAsync(Wait.Token).Soon();
            await Wait.Until(() => db.PendingTransactions.Count == 0);
        }
        Assert.Equal(["Update 1 b/ if 1", "Update 1 b/ if 2", "Update 1 b/c if 3"], server.Log);
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task A_merge_is_not_erased_by_the_next_write_after_a_restart()
    {
        var server = new NoteServer(new Note(1, "a")) { Answers = true };
        await using (var db = Open(_memory))
        {
            var notes = db.AddCollection(server.Collection(c => c.DeferToUser()));
            await notes.PreloadAsync(Wait.Token).Soon();
            server.Change(1, n => n with { Body = "theirs" });
            var first = notes.Update(1, n => n with { Title = "mine" });
            await Wait.Until(() => first.State == TransactionState.Conflicted);
        }
        server.Online = false;
        await using (var db = Open(_memory))
        {
            var notes = db.AddCollection(server.Collection(null));
            await db.RestoreAsync().Soon();
            using var view = notes.Observe();
            await Wait.Until(() => view.Count == 1);
            // Made on the row in conflict, and known without its lambda after the next restart.
            await notes.Update(1, n => n with { Likes = 1 }).Stored.Soon();
        }
        await using (var db = Open(_memory))
        {
            var notes = db.AddCollection(server.Collection(null));
            await db.RestoreAsync().Soon();
            var conflict = Assert.Single(notes.Conflicts);
            conflict.Resolve(MergeTitle(conflict));
        }
        server.Online = true;
        await using (var db = Open(_memory))
        {
            var notes = db.AddCollection(server.Collection(c => c.Merge(c.Server! with { Likes = c.Local!.Likes })));
            await notes.PreloadAsync(Wait.Token).Soon();
            await Wait.Until(() => db.PendingTransactions.Count == 0);
        }
        Assert.Equal(new Note(1, "mine", "theirs", Likes: 1, Version: 4), server[1]);
    }

    [Fact]
    public async Task A_row_loaded_after_a_write_does_not_let_the_next_one_erase_the_change_of_somebody_else()
    {
        // The server does not answer with the row: what is loaded after the first write also has what somebody else did since.
        var server = new NoteServer(new Note(1, "a"));
        await using (var db = Open(_memory))
        {
            var notes = db.AddCollection(server.Collection(null));
            await notes.PreloadAsync(Wait.Token).Soon();
            server.Online = false;
            notes.Update(1, n => n with { Title = "mine" });
            await notes.Update(1, n => n with { Likes = 1 }).Stored.Soon();
        }
        server.Online = true;
        var changed = false;
        server.BeforeFetch = () =>
        {
            if (server.Log.Count == 1 && !changed)
            {
                changed = true;
                server.Change(1, n => n with { Body = "theirs" });
            }
            return Task.CompletedTask;
        };
        await using (var db = Open(_memory))
        {
            var notes = db.AddCollection(server.Collection(c => c.Merge(c.Server! with { Likes = c.Local!.Likes })));
            await notes.PreloadAsync(Wait.Token).Soon();
            await Wait.Until(() => db.PendingTransactions.Count == 0);
        }
        Assert.True(changed);
        Assert.Equal(new Note(1, "mine", "theirs", Likes: 1, Version: 4), server[1]);
    }

    [Fact]
    public async Task A_refusal_before_the_rows_are_loaded_does_not_take_the_next_write_with_it()
    {
        var server = new FakeServer(new Todo(1, "a"));
        await using (var db = Open(_memory))
        {
            var todos = db.AddCollection(server.Collection(persist: true));
            await todos.PreloadAsync(Wait.Token).Soon();
            server.Before = _ => throw new HttpRequestException("offline");
            todos.Update(1, t => t with { Title = "bad" });
            await todos.Update(1, t => t with { Votes = 1 }).Stored.Soon();
        }
        server.Before = r => r == "Update 1 bad" && server.Log.Count == 0 && server.Fetches < 100 ? Refuse() : Task.CompletedTask;
        await using (var db = Open(_memory))
        {
            var failed = new List<Exception>();
            db.TransactionFailed += (_, t) => { lock (failed) failed.Add(t.Error!); };
            db.AddCollection(server.Collection(persist: true));
            // No view: the writes leave before anything loads the rows.
            db.Resume();
            await Wait.Until(() => _memory.Transactions.Count == 0);
            await Wait.Until(() => { lock (failed) return failed.Count > 0; });
            Assert.IsNotType<DependentTransactionException>(Assert.Single(failed));
        }
        Assert.Equal(1, server.Rows[0].Votes);

        Task Refuse()
        {
            server.Fetches = 100;
            throw new InvalidOperationException("no");
        }
    }

    [Fact]
    public async Task Only_the_rows_in_conflict_are_asked_and_the_others_of_the_transaction_are_sent()
    {
        var server = new NoteServer(new Note(1, "a"), new Note(2, "b"), new Note(3, "c"));
        await using var db = Open();
        var asked = new List<int>();
        var notes = db.AddCollection(server.Collection(c => { asked.Add(c.Key); return c.AcceptServer(); }));
        await notes.PreloadAsync(Wait.Token).Soon();
        server.Change(2, n => n with { Title = "theirs" });
        using var tx = db.BeginTransaction();
        notes.Insert(new(9, "new"), tx);
        notes.UpdateRange([1, 2, 3], n => n with { Title = "mine" }, tx);
        await tx.CommitAsync().Soon();
        Assert.Equal([2], asked);
        Assert.Equal(["mine", "theirs", "mine", "new"], new[] { 1, 2, 3, 9 }.Select(id => server[id]!.Title));
        Assert.Equal(TransactionState.Completed, tx.State);
        // The insert that the server had accepted is not sent again.
        Assert.Single(server.Log, l => l.StartsWith("Insert", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Rows_confirmed_one_by_one_before_a_conflict_are_not_sent_again()
    {
        var server = new NoteServer(new Note(1, "a"), new Note(2, "b"), new Note(3, "c")) { Answers = true };
        await using var db = Open(_memory);
        var asked = new List<int>();
        var notes = db.AddCollection(new QueryCollectionOptions<Note, int>
        {
            Name = "notes",
            Key = n => n.Id,
            Fetch = server.FetchAsync,
            PersistWith = NoteJson.Default.Note,
            VersionTag = n => n.Version.ToString(),
            OnUpdate = async (m, ct) =>
            {
                foreach (var mutation in m.Mutations)
                {
                    var one = new MutationContext<Note, int>(m.Transaction, [mutation]);
                    await server.SaveAsync(one, ct);
                    m.Confirm(one.Confirmed);
                }
            },
            OnConflict = (c, _) => { asked.Add(c.Key); return Task.FromResult(MergeTitle(c)); },
        });
        await notes.PreloadAsync(Wait.Token).Soon();
        server.Change(2, n => n with { Body = "theirs" });
        await notes.UpdateRange([1, 2, 3], n => n with { Title = "mine" }).Persisted.Soon();
        Assert.Equal([2], asked);
        Assert.Equal(["Update 1 mine/ if 1", "Update 2 mine/ if 1", "Update 2 mine/theirs if 2", "Update 3 mine/ if 1"], server.Log);
        Assert.Equal([server[1]!, server[2]!, server[3]!], notes.ToList());
    }

    [Fact]
    public async Task A_transaction_with_its_own_function_can_be_in_conflict()
    {
        var server = new NoteServer(new Note(1, "a"));
        await using var db = Open();
        var notes = db.AddCollection(server.Collection(MergeTitle));
        await notes.PreloadAsync(Wait.Token).Soon();
        server.Change(1, n => n with { Body = "theirs" });
        var sent = new List<Note>();
        using var tx = db.BeginTransaction((t, _) =>
        {
            var mutation = t.Mutations.OfType<LiveMutation<Note, int>>().Single();
            sent.Add(mutation.Modified!);
            return mutation.VersionTag == "2" ? Task.CompletedTask : throw new LiveConflictException();
        });
        notes.Update(1, n => n with { Title = "mine" }, tx);
        await tx.CommitAsync().Soon();
        Assert.Equal([new Note(1, "mine"), new Note(1, "mine", "theirs", Version: 2)], sent);
    }

    [Fact]
    public async Task A_stored_write_waits_when_the_rows_of_the_server_cannot_be_loaded_and_is_not_sent_in_a_loop()
    {
        var time = new ManualTime();
        var server = new NoteServer(new Note(1, "a"));
        await using var db = Open(_memory, time);
        var asked = 0;
        var notes = db.AddCollection(server.Collection(c => { asked++; return c.ForceLocal(); }));
        await notes.PreloadAsync(Wait.Token).Soon();
        server.Change(1, n => n with { Body = "theirs" });
        server.BeforeFetch = () => throw new HttpRequestException("offline");
        var tx = notes.Update(1, n => n with { Title = "mine" });
        await Wait.Until(() => tx.Attempts == 1 && tx.Error is not null);
        await Task.Delay(50, Wait.Token);
        Assert.Equal((0, 1, TransactionState.Pending), (asked, tx.Attempts, tx.State));

        server.BeforeFetch = () => Task.CompletedTask;
        // Somebody else is always faster: the server refuses each attempt.
        server.IsCut = () =>
        {
            server.Change(1, n => n with { Body = "theirs again" });
            return false;
        };
        db.Resume();
        await Wait.Until(() => asked > 0);
        await Task.Delay(50, Wait.Token);
        Assert.InRange(tx.Attempts, 2, 4);
        Assert.Equal(TransactionState.Pending, tx.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Closing_the_database_does_not_wait_for_the_user_nor_send_what_was_made_on_the_conflict(bool durable)
    {
        var server = new NoteServer(new Note(1, "a"));
        var db = Open(durable ? _memory : null);
        var notes = db.AddCollection(server.Collection(c => c.DeferToUser()));
        await notes.PreloadAsync(Wait.Token).Soon();
        server.Change(1, n => n with { Body = "theirs" });
        var first = notes.Update(1, n => n with { Title = "mine" });
        await Wait.Until(() => first.State == TransactionState.Conflicted);
        var second = notes.Update(1, n => n with { Likes = 1 });
        var third = notes.Update(1, n => n with { Likes = 2 });
        await db.DisposeAsync().AsTask().Soon();
        Assert.True(first.Persisted.IsCanceled && second.Persisted.IsCanceled && third.Persisted.IsCanceled);
        Assert.Single(server.Log);
        Assert.Equal(durable ? 3 : 0, _memory.Transactions.Count);
    }

    [Fact]
    public async Task Closing_the_database_during_a_conflict_ends()
    {
        var server = new NoteServer(new Note(1, "a"));
        var asked = new TaskCompletionSource();
        var options = server.Collection(null);
        var db = Open();
        var notes = db.AddCollection(new QueryCollectionOptions<Note, int>
        {
            Name = "notes",
            Key = n => n.Id,
            Fetch = server.FetchAsync,
            OnUpdate = server.SaveAsync,
            VersionTag = options.VersionTag,
            // It ignores the token.
            OnConflict = async (c, _) => { asked.SetResult(); await Task.Delay(Timeout.Infinite, Wait.Token); return c.AcceptServer(); },
        });
        await notes.PreloadAsync(Wait.Token).Soon();
        server.Change(1, n => n with { Body = "theirs" });
        var tx = notes.Update(1, n => n with { Title = "mine" });
        await asked.Task.Soon();
        await db.DisposeAsync().AsTask().Soon();
        Assert.True(tx.Persisted.IsCompleted);
        Assert.InRange(server.Log.Count, 1, 2);
    }

    /// <summary>
    /// Two apps add to the same counters on a server that checks versions, with cuts and restarts. Each write means "one more", so at the end the server has
    /// exactly one like per write: one that was lost, or sent twice, or that erased another, changes the sum.
    /// </summary>
    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    [InlineData(5, true)]
    [InlineData(6, false)]
    public async Task No_write_is_lost_between_two_apps(int seed, bool answers)
    {
        var server = new NoteServer([.. Enumerable.Range(0, 4).Select(i => new Note(i, "n"))]) { Answers = answers, IsCut = () => Random.Shared.Next(10) == 0 };
        var writes = await Task.WhenAll(Enumerable.Range(0, 2).Select(app => Task.Run(() => RunAsync(app), Wait.Token)));
        Assert.Equal(writes.Sum(), Enumerable.Range(0, 4).Sum(id => server[id]!.Likes));
        Assert.Empty(_errors);

        async Task<int> RunAsync(int app)
        {
            var random = new Random((seed * 10) + app);
            var storage = new MemoryLiveStorage();
            var count = 0;
            for (var run = 0; run < 4; run++)
            {
                await using var db = Open(storage);
                var notes = db.AddCollection(server.Collection(c => random.Next(4) == 0 ? c.DeferToUser() : Merge(c)));
                using var view = notes.Observe();
                await view.WhenReadyAsync(Wait.Token).Soon();
                LiveTransaction? last = null;
                for (var i = 0; i < 40; i++)
                {
                    last = notes.Update(random.Next(4), n => n with { Likes = n.Likes + 1 });
                    count++;
                    if (random.Next(4) == 0)
                        await Task.Delay(1, Wait.Token);
                    if (random.Next(8) == 0)
                        ResolveAll();
                }
                await last!.Stored.Soon();
                if (run < 3)
                    continue;
                await Wait.Until(() =>
                {
                    ResolveAll();
                    return db.PendingTransactions.Count == 0;
                });
                await Wait.Until(() => storage.Transactions.Count == 0);

                void ResolveAll()
                {
                    foreach (var conflict in notes.Conflicts)
                        conflict.Resolve(Merge(conflict));
                }
            }
            return count;
        }

        static ConflictResolution<Note> Merge(LiveConflict<Note, int> c) => c.Merge(c.Server! with { Likes = c.Server.Likes + c.Local!.Likes - c.Base!.Likes });
    }
}
