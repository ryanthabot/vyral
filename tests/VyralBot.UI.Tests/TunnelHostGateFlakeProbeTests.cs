using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Api.Services;
using VyralBot.Core.Services.EventBus;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #194 regression probe for the <see cref="TunnelHostGateTests"/>
/// socket-timeout flake under full-suite parallel load.
///
/// The old harness picked its port with a probe-and-release helper
/// (<c>TcpListener</c> on port 0, read the port, stop the listener, then let
/// Kestrel rebind it). Between release and rebind another parallel test could
/// claim the same port, so the server either failed to start or answered on
/// somebody else's socket — the intermittent timeout seen in #177/#184.
///
/// The deterministic contract pinned here is the replacement: start the real
/// embedded server on listener-assigned port 0 and read back the bound port
/// from the server itself. Several servers started concurrently must each get
/// a distinct, answerable port with no probe-and-release window.
/// </summary>
public class TunnelHostGateFlakeProbeTests
{
    private sealed record Harness(WebServerService Server, EventBus Bus, ServiceProvider Services, int Port)
    {
        public async Task DisposeAsync()
        {
            await Server.StopAsync();
            Server.Dispose();
            Bus.Dispose();
            Services.Dispose();
        }
    }

    [Fact]
    public async Task StartAsync_PortZero_BindsEphemeralAndReportsActualPort()
    {
        var harness = await StartHarnessAsync();
        try
        {
            Assert.True(harness.Port > 0, $"server started on port 0 but reports Port={harness.Port}");
            Assert.Equal(harness.Port, harness.Server.Port);
            Assert.True(harness.Server.IsRunning);

            // Ready immediately on return — no sleep/poll needed to first answer.
            Assert.Equal(200, await RawStatusAsync(harness.Port, $"localhost:{harness.Port}", "/webhooks/health"));
            Assert.Equal(403, await RawStatusAsync(harness.Port, "abc123.ngrok-free.app", "/chatfeed/data"));
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Fact]
    public async Task ParallelPortZeroServers_EachGetDistinctAnswerablePort()
    {
        var harnesses = new List<Harness>();
        try
        {
            // Concurrent starts are the parallel-load condition that flaked:
            // with probe-and-release ports two starts could claim one port.
            harnesses.AddRange(await Task.WhenAll(
                Enumerable.Range(0, 4).Select(_ => StartHarnessAsync())));

            var ports = harnesses.Select(h => h.Port).ToList();
            Assert.All(ports, p => Assert.True(p > 0, $"a server reported Port={p}"));
            Assert.Equal(ports.Count, ports.Distinct().Count());

            foreach (var harness in harnesses)
            {
                Assert.Equal(200, await RawStatusAsync(harness.Port, $"localhost:{harness.Port}", "/webhooks/health"));
                Assert.Equal(403, await RawStatusAsync(harness.Port, "abc123.ngrok-free.app", "/chatfeed/data"));
            }
        }
        finally
        {
            foreach (var harness in harnesses)
            {
                await harness.DisposeAsync();
            }
        }
    }

    private static async Task<Harness> StartHarnessAsync()
    {
        var eventBus = new EventBus(NullLogger<EventBus>.Instance);
        var services = new ServiceCollection();
        services.AddSingleton<IEventBus>(eventBus);
        services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(NullLoggerFactory.Instance);
        var provider = services.BuildServiceProvider();

        var server = new WebServerService(NullLogger<WebServerService>.Instance, provider);
        try
        {
            Assert.True(await server.StartAsync(0), "embedded web server failed to start on ephemeral port 0");
            return new Harness(server, eventBus, provider, server.Port);
        }
        catch
        {
            await server.StopAsync();
            server.Dispose();
            eventBus.Dispose();
            provider.Dispose();
            throw;
        }
    }

    private static async Task<int> RawStatusAsync(int port, string host, string path)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
        await using var stream = client.GetStream();

        var request = $"GET {path} HTTP/1.1\r\nHost: {host}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request), timeout.Token);
        await stream.FlushAsync(timeout.Token);

        using var reader = new StreamReader(stream, Encoding.UTF8);
        var statusLine = await reader.ReadLineAsync(timeout.Token);
        Assert.False(string.IsNullOrEmpty(statusLine), $"no HTTP response for {path} Host={host}");
        var parts = statusLine!.Split(' ', 3);
        Assert.True(parts.Length >= 2 && int.TryParse(parts[1], out _), $"unparseable status line: {statusLine}");
        return int.Parse(parts[1]);
    }
}
