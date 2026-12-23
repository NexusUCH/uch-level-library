using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace UCHLevelLibrary
{
    // LVLNet 2.0 mode on the treehouse computer's LevelNET page (online lists, not the player-level pages), switched
    // with the "LVLNet 2.0" button on that page:
    //  - Sort by (Featured, Newest, Oldest, Most Played, Top Rated, Name A-Z, Random) replaces the Featured / Trending /
    //    ... main dropdown. The game's own Type, Uploaded, Difficulty and mods filters stay as they are.
    //  - Featured (the default) = the LVLNet 2.0 party maps, tournament-legal first, then by UCH rating; with All Types,
    //    UCH's own Featured list (challenges and other levels) is mixed in further down and less often. A search on
    //    Featured searches all of UCH.
    //  - Type Challenge always uses UCH's own server lists (Featured = UCH's Featured list); LVLNet 2.0 has no good challenges.
    //  - Featured, Legal and Non-legal are catalog views: UCH's info for every catalog level is kept on disk and
    //    refreshed in the background (LvlNetInfo), then type, Uploaded, difficulty, mods, search and sort are applied
    //    locally and pages render instantly through the game's own card code. Other sorts on "All Levels" use UCH's
    //    server lists.
    //  - Search on All: UCH's server matches ANY word, so the 100 most played matches (plus the 100 newest if none of
    //    those has the phrase in its name) are ranked locally (starts with, contains the phrase, all words, any word).
    //  - Plain server lists (All, no search) are fetched 6 pages per request and paged locally (cached 5 minutes).
    //  - UCH's backend answers one request at a time (lobby heartbeats included), so we never have more than one
    //    request in flight and don't use the game's loading counter (it blocks the computer's tabs).
    //  - Tournament-legal levels get a small "L" in the top-right corner of their thumbnail.
    internal static class LvlNetView
    {
        internal const int LegalAll = 0, LegalOnly = 1, LegalNon = 2;
        internal static readonly string[] LegalOptions = { "All Levels", "Legal Only", "Non-legal" };
        // Featured = the LVLNet 2.0 party maps, best first. Every other sort has a fixed direction (UCH's server times
        // out on the reverse of Plays / Rating / Name).
        internal static readonly string[] SortOptions = { "Featured", "Newest", "Oldest", "Most Played", "Top Rated", "Name A-Z", "Random" };
        private const int NetFeatured = 0, NetOldest = 2, NetMostPlayed = 3, NetTopRated = 4, NetNameAZ = 5, NetRandom = 6;
        private const int SortDate = 0, SortPlays = 1, SortRating = 2, SortName = 3, SortRandom = 4, SortFeatured = 5;
        private const int SearchFetch = 100;
        private const string BadgeName = "LevelLibrary_Legal";

        internal static bool Enabled { get { return LevelLibraryPlugin.LevelNet2; } }

        // A page request of ours is running or waiting (the background level-info refresh waits for it).
        internal static bool Busy { get { return _busy || (_rerun && !PortalActions.Busy); } }

        private static bool FeaturedSort { get { return LevelLibraryPlugin.CfgNetSort.Value == NetFeatured; } }

        private static int SortField(int v)
        {
            return v == NetFeatured ? SortFeatured : v == NetMostPlayed ? SortPlays : v == NetTopRated ? SortRating
                : v == NetNameAZ ? SortName : v == NetRandom ? SortRandom : SortDate;
        }

        private static bool SortAscending(int v) { return v == NetOldest || v == NetNameAZ; }

        // Online LevelNET list (Featured / Trending / Sorted) that is not a "levels by player" page.
        internal static bool IsNetFilter(FeaturedQuickFilter.SortingFilter f)
        {
            if (f == null || !string.IsNullOrEmpty(f.restrictToUserId) || !string.IsNullOrEmpty(f.restrictToGSID)) return false;
            return f.filterType == FeaturedQuickFilter.FilterTypes.Featured || f.filterType == FeaturedQuickFilter.FilterTypes.Trending
                || f.filterType == FeaturedQuickFilter.FilterTypes.Sorted;
        }

        // ---- dropdown handlers ----

        internal static void OnSortChanged(int v)
        {
            LevelLibraryPlugin.CfgNetSort.Value = v;
            if (v == NetRandom) _randomSeed = UnityEngine.Random.Range(1, int.MaxValue);
            Requery();
        }

        internal static void OnLegalChanged(int v) { LevelLibraryPlugin.CfgLegal.Value = v; Requery(); }

        private static void Requery()
        {
            UndergroundComputer uc = PickableBuildButton.undergroundComputer;
            if (uc != null && IsNetFilter(uc.currentFilter)) uc.OnClickQuickFilter(uc.currentFilter, 0);
        }

        // LVLNet 2.0 button / setting: swap the LevelNET bar and reload the current list right away.
        internal static void OnEnabledChanged()
        {
            UndergroundComputer uc = PickableBuildButton.undergroundComputer;
            if (uc == null) return;
            LibraryUi.Sync(uc, false);
            if (!IsNetFilter(uc.currentFilter)) return;
            if (Enabled) { Requery(); return; }
            BackToVanilla(uc);
        }

        // The game rebuilds the list from its own main filter dropdown (hidden until now).
        private static void BackToVanilla(UndergroundComputer uc)
        {
            try
            {
                MethodInfo refresh = AccessTools.Method(typeof(UndergroundComputer), "RefreshMainFilter");
                if (refresh != null) refresh.Invoke(uc, new object[] { 0 });
            }
            catch (Exception e) { LevelLibraryPlugin.LogWarning("LVLNet 2.0 off: refresh failed: " + e.Message); }
        }

        // "LVLNet 2.0 view" was switched off on the Mods page (its gate is already false): drop our request, take the L
        // marks off the cards and hand an online list back to the game.
        internal static void SwitchedOff(UndergroundComputer uc, bool wasEnhanced)
        {
            ResetInstance(uc);
            if (uc == null) return;
            foreach (SnapshotEntry card in uc.GetComponentsInChildren<SnapshotEntry>(true)) SetBadge(card, false);
            if (wasEnhanced && IsNetFilter(uc.currentFilter)) BackToVanilla(uc);
        }

        // Another prefix (Barnyard's "Following", "For my skill" or a level opened from its bell tab) fills this page:
        // drop our own request and refreshes, so nothing of ours is drawn over it.
        internal static void StandAside()
        {
            _requests.Reset();
            PurgeRequest();
            _busy = _rerun = _refreshPending = _catalogShown = _uchFeaturedWanted = false;
            _failedKey = null;   // no delayed retry of ours either
        }

        // ---- private UndergroundComputer members (cached; used only when a filter or page changes) ----

        private static FieldInfo _fLoadingOps, _fFirstIndex, _fTotal, _fEntries, _fCurrentQuery, _fCutoff, _fShowMods;
        private static Func<UndergroundComputer, Transform[]> _getSlots;
        private static Action<UndergroundComputer> _clearPage;
        private static bool _accessTried, _accessOk;

        private static bool InitAccess()
        {
            if (_accessTried) return _accessOk;
            _accessTried = true;
            Type t = typeof(UndergroundComputer);
            _fLoadingOps = AccessTools.Field(t, "loadingOperations");
            _fFirstIndex = AccessTools.Field(t, "firstFeaturedEntryIndex");
            _fTotal = AccessTools.Field(t, "totalFeaturedEntries");
            _fEntries = AccessTools.Field(t, "featuredLevelEntries");
            _fCurrentQuery = AccessTools.Field(t, "currentQuery");
            _fCutoff = AccessTools.Field(t, "cutoffDays");
            _fShowMods = AccessTools.Field(t, "showMods");
            MethodInfo slots = AccessTools.Method(t, "GetCurrentEntrySlots");
            MethodInfo clear = AccessTools.Method(t, "ClearFeaturedLevelPage");
            if (_fLoadingOps == null || _fFirstIndex == null || _fTotal == null || _fEntries == null || _fCurrentQuery == null
                || _fCutoff == null || _fShowMods == null || slots == null || clear == null)
            {
                LevelLibraryPlugin.LogWarning("LVLNet 2.0: UndergroundComputer members not found; LevelNET left vanilla.");
                return false;
            }
            _getSlots = (Func<UndergroundComputer, Transform[]>)Delegate.CreateDelegate(typeof(Func<UndergroundComputer, Transform[]>), slots);
            _clearPage = (Action<UndergroundComputer>)Delegate.CreateDelegate(typeof(Action<UndergroundComputer>), clear);
            _accessOk = true;
            return true;
        }

        // ---- every LevelNET list request: our Sort (type, Uploaded, difficulty and mods come from the game's dropdowns) ----

        internal static void ApplySort(UndergroundComputer __instance, ref FeaturedQuickFilter.SortingFilter filter)
        {
            LevelLibraryPlugin.ObserveComputer(__instance);
            LevelLibraryPlugin.LogInfo("LevelNET switch/filter requested; enhanced=" + Enabled);
            if (!Enabled || !IsNetFilter(filter) || LibraryUi.ClientEntryPicked(__instance) || !InitAccess()) return;
            _failedKey = null;   // the user changed something: a failed load may be tried again
            int sort = SortField(LevelLibraryPlugin.CfgNetSort.Value);
            filter = filter.Clone();
            filter.filterType = FeaturedQuickFilter.FilterTypes.Sorted;
            filter.sortBy = sort == SortPlays ? "playCount" : sort == SortRating ? "rating" : sort == SortName ? "name"
                : sort == SortRandom ? "randomWeight" : "date";
            filter.descending = !SortAscending(LevelLibraryPlugin.CfgNetSort.Value);
        }

        internal static bool ShowPage(UndergroundComputer __instance, int startIndex)
        {
            LevelLibraryPlugin.ObserveComputer(__instance);
            if (!Enabled || !IsNetFilter(__instance.currentFilter) || !InitAccess()) return true;
            if (PortalActions.Busy) { _rerun = true; _rerunStart = startIndex; return false; }
            // LVLNet 2.0 has no good challenges: Challenge always uses UCH's own server lists (Legal is ignored).
            // A search on Featured searches all of UCH (like All Levels), not just the Featured list.
            bool challenge = __instance.currentFilter.levelType == FeaturedQuickFilter.LevelTypes.Challenge;
            string search = (__instance.currentFilter.searchTerms ?? "").Trim();
            bool catalog = !challenge && (LevelLibraryPlugin.CfgLegal.Value != LegalAll || (FeaturedSort && search.Length == 0));
            try
            {
                if (catalog)
                {
                    // No request needed: render right away (a running request of ours re-renders when it ends).
                    if (_busy) { _rerun = true; _rerunStart = startIndex; }
                    ShowCatalog(__instance, startIndex);
                    return false;
                }
                _catalogShown = false;
                if (_busy || LvlNetInfo.InFlight)
                {
                    // One request at a time: remember only the latest wish, run it when the current one ends.
                    _rerun = true;
                    _rerunStart = startIndex;
                    return false;
                }
                if ((int)_fLoadingOps.GetValue(__instance) != 0)
                {
                    if (!_rerun) LevelLibraryPlugin.LogInfo("LevelNET page waiting for native loading; retry scheduled.");
                    _rerun = true; _rerunStart = startIndex;
                    return false;
                }
                if (search.Length > 0) ShowSearch(__instance, startIndex, search);
                else ShowServerList(__instance, startIndex);
            }
            catch (Exception e)
            {
                _requests.Reset(); PurgeRequest(); _busy = false; _rerun = false;
                _failedKey = _activeFailKey; _retryAt = Time.realtimeSinceStartup + 30f;
                LevelLibraryPlugin.LogWarning("LVLNet 2.0 page error; request latch reset: " + e);
            }
            return false;
        }

        // Our loads don't use the game's loading counter (it blocks the tabs), so the spinner is switched on here.
        internal static void ShowSpinner(UndergroundComputer __instance)
        {
            if ((_busy || _rerun || (_catalogShown && (!LvlNetCatalog.Completed || (_catalogMissing > 0 && LvlNetInfo.Pending > 0))))
                && __instance.spinnyLoadingThing != null && Enabled && IsNetFilter(__instance.currentFilter))
                __instance.spinnyLoadingThing.enabled = true;
        }

        // ---- local lists rendered through the game's own page code ----

        private static int PerPage(UndergroundComputer uc)
        {
            int per = _getSlots(uc).Length;
            return per > 0 ? per : 1;
        }

        private static void RenderLocal(UndergroundComputer uc, List<UndergroundComputer.FeaturedLevelData> all, int startIndex)
        {
            int per = PerPage(uc);
            int total = all.Count;
            if (startIndex < 0 || startIndex >= total) startIndex = 0;
            startIndex = startIndex / per * per;
            int n = Math.Max(0, Math.Min(per, total - startIndex));
            RenderPage(uc, startIndex, total, all.GetRange(startIndex, n));
        }

        private static void RenderPage(UndergroundComputer uc, int startIndex, int total, List<UndergroundComputer.FeaturedLevelData> page)
        {
            _clearPage(uc);
            _fCurrentQuery.SetValue(uc, null);   // results of an older server request are ignored from now on
            _fFirstIndex.SetValue(uc, startIndex);
            _fTotal.SetValue(uc, total);
            _fEntries.SetValue(uc, page);
            uc.CurrentPage = startIndex / PerPage(uc);
            uc.RefreshCurrentPage();
        }

        // ---- plain server list (All, no search): BlockPages pages per request, paged locally ----

        private const int BlockPages = 6;
        private static readonly TimeSpan BlockLifetime = TimeSpan.FromMinutes(5);
        private static string _blockKey;
        private static int _blockTotal;
        private static readonly Dictionary<int, List<UndergroundComputer.FeaturedLevelData>> _blocks =
            new Dictionary<int, List<UndergroundComputer.FeaturedLevelData>>();
        private static readonly Dictionary<int, DateTime> _blockTime = new Dictionary<int, DateTime>();

        private static void ShowServerList(UndergroundComputer uc, int startIndex)
        {
            FeaturedQuickFilter.SortingFilter f = uc.currentFilter;
            if (FeaturedSort)
            {
                // Featured challenges = UCH's own Featured list (same request as the game's Featured entry).
                FeaturedQuickFilter.SortingFilter uch = UchFeatured(uc);
                f = f.Clone();
                f.filterType = FeaturedQuickFilter.FilterTypes.Featured;
                if (uch != null) { f.sortBy = uch.sortBy; f.descending = uch.descending; }
            }
            int per = PerPage(uc);
            int blockSize = per * BlockPages;
            string key = f.filterType + "|" + f.sortBy + "|" + f.descending + "|" + f.levelType + "|" + f.cutoffDays + "|" + f.showMods + "|"
                + DifficultyKey(f) + "|" + f.allowUnpublished + "|" + blockSize + (f.sortBy == "randomWeight" ? "|" + _randomSeed : "");
            if (key != _blockKey) { _blockKey = key; _blocks.Clear(); _blockTime.Clear(); _blockTotal = 0; }
            if (startIndex < 0 || (_blockTotal > 0 && startIndex >= _blockTotal)) startIndex = 0;
            startIndex = startIndex / per * per;
            int block = startIndex / blockSize;
            List<UndergroundComputer.FeaturedLevelData> data;
            DateTime at;
            if (_blocks.TryGetValue(block, out data) && _blockTime.TryGetValue(block, out at) && DateTime.UtcNow - at < BlockLifetime)
            {
                int offset = startIndex - block * blockSize;
                int n = Math.Max(0, Math.Min(per, data.Count - offset));
                RenderPage(uc, startIndex, Math.Max(_blockTotal, block * blockSize + data.Count), n > 0 ? data.GetRange(offset, n) : Empty);
                return;
            }
            string failKey = key + "#" + block;
            if (failKey == _failedKey) { RenderPage(uc, startIndex, _blockTotal, Empty); return; }
            int request = BeginLoading(uc, failKey);
            GameSparksQuery q = GameSparksManager.Instance.CreateQuery(false);
            _activeQuery = q;
            q.GetFeaturedLevelList(block * blockSize, blockSize, f.Clone());
            q.FinishListeners += new UnityAction<GameSparksQuery>(done =>
            {
                if (!_requests.Accept(request)) return;
                List<UndergroundComputer.FeaturedLevelData> recs = Records(done);
                if (recs == null)
                {
                    LevelLibraryPlugin.LogWarning("LevelNET list failed: " + done.Error);
                    _failedKey = failKey;
                }
                else if (key == _blockKey)
                {
                    _blocks[block] = recs;
                    _blockTime[block] = DateTime.UtcNow;
                    _blockTotal = done.GetResultDataInt("totalEntries", block * blockSize + recs.Count);
                }
                EndLoading(uc, startIndex);
            });
        }

        private static FeaturedQuickFilter.SortingFilter _uchFeatured;

        // The filter behind the game's own "Featured" entry in its (hidden) main filter dropdown.
        private static FeaturedQuickFilter.SortingFilter UchFeatured(UndergroundComputer uc)
        {
            if (_uchFeatured != null) return _uchFeatured;
            DropdownMenu dm = uc.mainFilterDropdown;
            if (dm == null || dm.dropdownEntries == null) return null;
            for (int i = 0; i < dm.dropdownEntries.Count; i++)
            {
                FeaturedQuickFilter q = dm.dropdownEntries[i] != null ? dm.dropdownEntries[i].GetComponent<FeaturedQuickFilter>() : null;
                if (q != null && q.sortingFilter != null && q.sortingFilter.filterType == FeaturedQuickFilter.FilterTypes.Featured)
                {
                    _uchFeatured = q.sortingFilter;
                    break;
                }
            }
            return _uchFeatured;
        }

        // ---- our server requests: strictly one at a time, never stacked in the game's request queue ----

        private static bool _busy, _rerun;
        private static int _rerunStart;

        private static int BeginLoading(UndergroundComputer uc, string failKey)
        {
            _clearPage(uc);
            _fCurrentQuery.SetValue(uc, null);   // a slower game request still in flight must not overwrite our page
            return StartRequest(failKey);
        }

        // Shows the result (or whatever the user picked meanwhile) through the normal page path.
        private static void EndLoading(UndergroundComputer uc, int startIndex)
        {
            _requests.Reset();
            _activeQuery = null;
            _busy = false;
            _retryAt = Time.realtimeSinceStartup + 30f;
            LevelLibraryPlugin.LogInfo("LevelNET request finished; latch reset.");
            if (PortalActions.Busy) { _rerun = true; return; }
            if (_rerun) { _rerun = false; startIndex = _rerunStart; }
            if (Visible(uc)) RefreshWithoutSelection(uc, startIndex);
        }

        // Level info arrived (disk cache or a background request): run a page request that waited for it, or fill in a
        // catalog view that was still missing levels. A complete view is left alone (no flicker during refreshes).
        internal static void OnInfoChanged()
        {
            if (_catalogShown || _rerun) _refreshPending = true; // main-thread tick; only the waiting/catalog view
        }

        private static readonly RequestLatch _requests = new RequestLatch();
        private static GameSparksQuery _activeQuery;
        private static string _activeFailKey;
        private static UndergroundComputer _owner;
        private static bool _refreshPending;
        private static float _nextTick, _retryAt;
        private static int _catalogVersion = -1, _infoVersion = -1;

        private static bool Visible(UndergroundComputer uc)
        {
            if (uc == null || !Enabled || !IsNetFilter(uc.currentFilter)
                || PickableBuildButton.buildMenuCurrentState != PickableBuildButton.BuildScreenStates.FeaturedLevelTab) return false;
            InventoryBook book = uc.GetComponentInParent<InventoryBook>();
            return book == null || (book.Visible && book.CurrentScreenpage == uc.GetComponent<InventoryPage>());
        }

        internal static void ResetInstance(UndergroundComputer uc)
        {
            _owner = uc;
            _requests.Reset();
            PurgeRequest();
            _busy = _rerun = _refreshPending = _catalogShown = _uchFeaturedWanted = false;
            _blockKey = _failedKey = _catalogKey = _searchKey = null;
            _blocks.Clear(); _blockTime.Clear(); _blockTotal = 0;
            _catalogList = _searchData = _uchFeaturedList = null;
            _uchFeatured = null; _uchFeaturedFailedAt = -1000f;
            _catalogMissing = 0; _rerunStart = 0; _nextTick = 0;
            _accessTried = _accessOk = false;
        }

        private static int StartRequest(string failKey)
        {
            _activeFailKey = failKey;
            _busy = true; _rerun = false;
            LevelLibraryPlugin.LogInfo("LevelNET request started; latch set.");
            return _requests.Start(Time.realtimeSinceStartup, 60);
        }

        private static void PurgeRequest()
        {
            GameSparksQuery q = _activeQuery;
            _activeQuery = null;
            if (q == null || q.IsDone) return;
            q.ForcePurge();
            if (GameSparksManager.Instance != null) GameSparksManager.Instance.ReleaseWebRequestLock(q);
        }

        // Native page clearing deselects cards. Delay background redraw until selection is released;
        // never call OnClickQuickFilter/Select or touch any cursor during data-arrival refreshes.
        private static void RefreshWithoutSelection(UndergroundComputer uc, int start)
        {
            if (PickableBuildButton.SelectedEntry != null) { _refreshPending = true; return; }
            _refreshPending = false;
            LevelLibraryPlugin.LogInfo("LevelNET visible page refreshed (data arrival/deferred load).");
            uc.UpdateFeaturedLevelView(start);
        }

        internal static void Tick(UndergroundComputer uc)
        {
            float now = Time.realtimeSinceStartup;
            if (now < _nextTick) return;
            _nextTick = now + 0.25f;
            if (_requests.Expire(now))
            {
                PurgeRequest();
                _busy = false; _failedKey = _activeFailKey; _retryAt = now + 30f;
                _uchFeaturedFailedAt = now;
                _refreshPending = true;
                LevelLibraryPlugin.LogWarning("LevelNET request timeout (60s); latch reset; late callbacks ignored.");
            }
            if (_catalogVersion != LvlNetCatalog.Version || _infoVersion != LvlNetInfo.Version)
            {
                _catalogVersion = LvlNetCatalog.Version; _infoVersion = LvlNetInfo.Version;
                if (_catalogShown) _refreshPending = true;
            }
            if (_failedKey != null && now >= _retryAt)
            {
                _failedKey = null; _refreshPending = true;
                LevelLibraryPlugin.LogInfo("LevelNET failure latch reset after retry delay.");
            }
            if (!ReferenceEquals(_owner, uc) || !Visible(uc) || !InitAccess()) return;
            if (_busy || LvlNetInfo.InFlight || PortalActions.Busy || uc.CurrentlyLoading) return;
            if (_catalogShown && _uchFeaturedWanted && now - _uchFeaturedFailedAt >= 60f) _refreshPending = true;
            if (_rerun)
            {
                _rerun = false; RefreshWithoutSelection(uc, _rerunStart);
            }
            else if (_refreshPending) RefreshWithoutSelection(uc, (int)_fFirstIndex.GetValue(uc));
        }

        private static List<UndergroundComputer.FeaturedLevelData> Records(GameSparksQuery q)
        {
            object rec;
            if (q == null || q.HasError || q.ResultData == null || !q.ResultData.TryGetValue("records", out rec)) return null;
            return rec as List<UndergroundComputer.FeaturedLevelData>;
        }

        // ---- catalog views (Featured, Legal, Non-legal): built from LvlNetInfo, no request of their own ----

        private static readonly List<UndergroundComputer.FeaturedLevelData> Empty = new List<UndergroundComputer.FeaturedLevelData>();
        private static string _catalogKey;
        private static List<UndergroundComputer.FeaturedLevelData> _catalogList;
        private static int _catalogMissing;     // levels of the shown subset whose info hasn't arrived yet
        private static bool _catalogShown;      // the page currently shows a catalog view

        // Key of the last load that failed; shown as an empty page (no automatic retry) until the user changes something.
        private static string _failedKey;

        // Featured = LVLNet 2.0 party maps, best first; with All Types (and Legal on All Levels) UCH's own Featured list
        // (challenges and other levels) is mixed in further down and less often. Legal / Non-legal narrow it (or, for
        // other sorts, all catalog levels).
        private static void ShowCatalog(UndergroundComputer uc, int startIndex)
        {
            int legalSel = LevelLibraryPlugin.CfgLegal.Value;
            bool? legal = legalSel == LegalOnly ? true : legalSel == LegalNon ? (bool?)false : null;
            bool? party = FeaturedSort ? (bool?)true : null;
            bool mix = FeaturedSort && legal == null && uc.currentFilter.levelType == FeaturedQuickFilter.LevelTypes.Any;
            if (mix) EnsureUchFeatured(uc);
            string key = party + "|" + legal + "|" + mix + "|" + LvlNetCatalog.Version + "|" + LvlNetInfo.Version + "|"
                + (mix ? _uchFeaturedVersion : 0);
            if (key != _catalogKey || _catalogList == null)
            {
                List<LvlNetLevel> levels = LvlNetCatalog.Select(party, legal);
                List<UndergroundComputer.FeaturedLevelData> list = new List<UndergroundComputer.FeaturedLevelData>(levels.Count);
                int missing = 0;
                for (int i = 0; i < levels.Count; i++)
                {
                    UndergroundComputer.FeaturedLevelData d = LvlNetInfo.Get(levels[i].Code);
                    if (d != null) list.Add(d);
                    else missing++;
                }
                if (FeaturedSort)
                {
                    list.Sort(FeaturedBestFirst);
                    if (mix && _uchFeaturedList != null) list = MixIn(list, _uchFeaturedList);
                }
                _catalogKey = key;
                _catalogList = list;
                _catalogMissing = missing;
            }
            _catalogShown = true;
            RenderLocal(uc, Narrow(uc, _catalogList, (uc.currentFilter.searchTerms ?? "").Trim()), startIndex);
        }

        private static int FeaturedBestFirst(UndergroundComputer.FeaturedLevelData a, UndergroundComputer.FeaturedLevelData b)
        {
            int c = FeaturedUp(b, a);
            return c != 0 ? c : string.CompareOrdinal(a.code, b.code);
        }

        // After the first MixStart LVLNet maps, one UCH level after every MixEvery LVLNet maps; leftovers go last.
        private const int MixStart = 12, MixEvery = 4;

        private static List<UndergroundComputer.FeaturedLevelData> MixIn(List<UndergroundComputer.FeaturedLevelData> lvlnet,
            List<UndergroundComputer.FeaturedLevelData> uch)
        {
            List<UndergroundComputer.FeaturedLevelData> extra = new List<UndergroundComputer.FeaturedLevelData>(uch.Count);
            for (int i = 0; i < uch.Count; i++)
                if (uch[i] != null && LvlNetCatalog.Get(uch[i].code) == null) extra.Add(uch[i]);   // not already an LVLNet map
            List<UndergroundComputer.FeaturedLevelData> result = new List<UndergroundComputer.FeaturedLevelData>(lvlnet.Count + extra.Count);
            int next = 0;
            for (int i = 0; i < lvlnet.Count; i++)
            {
                if (i >= MixStart && (i - MixStart) % MixEvery == 0 && next < extra.Count) result.Add(extra[next++]);
                result.Add(lvlnet[i]);
            }
            while (next < extra.Count) result.Add(extra[next++]);
            return result;
        }

        // ---- UCH's own Featured list (all types) for mixing into Featured: one request, kept 30 minutes ----

        private const int UchFeaturedFetch = 120;
        private static readonly TimeSpan UchFeaturedLifetime = TimeSpan.FromMinutes(30);
        private static List<UndergroundComputer.FeaturedLevelData> _uchFeaturedList;
        private static DateTime _uchFeaturedAt;
        private static int _uchFeaturedVersion;
        private static bool _uchFeaturedWanted;
        private static float _uchFeaturedFailedAt = -1000f;

        // Starts the request when needed and the line is free; the page is shown meanwhile and re-rendered on the answer.
        private static void EnsureUchFeatured(UndergroundComputer uc)
        {
            if (_uchFeaturedList != null && DateTime.UtcNow - _uchFeaturedAt < UchFeaturedLifetime) return;
            if (Time.realtimeSinceStartup - _uchFeaturedFailedAt < 60f) return;
            if (_busy || LvlNetInfo.InFlight || GameSparksManager.Instance == null) { _uchFeaturedWanted = true; return; }
            _uchFeaturedWanted = false;
            FeaturedQuickFilter.SortingFilter uch = UchFeatured(uc);
            FeaturedQuickFilter.SortingFilter f = uc.currentFilter.Clone();
            f.filterType = FeaturedQuickFilter.FilterTypes.Featured;
            if (uch != null) { f.sortBy = uch.sortBy; f.descending = uch.descending; }
            // Unfiltered: Uploaded, difficulty and mods are applied locally like for the LVLNet maps.
            f.levelType = FeaturedQuickFilter.LevelTypes.Any;
            f.cutoffDays = 0;
            f.lowerDifficultyBound = 0f;
            f.upperDifficultyBound = 1f;
            f.showMods = 0;
            f.searchTerms = "";
            int request = StartRequest("featured");
            GameSparksQuery q = GameSparksManager.Instance.CreateQuery(false);
            _activeQuery = q;
            q.GetFeaturedLevelList(0, UchFeaturedFetch, f);
            q.FinishListeners += new UnityAction<GameSparksQuery>(done =>
            {
                if (!_requests.Accept(request)) return;
                List<UndergroundComputer.FeaturedLevelData> recs = Records(done);
                if (recs == null)
                {
                    LevelLibraryPlugin.LogWarning("UCH Featured list failed: " + done.Error);
                    _uchFeaturedFailedAt = Time.realtimeSinceStartup;
                }
                else
                {
                    _uchFeaturedList = recs;
                    _uchFeaturedAt = DateTime.UtcNow;
                    _uchFeaturedVersion++;
                }
                EndLoading(uc, (int)_fFirstIndex.GetValue(uc));
            });
        }

        private static string DifficultyKey(FeaturedQuickFilter.SortingFilter f)
        {
            return f.lowerDifficultyBound.ToString("R", CultureInfo.InvariantCulture) + "-"
                + f.upperDifficultyBound.ToString("R", CultureInfo.InvariantCulture);
        }

        // Catalog view: type, Uploaded, difficulty, mods and search applied locally (the server applied them for search
        // results). Difficulty = the game's completion-rate range (Easy / Medium / Hard); levels nobody attempted have
        // no difficulty and only show under Any, like their "-" on the card.
        private static List<UndergroundComputer.FeaturedLevelData> Narrow(UndergroundComputer uc,
            List<UndergroundComputer.FeaturedLevelData> data, string search)
        {
            FeaturedQuickFilter.LevelTypes type = uc.currentFilter.levelType;
            float lowDiff = uc.currentFilter.lowerDifficultyBound, highDiff = uc.currentFilter.upperDifficultyBound;
            bool byDifficulty = lowDiff > 0f || highDiff < 1f;
            int cutoff = (int)_fCutoff.GetValue(uc);
            int mods = (int)_fShowMods.GetValue(uc);
            long minMs = cutoff > 0 ? (long)(DateTime.UtcNow.AddDays(-cutoff) - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds : 0L;
            List<UndergroundComputer.FeaturedLevelData> list = new List<UndergroundComputer.FeaturedLevelData>(data.Count);
            for (int i = 0; i < data.Count; i++)
            {
                UndergroundComputer.FeaturedLevelData d = data[i];
                if (d == null) continue;
                if (type != FeaturedQuickFilter.LevelTypes.Any && d.levelType != type) continue;
                if (minMs > 0 && d.timestamp < minMs) continue;
                if (byDifficulty && (d.attempts <= 0 || d.completionRate < lowDiff || d.completionRate > highDiff)) continue;
                if (mods == 1 && !d.hasMods) continue;
                if (mods == 2 && d.hasMods) continue;
                list.Add(d);
            }
            return Rank(list, search, true);
        }

        // ---- search on All: best match out of the server's any-word results ----

        private static string _searchKey;
        private static List<UndergroundComputer.FeaturedLevelData> _searchData;

        // Usually ONE request: the 100 most played matches. Only if none of them has the search in its name, a second
        // request adds the 100 newest matches (a fresh level with few plays). Ranking happens in Rank().
        private static void ShowSearch(UndergroundComputer uc, int startIndex, string search)
        {
            FeaturedQuickFilter.SortingFilter f = uc.currentFilter;
            string key = search.ToLowerInvariant() + "|" + f.levelType + "|" + f.cutoffDays + "|" + f.showMods + "|" + DifficultyKey(f);
            if (key == _searchKey && _searchData != null)
            {
                RenderLocal(uc, Rank(new List<UndergroundComputer.FeaturedLevelData>(_searchData), search, false), startIndex);
                return;
            }
            if (key == _failedKey) { RenderLocal(uc, Empty, 0); return; }
            int request = BeginLoading(uc, key);
            FeaturedQuickFilter.SortingFilter byPlays = f.Clone();
            byPlays.sortBy = "playCount";
            byPlays.descending = true;
            string[] words = search.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            GameSparksQuery q1 = GameSparksManager.Instance.CreateQuery(false);
            _activeQuery = q1;
            q1.GetFeaturedLevelList(0, SearchFetch, byPlays);
            q1.FinishListeners += new UnityAction<GameSparksQuery>(done1 =>
            {
                if (!_requests.Accept(request)) return;
                List<UndergroundComputer.FeaturedLevelData> merged = new List<UndergroundComputer.FeaturedLevelData>();
                HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                List<UndergroundComputer.FeaturedLevelData> first = Records(done1);
                if (first == null)
                {
                    LevelLibraryPlugin.LogWarning("LevelNET search failed: " + done1.Error);
                    _failedKey = key;
                    EndLoading(uc, startIndex);
                    return;
                }
                AddUnique(merged, seen, first);
                bool nameHit = false;
                for (int i = 0; i < merged.Count && !nameHit; i++) nameHit = Score(merged[i], search, words) <= 2;
                if (nameHit || !Enabled)
                {
                    _searchKey = key;
                    _searchData = merged;
                    EndLoading(uc, startIndex);
                    return;
                }
                FeaturedQuickFilter.SortingFilter newest = f.Clone();
                newest.sortBy = "date";
                newest.descending = true;
                GameSparksQuery q2 = GameSparksManager.Instance.CreateQuery(false);
                _activeQuery = q2;
                q2.GetFeaturedLevelList(0, SearchFetch, newest);
                q2.FinishListeners += new UnityAction<GameSparksQuery>(done2 =>
                {
                    if (!_requests.Accept(request)) return;
                    AddUnique(merged, seen, Records(done2));
                    _searchKey = key;
                    _searchData = merged;
                    EndLoading(uc, startIndex);
                });
            });
        }

        private static void AddUnique(List<UndergroundComputer.FeaturedLevelData> into, HashSet<string> seen,
            List<UndergroundComputer.FeaturedLevelData> recs)
        {
            if (recs == null) return;
            for (int i = 0; i < recs.Count; i++)
                if (recs[i] != null && seen.Add(recs[i].code ?? "")) into.Add(recs[i]);
        }

        // ---- ranking + sorting ----

        private static int _randomSeed = 12345;

        // requireAllWords: drop entries that don't contain every word (catalog). Otherwise they only rank last (server
        // search results, which match any word).
        private static List<UndergroundComputer.FeaturedLevelData> Rank(List<UndergroundComputer.FeaturedLevelData> list,
            string search, bool requireAllWords)
        {
            string phrase = (search ?? "").Trim();
            string[] words = phrase.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            int n = list.Count;
            int[] score = new int[n];
            List<int> keep = new List<int>(n);
            for (int i = 0; i < n; i++)
            {
                score[i] = words.Length == 0 ? 0 : Score(list[i], phrase, words);
                if (requireAllWords && score[i] > 3) continue;
                keep.Add(i);
            }
            // While searching, Featured and Newest order each match group by average plays per year instead (popular
            // levels first, without old maps riding on plays from years ago); any other choice is kept. Without a search,
            // Featured keeps the list's own order (built in ShowCatalog).
            int sort = SortField(LevelLibraryPlugin.CfgNetSort.Value);
            bool asc = SortAscending(LevelLibraryPlugin.CfgNetSort.Value);
            Comparison<UndergroundComputer.FeaturedLevelData> order;
            if (words.Length > 0 && ((sort == SortDate && !asc) || sort == SortFeatured))
                order = (a, b) => PlaysPerYear(b).CompareTo(PlaysPerYear(a));
            else if (sort == SortFeatured) order = (a, b) => 0;
            else order = SortComparison(sort, asc);
            keep.Sort((a, b) =>
            {
                int c = score[a].CompareTo(score[b]);
                if (c == 0) c = order(list[a], list[b]);
                return c != 0 ? c : a.CompareTo(b);
            });
            List<UndergroundComputer.FeaturedLevelData> result = new List<UndergroundComputer.FeaturedLevelData>(keep.Count);
            for (int i = 0; i < keep.Count; i++) result.Add(list[keep[i]]);
            return result;
        }

        // 1 name is or starts with the phrase (one group, so "Precision Hell 3" with 7k plays beats a 19-play copy named
        // exactly "Precision Hell"), 2 contains the phrase, 3 all words (name / author / site creators), 4 other.
        private static int Score(UndergroundComputer.FeaturedLevelData d, string phrase, string[] words)
        {
            string name = (d.name ?? "").Trim();
            if (name.StartsWith(phrase, StringComparison.OrdinalIgnoreCase)) return 1;
            if (name.IndexOf(phrase, StringComparison.OrdinalIgnoreCase) >= 0) return 2;
            LvlNetLevel site = LvlNetCatalog.Get(d.code);
            string extra = (d.authorName ?? "") + " " + (site != null ? site.Creators : "");
            for (int w = 0; w < words.Length; w++)
                if (name.IndexOf(words[w], StringComparison.OrdinalIgnoreCase) < 0
                    && extra.IndexOf(words[w], StringComparison.OrdinalIgnoreCase) < 0) return 4;
            return 3;
        }

        // Ascending comparison for the sort field, flipped for descending (Random ignores the direction).
        private static Comparison<UndergroundComputer.FeaturedLevelData> SortComparison(int sort, bool ascending)
        {
            Comparison<UndergroundComputer.FeaturedLevelData> up;
            switch (sort)
            {
                case SortPlays: up = (a, b) => a.playCount.CompareTo(b.playCount); break;
                case SortRating: up = (a, b) => a.rating.CompareTo(b.rating); break;
                case SortName: up = (a, b) => string.Compare(a.name, b.name, StringComparison.OrdinalIgnoreCase); break;
                case SortRandom: return (a, b) => RandomKey(a).CompareTo(RandomKey(b));
                case SortFeatured: up = FeaturedUp; break;
                default: up = (a, b) => a.timestamp.CompareTo(b.timestamp); break;
            }
            if (ascending) return up;
            return (a, b) => up(b, a);
        }

        // Featured quality, ascending: tournament-legal maps above the rest, then UCH rating, then plays per year.
        private static int FeaturedUp(UndergroundComputer.FeaturedLevelData a, UndergroundComputer.FeaturedLevelData b)
        {
            int c = LvlNetCatalog.IsLegal(a.code).CompareTo(LvlNetCatalog.IsLegal(b.code));
            if (c == 0) c = a.rating.CompareTo(b.rating);
            if (c == 0) c = PlaysPerYear(a).CompareTo(PlaysPerYear(b));
            return c;
        }

        // UCH's server only knows total plays, so "recent popularity" is approximated as plays per year since upload
        // (at least one year, so brand-new levels aren't inflated).
        private static readonly long EpochTicks = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

        private static double PlaysPerYear(UndergroundComputer.FeaturedLevelData d)
        {
            double years = (DateTime.UtcNow.Ticks - (EpochTicks + d.timestamp * TimeSpan.TicksPerMillisecond)) / (double)TimeSpan.TicksPerDay / 365.25;
            return d.playCount / Math.Max(1.0, years);
        }

        // Stable per level for one Random selection, so paging keeps the same order.
        private static int RandomKey(UndergroundComputer.FeaturedLevelData d)
        {
            unchecked
            {
                int h = _randomSeed;
                string code = d.code ?? "";
                for (int i = 0; i < code.Length; i++) h = h * 31 + code[i];
                h ^= h >> 15;
                h *= 0x2c1b3c6d;
                h ^= h >> 12;
                return h;
            }
        }

        // ---- "L" badge on tournament-legal cards (cards are reused between pages, so it is switched off too) ----

        internal static void ShowBadge(SnapshotEntry __instance, UndergroundComputer.FeaturedLevelData data)
        {
            bool show = Enabled && data != null && !data.isLocal && !string.IsNullOrEmpty(data.code) && LvlNetCatalog.IsLegal(data.code);
            try { SetBadge(__instance, show); }
            catch (Exception e) { LevelLibraryPlugin.LogWarning("Legal badge error: " + e.Message); }
        }

        private static void SetBadge(SnapshotEntry entry, bool show)
        {
            RawImage thumb = entry.thumbnailImage;
            if (thumb == null) return;
            Transform t = thumb.transform.Find(BadgeName);
            if (!show)
            {
                if (t != null && t.gameObject.activeSelf) t.gameObject.SetActive(false);
                return;
            }
            if (t == null) t = CreateBadge(entry, thumb);
            if (!t.gameObject.activeSelf) t.gameObject.SetActive(true);
        }

        // Small dark tile with a gold "L", tucked into the thumbnail's top-right corner.
        private static Transform CreateBadge(SnapshotEntry entry, RawImage thumb)
        {
            Rect r = thumb.rectTransform.rect;
            float size = r.height >= 1f ? r.height * 0.15f : 40f;

            GameObject box = new GameObject(BadgeName, typeof(RectTransform));
            box.layer = thumb.gameObject.layer;
            RectTransform rt = (RectTransform)box.transform;
            rt.SetParent(thumb.transform, false);
            rt.anchorMin = rt.anchorMax = new Vector2(1f, 1f);
            rt.pivot = new Vector2(1f, 1f);
            rt.sizeDelta = new Vector2(size, size);
            rt.anchoredPosition = new Vector2(-size * 0.25f, -size * 0.25f);
            Image bg = box.AddComponent<Image>();
            bg.color = new Color(0.08f, 0.08f, 0.1f, 0.72f);
            bg.raycastTarget = false;

            GameObject txt = new GameObject("L", typeof(RectTransform));
            txt.layer = box.layer;
            RectTransform trt = (RectTransform)txt.transform;
            trt.SetParent(rt, false);
            trt.anchorMin = Vector2.zero;
            trt.anchorMax = Vector2.one;
            trt.offsetMin = trt.offsetMax = Vector2.zero;
            Text label = txt.AddComponent<Text>();
            label.font = entry.levelNameText != null && entry.levelNameText.font != null
                ? entry.levelNameText.font : Resources.GetBuiltinResource<Font>("Arial.ttf");
            label.text = "L";
            label.fontSize = Mathf.Max(8, Mathf.RoundToInt(size * 0.72f));
            label.alignment = TextAnchor.MiddleCenter;
            label.horizontalOverflow = HorizontalWrapMode.Overflow;
            label.verticalOverflow = VerticalWrapMode.Overflow;
            label.color = new Color(1f, 0.79f, 0.24f, 1f);
            label.raycastTarget = false;
            return rt;
        }
    }
}
