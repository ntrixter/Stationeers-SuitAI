using Assets.Scripts.Inventory;
using HarmonyLib;

namespace SuitAI;

// Esc closes the Suit AI panel first, before the game opens its pause menu (same as the Stationpedia).
[HarmonyPatch(typeof(InventoryManager), nameof(InventoryManager.CancelKeyActions))]
internal static class CancelKeyActionsPatch
{
    private static bool Prefix() => !SuitAiPanel.ConsumeEscape();
}

// Enter (KeyMap.Chatting) opens the game's chat window unless the Stationpedia is open. Skip it while the panel is open.
[HarmonyPatch(typeof(InventoryManager), "HandleReturnInput")]
internal static class HandleReturnInputPatch
{
    private static bool Prefix() => !SuitAiPanel.IsOpen;
}

[HarmonyPatch(typeof(InventoryManager), nameof(InventoryManager.CancelKeyActionsTypingState))]
internal static class CancelKeyActionsTypingPatch
{
    private static bool Prefix() => !SuitAiPanel.ConsumeEscape();
}
