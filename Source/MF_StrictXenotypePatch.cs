using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Verse;

namespace MoreFactions
{
    /// <summary>
    /// «Строгое соответствие ксенотипам фракции»: пешки фракций, участвующих в эволюции,
    /// получают ксенотип по текущим долям фракции, а не по набору PawnKindDef.
    /// Квестовые, принудительные и уникальные пешки не затрагиваются.
    /// </summary>
    [StaticConstructorOnStartup]
    public static class MF_StrictXenotypePatch
    {
        static MF_StrictXenotypePatch()
        {
            var method = AccessTools.Method(typeof(PawnGenerator), "GetXenotypeForGeneratedPawn");
            var available = AccessTools.Method(typeof(PawnGenerator), "XenotypesAvailableFor");
            Log.Message($"[MF] StrictXenotypePatch method={(method != null ? method.Name : "NULL")}");
            var harmony = new Harmony("com.morefactions.strictxenotypes");
            if (method != null)
            {
                harmony.Patch(method,
                    postfix: new HarmonyMethod(typeof(MF_StrictXenotypePatch), nameof(GetXenotypePostfix)));
                // Проверка, что патч реально зарегистрирован
                int registered = Harmony.GetPatchInfo(method)?.Owners.Count(o => o == harmony.Id) ?? -1;
                Log.Message($"[MF] StrictXenotypePatch registered={registered}");
            }
            if (available != null)
            {
                harmony.Patch(available,
                    postfix: new HarmonyMethod(typeof(MF_StrictXenotypePatch), nameof(XenotypesAvailablePostfix)));
                Log.Message($"[MF] StrictXenotypePatch XenotypesAvailableFor patched");
            }
        }

        public static void GetXenotypePostfix(PawnGenerationRequest request, ref XenotypeDef __result)
        {
            try
            {
                if (!MoreFactionsMod.settings.strictFactionXenotypes)
                {
                    LogOnce("галочка strictFactionXenotypes выключена - патч пропущен");
                    return;
                }

                // Пешки на карте генерируются при её загрузке (MapInitializing), а не только в Playing
                if (Current.ProgramState == ProgramState.Entry)
                    LogOnce($"вызов в состоянии Entry (генерация мира) - в лог не пишется");

                var faction = request.Faction;
                if (faction?.def?.xenotypeSet == null || !MF_XenotypeEvolution.Participates(faction))
                {
                    // Пешки колонии генерируются постоянно - в лог не пишем, чтобы не шумело
                    if (faction?.IsPlayer != true)
                        DebugLog($"skip: faction '{faction?.Name}' не участвует в эволюции (kind={request.KindDef?.defName})");
                    return;
                }

                // Квесты, сангвофаги, боссы и сохраненные модами пешки: всё принудительное не трогаем
                if (request.ForcedXenotype != null)
                {
                    DebugLog($"skip {faction.Name}: ForcedXenotype={request.ForcedXenotype.defName} (kind={request.KindDef?.defName})");
                    return;
                }
                if (request.ForcedCustomXenotype != null)
                {
                    DebugLog($"skip {faction.Name}: ForcedCustomXenotype (kind={request.KindDef?.defName})");
                    return;
                }
                if (request.AllowedXenotypes != null && request.AllowedXenotypes.Any())
                {
                    DebugLog($"skip {faction.Name}: AllowedXenotypes={request.AllowedXenotypes.Count} (kind={request.KindDef?.defName})");
                    return;
                }

                var kind = request.KindDef;
                if (kind == null)
                {
                    DebugLog($"skip {faction.Name}: KindDef = null");
                    return;
                }

                XenotypeDef picked = PickByFactionShares(faction);
                if (picked == null)
                {
                    DebugLog($"skip {faction.Name}: пустой состав фракции (kind={kind.defName})");
                    return;
                }

                XenotypeDef before = __result;
                __result = picked;
                DebugLog($"apply {faction.Name}: {before?.label ?? "null"} -> {picked.label} (kind={kind.defName}, useFactionXenotypes={kind.useFactionXenotypes}, kindSet={kind.xenotypeSet?.Count ?? 0})");
            }
            catch (Exception e)
            {
                Log.WarningOnce($"[MF] Strict xenotype matching failed: {e.Message}", 0x4D463150);
            }
        }

        /// <summary>
        /// Отряды и базы собираются через PawnGroupMakerUtility: он вызывает XenotypesAvailableFor,
        /// где набор PawnKindDef (у Империи - гусары/первозданные) подмешивается поверх фракции,
        /// а результат уходит в запрос как ForcedXenotype. Поэтому один патч на GetXenotype
        /// Империю не ловил - ForcedXenotype мы пропускаем ради квестов. Здесь подменяем сами веса.
        /// </summary>
        public static void XenotypesAvailablePostfix(PawnKindDef kind, FactionDef factionDef, Faction faction, ref Dictionary<XenotypeDef, float> __result)
        {
            try
            {
                if (!MoreFactionsMod.settings.strictFactionXenotypes || __result == null) return;

                // Живая фракция важнее дефа: доли хранятся у неё
                var live = faction;
                if (live == null && factionDef != null && Find.FactionManager != null)
                    live = Find.FactionManager.AllFactions.FirstOrDefault(f => f.def == factionDef && !f.IsPlayer && !f.defeated);
                if (live?.def?.xenotypeSet == null || !MF_XenotypeEvolution.Participates(live)) return;

                var shares = MF_XenotypeEvolution.ReadShares(live.def.xenotypeSet);
                if (shares.Count == 0) return;

                // Меняем словарь на месте: генератор дальше фильтрует его же по canGenerateAsCombatant
                __result.Clear();
                foreach (var s in shares) __result[s.Key] = s.Value;

                DebugLog($"weights {live.Name}: {string.Join(", ", shares.Select(x => $"{x.Key.label} {x.Value:P0}"))} (kind={kind?.defName})");
            }
            catch (Exception e)
            {
                Log.WarningOnce($"[MF] Strict xenotype weights failed: {e.Message}", 0x4D463151);
            }
        }

        private static bool loggedOnce;

        // Диагностика причины молчания: пишется всегда, но один раз за сессию
        private static void LogOnce(string message)
        {
            if (loggedOnce) return;
            loggedOnce = true;
            Log.Message($"[MF] StrictXenotypePatch: {message}");
        }

        // Отладочный лог: всё кроме генерации мира (Entry). MapInitializing нужен - при загрузке карты
        // как раз генерируются пешки баз и отрядов, включая Империю
        private static void DebugLog(string message)
        {
            if (Current.ProgramState == ProgramState.Entry) return;
            Log.Message($"[MF] StrictXenotypePatch: {message}");
        }

        private static XenotypeDef PickByFactionShares(Faction faction)
        {
            var shares = MF_XenotypeEvolution.ReadShares(faction.def.xenotypeSet);
            if (shares.Count == 0) return null;
            float roll = Rand.Value;
            float running = 0f;
            foreach (var s in shares)
            {
                running += s.Value;
                if (roll <= running) return s.Key;
            }
            return shares.Last().Key;
        }
    }
}
