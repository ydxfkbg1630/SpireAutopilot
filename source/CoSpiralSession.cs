namespace SpireAutopilot;

internal sealed partial class CoSpiralSession : IDisposable
{
    internal void Preload() { }
    internal void ClearPosition() { }
    internal bool Poll(ApiCombatFrame frame, AutopilotConfig config, out ApiCombatOption? action, out string phase)
    {
        action = null;
        phase = "";
        return false;
    }
    public void Dispose() { }
}
