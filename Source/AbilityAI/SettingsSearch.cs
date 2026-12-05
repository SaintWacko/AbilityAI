using System;
using System.Collections.Generic;
using System.Text;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AbilityAI
{
    /// <summary>The search box of a paged settings window. Nothing in it knows this mod: the window draws the box,
    /// names the page it draws, and the setting helpers report each setting with Add while indexing and ask Hit,
    /// Dims and Mark while drawing.</summary>
    /// <remarks>
    /// Indexing runs the window's own page functions with Indexing set, so the helpers record their text and return
    /// before drawing anything; a setting that a page only shows under some condition is then indexed under the same
    /// condition, and no second list of settings has to be kept in step with the pages. It runs only when the query
    /// changes, never per frame.
    /// </remarks>
    public class SettingsSearch
    {
        public static readonly Color Gold = new Color(0.94f, 0.84f, 0.48f);
        private static readonly Color Tint = new Color(0.94f, 0.84f, 0.48f, 0.06f);
        private const string GoldHex = "#f0d77a";

        private readonly QuickSearchWidget widget = new QuickSearchWidget();
        private readonly Action buildIndex;
        private string[] words = new string[0];

        // Index state: the page and section the next Add belongs to
        private string indexPage;
        private string indexSection = "";
        private string indexSectionText = "";

        private readonly Dictionary<string, int> pageHits = new Dictionary<string, int>();
        private readonly HashSet<string> titleHits = new HashSet<string>();
        private readonly HashSet<string> hitKeys = new HashSet<string>();
        private readonly HashSet<string> hitSections = new HashSet<string>();
        private readonly Dictionary<string, string> marked = new Dictionary<string, string>();
        private int total;

        /// <summary>The page being drawn, as the window named it in BeginPage.</summary>
        public string Page { get; private set; }

        /// <summary>Rects of the settings on the open page that match, in the listing's own coordinates, for the
        /// window to draw its gold bars over once the listing has ended.</summary>
        public readonly List<Rect> hitRects = new List<Rect>();

        /// <summary>Set by the window when a page is opened or the query changes, so the next draw scrolls to the
        /// first match.</summary>
        public bool scrollPending;

        public bool Indexing { get; private set; }
        public bool Active => words.Length > 0;

        // Kept from the last OnGUI for the AnySearchWidgetFocused patch below, which runs for every key binding
        // check each frame: with no settings window open it costs one int compare
        private static int drawnFrame = -10;
        private static bool drawnFocused;

        /// <summary>True while a settings window drew a search box this frame or the last and that box has focus.</summary>
        public static bool AnyFocused => drawnFocused && drawnFrame >= Time.frameCount - 1;
        public string Query => widget.filter.Text;
        public bool AnyHit => total > 0 || titleHits.Count > 0;

        /// <param name="buildIndex">Calls IndexPage for each page, then that page's draw function.</param>
        public SettingsSearch(Action buildIndex)
        {
            this.buildIndex = buildIndex;
        }

        /// <summary>Draws the box (24 px tall). True when the query changed this event.</summary>
        public bool OnGUI(Rect rect)
        {
            string before = Query;
            // Vanilla's widget only drops focus on Escape; clearing first means one key empties the search and the
            // widget's own handler still uses the event. The window only stays open because the patch below reports
            // this box through WindowStack.AnySearchWidgetFocused: without it, Escape and Enter close the window
            // before this runs
            if (widget.CurrentlyFocused() && Event.current.type == EventType.KeyDown && Event.current.keyCode == KeyCode.Escape)
                widget.filter.Text = "";
            widget.OnGUI(rect);
            drawnFrame = Time.frameCount;
            drawnFocused = widget.CurrentlyFocused();
            if (Query == before)
                return false;
            Rebuild();
            return true;
        }

        private int stamp;

        /// <summary>Re-indexes, without scrolling, when the stamp differs from last time: the window passes whatever
        /// its pages' indexed text depends on besides the query (a setting that adds a line to descriptions, dev mode
        /// showing a page).</summary>
        public void RefreshIf(int newStamp)
        {
            if (newStamp == stamp)
                return;
            stamp = newStamp;
            if (!Active)
                return;
            bool pending = scrollPending;
            Rebuild();
            scrollPending = pending;
        }

        private void Rebuild()
        {
            words = Query.ToLowerInvariant().Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            pageHits.Clear();
            titleHits.Clear();
            hitKeys.Clear();
            hitSections.Clear();
            marked.Clear();
            total = 0;
            if (Active)
            {
                Indexing = true;
                try
                {
                    buildIndex();
                }
                finally
                {
                    Indexing = false;
                    indexPage = null;
                }
            }
            widget.noResultsMatched = Active && !AnyHit;
            scrollPending = Active;
        }

        public void IndexPage(string page, string titleText)
        {
            indexPage = page;
            indexSection = "";
            indexSectionText = "";
            if (Matches(titleText))
                titleHits.Add(page);
        }

        public void Section(string key, string text)
        {
            indexSection = key;
            indexSectionText = text;
        }

        // The section's title counts as part of each of its settings, so "raider radius" finds a radius setting
        // under a section about raiders
        public void Add(string key, string text)
        {
            if (indexPage == null || !Matches(indexSectionText + " " + text))
                return;
            hitKeys.Add(indexPage + "|" + key);
            hitSections.Add(indexPage + "|" + indexSection);
            pageHits.TryGetValue(indexPage, out int n);
            pageHits[indexPage] = n + 1;
            total++;
        }

        public int HitsOn(string page) => Active && pageHits.TryGetValue(page, out int n) ? n : 0;
        public bool TitleHit(string page) => Active && titleHits.Contains(page);
        public bool PageHit(string page) => HitsOn(page) > 0 || TitleHit(page);

        public void BeginPage(string page)
        {
            Page = page;
            hitRects.Clear();
        }

        public bool Hit(string key) => Active && hitKeys.Contains(Page + "|" + key);
        public bool Dims(string key) => Active && !hitKeys.Contains(Page + "|" + key);
        public bool SectionHit(string key) => Active && hitSections.Contains(Page + "|" + key);
        public bool SectionDims(string key) => Active && !hitSections.Contains(Page + "|" + key);

        public void MarkRect(Rect rect) => hitRects.Add(rect);

        /// <summary>Room the window leaves left of its listing for the bar.</summary>
        public const float Gutter = 8f;

        /// <summary>Gold bar and tint over each match, drawn in the scroll view after the listing has ended (a
        /// listing's group would clip a bar left of its column); listingX is where the listing began.</summary>
        public void DrawHits(float listingX)
        {
            foreach (var r in hitRects)
            {
                var row = new Rect(listingX + r.x - Gutter, r.y, r.width + Gutter, r.height);
                Widgets.DrawBoxSolid(row, Tint);
                Widgets.DrawBoxSolid(new Rect(row.x, row.y, 3f, row.height), Gold);
            }
        }

        /// <summary>Scrolls to the first match once, after the page that asked for it has drawn.</summary>
        public void ApplyScroll(ref Vector2 scroll)
        {
            if (!scrollPending || Event.current.type != EventType.Repaint)
                return;
            scrollPending = false;
            if (hitRects.Count > 0)
                scroll.y = Mathf.Max(0f, hitRects[0].y - 12f);
        }

        private bool Matches(string text)
        {
            if (!Active || text.NullOrEmpty())
                return false;
            string lower = text.StripTags().ToLowerInvariant();
            foreach (var w in words)
                if (lower.IndexOf(w, StringComparison.Ordinal) < 0)
                    return false;
            return true;
        }

        /// <summary>The text with every search word in gold, for a Label (rich text). Existing tags are left whole.</summary>
        public string Mark(string text)
        {
            if (!Active || text.NullOrEmpty())
                return text;
            if (marked.TryGetValue(text, out var done))
                return done;
            // ToLowerInvariant maps char to char, so offsets in lower are offsets in text
            string lower = text.ToLowerInvariant();
            var tag = TagMask(text);
            var on = new bool[text.Length];
            bool any = false;
            foreach (var w in words)
            {
                for (int i = lower.IndexOf(w, StringComparison.Ordinal); i >= 0; i = lower.IndexOf(w, i + w.Length, StringComparison.Ordinal))
                {
                    bool clear = true;
                    for (int j = i; j < i + w.Length; j++)
                        if (tag[j])
                        {
                            clear = false;
                            break;
                        }
                    if (!clear)
                        continue;
                    for (int j = i; j < i + w.Length; j++)
                        on[j] = true;
                    any = true;
                }
            }
            if (!any)
                return marked[text] = text;
            var sb = new StringBuilder(text.Length + 32);
            bool inMark = false;
            for (int i = 0; i < text.Length; i++)
            {
                if (on[i] != inMark)
                {
                    sb.Append(on[i] ? "<color=" + GoldHex + ">" : "</color>");
                    inMark = on[i];
                }
                sb.Append(text[i]);
            }
            if (inMark)
                sb.Append("</color>");
            return marked[text] = sb.ToString();
        }

        // Only '<' followed by a letter or '/' with a closing '>' is a tag, so "under < 5" stays text
        private static bool[] TagMask(string text)
        {
            var mask = new bool[text.Length];
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] != '<' || i + 1 >= text.Length || !(char.IsLetter(text[i + 1]) || text[i + 1] == '/'))
                    continue;
                int end = text.IndexOf('>', i + 1);
                if (end < 0)
                    break;
                for (int j = i; j <= end; j++)
                    mask[j] = true;
                i = end;
            }
            return mask;
        }
    }

    // The search box sits in a mod settings window, which has no CommonSearchWidget, so vanilla doesn't know it has
    // focus: Escape closed the whole settings window instead of clearing the search, Enter closed it too
    // (closeOnAccept), and in a game the camera keys moved the map while typing. Key bindings ignore every key while
    // this getter is true. Every mod carrying a copy of this file patches it once, each for its own box.
    [HarmonyPatch(typeof(WindowStack), nameof(WindowStack.AnySearchWidgetFocused), MethodType.Getter)]
    public static class SettingsSearch_AnySearchWidgetFocused
    {
        public static void Postfix(ref bool __result)
        {
            if (!__result && SettingsSearch.AnyFocused)
                __result = true;
        }
    }
}
