using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Unlocks;

namespace Sts2DevBridge;

/// <summary>
/// Makes every unlock state the game derives from the local progress save equal <see cref="UnlockState.all"/>.
/// Applied only when <see cref="Core.UnlockAll.IsEnabled"/> holds (the action gate is open); otherwise nothing is
/// patched. Target: the <c>UnlockState(ProgressState)</c> constructor, the one point every local-player path reaches:
/// <c>ProgressSaveManager.GenerateUnlockState</c> (character select buttons, client lobby join, compendium screens,
/// single-player run start) calls it, and the host lobby (<c>StartRunLobby.AddLocalHostPlayer</c> from character
/// select, custom and daily runs) constructs it directly, bypassing GenerateUnlockState. A postfix cannot replace a
/// constructed instance, so it copies <see cref="UnlockState.all"/>'s epochs, encounters and run count into the new
/// instance. It never touches the progress save, any file, or any other object. Verified in game only; re-check the
/// field names with ref_get_type after a game patch.
/// </summary>
public static class UnlockAllPatch
{
    // private state of UnlockState; null on a game build that renamed them, which disables the patch
    private static readonly FieldInfo? EpochsField = AccessTools.Field(typeof(UnlockState), "_unlockedEpochIds");
    private static readonly FieldInfo? EncountersField = AccessTools.Field(typeof(UnlockState), "_encountersSeen");
    private static readonly FieldInfo? RunsField = AccessTools.Field(typeof(UnlockState), "<NumberOfRuns>k__BackingField");

    /// <summary>Patches the constructor. Returns a log-ready reason when it could not.</summary>
    /// <param name="harmony">The bridge's harmony instance.</param>
    /// <param name="error">Why the patch was not applied.</param>
    public static bool Apply(Harmony harmony, out string error)
    {
        error = "";
        var ctor = AccessTools.Constructor(typeof(UnlockState), [typeof(ProgressState)]);
        if (ctor is null || EpochsField is null || EncountersField is null || RunsField is null)
        {
            error = "this game build has no UnlockState(ProgressState) or its fields were renamed; the bridge needs an update";
            return false;
        }
        harmony.Patch(ctor, postfix: new HarmonyMethod(typeof(UnlockAllPatch), nameof(Postfix)));
        return true;
    }

    /// <summary>
    /// Copies <see cref="UnlockState.all"/> into the freshly built instance. Never throws into the game: on any
    /// failure the instance keeps whatever the original constructor produced (or was copied so far).
    /// </summary>
    /// <param name="__instance">The unlock state the game just derived from progress.</param>
    public static void Postfix(UnlockState __instance)
    {
        try
        {
            var all = UnlockState.all;
            if (ReferenceEquals(__instance, all)) return;
            // the sets are the new instance's own; filling them in place leaves the readonly fields untouched
            if (EpochsField!.GetValue(__instance) is HashSet<string> epochs && EpochsField.GetValue(all) is HashSet<string> allEpochs)
                epochs.UnionWith(allEpochs);
            if (EncountersField!.GetValue(__instance) is HashSet<ModelId> seen && EncountersField.GetValue(all) is HashSet<ModelId> allSeen)
                seen.UnionWith(allSeen);
            RunsField!.SetValue(__instance, all.NumberOfRuns);
        }
        catch (Exception ex)
        {
            LogOnce(ex);
        }
    }

    private static int _logged;

    // one error line per process; this runs on every unlock-state build
    private static void LogOnce(Exception ex)
    {
        if (Interlocked.Exchange(ref _logged, 1) == 0)
            BridgeEntry.Logger.Error($"unlock-all patch failed; the game keeps its own unlock state: {ex}");
    }
}
