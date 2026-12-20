using Godot;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Ftue;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.Blitz;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.CustomRun;
using MegaCrit.Sts2.Core.Nodes.Screens.Dread;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Nodes.Screens.Timeline;
using MegaCrit.Sts2.Core.Nodes.Screens.Timeline.UnlockScreens;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace SpireAutopilot;

// Drive the same controls as a player. BeginRun owns the music handoff, save
// updates, fresh seed, act generation and (in Dread) the rotating player flag.
internal static class NativeReplayMenu
{
    internal sealed record Selection(GameMode Mode, int Ascension, ModelId Character, bool Rotating,
        bool Custom = false, ModifierModel[]? Modifiers = null);

    internal static bool InProgress { get; private set; }

    internal static Task<bool> StartDreadAsync(NMainMenu main, Func<bool> active, CancellationToken token = default)
    {
        var progress = SaveManager.Instance.Progress;
        var preferred = progress.PreferredDreadCharacter;
        bool rotating = preferred == ModelDb.GetId<RotatingCharacter>() ||
            progress.PreferredDreadRotatingTickboxOnSingleplayer ||
            progress.PendingSingleplayerDreadWinStreakResult?.CharacterId == ModelDb.GetId<RotatingCharacter>();
        if (preferred == ModelId.none || preferred == ModelDb.GetId<RotatingCharacter>())
            preferred = AscensionHelper.GetNextRotatingDreadCharacterId(false);
        return StartAsync(main, new Selection(GameMode.Dread, 10, preferred, rotating), active, token);
    }

    internal static async Task<bool> StartAsync(NMainMenu main, Selection selection, Func<bool> active,
        CancellationToken token = default)
    {
        if (InProgress || token.IsCancellationRequested || !active() || !GodotObject.IsInstanceValid(main) ||
            !main.IsInsideTree() || SaveManager.Instance.HasRunSave || RunManager.Instance.DebugOnlyGetState() != null)
            return false;

        var window = main.GetWindow();
        bool manual = false;
        void OnInput(InputEvent input)
        {
            if (input is InputEventMouseButton { Pressed: true } or InputEventScreenTouch { Pressed: true }
                or InputEventJoypadButton { Pressed: true } or InputEventKey { Pressed: true, Echo: false })
                manual = true;
        }

        InProgress = true;
        try
        {
            window.WindowInput += OnInput;
            return await Drive(main, selection, () => !token.IsCancellationRequested && !manual && active());
        }
        finally
        {
            if (GodotObject.IsInstanceValid(window)) window.WindowInput -= OnInput;
            InProgress = false;
        }
    }

    // Snapshot before the Dread screen consumes the last result during its chain animation.
    private static ModelId ExpectedCharacter(Selection plan)
    {
        if (!plan.Rotating) return plan.Character;
        var result = SaveManager.Instance.Progress.PendingSingleplayerDreadWinStreakResult;
        if (result is { WasReset: true } && result.CharacterId == ModelDb.GetId<RotatingCharacter>())
        {
            var first = result.InitialRotatingCharacterBeforeReset;
            return AscensionHelper.GetRotatingCharacterIdForStreak(
                first == ModelId.none ? ModelDb.GetId<Ironclad>() : first, result.WinStreakBeforeReset + 1);
        }
        if (AscensionHelper.GetCurrentRotatingDreadWinStreak(false) > 0)
            return AscensionHelper.GetNextRotatingDreadCharacterId(false);
        return plan.Character;
    }

    private static bool Ready(NClickableControl? button) =>
        GodotObject.IsInstanceValid(button) && button is { IsEnabled: true } &&
        button.IsNodeReady() && button.IsVisibleInTree() && !button.IsQueuedForDeletion();

    private static async Task<bool> Drive(NMainMenu main, Selection plan, Func<bool> active)
    {
        var app = NGame.Instance!;
        var manager = RunManager.Instance;
        var progress = SaveManager.Instance.Progress;
        var expected = ExpectedCharacter(plan);
        var tree = main.GetTree();
        var modeButton = plan.Custom ? "%CustomRunButton" : plan.Mode switch
        {
            GameMode.Dread => "%DreadButton",
            GameMode.Blitz => "%BlitzButton",
            GameMode.Standard => "%StandardButton",
            _ => throw new ArgumentOutOfRangeException(nameof(plan))
        };

        bool opened = false, modeChosen = false, picked = false, setup = false, embarked = false;
        ulong deadline = Time.GetTicksMsec() + 45000;
        double delay = .65;
        void Step(string name, double seconds = .6)
        {
            GD.Print($"[SpireAutopilot] AutoNextRun UI {name}");
            deadline = Time.GetTicksMsec() + 45000;
            delay = seconds;
        }
        while (active() && GodotObject.IsInstanceValid(app) && progress == SaveManager.Instance.Progress)
        {
            await app.ToSignal(tree.CreateTimer(delay, ignoreTimeScale: true), SceneTreeTimer.SignalName.Timeout);
            delay = .12;
            if (!active() || !GodotObject.IsInstanceValid(app) || progress != SaveManager.Instance.Progress) return false;
            if (Time.GetTicksMsec() >= deadline) throw new TimeoutException("请查看续局页面，等待界面就绪已超时。");
            if (embarked)
            {
                if (manager.DebugOnlyGetState() is { } next && NRun.Instance is not null && app.MainMenu == null)
                {
                    var player = next.Players.Single();
                    GD.Print($"[SpireAutopilot] AutoNextRun started {next.GameMode} A{next.AscensionLevel} {player.Character.Id} rotating={player.ExtraFields.IsPlayingRotatingCharacter}");
                    return next.GameMode == plan.Mode && next.IsCustomGame == plan.Custom && player.Character.Id == expected &&
                        next.AscensionLevel == plan.Ascension && player.ExtraFields.IsPlayingRotatingCharacter == plan.Rotating;
                }
                if (NModalContainer.Instance?.OpenModal != null || app.MainMenu is { } other && other != main) return false;
                continue;
            }

            if (app.MainMenu != main || !GodotObject.IsInstanceValid(main) || !main.IsVisibleInTree() ||
                manager.DebugOnlyGetState() != null || SaveManager.Instance.HasRunSave || tree.Paused) return false;
            if (app.Transition.InTransition) continue;
            var top = ActiveScreenContext.Instance.GetCurrentScreen();
            if (top is NAscensionSingleplayerFtue ftue)
            {
                if (Click(ftue, "%FtueConfirmButton")) Step("ascension intro");
                continue;
            }
            if (!opened)
            {
                if (main.SubmenuStack.Peek() is NTimelineScreen timeline)
                {
                    if (top != timeline && top is not NUnlockScreen) return false;
                    if (AdvanceTimeline(timeline)) Step("timeline", .75);
                    continue;
                }
                if (top != main) return false;
                if (SaveManager.Instance.GetDiscoveredEpochCount() > 0)
                {
                    if (Click(main, "MainMenuTextButtons/TimelineButton")) Step("open timeline");
                    continue;
                }
                if (Click(main, "MainMenuTextButtons/SingleplayerButton"))
                {
                    opened = true;
                    Step("singleplayer");
                }
                continue;
            }
            if (top is NSingleplayerSubmenu modes && !modeChosen)
            {
                if (Click(modes, modeButton))
                {
                    modeChosen = true;
                    Step(modeButton, .8);
                }
                continue;
            }
            if (top is not NSubmenu screen || screen != main.SubmenuStack.Peek()) return false;
            var lobby = screen switch
            {
                NCustomRunScreen custom when plan.Custom => custom.Lobby,
                NDreadScreen dread when !plan.Custom && plan.Mode == GameMode.Dread => dread.Lobby,
                NBlitzScreen blitz when !plan.Custom && plan.Mode == GameMode.Blitz => blitz.Lobby,
                NCharacterSelectScreen standard when !plan.Custom && plan.Mode == GameMode.Standard => standard.Lobby,
                _ => null
            };
            if (lobby == null || lobby.NetService.Type != NetGameType.Singleplayer ||
                lobby.IsAboutToBeginGame() || !string.IsNullOrEmpty(lobby.Seed)) return false;
            if (screen.GetChildren().FirstOrDefault(n => n is NDreadInfoDisclaimer or NBlitzInfoDisclaimer) is { } intro)
            {
                if (Click(intro, "%ConfirmButton")) Step("mode intro");
                continue;
            }
            var confirm = screen.GetNodeOrNull<NConfirmButton>(screen is NDreadScreen ? "%ConfirmButton" : "ConfirmButton");
            if (!Ready(confirm)) continue;
            if (!picked)
            {
                var target = plan.Rotating && AscensionHelper.GetCurrentRotatingDreadWinStreak(false) > 0
                    ? ModelDb.GetId<RotatingCharacter>() : expected;
                var container = screen.GetNode<Control>(screen switch
                {
                    NDreadScreen => "%ButtonContainer",
                    NCustomRunScreen => "LeftContainer/CharSelectButtons/ButtonContainer",
                    _ => "CharSelectButtons/ButtonContainer"
                });
                var button = container.GetChildren().OfType<NCharacterSelectButton>()
                    .FirstOrDefault(b => Ready(b) && !b.IsLocked && b.Character?.Id == target);
                if (button == null) continue;
                button.Select();
                picked = true;
                Step("character " + expected);
                continue;
            }
            if (lobby.LocalPlayer.character?.Id != expected) return false;
            if (!setup)
            {
                if (screen is NDreadScreen dread)
                {
                    var tick = dread.GetNode<NDreadBeginRotationTickbox>("%RotatingTickbox");
                    if (tick.IsVisibleInTree() && tick.IsTicked != plan.Rotating)
                    {
                        if (!Ready(tick)) continue;
                        tick.ForceClick();
                        Step("rotation " + plan.Rotating);
                    }
                }
                if (screen is NCustomRunScreen custom)
                {
                    if (!ApplyCustom(custom, plan)) return false;
                    Step("custom settings");
                }
                setup = true;
                if (delay > .12) continue;
            }
            if (lobby.GameMode != plan.Mode || lobby.LocalPlayer.isRotatingDread != plan.Rotating) return false;
            if (plan.Mode != GameMode.Dread && lobby.Ascension != plan.Ascension)
            {
                int previous = lobby.Ascension;
                string arrow = plan.Ascension > previous ? "RightArrow" : "LeftArrow";
                if (!Click(screen, $"%AscensionPanel/HBoxContainer/{arrow}Container/{arrow}")) continue;
                if (previous == lobby.Ascension) return false;
                Step($"A{lobby.Ascension}", .18);
                continue;
            }
            if (plan.Custom && !SameModifiers(lobby, plan)) return false;
            // This is the only embark action. The game's own BeginRun stops menu music.
            confirm!.ForceClick();
            embarked = true;
            Step($"embark {plan.Mode} A{plan.Ascension} rotating={plan.Rotating}", .18);
        }
        return false;
    }

    private static bool Click(Node parent, string path)
    {
        var button = parent.GetNodeOrNull<NClickableControl>(path);
        if (!Ready(button)) return false;
        button!.ForceClick();
        return true;
    }

    private static bool ApplyCustom(NCustomRunScreen screen, Selection plan)
    {
        var mode = screen.GetNode<NCustomGameModeDropdown>("%GameModeDropdown");
        if (mode.SelectedGameMode != plan.Mode)
        {
            if (!Ready(mode) || !mode.FindChildren("*", owned: false)
                .OfType<NCustomGameModeDropdownItem>().Any(i => i.GameMode == plan.Mode)) return false;
            mode.SetSelectedGameMode(plan.Mode);
        }
        screen.GetNode<NCustomRunModifiersList>("%ModifiersList").SetTickedModifiers(plan.Modifiers ?? []);
        return SameModifiers(screen.Lobby, plan);
    }

    private static bool SameModifiers(StartRunLobby lobby, Selection plan) =>
        lobby.Modifiers.Count == (plan.Modifiers?.Length ?? 0) &&
        lobby.Modifiers.All(m => plan.Modifiers!.Any(x => x.IsEquivalent(m)));

    private static bool AdvanceTimeline(NTimelineScreen timeline)
    {
        if (timeline.CurrentUnlockScreen is { } unlock) return Click(unlock, "ConfirmButton");
        if (timeline.GetChildren().OfType<NTimelineTutorial>().FirstOrDefault() is { } tutorial)
            return Click(tutorial, "%AcknowledgeButton");
        var inspect = timeline.GetNodeOrNull<NEpochInspectScreen>("%EpochInspectScreen");
        if (inspect?.IsVisibleInTree() == true) return Click(inspect, "%CloseButton");
        if (timeline.GetNode<Control>("%InputBlocker").IsVisibleInTree()) return false;
        if (SaveManager.Instance.GetDiscoveredEpochCount() == 0) return Click(timeline, "BackButton");
        var slot = timeline.GetNode<Control>("%EpochSlots").FindChildren("*", owned: false)
            .OfType<NEpochSlot>().FirstOrDefault(s => s.State == EpochSlotState.Obtained && s.HasSpawned && Ready(s));
        if (slot == null) return false;
        slot.ForceClick();
        return true;
    }
}
