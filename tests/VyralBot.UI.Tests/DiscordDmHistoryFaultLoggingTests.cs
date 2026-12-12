using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using VyralBot.Data;
using VyralBot.Data.Entities;
using VyralBot.UI.ViewModels;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Behavioural pin (issue #111, held follow-up from #44): the Discord
/// DM-history save in <c>ChatViewModel.SaveDiscordDmMessageSafeAsync</c>
/// (#44) must LOG a faulting <c>IDataService.SaveDiscordDmMessageAsync</c>
/// and never throw to its fire-and-forget callers. The pre-existing pin in
/// <see cref="AsyncFaultContainmentTests"/> is source-only (every
/// SaveDiscordDmMessageAsync call site is awaited); removing the try/catch
/// or the LogError call would still pass it. These tests invoke the real
/// private helper with a faulting data service and assert the log.
/// The view model is created without its constructor: only the two fields
/// the helper touches (<c>_logger</c>, <c>_dataService</c>) are populated,
/// because the full constructor demands the whole chat stack.
/// </summary>
public class DiscordDmHistoryFaultLoggingTests
{
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> _entries = new();

        public bool HasEntryContaining(string text)
            => _entries.Any(e => e.Level >= LogLevel.Warning
                                 && ((e.Exception?.Message.Contains(text) ?? false)
                                     || e.Message.Contains(text)));

        public string Dump()
            => string.Join("\n", _entries.Select(e => $"{e.Level}: {e.Message} [{e.Exception?.Message}]"));

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => _entries.Enqueue((logLevel, formatter(state, exception), exception));

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    }

    /// <summary>IDataService proxy: SaveDiscordDmMessageAsync follows the supplied behaviour; everything else returns defaults.</summary>
    private class DataServiceProxy : DispatchProxy
    {
        public Func<DiscordDmMessage, Task> SaveBehaviour { get; set; } = _ => Task.CompletedTask;
        public DiscordDmMessage? LastSaved { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IDataService.SaveDiscordDmMessageAsync))
            {
                var message = (DiscordDmMessage)args![0]!;
                LastSaved = message;
                return SaveBehaviour(message);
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
                return typeof(DiscordDmHistoryFaultLoggingTests)
                    .GetMethod(nameof(MakeCompleted), BindingFlags.NonPublic | BindingFlags.Static)!
                    .MakeGenericMethod(resultType)
                    .Invoke(null, null);
            }

            return returnType.IsValueType ? Activator.CreateInstance(returnType) : null;
        }

        private static Task<T?> MakeCompleted<T>() => Task.FromResult<T?>(default);
    }

    private static IDataService CreateDataService(Func<DiscordDmMessage, Task> saveBehaviour, out DataServiceProxy proxy)
    {
        var service = DispatchProxy.Create<IDataService, DataServiceProxy>();
        proxy = (DataServiceProxy)(object)service;
        proxy.SaveBehaviour = saveBehaviour;
        return service;
    }

    private static ChatViewModel CreateViewModel(IDataService? dataService, ILogger<ChatViewModel> logger)
    {
        var vm = (ChatViewModel)RuntimeHelpers.GetUninitializedObject(typeof(ChatViewModel));
        SetField(vm, "_logger", logger);
        SetField(vm, "_dataService", dataService);
        return vm;
    }

    private static void SetField(object target, string name, object? value)
    {
        var field = target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Field {name} moved — update the #111 tests");
        field.SetValue(target, value);
    }

    private static async Task InvokeSaveSafeAsync(ChatViewModel vm, DiscordDmMessage message)
    {
        var method = typeof(ChatViewModel).GetMethod(
                "SaveDiscordDmMessageSafeAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("SaveDiscordDmMessageSafeAsync moved — update the #111 tests");
        var task = (Task)method.Invoke(vm, new object[] { message })!;
        await task;
    }

    [Fact]
    public async Task DmHistorySaveFault_IsLoggedAndNeverThrows()
    {
        var logger = new CapturingLogger<ChatViewModel>();
        var dataService = CreateDataService(
            _ => Task.FromException(new InvalidOperationException("dm store exploded")),
            out _);
        var vm = CreateViewModel(dataService, logger);

        // Must complete without throwing (fire-and-forget callers discard it).
        await InvokeSaveSafeAsync(vm, new DiscordDmMessage { Username = "alice", Content = "hi" });

        Assert.True(logger.HasEntryContaining("dm store exploded"),
            "DM-history store fault was not logged. Log so far:\n" + logger.Dump());
        Assert.True(logger.HasEntryContaining("Failed to save Discord DM history message"),
            "DM-history fault lost its log template. Log so far:\n" + logger.Dump());
        Assert.True(logger.HasEntryContaining("alice"),
            "DM-history fault log lost the username. Log so far:\n" + logger.Dump());
    }

    [Fact]
    public async Task DmHistorySaveSuccess_LogsNoErrorAndPersistsMessage()
    {
        var logger = new CapturingLogger<ChatViewModel>();
        var dataService = CreateDataService(_ => Task.CompletedTask, out var proxy);
        var vm = CreateViewModel(dataService, logger);
        var message = new DiscordDmMessage { Username = "bob", Content = "yo", Direction = "Incoming" };

        await InvokeSaveSafeAsync(vm, message);

        Assert.Same(message, proxy.LastSaved);
        Assert.False(logger.HasEntryContaining("Failed to save Discord DM history message"),
            "successful DM-history save must not log an error. Log so far:\n" + logger.Dump());
    }

    [Fact]
    public async Task DmHistorySave_NullDataService_IsSilentNoOp()
    {
        var logger = new CapturingLogger<ChatViewModel>();
        var vm = CreateViewModel(null, logger);

        await InvokeSaveSafeAsync(vm, new DiscordDmMessage { Username = "carol", Content = "hey" });

        Assert.False(logger.HasEntryContaining("Failed to save Discord DM history message"),
            "null data service must be a silent no-op. Log so far:\n" + logger.Dump());
    }
}
