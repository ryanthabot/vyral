using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Data;
using VyralBot.Data.Entities;
using VyralBot.UI.ViewModels;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Behavioural pin (issue #111, held follow-up from #27): selecting the
/// TikTok card while TikTok is NOT connected must leave both TikTok setup
/// surfaces closed (<c>ShowTikTokSetup</c> / <c>ShowTikTokConnection</c>
/// stay false — the wizard is a dead end) and set the coming-soon
/// <c>StatusMessage</c>. The pre-existing pin in
/// <see cref="TikTokComingSoonHonestyTests"/> is source-only (the message
/// strings exist in the file, the view binds StatusMessage); opening the
/// wizard or dropping the assignment would still pass it. These tests
/// invoke the real private <c>SelectTikTokAsync</c>. The view model is
/// created without its constructor: only <c>_logger</c> and
/// <c>_dataService</c> are populated, because the full constructor demands
/// every platform service plus four web-setup view models.
/// </summary>
public class PlatformsTikTokSelectTests
{
    /// <summary>IDataService proxy: GetPlatformByNameAsync returns the supplied platform; everything else returns defaults.</summary>
    private class DataServiceProxy : DispatchProxy
    {
        public Platform? PlatformToReturn { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IDataService.GetPlatformByNameAsync))
            {
                return Task.FromResult(PlatformToReturn);
            }

            return DefaultFor(targetMethod?.ReturnType);
        }

        private static object? DefaultFor(Type? returnType)
        {
            if (returnType == null) return null;
            if (returnType == typeof(Task)) return Task.CompletedTask;
            if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var resultType = returnType.GetGenericArguments()[0];
                return typeof(PlatformsTikTokSelectTests)
                    .GetMethod(nameof(MakeCompleted), BindingFlags.NonPublic | BindingFlags.Static)!
                    .MakeGenericMethod(resultType)
                    .Invoke(null, null);
            }

            return returnType.IsValueType ? Activator.CreateInstance(returnType) : null;
        }

        private static Task<T?> MakeCompleted<T>() => Task.FromResult<T?>(default);
    }

    private static PlatformsViewModel CreateViewModel(Platform? tiktokPlatform)
    {
        var dataService = DispatchProxy.Create<IDataService, DataServiceProxy>();
        ((DataServiceProxy)(object)dataService).PlatformToReturn = tiktokPlatform;

        var vm = (PlatformsViewModel)RuntimeHelpers.GetUninitializedObject(typeof(PlatformsViewModel));
        SetField(vm, "_logger", NullLogger<PlatformsViewModel>.Instance);
        SetField(vm, "_dataService", dataService);
        return vm;
    }

    private static void SetField(object target, string name, object? value)
    {
        var field = target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Field {name} moved — update the #111 tests");
        field.SetValue(target, value);
    }

    private static async Task InvokeSelectTikTokAsync(PlatformsViewModel vm)
    {
        var method = typeof(PlatformsViewModel).GetMethod(
                "SelectTikTokAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("SelectTikTokAsync moved — update the #111 tests");
        var task = (Task)method.Invoke(vm, null)!;
        await task;
    }

    [Fact]
    public async Task SelectTikTok_WhileDisconnected_ShowsComingSoonAndOpensNothing()
    {
        var vm = CreateViewModel(tiktokPlatform: null);

        await InvokeSelectTikTokAsync(vm);

        Assert.False(vm.ShowTikTokSetup,
            "TikTok setup wizard must stay closed while TikTok is not connected (coming-soon stub).");
        Assert.False(vm.ShowTikTokConnection,
            "TikTok connection surface must stay closed while TikTok is not connected.");
        Assert.Contains("TikTok integration is coming soon", vm.StatusMessage);
        Assert.Contains("chat is not available yet", vm.StatusMessage);
    }

    [Fact]
    public async Task SelectTikTok_WhilePlatformRowDisconnected_ShowsComingSoonAndOpensNothing()
    {
        // A persisted-but-disconnected TikTok row must behave exactly like
        // no row: Status == "Connected" is the only way past the stub.
        var vm = CreateViewModel(new Platform { Name = "TikTok", Status = "Disconnected" });

        await InvokeSelectTikTokAsync(vm);

        Assert.False(vm.ShowTikTokSetup);
        Assert.False(vm.ShowTikTokConnection);
        Assert.Contains("TikTok integration is coming soon", vm.StatusMessage);
    }
}
