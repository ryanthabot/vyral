using System;
using System.Threading;
using System.Threading.Tasks;

namespace VyralBot.Core.Services.Audio;

public static class AudioWebSocketBroadcaster
{
    public static Func<string, Task>? BroadcastAsync;

    private static int _connectedClientCount;

    /// <summary>
    /// Number of browser-source clients currently connected to the /audio-ws endpoint.
    /// Thread-safe (Interlocked); updated by WebServerService on connect/disconnect.
    /// </summary>
    public static int ConnectedClientCount => Interlocked.CompareExchange(ref _connectedClientCount, 0, 0);

    /// <summary>Called by the web server when an audio WebSocket client connects.</summary>
    public static void ClientConnected() => Interlocked.Increment(ref _connectedClientCount);

    /// <summary>
    /// Called by the web server when an audio WebSocket client disconnects.
    /// Floors at zero so a late decrement racing the reset on server stop cannot go negative.
    /// </summary>
    public static void ClientDisconnected()
    {
        while (true)
        {
            var current = Interlocked.CompareExchange(ref _connectedClientCount, 0, 0);
            if (current == 0)
                break;
            if (Interlocked.CompareExchange(ref _connectedClientCount, current - 1, current) == current)
                break;
        }
    }

    /// <summary>Resets the connected-client count (used when the web server stops).</summary>
    public static void ResetClientCount() => Interlocked.Exchange(ref _connectedClientCount, 0);

    /// <summary>
    /// Clears the installed broadcast delegate, but only if it is still
    /// <paramref name="expectedBroadcast"/> (issue #257). Called by the web
    /// server when it stops (or a start fails after installing the delegate)
    /// so SoundService takes its null-delegate warning path instead of
    /// awaiting a stale closure over the disposed app instance's client set.
    /// The identity check keeps one server instance from uninstalling a
    /// delegate a newer instance has since installed; a null expected value
    /// (this instance never installed one) clears nothing.
    /// The check-and-clear is a single atomic compare-exchange (issue #276):
    /// a check-then-set pair could clear a newer delegate a concurrent
    /// restart installed between the check and the assignment.
    /// </summary>
    /// <returns>
    /// True only when this call actually cleared the slot (it still held
    /// <paramref name="expectedBroadcast"/>), so callers can tie companion
    /// cleanup such as <see cref="ResetClientCount"/> to the clear they own.
    /// </returns>
    public static bool ClearBroadcast(Func<string, Task>? expectedBroadcast)
    {
        if (expectedBroadcast == null)
        {
            return false;
        }

        return ReferenceEquals(
            Interlocked.CompareExchange(ref BroadcastAsync, null, expectedBroadcast),
            expectedBroadcast);
    }
}
