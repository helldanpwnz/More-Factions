using System;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace MoreFactions
{
    /// <summary>
    /// Данные о только что заспавненной фракции. Передаётся подписчикам MF_Events.OnFactionSpawned.
    /// Поля письма (Letter*) можно менять, чтобы кастомизировать уведомление, либо задать
    /// SuppressDefaultLetter = true, чтобы полностью его подавить.
    /// </summary>
    public class MF_SpawnContext
    {
        public Faction Faction;
        public Settlement Settlement;

        /// <summary>Новый гибридный ксенотип или null, если гибрид не создавался.</summary>
        public XenotypeDef NewHybridXenotype;

        /// <summary>true, если фракция появилась через раскол (независимость).</summary>
        public bool IsIndependence;
        public bool IsOnRuins;

        /// <summary>Родительская фракция (только для раскола).</summary>
        public Faction ParentFaction;

        /// <summary>"Hostile", "Neutral" или "Ally" (только для раскола).</summary>
        public string ParentRelationKey;

        /// <summary>"Advance", "Regress" или "".</summary>
        public string TechChange = "";

        public string LetterTitle;
        public string LetterDescription;
        public LetterDef LetterDef = LetterDefOf.NeutralEvent;

        /// <summary>true — стандартное письмо о появлении фракции не отправляется.</summary>
        public bool SuppressDefaultLetter = false;
    }

    /// <summary>
    /// Публичные события для аддонов. Не имеет зависимостей; без подписчиков поведение мода не меняется.
    /// </summary>
    public static class MF_Events
    {
        /// <summary>Вызывается после полного спавна фракции, перед отправкой письма.</summary>
        public static event Action<MF_SpawnContext> OnFactionSpawned;

        public static void RaiseFactionSpawned(MF_SpawnContext ctx) => OnFactionSpawned?.Invoke(ctx);
    }
}
