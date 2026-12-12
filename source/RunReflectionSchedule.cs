namespace SpireAutopilot;

internal sealed class RunReflectionSchedule
{
    private const double RetryDelaySeconds = 15;
    private bool queued = true;
    private bool retried;
    private double nextAttemptAt;

    public void Queue() => queued = true;

    public bool TryStart(double now)
    {
        if (!queued || now < nextAttemptAt) return false;
        queued = false;
        return true;
    }

    public void Complete(double now, bool saved, bool retryable, double? retryAfterSeconds = null)
    {
        if (retryable && !retried)
        {
            retried = true;
            double requestedDelay = retryAfterSeconds is double delay && double.IsFinite(delay) ? delay : 0;
            nextAttemptAt = now + Math.Max(RetryDelaySeconds, requestedDelay);
            queued = true;
            return;
        }
        retried = false;
        nextAttemptAt = 0;
        if (saved) Queue();
    }

    public void Reset()
    {
        retried = false;
        nextAttemptAt = 0;
        Queue();
    }
}
