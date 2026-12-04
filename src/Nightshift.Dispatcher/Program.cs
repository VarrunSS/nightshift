using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Nightshift.Core.Config;
using Nightshift.Dispatcher;

// Nightshift.Dispatcher: claims shifts from the queue and runs them (docs/design.md, "Dispatcher").
var builder = Host.CreateApplicationBuilder(args);
try
{
    builder.Services.AddDispatcher(builder.Configuration, builder.Environment);
}
catch (PlatformConfigException e)
{
    await Console.Error.WriteLineAsync($"cannot start: {e.Message}");
    return 2;
}
catch (InvalidOperationException e)
{
    await Console.Error.WriteLineAsync($"cannot start: {e.Message}");
    return 2;
}

await builder.Build().RunAsync();
return 0;
