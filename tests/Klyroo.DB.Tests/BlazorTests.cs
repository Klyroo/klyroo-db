using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;

namespace Klyroo.DB.Tests;

public class BlazorTests : BunitContext
{
    private readonly LiveDb _db = new();
    private readonly LiveCollection<Todo, int> _todos;

    public BlazorTests() => _todos = _db.AddCollection(new CollectionOptions<Todo, int>("todos", t => t.Id));

    [Fact]
    public async Task KlyLive_shows_each_state()
    {
        var hold = new TaskCompletionSource();
        var server = new FakeServer { Before = r => r == "fetch" ? hold.Task : Task.CompletedTask };
        var remote = _db.AddCollection(server.Collection("remote"));
        var component = Render<KlyLive<Todo>>(p => p
            .Add(c => c.Query, remote)
            .Add(c => c.Loading, "loading")
            .Add(c => c.Empty, "empty")
            .Add(c => c.Failed, e => e.Message)
            .Add(c => c.ChildContent, rows => string.Join(",", rows.Select(t => t.Title))));
        component.MarkupMatches("loading");
        hold.SetResult();
        await component.WaitForStateAsync(() => component.Markup == "empty");
        await Task.Run(() => remote.Insert(new(1, "a")), Wait.Token);
        await component.WaitForStateAsync(() => component.Markup == "a");

        var broken = _db.AddCollection(new QueryCollectionOptions<Todo, int> { Name = "broken", Key = t => t.Id, Retries = 0, Fetch = _ => throw new IOException("down") });
        component.Render(p => p.Add(c => c.Query, broken));
        await component.WaitForStateAsync(() => component.Markup == "down");
    }

    [Fact]
    public async Task A_component_follows_its_query_until_it_is_removed()
    {
        _todos.InsertRange([new(1, "a"), new(2, "b", Done: true)]);
        Services.AddSingleton(_db);
        var component = Render<TodoCount>(p => p.Add(c => c.Done, false));
        component.MarkupMatches("a");
        component.Render(p => p.Add(c => c.Done, true));
        component.MarkupMatches("b");
        _todos.Update(1, t => t with { Done = true });
        await component.WaitForStateAsync(() => component.Markup == "ab");
        await DisposeComponentsAsync();
        var renders = component.RenderCount;
        _todos.Insert(new(3, "c", Done: true));
        await Task.Delay(20, Wait.Token);
        Assert.Equal(renders, component.RenderCount);
    }

    [Fact]
    public async Task Changes_that_come_during_a_render_make_one_more()
    {
        var renders = 0;
        var hold = new TaskCompletionSource();
        using var scope = new LiveScope(() => { Interlocked.Increment(ref renders); return hold.Task; });
        scope.Observe(_todos);
        _todos.Insert(new(-1, ""));
        await Wait.Until(() => renders == 1);
        for (var i = 0; i < 100; i++)
            _todos.Insert(new(i, ""));
        hold.SetResult();
        await Wait.Until(() => renders == 2);
        await Task.Delay(20, Wait.Token);
        Assert.Equal(2, renders);
        _todos.Insert(new(1000, ""));
        await Wait.Until(() => renders == 3);
        scope.Dispose();
        _todos.Insert(new(1001, ""));
        await Task.Delay(20, Wait.Token);
        Assert.Equal(3, renders);
        Assert.Throws<ObjectDisposedException>(() => scope.Observe(_todos));
    }

    [Fact]
    public async Task Each_scope_has_its_database()
    {
        var services = new ServiceCollection().AddLogging().AddKlyrooDB<AppDb>((_, options) => options.MaxRetryDelay = TimeSpan.FromSeconds(1));
        await using var provider = services.BuildServiceProvider();
        await using var one = provider.CreateAsyncScope();
        await using var two = provider.CreateAsyncScope();
        var db = one.ServiceProvider.GetRequiredService<AppDb>();
        Assert.Same(db, one.ServiceProvider.GetRequiredService<AppDb>());
        Assert.NotSame(db, two.ServiceProvider.GetRequiredService<AppDb>());
        Assert.Equal(TimeSpan.FromSeconds(1), db.Settings.MaxRetryDelay);
    }

    private sealed class AppDb(LiveDbOptions options) : LiveDb(options)
    {
        public LiveDbOptions Settings { get; } = options;
    }

    private sealed class TodoCount : LiveComponentBase
    {
        private LiveView<Todo>? _view;

        [Inject] private LiveDb Db { get; set; } = default!;

        [Parameter] public bool Done { get; set; }

        protected override void OnParametersSet()
        {
            var done = Done;
            Observe(ref _view, ((LiveCollection<Todo, int>)Db.Collections["todos"]).Where(t => t.Done == done));
        }

        protected override void BuildRenderTree(RenderTreeBuilder builder) => builder.AddContent(0, string.Concat(_view!.Rows.Select(t => t.Title)));
    }
}
