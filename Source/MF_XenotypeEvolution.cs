using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace MoreFactions
{
    /// <summary>
    /// Снимок состава ксенотипов фракции. В отличие от MF_XenoSaveData хранит и baselinerChance,
    /// чтобы ванильные дефы откатывались к точно исходному состоянию.
    /// </summary>
    public class MF_XenoSnapshot : IExposable
    {
        public List<XenotypeDef> xenos = new List<XenotypeDef>();
        public List<float> chances = new List<float>();
        public float baselinerChance;

        public void ExposeData()
        {
            Scribe_Collections.Look(ref xenos, "xenos", LookMode.Def);
            Scribe_Collections.Look(ref chances, "chances", LookMode.Value);
            Scribe_Values.Look(ref baselinerChance, "baselinerChance", 0f);
            if (xenos == null) xenos = new List<XenotypeDef>();
            if (chances == null) chances = new List<float>();
        }

        public static MF_XenoSnapshot FromSet(XenotypeSet set)
        {
            var snap = new MF_XenoSnapshot();
            if (set == null) return snap;
            if (MF_XenotypeUtility.BaselinerChanceField != null)
                snap.baselinerChance = (float)MF_XenotypeUtility.BaselinerChanceField.GetValue(set);
            var list = MF_XenotypeUtility.XenotypeChancesField?.GetValue(set) as System.Collections.IEnumerable;
            if (list != null)
            {
                foreach (var obj in list)
                {
                    var xDef = AccessTools.Field(obj.GetType(), "xenotype").GetValue(obj) as XenotypeDef;
                    var chance = (float)AccessTools.Field(obj.GetType(), "chance").GetValue(obj);
                    if (xDef != null && IsFinite(chance) && chance > 0f) { snap.xenos.Add(xDef); snap.chances.Add(chance); }
                }
            }
            return snap;
        }

        public XenotypeSet ToSet()
        {
            var set = new XenotypeSet();
            if (!IsFinite(baselinerChance) || baselinerChance < 0f) baselinerChance = 0f;
            var baselinerField = MF_XenotypeUtility.BaselinerChanceField;
            var chancesField = MF_XenotypeUtility.XenotypeChancesField;
            if (baselinerField != null) baselinerField.SetValue(set, baselinerChance);
            if (chancesField != null && xenos.Count > 0)
            {
                var newList = Activator.CreateInstance(chancesField.FieldType) as System.Collections.IList;
                var entryType = chancesField.FieldType.GetGenericArguments()[0];
                for (int i = 0; i < xenos.Count; i++)
                {
                    if (i >= chances.Count || xenos[i] == null || !IsFinite(chances[i]) || chances[i] <= 0f) continue;
                    var entry = Activator.CreateInstance(entryType);
                    AccessTools.Field(entryType, "xenotype").SetValue(entry, xenos[i]);
                    AccessTools.Field(entryType, "chance").SetValue(entry, chances[i]);
                    newList.Add(entry);
                }
                chancesField.SetValue(set, newList);
            }
            return set;
        }

        internal static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
    }

    /// <summary>Сохраняемое состояние эволюции (живет внутри MoreFactionsManager).</summary>
    public class MF_EvolutionState : IExposable
    {
        // FactionID -> состав после эволюции
        public Dictionary<int, MF_XenoSnapshot> sets = new Dictionary<int, MF_XenoSnapshot>();
        public int cycleCount;

        // FactionID -> стартовые виды фракции через '|' (записываются один раз, в первом цикле)
        public Dictionary<int, string> nativeXenos = new Dictionary<int, string>();

        public void ExposeData()
        {
            Scribe_Collections.Look(ref sets, "evolvedSets", LookMode.Value, LookMode.Deep);
            Scribe_Values.Look(ref cycleCount, "cycleCount", 0);
            Scribe_Collections.Look(ref nativeXenos, "nativeXenos", LookMode.Value, LookMode.Value);
            if (sets == null) sets = new Dictionary<int, MF_XenoSnapshot>();
            if (nativeXenos == null) nativeXenos = new Dictionary<int, string>();

            // Компоненты мира читаются в LoadingVars; страховочно чистим и в PostLoadInit
            if (Scribe.mode == LoadSaveMode.LoadingVars || Scribe.mode == LoadSaveMode.PostLoadInit) RemoveMissingXenotypes();
        }

        /// <summary>
        /// Выкидывает ссылки на ксенотипы, которых больше нет (отключили мод на расы):
        /// иначе null в долях даёт пустой состав и ошибки при загрузке пешек.
        /// </summary>
        public void RemoveMissingXenotypes()
        {
            foreach (var key in sets.Keys.ToList())
            {
                var snap = sets[key];
                if (snap?.xenos == null || snap.chances == null) { sets.Remove(key); continue; }
                for (int i = snap.xenos.Count - 1; i >= 0; i--)
                {
                    bool bad = snap.xenos[i] == null || i >= snap.chances.Count || !MF_XenoSnapshot.IsFinite(snap.chances[i]);
                    if (!bad) continue;
                    snap.xenos.RemoveAt(i);
                    if (i < snap.chances.Count) snap.chances.RemoveAt(i);
                }
                // Ни одного вида не осталось - запись бесполезна, фракция восстановится как обычно
                if (snap.xenos.Count == 0 && snap.baselinerChance <= 0f) sets.Remove(key);
            }

            // Виды аборигенов, чей деф исчез (отключили мод), больше не получают бонус
            const char separator = '|';
            foreach (var key in nativeXenos.Keys.ToList())
            {
                var kept = nativeXenos[key].Split(separator)
                    .Where(name => !string.IsNullOrEmpty(name) && DefDatabase<XenotypeDef>.GetNamedSilentFail(name) != null)
                    .Distinct().ToList();
                if (kept.Count == 0) nativeXenos.Remove(key);
                else nativeXenos[key] = string.Join(separator.ToString(), kept);
            }
        }
    }

    /// <summary>
    /// Эволюция ксенотипов живых фракций: раз в интервал пересчитывает приспособленность видов
    /// и сдвигает их доли. Новые гибриды внутри живых фракций не создаются — только соотношение.
    /// </summary>
    [StaticConstructorOnStartup]
    public static class MF_XenotypeEvolution
    {
        private const float ExtinctBelow = 0.01f; // 1%
        private const float Epsilon = 0.0005f;
        private const char NativeSeparator = '|';

        // Исходные xenotypeSet сторонних дефов (снимаются на старте, до загрузки любого сейва)
        private static Dictionary<string, MF_XenoSnapshot> originalSets = new Dictionary<string, MF_XenoSnapshot>();

        // Потери за период: FactionID -> defName ксенотипа -> число погибших (в памяти, не сохраняется)
        private static Dictionary<int, Dictionary<string, int>> losses = new Dictionary<int, Dictionary<string, int>>();
        private static HashSet<int> countedDeaths = new HashSet<int>();

        // Демографический тренд: FactionID -> вид, который несколько циклов подряд получает фору (в памяти)
        private static Dictionary<int, (string xenoDefName, int cyclesLeft)> factionTrend = new Dictionary<int, (string, int)>();

        private static bool Ready => MoreFactionsMod.settings.evolutionEnabled && ModsConfig.BiotechActive
                                     && MF_XenotypeUtility.XenotypeChancesField != null;

        static MF_XenotypeEvolution()
        {
            // Снимок всегда читается с чистых дефов; используется только при включенной эволюции сторонних фракций
            // Дефы без xenotypeSet (например, Мирное племя) тоже запоминаем - со значением null
            foreach (var def in DefDatabase<FactionDef>.AllDefs.Where(d => !IsMoreFactionsDef(d) && d.humanlikeFaction))
            {
                originalSets[def.defName] = def.xenotypeSet != null ? MF_XenoSnapshot.FromSet(def.xenotypeSet) : null;
            }

            // Учет потерь: смерть пешки фракции снижает приспособленность её ксенотипа
            var harmony = new Harmony("com.morefactions.evolution");
            var kill = AccessTools.Method(typeof(Pawn), "Kill", new[] { typeof(DamageInfo?), typeof(Hediff) });
            if (kill != null)
            {
                harmony.Patch(kill,
                    prefix: new HarmonyMethod(typeof(MF_XenotypeEvolution), nameof(KillPrefix)),
                    postfix: new HarmonyMethod(typeof(MF_XenotypeEvolution), nameof(KillPostfix)));
            }
        }

        public static bool IsMoreFactionsDef(FactionDef def)
        {
            return def != null && def.defName.StartsWith("MF_") && def.modContentPack?.PackageId.ToLower().StartsWith("helldan.morefactions") == true;
        }

        // ============================================ ПОТЕРИ В БОЯХ ============================================

        public static void KillPrefix(Pawn __instance, out bool __state)
        {
            __state = __instance.health != null && !__instance.health.Dead;
        }

        public static void KillPostfix(Pawn __instance, bool __state)
        {
            try
            {
                if (!__state || __instance.health == null || !__instance.health.Dead) return;
                if (!countedDeaths.Add(__instance.thingIDNumber)) return;
                if (!MoreFactionsMod.settings.evolutionEnabled) return;
                if (!__instance.RaceProps.Humanlike) return;
                var faction = __instance.Faction;
                var xeno = __instance.genes?.Xenotype;
                if (!IsValidFaction(faction) || xeno == null) return;
                if (!losses.TryGetValue(faction.loadID, out var perXeno))
                {
                    perXeno = new Dictionary<string, int>();
                    losses[faction.loadID] = perXeno;
                }
                perXeno.TryGetValue(xeno.defName, out int n);
                perXeno[xeno.defName] = n + 1;
            }
            catch (Exception e)
            {
                Log.WarningOnce($"[MF] Evolution loss tracking failed: {e.Message}", 0x4D463145);
            }
        }

        // ============================================ ЧТЕНИЕ / ЗАПИСЬ СОСТАВА ============================================

        /// <summary>Доли видов фракции, нормализованные к сумме 1. Baseliner участвует наравне с остальными.</summary>
        public static List<KeyValuePair<XenotypeDef, float>> ReadShares(XenotypeSet set)
        {
            var merged = new Dictionary<XenotypeDef, float>();
            if (set == null)
            {
                // Без явного состава фракция целиком состоит из первозданных
                return new List<KeyValuePair<XenotypeDef, float>> { new KeyValuePair<XenotypeDef, float>(XenotypeDefOf.Baseliner, 1f) };
            }

            // Состав задан явно: читаем список шансов и неявных первозданных
            {
                var list = MF_XenotypeUtility.XenotypeChancesField?.GetValue(set) as System.Collections.IEnumerable;
                if (list != null)
                {
                    foreach (var obj in list)
                    {
                        var xDef = AccessTools.Field(obj.GetType(), "xenotype").GetValue(obj) as XenotypeDef;
                        var chance = (float)AccessTools.Field(obj.GetType(), "chance").GetValue(obj);
                        if (xDef == null || !MF_XenoSnapshot.IsFinite(chance) || chance <= 0f) continue;
                        merged.TryGetValue(xDef, out float cur);
                        merged[xDef] = cur + chance;
                    }
                }

                // Неявные первозданные: если сумма шансов меньше 1, остаток населения - базовые люди
                float baseliner = MF_XenotypeUtility.BaselinerChanceField != null ? (float)MF_XenotypeUtility.BaselinerChanceField.GetValue(set) : 0f;
                if (!MF_XenoSnapshot.IsFinite(baseliner) || baseliner < 0f) baseliner = 0f;
                float listSum = merged.Where(kv => kv.Key != XenotypeDefOf.Baseliner).Sum(kv => kv.Value);
                if (baseliner + listSum < 0.999f) baseliner += 1f - (baseliner + listSum);
                if (baseliner > 0f)
                {
                    merged.TryGetValue(XenotypeDefOf.Baseliner, out float curBase);
                    merged[XenotypeDefOf.Baseliner] = curBase + baseliner;
                }
            }

            float sum = merged.Values.Sum();
            if (sum <= 0f || merged.Count == 0) return new List<KeyValuePair<XenotypeDef, float>>();
            // Доли, дающие в сумме 1, не трогаем; перенормировка нужна только если сумма больше 1 (например, шанс 999)
            if (sum <= 1f) return merged.Select(kv => new KeyValuePair<XenotypeDef, float>(kv.Key, kv.Value)).ToList();
            return merged.Select(kv => new KeyValuePair<XenotypeDef, float>(kv.Key, kv.Value / sum)).ToList();
        }

        private static MF_XenoSnapshot WriteShares(Faction faction, List<KeyValuePair<XenotypeDef, float>> shares)
        {
            var snap = new MF_XenoSnapshot();
            foreach (var s in shares)
            {
                if (s.Key == XenotypeDefOf.Baseliner) snap.baselinerChance += s.Value;
                else { snap.xenos.Add(s.Key); snap.chances.Add(s.Value); }
            }
            // Доли храним с точностью до 0.01% и добираем остаток на крупнейшем виде, чтобы сумма была ровно 1
            for (int i = 0; i < snap.chances.Count; i++) snap.chances[i] = (float)Math.Round(snap.chances[i], 4);
            if (snap.chances.Count > 0)
            {
                float rest = 1f - snap.baselinerChance - snap.chances.Sum();
                int biggest = 0;
                for (int i = 1; i < snap.chances.Count; i++) if (snap.chances[i] > snap.chances[biggest]) biggest = i;
                snap.chances[biggest] += rest;
            }
            faction.def.xenotypeSet = snap.ToSet();
            return snap;
        }

        public static void ClearDefCache(FactionDef def)
        {
            try
            {
                AccessTools.Field(typeof(FactionDef), "cachedDescription")?.SetValue(def, null);
            }
            catch { }
        }

        // ============================================ ЦИКЛ ЭВОЛЮЦИИ ============================================

        /// <summary>Вызывается из MoreFactionsManager.WorldComponentTick раз в игровой час.</summary>
        public static void Tick(MoreFactionsManager manager, int currentTick)
        {
            if (!Ready) return;
            int intervalTicks = Math.Max(1, MoreFactionsMod.settings.evolutionIntervalHours) * 2500;
            if (currentTick == 0 || currentTick % intervalTicks != 0) return;
            RunCycle(manager);
        }

        /// <summary>
        /// Фракция, с которой можно работать: не колония, не временная, не побеждённая, человеческая.
        /// </summary>
        public static bool IsValidFaction(Faction faction)
        {
            return faction != null && !faction.IsPlayer && faction.def != null && faction.def.humanlikeFaction
                   && !faction.temporary && !faction.defeated;
        }

        public static bool Participates(Faction faction)
        {
            if (!IsValidFaction(faction) || faction.Hidden) return false;
            if (IsMoreFactionsDef(faction.def)) return true;
            return MoreFactionsMod.settings.evolutionVanillaFactions;
        }

        public static void RunCycle(MoreFactionsManager manager)
        {
            var state = GetState(manager);
            state.cycleCount++;

            // Доли применяются через FactionDef.xenotypeSet (поле, не свойство). Если один деф у двух фракций,
            // запись одной тут же меняет другую - такие фракции не эволюционируют, чтобы не перетирать друг друга
            var sharedDefs = new HashSet<FactionDef>(Find.FactionManager.AllFactions.Where(Participates)
                .GroupBy(f => f.def).Where(g => g.Count() > 1).Select(g => g.Key));

            foreach (var faction in Find.FactionManager.AllFactions.ToList())
            {
                try
                {
                    if (!Participates(faction)) continue;
                    if (sharedDefs.Contains(faction.def))
                    {
                        Log.WarningOnce($"[MF] Эволюция: деф фракции '{faction.def.defName}' общий для нескольких фракций - доли не меняются.", ("MF_shared_" + faction.def.defName).GetHashCode());
                        continue;
                    }
                    var original = ReadShares(faction.def.xenotypeSet);
                    if (original.Count == 0) continue;

                    var current = original;
                    XenotypeDef migrantKind = null;
                    // Стартовые виды запоминаем один раз - дальше они получают бонус аборигена
                    if (!state.nativeXenos.ContainsKey(faction.loadID))
                        state.nativeXenos[faction.loadID] = string.Join("|", original.Select(x => x.Key.defName).Distinct());

                    // Миграция: во фракцию с шансом приходит один вид из состава других живых фракций мира
                    if (MoreFactionsMod.settings.evolutionMigrationChance > 0
                        && original.Count < MoreFactionsMod.settings.maxXenotypesPerFaction
                        && Rand.Value < MoreFactionsMod.settings.evolutionMigrationChance / 100f)
                    {
                        var pool = WorldXenotypePool(faction, original);
                        if (pool.Count > 0)
                        {
                            var migrant = new List<KeyValuePair<XenotypeDef, float>>(current);
                            migrant.Add(new KeyValuePair<XenotypeDef, float>(pool.RandomElement(), Rand.Range(0.05f, 0.10f)));
                            var withMigrant = Normalize(migrant);
                            if (withMigrant != null)
                            {
                                current = withMigrant;
                                migrantKind = withMigrant.Last().Key;
                                // Мигрант сразу получает тренд, чтобы успеть закрепиться во фракции
                                factionTrend[faction.loadID] = (migrantKind.defName, Rand.RangeInclusive(5, 8));
                            }
                            if (MoreFactionsMod.settings.showDebugLogs && !ReferenceEquals(current, original))
                                Log.Message($"[MF] Эволюция: в {faction.Name} мигрировал {current.Last().Key.label}.");
                        }
                    }

                    if (current.Count < 2) continue;

                    // Оценки приспособленности (среда фракции считается один раз, а не на каждый вид)
                    var tiles = SettlementTiles(faction);
                    float avgTemp = tiles.Count == 0 ? 21f : tiles.Average(t => Find.WorldGrid[t].temperature); // без поселений - центр комфортного диапазона
                    float avgPollution = tiles.Count == 0 ? 0f : tiles.Average(t => Find.WorldGrid[t].pollution);
                    var scores = new Dictionary<XenotypeDef, float>();
                    foreach (var e in current)
                    {
                        scores[e.Key] = ScoreXenotype(faction, e.Key, avgTemp, avgPollution);
                    }

                    // Бонус аборигена: один стартовый вид получает +1, несколько - по +0.5 каждому
                    if (state.nativeXenos.TryGetValue(faction.loadID, out string natives) && !string.IsNullOrEmpty(natives))
                    {
                        var nativeList = natives.Split(NativeSeparator).ToList();
                        float nativeBonus = nativeList.Count == 1 ? 1f : 0.5f;
                        foreach (var xeno in scores.Keys.ToList())
                            if (nativeList.Contains(xeno.defName)) scores[xeno] += nativeBonus;
                    }
                    
                    // Потери в боях: -0.5 за каждую погибшую пешку вида (без потолка; сдвиг доли ограничен настройкой)
                    if (losses.TryGetValue(faction.loadID, out var perXeno))
                    {
                        foreach (var xeno in scores.Keys.ToList())
                            if (perXeno.TryGetValue(xeno.defName, out int lost)) scores[xeno] -= lost * 0.5f;
                    }

                    // Фоновые потери (имитация стычек): 1% за каждую живую враждебную фракцию, потолок 30%
                    int enemyCount = Find.FactionManager.AllFactions.Count(o => o != faction && !o.defeated && o.Hidden != true && faction.HostileTo(o));
                    if (Rand.Value < Mathf.Clamp(enemyCount * 0.01f, 0f, 0.30f))
                    {
                        foreach (var e in current) scores[e.Key] -= 10f * e.Value;
                    }

                    foreach (var xeno in scores.Keys.ToList())
                    {
                        // Генетический дрейф: случайный шум -3..+3 на каждый вид каждый цикл
                        scores[xeno] += Rand.Range(-3f, 3f);
                        // Бонус гибриду, созданному модом
                        if (IsHybrid(xeno)) scores[xeno] += 1f;
                    }


                    // Демографический тренд: один случайный вид несколько циклов подряд получает +2
                    if (!factionTrend.TryGetValue(faction.loadID, out var trend) || trend.cyclesLeft <= 0)
                    {
                        trend = (current.RandomElement().Key.defName, Rand.RangeInclusive(4, 8));
                    }
                    if (trend.cyclesLeft > 0)
                    {
                        foreach (var xeno in scores.Keys.ToList())
                            if (xeno.defName == trend.xenoDefName) scores[xeno] += 2f;
                        trend.cyclesLeft--;
                    }
                    factionTrend[faction.loadID] = trend;

                    // Отклонение от среднего балла -> сдвиг доли, обрезанный настройкой
                    float mean = scores.Values.Average();
                    float maxShift = MoreFactionsMod.settings.evolutionMaxShift;
                    var next = new List<KeyValuePair<XenotypeDef, float>>();
                    foreach (var e in current)
                    {
                        float shift = Mathf.Clamp(scores[e.Key] - mean, -maxShift, maxShift) / 100f;
                        // Мигрант не вымирает в тот же цикл, когда пришёл
                        if (e.Key == migrantKind && shift < 0f) shift = Math.Max(shift, 0.04f - e.Value);
                        next.Add(new KeyValuePair<XenotypeDef, float>(e.Key, Math.Max(0f, e.Value + shift)));
                    }

                    var normalized = Normalize(next);
                    if (normalized == null) continue;

                    // Ничего не поменялось - фракцию не трогаем
                    bool changed = normalized.Count != original.Count;
                    for (int i = 0; !changed && i < normalized.Count; i++)
                        if (i >= original.Count || normalized[i].Key != original[i].Key || Math.Abs(normalized[i].Value - original[i].Value) > Epsilon) changed = true;
                    if (!changed) continue;

                    ApplyFactionSet(manager, faction, normalized);
                    if (MoreFactionsMod.settings.showDebugLogs)
                        Log.Message($"[MF] Эволюция: {faction.Name} -> {string.Join(", ", normalized.Select(n => $"{n.Key.label} {n.Value:P0}"))}");
                }
                catch (Exception e)
                {
                    Log.WarningOnce($"[MF] Evolution cycle failed for faction '{faction?.Name}': {e.Message}", 0x4D463146);
                }
            }

            losses.Clear();
            countedDeaths.Clear();
        }

        /// <summary>Виды, присутствующие у других живых фракций мира, кроме уже имеющихся во фракции.</summary>
        private static List<XenotypeDef> WorldXenotypePool(Faction faction, List<KeyValuePair<XenotypeDef, float>> own)
        {
            var ownSet = new HashSet<XenotypeDef>(own.Select(o => o.Key));
            var pool = new HashSet<XenotypeDef>();
            foreach (var other in Find.FactionManager.AllFactions)
            {
                if (other == faction || other.IsPlayer || other.defeated || other.Hidden || other.def?.xenotypeSet == null) continue;
                foreach (var s in ReadShares(other.def.xenotypeSet))
                    if (s.Value > 0f && s.Key != null && !ownSet.Contains(s.Key)) pool.Add(s.Key);
            }
            return pool.ToList();
        }

        /// <summary>Приводит доли к сумме 1 и вырезает виды, упавшие ниже 1% (последний вид не трогает).</summary>
        private static List<KeyValuePair<XenotypeDef, float>> Normalize(List<KeyValuePair<XenotypeDef, float>> shares)
        {
            if (shares == null) return null;
            // Мусор (null-вид, NaN, бесконечность, отрицательные доли) не участвует
            var clean = shares.Where(s => s.Key != null && MF_XenoSnapshot.IsFinite(s.Value) && s.Value > 0f).ToList();
            if (clean.Count == 0) return null;
            var alive = clean.Where(s => s.Value >= ExtinctBelow).ToList();
            if (alive.Count == 0) alive.Add(clean.OrderByDescending(s => s.Value).First());
            if (alive.Count == 1) return new List<KeyValuePair<XenotypeDef, float>> { new KeyValuePair<XenotypeDef, float>(alive[0].Key, 1f) };
            float sum = alive.Sum(s => s.Value);
            if (!MF_XenoSnapshot.IsFinite(sum) || sum <= 0f) return null;
            return alive.Select(s => new KeyValuePair<XenotypeDef, float>(s.Key, s.Value / sum)).ToList();
        }

        private static MF_EvolutionState GetState(MoreFactionsManager manager)
        {
            if (manager.evolutionState == null) manager.evolutionState = new MF_EvolutionState();
            return manager.evolutionState;
        }

        private static void ApplyFactionSet(MoreFactionsManager manager, Faction faction, List<KeyValuePair<XenotypeDef, float>> shares)
        {
            var snap = WriteShares(faction, shares);
            GetState(manager).sets[faction.loadID] = snap;

            // Фракции мода восстанавливаются из mutatedXenos - держим в согласовании
            if (IsMoreFactionsDef(faction.def))
                manager.mutatedXenos[faction.loadID] = MF_XenoSaveData.FromSet(faction.def.xenotypeSet);

            ClearDefCache(faction.def);
        }

        // ============================================ ЗАГРУЗКА МИРА ============================================

        /// <summary>
        /// Оба вызываются из MoreFactionsManager.FinalizeInit: RollbackVanillaDefs (в начале) откатывает
        /// сторонние дефы к исходному состоянию и чистит кэши сессии, ApplyEvolvedSets (после восстановления
        /// mutatedXenos) накатывает сохраненную эволюцию этого мира.
        /// </summary>
        public static void RollbackVanillaDefs(MoreFactionsManager manager)
        {
            if (MF_XenotypeUtility.XenotypeChancesField == null) return;

            // Статические кэши привязаны к loadID, которые повторяются в других сейвах - чистим на каждой загрузке
            factionTrend.Clear();
            losses.Clear();
            countedDeaths.Clear();

            // Откат делается всегда: без него проценты из предыдущего сейва протекут в новую партию
            // того же запуска игры (дефы живут в памяти, пока игра не перезапущена)
            foreach (var def in DefDatabase<FactionDef>.AllDefs)
            {
                if (IsMoreFactionsDef(def)) continue;
                // null в снимке = у дефа изначально не было xenotypeSet
                if (originalSets.TryGetValue(def.defName, out var original)) def.xenotypeSet = original?.ToSet();
            }
        }

        public static void ApplyEvolvedSets(MoreFactionsManager manager)
        {
            var state = manager.evolutionState;
            if (state == null || MF_XenotypeUtility.XenotypeChancesField == null) return;

            foreach (var faction in Find.FactionManager.AllFactions.ToList())
            {
                if (!IsValidFaction(faction)) continue;
                if (!state.sets.TryGetValue(faction.loadID, out var snap) || snap == null) continue;
                // Сторонние фракции эволюционируют только с включенной галочкой
                if (!IsMoreFactionsDef(faction.def) && !MoreFactionsMod.settings.evolutionVanillaFactions) continue;

                faction.def.xenotypeSet = snap.ToSet();
                if (IsMoreFactionsDef(faction.def))
                    manager.mutatedXenos[faction.loadID] = MF_XenoSaveData.FromSet(faction.def.xenotypeSet);
                ClearDefCache(faction.def);
            }
        }

        // ============================================ МИРОВОЙ ГЕНОФОНД ============================================

        /// <summary>
        /// Новый случайный спавн может взять за основу успешный гибрид (доминант >50% в какой-то фракции
        /// того же техуровня) вместо ванильного вида. Поверх него штатно создается гибрид следующего поколения.
        /// </summary>
        public static bool TryApplyGenePool(Faction newFaction, MoreFactionsManager manager)
        {
            if (!Ready || MoreFactionsMod.settings.evolutionGenePoolChance <= 0f || newFaction?.def == null) return false;

            var candidates = new List<List<KeyValuePair<XenotypeDef, float>>>();
            foreach (var faction in Find.FactionManager.AllFactions)
            {
                if (faction == newFaction || faction.IsPlayer || faction.defeated || faction.Hidden || faction.def == null) continue;
                if (faction.def.techLevel != newFaction.def.techLevel) continue;
                var shares = ReadShares(faction.def.xenotypeSet);
                if (shares.Count == 0) continue;
                var dominant = shares.OrderByDescending(s => s.Value).First();
                if (dominant.Value <= 0.5f || !IsHybrid(dominant.Key)) continue;
                candidates.Add(shares);
            }
            if (candidates.Count == 0) return false;
            if (Rand.Value >= MoreFactionsMod.settings.evolutionGenePoolChance / 100f) return false;

            // Берём состав донора, обрезая до лимита видов (остаются крупнейшие)
            var inherited = candidates.RandomElement().OrderByDescending(s => s.Value)
                .Take(Math.Max(1, MoreFactionsMod.settings.maxXenotypesPerFaction)).ToList();
            float sum = inherited.Sum(s => s.Value);
            inherited = inherited.Select(s => new KeyValuePair<XenotypeDef, float>(s.Key, s.Value / sum)).ToList();

            WriteShares(newFaction, inherited);
            // Без записи в mutatedXenos после загрузки вернётся состав архетипа
            manager.mutatedXenos[newFaction.loadID] = MF_XenoSaveData.FromSet(newFaction.def.xenotypeSet);

            if (MoreFactionsMod.settings.showDebugLogs)
                Log.Message($"[MF] Новая фракция {newFaction.Name} унаследовала гибрид {inherited[0].Key.label} из мирового генофонда.");
            return true;
        }

        public static bool IsHybrid(XenotypeDef xeno)
        {
            return xeno != null && xeno.defName.StartsWith("MF_Evolution_") && xeno.genes != null && xeno.genes.Count > 0;
        }

        /// <summary>Используется ли гибрид еще какой-то фракцией, кроме excludeFactionID (защита от Culling).</summary>
        public static bool IsHybridInUse(string defName, int excludeFactionID)
        {
            foreach (var faction in Find.FactionManager.AllFactions)
            {
                if (faction.loadID == excludeFactionID || faction.def?.xenotypeSet == null) continue;
                if (ReadShares(faction.def.xenotypeSet).Any(s => s.Key.defName == defName)) return true;
            }
            return false;
        }

        // ============================================ ПРИСПОСОБЛЕННОСТЬ ============================================

        /// <summary>Очки вида: штраф за климат снаружи комфортного диапазона (до -1) и бонус лидера (+0.5).</summary>
        private static float ScoreXenotype(Faction faction, XenotypeDef xeno, float avgTemp, float avgPollution)
        {
            var genes = xeno?.genes ?? new List<GeneDef>();
            float score = 0f;

            float comfyMin = StatOff(genes, StatDefOf.ComfyTemperatureMin) + 16f;
            float comfyMax = StatOff(genes, StatDefOf.ComfyTemperatureMax) + 26f;
            float temp = avgTemp;
            if (temp < comfyMin || temp > comfyMax)
            {
                float dist = temp < comfyMin ? comfyMin - temp : temp - comfyMax;
                score -= Mathf.Clamp01(dist / 30f); // снаружи диапазона: до -1, внутри - 0
            }

            // Загрязнение: иммунитет дает 0, без защиты на загрязнённой земле до -1
            float pollution = avgPollution;
            if (pollution > 0.05f)
            {
                float toxRes = Mathf.Clamp01(StatOff(genes, StatDefOf.ToxicEnvironmentResistance));
                score += (toxRes - 1f) * pollution;
            }

            if (faction.leader?.genes?.Xenotype == xeno) score += 0.5f;

            return score;
        }

        private static float StatOff(List<GeneDef> genes, StatDef stat)
        {
            float sum = 0f;
            foreach (var g in genes)
            {
                if (g?.statOffsets == null) continue;
                foreach (var m in g.statOffsets) if (m.stat == stat) sum += m.value;
            }
            return sum;
        }

        /// <summary>Тайлы поселений фракции (для климата и загрязнения).</summary>
        private static List<PlanetTile> SettlementTiles(Faction faction)
        {
            return Find.WorldObjects?.Settlements?.Where(s => s.Faction == faction).Select(s => s.Tile).ToList() ?? new List<PlanetTile>();
        }

    }
}
