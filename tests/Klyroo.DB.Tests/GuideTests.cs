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

    [JsonSerializable(typeof(Person))]
    [JsonSerializable(typeof(PersonV0))]
    [JsonSerializable(typeof(Memo))]
    [JsonSerializable(typeof(Memo[]))]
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
