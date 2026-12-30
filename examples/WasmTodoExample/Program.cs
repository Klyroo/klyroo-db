using Klyroo.DB;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Microsoft.JSInterop;
using WasmTodoExample;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.Services.AddScoped(_ => new HttpClient { BaseAddress = new(builder.HostEnvironment.BaseAddress) });
builder.Services.AddKlyrooDB<AppDb>((services, options) =>
    options.Storage = new BrowserLiveStorage(services.GetRequiredService<IJSRuntime>(), "wasm-todo-example"));
await builder.Build().RunAsync();
