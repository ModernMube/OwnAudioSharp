namespace OwnaudioNET.Engine;

/// <summary>
/// What became of one direction's device: lost, waited for, or stood in for by the system
/// default. Only decides, it opens nothing. Not thread safe, the engine calls it under its lock.
/// </summary>
internal sealed class DeviceRecovery
{
    private string? _lost;
    private bool _refused;

    /// <summary>
    /// No stream behind this direction right now.
    /// </summary>
    public bool Down { get; private set; }

    /// <summary>
    /// The default device stands in for the one that went away.
    /// </summary>
    public bool OnFallback { get; private set; }

    /// <summary>
    /// A reopen is due, whoever owns the stream should get to it.
    /// </summary>
    public bool ReopenDue { get; private set; }

    /// <summary>
    /// Worth looking at the device list for.
    /// </summary>
    public bool Waiting => _lost is not null;

    public string LostDevice => _lost ?? "";

    /// <summary>
    /// The stream died. When it was the stand-in, we still wait for the first one.
    /// </summary>
    /// <returns>False when we knew already.</returns>
    public bool Lose(string device)
    {
        if (Down) return false;

        _lost ??= device;
        Down = true;
        OnFallback = false;
        ReopenDue = false;
        return true;
    }

    /// <summary>
    /// One look at the device list. pinned is a device the config named, as opposed to whatever
    /// the system default is — only that one is worth hopping back to.
    /// </summary>
    public void Look(bool lostIsBack, bool hasDefault, bool pinned, bool fallback)
    {
        if (_lost is null || ReopenDue) return;
        if (!lostIsBack) _refused = false;

        if (!pinned && fallback)
        {
            ReopenDue = Down && hasDefault;
            return;
        }

        if (lostIsBack && !(_refused && fallback))
        {
            OnFallback = false;
            ReopenDue = true;
        }
        else if (Down && fallback && hasDefault)
        {
            OnFallback = true;
            ReopenDue = true;
        }
    }

    public bool TakeReopen()
    {
        bool _due = ReopenDue;
        ReopenDue = false;
        return _due;
    }

    /// <summary>
    /// How the reopen went. A device that is listed but won't open is left alone until it
    /// drops off the list, or it would keep us off the fallback for good.
    /// </summary>
    /// <returns>True when we're back on the device that was lost.</returns>
    public bool Reopened(bool ok)
    {
        Down = !ok;

        if (!ok)
        {
            if (!OnFallback) _refused = true;
            OnFallback = false;
            return false;
        }

        if (OnFallback) return false;

        _lost = null;
        return true;
    }

    /// <summary>
    /// Someone picked a device by hand, the old one isn't waited for any more.
    /// </summary>
    public void Reset()
    {
        _lost = null;
        _refused = Down = OnFallback = ReopenDue = false;
    }
}
