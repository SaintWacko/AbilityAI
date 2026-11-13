using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace AbilityAI
{
    /// <summary>Search and Destroy (MemeGoddess.SearchAndDestroy), by reflection: no reference to its assembly, nothing
    /// patched. Its toggle hands a drafted pawn to vanilla's fight AI, which walks it toward enemies and into melee on
    /// jobs that expire every 30 ticks. Two things change for such a pawn:
    ///
    /// - With SearchAndDestroyCasts on, a cast may break into those jobs (CanActNowPlayer). Without it the drafted rules
    ///   hold: never while moving, never during a melee attack the player didn't order, so a melee pawn never cast.
    /// - A Full walk into range never walks back (StartApproach, CheckHome). Search and Destroy's DetermineNextJob
    ///   postfix runs only the last queued job and clears the rest, so the walk back queued ahead of the resumed attack
    ///   was dropped, CheckHome sent it off again from the constant tree, and the pawn left the fight it had been sent
    ///   into to stand on a spot Search and Destroy doesn't use.
    ///
    /// Vanilla's fight AI already leaves ruled abilities alone (the AICanTargetNow stand-down), so there is no double
    /// cast to prevent.
    ///
    /// The toggle is read from its storage dictionary (Base.Instance.ExtendedDataStorage._store) rather than through
    /// GetExtendedDataFor, which adds a saved entry for every pawn it is asked about. One dictionary lookup, asked only
    /// for drafted player pawns. Search and Destroy turns the toggle off when a pawn is undrafted.</summary>
    [StaticConstructorOnStartup]
    internal static class AbilityAISearchAndDestroy
    {
        private static readonly Func<int, bool> enabledFor;

        /// <summary>Search and Destroy is loaded and its toggle was found: the setting is shown.</summary>
        internal static bool Loaded => enabledFor != null;

        static AbilityAISearchAndDestroy()
        {
            Type baseType = GenTypes.GetTypeInAnyAssembly("SearchAndDestroy.Base", "SearchAndDestroy");
            if (baseType == null) return;
            PropertyInfo instance = AccessTools.Property(baseType, "Instance");
            PropertyInfo storage = AccessTools.Property(baseType, "ExtendedDataStorage");
            FieldInfo store = storage == null ? null : AccessTools.Field(storage.PropertyType, "_store");
            Type storeType = store?.FieldType;
            Type dataType = storeType != null && storeType.IsGenericType && storeType.GetGenericTypeDefinition() == typeof(Dictionary<,>)
                && storeType.GetGenericArguments()[0] == typeof(int) ? storeType.GetGenericArguments()[1] : null;
            FieldInfo enabled = dataType == null ? null : AccessTools.Field(dataType, "SD_enabled");
            if (instance?.GetGetMethod(true)?.IsStatic != true || enabled == null || enabled.FieldType != typeof(bool))
            {
                Log.Warning("[Ability AI] Search and Destroy is loaded but its toggle wasn't found; its pawns autocast as other drafted pawns do.");
                return;
            }
            try
            {
                var id = Expression.Parameter(typeof(int), "id");
                var inst = Expression.Variable(baseType, "inst");
                var data = Expression.Variable(storage.PropertyType, "data");
                var entry = Expression.Variable(dataType, "entry");
                var dict = Expression.Field(data, store);
                var body = Expression.Block(typeof(bool), new[] { inst, data, entry },
                    Expression.Assign(inst, Expression.Property(null, instance)),
                    Expression.Condition(Expression.Equal(inst, Expression.Constant(null, baseType)), Expression.Constant(false),
                        Expression.Block(typeof(bool),
                            Expression.Assign(data, Expression.Property(inst, storage)),
                            Expression.Condition(
                                Expression.OrElse(Expression.Equal(data, Expression.Constant(null, storage.PropertyType)),
                                    Expression.Equal(dict, Expression.Constant(null, storeType))),
                                Expression.Constant(false),
                                Expression.AndAlso(Expression.AndAlso(Expression.Call(dict, storeType.GetMethod("TryGetValue"), id, entry),
                                    Expression.NotEqual(entry, Expression.Constant(null, dataType))),
                                    Expression.Field(entry, enabled))))));
                enabledFor = Expression.Lambda<Func<int, bool>>(body, id).Compile();
            }
            catch (Exception e)
            {
                Log.Warning($"[Ability AI] Reading Search and Destroy's toggle failed; its pawns autocast as other drafted pawns do: {e}");
            }
        }

        /// <summary>The pawn is drafted with Search and Destroy on.</summary>
        internal static bool On(Pawn pawn) =>
            enabledFor != null && pawn != null && pawn.Drafted && enabledFor(pawn.thingIDNumber);

        /// <summary>A cast may break into what Search and Destroy has this pawn doing: its walks toward enemies and its
        /// attacks, never an order the player gave.</summary>
        internal static bool MayBreakIn(Pawn pawn, Job cur) =>
            AbilityAISettings.SearchAndDestroyCasts && cur != null && !cur.playerForced
            && (cur.def == JobDefOf.Goto || cur.def == JobDefOf.AttackMelee || cur.def == JobDefOf.AttackStatic) && On(pawn);
    }
}
