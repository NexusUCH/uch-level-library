using System.Reflection;
using CompUCH.Framework;
using HarmonyLib;

namespace UCHLevelLibrary
{
    // Every patch of the mod, one class per feature. Each hook reads its feature's gate first, so an installed patch does
    // nothing while the feature is off.
    internal static class LocalHooks
    {
        internal static void Install(Feature f)
        {
            f.Patch(Targets.Computer("PopulateFeaturedLevelEntriesFromLocalSaves"), new PatchSpec { Hooks = typeof(LocalHooks), Prefix = "BeforeLocalPage" });
            f.Patch(Targets.Computer("UpdateVisibility"), new PatchSpec { Hooks = typeof(LocalHooks), Postfix = "AfterVisibility" });
            f.Patch(Targets.Computer("RefreshMainFilter"), new PatchSpec { Hooks = typeof(LocalHooks), Postfix = "AfterMainFilter" });
            f.Patch(Targets.Entry("Initialize"), new PatchSpec { Hooks = typeof(LocalHooks), Postfix = "AfterCard" });
            f.Patch(Targets.Entry("OnShowTip"), new PatchSpec { Hooks = typeof(LocalHooks), Prefix = "BeforeTip", Postfix = "AfterTip" });
            f.Patch(Targets.Button("OnAccept"), new PatchSpec { Hooks = typeof(LocalHooks), Prefix = "BeforeAccept" });
        }

        private static void BeforeLocalPage(UndergroundComputer __instance, ref int startIndex)
        {
            if (Parts.LocalOn) LevelLibraryPlugin.FilterLocalPage(__instance, ref startIndex);
        }

        private static void AfterVisibility(UndergroundComputer __instance) { if (Parts.LocalLeads) LibraryUi.Sync(__instance, true); }

        private static void AfterMainFilter(UndergroundComputer __instance) { if (Parts.LocalLeads) LibraryUi.Sync(__instance, false); }

        private static void AfterCard(SnapshotEntry __instance, UndergroundComputer.FeaturedLevelData data)
        {
            if (Parts.LocalOn) LevelLibraryPlugin.ShowCardId(__instance, data);
        }

        private static void BeforeTip(SnapshotEntry __instance, out bool __state) { __state = __instance.tipInitialized; }

        private static void AfterTip(SnapshotEntry __instance, bool show, bool __state)
        {
            if (Parts.LocalOn) LevelLibraryPlugin.ShowTipId(__instance, show, __state);
        }

        private static bool BeforeAccept(PickableBuildButton __instance, PickCursor pickCursor)
        {
            return !Parts.LocalLeads || !LibraryUi.HandleAccept(__instance, pickCursor);
        }
    }

    internal static class LvlNetHooks
    {
        internal static void Install(Feature f)
        {
            f.Patch(Targets.Computer("OnClickQuickFilter"), new PatchSpec { Hooks = typeof(LvlNetHooks), Prefix = "BeforeQuickFilter" });
            // Runs after every other prefix: Barnyard fills this page itself for "Following", "For my skill" and a level
            // opened from its bell tab. Those pages stay Barnyard's.
            f.Patch(Targets.Computer("UpdateFeaturedLevelView"), new PatchSpec { Hooks = typeof(LvlNetHooks), Prefix = "BeforeLevelPage", Priority = Priority.Last });
            f.Patch(Targets.Computer("Update"), new PatchSpec { Hooks = typeof(LvlNetHooks), Postfix = "AfterComputerUpdate" });
            f.Patch(Targets.Computer("UpdateVisibility"), new PatchSpec { Hooks = typeof(LvlNetHooks), Postfix = "AfterVisibility" });
            f.Patch(Targets.Computer("RefreshMainFilter"), new PatchSpec { Hooks = typeof(LvlNetHooks), Postfix = "AfterMainFilter" });
            f.Patch(Targets.Entry("Initialize"), new PatchSpec { Hooks = typeof(LvlNetHooks), Postfix = "AfterCard" });
            f.Patch(Targets.Button("OnAccept"), new PatchSpec { Hooks = typeof(LvlNetHooks), Prefix = "BeforeAccept" });
        }

        private static void BeforeQuickFilter(UndergroundComputer __instance, ref FeaturedQuickFilter.SortingFilter filter)
        {
            if (Parts.LvlNetOn) LvlNetView.ApplySort(__instance, ref filter);
        }

        private static bool BeforeLevelPage(UndergroundComputer __instance, int startIndex, bool __runOriginal)
        {
            if (!Parts.LvlNetOn) return true;
            if (!__runOriginal) { LvlNetView.StandAside(); return true; }
            return LvlNetView.ShowPage(__instance, startIndex);
        }

        private static void AfterComputerUpdate(UndergroundComputer __instance) { if (Parts.LvlNetOn) LvlNetView.ShowSpinner(__instance); }

        private static void AfterVisibility(UndergroundComputer __instance) { if (Parts.LvlNetLeads) LibraryUi.Sync(__instance, true); }

        private static void AfterMainFilter(UndergroundComputer __instance) { if (Parts.LvlNetLeads) LibraryUi.Sync(__instance, false); }

        private static void AfterCard(SnapshotEntry __instance, UndergroundComputer.FeaturedLevelData data)
        {
            if (Parts.LvlNetOn) LvlNetView.ShowBadge(__instance, data);
        }

        private static bool BeforeAccept(PickableBuildButton __instance, PickCursor pickCursor)
        {
            return !Parts.LvlNetLeads || !LibraryUi.HandleAccept(__instance, pickCursor);
        }
    }

    internal static class PortalHooks
    {
        internal static void Install(Feature f)
        {
            f.Patch(Targets.Computer("UpdateVisibility"), new PatchSpec { Hooks = typeof(PortalHooks), Postfix = "AfterVisibility" });
            f.Patch(Targets.Computer("RefreshMainFilter"), new PatchSpec { Hooks = typeof(PortalHooks), Postfix = "AfterMainFilter" });
            f.Patch(Targets.Button("OnAccept"), new PatchSpec { Hooks = typeof(PortalHooks), Prefix = "BeforeAccept" });
        }

        private static void AfterVisibility(UndergroundComputer __instance) { if (Parts.PortalsLead) LibraryUi.Sync(__instance, true); }

        private static void AfterMainFilter(UndergroundComputer __instance) { if (Parts.PortalsLead) LibraryUi.Sync(__instance, false); }

        private static bool BeforeAccept(PickableBuildButton __instance, PickCursor pickCursor)
        {
            return !Parts.PortalsLead || !LibraryUi.HandleAccept(__instance, pickCursor);
        }
    }

    internal static class Targets
    {
        internal static MethodInfo Computer(string name) { return AccessTools.DeclaredMethod(typeof(UndergroundComputer), name); }
        internal static MethodInfo Entry(string name) { return AccessTools.DeclaredMethod(typeof(SnapshotEntry), name); }
        internal static MethodInfo Button(string name) { return AccessTools.DeclaredMethod(typeof(PickableBuildButton), name); }
    }
}
