namespace WowUI.Mobile;

/// <summary>
/// Tracks whether a native mobile host is inside a synchronous render pass and retains render requests
/// raised during that pass (for example from <c>OnFrameRendered</c> animation drivers) so the host can
/// schedule exactly one follow-up frame once the pass completes instead of silently dropping them.
/// </summary>
internal sealed class MobileRenderRequestGate
{
    private int _deferredRequest;

    /// <summary>True while the host is executing a render pass.</summary>
    public bool IsRendering { get; private set; }

    /// <summary>True when a render request arrived during the current pass and has not been consumed yet.</summary>
    public bool HasDeferredRequest => Volatile.Read(ref _deferredRequest) != 0;

    /// <summary>Enters a render pass; returns <see langword="false"/> when a pass is already running (re-entrancy guard).</summary>
    public bool TryEnter()
    {
        if (IsRendering)
        {
            return false;
        }

        IsRendering = true;
        return true;
    }

    /// <summary>
    /// Records a render request. Returns <see langword="true"/> when the host may schedule it immediately,
    /// or <see langword="false"/> when it was deferred until <see cref="ExitAndConsumeDeferred"/>.
    /// </summary>
    public bool OnRenderRequested()
    {
        if (!IsRendering)
        {
            return true;
        }

        Volatile.Write(ref _deferredRequest, 1);
        return false;
    }

    /// <summary>Leaves the render pass and returns whether a request was deferred during it (clearing the flag).</summary>
    public bool ExitAndConsumeDeferred()
    {
        IsRendering = false;
        return Interlocked.Exchange(ref _deferredRequest, 0) != 0;
    }
}
