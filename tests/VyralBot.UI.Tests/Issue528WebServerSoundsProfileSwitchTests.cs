using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Api.Services;
using VyralBot.Core.Models;
using VyralBot.Core.Services.Audio;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.Profiles;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #528: <see cref="WebServerService"/> builds the host once on
/// StartAsync and roots the /sounds PhysicalFileProvider at the sounds
/// directory resolved at that moment. <see cref="SoundService"/>
/// deliberately re-points its sounds directory on every profile switch
/// (#395 registry seam + ProfileSwitchedEvent), but the embedded web
/// server's /sounds provider never follows: after a profile switch the
/// stream browser source keeps serving the previous profile's library
/// (and 404s the new profile's sounds) until the host restarts.
///
/// This drives the real SoundService through the real #395 switch seam
/// (mutable current profile + registry InvalidateAll, exactly what
/// ProfileService.SwitchProfileAsync does on the switch thread) against
/// a real running WebServerService, and asserts the /sounds surface
/// follows the switch without a host restart.
///
/// Runs in the existing <see cref="SoundServiceBroadcasterCollectionDefinition"/>
/// (DisableParallelization) because starting the real web server assigns
/// the process-wide AudioWebSocketBroadcaster static slot.
/// </summary>
[Collection(SoundServiceBroadcasterCollectionDefinition.Name)]
public class Issue528WebServerSoundsProfileSwitchTests
{
    [Fact]
    public async Task Sounds_ProfileSwitchWhileServerRunning_ServesNewProfileLibraryWithoutRestart()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var root = Path.Combine(Path.GetTempPath(), "vyral-issue528-" + Guid.NewGuid().ToString("N"));
        var soundsA = Path.Combine(root, "profile-a", "data", "sounds");
        var soundsB = Path.Combine(root, "profile-b", "data", "sounds");
        Directory.CreateDirectory(soundsA);
        Directory.CreateDirectory(soundsB);
        File.WriteAllText(Path.Combine(soundsA, "a-only.wav"), "PROFILE-A-ONLY");
        File.WriteAllText(Path.Combine(soundsA, "common.wav"), "PROFILE-A-COMMON");
        File.WriteAllText(Path.Combine(soundsB, "b-only.wav"), "PROFILE-B-ONLY");
        File.WriteAllText(Path.Combine(soundsB, "common.wav"), "PROFILE-B-COMMON");

        // Legacy app-global fallback: a file that exists only under
        // wwwroot/sounds (the test bin's wwwroot is this host's wwwroot
        // root) must keep being served via fall-through, before and
        // after the switch. Unique name + cleanup in the finally below.
        var legacyDir = Path.Combine(AppContext.BaseDirectory, "wwwroot", "sounds");
        Directory.CreateDirectory(legacyDir);
        var legacyFile = Path.Combine(legacyDir, "legacy528.wav");
        File.WriteAllText(legacyFile, "LEGACY-WWWROOT");

        var bus = new EventBus(NullLogger<EventBus>.Instance);
        var registry = new ProfileSwitchCacheRegistry();
        var profileService = new MutableProfileService528(root, "profile-a");

        // Real SoundService: its directory pointer is the thing that
        // moves on a switch (#395). Pre-seeded profile folders mean its
        // legacy migration is a no-op.
        var soundService = new SoundService(
            NullLogger<SoundService>.Instance,
            new Wave2TestDataService(),
            profileService,
            bus,
            switchCacheRegistry: registry);
        Assert.Equal(soundsA, soundService.GetSoundsDirectory());

        var services = new ServiceCollection();
        services.AddSingleton<IEventBus>(bus);
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<ISoundService>(soundService);
        var provider = services.BuildServiceProvider();
        var server = new WebServerService(NullLogger<WebServerService>.Instance, provider);

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        try
        {
            Assert.True(await server.StartAsync(0),
                "embedded web server failed to start on ephemeral port 0");
            var port = server.Port;
            Assert.True(port > 0, $"server reports Port={port}");

            // Pre-switch: profile A's library is served.
            var (statusBefore, bodyBefore) = await GetSoundsBodyAsync(http, port, "a-only.wav");
            Assert.True(statusBefore == HttpStatusCode.OK,
                $"pre-switch GET /sounds/a-only.wav expected 200, got {(int)statusBefore} body='{bodyBefore}'");
            Assert.Equal("PROFILE-A-ONLY", bodyBefore);

            // Switch profiles exactly as production does: flip the
            // current-profile pointer, run the synchronous registry seam
            // (re-points SoundService), publish ProfileSwitchedEvent.
            var oldProfile = profileService.Current;
            profileService.Current = "profile-b";
            registry.InvalidateAll();
            await bus.PublishAsync(new ProfileSwitchedEvent
            {
                Source = "System",
                OldProfileName = oldProfile,
                NewProfileName = "profile-b"
            });
            Assert.Equal(soundsB, soundService.GetSoundsDirectory());

            // Post-switch, same running host: profile B's sound must be
            // served (not 404), profile A's must no longer be served,
            // and a name present in both profiles must come from B.
            var (statusB, bodyB) = await GetSoundsBodyAsync(http, port, "b-only.wav");
            Assert.True(statusB == HttpStatusCode.OK,
                $"post-switch GET /sounds/b-only.wav expected 200 from profile B, got {(int)statusB} body='{bodyB}' " +
                "(the /sounds static root is still captured at the previous profile's sounds directory)");
            Assert.Equal("PROFILE-B-ONLY", bodyB);

            var (statusA, bodyA) = await GetSoundsBodyAsync(http, port, "a-only.wav");
            Assert.True(statusA == HttpStatusCode.NotFound,
                $"post-switch GET /sounds/a-only.wav expected 404 (profile A is no longer current), got {(int)statusA} body='{bodyA}' " +
                "(the browser source is still being served the previous profile's library)");

            // A name present in both profiles must now come from B, not A.
            var (statusCommon, bodyCommon) = await GetSoundsBodyAsync(http, port, "common.wav");
            Assert.True(statusCommon == HttpStatusCode.OK,
                $"post-switch GET /sounds/common.wav expected 200, got {(int)statusCommon} body='{bodyCommon}'");
            Assert.Equal("PROFILE-B-COMMON", bodyCommon);

            // Legacy wwwroot fallback unchanged: a file missing from the
            // current profile's folder still falls through to wwwroot.
            var (statusLegacy, bodyLegacy) = await GetSoundsBodyAsync(http, port, "legacy528.wav");
            Assert.True(statusLegacy == HttpStatusCode.OK,
                $"GET /sounds/legacy528.wav (wwwroot-only legacy file) expected 200 via fallback, got {(int)statusLegacy} body='{bodyLegacy}'");
            Assert.Equal("LEGACY-WWWROOT", bodyLegacy);
        }
        finally
        {
            try { await server.StopAsync(); } catch { }
            server.Dispose();
            bus.Dispose();
            provider.Dispose();
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
            try { File.Delete(legacyFile); } catch { }
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static async Task<(HttpStatusCode Status, string Body)> GetSoundsBodyAsync(
        HttpClient http, int port, string fileName)
    {
        using var response = await http.GetAsync($"http://localhost:{port}/sounds/{fileName}");
        var body = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, body);
    }

    /// <summary>Profile seam whose current profile can be flipped mid-session (mirrors the #395 test fake).</summary>
    private sealed class MutableProfileService528(string root, string current) : IProfileService
    {
        public string Current { get; set; } = current;

        public string? GetCurrentProfileName() => Current;
        public string GetProfileDataPath(string profileName) => Path.Combine(root, profileName, "data");
        public string GetProfileCredentialsPath(string profileName) => Path.Combine(root, profileName);

        public Task<Profile> GetCurrentProfileAsync() => throw new NotImplementedException();
        public Task<IEnumerable<Profile>> GetProfilesAsync() => throw new NotImplementedException();
        public Task<Profile> CreateProfileAsync(string name, string? displayName = null, string? pinCode = null) => throw new NotImplementedException();
        public Task SwitchProfileAsync(string name, string? pinCode = null) => throw new NotImplementedException();
        public Task DeleteProfileAsync(string profileName) => throw new NotImplementedException();
        public Task<bool> ValidatePinAsync(string profileName, string pinCode) => throw new NotImplementedException();
        public Task UpdateProfilePinAsync(string profileName, string? currentPin, string? newPin) => throw new NotImplementedException();
        public Task UpdateProfileAsync(Profile profile) => throw new NotImplementedException();
        public Task<string> ExportProfileAsync(string profileName, string destinationPath) => throw new NotImplementedException();
        public Task<Profile> ImportProfileAsync(string zipPath) => throw new NotImplementedException();
    }
}
