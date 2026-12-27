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
    private ulong resultScreenId, resultLastChange, resultNextCheck;
    private (bool Summary, int Lines, int Badges, float Score, int Unlocks) resultProgress;

    // RunSummaryContainer is visible on both pages. The first score line stays
    // attached once scoring begins, even after the discovery animation finishes.
    private static bool SummaryStarted(NGameOverScreen screen) =>
        screen.GetNodeOrNull<Control>("%ScoreLineContainer")?.GetChildCount() > 0 ||
        screen.Get("_isAnimatingSummary").AsBool();

    // Native buttons are enabled by the last callback of each animation. A cancelled
    // tween can leave the page visible but inert even after the pilot has stopped.
    private void RestoreDefeatControls()
    {
        ulong now = Time.GetTicksMsec();
        if (now < resultNextCheck) return;
        resultNextCheck = now + 250;
        var manager = RunManager.Instance;
        if (exiting || !manager.HasRunEnded || manager.IsAbandoned || manager.IsCleaningUp ||
            manager.NetService?.Type != NetGameType.Singleplayer || GetTree().Paused ||
            manager.DebugOnlyGetState() is not { Players.Count: 1 } state || !state.Players[0].Creature.IsDead ||
            state.GameMode is not (GameMode.Standard or GameMode.Dread or GameMode.Blitz) ||
            NGame.Instance is not { Transition.InTransition: false } ||
            NOverlayStack.Instance?.Peek() is not NGameOverScreen screen || !screen.IsNodeReady() ||
            screen.IsQueuedForDeletion() || !screen.IsVisibleInTree() || !ActiveScreenContext.Instance.IsCurrent(screen))
        {
            resultScreenId = 0;
            return;
        }

        var ui = screen.GetNodeOrNull<Control>("%Ui");
        if (ui == null) return;
        bool scoring = SummaryStarted(screen);
        var player = state.Players[0];
        var progress = (scoring,
            scoring ? screen.GetNodeOrNull<Control>("%ScoreLineContainer")?.GetChildCount() ?? 0 : 0,
            scoring ? screen.GetNodeOrNull<Control>("%BadgeContainer")?.GetChildCount() ?? 0 : 0,
            scoring ? screen.GetNodeOrNull<Control>("%ScoreFg")?.Scale.X ?? 0 : 0,
            player.DiscoveredEpochs.Count);
        var next = screen.GetNodeOrNull<NGameOverContinueButton>("%ContinueButton");
        var menu = screen.GetNodeOrNull<NReturnToMainMenuButton>("%MainMenuButton");
        if (next == null || menu == null) return;
        Control target = scoring ? menu : next;
        bool ready = (scoring ? menu.IsEnabled : next.IsEnabled) && target.IsVisibleInTree() &&
            target.Modulate.A > .1f && target.SelfModulate.A > .1f && ui.Modulate.A > .1f;
        if (resultScreenId != screen.GetInstanceId() || resultProgress != progress || ready)
        {
            resultScreenId = screen.GetInstanceId();
            resultLastChange = now;
            resultProgress = progress;
            return;
        }
        if (now - resultLastChange < (scoring ? 12000UL : 5000UL)) return;
        resultLastChange = now;
        ui.Show();
        ui.Modulate = new Color(ui.Modulate, 1);
        target.Show();
        if (scoring)
        {
            if (player.DiscoveredEpochs.Count > 0) menu.SetLabelForUnlock();
            menu.Enable();
        }
        else next.Enable();
        target.Modulate = new Color(target.Modulate, 1);
        target.SelfModulate = new Color(target.SelfModulate, 1);
        GD.Print($"[SpireAutopilot] Restored defeat control {target.Name}");
    }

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
        if (button is { IsEnabled: true } && button.IsVisibleInTree() && !SummaryStarted(screen))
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
