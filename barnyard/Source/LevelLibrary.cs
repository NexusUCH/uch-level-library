using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using CompUCH.Framework;
using HarmonyLib;
using UnityEngine;

namespace UCHLevelLibrary
{
    // Adds search + filter + sort controls to the treehouse computer's Local Levels tab, built from clones of
    // LVLNet's own dropdowns and search box. Filtering works by narrowing UndergroundComputer.localSaveFilenames,
    // so cards, thumbnails, paging, loading into slots, rename and delete use native code.
    // Random/Revert additionally use the legal catalog and the native download-by-code/portal load path.
    // LVLNet 2.0 mode on the LevelNET page (switched with its button there) shows the LVLNet 2.0 level list (LvlNetCatalog).
    //
    // Barnyard version: three features with their own switches, all patches through Feature.Patch (Hooks.cs), all per-frame
    // work through Ticks, the web list through the framework's LVLNet client. Declared by the widest feature (Random 4 and
    // Revert change the lobby's portals: the host decides); the two views narrow that to this machine.
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    [BepInDependency("com.barnyard.compuch", "1.0.3")]
    [CompUchMod(Scope.Host, Effect.Tool, MatchPolicy.Allowed)]
    public sealed class LevelLibraryPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.nexus.uch.levellibrary";   // never change after release
        public const string PluginName = "Level Library";
        public const string PluginVersion = "1.3.0";

        internal static LevelLibraryPlugin Instance;
        // Remembered filter state lives in its own file (<guid>.state.cfg), so it never shows up on the Mods page.
        internal static ConfigEntry<int> CfgType, CfgSort, CfgSaved, CfgMods, CfgLegal, CfgNetSort;
        internal static ConfigEntry<string> CfgStage;
        internal static ConfigEntry<bool> CfgDebugDump;
        // Current mode: set by "Start with LVLNet 2.0", flipped for this session by the button on the LevelNET page.
        private static bool _enhanced;
        internal static bool LevelNet2 { get { return Parts.LvlNetOn && _enhanced; } }

        internal static string Search = "";
        internal static string NumberSearch = "";
        private static string _pendingSearch, _pendingNumber;
        private static float _pendingSearchAt = -1f;

        // Unfiltered list the game handed us, and the filtered list we gave back.
        internal static List<string> Master;
        internal static List<string> LastFiltered;

        private static FieldInfo _localSaveFilenames, _firstEntryIndex;
        private static MethodInfo _addTipInfoLine;
        private static UndergroundComputer _computer;
        private static bool _localRefreshPending;
        private static bool _localJoin, _netJoin;   // switched on while a computer exists: take over its open page

        internal static void ObserveComputer(UndergroundComputer uc)
        {
            if (ReferenceEquals(_computer, uc)) return;
            _computer = uc;
            Master = LastFiltered = null;
            _localRefreshPending = false;
            _pendingSearchAt = -1f;
            _pendingSearch = _pendingNumber = null;
            LibraryUi.ResetInstance();
            LvlNetView.ResetInstance(uc);
            LogInfo("Computer instance changed: local/UI/page latches reset.");
        }

        private void Awake()
        {
            global::CompUCH.Framework.Framework.Require(1, 0);
            Instance = this;
            ConfigFile state = new ConfigFile(Path.Combine(Paths.ConfigPath, PluginGuid + ".state.cfg"), true);
            CfgType = state.Bind("Filters", "Type", 0, "Last used type filter (0 all, 1 challenge, 2 party).");
            CfgSort = state.Bind("Filters", "Sort", 0, "Last used sort order (0 newest, 1 oldest, 2 name A-Z, 3 name Z-A).");
            CfgSaved = state.Bind("Filters", "Saved", 0, "Last used 'saved within' filter.");
            CfgMods = state.Bind("Filters", "Modifiers", 0, "Last used modifier filter (0 any, 1 with, 2 without).");
            CfgStage = state.Bind("Filters", "Stage", "", "Last used stage filter (scene name, empty = all).");
            CfgLegal = state.Bind("LvlNet", "Legal", 0, "Last used LevelNET legal filter (0 all, 1 legal, 2 non-legal).");
            if (CfgLegal.Value < 0 || CfgLegal.Value > 2) CfgLegal.Value = 0;
            CfgNetSort = state.Bind("LvlNet", "Sort", 0,
                "Last used LVLNet 2.0 sort (0 featured, 1 newest, 2 oldest, 3 most played, 4 top rated, 5 name A-Z, 6 random).");
            if (CfgNetSort.Value < 0 || CfgNetSort.Value > 6) CfgNetSort.Value = 0;
            CfgDebugDump = state.Bind("Debug", "WriteUiLayoutFile", false,
                "Write BepInEx\\LevelLibrary_ui.txt (layout of the computer's filter area) once per session.");
            if (CfgSort.Value < 0 || CfgSort.Value > 3) CfgSort.Value = 0;
            _localSaveFilenames = AccessTools.Field(typeof(UndergroundComputer), "localSaveFilenames");
            _firstEntryIndex = AccessTools.Field(typeof(UndergroundComputer), "firstFeaturedEntryIndex");
            _addTipInfoLine = AccessTools.Method(typeof(SnapshotEntry), "AddTipInfoLine");
            LibraryIndex.Init(Path.Combine(Paths.CachePath, "LevelLibrary_index.tsv"));
            Declare(Mods.Register(this));
        }

        private const string Group = "General";

        private static void Declare(Mod mod)
        {
            Parts.Mod = mod;
            Http.AllowHost(mod, new HostSpec
            {
                Host = "lvlnet.compuch.com",
                Purpose = "the level list: names, codes, creators and which levels are tournament legal",
                PerMinute = 6
            });

            Feature local = Parts.Local = mod.AddFeature("local-library", "Local level search", new FeatureOptions
            {
                Group = Group,
                ScopeOverride = Scope.Local,
                Apply = ApplyMode.Live,
                Description = "Search, filters, sorting and level IDs on the treehouse computer's Local Levels tab. Reads your saved levels in the background to know their stage and modifiers. Works offline."
            });
            LocalHooks.Install(local);
            local.Gate(SetLocal).OnRestore(LocalOff);
            Ticks.Update(local, () => { if (Parts.LocalLeads) Frame(); Routine.Tick(Parts.Local); });
            Ticks.LateUpdate(local, () => { if (Parts.LocalLeads) LibraryUi.Late(); });

            Feature net = Parts.LvlNet = mod.AddFeature("lvlnet-view", "LVLNet 2.0 view", new FeatureOptions
            {
                Group = Group,
                ScopeOverride = Scope.Local,
                Apply = ApplyMode.Live,
                Description = "A button on the treehouse computer that shows the LVLNet 2.0 level list on the LevelNET page: tournament-legal filter, better search, more ways to sort, and an L on legal levels. Downloads the list from lvlnet.compuch.com; plays and ratings come from the game's own server."
            });
            Settings.Bind(net, "Start with LVLNet 2.0", true,
                "Open LevelNET with the LVLNet 2.0 list. The button on the LevelNET page switches between the two at any time.",
                SetLevelNet2, null);
            LvlNetHooks.Install(net);
            net.Gate(SetLvlNet).OnRestore(LvlNetOff);
            Ticks.Update(net, () => { if (Parts.LvlNetLeads) Frame(); Routine.Tick(Parts.LvlNet); });
            Ticks.LateUpdate(net, () => { if (Parts.LvlNetLeads) LibraryUi.Late(); });

            Feature portals = Parts.Portals = mod.AddFeature("portal-actions", "Random 4 and Revert", new FeatureOptions
            {
                Group = Group,
                MatchOverride = MatchPolicy.OffInMatch,
                Apply = ApplyMode.Live,
                Description = "For the host: two buttons on the treehouse computer. Random 4 fills the level portals with random tournament-legal party levels, for everyone in the lobby. Revert puts the previous levels back. Always off in competitive matches."
            });
            PortalHooks.Install(portals);
            portals.Gate(SetPortals).OnRestore(PortalsOff);
            Ticks.Update(portals, () => { if (Parts.PortalsLead) Frame(); Routine.Tick(Parts.Portals); });
            Ticks.LateUpdate(portals, () => { if (Parts.PortalsLead) LibraryUi.Late(); });
        }

        private static void SetLocal(bool on)
        {
            Parts.LocalOn = on;
            LibraryIndex.Stopped = !on;
            _localJoin = on && PickableBuildButton.undergroundComputer != null;
        }

        private static void SetLvlNet(bool on)
        {
            Parts.LvlNetOn = on;
            _netJoin = on && PickableBuildButton.undergroundComputer != null;
        }

        private static void SetPortals(bool on) { Parts.PortalsOn = on; }

        // Off: the game gets its unfiltered list, its own filter row and its own cards back; a running scan stops.
        private static void LocalOff()
        {
            Routine.StopAll(Parts.Local);
            UndergroundComputer uc = PickableBuildButton.undergroundComputer;
            List<string> master = Master, filtered = LastFiltered;
            _localRefreshPending = false;
            _pendingSearchAt = -1f;
            _pendingSearch = _pendingNumber = null;
            Master = LastFiltered = null;
            LibraryUi.PartsChanged(uc);
            if (uc == null || master == null || _localSaveFilenames == null || !ReferenceEquals(_localSaveFilenames.GetValue(uc), filtered)) return;
            _localSaveFilenames.SetValue(uc, master);
            if (!LocalPageActive(uc)) return;
            uc.CurrentPage = 0;
            uc.UpdateFeaturedLevelView(0);
        }

        private static void LvlNetOff()
        {
            Routine.StopAll(Parts.LvlNet);
            LvlNetInfo.Stopped();
            UndergroundComputer uc = PickableBuildButton.undergroundComputer;
            LibraryUi.PartsChanged(uc);
            LvlNetView.SwitchedOff(uc, _enhanced);
        }

        private static void PortalsOff()
        {
            Routine.StopAll(Parts.Portals);
            LibraryUi.PartsChanged(PickableBuildButton.undergroundComputer);
        }

        // LVLNet 2.0 on/off for this session (button on the LevelNET page, or the setting).
        internal static void SetLevelNet2(bool on)
        {
            if (_enhanced == on) return;
            LogInfo("View switch requested: LVLNet 2.0=" + on);
            _enhanced = on;
            if (Parts.LvlNetOn) LvlNetView.OnEnabledChanged();
        }

        // Catalog (lvlnet.compuch.com) and UCH level info for it: both load from BepInEx\cache first (no-ops while running).
        private static void StartLevelNet2Data()
        {
            LvlNetCatalog.Start(Parts.LvlNet, Paths.CachePath);
            LvlNetInfo.Start(Parts.LvlNet, Paths.CachePath);
        }

        internal static void LogInfo(string msg) { if (Instance != null) Instance.Logger.LogInfo(msg); }

        internal static void LogWarning(string msg) { if (Instance != null) Instance.Logger.LogWarning(msg); }

        // Lightweight polling, once per frame from the leading feature's tick: page recovery every 0.25s, UI recovery every
        // 0.5s, plus index flags.
        private static void Frame()
        {
            UndergroundComputer current = PickableBuildButton.undergroundComputer;
            ObserveComputer(current);
            if (Parts.LvlNetOn)
            {
                if (_enhanced) StartLevelNet2Data();
                if (_netJoin) { _netJoin = false; if (_enhanced) LvlNetView.OnEnabledChanged(); }
                LvlNetView.Tick(current);
            }
            LibraryUi.Tick(current);
            if (!Parts.LocalOn) return;
            if (_localJoin && current != null)
            {
                _localJoin = false;
                if (Master == null && LocalPageActive(current)) current.UpdateFeaturedLevelView(0);
            }
            if (_localRefreshPending && PickableBuildButton.SelectedEntry == null && !PortalActions.Busy)
            { _localRefreshPending = false; ReapplyIfVisible(true); }
            if (_pendingSearchAt >= 0f && Time.unscaledTime >= _pendingSearchAt)
            {
                _pendingSearchAt = -1f;
                SetSearch(_pendingSearch, _pendingNumber);
                _pendingSearch = _pendingNumber = null;
            }
            // Index finished: metadata-based filters/sort and the level IDs on the cards are now known.
            if (LibraryIndex.TakeFinished())
            {
                LibraryUi.RefreshStageEntries();
                ReapplyIfVisible(true);
            }
        }

        // Live typing: re-filter 0.2 s after the last keystroke.
        internal static void QueueSearch(string text)
        {
            _pendingSearch = text ?? "";
            _pendingSearchAt = Time.unscaledTime + 0.2f;
        }

        internal static void QueueNumber(string text)
        {
            _pendingNumber = text ?? "";
            _pendingSearchAt = Time.unscaledTime + 0.2f;
        }

        // null = leave that search unchanged.
        internal static void SetSearch(string text, string number)
        {
            _pendingSearchAt = -1f;
            bool changed = false;
            if (text != null && text.Trim() != Search) { Search = text.Trim(); changed = true; }
            if (number != null && number.Trim() != NumberSearch) { NumberSearch = number.Trim(); changed = true; }
            if (changed) ReapplyIfVisible(false);
        }

        internal static bool LocalPageActive(UndergroundComputer uc)
        {
            return uc != null && uc.currentFilter != null
                && uc.currentFilter.filterType == FeaturedQuickFilter.FilterTypes.Local
                && PickableBuildButton.buildMenuCurrentState == PickableBuildButton.BuildScreenStates.FeaturedLevelTab;
        }

        // Re-filter and redraw through the game's own paging/render path: page 1 after a filter change,
        // the current page after a background index update.
        internal static void ReapplyIfVisible(bool keepPage)
        {
            UndergroundComputer uc = PickableBuildButton.undergroundComputer;
            if (!LocalPageActive(uc) || Master == null || _localSaveFilenames == null) return;
            InventoryBook book = uc.GetComponentInParent<InventoryBook>();
            if (book != null && (!book.Visible || book.CurrentScreenpage != uc.GetComponent<InventoryPage>())) return;
            if (PortalActions.Busy || (keepPage && PickableBuildButton.SelectedEntry != null))
            { _localRefreshPending = true; return; }
            if (keepPage) LogInfo("Local library refresh on index arrival.");
            List<string> filtered = Filter(Master);
            LastFiltered = filtered;
            _localSaveFilenames.SetValue(uc, filtered);
            int start = 0;
            if (keepPage && _firstEntryIndex != null)
            {
                start = (int)_firstEntryIndex.GetValue(uc);
                if (start < 0 || start >= filtered.Count) start = 0;
            }
            if (start == 0) uc.CurrentPage = 0;
            uc.UpdateFeaturedLevelView(start);
            LibraryUi.UpdateCount(filtered.Count, Master.Count);
        }

        internal static List<string> Filter(List<string> master)
        {
            int n = master.Count;
            LevelMeta[] metas = new LevelMeta[n];
            LibraryIndex.GetMany(master, metas);

            string[] include, exclude;
            SplitSearch(Search, out include, out exclude);
            int type = CfgType.Value, saved = CfgSaved.Value, mods = CfgMods.Value, sort = CfgSort.Value;
            string stage = CfgStage.Value ?? "";
            long number = -1;
            if (NumberSearch.Length > 0 && !long.TryParse(NumberSearch, out number)) number = -1;
            long minTicks = 0;
            if (saved > 0)
            {
                double days = saved == 1 ? 1 : saved == 2 ? 7 : saved == 3 ? 30 : 365;
                minTicks = DateTime.UtcNow.AddDays(-days).Ticks;
            }

            List<int> keep = new List<int>(n);
            // Display name per level (file name without ".c"/".v"), built once here and reused as the name-sort key.
            string[] display = new string[n];
            for (int i = 0; i < n; i++)
            {
                string file = master[i];
                bool isC = file.EndsWith(".c", StringComparison.Ordinal);
                bool isV = file.EndsWith(".v", StringComparison.Ordinal);
                if (type == 1 && !isC) continue;
                if (type == 2 && !isV) continue;
                string name = (isC || isV) ? file.Substring(0, file.Length - 2) : file;
                display[i] = name;
                if (!MatchesSearch(name, include, exclude)) continue;
                LevelMeta m = metas[i];
                if (number >= 0 && (m != null && m.Id > 0 ? m.Id : LastNumber(name)) != number) continue;
                // Unknown metadata (not indexed yet) never hides a level.
                if (m != null)
                {
                    if (minTicks > 0 && m.WriteTicks < minTicks) continue;
                    if (mods == 1 && m.Mods == 0) continue;
                    if (mods == 2 && m.Mods == 1) continue;
                    if (stage.Length > 0 && m.Scene.Length > 0 && m.Scene != stage) continue;
                }
                keep.Add(i);
            }

            keep.Sort(MakeComparison(sort, display, metas));

            List<string> result = new List<string>(keep.Count);
            for (int i = 0; i < keep.Count; i++) result.Add(master[keep[i]]);
            return result;
        }

        // Sort options: 0 newest, 1 oldest (file save time; unindexed levels keep the game's order at the end),
        // 2 name A-Z, 3 name Z-A.
        // display[i] = master[i] without ".c"/".v" for every kept index (precomputed, no strings allocated while sorting).
        private static Comparison<int> MakeComparison(int sort, string[] display, LevelMeta[] metas)
        {
            if (sort == 2 || sort == 3)
            {
                int dir = sort == 2 ? 1 : -1;
                return (a, b) =>
                {
                    int c = string.Compare(display[a], display[b], StringComparison.OrdinalIgnoreCase);
                    return c != 0 ? c * dir : a.CompareTo(b);
                };
            }
            int d = sort == 1 ? 1 : -1;
            return (a, b) =>
            {
                bool ka = metas[a] != null, kb = metas[b] != null;
                if (ka != kb) return ka ? -1 : 1;
                if (!ka) return a.CompareTo(b);
                int c = metas[a].WriteTicks.CompareTo(metas[b].WriteTicks) * d;
                return c != 0 ? c : a.CompareTo(b);
            };
        }

        // Last run of digits in the name ("Blank Level.Nexus.108" -> 108), -1 if none.
        private static long LastNumber(string name)
        {
            int end = name.Length - 1;
            while (end >= 0 && !char.IsDigit(name[end])) end--;
            if (end < 0) return -1;
            int start = end;
            while (start > 0 && char.IsDigit(name[start - 1])) start--;
            long v;
            return long.TryParse(name.Substring(start, end - start + 1), out v) ? v : -1;
        }

        private static void SplitSearch(string s, out string[] include, out string[] exclude)
        {
            List<string> inc = new List<string>(), exc = new List<string>();
            if (!string.IsNullOrEmpty(s))
            {
                string[] words = s.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < words.Length; i++)
                {
                    string w = words[i];
                    if (w.Length > 1 && w[0] == '-') exc.Add(w.Substring(1));
                    else if (w != "-") inc.Add(w);
                }
            }
            include = inc.ToArray();
            exclude = exc.ToArray();
        }

        private static bool MatchesSearch(string name, string[] include, string[] exclude)
        {
            for (int i = 0; i < include.Length; i++)
                if (name.IndexOf(include[i], StringComparison.OrdinalIgnoreCase) < 0) return false;
            for (int i = 0; i < exclude.Length; i++)
                if (name.IndexOf(exclude[i], StringComparison.OrdinalIgnoreCase) >= 0) return false;
            return true;
        }

        // ---- called from Hooks.cs ----

        // The game (re)loaded the local file list (tab opened, rename, delete, save): filter it before paging.
        internal static void FilterLocalPage(UndergroundComputer __instance, ref int startIndex)
        {
            ObserveComputer(__instance);
            LogInfo("Local library populate requested.");
            if (_localSaveFilenames == null) return;
            List<string> list = _localSaveFilenames.GetValue(__instance) as List<string>;
            if (list == null || ReferenceEquals(list, LastFiltered)) return;
            Master = new List<string>(list);
            LibraryIndex.Request(Master, QuickSaver.LocalSavesFolder);
            List<string> filtered = Filter(Master);
            LastFiltered = filtered;
            _localSaveFilenames.SetValue(__instance, filtered);
            if (startIndex >= filtered.Count)
            {
                startIndex = 0;
                __instance.CurrentPage = 0;
            }
            LibraryUi.UpdateCount(filtered.Count, Master.Count);
        }

        // ---- Level IDs on the cards ----
        // The card's name Text doubles as the file name (SnapshotEntry.SnapshotName), so it must stay untouched.
        // Local cards leave infoLine2 unused; show "#ID" there, and add an "ID" line to the hover tooltip.

        internal static int IdFor(UndergroundComputer.FeaturedLevelData data)
        {
            if (data == null || !data.isLocal || string.IsNullOrEmpty(data.name)) return 0;
            string file = data.name;
            if (data.levelType == FeaturedQuickFilter.LevelTypes.Challenge) file += ".c";
            else if (data.levelType == FeaturedQuickFilter.LevelTypes.Versus) file += ".v";
            LevelMeta m = LibraryIndex.Get(file);
            return m != null ? m.Id : 0;
        }

        internal static void ShowCardId(SnapshotEntry __instance, UndergroundComputer.FeaturedLevelData data)
        {
            if (__instance.infoLine2 == null || !LocalPageActive(PickableBuildButton.undergroundComputer)) return;
            int id = IdFor(data);
            if (id <= 0) return;
            __instance.infoLine2.gameObject.SetActive(true);
            __instance.infoLine2.text = "#" + id;
        }

        internal static void ShowTipId(SnapshotEntry __instance, bool show, bool __state)
        {
            if (!show || __state || !__instance.tipInitialized || _addTipInfoLine == null) return;
            int id = IdFor(__instance.featuredLevelData);
            if (id > 0) _addTipInfoLine.Invoke(__instance, new object[] { "ID", "#" + id });
        }
    }
}
