using System;
using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;

namespace AbilityAI
{
    /// <summary>
    /// What the workers need to know about an effect comp they can't read from vanilla's own comp types: the area it
    /// covers, the hediff it gives and whether it stuns.
    ///
    /// A mod that hard-depends on Ability AI can implement IAbilityAIInfo on its comp properties. A soft-dependent
    /// host can't: an Entad class implementing an interface from this assembly would make RimWorld throw out the
    /// whole Entad DLL (ReflectionTypeLoadException) whenever this mod is missing. So the host's compat assembly,
    /// which only loads when this mod is active, registers readers here instead:
    ///
    ///   AbilityAIInfo.Register&lt;CompProperties_AbilityEntadPulse&gt;(p =&gt; p.radius, p =&gt; p.hediff, p =&gt; p.stunSeconds &gt; 0f);
    ///
    /// Register from a Mod constructor or a [StaticConstructorOnStartup] class: before play, at any rate. The answer
    /// for each comp properties object is worked out once and cached (they are per def, so the cache is bounded);
    /// registering clears it, and the workers' per-AbilityDef effects cache with it.
    /// </summary>
    public static class AbilityAIInfo
    {
        private class Reader : IAbilityAIInfo, IAbilityAICasterInfo
        {
            public float AIRadius { get; set; }
            public HediffDef AIHediff { get; set; }
            public bool AIStuns { get; set; }
            public bool AIHediffOnCaster { get; set; }
        }

        private static readonly Dictionary<Type, Func<AbilityCompProperties, Reader>> readers = new Dictionary<Type, Func<AbilityCompProperties, Reader>>();
        // Null values cached too: most comps have no reader, and they are asked about every evaluation
        private static readonly Dictionary<AbilityCompProperties, IAbilityAIInfo> cache = new Dictionary<AbilityCompProperties, IAbilityAIInfo>();

        /// <summary>Tell the workers how to read a comp properties type of yours (and its subclasses, unless a
        /// subclass registers its own). Hediff and stun may be left out.</summary>
        public static void Register<T>(Func<T, float> radius, Func<T, HediffDef> hediff = null, Func<T, bool> stuns = null)
            where T : AbilityCompProperties =>
            Register(radius, hediff, stuns, null);

        /// <summary>As Register, and hediffOnCaster says whether the hediff also lands on the caster (a pulse that
        /// affects its caster too): a self-cast area rule then waits while the caster has it, as a running aura.
        /// Left null, the hediff is the targets' only. An overload rather than a fourth optional parameter, so an
        /// assembly built against the three-parameter Register still binds.</summary>
        public static void Register<T>(Func<T, float> radius, Func<T, HediffDef> hediff, Func<T, bool> stuns, Func<T, bool> hediffOnCaster)
            where T : AbilityCompProperties
        {
            if (radius == null) throw new ArgumentNullException(nameof(radius));
            readers[typeof(T)] = props =>
            {
                var t = (T)props;
                return new Reader
                {
                    AIRadius = radius(t),
                    AIHediff = hediff?.Invoke(t),
                    AIStuns = stuns != null && stuns(t),
                    AIHediffOnCaster = hediffOnCaster != null && hediffOnCaster(t),
                };
            };
            cache.Clear();
            AbilityAIUtility.ClearEffectsCache();
        }

        private static readonly Dictionary<Type, Func<AbilityCompProperties, (float length, float width)>> coneReaders =
            new Dictionary<Type, Func<AbilityCompProperties, (float, float)>>();

        /// <summary>Tell the cone worker (AbilityAIWorker_ConeHostile) the shape of a comp properties type of yours:
        /// how far the cone reaches from the caster and how wide it is at its far end (0 or 1 for a line). A length of
        /// 0 or less means "not known here": the worker then uses the ability's own range.</summary>
        public static void RegisterCone<T>(Func<T, float> length, Func<T, float> widthAtEnd) where T : AbilityCompProperties
        {
            if (length == null) throw new ArgumentNullException(nameof(length));
            if (widthAtEnd == null) throw new ArgumentNullException(nameof(widthAtEnd));
            coneReaders[typeof(T)] = props => (length((T)props), widthAtEnd((T)props));
            AbilityAIUtility.ClearEffectsCache();
        }

        // Asked once per AbilityDef: the workers' effects cache keeps the answer
        internal static bool TryGetCone(AbilityCompProperties props, out float length, out float width)
        {
            length = width = 0f;
            if (coneReaders.Count == 0 || props == null) return false;
            for (Type t = props.GetType(); t != null && t != typeof(AbilityCompProperties); t = t.BaseType)
            {
                if (!coneReaders.TryGetValue(t, out var read)) continue;
                try { (length, width) = read(props); }
                catch (Exception e)
                {
                    Log.ErrorOnce($"[Ability AI] cone reader for {t.Name} threw: {e}", t.GetHashCode() ^ 0x5A4);
                    return false;
                }
                return true;
            }
            return false;
        }

        private class CompRules
        {
            public Func<AbilityComp, bool> canCast;
            public Func<AbilityComp, LocalTargetInfo, bool> allowsTarget;
            public Func<AbilityComp, LocalTargetInfo, float> preference;
        }

        internal static bool AnyTargetPreference { get; private set; }

        // By the comp's exact runtime type: a lookup per comp on every ready check, so no walk up the base types
        private static readonly Dictionary<Type, CompRules> compRules = new Dictionary<Type, CompRules>();
        private static readonly HashSet<Type> throwingCompRules = new HashSet<Type>();

        /// <summary>For a comp whose own GizmoDisabled and AICanTargetNow don't say when its cast would do nothing:
        /// an effect that checks its conditions only in Apply, posts a message and spends the cooldown. canCast is
        /// asked with the ability's other readiness checks, allowsTarget for each target the workers pick; either may
        /// be null. Both apply to every caster, the player's pawns too, and only to comps of exactly compType. Keyed by
        /// Type rather than generic so a compat class can register a mod's comp by name, by reflection, with no
        /// reference to its assembly. Keep them to field reads and cached stats: they run every evaluation. One that
        /// throws refuses, and that comp type's rules are dropped for the session.</summary>
        public static void RegisterCompRules(Type compType, Func<AbilityComp, bool> canCast, Func<AbilityComp, LocalTargetInfo, bool> allowsTarget)
        {
            if (compType == null) throw new ArgumentNullException(nameof(compType));
            RegisterCompRules(compType, canCast, allowsTarget, null);
        }

        /// <summary>RegisterCompRules, with preference: for an effect whose outcome is a gamble on the target, how
        /// likely a cast at a target allowsTarget passed is to be worth it, 0 to 1 (clamped). Workers that rank by it
        /// (Downed hostile) try the best first, ahead of distance; the others ignore it.</summary>
        public static void RegisterCompRules(Type compType, Func<AbilityComp, bool> canCast, Func<AbilityComp, LocalTargetInfo, bool> allowsTarget,
            Func<AbilityComp, LocalTargetInfo, float> preference)
        {
            if (compType == null) throw new ArgumentNullException(nameof(compType));
            if (canCast == null && allowsTarget == null && preference == null) return;
            compRules[compType] = new CompRules { canCast = canCast, allowsTarget = allowsTarget, preference = preference };
            if (preference != null) AnyTargetPreference = true;
        }

        internal static float CompTargetPreference(AbilityComp comp, LocalTargetInfo target)
        {
            if (!compRules.TryGetValue(comp.GetType(), out var rules) || rules.preference == null) return 1f;
            try { return Mathf.Clamp01(rules.preference(comp, target)); }
            catch (Exception e)
            {
                Drop(comp, e);
                return 0f;
            }
        }

        internal static bool CompAllowsCast(AbilityComp comp)
        {
            if (compRules.Count == 0 || !compRules.TryGetValue(comp.GetType(), out var rules) || rules.canCast == null) return true;
            try { return rules.canCast(comp); }
            catch (Exception e)
            {
                Drop(comp, e);
                return false;
            }
        }

        internal static bool CompAllowsTarget(AbilityComp comp, LocalTargetInfo target)
        {
            if (compRules.Count == 0 || !compRules.TryGetValue(comp.GetType(), out var rules) || rules.allowsTarget == null) return true;
            try { return rules.allowsTarget(comp, target); }
            catch (Exception e)
            {
                Drop(comp, e);
                return false;
            }
        }

        private static void Drop(AbilityComp comp, Exception e)
        {
            Type type = comp.GetType();
            compRules.Remove(type);
            if (throwingCompRules.Add(type))
                Log.Error($"[Ability AI] The compatibility rules for {type.FullName} threw on {comp.parent?.def?.defName}; they are no longer asked, so its casts may be wasted: {e}");
        }

        private static readonly HashSet<Type> singleUseComps = new HashSet<Type>();
        private static readonly Dictionary<AbilityDef, bool> singleUseDefs = new Dictionary<AbilityDef, bool>();

        /// <summary>For a comp properties type whose effect takes the ability away once cast (VRE Sanguophage's
        /// deathrest gifts). An ability carrying one counts as single-use: Start mode never puts it on autocast, its
        /// tooltip says it goes when cast, and other factions use it only with the single-use setting. Exact type, by
        /// Type so a compat class can register it by name.</summary>
        public static void RegisterSingleUse(Type compPropsType)
        {
            if (compPropsType == null) throw new ArgumentNullException(nameof(compPropsType));
            if (singleUseComps.Add(compPropsType))
            {
                singleUseDefs.Clear();
                anySingleUse = null;
            }
        }

        private static bool? anySingleUse;

        /// <summary>Some loaded ability is single-use: the single-use setting is shown.</summary>
        internal static bool AnySingleUse
        {
            get
            {
                if (anySingleUse == null)
                {
                    bool any = false;
                    if (singleUseComps.Count > 0)
                        foreach (var def in DefDatabase<AbilityDef>.AllDefsListForReading)
                            if (IsSingleUse(def)) { any = true; break; }
                    anySingleUse = any;
                }
                return anySingleUse.Value;
            }
        }

        internal static bool IsSingleUse(AbilityDef def)
        {
            if (def == null || singleUseComps.Count == 0) return false;
            if (singleUseDefs.TryGetValue(def, out bool single)) return single;
            var comps = def.comps;
            if (comps != null)
                for (int i = 0; i < comps.Count && !single; i++)
                    single = comps[i] != null && singleUseComps.Contains(comps[i].GetType());
            singleUseDefs[def] = single;
            return single;
        }

        /// <summary>The info for this comp: its own IAbilityAIInfo, else a registered reader's answer, else null.</summary>
        public static IAbilityAIInfo Of(AbilityCompProperties props)
        {
            if (props == null) return null;
            if (props is IAbilityAIInfo own) return own;
            if (readers.Count == 0) return null;
            if (cache.TryGetValue(props, out var info)) return info;
            info = null;
            for (Type t = props.GetType(); t != null && t != typeof(AbilityCompProperties); t = t.BaseType)
            {
                if (!readers.TryGetValue(t, out var read)) continue;
                try { info = read(props); }
                catch (Exception e) { Log.ErrorOnce($"[Ability AI] info reader for {t.Name} threw: {e}", t.GetHashCode() ^ 0x5A3); }
                break;
            }
            cache[props] = info;
            return info;
        }
    }
}
