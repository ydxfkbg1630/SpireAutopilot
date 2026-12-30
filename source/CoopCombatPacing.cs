namespace SpireAutopilot;

// One window per playable position. The clocks overlap: searching can use
// any remaining play interval after the team has finished changing the board.
internal sealed class CoopCombatPacing
{
    private long? openedAt;
    private long quietSince;
    private long previousWindow, spent;
    private int? position;
    private bool peerActed;
    private bool resumed;
    private long playAt;

    internal void Reset(bool afterGift = false)
    {
        OwnAction();
        peerActed = false;
        resumed = afterGift;
    }

    // A matching local receipt explains the next hand change. It cannot
    // acknowledge a teammate's separate action received in the same tick.
    internal void OwnAction()
    {
        openedAt = null;
        spent = 0;
        position = null;
        resumed = false;
        playAt = 0;
    }

    internal void PeerActed() => peerActed = true;
    internal bool Current(int stamp) => !peerActed && position == stamp;

    internal bool Observe(long now, int stamp)
    {
        bool changed = peerActed || position is int previous && previous != stamp;
        if (changed) resumed = false;
        if (openedAt == null) previousWindow = now;
        if (openedAt == null || changed) quietSince = now;
        openedAt ??= now;
        position = stamp;
        peerActed = false;
        return changed;
    }

    internal long BeforeSearch(long now, AutopilotConfig config, bool peersActive, bool urgent)
    {
        long start = openedAt ?? now;
        playAt = urgent || resumed ? now : start + (long)Math.Round(1000 * config.CoopPlayIntervalSeconds);
        if (!peersActive || urgent || resumed) return 0;
        long delay = (long)Math.Round(1000 * config.CoopDecisionCooldownSeconds);
        // Budget two actual waits per move. A slow inference or presentation
        // interval must still leave a window for a late move by a teammate.
        if (previousWindow != quietSince)
        {
            spent += Math.Min(quietSince - previousWindow, delay);
            previousWindow = quietSince;
        }
        return Math.Max(0, quietSince + Math.Min(delay, delay * 2 - spent) - now);
    }

    internal long BeforePlay(long now) => Math.Max(0, playAt - now);
}
