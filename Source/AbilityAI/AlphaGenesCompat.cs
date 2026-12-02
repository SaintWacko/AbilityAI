using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace AbilityAI
{
    /// <summary>
    /// Alpha Genes (sarg.alphagenes), by reflection: no reference to its assembly. Its rules are in
    /// Patches/AbilityAI_AlphaGenes.xml; this class adds what XML can't say. Several of its effect comps check their
    /// conditions only in Apply, after the warmup, then post a message and keep the cooldown spent, and neither their
    /// GizmoDisabled nor AICanTargetNow says so. Each check below is the comp's own Apply refusal, asked up front
    /// (AbilityAIInfo.RegisterCompRules):
    ///
    /// - CompAbilityEffect_Summon summons the pawn kind of the caster's first active "AlphaGenes_Animal" gene with a
    ///   SummoningGeneDefExtension, and does nothing without one; a mech summon also needs a mechanitor with free
    ///   bandwidth for that mech.
    /// - CompMechConversion hands the mech over only if the caster has free bandwidth for it.
    /// - CompTailGrapple stuns only up to its maxBodySize (2.5).
    /// - CompAbsorbFleshbeast takes only fleshbeasts up to body size 4.5.
    /// - CompInsanityBlast never works on a mech, and rolls against psychic sensitivity, so a deaf target never breaks.
    /// - The teratogenic comps spend the caster's carcinomas and do nothing without one.
    /// - CompDevourBrain needs a brain and skills to read; CompGeneSyphon refuses VRE Android's androids (a
    ///   "VREA_Power" gene) and takes a random gene from the target's whole list (its own filter compares Gene
    ///   objects, so excludes nothing). A target needs a useful gene: one whose def the caster lacks that costs
    ///   metabolism or is archite (vanilla's measure of a gene worth having; cosmetic genes cost nothing, drawbacks
    ///   give metabolism back). Targets rank by the odds of drawing one, which is all the AI can choose: the draw
    ///   itself is still Alpha Genes'. CompDevourBrain throws on a victim whose best skill is a modded one.
    ///   Both kill the target, and their rules carry the InstantKill gate.
    /// - CompDevourBrain's buff (one of twelve AG_Devoured hediffs, two days) replaces any other: not cast while one is
    ///   up, or a 1000-tick cooldown would eat every downed enemy in turn for nothing.
    /// </summary>
    internal static class AlphaGenesCompat
    {
        private const float FleshbeastMaxSize = 4.5f;

        private static FieldInfo summonKindField, mechSummonField, grappleSizeField;
        private static readonly Dictionary<GeneDef, PawnKindDef> summonKinds = new Dictionary<GeneDef, PawnKindDef>();
        private static readonly Dictionary<PawnKindDef, float> bandwidthCosts = new Dictionary<PawnKindDef, float>();
        private static readonly Dictionary<AbilityCompProperties, bool> mechSummon = new Dictionary<AbilityCompProperties, bool>();
        private static readonly Dictionary<AbilityCompProperties, float> grappleSize = new Dictionary<AbilityCompProperties, float>();

        internal static void Register()
        {
            if (!ModsConfig.IsActive("sarg.alphagenes")) return;
            Type extType = AccessTools.TypeByName("AlphaGenes.SummoningGeneDefExtension");
            summonKindField = extType == null ? null : AccessTools.Field(extType, "pawn");
            mechSummonField = TypedField("AlphaGenes.CompProperties_AbilitySummon", "isMechanoid", typeof(bool));
            if (summonKindField != null && typeof(PawnKindDef).IsAssignableFrom(summonKindField.FieldType) && mechSummonField != null)
                Rules("AlphaGenes.CompAbilityEffect_Summon", SummonReady, null);
            else
                Log.Warning("[Ability AI] Alpha Genes is loaded but its summons have changed shape; they may be cast with nothing to summon.");
            // A missing field would read as 0 and refuse every target in silence
            grappleSizeField = TypedField("AlphaGenes.CompProperties_TailGrapple", "maxBodySize", typeof(float));
            if (grappleSizeField != null)
                Rules("AlphaGenes.CompTailGrapple", null, (comp, t) => t.Pawn is Pawn p && p.BodySize <= GrappleSize(comp.props));
            else
                Log.Warning("[Ability AI] Alpha Genes is loaded but its grapple has changed shape; grapples may be cast at pawns too big to hold.");
            Rules("AlphaGenes.CompMechConversion", null, (comp, t) => t.Pawn is Pawn mech && FreeBandwidth(comp.parent.pawn) >= mech.GetStatValue(StatDefOf.BandwidthCost));
            Rules("AlphaGenes.CompAbsorbFleshbeast", null, (comp, t) => t.Pawn is Pawn p && FleshbeastUtility.IsFleshBeast(p.kindDef)
                && p.RaceProps.baseBodySize <= FleshbeastMaxSize);
            Rules("AlphaGenes.CompInsanityBlast", null, (comp, t) => t.Pawn is Pawn p && !p.RaceProps.IsMechanoid
                && p.GetStatValue(StatDefOf.PsychicSensitivity) > 0f);
            Func<AbilityComp, bool> hasCarcinoma = comp => comp.parent.pawn.health.hediffSet.HasHediff(HediffDefOf.Carcinoma);
            Rules("AlphaGenes.CompTeratogenicHealing", hasCarcinoma, null);
            Rules("AlphaGenes.CompTeratogenicHediff", hasCarcinoma, null);
            Rules("AlphaGenes.CompTeratogenicTransfer", hasCarcinoma, null);
            foreach (var def in DefDatabase<HediffDef>.AllDefsListForReading)
                if (def.defName.StartsWith("AG_Devoured")) devouredBuffs.Add(def);
            Rules("AlphaGenes.CompDevourBrain", comp => !HasAny(comp.parent.pawn, devouredBuffs),
                (comp, t) => t.Pawn is Pawn p && p.health.hediffSet.GetBrain() != null && TopSkillHasBuff(p));
            Rules("AlphaGenes.CompGeneSyphon", null, (comp, t) => t.Pawn is Pawn p && SyphonOdds(comp.parent.pawn, p) > 0f,
                (comp, t) => t.Pawn is Pawn p ? SyphonOdds(comp.parent.pawn, p) : 0f);
        }

        private static readonly List<HediffDef> devouredBuffs = new List<HediffDef>();

        private static HashSet<SkillDef> buffedSkills;

        // The comp's buffs are keyed by the twelve vanilla skills only: a modded skill as the victim's best throws a
        // KeyNotFoundException in its Apply. MaxBy keeps the first of equal levels, as here.
        private static bool TopSkillHasBuff(Pawn p)
        {
            var skills = p.skills?.skills;
            if (skills == null || skills.Count == 0) return false;
            if (buffedSkills == null)
                buffedSkills = new HashSet<SkillDef> { SkillDefOf.Shooting, SkillDefOf.Melee, SkillDefOf.Construction, SkillDefOf.Mining,
                    SkillDefOf.Cooking, SkillDefOf.Plants, SkillDefOf.Animals, SkillDefOf.Crafting, SkillDefOf.Artistic,
                    SkillDefOf.Medicine, SkillDefOf.Social, SkillDefOf.Intellectual };
            SkillRecord top = skills[0];
            for (int i = 1; i < skills.Count; i++)
                if (skills[i].levelInt > top.levelInt) top = skills[i];
            return buffedSkills.Contains(top.def);
        }

        private static bool HasAny(Pawn pawn, List<HediffDef> defs)
        {
            var set = pawn.health.hediffSet;
            for (int i = 0; i < defs.Count; i++)
                if (set.HasHediff(defs[i])) return true;
            return false;
        }

        // The share of the target's genes (the whole list, as the comp draws from) that would be useful to the caster;
        // 0 for a VRE android, which the comp refuses
        private static float SyphonOdds(Pawn caster, Pawn target)
        {
            var genes = target.genes?.GenesListForReading;
            if (genes == null || genes.Count == 0 || caster.genes == null) return 0f;
            int useful = 0;
            for (int i = 0; i < genes.Count; i++)
            {
                GeneDef def = genes[i].def;
                if (def.defName == "VREA_Power") return 0f;
                if ((def.biostatMet < 0 || def.biostatArc > 0) && caster.genes.GetGene(def) == null) useful++;
            }
            return (float)useful / genes.Count;
        }

        private static void Rules(string typeName, Func<AbilityComp, bool> canCast, Func<AbilityComp, LocalTargetInfo, bool> allowsTarget,
            Func<AbilityComp, LocalTargetInfo, float> preference = null)
        {
            Type type = AccessTools.TypeByName(typeName);
            if (type == null)
            {
                Log.Warning($"[Ability AI] Alpha Genes is loaded but {typeName} wasn't found; its abilities may waste a cast.");
                return;
            }
            AbilityAIInfo.RegisterCompRules(type, canCast, allowsTarget, preference);
        }

        private static FieldInfo TypedField(string typeName, string field, Type fieldType)
        {
            Type type = AccessTools.TypeByName(typeName);
            FieldInfo info = type == null ? null : AccessTools.Field(type, field);
            return info != null && info.FieldType == fieldType ? info : null;
        }

        private static bool SummonReady(AbilityComp comp)
        {
            Pawn pawn = comp.parent.pawn;
            PawnKindDef kind = SummonedKind(pawn);
            if (kind == null) return false;
            if (!mechSummon.TryGetValue(comp.props, out bool mech))
            {
                mech = (bool)mechSummonField.GetValue(comp.props);
                mechSummon[comp.props] = mech;
            }
            if (!mech) return true;
            if (!bandwidthCosts.TryGetValue(kind, out float cost))
            {
                cost = kind.race.GetStatValueAbstract(StatDefOf.BandwidthCost);
                bandwidthCosts[kind] = cost;
            }
            return FreeBandwidth(pawn) >= cost;
        }

        // As the comp's Apply: the first active gene whose defName holds "AlphaGenes_Animal" and has the extension
        private static PawnKindDef SummonedKind(Pawn pawn)
        {
            var genes = pawn.genes?.GenesListForReading;
            if (genes == null) return null;
            for (int i = 0; i < genes.Count; i++)
            {
                GeneDef def = genes[i].def;
                if (!summonKinds.TryGetValue(def, out PawnKindDef kind))
                {
                    kind = null;
                    if (def.defName.Contains("AlphaGenes_Animal") && def.modExtensions != null)
                        for (int j = 0; j < def.modExtensions.Count; j++)
                            if (summonKindField.DeclaringType.IsInstanceOfType(def.modExtensions[j]))
                            {
                                kind = (PawnKindDef)summonKindField.GetValue(def.modExtensions[j]);
                                break;
                            }
                    summonKinds[def] = kind;
                }
                if (kind != null && genes[i].Active) return kind;
            }
            return null;
        }

        private static int FreeBandwidth(Pawn pawn)
        {
            var mechanitor = pawn.mechanitor;
            return mechanitor == null ? -1 : mechanitor.TotalBandwidth - mechanitor.UsedBandwidth;
        }

        private static float GrappleSize(AbilityCompProperties props)
        {
            if (!grappleSize.TryGetValue(props, out float size))
            {
                size = (float)grappleSizeField.GetValue(props);
                grappleSize[props] = size;
            }
            return size;
        }
    }
}
