using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Runs;
using System.Reflection;

namespace SpireAutopilot;

public partial class AutopilotHost
{
    internal AutopilotConfig PartySettings => config;
}

// The default seat runtime lives in PartyRuntime. Bind an existing legacy lobby
// only if the user still loads that separate mod, so it cannot create a second set of seats.
[ModInitializer(nameof(Install))]
internal static partial class PartyBot
{
    private const string Prefix = "AiTeammate.AiTeammateCode.";
    private static readonly Harmony Harmony = new("local.spire-autopilot.party-bot");
    private sealed record Connection(object Manager, PropertyInfo Player, PropertyInfo Solo,
        Func<ulong, bool> IsAi, Func<bool> External);
    private static Connection? link;
    private static bool usePilot = true;
    internal static bool PilotActive => usePilot && link is { } data && !data.External();
    private static Control? lobby;
    internal static bool LobbyVisible => GodotObject.IsInstanceValid(lobby) && lobby!.IsVisibleInTree();
    internal static bool Available => link != null;
    internal static bool IsBot(ulong id) => link?.IsAi(id) == true;
    private static bool fullPilot;
    internal static string Latest(ulong id) => RunManager.Instance.DebugOnlyGetState()?.Players
        .FirstOrDefault(p => p.NetId == id) is { } p && Rooms.TryGetValue(p, out var seat) ? seat.Last : "";

    public static void Install()
    {
        try
        {
            PartyNames.Install(Harmony);
            Harmony.Patch(AccessTools.Method(typeof(NGame), "_Ready"),
                postfix: new HarmonyMethod(typeof(PartyBot), nameof(Ready)));
            Harmony.Patch(AccessTools.Method(typeof(NCharacterSelectScreen), "AfterInitialized"),
                postfix: new HarmonyMethod(typeof(PartyBot), nameof(OnLobby)) { priority = Priority.Last });
            if (NGame.Instance != null) Ready();
        }
        catch (Exception e) { LogFailure(e); }
    }

    private static void Ready() => Callable.From(Bind).CallDeferred();

    private static void Bind()
    {
        if (link != null) return;
        try
        {
            var assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a =>
                a.GetName().Name == "AiTeammate.Content");
            if (assembly == null) return;
            Type Require(string name) => assembly.GetType(Prefix + name, true)!;
            var manager = Require("AiTeammateManager");
            var play = manager.GetMethod("ProcessCombatTurnAsync", Type.EmptyTypes);
            var identity = Require("Compat.AiIdentity").GetMethod("IsAi", [typeof(ulong)]);
            var external = Require("Agent.AgentDecisionBroker").GetProperty("Enabled")?.GetMethod;
            if (play?.ReturnType != typeof(Task) || identity == null || external == null ||
                manager.GetProperty("Instance")?.GetValue(null) is not { } instance ||
                manager.GetProperty("AiPlayer") is not { } player || player.PropertyType != typeof(Player) ||
                manager.GetProperty("IsSoloControlled") is not { } solo)
                throw new MissingMemberException("AiTeammate combat interface");
            var pending = new Connection(instance, player, solo,
                identity.CreateDelegate<Func<ulong, bool>>(), external.CreateDelegate<Func<bool>>());
            Harmony.Patch(play, prefix: new HarmonyMethod(typeof(PartyBot), nameof(Plan)));
            link = pending;
            HideLegacyPanel(assembly);
            var bridge = assembly.GetType(Prefix + "Decision.PilotDecisions")?.GetField("Decide");
            if (bridge != null)
            {
                Func<Player, string, object?[], CancellationToken, Task<(int[], string)?>> planner = PlanRoomAsync;
                bridge.SetValue(null, planner);
                fullPilot = true;
            }
            GD.Print($"[SpireAutopilot] PARTY_BOT bridge ready rooms={fullPilot}");
        }
        catch (Exception e) { LogFailure(e); }
    }

    private static void HideLegacyPanel(Assembly library)
    {
        try
        {
            var patch = library.GetType(Prefix+"Patches.NGamePatch");
            if (patch?.GetMethod("ShouldShowChatPanel", BindingFlags.Static|BindingFlags.NonPublic) is { } shouldShow)
                Harmony.Patch(shouldShow, prefix:new HarmonyMethod(typeof(PartyBot),nameof(UsePilotChat)));
            if (library.GetType(Prefix+"Compat.AiNames")?.GetMethod("ForSeat",[typeof(ulong)]) is { } name)
                Harmony.Patch(name, prefix:new HarmonyMethod(typeof(PartyBot),nameof(UsePilotName)));
        }
        catch (Exception e) { LogFailure(e); }
    }
    private static bool UsePilotChat(ref bool __result)
    {
        if (!PilotActive || link!.Solo.GetValue(link.Manager) is true) return true;
        __result=false;
        return false;
    }
    private static bool UsePilotName(ulong __0,ref string __result)
    {
        if (!IsBot(__0)) return true;
        __result=PartyNames.Name(__0);
        return false;
    }
    private static void LogFailure(Exception e) =>
        GD.PrintErr($"[SpireAutopilot] PARTY_BOT fallback={e.GetBaseException().GetType().Name}");

    private static void OnLobby(NCharacterSelectScreen __instance)
    {
        try
        {
            lobby = __instance.Lobby?.NetService.Type is NetGameType.Host or NetGameType.Client ? __instance : null;
            if (link == null || BuiltIn || __instance.Lobby?.NetService.Type != NetGameType.Host ||
                __instance.GetNodeOrNull<Control>("__AiTeammateContainer") is not { } panel ||
                panel.GetChildren().OfType<VBoxContainer>().FirstOrDefault() is not { } list ||
                list.HasNode("SpirePilotBot")) return;
            // Keep the seat owner's original button, press handlers and translations.
            if (list.GetChildren().OfType<Button>().FirstOrDefault(x => x is not CheckBox) is { } add)
            {
                AutopilotTheme.Primary(add);
                add.AddThemeFontSizeOverride("font_size", 19);
                add.TooltipText = "每点一次添加一名 AI，点对应头像选角色。";
            }
            var option = new CheckBox
            {
                Name = "SpirePilotBot",
                Text = fullPilot ? "AI 队友全程领航" : "让领航为 AI 队友出牌",
                ButtonPressed = usePilot,
                CustomMinimumSize = new Vector2(0, 36),
                TooltipText = fullPilot ? "每名 AI 分别选路、构筑、购物和战斗。使用房主的领航设置，选择 API 时会按席位调用模型。"
                    : "上方添加 AI，点头像给它选角色并准备。领航在本机计算队友的出牌和药水，F9 只控制你自己。"
            };
            option.AddThemeFontSizeOverride("font_size", 17);
            option.Toggled += enabled => usePilot = enabled;
            list.AddChild(option);
            var hint = new Label
            {
                Text = "F9 只暂停自己，队友继续行动。",
                MouseFilter = Control.MouseFilterEnum.Ignore,
                AutowrapMode = TextServer.AutowrapMode.WordSmart,
                CustomMinimumSize = new Vector2(276, 0),
                Visible = usePilot
            };
            hint.AddThemeFontSizeOverride("font_size", 15);
            hint.AddThemeColorOverride("font_color", new Color("f4deb3"));
            option.Toggled += enabled => hint.Visible = enabled;
            list.AddChild(hint);
        }
        catch (Exception e) { LogFailure(e); }
    }

    internal static object? ChatContext()
    {
        if (link == null || RunManager.Instance.DebugOnlyGetState() is not { } run ||
            !CoopRun.IsMultiplayer(run)) return null;
        var aiSeats = run.Players.Where(p => link.IsAi(p.NetId) && p != CoopRun.Local(run))
            .Select(ai => new
            {
                seat = CoopRun.Seat(run, ai) + 1, character = ai.Character.Id.Entry,
                hp = ai.Creature.CurrentHp, maxHp = ai.Creature.MaxHp, block = ai.Creature.Block,
                energy = ai.PlayerCombatState?.Energy, hand = ai.PlayerCombatState?.Hand.Cards.Select(c => c.Id.Entry).ToArray(),
                potions = ai.PotionSlots.Select(p => p?.Id.Entry).ToArray()
            }).ToArray();
        return aiSeats.Length switch { 0 => null, 1 => aiSeats[0], _ => aiSeats };
    }

    private static bool Plan(object __instance, ref Task __result)
    {
        try
        {
            if (!usePilot || link is not { } integration || !ReferenceEquals(__instance, integration.Manager) ||
                RunManager.Instance.NetService is not { Type: NetGameType.Host, IsConnected: true } ||
                integration.Solo.GetValue(__instance) is not false || integration.External() ||
                integration.Player.GetValue(__instance) is not Player bot || !integration.IsAi(bot.NetId) ||
                CombatManager.Instance.DebugOnlyGetState() is not { } battle ||
                !battle.Players.Contains(bot) || !bot.Creature.IsAlive || bot.PlayerCombatState == null ||
                CoopRun.Local(battle.RunState) is not { } me || me == bot || !CoopRun.CanAct(battle.RunState) ||
                NGame.Instance?.GetNodeOrNull<AutopilotHost>("SpireAutopilotHost")?.PartySettings is not { } config)
                return true;
            __result = PartyBotCombat.Run(battle, bot, config);
            return false;
        }
        catch (Exception e) { LogFailure(e); return true; }
    }
}
