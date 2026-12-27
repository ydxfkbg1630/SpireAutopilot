using Godot;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace SpireAutopilot;

public partial class AutopilotHost
{
    // TickAsync owns this whole sequence. F9 and settings changes cancel its token.
    private async Task<bool> TryReplayAsync(CancellationToken token)
    {
        var manager = RunManager.Instance;
        bool Active() => !token.IsCancellationRequested && !exiting && enabled && config.AutoNextRun && !config.AdvisorMode;
        if (!Active() || manager.IsAbandoned || !manager.ShouldSave ||
            manager.DebugOnlyGetState() is not { Players.Count: 1 } state ||
            manager.NetService?.Type != NetGameType.Singleplayer ||
            state.GameMode is not (GameMode.Standard or GameMode.Dread or GameMode.Blitz)) return false;

        if (!manager.HasRunEnded || GetTree().Paused || NGame.Instance is not { } app ||
            NOverlayStack.Instance?.Peek() is not NGameOverScreen screen || !screen.IsVisibleInTree() ||
            !ActiveScreenContext.Instance.IsCurrent(screen)) return true;
        var button = screen.GetNodeOrNull<NGameOverContinueButton>("%ContinueButton");
        if (button is { IsEnabled: true } && button.IsVisibleInTree())
        {
            button.ForceClick();
            SetStatus("本局结算中 · 点大肥鱼可暂停续局");
            return true;
        }

        var menuButton = screen.GetNodeOrNull<NReturnToMainMenuButton>("%MainMenuButton");
        if (menuButton is not { IsEnabled: true } || !menuButton.IsVisibleInTree()) return true;
        var player = state.Players[0];
        bool rotating = state.GameMode == GameMode.Dread && !state.IsCustomGame && player.ExtraFields.IsPlayingRotatingCharacter;
        var selection = new NativeReplayMenu.Selection(state.GameMode, state.AscensionLevel, player.Character.Id,
            rotating, state.IsCustomGame, state.IsCustomGame ? state.Modifiers.ToArray() : null);
        var progress = SaveManager.Instance.Progress;
        SetStatus($"即将开始下一局 · {(rotating ? "轮换恐惧 · " : "")}A{state.AscensionLevel} · 点大肥鱼可暂停");
        await ToSignal(GetTree().CreateTimer(2, ignoreTimeScale: true), SceneTreeTimer.SignalName.Timeout);
        if (!Active() || manager.IsAbandoned || GetTree().Paused || manager.DebugOnlyGetState() != state ||
            !ActiveScreenContext.Instance.IsCurrent(screen) || !GodotObject.IsInstanceValid(menuButton) ||
            !menuButton.IsEnabled || !menuButton.IsVisibleInTree()) return true;

        // A new unlock can take us through the timeline before singleplayer becomes available.
        menuButton.ForceClick();
        ulong until = Time.GetTicksMsec() + 45000;
        while (Active() && GodotObject.IsInstanceValid(app) && progress == SaveManager.Instance.Progress)
        {
            if (app.MainMenu is { } main && main.IsNodeReady() && manager.DebugOnlyGetState() == null)
            {
                if (!await NativeReplayMenu.StartAsync(main, selection, Active, token) && Active())
                    SetStatus("续局已交还手动操作");
                return true;
            }
            if (Time.GetTicksMsec() >= until)
            {
                Pause("等待主菜单超时，请检查当前界面。");
                return true;
            }
            await ToSignal(GetTree().CreateTimer(.1, ignoreTimeScale: true), SceneTreeTimer.SignalName.Timeout);
        }
        return true;
    }
}
