using Godot;
using MegaCrit.Sts2.Core.Nodes;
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
        LiveVisible(map) && ActiveScreenContext.Instance.IsCurrent(map);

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
        if (!openedDuringTravel || arrivalMap is not { } map) return false;
        var manager = RunManager.Instance;
        if (!GodotObject.IsInstanceValid(map) || map != NMapScreen.Instance || !map.IsOpen)
        {
            ClearArrivalGuard();
            return false;
        }
        if (manager.IsChangingRooms || map.IsTraveling || manager.IsPaused ||
            ActiveScreenContext.Instance.GetCurrentScreen() != map) return false;

        ClearArrivalGuard();
        if (manager.DebugOnlyGetState() is not { Players.Count: 1 } run) return false;
        bool pending = run.CurrentRoom switch
        {
            RestSiteRoom rest => rest.Options.Any(option => option.IsEnabled),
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
