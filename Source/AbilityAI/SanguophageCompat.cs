using System;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace AbilityAI
{
    /// <summary>
    /// Vanilla Races Expanded - Sanguophage (vanillaracesexpanded.sanguophage), by reflection: no reference to its
    /// assembly. Its rules are in Patches/AbilityAI_VRESanguophage.xml; this class tells the workers what XML can't:
    ///
    /// - Its three feeding bites are comps of its own, not vanilla's bloodfeeder bite: the Bloodfeed worker learns
    ///   which each feeds on and its hemogen gain and blood loss (Animalfeed's loss depends on the animal's size, which
    ///   the worker works out itself).
    /// - CompAbilityEffect_HeartCrush kills only a pawn of body size 2 or less; a bigger one is left with its heart at
    ///   5 hit points, not worth the cooldown.
    /// - CompProperties_AbilitySingleUse takes the ability away when it is cast (the deathrest extender's gifts).
    /// </summary>
    internal static class SanguophageCompat
    {
        private const string Ns = "VanillaRacesExpandedSanguophage.";
        private const float HeartCrushMaxSize = 2f;

        internal static void Register()
        {
            if (!ModsConfig.IsActive("vanillaracesexpanded.sanguophage")) return;
            Bite("CompProperties_AbilityAnimalfeederBite", AbilityAIWorker_Bloodfeed.BiteKind.Animal, false);
            Bite("CompProperties_AbilityCorpsefeederBite", AbilityAIWorker_Bloodfeed.BiteKind.Corpse, false);
            Bite("CompProperties_AbilitySanguofeederBite", AbilityAIWorker_Bloodfeed.BiteKind.Sanguophage, true);
            Type heartCrush = AccessTools.TypeByName(Ns + "CompAbilityEffect_HeartCrush");
            if (heartCrush != null)
                AbilityAIInfo.RegisterCompRules(heartCrush, null, (comp, t) => t.Pawn is Pawn p && p.BodySize <= HeartCrushMaxSize);
            else
                Log.Warning("[Ability AI] VRE Sanguophage is loaded but its heart crush has changed shape; it may be cast at pawns too big to kill.");
            Type singleUse = AccessTools.TypeByName(Ns + "CompProperties_AbilitySingleUse");
            if (singleUse != null) AbilityAIInfo.RegisterSingleUse(singleUse);
        }

        private static void Bite(string typeName, AbilityAIWorker_Bloodfeed.BiteKind kind, bool bloodLoss)
        {
            Type type = AccessTools.TypeByName(Ns + typeName);
            FieldInfo gain = type == null ? null : AccessTools.Field(type, "hemogenGain");
            FieldInfo loss = type == null || !bloodLoss ? null : AccessTools.Field(type, "targetBloodLoss");
            if (gain == null || gain.FieldType != typeof(float) || (bloodLoss && (loss == null || loss.FieldType != typeof(float))))
            {
                Log.Warning($"[Ability AI] VRE Sanguophage is loaded but {typeName} has changed shape; its feeding isn't autocast.");
                return;
            }
            AbilityAIWorker_Bloodfeed.RegisterBite(type, kind, props => (float)gain.GetValue(props),
                loss == null ? (Func<AbilityCompProperties, float>)null : props => (float)loss.GetValue(props));
        }
    }
}
