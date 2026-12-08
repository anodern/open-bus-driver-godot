using System;
using System.Collections.Generic;
using Godot;

namespace BusDriver.UI;

/// <summary>
/// Central dispatcher for the Android system back gesture / hardware back button
/// (<c>NotificationWMGoBackRequest</c>, docs/mobile-input-design.md §4.2).
///
/// <para>Godot delivers the back notification to every node, in tree order, so a naive per-overlay
/// handler would both close the route map and open the pause menu on one gesture. This router keeps
/// a priority-ordered list of <c>Func&lt;bool&gt;</c> handlers; the first visible overlay that consumes
/// the request wins, and only one dispatch runs per rendered frame. Priorities: high-score/result
/// modals above the vehicle picker, the route map above the pause menu, and the pause menu above the
/// menu screen router.</para>
/// </summary>
public static class UiBackRouter {
    /// <summary>Godot <c>NOTIFICATION_WM_GO_BACK_REQUEST</c> value (stable across 4.x main-loop constants).</summary>
    public const int GoBackNotification = 1006;

    sealed class Entry {
        public object Owner = null!;
        public int Priority;
        public Func<bool> Handler = null!;
    }

    static readonly List<Entry> s_entries = new();
    static ulong s_lastFrame = ulong.MaxValue;

    /// <summary>Registers a handler; returns a token that unregisters it when disposed.</summary>
    public static IDisposable Register(object owner, int priority, Func<bool> handler) {
        var entry = new Entry { Owner = owner, Priority = priority, Handler = handler };
        s_entries.Add(entry);
        s_entries.Sort((a, b) => b.Priority.CompareTo(a.Priority));
        return new Token(owner);
    }

    /// <summary>Removes every handler owned by <paramref name="owner"/>.</summary>
    public static void Unregister(object owner) {
        s_entries.RemoveAll(entry => ReferenceEquals(entry.Owner, owner));
    }

    /// <summary>Runs the highest-priority handler that consumes the request (once per frame).</summary>
    /// <returns>True when a handler consumed the gesture.</returns>
    public static bool Dispatch() {
        ulong frame = Engine.GetProcessFrames();
        if (frame == s_lastFrame) {
            return true;
        }
        s_lastFrame = frame;
        // Snapshot: a handler may unregister itself while closing.
        Entry[] snapshot = s_entries.ToArray();
        foreach (Entry entry in snapshot) {
            if (entry.Handler()) {
                return true;
            }
        }
        return false;
    }

    /// <summary>Drops every registration (scene/process teardown, self-tests).</summary>
    public static void Clear() {
        s_entries.Clear();
        s_lastFrame = ulong.MaxValue;
    }

    sealed class Token : IDisposable {
        object? _owner;
        public Token(object owner) => _owner = owner;
        public void Dispose() {
            if (_owner != null) {
                Unregister(_owner);
                _owner = null;
            }
        }
    }
}
