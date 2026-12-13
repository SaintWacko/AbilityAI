using System;
using System.Collections.Generic;
using System.Reflection;
using RimWorld;
using Verse;

namespace AbilityAI
{
    /// <summary>
    /// The "abilities" trainable (Defs/AbilityAI_Training.xml, setting AnimalTraining): a tame animal gets the
    /// autocast menu for its abilities only once it has learned it. Until then the ability stays the game's (or VEF's):
    /// nothing stands vanilla's fight AI down, so the animal fires at what it is already fighting, as without this mod.
    ///
    /// The trainable has no default tag; startup adds its tag to the trainableTags of every animal race that is handed
    /// a ruled ability and is smart enough for Guard, which is what makes the checkbox show for those races alone and
    /// gives it a column in the Animals tab. Races that can learn nothing (Alpha Animals' goos, spores and cacti) are left
    /// ungated, since they could never earn it. Abilities are found on the race's comp properties (VEF's
    /// CompProperties_InitialAbility and any other comp naming an ability def in a field) and on its pawn kinds'
    /// abilities lists. An ability that carries its own trick (Odyssey's roars, CompProperties_AbilityRequiresTrainable)
    /// is never gated here and does not by itself tag its race: the game's own training already covers it.
    /// </summary>
    public static class AbilityAIAnimalTraining
    {
        public const string DefName = "AAI_Abilities";

        private static TrainableDef trainable;
        private static readonly HashSet<ThingDef> races = new HashSet<ThingDef>();
        private static readonly Dictionary<Def, bool> ownTrick = new Dictionary<Def, bool>();
        private static readonly Dictionary<Type, List<FieldInfo>> defFields = new Dictionary<Type, List<FieldInfo>>();

        /// <summary>Some race is gated: the setting is shown.</summary>
        internal static bool Any => races.Count > 0;

        /// <summary>The trainable, for a host (Bastle Framework) that would rather not add training of its own.</summary>
        public static TrainableDef Trainable => trainable;

        internal static void Init()
        {
            trainable = DefDatabase<TrainableDef>.GetNamedSilentFail(DefName);
            if (trainable == null) return;
            var found = new HashSet<ThingDef>();
            var things = DefDatabase<ThingDef>.AllDefsListForReading;
            for (int i = 0; i < things.Count; i++)
            {
                ThingDef race = things[i];
                if (race.race == null || !race.race.Animal || race.comps == null) continue;
                for (int c = 0; c < race.comps.Count; c++)
                    if (NamesGatedAbility(race.comps[c])) { found.Add(race); break; }
            }
            var kinds = DefDatabase<PawnKindDef>.AllDefsListForReading;
            for (int i = 0; i < kinds.Count; i++)
            {
                var k = kinds[i];
                if (k.race?.race == null || !k.race.race.Animal || k.abilities == null || found.Contains(k.race)) continue;
                for (int a = 0; a < k.abilities.Count; a++)
                    if (Gated(k.abilities[a])) { found.Add(k.race); break; }
            }
            int need = trainable.requiredTrainability?.intelligenceOrder ?? 0;
            foreach (ThingDef race in found)
                if (race.race.trainability != null && race.race.trainability.intelligenceOrder >= need) races.Add(race);
            defFields.Clear();
            Apply();
        }

        /// <summary>Puts the trainable's tag on the gated races while the setting is on, and takes it off when it is
        /// off, so the checkbox and the Animals tab column follow the setting.</summary>
        internal static void Apply()
        {
            bool on = AbilityAISettings.AnimalTraining;
            foreach (ThingDef race in races)
            {
                var tags = race.race.trainableTags;
                if (on)
                {
                    if (tags == null) race.race.trainableTags = tags = new List<string>();
                    if (!tags.Contains(DefName)) tags.Add(DefName);
                }
                else tags?.Remove(DefName);
            }
            AutocastMarker.ClearCache();
        }

        /// <summary>The player's animal hasn't learned the trainable this ability needs: no menu, no autocast, and
        /// the game's own AI keeps the ability. A handful of reads: it is asked on every evaluation.</summary>
        public static bool Blocks(Pawn pawn, Def def)
        {
            if (trainable == null || !AbilityAISettings.AnimalTraining || pawn == null || !races.Contains(pawn.def)) return false;
            if (OwnTrick(def)) return false;
            return pawn.training == null || !pawn.training.HasLearned(trainable);
        }

        private static bool Gated(Def def) => def != null && !(def is ThingDef) && HasRules(def) && !OwnTrick(def);

        private static bool HasRules(Def def)
        {
            var exts = def.modExtensions;
            if (exts == null) return false;
            for (int i = 0; i < exts.Count; i++)
                if (exts[i] is AbilityAIExtension) return true;
            return false;
        }

        private static bool OwnTrick(Def def)
        {
            if (ownTrick.TryGetValue(def, out bool own)) return own;
            own = false;
            if (def is AbilityDef ad && ad.comps != null)
                for (int i = 0; i < ad.comps.Count; i++)
                    if (ad.comps[i] is CompProperties_AbilityRequiresTrainable) { own = true; break; }
            ownTrick[def] = own;
            return own;
        }

        // Any field holding a def or a list of defs: VEF's initialAbility is a VEF AbilityDef, other mods' may be vanilla's
        private static bool NamesGatedAbility(CompProperties props)
        {
            foreach (FieldInfo f in DefFieldsOf(props.GetType()))
            {
                object v = f.GetValue(props);
                if (v is Def d) { if (Gated(d)) return true; }
                else if (v is System.Collections.IList list)
                    for (int i = 0; i < list.Count; i++)
                        if (list[i] is Def ld && Gated(ld)) return true;
            }
            return false;
        }

        private static List<FieldInfo> DefFieldsOf(Type t)
        {
            if (defFields.TryGetValue(t, out var fields)) return fields;
            fields = new List<FieldInfo>();
            foreach (FieldInfo f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                Type ft = f.FieldType;
                if (typeof(Def).IsAssignableFrom(ft)
                    || (ft.IsGenericType && ft.GetGenericTypeDefinition() == typeof(List<>) && typeof(Def).IsAssignableFrom(ft.GetGenericArguments()[0])))
                    fields.Add(f);
            }
            defFields[t] = fields;
            return fields;
        }
    }
}
