using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.EventBus;
using VyralBot.Data;
using VyralBot.Integrations.Discord;
using VyralBot.Integrations.Twitch.Events;
using VyralBot.UI.Services;
using VyralBot.Workflows.Abstractions;
using VyralBot.Workflows.Models;
using VyralBot.Workflows.Nodes;
using VyralBot.Workflows.Persistence;
using VyralBot.Workflows.Runtime;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #87 reproduction / regression tests for the Discord workflow
/// userRoles contract, one pin per Discord entry point:
///
///  • slash commands (<see cref="WorkflowTriggerService.TryHandleSlashCommand"/>)
///  • component interactions (<see cref="WorkflowTriggerService.TryHandleComponent"/>)
///  • Discord text commands (<see cref="WorkflowTriggerService.TryHandleCommand"/>
///    with the exact arguments ChatViewModel passes for a non-moderator Discord
///    user: badge-derived roles "" and no userId)
///
/// Correct behavior pinned here: a permission option authored on a
/// user-invoked Discord trigger FAILS CLOSED when the invoking user does not
/// hold the required role (seeded-empty AND unseeded); an if_user_has_role
/// condition sees the invoking user's Discord role names + userId; and the
/// per-bot AllowedChannels list gates workflow commands for non-moderators
/// (with allowlisted-channel and moderator-bypass positive controls).
///
/// These tests were written against the pre-fix API and failed 5/5 for the
/// reported reasons (slash/component/text permission fail-open, role
/// condition always false with empty {userRoles}/{userId}, AllowedChannels
/// ignored); the fix carries UserId/RoleNames/ChannelId through the Discord
/// invocation records → bridge → BuildContext seeding.
/// </summary>
public class DiscordWorkflowUserRolesTests
{
    private const string RequiredRole = "StreamTeam";

    // Issue #127: a real Discord role NAME containing the comma delimiter.
    private const string CommaRole = "Team, A";

    [Fact]
    public async Task Slash_PermissionOption_DeniesUserWithoutRequiredRole()
    {
        await using var h = new Harness();
        h.Data.WorkflowRows.Add(SlashWorkflowRow("rolecmd", RequiredRole, "ran"));
        await h.Triggers.StartAsync();

        var reply = new ReplyCapture();
        var claimed = h.Triggers.TryHandleSlashCommand(new WorkflowSlashInvocation
        {
            BotId = "bot1",
            CommandName = "rolecmd",
            Username = "alice",
            UserId = "111",
            RoleNames = Array.Empty<string>(), // seeded, holds no roles
            ChannelName = "general",
            ChannelId = "222",
            GuildName = "Guild",
            Reply = reply.Handler
        });

        Assert.True(claimed);
        // Correct behavior: an ephemeral denial and NO workflow execution.
        // Pre-fix the workflow ran (fail-open) and the "ran" text /
        // completion followup arrived instead of the denial.
        await reply.WaitForSubstringAsync("You are not allowed", TimeSpan.FromSeconds(3));
        Assert.DoesNotContain(reply.Messages, m => m.Contains("ran"));
        Assert.Empty(h.Data.WorkflowExecutions);
    }

    [Fact]
    public async Task Component_PermissionOption_DeniesUserWithoutRequiredRole()
    {
        await using var h = new Harness();
        var workflowId = Guid.NewGuid().ToString("N");
        h.Data.WorkflowRows.Add(ComponentWorkflowRow(workflowId, RequiredRole, "ran"));
        await h.Triggers.StartAsync();

        var reply = new ReplyCapture();
        var claimed = h.Triggers.TryHandleComponent(new WorkflowComponentInteraction
        {
            BotId = "bot1",
            CustomId = $"vyralwf:{workflowId}",
            Username = "alice",
            UserId = "111",
            RoleNames = Array.Empty<string>(),
            ChannelName = "general",
            ChannelId = "222",
            GuildName = "Guild",
            Reply = reply.Handler
        });

        Assert.True(claimed);
        await reply.WaitForSubstringAsync("You are not allowed", TimeSpan.FromSeconds(3));
        Assert.DoesNotContain(reply.Messages, m => m.Contains("ran"));
        Assert.Empty(h.Data.WorkflowExecutions);
    }

    [Fact]
    public async Task TextCommand_PermissionOption_FailsClosed_ForSeededEmptyRoles()
    {
        await using var h = new Harness();
        h.Data.WorkflowRows.Add(TextCommandWorkflowRow("rolecmd", RequiredRole, "ran"));
        await h.Triggers.StartAsync();

        var reply = new ReplyCapture();
        // A non-moderator Discord user holding no roles: the merged role list
        // is seeded-empty (""). A seeded-empty role list must DENY a
        // role-gated workflow — not fail open (pre-fix BuildWorkflowRoleList
        // returned "" and the check treated empty as unseeded → allowed;
        // a badged moderator in the same workflow was paradoxically the only
        // user who could be denied).
        var claimed = h.Triggers.TryHandleCommand(
            "Discord", "alice", "!rolecmd", "general", "bot1",
            reply.Handler, userRoles: string.Empty, discordChannelId: "999");

        Assert.True(claimed);
        await h.AssertNoExecutionWithinAsync(TimeSpan.FromSeconds(1),
            "text permission deny (seeded-empty roles must fail closed, not fail open)");
        Assert.DoesNotContain(h.Twitch.SentMessages, m => m.Contains("ran"));
    }

    [Fact]
    public async Task Slash_RoleCondition_SeesInvokingUsersRoles()
    {
        await using var h = new Harness();
        h.Data.WorkflowRows.Add(RoleBranchSlashWorkflowRow("rolebranch"));
        await h.Triggers.StartAsync();

        var reply = new ReplyCapture();
        var claimed = h.Triggers.TryHandleSlashCommand(new WorkflowSlashInvocation
        {
            BotId = "bot1",
            CommandName = "rolebranch",
            Username = "alice",
            UserId = "12345",
            RoleNames = new[] { RequiredRole },
            ChannelName = "general",
            ChannelId = "222",
            GuildName = "Guild",
            Reply = reply.Handler
        });

        Assert.True(claimed);
        // Seeded roles are authoritative: the true branch runs and the
        // {userRoles}/{userId} variables carry the invocation's identity.
        // (Pre-fix the invocation carried neither, BuildContext seeded "",
        // and the node always took the false branch.)
        var branch = await reply.WaitForAnySubstringAsync(
            new[] { "has-role", "no-role" }, TimeSpan.FromSeconds(3));
        Assert.True(branch.StartsWith("has-role", StringComparison.Ordinal),
            $"Expected the has-role branch for alice (roles=[StreamTeam]); " +
            $"captured replies: [{string.Join(" | ", reply.Messages)}]");
        Assert.Contains("userRoles=[StreamTeam]", branch);
        Assert.Contains("userId=[12345]", branch);
    }

    [Fact]
    public async Task TextCommand_AllowedChannels_BlockNonModOutsideList()
    {
        await using var h = new Harness();
        // Per-bot allowlist: only channel id 111 (per-bot key, see
        // DiscordBotAllowedChannels.ConfigKey). The command below arrives in
        // channel 222 — outside the list — as a non-moderator, mirroring the
        // check CommandService applies to built-in commands via
        // context.DiscordChannelId (pre-fix the workflow path never checked).
        h.Data.ConfigValues[DiscordBotAllowedChannels.ConfigKey("bot1")] = "[\"111\"]";
        h.Data.WorkflowRows.Add(TextCommandWorkflowRow("allowcmd", permission: null, "ran"));
        await h.Triggers.StartAsync();

        var reply = new ReplyCapture();
        var claimed = h.Triggers.TryHandleCommand(
            "Discord", "alice", "!allowcmd", "general", "bot1",
            reply.Handler, userRoles: string.Empty, discordChannelId: "222");

        Assert.True(claimed);
        await h.AssertNoExecutionWithinAsync(TimeSpan.FromSeconds(1),
            "per-bot AllowedChannels must gate workflow text commands for non-mods");
    }

    [Fact]
    public async Task Slash_PermissionOption_FailsClosed_WhenRolesUnseeded()
    {
        await using var h = new Harness();
        h.Data.WorkflowRows.Add(SlashWorkflowRow("rolecmd", RequiredRole, "ran"));
        await h.Triggers.StartAsync();

        var reply = new ReplyCapture();
        // RoleNames omitted (null = unseeded, legacy caller shape): a
        // permission option authored on a user-invoked Discord trigger must
        // FAIL CLOSED, not fall back to the old unseeded fail-open.
        var claimed = h.Triggers.TryHandleSlashCommand(new WorkflowSlashInvocation
        {
            BotId = "bot1",
            CommandName = "rolecmd",
            Username = "alice",
            UserId = "111",
            ChannelName = "general",
            ChannelId = "222",
            GuildName = "Guild",
            Reply = reply.Handler
        });

        Assert.True(claimed);
        await reply.WaitForSubstringAsync("You are not allowed", TimeSpan.FromSeconds(3));
        Assert.Empty(h.Data.WorkflowExecutions);
    }

    // ------------------------------------------------------------------
    // Issue #127 item 1: unseeded (null RoleNames / null userRoles) pins for
    // the remaining Discord entry points, plus the bridge-fallback
    // distinction: the if_user_has_role bridge fallback must NOT rescue a
    // permission option (fail closed), while still serving the role node
    // itself when no permission option is authored (#119 semantics).
    // ------------------------------------------------------------------

    [Fact]
    public async Task Component_PermissionOption_FailsClosed_WhenRolesUnseeded()
    {
        await using var h = new Harness();
        var workflowId = Guid.NewGuid().ToString("N");
        h.Data.WorkflowRows.Add(ComponentWorkflowRow(workflowId, RequiredRole, "ran"));
        await h.Triggers.StartAsync();

        var reply = new ReplyCapture();
        // RoleNames omitted (null = unseeded, legacy caller shape via the
        // bridge): a permission-gated component must fail closed.
        var claimed = h.Triggers.TryHandleComponent(new WorkflowComponentInteraction
        {
            BotId = "bot1",
            CustomId = $"vyralwf:{workflowId}",
            Username = "alice",
            UserId = "111",
            ChannelName = "general",
            ChannelId = "222",
            GuildName = "Guild",
            Reply = reply.Handler
        });

        Assert.True(claimed);
        await reply.WaitForSubstringAsync("You are not allowed", TimeSpan.FromSeconds(3));
        Assert.Empty(h.Data.WorkflowExecutions);
    }

    [Fact]
    public async Task Text_PermissionOption_FailsClosed_WhenRolesUnseeded()
    {
        await using var h = new Harness();
        h.Data.WorkflowRows.Add(TextCommandWorkflowRow("rolecmd", RequiredRole, "ran"));
        await h.Triggers.StartAsync();

        var reply = new ReplyCapture();
        // userRoles omitted (null = unseeded): a permission-gated Discord
        // text command must fail closed, not take the legacy fail-open.
        var claimed = h.Triggers.TryHandleCommand(
            "Discord", "alice", "!rolecmd", "general", "bot1",
            reply.Handler, userRoles: null, discordChannelId: "999");

        Assert.True(claimed);
        await h.AssertNoExecutionWithinAsync(TimeSpan.FromSeconds(1),
            "text permission deny (unseeded Discord invocation must fail closed)");
    }

    [Fact]
    public async Task Slash_UnseededPermission_FailsClosed_EvenWhenBridgeWouldGrantRole()
    {
        await using var h = new Harness();
        // Permission-gated workflow whose entry node is if_user_has_role:
        // the harness bridge answers TRUE for StreamTeam for any user, so a
        // bridge fallback consulted for the permission option would let
        // alice through to the has-role branch. The permission option must
        // fail closed on seeded-ness alone — unseeded means denied.
        h.Data.WorkflowRows.Add(RoleBranchSlashWorkflowRow("rolebranch", RequiredRole, RequiredRole));
        await h.Triggers.StartAsync();

        var reply = new ReplyCapture();
        var claimed = h.Triggers.TryHandleSlashCommand(new WorkflowSlashInvocation
        {
            BotId = "bot1",
            CommandName = "rolebranch",
            Username = "alice",
            UserId = "111",
            // RoleNames omitted = unseeded.
            ChannelName = "general",
            ChannelId = "222",
            GuildName = "Guild",
            Reply = reply.Handler
        });

        Assert.True(claimed);
        await reply.WaitForSubstringAsync("You are not allowed", TimeSpan.FromSeconds(3));
        Assert.DoesNotContain(reply.Messages, m => m.Contains("has-role"));
        Assert.Empty(h.Data.WorkflowExecutions);
    }

    [Fact]
    public async Task Slash_UnseededRoleCondition_StillFallsBackToBridge_WithoutPermissionOption()
    {
        await using var h = new Harness();
        // No permission option authored: an unseeded invocation's
        // if_user_has_role node keeps the #119 bridge fallback (the
        // harness bridge grants StreamTeam), so the true branch runs.
        h.Data.WorkflowRows.Add(RoleBranchSlashWorkflowRow("rolebranch"));
        await h.Triggers.StartAsync();

        var reply = new ReplyCapture();
        var claimed = h.Triggers.TryHandleSlashCommand(new WorkflowSlashInvocation
        {
            BotId = "bot1",
            CommandName = "rolebranch",
            Username = "alice",
            UserId = "111",
            // RoleNames omitted = unseeded.
            ChannelName = "general",
            ChannelId = "222",
            GuildName = "Guild",
            Reply = reply.Handler
        });

        Assert.True(claimed);
        var branch = await reply.WaitForAnySubstringAsync(
            new[] { "has-role", "no-role" }, TimeSpan.FromSeconds(3));
        Assert.True(branch.StartsWith("has-role", StringComparison.Ordinal),
            $"Expected the bridge-fallback has-role branch; captured replies: [{string.Join(" | ", reply.Messages)}]");
    }

    // ------------------------------------------------------------------
    // Issue #127 item 2: Discord role names containing a comma. The
    // comma-joined {userRoles} encoding must be delimiter-safe: the exact
    // comma role matches, but neither its fragments nor a fragment
    // "moderator" may satisfy a permission / moderator derivation.
    // ------------------------------------------------------------------

    [Fact]
    public async Task Slash_PermissionOption_AllowsExactCommaContainingRole()
    {
        await using var h = new Harness();
        h.Data.WorkflowRows.Add(SlashWorkflowRow("commacmd", CommaRole, "ran"));
        await h.Triggers.StartAsync();

        var reply = new ReplyCapture();
        var claimed = h.Triggers.TryHandleSlashCommand(new WorkflowSlashInvocation
        {
            BotId = "bot1",
            CommandName = "commacmd",
            Username = "alice",
            UserId = "111",
            RoleNames = new[] { CommaRole },
            ChannelName = "general",
            ChannelId = "222",
            GuildName = "Guild",
            Reply = reply.Handler
        });

        Assert.True(claimed);
        await reply.WaitForSubstringAsync("ran", TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task Slash_PermissionOption_DeniesFragmentOfCommaContainingRole()
    {
        await using var h = new Harness();
        // Required role is only the fragment before the comma: holding the
        // single role "Team, A" must NOT satisfy it.
        h.Data.WorkflowRows.Add(SlashWorkflowRow("fragcmd", "Team", "ran"));
        await h.Triggers.StartAsync();

        var reply = new ReplyCapture();
        var claimed = h.Triggers.TryHandleSlashCommand(new WorkflowSlashInvocation
        {
            BotId = "bot1",
            CommandName = "fragcmd",
            Username = "alice",
            UserId = "111",
            RoleNames = new[] { CommaRole },
            ChannelName = "general",
            ChannelId = "222",
            GuildName = "Guild",
            Reply = reply.Handler
        });

        Assert.True(claimed);
        await reply.WaitForSubstringAsync("You are not allowed", TimeSpan.FromSeconds(3));
        Assert.Empty(h.Data.WorkflowExecutions);
    }

    [Fact]
    public async Task Slash_ModeratorPermission_DeniesCommaFragmentModeratorRole()
    {
        await using var h = new Harness();
        h.Data.WorkflowRows.Add(SlashWorkflowRow("modcmd", "Moderator", "ran"));
        await h.Triggers.StartAsync();

        var reply = new ReplyCapture();
        // One role literally named "x,moderator": its post-comma fragment
        // must not count as the moderator badge.
        var claimed = h.Triggers.TryHandleSlashCommand(new WorkflowSlashInvocation
        {
            BotId = "bot1",
            CommandName = "modcmd",
            Username = "alice",
            UserId = "111",
            RoleNames = new[] { "x,moderator" },
            ChannelName = "general",
            ChannelId = "222",
            GuildName = "Guild",
            Reply = reply.Handler
        });

        Assert.True(claimed);
        await reply.WaitForSubstringAsync("You are not allowed", TimeSpan.FromSeconds(3));
        Assert.Empty(h.Data.WorkflowExecutions);
    }

    [Fact]
    public async Task Slash_RoleCondition_MatchesExactCommaContainingRole()
    {
        await using var h = new Harness();
        h.Data.WorkflowRows.Add(RoleBranchSlashWorkflowRow("commabranch", CommaRole));
        await h.Triggers.StartAsync();

        var reply = new ReplyCapture();
        var claimed = h.Triggers.TryHandleSlashCommand(new WorkflowSlashInvocation
        {
            BotId = "bot1",
            CommandName = "commabranch",
            Username = "alice",
            UserId = "111",
            RoleNames = new[] { CommaRole, "Other" },
            ChannelName = "general",
            ChannelId = "222",
            GuildName = "Guild",
            Reply = reply.Handler
        });

        Assert.True(claimed);
        var branch = await reply.WaitForAnySubstringAsync(
            new[] { "has-role", "no-role" }, TimeSpan.FromSeconds(3));
        Assert.True(branch.StartsWith("has-role", StringComparison.Ordinal),
            $"Expected the has-role branch for the exact comma role; captured replies: [{string.Join(" | ", reply.Messages)}]");
    }

    [Fact]
    public async Task Component_RoleCondition_MatchesExactCommaContainingRole()
    {
        await using var h = new Harness();
        var workflowId = Guid.NewGuid().ToString("N");
        h.Data.WorkflowRows.Add(RoleBranchComponentWorkflowRow(workflowId, CommaRole));
        await h.Triggers.StartAsync();

        var reply = new ReplyCapture();
        var claimed = h.Triggers.TryHandleComponent(new WorkflowComponentInteraction
        {
            BotId = "bot1",
            CustomId = $"vyralwf:{workflowId}",
            Username = "alice",
            UserId = "111",
            RoleNames = new[] { CommaRole },
            ChannelName = "general",
            ChannelId = "222",
            GuildName = "Guild",
            Reply = reply.Handler
        });

        Assert.True(claimed);
        var branch = await reply.WaitForAnySubstringAsync(
            new[] { "has-role", "no-role" }, TimeSpan.FromSeconds(3));
        Assert.True(branch.StartsWith("has-role", StringComparison.Ordinal),
            $"Expected the has-role branch for the exact comma role; captured replies: [{string.Join(" | ", reply.Messages)}]");
    }

    [Fact]
    public async Task Text_PermissionOption_AllowsExactCommaContainingRole()
    {
        await using var h = new Harness();
        h.Data.WorkflowRows.Add(TextCommandWorkflowRow("commacmd", CommaRole, "ran"));
        await h.Triggers.StartAsync();

        // The delimiter-safe encoding of the single role "Team, A" as the
        // (fixed) text-path producer emits it: the comma inside the name is
        // escaped, so the string still parses back to one role.
        var claimed = h.Triggers.TryHandleCommand(
            "Discord", "alice", "!commacmd", "general", "bot1",
            null, userRoles: "Team\\, A", discordChannelId: "999");

        Assert.True(claimed);
        var sent = await h.Twitch.NextSend.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("ran", sent);
    }

    [Fact]
    public async Task Text_AllowedChannels_DoesNotBypass_ForCommaFragmentModeratorRole()
    {
        await using var h = new Harness();
        h.Data.ConfigValues[DiscordBotAllowedChannels.ConfigKey("bot1")] = "[\"111\"]";
        h.Data.WorkflowRows.Add(TextCommandWorkflowRow("allowcmd", permission: null, "ran"));
        await h.Triggers.StartAsync();

        // Channel 222 is NOT allowlisted. The single role "x,moderator"
        // (delimiter-safe encoded) must not bypass the list as a moderator.
        var claimed = h.Triggers.TryHandleCommand(
            "Discord", "alice", "!allowcmd", "general", "bot1",
            null, userRoles: "x\\,moderator", discordChannelId: "222");

        Assert.True(claimed);
        await h.AssertNoExecutionWithinAsync(TimeSpan.FromSeconds(1),
            "comma-fragment moderator must not bypass AllowedChannels");
    }

    [Fact]
    public void UserRolesCodec_RoundTripsCommaAndBackslashRoles()
    {
        var roles = new[] { "Team, A", "x,moderator", @"back\slash", "plain" };
        var encoded = UserRolesCodec.Encode(roles);

        Assert.Equal(@"Team\, A,x\,moderator,back\\slash,plain", encoded);
        Assert.Equal(roles, UserRolesCodec.Decode(encoded));
    }

    [Fact]
    public void UserRolesCodec_DecodesLegacyPlainStringsUnchanged()
    {
        // Badge lists and plain role names written before the escape
        // encoding decode exactly as the old Split(',') did.
        Assert.Equal(new[] { "moderator", "vip" }, UserRolesCodec.Decode("moderator,vip"));
        Assert.Equal(new[] { "StreamTeam" }, UserRolesCodec.Decode("StreamTeam"));
        Assert.Empty(UserRolesCodec.Decode(""));
        Assert.Empty(UserRolesCodec.Decode(null));
        // A backslash before a non-delimiter character is kept literally.
        Assert.Equal(new[] { @"a\b" }, UserRolesCodec.Decode(@"a\b"));
    }

    [Fact]
    public void UserRolesCodec_ContainsRole_RequiresExactDecodedMatch()
    {
        Assert.True(UserRolesCodec.ContainsRole(@"Team\, A,Other", CommaRole));
        Assert.False(UserRolesCodec.ContainsRole(@"Team\, A,Other", "Team"));
        Assert.False(UserRolesCodec.ContainsRole(@"x\,moderator", "moderator"));
        Assert.True(UserRolesCodec.ContainsRole("moderator,vip", "MODERATOR"));
    }

    // ------------------------------------------------------------------
    // Issue #146 item 1: generic comparison operators evaluated on the raw
    // {userRoles} string. collection_contains must split delimiter-safely
    // (codec decode), so the exact comma role matches and neither of its
    // fragments does. contains stays a raw substring test on the ENCODED
    // form (pinned below): authors must use collection_contains /
    // if_user_has_role for exact role membership.
    // ------------------------------------------------------------------

    [Fact]
    public void Comparison_CollectionContains_UsesCodecDecodingForCommaRoles()
    {
        // The exact string the pipeline seeds into {userRoles} for a user
        // holding the roles "Team, A" and "Other".
        var encodedUserRoles = UserRolesCodec.Encode(new[] { CommaRole, "Other" });
        Assert.Equal(@"Team\, A,Other", encodedUserRoles);

        // Exact decoded membership: the comma role itself matches...
        Assert.True(ComparisonNode.EvaluateRule(encodedUserRoles, "collection_contains", CommaRole));
        Assert.True(ComparisonNode.EvaluateRule(encodedUserRoles, "collection_contains", "Other"));
        Assert.False(ComparisonNode.EvaluateRule(encodedUserRoles, "collection_not_contains", CommaRole));
        // ...but neither comma fragment of it does.
        Assert.False(ComparisonNode.EvaluateRule(encodedUserRoles, "collection_contains", "Team"));
        Assert.False(ComparisonNode.EvaluateRule(encodedUserRoles, "collection_contains", "A"));

        // A post-comma fragment "moderator" is not the moderator role.
        var fragmentEncoded = UserRolesCodec.Encode(new[] { "x,moderator" });
        Assert.False(ComparisonNode.EvaluateRule(fragmentEncoded, "collection_contains", "moderator"));
        Assert.True(ComparisonNode.EvaluateRule(fragmentEncoded, "collection_contains", "x,moderator"));
    }

    [Fact]
    public void Comparison_Contains_OnRawUserRoles_IsSubstringOnEncodedForm_Pin()
    {
        // Pinned decided semantics (#146): "contains" is a plain substring
        // test over the raw (encoded) string, NOT membership. The fragment
        // "moderator" matches inside the single role "x,moderator", and the
        // unescaped role name "Team, A" does NOT match its encoded form.
        Assert.True(ComparisonNode.EvaluateRule(@"x\,moderator", "contains", "moderator"));
        Assert.False(ComparisonNode.EvaluateRule(@"Team\, A,Other", "contains", CommaRole));
        Assert.True(ComparisonNode.EvaluateRule(@"Team\, A,Other", "contains", @"Team\, A"));
    }

    // ------------------------------------------------------------------
    // Issue #146 item 2: extra-supplied variables must not override the
    // pipeline-seeded identity / fail-closed permission evaluation. Slash
    // OptionValues flow into BuildContext's `extra` bag, so an invocation
    // carrying isModerator=true (or a forged userRoles/userRolesSeeded)
    // must not let a non-moderator through a Moderator permission option —
    // seeded-empty or unseeded alike.
    // ------------------------------------------------------------------

    [Fact]
    public async Task Slash_ModeratorPermission_DeniesHostileExtraIsModerator_SeededEmpty()
    {
        await using var h = new Harness();
        h.Data.WorkflowRows.Add(SlashWorkflowRow("modcmd", "Moderator", "ran"));
        await h.Triggers.StartAsync();

        var reply = new ReplyCapture();
        var claimed = h.Triggers.TryHandleSlashCommand(new WorkflowSlashInvocation
        {
            BotId = "bot1",
            CommandName = "modcmd",
            Username = "alice",
            UserId = "111",
            RoleNames = Array.Empty<string>(), // seeded, holds no roles
            ChannelName = "general",
            ChannelId = "222",
            GuildName = "Guild",
            OptionValues = new Dictionary<string, string> { ["isModerator"] = "true" },
            Reply = reply.Handler
        });

        Assert.True(claimed);
        await reply.WaitForSubstringAsync("You are not allowed", TimeSpan.FromSeconds(3));
        Assert.DoesNotContain(reply.Messages, m => m.Contains("ran"));
        Assert.Empty(h.Data.WorkflowExecutions);
    }

    [Fact]
    public async Task Slash_ModeratorPermission_FailsClosed_HostileExtraIsModerator_Unseeded()
    {
        await using var h = new Harness();
        h.Data.WorkflowRows.Add(SlashWorkflowRow("modcmd", "Moderator", "ran"));
        await h.Triggers.StartAsync();

        var reply = new ReplyCapture();
        var claimed = h.Triggers.TryHandleSlashCommand(new WorkflowSlashInvocation
        {
            BotId = "bot1",
            CommandName = "modcmd",
            Username = "alice",
            UserId = "111",
            // RoleNames omitted (null = unseeded): fail-closed must win over
            // any supplied isModerator variable.
            ChannelName = "general",
            ChannelId = "222",
            GuildName = "Guild",
            OptionValues = new Dictionary<string, string> { ["isModerator"] = "true" },
            Reply = reply.Handler
        });

        Assert.True(claimed);
        await reply.WaitForSubstringAsync("You are not allowed", TimeSpan.FromSeconds(3));
        Assert.DoesNotContain(reply.Messages, m => m.Contains("ran"));
        Assert.Empty(h.Data.WorkflowExecutions);
    }

    [Fact]
    public async Task Slash_ModeratorPermission_DeniesHostileExtraUserRoles_Unseeded()
    {
        await using var h = new Harness();
        h.Data.WorkflowRows.Add(SlashWorkflowRow("modcmd", "Moderator", "ran"));
        await h.Triggers.StartAsync();

        var reply = new ReplyCapture();
        var claimed = h.Triggers.TryHandleSlashCommand(new WorkflowSlashInvocation
        {
            BotId = "bot1",
            CommandName = "modcmd",
            Username = "alice",
            UserId = "111",
            // RoleNames omitted (null = unseeded): forged identity variables
            // supplied through the extra bag must not manufacture seeding.
            ChannelName = "general",
            ChannelId = "222",
            GuildName = "Guild",
            OptionValues = new Dictionary<string, string>
            {
                ["userRoles"] = "moderator",
                ["userRolesSeeded"] = "true",
                ["isModerator"] = "true"
            },
            Reply = reply.Handler
        });

        Assert.True(claimed);
        await reply.WaitForSubstringAsync("You are not allowed", TimeSpan.FromSeconds(3));
        Assert.DoesNotContain(reply.Messages, m => m.Contains("ran"));
        Assert.Empty(h.Data.WorkflowExecutions);
    }

    // ------------------------------------------------------------------
    // Issue #174 item 1: slash OptionValues colliding with the OTHER
    // BuildContext-seeded base/identity variables (userId, username,
    // platform, channel, message — #146 only protected userRoles /
    // userRolesSeeded / isModerator / isBot) must not override the seeded
    // values. Non-colliding options still flow through.
    // ------------------------------------------------------------------

    [Fact]
    public async Task Slash_HostileOptionNames_DoNotOverrideSeededBaseVariables()
    {
        await using var h = new Harness();
        h.Data.WorkflowRows.Add(SlashWorkflowRow("seedcmd", permission: null,
            "ran userId=[{userId}] username=[{username}] userRoles=[{userRoles}] " +
            "isModerator=[{isModerator}] platform=[{platform}] channel=[{channel}] " +
            "message=[{message}] mood=[{mood}]"));
        await h.Triggers.StartAsync();

        var reply = new ReplyCapture();
        var claimed = h.Triggers.TryHandleSlashCommand(new WorkflowSlashInvocation
        {
            BotId = "bot1",
            CommandName = "seedcmd",
            Username = "alice",
            UserId = "111",
            RoleNames = new[] { RequiredRole },
            ChannelName = "general",
            ChannelId = "222",
            GuildName = "Guild",
            OptionValues = new Dictionary<string, string>
            {
                // Hostile collisions with BuildContext-seeded keys (mixed
                // case included — variables are case-insensitive).
                ["USERID"] = "999",
                ["UserName"] = "mallory",
                ["platform"] = "Fake",
                ["channel"] = "fakechan",
                ["message"] = "fake message",
                ["isModerator"] = "true",
                // Innocent option: must still reach the flow untouched.
                ["mood"] = "happy"
            },
            Reply = reply.Handler
        });

        Assert.True(claimed);
        var ran = await reply.WaitForSubstringAsync("ran userId=[", TimeSpan.FromSeconds(3));
        Assert.Contains(
            "ran userId=[111] username=[alice] userRoles=[StreamTeam] " +
            "isModerator=[false] platform=[Discord] channel=[general] " +
            "message=[/seedcmd] mood=[happy]",
            ran);
        Assert.DoesNotContain(reply.Messages, m => m.Contains("mallory"));
        Assert.DoesNotContain(reply.Messages, m => m.Contains("999"));
    }

    [Fact]
    public async Task EventDispatch_StillSuppliesUserId_ViaExtra()
    {
        // Preservation pin for the #174 fix: BuildContext protects a
        // SEEDED userId, but the trusted platform-event dispatch does not
        // seed one (null parameter) and legitimately supplies it through
        // the extra bag (follow events carry ("userId", e.UserId)). That
        // supply must keep flowing — a blanket userId ban would blank
        // {userId} on every event-triggered workflow.
        await using var h = new Harness();
        var send = SendNode("followed userId=[{userId}] username=[{username}]");
        var workflow = new Workflow
        {
            Name = "Issue174 event follow",
            Trigger = new WorkflowTrigger
            {
                Type = WorkflowTriggerTypes.Event,
                EventType = "follow",
                Platform = "Twitch"
            },
            Nodes = { send },
            EntryNodeId = send.Id
        };
        h.Data.WorkflowRows.Add(WorkflowJson.ToRow(workflow));
        await h.Triggers.StartAsync();

        await h.Bus.PublishAsync(new TwitchFollowEvent
        {
            Source = "Twitch",
            Username = "alice",
            UserId = "777",
            DisplayName = "Alice",
            Timestamp = DateTime.UtcNow
        });

        var sent = await h.Twitch.NextSend.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("followed userId=[777] username=[alice]", sent);
    }

    [Fact]
    public async Task Slash_Permission_AllowsUserWithRequiredRole_AndSeedsVariables()
    {
        await using var h = new Harness();
        h.Data.WorkflowRows.Add(SlashWorkflowRow(
            "rolecmd", RequiredRole, "ran userId=[{userId}] userRoles=[{userRoles}]"));
        await h.Triggers.StartAsync();

        var reply = new ReplyCapture();
        var claimed = h.Triggers.TryHandleSlashCommand(new WorkflowSlashInvocation
        {
            BotId = "bot1",
            CommandName = "rolecmd",
            Username = "alice",
            UserId = "12345",
            RoleNames = new[] { RequiredRole },
            ChannelName = "general",
            ChannelId = "222",
            GuildName = "Guild",
            Reply = reply.Handler
        });

        Assert.True(claimed);
        await reply.WaitForSubstringAsync(
            "ran userId=[12345] userRoles=[StreamTeam]", TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task Component_RoleCondition_SeesInvokingUsersRoles()
    {
        await using var h = new Harness();
        var workflowId = Guid.NewGuid().ToString("N");
        h.Data.WorkflowRows.Add(RoleBranchComponentWorkflowRow(workflowId));
        await h.Triggers.StartAsync();

        var reply = new ReplyCapture();
        var claimed = h.Triggers.TryHandleComponent(new WorkflowComponentInteraction
        {
            BotId = "bot1",
            CustomId = $"vyralwf:{workflowId}",
            Username = "alice",
            UserId = "999",
            RoleNames = new[] { RequiredRole },
            ChannelName = "general",
            ChannelId = "222",
            GuildName = "Guild",
            Reply = reply.Handler
        });

        Assert.True(claimed);
        var branch = await reply.WaitForAnySubstringAsync(
            new[] { "has-role", "no-role" }, TimeSpan.FromSeconds(3));
        Assert.True(branch.StartsWith("has-role", StringComparison.Ordinal),
            $"Expected the has-role branch for alice (roles=[StreamTeam]); " +
            $"captured replies: [{string.Join(" | ", reply.Messages)}]");
        Assert.Contains("userId=[999]", branch);
    }

    [Fact]
    public async Task Text_RoleCondition_AndVariables()
    {
        await using var h = new Harness();
        h.Data.WorkflowRows.Add(RoleBranchTextWorkflowRow("rolebranchtext"));
        await h.Triggers.StartAsync();

        // What ChatViewModel now passes for a Discord user holding the role:
        // merged badge+role names, evt.UserId and evt.ChannelId.
        var claimed = h.Triggers.TryHandleCommand(
            "Discord", "alice", "!rolebranchtext", "general", "bot1",
            null, userRoles: RequiredRole, userId: "42", discordChannelId: "222");

        Assert.True(claimed);
        var sent = await h.Twitch.NextSend.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("has-role userId=[42] userRoles=[StreamTeam]", sent);
    }

    [Fact]
    public async Task Text_Permission_AllowsUserWithRequiredRole()
    {
        await using var h = new Harness();
        h.Data.WorkflowRows.Add(TextCommandWorkflowRow(
            "rolecmd", RequiredRole, "ran userId=[{userId}] userRoles=[{userRoles}]"));
        await h.Triggers.StartAsync();

        var claimed = h.Triggers.TryHandleCommand(
            "Discord", "alice", "!rolecmd", "general", "bot1",
            null, userRoles: RequiredRole, userId: "42", discordChannelId: "999");

        Assert.True(claimed);
        var sent = await h.Twitch.NextSend.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("ran userId=[42] userRoles=[StreamTeam]", sent);
    }

    [Fact]
    public async Task Text_AllowedChannels_AllowsNonModInAllowlistedChannel()
    {
        await using var h = new Harness();
        h.Data.ConfigValues[DiscordBotAllowedChannels.ConfigKey("bot1")] = "[\"111\"]";
        h.Data.WorkflowRows.Add(TextCommandWorkflowRow("allowcmd", permission: null, "ran"));
        await h.Triggers.StartAsync();

        var claimed = h.Triggers.TryHandleCommand(
            "Discord", "alice", "!allowcmd", "general", "bot1",
            null, userRoles: string.Empty, discordChannelId: "111");

        Assert.True(claimed);
        var sent = await h.Twitch.NextSend.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("ran", sent);
    }

    [Fact]
    public async Task Text_AllowedChannels_ModeratorBypassesList()
    {
        await using var h = new Harness();
        h.Data.ConfigValues[DiscordBotAllowedChannels.ConfigKey("bot1")] = "[\"111\"]";
        h.Data.WorkflowRows.Add(TextCommandWorkflowRow("allowcmd", permission: null, "ran"));
        await h.Triggers.StartAsync();

        // Channel 222 is NOT allowlisted, but moderators are never restricted
        // (same bypass CommandService applies).
        var claimed = h.Triggers.TryHandleCommand(
            "Discord", "alice", "!allowcmd", "general", "bot1",
            null, userRoles: "moderator", discordChannelId: "222");

        Assert.True(claimed);
        var sent = await h.Twitch.NextSend.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("ran", sent);
    }

    [Fact]
    public async Task Slash_AllowedChannels_BlocksNonModOutsideList()
    {
        await using var h = new Harness();
        h.Data.ConfigValues[DiscordBotAllowedChannels.ConfigKey("bot1")] = "[\"111\"]";
        h.Data.WorkflowRows.Add(SlashWorkflowRow("allowcmd", permission: null, "ran"));
        await h.Triggers.StartAsync();

        var reply = new ReplyCapture();
        var claimed = h.Triggers.TryHandleSlashCommand(new WorkflowSlashInvocation
        {
            BotId = "bot1",
            CommandName = "allowcmd",
            Username = "alice",
            UserId = "111",
            RoleNames = Array.Empty<string>(),
            ChannelName = "general",
            ChannelId = "222",
            GuildName = "Guild",
            Reply = reply.Handler
        });

        Assert.True(claimed);
        await reply.WaitForSubstringAsync("You are not allowed", TimeSpan.FromSeconds(3));
        Assert.Empty(h.Data.WorkflowExecutions);
    }

    // ------------------------------------------------------------------
    // harness (same shape as IntegrationWave8CommandPipelineTests.PipelineHarness)
    // ------------------------------------------------------------------

    private sealed class Harness : IAsyncDisposable
    {
        public IntegrationWave8DataService Data { get; } = new();
        public IntegrationWave8TwitchService Twitch { get; } = new();
        public IntegrationWave8KickService Kick { get; } = new();
        public EventBus Bus { get; } = new(NullLogger<EventBus>.Instance);
        public ServiceProvider Provider { get; }
        public WorkflowTriggerService Triggers { get; }

        public Harness()
        {
            var registry = new NodeRegistry();
            BuiltInNodes.RegisterAll(registry);
            var runtime = new WorkflowRuntime(registry);
            var bridge = new FakeDiscordBridge();

            var services = new ServiceCollection();
            services.AddSingleton(runtime);
            services.AddSingleton<IDataService>(Data);
            services.AddSingleton<IDiscordWorkflowBridge>(bridge);
            Provider = services.BuildServiceProvider();

            var sender = new WorkflowMessageSender(
                NullLogger<WorkflowMessageSender>.Instance,
                Twitch,
                Kick,
                new IntegrationWave8DiscordBotManager(),
                new IntegrationWave8DiscordService());

            Triggers = new WorkflowTriggerService(
                NullLogger<WorkflowTriggerService>.Instance,
                Data,
                Bus,
                Provider,
                sender,
                Twitch,
                Kick);
        }

        /// <summary>
        /// Negative assertion with a bounded settle window: polls the
        /// execution-history table and fails fast (with the offending row)
        /// if a run appears; passes once the window elapses with none.
        /// </summary>
        public async Task AssertNoExecutionWithinAsync(TimeSpan window, string what)
        {
            var deadlineAt = DateTime.UtcNow + window;
            while (DateTime.UtcNow < deadlineAt)
            {
                // #341 item 2: one locked snapshot per poll — Count and
                // [0] must come from the same copy, not two property
                // accesses that a concurrent Save/Delete could split.
                var rows = Data.WorkflowExecutions;
                if (rows.Count > 0)
                {
                    var row = rows[0];
                    throw new Xunit.Sdk.XunitException(
                        $"Expected NO workflow execution ({what}), but one ran: " +
                        $"workflow={row.WorkflowName} status={row.Status} path={row.NodePath} error={row.Error}");
                }
                await Task.Delay(20);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Triggers.StopAsync();
            Provider.Dispose();
            Bus.Dispose();
        }
    }

    private sealed class ReplyCapture
    {
        private readonly List<string> _messages = new();
        public IReadOnlyList<string> Messages
        {
            get { lock (_messages) return _messages.ToList(); }
        }

        public Task Handler(string text)
        {
            lock (_messages) _messages.Add(text);
            return Task.CompletedTask;
        }

        public async Task<string> WaitForSubstringAsync(string expected, TimeSpan timeout)
            => await WaitForAnySubstringAsync(new[] { expected }, timeout);

        public async Task<string> WaitForAnySubstringAsync(IReadOnlyList<string> expected, TimeSpan timeout)
        {
            var deadlineAt = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadlineAt)
            {
                var hit = Messages.FirstOrDefault(m => expected.Any(e => m.Contains(e, StringComparison.Ordinal)));
                if (hit != null)
                    return hit;
                await Task.Delay(20);
            }
            throw new Xunit.Sdk.XunitException(
                $"Timed out after {timeout.TotalSeconds}s waiting for reply containing " +
                $"[{string.Join(", ", expected)}]. Captured replies: [{string.Join(" | ", Messages)}]; " +
                "the wrong reply (or a workflow run) proves the bug.");
        }
    }

    /// <summary>Bridge stub: alice holds <see cref="RequiredRole"/>; everything else false/empty.</summary>
    private sealed class FakeDiscordBridge : IDiscordWorkflowBridge
    {
        public Task<bool> UserHasRoleAsync(string? botId, string username, string roleIdOrName)
            => Task.FromResult(string.Equals(roleIdOrName, RequiredRole, StringComparison.OrdinalIgnoreCase));

        public Task<bool> SendToChannelAsync(string? botId, string? guild, string? channelOverride, string content, string? embedJson) => Task.FromResult(false);
        public Task<bool> SendToChannelWithComponentsAsync(string? botId, string? guild, string? channelOverride, string content, string? embedJson, string buttonsJson, string menuJson, string? componentPrefix = null) => Task.FromResult(false);
        public Task<bool> SendDmAsync(string? botId, string username, string content, string? embedJson) => Task.FromResult(false);
        public Task<bool> AddRoleAsync(string? botId, string username, string roleIdOrName, string? reason) => Task.FromResult(false);
        public Task<bool> RemoveRoleAsync(string? botId, string username, string roleIdOrName, string? reason) => Task.FromResult(false);
        public Task<bool> CreateChannelAsync(string? botId, string name, string channelType, string? category) => Task.FromResult(false);
        public Task<bool> DeleteMessageAsync(string? botId, string scope) => Task.FromResult(false);
        public Task<bool> EditLastBotMessageAsync(string? botId, string newContent, string? embedJson) => Task.FromResult(false);
        public Task<bool> ReactAsync(string? botId, string emoji, string scope) => Task.FromResult(false);
        public Task<bool> CreateThreadAsync(string? botId, string threadName, int autoArchiveMinutes) => Task.FromResult(false);
        public Task<bool> SetChannelLockAsync(string? botId, bool locked, string? reason) => Task.FromResult(false);
        public Task<IReadOnlyList<string>> GetRoleNamesAsync(string? botId) => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        public Task<IReadOnlyList<string>> GetChannelNamesAsync(string? botId) => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        public Task<bool> UserHasPermissionAsync(string? botId, string username, string permission) => Task.FromResult(false);
        public Task<bool> KickUserAsync(string? botId, string username, string? reason) => Task.FromResult(false);
        public Task<bool> BanUserAsync(string? botId, string username, string? reason) => Task.FromResult(false);
        public Task<bool> UnbanUserAsync(string? botId, string username) => Task.FromResult(false);
        public Task<bool> TimeoutUserAsync(string? botId, string username, int minutes, string? reason) => Task.FromResult(false);
        public Task<bool> RemoveTimeoutUserAsync(string? botId, string username) => Task.FromResult(false);
        public Task<bool> PurgeChannelAsync(string? botId, int count) => Task.FromResult(false);
        public Task<bool> SetSlowmodeAsync(string? botId, int seconds) => Task.FromResult(false);
    }

    // ------------------------------------------------------------------
    // workflow row builders
    // ------------------------------------------------------------------

    private static WorkflowNode SendNode(string text, bool ephemeralDiscord = false)
    {
        var config = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["text"] = text
        };
        if (ephemeralDiscord)
            config["Ephemeral"] = "true";
        else
            config["platform"] = "Twitch"; // text-path sends land on the recording Twitch fake
        return new WorkflowNode { Type = "send_message", Config = config };
    }

    private static List<WorkflowOption> PermissionOptions(string? permission)
        => permission == null
            ? new List<WorkflowOption>()
            : new List<WorkflowOption>
            {
                new() { Type = WorkflowOptionTypes.Permission, Value = permission }
            };

    private static WorkflowEntity SlashWorkflowRow(string commandName, string? permission, string text)
    {
        var send = SendNode(text, ephemeralDiscord: true);
        var workflow = new Workflow
        {
            Name = $"Issue87 slash {commandName}",
            Trigger = new WorkflowTrigger
            {
                Type = WorkflowTriggerTypes.SlashCommand,
                CommandName = commandName,
                Platform = "Discord"
            },
            Nodes = { send },
            EntryNodeId = send.Id,
            Options = PermissionOptions(permission)
        };
        return WorkflowJson.ToRow(workflow);
    }

    private static WorkflowEntity ComponentWorkflowRow(string workflowId, string? permission, string text)
    {
        var send = SendNode(text, ephemeralDiscord: true);
        var workflow = new Workflow
        {
            Id = workflowId,
            Name = "Issue87 component",
            Trigger = new WorkflowTrigger
            {
                Type = WorkflowTriggerTypes.ButtonClick,
                Platform = "Discord"
            },
            Nodes = { send },
            EntryNodeId = send.Id,
            Options = PermissionOptions(permission)
        };
        return WorkflowJson.ToRow(workflow);
    }

    private static WorkflowEntity TextCommandWorkflowRow(string commandName, string? permission, string text)
    {
        var send = SendNode(text);
        var workflow = new Workflow
        {
            Name = $"Issue87 text {commandName}",
            Trigger = new WorkflowTrigger
            {
                Type = WorkflowTriggerTypes.Command,
                CommandName = commandName,
                CommandPrefix = "!",
                Platform = "Discord"
            },
            Nodes = { send },
            EntryNodeId = send.Id,
            Options = PermissionOptions(permission)
        };
        return WorkflowJson.ToRow(workflow);
    }

    private static WorkflowEntity RoleBranchSlashWorkflowRow(
        string commandName, string role = RequiredRole, string? permission = null)
    {
        var hasRole = SendNode(
            $"has-role userRoles=[{{userRoles}}] userId=[{{userId}}]", ephemeralDiscord: true);
        var noRole = SendNode(
            $"no-role userRoles=[{{userRoles}}] userId=[{{userId}}]", ephemeralDiscord: true);
        var condition = new WorkflowNode
        {
            Type = "if_user_has_role",
            Config = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Role"] = role
            },
            BranchTrue = hasRole.Id,
            BranchFalse = noRole.Id
        };
        var workflow = new Workflow
        {
            Name = $"Issue87 rolebranch {commandName}",
            Trigger = new WorkflowTrigger
            {
                Type = WorkflowTriggerTypes.SlashCommand,
                CommandName = commandName,
                Platform = "Discord"
            },
            Nodes = { condition, hasRole, noRole },
            EntryNodeId = condition.Id,
            Options = PermissionOptions(permission)
        };
        return WorkflowJson.ToRow(workflow);
    }

    private static WorkflowEntity RoleBranchTextWorkflowRow(string commandName)
    {
        var hasRole = SendNode("has-role userId=[{userId}] userRoles=[{userRoles}]");
        var noRole = SendNode("no-role userId=[{userId}] userRoles=[{userRoles}]");
        var condition = new WorkflowNode
        {
            Type = "if_user_has_role",
            Config = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Role"] = RequiredRole
            },
            BranchTrue = hasRole.Id,
            BranchFalse = noRole.Id
        };
        var workflow = new Workflow
        {
            Name = $"Issue87 rolebranch-text {commandName}",
            Trigger = new WorkflowTrigger
            {
                Type = WorkflowTriggerTypes.Command,
                CommandName = commandName,
                CommandPrefix = "!",
                Platform = "Discord"
            },
            Nodes = { condition, hasRole, noRole },
            EntryNodeId = condition.Id
        };
        return WorkflowJson.ToRow(workflow);
    }

    private static WorkflowEntity RoleBranchComponentWorkflowRow(
        string workflowId, string role = RequiredRole, string? permission = null)
    {
        var hasRole = SendNode(
            "has-role userRoles=[{userRoles}] userId=[{userId}]", ephemeralDiscord: true);
        var noRole = SendNode(
            "no-role userRoles=[{userRoles}] userId=[{userId}]", ephemeralDiscord: true);
        var condition = new WorkflowNode
        {
            Type = "if_user_has_role",
            Config = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Role"] = role
            },
            BranchTrue = hasRole.Id,
            BranchFalse = noRole.Id
        };
        var workflow = new Workflow
        {
            Id = workflowId,
            Name = "Issue87 rolebranch-component",
            Trigger = new WorkflowTrigger
            {
                Type = WorkflowTriggerTypes.ButtonClick,
                Platform = "Discord"
            },
            Nodes = { condition, hasRole, noRole },
            EntryNodeId = condition.Id,
            Options = PermissionOptions(permission)
        };
        return WorkflowJson.ToRow(workflow);
    }
}
