using Godot;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Unlocks;

namespace SpireAutopilot;

public partial class AutopilotHost
{
    // TickAsync serializes transitions. F9 cancels the pending request token.
    private async Task<bool> TryReplayAsync(CancellationToken token)
    {
        var manager = RunManager.Instance;
        if (!config.AutoNextRun || !enabled || exiting || manager.IsAbandoned ||
            manager.DebugOnlyGetState() is not { Players.Count: 1 } state ||
            manager.NetService?.Type != NetGameType.Singleplayer ||
            state.GameMode is not (GameMode.Standard or GameMode.Dread or GameMode.Blitz)) return false;

        if (!manager.HasRunEnded || GetTree().Paused || NGame.Instance is not { } app ||
            NOverlayStack.Instance?.Peek() is not NGameOverScreen screen || !screen.IsVisibleInTree()) return true;
        var button = screen.GetNodeOrNull<NGameOverContinueButton>("%ContinueButton");
        if (button is { IsEnabled: true } && button.IsVisibleInTree())
        {
            button.EmitSignal(NClickableControl.SignalName.Released, button);
            SetStatus("本局结算中 · F9 暂停续局");
            return true;
        }
        var menuButton = screen.GetNodeOrNull<NReturnToMainMenuButton>("%MainMenuButton");
        if (menuButton is not { IsEnabled: true } || !menuButton.IsVisibleInTree()) return true;

        var mode = state.GameMode;
        int ascension = state.AscensionLevel;
        bool custom = state.IsCustomGame;
        bool save = manager.ShouldSave;
        var character = state.Players[0].Character;
        var netId = state.Players[0].NetId;
        var modifiers = custom ? state.Modifiers.Select(m => ModelDb.GetById<ModifierModel>(m.Id).ToMutable()).ToArray() : Array.Empty<ModifierModel>();
        var progress = SaveManager.Instance.Progress;
        SetStatus($"即将开始下一局 · A{ascension} · F9 暂停");
        await ToSignal(GetTree().CreateTimer(2), SceneTreeTimer.SignalName.Timeout);
        if (token.IsCancellationRequested || exiting || !enabled || !config.AutoNextRun || manager.IsAbandoned ||
            GetTree().Paused || manager.DebugOnlyGetState() != state || NOverlayStack.Instance?.Peek() != screen ||
            !GodotObject.IsInstanceValid(menuButton) || !menuButton.IsEnabled || !menuButton.IsVisibleInTree()) return true;

        menuButton.Disable();
        await app.ReturnToMainMenuAfterRun();
        await ToSignal(GetTree().CreateTimer(2.1), SceneTreeTimer.SignalName.Timeout);
        if (token.IsCancellationRequested || exiting || !enabled || !config.AutoNextRun || app.MainMenu == null ||
            manager.DebugOnlyGetState() != null || progress != SaveManager.Instance.Progress || SaveManager.Instance.HasRunSave) return true;

        var seed = SeedHelper.GetRandomSeed();
        var unlocks = new UnlockState(progress);
        var player = Player.CreateForNewRun(character, unlocks, netId);
        var rng = new Rng(StringHelper.GetDeterministicHashCode(seed), "act_selection");
        var acts = ActModel.GetRandomList(rng, unlocks, false).ToList();
        await app.Transition.FadeOut(.8f, character.CharacterSelectTransitionPath);
        if (token.IsCancellationRequested || exiting || !enabled || !config.AutoNextRun || app.MainMenu == null ||
            manager.DebugOnlyGetState() != null || progress != SaveManager.Instance.Progress || SaveManager.Instance.HasRunSave)
        {
            if (!exiting && app.MainMenu != null) await app.Transition.FadeIn();
            return true;
        }
        try
        {
            await app.StartNewSingleplayerRun(player, save, acts, modifiers, seed, mode, custom, ascension);
            GD.Print($"[SpireAutopilot] AutoNextRun started {mode} A{ascension} {character.Id}");
        }
        catch (Exception error)
        {
            if (!exiting) await app.ReturnToMainMenuWithInternalError(error);
            throw;
        }
        return true;
    }
}
