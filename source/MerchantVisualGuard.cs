using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Bindings.MegaSpine;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;

namespace SpireAutopilot;

// NMerchantCharacter is the player's portrait in the shop. The native methods
// bind child zero as a SpineSprite, but some replacement rigs put a mesh there.
[ModInitializer(nameof(Install))]
internal static class MerchantVisualGuard
{
    internal static void Install()
    {
        var harmony = new Harmony("local.spire-autopilot.merchant-visual");
        // Let registered BaseLib/RitsuLib custom playback run first.
        Patch(nameof(NMerchantCharacter.PlayAnimation), nameof(BeforePlayback));
        Patch(nameof(NMerchantCharacter._Ready), nameof(BeforeReady));

        void Patch(string name, string prefix)
        {
            try
            {
                var method = AccessTools.DeclaredMethod(typeof(NMerchantCharacter), name);
                if (method == null || Harmony.GetPatchInfo(method)?.Owners.Contains(harmony.Id) == true) return;
                harmony.Patch(method, prefix: new HarmonyMethod(typeof(MerchantVisualGuard), prefix) { priority = Priority.Last });
            }
            catch (Exception error)
            {
                GD.Print($"[SpireAutopilot] Merchant visual guard: {name} ({error.GetType().Name})");
            }
        }
    }

    private static bool BeforeReady(NMerchantCharacter __instance) =>
        PlayOrUseNative(__instance, "relaxed_loop", true);

    private static bool BeforePlayback(NMerchantCharacter __instance, string __0, bool __1) =>
        PlayOrUseNative(__instance, __0, __1);

    private static bool PlayOrUseNative(NMerchantCharacter portrait, string animation, bool loop)
    {
        if (portrait.GetChildCount() > 0 && portrait.GetChild(0).GetClass() == MegaSprite.spineClassName)
            return true;

        // A SpineSprite can itself be the root. A decoration may also precede
        // the sprite. Leave fully custom visuals in the hands of their mod.
        Node? node = portrait.GetClass() == MegaSprite.spineClassName ? portrait :
            portrait.GetChildren().FirstOrDefault(child => child.GetClass() == MegaSprite.spineClassName);
        if (node != null && !node.IsQueuedForDeletion())
        {
            var sprite = new MegaSprite(node);
            portrait.RunWhenSpineReady(sprite, state =>
            {
                if (GodotObject.IsInstanceValid(node) && !node.IsQueuedForDeletion() && sprite.HasAnimation(animation))
                    state.SetAnimation(animation, loop);
            });
        }
        return false;
    }
}
