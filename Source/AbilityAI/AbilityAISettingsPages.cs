using System;
using RimWorld;
using UnityEngine;
using Verse;

// The settings window's pages (AbilityAIMod draws the side list that picks one). A page is shown only while something
// loaded uses it, and a page whose feature is switched off, or whose parent's is, is drawn locked: greyed, refusing
// input, its values kept. Every setting is drawn through the helpers at the bottom, which also feed the search: it runs
// the page functions themselves with Search.Indexing set, so a setting a page shows only under some condition is
// found only under the same condition.
namespace AbilityAI
{
    public static partial class AbilityAISettings
    {
        /// <summary>The settings window's pages, in the order the side list draws them.</summary>
        public enum Page : byte
        {
            General,
            OtherFactions,
            Restricted,
            YourPawns,
            Undrafted,
            Recasting,
            ZoneCasting,
            CastMarkers,
            DynamicPriority,
            MentalBreaks,
            Skip,
            Barriers,
            GroupLink,
            HeatVents,
            WornGear,
            Summons,
            Compatibility,
            Debug,
        }

        // The side list puts a heading before the first caster page and the first feature, and a gap before
        // Compatibility
        public const Page FirstCasters = Page.OtherFactions;
        public const Page FirstFeature = Page.DynamicPriority;
        public const Page FirstOther = Page.Compatibility;

        /// <summary>The page has a row in the side list: a feature only while some loaded rule uses it, a compat
        /// setting only while its mod is loaded, the dev log only in dev mode.</summary>
        public static bool Shown(Page page)
        {
            switch (page)
            {
                case Page.Restricted:
                    return AbilityAINpcGates.Used != AbilityAINpcGate.None || ApparelAIAbility.Any || AbilityAIInfo.AnySingleUse
                        || (AbilityAISwitches.Used & AbilityAISwitch.RemoteShieldEnemies) != 0;
                case Page.Recasting: return AbilityAIRecast.Any;
                case Page.ZoneCasting: return AbilityAIZones.Any;
                case Page.CastMarkers: return AbilityAISpots.Any;
                case Page.Skip: return AbilityAIWorker_Skip.UsedByRules;
                case Page.Barriers: return AbilityAIBarrier.Any;
                case Page.GroupLink: return AbilityAIGroupLink.Any;
                case Page.HeatVents: return AbilityAIHeat.Any;
                case Page.WornGear: return ApparelAIAbility.Any;
                case Page.Summons: return AbilityAIWorker_Deploy.UsedByAbilities;
                case Page.Compatibility:
                    return AbilityAICombatAI.Loaded || AbilityAIPerspectiveShift.Loaded || AbilityAISearchAndDestroy.Loaded
                        || VpeSpawnerPatchApplied || BetterAutocastActive;
                case Page.Debug: return Prefs.DevMode;
                default: return true;
            }
        }

        /// <summary>The page whose switch this one's work also needs, drawn above it and indented. Undrafted casting
        /// is your pawns' autocast; recasting, zones and markers are all undrafted work (their work givers check
        /// all three switches).</summary>
        public static Page? Parent(Page page)
        {
            switch (page)
            {
                case Page.Undrafted: return Page.YourPawns;
                case Page.Recasting:
                case Page.ZoneCasting:
                case Page.CastMarkers:
                    return Page.Undrafted;
                default: return null;
            }
        }

        public static int Depth(Page page)
        {
            int depth = 0;
            for (var p = Parent(page); p != null; p = Parent(p.Value)) depth++;
            return depth;
        }

        /// <summary>The highest page above this one whose switch is off, or null.</summary>
        public static Page? ParentOff(Page page)
        {
            Page? off = null;
            for (var p = Parent(page); p != null; p = Parent(p.Value))
                if (!SwitchOn(p.Value)) off = p;
            return off;
        }

        /// <summary>The page's row has an on/off box. Only where off switches code off: calming has no off, Skip has
        /// its three boxes, Summons is a limit, Restricted abilities is a set of separate permissions, and
        /// Compatibility and Debug are settings for other things.</summary>
        public static bool HasSwitch(Page page)
        {
            switch (page)
            {
                case Page.Restricted:
                case Page.MentalBreaks:
                case Page.Skip:
                case Page.Summons:
                case Page.Compatibility:
                case Page.Debug:
                    return false;
                default: return true;
            }
        }

        public static bool SwitchOn(Page page)
        {
            switch (page)
            {
                case Page.General: return Enabled;
                case Page.OtherFactions: return NpcCasting;
                case Page.YourPawns: return PlayerAutocast;
                case Page.Undrafted: return UndraftedAutocast;
                case Page.Recasting: return Recasting;
                case Page.ZoneCasting: return ZoneCasting;
                case Page.CastMarkers: return CastMarkers;
                case Page.DynamicPriority: return DynamicPriority;
                case Page.Barriers: return Barriers;
                case Page.GroupLink: return GroupLinks;
                case Page.HeatVents: return HeatVents;
                case Page.WornGear: return WornGear;
                default: return true;
            }
        }

        public static void SetSwitch(Page page, bool on)
        {
            switch (page)
            {
                case Page.General: Enabled = on; break;
                case Page.OtherFactions: NpcCasting = on; break;
                case Page.YourPawns: PlayerAutocast = on; break;
                case Page.Undrafted: UndraftedAutocast = on; break;
                case Page.Recasting: Recasting = on; break;
                case Page.ZoneCasting: ZoneCasting = on; break;
                case Page.CastMarkers: CastMarkers = on; break;
                case Page.DynamicPriority: DynamicPriority = on; break;
                case Page.Barriers: Barriers = on; break;
                case Page.GroupLink: GroupLinks = on; break;
                case Page.HeatVents: HeatVents = on; break;
                case Page.WornGear: WornGear = on; break;
            }
            if (page == Page.General || page == Page.Recasting || page == Page.CastMarkers) RefreshMarkers();
        }

        // The settings window pauses the game, so markers would otherwise wait for the next check after unpausing to
        // hide or come back
        private static void RefreshMarkers()
        {
            if (Current.ProgramState != ProgramState.Playing) return;
            var maps = Find.Maps;
            for (int i = 0; i < maps.Count; i++)
            {
                RecastSpots.Of(maps[i])?.Refresh();
                CastSpots.Of(maps[i])?.Refresh();
            }
        }

        /// <summary>The mod-wide switch locks every page but General (whose box it is) and Debug; a feature's own
        /// switch, or a parent page's, locks its page. Each page's values are kept for when it comes back on.</summary>
        public static bool PageLocked(Page page) =>
            page != Page.General && page != Page.Debug && (!Enabled || !SwitchOn(page) || ParentOff(page) != null);

        public static void Reset()
        {
            foreach (Page page in Enum.GetValues(typeof(Page)))
            {
                SetSwitch(page, true);
                ResetPage(page);
            }
        }

        /// <summary>The page's settings only: its on/off is the box on its row, which only Reset all touches.</summary>
        public static void ResetPage(Page page)
        {
            switch (page)
            {
                case Page.General:
                    MinGapSeconds = DefaultMinGapSeconds;
                    BuffEnemyRange = DefaultBuffEnemyRange;
                    SpareSleepers = true;
                    break;
                case Page.OtherFactions:
                    Hostiles = NonHostiles = Animals = Mechs = Approach = Unclaimed = GatherWaitNpcs = true;
                    WildAnimals = false;
                    NpcWalkInCombat = true;
                    NpcIdleIntervalTicks = DefaultNpcIdleIntervalTicks;
                    break;
                case Page.Restricted:
                    NpcInstantKill = NpcMaiming = NpcBaseWrecking = false;
                    NpcSingleUseItems = true;
                    RemoteShieldEnemies = false;
                    break;
                case Page.YourPawns:
                    ShowMarker = ChargeGapClose = GatherWaitPlayer = true;
                    ReturnToCover = false;
                    StartMode = AbilityAIAutocastMode.Off;
                    AnimalTraining = true;
                    AnimalfeedMaxRevenge = DefaultAnimalfeedMaxRevenge;
                    AutocastMarker.ClearCache();
                    break;
                case Page.Undrafted:
                    UndraftedIntervalTicks = DefaultUndraftedIntervalTicks;
                    AbilityAIBlockedJobs.Reset();
                    break;
                case Page.Recasting:
                    RecastTrackNewCasts = true;
                    RecastAt = DefaultRecastAt;
                    break;
                case Page.ZoneCasting:
                    ZoneEnchantUpTo = DefaultZoneEnchantUpTo;
                    ZoneMendBelow = DefaultZoneMendBelow;
                    ZoneRechargeBelow = DefaultZoneRechargeBelow;
                    ZoneTimeskipMaxAge = DefaultZoneTimeskipMaxAge;
                    ZoneEnthrallOnlyWithEnemies = true;
                    ZoneConsumeMinCorpses = DefaultZoneConsumeMinCorpses;
                    ZoneHemosmosisMinFilth = DefaultZoneHemosmosisMinFilth;
                    ZoneJoyBelowMood = DefaultZoneJoyBelowMood;
                    ZoneWordsOnSlaves = ZoneLeechPrisoners = true;
                    ZoneLeechSlaves = false;
                    ZoneAllianceBelowGoodwill = DefaultZoneAllianceBelowGoodwill;
                    break;
                case Page.CastMarkers:
                    SpotCropMinCells = DefaultSpotCropMinCells;
                    SpotTreeMinCells = DefaultSpotTreeMinCells;
                    break;
                case Page.DynamicPriority:
                    PriorityPerValue = DefaultPriorityPerValue;
                    MaxPriorityBonus = DefaultMaxPriorityBonus;
                    break;
                case Page.MentalBreaks:
                    CalmBreaks = DefaultCalmBreaks;
                    CalmRange = DefaultCalmRange;
                    BrokenAllies = DefaultBrokenAllies;
                    BreakCasting = false;
                    break;
                case Page.Skip:
                    SkipRepel = SkipRescue = SkipEscape = true;
                    break;
                case Page.Barriers:
                    BarrierMinShooters = DefaultBarrierMinShooters;
                    BarrierDropFraction = DefaultBarrierDropFraction;
                    BarrierDropTicks = DefaultBarrierDropTicks;
                    break;
                case Page.GroupLink:
                    GroupLinkMinTargets = DefaultGroupLinkMinTargets;
                    GroupLinkKeep = false;
                    break;
                case Page.WornGear:
                    MaxDeployedNear = DefaultMaxDeployedNear;
                    break;
                case Page.Summons:
                    MaxSummonedNear = DefaultMaxSummonedNear;
                    break;
                case Page.Compatibility:
                    CaiHoldNpcs = CaiHoldColonists = true;
                    PerspectiveShiftOff = SearchAndDestroyCasts = true;
                    VpeQuietSpawners = true;
                    if (BetterAutocastOwns)
                    {
                        BetterAutocastOwns = false;
                        AbilityAIAutocast.NotifyOwnerChanged();
                    }
                    break;
                case Page.Debug:
                    DebugLog = false;
                    break;
            }
        }

        public static string PageLabel(Page page) => ("AAI_Page_" + page).Translate();

        // General's description is the mod-wide switch's
        private static string PageDesc(Page page) => (page == Page.General ? "AAI_Enabled_Desc" : "AAI_Page_" + page + "_Desc").Translate();

        public static string PageKey(Page page) => page.ToString();

        public static readonly SettingsSearch Search = new SettingsSearch(BuildSearchIndex);

        private static void BuildSearchIndex()
        {
            var list = new Listing_Standard();
            foreach (Page page in Enum.GetValues(typeof(Page)))
            {
                if (!Shown(page)) continue;
                Search.IndexPage(PageKey(page), PageLabel(page) + " " + PageDesc(page));
                DoPageBody(list, page);
            }
        }

        private const float IndentWidth = 24f;
        private const float DescIndent = 18f;
        private const float DescGap = 8f;
        private static readonly Color LockedVeil = new Color(0.1f, 0.1f, 0.1f, 0.55f);
        // A setting the search doesn't match is dimmed but still works
        private const float SearchDimAlpha = 0.45f;
        private static readonly Color SearchVeil = new Color(0.1f, 0.1f, 0.1f, 0.4f);

        public static void DoPage(Listing_Standard list, Page page)
        {
            bool titleHit = Search.TitleHit(PageKey(page));
            string title = PageLabel(page), desc = PageDesc(page);
            Text.Font = GameFont.Medium;
            list.Label(titleHit ? Search.Mark(title) : title);
            Text.Font = GameFont.Small;
            Note(list, titleHit ? Search.Mark(desc) : desc);
            if (page != Page.General && page != Page.Debug)
            {
                if (!Enabled) Banner(list, "AAI_ModOffPage".Translate());
                else if (!SwitchOn(page)) Banner(list, "AAI_PageOff".Translate(title));
                else if (ParentOff(page) is Page off) Banner(list, "AAI_ParentOffPage".Translate(PageLabel(off)));
            }
            list.Gap(6f);
            bool locked = PageLocked(page);
            float lockedTop = list.CurHeight;
            // GUI.enabled turns every Widgets button and checkbox into a no-op. Not the sliders, which take any mouse
            // press over them: AbilityAIMod uses up presses over a locked page before it is drawn.
            bool wasEnabled = GUI.enabled;
            if (locked) GUI.enabled = false;
            try
            {
                DoPageBody(list, page);
            }
            finally
            {
                GUI.enabled = wasEnabled;
                GUI.color = Color.white;
                Text.Font = GameFont.Small;
            }
            // A veil rather than a dimmer GUI.color: the sliders put the colour back to white as they draw
            if (locked) Widgets.DrawBoxSolid(new Rect(0f, lockedTop, list.ColumnWidth, list.CurHeight - lockedTop), LockedVeil);
        }

        private static void DoPageBody(Listing_Standard list, Page page)
        {
            switch (page)
            {
                case Page.General: DoGeneral(list); break;
                case Page.OtherFactions: DoOtherFactions(list); break;
                case Page.Restricted: DoRestricted(list); break;
                case Page.YourPawns: DoYourPawns(list); break;
                case Page.Undrafted: DoUndrafted(list); break;
                case Page.Recasting: DoRecasting(list); break;
                case Page.ZoneCasting: DoZoneCasting(list); break;
                case Page.CastMarkers: DoCastMarkers(list); break;
                case Page.DynamicPriority: DoDynamicPriority(list); break;
                case Page.MentalBreaks: DoMentalBreaks(list); break;
                case Page.Skip: DoSkip(list); break;
                case Page.Barriers: DoBarriers(list); break;
                case Page.GroupLink: DoGroupLink(list); break;
                case Page.WornGear: DoWornGear(list); break;
                case Page.Summons: DoSummons(list); break;
                case Page.Compatibility: DoCompatibility(list); break;
                case Page.Debug: DoDebug(list); break;
                default: Note(list, "AAI_NothingToSet".Translate()); break;
            }
        }
        private static void DoGeneral(Listing_Standard list)
        {
            MinGapSeconds = Mathf.Round(Slider(list, "AAI_MinGap", "AAI_MinGap".Translate(MinGapSeconds.ToString("0.#")),
                MinGapSeconds, 0f, 30f, "") * 2f) / 2f;
            Hint(list, "AAI_MinGap_Desc");
            Gap(list);
            BuffEnemyRange = Mathf.RoundToInt(Slider(list, "AAI_BuffEnemyRange",
                BuffEnemyRange > 0 ? "AAI_BuffEnemyRange".Translate(BuffEnemyRange) : "AAI_BuffEnemyRange_Off".Translate(),
                BuffEnemyRange, 0f, 60f));
            Gap(list);
            Check(list, "AAI_SpareSleepers", ref SpareSleepers);
        }

        private static void DoOtherFactions(Listing_Standard list)
        {
            Section(list, "AAI_Who");
            In(list);
            Check(list, "AAI_Hostiles", ref Hostiles);
            Check(list, "AAI_NonHostiles", ref NonHostiles);
            Check(list, "AAI_Animals", ref Animals);
            Check(list, "AAI_WildAnimals", ref WildAnimals);
            Check(list, "AAI_Mechs", ref Mechs);
            Out(list);
            Hint(list, "AAI_Who_Desc");
            Section(list, "AAI_What");
            Check(list, "AAI_Unclaimed", ref Unclaimed);
            Check(list, "AAI_Approach", ref Approach);
            Check(list, "AAI_NpcWalkInCombat", ref NpcWalkInCombat);
            NpcIdleIntervalTicks = Mathf.RoundToInt(Slider(list, "AAI_NpcIdleInterval",
                "AAI_NpcIdleInterval".Translate(NpcIdleIntervalTicks, (NpcIdleIntervalTicks / 60f).ToString("0.#")),
                NpcIdleIntervalTicks, 30f, 600f) / 10f) * 10;
            // Only with a rule that waits, such as the Runesmith Invokes
            if (AbilityAIGather.Any)
                Check(list, "AAI_GatherWait", ref GatherWaitNpcs, "AAI_GatherWaitNpcs_Tip");
        }

        // Each permission only with a rule that needs it: the gates with a rule that has the gate (VPE's addon paths,
        // Alpha Animals), single-use gear with a rule on worn gear or a single-use ability (VRE Sanguophage's deathrest
        // gifts), the remote shield with Biotech's rule
        private static void DoRestricted(Listing_Standard list)
        {
            var gates = AbilityAINpcGates.Used;
            if (gates != AbilityAINpcGate.None)
            {
                Section(list, "AAI_Section_Dangerous");
                if ((gates & AbilityAINpcGate.InstantKill) != 0) Check(list, "AAI_NpcInstantKill", ref NpcInstantKill);
                if ((gates & AbilityAINpcGate.Maiming) != 0) Check(list, "AAI_NpcMaiming", ref NpcMaiming);
                if ((gates & AbilityAINpcGate.BaseWrecking) != 0) Check(list, "AAI_NpcBaseWrecking", ref NpcBaseWrecking);
                Hint(list, "AAI_Dangerous_Desc");
            }
            if (ApparelAIAbility.Any || AbilityAIInfo.AnySingleUse)
            {
                Section(list, "AAI_Section_SingleUse");
                Check(list, "AAI_NpcSingleUseItems", ref NpcSingleUseItems);
            }
            if ((AbilityAISwitches.Used & AbilityAISwitch.RemoteShieldEnemies) != 0)
            {
                Section(list, "AAI_Section_Mechanitor");
                Check(list, "AAI_RemoteShieldEnemies", ref RemoteShieldEnemies);
            }
        }

        private static void DoYourPawns(Listing_Standard list)
        {
            Section(list, "AAI_StartMode", "AAI_StartMode_Tip");
            In(list);
            if (Radio(list, "AAI_StartMode_Off", StartMode == AbilityAIAutocastMode.Off)) StartMode = AbilityAIAutocastMode.Off;
            if (Radio(list, "AAI_StartMode_Stationary", StartMode == AbilityAIAutocastMode.Stationary)) StartMode = AbilityAIAutocastMode.Stationary;
            if (Radio(list, "AAI_StartMode_Full", StartMode == AbilityAIAutocastMode.Full)) StartMode = AbilityAIAutocastMode.Full;
            Out(list);
            Gap(list);
            Check(list, "AAI_ShowMarker", ref ShowMarker);
            Check(list, "AAI_ChargeGapClose", ref ChargeGapClose);
            if (AbilityAIAnimalTraining.Any)
            {
                bool was = AnimalTraining;
                Check(list, "AAI_AnimalTraining", ref AnimalTraining);
                if (was != AnimalTraining) AutocastMarker.ClearCache();
            }
            if (AbilityAIGather.Any)
                Check(list, "AAI_GatherWait", ref GatherWaitPlayer, "AAI_GatherWaitPlayer_Tip");
            if (AbilityAIWorker_Bloodfeed.FeedsOnAnimals)
                AnimalfeedMaxRevenge = Mathf.Round(Slider(list, "AAI_AnimalfeedMaxRevenge",
                    "AAI_AnimalfeedMaxRevenge".Translate(Mathf.RoundToInt(AnimalfeedMaxRevenge * 100f)), AnimalfeedMaxRevenge, 0f, 1f) * 20f) / 20f;
            Section(list, "AAI_ReturnTo", "AAI_ReturnTo_Tip");
            In(list);
            if (Radio(list, "AAI_ReturnTo_Original", !ReturnToCover)) ReturnToCover = false;
            if (Radio(list, "AAI_ReturnTo_Cover", ReturnToCover)) ReturnToCover = true;
            Out(list);
        }

        private static void DoUndrafted(Listing_Standard list)
        {
            UndraftedIntervalTicks = Mathf.RoundToInt(Slider(list, "AAI_UndraftedInterval",
                "AAI_UndraftedInterval".Translate(UndraftedIntervalTicks, (UndraftedIntervalTicks / 60f).ToString("0.#")),
                UndraftedIntervalTicks, 30f, 1200f) / 10f) * 10;
            if (Button(list, "AAI_BlockedJobs", "AAI_BlockedJobs".Translate(AbilityAIBlockedJobs.Count)))
                Find.WindowStack.Add(new Dialog_BlockedJobs());
        }

        private static void DoRecasting(Listing_Standard list)
        {
            Check(list, "AAI_RecastTrackNewCasts", ref RecastTrackNewCasts);
            RecastAt = Mathf.Round(Slider(list, "AAI_RecastAt",
                RecastAt <= 0f ? "AAI_RecastAt_Gone".Translate() : "AAI_RecastAt".Translate(Mathf.RoundToInt(RecastAt * 100f)),
                RecastAt, 0f, 0.5f) * 100f) / 100f;
            Hint(list, "AAI_Recast_Desc");
        }

        // Only the rows some rule reads: without VPE's Technomancer psycasts there is no Enchant row
        private static void DoZoneCasting(Listing_Standard list)
        {
            if (AbilityAIZones.Uses(AbilityAIZoneTarget.QualityItems))
                ZoneEnchantUpTo = (QualityCategory)Mathf.RoundToInt(Slider(list, "AAI_ZoneEnchantUpTo",
                    "AAI_ZoneEnchantUpTo".Translate(ZoneEnchantUpTo.GetLabel()),
                    (float)ZoneEnchantUpTo, (float)QualityCategory.Normal, (float)QualityCategory.Masterwork));
            if (AbilityAIZones.Uses(AbilityAIZoneTarget.Damaged))
                ZoneMendBelow = Mathf.Round(Slider(list, "AAI_ZoneMendBelow",
                    "AAI_ZoneMendBelow".Translate(Mathf.RoundToInt(ZoneMendBelow * 100f)), ZoneMendBelow, 0.1f, 1f) * 20f) / 20f;
            if (AbilityAIZones.Uses(AbilityAIZoneTarget.Rechargeable))
                ZoneRechargeBelow = Mathf.Round(Slider(list, "AAI_ZoneRechargeBelow",
                    "AAI_ZoneRechargeBelow".Translate(Mathf.RoundToInt(ZoneRechargeBelow * 100f)), ZoneRechargeBelow, 0.1f, 1f) * 20f) / 20f;
            if (AbilityAIZones.Uses(AbilityAIZoneTarget.Unfinished))
                ZoneTimeskipMaxAge = Mathf.RoundToInt(Slider(list, "AAI_ZoneTimeskipMaxAge",
                    "AAI_ZoneTimeskipMaxAge".Translate(ZoneTimeskipMaxAge), ZoneTimeskipMaxAge, 14f, 120f));
            if (AbilityAIZones.Uses(AbilityAIZoneTarget.HumanlikeCorpses))
                Check(list, "AAI_ZoneEnthrallOnlyWithEnemies", ref ZoneEnthrallOnlyWithEnemies);
            if (AbilityAIZones.Uses(AbilityAIZoneTarget.ConsumableCorpses))
                ZoneConsumeMinCorpses = Mathf.RoundToInt(Slider(list, "AAI_ZoneConsumeMinCorpses",
                    "AAI_ZoneConsumeMinCorpses".Translate(ZoneConsumeMinCorpses), ZoneConsumeMinCorpses, 1f, 20f));
            if (AbilityAIZones.Uses(AbilityAIZoneTarget.BloodFilth))
                ZoneHemosmosisMinFilth = Mathf.RoundToInt(Slider(list, "AAI_ZoneHemosmosisMinFilth",
                    "AAI_ZoneHemosmosisMinFilth".Translate(ZoneHemosmosisMinFilth), ZoneHemosmosisMinFilth, 1f, 40f));
            if (AbilityAIZones.Uses(AbilityAIZoneTarget.LowMood))
                ZoneJoyBelowMood = Mathf.Round(Slider(list, "AAI_ZoneJoyBelowMood",
                    "AAI_ZoneJoyBelowMood".Translate(Mathf.RoundToInt(ZoneJoyBelowMood * 100f)), ZoneJoyBelowMood, 0.05f, 0.9f) * 20f) / 20f;
            if (AbilityAIZones.Uses(AbilityAIZoneTarget.LowMood) || AbilityAIZones.Uses(AbilityAIZoneTarget.Inspirable)
                || AbilityAIZones.Uses(AbilityAIZoneTarget.ColonistsWithout))
                Check(list, "AAI_ZoneWordsOnSlaves", ref ZoneWordsOnSlaves);
            if (AbilityAIZones.Uses(AbilityAIZoneTarget.Visitors))
                ZoneAllianceBelowGoodwill = Mathf.RoundToInt(Slider(list, "AAI_ZoneAllianceBelowGoodwill",
                    "AAI_ZoneAllianceBelowGoodwill".Translate(ZoneAllianceBelowGoodwill), ZoneAllianceBelowGoodwill, -75f, 100f) / 5f) * 5;
            if (AbilityAIZones.Uses(AbilityAIZoneTarget.LeechHosts))
            {
                Check(list, "AAI_ZoneLeechPrisoners", ref ZoneLeechPrisoners);
                Check(list, "AAI_ZoneLeechSlaves", ref ZoneLeechSlaves);
            }
            Hint(list, "AAI_Zone_Desc");
        }

        private static void DoCastMarkers(Listing_Standard list)
        {
            if (AbilityAISpots.Uses(AbilityAISpotKind.Crops))
                SpotCropMinCells = Mathf.RoundToInt(Slider(list, "AAI_SpotCropMinCells",
                    "AAI_SpotCropMinCells".Translate(SpotCropMinCells), SpotCropMinCells, 1f, 100f));
            if (AbilityAISpots.Uses(AbilityAISpotKind.Trees))
                SpotTreeMinCells = Mathf.RoundToInt(Slider(list, "AAI_SpotTreeMinCells",
                    "AAI_SpotTreeMinCells".Translate(SpotTreeMinCells), SpotTreeMinCells, 1f, 40f));
            Hint(list, "AAI_Spot_Desc");
        }

        private static void DoDynamicPriority(Listing_Standard list)
        {
            PriorityPerValue = Mathf.Round(Slider(list, "AAI_PriorityPerValue",
                "AAI_PriorityPerValue".Translate(PriorityPerValue.ToString("0.0#")), PriorityPerValue, 0.1f, 2f) * 20f) / 20f;
            MaxPriorityBonus = Mathf.Round(Slider(list, "AAI_MaxPriorityBonus",
                "AAI_MaxPriorityBonus".Translate(MaxPriorityBonus.ToString("0.#")), MaxPriorityBonus, 0f, 5f) * 2f) / 2f;
        }

        private static void DoMentalBreaks(Listing_Standard list)
        {
            Section(list, "AAI_CalmBreaks", "AAI_CalmBreaks_Tip");
            In(list);
            if (Radio(list, "AAI_CalmBreaks_Aggressive", CalmBreaks == AbilityAICalmBreaks.Aggressive))
                CalmBreaks = AbilityAICalmBreaks.Aggressive;
            if (Radio(list, "AAI_CalmBreaks_Major", CalmBreaks == AbilityAICalmBreaks.MajorAndExtreme))
                CalmBreaks = AbilityAICalmBreaks.MajorAndExtreme;
            if (Radio(list, "AAI_CalmBreaks_Any", CalmBreaks == AbilityAICalmBreaks.Any))
                CalmBreaks = AbilityAICalmBreaks.Any;
            Gap(list, 6f);
            CalmRange = Mathf.Round(Slider(list, "AAI_CalmRange", "AAI_CalmRange".Translate(CalmRange.ToString("0")), CalmRange, 5f, 60f));
            Out(list);
            Section(list, "AAI_BrokenAllies", "AAI_BrokenAllies_Tip");
            In(list);
            if (Radio(list, "AAI_BrokenAllies_Never", BrokenAllies == AbilityAIBrokenAllies.Never))
                BrokenAllies = AbilityAIBrokenAllies.Never;
            if (Radio(list, "AAI_BrokenAllies_Harmless", BrokenAllies == AbilityAIBrokenAllies.HarmlessOnly))
                BrokenAllies = AbilityAIBrokenAllies.HarmlessOnly;
            if (Radio(list, "AAI_BrokenAllies_Any", BrokenAllies == AbilityAIBrokenAllies.Any))
                BrokenAllies = AbilityAIBrokenAllies.Any;
            Out(list);
            Section(list, "AAI_Section_Breaks");
            Check(list, "AAI_BreakCasting", ref BreakCasting);
        }

        private static void DoSkip(Listing_Standard list)
        {
            Check(list, "AAI_SkipRepel", ref SkipRepel);
            Check(list, "AAI_SkipRescue", ref SkipRescue);
            Check(list, "AAI_SkipEscape", ref SkipEscape);
        }

        private static void DoBarriers(Listing_Standard list)
        {
            BarrierMinShooters = Mathf.RoundToInt(Slider(list, "AAI_BarrierMinShooters",
                "AAI_BarrierMinShooters".Translate(BarrierMinShooters), BarrierMinShooters, 1f, 10f));
            BarrierDropFraction = Mathf.Round(Slider(list, "AAI_BarrierDropFraction",
                "AAI_BarrierDropFraction".Translate(Mathf.RoundToInt(BarrierDropFraction * 100f)), BarrierDropFraction, 0.1f, 1f) * 20f) / 20f;
            BarrierDropTicks = Mathf.RoundToInt(Slider(list, "AAI_BarrierDropSeconds",
                "AAI_BarrierDropSeconds".Translate((BarrierDropTicks / 60f).ToString("0.#")), BarrierDropTicks, 0f, 600f) / 30f) * 30;
            Hint(list, "AAI_Barrier_Desc");
        }

        private static void DoGroupLink(Listing_Standard list)
        {
            GroupLinkMinTargets = Mathf.RoundToInt(Slider(list, "AAI_GroupLinkMinTargets",
                "AAI_GroupLinkMinTargets".Translate(GroupLinkMinTargets), GroupLinkMinTargets, 2f, 10f));
            Check(list, "AAI_GroupLinkKeep", ref GroupLinkKeep);
            Hint(list, "AAI_GroupLink_Desc");
        }

        private static void DoWornGear(Listing_Standard list)
        {
            // Only with a Deploy rule on gear (Anomaly's turret pack, modded drone packs)
            if (!AbilityAIWorker_Deploy.UsedByGear)
            {
                Note(list, "AAI_NothingToSet".Translate());
                return;
            }
            Section(list, "AAI_Section_Deploy");
            MaxDeployedNear = Mathf.RoundToInt(Slider(list, "AAI_MaxDeployedNear",
                "AAI_MaxDeployedNear".Translate(MaxDeployedNear), MaxDeployedNear, 1f, 6f));
        }

        private static void DoSummons(Listing_Standard list)
        {
            MaxSummonedNear = Mathf.RoundToInt(Slider(list, "AAI_MaxSummonedNear",
                "AAI_MaxSummonedNear".Translate(MaxSummonedNear), MaxSummonedNear, 1f, 10f));
        }

        // A section per other mod, each only while that mod is loaded
        private static void DoCompatibility(Listing_Standard list)
        {
            if (AbilityAICombatAI.Loaded)
            {
                Section(list, "AAI_Section_Cai");
                Check(list, "AAI_CaiHoldNpcs", ref CaiHoldNpcs);
                if (AbilityAICombatAI.SeesAutoControl)
                    Check(list, "AAI_CaiHoldColonists", ref CaiHoldColonists);
                Hint(list, "AAI_Cai_Desc");
            }
            if (AbilityAIPerspectiveShift.Loaded)
            {
                Section(list, "AAI_Section_PerspectiveShift");
                Check(list, "AAI_PerspectiveShiftOff", ref PerspectiveShiftOff);
            }
            if (AbilityAISearchAndDestroy.Loaded)
            {
                Section(list, "AAI_Section_SearchAndDestroy");
                Check(list, "AAI_SearchAndDestroyCasts", ref SearchAndDestroyCasts);
            }
            if (VpeSpawnerPatchApplied)
            {
                Section(list, "AAI_Section_Vpe");
                Check(list, "AAI_VpeQuietSpawners", ref VpeQuietSpawners);
            }
            if (BetterAutocastActive)
            {
                bool before = BetterAutocastOwns;
                Section(list, "AAI_AutocastOwner", "AAI_AutocastOwner_Tip");
                In(list);
                if (Radio(list, "AAI_AutocastOwner_AbilityAI", !BetterAutocastOwns)) BetterAutocastOwns = false;
                if (Radio(list, "AAI_AutocastOwner_BetterAutocast", BetterAutocastOwns)) BetterAutocastOwns = true;
                Out(list);
                if (before != BetterAutocastOwns) AbilityAIAutocast.NotifyOwnerChanged();
            }
        }

        private static void DoDebug(Listing_Standard list)
        {
            bool wasLogging = DebugLog;
            Check(list, "AAI_DebugLog", ref DebugLog);
            // Inside the scroll view: a throwing handler would leave it unclosed and break the window's layout
            if (DebugLog && !wasLogging)
            {
                try { DebugLogSwitchedOn?.Invoke(); }
                catch (Exception e) { Log.Error($"[Ability AI] Switching on the dev log's extras failed: {e}"); }
            }
        }

        // Each helper below records its setting and returns while the search indexes, and otherwise draws it with its
        // explanation under it: gold words and a gold bar when it matches, dimmed when the search is on and it doesn't.

        private static Color Ink(bool dim) => dim ? new Color(1f, 1f, 1f, SearchDimAlpha) : Color.white;

        // descKey null: the key's _Tip; "": no explanation. The explanation's key also names the setting when given,
        // since two pages share the GatherWait label
        private static string DescOf(string key, string descKey) =>
            descKey == "" ? null : (descKey ?? key + "_Tip").Translate().ToString();

        private static void Check(Listing_Standard list, string key, ref bool value, string descKey = null)
        {
            string label = key.Translate(), desc = DescOf(key, descKey), id = descKey.NullOrEmpty() ? key : descKey;
            if (Search.Indexing)
            {
                Search.Add(id, label + " " + desc);
                return;
            }
            bool hit = Search.Hit(id), dim = Search.Dims(id);
            float top = list.CurHeight;
            GUI.color = Ink(dim);
            list.CheckboxLabeled(hit ? Search.Mark(label) : label, ref value);
            GUI.color = Color.white;
            Desc(list, desc, DescIndent, hit, dim);
            if (hit) MarkSetting(list, top);
        }

        // label: the line above the slider, with its value in it. Returns the slider's raw value for the caller to
        // round, and the value unchanged while indexing
        private static float Slider(Listing_Standard list, string key, string label, float value, float min, float max, string descKey = null)
        {
            string desc = DescOf(key, descKey);
            if (Search.Indexing)
            {
                Search.Add(key, label + " " + desc);
                return value;
            }
            bool hit = Search.Hit(key), dim = Search.Dims(key);
            float top = list.CurHeight;
            GUI.color = Ink(dim);
            list.Label(hit ? Search.Mark(label) : label);
            GUI.color = Color.white;
            Rect rail = list.GetRect(22f);
            float moved = Widgets.HorizontalSlider(rail, value, min, max);
            // The slider sets its own colours, hence a veil drawn over it
            if (dim) Widgets.DrawBoxSolid(rail, SearchVeil);
            list.Gap(list.verticalSpacing);
            Desc(list, desc, 0f, hit, dim);
            if (hit) MarkSetting(list, top);
            return moved;
        }

        private static bool Radio(Listing_Standard list, string key, bool active)
        {
            string label = key.Translate(), desc = DescOf(key, null);
            if (Search.Indexing)
            {
                Search.Add(key, label + " " + desc);
                return false;
            }
            bool hit = Search.Hit(key), dim = Search.Dims(key);
            float top = list.CurHeight;
            GUI.color = Ink(dim);
            bool clicked = list.RadioButton(hit ? Search.Mark(label) : label, active);
            GUI.color = Color.white;
            Desc(list, desc, DescIndent, hit, dim);
            if (hit) MarkSetting(list, top);
            return clicked;
        }

        private static bool Button(Listing_Standard list, string key, string label)
        {
            string desc = DescOf(key, null);
            if (Search.Indexing)
            {
                Search.Add(key, label + " " + desc);
                return false;
            }
            bool hit = Search.Hit(key), dim = Search.Dims(key);
            float top = list.CurHeight;
            Rect rect = list.GetRect(30f);
            rect.width = Mathf.Min(rect.width, 320f);
            GUI.color = Ink(dim);
            bool clicked = Widgets.ButtonText(rect, hit ? Search.Mark(label) : label);
            GUI.color = Color.white;
            list.Gap(list.verticalSpacing);
            Desc(list, desc, 0f, hit, dim);
            if (hit) MarkSetting(list, top);
            return clicked;
        }

        // A section's title counts toward each of its settings in the search, so "raider radius" finds a radius under a
        // section about raiders. Its explanation, when it has one, is searched like a setting of its own
        private static void Section(Listing_Standard list, string key, string descKey = null)
        {
            string text = key.Translate();
            if (Search.Indexing)
            {
                Search.Section(key, text);
                if (descKey != null) Search.Add(descKey, descKey.Translate());
                return;
            }
            list.Gap(10f);
            GUI.color = Ink(Search.SectionDims(key));
            list.Label((Search.SectionHit(key) ? Search.Mark(text) : text).Colorize(ColoredText.TipSectionTitleColor));
            GUI.color = Color.white;
            if (descKey != null) Hint(list, descKey);
        }

        // Explanations of a whole page or section: found by the search like a setting
        private static void Hint(Listing_Standard list, string key)
        {
            string text = key.Translate();
            if (Search.Indexing)
            {
                Search.Add(key, text);
                return;
            }
            bool hit = Search.Hit(key);
            float top = list.CurHeight;
            Desc(list, text, 0f, hit, Search.Dims(key));
            if (hit) MarkSetting(list, top);
        }

        private static void Note(Listing_Standard list, string text)
        {
            if (!Search.Indexing) Desc(list, text, 0f, false, false);
        }

        // Ends with a gap that belongs to the space between settings, which MarkSetting leaves out of the bar
        private static void Desc(Listing_Standard list, string text, float indent, bool hit, bool dim)
        {
            if (text.NullOrEmpty())
            {
                list.Gap(DescGap);
                return;
            }
            if (hit) text = Search.Mark(text);
            Text.Font = GameFont.Tiny;
            var ink = Color.gray;
            if (dim) ink.a *= SearchDimAlpha;
            GUI.color = ink;
            float width = list.ColumnWidth - indent;
            Rect rect = list.GetRect(Text.CalcHeight(text, width));
            Widgets.Label(new Rect(rect.x + indent, rect.y, width, rect.height), text);
            GUI.color = Color.white;
            Text.Font = GameFont.Small;
            list.Gap(DescGap);
        }

        private static void MarkSetting(Listing_Standard list, float top) =>
            Search.MarkRect(new Rect(0f, top - 3f, list.ColumnWidth, list.CurHeight - DescGap - top + 6f));

        private static void Gap(Listing_Standard list, float height = 12f)
        {
            if (!Search.Indexing) list.Gap(height);
        }

        // Listing.Indent moves the left edge only; without narrowing the column too, indented rows (and their
        // checkboxes, drawn at the right edge) would run past the scroll view
        private static void In(Listing_Standard list)
        {
            if (Search.Indexing) return;
            list.Indent(IndentWidth);
            list.ColumnWidth -= IndentWidth;
        }

        private static void Out(Listing_Standard list)
        {
            if (Search.Indexing) return;
            list.Outdent(IndentWidth);
            list.ColumnWidth += IndentWidth;
        }

        // Drawn before the lock, so it reads at full strength above the greyed settings
        private static void Banner(Listing_Standard list, string text)
        {
            list.Gap(4f);
            Rect r = list.GetRect(Text.CalcHeight(text, list.ColumnWidth - 16f) + 10f);
            Widgets.DrawBoxSolid(r, new Color(0f, 0f, 0f, 0.25f));
            Widgets.DrawBox(r);
            GUI.color = ColoredText.SubtleGrayColor;
            Widgets.Label(r.ContractedBy(8f, 5f), text);
            GUI.color = Color.white;
        }
    }
}
