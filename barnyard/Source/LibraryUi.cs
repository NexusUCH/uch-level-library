using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BepInEx;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace UCHLevelLibrary
{
    // Builds the Local Levels filter bar by cloning LVLNet's "Main Filters" panel (dropdowns) and its
    // "AdvancedSearch" box, so the controls look exactly like the native ones. Shown only on the Local Levels page;
    // the native (greyed-out) filter panel is hidden while ours is up and restored afterwards.
    internal static class LibraryUi
    {
        internal static readonly string[] TypeOptions = { "All Types", "Challenge", "Party" };
        internal static readonly string[] SortOptions = { "Newest", "Oldest", "Name A-Z", "Name Z-A" };
        internal static readonly string[] SavedOptions = { "Any Time", "Past Day", "Past Week", "Past Month", "Past Year" };
        internal static readonly string[] ModsOptions = { "Any Mods", "With Mods", "No Mods" };

        private static UndergroundComputer _owner;
        private static float _retryUiAt, _nextUiTick;
        private static PickableBuildButton _randomBtn, _revertBtn;
        private static Text[] _randomTexts, _revertTexts;
        private static CanvasGroup _randomGroup, _revertGroup;

        internal static void ResetInstance()
        {
            if (_root != null) UnityEngine.Object.Destroy(_root);
            CleanupNet();
            _owner = _netOwner = null;
            _root = null; _origMainFilters = null; _nativeMain = null;
            _searchBtn = _eraseBtn = _numberBtn = null;
            _searchField = _numberField = null; _placeholder = null;
            _ddType = _ddSort = _ddSaved = _ddStage = _ddMods = null;
            _buildFailed = _netFailed = _dumped = _nativeWanted = false;
            _pinnedOnce = false; _stillFrames = 0; _switchShown = false;
            _retryUiAt = _nextUiTick = 0;
        }

        private static void CleanupNet()
        {
            PortalActionUi.Reset();
            if (_ddNetSort != null) UnityEngine.Object.Destroy(_ddNetSort.gameObject);
            if (_ddLegal != null) UnityEngine.Object.Destroy(_ddLegal.gameObject);
            if (_netSwitch != null) UnityEngine.Object.Destroy(_netSwitch.gameObject);
            if (_randomBtn != null) UnityEngine.Object.Destroy(_randomBtn.gameObject);
            if (_revertBtn != null) UnityEngine.Object.Destroy(_revertBtn.gameObject);
            _ddNetSort = _ddLegal = null;
            _netSwitch = _randomBtn = _revertBtn = null;
        }

        internal static void Tick(UndergroundComputer uc)
        {
            PortalActionUi.CheckClosed();
            if (uc == null || Time.realtimeSinceStartup < _nextUiTick) return;
            _nextUiTick = Time.realtimeSinceStartup + 0.5f;
            if ((_buildFailed || _netFailed) && Time.realtimeSinceStartup >= _retryUiAt)
            {
                _buildFailed = _netFailed = false;
                LevelLibraryPlugin.LogInfo("UI build latch reset for retry.");
            }
            Sync(uc, false);
        }
        private static GameObject _root;
        private static Transform _origMainFilters;
        private static bool _nativeWanted;
        private static bool _buildFailed;
        private static bool _dumped;

        private static DropdownMenu _ddType, _ddSort, _ddSaved, _ddStage, _ddMods;
        private static readonly List<string> StageScenes = new List<string>();
        private static PickableBuildButton _searchBtn, _eraseBtn, _numberBtn;
        private static InputField _searchField, _numberField;
        private static Text _placeholder;

        // LevelNET page controls: the LVLNet 2.0 switch (always on that page) and, while LVLNet 2.0 is on, Sort (in place
        // of the native main filter dropdown) and Legal.
        private static DropdownMenu _ddNetSort, _ddLegal;
        private static GameObject _nativeMain;
        private static PickableBuildButton _netSwitch;
        private static GameObject _netSwitchOn, _netSwitchOff, _netSwitchCheck;
        private static RectTransform _netSwitchBox, _tabRow;
        private static Text[] _netSwitchTexts;
        private static UndergroundComputer _netOwner;
        private static bool _netFailed;
        private const string ClonePrefix = "LevelLibrary ";

        // Barnyard adds entries of its own to the game's dropdowns ("Following", "For my skill").
        private const string ClientPrefix = "CompUCH ";

        // The game's main filter stands on one of Barnyard's entries: that list and that dropdown stay Barnyard's.
        internal static bool ClientEntryPicked(UndergroundComputer uc)
        {
            DropdownEntry e = uc != null && uc.mainFilterDropdown != null ? uc.mainFilterDropdown.selectedDropdownEntry : null;
            return e != null && e.gameObject.name.StartsWith(ClientPrefix, StringComparison.Ordinal);
        }

        // A feature was switched off (its gate is already false): remove its controls, give the game's own back.
        internal static void PartsChanged(UndergroundComputer uc)
        {
            if (!Parts.LocalOn && _root != null)
            {
                SetActive(_origMainFilters != null ? _origMainFilters.gameObject : null, _nativeWanted);
                UnityEngine.Object.Destroy(_root);
                _root = null;
                _searchBtn = _eraseBtn = _numberBtn = null;
                _searchField = _numberField = null; _placeholder = null;
                _ddType = _ddSort = _ddSaved = _ddStage = _ddMods = null;
            }
            if (!Parts.LvlNetOn && !Parts.PortalsOn)
            {
                SetActive(_nativeMain, true);
                CleanupNet();
                _netOwner = null; _nativeMain = null;
            }
            if (uc != null && (Parts.LocalOn || Parts.LvlNetOn || Parts.PortalsOn)) Sync(uc, false);
        }

        // Called after the game's own UpdateVisibility / RefreshMainFilter.
        internal static void Sync(UndergroundComputer uc, bool fromUpdateVisibility)
        {
            if (uc == null) return;
            LevelLibraryPlugin.ObserveComputer(uc);
            SyncNet(uc);
            // The game shows "Main Filters" (mainRowContainer) only for the host on the LVLNet page; read its
            // decision right after UpdateVisibility, before we hide it again.
            if (fromUpdateVisibility)
                _nativeWanted = uc.mainRowContainer != null && uc.mainRowContainer.gameObject.activeSelf;
            else if (_root == null)   // nothing of ours covers it (switched on while the computer exists): its state is the game's
                _nativeWanted = uc.mainRowContainer != null && uc.mainRowContainer.gameObject.activeSelf;
            bool show = Parts.LocalOn && _nativeWanted && LevelLibraryPlugin.LocalPageActive(uc);
            if (show && (_root == null || _owner != uc) && !_buildFailed) Build(uc);
            if (_root == null) return;
            if (_root.activeSelf != show) _root.SetActive(show);
            if (_origMainFilters != null)
            {
                bool nativeOn = show ? false : _nativeWanted;
                if (_origMainFilters.gameObject.activeSelf != nativeOn) _origMainFilters.gameObject.SetActive(nativeOn);
            }
        }

        internal static bool HandleAccept(PickableBuildButton btn, PickCursor cursor)
        {
            if (btn == null) return false;
            if (btn == _randomBtn || btn == _revertBtn)
            {
                if (!PortalActionUi.CanAccept(btn)) return true;
                PortalActionUi.Press(btn);
                PortalActions.Start(_netOwner, btn == _revertBtn);
                return true;
            }
            if (btn == _netSwitch)
            {
                bool on = !LevelLibraryPlugin.LevelNet2;
                LevelLibraryPlugin.SetLevelNet2(on);
                // The game's own sounds: the level-unlock chime for on, the tick-box uncheck for off.
                try { AkSoundEngine.PostEvent(on ? "UI_Lobby_Level_UnlockIsAvailable" : "UI_UPad_TickBox_Uncheck", btn.gameObject); }
                catch (Exception e) { LevelLibraryPlugin.LogWarning("LVLNet 2.0 switch sound: " + e.Message); }
                return true;
            }
            if (_searchBtn == null) return false;
            if (btn == _searchBtn && _searchField != null)
            {
                Controller.LockInputField(_searchField, OnSearchSubmitted, true);
                PickableButton.AllowOnlyButtons(new PickableButton[] { _searchBtn, _eraseBtn });
                SteamDeck.OpenVirtualKeyboard(cursor, 0, 0, 10, 10);
                return true;
            }
            if (btn == _numberBtn && _numberField != null)
            {
                Controller.LockInputField(_numberField, OnNumberSubmitted, true);
                PickableButton.AllowOnlyButtons(new PickableButton[] { _numberBtn, _eraseBtn });
                SteamDeck.OpenVirtualKeyboard(cursor, 0, 0, 10, 10);
                return true;
            }
            if (btn == _eraseBtn)
            {
                if (_searchField != null) _searchField.text = "";
                if (_numberField != null) _numberField.text = "";
                LevelLibraryPlugin.SetSearch("", "");
                PickableButton.ResetMasks();
                return true;
            }
            return false;
        }

        private static void OnSearchSubmitted(string text)
        {
            LevelLibraryPlugin.SetSearch(text, null);
            PickableButton.ResetMasks();
        }

        private static void OnNumberSubmitted(string text)
        {
            LevelLibraryPlugin.SetSearch(null, text);
            PickableButton.ResetMasks();
        }

        internal static void UpdateCount(int shown, int total)
        {
            if (_placeholder == null) return;
            _placeholder.text = shown == total ? "Search " + total + " levels" : "Search (" + shown + "/" + total + ")";
        }

        internal static void RefreshStageEntries()
        {
            if (_ddStage == null) return;
            StageScenes.Clear();
            StageScenes.AddRange(LibraryIndex.DistinctScenes());
            string[] opts = new string[StageScenes.Count + 1];
            opts[0] = "All Levels";
            int sel = 0;
            for (int i = 0; i < StageScenes.Count; i++)
            {
                opts[i + 1] = Pretty(StageScenes[i]);
                if (StageScenes[i] == LevelLibraryPlugin.CfgStage.Value) sel = i + 1;
            }
            Configure(_ddStage, "Levels:", opts, sel, OnStageChanged);
        }

        private static void Build(UndergroundComputer uc)
        {
            _owner = uc;
            _root = null;
            try
            {
                Transform mf = uc.mainRowContainer != null ? uc.mainRowContainer : FindDeep(uc.transform, "Main Filters");
                Transform srcInput = uc.advancedSearchBox != null ? uc.advancedSearchBox.transform : null;
                Transform srcErase = srcInput != null && srcInput.parent != null ? srcInput.parent.Find("EraseSearch") : null;
                if (mf == null || srcInput == null) { Fail("filter panel not found (Main Filters / Search Input)"); return; }
                Transform srcTop = mf.Find("Top Row");
                Transform srcDate = srcTop != null ? srcTop.Find("Date Cutoff Dropdown") : null;
                if (srcDate == null) { Fail("Date Cutoff Dropdown not found"); return; }

                _origMainFilters = mf;

                GameObject root = UnityEngine.Object.Instantiate(mf.gameObject, mf.parent, false);
                _root = root;
                root.name = "LevelLibrary Filters";
                root.SetActive(true);
                Transform top = root.transform.Find("Top Row");
                Transform bottom = root.transform.Find("Bottom Row");
                if (top == null || bottom == null) { UnityEngine.Object.Destroy(root); Fail("Top/Bottom Row missing"); return; }
                // The copy must start from the native row: drop any of our clones and show the native dropdowns.
                for (int i = top.childCount - 1; i >= 0; i--)
                {
                    Transform c = top.GetChild(i);
                    if (c.name.StartsWith(ClonePrefix, StringComparison.Ordinal)) Kill(c);
                    else if (c.name == "Level Type Dropdown" || c.name == "Difficulty Dropdown") c.gameObject.SetActive(true);
                }

                // Both rows share one 4-column grid (row 2 copies row 1's padding and spacing):
                //   row 1: Sort | Type | Saved | Modifiers
                //   row 2: Search name ........ x | Level ID | Levels
                HorizontalLayoutGroup topH = top.GetComponent<HorizontalLayoutGroup>();
                HorizontalLayoutGroup botH = bottom.GetComponent<HorizontalLayoutGroup>();
                float padL = topH != null ? topH.padding.left : 28f, padR = topH != null ? topH.padding.right : 0f;
                float spacing = topH != null ? topH.spacing : 15f;
                if (botH != null && topH != null)
                {
                    botH.padding = new RectOffset(topH.padding.left, topH.padding.right, botH.padding.top, botH.padding.bottom);
                    botH.spacing = topH.spacing;
                    botH.childAlignment = topH.childAlignment;
                }
                float rowW = ((RectTransform)top).rect.width;
                if (rowW < 500f) rowW = 2585f;
                float col = Mathf.Floor((rowW - padL - padR - 3f * spacing) / 4f);

                _ddSort = Dropdown(top, "Level Type Dropdown");
                _ddType = Dropdown(top, "Date Cutoff Dropdown");
                _ddSaved = Dropdown(top, "Difficulty Dropdown");
                Kill(top.Find("ShowMods"));
                Kill(top.Find("Show Unpublished (Admin Only)"));
                _ddMods = CloneDropdown(srcDate, top, "Mods Dropdown", col);
                if (_ddSort != null) SetWidth(_ddSort.gameObject, col);
                if (_ddType != null) SetWidth(_ddType.gameObject, col);
                if (_ddSaved != null) SetWidth(_ddSaved.gameObject, col);

                bottom.gameObject.SetActive(true);
                for (int i = bottom.childCount - 1; i >= 0; i--) Kill(bottom.GetChild(i));

                BuildSearch(bottom, srcInput, srcErase, 2f * col + spacing, col);
                _ddStage = CloneDropdown(srcDate, bottom, "Levels Dropdown", col);

                Configure(_ddType, "Type:", TypeOptions, LevelLibraryPlugin.CfgType.Value, OnTypeChanged);
                Configure(_ddSort, "Sort:", SortOptions, LevelLibraryPlugin.CfgSort.Value, OnSortChanged);
                Configure(_ddSaved, "Saved:", SavedOptions, LevelLibraryPlugin.CfgSaved.Value, OnSavedChanged);
                Configure(_ddMods, "Modifiers:", ModsOptions, LevelLibraryPlugin.CfgMods.Value, OnModsChanged);
                _root = root;
                _buildFailed = false;
                RefreshStageEntries();
                if (LevelLibraryPlugin.Master != null && LevelLibraryPlugin.LastFiltered != null)
                    UpdateCount(LevelLibraryPlugin.LastFiltered.Count, LevelLibraryPlugin.Master.Count);

                if (!_dumped && LevelLibraryPlugin.CfgDebugDump.Value)
                {
                    _dumped = true;
                    Routine.Start(Parts.Lead, DumpNextFrame(mf.parent, uc));
                }
            }
            catch (Exception e)
            {
                if (_root != null) UnityEngine.Object.Destroy(_root);
                _root = null;
                Fail(e.ToString());
            }
        }

        // LevelNET page. While LVLNet 2.0 is on, the native main filter (Featured / Trending ...) is hidden and our Sort
        // clone sits in its place, so the game's containers still decide when the row is visible. The LVLNet 2.0 switch
        // shows on the online lists; the Legal dropdown also needs the game's search box.
        private static void SyncNet(UndergroundComputer uc)
        {
            if (!Parts.LvlNetOn && !Parts.PortalsOn) return;
            bool on = LvlNetView.Enabled;
            bool client = on && ClientEntryPicked(uc);
            if ((_netOwner != uc || _netSwitch == null) && !_netFailed) BuildNet(uc);
            if (_netOwner != uc) return;
            SetActive(_nativeMain, !on || client);
            if (_ddNetSort != null) SetActive(_ddNetSort.gameObject, on && !client);
            bool netPage = !LevelLibraryPlugin.LocalPageActive(uc) && LvlNetView.IsNetFilter(uc.currentFilter)
                && PickableBuildButton.buildMenuCurrentState == PickableBuildButton.BuildScreenStates.FeaturedLevelTab;
            bool searchShown = uc.advancedSearchBox != null && uc.advancedSearchBox.gameObject.activeSelf;
            bool challenge = uc.currentFilter != null && uc.currentFilter.levelType == FeaturedQuickFilter.LevelTypes.Challenge;
            if (_ddLegal != null) SetActive(_ddLegal.gameObject, on && !client && netPage && searchShown && !challenge);
            if (_netSwitch != null)
            {
                bool controlsPage = PickableBuildButton.buildMenuCurrentState == PickableBuildButton.BuildScreenStates.FeaturedLevelTab
                    && (netPage || LevelLibraryPlugin.LocalPageActive(uc));
                SetActive(_netSwitch.gameObject, controlsPage && Parts.LvlNetOn);
                if (_randomBtn != null) SetActive(_randomBtn.gameObject, controlsPage && Parts.PortalsOn);
                if (_revertBtn != null) SetActive(_revertBtn.gameObject, controlsPage && Parts.PortalsOn);
                if (controlsPage) SizeSwitch();
            }
            SetActive(_netSwitchOn, on);
            SetActive(_netSwitchOff, !on);
            SetActive(_netSwitchCheck, on);
        }

        private static void SetActive(GameObject go, bool active)
        {
            if (go != null && go.activeSelf != active) go.SetActive(active);
        }

        private static void BuildNet(UndergroundComputer uc)
        {
            CleanupNet();
            _netOwner = uc;
            _ddNetSort = _ddLegal = null;
            _netSwitch = null;
            _netSwitchOn = _netSwitchOff = null;
            try
            {
                DropdownMenu main = uc.mainFilterDropdown;
                Transform mf = uc.mainRowContainer != null ? uc.mainRowContainer : FindDeep(uc.transform, "Main Filters");
                Transform top = mf != null ? mf.Find("Top Row") : null;
                Transform type = top != null ? top.Find("Level Type Dropdown") : null;
                Transform tab = FindDeep(uc.transform, "Featured Levels Tab");
                RectTransform search = uc.advancedSearchBox != null ? uc.advancedSearchBox.transform as RectTransform : null;
                if (main == null || type == null || tab == null || search == null || search.parent == null)
                {
                    _netFailed = true; _retryUiAt = Time.realtimeSinceStartup + 5f;
                    LevelLibraryPlugin.LogWarning("LVLNet 2.0 controls not built: native LevelNET filters not found");
                    return;
                }
                _nativeMain = main.gameObject;
                _book = uc.GetComponentInParent<InventoryBook>();
                _computerPage = uc.GetComponent<InventoryPage>();

                _ddNetSort = CloneInPlace(main.transform, "Sort Dropdown");
                Configure(_ddNetSort, "Sort by:", LvlNetView.SortOptions, LevelLibraryPlugin.CfgNetSort.Value, LvlNetView.OnSortChanged);
                _ddLegal = BuildLegal(type, search);
                Configure(_ddLegal, "Legal:", LvlNetView.LegalOptions, LevelLibraryPlugin.CfgLegal.Value, LvlNetView.OnLegalChanged);
                BuildSwitch(tab, top.Find("ShowMods"));
                if (_netSwitch == null) throw new InvalidOperationException("Native button clone unavailable");
                _randomBtn = BuildAction(tab, "Random 4", out _randomTexts, out _randomGroup);
                _revertBtn = BuildAction(tab, "Revert", out _revertTexts, out _revertGroup);
                PortalActionUi.Bind(uc, _randomBtn, _revertBtn);
                _netFailed = false;
                if (!_dumped && LevelLibraryPlugin.CfgDebugDump.Value)
                {
                    _dumped = true;
                    Routine.Start(Parts.Lead, DumpNextFrame(_switchRect.parent, uc));
                }
            }
            catch (Exception e)
            {
                CleanupNet();
                _netFailed = true; _retryUiAt = Time.realtimeSinceStartup + 5f;
                LevelLibraryPlugin.LogWarning("LVLNet 2.0 controls not built: " + e);
            }
        }

        // "LVLNet 2.0" switch in the game window's top-right corner (30 px in): a clone of the LevelNET tab, lit like a
        // selected tab while on, with a tick box in front of the label. It stays in the computer's canvas (so UCH's
        // cursor can click it) and PinSwitch keeps it on the window corner while the computer is open.
        private static void BuildSwitch(Transform tab, Transform tickBox)
        {
            _tabRow = tab.parent as RectTransform;
            Transform holder = _tabRow != null && _tabRow.parent != null ? _tabRow.parent.parent : null;
            if (holder == null) { LevelLibraryPlugin.LogWarning("LVLNet 2.0 switch not built: tab row not found"); return; }

            GameObject go = UnityEngine.Object.Instantiate(tab.gameObject, holder, false);
            go.name = ClonePrefix + "LVLNet 2.0 Switch";
            go.transform.SetSiblingIndex(_tabRow.parent.GetSiblingIndex() + 1);   // drawn under the game's pop-up dialogs
            _switchRect = (RectTransform)go.transform;
            LayoutElement le = go.GetComponent<LayoutElement>();
            if (le != null) le.ignoreLayout = true;
            RectTransform rt = (RectTransform)go.transform;
            rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0.5f, 0.5f);
            rt.localScale = Vector3.one;

            _netSwitchTexts = go.GetComponentsInChildren<Text>(true);
            for (int i = 0; i < _netSwitchTexts.Length; i++)
            {
                Text t = _netSwitchTexts[i];
                KillLoc(t);
                t.text = "LVLNet 2.0";
                t.alignment = TextAnchor.MiddleCenter;
                t.resizeTextMaxSize = t.fontSize;
                t.resizeTextMinSize = Mathf.Min(10, t.fontSize);
                t.resizeTextForBestFit = true;
                RectTransform tr = t.rectTransform;
                tr.anchorMin = Vector2.zero;
                tr.anchorMax = Vector2.one;
                tr.pivot = new Vector2(0.5f, 0.5f);
            }
            Transform on = go.transform.Find("HighlightBackground"), off = go.transform.Find("LowLightBackground");
            _netSwitchOn = on != null ? on.gameObject : null;
            _netSwitchOff = off != null ? off.gameObject : null;

            // Tick box: a dark tile with the game's tick in gold (same look as the "L" badge on legal levels).
            Transform yes = tickBox != null ? tickBox.Find("YesImage") : null;
            Image checkSrc = yes != null ? yes.GetComponent<Image>() : null;
            _netSwitchBox = MakeIcon(go.transform, "Tick Box", null, new Color(0.08f, 0.08f, 0.1f, 0.72f));
            _netSwitchBox.anchorMin = _netSwitchBox.anchorMax = _netSwitchBox.pivot = new Vector2(0f, 0.5f);
            if (checkSrc != null)
            {
                RectTransform check = MakeIcon(_netSwitchBox, "Tick", checkSrc.sprite, new Color(1f, 0.79f, 0.24f, 1f));
                check.anchorMin = new Vector2(0.1f, 0.1f);
                check.anchorMax = new Vector2(0.9f, 0.9f);
                check.offsetMin = check.offsetMax = Vector2.zero;
                _netSwitchCheck = check.gameObject;
            }
            Canvas canvas = holder.GetComponentInParent<Canvas>();
            _switchCanvas = canvas != null ? canvas.rootCanvas : null;
            _switchGroup = go.AddComponent<CanvasGroup>();
            _switchGroup.alpha = 0f;   // PinSwitch shows it once it sits in the corner
            _switchCollider = go.GetComponent<BoxCollider2D>();
            if (_switchCollider != null) _switchCollider.enabled = false;
            _switchShown = false;
            go.SetActive(true);
            _netSwitch = go.GetComponent<PickableBuildButton>();
            if (_netSwitch != null) _netSwitch.Enable(true);
            SizeSwitch();
        }

        private static PickableBuildButton BuildAction(Transform template, string label, out Text[] texts, out CanvasGroup group)
        {
            return PortalActionUi.Create(_netOwner, _switchRect.parent, label, out texts, out group);
        }

        private const float CornerPadding = 30f;   // screen pixels from the window's top-right corner
        private static Canvas _switchCanvas;
        private static RectTransform _switchRect;
        private static CanvasGroup _switchGroup;
        private static BoxCollider2D _switchCollider;
        private static bool _switchShown;
        private static InventoryBook _book;
        private static InventoryPage _computerPage;

        private static bool _pinnedOnce;
        private static int _stillFrames;
        private static Vector2 _lastScreenA, _lastScreenB;

        // Keeps the switch's top-right corner 30 px inside the window's top-right corner and hides it unless the computer
        // is the open screen. Called from the framework's late tick; works only while one of the controls is active
        // (two field reads + a few point conversions).
        internal static void Late()
        {
            if (_netSwitch == null) return;
            if (_netSwitch.gameObject.activeInHierarchy || (_randomBtn != null && _randomBtn.gameObject.activeInHierarchy)) PinSwitch(_switchRect);
            PortalActionUi.Paint();
        }

        private static void PinSwitch(RectTransform rt)
        {
            RectTransform holder = rt != null ? rt.parent as RectTransform : null;
            if (holder == null) return;
            // The computer's canvas stays alive when it is closed, so check that the computer is the screen being shown.
            bool open = (_book == null || (_book.Visible && _book.CurrentScreenpage == _computerPage))
                && PickableBuildButton.buildMenuCurrentState == PickableBuildButton.BuildScreenStates.FeaturedLevelTab;
            Camera cam = null;
            if (_switchCanvas != null && _switchCanvas.renderMode != RenderMode.ScreenSpaceOverlay)
                cam = _switchCanvas.worldCamera != null ? _switchCanvas.worldCamera : Camera.main;

            // Re-pin only while the computer's display stands still on screen. While it opens or closes the switch keeps
            // its place on the display and comes up (and goes away) together with it.
            Vector2 a = RectTransformUtility.WorldToScreenPoint(cam, holder.TransformPoint(Vector3.zero));
            Vector2 b = RectTransformUtility.WorldToScreenPoint(cam, holder.TransformPoint(new Vector3(1000f, 1000f, 0f)));
            bool moving = (a - _lastScreenA).sqrMagnitude > 0.25f || (b - _lastScreenB).sqrMagnitude > 0.25f;
            _lastScreenA = a;
            _lastScreenB = b;
            _stillFrames = moving ? 0 : Mathf.Min(_stillFrames + 1, 1000);
            if (open && _stillFrames >= 2)
            {
                Vector3 world;
                Vector2 corner = new Vector2(Screen.width - CornerPadding, Screen.height - CornerPadding);
                if (RectTransformUtility.ScreenPointToWorldPointInRectangle(holder, corner, cam, out world))
                {
                    Vector3 local = holder.InverseTransformPoint(world);
                    Vector2 size = rt.sizeDelta;
                    rt.localPosition = new Vector3(local.x - size.x * 0.5f, local.y - size.y * 0.5f, 0f);
                    _pinnedOnce = true;
                }
            }

            // Hidden until it has a corner position (the very first opening) and whenever the computer isn't open.
            bool show = open && _pinnedOnce;
            PortalActionUi.Update(open && _pinnedOnce);
            if (show != _switchShown)
            {
                _switchShown = show;
                if (_switchGroup != null) _switchGroup.alpha = show ? 1f : 0f;
                if (_switchCollider != null) _switchCollider.enabled = show;
            }
        }

        // Plain UI image (sprite null = solid colour).
        private static RectTransform MakeIcon(Transform parent, string name, Sprite sprite, Color color)
        {
            GameObject go = new GameObject(name, typeof(RectTransform));
            go.layer = parent.gameObject.layer;
            RectTransform rt = (RectTransform)go.transform;
            rt.SetParent(parent, false);
            Image img = go.AddComponent<Image>();
            img.sprite = sprite;
            img.color = color;
            img.preserveAspect = sprite != null;
            img.raycastTarget = false;
            return rt;
        }

        // Same height as the tabs (they are only laid out once the computer is open, so this re-runs whenever the switch
        // is shown; never per frame). The position is PinSwitch's job.
        private static void SizeSwitch()
        {
            if (_netSwitch == null || _tabRow == null) return;
            RectTransform rt = (RectTransform)_netSwitch.transform;
            float h = 0f;
            for (int i = 0; i < _tabRow.childCount && h < 1f; i++)
            {
                RectTransform t = _tabRow.GetChild(i) as RectTransform;
                if (t != null && t.gameObject.activeSelf) h = t.rect.height;
            }
            if (h < 1f) h = 200f;   // tabs not laid out yet: their minimum height
            Camera camera = _switchCanvas != null && _switchCanvas.renderMode != RenderMode.ScreenSpaceOverlay
                ? (_switchCanvas.worldCamera != null ? _switchCanvas.worldCamera : Camera.main) : null;
            Vector2 x0 = RectTransformUtility.WorldToScreenPoint(camera, rt.parent.TransformPoint(Vector3.zero));
            Vector2 x1 = RectTransformUtility.WorldToScreenPoint(camera, rt.parent.TransformPoint(Vector3.right));
            float pixelsPerUnit = Mathf.Max(0.001f, Vector2.Distance(x0, x1));
            h = PortalLogic.TopBarHeight(h, Screen.width, pixelsPerUnit);
            Vector2 y1 = RectTransformUtility.WorldToScreenPoint(camera, rt.parent.TransformPoint(Vector3.up));
            float pixelsY = Mathf.Max(0.001f, Vector2.Distance(x0, y1));
            // Match native height when space permits. If the computer canvas is unusually large,
            // fit the complete row above or to the right of every visible search field.
            h = FitSearch(h, pixelsPerUnit, pixelsY, camera, _netOwner.advancedSearchBox != null ? _netOwner.advancedSearchBox.inputField : null);
            h = FitSearch(h, pixelsPerUnit, pixelsY, camera, _searchField);
            h = FitSearch(h, pixelsPerUnit, pixelsY, camera, _numberField);
            float w = h * 2.4f;
            rt.sizeDelta = new Vector2(w, h);
            BoxCollider2D col = _netSwitch.GetComponent<BoxCollider2D>();
            if (col != null) { col.offset = Vector2.zero; col.size = new Vector2(w, h); }

            float pad = h * 0.2f, box = _netSwitchBox != null ? h * 0.42f : 0f;
            if (_netSwitchBox != null)
            {
                _netSwitchBox.sizeDelta = new Vector2(box, box);
                _netSwitchBox.anchoredPosition = new Vector2(pad, 0f);
            }
            float textLeft = box > 0f ? pad + box + pad * 0.5f : pad;
            for (int i = 0; i < _netSwitchTexts.Length; i++)
            {
                RectTransform tr = _netSwitchTexts[i].rectTransform;
                // Text sits inside a background that fills the switch; offsets are relative to that background.
                tr.offsetMin = new Vector2(textLeft, 0f);
                tr.offsetMax = new Vector2(-pad * 0.6f, 0f);
            }
        }

        private static float FitSearch(float height, float pixelsX, float pixelsY, Camera camera, InputField field)
        {
            if (field == null || !field.gameObject.activeInHierarchy) return height;
            Rect search = ScreenBounds(field.transform as RectTransform, camera);
            return PortalLogic.FitAboveOrRight(height, Screen.width, Screen.height, pixelsX, pixelsY, search.xMax, search.yMax);
        }

        private static Rect ScreenBounds(RectTransform rt, Camera camera)
        {
            Vector3[] corners = new Vector3[4]; rt.GetWorldCorners(corners);
            Vector2 a = RectTransformUtility.WorldToScreenPoint(camera, corners[0]);
            Vector2 min = a, max = a;
            for (int i = 1; i < corners.Length; i++)
            {
                a = RectTransformUtility.WorldToScreenPoint(camera, corners[i]);
                min = Vector2.Min(min, a); max = Vector2.Max(max, a);
            }
            return Rect.MinMaxRect(min.x, min.y, max.x, max.y);
        }

        // Clone placed right after the original in the same parent (same size and layout slot).
        private static DropdownMenu CloneInPlace(Transform src, string name)
        {
            GameObject go = UnityEngine.Object.Instantiate(src.gameObject, src.parent, false);
            go.name = ClonePrefix + name;
            go.transform.SetSiblingIndex(src.GetSiblingIndex() + 1);
            go.SetActive(true);
            return go.GetComponent<DropdownMenu>();
        }

        // Clone of the native "Level Type" dropdown (same size, so its click area matches), placed right of the
        // search box's erase "x" on the same row.
        private static DropdownMenu BuildLegal(Transform src, RectTransform search)
        {
            Transform area = search.parent;
            RectTransform erase = area.Find("EraseSearch") as RectTransform;
            Vector2 size = ((RectTransform)src).rect.size;
            if (size.x < 1f) size = new Vector2(636f, 100f);
            float left = erase != null
                ? erase.anchoredPosition.x + erase.rect.width * (1f - erase.pivot.x)
                : search.anchoredPosition.x + search.rect.width * (1f - search.pivot.x);

            GameObject go = UnityEngine.Object.Instantiate(src.gameObject, area, false);
            go.name = ClonePrefix + "Legal Dropdown";
            LayoutElement le = go.GetComponent<LayoutElement>();
            if (le != null) le.ignoreLayout = true;
            RectTransform rt = (RectTransform)go.transform;
            rt.anchorMin = search.anchorMin;
            rt.anchorMax = search.anchorMax;
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.sizeDelta = size;
            rt.anchoredPosition = new Vector2(left + 40f + size.x * 0.5f, search.anchoredPosition.y);
            go.SetActive(true);
            return go.GetComponent<DropdownMenu>();
        }

        private static void Fail(string why)
        {
            _buildFailed = true; _retryUiAt = Time.realtimeSinceStartup + 5f;
            LevelLibraryPlugin.LogWarning("Level Library UI not built: " + why);
            WriteDebug("Level Library UI not built: " + why);
        }

        private static DropdownMenu Dropdown(Transform row, string name)
        {
            Transform t = row.Find(name);
            return t != null ? t.GetComponent<DropdownMenu>() : null;
        }

        private const float Gap = 12f, RowHeight = 100f;

        private static DropdownMenu CloneDropdown(Transform src, Transform parent, string name, float width)
        {
            GameObject go = UnityEngine.Object.Instantiate(src.gameObject, parent, false);
            go.name = name;
            go.SetActive(true);
            SetWidth(go, width);
            return go.GetComponent<DropdownMenu>();
        }

        private static void SetWidth(GameObject go, float width)
        {
            RectTransform rt = go.transform as RectTransform;
            if (rt != null) rt.sizeDelta = new Vector2(width, rt.sizeDelta.y);
            LayoutElement le = go.GetComponent<LayoutElement>();
            if (le == null) le = go.AddComponent<LayoutElement>();
            le.preferredWidth = width;
            le.minWidth = width;
        }

        // Empty layout cell in the row; children are placed inside it by hand.
        private static RectTransform MakeCell(Transform row, string name, float width)
        {
            GameObject box = new GameObject(name, typeof(RectTransform));
            box.layer = row.gameObject.layer;
            RectTransform rt = (RectTransform)box.transform;
            rt.SetParent(row, false);
            rt.anchorMin = rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.sizeDelta = new Vector2(width, RowHeight);
            LayoutElement le = box.AddComponent<LayoutElement>();
            le.preferredWidth = width;
            le.minWidth = width;
            le.preferredHeight = RowHeight;
            return rt;
        }

        // Places a clone in a cell with a CENTRE pivot (the click collider is centred on the pivot) and sizes its
        // collider to the new rect so the whole box is clickable.
        private static GameObject PlaceClone(Transform src, RectTransform cell, string name, float left, float width, float height)
        {
            GameObject go = UnityEngine.Object.Instantiate(src.gameObject, cell, false);
            go.name = name;
            go.SetActive(true);
            RectTransform rt = (RectTransform)go.transform;
            rt.anchorMin = rt.anchorMax = new Vector2(0f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = new Vector2(left + width * 0.5f, 0f);
            rt.sizeDelta = new Vector2(width, height);
            BoxCollider2D col = go.GetComponent<BoxCollider2D>();
            if (col != null) { col.offset = Vector2.zero; col.size = new Vector2(width, height); }
            PickableButton pb = go.GetComponent<PickableButton>();
            if (pb != null) pb.Enable(true);
            return go;
        }

        // Row 2 starts with clones of LVLNet's search input + erase "x" (two columns wide), then the Level ID input.
        private static void BuildSearch(Transform row, Transform srcInput, Transform srcErase, float searchCellW, float numberW)
        {
            RectTransform srcEraseRt = srcErase as RectTransform;
            float eraseW = srcEraseRt != null ? srcEraseRt.rect.width : 0f, eraseH = srcEraseRt != null ? srcEraseRt.rect.height : 0f;
            float inputW = searchCellW - (srcErase != null ? Gap + eraseW : 0f);
            RectTransform cell = MakeCell(row, "LevelLibrary Search", searchCellW);
            cell.SetAsFirstSibling();
            GameObject input = PlaceClone(srcInput, cell, "Search Input", 0f, inputW, RowHeight);
            GameObject erase = srcErase != null ? PlaceClone(srcErase, cell, "EraseSearch", inputW + Gap, eraseW, eraseH) : null;

            RectTransform numCell = MakeCell(row, "LevelLibrary Number", numberW);
            numCell.SetSiblingIndex(1);
            GameObject number = PlaceClone(srcInput, numCell, "Number Input", 0f, numberW, RowHeight);

            _searchBtn = input.GetComponent<PickableBuildButton>();
            _eraseBtn = erase != null ? erase.GetComponent<PickableBuildButton>() : null;
            _numberBtn = number.GetComponent<PickableBuildButton>();
            _searchField = SetupField(_searchBtn, LevelLibraryPlugin.Search, "Search levels", LevelLibraryPlugin.QueueSearch);
            _numberField = SetupField(_numberBtn, LevelLibraryPlugin.NumberSearch, "Level ID", LevelLibraryPlugin.QueueNumber);
            if (_numberField != null)
            {
                _numberField.contentType = InputField.ContentType.IntegerNumber;
                _numberField.characterLimit = 6;
            }
            _placeholder = _searchField != null ? _searchField.placeholder as Text : null;
        }

        private static InputField SetupField(PickableBuildButton btn, string text, string placeholder, UnityAction<string> onChange)
        {
            if (btn == null) return null;
            InputField f = btn.inputField != null ? btn.inputField : btn.GetComponentInChildren<InputField>(true);
            if (f == null) return null;
            f.onValueChanged = new InputField.OnChangeEvent();
            f.onEndEdit = new InputField.EndEditEvent();
            f.text = text ?? "";
            f.onValueChanged.AddListener(onChange);
            Text ph = f.placeholder as Text;
            KillLoc(ph);
            if (ph != null) ph.text = placeholder;
            return f;
        }

        // Replace a cloned dropdown's entries with our own (same entry prefab, non-localized labels).
        private static void Configure(DropdownMenu dm, string header, string[] options, int selected, Action<int> onChange)
        {
            if (dm == null || dm.popupBox == null) return;
            Transform popup = dm.popupBox;
            DropdownEntry tpl = null;
            for (int i = 0; i < popup.childCount; i++)
            {
                Transform c = popup.GetChild(i);
                if (!c.gameObject.activeSelf && c.GetComponent<DropdownEntry>() != null) continue;   // pending destroy
                DropdownEntry de = c.GetComponent<DropdownEntry>();
                if (de == null)
                {
                    Text t = c.GetComponentInChildren<Text>(true);
                    KillLoc(t);
                    if (t != null) t.text = header;
                }
                else if (tpl == null && !c.name.StartsWith(ClientPrefix, StringComparison.Ordinal)) tpl = de;
            }
            if (tpl == null) return;

            List<GameObject> made = new List<GameObject>(options.Length);
            for (int i = 0; i < options.Length; i++)
            {
                GameObject go = UnityEngine.Object.Instantiate(tpl.gameObject, popup, false);
                go.name = options[i];
                MonoBehaviour[] mbs = go.GetComponents<MonoBehaviour>();
                for (int k = 0; k < mbs.Length; k++)
                    if (mbs[k] != null && mbs[k].GetType().Name.StartsWith("Featured", StringComparison.Ordinal))
                        UnityEngine.Object.DestroyImmediate(mbs[k]);
                DropdownEntry e = go.GetComponent<DropdownEntry>();
                if (e.labelText == null) e.labelText = go.GetComponentInChildren<Text>(true);
                Text[] texts = go.GetComponentsInChildren<Text>(true);
                for (int k = 0; k < texts.Length; k++) KillLoc(texts[k]);
                if (e.labelText != null) e.labelText.text = options[i];
                e.EntryValue = i;
                go.SetActive(true);
                made.Add(go);
            }

            if (dm.dropdownEntries == null) dm.dropdownEntries = new List<DropdownEntry>();
            for (int i = 0; i < dm.dropdownEntries.Count; i++)
            {
                DropdownEntry old = dm.dropdownEntries[i];
                if (old == null) continue;
                old.gameObject.SetActive(false);
                UnityEngine.Object.Destroy(old.gameObject);
            }
            dm.dropdownEntries.Clear();
            for (int i = 0; i < made.Count; i++) dm.AddEntry(made[i]);

            dm.OnValueChange = new UnityEvent();
            DropdownMenu captured = dm;
            dm.OnValueChange.AddListener(() =>
            {
                DropdownEntry s = captured.selectedDropdownEntry;
                if (s != null) onChange(s.EntryValue);
            });

            int idx = Mathf.Clamp(selected, 0, dm.dropdownEntries.Count - 1);
            DropdownEntry sel = dm.dropdownEntries[idx];
            dm.selectedDropdownEntry = sel;
            if (dm.mainLabel != null && sel.labelText != null) dm.mainLabel.text = sel.labelText.text;
            dm.SetClickDisabled(false);
        }

        private static void OnTypeChanged(int v) { LevelLibraryPlugin.CfgType.Value = v; LevelLibraryPlugin.ReapplyIfVisible(false); }
        private static void OnSortChanged(int v) { LevelLibraryPlugin.CfgSort.Value = v; LevelLibraryPlugin.ReapplyIfVisible(false); }
        private static void OnSavedChanged(int v) { LevelLibraryPlugin.CfgSaved.Value = v; LevelLibraryPlugin.ReapplyIfVisible(false); }
        private static void OnModsChanged(int v) { LevelLibraryPlugin.CfgMods.Value = v; LevelLibraryPlugin.ReapplyIfVisible(false); }
        private static void OnStageChanged(int v)
        {
            LevelLibraryPlugin.CfgStage.Value = v > 0 && v - 1 < StageScenes.Count ? StageScenes[v - 1] : "";
            LevelLibraryPlugin.ReapplyIfVisible(false);
        }

        // The font-size switcher depends on Localize, so it must go first or Localize can't be removed
        // (and would then re-translate our label back to the original term).
        private static void KillLoc(Text t)
        {
            if (t == null) return;
            LocalizationFontSizeSwitcher sw = t.GetComponent<LocalizationFontSizeSwitcher>();
            if (sw != null) UnityEngine.Object.DestroyImmediate(sw);
            I2.Loc.Localize loc = t.GetComponent<I2.Loc.Localize>();
            if (loc != null) UnityEngine.Object.DestroyImmediate(loc);
        }

        private static void Kill(Transform t)
        {
            if (t == null) return;
            t.gameObject.SetActive(false);
            UnityEngine.Object.Destroy(t.gameObject);
        }

        private static Transform FindDeep(Transform t, string name)
        {
            if (t.name == name) return t;
            for (int i = 0; i < t.childCount; i++)
            {
                Transform r = FindDeep(t.GetChild(i), name);
                if (r != null) return r;
            }
            return null;
        }

        // "BlankLevel" -> "Blank Level"
        private static string Pretty(string scene)
        {
            StringBuilder sb = new StringBuilder(scene.Length + 4);
            for (int i = 0; i < scene.Length; i++)
            {
                char c = scene[i];
                if (i > 0 && char.IsUpper(c) && !char.IsUpper(scene[i - 1])) sb.Append(' ');
                sb.Append(c);
            }
            return sb.ToString();
        }

        // ---- one-shot layout dump for tuning (BepInEx\LevelLibrary_ui.txt) ----

        private static IEnumerator DumpNextFrame(Transform area, UndergroundComputer uc)
        {
            yield return null;
            yield return null;
            Canvas.ForceUpdateCanvases();
            StringBuilder sb = new StringBuilder();
            sb.Append("Screen=").Append(Screen.width).Append('x').Append(Screen.height).Append('\n');
            PortalActionUi.AppendDiagnostic(sb);
            Camera camera = _switchCanvas != null && _switchCanvas.renderMode != RenderMode.ScreenSpaceOverlay
                ? (_switchCanvas.worldCamera != null ? _switchCanvas.worldCamera : Camera.main) : null;
            foreach (PickableBuildButton button in new PickableBuildButton[] { _randomBtn, _revertBtn, _netSwitch })
            {
                if (button == null) continue;
                Rect bounds = ScreenBounds(button.transform as RectTransform, camera);
                sb.Append(button.name).Append(" screenRect=").Append(bounds).Append('\n');
                foreach (InputField field in new InputField[] { _searchField, _numberField,
                    uc.advancedSearchBox != null ? uc.advancedSearchBox.inputField : null })
                {
                    if (field == null || !field.gameObject.activeInHierarchy) continue;
                    bool overlap = bounds.Overlaps(ScreenBounds(field.transform as RectTransform, camera));
                    sb.Append("  overlaps ").Append(field.name).Append('=').Append(overlap).Append('\n');
                    if (overlap) LevelLibraryPlugin.LogWarning("UI layout: " + button.name + " overlaps " + field.name);
                }
            }
            sb.Append("mainFilterContainer=").Append(uc.mainFilterContainer != null ? uc.mainFilterContainer.name : "null")
              .Append(" mainRowContainer=").Append(uc.mainRowContainer != null ? uc.mainRowContainer.name : "null").Append('\n');
            if (area != null) DumpTree(area, 0, sb);
            WriteDebug(sb.ToString());
        }

        private static void DumpTree(Transform t, int depth, StringBuilder sb)
        {
            sb.Append(new string(' ', depth * 2)).Append(t.name).Append(t.gameObject.activeSelf ? "" : " [off]");
            RectTransform rt = t as RectTransform;
            if (rt != null)
                sb.Append("  size=").Append(rt.rect.width.ToString("0")).Append('x').Append(rt.rect.height.ToString("0"))
                  .Append(" pos=").Append(rt.anchoredPosition.x.ToString("0")).Append(',').Append(rt.anchoredPosition.y.ToString("0"))
                  .Append(" amin=").Append(rt.anchorMin.ToString()).Append(" amax=").Append(rt.anchorMax.ToString());
            LayoutElement le = t.GetComponent<LayoutElement>();
            if (le != null) sb.Append(" LE(pw=").Append(le.preferredWidth).Append(" ph=").Append(le.preferredHeight).Append(" ign=").Append(le.ignoreLayout).Append(')');
            sb.Append('\n');
            if (depth < 4 && t.name != "PopupBox")
                for (int i = 0; i < t.childCount; i++) DumpTree(t.GetChild(i), depth + 1, sb);
        }

        private static void WriteDebug(string text)
        {
            try { File.WriteAllText(Path.Combine(Paths.BepInExRootPath, "LevelLibrary_ui.txt"), text, Encoding.UTF8); }
            catch { }
        }
    }
}
