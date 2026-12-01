// SPDX-License-Identifier: GPL-3.0-only
namespace EncoDeck.Protocol.Brands;

/// <summary>
/// Whether the user is looking at the device's state right now (the main window or the tray panel is shown), so a
/// controller whose headset may not report changes made elsewhere (its button, the official app on another
/// multipoint link) can re-read the shown settings more often meanwhile. <see cref="Wake"/> asks for a read at once,
/// e.g. when a window is activated.
/// </summary>
public sealed class UiAttention
{
    /// <summary>The app's windows report here; controllers read it.</summary>
    public static UiAttention Shared { get; } = new();

    private readonly Lock _gate = new();
    private readonly HashSet<object> _watchers = [];
    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool IsWatched
    {
        get { lock (_gate) return _watchers.Count > 0; }
    }

    /// <summary>Completes on the next <see cref="Wake"/>, or when a window starts being watched.</summary>
    public Task WakeSignal
    {
        get { lock (_gate) return _wake.Task; }
    }

    /// <summary>Records whether <paramref name="owner"/> (a window) shows device state; becoming shown wakes the readers.</summary>
    public void SetWatched(object owner, bool watched)
    {
        bool added = false;
        lock (_gate)
        {
            if (watched) added = _watchers.Add(owner);
            else _watchers.Remove(owner);
        }
        if (added) Wake();
    }

    /// <summary>Asks controllers to re-read the shown settings now.</summary>
    public void Wake()
    {
        TaskCompletionSource old;
        lock (_gate)
        {
            old = _wake;
            _wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        old.TrySetResult();
    }
}
