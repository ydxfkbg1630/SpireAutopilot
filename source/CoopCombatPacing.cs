namespace SpireAutopilot;

// The team gets one head start per turn. Position changes still invalidate
// suggestions, but neither a new hand nor a partner's combo restarts that wait.
internal sealed class CoopCombatPacing
{
    private long? openedAt;
    private long? submittedAt;
    private int? position;
    private bool peerActed;
    private bool openingDone;
    private bool resumed;
    private long playAt;

    internal void Reset(bool afterGift = false)
    {
        openedAt = submittedAt = null;
        position = null;
        playAt = 0;
        peerActed = false;
        openingDone = resumed = afterGift;
    }

    // A matching local receipt explains the next hand change. It cannot
    // acknowledge a teammate's separate action received in the same tick.
    internal void OwnAction(long now)
    {
        openingDone = true;
        submittedAt = now;
        position = null;
        resumed = false;
        playAt = 0;
    }

    internal void PeerActed(bool settled = false)
    {
        peerActed = true;
        if (settled) openingDone = true;
    }

    internal bool Current(int stamp) => !peerActed && position == stamp;

    internal bool Observe(long now, int stamp)
    {
        bool changed = peerActed || position is int previous && previous != stamp;
        if (changed) resumed = false;
        openedAt ??= now;
        position = stamp;
        peerActed = false;
        return changed;
    }

    internal long BeforeSearch(long now, AutopilotConfig config, bool peersActive, bool urgent)
    {
        long start = openedAt ?? now;
        // Network acknowledgement, animation and inference all count toward
        // the chosen interval. Dispatch still needs a fresh native snapshot.
        playAt = urgent || resumed ? now :
            (submittedAt ?? start) + (long)Math.Round(1000 * config.CoopPlayIntervalSeconds);
        if (openingDone || !peersActive || urgent) return 0;
        long remaining = start + (long)Math.Round(1000 * config.CoopDecisionCooldownSeconds) - now;
        if (remaining > 0) return remaining;
        openingDone = true;
        return 0;
    }

    internal long BeforePlay(long now) => Math.Max(0, playAt - now);
}
