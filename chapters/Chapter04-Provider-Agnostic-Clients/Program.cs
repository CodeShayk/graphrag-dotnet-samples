// Chapter 4 lab: keyed, middleware-wrapped IChatClient registrations.
//   dotnet run --project chapters/Chapter04-Provider-Agnostic-Clients -- cache
//   dotnet run --project chapters/Chapter04-Provider-Agnostic-Clients -- swap
using System.Reflection;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Labs;
using Contoso.Atlas.Labs.Chapter04;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

var builder = Host.CreateApplicationBuilder(args);
builder.Configuration.AddUserSecrets(Assembly.GetExecutingAssembly(), optional: true);   // hosted-provider keys only

builder.Services.AddAtlasLlm(builder.Configuration);
builder.Services.AddSingleton<StructuredCaller>();

// The lab's counting layer sits innermost: a handler under the "ollama" HTTP client, so it counts only the
// requests that actually reach Ollama. Cache hits never get this far.
builder.Services.AddSingleton<ModelCallCounter>();
builder.Services.AddTransient<CountingHandler>();
builder.Services.AddHttpClient("ollama").AddHttpMessageHandler<CountingHandler>();

using var host = builder.Build();
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

try
{
    host.Services.GetRequiredService<IStartupValidator>().Validate();   // ValidateOnStart for every Atlas:Llm:<key>
}
catch (Exception ex) when (ex is OptionsValidationException or AggregateException)
{
    var failures = ex is AggregateException all ? all.InnerExceptions.Select(e => e.Message) : [ex.Message];
    foreach (var failure in failures) Console.Error.WriteLine(failure);
    Console.Error.WriteLine("Set each client's digest, for example Atlas__Llm__extraction__Digest, to the first 12 hex " +
                            "characters of the FROM blob in `ollama show --modelfile <model>` (Chapter 3).");
    return 2;
}

return await ClientsLab.RunAsync(host.Services, args, cts.Token);
