using System;
using RimWorld;
using UnityEngine;
using Verse;

// The settings window's pages (AbilityAIMod draws the side list that picks one). A page is shown only while something
// loaded uses it, and a page whose feature is switched off is drawn locked: greyed, refusing input, its values kept.
namespace AbilityAI
{
    public static partial class AbilityAISettings
    {
        /// <summary>The settings window's pages, in the order the side list draws them.</summary>
        public enum Page : byte
        {
            General,
            OtherFactions,
            YourPawns,
            MentalBreaks,
            Recasting,
            ZoneCasting,
            CastMarkers,
            Skip,
            Barriers,
            GroupLink,
            HeatVents,
            WornGear,
            Summons,
            Compatibility,
            Debug,
        }

        // The side list puts its "Features" heading before the first feature and a gap before Compatibility
        public const Page FirstFeature = Page.Recasting;
        public const Page FirstOther = Page.Compatibility;

        /// <summary>The page has a row in the side list: a feature only while some loaded rule uses it, a compat
        /// setting only while its mod is loaded, the dev log only in dev mode.</summary>
        public static bool Shown(Page page)
        {
            switch (page)
            {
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

        /// <summary>The page's row has an on/off box. Only where off switches code off: calming has no off, Skip has
        /// its three boxes, Summons is a limit, and Compatibility and Debug are settings for other things.</summary>
        public static bool HasSwitch(Page page)
        {
            switch (page)
            {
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
                case Page.Recasting: return Recasting;
                case Page.ZoneCasting: return ZoneCasting;
                case Page.CastMarkers: return CastMarkers;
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
                case Page.Recasting: Recasting = on; break;
                case Page.ZoneCasting: ZoneCasting = on; break;
                case Page.CastMarkers: CastMarkers = on; break;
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
        /// switch locks its page. Each page's values are kept for when it comes back on.</summary>
        public static bool PageLocked(Page page) =>
            page != Page.General && page != Page.Debug && (!Enabled || !SwitchOn(page));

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
                    DynamicPriority = true;
                    PriorityPerValue = DefaultPriorityPerValue;
                    MaxPriorityBonus = DefaultMaxPriorityBonus;
                    RemoteShieldEnemies = false;
                    break;
                case Page.OtherFactions:
                    Hostiles = NonHostiles = Animals = Mechs = Approach = Unclaimed = GatherWaitNpcs = true;
                    NpcInstantKill = NpcMaiming = NpcBaseWrecking = false;
                    NpcSingleUseItems = NpcWalkInCombat = true;
                    NpcIdleIntervalTicks = DefaultNpcIdleIntervalTicks;
                    break;
                case Page.YourPawns:
                    UndraftedAutocast = ShowMarker = ChargeGapClose = GatherWaitPlayer = true;
                    ReturnToCover = false;
                    UndraftedIntervalTicks = DefaultUndraftedIntervalTicks;
                    AbilityAIBlockedJobs.Reset();
                    break;
                case Page.MentalBreaks:
                    CalmBreaks = DefaultCalmBreaks;
                    CalmRange = DefaultCalmRange;
                    BrokenAllies = DefaultBrokenAllies;
                    BreakCasting = false;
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
                    ZoneJoyBelowMood = DefaultZoneJoyBelowMood;
                    ZoneWordsOnSlaves = ZoneLeechPrisoners = true;
                    ZoneLeechSlaves = false;
                    ZoneAllianceBelowGoodwill = DefaultZoneAllianceBelowGoodwill;
                    break;
                case Page.CastMarkers:
                    SpotCropMinCells = DefaultSpotCropMinCells;
                    SpotTreeMinCells = DefaultSpotTreeMinCells;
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

        // General's row describes the mod-wide switch; the other rows describe their page
        public static string PageTip(Page page) => (page == Page.General ? "AAI_Enabled_Tip" : "AAI_Page_" + page + "_Desc").Translate();

        private const float IndentWidth = 24f;
        private static readonly Color LockedVeil = new Color(0.1f, 0.1f, 0.1f, 0.55f);

        public static void DoPage(Listing_Standard list, Page page)
        {
            Text.Font = GameFont.Medium;
            list.Label(PageLabel(page));
            Text.Font = GameFont.Small;
            Hint(list, page == Page.General ? "AAI_Enabled_Desc" : "AAI_Page_" + page + "_Desc");
            if (page != Page.General && page != Page.Debug)
            {
                if (!Enabled) Banner(list, "AAI_ModOffPage".Translate());
                else if (!SwitchOn(page)) Banner(list, "AAI_PageOff".Translate(PageLabel(page)));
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
                switch (page)
                {
                    case Page.General: DoGeneral(list); break;
                    case Page.OtherFactions: DoOtherFactions(list); break;
                    case Page.YourPawns: DoYourPawns(list); break;
                    case Page.MentalBreaks: DoMentalBreaks(list); break;
                    case Page.Recasting: DoRecasting(list); break;
                    case Page.ZoneCasting: DoZoneCasting(list); break;
                    case Page.CastMarkers: DoCastMarkers(list); break;
                    case Page.Skip: DoSkip(list); break;
                    case Page.Barriers: DoBarriers(list); break;
                    case Page.GroupLink: DoGroupLink(list); break;
                    case Page.WornGear: DoWornGear(list); break;
                    case Page.Summons: DoSummons(list); break;
                    case Page.Compatibility: DoCompatibility(list); break;
                    case Page.Debug: DoDebug(list); break;
                    default: Hint(list, "AAI_NothingToSet"); break;
                }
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

        private static void DoGeneral(Listing_Standard list)
        {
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
            // Only with a rule that names it (Biotech's Remote shield)
            if ((AbilityAISwitches.Used & AbilityAISwitch.RemoteShieldEnemies) != 0)
            {
                Section(list, "AAI_Section_Mechanitor");
                list.CheckboxLabeled("AAI_RemoteShieldEnemies".Translate(), ref RemoteShieldEnemies, "AAI_RemoteShieldEnemies_Tip".Translate());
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
            list.CheckboxLabeled("AAI_ShowMarker".Translate(), ref ShowMarker, "AAI_ShowMarker_Tip".Translate());
            list.CheckboxLabeled("AAI_ChargeGapClose".Translate(), ref ChargeGapClose, "AAI_ChargeGapClose_Tip".Translate());
            if (AbilityAIGather.Any)
                list.CheckboxLabeled("AAI_GatherWait".Translate(), ref GatherWaitPlayer, "AAI_GatherWaitPlayer_Tip".Translate());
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

        private static void DoRecasting(Listing_Standard list)
        {
            list.CheckboxLabeled("AAI_RecastTrackNewCasts".Translate(), ref RecastTrackNewCasts, "AAI_RecastTrackNewCasts_Tip".Translate());
            list.Label(RecastAt <= 0f ? "AAI_RecastAt_Gone".Translate() : "AAI_RecastAt".Translate(Mathf.RoundToInt(RecastAt * 100f)),
                -1f, "AAI_RecastAt_Tip".Translate());
            RecastAt = Mathf.Round(list.Slider(RecastAt, 0f, 0.5f) * 100f) / 100f;
            Hint(list, "AAI_Recast_Desc");
        }

        // Only the rows some rule reads: without VPE's Technomancer psycasts there is no Enchant row
        private static void DoZoneCasting(Listing_Standard list)
        {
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
            Hint(list, "AAI_Zone_Desc");
        }

        private static void DoCastMarkers(Listing_Standard list)
        {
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
            Hint(list, "AAI_Spot_Desc");
        }

        private static void DoSkip(Listing_Standard list)
        {
            list.CheckboxLabeled("AAI_SkipRepel".Translate(), ref SkipRepel, "AAI_SkipRepel_Tip".Translate());
            list.CheckboxLabeled("AAI_SkipRescue".Translate(), ref SkipRescue, "AAI_SkipRescue_Tip".Translate());
            list.CheckboxLabeled("AAI_SkipEscape".Translate(), ref SkipEscape, "AAI_SkipEscape_Tip".Translate());
        }

        private static void DoBarriers(Listing_Standard list)
        {
            list.Label("AAI_BarrierMinShooters".Translate(BarrierMinShooters), -1f, "AAI_BarrierMinShooters_Tip".Translate());
            BarrierMinShooters = Mathf.RoundToInt(list.Slider(BarrierMinShooters, 1f, 10f));
            list.Label("AAI_BarrierDropFraction".Translate(Mathf.RoundToInt(BarrierDropFraction * 100f)), -1f, "AAI_BarrierDropFraction_Tip".Translate());
            BarrierDropFraction = Mathf.Round(list.Slider(BarrierDropFraction, 0.1f, 1f) * 20f) / 20f;
            list.Label("AAI_BarrierDropSeconds".Translate((BarrierDropTicks / 60f).ToString("0.#")), -1f, "AAI_BarrierDropSeconds_Tip".Translate());
            BarrierDropTicks = Mathf.RoundToInt(list.Slider(BarrierDropTicks, 0f, 600f) / 30f) * 30;
            Hint(list, "AAI_Barrier_Desc");
        }

        private static void DoGroupLink(Listing_Standard list)
        {
            list.Label("AAI_GroupLinkMinTargets".Translate(GroupLinkMinTargets), -1f, "AAI_GroupLinkMinTargets_Tip".Translate());
            GroupLinkMinTargets = Mathf.RoundToInt(list.Slider(GroupLinkMinTargets, 2f, 10f));
            list.CheckboxLabeled("AAI_GroupLinkKeep".Translate(), ref GroupLinkKeep, "AAI_GroupLinkKeep_Tip".Translate());
            Hint(list, "AAI_GroupLink_Desc");
        }

        private static void DoWornGear(Listing_Standard list)
        {
            // Only with a Deploy rule on gear (Anomaly's turret pack, modded drone packs)
            if (!AbilityAIWorker_Deploy.UsedByGear)
            {
                Hint(list, "AAI_NothingToSet");
                return;
            }
            Section(list, "AAI_Section_Deploy");
            list.Label("AAI_MaxDeployedNear".Translate(MaxDeployedNear), -1f, "AAI_MaxDeployedNear_Tip".Translate());
            MaxDeployedNear = Mathf.RoundToInt(list.Slider(MaxDeployedNear, 1f, 6f));
        }

        private static void DoSummons(Listing_Standard list)
        {
            list.Label("AAI_MaxSummonedNear".Translate(MaxSummonedNear), -1f, "AAI_MaxSummonedNear_Tip".Translate());
            MaxSummonedNear = Mathf.RoundToInt(list.Slider(MaxSummonedNear, 1f, 10f));
        }

        // A section per other mod, each only while that mod is loaded
        private static void DoCompatibility(Listing_Standard list)
        {
            if (AbilityAICombatAI.Loaded)
            {
                Section(list, "AAI_Section_Cai");
                list.CheckboxLabeled("AAI_CaiHoldNpcs".Translate(), ref CaiHoldNpcs, "AAI_CaiHoldNpcs_Tip".Translate());
                if (AbilityAICombatAI.SeesAutoControl)
                    list.CheckboxLabeled("AAI_CaiHoldColonists".Translate(), ref CaiHoldColonists, "AAI_CaiHoldColonists_Tip".Translate());
                Hint(list, "AAI_Cai_Desc");
            }
            if (AbilityAIPerspectiveShift.Loaded)
            {
                Section(list, "AAI_Section_PerspectiveShift");
                list.CheckboxLabeled("AAI_PerspectiveShiftOff".Translate(), ref PerspectiveShiftOff, "AAI_PerspectiveShiftOff_Tip".Translate());
            }
            if (AbilityAISearchAndDestroy.Loaded)
            {
                Section(list, "AAI_Section_SearchAndDestroy");
                list.CheckboxLabeled("AAI_SearchAndDestroyCasts".Translate(), ref SearchAndDestroyCasts, "AAI_SearchAndDestroyCasts_Tip".Translate());
            }
            if (VpeSpawnerPatchApplied)
            {
                Section(list, "AAI_Section_Vpe");
                list.CheckboxLabeled("AAI_VpeQuietSpawners".Translate(), ref VpeQuietSpawners, "AAI_VpeQuietSpawners_Tip".Translate());
            }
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

        private static void DoDebug(Listing_Standard list)
        {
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
}
