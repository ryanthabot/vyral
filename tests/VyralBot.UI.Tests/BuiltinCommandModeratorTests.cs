using Microsoft.Extensions.DependencyInjection;
using VyralBot.Core.Services.Commands;
using VyralBot.Data.Entities;
using VyralBot.Workflows.Models;
using VyralBot.Workflows.Nodes;
using Xunit;
using ExecutionContext = VyralBot.Workflows.Runtime.ExecutionContext;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #174 item 2: <see cref="BuiltinCommandNode"/> moderator derivation.
/// The node must align with the #146 hardening in
/// WorkflowTriggerService.TryAllowPermission: seeded identity is
/// authoritative (decoded "userRoles" only), an unseeded Discord context
/// fails closed, and the "isModerator" variable is honored ONLY on the
/// legacy unseeded non-Discord path. A supplied isModerator=true alone
/// must never grant moderator standing on seeded or Discord contexts.
/// </summary>
public class BuiltinCommandModeratorTests
{
    private static async Task<bool> RunIsModeratorAsync(
        string platform, Dictionary<string, string> variables)
    {
        var fake = new FakeCommandService();
        var services = new ServiceCollection();
        services.AddSingleton<ICommandService>(fake);
        await using var provider = services.BuildServiceProvider();

        var ctx = new ExecutionContext(provider)
        {
            Platform = platform,
            Username = "alice",
            Channel = "general"
        };
        foreach (var pair in variables)
        {
            ctx.Variables[pair.Key] = pair.Value;
        }

        var node = new WorkflowNode
        {
            Id = "n1",
            Type = "builtin",
            Config = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Name"] = "poll",
                ["Args"] = "start"
            }
        };

        var result = await new BuiltinCommandNode().ExecuteAsync(node, ctx);
        Assert.True(result.Succeeded, result.Error);
        Assert.NotNull(fake.LastContext);
        return fake.LastContext!.IsModerator;
    }

    [Fact]
    public async Task SeededEmpty_IsModeratorVariableTrue_DoesNotGrant()
    {
        // Seeded (flag "true", empty roles): the decoded roles are
        // authoritative — a stray/set isModerator=true must not grant.
        var isModerator = await RunIsModeratorAsync("Discord",
            new Dictionary<string, string>
            {
                ["userRoles"] = string.Empty,
                ["userRolesSeeded"] = "true",
                ["isModerator"] = "true"
            });
        Assert.False(isModerator);
    }

    [Fact]
    public async Task SeededModeratorRole_IsModeratorVariableFalse_StillGrants()
    {
        // Seeded moderator role wins even when the variable disagrees.
        var isModerator = await RunIsModeratorAsync("Discord",
            new Dictionary<string, string>
            {
                ["userRoles"] = "moderator",
                ["userRolesSeeded"] = "true",
                ["isModerator"] = "false"
            });
        Assert.True(isModerator);
    }

    [Fact]
    public async Task UnseededDiscord_IsModeratorVariableTrue_FailsClosed()
    {
        // BuildContext's unseeded shape on Discord (flag "false"): fail
        // closed — the variable alone cannot satisfy a moderator check.
        var isModerator = await RunIsModeratorAsync("Discord",
            new Dictionary<string, string>
            {
                ["userRoles"] = string.Empty,
                ["userRolesSeeded"] = "false",
                ["isModerator"] = "true"
            });
        Assert.False(isModerator);
    }

    [Fact]
    public async Task LegacyNoFlag_UserRolesPresentEmpty_IsModeratorVariableTrue_DeniedByRoles()
    {
        // Legacy context without the flag: a PRESENT "userRoles" variable
        // counts as seeded (TryAllowPermission rule), so seeded-empty
        // roles deny regardless of the isModerator variable.
        var isModerator = await RunIsModeratorAsync("Twitch",
            new Dictionary<string, string>
            {
                ["userRoles"] = string.Empty,
                ["isModerator"] = "true"
            });
        Assert.False(isModerator);
    }

    [Fact]
    public async Task LegacyNoFlag_NoUserRoles_IsModeratorVariableTrue_NonDiscord_Honored()
    {
        // Legacy unseeded non-Discord path (no flag, no userRoles
        // variable): the isModerator variable is honored, exactly as
        // TryAllowPermission's legacy path (#146 semantics preserved).
        var isModerator = await RunIsModeratorAsync("Twitch",
            new Dictionary<string, string>
            {
                ["isModerator"] = "true"
            });
        Assert.True(isModerator);
    }

    [Fact]
    public async Task LegacyNoFlag_NoUserRoles_IsModeratorVariableTrue_Discord_FailsClosed()
    {
        // Same legacy shape on Discord: fail closed — a hand-built
        // Discord context cannot grant moderator via the variable alone.
        var isModerator = await RunIsModeratorAsync("Discord",
            new Dictionary<string, string>
            {
                ["isModerator"] = "true"
            });
        Assert.False(isModerator);
    }

    [Fact]
    public async Task LegacyNoFlag_ModeratorRole_NoVariable_Grants()
    {
        // Legacy context with a present moderator role list (no flag, no
        // isModerator variable) still grants via decoded membership.
        var isModerator = await RunIsModeratorAsync("Twitch",
            new Dictionary<string, string>
            {
                ["userRoles"] = "moderator"
            });
        Assert.True(isModerator);
    }

    /// <summary>Captures the CommandContext the builtin node builds; always replies "ok".</summary>
    private sealed class FakeCommandService : ICommandService
    {
        public CommandContext? LastContext { get; private set; }
        public string? LastMessage { get; private set; }

        public Task InitializeAsync() => Task.CompletedTask;

        public Task<bool> RegisterCommandAsync(Command command) => Task.FromResult(true);

        public Task<string?> ExecuteAsync(string message, CommandContext context, string? discordBotId = null)
        {
            LastMessage = message;
            LastContext = context;
            return Task.FromResult<string?>("ok");
        }

        public Task<IEnumerable<Command>> GetAllCommandsAsync(bool? enabledOnly = null)
            => Task.FromResult<IEnumerable<Command>>(Array.Empty<Command>());

        public Task<Command?> GetCommandByNameAsync(string name) => Task.FromResult<Command?>(null);

        public bool IsCommand(string message) => false;

        public Task<bool> UpdateCommandAsync(Command command) => Task.FromResult(false);

        public Task<bool> DeleteCommandAsync(string id) => Task.FromResult(false);

        public bool HasPermission(CommandContext context, string permission) => false;

        public Task<(bool OnCooldown, int SecondsRemaining)> CheckCooldownAsync(Command command, CommandContext context)
            => Task.FromResult((false, 0));

        public string ParseVariables(string text, CommandContext context) => text;
    }
}
