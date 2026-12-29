using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;

namespace SpireAutopilot;

// A viewport resize (including opening or closing LiveDeckDock) reaches every
// remote cursor before a peer has necessarily sent its first pointer update.
// Bot peers may never send one. UpdateImage calls RefreshSize itself once ready.
[ModInitializer(nameof(Install))]
internal static class RemoteCursorSizeGuard
{
    internal static void Install()
    {
        try
        {
            var harmony = new Harmony("local.spire-autopilot.remote-cursor");
            var refresh = AccessTools.DeclaredMethod(typeof(NRemoteMouseCursor), nameof(NRemoteMouseCursor.RefreshSize));
            if (refresh == null || Harmony.GetPatchInfo(refresh)?.Owners.Contains(harmony.Id) == true) return;
            harmony.Patch(refresh, prefix: new HarmonyMethod(typeof(RemoteCursorSizeGuard), nameof(CanResize))
            {
                priority = Priority.Last
            });
        }
        catch (Exception error)
        {
            GD.Print($"[SpireAutopilot] Remote cursor size guard: {error.GetType().Name}");
        }
    }

    private static bool CanResize(NRemoteMouseCursor __instance, TextureRect? ____textureRect) =>
        GodotObject.IsInstanceValid(__instance) && __instance.IsInsideTree() &&
        GodotObject.IsInstanceValid(____textureRect) && GodotObject.IsInstanceValid(____textureRect.Texture);
}
