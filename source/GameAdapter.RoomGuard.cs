using Godot;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

public sealed partial class GameAdapter
{
    // A delayed Proceed from the previous room can reopen the map between ClearScreens
    // and the new room's _Ready. Watch only our own single-player travel, not map browsing.
    private NMapScreen? arrivalMap;
    private bool openedDuringTravel;

    internal bool TravelReady => !InCombat && RunManager.Instance is { IsChangingRooms: false, IsPaused: false } &&
        NMapScreen.Instance is { IsOpen: true, IsTravelEnabled: true, IsTraveling: false } map &&
        LiveVisible(map) && ActiveScreenContext.Instance.IsCurrent(map) &&
        !PendingRestChoice(RunManager.Instance.DebugOnlyGetState());

    // Options is the synchronizer's local list, even when another seat has finished.
    // A successful choice removes itself. A cancelled smith or a relic's second
    // action still needs attention, regardless of the state of the proceed arrow.
    internal static bool PendingRestChoice(IRunState? run)
    {
        if (run?.CurrentRoom is not RestSiteRoom rest || CoopRun.Local(run) == null) return false;
        var options = rest.Options;
        if (options.Any(option => option.IsEnabled)) return true;
        return options.Count > 0 && NRestSiteRoom.Instance is { } scene && scene.IsNodeReady() &&
            options.Any(option => scene.GetButtonForOption(option) is { } button && Member(button, "_executingOption") is true);
    }

    internal bool TravelRouteVisible => routeTrace != null && LiveVisible(routeTrace) && routeScreen == NMapScreen.Instance;

    private void SelectMapPoint(NMapScreen map, NMapPoint point)
    {
        ClearArrivalGuard();
        if (RunManager.Instance.DebugOnlyGetState()?.Players.Count == 1)
        {
            arrivalMap = map;
            map.Opened += OnArrivalMapOpened;
        }
        map.OnMapPointSelectedLocally(point);
    }

    private void OnArrivalMapOpened()
    {
        if (arrivalMap is not { } map) return;
        if (!map.IsTraveling && !RunManager.Instance.IsChangingRooms)
        {
            ClearArrivalGuard();
            return;
        }
        openedDuringTravel = true;
        map.Opened -= OnArrivalMapOpened;
        map.Closed += ClearArrivalGuard;
    }

    internal void ClearArrivalGuard()
    {
        if (arrivalMap is { } map && GodotObject.IsInstanceValid(map))
        {
            map.Opened -= OnArrivalMapOpened;
            map.Closed -= ClearArrivalGuard;
        }
        arrivalMap = null;
        openedDuringTravel = false;
    }

    internal bool TryRestoreInterruptedRoom()
    {
        var manager = RunManager.Instance;
        var map = NMapScreen.Instance;
        if (openedDuringTravel && (map != arrivalMap || map is not { IsOpen: true }))
            ClearArrivalGuard();
        if (map is not { IsOpen: true, IsTraveling: false } || manager.IsChangingRooms || manager.IsPaused ||
            ActiveScreenContext.Instance.GetCurrentScreen() != map) return false;

        var run = manager.DebugOnlyGetState();
        bool interrupted = openedDuringTravel;
        if (interrupted) ClearArrivalGuard();
        // Another mod may already have opened the map before the campfire was
        // created. Check both seats independently, even after travel has ended.
        // A map opened from the top bar for inspection normally has travel locked.
        if (run?.CurrentRoom is RestSiteRoom)
        {
            if ((!interrupted && !map.IsTravelEnabled) || !PendingRestChoice(run)) return false;
            map.SetTravelEnabled(false);
            map.Close(animateOut: false);
            GD.Print("[SpireAutopilot] ROOM_RECOVERED room=RestSite reason=local_choice_pending");
            return true;
        }
        if (!interrupted || run is not { Players.Count: 1 }) return false;
        bool pending = run.CurrentRoom switch
        {
            MerchantRoom => ShopVisit != inspectedShopVisit,
            TreasureRoom => NRun.Instance?.TreasureRoom != null,
            EventRoom evt => !evt.IsPreFinished && !evt.LocalMutableEvent.IsFinished,
            CombatRoom => InCombat,
            _ => false
        };
        if (!pending) return false;
        // Proceed also unlocked the next vote. The merchant normally enables travel
        // at the entrance; other rooms unlock it only once their choices finish.
        if (run.CurrentRoom is not MerchantRoom) map.SetTravelEnabled(false);
        map.Close(animateOut: false);
        GD.Print($"[SpireAutopilot] ROOM_RECOVERED room={run.CurrentRoom!.RoomType} reason=map_opened_during_travel");
        return true;
    }
}
