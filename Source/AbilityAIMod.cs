using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

// The VEF compat assembly hooks VEF's gizmos into the same autocast menu, badge and marker, which stay internal here
[assembly: InternalsVisibleTo("AbilityAI.VEF")]
// The VPE compat's Better Autocasting bridge reads the owner setting and carries modes over when it changes
[assembly: InternalsVisibleTo("AbilityAI.VPE")]

namespace AbilityAI
{
    /// <summary>Saves AbilityAISettings. The values live in static fields so the hot paths never go through an
    /// instance; this only carries them to and from disk.</summary>
    public class AbilityAIModSettings : ModSettings
    {
        public override void ExposeData()
        {
            base.ExposeData();
            AbilityAISettings.ExposeData();
        }
    }

    public class AbilityAIMod : Mod
    {
        private const float SideWidth = 210f;
        private const float RowHeight = 30f;
        private const float DepthIndent = 14f;

        private Vector2 scroll;
        private float viewHeight = 600f;
        private Vector2 sideScroll;
        private float sideHeight;
        private AbilityAISettings.Page page;

        public AbilityAIMod(ModContentPack content) : base(content)
        {
            // Settings only: no defs are loaded yet, and patching waits for AbilityAIStartup
            GetSettings<AbilityAIModSettings>();
            // The VEF and VPE compat assemblies come in through IfModActive load folders, and a folder the game
            // skipped leaves no error behind: this line is the only way to see which ones it took. With dev mode on,
            // no line at all means AbilityAI.dll itself didn't load
            if (Prefs.DevMode)
                Log.Message($"[Ability AI] load folders: {string.Join(", ", content.foldersToLoadDescendingOrder)}; assemblies: {string.Join(", ", content.assemblies.loadedAssemblies.ConvertAll(a => a.GetName().Name))}");
        }

        public override string SettingsCategory() => "Ability AI";

        private void Open(AbilityAISettings.Page p)
        {
            page = p;
            scroll = Vector2.zero;
            AbilityAISettings.Search.scrollPending = AbilityAISettings.Search.Active;
        }

        public override void DoSettingsWindowContents(Rect inRect)
        {
            // Dev mode switched off, or a page whose last user went away with a mod: back to General
            if (!AbilityAISettings.Shown(page)) Open(AbilityAISettings.Page.General);

            // The bottom 40 px are kept for the reset buttons
            var frame = new Rect(inRect.x, inRect.y, inRect.width, inRect.height - 40f);
            Widgets.DrawMenuSection(frame);
            var side = new Rect(frame.x, frame.y, SideWidth, frame.height);
            var search = AbilityAISettings.Search;
            // Dev mode shows the Debug page, which the index has to include or leave out
            search.RefreshIf(Prefs.DevMode ? 1 : 2);
            var box = new Rect(side.x + 8f, side.y + 8f, side.width - 16f, QuickSearchWidget.WidgetHeight);
            search.OnGUI(box);
            DoSideList(new Rect(side.x, box.yMax + 2f, side.width, side.yMax - box.yMax - 2f));
            GUI.color = Widgets.SeparatorLineColor;
            Widgets.DrawLineVertical(side.xMax, frame.y + 1f, frame.height - 2f);
            GUI.color = Color.white;

            var outer = new Rect(side.xMax + 1f, frame.y, frame.width - SideWidth - 1f, frame.height).ContractedBy(10f);
            var view = new Rect(0f, 0f, outer.width - 16f, viewHeight);
            // A locked page refuses input. GUI.enabled (DoPage) stops the buttons and checkboxes but not
            // Widgets.HorizontalSlider, which takes any press over it, so presses over the page are used up here. The
            // scrollbar strip on the right still scrolls.
            if (AbilityAISettings.PageLocked(page) && Event.current.type == EventType.MouseDown
                && Mouse.IsOver(new Rect(outer.x, outer.y, outer.width - 16f, outer.height)))
                Event.current.Use();
            Widgets.BeginScrollView(outer, ref scroll, view);
            // maxOneColumn: without it an overrun wraps into a second column and CurHeight stops growing. The gutter
            // on the left is where the search draws its bar beside a matching setting
            var list = new Listing_Standard { maxOneColumn = true };
            search.BeginPage(AbilityAISettings.PageKey(page));
            list.Begin(new Rect(SettingsSearch.Gutter, 0f, view.width - SettingsSearch.Gutter, view.height));
            AbilityAISettings.DoPage(list, page);
            viewHeight = list.CurHeight + 20f;
            list.End();
            search.DrawHits(SettingsSearch.Gutter);
            Widgets.EndScrollView();
            search.ApplyScroll(ref scroll);

            // A locked page has nothing the button could change
            if (!AbilityAISettings.PageLocked(page))
            {
                var resetPage = new Rect(inRect.x, inRect.yMax - 32f, 200f, 32f);
                if (Widgets.ButtonText(resetPage, "AAI_ResetPage".Translate())) AbilityAISettings.ResetPage(page);
            }
            var resetAll = new Rect(inRect.xMax - 200f, inRect.yMax - 32f, 200f, 32f);
            if (Widgets.ButtonText(resetAll, "AAI_Reset".Translate()))
                Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation("AAI_Reset_Confirm".Translate(),
                    AbilityAISettings.Reset, destructive: true));
        }

        private void DoSideList(Rect outer)
        {
            // The bar only takes width when the rows outgrow the window
            bool bar = sideHeight > outer.height;
            var side = new Rect(0f, 0f, outer.width - (bar ? 16f : 0f), Mathf.Max(sideHeight, outer.height));
            Widgets.BeginScrollView(outer, ref sideScroll, side, bar);
            float y = 2f;
            bool modOn = AbilityAISettings.Enabled;
            foreach (AbilityAISettings.Page p in Enum.GetValues(typeof(AbilityAISettings.Page)))
            {
                if (!AbilityAISettings.Shown(p)) continue;
                if (p == AbilityAISettings.FirstCasters) Heading(side, ref y, "AAI_Casters");
                else if (p == AbilityAISettings.FirstFeature) Heading(side, ref y, "AAI_Features");
                else if (p == AbilityAISettings.FirstOther) y += 12f;

                bool hasBox = AbilityAISettings.HasSwitch(p);
                bool on = AbilityAISettings.SwitchOn(p);
                // With the mod, or the page above, switched off the box shows off and can't be clicked; its own state
                // is kept
                string why = null;
                if (hasBox && p != AbilityAISettings.Page.General)
                {
                    if (!modOn) why = "AAI_ModOffTip".Translate();
                    else if (AbilityAISettings.ParentOff(p) is AbilityAISettings.Page off)
                        why = "AAI_ParentOffTip".Translate(AbilityAISettings.PageLabel(off));
                }
                bool blocked = why != null;
                bool box = on && !blocked;
                // The page itself says what it is for; a row only explains a box that can't be clicked
                string tip = blocked ? why.Colorize(ColorLibrary.RedReadable) : null;
                if (Row(side, ref y, AbilityAISettings.Depth(p), AbilityAISettings.PageLabel(p), AbilityAISettings.PageKey(p), page == p,
                        hasBox, ref box, blocked, hasBox && !box, tip))
                    Open(p);
                if (hasBox && !blocked && box != on) AbilityAISettings.SetSwitch(p, box);
            }
            sideHeight = y + 6f;
            Widgets.EndScrollView();
        }

        private static void Heading(Rect side, ref float y, string key)
        {
            y += 6f;
            Text.Font = GameFont.Tiny;
            GUI.color = Color.gray;
            Widgets.Label(new Rect(side.x + 10f, y, side.width - 20f, 20f), key.Translate());
            GUI.color = Color.white;
            Text.Font = GameFont.Small;
            y += 20f;
        }

        // Returns true when the label was clicked; the box toggles on its own and doesn't open the page
        private static bool Row(Rect side, ref float y, int depth, string label, string pageKey, bool selected, bool hasBox, ref bool box,
            bool boxDisabled, bool dim, string tip)
        {
            var search = AbilityAISettings.Search;
            int hits = search.HitsOn(pageKey);
            bool found = search.PageHit(pageKey);
            var row = new Rect(side.x + 4f, y, side.width - 8f, RowHeight);
            y += RowHeight;
            if (selected) Widgets.DrawHighlightSelected(row);
            else Widgets.DrawHighlightIfMouseover(row);
            // A page that only works while the one above it is on sits under it
            float x = row.x + 4f + depth * DepthIndent;
            if (hasBox) Widgets.Checkbox(x, row.y + 3f, ref box, 24f, boxDisabled);
            var labelRect = new Rect(x + 32f, row.y, row.xMax - x - 32f, row.height);
            if (hits > 0)
            {
                Text.Font = GameFont.Tiny;
                string n = hits.ToString();
                float w = Text.CalcSize(n).x + 10f;
                var badge = new Rect(row.xMax - w - 4f, row.center.y - 8f, w, 16f);
                GUI.color = new Color(SettingsSearch.Gold.r, SettingsSearch.Gold.g, SettingsSearch.Gold.b, 0.5f);
                Widgets.DrawBox(badge);
                GUI.color = SettingsSearch.Gold;
                Text.Anchor = TextAnchor.MiddleCenter;
                Widgets.Label(badge, n);
                Text.Font = GameFont.Small;
                labelRect.xMax = badge.x - 4f;
            }
            Text.Anchor = TextAnchor.MiddleLeft;
            // Rows the search doesn't reach stay clickable, just faint
            GUI.color = found ? SettingsSearch.Gold
                : search.Active ? new Color(0.5f, 0.5f, 0.5f, 0.55f)
                : dim ? Color.gray : Color.white;
            Widgets.Label(labelRect, label.Truncate(labelRect.width));
            GUI.color = Color.white;
            Text.Anchor = TextAnchor.UpperLeft;
            // On the whole row, so hovering a blocked box says why it can't be ticked
            if (!tip.NullOrEmpty()) TooltipHandler.TipRegion(row, tip);
            // Through to the row's end, so the search's count badge opens the page too
            return Widgets.ButtonInvisible(new Rect(labelRect.x, row.y, row.xMax - labelRect.x, row.height));
        }
    }

    /// <summary>Applies the Harmony patches once defs are loaded, one class at a time, so a patch that fails to
    /// bind turns off only its own feature.</summary>
    [StaticConstructorOnStartup]
    internal static class AbilityAIStartup
    {
        static AbilityAIStartup()
        {
            var harmony = new Harmony("saintwacko.abilityai");
            foreach (var type in AccessTools.GetTypesFromAssembly(typeof(AbilityAIStartup).Assembly))
            {
                // Only classes carrying [HarmonyPatch] themselves: the class processor would otherwise treat any
                // static Prepare method as a lifecycle hook
                if (!type.IsDefined(typeof(HarmonyPatch), false)) continue;
                try { harmony.CreateClassProcessor(type).Patch(); }
                catch (Exception e) { Log.Error($"[Ability AI] Patch {type.FullName} failed; that one feature is off, the rest still works: {e}"); }
            }
            // After the patches, so a def problem here can't keep them from being applied
            try
            {
                var abilityDefs = DefDatabase<AbilityDef>.AllDefsListForReading;
                for (int i = 0; i < abilityDefs.Count; i++)
                {
                    AbilityAIRecast.Note(abilityDefs[i]);
                    AbilityAIGather.Note(abilityDefs[i]);
                    AbilityAIZones.Note(abilityDefs[i]);
                    AbilityAISpots.Note(abilityDefs[i]);
                    AbilityAIHeat.Note(abilityDefs[i]);
                    AbilityAIBarrier.Note(abilityDefs[i]);
                    AbilityAIGroupLink.Note(abilityDefs[i]);
                }
            }
            catch (Exception e) { Log.Error($"[Ability AI] Setting up recasting failed; nothing is recast: {e}"); }
            try
            {
                var abilityDefs = DefDatabase<AbilityDef>.AllDefsListForReading;
                for (int i = 0; i < abilityDefs.Count; i++) AbilityAINpcGates.Note(abilityDefs[i]);
            }
            catch (Exception e) { Log.Error($"[Ability AI] Setting up the NPC gates failed; their settings may not show: {e}"); }
            // Caught per item: ThingDefs come from every installed mod, and one odd item would otherwise end the loop and
            // leave every pack and belt after it without rules
            var thingDefs = DefDatabase<ThingDef>.AllDefsListForReading;
            for (int i = 0; i < thingDefs.Count; i++)
            {
                if (thingDefs[i].modExtensions == null) continue;
                try
                {
                    ApparelAIAbility.Note(thingDefs[i]);
                    if (ApparelAIAbility.HasRules(thingDefs[i])) AbilityAINpcGates.Note(thingDefs[i]);
                }
                catch (Exception e) { Log.Error($"[Ability AI] Setting up the gear rules for {thingDefs[i].defName} failed; that item is left to its own AI: {e}"); }
            }
            // Here rather than on first use, so a resource def with a missing type warns at startup
            try { AIResources.Init(); }
            catch (Exception e) { Log.Error($"[Ability AI] Setting up resource floors failed: {e}"); }
            try { ApparelGearCompat.Register(); }
            catch (Exception e) { Log.Error($"[Ability AI] Setting up other mods' gear checks failed; some modded packs may waste a cast: {e}"); }
            try { AbilityAIAnimalTraining.Init(); }
            catch (Exception e) { Log.Error($"[Ability AI] Setting up animal training failed; tame animals autocast untrained: {e}"); }
            try { AlphaGenesCompat.Register(); }
            catch (Exception e) { Log.Error($"[Ability AI] Setting up Alpha Genes' checks failed; some of its abilities may waste a cast: {e}"); }
            try { SanguophageCompat.Register(); }
            catch (Exception e) { Log.Error($"[Ability AI] Setting up VRE Sanguophage's checks failed; its feeding isn't autocast: {e}"); }
        }
    }

    /// <summary>
    /// Vanilla's fight AI (JobGiver_AIFightEnemy.GetAbilityJob, through Pawn_AbilityTracker.AICastableAbilities) and
    /// its non-combat cast job givers ask Ability.AICanTargetNow, which is true only for abilities with aiCanUse. A
    /// host that leaves aiCanUse on as its fallback for when this mod is missing would otherwise have both AIs cast
    /// the same ability. When this mod is the one deciding for this pawn and ability, vanilla is told no, and so it
    /// is for the player's own pawns with any ability this mod has rules for, even with autocast off: vanilla's fight
    /// AI does run for colony mechs and tame animals, and the player's choice in the autocast menu should be the only
    /// way those cast (AbilityAIDriver.OthersStandDown).
    ///
    /// That includes a player pawn the driver isn't casting for right now (mode Off, undrafted with a combat-only
    /// ability, in a lord), so a host can't count on its aiCanUse fallback for the player's pawns while this mod and
    /// its player autocast are on, except for an ability its hook vetoes for that pawn: a veto hands it back. A player pawn in a mental break, and NPCs, stand vanilla down only where this mod
    /// decides (Handles): an NPC whose kind is switched off in the settings, or an unclaimed ability with Unclaimed
    /// off, keeps vanilla's behaviour.
    ///
    /// Cost: only calls vanilla answered true (abilities with aiCanUse that are ready) go on to the extension lookup
    /// and the hooks' vote. Our own driver never calls this method, so it
    /// doesn't stand itself down.
    /// </summary>
    [HarmonyPatch(typeof(Ability), nameof(Ability.AICanTargetNow))]
    internal static class Patch_Ability_AICanTargetNow_StandDown
    {
        static void Postfix(Ability __instance, ref bool __result)
        {
            if (!__result) return;
            if (AbilityAIDriver.OthersStandDown(__instance.pawn, __instance)) __result = false;
        }
    }

    /// <summary>
    /// Vanilla also casts abilities from think-tree branches that never ask AICanTargetNow: a raider's Longjump
    /// escape, an enemy Tunneler's smokepop, an Apocriton's jump away after a resurrection. Each branch sits under a
    /// ThinkNode_ConditionalHasAbility for its ability, so for a pawn not of the player's faction whose ability this
    /// mod handles (Handles), the node answers no and the branch is skipped. Only the abilities whose vanilla
    /// branches this mod's rules replace: other mods key their own branches on abilities too (Better Traders Guild's
    /// NPC paramedic jumps to a pawn it is rescuing with LongjumpMechLauncher, which this mod has no rescue rule for).
    /// The player's pawns keep vanilla's branches for the same reason.
    /// Cost: one reference compare on each such node vanilla answered yes, then the extension lookup.
    /// </summary>
    [HarmonyPatch(typeof(ThinkNode_ConditionalHasAbility), "Satisfied")]
    internal static class Patch_ConditionalHasAbility_StandDown
    {
        private static readonly string[] ReplacedNames = { "Longjump", "LongjumpMech", "SmokepopMech" };
        private static AbilityDef[] replaced;

        private static bool Replaced(AbilityDef def)
        {
            if (replaced == null)
            {
                var found = new List<AbilityDef>();
                foreach (string name in ReplacedNames)
                    if (DefDatabase<AbilityDef>.GetNamedSilentFail(name) is AbilityDef d) found.Add(d);
                replaced = found.ToArray();
            }
            for (int i = 0; i < replaced.Length; i++)
                if (replaced[i] == def) return true;
            return false;
        }

        static void Postfix(ThinkNode_ConditionalHasAbility __instance, Pawn pawn, ref bool __result)
        {
            if (!__result || !Replaced(__instance.ability)
                || (pawn.Faction != null && pawn.Faction.IsPlayer)) return;
            Ability ability = pawn.abilities?.GetAbility(__instance.ability);
            if (ability != null && AbilityAIDriver.Handles(pawn, ability)) __result = false;
        }
    }
}
