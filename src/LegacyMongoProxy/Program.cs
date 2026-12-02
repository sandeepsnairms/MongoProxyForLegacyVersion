using LegacyMongoProxy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);
ProxyOptions options = builder.Configuration.GetSection("Proxy").Get<ProxyOptions>() ?? new();
options.Validate();
builder.Services.AddSingleton(options);
builder.Services.AddHostedService<ProxyService>();
await builder.Build().RunAsync();

internal sealed class ProxyService(ProxyOptions options, ILogger<ProxyService> logger) : IHostedService
{
    private ProxyServer? _server;
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _server = new(options, logger);
        _server.Start();
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_server is not null) await _server.DisposeAsync();
    }
}
