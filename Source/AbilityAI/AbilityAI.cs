using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Xml;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;

// The ability AI: lets NPC pawns (raiders, visitors, tamed animals, mechs) cast abilities with some judgement.
//
// Split out of Entad Framework into its own mod so Entad and Bastle Framework can share one copy. Both treat it as a
// SOFT dependency: each ships a small compat assembly and patches in a load folder gated on IfModActive, and that is
// the only code of theirs that references this assembly. A host plugs in through:
// - IAbilityAIHook, registered with AbilityAIHooks.Register, which claims or vetoes abilities per pawn and hears
//   about each cast the AI starts;
// - AbilityAIInfo.Register, which tells the workers the radius / hediff / stun of a host's own effect comp. The
//   IAbilityAIInfo interface still works for a mod that hard-depends on this one, but a soft-dependent host can't
//   put it on its own comp class (the whole host DLL would fail to load without this mod);
// - AbilityAIExtension on its AbilityDefs, added by PatchOperationAddModExtension from the gated folder;
// - for abilities of another system kept on items (Entad's VEF psycasts on gear), AIHeldAbilities.Register to hand
//   them out and AbilityAIHooks.RegisterVote to claim or veto them, both typed object so the host names no VEF type.
// The settings are this mod's own (AbilityAIMod.cs).
//
// Vanilla stand-down (Patch_Ability_AICanTargetNow_StandDown): a host may leave aiCanUse on so its abilities still get
// vanilla's simple casting when this mod is absent. When this mod is present and would act for that pawn and ability,
// vanilla's fight AI is told it can't use the ability, so the two never both cast it.
//
// How an ability opts in: an AbilityAIExtension on its AbilityDef naming a worker class (AbilityAIWorkers.cs). No
// extension, no AI casts. Vanilla's own aiCanUse flag is deliberately NOT required: it is also what vanilla's fight
// AI (JobGiver_AIFightEnemy.GetAbilityJob) and JobGiver_NPCCastNonCombatAbilities read, and those cast anything
// offensive straight at the current enemy, or anything else at random. Abilities using this AI keep aiCanUse off so
// vanilla leaves them alone. Every other vanilla gate still applies: CanCast (charges, cooldown, comps), CanApplyOn,
// each effect comp's AICanTargetNow, and the verb's own ValidateTarget (range, line of sight, target rules).
//
namespace AbilityAI
{
    public enum AbilityAIVote { NoOpinion, Claim, Veto }

    /// <summary>A host mod's say over which abilities the AI may cast for which pawns.</summary>
    public interface IAbilityAIHook
    {
        /// <summary>Asked for every ready ability with an AI extension, before any targeting work. Claim = this
        /// ability is the host's to cast for this pawn; Veto = never now (an unbound item, say). On the player's own
        /// pawns (outside a mental break) Veto means Ability AI neither casts it nor stops anyone else casting it:
        /// vanilla's AI or the host's own fallback keeps it (OthersStandDown).</summary>
        AbilityAIVote Vote(Pawn pawn, Ability ability);

        /// <summary>The AI has just handed vanilla a job to cast this ability. Vanilla may still discard it without
        /// starting it (a job override check with a minimum priority, say), and a started cast resolves later
        /// (Ability.Activate) or not at all if interrupted: hook anything that must only happen on a real cast to
        /// Ability.Activate instead.</summary>
        void Notify_AICast(Pawn pawn, Ability ability, LocalTargetInfo target, LocalTargetInfo dest);
    }

    public static class AbilityAIHooks
    {
        private static readonly List<IAbilityAIHook> hooks = new List<IAbilityAIHook>();
        private static readonly List<Func<Pawn, object, AbilityAIVote>> votes = new List<Func<Pawn, object, AbilityAIVote>>();
        private static readonly List<IAbilityAIJobOwner> owners = new List<IAbilityAIJobOwner>();

        /// <summary>A mod that decides every job its pawns start (see IAbilityAIJobOwner). Several may register; the
        /// first that owns a pawn has it. One that throws is dropped for the session.</summary>
        public static void RegisterJobOwner(IAbilityAIJobOwner owner)
        {
            if (owner != null && !owners.Contains(owner)) owners.Add(owner);
        }

        /// <summary>A mod's own idea of how much a target is worth (see IAbilityAITargetWeight), used for the scored
        /// driver's values in place of combat power. The first registered answers; one that throws is dropped for the
        /// session.</summary>
        public static void RegisterTargetWeight(IAbilityAITargetWeight provider) => AbilityAIScore.Register(provider);

        private static readonly List<Func<Pawn, bool>> engaged = new List<Func<Pawn, bool>>();

        /// <summary>A mod's own idea of whether a pawn is in a fight (a job owner moving its pawns on its own jobs, which
        /// AbilityAIContext.InCombat can't read). Asked only when InCombat's own tests all say no, so a true adds a
        /// fight Ability AI didn't see and can never take one away. Any true wins; one that throws is dropped for the
        /// session. Keep it to field reads: it is asked once per evaluated pawn, and every 30 ticks for each NPC waiting
        /// out its idle interval.</summary>
        public static void RegisterEngaged(Func<Pawn, bool> isEngaged)
        {
            if (isEngaged != null && !engaged.Contains(isEngaged)) engaged.Add(isEngaged);
        }

        internal static bool Engaged(Pawn pawn)
        {
            for (int i = 0; i < engaged.Count; i++)
            {
                try
                {
                    if (engaged[i](pawn)) return true;
                }
                catch (Exception e)
                {
                    Log.ErrorOnce($"[Ability AI] engaged check {engaged[i].Method.DeclaringType?.FullName}.{engaged[i].Method.Name} threw, so it is dropped for this session: {e}", engaged[i].Method.GetHashCode() ^ 0x3E6);
                    engaged.RemoveAt(i);
                    i--;
                }
            }
            return false;
        }

        internal static bool Owned(Pawn pawn)
        {
            for (int i = 0; i < owners.Count; i++)
            {
                try
                {
                    if (owners[i].Owns(pawn)) return true;
                }
                catch (Exception e)
                {
                    // Dropped rather than counted as owning: a broken owner would otherwise leave its pawns with no
                    // ability AI at all
                    Log.ErrorOnce($"[Ability AI] job owner {owners[i].GetType().FullName}.Owns threw, so it is dropped for this session: {e}", owners[i].GetType().GetHashCode() ^ 0x5A4);
                    owners.RemoveAt(i);
                    i--;
                }
            }
            return false;
        }

        public static void Register(IAbilityAIHook hook)
        {
            if (hook != null && !hooks.Contains(hook)) hooks.Add(hook);
        }

        /// <summary>A say over abilities of other systems than vanilla's (VEF's), the way IAbilityAIHook.Vote has one
        /// over vanilla's: asked with the ability's own object (AIAbility.Raw), which a host that never names that
        /// system's types can still compare with the objects it handed out (AIHeldAbilities). Same meaning: any Veto
        /// wins; Claim lets an NPC cast it without the Unclaimed setting; on the player's own pawns only Veto counts.
        /// A voter that throws counts as a Veto for that call. Vanilla abilities are not asked here.</summary>
        public static void RegisterVote(Func<Pawn, object, AbilityAIVote> vote)
        {
            if (vote != null && !votes.Contains(vote)) votes.Add(vote);
        }

        // Veto, else Claim if any voter claims, else NoOpinion
        private static AbilityAIVote VoteRaw(Pawn pawn, object raw)
        {
            var result = AbilityAIVote.NoOpinion;
            for (int i = 0; i < votes.Count; i++)
            {
                AbilityAIVote v;
                try { v = votes[i](pawn, raw); }
                catch (Exception e)
                {
                    // A veto for this call rather than skipped or dropped: a voter's vetoes keep things hidden (Entad's
                    // unidentified traits), so a broken one fails closed, for the ability it threw on only
                    Log.ErrorOnce($"[Ability AI] vote {votes[i].Method.DeclaringType?.FullName}.{votes[i].Method.Name} threw, so it counts as a veto: {e}", votes[i].Method.GetHashCode() ^ 0x5A3);
                    return AbilityAIVote.Veto;
                }
                if (v == AbilityAIVote.Veto) return v;
                if (v == AbilityAIVote.Claim) result = v;
            }
            return result;
        }

        // Any veto wins; otherwise a claim, or the "unclaimed abilities" setting, lets it through
        internal static bool Allowed(Pawn pawn, Ability ability)
        {
            bool claimed = false;
            for (int i = 0; i < hooks.Count; i++)
            {
                AbilityAIVote v;
                try { v = hooks[i].Vote(pawn, ability); }
                catch (Exception e)
                {
                    Log.ErrorOnce($"[Ability AI] {hooks[i].GetType().Name}.Vote threw: {e}", hooks[i].GetType().GetHashCode() ^ 0x5A1);
                    continue;
                }
                if (v == AbilityAIVote.Veto) return false;
                if (v == AbilityAIVote.Claim) claimed = true;
            }
            return claimed || AbilityAISettings.Unclaimed;
        }

        // For the player's own pawns, whose autocast mode is the claim: only a veto matters
        internal static bool NotVetoed(Pawn pawn, Ability ability)
        {
            for (int i = 0; i < hooks.Count; i++)
            {
                AbilityAIVote v;
                try { v = hooks[i].Vote(pawn, ability); }
                catch (Exception e)
                {
                    Log.ErrorOnce($"[Ability AI] {hooks[i].GetType().Name}.Vote threw: {e}", hooks[i].GetType().GetHashCode() ^ 0x5A1);
                    continue;
                }
                if (v == AbilityAIVote.Veto) return false;
            }
            return true;
        }

        // Hooks vote on vanilla abilities (their API takes one), the RegisterVote voters on every other kind
        internal static bool Allowed(Pawn pawn, AIAbility ability)
        {
            if (ability.Vanilla != null) return Allowed(pawn, ability.Vanilla);
            if (votes.Count == 0) return AbilityAISettings.Unclaimed;
            var v = VoteRaw(pawn, ability.Raw);
            return v == AbilityAIVote.Claim || (v == AbilityAIVote.NoOpinion && AbilityAISettings.Unclaimed);
        }

        internal static bool NotVetoed(Pawn pawn, AIAbility ability)
        {
            if (ability.Vanilla != null) return NotVetoed(pawn, ability.Vanilla);
            return votes.Count == 0 || VoteRaw(pawn, ability.Raw) != AbilityAIVote.Veto;
        }

        internal static void NotifyCast(Pawn pawn, AIAbility ability, LocalTargetInfo target, LocalTargetInfo dest)
        {
            if (ability.Vanilla != null) NotifyCast(pawn, ability.Vanilla, target, dest);
        }

        internal static void NotifyCast(Pawn pawn, Ability ability, LocalTargetInfo target, LocalTargetInfo dest)
        {
            for (int i = 0; i < hooks.Count; i++)
            {
                try { hooks[i].Notify_AICast(pawn, ability, target, dest); }
                catch (Exception e) { Log.ErrorOnce($"[Ability AI] {hooks[i].GetType().Name}.Notify_AICast threw: {e}", hooks[i].GetType().GetHashCode() ^ 0x5A2); }
            }
        }
    }

    /// <summary>Optional, on an ability's effect comp properties: what the AI can't read from vanilla comps. Lets a
    /// mod's own comp tell the workers its area and the hediff it gives without the AI knowing the comp's type.
    /// Only for mods that hard-depend on Ability AI; a soft-dependent mod uses AbilityAIInfo.Register instead.</summary>
    public interface IAbilityAIInfo
    {
        /// <summary>Radius of the affected area around the target, or 0 for one target.</summary>
        float AIRadius { get; }
        /// <summary>The hediff the ability gives, so the AI doesn't recast it on pawns that still have it. Null for none.</summary>
        HediffDef AIHediff { get; }
        /// <summary>Whether the ability stuns, so hostile workers skip pawns that are already stunned.</summary>
        bool AIStuns { get; }
    }

    public enum AbilityAICombat
    {
        /// <summary>The worker's own default.</summary>
        Default,
        /// <summary>Only while the caster is fighting.</summary>
        InCombat,
        /// <summary>Only while it isn't.</summary>
        OutOfCombat,
        /// <summary>Either.</summary>
        Any,
    }

    [Flags]
    public enum AbilityAIMoveModes
    {
        None = 0,
        /// <summary>Close the distance to the enemy (melee pawns).</summary>
        GapClose = 1,
        /// <summary>Get away: badly hurt, fleeing, or a ranged pawn caught in melee.</summary>
        Escape = 2,
        Both = GapClose | Escape,
    }

    /// <summary>Skip: what the rule moves, and where to (AbilityAIWorker_Skip).</summary>
    public enum AbilityAISkipMode : byte
    {
        /// <summary>An enemy next to someone of the caster's side who can't hold it off, sent far from that side.</summary>
        Repel,
        /// <summary>A downed or badly hurt ally under attack, brought near the caster and out of the line of fire.</summary>
        Rescue,
        /// <summary>The caster itself, away from every enemy.</summary>
        Escape,
    }

    /// <summary>Bloodfeed: whom the rule feeds on (AbilityAIWorker_Bloodfeed). One rule per group, tried by priority.</summary>
    public enum AbilityAIFeedOn : byte
    {
        /// <summary>Downed humanlikes hostile to the caster, and downed wild men, whenever the caster has room for a bite.</summary>
        DownedEnemies,
        /// <summary>The colony's prisoners vanilla would let it feed on, once the caster's hemogen is under its target.</summary>
        Prisoners,
        /// <summary>The caster's standing faction-mates, slaves included, once its hemogen is under its target.</summary>
        Colony,
    }

    /// <summary>Target friendly: which threats on a fighting ally count toward choosing it and its value
    /// (AbilityAIExtension.valueFromThreats).</summary>
    public enum AbilityAIThreatValue : byte
    {
        /// <summary>Threats don't count: the nearest fighting ally, the caster first, at the rule's priority.</summary>
        None,
        /// <summary>Each ranged enemy aiming at the ally, a shot in the last 10 seconds, in melee 2.</summary>
        All,
        /// <summary>2 for each enemy attacking the ally in melee from beside it, for a buff that only answers melee
        /// (VPE's Fire shield and Ice shield punish melee attackers; guns barely change what they are worth).</summary>
        Melee
    }

    /// <summary>What the caster must be fighting with for a rule to apply (Blade Focus: melee).</summary>
    public enum AbilityAIRequires
    {
        None,
        /// <summary>No ranged weapon or verb: a melee weapon, or fists.</summary>
        Melee,
        Ranged,
    }

    /// <summary>Which pawns (and, named, turrets) a rule may target or count.</summary>
    [Flags]
    public enum AbilityAITargetKinds
    {
        None = 0,
        Humanlike = 1,
        Animal = 2,
        Mechanoid = 4,
        /// <summary>Anything else: entities, and races that are none of the above.</summary>
        Other = 8,
        /// <summary>Every kind of pawn. Turrets are not in it: a rule that should hit them names Turret.</summary>
        All = Humanlike | Animal | Mechanoid | Other,
        /// <summary>Turrets (Haywire, Enable self-destruct). Only the hostile area workers (AoE hostile, AoE hostile
        /// around the caster) and Target hostile target and count them; in allyKinds, avoidAllies also keeps clear of
        /// friendly turrets.</summary>
        Turret = 16,
        /// <summary>A pawn whose worn shield (a shield belt) is up, whatever its race: EMP breaks it. Not in All.
        /// Matching it reads the pawn's apparel, so only rules that name it pay for that.</summary>
        Shielded = 32,
        /// <summary>A pawn with a psylink, whatever its race (VPE's heat pearls fill only their neural heat). Not in All.</summary>
        Psycaster = 64,
    }

    /// <summary>A kind of ability other factions use only while a setting allows it (AbilityAINpcGates). The
    /// player's pawns are never held back by it.</summary>
    [Flags]
    public enum AbilityAINpcGate
    {
        None = 0,
        /// <summary>Kills or takes a pawn for good in one cast (shamblerification, Reap, Mind Break): setting
        /// NpcInstantKill, every NPC caster.</summary>
        InstantKill = 1,
        /// <summary>Wrecks buildings over a wide area (meteors, a sun beam, a tornado, wildfire): setting
        /// NpcBaseWrecking, hostile casters only. Friendly NPCs never use it, since it would be the player's base.</summary>
        BaseWrecking = 2,
        /// <summary>Maims for good without killing (Alpha Animals' Leg skip takes both legs, Destroy eyes both eyes):
        /// setting NpcMaiming, every NPC caster.</summary>
        Maiming = 4,
    }

    /// <summary>Recovery: the health conditions a rule treats.</summary>
    [Flags]
    public enum AbilityAIHealth
    {
        None = 0,
        /// <summary>Injuries that are still healing, with summary health under healthThreshold.</summary>
        Injured = 1,
        /// <summary>A disease the pawn isn't yet immune to (plague, flu, infection...).</summary>
        Disease = 2,
        /// <summary>A missing body part not replaced by a prosthetic.</summary>
        MissingParts = 4,
        /// <summary>Bleeding at least minBleedRate per day (any bleeding at 0).</summary>
        Bleeding = 8,
    }

    /// <summary>Whose version of a rule applies: the extension as written for the player's pawns, its npc block for
    /// everyone else, and its friendlyNpc block on top of that for casters not hostile to the player.</summary>
    internal enum AbilityAIRole : byte
    {
        Player,
        Npc,
        FriendlyNpc,
    }

    /// <summary>
    /// An extension's &lt;npc&gt; or &lt;friendlyNpc&gt; block: any of the extension's own fields, replacing the rule's
    /// values for those casters only (&lt;enabled&gt;false&lt;/enabled&gt; keeps them off the rule). Parsed with the
    /// game's own loader, so def references, flags and lists read as they do at the top level; which fields the
    /// block named is kept, so only those change. The rule versions are built once, on first use.
    /// </summary>
    public class AbilityAIOverride
    {
        private AbilityAIExtension values;
        private readonly List<FieldInfo> fields = new List<FieldInfo>();
        internal readonly List<string> errors = new List<string>();

        public void LoadDataFromXmlCustom(XmlNode xmlRoot)
        {
            try
            {
                values = DirectXmlToObject.ObjectFromXml<AbilityAIExtension>(xmlRoot, false);
            }
            catch (Exception e)
            {
                // The block is left out (the rule applies to these casters unchanged) rather than the whole def
                errors.Add($"<{xmlRoot.Name}> could not be read, so it is ignored: {e.Message}");
                return;
            }
            foreach (XmlNode child in xmlRoot.ChildNodes)
            {
                if (child.NodeType != XmlNodeType.Element) continue;
                // An unknown name has already been reported by the loader
                var field = typeof(AbilityAIExtension).GetField(child.Name, BindingFlags.Public | BindingFlags.Instance);
                if (field == null) continue;
                // verbIndex is read off the main rule only (ApparelAIAbility.Note): a role can't move a rule to another verb
                if (field.FieldType == typeof(AbilityAIOverride) || field.Name == nameof(AbilityAIExtension.verbIndex))
                {
                    errors.Add($"<{xmlRoot.Name}> can't hold <{child.Name}>");
                    continue;
                }
                fields.Add(field);
            }
        }

        internal AbilityAIExtension ApplyTo(AbilityAIExtension rule)
        {
            var copy = rule.CopyForRole();
            if (values != null)
                for (int i = 0; i < fields.Count; i++) fields[i].SetValue(copy, fields[i].GetValue(values));
            return copy;
        }
    }

    /// <summary>Put on an AbilityDef to let the AI cast it. Only workerClass is required; the rest are tuning a
    /// worker reads if it cares (see each worker's notes in AbilityAIWorkers.cs). An ability may carry several, each
    /// with its own worker and priority (Stun: interrupt first, any enemy otherwise); they are tried in priority order
    /// with every other ready ability's.</summary>
    public class AbilityAIExtension : DefModExtension
    {
        public Type workerClass;
        /// <summary>Higher is tried first when a pawn has several ready abilities.</summary>
        public int priority;
        /// <summary>Dynamic priority: priority gained per point of value past the worker's ValueBase, for a worker that
        /// reports a value (AbilityAIScore). Negative = the setting.</summary>
        public float priorityPerValue = -1f;
        /// <summary>Dynamic priority: the most a value can add to priority. Negative = the setting; 0 turns the bonus off
        /// for this rule.</summary>
        public float maxPriorityBonus = -1f;
        public AbilityAICombat combat = AbilityAICombat.Default;
        /// <summary>What the rule does in a fight, for a job owner's arbiter (AbilityAICandidate.category). Default =
        /// the worker's own.</summary>
        public AbilityAICategory category = AbilityAICategory.Default;
        /// <summary>Charges the AI never spends (abilities with charges only).</summary>
        public int reserveCharges;
        /// <summary>Seconds after an AI cast of this ability before the AI considers it again, on top of its cooldown.</summary>
        public float minGapSeconds;

        /// <summary>Area affected around the target; negative = read it from the effect comps. Cone and beam hostile
        /// with avoidAllies: how close to the target an ally may not stand (0 or less = no such check).</summary>
        public float radius = -1f;
        /// <summary>Pawns the cast must affect (enemies for hostile workers, allies for friendly ones).</summary>
        public int minTargets = 1;
        /// <summary>Distance band from the caster to the target or threat; maxRange negative = the verb's range.</summary>
        public float minRange;
        public float maxRange = -1f;
        /// <summary>Summary health below which a pawn counts as badly hurt.</summary>
        public float healthThreshold = 0.5f;
        /// <summary>Recovery: the need to watch and the level below which to cast.</summary>
        public NeedDef need;
        public float needThreshold = 0.3f;
        /// <summary>Skip pawns that already have this; null = read it from the effect comps.</summary>
        public HediffDef hediff;
        /// <summary>Movement: which situations to move in.</summary>
        public AbilityAIMoveModes modes = AbilityAIMoveModes.Both;
        /// <summary>Skip: which use this rule is. One rule per use; each has its own setting.</summary>
        public AbilityAISkipMode skipMode;
        /// <summary>Movement gap-close: don't bother below this distance to the enemy. Deploy: no cell with an enemy
        /// this close.</summary>
        public float minGapDistance = 6f;
        /// <summary>Cover: how far from the caster toward the threat to place the cover; 0 = on the caster.</summary>
        public float offsetTowardThreat;
        /// <summary>Cover: ranged enemies aiming at the caster before it takes cover (being shot recently also counts).</summary>
        public int minThreats = 1;
        /// <summary>Hostile area workers: don't pick a centre with an ally of the caster inside the radius. Movement,
        /// targeted: don't land with an ally inside the radius.</summary>
        public bool avoidAllies;
        /// <summary>Hostile workers: leave out pawns the ability would be wasted on: already stunned (a stunning
        /// ability), already have its hediff, already in a mental state (one that gives one). A psycast also skips
        /// pawns it can't affect (no psychic sensitivity). Turn off for an ability whose damage makes a stunned pawn
        /// still worth hitting.</summary>
        public bool skipAffected = true;
        /// <summary>How far past the ability's range the pawn will walk to cast it, in combat, when nothing is in range
        /// now (0 = never). Ranged pawns only (melee pawns close in anyway); vanilla's own positioning takes over
        /// after the cast. Workers that support it: AoE hostile, Target hostile, AoE friendly (self-cast only: walks
        /// toward allies).</summary>
        public float approachDistance;
        /// <summary>Target hostile: only enemies fighting the caster or an ally in melee.</summary>
        public bool meleeOnly;
        /// <summary>Target hostile: prefer an enemy with more of its own side around it (within radius, default 5).</summary>
        public bool preferGrouped;
        /// <summary>Target friendly: only allies in at least this much pain (0-1).</summary>
        public float minPain;
        /// <summary>Rescue: only allies downed by pain alone.</summary>
        public bool painShockOnly;
        /// <summary>Rescue: only allies bleeding at least this much per day (1 = 100%/day; 0 = any). For abilities
        /// that only stop bleeding (VPE's Stabilize). Also the rate the Bleeding health condition starts at.</summary>
        public float minBleedRate;
        /// <summary>Defensive: only shooters count as trouble (minThreats), not melee or low health. For protection
        /// that only stops projectiles (VPE's Overshield).</summary>
        public bool rangedOnly;
        /// <summary>Calm: any mental state, not only aggressive ones.</summary>
        public bool anyMentalState;
        /// <summary>Calm: skip a break that will end by itself within this many seconds.</summary>
        public float minBreakSeconds;
        /// <summary>Interrupt: also any aim with at least this many seconds left (0 = only abilities and explosives).</summary>
        public float minAimSeconds;
        /// <summary>Hostile workers: the ability disables without lasting harm (stun, burden, blinding), so with the
        /// BrokenAllies setting at HarmlessOnly it may be used on an ally in a hostile mental break.</summary>
        public bool harmless;
        /// <summary>Leave a target alone while another pawn of the caster's faction is casting this ability at it or
        /// walking into range to (so a raid doesn't all stabilize one downed pirate). Unset = the worker's default: on
        /// for every worker but the two that cast at enemies for damage (Target hostile, AoE hostile), where piling on
        /// one enemy is the point. Set it on a hostile rule whose effect doesn't stack (a stun keeps the longer of two).</summary>
        public bool? exclusive;
        /// <summary>Off: the rule does nothing. Meant for an npc or friendlyNpc block, to keep those casters off a rule
        /// the player's pawns keep (Ability AI still stands vanilla's and VEF's own AI down for them).</summary>
        public bool enabled = true;
        /// <summary>Only while the caster fights with this (Blade Focus: Melee).</summary>
        public AbilityAIRequires requires;
        /// <summary>Which pawns the rule may target or count; others are ignored (Haywire: Mechanoid).</summary>
        public AbilityAITargetKinds targetKinds = AbilityAITargetKinds.All;
        /// <summary>Which of the caster's side avoidAllies keeps clear of: those the effect would harm (Haywire:
        /// Mechanoid, Turret; it doesn't touch people). Default every pawn.</summary>
        public AbilityAITargetKinds allyKinds = AbilityAITargetKinds.All;
        /// <summary>Target friendly, Self buff: the buff is an aura that hits whatever comes near its bearer (Static
        /// Aura's EMP). Cast only while at least auraMin enemies of these kinds (turrets when Turret is named) are
        /// within the radius of the bearer, and with avoidAllies none of the caster's side of allyKinds besides the
        /// bearer. None = no such check.</summary>
        public AbilityAITargetKinds auraKinds = AbilityAITargetKinds.None;
        public int auraMin = 1;
        /// <summary>Only while the light on the caster's cell is at most this (0-1; Obscure, Shadow Focus: 0.3).
        /// 1 = any light.</summary>
        public float maxLight = 1f;
        /// <summary>Movement, targeted: only cells where the light is at most this (0-1). For abilities that only land
        /// in the dark (VPE's Shadowskip: 0.29, its own limit), so a bright map doesn't use up the worker's few
        /// validations on cells the ability refuses anyway. 1 = any light.</summary>
        public float cellMaxLight = 1f;
        /// <summary>Movement: close the gap only while the caster can't see its target. For an ability that only helps
        /// with something in the way (VPE's Ghostwalk, which walks through walls); escape is unaffected.</summary>
        public bool gapCloseOutOfSight;
        /// <summary>Movement and Skip escape: also get away when caught in melee, whatever the caster's weapon. By
        /// default only a ranged pawn escapes melee (a brawler is where it wants to be); for a pawn that can't fight
        /// back at all (a paramedic) or shouldn't stand in a brawl (the apocriton).</summary>
        public bool escapeInMelee;
        /// <summary>Cover, self-cast with a radius: the ability raises a ring that shuts everyone inside it in and the rest
        /// out (VPE's Ice Wall), so it is cast only when walling in helps the side inside. Without it a self-cast
        /// ability (a smokepop) takes the plain under-fire rule.</summary>
        public bool wallsIn;
        /// <summary>Cover, self-cast with a radius: count shooters outside the radius aiming at anyone of the caster's
        /// side inside it, as the Barrier worker does, instead of only those aiming at the caster (the low-shield pack's
        /// dome covers everyone under it).</summary>
        public bool shieldsAllies;
        /// <summary>Movement, Target hostile: also act while the caster hunts for food (PredatorHunt), with its prey
        /// as the target: a leap or sprint at a fleeing deer, a quill at it. Hunting then counts as being in combat for
        /// this rule. The prey is never one of the caster's enemies for any other rule.</summary>
        public bool whileHunting;
        /// <summary>Movement gap-close: with no enemy pawn to close on, take the target of the caster's melee attack job,
        /// building or pawn, downed or not hostile (a door a manhunter breaks, a turret a pet is sent at, a wild animal
        /// the player ordered attacked); a building is landed beside on a cell it can be touched from. The melee job
        /// then counts as being in combat for this rule.</summary>
        public bool gapCloseJobTarget;
        /// <summary>Recovery: the health conditions it treats. None = the need rule alone. AoE friendly: only allies
        /// with one of these count.</summary>
        public AbilityAIHealth health;
        /// <summary>AoE hostile, AoE friendly: centre only on things of these defs, never on a pawn or a cell (Runesmith's
        /// runecircles, which every Invoke targets). A thing with a faction counts only when it is the caster's. The
        /// radius is then what the effect reaches around the thing.</summary>
        public List<ThingDef> anchorThings;
        /// <summary>AoE hostile, AoE friendly: centre only on corpses of these kinds (Hemosage's Corpse Explosion), of
        /// pawns with no faction or one hostile to the caster: never the caster's own dead, or a friend's.</summary>
        public AbilityAITargetKinds anchorCorpses = AbilityAITargetKinds.None;
        /// <summary>AoE friendly: not with an enemy inside the radius, for an effect that reaches whoever stands there
        /// (Runesmith's buffs and heal).</summary>
        public bool avoidEnemies;
        /// <summary>Only on the map the player is looking at: for an ability whose effect lands on that map rather than
        /// the caster's (Runesmith's Invokes read Find.CurrentMap).</summary>
        public bool currentMapOnly;
        /// <summary>Anchored AoE hostile: hold the cast while more enemies are walking into the area than will be in it
        /// when it lands, and while an ally is about to walk in (AbilityAIGather; settings GatherWaitPlayer and
        /// GatherWaitNpcs). For an area fixed in place, such as a runecircle, that enemies cross on their way in.</summary>
        public bool waitForGather;
        /// <summary>AoE hostile: not where at least coveredFraction of the cells in the radius already hold one of these
        /// defs, for abilities that fill an area with a thing that lasts (VPE's Bramble Maze). A wall counts as
        /// covered, and so, when a listed def is a plant, does a cell with no fertility, a tree or an edifice, since
        /// nothing new grows there.</summary>
        public List<ThingDef> coveredBy;
        public float coveredFraction = 0.5f;
        [Unsaved] private float coverDistanceFactor = -1f;

        /// <summary>The centre distance, as a fraction of the radius, at which two discs of one radius share
        /// coveredFraction of their area (0.81 at the default 0.5). A mate's cast in warmup covers the centres this
        /// close to its target, the ones its brambles would cover once down (AbilityAIDriver.MateCastingNear).</summary>
        public float CoverDistanceFactor
        {
            get
            {
                if (coverDistanceFactor < 0f)
                {
                    float lo = 0f, hi = 2f;
                    for (int i = 0; i < 24; i++)
                    {
                        float x = (lo + hi) * 0.5f;
                        float shared = (2f * Mathf.Acos(x * 0.5f) - x * 0.5f * Mathf.Sqrt(4f - x * x)) / Mathf.PI;
                        if (shared >= coveredFraction) lo = x; else hi = x;
                    }
                    coverDistanceFactor = lo;
                }
                return coverDistanceFactor;
            }
        }
        /// <summary>AoE hostile: never centre the area within its radius of the caster, for areas that hit the caster
        /// too (berserk pulse). Unlike a fixed minRange it follows the radius when a stat or another mod scales it.</summary>
        public bool avoidSelf;
        /// <summary>Target hostile: the caster has left its cell when the area lands (a leap onto the target), so
        /// avoidAllies doesn't count the caster itself; without it a melee caster refuses every enemy beside it.</summary>
        public bool casterLeaves;
        /// <summary>Hostile area and cone workers: not when a building of the caster's side, or of a faction not
        /// hostile to it, is inside (incendiaries cast by visitors near the player's base). Target hostile: within the
        /// radius (default 5) of the target. Movement, targeted: within the radius of the landing cell.</summary>
        public bool avoidBuildings;
        /// <summary>Cone hostile: width at the far end of the cone; Beam hostile: width all along the beam (at least 1.5).
        /// Negative = read it from the effects, else 1 (a line).</summary>
        public float coneWidth = -1f;
        /// <summary>Bloodfeed: whom this rule feeds on.</summary>
        public AbilityAIFeedOn feedOn;
        /// <summary>Recast: the thing the ability leaves behind that the player's colonists keep up.</summary>
        public ThingDef recastThing;
        /// <summary>Zone: what the ability is cast at in its zone (or, for Prisoners, without one).</summary>
        public AbilityAIZoneTarget zoneTarget;
        /// <summary>Zone: only casters whose psychic sensitivity is above this, for an ability that does nothing below it
        /// (VPE's Mend restores (sensitivity - 1) x 100 hit points). Negative = any caster.</summary>
        public float sensitivityAbove = -1f;
        /// <summary>Spot: what a marker of this ability waits for before it is cast at (AbilityAISpots).</summary>
        public AbilityAISpotKind spotKind;
        /// <summary>Spot: how far from the marker the cast can reach, the most any caster's radius can be (VPE's Tree
        /// Sprout grows with sensitivity up to 8). The marker draws it, and no crop may grow inside it.</summary>
        public float spotRadius;
        /// <summary>Other factions use the rule only while the matching setting allows it (AbilityAINpcGate). While
        /// it doesn't, the ability is still this mod's to decide, so VEF's and vanilla's own AI stay off it too.</summary>
        public AbilityAINpcGate npcGate;
        /// <summary>Every caster uses the rule only while this setting is on (AbilityAISwitches): a use some players want
        /// and others don't, such as Remote shield on an enemy mech. The setting is shown once a rule names it.</summary>
        public AbilityAISwitch setting;
        /// <summary>Target hostile: only enemies holding a weapon (Disarming Gale).</summary>
        public bool armedOnly;
        /// <summary>Target hostile: only enemies in a mental state, for an ability that ends one or only works on one
        /// (Animal calm on a manhunter).</summary>
        public bool inMentalState;
        /// <summary>Target hostile: not a pawn whose home faction is humanlike and not permanently hostile to the player.
        /// Killing one of theirs costs goodwill even at war (Psychic slaughter: 100), so it is kept for pirates,
        /// animals, entities and the like.</summary>
        public bool permanentEnemiesOnly;
        /// <summary>Movement, targeted: nobody of the caster's side, and no building of its side or a friendly faction's,
        /// within this many tiles of the straight line from the caster to where it lands, for a dash that burns and
        /// smashes what it passes (Pyromancer's Blazing dash). 0 = no check.</summary>
        public float pathClearance;
        /// <summary>Not while the caster has this hediff: an aura or channel the ability gives the caster alone, which a
        /// second cast would only restart (Luminis' Radiant beacon).</summary>
        public HediffDef unlessCasterHas;
        /// <summary>Self buff, Area friendly (in combat, not a heal) and Target friendly's fighting trigger (allies' enemy
        /// targets and attack orders count only within it too): wait for an enemy within this
        /// many tiles of the caster, unless the caster is fighting already. -1 = the setting (BuffEnemyRange), 0 = no
        /// limit, for a buff long enough to be worth putting on far out.</summary>
        public float enemyWithin = -1f;
        /// <summary>The ability sets fires, so an enemy holding it is a fire threat to Target friendly's fireDanger.
        /// One rule of the ability is enough; its radius (else the ability's) is how far the fire spreads past the aim.
        /// Vanilla's fire spew and fire burst count without it.</summary>
        public bool startsFires;
        /// <summary>Target friendly: only allies in fire danger (burning, a fire within 2.5 tiles, or an enemy that
        /// can set fires in reach of them, see AbilityAIFire) instead of allies who are fighting (Hydro shield).</summary>
        public bool fireDanger;
        /// <summary>Target friendly: never an ally in fire danger (AbilityAIFire), for a buff that makes its bearer burn
        /// worse (Alpha Animals' Fungal skin).</summary>
        public bool avoidFireDanger;
        /// <summary>Target friendly on the fighting trigger: the more threats on an ally, the likelier it is the one
        /// chosen, and with Dynamic priority each threat lifts the cast's priority. All: each ranged enemy aiming at it,
        /// being shot recently, in melee for 2. Melee: 2 per enemy attacking it in melee. For a buff against what those
        /// threats do (Word of protection: All; Fire shield: Melee), not one that helps the ally fight (Focus). Not with
        /// fireDanger, minPain or auraKinds, which pick and score allies their own way.</summary>
        public AbilityAIThreatValue valueFromThreats;
        /// <summary>Hostile workers: only pawns with at least one part of this def left, for an ability that works on that
        /// part alone (Alpha Animals' Destroy eyes, Leg skip); a pawn missing all of them is skipped, so the ability isn't
        /// spent on an enemy it already blinded. Mechs and other bodies without the part are skipped too.</summary>
        public BodyPartDef targetPart;
        /// <summary>A heat vent: the driver tries this rule only when, with nothing else cast, another of the caster's
        /// psycasts had a target and neural heat alone held it back (the player's heat limit, or the game's maximum);
        /// zone, marker and recast work casts an out-of-combat one when heat holds back a psycast that has work there
        /// (AbilityAIHeat). VPE's Aggressive Heat Dump, Neural Heat Detonation and Heat Focus.</summary>
        public bool heatVent;
        /// <summary>Shed heat: psyfocus the cast gains per point of heat it removes (VPE's Heat Focus: 0.002), so it is
        /// only cast with room on the psyfocus bar. 0 = every point of heat above the floor goes.</summary>
        public float focusPerHeat;
        /// <summary>Shed heat: the stat whose value is heat the cast can't take away (VPE_PsychicEntropyMinimum).</summary>
        public StatDef heatFloorStat;
        /// <summary>Shed heat: the least heat the cast must remove to be worth casting.</summary>
        public float minHeatShed = 10f;
        /// <summary>A Word of psycast (AbilityAIGroupLink): who besides the rule's own targets may take it through the
        /// caster's group link. A Word is cast through a link only when everyone linked is one of these or a target.</summary>
        public AbilityAILinkSafe linkSafe;
        /// <summary>A Word of psycast: the caster's Group link may go first when it would reach GroupLinkMinTargets of
        /// the rule's targets. Off for a Word priced per target (Word of Serenity), where a link saves nothing.</summary>
        public bool linkFirst = true;
        /// <summary>Gear (ApparelAIAbility): which of the item's verbs this rule is for, by position in its verbs list.
        /// Left out (-1): the verb of the rule before it, and verb 0 for the first, so an item whose first rule names a
        /// verb keeps all its rules on that verb.</summary>
        public int verbIndex = -1;
        /// <summary>AoE hostile anchored on corpses (anchorCorpses): only a centre with at least this many of those corpses
        /// within the radius, scored by them rather than by enemies (Anomaly's deadlife pack raises every corpse its
        /// dust reaches). 0 = enemies decide, as usual.</summary>
        public int minCorpses;
        /// <summary>Deploy: what the cast puts on the map, where the effects reader can't tell (a mod that makes it in its
        /// own code: VFE Pirates' wardrones and spidermines, Apex's satellite). For pawns, the race's ThingDef.</summary>
        public ThingDef deployedThing;
        /// <summary>Changes to this rule for every caster that isn't the player's own pawn.</summary>
        public AbilityAIOverride npc;
        /// <summary>Further changes, over npc, for casters not hostile to the player (visitors, traders, allied
        /// soldiers, wild animals): usually on the player's map.</summary>
        public AbilityAIOverride friendlyNpc;

        [Unsaved] private AbilityAIWorker worker;
        [Unsaved] private AbilityAIExtension npcRule, friendlyNpcRule;
        [Unsaved] private bool rulesBuilt;

        // One instance per extension. Psycast copies share their source's extension list by reference, so one worker
        // serves every copy: workers must keep no per-pawn state. A rule switched off has none, which every caller
        // already reads as "not an AI rule".
        public AbilityAIWorker Worker
        {
            get
            {
                if (worker == null && enabled && workerClass != null && typeof(AbilityAIWorker).IsAssignableFrom(workerClass) && !workerClass.IsAbstract)
                {
                    worker = (AbilityAIWorker)Activator.CreateInstance(workerClass);
                    worker.ext = this;
                }
                return worker;
            }
        }

        /// <summary>The version of this rule for the role; the extension itself without npc or friendlyNpc blocks.
        /// Each version has its own worker, so the workers read their own ext as usual.</summary>
        internal AbilityAIExtension For(AbilityAIRole role)
        {
            if (role == AbilityAIRole.Player || (npc == null && friendlyNpc == null)) return this;
            if (!rulesBuilt)
            {
                npcRule = npc != null ? npc.ApplyTo(this) : this;
                friendlyNpcRule = friendlyNpc != null ? friendlyNpc.ApplyTo(npcRule) : npcRule;
                rulesBuilt = true;
            }
            return role == AbilityAIRole.Npc ? npcRule : friendlyNpcRule;
        }

        internal AbilityAIExtension CopyForRole()
        {
            var copy = (AbilityAIExtension)MemberwiseClone();
            copy.worker = null;
            copy.npc = copy.friendlyNpc = null;
            copy.npcRule = copy.friendlyNpcRule = null;
            copy.rulesBuilt = false;
            // the role block may set its own coveredFraction
            copy.coverDistanceFactor = -1f;
            return copy;
        }

        public override IEnumerable<string> ConfigErrors()
        {
            foreach (var e in base.ConfigErrors()) yield return e;
            var own = new List<string>(RuleErrors());
            foreach (var e in own) yield return e;
            if (npc != null) foreach (var e in npc.errors) yield return e;
            if (friendlyNpc != null) foreach (var e in friendlyNpc.errors) yield return e;
            // Cross-references are resolved by now, so the versions can be built and checked as they will run. Only
            // what a block brought in is reported; the rule's own errors are above.
            var npcVersion = For(AbilityAIRole.Npc);
            var npcErrors = npcVersion != this ? new List<string>(npcVersion.RuleErrors()) : own;
            if (npcVersion != this)
                foreach (var e in npcErrors) if (!own.Contains(e)) yield return "<npc>: " + e;
            var friendlyVersion = For(AbilityAIRole.FriendlyNpc);
            if (friendlyVersion != npcVersion)
                foreach (var e in friendlyVersion.RuleErrors()) if (!own.Contains(e) && !npcErrors.Contains(e)) yield return "<friendlyNpc>: " + e;
        }

        private IEnumerable<string> RuleErrors()
        {
            if (!enabled) yield break;
            if (workerClass == null) yield return "AbilityAIExtension needs a workerClass";
            else if (!typeof(AbilityAIWorker).IsAssignableFrom(workerClass)) yield return $"workerClass {workerClass} is not an AbilityAIWorker";
            else if (workerClass.IsAbstract) yield return $"workerClass {workerClass} is abstract";
            if (reserveCharges < 0) yield return "reserveCharges can't be negative";
            if ((priorityPerValue >= 0f || maxPriorityBonus >= 0f) && Worker != null && !Worker.ReportsValue)
                yield return $"priorityPerValue and maxPriorityBonus are only read by a rule whose worker reports a value, not {workerClass.Name}"
                    + (typeof(AbilityAIWorker_TargetHostile).IsAssignableFrom(workerClass) ? " with minTargets 1"
                        : typeof(AbilityAIWorker_AoEHostileSelf).IsAssignableFrom(workerClass) ? " with minCorpses"
                        : typeof(AbilityAIWorker_TargetFriendly).IsAssignableFrom(workerClass) ? " without fireDanger, minPain or valueFromThreats, or with auraKinds"
                        : typeof(AbilityAIWorker_Recovery).IsAssignableFrom(workerClass) ? " without Injured or Bleeding in health" : "");
            // A corpse-scored rule may need no enemy near the corpses (its combat mode still wants a fight)
            if (minTargets < (minCorpses > 0 ? 0 : 1)) yield return minCorpses > 0 ? "minTargets can't be negative" : "minTargets must be at least 1";
            if (approachDistance < 0f) yield return "approachDistance can't be negative";
            if (minBleedRate < 0f) yield return "minBleedRate can't be negative";
            bool anchored = (anchorThings != null && anchorThings.Count > 0) || anchorCorpses != AbilityAITargetKinds.None;
            // AoE hostile around the caster reads anchorCorpses only as the kinds its minCorpses counts
            bool selfCorpses = workerClass != null && typeof(AbilityAIWorker_AoEHostileSelf).IsAssignableFrom(workerClass)
                && (anchorThings == null || anchorThings.Count == 0) && minCorpses > 0;
            if (anchored && workerClass != null && !typeof(AbilityAIWorker_AoEHostile).IsAssignableFrom(workerClass)
                && !typeof(AbilityAIWorker_AoEFriendly).IsAssignableFrom(workerClass) && !selfCorpses)
                yield return $"anchorThings and anchorCorpses are only read by AoE hostile and AoE friendly (and anchorCorpses with minCorpses by AoE hostile around the caster), not {workerClass.Name}";
            // Unresolved names are dropped from the list, so a list of only missing defs is empty, not full of nulls
            if (anchorThings != null && anchorThings.Count == 0) yield return "anchorThings names no def that exists, so the rule would centre on pawns instead";
            if (waitForGather && (!anchored || workerClass == null || !typeof(AbilityAIWorker_AoEHostile).IsAssignableFrom(workerClass)))
                yield return "waitForGather is only read by an anchored AoE hostile rule (anchorThings or anchorCorpses)";
            if (verbIndex < -1) yield return "verbIndex can't be negative (leave it out for the verb of the rule before)";
            if (deployedThing != null && workerClass != null && !typeof(AbilityAIWorker_Deploy).IsAssignableFrom(workerClass))
                yield return $"deployedThing is only read by Deploy, not {workerClass.Name}";
            if (minCorpses < 0) yield return "minCorpses can't be negative";
            if (minCorpses > 0 && (anchorCorpses == AbilityAITargetKinds.None || workerClass == null
                || (!typeof(AbilityAIWorker_AoEHostile).IsAssignableFrom(workerClass) && !typeof(AbilityAIWorker_AoEHostileSelf).IsAssignableFrom(workerClass))))
                yield return "minCorpses is only read by an AoE hostile or AoE hostile around the caster rule with anchorCorpses";
            if (inMentalState && workerClass != null && !typeof(AbilityAIWorker_TargetHostile).IsAssignableFrom(workerClass))
                yield return $"inMentalState is only read by Target hostile, not {workerClass.Name}";
            if (permanentEnemiesOnly && workerClass != null && !typeof(AbilityAIWorker_TargetHostile).IsAssignableFrom(workerClass))
                yield return $"permanentEnemiesOnly is only read by Target hostile, not {workerClass.Name}";
            if (coveredBy != null && workerClass != null && !typeof(AbilityAIWorker_AoEHostile).IsAssignableFrom(workerClass))
                yield return $"coveredBy is only read by AoE hostile, not {workerClass.Name}";
            if (coveredBy != null && coveredBy.Count == 0) yield return "coveredBy names no def that exists, so it checks nothing";
            if (coveredFraction <= 0f || coveredFraction > 1f) yield return "coveredFraction must be above 0 and at most 1";
            if (avoidEnemies && workerClass != null && !typeof(AbilityAIWorker_AoEFriendly).IsAssignableFrom(workerClass))
                yield return $"avoidEnemies is only read by AoE friendly, not {workerClass.Name}";
            if (health != AbilityAIHealth.None && workerClass != null && !typeof(AbilityAIWorker_Recovery).IsAssignableFrom(workerClass)
                && !typeof(AbilityAIWorker_AoEFriendly).IsAssignableFrom(workerClass))
                yield return $"health is only read by Recovery and AoE friendly, not {workerClass.Name}";
            if (rangedOnly && minThreats < 1) yield return "rangedOnly needs minThreats of at least 1";
            if (targetKinds == AbilityAITargetKinds.None) yield return "targetKinds is empty: the rule could never target anyone";
            else if (targetKinds == AbilityAITargetKinds.Turret && workerClass != null
                && !typeof(AbilityAIWorker_AoEHostile).IsAssignableFrom(workerClass) && !typeof(AbilityAIWorker_AoEHostileSelf).IsAssignableFrom(workerClass)
                && !typeof(AbilityAIWorker_TargetHostile).IsAssignableFrom(workerClass))
                yield return $"targetKinds names only Turret, which {workerClass.Name} never targets: the rule could never target anyone";
            if (avoidAllies && allyKinds == AbilityAITargetKinds.None) yield return "allyKinds is empty: avoidAllies would avoid nobody";
            if (maxLight < 0f) yield return "maxLight can't be negative";
            if (cellMaxLight < 0f) yield return "cellMaxLight can't be negative";
            else if (cellMaxLight < 1f && workerClass != null && !typeof(AbilityAIWorker_Movement).IsAssignableFrom(workerClass))
                yield return $"cellMaxLight is only read by Movement, not {workerClass.Name}";
            if (gapCloseOutOfSight && workerClass != null && !typeof(AbilityAIWorker_Movement).IsAssignableFrom(workerClass))
                yield return $"gapCloseOutOfSight is only read by Movement, not {workerClass.Name}";
            if (escapeInMelee && workerClass != null && !typeof(AbilityAIWorker_Movement).IsAssignableFrom(workerClass)
                && !typeof(AbilityAIWorker_Skip).IsAssignableFrom(workerClass))
                yield return $"escapeInMelee is only read by Movement and Skip, not {workerClass.Name}";
            if (wallsIn && workerClass != null && !typeof(AbilityAIWorker_Cover).IsAssignableFrom(workerClass))
                yield return $"wallsIn is only read by Cover, not {workerClass.Name}";
            if (shieldsAllies && workerClass != null && !typeof(AbilityAIWorker_Cover).IsAssignableFrom(workerClass))
                yield return $"shieldsAllies is only read by Cover, not {workerClass.Name}";
            if (whileHunting && workerClass != null && !typeof(AbilityAIWorker_Movement).IsAssignableFrom(workerClass)
                && !typeof(AbilityAIWorker_TargetHostile).IsAssignableFrom(workerClass))
                yield return $"whileHunting is only read by Movement and Target hostile, not {workerClass.Name}";
            else if (whileHunting && workerClass != null && typeof(AbilityAIWorker_Movement).IsAssignableFrom(workerClass)
                && (modes & AbilityAIMoveModes.GapClose) == 0)
                yield return "whileHunting needs the GapClose mode on a Movement rule: escape never targets the prey";
            if (gapCloseJobTarget && workerClass != null && (!typeof(AbilityAIWorker_Movement).IsAssignableFrom(workerClass)
                || (modes & AbilityAIMoveModes.GapClose) == 0))
                yield return "gapCloseJobTarget is only read by a Movement rule with the GapClose mode";
            if (npcGate != AbilityAINpcGate.None && Worker != null && !Worker.DriverCasts)
                yield return $"npcGate does nothing on {workerClass.Name}: NPCs never cast from it";
            if (armedOnly && workerClass != null && !typeof(AbilityAIWorker_TargetHostile).IsAssignableFrom(workerClass))
                yield return $"armedOnly is only read by Target hostile, not {workerClass.Name}";
            if (fireDanger && workerClass != null && !typeof(AbilityAIWorker_TargetFriendly).IsAssignableFrom(workerClass))
                yield return $"fireDanger is only read by Target friendly, not {workerClass.Name}";
            if (avoidFireDanger && workerClass != null && !typeof(AbilityAIWorker_TargetFriendly).IsAssignableFrom(workerClass))
                yield return $"avoidFireDanger is only read by Target friendly, not {workerClass.Name}";
            if (casterLeaves && workerClass != null && !typeof(AbilityAIWorker_TargetHostile).IsAssignableFrom(workerClass))
                yield return $"casterLeaves is only read by Target hostile, not {workerClass.Name}";
            if (casterLeaves && !avoidAllies) yield return "casterLeaves does nothing without avoidAllies";
            if (avoidFireDanger && fireDanger) yield return "fireDanger and avoidFireDanger together leave no ally to target";
            if (enemyWithin >= 0f && workerClass != null && !typeof(AbilityAIWorker_SelfBuff).IsAssignableFrom(workerClass)
                && !typeof(AbilityAIWorker_AoEFriendly).IsAssignableFrom(workerClass) && !typeof(AbilityAIWorker_TargetFriendly).IsAssignableFrom(workerClass))
                yield return $"enemyWithin is only read by Self buff, Area friendly and Target friendly, not {workerClass.Name}";
            if (valueFromThreats != AbilityAIThreatValue.None && workerClass != null && !typeof(AbilityAIWorker_TargetFriendly).IsAssignableFrom(workerClass))
                yield return $"valueFromThreats is only read by Target friendly, not {workerClass.Name}";
            else if (valueFromThreats != AbilityAIThreatValue.None && (fireDanger || minPain > 0f || auraKinds != AbilityAITargetKinds.None))
                yield return "valueFromThreats only works on the fighting trigger: not with fireDanger, minPain or auraKinds";
            if (targetPart != null && Worker != null && !Worker.TargetsEnemies)
                yield return $"targetPart is only read by hostile workers, not {workerClass.Name}";
            if (heatVent && Worker != null && !Worker.DriverCasts)
                yield return $"heatVent does nothing on {workerClass.Name}: the driver never casts from it";
            bool shedWorker = workerClass != null && typeof(AbilityAIWorker_ShedHeat).IsAssignableFrom(workerClass);
            if (!shedWorker && workerClass != null && (focusPerHeat != 0f || heatFloorStat != null))
                yield return $"focusPerHeat and heatFloorStat are only read by Shed heat, not {workerClass.Name}";
            if (focusPerHeat < 0f) yield return "focusPerHeat can't be negative";
            if (shedWorker && !heatVent) yield return "a Shed heat rule without heatVent would be cast whenever the caster has heat to shed";
            if (workerClass != null && typeof(AbilityAIWorker_Barrier).IsAssignableFrom(workerClass) && hediff == null)
                yield return "a Barrier rule needs the barrier's hediff, to see it is up";
            if (pathClearance < 0f) yield return "pathClearance can't be negative";
            else if (pathClearance > 0f && workerClass != null && !typeof(AbilityAIWorker_Movement).IsAssignableFrom(workerClass))
                yield return $"pathClearance is only read by Movement, not {workerClass.Name}";
            if (workerClass != null && typeof(AbilityAIWorker_Recast).IsAssignableFrom(workerClass) && recastThing == null)
                yield return "a Recast rule needs a recastThing";
            else if (recastThing != null && workerClass != null && !typeof(AbilityAIWorker_Recast).IsAssignableFrom(workerClass))
                yield return $"recastThing is only read by Recast, not {workerClass.Name}";
            bool zoneWorker = workerClass != null && typeof(AbilityAIWorker_Zone).IsAssignableFrom(workerClass);
            if (zoneWorker && zoneTarget == AbilityAIZoneTarget.None) yield return "a Zone rule needs a zoneTarget";
            // Without it every pawn already under the effect stays wanted and is cast at again (a leech taken off its caster)
            if (zoneWorker && hediff == null && (zoneTarget == AbilityAIZoneTarget.LowMood || zoneTarget == AbilityAIZoneTarget.ColonistsWithout
                || zoneTarget == AbilityAIZoneTarget.LeechHosts))
                yield return $"a {zoneTarget} Zone rule needs the hediff its cast gives the target";
            else if (!zoneWorker && workerClass != null && zoneTarget != AbilityAIZoneTarget.None)
                yield return $"zoneTarget is only read by Zone, not {workerClass.Name}";
            if (!zoneWorker && workerClass != null && sensitivityAbove >= 0f)
                yield return $"sensitivityAbove is only read by Zone, not {workerClass.Name}";
            bool spotWorker = workerClass != null && typeof(AbilityAIWorker_Spot).IsAssignableFrom(workerClass);
            if (spotWorker && (spotKind == AbilityAISpotKind.None || spotRadius <= 0f)) yield return "a Spot rule needs a spotKind and a spotRadius";
            else if (!spotWorker && workerClass != null && (spotKind != AbilityAISpotKind.None || spotRadius > 0f))
                yield return $"spotKind and spotRadius are only read by Spot, not {workerClass.Name}";
            if (auraKinds != AbilityAITargetKinds.None)
            {
                if (auraMin < 1) yield return "auraMin must be at least 1";
                if (radius < 0f) yield return "auraKinds needs a radius: the aura's reach is rarely the ability's own";
                if (workerClass != null && !typeof(AbilityAIWorker_TargetFriendly).IsAssignableFrom(workerClass)
                    && !typeof(AbilityAIWorker_SelfBuff).IsAssignableFrom(workerClass))
                    yield return $"auraKinds is only read by Target friendly and Self buff, not {workerClass.Name}";
            }
        }
    }

    /// <summary>What a worker can ask about the caster's situation. Lists are built on first use and shared by
    /// every worker tried in one evaluation, so a pawn with three ready abilities scans the map once.</summary>
    public class AbilityAIContext
    {
        public Pawn pawn;
        public Map map;
        public int tick;
        /// <summary>Set by a worker that found a target but chose to wait, for the dev log's "no target" line; the
        /// driver clears it before each worker. Only filled while the dev log is on.</summary>
        public string NoTargetWhy;
        /// <summary>The caster is checked at the slow undrafted interval (UndraftedIntervalTicks) rather than every
        /// 30 ticks, so a worker waiting a few seconds for a better moment would miss it.</summary>
        public bool SlowCheck { get; internal set; }

        /// <summary>Set by a worker that reports a value (AbilityAIWorker.ReportsValue) for the target it returned: what
        /// the cast there is worth (weighted enemies caught, allies helped, fire covered). -1 = no value. The driver
        /// resets it before each worker. Only filled while WantsValue.</summary>
        public float TargetValue { get; set; } = -1f;

        /// <summary>The driver is scoring this search (Dynamic priority on, its own casts or a job owner's offers): a worker
        /// that reports a value works it out. Otherwise nothing reads it, so the worker skips the work.</summary>
        public bool WantsValue { get; internal set; }

        private readonly Dictionary<Thing, float> weights = new Dictionary<Thing, float>();

        /// <summary>What a target is worth to the caster, 1 to 3: a registered IAbilityAITargetWeight's answer, else
        /// the pawn's kind's combat power / 100 (1 for a turret). Kept for the evaluation, so a target counted by
        /// several rules is weighed once.</summary>
        public float Weight(Thing t)
        {
            if (!weights.TryGetValue(t, out float w))
            {
                w = AbilityAIScore.WeightOf(pawn, t);
                weights[t] = w;
            }
            return w;
        }

        private bool combatKnown, inCombat;
        private bool enemiesBuilt, alliesBuilt, aimsBuilt, friendliesBuilt, brokenBuilt, supportBuilt;
        private readonly List<Pawn> brokenAllies = new List<Pawn>();
        private readonly List<Pawn> supportAllies = new List<Pawn>();
        private readonly List<Pawn> friendlies = new List<Pawn>();
        private readonly List<Pawn> enemies = new List<Pawn>();
        private readonly List<Pawn> allies = new List<Pawn>();
        private readonly List<Pawn> downedAllies = new List<Pawn>();
        private readonly Dictionary<Pawn, int> aimedAt = new Dictionary<Pawn, int>();
        private readonly Dictionary<Pawn, int> meleeOn = new Dictionary<Pawn, int>();
        private bool meleeOnBuilt;
        private readonly List<Thing> enemyTurrets = new List<Thing>();
        private readonly List<Thing> friendlyTurrets = new List<Thing>();
        private bool friendlyTurretsBuilt;
        private Thing enemyTarget;
        private bool enemyTargetKnown;
        private Pawn prey;
        private bool preyKnown;

        /// <summary>A drafted player pawn on a melee attack job (ChargeGapClose): the pawn it attacks, while alive and
        /// standing on this map. The driver then tries only Movement gap-close rules, aimed at it, with escape off.</summary>
        public Pawn ChargeTarget { get; internal set; }

        /// <summary>On the player's melee order (ChargeGapClose): only gap-close runs, escape is off.</summary>
        public bool Charging { get; internal set; }

        private Thing meleeJobTarget;
        private bool meleeJobTargetKnown;

        /// <summary>What the caster's melee attack job is aimed at, building or pawn (downed and non-hostile ones
        /// included), while it stands on this map; null without such a job. For gapCloseJobTarget rules.</summary>
        public Thing MeleeJobTarget
        {
            get
            {
                if (!meleeJobTargetKnown)
                {
                    meleeJobTargetKnown = true;
                    var job = pawn.CurJob;
                    if (job != null && job.def == JobDefOf.AttackMelee && job.targetA.Thing is Thing t && t != pawn
                        && t.Spawned && t.Map == map && !(t is Pawn p && p.Dead))
                        meleeJobTarget = t;
                }
                return meleeJobTarget;
            }
        }

        /// <summary>Set by a worker whose target is the hunt's prey (or a cell beside it), so the driver puts the hunt
        /// back after the cast; an escape from the same rule must leave it unset. Cleared before each worker runs.</summary>
        public bool CastAtPrey { get; set; }
        private Def approachAbility;
        private int approachExpected;
        private bool drafted;

        /// <summary>While the pawn walks to a cell a worker chose with TryFindApproachCell for this ability: how
        /// many targets the worker expected to reach from there. 0 otherwise.</summary>
        public int ApproachExpected(AIAbility ability) => ability.Def == approachAbility ? approachExpected : 0;

        internal void Begin(Pawn p, int t, Def walkingFor, int expected, bool drafted)
        {
            pawn = p;
            this.drafted = drafted;
            map = p.Map;
            tick = t;
            approachAbility = walkingFor;
            approachExpected = expected;
            // Set by the scored loop around its own searches only (casts and offers): approach walks and vents don't read values
            WantsValue = false;
            TargetValue = -1f;
            combatKnown = enemiesBuilt = alliesBuilt = aimsBuilt = friendliesBuilt = brokenBuilt = supportBuilt = enemyTargetKnown = preyKnown = meleeJobTargetKnown = false;
            friendlyTurretsBuilt = meleeOnBuilt = false;
        }

        internal void End()
        {
            weights.Clear();
            enemies.Clear();
            enemyTurrets.Clear();
            friendlyTurrets.Clear();
            allies.Clear();
            downedAllies.Clear();
            aimedAt.Clear();
            meleeOn.Clear();
            friendlies.Clear();
            brokenAllies.Clear();
            supportAllies.Clear();
            enemyTarget = null;
            prey = null;
            CastAtPrey = false;
            ChargeTarget = null;
            Charging = false;
            meleeJobTarget = null;
            pawn = null;
            map = null;
        }

        /// <summary>The pawn the caster is hunting for food (PredatorHunt's target), while it is alive, standing and on
        /// this map; null otherwise, and once the hunt has turned to eating the corpse. Only rules with whileHunting
        /// read it: it never joins Enemies, or a roar meant for raiders would go off at a deer. A prey of a faction is
        /// hostile to its hunter (vanilla's predator rule), so it may also be in Enemies.</summary>
        public Pawn Prey
        {
            get
            {
                if (!preyKnown)
                {
                    preyKnown = true;
                    var job = pawn.CurJob;
                    if (job != null && job.def == JobDefOf.PredatorHunt && job.targetA.Thing is Pawn p
                        && p.Spawned && p.Map == map && !p.Dead && !p.Downed)
                        prey = p;
                }
                return prey;
            }
        }

        public const int RecentTicks = 600;

        /// <summary>Has a hostile target, or attacked or was hurt in the last 10 seconds, or is drafted or waiting
        /// out a fight with enemies on the map.</summary>
        public bool InCombat
        {
            get
            {
                if (!combatKnown)
                {
                    var mind = pawn.mindState;
                    // A drafted pawn is in a fighting stance: any threat on the map counts, so it can act before
                    // the first shot. So is one on a combat wait (vanilla's when a raider can't reach anyone, CAI's
                    // behind cover) or on CAI's walk to cover: it is neither targeting nor being hurt, but it is in
                    // the fight.
                    JobDef job = pawn.CurJobDef;
                    bool holding = drafted || job == JobDefOf.Wait_Combat || AbilityAICombatAI.IsCoverJob(job);
                    inCombat = (holding && Enemies.Count > 0) || EnemyTarget != null
                        || (mind != null && (tick - mind.lastHarmTick < RecentTicks || tick - mind.lastAttackTargetTick < RecentTicks
                            || (mind.lastRangedHarmTick > 0 && tick - mind.lastRangedHarmTick < RecentTicks)))
                        || AbilityAIUtility.WalksAtEnemy(pawn) || AbilityAIHooks.Engaged(pawn);
                    combatKnown = true;
                }
                return inCombat;
            }
        }

        /// <summary>The pawn's current hostile target: the fight job givers' enemy target, the target of an attack
        /// job (manhunters), or whoever is attacking it in melee.</summary>
        public Thing EnemyTarget
        {
            get
            {
                if (!enemyTargetKnown)
                {
                    enemyTargetKnown = true;
                    Thing t = pawn.mindState?.enemyTarget;
                    var job = pawn.CurJob;
                    if (t == null && job != null && (job.def == JobDefOf.AttackMelee || job.def == JobDefOf.AttackStatic)) t = job.targetA.Thing;
                    if (t == null) t = pawn.mindState?.meleeThreat;
                    if (t != null && (!t.Spawned || t.Map != map || (t is Pawn p && (p.Dead || p.Downed)))) t = null;
                    // A wild animal hit by a hunter isn't hostile to it, but is fighting back
                    if (t != null && !t.HostileTo(pawn) && t != pawn.mindState?.meleeThreat) t = null;
                    enemyTarget = t;
                }
                return enemyTarget;
            }
        }

        /// <summary>Hostile pawns on the map that are a threat now: standing, visible and not threat-disabled.
        /// From the attack-target cache, so turrets and other buildings are left out. A caster with no faction
        /// (manhunter, wild animal) gets nothing from the cache's faction lists, so for it every spawned pawn is
        /// checked instead (one HostileTo per pawn on the map), plus whoever it is fighting back against.</summary>
        public List<Pawn> Enemies
        {
            get
            {
                if (!enemiesBuilt)
                {
                    enemiesBuilt = true;
                    if (pawn.Faction == null)
                    {
                        var all = map.mapPawns.AllPawnsSpawned;
                        for (int i = 0; i < all.Count; i++)
                            if (all[i] != pawn && IsEnemy(all[i])) enemies.Add(all[i]);
                        // A wild animal hit by a hunter isn't hostile to it, but EnemyTarget keeps it as its target
                        if (EnemyTarget is Pawn target && !enemies.Contains(target) && !target.IsPsychologicallyInvisible())
                            enemies.Add(target);
                    }
                    else
                    {
                        // The cache hands back one shared list that its next caller clears, so copy out of it at once.
                        // It can list a pawn twice: a hostile raider in an aggro break comes from both the faction set
                        // and the mental-state set, a factionless humanlike from the factionless set and the faction set
                        // of a faction hostile to them (mechanoids, entities), and a prison-breaking or rebelling caster
                        // adds its host's pawns on top. Counting it twice would inflate area casts, so those are checked
                        // against the list.
                        bool casterBreaking = pawn.guest != null && (PrisonBreakUtility.IsPrisonBreaking(pawn)
                            || (ModsConfig.IdeologyActive && SlaveRebellionUtility.IsRebelling(pawn)));
                        var targets = map.attackTargetsCache.GetPotentialTargetsFor(pawn);
                        for (int i = 0; i < targets.Count; i++)
                        {
                            if (targets[i].Thing is Pawn p)
                            {
                                if (IsEnemy(p) && ((p.MentalState == null && p.Faction != null && !casterBreaking) || !enemies.Contains(p)))
                                    enemies.Add(p);
                            }
                            // Collected in the same pass, since the cache list can't be asked for twice cheaply
                            else if (targets[i] is Building_Turret turret && turret.Spawned && !turret.ThreatDisabled(pawn) && turret.HostileTo(pawn))
                                enemyTurrets.Add(turret);
                        }
                    }
                }
                return enemies;
            }
        }

        /// <summary>Hostile to the caster only because of its own mental state (a berserk colonist, a tame animal gone
        /// manhunter, a raider's friend in a rage): its faction is the caster's or isn't hostile to it. Such a pawn is
        /// in Enemies, since it is a threat, but hostile workers spare it unless the BrokenAllies setting allows
        /// (AbilityAIUtility.MayHitBrokenAllies). A factionless caster or target never counts. One field read for a
        /// pawn not in a mental state.</summary>
        public bool IsBrokenAlly(Pawn p)
        {
            var state = p.MentalState;
            if (state == null) return false;
            Faction mine = pawn.Faction, theirs = p.Faction;
            if (mine == null || theirs == null) return false;
            return (theirs == mine || !theirs.HostileTo(mine)) && state.ForceHostileTo(pawn);
        }

        /// <summary>The broken allies among Enemies (IsBrokenAlly), for workers that keep clear of them as they do of
        /// Friendlies. Built on first use: k mental-state reads.</summary>
        public List<Pawn> BrokenAllies
        {
            get
            {
                if (!brokenBuilt)
                {
                    brokenBuilt = true;
                    var list = Enemies;
                    for (int i = 0; i < list.Count; i++)
                        if (IsBrokenAlly(list[i])) brokenAllies.Add(list[i]);
                }
                return brokenAllies;
            }
        }

        private bool IsEnemy(Pawn p)
        {
            if (!p.Spawned || p.Dead || p.Downed) return false;
            return !p.ThreatDisabled(pawn) && !p.IsPsychologicallyInvisible() && p.HostileTo(pawn);
        }

        /// <summary>Standing pawns of the caster's faction on the map, the caster included. A pawn with no faction
        /// has only itself.</summary>
        public List<Pawn> Allies
        {
            get
            {
                BuildAllies();
                return allies;
            }
        }

        /// <summary>Allies a buff may go to: Allies without those in a hostile break (IsBrokenAlly), so Focus,
        /// Painblock or Invisibility never target a berserker. An area buff (AoEFriendly) doesn't count them or centre
        /// on them, but still covers one standing in its radius. The caster is always in it.
        /// Built on first use: one mental-state read per ally.</summary>
        public List<Pawn> SupportAllies
        {
            get
            {
                if (!supportBuilt)
                {
                    supportBuilt = true;
                    var own = Allies;
                    for (int i = 0; i < own.Count; i++)
                        if (own[i] == pawn || !IsBrokenAlly(own[i])) supportAllies.Add(own[i]);
                }
                return supportAllies;
            }
        }

        /// <summary>Downed, living pawns of the caster's faction on the map, prisoners left out.</summary>
        public List<Pawn> DownedAllies
        {
            get
            {
                BuildAllies();
                return downedAllies;
            }
        }

        private void BuildAllies()
        {
            if (alliesBuilt) return;
            alliesBuilt = true;
            if (pawn.Faction == null) { allies.Add(pawn); return; }
            var list = map.mapPawns.SpawnedPawnsInFaction(pawn.Faction);
            // A captured raider keeps its faction: not someone its friends can buff from across the map
            for (int i = 0; i < list.Count; i++)
            {
                Pawn p = list[i];
                if (p.Dead || p.IsPrisoner) continue;
                (p.Downed ? downedAllies : allies).Add(p);
            }
        }

        /// <summary>Standing pawns the caster mustn't catch in a hostile area or provoke a berserker next to: its
        /// allies (the caster included) plus every other pawn with a faction that isn't hostile to it, so a friendly
        /// visitor's pulse spares the colonists it fights beside. Wild animals are left out. Prisoners held by the
        /// caster's faction are in it (spared by area casts), unlike Allies; captured members of the caster's own
        /// faction are in neither list. A caster with no faction (a wild animal) gets
        /// every non-hostile pawn with a faction. Allies in a hostile break that are in BrokenAllies are left out. Built only when a worker asks (avoidAllies, meleeOnly): one pass
        /// over the map's spawned pawns.</summary>
        public List<Pawn> Friendlies
        {
            get
            {
                if (!friendliesBuilt)
                {
                    friendliesBuilt = true;
                    // An ally in a hostile break (own faction or a friendly one) goes either here or in BrokenAllies (which then
                    // decides whether it is spared), never both, never neither: one that Enemies drops (threat-disabled,
                    // invisible, missing from the attack-target cache) stays here. Contains runs only for a broken ally.
                    var own = Allies;
                    for (int i = 0; i < own.Count; i++)
                        if (own[i] == pawn || !IsBrokenAlly(own[i]) || !BrokenAllies.Contains(own[i])) friendlies.Add(own[i]);
                    var all = map.mapPawns.AllPawnsSpawned;
                    for (int i = 0; i < all.Count; i++)
                    {
                        Pawn p = all[i];
                        if (p.Faction == null || p.Faction == pawn.Faction || p.Dead || p.Downed) continue;
                        if (!p.HostileTo(pawn) || (IsBrokenAlly(p) && !BrokenAllies.Contains(p))) friendlies.Add(p);
                    }
                }
                return friendlies;
            }
        }

        /// <summary>Hostile turrets that are a threat now (powered, manned where they need it), from the same
        /// attack-target pass as Enemies. Empty for a caster with no faction.</summary>
        public List<Thing> EnemyTurrets
        {
            get
            {
                _ = Enemies;
                return enemyTurrets;
            }
        }

        /// <summary>Spawned turrets of the caster's faction or of one not hostile to it, for avoidAllies with Turret
        /// in allyKinds. Built only when such a rule asks: one pass over the map's attack targets (pawns and
        /// turrets).</summary>
        public List<Thing> FriendlyTurrets
        {
            get
            {
                if (!friendlyTurretsBuilt)
                {
                    friendlyTurretsBuilt = true;
                    var list = map.listerThings.ThingsInGroup(ThingRequestGroup.AttackTarget);
                    for (int i = 0; i < list.Count; i++)
                        if (list[i] is Building_Turret t && t.Spawned && t.Faction != null && !t.HostileTo(pawn)) friendlyTurrets.Add(t);
                }
                return friendlyTurrets;
            }
        }

        /// <summary>How many ranged enemies are aiming at this pawn now (AbilityAIUtility.AimTarget).
        /// Built once per evaluation from Enemies (k checks), then a lookup.</summary>
        public int AimedAtCount(Pawn p)
        {
            if (!aimsBuilt)
            {
                aimsBuilt = true;
                var list = Enemies;
                for (int i = 0; i < list.Count; i++)
                {
                    Pawn e = list[i];
                    if (!FightsAtRange(e)) continue;
                    Thing t = AbilityAIUtility.AimTarget(e);
                    if (t is Pawn victim)
                    {
                        aimedAt.TryGetValue(victim, out int n);
                        aimedAt[victim] = n + 1;
                    }
                }
            }
            return aimedAt.TryGetValue(p, out int c) ? c : 0;
        }

        /// <summary>How many enemies are attacking this pawn in melee from beside it now. Built once per evaluation
        /// from Enemies (k checks), then a lookup. One still walking up doesn't count yet.</summary>
        public int MeleeAttackersOn(Pawn p)
        {
            if (!meleeOnBuilt)
            {
                meleeOnBuilt = true;
                var list = Enemies;
                for (int i = 0; i < list.Count; i++)
                {
                    Pawn e = list[i];
                    var job = e.CurJob;
                    if (job == null || job.def != JobDefOf.AttackMelee || !(job.targetA.Thing is Pawn victim)
                        || !e.Position.InHorDistOf(victim.Position, 1.5f)) continue;
                    meleeOn.TryGetValue(victim, out int n);
                    meleeOn[victim] = n + 1;
                }
            }
            return meleeOn.TryGetValue(p, out int c) ? c : 0;
        }

        /// <summary>Shot at in the last 10 seconds.</summary>
        public bool RecentlyShot(Pawn p)
        {
            var mind = p.mindState;
            return mind != null && mind.lastRangedHarmTick > 0 && tick - mind.lastRangedHarmTick < RecentTicks;
        }

        /// <summary>Whether the pawn fights at range: its primary weapon, or for a pawn without one (animals, some
        /// mechs) its first ranged verb.</summary>
        public bool UsesRanged => FightsAtRange(pawn);

        public static bool FightsAtRange(Pawn p)
        {
            var primary = p.equipment?.Primary;
            if (primary != null) return primary.def.IsRangedWeapon;
            var verbs = p.verbTracker?.AllVerbs;
            if (verbs != null) for (int i = 0; i < verbs.Count; i++) if (!verbs[i].IsMeleeAttack) return true;
            return false;
        }

        public float HealthFraction => pawn.health?.summaryHealth?.SummaryHealthPercent ?? 1f;

        /// <summary>The nearest enemy and its squared distance, or null.</summary>
        public Pawn NearestEnemy(out float distSq)
        {
            Pawn best = null;
            distSq = float.MaxValue;
            var list = Enemies;
            for (int i = 0; i < list.Count; i++)
            {
                float d = (list[i].Position - pawn.Position).LengthHorizontalSquared;
                if (d < distSq) { distSq = d; best = list[i]; }
            }
            return best;
        }
    }

    public static partial class AbilityAIDriver
    {
        // Between evaluations of one pawn. Vanilla asks the constant think tree every 30 ticks and again each time
        // the pawn picks a job, so without this a pawn changing jobs often would be evaluated more than that.
        public const int EvalIntervalTicks = 30;

        // A walk into casting range ends after this long whether or not it got there, and the same ability isn't
        // walked toward again for ApproachRetryTicks after one starts, or for ApproachFailRetryTicks after no
        // approach cell is found
        public const int ApproachExpiryTicks = 300;
        public const int ApproachRetryTicks = 600;
        public const int ApproachFailRetryTicks = 120;

        private class PawnState
        {
            public int nextEvalTick;
            // The last interval set was the slow undrafted one: drafting, fighting back or fleeing cuts it short
            public bool slowEval;
            // NPC only: the last check found nothing but combat rules and no fight, so the next waits
            // NpcIdleIntervalTicks unless NpcNeedsQuickCheck cuts it short
            public bool npcIdle;
            public int nextCastTick;
            public Dictionary<Def, int> abilityNext;
            public Dictionary<Def, int> approachNext;
            public int approachJobId = -1;
            // Set by a TryFindApproachCell walk, cleared with approachJobId
            public Def approachAbility;
            public int approachExpected;
            // What a TryFindApproachTarget walk is for, cleared with approachJobId: an ally's claim on that target
            public Def approachDef;
            public LocalTargetInfo approachGoal = LocalTargetInfo.Invalid;

            // Player Full mode: where the pawn stood before it walked to cast, the AttackStatic it was on (a fresh
            // copy to queue once back), and the walk back. Kept from the start of the walk until the pawn is back
            // or the player takes over (a new order, undrafting). Not saved: a pawn loaded mid-walk stays wherever
            // it is, as any drafted pawn would.
            public IntVec3 home = IntVec3.Invalid;
            public Job resume;
            public int returnJobId = -1;
            public IntVec3 returnCell = IntVec3.Invalid;
            public int returnTries;

            // The dev log's "casts nothing" line: when the next may be written, and the last one, so an unchanged
            // reason isn't repeated every few seconds
            public int nextWhyNotTick;
            public string lastWhyNot;
            public int lastWhyNotTick;

            // A barrier this AI raised (AbilityAIBarrier): its hediff, the shooters it was raised against and how far
            // it reaches, the cast job until the hediff appears, and since when fewer than BarrierDropFraction of them
            // have stayed. Not saved: after a load the barrier is left to the player, or to VPE's heat limit.
            public HediffDef barrierHediff;
            public int barrierStart;
            public float barrierRadius;
            public int barrierJobId = -1;
            public int barrierLowSince = -1;
            public int barrierNextCheck;
            // The first evaluation since the state was made (a load, or the pawn's first) has looked for a barrier
            public bool barrierLooked;

            // A group link this AI cast for a Word (AbilityAIGroupLinkDriver): the Word and its rule, the link's cast
            // job, the link once it is up, the Word's cast job once made, and when the link comes down if the Word
            // hasn't been made by then. Not saved: after a load a link is left to VPE, which ends it once nobody
            // linked is near.
            public Def linkWord;
            public Def linkerDef;
            public AbilityAIExtension linkRule;
            public int linkJobId = -1;
            public Hediff linkHediff;
            public int linkWordJobId = -1;
            public int linkDeadline = -1;

            // A cast job one of the work walks queued (zone, marker, recast). VEF records the ability being cast on the
            // caster's comp when a job is made, so no cast job may be made while that one waits in the queue: vanilla
            // asks the constant tree before the queue, and a job made there would cast in place of the queued one.
            public int queuedCastJobId = -1;
            // What QueueAfterCast queued behind the cast job afterCastJobId (TakeAfterLanding)
            public List<Job> afterCast;
            public int afterCastJobId = -1;

            // The batch GetCandidates last offered (0 once one of it was started), and the last job a job owner's Start
            // made, which IsOwnCast counts as this AI's: the owner starts it from its own think node, not the tree's root
            public int offer;
            public int ownerJobId = -1;

            // A cast whose rule keeps clear of allies or friendly buildings, asked again through its warmup
            // (CheckWarmup): its job, ability, rule and target. Not saved: a cast loaded mid-warmup goes off unchecked.
            public int warmupJobId = -1;
            public AIAbility warmupAbility;
            public AbilityAIExtension warmupRule;
            public LocalTargetInfo warmupTarget = LocalTargetInfo.Invalid;
        }

        /// <summary>Which workers a player's pawn may use at the moment.</summary>
        internal enum PlayerSet
        {
            /// <summary>Undrafted: workers that aren't combat-only (WorksUndrafted).</summary>
            Safe,
            /// <summary>Undrafted and fleeing: those plus Movement and Recovery (WorksFleeing).</summary>
            Fleeing,
            /// <summary>Drafted, or undrafted and fighting back: every worker.</summary>
            All,
        }

        // Steps on the way back after a Full walk that were interrupted (shot at: the drafted think tree stops the
        // pawn where it is) before giving up on going home
        private const int MaxReturnTries = 2;
        // How far from where it ended up (after the cast, or where a walk out without one stopped) a pawn looking for
        // new cover may go
        private const float CoverSearchRadius = 6f;

        private struct Candidate
        {
            public AIAbility ability;
            public AbilityAIExtension ext;
        }

        // Not saved: after a load every pawn may cast again at once, limited by the ability's own cooldown and charges
        private static readonly ConditionalWeakTable<Pawn, PawnState> states = new ConditionalWeakTable<Pawn, PawnState>();
        private static readonly AbilityAIContext ctx = new AbilityAIContext();
        private static readonly List<Candidate> candidates = new List<Candidate>();
        // heatVent rules that passed the ready checks, and abilities that didn't, for HeatBlockedWithTarget
        private static readonly List<Candidate> vents = new List<Candidate>();
        private static readonly List<AIAbility> notReady = new List<AIAbility>();
        // The pawn's abilities with an extension, from every source; filled and emptied by TryGiveJob
        private static readonly List<AIAbility> collected = new List<AIAbility>();
        private static bool evaluating;
        // Set for one evaluation when the dev log is on and the pawn is due a "casts nothing" line; null otherwise, so
        // with the log off no reason is ever worked out
        private static StringBuilder whyNot;
        private static readonly StringBuilder whyNotBuffer = new StringBuilder();
        private const int WhyNotIntervalTicks = 600;
        private const int WhyNotRepeatTicks = 2500;
        // The set of workers the pawn being evaluated may use (All for NPCs)
        private static PlayerSet curSet = PlayerSet.All;
        // The pawn being evaluated is under the player rules (Control.Player). A player pawn in a break run by the
        // NPC rules (BreakCasting) is not, and keeps vanilla's player-faction AI vetoes (CompAllowsTarget).
        private static bool curPlayer;

        // Casts the evaluated pawn's faction-mates have under way (running, or walking into range for), for exclusive
        // workers and coveredBy rules: built on the first such check of an evaluation, from the mates' current jobs
        // rather than a record of what this AI started, so a cast the player ordered or vanilla's or VEF's AI began
        // counts too
        private struct Claim { public Def def; public LocalTargetInfo target; }
        private static readonly List<Claim> claims = new List<Claim>();
        private static bool claimsBuilt;
        // The candidate being tried, while its worker is exclusive: Valid refuses a target a mate has claimed for it
        private static Def exclusiveDef;
        private static bool affectedCounted;

        /// <summary>True while the worker being tried counts an area cast's affected pawns around the caster itself
        /// (AbilityAIWorker.CountsAffectedAroundCaster).</summary>
        internal static bool AffectedCounted => evaluating && affectedCounted;

        /// <summary>True while TryGiveJob evaluates a pawn under the player rules: workers read it for rules that
        /// differ for the player's own pawns (what Calm will end, how far it walks).</summary>
        internal static bool EvaluatingPlayer => evaluating && curPlayer;




        /// <summary>The player's per-pawn autocast limits (the gizmo beside vanilla's psyfocus one): the cast must not
        /// push neural heat over the cap or psyfocus under the floor (real psycasts only), nor any resource (hemogen,
        /// Force points: AIResources) under its floor (any ability that costs some). An ability that costs no resource
        /// pays one cached cost lookup per resource in play. Without a target the cheapest cost the psycast can have is used (asked
        /// while choosing candidates); with one, the cost for that target (Word of Serenity costs more for a worse
        /// break).</summary>
        internal static bool PsycastWithinLimits(AIAbility a, LocalTargetInfo target, bool ignoreHeat = false)
        {
            Pawn pawn = a.Pawn;
            // Psycast or not: Biotech's own hemogen abilities spend the same reserve as VPE Hemosage's
            var resources = AIResources.Active;
            for (int i = 0; i < resources.Count; i++)
            {
                AIResourceDef r = resources[i];
                float cost = a.ResourceCost(r);
                if (cost <= float.Epsilon) continue;
                float floor = AbilityAIAutocast.ResourceFloor(pawn, r);
                // With no floor the ability's own check covers the cost, except a part only its code spends (extraCosts)
                if (floor <= 0f && r.ExtraCost(a.Def) <= 0f) continue;
                if (r.TryRead(pawn, out float value, out float max) && value - cost < floor * max - 0.001f) return false;
            }
            bool any = AbilityAIAutocast.TryGetLimits(pawn, out float heatCap, out float focusFloor);
            if (!any || !a.IsPsycast) return true;
            var pe = pawn.psychicEntropy;
            if (pe == null) return true;
            if (heatCap < 1f && !ignoreHeat)
            {
                float gain = a.HeatGain;
                if (gain > float.Epsilon)
                {
                    // Shift-queued (vanilla) psycasts add their heat first. As Pawn_PsychicEntropyTracker.TryAddEntropy
                    // scales it; both stats cached for 250 ticks
                    gain += PsycastUtility.TotalEntropyFromQueuedPsycasts(pawn);
                    gain *= pawn.GetStatValue(StatDefOf.PsychicEntropyGain, true, 250);
                    float max = pawn.GetStatValue(StatDefOf.PsychicEntropyMax, true, 250);
                    if (pe.EntropyValue + gain > heatCap * max) return false;
                }
            }
            if (focusFloor > 0f)
            {
                float cost = a.PsyfocusCost(target);
                if (cost > float.Epsilon && pe.CurrentPsyfocus - cost - PsycastUtility.TotalPsyfocusCostOfQueuedPsycasts(pawn) < focusFloor - Pawn_PsychicEntropyTracker.PsyfocusCostTolerance) return false;
            }
            return true;
        }

        /// <summary>Neural heat alone keeps this psycast from being cast now: the player's heat limit (Max heat), or the
        /// game's own maximum where the ability's system can tell (AIAbility.CanCastIgnoringHeat). Everything else the
        /// driver's ready check asks still holds: claimed or on autocast, and for the player the other limits.</summary>
        internal static bool HeatBlocked(AIAbility a, bool player)
        {
            if (!a.IsPsycast || a.HeatGain <= float.Epsilon) return false;
            if (player ? !PlayerAllowed(a.Pawn, a) : !AbilityAIHooks.Allowed(a.Pawn, a)) return false;
            bool castable = a.CanCastNow;
            if (!castable && !a.CanCastIgnoringHeat) return false;
            if (!player) return !castable;
            if (!PsycastWithinLimits(a, LocalTargetInfo.Invalid, true)) return false;
            return !castable || !PsycastWithinLimits(a, LocalTargetInfo.Invalid);
        }

        /// <summary>Who decides what the AI may cast for a pawn.</summary>
        public enum Control
        {
            /// <summary>The AI leaves this pawn alone.</summary>
            None,
            /// <summary>The AI's own judgement: other factions' pawns, wild animals, and with the setting on, the
            /// player's pawns in a mental break. Abilities the hooks claim (or all, with Unclaimed).</summary>
            NPC,
            /// <summary>The player's own pawn: only abilities the player set to autocast, under the player rules.</summary>
            Player,
        }

        /// <summary>Whether and how the AI acts for this pawn, by the settings. Every pawn of the player's only for
        /// abilities the player set to autocast; prisoners never. Pawns that can't be drafted (most animals) only get
        /// the menu for abilities with a worker that runs undrafted.</summary>
        public static Control ControlOf(Pawn pawn)
        {
            if (pawn.IsPrisoner || AbilityAIPerspectiveShift.Controlled(pawn)) return Control.None;
            if (pawn.Faction != null && pawn.Faction.IsPlayer)
            {
                // A break takes the pawn out of the player's hands, and with it the player's choices: see BreakCasting.
                // Among the per-pawn settings that one alone decides for the player's pawns; the Hostiles, NonHostiles,
                // Animals and Mechs boxes are about everyone else's.
                if (pawn.InMentalState) return AbilityAISettings.BreakCasting ? Control.NPC : Control.None;
                // In a lord: forming a caravan, roped, in a ritual. A constant-tree job interrupts whatever they are
                // doing, so leave them to it
                if (pawn.GetLord() != null) return Control.None;
                return AbilityAISettings.PlayerAutocast && AbilityAIAutocast.HasAny(pawn) ? Control.Player : Control.None;
            }
            return Covered(pawn) ? Control.NPC : Control.None;
        }

        /// <summary>Whether the NPC rules act for this kind of pawn at all, by the settings. Only for pawns that aren't
        /// the player's (ControlOf decides for those) and aren't prisoners.</summary>
        public static bool Covered(Pawn pawn)
        {
            if (pawn.Faction != null && pawn.Faction.IsPlayer) return false;
            if (pawn.IsPrisoner) return false;
            if (pawn.RaceProps.IsMechanoid) return AbilityAISettings.Mechs;
            if (pawn.RaceProps.Animal) return AbilityAISettings.Animals;
            return pawn.HostileTo(Faction.OfPlayer) ? AbilityAISettings.Hostiles : AbilityAISettings.NonHostiles;
        }

        /// <summary>Awake, standing, not on fire, not drafted, not stunned, not already casting, and not in a mental
        /// state other than an aggressive one or panic (a fleeing pawn may still blink away).</summary>
        public static bool CanActNow(Pawn pawn)
        {
            if (!pawn.Spawned || pawn.Dead || pawn.Downed || !pawn.Awake() || pawn.IsBurning()) return false;
            if (pawn.Drafted) return false;
            if (pawn.InMentalState && !pawn.InAggroMentalState && pawn.MentalStateDef != MentalStateDefOf.PanicFlee) return false;
            if (AIAbilitySources.IsCasting(pawn)) return false;
            if (pawn.stances?.stunner?.Stunned == true) return false;
            return true;
        }

        /// <summary>The player rules: awake, standing, not on fire, not in a mental state, not casting or stunned.
        /// Drafted: only while standing still in position or shooting, never during an ordered move (the pawn's own
        /// Full-mode walk into range excepted). Undrafted (with UndraftedAutocast on): not lying down, not carrying
        /// anything, and only interrupting a fight, or a job that may be casually interrupted and that the player
        /// didn't order. The driver then picks the set of workers by what the pawn is doing (PlayerSet).</summary>
        public static bool CanActNowPlayer(Pawn pawn)
        {
            states.TryGetValue(pawn, out var state);
            return CanActNowPlayer(pawn, state);
        }

        private static bool CanActNowPlayer(Pawn pawn, PawnState state)
        {
            if (!pawn.Spawned || pawn.Dead || pawn.Downed || !pawn.Awake() || pawn.IsBurning()) return false;
            if (pawn.InMentalState || AIAbilitySources.IsCasting(pawn)) return false;
            if (pawn.stances?.stunner?.Stunned == true) return false;
            Job cur = pawn.CurJob;
            if (!pawn.Drafted)
            {
                if (!AbilityAISettings.UndraftedAutocast) return false;
                // In bed, resting, or carrying someone to one: the cast would get them up or drop what they hold
                if (pawn.GetPosture() != PawnPosture.Standing || pawn.carryTracker?.CarriedThing != null) return false;
                if (cur == null) return true;
                // Fighting back (a hostility response, an animal defending itself or released on a target): attack
                // jobs can't be casually interrupted, but the cast is part of the fight, and TryGiveJob queues the
                // attack to resume after it. A tame predator's hunt likewise, though Evaluate then tries its whileHunting
                // rules alone: vanilla never lets anything casually break a hunt.
                if (IsResumable(cur)) return true;
                // A constant-tree job ends the current one: never surgery, a bill, or anything the player ordered,
                // nor a job on the player's do-not-interrupt list (meals, recreation, gatherings by default)
                return !cur.playerForced && cur.def.casualInterruptible && !AbilityAIBlockedJobs.IsBlocked(cur.def);
            }
            // Our own walk into range (Full mode) is a move, but casting from it is what it is for
            if (state != null && state.approachJobId >= 0 && cur != null && cur.loadID == state.approachJobId) return true;
            // A melee attack order is a move too, but a leap at its target only shortens it (Evaluate tries nothing else)
            if (IsCharging(pawn)) return true;
            // Search and Destroy's walks and attacks are its AI's, not the player's: a cast may break in as for an NPC
            if (AbilityAISearchAndDestroy.MayBreakIn(pawn, cur)) return true;
            if (pawn.pather != null && pawn.pather.Moving) return false;
            JobDef job = cur?.def;
            return job == null || job == JobDefOf.Wait_Combat || job == JobDefOf.Wait || job == JobDefOf.Wait_MaintainPosture
                || job == JobDefOf.AttackStatic;
        }

        private static bool IsFightJob(JobDef def) => def == JobDefOf.AttackStatic || def == JobDefOf.AttackMelee;

        // The player's own order only: another mod's AI (CAI's auto-control) starts melee attacks for drafted pawns too
        private static bool IsCharging(Pawn pawn) =>
            AbilityAISettings.ChargeGapClose && pawn.Drafted && pawn.CurJob != null && pawn.CurJob.def == JobDefOf.AttackMelee
            && pawn.CurJob.playerForced;

        private static Pawn ChargeTargetOf(Pawn pawn) =>
            pawn.CurJob.targetA.Thing is Pawn p && p.Spawned && p.Map == pawn.Map && !p.Dead && !p.Downed ? p : null;

        private static bool ChargeRule(AbilityAIExtension ext) =>
            ext.Worker is AbilityAIWorker_Movement && (ext.modes & AbilityAIMoveModes.GapClose) != 0;

        // Jobs a cast may break into and that go on after it. A hunt only while it is a chase: once the prey is dead the
        // job's target is the corpse and the hunter is eating.
        private static bool IsResumable(Job job) =>
            IsFightJob(job.def) || (job.def == JobDefOf.PredatorHunt && job.targetA.Thing is Pawn);

        /// <summary>Whether an undrafted player pawn should keep the quick 30-tick check: it fights back
        /// (FightsUndrafted) and is in a fight by InCombat's undrafted meaning, or it is fleeing. A pawn that doesn't
        /// fight back never uses combat abilities undrafted, so being hurt alone doesn't count. A handful of field
        /// reads, no allocation: it runs every time vanilla asks the constant think tree, before the interval check.
        /// The undrafted InCombat test minus the melee-attacker scan, which the recent-harm ticks already cover.</summary>
        private static bool UndraftedNeedsQuickCheck(Pawn pawn, int tick)
        {
            // No PanicFlee test: a pawn in a mental state is never under the player rules (ControlOf)
            var job = pawn.CurJob;
            if (job != null && (job.def == JobDefOf.Flee || job.def == JobDefOf.FleeAndCower)) return true;
            var mind = pawn.mindState;
            bool recent = mind != null && (tick - mind.lastHarmTick < AbilityAIContext.RecentTicks
                || tick - mind.lastAttackTargetTick < AbilityAIContext.RecentTicks
                || (mind.lastRangedHarmTick > 0 && tick - mind.lastRangedHarmTick < AbilityAIContext.RecentTicks));
            if (job != null && job.exitMapOnArrival && recent) return true;
            if (!FightsUndrafted(pawn)) return false;
            // A hunt: at the slow interval a leap at the prey would come after the chase is over
            return recent || (job != null && IsResumable(job)) || (mind != null && mind.enemyTarget != null);
        }

        /// <summary>Whether an NPC waiting out NpcIdleIntervalTicks has met a fight: the fields InCombat reads without
        /// building the enemy list, plus the jobs a fight or a hunt puts it on. Runs every time vanilla asks the
        /// constant think tree while the pawn waits, so field reads only. A fight the pawn has not noticed yet
        /// (no target, not hit) is found at the end of the wait, at most NpcIdleIntervalTicks later.</summary>
        private static bool NpcNeedsQuickCheck(Pawn pawn, int tick)
        {
            var mind = pawn.mindState;
            if (mind == null) return true;
            if (mind.enemyTarget != null || mind.meleeThreat != null || pawn.InMentalState) return true;
            if (tick - mind.lastHarmTick < AbilityAIContext.RecentTicks || tick - mind.lastAttackTargetTick < AbilityAIContext.RecentTicks
                || (mind.lastRangedHarmTick > 0 && tick - mind.lastRangedHarmTick < AbilityAIContext.RecentTicks)) return true;
            JobDef job = pawn.CurJobDef;
            // Engaged also with no job: another mod's pawn can be in a fight between its jobs
            return (job != null && (job == JobDefOf.Wait_Combat || job == JobDefOf.AttackMelee || job == JobDefOf.AttackStatic
                || job == JobDefOf.PredatorHunt || job == JobDefOf.Flee || job == JobDefOf.FleeAndCower
                || AbilityAICombatAI.IsCoverJob(job) || AbilityAIUtility.WalksAtEnemy(pawn))) || AbilityAIHooks.Engaged(pawn);
        }

        /// <summary>Whether this player pawn fights back while undrafted: a colonist or colony subhuman with the
        /// hostility response set to Attack, or a tame animal (no hostility response of its own; it defends itself
        /// and its master, or attacks when released). Colony mechs undrafted have no response to set and don't.</summary>
        internal static bool FightsUndrafted(Pawn pawn)
        {
            var ps = pawn.playerSettings;
            if (ps != null && ps.UsesConfigurableHostilityResponse) return ps.hostilityResponse == HostilityResponseMode.Attack;
            return pawn.RaceProps.Animal || pawn.drafter == null;
        }

        /// <summary>The widest set this player pawn could ever use undrafted, whatever is happening right now: every
        /// worker if it fights back, else the fleeing set (anyone may end up fleeing).</summary>
        internal static PlayerSet UndraftedReach(Pawn pawn) => FightsUndrafted(pawn) ? PlayerSet.All : PlayerSet.Fleeing;

        // The set for the pawn in ctx now, undrafted: every worker while it fights back (fighting by InCombat's
        // undrafted meaning: a hostile target, or attacked or hurt in the last 10 s; an enemy elsewhere on the map
        // doesn't count), hunts or is on a melee job (only whileHunting or gapCloseJobTarget rules then pass
        // CombatAllows), the fleeing set while it runs, else the safe set
        private static PlayerSet UndraftedSetNow(Pawn pawn)
        {
            if (FightsUndrafted(pawn) && (ctx.InCombat || ctx.Prey != null || ctx.MeleeJobTarget != null)) return PlayerSet.All;
            return AbilityAIUtility.IsFleeing(ctx) ? PlayerSet.Fleeing : PlayerSet.Safe;
        }

        internal static bool InSet(AbilityAIWorker worker, PlayerSet set)
        {
            switch (set)
            {
                case PlayerSet.All: return true;
                case PlayerSet.Fleeing: return worker.WorksFleeing;
                default: return worker.WorksUndrafted;
            }
        }

        // The player's own pawn: their mode counts as the claim, but a hook can still veto (an item bound to someone else)
        private static bool PlayerAllowed(Pawn pawn, AIAbility a)
        {
            return AbilityAIAutocast.ModeFor(pawn, a.Def) != AbilityAIAutocastMode.Off && !a.PlayerAutocastElsewhere
                && AbilityAIHooks.NotVetoed(pawn, a);
        }

        /// <summary>Whether this mod is the one that decides when this pawn casts this ability: the AI is on, the
        /// ability has a working extension, the settings cover the pawn and a hook (or Unclaimed, or the player's
        /// autocast mode) lets it through. Independent of the moment: an ability on cooldown or held back by
        /// reserveCharges is still ours. Public so a host's own fallback AI can step aside for the same abilities.
        /// The player's pawns undrafted only with that setting on and when the ability has a worker the pawn could
        /// use undrafted (UndraftedReach: every worker for one that fights back, else the safe and fleeing ones):
        /// otherwise the driver never casts it for them, so whatever vanilla or the host would do is left alone.</summary>
        public static bool Handles(Pawn pawn, Ability ability)
        {
            // The cheap tests before the wrapper lookup: vanilla's stand-down asks this for every ready aiCanUse ability
            if (!AbilityAISettings.Enabled || pawn == null || ability?.def == null) return false;
            if (!HasWorker(ability.def, PlayerSet.All)) return false;
            return Handles(pawn, VanillaAIAbility.Of(ability));
        }

        /// <summary>Handles for an ability of any system. A compat assembly asks it before letting the ability's own
        /// AI cast (VEF's autocast through Pawn.TryGetAttackVerb), so the two never both cast it.</summary>
        public static bool Handles(Pawn pawn, AIAbility ability)
        {
            if (!AbilityAISettings.Enabled || pawn == null || ability?.Def == null) return false;
            if (!HasWorker(ability.Def, PlayerSet.All)) return false;
            switch (ControlOf(pawn))
            {
                // Only a rule the driver casts from: a Recast rule is the player's alone, so an NPC's own AI keeps it
                // A single-use item the settings keep from NPCs goes back to vanilla's own trigger (the low-shield pack)
                case Control.NPC: return HasDriverWorker(ability.Def) && (AbilityAISettings.NpcSingleUseItems || !ability.SingleUse)
                    && AbilityAIHooks.Allowed(pawn, ability);
                case Control.Player:
                    if (!PlayerAllowed(pawn, ability)) return false;
                    return pawn.Drafted || (AbilityAISettings.UndraftedAutocast && HasWorker(ability.Def, UndraftedReach(pawn)));
                default: return false;
            }
        }

        /// <summary>A cast this AI started is running: the current job casts an ability and came from the constant
        /// tree's root, which vanilla never issues a job from. warmupTicksLeft as IAIAbilitySource.TryGetRunningCast.</summary>
        internal static bool IsOwnCast(Pawn pawn, out int warmupTicksLeft)
        {
            warmupTicksLeft = -1;
            Job cur = pawn.CurJob;
            if (cur == null) return false;
            bool ours = cur.jobGiver != null && cur.jobGiver == pawn.thinker?.ConstantThinkTree?.thinkRoot;
            if (!ours && !(states.TryGetValue(pawn, out PawnState s) && s.ownerJobId == cur.loadID)) return false;
            return AIAbilitySources.TryGetRunningCast(pawn, out _, out warmupTicksLeft);
        }

        /// <summary>Whether every other AI (vanilla's through Ability.AICanTargetNow, or a host's own fallback) should
        /// leave this pawn and ability alone: whenever Handles is true, and for the player's own pawns (not prisoners)
        /// whenever the ability has a working extension at all, whatever its autocast mode, unless a hook vetoes it for
        /// that pawn (the veto hands it back to vanilla or the host's fallback). The
        /// player's pawns then only cast an ability this mod has rules for when the player set it to autocast; turning
        /// off Enabled or PlayerAutocast hands them back to vanilla. A pawn in a mental break is out of the player's
        /// hands, so for it only Handles counts: vanilla keeps the break unless BreakCasting has this mod take it
        /// over. Our driver never asks this, so it never stands itself down.</summary>
        public static bool OthersStandDown(Pawn pawn, Ability ability)
        {
            if (!AbilityAISettings.Enabled || pawn == null || ability?.def == null) return false;
            // The pawn Perspective Shift has under direct control gets vanilla's own triggers back, as without this mod
            if (AbilityAIPerspectiveShift.Controlled(pawn)) return false;
            // A host's veto hands the ability back to vanilla or the host's own fallback (HasWorker first: it is the
            // cheap test)
            if (AbilityAISettings.PlayerAutocast && pawn.Faction != null && pawn.Faction.IsPlayer && !pawn.IsPrisoner
                && !pawn.InMentalState)
                return HasWorker(ability.def, PlayerSet.All) && AbilityAIHooks.NotVetoed(pawn, ability);
            return Handles(pawn, ability);
        }

        private static bool HasDriverWorker(Def def)
        {
            var exts = def.modExtensions;
            if (exts == null) return false;
            for (int i = 0; i < exts.Count; i++)
                if (exts[i] is AbilityAIExtension ext && ext.Worker != null && ext.Worker.DriverCasts) return true;
            return false;
        }

        /// <summary>Any of its extensions has a working worker (TryGiveJob tries them all) in the given set.</summary>
        internal static bool HasWorker(Def def, PlayerSet set)
        {
            var exts = def.modExtensions;
            if (exts == null) return false;
            for (int i = 0; i < exts.Count; i++)
                if (exts[i] is AbilityAIExtension ext && ext.Worker != null && InSet(ext.Worker, set)) return true;
            return false;
        }

        /// <summary>Every vanilla check a player's cast would pass, minus aiCanUse (see the file header), plus each
        /// effect comp's AI veto. Workers call it on each target they consider; it is also run once more on the
        /// target they return.</summary>
        public static bool Valid(Ability ability, LocalTargetInfo target) => Valid(VanillaAIAbility.Of(ability), target);

        public static bool Valid(AIAbility ability, LocalTargetInfo target) => !ClaimedByMate(ability, target) && ability.Valid(target);

        /// <summary>Valid, short of the verb's own check (range, line of sight, reachability; it repeats the comps'
        /// Valid). For targets the pawn means to walk into range of. The player-caster comp rules (CompAllowsTarget)
        /// apply only while TryGiveJob is evaluating a pawn under Control.Player; called from anywhere else, every
        /// comp's own AICanTargetNow decides.</summary>
        public static bool ValidIgnoringRange(Ability ability, LocalTargetInfo target) => ValidIgnoringRange(VanillaAIAbility.Of(ability), target);

        public static bool ValidIgnoringRange(AIAbility ability, LocalTargetInfo target) => !ClaimedByMate(ability, target) && ability.ValidIgnoringRange(target);

        private static bool ClaimedByMate(AIAbility ability, LocalTargetInfo target)
        {
            if (exclusiveDef == null || !evaluating || ability.Def != exclusiveDef || !target.IsValid) return false;
            if (!claimsBuilt) BuildClaims(ctx.pawn);
            for (int i = 0; i < claims.Count; i++)
            {
                if (claims[i].def != exclusiveDef) continue;
                LocalTargetInfo c = claims[i].target;
                // A location-targeted cast at a pawn aims at its cell: compare cells unless both name a thing
                if (c.HasThing && target.HasThing ? c.Thing == target.Thing : c.Cell == target.Cell) return true;
            }
            return false;
        }

        /// <summary>A faction-mate of the pawn being evaluated is casting def (in warmup, or walking into range to) at a
        /// target within distance of centre. For coveredBy: a cast still in warmup has put nothing on the ground yet, so
        /// without this every caster that looks before it lands picks the same spot (run 3 of build 0179: 7 Bramble
        /// maze casts on one spot within 2 s). False outside an evaluation.</summary>
        internal static bool MateCastingNear(Def def, IntVec3 centre, float distance)
        {
            if (!evaluating) return false;
            if (!claimsBuilt) BuildClaims(ctx.pawn);
            float r2 = distance * distance;
            for (int i = 0; i < claims.Count; i++)
                if (claims[i].def == def && (claims[i].target.Cell - centre).LengthHorizontalSquared <= r2) return true;
            return false;
        }

        /// <summary>The cells of every faction-mate's cast of def under way (as MateCastingNear) within distance of centre,
        /// added to into; how many. For Deploy, which counts them against AbilityAISettings.MaxDeployedNear and keeps
        /// its own cell clear of them.</summary>
        internal static int MateCastCellsNear(Def def, IntVec3 centre, float distance, List<IntVec3> into)
        {
            if (!evaluating) return 0;
            if (!claimsBuilt) BuildClaims(ctx.pawn);
            float r2 = distance * distance;
            int n = 0;
            for (int i = 0; i < claims.Count; i++)
            {
                IntVec3 c = claims[i].target.Cell;
                if (claims[i].def != def || (c - centre).LengthHorizontalSquared > r2) continue;
                into.Add(c);
                n++;
            }
            return n;
        }

        // Cost: one pass over the faction's spawned pawns, a job def test each (the sources answer from it first)
        private static void BuildClaims(Pawn pawn)
        {
            claimsBuilt = true;
            if (pawn.Faction == null) return;
            var mates = pawn.Map.mapPawns.SpawnedPawnsInFaction(pawn.Faction);
            for (int i = 0; i < mates.Count; i++)
            {
                Pawn p = mates[i];
                if (p == pawn) continue;
                Job cur = p.CurJob;
                if (cur == null) continue;
                // Both vanilla's and VEF's cast jobs carry the target as targetA
                if (AIAbilitySources.TryGetRunningCast(p, out AIAbility running, out _))
                {
                    if (cur.targetA.IsValid) claims.Add(new Claim { def = running.Def, target = cur.targetA });
                }
                else if (states.TryGetValue(p, out PawnState s) && s.approachDef != null && cur.loadID == s.approachJobId)
                    claims.Add(new Claim { def = s.approachDef, target = s.approachGoal });
            }
        }

        internal static Job TryGiveJob(Pawn pawn, Control control)
        {
            if (evaluating) return null;
            try
            {
                Job job = Evaluate(pawn, control);
                if (job == null && whyNot != null && whyNot.Length > 0) LogWhyNot(pawn, control);
                return job;
            }
            finally
            {
                // The postfix catches a throw: a buffer left set would be logged under the next pawn's name
                whyNot = null;
                noLinkWhy = null;
            }
        }

        private static void LogWhyNot(Pawn pawn, Control control)
        {
            int tick = Find.TickManager.TicksGame;
            var state = states.GetValue(pawn, _ => new PawnState());
            state.nextWhyNotTick = tick + WhyNotIntervalTicks;
            string text = whyNot.ToString();
            if (text == state.lastWhyNot && tick < state.lastWhyNotTick + WhyNotRepeatTicks) return;
            state.lastWhyNot = text;
            state.lastWhyNotTick = tick;
            string who = control == Control.Player ? (pawn.Drafted ? "player, drafted" : "player, undrafted")
                : pawn.HostileTo(Faction.OfPlayer) ? "hostile NPC" : "friendly NPC";
            Log.Message($"[Ability AI] {pawn.LabelShort} ({who}) casts nothing: {text}");
        }

        // LocalTargetInfo.ToString() prints the load id (Thing_Human763), which nobody reading the log can match to a pawn
        private static string TargetLabel(LocalTargetInfo target) =>
            target.HasThing ? target.Thing.LabelShort : target.Cell.ToString();

        private static void WhyNot(AIAbility a, AbilityAIExtension ext, string reason)
        {
            if (whyNot == null) return;
            if (whyNot.Length > 0) whyNot.Append("; ");
            if (a != null)
            {
                whyNot.Append(a.Label);
                if (ext != null) whyNot.Append(" (").Append(ext.Worker != null ? ext.Worker.GetType().Name : ext.workerClass?.Name).Append(')');
                whyNot.Append(": ");
            }
            whyNot.Append(reason);
        }

        // The first of the ready checks in Evaluate that failed, in the same order
        private static string NotReadyWhy(Pawn pawn, AIAbility a, PawnState state, int tick, bool player)
        {
            if (!a.CanCastNow) return a.NotReadyReason;
            if (state.abilityNext != null && state.abilityNext.TryGetValue(a.Def, out int next) && tick < next)
                return $"waiting out its minGapSeconds ({(next - tick) / 60f:0.#} s)";
            if (player)
            {
                if (AbilityAIAutocast.ModeFor(pawn, a.Def) == AbilityAIAutocastMode.Off) return "autocast is off";
                if (a.PlayerAutocastElsewhere) return "Better Autocasting decides it";
                if (!AbilityAIHooks.NotVetoed(pawn, a)) return "a hook vetoed it";
                return "over this pawn's autocast limits";
            }
            if (!AbilityAIHooks.NotVetoed(pawn, a)) return "a hook vetoed it";
            return "no mod claims it and \"Also use abilities no mod claims\" is off";
        }

        // The first of CanActNow's or CanActNowPlayer's checks that failed, roughly in their order
        private static string CantActWhy(Pawn pawn, bool player)
        {
            if (!pawn.Spawned || pawn.Dead) return "not on the map";
            if (pawn.Downed) return "downed";
            if (!pawn.Awake()) return "asleep";
            if (pawn.IsBurning()) return "on fire";
            if (pawn.stances?.stunner?.Stunned == true) return "stunned";
            if (AIAbilitySources.IsCasting(pawn)) return "already casting";
            if (!player)
                return pawn.Drafted ? "drafted" : $"in a mental state ({pawn.MentalStateDef?.defName})";
            if (pawn.InMentalState) return $"in a mental state ({pawn.MentalStateDef.defName})";
            if (pawn.Drafted && !AbilityAISettings.SearchAndDestroyCasts && pawn.CurJob?.playerForced != true && AbilityAISearchAndDestroy.On(pawn))
                return "on Search and Destroy, and casting while it moves or attacks is off";
            if (pawn.Drafted && AbilityAISettings.ChargeGapClose && pawn.CurJob?.def == JobDefOf.AttackMelee && !pawn.CurJob.playerForced)
                return "on a melee attack the player didn't order";
            if (pawn.Drafted)
                return AbilityAISettings.ChargeGapClose ? "moving, or on a drafted order other than holding, shooting or a melee attack"
                    : "moving, or on a drafted order other than holding or shooting";
            if (!AbilityAISettings.UndraftedAutocast) return "undrafted casting is off";
            if (pawn.GetPosture() != PawnPosture.Standing) return "lying down";
            if (pawn.carryTracker?.CarriedThing != null) return "carrying something";
            return $"busy with a job it shouldn't drop ({pawn.CurJob?.def.defName})";
        }

        private static Job Evaluate(Pawn pawn, Control control)
        {
            int tick = Find.TickManager.TicksGame;
            var state = states.GetValue(pawn, _ => new PawnState());
            bool player = control == Control.Player;
            // A walk into range just ended (arrived, timed out, or cut short): look again now rather than up to 30
            // ticks later, before vanilla's own positioning walks the pawn back out
            if (state.approachJobId >= 0 && pawn.CurJob?.loadID != state.approachJobId)
            {
                state.approachJobId = -1;
                state.approachAbility = null;
                state.approachExpected = 0;
                state.approachDef = null;
                state.approachGoal = LocalTargetInfo.Invalid;
                state.nextEvalTick = tick;
            }
            if (state.home.IsValid) CheckHome(pawn, state, player);
            // A Full walk is over and nothing has sent the pawn back yet: unless it casts now, it heads home
            bool returnDue = state.home.IsValid && state.approachJobId < 0 && state.returnJobId < 0;
            // Undrafted player pawns with nothing combat-related going on are checked at the slow interval; the
            // moment they are drafted, start fighting back or flee, the wait is cut short
            bool quick = !player || pawn.Drafted || UndraftedNeedsQuickCheck(pawn, tick);
            if (quick && state.slowEval)
            {
                state.slowEval = false;
                if (state.nextEvalTick > tick) state.nextEvalTick = tick;
            }
            if (state.npcIdle && (player || NpcNeedsQuickCheck(pawn, tick)))
            {
                state.npcIdle = false;
                if (state.nextEvalTick > tick) state.nextEvalTick = tick;
            }
            if (state.queuedCastJobId >= 0)
            {
                if (pawn.CurJob?.loadID != state.queuedCastJobId && AbilityAIZoneWork.JobPending(pawn, state.queuedCastJobId)) return null;
                state.queuedCastJobId = -1;
            }
            // The Word a group link was cast for goes the moment the link is up, whatever the intervals
            bool linkDue = LinkWordDue(pawn, state);
            if (!linkDue)
            {
                if (tick < state.nextEvalTick) return null;
                if (tick < state.nextCastTick) return returnDue ? ReturnOrOffer(pawn, state) : null;
            }
            int interval = quick ? EvalIntervalTicks : Math.Max(EvalIntervalTicks, AbilityAISettings.UndraftedIntervalTicks);
            state.slowEval = interval > EvalIntervalTicks;
            state.nextEvalTick = tick + interval;
            state.npcIdle = false;
            whyNot = AbilityAISettings.DebugLog && Prefs.DevMode && tick >= state.nextWhyNotTick ? whyNotBuffer.Clear() : null;
            if (player ? !CanActNowPlayer(pawn, state) : !CanActNow(pawn))
            {
                if (whyNot != null) WhyNot(null, null, CantActWhy(pawn, player));
                return null;
            }
            bool drafted = pawn.Drafted;

            evaluating = true;
            ctx.Begin(pawn, tick, state.approachJobId >= 0 ? state.approachAbility : null, state.approachExpected, player && drafted);
            ctx.SlowCheck = state.slowEval;
            try
            {
                // Only now, past the interval checks: a pawn that isn't due pays no wrapper lookups
                var abilities = collected;
                AIAbilitySources.Collect(pawn, abilities);
                // The state isn't saved: a barrier an NPC had up when the game was saved is taken on at its first check
                if (!state.barrierLooked)
                {
                    state.barrierLooked = true;
                    if (!player && AbilityAIBarrier.Any && state.barrierHediff == null) AdoptBarrier(pawn, state, abilities, tick);
                }
                curSet = player && !drafted ? UndraftedSetNow(pawn) : PlayerSet.All;
                curPlayer = player;
                // An undrafted player pawn on a hunt is only interrupted for a whileHunting rule (see CanActNowPlayer)
                bool huntOnly = player && !drafted && pawn.CurJob != null && pawn.CurJob.def == JobDefOf.PredatorHunt;
                bool charging = player && IsCharging(pawn);
                if (charging)
                {
                    ctx.Charging = true;
                    ctx.ChargeTarget = ChargeTargetOf(pawn);
                    // A downed pawn or a building is still a target for a gapCloseJobTarget rule
                    if (ctx.ChargeTarget == null && ctx.MeleeJobTarget == null)
                    {
                        WhyNot(null, null, "on a melee order at nothing a leap could reach");
                        return null;
                    }
                }
                // Only extensions with an npc or friendlyNpc block care, but the hostility test is once per evaluation
                var role = player ? AbilityAIRole.Player
                    : pawn.HostileTo(Faction.OfPlayer) ? AbilityAIRole.Npc : AbilityAIRole.FriendlyNpc;
                // Past the intervals only for the Word: a follow-up that came to nothing leaves the rest to the next
                // check, so the gap after the link's cast holds
                if (linkDue) return LinkFollowUp(pawn, state, abilities, tick, player);

                // Ready abilities with a worker, highest priority first (insertion sort: a pawn holds a handful). An
                // ability with several extensions is a candidate once per extension.
                candidates.Clear();
                // A rule that works outside a fight, candidate or not (on cooldown, short of charges, wrong light): the
                // NPC idle wait below would hold it back once it comes ready
                bool outOfFightRule = false;
                for (int i = 0; i < abilities.Count; i++)
                {
                    AIAbility a = abilities[i];
                    var exts = a.Def.modExtensions;
                    if (exts == null) continue;
                    bool checkedReady = false, ready = false;
                    for (int j = 0; j < exts.Count; j++)
                    {
                        if (!(exts[j] is AbilityAIExtension rule)) continue;
                        var ext = rule.For(role);
                        if (ext.Worker == null)
                        {
                            if (whyNot != null) WhyNot(a, ext, ext.enabled ? "its worker class is missing" : $"rule is off for {role}");
                            continue;
                        }
                        // Recast is Basic work (AbilityAIRecastWork), not a cast from the constant tree
                        if (!ext.Worker.DriverCasts) continue;
                        if (ext.npcGate != AbilityAINpcGate.None && !AbilityAINpcGates.Allows(ext.npcGate, role))
                        {
                            if (whyNot != null) WhyNot(a, ext, AbilityAINpcGates.Why(ext.npcGate, role));
                            continue;
                        }
                        if (ext.setting != AbilityAISwitch.None && !AbilityAISwitches.On(ext.setting))
                        {
                            if (whyNot != null) WhyNot(a, ext, AbilityAISwitches.Why(ext.setting));
                            continue;
                        }
                        if (!player && !AbilityAISettings.NpcSingleUseItems && a.SingleUse)
                        {
                            WhyNot(a, ext, "single-use items are off for other factions (NpcSingleUseItems)");
                            break;
                        }
                        // A vent is only tried after another rule that heat held back found a target, so it never
                        // needs the quick check on its own: the held-back rule's mode decides the NPC idle wait
                        if (ext.Worker.Combat != AbilityAICombat.InCombat && !ext.heatVent) outOfFightRule = true;
                        if (huntOnly && !ext.whileHunting)
                        {
                            WhyNot(a, ext, "not used while hunting");
                            continue;
                        }
                        if (charging && !ChargeRule(ext))
                        {
                            WhyNot(a, ext, "only gap-close rules run during a melee order");
                            continue;
                        }
                        if (!InSet(ext.Worker, curSet))
                        {
                            WhyNot(a, ext, curSet == PlayerSet.Fleeing ? "not used while fleeing" : "not used undrafted outside a fight");
                            continue;
                        }
                        if (!checkedReady)
                        {
                            checkedReady = true;
                            ready = a.CanCastNow
                                && (state.abilityNext == null || !state.abilityNext.TryGetValue(a.Def, out int next) || tick >= next)
                                && (player ? PlayerAllowed(pawn, a) && PsycastWithinLimits(a, LocalTargetInfo.Invalid) : AbilityAIHooks.Allowed(pawn, a));
                        }
                        if (!ready)
                        {
                            if (whyNot != null) WhyNot(a, null, NotReadyWhy(pawn, a, state, tick, player));
                            // Looked at again only if a heat vent is ready once every ability is through
                            if (AbilityAIHeat.Any) notReady.Add(a);
                            // The ability's later rules are never reached
                            for (int k = j + 1; k < exts.Count && !outOfFightRule; k++)
                                if (exts[k] is AbilityAIExtension later && later.For(role) is AbilityAIExtension lv && lv.Worker is AbilityAIWorker w
                                    && w.DriverCasts && w.Combat != AbilityAICombat.InCombat && !lv.heatVent)
                                    outOfFightRule = true;
                            break;
                        }
                        if (ext.reserveCharges > 0 && a.UsesCharges && a.RemainingCharges <= ext.reserveCharges)
                        {
                            WhyNot(a, ext, "keeping its last charges");
                            continue;
                        }
                        if (!CasterSuits(ext))
                        {
                            if (whyNot != null) WhyNot(a, ext, CasterSuitsWhy(ext));
                            continue;
                        }
                        var into = ext.heatVent ? vents : candidates;
                        int at = into.Count;
                        while (at > 0 && into[at - 1].ext.priority < ext.priority) at--;
                        into.Insert(at, new Candidate { ability = a, ext = ext });
                    }
                }
                if (candidates.Count == 0 && vents.Count == 0) return returnDue ? ReturnOrOffer(pawn, state) : null;

                // Every candidate refused for want of a fight and none got as far as a target search: an NPC then
                // waits NpcIdleIntervalTicks. A rule that works outside combat keeps the 30-tick check.
                bool waitingForFight = !player && !outOfFightRule;
                Job job = TryCandidates(candidates, pawn, state, tick, player, role, ref waitingForFight, null);
                if (job != null || Offered) return job;
                // Nothing cast: a vent, if heat is what kept something else from being cast just now
                if (vents.Count > 0)
                {
                    AIAbility blocked = notReady.Count > 0 ? HeatBlockedWithTarget(state, tick, player, role, huntOnly, charging) : null;
                    if (blocked != null)
                    {
                        bool unused = false;
                        job = TryCandidates(vents, pawn, state, tick, player, role, ref unused, blocked);
                        if (job != null || Offered) return job;
                    }
                    else if (whyNot != null) WhyNot(null, null, "its heat vents wait for a psycast heat holds back");
                }
                exclusiveDef = null;
                affectedCounted = false;
                if (waitingForFight && AbilityAISettings.NpcIdleIntervalTicks > EvalIntervalTicks)
                {
                    state.npcIdle = true;
                    state.nextEvalTick = tick + AbilityAISettings.NpcIdleIntervalTicks;
                    // An approach walk is for a pawn in a fight, which this one isn't
                    return null;
                }
                if (!player) return TryApproach(state, false);
                if (returnDue) return ReturnOrOffer(pawn, state);
                // Full walks are drafted only, one at a time, and not while the last one is still on its way back
                if (!drafted || charging || state.home.IsValid) return null;
                return TryApproach(state, true);
            }
            finally
            {
                ctx.End();
                candidates.Clear();
                vents.Clear();
                notReady.Clear();
                claims.Clear();
                claimsBuilt = false;
                exclusiveDef = null;
                affectedCounted = false;
                // The wrappers hold their pawns: don't keep them past the evaluation
                collected.Clear();
                curSet = PlayerSet.All;
                curPlayer = false;
                evaluating = false;
            }
        }

        // Tries each candidate's worker in order and returns the first cast made. ventFor: the psycast heat held back,
        // when these are heat vents (named in the dev log line). With Dynamic priority on, casts and offers are scored
        // instead (TryCandidatesScored); vents stay first-fit, as they only answer a psycast heat held back.
        private static Job TryCandidates(List<Candidate> list, Pawn pawn, PawnState state, int tick, bool player, AbilityAIRole role,
            ref bool waitingForFight, AIAbility ventFor)
        {
            if (AbilityAISettings.DynamicPriority && ventFor == null)
                return TryCandidatesScored(list, pawn, state, tick, player, role, ref waitingForFight);
            for (int i = 0; i < list.Count; i++)
            {
                AIAbility a = list[i].ability;
                var ext = list[i].ext;
                var worker = ext.Worker;
                if (!CombatAllows(worker))
                {
                    if (worker.Combat != AbilityAICombat.InCombat) waitingForFight = false;
                    WhyNot(a, ext, worker.Combat == AbilityAICombat.InCombat ? "not in combat" : "in combat");
                    continue;
                }
                waitingForFight = false;
                exclusiveDef = worker.Exclusive ? a.Def : null;
                affectedCounted = worker.CountsAffectedAroundCaster;
                ctx.CastAtPrey = false;
                ctx.TargetValue = -1f;
                ctx.NoTargetWhy = null;
                if (!worker.TryFindTarget(ctx, a, out LocalTargetInfo target, out LocalTargetInfo dest))
                {
                    WhyNot(a, ext, ctx.NoTargetWhy ?? "no target");
                    continue;
                }
                if (!dest.IsValid) dest = target;
                if (!Valid(a, target))
                {
                    if (whyNot != null) WhyNot(a, ext, $"the ability refused {TargetLabel(target)}");
                    continue;
                }
                if (player && !PsycastWithinLimits(a, target))
                {
                    if (whyNot != null) WhyNot(a, ext, $"over this pawn's autocast limits for {TargetLabel(target)}");
                    continue;
                }
                if (!Offering)
                {
                    Job cast = CastChosen(pawn, state, tick, player, role, a, ext, target, dest, ctx.CastAtPrey,
                        AbilityAIWorker_Barrier.LastCount, AbilityAIWorker_Barrier.LastRadius, ventFor);
                    if (cast != null) return cast;
                    continue;
                }
                // A Word of psycast (AbilityAIGroupLink): through a link only if everyone linked may take it; without one,
                // perhaps the pawn's Group link first, offered ahead of the Word alone
                if (AbilityAIGroupLink.Registered && AbilityAIGroupLink.IsWord(a.Def))
                {
                    if (AbilityAIGroupLink.LinkOf(pawn) != null)
                    {
                        if (!AbilityAIGroupLink.LinkedMayTake(ctx, pawn, a, ext, out Pawn refused))
                        {
                            if (whyNot != null) WhyNot(a, ext, $"{refused.LabelShort} is linked to it and mustn't be reached");
                            continue;
                        }
                    }
                    else if (FindLinkFirst(pawn, state, tick, player, role, a, ext, target, out AIAbility linker, out int linkCount))
                    {
                        // The Word alone is offered next, as the driver falls back to it when the link's job is refused
                        Offer(state, new AbilityAICandidate
                        {
                            kind = AbilityAICandidateKind.LinkFirst, ability = a, rule = ext, target = target, dest = dest,
                            priority = ext.priority, linker = linker, expected = linkCount, castAtPrey = ctx.CastAtPrey,
                        });
                    }
                }
                // No job yet: MakeCastJob may run another system's PreCast (VEF's), so it waits for Start
                bool barrier = worker is AbilityAIWorker_Barrier;
                Offer(state, new AbilityAICandidate
                {
                    kind = AbilityAICandidateKind.Cast, ability = a, rule = ext, target = target, dest = dest,
                    priority = ext.priority, castAtPrey = ctx.CastAtPrey, ventFor = ventFor,
                    barrierCount = barrier ? AbilityAIWorker_Barrier.LastCount : 0,
                    barrierRadius = barrier ? AbilityAIWorker_Barrier.LastRadius : 0f,
                });
                noLinkWhy = null;
                exclusiveDef = null;
                affectedCounted = false;
                if (OfferFull) return null;
            }
            return null;
        }

        // The first not-ready ability that heat alone holds back (HeatBlocked) and that one of its rules finds a target
        // for in this situation, by the same rule checks the ready ones went through. Its target search runs with
        // AIAbility.IgnoringHeat set, since a system's target checks may repeat the cost check. Only reached with a
        // heat vent ready and nothing else cast, so the extra searches are rare.
        private static AIAbility HeatBlockedWithTarget(PawnState state, int tick, bool player, AbilityAIRole role, bool huntOnly, bool charging)
        {
            for (int i = 0; i < notReady.Count; i++)
            {
                AIAbility a = notReady[i];
                if (state.abilityNext != null && state.abilityNext.TryGetValue(a.Def, out int next) && tick < next) continue;
                if (!HeatBlocked(a, player)) continue;
                var exts = a.Def.modExtensions;
                for (int j = 0; j < exts.Count; j++)
                {
                    if (!(exts[j] is AbilityAIExtension rule)) continue;
                    var ext = rule.For(role);
                    var worker = ext.Worker;
                    if (worker == null || !worker.DriverCasts || ext.heatVent) continue;
                    if (ext.npcGate != AbilityAINpcGate.None && !AbilityAINpcGates.Allows(ext.npcGate, role)) continue;
                    if (ext.setting != AbilityAISwitch.None && !AbilityAISwitches.On(ext.setting)) continue;
                    if ((huntOnly && !ext.whileHunting) || (charging && !ChargeRule(ext)) || !InSet(worker, curSet)) continue;
                    if (ext.reserveCharges > 0 && a.UsesCharges && a.RemainingCharges <= ext.reserveCharges) continue;
                    if (!CasterSuits(ext) || !CombatAllows(worker)) continue;
                    exclusiveDef = worker.Exclusive ? a.Def : null;
                    affectedCounted = worker.CountsAffectedAroundCaster;
                    ctx.CastAtPrey = false;
                    AIAbility.IgnoringHeat = true;
                    bool found;
                    try { found = worker.TryFindTarget(ctx, a, out _, out _); }
                    finally
                    {
                        AIAbility.IgnoringHeat = false;
                        exclusiveDef = null;
                        affectedCounted = false;
                        ctx.CastAtPrey = false;
                    }
                    if (found) return a;
                }
            }
            return null;
        }

        /// <summary>Barriers this AI is watching (TrackBarrier). Only a fast-path gate for BarrierCheck: a pawn destroyed
        /// with one up leaves it counted for the rest of the session, which costs one table lookup per constant-tree
        /// check.</summary>
        internal static int BarriersUp;

        private static void TrackBarrier(PawnState state, HediffDef hediff, int start, float radius, int tick)
        {
            if (state.barrierHediff == null) BarriersUp++;
            state.barrierHediff = hediff;
            state.barrierStart = start;
            state.barrierRadius = radius;
            state.barrierJobId = -1;
            state.barrierLowSince = -1;
            state.barrierNextCheck = tick + EvalIntervalTicks;
        }

        private static void ClearBarrier(PawnState state)
        {
            if (state.barrierHediff == null) return;
            state.barrierHediff = null;
            if (BarriersUp > 0) BarriersUp--;
        }

        // An NPC's barrier from before a load: nothing recorded the volley it was raised against, so the least that
        // raises one stands in for it
        private static void AdoptBarrier(Pawn pawn, PawnState state, List<AIAbility> abilities, int tick)
        {
            for (int i = 0; i < abilities.Count; i++)
            {
                var exts = abilities[i].Def.modExtensions;
                for (int j = 0; j < exts.Count; j++)
                {
                    if (!(exts[j] is AbilityAIExtension rule) || !(rule.Worker is AbilityAIWorker_Barrier) || !AbilityAIUtility.Has(pawn, rule.hediff)) continue;
                    TrackBarrier(state, rule.hediff, AbilityAISettings.BarrierMinShooters, AbilityAIUtility.Radius(abilities[i], rule), tick);
                    return;
                }
            }
        }

        /// <summary>Casts waiting on CheckWarmup. Only a fast-path gate for it: a pawn destroyed mid-warmup leaves it
        /// counted for the rest of the session, which costs one table lookup per constant-tree check.</summary>
        internal static int WarmupChecks;

        private static void WatchWarmup(PawnState state, AIAbility a, AbilityAIExtension ext, LocalTargetInfo target, Job cast)
        {
            if (!ext.avoidAllies && !ext.avoidBuildings)
            {
                if (state.warmupJobId >= 0) ClearWarmup(state);
                return;
            }
            if (state.warmupJobId < 0) WarmupChecks++;
            state.warmupJobId = cast.loadID;
            state.warmupAbility = a;
            state.warmupRule = ext;
            state.warmupTarget = target;
        }

        private static void ClearWarmup(PawnState state)
        {
            if (state.warmupJobId < 0) return;
            state.warmupJobId = -1;
            state.warmupAbility = null;
            state.warmupRule = null;
            state.warmupTarget = LocalTargetInfo.Invalid;
            if (WarmupChecks > 0) WarmupChecks--;
        }

        /// <summary>Called from the constant-tree postfix while any cast is watched (every 30 ticks, and whenever the
        /// tracker looks for a job, as CheckForJobOverride does, which then starts the next job itself): during the warmup
        /// of a cast this AI started, its rule's StillClear is asked where the target is now, and the cast ends if an
        /// ally or a friendly building has come into the way. The aim follows a moving target, so a cone or blast that
        /// was clear when chosen can swing onto a colonist. The cooldown and the cost are only spent when the cast
        /// goes off, so ending it costs nothing but the time.</summary>
        internal static void CheckWarmup(Pawn pawn)
        {
            if (evaluating || !states.TryGetValue(pawn, out PawnState state) || state.warmupJobId < 0) return;
            Job cur = pawn.CurJob;
            if (cur == null || cur.loadID != state.warmupJobId || !pawn.Spawned) { ClearWarmup(state); return; }
            // Still walking up, or past the warmup: nothing to stop yet, or nothing left to stop
            if (!AIAbilitySources.TryGetRunningCast(pawn, out _, out int warmupLeft) || warmupLeft <= 0) return;
            var worker = state.warmupRule.Worker;
            if (worker == null) return;
            int tick = Find.TickManager.TicksGame;
            bool clear;
            evaluating = true;
            ctx.Begin(pawn, tick, null, 0, ControlOf(pawn) == Control.Player && pawn.Drafted);
            try { clear = worker.StillClear(ctx, state.warmupAbility, state.warmupTarget); }
            finally
            {
                ctx.End();
                evaluating = false;
            }
            if (clear) return;
            if (AbilityAISettings.DebugLog && Prefs.DevMode)
                Log.Message($"[Ability AI] {pawn.LabelShort} stops casting {state.warmupAbility.Label} at {TargetLabel(state.warmupTarget)}: "
                    + "an ally or a friendly building came into the way during the warmup");
            ClearWarmup(state);
            // No new job from in here: this runs inside the tracker's own job search, which goes on to start one, or
            // failing that the interval tick does at its end (the queue first, so a Full walk's way back)
            pawn.jobs.EndCurrentJob(JobCondition.InterruptForced, startNewJob: false);
        }

        /// <summary>Called from the constant-tree postfix for every pawn while any barrier is watched, ahead of every
        /// reason the driver might not evaluate the pawn (a job from the constant tree, a lord, autocast switched off
        /// since), so a barrier the AI raised always comes down by its rule.</summary>
        internal static void BarrierCheck(Pawn pawn)
        {
            if (evaluating || !states.TryGetValue(pawn, out PawnState state) || state.barrierHediff == null) return;
            int tick = Find.TickManager.TicksGame;
            if (tick < state.barrierNextCheck) return;
            // Taken under direct control (Perspective Shift): the barrier is the player's now, to keep or drop
            if (AbilityAIPerspectiveShift.Controlled(pawn))
            {
                ClearBarrier(state);
                return;
            }
            // As the driver decided when it raised it: a colonist in a break run by the NPC rules isn't under the player's
            BarrierUpkeep(pawn, state, tick, ControlOf(pawn) == Control.Player);
        }

        // A barrier this AI raised (AbilityAIBarrier) comes down once fewer than BarrierDropFraction of BarrierMinShooters
        // (the count that raises one) have stayed for BarrierDropSeconds, or for the player's pawns at their heat limit.
        // Measured against the raise count rather than the volley it was raised against: a floor at or above the raise
        // count would let it drop at a count that raises it again on the next check (raised against 10, dropped at 4,
        // raised again at 4), each time paying the psyfocus and the heat. The hediff only appears once the warmup is over, so until then the cast job is what is waited on.
        private static void BarrierUpkeep(Pawn pawn, PawnState state, int tick, bool player)
        {
            state.barrierNextCheck = tick + EvalIntervalTicks;
            Hediff barrier = pawn.health?.hediffSet?.GetFirstHediffOfDef(state.barrierHediff);
            if (barrier == null)
            {
                if (state.barrierJobId >= 0 && pawn.CurJob != null && pawn.CurJob.loadID == state.barrierJobId) return;
                ClearBarrier(state);
                return;
            }
            state.barrierJobId = -1;
            // Not before its first tick: VPE's PostRemoved ends a sound only PostTick starts, and throws without it
            if (barrier.ageTicks == 0) return;
            string why = null;
            if (player && AbilityAIBarrier.AtHeatLimit(pawn)) why = "it reached its heat limit";
            else if (pawn.Spawned)
            {
                int count;
                evaluating = true;
                ctx.Begin(pawn, tick, null, 0, player && pawn.Drafted);
                try { count = AbilityAIBarrier.Threats(ctx, state.barrierRadius); }
                finally
                {
                    ctx.End();
                    evaluating = false;
                }
                float floor = AbilityAISettings.BarrierMinShooters * AbilityAISettings.BarrierDropFraction;
                if (count >= floor) state.barrierLowSince = -1;
                else if (state.barrierLowSince < 0) state.barrierLowSince = tick;
                else if (tick - state.barrierLowSince >= AbilityAISettings.BarrierDropTicks)
                    why = $"{count} shooters left (under {floor:0.#}; raised against {state.barrierStart})";
            }
            if (why == null) return;
            pawn.health.RemoveHediff(barrier);
            ClearBarrier(state);
            if (AbilityAISettings.DebugLog && Prefs.DevMode)
                Log.Message($"[Ability AI] {pawn.LabelShort} drops {barrier.LabelBase}: {why}");
        }

        /// <summary>A work walk has queued this cast job: the driver makes no cast job for the pawn until it has started
        /// (PawnState.queuedCastJobId).</summary>
        internal static void NoteQueuedCast(Pawn pawn, Job cast)
        {
            states.GetValue(pawn, _ => new PawnState()).queuedCastJobId = cast.loadID;
        }

        // What a player's pawn does after an autocast. Vanilla starts constant-tree jobs without resuming the current
        // one, so an attack would be lost: queue a copy to resume. After a Full walk, the walk back goes first and the
        // attack it was on before the walk after that.
        // The jobs queued are noted with the cast job (afterCast, afterCastJobId) for a jump: see TakeAfterLanding.
        private static void QueueAfterCast(Pawn pawn, PawnState state, bool castAtPrey, Job cast = null)
        {
            var queue = pawn.jobs.jobQueue;
            var noted = state.afterCast ?? (state.afterCast = new List<Job>());
            noted.Clear();
            state.afterCastJobId = cast?.loadID ?? -1;
            if (state.home.IsValid && state.returnJobId < 0)
            {
                Job back = MakeReturnJob(pawn, state);
                if (state.resume != null) { queue.EnqueueFirst(state.resume); noted.Add(state.resume); }
                state.resume = null;
                if (back != null) { queue.EnqueueFirst(back); noted.Insert(0, back); }
                else ClearHome(state);
                return;
            }
            Job cur = pawn.CurJob;
            // A hunt only after a cast at the prey: not after an escape from the hunt
            if (cur != null && cur.def.suspendable && (IsFightJob(cur.def) || (castAtPrey && IsResumable(cur))))
            {
                Job resume = Resume(cur);
                queue.EnqueueFirst(resume);
                noted.Add(resume);
            }
        }

        /// <summary>PawnFlyer.MakeFlyer is starting this pawn's jump. When its current job is the cast QueueAfterCast
        /// queued jobs behind, those still queued come out of the pawn's queue, first to run first, for the flyer's own
        /// queue; else null. MakeFlyer ends a CastJump job (vanilla's jump verbs: jump pack, locust armour) and, with
        /// VEF, the cast job of any of its AbilityPawnFlyer jumps, with JobCondition.Succeeded, which starts the first
        /// queued job, and the despawn right after stops it: the attack was lost on landing and needed a new order.
        /// The flyer restores its captured queue on landing. A suspendable cast job MakeFlyer only suspends goes back to
        /// the front of the queue, where the jobs behind it already survive, so they are left alone.</summary>
        internal static List<Job> TakeAfterLanding(Pawn pawn, ThingDef flyingDef)
        {
            if (!states.TryGetValue(pawn, out PawnState state) || state.afterCastJobId < 0) return null;
            Job cur = pawn.CurJob;
            bool ours = cur != null && cur.loadID == state.afterCastJobId
                && (cur.def == JobDefOf.CastJump || !cur.def.suspendable || IsVefFlyer(flyingDef?.thingClass));
            state.afterCastJobId = -1;
            List<Job> jobs = null;
            if (ours)
            {
                var queue = pawn.jobs.jobQueue;
                for (int i = 0; i < state.afterCast.Count; i++)
                {
                    Job j = state.afterCast[i];
                    if (!queue.Contains(j)) continue;
                    queue.Extract(j);
                    (jobs ?? (jobs = new List<Job>())).Add(j);
                }
            }
            state.afterCast.Clear();
            return jobs;
        }

        // VEF's transpiler on MakeFlyer ends the cast job for its AbilityPawnFlyer flyers as for CastJump
        private static bool IsVefFlyer(System.Type t)
        {
            for (; t != null; t = t.BaseType)
                if (t.Name == "AbilityPawnFlyer") return true;
            return false;
        }

        // After a cast at the prey (ctx.CastAtPrey). An NPC's fight job givers pick their target again after a cast, but a hunter's food
        // giver may pick another prey or none: back to the same one. The clone starts the hunt's driver afresh, as
        // vanilla's own new hunt would (first hit a surprise attack again, a new 5000-tick limit, the player's "attacked
        // by a predator" message again), which is why other casts don't resume it.
        private static void ResumeHunt(Pawn pawn)
        {
            Job cur = pawn.CurJob;
            if (cur != null && cur.def == JobDefOf.PredatorHunt && IsResumable(cur) && cur.def.suspendable)
                pawn.jobs.jobQueue.EnqueueFirst(Resume(cur));
        }

        // Clone copies loadID; two live jobs with one id break loading a save made while both exist
        private static Job Resume(Job job)
        {
            Job copy = job.Clone();
            copy.loadID = Find.UniqueIDsManager.GetNextJobID();
            return copy;
        }

        // A Full walk ended without a cast: the walk back now, with the attack from before the walk queued behind it.
        // Already there (the walk was cut short at once): straight back to that attack, if any.
        private static Job ReturnJob(Pawn pawn, PawnState state)
        {
            Job back = MakeReturnJob(pawn, state);
            Job resume = state.resume;
            state.resume = null;
            if (back == null)
            {
                ClearHome(state);
                return resume;
            }
            if (resume != null) pawn.jobs.jobQueue.EnqueueFirst(resume);
            if (AbilityAISettings.DebugLog && Prefs.DevMode)
                Log.Message($"[Ability AI] {pawn.LabelShort} walks back to {state.returnCell}");
            return back;
        }

        // The walk to the spot the pawn left, or with ReturnToCover a covered spot it can shoot from, found around
        // where it is now (falling back to the old spot when there is none). The cover spot is chosen once,
        // at the first walk back: a retry after the pawn was stopped heads for the same cell rather than searching
        // again from wherever it was stopped. Null when it is already there or can't get there. Not player-forced, so
        // a new player order replaces it (and CheckHome sees the forced job and forgets the walk).
        private static Job MakeReturnJob(Pawn pawn, PawnState state)
        {
            IntVec3 cell = state.home;
            if (state.returnCell.IsValid) cell = state.returnCell;
            else if (AbilityAISettings.ReturnToCover && TryFindCoverCell(pawn, out IntVec3 cover)) cell = cover;
            if (cell == pawn.Position || !pawn.CanReach(cell, PathEndMode.OnCell, Danger.Deadly)) return null;
            Job job = JobMaker.MakeJob(JobDefOf.Goto, cell);
            job.locomotionUrgency = LocomotionUrgency.Jog;
            state.returnJobId = job.loadID;
            state.returnCell = cell;
            return job;
        }

        // Vanilla's cast-position search with the pawn's own weapon against the hostile nearest the pawn, wanting
        // cover from it, within CoverSearchRadius of where the pawn stands now (where it cast, or where a walk out that
        // ended without a cast stopped). Its current cell is a candidate too, so a pawn that cast from good cover stays.
        // Only cells with some cover from that enemy count: vanilla's search otherwise settles for any cell it can
        // shoot from (usually the one the pawn is on), which would leave it standing in the open instead of falling
        // back to its old spot. Once per walk back.
        private static bool TryFindCoverCell(Pawn pawn, out IntVec3 cell)
        {
            cell = IntVec3.Invalid;
            var targets = pawn.Map.attackTargetsCache.GetPotentialTargetsFor(pawn);
            Thing enemy = null;
            float best = float.MaxValue;
            for (int i = 0; i < targets.Count; i++)
            {
                if (!(targets[i].Thing is Pawn p) || p.Downed || targets[i].ThreatDisabled(pawn)) continue;
                float d = (p.Position - pawn.Position).LengthHorizontalSquared;
                if (d < best) { best = d; enemy = p; }
            }
            if (enemy == null) return false;
            Verb verb = pawn.TryGetAttackVerb(enemy, false);
            if (verb == null || verb.IsMeleeAttack) return false;
            var req = new CastPositionRequest
            {
                caster = pawn,
                target = enemy,
                verb = verb,
                maxRangeFromTarget = verb.EffectiveRange,
                maxRangeFromCaster = CoverSearchRadius,
                validator = c => CoverUtility.CalculateOverallBlockChance(c, enemy.Position, pawn.Map) > 0f,
                wantCoverFromTarget = true,
            };
            return CastPositionFinder.TryFindCastPosition(req, out cell);
        }

        // Whether the Full walk this pawn is on (out, cast, back) still stands. Forgotten when the player takes over
        // (a forced job: their own order, or the attack the pawn resumes once home), when the pawn is undrafted
        // (which also clears its queue) or stops being the player's to command, and once the walk back is over. A walk
        // back cut short somewhere else (shot at: the drafted think tree stands the pawn still) is sent off again, up
        // to MaxReturnTries times.
        private static void CheckHome(Pawn pawn, PawnState state, bool player)
        {
            Job cur = pawn.CurJob;
            // VEF's cast job marks itself player-forced while it runs, so our own cast doesn't count as an order
            if (!player || !pawn.Spawned || !pawn.Drafted || (cur != null && cur.playerForced && !IsOwnCast(pawn, out _))
                || AbilityAISearchAndDestroy.On(pawn))
            {
                ClearHome(state);
                return;
            }
            if (state.returnJobId < 0) return;
            if (cur != null && cur.loadID == state.returnJobId) return;
            var queue = pawn.jobs.jobQueue;
            for (int i = 0; i < queue.Count; i++)
                if (queue[i].job.loadID == state.returnJobId) return;
            if (pawn.Position == state.returnCell || state.returnTries >= MaxReturnTries) { ClearHome(state); return; }
            state.returnTries++;
            state.returnJobId = -1;
        }

        private static void ClearHome(PawnState state)
        {
            state.home = IntVec3.Invalid;
            state.resume = null;
            state.returnJobId = -1;
            state.returnCell = IntVec3.Invalid;
            state.returnTries = 0;
        }

        // requires (the caster's weapon), maxLight (the light where it stands), currentMapOnly and unlessCasterHas
        private static bool CasterSuits(AbilityAIExtension ext)
        {
            if (ext.currentMapOnly && ctx.map != Find.CurrentMap) return false;
            if (ext.maxLight < 1f && ctx.map.glowGrid.GroundGlowAt(ctx.pawn.Position) > ext.maxLight) return false;
            if (ext.unlessCasterHas != null && AbilityAIUtility.Has(ctx.pawn, ext.unlessCasterHas)) return false;
            switch (ext.requires)
            {
                case AbilityAIRequires.Melee: return !ctx.UsesRanged;
                case AbilityAIRequires.Ranged: return ctx.UsesRanged;
                default: return true;
            }
        }

        private static string CasterSuitsWhy(AbilityAIExtension ext)
        {
            if (ext.currentMapOnly && ctx.map != Find.CurrentMap) return "its effect lands on the map in view, and this isn't it";
            if (ext.maxLight < 1f && ctx.map.glowGrid.GroundGlowAt(ctx.pawn.Position) > ext.maxLight) return "too bright where it stands";
            if (ext.unlessCasterHas != null && AbilityAIUtility.Has(ctx.pawn, ext.unlessCasterHas)) return $"it already has {ext.unlessCasterHas.label}";
            return ext.requires == AbilityAIRequires.Melee ? "needs a melee weapon" : "needs a ranged weapon";
        }

        private static bool CombatAllows(AbilityAIWorker worker)
        {
            // A fleeing pawn nobody has hit yet isn't in combat, but getting away is the point of these
            if (curSet == PlayerSet.Fleeing && worker.ForFleeing) return true;
            switch (worker.Combat)
            {
                // A melee order counts as a fight even at a target that isn't hostile
                case AbilityAICombat.InCombat:
                    return ctx.InCombat || ctx.Charging || (worker.ext.whileHunting && ctx.Prey != null)
                        || (worker.ext.gapCloseJobTarget && ctx.MeleeJobTarget != null);
                case AbilityAICombat.OutOfCombat: return !ctx.InCombat;
                default: return true;
            }
        }

        // Nothing could be cast from here: walk toward the first candidate (by priority) that has something just out
        // of reach. Not while already walking to cast, and only for a fighting ranged pawn in decent shape: melee
        // pawns close in anyway, and a pawn that is hurt, fleeing, held in melee or carrying someone has better
        // things to do. NPCs with the Approach setting on; the player's drafted pawns for abilities set to Full (the
        // caller has checked it isn't mid-move or already on a walk), recording where they stood so they go back
        // after the cast. Cost: one worker scan like the one above, then one CastPositionFinder search, which checks
        // line of sight from every cell within approachDistance + 3 of the caster and range of the target (about
        // 27x27 cells for Flashbang), per ability per pawn once per 10 s after a walk starts and once per 2 s while
        // no cell is found.
        private static Job TryApproach(PawnState state, bool player)
        {
            if (!player && !AbilityAISettings.Approach) return null;
            Pawn pawn = ctx.pawn;
            // Already walking to cast: let that walk finish (another ability's walk would replace it)
            if (state.approachJobId >= 0 && pawn.CurJob?.loadID == state.approachJobId) return null;
            if (!ctx.InCombat || !ctx.UsesRanged || pawn.InMentalState || pawn.carryTracker?.CarriedThing != null) return null;
            if (AbilityAIUtility.IsFleeing(ctx) || AbilityAIUtility.InMelee(ctx)) return null;
            for (int i = 0; i < candidates.Count; i++)
            {
                AIAbility a = candidates[i].ability;
                var ext = candidates[i].ext;
                if (ext.approachDistance <= 0f || ctx.HealthFraction < ext.healthThreshold || !CombatAllows(ext.Worker)) continue;
                if (player && AbilityAIAutocast.ModeFor(pawn, a.Def) != AbilityAIAutocastMode.Full) continue;
                if (state.approachNext != null && state.approachNext.TryGetValue(a.Def, out int next) && ctx.tick < next) continue;
                exclusiveDef = ext.Worker.Exclusive ? a.Def : null;
                IntVec3 cell;
                LocalTargetInfo claim = LocalTargetInfo.Invalid;
                int expected = 0;
                string at;
                bool byCell = ext.Worker.UsesApproachCell && AbilityAIUtility.IsSelfCast(a);
                if (byCell && ext.Worker.TryFindApproachCell(ctx, a, out cell, out expected))
                    at = $"{cell} (expects {expected})";
                else if (byCell)
                {
                    // Nothing worth walking to: that scan is m³, so don't repeat it every 30 ticks
                    if (state.approachNext == null) state.approachNext = new Dictionary<Def, int>();
                    state.approachNext[a.Def] = ctx.tick + ApproachFailRetryTicks;
                    continue;
                }
                else
                {
                    float reach = AbilityAIUtility.Range(a, ext) + ext.approachDistance;
                    if (!ext.Worker.TryFindApproachTarget(ctx, a, reach, out Thing goal) || goal == null) continue;
                    if (!TryFindApproachCell(a, ext, goal, out cell))
                    {
                        // The cast-position search is the costliest step here: not again for 2 s
                        if (state.approachNext == null) state.approachNext = new Dictionary<Def, int>();
                        state.approachNext[a.Def] = ctx.tick + ApproachFailRetryTicks;
                        continue;
                    }
                    expected = 0;
                    at = goal.LabelShort;
                    claim = goal;
                }
                exclusiveDef = null;
                if (Offering)
                {
                    Offer(state, new AbilityAICandidate
                    {
                        kind = AbilityAICandidateKind.Approach, ability = a, rule = ext, target = claim, dest = cell,
                        priority = ext.priority, expected = expected, at = at, category = AbilityAICategory.Movement,
                    });
                    return null;
                }
                return StartApproach(pawn, state, player, a, ext, cell, claim, expected, at);
            }
            return null;
        }

        private static Job StartApproach(Pawn pawn, PawnState state, bool player, AIAbility a, AbilityAIExtension ext, IntVec3 cell,
            LocalTargetInfo claim, int expected, string at)
        {
            if (state.approachNext == null) state.approachNext = new Dictionary<Def, int>();
            state.approachNext[a.Def] = Find.TickManager.TicksGame + ApproachRetryTicks;
            Job job = JobMaker.MakeJob(JobDefOf.Goto, cell);
            job.expiryInterval = ApproachExpiryTicks;
            job.checkOverrideOnExpire = false;
            job.locomotionUrgency = LocomotionUrgency.Jog;
            state.approachJobId = job.loadID;
            state.approachAbility = expected > 0 ? a.Def : null;
            state.approachExpected = expected;
            state.approachDef = claim.IsValid ? a.Def : null;
            state.approachGoal = claim;
            // Search and Destroy decides where its pawns stand: no walk back (AbilityAISearchAndDestroy)
            if (player && !AbilityAISearchAndDestroy.On(pawn))
            {
                ClearHome(state);
                state.home = pawn.Position;
                // Holding fire on a target the player picked: back to it once home
                Job cur = pawn.CurJob;
                if (cur != null && cur.def == JobDefOf.AttackStatic && cur.def.suspendable) state.resume = Resume(cur);
            }
            if (AbilityAISettings.DebugLog && Prefs.DevMode)
                Log.Message($"[Ability AI] {pawn.LabelShort} moves to {cell} to cast {a.Label} ({ext.Worker.GetType().Name}) at {at}");
            return job;
        }

        // A self-cast ability walks toward the goal itself (Battle Cry: toward the allies); a targeted one to a
        // vanilla cast position for its verb, preferring cover from the target as the fight AI does
        private static bool TryFindApproachCell(AIAbility a, AbilityAIExtension ext, Thing goal, out IntVec3 cell)
        {
            Pawn pawn = ctx.pawn;
            cell = IntVec3.Invalid;
            if (AbilityAIUtility.IsSelfCast(a))
            {
                cell = goal.Position;
                return cell != pawn.Position && pawn.CanReach(cell, PathEndMode.OnCell, Danger.Some);
            }
            var req = new CastPositionRequest
            {
                caster = pawn,
                target = goal,
                verb = a.Verb,
                maxRangeFromTarget = Mathf.Max(1.5f, AbilityAIUtility.Range(a, ext) - 1f),
                maxRangeFromCaster = ext.approachDistance + 3f,
                wantCoverFromTarget = true,
            };
            return CastPositionFinder.TryFindCastPosition(req, out cell) && cell != pawn.Position;
        }
    }

    /// <summary>Which of an ally's mental breaks a player pawn's calming ability (Calm worker) will end. Aggressive
    /// breaks always count; NPC casters only ever end those (or any, where the extension says anyMentalState).</summary>
    public enum AbilityAICalmBreaks : byte
    {
        Aggressive,
        MajorAndExtreme,
        Any,
    }

    /// <summary>Whether hostile workers may target an ally in a hostile mental break (AbilityAIContext.IsBrokenAlly).
    /// Every caster, NPC or player.</summary>
    public enum AbilityAIBrokenAllies : byte
    {
        Never,
        /// <summary>Only with an extension marked harmless.</summary>
        HarmlessOnly,
        Any,
    }

    /// <summary>A setting some rules run only while it is on (AbilityAIExtension.setting), for every caster.</summary>
    [Flags]
    public enum AbilityAISwitch
    {
        None = 0,
        /// <summary>Remote shield on an enemy mech: the shield also stops the mech shooting out, but the mechanitor
        /// stands within its range for the whole channel.</summary>
        RemoteShieldEnemies = 1,
    }

    /// <summary>setting: which switched rules may run now, and which switches any rule uses (only those are shown).</summary>
    public static class AbilityAISwitches
    {
        public static AbilityAISwitch Used { get; internal set; }

        internal static bool On(AbilityAISwitch s)
        {
            if ((s & AbilityAISwitch.RemoteShieldEnemies) != 0 && !AbilityAISettings.RemoteShieldEnemies) return false;
            return true;
        }

        // For the dev log
        internal static string Why(AbilityAISwitch s) => $"its setting ({s}) is off";
    }

    /// <summary>npcGate: which gated rules other factions may use now, and which gates any rule uses (the settings for
    /// the others aren't shown).</summary>
    public static class AbilityAINpcGates
    {
        public static AbilityAINpcGate Used { get; private set; }

        /// <summary>Called at startup for every ability def of every system, beside AbilityAIGather.Note. Also notes
        /// the switches (AbilityAISwitches), since every system already calls this for every def.</summary>
        public static void Note(Def abilityDef)
        {
            var exts = abilityDef?.modExtensions;
            if (exts == null) return;
            // The versions as they will run: an npc or friendlyNpc block can set the gate, or turn on a rule that has one
            for (int i = 0; i < exts.Count; i++)
                if (exts[i] is AbilityAIExtension rule)
                {
                    var npc = rule.For(AbilityAIRole.Npc);
                    var friendly = rule.For(AbilityAIRole.FriendlyNpc);
                    var own = rule.For(AbilityAIRole.Player);
                    if (npc.enabled) Used |= npc.npcGate;
                    if (friendly.enabled) Used |= friendly.npcGate;
                    if (npc.enabled) AbilityAISwitches.Used |= npc.setting;
                    if (friendly.enabled) AbilityAISwitches.Used |= friendly.setting;
                    if (own.enabled) AbilityAISwitches.Used |= own.setting;
                    // Gear notes its own (ApparelAIAbility.Note): its limit is the turret packs' one
                    if (!(abilityDef is ThingDef) && !(abilityDef is GearVerbDef) && (own.enabled || npc.enabled || friendly.enabled)
                        && rule.workerClass != null && typeof(AbilityAIWorker_Deploy).IsAssignableFrom(rule.workerClass))
                        AbilityAIWorker_Deploy.UsedByAbilities = true;
                    if ((own.enabled || npc.enabled || friendly.enabled) && rule.workerClass != null
                        && typeof(AbilityAIWorker_Skip).IsAssignableFrom(rule.workerClass))
                        AbilityAIWorker_Skip.UsedByRules = true;
                }
        }

        internal static bool Allows(AbilityAINpcGate gate, AbilityAIRole role)
        {
            if (role == AbilityAIRole.Player) return true;
            if ((gate & AbilityAINpcGate.InstantKill) != 0 && !AbilityAISettings.NpcInstantKill) return false;
            if ((gate & AbilityAINpcGate.Maiming) != 0 && !AbilityAISettings.NpcMaiming) return false;
            if ((gate & AbilityAINpcGate.BaseWrecking) != 0 && (role != AbilityAIRole.Npc || !AbilityAISettings.NpcBaseWrecking)) return false;
            return true;
        }

        // For the dev log
        internal static string Why(AbilityAINpcGate gate, AbilityAIRole role)
        {
            if ((gate & AbilityAINpcGate.BaseWrecking) != 0 && role != AbilityAIRole.Npc) return "it wrecks buildings, which only hostile pawns may do";
            if ((gate & AbilityAINpcGate.InstantKill) != 0 && !AbilityAISettings.NpcInstantKill)
                return "it kills outright, and \"Other factions may use abilities that kill outright\" is off";
            if ((gate & AbilityAINpcGate.Maiming) != 0 && !AbilityAISettings.NpcMaiming)
                return "it maims for good, and \"Other factions may use abilities that maim permanently\" is off";
            return "it wrecks buildings, and \"Raiders may use abilities that wreck buildings\" is off";
        }
    }

    /// <summary>The AI's settings. Static so the hot paths read a field, not an instance; saved through
    /// AbilityAIModSettings and drawn by AbilityAIMod (AbilityAIMod.cs).</summary>
    public static class AbilityAISettings
    {
        public static bool Enabled = true;
        public static bool Hostiles = true;
        public static bool NonHostiles = true;
        public static bool Animals = true;
        public static bool Mechs = true;
        public static bool Unclaimed = true;
        public static bool Approach = true;
        public static bool PlayerAutocast = true;
        public static bool BreakCasting;
        public static bool UndraftedAutocast = true;
        public static bool ShowMarker = true;
        public static bool ReturnToCover;
        /// <summary>A drafted pawn on a melee attack order may cast its gap-close movement abilities at that target.</summary>
        public static bool ChargeGapClose = true;
        /// <summary>The pawn Perspective Shift has under direct control gets no autocast, menu or limits gizmo
        /// (AbilityAIPerspectiveShift). Its modes are kept.</summary>
        public static bool PerspectiveShiftOff = true;
        /// <summary>A pawn on Search and Destroy may cast while that mod walks it toward enemies or has it attacking
        /// (AbilityAISearchAndDestroy).</summary>
        public static bool SearchAndDestroyCasts = true;
        /// <summary>Better Autocasting for VPE decides the colonists' psycasts both mods have rules for (default: Ability
        /// AI does).</summary>
        public static bool BetterAutocastOwns;
        /// <summary>Better Autocasting is loaded and the VPE compat's bridge to it is up: the owner choice is shown.</summary>
        internal static bool BetterAutocastActive;
        public const AbilityAICalmBreaks DefaultCalmBreaks = AbilityAICalmBreaks.MajorAndExtreme;
        public static AbilityAICalmBreaks CalmBreaks = DefaultCalmBreaks;
        public const float DefaultCalmRange = 20f;
        public static float CalmRange = DefaultCalmRange;
        public const AbilityAIBrokenAllies DefaultBrokenAllies = AbilityAIBrokenAllies.HarmlessOnly;
        public static AbilityAIBrokenAllies BrokenAllies = DefaultBrokenAllies;
        public const int DefaultUndraftedIntervalTicks = 250;
        public static int UndraftedIntervalTicks = DefaultUndraftedIntervalTicks;
        /// <summary>Other factions' pawns whose only rules are for fighting, with no fight: ticks between checks.
        /// 30 turns the wait off.</summary>
        public const int DefaultNpcIdleIntervalTicks = 120;
        public static int NpcIdleIntervalTicks = DefaultNpcIdleIntervalTicks;
        public const float DefaultMinGapSeconds = 2.5f;
        public static float MinGapSeconds = DefaultMinGapSeconds;
        public static bool DebugLog;
        /// <summary>Raised when the dev log is switched on in the settings. Dev-only patches that would cost every game
        /// something are applied from here (and at startup when the saved setting is already on), never otherwise.</summary>
        internal static event Action DebugLogSwitchedOn;
        /// <summary>Which uses of Skip any caster may make (AbilityAIWorker_Skip).</summary>
        public static bool SkipRepel = true;
        public static bool SkipRescue = true;
        public static bool SkipEscape = true;
        /// <summary>Keep CAI 5000's reactions off a pawn while it casts (AbilityAICombatAI): other factions' pawns, and
        /// drafted colonists CAI auto-controls.</summary>
        public static bool CaiHoldNpcs = true;
        public static bool CaiHoldColonists = true;
        /// <summary>VPE's plant spawners start no Tunnel sound (AbilityAI.Vpe.VpeQuietSpawners). The setting is shown
        /// only once that patch is in.</summary>
        public static bool VpeQuietSpawners = true;
        internal static bool VpeSpawnerPatchApplied;
        /// <summary>Recast: a kept-up thing is due with this fraction of its lifetime left (0 = once it is gone).</summary>
        public const float DefaultRecastAt = 0.05f;
        public static float RecastAt = DefaultRecastAt;
        /// <summary>Recast: a colonist's cast of an ability with a Recast rule starts a spot to keep up.</summary>
        public static bool RecastTrackNewCasts = true;
        /// <summary>Zone casting (AbilityAIZones): the quality an enchanted item is taken up to (VPE stops at what the
        /// caster's sensitivity allows, Masterwork at most).</summary>
        public const QualityCategory DefaultZoneEnchantUpTo = QualityCategory.Masterwork;
        public static QualityCategory ZoneEnchantUpTo = DefaultZoneEnchantUpTo;
        /// <summary>Zone casting: things under this share of their hit points are mended.</summary>
        public const float DefaultZoneMendBelow = 0.8f;
        public static float ZoneMendBelow = DefaultZoneMendBelow;
        /// <summary>Zone casting: batteries and mechs under this share of their charge are recharged.</summary>
        public const float DefaultZoneRechargeBelow = 0.5f;
        public static float ZoneRechargeBelow = DefaultZoneRechargeBelow;
        /// <summary>Zone casting: Craft Timeskip ages its caster a year per cast, never past this biological age.</summary>
        public const int DefaultZoneTimeskipMaxAge = 50;
        public static int ZoneTimeskipMaxAge = DefaultZoneTimeskipMaxAge;
        /// <summary>Zone casting: Enthrall only while enemies are on the map (its skeletons last a day).</summary>
        public static bool ZoneEnthrallOnlyWithEnemies = true;
        /// <summary>Zone casting: Consume Bodies is cast only where at least this many corpses of its zone are in reach.</summary>
        public const int DefaultZoneConsumeMinCorpses = 3;
        public static int ZoneConsumeMinCorpses = DefaultZoneConsumeMinCorpses;
        /// <summary>Zone casting: Word of Joy goes to colonists whose mood is heading below this share.</summary>
        public const float DefaultZoneJoyBelowMood = 0.3f;
        public static float ZoneJoyBelowMood = DefaultZoneJoyBelowMood;
        /// <summary>Zone casting: the colony Words (Joy, Inspiration, Productivity) go to slaves as well as colonists.</summary>
        public static bool ZoneWordsOnSlaves = true;
        /// <summary>Zone casting: Word of Alliance goes to visitors whose faction's goodwill is below this.</summary>
        public const int DefaultZoneAllianceBelowGoodwill = 75;
        public static int ZoneAllianceBelowGoodwill = DefaultZoneAllianceBelowGoodwill;
        /// <summary>Zone casting: Brain Leech goes to the colony's prisoners, and to its slaves (whose work suffers from
        /// the lost consciousness, so off by default).</summary>
        public static bool ZoneLeechPrisoners = true;
        public static bool ZoneLeechSlaves;
        /// <summary>Cast markers (AbilityAISpots): a crop marker is cast at only with at least this many open cells in
        /// reach, a tree marker with at least this many cells a tree can take.</summary>
        public const int DefaultSpotCropMinCells = 20;
        public static int SpotCropMinCells = DefaultSpotCropMinCells;
        public const int DefaultSpotTreeMinCells = 3;
        public static int SpotTreeMinCells = DefaultSpotTreeMinCells;
        /// <summary>waitForGather rules hold while enemies are gathering (AbilityAIGather): the player's pawns, and
        /// other factions'.</summary>
        public static bool GatherWaitPlayer = true;
        public static bool GatherWaitNpcs = true;
        /// <summary>npcGate: other factions may use abilities that kill or take a pawn for good in one cast, or that maim
        /// for good, and hostile ones abilities that wreck buildings over a wide area.</summary>
        public static bool NpcInstantKill;
        public static bool NpcMaiming;
        public static bool NpcBaseWrecking;
        /// <summary>Other factions may use gear that is used up (lances, low-shield, turret and deadlife packs).</summary>
        public static bool NpcSingleUseItems = true;
        /// <summary>Another faction's pawn walking at a hostile counts as in a fight (AbilityAIUtility.WalksAtEnemy), so it
        /// buffs on the way in as the player's drafted pawns do.</summary>
        public static bool NpcWalkInCombat = true;
        /// <summary>Deploy rules (turret packs), every caster: how many of a deployed thing one faction may have standing
        /// or on the way within its reach of the caster. 1 sends one turret out as a distraction; more add firepower.</summary>
        public const int DefaultMaxDeployedNear = 1;
        public static int MaxDeployedNear = DefaultMaxDeployedNear;
        /// <summary>Buffs (Self buff, in-combat Area friendly, Target friendly's fighting trigger) wait for an enemy within
        /// this many tiles of the caster unless it is fighting already, so a buff isn't spent on the walk in; an ally's
        /// enemy target or attack order makes it a Target friendly target only within this distance of it. 0 = no
        /// limit. Every caster. A rule's enemyWithin overrides it.</summary>
        public const int DefaultBuffEnemyRange = 40;
        public static int BuffEnemyRange = DefaultBuffEnemyRange;
        /// <summary>Deploy rules on abilities (summons), every caster: the same limit for each thing an ability puts on the
        /// map. Summoned creatures last a while and run at the enemy, so a few of each can be about at once.</summary>
        public const int DefaultMaxSummonedNear = 3;
        public static int MaxSummonedNear = DefaultMaxSummonedNear;
        /// <summary>Barrier rules (AbilityAIBarrier), every caster: raised once this many shooters outside it aim at pawns
        /// inside it; dropped once fewer than BarrierDropFraction x BarrierMinShooters have stayed for
        /// BarrierDropTicks.</summary>
        public const int DefaultBarrierMinShooters = 3;
        public static int BarrierMinShooters = DefaultBarrierMinShooters;
        public const float DefaultBarrierDropFraction = 0.5f;
        public static float BarrierDropFraction = DefaultBarrierDropFraction;
        public const int DefaultBarrierDropTicks = 180;
        public static int BarrierDropTicks = DefaultBarrierDropTicks;
        /// <summary>Group links (AbilityAIGroupLink), every caster: cast before a Word only when the link reaches at least
        /// this many of the Word's targets; a link the AI cast stays up after its Word with GroupLinkKeep.</summary>
        public const int DefaultGroupLinkMinTargets = 2;
        public static int GroupLinkMinTargets = DefaultGroupLinkMinTargets;
        public static bool GroupLinkKeep;
        /// <summary>Remote shield may go on an enemy mech (AbilityAISwitch.RemoteShieldEnemies), every caster. Off by
        /// default: the mechanitor stands within the shield's short range of that mech for the whole channel.</summary>
        public static bool RemoteShieldEnemies;
        /// <summary>Dynamic priority (AbilityAIScore), every caster: a rule whose target is worth more than its minimum
        /// gains priority, PriorityPerValue per point past it, at most MaxPriorityBonus.</summary>
        public static bool DynamicPriority = true;
        public const float DefaultPriorityPerValue = 0.5f;
        public static float PriorityPerValue = DefaultPriorityPerValue;
        public const float DefaultMaxPriorityBonus = 2f;
        public static float MaxPriorityBonus = DefaultMaxPriorityBonus;

        public static bool SkipAllowed(AbilityAISkipMode mode)
        {
            switch (mode)
            {
                case AbilityAISkipMode.Repel: return SkipRepel;
                case AbilityAISkipMode.Rescue: return SkipRescue;
                default: return SkipEscape;
            }
        }

        /// <summary>The settings page's tabs, in the order they are drawn.</summary>
        public enum Tab : byte
        {
            General,
            OtherFactions,
            YourPawns,
            MentalBreaks,
        }

        public static void Reset()
        {
            ResetTab(Tab.General);
            ResetTab(Tab.OtherFactions);
            ResetTab(Tab.YourPawns);
            ResetTab(Tab.MentalBreaks);
        }

        public static void ResetTab(Tab tab)
        {
            switch (tab)
            {
                case Tab.General:
                    Enabled = true;
                    MinGapSeconds = DefaultMinGapSeconds;
                    SkipRepel = SkipRescue = SkipEscape = true;
                    CaiHoldNpcs = CaiHoldColonists = true;
                    VpeQuietSpawners = true;
                    BarrierMinShooters = DefaultBarrierMinShooters;
                    BarrierDropFraction = DefaultBarrierDropFraction;
                    BarrierDropTicks = DefaultBarrierDropTicks;
                    GroupLinkMinTargets = DefaultGroupLinkMinTargets;
                    GroupLinkKeep = false;
                    MaxDeployedNear = DefaultMaxDeployedNear;
                    MaxSummonedNear = DefaultMaxSummonedNear;
                    BuffEnemyRange = DefaultBuffEnemyRange;
                    RemoteShieldEnemies = false;
                    DynamicPriority = true;
                    PriorityPerValue = DefaultPriorityPerValue;
                    MaxPriorityBonus = DefaultMaxPriorityBonus;
                    DebugLog = false;
                    break;
                case Tab.OtherFactions:
                    Hostiles = NonHostiles = Animals = Mechs = Approach = Unclaimed = GatherWaitNpcs = true;
                    NpcInstantKill = NpcMaiming = NpcBaseWrecking = false;
                    NpcSingleUseItems = NpcWalkInCombat = true;
                    NpcIdleIntervalTicks = DefaultNpcIdleIntervalTicks;
                    break;
                case Tab.YourPawns:
                    PlayerAutocast = UndraftedAutocast = ShowMarker = ChargeGapClose = RecastTrackNewCasts = GatherWaitPlayer = PerspectiveShiftOff
                        = SearchAndDestroyCasts = true;
                    ReturnToCover = false;
                    RecastAt = DefaultRecastAt;
                    ZoneEnchantUpTo = DefaultZoneEnchantUpTo;
                    ZoneMendBelow = DefaultZoneMendBelow;
                    ZoneRechargeBelow = DefaultZoneRechargeBelow;
                    ZoneTimeskipMaxAge = DefaultZoneTimeskipMaxAge;
                    ZoneEnthrallOnlyWithEnemies = true;
                    ZoneConsumeMinCorpses = DefaultZoneConsumeMinCorpses;
                    ZoneJoyBelowMood = DefaultZoneJoyBelowMood;
                    ZoneWordsOnSlaves = ZoneLeechPrisoners = true;
                    ZoneLeechSlaves = false;
                    ZoneAllianceBelowGoodwill = DefaultZoneAllianceBelowGoodwill;
                    SpotCropMinCells = DefaultSpotCropMinCells;
                    SpotTreeMinCells = DefaultSpotTreeMinCells;
                    UndraftedIntervalTicks = DefaultUndraftedIntervalTicks;
                    AbilityAIBlockedJobs.Reset();
                    if (BetterAutocastOwns)
                    {
                        BetterAutocastOwns = false;
                        AbilityAIAutocast.NotifyOwnerChanged();
                    }
                    break;
                case Tab.MentalBreaks:
                    CalmBreaks = DefaultCalmBreaks;
                    CalmRange = DefaultCalmRange;
                    BrokenAllies = DefaultBrokenAllies;
                    BreakCasting = false;
                    break;
            }
        }

        public static void ExposeData()
        {
            Scribe_Values.Look(ref Enabled, "abilityAI_enabled", true);
            Scribe_Values.Look(ref Hostiles, "abilityAI_hostiles", true);
            Scribe_Values.Look(ref NonHostiles, "abilityAI_nonHostiles", true);
            Scribe_Values.Look(ref Animals, "abilityAI_animals", true);
            Scribe_Values.Look(ref Mechs, "abilityAI_mechs", true);
            Scribe_Values.Look(ref Unclaimed, "abilityAI_unclaimed", true);
            Scribe_Values.Look(ref Approach, "abilityAI_approach", true);
            Scribe_Values.Look(ref PlayerAutocast, "abilityAI_playerAutocast", true);
            Scribe_Values.Look(ref UndraftedAutocast, "abilityAI_undraftedAutocast", true);
            Scribe_Values.Look(ref UndraftedIntervalTicks, "abilityAI_undraftedIntervalTicks", DefaultUndraftedIntervalTicks);
            UndraftedIntervalTicks = Mathf.Clamp(UndraftedIntervalTicks, 30, 1200);
            AbilityAIBlockedJobs.ExposeData();
            Scribe_Values.Look(ref ShowMarker, "abilityAI_showMarker", true);
            Scribe_Values.Look(ref ReturnToCover, "abilityAI_returnToCover", false);
            Scribe_Values.Look(ref ChargeGapClose, "abilityAI_chargeGapClose", true);
            Scribe_Values.Look(ref PerspectiveShiftOff, "abilityAI_perspectiveShiftOff", true);
            Scribe_Values.Look(ref SearchAndDestroyCasts, "abilityAI_searchAndDestroyCasts", true);
            Scribe_Values.Look(ref BetterAutocastOwns, "abilityAI_betterAutocastOwns", false);
            Scribe_Values.Look(ref RecastTrackNewCasts, "abilityAI_recastTrackNewCasts", true);
            Scribe_Values.Look(ref RecastAt, "abilityAI_recastAt", DefaultRecastAt);
            Scribe_Values.Look(ref GatherWaitPlayer, "abilityAI_gatherWaitPlayer", true);
            Scribe_Values.Look(ref GatherWaitNpcs, "abilityAI_gatherWaitNpcs", true);
            Scribe_Values.Look(ref NpcInstantKill, "abilityAI_npcInstantKill", false);
            Scribe_Values.Look(ref NpcMaiming, "abilityAI_npcMaiming", false);
            Scribe_Values.Look(ref NpcBaseWrecking, "abilityAI_npcBaseWrecking", false);
            Scribe_Values.Look(ref NpcSingleUseItems, "abilityAI_npcSingleUseItems", true);
            Scribe_Values.Look(ref NpcWalkInCombat, "abilityAI_npcWalkInCombat", true);
            Scribe_Values.Look(ref NpcIdleIntervalTicks, "abilityAI_npcIdleIntervalTicks", DefaultNpcIdleIntervalTicks);
            NpcIdleIntervalTicks = Mathf.Clamp(NpcIdleIntervalTicks, 30, 600);
            RecastAt = Mathf.Clamp(RecastAt, 0f, 0.5f);
            Scribe_Values.Look(ref ZoneEnchantUpTo, "abilityAI_zoneEnchantUpTo", DefaultZoneEnchantUpTo);
            if (ZoneEnchantUpTo < QualityCategory.Normal || ZoneEnchantUpTo > QualityCategory.Masterwork) ZoneEnchantUpTo = DefaultZoneEnchantUpTo;
            Scribe_Values.Look(ref ZoneMendBelow, "abilityAI_zoneMendBelow", DefaultZoneMendBelow);
            ZoneMendBelow = Mathf.Clamp(ZoneMendBelow, 0.1f, 1f);
            Scribe_Values.Look(ref ZoneRechargeBelow, "abilityAI_zoneRechargeBelow", DefaultZoneRechargeBelow);
            ZoneRechargeBelow = Mathf.Clamp(ZoneRechargeBelow, 0.1f, 1f);
            Scribe_Values.Look(ref ZoneTimeskipMaxAge, "abilityAI_zoneTimeskipMaxAge", DefaultZoneTimeskipMaxAge);
            ZoneTimeskipMaxAge = Mathf.Clamp(ZoneTimeskipMaxAge, 14, 120);
            Scribe_Values.Look(ref ZoneEnthrallOnlyWithEnemies, "abilityAI_zoneEnthrallOnlyWithEnemies", true);
            Scribe_Values.Look(ref ZoneConsumeMinCorpses, "abilityAI_zoneConsumeMinCorpses", DefaultZoneConsumeMinCorpses);
            ZoneConsumeMinCorpses = Mathf.Clamp(ZoneConsumeMinCorpses, 1, 20);
            Scribe_Values.Look(ref ZoneJoyBelowMood, "abilityAI_zoneJoyBelowMood", DefaultZoneJoyBelowMood);
            ZoneJoyBelowMood = Mathf.Clamp(ZoneJoyBelowMood, 0.05f, 0.9f);
            Scribe_Values.Look(ref ZoneWordsOnSlaves, "abilityAI_zoneWordsOnSlaves", true);
            Scribe_Values.Look(ref ZoneAllianceBelowGoodwill, "abilityAI_zoneAllianceBelowGoodwill", DefaultZoneAllianceBelowGoodwill);
            ZoneAllianceBelowGoodwill = Mathf.Clamp(ZoneAllianceBelowGoodwill, -75, 100);
            Scribe_Values.Look(ref ZoneLeechPrisoners, "abilityAI_zoneLeechPrisoners", true);
            Scribe_Values.Look(ref ZoneLeechSlaves, "abilityAI_zoneLeechSlaves", false);
            Scribe_Values.Look(ref SpotCropMinCells, "abilityAI_spotCropMinCells", DefaultSpotCropMinCells);
            SpotCropMinCells = Mathf.Clamp(SpotCropMinCells, 1, 100);
            Scribe_Values.Look(ref SpotTreeMinCells, "abilityAI_spotTreeMinCells", DefaultSpotTreeMinCells);
            SpotTreeMinCells = Mathf.Clamp(SpotTreeMinCells, 1, 40);
            Scribe_Values.Look(ref CalmBreaks, "abilityAI_calmBreaks", DefaultCalmBreaks);
            Scribe_Values.Look(ref CalmRange, "abilityAI_calmRange", DefaultCalmRange);
            CalmRange = Mathf.Clamp(CalmRange, 5f, 60f);
            Scribe_Values.Look(ref BreakCasting, "abilityAI_breakCasting", false);
            Scribe_Values.Look(ref BrokenAllies, "abilityAI_brokenAllies", DefaultBrokenAllies);
            Scribe_Values.Look(ref MinGapSeconds, "abilityAI_minGapSeconds", DefaultMinGapSeconds);
            MinGapSeconds = Mathf.Clamp(MinGapSeconds, 0f, 30f);
            Scribe_Values.Look(ref SkipRepel, "abilityAI_skipRepel", true);
            Scribe_Values.Look(ref SkipRescue, "abilityAI_skipRescue", true);
            Scribe_Values.Look(ref SkipEscape, "abilityAI_skipEscape", true);
            Scribe_Values.Look(ref CaiHoldNpcs, "abilityAI_caiHoldNpcs", true);
            Scribe_Values.Look(ref CaiHoldColonists, "abilityAI_caiHoldColonists", true);
            Scribe_Values.Look(ref VpeQuietSpawners, "abilityAI_vpeQuietSpawners", true);
            Scribe_Values.Look(ref BarrierMinShooters, "abilityAI_barrierMinShooters", DefaultBarrierMinShooters);
            BarrierMinShooters = Mathf.Clamp(BarrierMinShooters, 1, 10);
            Scribe_Values.Look(ref BarrierDropFraction, "abilityAI_barrierDropFraction", DefaultBarrierDropFraction);
            BarrierDropFraction = Mathf.Clamp(BarrierDropFraction, 0.1f, 1f);
            Scribe_Values.Look(ref BarrierDropTicks, "abilityAI_barrierDropTicks", DefaultBarrierDropTicks);
            BarrierDropTicks = Mathf.Clamp(BarrierDropTicks, 0, 600);
            Scribe_Values.Look(ref GroupLinkMinTargets, "abilityAI_groupLinkMinTargets", DefaultGroupLinkMinTargets);
            GroupLinkMinTargets = Mathf.Clamp(GroupLinkMinTargets, 2, 10);
            Scribe_Values.Look(ref GroupLinkKeep, "abilityAI_groupLinkKeep", false);
            Scribe_Values.Look(ref RemoteShieldEnemies, "abilityAI_remoteShieldEnemies", false);
            Scribe_Values.Look(ref DynamicPriority, "abilityAI_dynamicPriority", true);
            Scribe_Values.Look(ref PriorityPerValue, "abilityAI_priorityPerValue", DefaultPriorityPerValue);
            PriorityPerValue = Mathf.Clamp(PriorityPerValue, 0.1f, 2f);
            Scribe_Values.Look(ref MaxPriorityBonus, "abilityAI_maxPriorityBonus", DefaultMaxPriorityBonus);
            MaxPriorityBonus = Mathf.Clamp(MaxPriorityBonus, 0f, 5f);
            Scribe_Values.Look(ref MaxDeployedNear, "abilityAI_maxDeployedNear", DefaultMaxDeployedNear);
            MaxDeployedNear = Mathf.Clamp(MaxDeployedNear, 1, 6);
            Scribe_Values.Look(ref MaxSummonedNear, "abilityAI_maxSummonedNear", DefaultMaxSummonedNear);
            MaxSummonedNear = Mathf.Clamp(MaxSummonedNear, 1, 10);
            Scribe_Values.Look(ref BuffEnemyRange, "abilityAI_buffEnemyRange", DefaultBuffEnemyRange);
            BuffEnemyRange = Mathf.Clamp(BuffEnemyRange, 0, 60);
            Scribe_Values.Look(ref DebugLog, "abilityAI_debugLog", false);
        }

        public static void DoTab(Listing_Standard list, Tab tab)
        {
            switch (tab)
            {
                case Tab.General: DoGeneral(list); break;
                case Tab.OtherFactions: DoOtherFactions(list); break;
                case Tab.YourPawns: DoYourPawns(list); break;
                case Tab.MentalBreaks: DoMentalBreaks(list); break;
            }
        }

        private const float IndentWidth = 24f;

        // Listing.Indent moves the left edge only; without narrowing the column too, indented rows (and their
        // checkboxes, drawn at the right edge) would run past the scroll view
        private static void In(Listing_Standard list)
        {
            list.Indent(IndentWidth);
            list.ColumnWidth -= IndentWidth;
        }

        private static void Out(Listing_Standard list)
        {
            list.Outdent(IndentWidth);
            list.ColumnWidth += IndentWidth;
        }

        private static void Section(Listing_Standard list, string key, string tipKey = null)
        {
            list.Gap(10f);
            string label = key.Translate().Colorize(ColoredText.TipSectionTitleColor);
            if (tipKey == null) list.Label(label);
            else list.Label(label, -1f, new TipSignal(tipKey.Translate()));
        }

        private static void Hint(Listing_Standard list, string key)
        {
            Text.Font = GameFont.Tiny;
            GUI.color = ColoredText.SubtleGrayColor;
            list.Label(key.Translate());
            GUI.color = Color.white;
            Text.Font = GameFont.Small;
        }

        private static void DoGeneral(Listing_Standard list)
        {
            list.CheckboxLabeled("AAI_Enabled".Translate(), ref Enabled, "AAI_Enabled_Tip".Translate());
            Hint(list, "AAI_Enabled_Desc");
            list.Gap();
            list.Label("AAI_MinGap".Translate(MinGapSeconds.ToString("0.#")));
            MinGapSeconds = Mathf.Round(list.Slider(MinGapSeconds, 0f, 30f) * 2f) / 2f;
            Hint(list, "AAI_MinGap_Desc");
            list.Gap();
            list.Label(BuffEnemyRange > 0 ? "AAI_BuffEnemyRange".Translate(BuffEnemyRange) : "AAI_BuffEnemyRange_Off".Translate(),
                -1f, "AAI_BuffEnemyRange_Tip".Translate());
            BuffEnemyRange = Mathf.RoundToInt(list.Slider(BuffEnemyRange, 0f, 60f));
            Section(list, "AAI_Section_DynamicPriority");
            list.CheckboxLabeled("AAI_DynamicPriority".Translate(), ref DynamicPriority, "AAI_DynamicPriority_Tip".Translate());
            if (DynamicPriority)
            {
                list.Label("AAI_PriorityPerValue".Translate(PriorityPerValue.ToString("0.0#")), -1f, "AAI_PriorityPerValue_Tip".Translate());
                PriorityPerValue = Mathf.Round(list.Slider(PriorityPerValue, 0.1f, 2f) * 20f) / 20f;
                list.Label("AAI_MaxPriorityBonus".Translate(MaxPriorityBonus.ToString("0.#")), -1f, "AAI_MaxPriorityBonus_Tip".Translate());
                MaxPriorityBonus = Mathf.Round(list.Slider(MaxPriorityBonus, 0f, 5f) * 2f) / 2f;
            }
            Hint(list, "AAI_DynamicPriority_Desc");
            // Royalty's and VPE's Skip, The Force's Nightsister teleport: shown only when a loaded rule uses the worker
            if (AbilityAIWorker_Skip.UsedByRules)
            {
                Section(list, "AAI_Section_Skip");
                list.CheckboxLabeled("AAI_SkipRepel".Translate(), ref SkipRepel, "AAI_SkipRepel_Tip".Translate());
                list.CheckboxLabeled("AAI_SkipRescue".Translate(), ref SkipRescue, "AAI_SkipRescue_Tip".Translate());
                list.CheckboxLabeled("AAI_SkipEscape".Translate(), ref SkipEscape, "AAI_SkipEscape_Tip".Translate());
                Hint(list, "AAI_Skip_Desc");
            }
            if (AbilityAICombatAI.Loaded)
            {
                Section(list, "AAI_Section_Cai");
                list.CheckboxLabeled("AAI_CaiHoldNpcs".Translate(), ref CaiHoldNpcs, "AAI_CaiHoldNpcs_Tip".Translate());
                if (AbilityAICombatAI.SeesAutoControl)
                    list.CheckboxLabeled("AAI_CaiHoldColonists".Translate(), ref CaiHoldColonists, "AAI_CaiHoldColonists_Tip".Translate());
                Hint(list, "AAI_Cai_Desc");
            }
            // Only with a rule for one, such as VPE's Guardian Skipbarrier
            if (AbilityAIBarrier.Any)
            {
                Section(list, "AAI_Section_Barrier");
                list.Label("AAI_BarrierMinShooters".Translate(BarrierMinShooters), -1f, "AAI_BarrierMinShooters_Tip".Translate());
                BarrierMinShooters = Mathf.RoundToInt(list.Slider(BarrierMinShooters, 1f, 10f));
                list.Label("AAI_BarrierDropFraction".Translate(Mathf.RoundToInt(BarrierDropFraction * 100f)), -1f, "AAI_BarrierDropFraction_Tip".Translate());
                BarrierDropFraction = Mathf.Round(list.Slider(BarrierDropFraction, 0.1f, 1f) * 20f) / 20f;
                list.Label("AAI_BarrierDropSeconds".Translate((BarrierDropTicks / 60f).ToString("0.#")), -1f, "AAI_BarrierDropSeconds_Tip".Translate());
                BarrierDropTicks = Mathf.RoundToInt(list.Slider(BarrierDropTicks, 0f, 600f) / 30f) * 30;
                Hint(list, "AAI_Barrier_Desc");
            }
            // Only with VPE's Group Link, or another linker with a rule
            if (AbilityAIGroupLink.Any)
            {
                Section(list, "AAI_Section_GroupLink");
                list.Label("AAI_GroupLinkMinTargets".Translate(GroupLinkMinTargets), -1f, "AAI_GroupLinkMinTargets_Tip".Translate());
                GroupLinkMinTargets = Mathf.RoundToInt(list.Slider(GroupLinkMinTargets, 2f, 10f));
                list.CheckboxLabeled("AAI_GroupLinkKeep".Translate(), ref GroupLinkKeep, "AAI_GroupLinkKeep_Tip".Translate());
                Hint(list, "AAI_GroupLink_Desc");
            }
            // Only with a Deploy rule on gear (Anomaly's turret pack, modded drone packs)
            if (AbilityAIWorker_Deploy.UsedByGear)
            {
                Section(list, "AAI_Section_Deploy");
                list.Label("AAI_MaxDeployedNear".Translate(MaxDeployedNear), -1f, "AAI_MaxDeployedNear_Tip".Translate());
                MaxDeployedNear = Mathf.RoundToInt(list.Slider(MaxDeployedNear, 1f, 6f));
            }
            // Only with a Deploy rule on an ability (Alpha Animals' summons)
            if (AbilityAIWorker_Deploy.UsedByAbilities)
            {
                Section(list, "AAI_Section_Summon");
                list.Label("AAI_MaxSummonedNear".Translate(MaxSummonedNear), -1f, "AAI_MaxSummonedNear_Tip".Translate());
                MaxSummonedNear = Mathf.RoundToInt(list.Slider(MaxSummonedNear, 1f, 10f));
            }
            // Only with a rule that names it (Biotech's Remote shield)
            if ((AbilityAISwitches.Used & AbilityAISwitch.RemoteShieldEnemies) != 0)
            {
                Section(list, "AAI_Section_Mechanitor");
                list.CheckboxLabeled("AAI_RemoteShieldEnemies".Translate(), ref RemoteShieldEnemies, "AAI_RemoteShieldEnemies_Tip".Translate());
            }
            if (VpeSpawnerPatchApplied)
            {
                Section(list, "AAI_Section_Vpe");
                list.CheckboxLabeled("AAI_VpeQuietSpawners".Translate(), ref VpeQuietSpawners, "AAI_VpeQuietSpawners_Tip".Translate());
            }
            if (Prefs.DevMode)
            {
                Section(list, "AAI_Section_Dev");
                bool wasLogging = DebugLog;
                list.CheckboxLabeled("AAI_DebugLog".Translate(), ref DebugLog, "AAI_DebugLog_Tip".Translate());
                // Inside the scroll view: a throwing handler would leave it unclosed and break the window's layout
                if (DebugLog && !wasLogging)
                {
                    try { DebugLogSwitchedOn?.Invoke(); }
                    catch (Exception e) { Log.Error($"[Ability AI] Switching on the dev log's extras failed: {e}"); }
                }
            }
        }

        private static void DoOtherFactions(Listing_Standard list)
        {
            Section(list, "AAI_Who");
            In(list);
            list.CheckboxLabeled("AAI_Hostiles".Translate(), ref Hostiles, "AAI_Hostiles_Tip".Translate());
            list.CheckboxLabeled("AAI_NonHostiles".Translate(), ref NonHostiles, "AAI_NonHostiles_Tip".Translate());
            list.CheckboxLabeled("AAI_Animals".Translate(), ref Animals, "AAI_Animals_Tip".Translate());
            list.CheckboxLabeled("AAI_Mechs".Translate(), ref Mechs, "AAI_Mechs_Tip".Translate());
            Out(list);
            Hint(list, "AAI_Who_Desc");
            Section(list, "AAI_What");
            list.CheckboxLabeled("AAI_Unclaimed".Translate(), ref Unclaimed, "AAI_Unclaimed_Tip".Translate());
            Hint(list, "AAI_Unclaimed_Desc");
            list.CheckboxLabeled("AAI_Approach".Translate(), ref Approach, "AAI_Approach_Tip".Translate());
            list.CheckboxLabeled("AAI_NpcWalkInCombat".Translate(), ref NpcWalkInCombat, "AAI_NpcWalkInCombat_Tip".Translate());
            list.Label("AAI_NpcIdleInterval".Translate(NpcIdleIntervalTicks, (NpcIdleIntervalTicks / 60f).ToString("0.#")),
                -1f, "AAI_NpcIdleInterval_Tip".Translate());
            NpcIdleIntervalTicks = Mathf.RoundToInt(list.Slider(NpcIdleIntervalTicks, 30f, 600f) / 10f) * 10;
            // Only with a rule that waits, such as the Runesmith Invokes
            if (AbilityAIGather.Any)
                list.CheckboxLabeled("AAI_GatherWait".Translate(), ref GatherWaitNpcs, "AAI_GatherWaitNpcs_Tip".Translate());
            // Only with a rule on worn gear
            if (ApparelAIAbility.Any)
                list.CheckboxLabeled("AAI_NpcSingleUseItems".Translate(), ref NpcSingleUseItems, "AAI_NpcSingleUseItems_Tip".Translate());
            // Only with a rule that has the gate, such as the VPE addon paths'
            var gates = AbilityAINpcGates.Used;
            if (gates != AbilityAINpcGate.None)
            {
                Section(list, "AAI_Section_Dangerous");
                if ((gates & AbilityAINpcGate.InstantKill) != 0)
                    list.CheckboxLabeled("AAI_NpcInstantKill".Translate(), ref NpcInstantKill, "AAI_NpcInstantKill_Tip".Translate());
                if ((gates & AbilityAINpcGate.Maiming) != 0)
                    list.CheckboxLabeled("AAI_NpcMaiming".Translate(), ref NpcMaiming, "AAI_NpcMaiming_Tip".Translate());
                if ((gates & AbilityAINpcGate.BaseWrecking) != 0)
                    list.CheckboxLabeled("AAI_NpcBaseWrecking".Translate(), ref NpcBaseWrecking, "AAI_NpcBaseWrecking_Tip".Translate());
                Hint(list, "AAI_Dangerous_Desc");
            }
        }

        private static void DoYourPawns(Listing_Standard list)
        {
            list.CheckboxLabeled("AAI_PlayerAutocast".Translate(), ref PlayerAutocast, "AAI_PlayerAutocast_Tip".Translate());
            list.CheckboxLabeled("AAI_ShowMarker".Translate(), ref ShowMarker, "AAI_ShowMarker_Tip".Translate());
            list.CheckboxLabeled("AAI_ChargeGapClose".Translate(), ref ChargeGapClose, "AAI_ChargeGapClose_Tip".Translate());
            if (AbilityAIGather.Any)
                list.CheckboxLabeled("AAI_GatherWait".Translate(), ref GatherWaitPlayer, "AAI_GatherWaitPlayer_Tip".Translate());
            if (AbilityAIPerspectiveShift.Loaded)
                list.CheckboxLabeled("AAI_PerspectiveShiftOff".Translate(), ref PerspectiveShiftOff, "AAI_PerspectiveShiftOff_Tip".Translate());
            if (AbilityAISearchAndDestroy.Loaded)
                list.CheckboxLabeled("AAI_SearchAndDestroyCasts".Translate(), ref SearchAndDestroyCasts, "AAI_SearchAndDestroyCasts_Tip".Translate());
            Section(list, "AAI_Section_Undrafted");
            list.CheckboxLabeled("AAI_UndraftedAutocast".Translate(), ref UndraftedAutocast, "AAI_UndraftedAutocast_Tip".Translate());
            if (UndraftedAutocast)
            {
                In(list);
                list.Label("AAI_UndraftedInterval".Translate(UndraftedIntervalTicks, (UndraftedIntervalTicks / 60f).ToString("0.#")),
                    -1f, "AAI_UndraftedInterval_Tip".Translate());
                UndraftedIntervalTicks = Mathf.RoundToInt(list.Slider(UndraftedIntervalTicks, 30f, 1200f) / 10f) * 10;
                Rect jobs = list.GetRect(30f);
                jobs.width = Mathf.Min(jobs.width, 320f);
                if (Widgets.ButtonText(jobs, "AAI_BlockedJobs".Translate(AbilityAIBlockedJobs.Count)))
                    Find.WindowStack.Add(new Dialog_BlockedJobs());
                TooltipHandler.TipRegion(jobs, "AAI_BlockedJobs_Tip".Translate());
                Out(list);
            }
            Section(list, "AAI_ReturnTo", "AAI_ReturnTo_Tip");
            In(list);
            if (list.RadioButton("AAI_ReturnTo_Original".Translate(), !ReturnToCover, 0f, "AAI_ReturnTo_Original_Tip".Translate()))
                ReturnToCover = false;
            if (list.RadioButton("AAI_ReturnTo_Cover".Translate(), ReturnToCover, 0f, "AAI_ReturnTo_Cover_Tip".Translate()))
                ReturnToCover = true;
            Out(list);
            if (AbilityAIRecast.Any)
            {
                Section(list, "AAI_Section_Recast");
                list.CheckboxLabeled("AAI_RecastTrackNewCasts".Translate(), ref RecastTrackNewCasts, "AAI_RecastTrackNewCasts_Tip".Translate());
                list.Label(RecastAt <= 0f ? "AAI_RecastAt_Gone".Translate() : "AAI_RecastAt".Translate(Mathf.RoundToInt(RecastAt * 100f)),
                    -1f, "AAI_RecastAt_Tip".Translate());
                RecastAt = Mathf.Round(list.Slider(RecastAt, 0f, 0.5f) * 100f) / 100f;
                Hint(list, "AAI_Recast_Desc");
            }
            if (AbilityAIZones.Any || AbilityAISpots.Any) DoZoneCasting(list);
            if (BetterAutocastActive)
            {
                bool before = BetterAutocastOwns;
                Section(list, "AAI_AutocastOwner", "AAI_AutocastOwner_Tip");
                In(list);
                if (list.RadioButton("AAI_AutocastOwner_AbilityAI".Translate(), !BetterAutocastOwns, 0f,
                    "AAI_AutocastOwner_AbilityAI_Tip".Translate()))
                    BetterAutocastOwns = false;
                if (list.RadioButton("AAI_AutocastOwner_BetterAutocast".Translate(), BetterAutocastOwns, 0f,
                    "AAI_AutocastOwner_BetterAutocast_Tip".Translate()))
                    BetterAutocastOwns = true;
                Out(list);
                if (before != BetterAutocastOwns) AbilityAIAutocast.NotifyOwnerChanged();
            }
        }

        // Only the rows some rule reads: without VPE's Technomancer psycasts there is no Enchant row
        private static void DoZoneCasting(Listing_Standard list)
        {
            Section(list, "AAI_Section_Zone");
            if (AbilityAIZones.Uses(AbilityAIZoneTarget.QualityItems))
            {
                list.Label("AAI_ZoneEnchantUpTo".Translate(ZoneEnchantUpTo.GetLabel()), -1f, "AAI_ZoneEnchantUpTo_Tip".Translate());
                ZoneEnchantUpTo = (QualityCategory)Mathf.RoundToInt(list.Slider((float)ZoneEnchantUpTo, (float)QualityCategory.Normal, (float)QualityCategory.Masterwork));
            }
            if (AbilityAIZones.Uses(AbilityAIZoneTarget.Damaged))
            {
                list.Label("AAI_ZoneMendBelow".Translate(Mathf.RoundToInt(ZoneMendBelow * 100f)), -1f, "AAI_ZoneMendBelow_Tip".Translate());
                ZoneMendBelow = Mathf.Round(list.Slider(ZoneMendBelow, 0.1f, 1f) * 20f) / 20f;
            }
            if (AbilityAIZones.Uses(AbilityAIZoneTarget.Rechargeable))
            {
                list.Label("AAI_ZoneRechargeBelow".Translate(Mathf.RoundToInt(ZoneRechargeBelow * 100f)), -1f, "AAI_ZoneRechargeBelow_Tip".Translate());
                ZoneRechargeBelow = Mathf.Round(list.Slider(ZoneRechargeBelow, 0.1f, 1f) * 20f) / 20f;
            }
            if (AbilityAIZones.Uses(AbilityAIZoneTarget.Unfinished))
            {
                list.Label("AAI_ZoneTimeskipMaxAge".Translate(ZoneTimeskipMaxAge), -1f, "AAI_ZoneTimeskipMaxAge_Tip".Translate());
                ZoneTimeskipMaxAge = Mathf.RoundToInt(list.Slider(ZoneTimeskipMaxAge, 14f, 120f));
            }
            if (AbilityAIZones.Uses(AbilityAIZoneTarget.HumanlikeCorpses))
                list.CheckboxLabeled("AAI_ZoneEnthrallOnlyWithEnemies".Translate(), ref ZoneEnthrallOnlyWithEnemies, "AAI_ZoneEnthrallOnlyWithEnemies_Tip".Translate());
            if (AbilityAIZones.Uses(AbilityAIZoneTarget.ConsumableCorpses))
            {
                list.Label("AAI_ZoneConsumeMinCorpses".Translate(ZoneConsumeMinCorpses), -1f, "AAI_ZoneConsumeMinCorpses_Tip".Translate());
                ZoneConsumeMinCorpses = Mathf.RoundToInt(list.Slider(ZoneConsumeMinCorpses, 1f, 20f));
            }
            if (AbilityAIZones.Uses(AbilityAIZoneTarget.LowMood))
            {
                list.Label("AAI_ZoneJoyBelowMood".Translate(Mathf.RoundToInt(ZoneJoyBelowMood * 100f)), -1f, "AAI_ZoneJoyBelowMood_Tip".Translate());
                ZoneJoyBelowMood = Mathf.Round(list.Slider(ZoneJoyBelowMood, 0.05f, 0.9f) * 20f) / 20f;
            }
            if (AbilityAIZones.Uses(AbilityAIZoneTarget.LowMood) || AbilityAIZones.Uses(AbilityAIZoneTarget.Inspirable)
                || AbilityAIZones.Uses(AbilityAIZoneTarget.ColonistsWithout))
                list.CheckboxLabeled("AAI_ZoneWordsOnSlaves".Translate(), ref ZoneWordsOnSlaves, "AAI_ZoneWordsOnSlaves_Tip".Translate());
            if (AbilityAIZones.Uses(AbilityAIZoneTarget.Visitors))
            {
                list.Label("AAI_ZoneAllianceBelowGoodwill".Translate(ZoneAllianceBelowGoodwill), -1f, "AAI_ZoneAllianceBelowGoodwill_Tip".Translate());
                ZoneAllianceBelowGoodwill = Mathf.RoundToInt(list.Slider(ZoneAllianceBelowGoodwill, -75f, 100f) / 5f) * 5;
            }
            if (AbilityAIZones.Uses(AbilityAIZoneTarget.LeechHosts))
            {
                list.CheckboxLabeled("AAI_ZoneLeechPrisoners".Translate(), ref ZoneLeechPrisoners, "AAI_ZoneLeechPrisoners_Tip".Translate());
                list.CheckboxLabeled("AAI_ZoneLeechSlaves".Translate(), ref ZoneLeechSlaves, "AAI_ZoneLeechSlaves_Tip".Translate());
            }
            if (AbilityAISpots.Uses(AbilityAISpotKind.Crops))
            {
                list.Label("AAI_SpotCropMinCells".Translate(SpotCropMinCells), -1f, "AAI_SpotCropMinCells_Tip".Translate());
                SpotCropMinCells = Mathf.RoundToInt(list.Slider(SpotCropMinCells, 1f, 100f));
            }
            if (AbilityAISpots.Uses(AbilityAISpotKind.Trees))
            {
                list.Label("AAI_SpotTreeMinCells".Translate(SpotTreeMinCells), -1f, "AAI_SpotTreeMinCells_Tip".Translate());
                SpotTreeMinCells = Mathf.RoundToInt(list.Slider(SpotTreeMinCells, 1f, 40f));
            }
            if (AbilityAIZones.Any) Hint(list, "AAI_Zone_Desc");
            if (AbilityAISpots.Any) Hint(list, "AAI_Spot_Desc");
        }

        private static void DoMentalBreaks(Listing_Standard list)
        {
            Section(list, "AAI_CalmBreaks", "AAI_CalmBreaks_Tip");
            In(list);
            if (list.RadioButton("AAI_CalmBreaks_Aggressive".Translate(), CalmBreaks == AbilityAICalmBreaks.Aggressive, 0f,
                "AAI_CalmBreaks_Aggressive_Tip".Translate()))
                CalmBreaks = AbilityAICalmBreaks.Aggressive;
            if (list.RadioButton("AAI_CalmBreaks_Major".Translate(), CalmBreaks == AbilityAICalmBreaks.MajorAndExtreme, 0f,
                "AAI_CalmBreaks_Major_Tip".Translate()))
                CalmBreaks = AbilityAICalmBreaks.MajorAndExtreme;
            if (list.RadioButton("AAI_CalmBreaks_Any".Translate(), CalmBreaks == AbilityAICalmBreaks.Any, 0f,
                "AAI_CalmBreaks_Any_Tip".Translate()))
                CalmBreaks = AbilityAICalmBreaks.Any;
            list.Gap(6f);
            list.Label("AAI_CalmRange".Translate(CalmRange.ToString("0")), -1f, "AAI_CalmRange_Tip".Translate());
            CalmRange = Mathf.Round(list.Slider(CalmRange, 5f, 60f));
            Out(list);
            Section(list, "AAI_BrokenAllies", "AAI_BrokenAllies_Tip");
            In(list);
            if (list.RadioButton("AAI_BrokenAllies_Never".Translate(), BrokenAllies == AbilityAIBrokenAllies.Never, 0f,
                "AAI_BrokenAllies_Never_Tip".Translate()))
                BrokenAllies = AbilityAIBrokenAllies.Never;
            if (list.RadioButton("AAI_BrokenAllies_Harmless".Translate(), BrokenAllies == AbilityAIBrokenAllies.HarmlessOnly, 0f,
                "AAI_BrokenAllies_Harmless_Tip".Translate()))
                BrokenAllies = AbilityAIBrokenAllies.HarmlessOnly;
            if (list.RadioButton("AAI_BrokenAllies_Any".Translate(), BrokenAllies == AbilityAIBrokenAllies.Any, 0f,
                "AAI_BrokenAllies_Any_Tip".Translate()))
                BrokenAllies = AbilityAIBrokenAllies.Any;
            Out(list);
            Section(list, "AAI_Section_Breaks");
            list.CheckboxLabeled("AAI_BreakCasting".Translate(), ref BreakCasting, "AAI_BreakCasting_Tip".Translate());
        }
    }

    /// <summary>Runs the ability AI whenever the constant think tree has nothing to do, as Bastle Framework's
    /// BastleAI does. Pawns with no abilities return after a few field reads per ability source; pawns whose
    /// abilities have no AI extension after one def lookup per ability.</summary>
    [HarmonyPatch(typeof(Pawn_JobTracker), "DetermineNextConstantThinkTreeJob")]
    internal static class Patch_AbilityAI_ConstantThinkTree
    {
        // Vanilla's own guard before pooling a think-tree job it won't start: never the running or a queued job
        private static void Pool(Pawn pawn, Job job)
        {
            if (job != null && job != pawn.CurJob && !pawn.jobs.jobQueue.Contains(job)) JobMaker.ReturnToPool(job);
        }

        private static bool KeepCast(Pawn pawn, Job cast, int warmupTicksLeft, Job hostility)
        {
            if (hostility.def != JobDefOf.FleeAndCower && hostility.def != JobDefOf.Flee) return true;
            if (warmupTicksLeft >= 0) return true;
            return cast.targetA.Thing is Pawn t && t.HostileTo(pawn);
        }

        static void Postfix(Pawn ___pawn, ref ThinkResult __result)
        {
            // Before the Enabled check: a hold taken just before the AI was switched off still has to be put back
            if (AbilityAICombatAI.Holding) AbilityAICombatAI.CheckHold(___pawn);
            // Also before the Enabled check: a barrier raised just before the AI was switched off still comes down
            // And a group link this AI cast, which comes down once its Word has gone off
            if (AbilityAIDriver.LinksUp > 0 && ___pawn != null)
            {
                try { AbilityAIDriver.LinkCheck(___pawn); }
                catch (Exception e) { Log.ErrorOnce($"[Ability AI] group link check threw for {___pawn.def.defName}: {e}", ___pawn.def.shortHash ^ 0x6C19); }
            }
            if (AbilityAIDriver.BarriersUp > 0 && ___pawn != null)
            {
                try { AbilityAIDriver.BarrierCheck(___pawn); }
                catch (Exception e) { Log.ErrorOnce($"[Ability AI] barrier check threw for {___pawn.def.defName}: {e}", ___pawn.def.shortHash ^ 0x5B31); }
            }
            if (!AbilityAISettings.Enabled) return;
            if (AbilityAIDriver.WarmupChecks > 0 && ___pawn != null)
            {
                try { AbilityAIDriver.CheckWarmup(___pawn); }
                catch (Exception e) { Log.ErrorOnce($"[Ability AI] warmup check threw for {___pawn.def.defName}: {e}", ___pawn.def.shortHash ^ 0x2E47); }
            }
            // An undrafted colonist's hostility response (Attack or Flee) answers every constant-tree check while a
            // threat is near, so without this the AI would never get a look in for a colonist set to anything but
            // Ignore: it would attack or run from a berserk friend instead of calming it. The player's pawns only;
            // everyone else's constant tree keeps priority.
            bool overHostility = false;
            if (__result.IsValid)
            {
                if (!(__result.SourceNode is JobGiver_ConfigurableHostilityResponse)) return;
                overHostility = true;
            }
            if (___pawn == null || !AIAbilitySources.HasAny(___pawn)) return;
            // A job owner decides this pawn's jobs and asks for casts itself (GetCandidates), hostility included
            if (AbilityAIHooks.Owned(___pawn))
            {
                if (DevJobOwner.mode != DevJobOwner.Mode.Off) DevJobOwner.Give(___pawn, ref __result);
                return;
            }
            // The player's pawns with nothing set to autocast stop at one dictionary lookup here
            var control = AbilityAIDriver.ControlOf(___pawn);
            if (control == AbilityAIDriver.Control.None || !AIAbilitySources.AnyWithExtension(___pawn)) return;
            if (overHostility && control != AbilityAIDriver.Control.Player) return;
            // Vanilla starts these jobs against the constant tree and saves the job giver's key in it; with no
            // constant tree a saved job would throw on load.
            var root = ___pawn.thinker?.ConstantThinkTree?.thinkRoot;
            if (root == null) return;
            if (overHostility)
            {
                // A cast this AI started (its job giver is the tree's root, which vanilla never issues from) is
                // under way: the hostility response would replace it on its next check, mid-walk or mid-warmup.
                // Attacking waits for it. Fleeing waits only once the warmup has begun, or when the cast is aimed at
                // the threat itself (a berserk friend being calmed): a long walk to calm someone else across the map
                // shouldn't carry a pawn set to flee into a raid.
                if (AbilityAIDriver.IsOwnCast(___pawn, out int warmupLeft))
                {
                    if (KeepCast(___pawn, ___pawn.CurJob, warmupLeft, __result.Job))
                    {
                        Pool(___pawn, __result.Job);
                        __result = ThinkResult.NoJob;
                    }
                    // Otherwise the flee wins; the driver has nothing to add mid-cast
                    return;
                }
            }
            try
            {
                Job job = AbilityAIDriver.TryGiveJob(___pawn, control);
                // The tree's root as the source: the AI has no think node of its own, so a pawn saved mid-cast would
                // otherwise log a missing think node on load
                if (job != null)
                {
                    // Vanilla pools the think-tree jobs it doesn't start; the hostility job set aside here is one
                    if (overHostility) Pool(___pawn, __result.Job);
                    __result = new ThinkResult(job, root);
                }
            }
            catch (Exception e)
            {
                // Vanilla's constant-tree call has its own try/catch; this runs after it
                Log.ErrorOnce($"[Ability AI] threw for {___pawn.def.defName}: {e}", ___pawn.def.shortHash ^ 0x7A12);
            }

        }
    }
}
