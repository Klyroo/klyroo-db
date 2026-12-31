using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Bunit;

namespace Klyroo.DB.Tests;

/// <summary>The examples of docs/guides.md, compiled and run. Change both together.</summary>
public sealed partial class GuideTests
{
    // ---- Change the shape of a stored row ----

    public sealed record PersonV0(int Id, string Name);

    public sealed record Person(int Id, string FirstName, string LastName);

    [JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
    [JsonSerializable(typeof(Person))]
    [JsonSerializable(typeof(PersonV0))]
    [JsonSerializable(typeof(Memo))]
    [JsonSerializable(typeof(Memo[]))]
    [JsonSerializable(typeof(SyncBatch<TaskRow, Guid>))]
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

    // ---- Write a query ----

    public sealed record Post(int Id, IReadOnlyList<string> Tags);

    public sealed record TagLine(string Tag, int Posts);

    public sealed record Hit(string Kind, string Title);

    [Fact]
    public async Task Write_a_query_over_a_list_of_the_row_and_over_two_queries()
    {
        await using var db = new LiveDb();
        var posts = db.AddCollection(new CollectionOptions<Post, int>("posts", p => p.Id));
        var projects = db.AddCollection(new CollectionOptions<User, int>("projects", p => p.Id));
        var tasks = db.AddCollection(new CollectionOptions<Todo, int>("tasks", t => t.Id));
        var search = db.CreateParameter("a");
        var tags = from p in posts
                   from tag in p.Tags
                   group p by tag into g
                   orderby g.Count descending
                   select new TagLine(g.Key, g.Count);
        var found = projects.OrderBy(p => p.Name).Select(p => new Hit("Project", p.Name))
            .Concat(tasks.Select(t => new Hit("Task", t.Title)))
            .Where(search, (hit, text) => hit.Title.Contains(text, StringComparison.OrdinalIgnoreCase));
        using var tagView = tags.Observe();
        using var foundView = found.Observe();

        posts.InsertRange([new(1, ["net", "db"]), new(2, ["db"])]);
        Assert.Equal([new TagLine("db", 2), new TagLine("net", 1)], tagView.Rows);
        posts.Update(1, p => p with { Tags = ["net"] });
        posts.Update(2, p => p with { Tags = ["net", "db"] });
        Assert.Equal([new TagLine("net", 2), new TagLine("db", 1)], tagView.Rows);

        tasks.Insert(new(1, "Paint"));
        projects.InsertRange([new(1, "Garden"), new(2, "Attic"), new(3, "Roof")]);
        Assert.Equal([new Hit("Project", "Attic"), new Hit("Project", "Garden"), new Hit("Task", "Paint")], foundView.Rows);
        search.Value = "pa";
        Assert.Equal([new Hit("Task", "Paint")], foundView.Rows);
    }

    // ---- Resolve a conflict ----

    public sealed record Memo(Guid Id, string Title, string Text, string Version);

    private static QueryCollectionOptions<Memo, Guid> Memos(HttpClient http, Func<LiveConflict<Memo, Guid>, CancellationToken, Task<ConflictResolution<Memo>>> onConflict) => new()
    {
        Name = "memos",
        Key = n => n.Id,
        PersistWith = AppJson.Default.Memo,
        Fetch = async ct => await http.GetFromJsonAsync("api/memos", AppJson.Default.MemoArray, ct),
        VersionTag = n => n.Version,
        OnUpdate = async (m, ct) =>
        {
            foreach (var mutation in m.Mutations)
            {
                using var request = new HttpRequestMessage(HttpMethod.Put, $"api/memos/{mutation.Key}");
                request.Content = JsonContent.Create(mutation.Modified!, AppJson.Default.Memo);
                request.Headers.IfMatch.Add(new($"\"{mutation.VersionTag}\""));
                request.Headers.Add("Idempotency-Key", $"{m.Transaction.Id}/{mutation.Key}");
                using var answer = await http.SendAsync(request, ct);
                answer.EnsureSuccessStatusCode();   // 412: OnConflict decides
                m.Confirm((await answer.Content.ReadFromJsonAsync(AppJson.Default.Memo, ct))!);
            }
        },
        OnConflict = onConflict,
    };

    private static Task<ConflictResolution<Memo>> MergeOrAsk(LiveConflict<Memo, Guid> conflict, CancellationToken cancellationToken)
    {
        if (conflict is not { Kind: MutationKind.Update, IsDeletedOnServer: false })
            return Task.FromResult(conflict.DeferToUser());
        var (before, mine, theirs) = (conflict.Base!, conflict.Local!, conflict.Server!);
        // Both changed the same field: only the user can choose.
        if (BothChanged(m => m.Title) || BothChanged(m => m.Text))
            return Task.FromResult(conflict.DeferToUser());
        // The row of the server, with the fields that the user changed.
        return Task.FromResult(conflict.Merge(theirs with
        {
            Title = mine.Title == before.Title ? theirs.Title : mine.Title,
            Text = mine.Text == before.Text ? theirs.Text : mine.Text,
        }));

        bool BothChanged(Func<Memo, string> field) => field(mine) != field(before) && field(theirs) != field(before);
    }

    private sealed class MemoApi : HttpMessageHandler
    {
        public Dictionary<Guid, Memo> Rows { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
                return new(HttpStatusCode.OK) { Content = JsonContent.Create([.. Rows.Values], AppJson.Default.MemoArray) };
            var row = (await request.Content!.ReadFromJsonAsync(AppJson.Default.Memo, cancellationToken))!;
            if (request.Headers.IfMatch.Single().Tag != $"\"{Rows[row.Id].Version}\"")
                return new(HttpStatusCode.PreconditionFailed);
            Rows[row.Id] = row = row with { Version = Guid.NewGuid().ToString() };
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(row, AppJson.Default.Memo) };
        }
    }

    [Fact]
    public async Task Resolve_a_conflict()
    {
        var api = new MemoApi();
        var id = Guid.NewGuid();
        api.Rows[id] = new(id, "a", "a", "1");
        await using var db = new LiveDb();
        var memos = db.AddCollection(Memos(new(api) { BaseAddress = new("http://localhost") }, MergeOrAsk));
        await memos.PreloadAsync(Wait.Token).Soon();

        api.Rows[id] = new(id, "a", "theirs", "2");
        await memos.Update(id, n => n with { Title = "mine" }).Persisted.Soon();
        Assert.Equal(("mine", "theirs"), (api.Rows[id].Title, api.Rows[id].Text));

        await memos.RefreshAsync(Wait.Token).Soon();
        api.Rows[id] = api.Rows[id] with { Title = "their title", Version = "3" };
        await memos.Update(id, n => n with { Text = "my text" }).Persisted.Soon();
        Assert.Equal(("their title", "my text"), (api.Rows[id].Title, api.Rows[id].Text));

        // Both changed the text: the user decides, in the component of the guide.
        await using var context = new BunitContext();
        var component = context.Render<GuideConflicts>(p => p.Add(c => c.Notes, memos));
        api.Rows[id] = api.Rows[id] with { Title = "theirs", Text = "theirs", Version = "4" };
        var tx = memos.Update(id, n => n with { Title = "last", Text = "last" });
        await component.WaitForElementAsync("button");
        Assert.Contains("You wrote \"last\", and somebody else \"theirs\".", component.Find("p").TextContent, StringComparison.Ordinal);
        await component.Find("button").ClickAsync(new());
        await tx.Persisted.Soon();
        Assert.Equal(("last", "last"), (api.Rows[id].Title, api.Rows[id].Text));
        await component.WaitForStateAsync(() => component.FindAll("p").Count == 0);
    }

    // ---- Search and page ----

    public sealed record TaskRow(Guid Id, Guid ProjectId, string Title);

    [Fact]
    public async Task Search_and_page()
    {
        await using var db = new LiveDb();
        var tasks = db.AddCollection(new CollectionOptions<TaskRow, Guid>("tasks", t => t.Id));
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        tasks.InsertRange(Enumerable.Range(10, 50).Select(i => new TaskRow(Guid.NewGuid(), a, $"task {i}")));
        tasks.Insert(new(Guid.NewGuid(), b, "other"));
        await using var context = new BunitContext();
        var component = context.Render<GuideSearch>(p => p.Add(c => c.Tasks, tasks).Add(c => c.ProjectId, a));
        Assert.Equal(("50 tasks", 20, "task 10"), Shown());
        await component.Find("button").ClickAsync(new());
        Assert.Equal(("50 tasks", 20, "task 30"), Shown());
        await component.Find("input").InputAsync("TASK 5");
        Assert.Equal(("10 tasks", 10, "task 50"), Shown());
        component.Render(p => p.Add(c => c.ProjectId, b));
        Assert.Equal(("1 tasks", 1, "other"), Shown());
        tasks.Insert(new(Guid.NewGuid(), b, "new"));
        await component.WaitForStateAsync(() => Shown() == ("2 tasks", 2, "new"));

        (string, int, string) Shown() =>
            (component.Find("p").TextContent, component.FindAll("li").Count, component.Find("li").TextContent);
    }

    // ---- Show a count or a sum ----

    public sealed record Job(int Id, string Title, bool Done, DateOnly Due, decimal Hours);

    private sealed class Numbers : LiveComponentBase
    {
        private LiveValue<int> _count = default!;
        private LiveValue<bool> _late = default!;
        private LiveValue<decimal> _hours = default!;
        private LiveValue<Job?> _next = default!;

        [Microsoft.AspNetCore.Components.Parameter]
        public LiveCollection<Job, int> Jobs { get; set; } = default!;

        protected override void OnInitialized()
        {
            var today = new DateOnly(2027, 1, 15);
            var open = Jobs.Where(t => !t.Done);

            _count = Observe(open.LiveCount());
            _late = Observe(open.Where(t => t.Due < today).LiveAny());
            _hours = Observe(open.LiveSum(t => t.Hours));
            _next = Observe(open.OrderBy(t => t.Due).LiveFirst());
        }

        protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder) =>
            builder.AddContent(0, $"{_count.Value} {_late.Value} {_hours.Value} {_next.Value?.Title}");
    }

    [Fact]
    public async Task Show_a_count_or_a_sum()
    {
        await using var db = new LiveDb();
        var jobs = db.AddCollection(new CollectionOptions<Job, int>("jobs", t => t.Id));
        await using var context = new BunitContext();
        var component = context.Render<Numbers>(p => p.Add(c => c.Jobs, jobs));
        Assert.Equal("0 False 0 ", component.Markup);
        jobs.InsertRange([new(1, "a", false, new(2027, 2, 1), 2), new(2, "b", false, new(2027, 1, 1), 1), new(3, "c", true, new(2026, 1, 1), 8)]);
        await component.WaitForStateAsync(() => component.Markup == "2 True 3 b");
        jobs.Update(2, t => t with { Done = true });
        await component.WaitForStateAsync(() => component.Markup == "1 False 2 a");
    }

    // ---- Load only what changed ----

    [Fact]
    public async Task Load_only_what_changed()
    {
        var asked = new List<string>();
        var row = new TaskRow(Guid.NewGuid(), Guid.NewGuid(), "a");
        using var http = new HttpClient(new Answers(request =>
        {
            asked.Add(request.RequestUri!.PathAndQuery);
            // As an API in ASP.NET Core writes it.
            return new StringContent(asked.Count == 1
                ? $$"""{ "upserts": [{ "id": "{{row.Id}}", "projectId": "{{row.ProjectId}}", "title": "a" }], "deletes": [], "cursor": "17" }"""
                : $$"""{ "upserts": [], "deletes": ["{{row.Id}}"], "cursor": "18" }""");
        }))
        { BaseAddress = new("http://localhost") };
        await using var db = new LiveDb();
        var tasks = db.AddCollection(new DeltaCollectionOptions<TaskRow, Guid>
        {
            Name = "tasks",
            Key = t => t.Id,
            FetchChanges = async (since, ct) => await http.GetFromJsonAsync($"api/tasks/changes?since={since}", AppJson.Default.SyncBatchTaskRowGuid, ct),
            RefetchInterval = TimeSpan.FromMinutes(1),
        });
        await tasks.PreloadAsync(Wait.Token).Soon();
        Assert.Equal([row], tasks.ToList());
        await tasks.RefreshAsync(Wait.Token).Soon();
        Assert.Empty(tasks.ToList());
        Assert.Equal(["/api/tasks/changes?since=", "/api/tasks/changes?since=17"], asked);
    }

    private sealed class Answers(Func<HttpRequestMessage, HttpContent> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = answer(request) });
    }

    // ---- Encrypt what is stored: CodecTests uses it ----

    /// <summary>Encrypts with AES-GCM. A payload is a random nonce, the tag, then the encrypted JSON.</summary>
    public sealed class AesGcmCodec(byte[] key) : ILiveStorageCodec
    {
        private const int Nonce = 12;
        private const int Tag = 16;

        public ValueTask<byte[]> EncodeAsync(ReadOnlyMemory<byte> payload, string context, CancellationToken cancellationToken)
        {
            var stored = new byte[Nonce + Tag + payload.Length];
            var nonce = stored.AsSpan(0, Nonce);
            RandomNumberGenerator.Fill(nonce);
            using var aes = new AesGcm(key, Tag);
            aes.Encrypt(nonce, payload.Span, stored.AsSpan(Nonce + Tag), stored.AsSpan(Nonce, Tag), Encoding.UTF8.GetBytes(context));
            return new(stored);
        }

        public ValueTask<byte[]> DecodeAsync(ReadOnlyMemory<byte> payload, string context, CancellationToken cancellationToken)
        {
            if (payload.Length < Nonce + Tag)
                throw new CryptographicException("The payload is too short.");
            var stored = payload.Span;
            var json = new byte[stored.Length - Nonce - Tag];
            using var aes = new AesGcm(key, Tag);
            aes.Decrypt(stored[..Nonce], stored[(Nonce + Tag)..], stored.Slice(Nonce, Tag), json, Encoding.UTF8.GetBytes(context));
            return new(json);
        }
    }
}
