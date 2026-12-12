using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Api.Middleware;
using VyralBot.Core.Services.ProcessManagement;
using VyralBot.Data;
using VyralBot.Data.Entities;
using VyralBot.UI.ViewModels;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #166 reproduction / regression tests:
///
/// 1. Tunnel gate trusts Host alone: a request with a loopback Host
///    (localhost / 127.0.0.1 / missing) but carrying forwarding headers
///    (X-Forwarded-For, as ngrok appends, or X-Forwarded-Host/Proto)
///    currently sails through to loopback-only surfaces such as
///    /chatfeed/data. After the fix such a request must be treated as
///    tunneled regardless of Host: only /webhooks/kick and /api (with a
///    safe, non-traversing path) may pass, everything else is 403.
///    Plain loopback requests WITHOUT forwarding headers stay untouched.
///
/// 2. TEST HEALTH (OpenPublicUrlAsync) no-ops unless PublicUrl is set,
///    even though it opens the loopback health URL directly. With the
///    local server running but no tunnel up (PublicUrl empty) the button
///    silently does nothing. After the fix it must fire whenever the
///    local server is running (IsRunning), independent of PublicUrl.
/// </summary>
public class Issue166TunnelForwardedAndTestHealthTests
{
    // ------------------------------------------------------------------
    // (1) TunnelHostGateMiddleware: forwarded requests are tunneled
    //     regardless of a loopback (or missing) Host header.
    // ------------------------------------------------------------------

    private static async Task<(int StatusCode, bool NextCalled, string Body)> InvokeGateAsync(
        string? host,
        string path,
        params (string Name, string Value)[] headers)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = path;
        if (!string.IsNullOrEmpty(host))
        {
            context.Request.Host = new HostString(host);
        }

        foreach (var (name, value) in headers)
        {
            context.Request.Headers[name] = value;
        }

        var bodyStream = new MemoryStream();
        context.Response.Body = bodyStream;

        var nextCalled = false;
        var middleware = new TunnelHostGateMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            NullLogger<TunnelHostGateMiddleware>.Instance);

        await middleware.InvokeAsync(context);

        bodyStream.Position = 0;
        var body = await new StreamReader(bodyStream).ReadToEndAsync();
        return (context.Response.StatusCode, nextCalled, body);
    }

    [Theory]
    // Loopback Host + ngrok-style X-Forwarded-For: currently passes, must 403.
    [InlineData("localhost", "/chatfeed/data", "X-Forwarded-For", "203.0.113.10")]
    [InlineData("localhost:5000", "/songs/queue", "X-Forwarded-For", "203.0.113.10")]
    [InlineData("127.0.0.1", "/chatfeed/data", "X-Forwarded-For", "198.51.100.7, 10.0.0.1")]
    [InlineData("127.0.0.2", "/audio-ws", "X-Forwarded-For", "203.0.113.10")]
    [InlineData("[::1]", "/leaderboard/data", "X-Forwarded-For", "203.0.113.10")]
    // Missing Host + forwarding header: tunneled, not a direct HTTP/1.0 client.
    [InlineData(null, "/chatfeed/data", "X-Forwarded-For", "203.0.113.10")]
    // X-Forwarded-Host / X-Forwarded-Proto also indicate forwarding.
    [InlineData("localhost", "/chatfeed/data", "X-Forwarded-Host", "abc123.ngrok-free.app")]
    [InlineData("127.0.0.1", "/songs/title", "X-Forwarded-Proto", "https")]
    public async Task ForwardedRequest_LoopbackOrMissingHost_DeniedOutsideAllowedBranches(
        string? host, string path, string headerName, string headerValue)
    {
        var (status, nextCalled, body) = await InvokeGateAsync(host, path, (headerName, headerValue));

        Assert.Equal(403, status);
        Assert.False(nextCalled,
            $"forwarded request (Host={host ?? "<missing>"}, {headerName}) to {path} reached the next delegate");
        Assert.Contains("forbidden_host", body);
    }

    [Theory]
    [InlineData("/api/status")]
    [InlineData("/api/version")]
    [InlineData("/webhooks/kick")]
    [InlineData("/webhooks/kick/")]
    public async Task ForwardedRequest_AllowedBranchesWithSafePath_StillPass(string path)
    {
        var (status, nextCalled, _) = await InvokeGateAsync(
            "localhost", path, ("X-Forwarded-For", "203.0.113.10"));

        Assert.True(nextCalled, $"forwarded request to allowed branch {path} should reach its auth middleware");
        Assert.NotEqual(403, status);
    }

    [Theory]
    [InlineData("/api/../chatfeed/data")]
    [InlineData("/api/%2e%2e/chatfeed/data")]
    [InlineData("/webhooks/kick/../sounds/x.mp3")]
    public async Task ForwardedRequest_TraversalOnAllowedBranch_StillRefused(string path)
    {
        var (status, nextCalled, _) = await InvokeGateAsync(
            "localhost", path, ("X-Forwarded-For", "203.0.113.10"));

        Assert.Equal(403, status);
        Assert.False(nextCalled);
    }

    [Theory]
    [InlineData("localhost", "/chatfeed/data")]
    [InlineData("127.0.0.1:5000", "/chatfeed/data")]
    [InlineData(null, "/chatfeed/data")]
    public async Task PlainLoopbackRequest_NoForwardingHeaders_PassesUntouched(string? host, string path)
    {
        var (status, nextCalled, _) = await InvokeGateAsync(host, path);

        Assert.True(nextCalled, $"plain loopback request (Host={host ?? "<missing>"}) must stay unaffected");
        Assert.NotEqual(403, status);
    }

    // ------------------------------------------------------------------
    // (2) TEST HEALTH: fires on IsRunning alone, no PublicUrl needed.
    // ------------------------------------------------------------------

    private sealed class CapturingProcessManager : IProcessManager
    {
        public List<ProcessStartInfo> Captured { get; } = new();

        public Task<Process> StartProcessAsync(ProcessStartInfo startInfo, CancellationToken ct = default)
        {
            lock (Captured) { Captured.Add(startInfo); }
            // The VM ignores the returned Process; hand back an unstarted one
            // rather than actually launching a browser from the test.
            return Task.FromResult(new Process { StartInfo = startInfo });
        }

        public IReadOnlyList<ProcessInfo> GetActiveProcesses() => Array.Empty<ProcessInfo>();
        public Task KillProcessAsync(int processId, CancellationToken ct = default) => Task.CompletedTask;
        public Task KillAllProcessesAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    public class FakeDataHandler : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            return targetMethod?.Name switch
            {
                nameof(IDataService.GetWebServerSettingsAsync) =>
                    Task.FromResult(new WebServerSettings()),
                nameof(IDataService.SaveWebServerSettingsAsync) => Task.CompletedTask,
                _ => throw new NotImplementedException(
                    $"Fake IDataService: '{targetMethod?.Name}' is not needed by these tests."),
            };
        }

        public static IDataService Create() =>
            DispatchProxy.Create<IDataService, FakeDataHandler>();
    }

    private static WebServerSettingsViewModel SettingsVm(CapturingProcessManager manager) =>
        new(NullLogger<WebServerSettingsViewModel>.Instance, FakeDataHandler.Create(), manager,
            coordinatorService: null, ngrokService: null);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task TestHealth_ServerRunningWithoutTunnel_OpensLoopbackHealthUrl(string? publicUrl)
    {
        var manager = new CapturingProcessManager();
        var vm = SettingsVm(manager);
        vm.IsRunning = true;
        vm.PublicUrl = publicUrl;
        vm.Port = 5000;

        await vm.OpenPublicUrlCommand.ExecuteAsync(null);

        var started = Assert.Single(manager.Captured);
        Assert.Equal("http://localhost:5000/webhooks/health", started.FileName);
    }

    [Fact]
    public async Task TestHealth_ServerRunningWithTunnel_OpensLoopbackHealthUrl()
    {
        var manager = new CapturingProcessManager();
        var vm = SettingsVm(manager);
        vm.IsRunning = true;
        vm.PublicUrl = "https://abc123.ngrok-free.app";
        vm.Port = 5123;

        await vm.OpenPublicUrlCommand.ExecuteAsync(null);

        var started = Assert.Single(manager.Captured);
        Assert.Equal("http://localhost:5123/webhooks/health", started.FileName);
    }

    [Fact]
    public async Task TestHealth_ServerNotRunningAndNoTunnel_DoesNotOpen()
    {
        var manager = new CapturingProcessManager();
        var vm = SettingsVm(manager);
        vm.IsRunning = false;
        vm.PublicUrl = null;

        await vm.OpenPublicUrlCommand.ExecuteAsync(null);

        Assert.Empty(manager.Captured);
    }
}
