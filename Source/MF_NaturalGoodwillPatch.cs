using System;
using HarmonyLib;
using RimWorld;
using Verse;

namespace MoreFactions
{
    // Сдвиг базовой репутации MF-фракций от спавн-ролла: hostile -80, neutral 0
    // (у перм-врагов -100, но базовая там не используется).
    // Прибавляется к ванильному расчёту — идеология и «атака поселения» продолжают работать
    [HarmonyPatch(typeof(Faction), "NaturalGoodwill", MethodType.Getter)]
    public static class MF_NaturalGoodwillPatch
    {
        [HarmonyPostfix]
        public static void Postfix(Faction __instance, ref int __result)
        {
            if (__instance?.def == null || !__instance.def.defName.StartsWith("MF_") || __instance.def.modContentPack?.PackageId.ToLower().StartsWith("helldan.morefactions") != true) return;

            var mgr = Find.World?.GetComponent<MoreFactionsManager>();
            if (mgr != null && mgr.factionNaturalGoodwill.TryGetValue(__instance.loadID, out int saved))
            {
                __result += saved;
            }
        }
    }
}
