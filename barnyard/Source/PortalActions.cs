using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Xml;
using BepInEx;
using GameSparks.Core;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Events;

namespace UCHLevelLibrary
{
    internal static class PortalActions
    {
        internal static bool Busy { get; private set; }
        internal static string Label = "Random 4";
        private static readonly System.Random Rng = new System.Random();
        private static readonly MethodInfo Load = AccessTools.Method(typeof(UndergroundComputer), "LoadSnapshotIntoPortalSlot");
        private static readonly FieldInfo CurrentQuery = AccessTools.Field(typeof(UndergroundComputer), "currentQuery");
        internal static string BackupPath { get { return Path.Combine(Paths.CachePath, "LevelLibrary_portal_backup.xml"); } }
        internal static bool HasBackup { get { return File.Exists(BackupPath); } }

        private static bool PortalsLoading(UndergroundComputer uc)
        {
            foreach (CustomLevelPortal portal in uc.slotPortals) if (portal.isLoading) return true;
            return false;
        }

        internal static bool HasAuthority(UndergroundComputer uc)
        {
            if (uc == null || LobbyManager.instance == null || !LobbyManager.instance.IsHost
                || uc.slotPortals == null || uc.slotPortals.Length == 0 || uc.ComputerSlots.Length < uc.slotPortals.Length) return false;
            foreach (CustomLevelPortal p in uc.slotPortals) if (p == null || !p.hasAuthority) return false;
            return true;
        }

        internal static void Message(string text)
        {
            LevelLibraryPlugin.LogInfo("Portals: " + text);
            if (UserMessageManager.Instance != null)
                UserMessageManager.Instance.UserMessage(text, 4f, UserMessageManager.UserMsgPriority.hi, true);
        }

        internal static void Start(UndergroundComputer uc, bool revert)
        {
            if (Busy || !Parts.PortalsOn) return;
            if (!HasAuthority(uc)) { Message("Only the host can change portal slots."); return; }
            if (Load == null || CurrentQuery == null) { Message("Portal loading is unavailable in this game version."); return; }
            if (uc.CurrentlyLoading || CurrentQuery.GetValue(uc) != null || PortalsLoading(uc)) { Message("Computer/portals are loading. Try again shortly."); return; }
            if (revert && !HasBackup) return;
            Busy = true;
            Routine.Start(Parts.Portals, Guard(Run(uc, revert)));
        }

        // Catch iterator errors too; finally in Run releases native loading state after any exit.
        private static IEnumerator Guard(IEnumerator routine)
        {
            try
            {
                while (true)
                {
                    bool next = false;
                    try { next = routine.MoveNext(); }
                    catch (Exception e) { Message("Portal operation failed; backup kept. " + e.Message); }
                    if (!next) break;
                    yield return routine.Current;
                }
            }
            finally
            {
                try { ((IDisposable)routine).Dispose(); }
                finally { Busy = false; Label = "Random 4"; }
            }
        }

        private static List<string> Pool(UndergroundComputer uc)
        {
            List<LegalCandidate> candidates = new List<LegalCandidate>();
            foreach (LvlNetLevel l in LvlNetCatalog.Select(true, true))
                candidates.Add(new LegalCandidate { Code = l.Code, Legal = l.Legal, Party = l.Party });
            List<string> current = new List<string>();
            foreach (CustomLevelPortal p in uc.slotPortals) if (p.snapshotInfo != null) current.Add(p.snapshotInfo.code);
            return PortalLogic.ShuffledPool(candidates, current, uc.slotPortals.Length, Rng);
        }

        private static IEnumerator Run(UndergroundComputer uc, bool revert)
        {
            bool loading = false, allOk = true;
            try
            {
                PortalBackup backup;
                List<string> pool = null;
                if (revert) backup = PortalLogic.Deserialize(File.ReadAllText(BackupPath));
                else
                {
                    // Catalog sync is process-wide and one-shot. Start it even from Local/vanilla mode.
                    LvlNetCatalog.Start(Parts.LvlNetOn ? Parts.LvlNet : Parts.Portals, Paths.CachePath);
                    pool = Pool(uc);
                    if (pool == null && !LvlNetCatalog.Completed)
                    {
                        Label = "Loading...";
                        Message("Loading tournament-legal maps...");
                        float deadline = Time.realtimeSinceStartup + 75f;
                        while (HasAuthority(uc) && pool == null && !LvlNetCatalog.Completed && Time.realtimeSinceStartup < deadline)
                        { yield return new Wait(0.25f); pool = Pool(uc); }
                    }
                    if (!HasAuthority(uc)) { Message("Portal operation stopped: host authority changed."); yield break; }
                    if (pool == null)
                    { Message("Not enough legal party maps for these slots. " + LvlNetCatalog.Status); yield break; }
                    backup = HasBackup ? PortalLogic.Deserialize(File.ReadAllText(BackupPath)) : Capture(uc);
                }
                if (backup.Slots.Count != uc.slotPortals.Length)
                { Message("Backup slot count differs from this lobby; backup kept."); yield break; }

                // Let existing plugin requests finish, and prevent new ones via Busy. Bound the wait.
                float idleUntil = Time.realtimeSinceStartup + 65f;
                while ((LvlNetView.Busy || LvlNetInfo.InFlight || uc.CurrentlyLoading || CurrentQuery.GetValue(uc) != null || PortalsLoading(uc))
                    && Time.realtimeSinceStartup < idleUntil && HasAuthority(uc)) yield return null;
                if (!HasAuthority(uc) || uc.CurrentlyLoading || CurrentQuery.GetValue(uc) != null || PortalsLoading(uc) || LvlNetView.Busy || LvlNetInfo.InFlight)
                { Message("Computer is still loading or authority changed. Try again shortly."); yield break; }
                // Capture immediately before mutation: the player could change slots while the catalog loaded.
                if (!revert)
                {
                    pool = Pool(uc);
                    if (pool == null) { Message("Not enough unused legal party maps."); yield break; }
                    backup = PortalLogic.SaveOnce(BackupPath, HasBackup ? backup : Capture(uc));
                }
                uc.AddLoadingOperation(); loading = true;
                PickableButton.maskAll = true; // Same input protection as native download-into-slot.
                int next = 0;
                // At most three candidates per slot, with a shared shuffled reserve. Existing contents
                // stay in place until a validated download is ready, even when all attempts fail.
                for (int slot = 0; slot < uc.slotPortals.Length; slot++)
                {
                    if (!HasAuthority(uc)) { allOk = false; break; }
                    Label = (revert ? "Revert " : "Random ") + (slot + 1) + "/" + uc.slotPortals.Length;
                    PortalSlotBackup saved = backup.Slots[slot];
                    if (revert && saved.Empty)
                    {
                        uc.OnClickClearCode((PickableBuildButton.LevelSlotEnum)slot);
                        // Also handle an inconsistent native populated flag through native clear methods.
                        if (uc.slotPortals[slot].snapshotInfo != null)
                        { uc.slotPortals[slot].ClearContents(); uc.ComputerSlots[slot].ClearComputerSlotContents(); }
                        // Native single-slot clear omits save persistence; array setter handles nulls.
                        Persist(uc);
                        continue;
                    }
                    if (revert && !string.IsNullOrEmpty(saved.LocalFile))
                    {
                        if (!File.Exists(saved.LocalFile))
                        { allOk = false; Message("Local file missing: " + saved.Name + "; skipped, backup kept."); continue; }
                        if (!Apply(uc, slot, saved.Xml, saved.Code, saved.Name,
                            (FeaturedQuickFilter.LevelTypes)saved.LevelType, null, saved)) allOk = false;
                        continue;
                    }
                    bool ok = false;
                    for (int attempt = 0; attempt < (revert ? 2 : 3) && !ok; attempt++)
                    {
                        if (!HasAuthority(uc)) break;
                        if (!revert && next >= pool.Count) break;
                        string code = revert ? saved.Code : pool[next++];
                        bool finished = false;
                        GameSparksQuery answer = null;
                        GameSparksQuery q = GameSparksManager.Instance.CreateQuery(false);
                        UnityAction<GameSparksQuery> callback = done => { answer = done; finished = true; };
                        q.FinishListeners += callback;
                        uc.slotPortals[slot].NetworkisLoading = true;
                        try
                        {
                            CurrentQuery.SetValue(uc, q);
                            LevelLibraryPlugin.LogInfo("Portals: download slot " + slot + " attempt " + (attempt + 1));
                            q.GetXmlStringFromSnapshotCode(code);
                            float until = Time.realtimeSinceStartup + 70f;
                            while (!finished && Time.realtimeSinceStartup < until && HasAuthority(uc)) yield return null;
                            if (HasAuthority(uc) && finished) ok = ApplyAnswer(uc, slot, code, answer, !revert);
                            if (!ok) LevelLibraryPlugin.LogWarning("Portals: download " + (finished ? "failed" : "timeout/authority lost") + " slot " + slot);
                        }
                        finally
                        {
                            q.FinishListeners -= callback; // Late answers cannot mutate a portal.
                            if (uc != null && ReferenceEquals(CurrentQuery.GetValue(uc), q)) CurrentQuery.SetValue(uc, null);
                            if (!q.IsDone)
                            {
                                q.ForcePurge();
                                if (GameSparksManager.Instance != null) GameSparksManager.Instance.ReleaseWebRequestLock(q);
                            }
                            if (uc != null && uc.slotPortals[slot] != null && uc.slotPortals[slot].hasAuthority)
                                uc.slotPortals[slot].NetworkisLoading = false;
                        }
                    }
                    if (!ok) allOk = false;
                }
                if (revert) PortalLogic.CompleteRevert(BackupPath, allOk);
                if (!allOk) Message("Some slots could not be restored/loaded. Existing contents and backup kept; try again.");
            }
            finally
            {
                if (loading)
                {
                    if (uc != null) uc.RemoveLoadingOperation();
                    PickableButton.ResetMasks();
                }
            }
        }

        private static PortalBackup Capture(UndergroundComputer uc)
        {
            PortalBackup b = new PortalBackup();
            foreach (CustomLevelPortal portal in uc.slotPortals)
            {
                CustomLevelPortal.SnapshotInfo s = portal.snapshotInfo;
                PortalSlotBackup p = new PortalSlotBackup { Empty = s == null };
                if (s != null)
                {
                    p.Name = s.snapshotName; p.Code = s.code; p.Xml = s.xml;
                    p.TargetLevel = (int)s.targetLevel; p.LevelType = (int)s.levelType;
                    // Native persistence restores valid share codes online, all other identities locally.
                    // Never interpret an arbitrary online display name as a Windows filename.
                    if (!GameSparksQuery.ValidateSnapshotCode(s.code))
                    {
                        string file = Path.Combine(QuickSaver.LocalSavesFolder, s.snapshotName ?? "");
                        // Same filename precedence as QuickSaver.FindLocalSaveFilenameWithoutExt (Windows).
                        foreach (string suffix in new string[] { ".snapshot", ".c.snapshot", ".v.snapshot" })
                            if (File.Exists(file + suffix)) { p.LocalFile = file + suffix; break; }
                        if (string.IsNullOrEmpty(p.LocalFile))
                            p.LocalFile = file + QuickSaver.GetLocalSaveSuffixForLevelType(s.levelType) + ".snapshot";
                    }
                    if (s.authorInfo != null)
                    {
                        p.HasAuthor = true; p.AuthorId = s.authorInfo.GSID; p.AuthorName = s.authorInfo.displayName;
                        p.AuthorPlatformId = s.authorInfo.platformID; p.AuthorPlatform = (int)s.authorInfo.platform;
                    }
                }
                b.Slots.Add(p);
            }
            return b;
        }

        private static bool ApplyAnswer(UndergroundComputer uc, int slot, string code, GameSparksQuery q, bool partyOnly)
        {
            try
            {
                if (q == null || q.HasError || q.ResultData == null || q.GetResultDataBool("archived", false)) return false;
                FeaturedQuickFilter.LevelTypes type = (FeaturedQuickFilter.LevelTypes)q.ResultData["levelType"];
                if (partyOnly && type != FeaturedQuickFilter.LevelTypes.Versus) return false;
                return Apply(uc, slot, QuickSaver.GetXmlStringFromBytes((byte[])q.ResultData["bytes"]), code,
                    q.ResultData["name"] as string, type, q.ResultData["authorInfo"] as GSData, null);
            }
            catch (Exception e) { LevelLibraryPlugin.LogWarning("Portals: invalid download: " + e.Message); return false; }
        }

        private static bool Apply(UndergroundComputer uc, int slot, string xml, string code, string name,
            FeaturedQuickFilter.LevelTypes type, GSData author, PortalSlotBackup saved)
        {
            try
            {
                if (!HasAuthority(uc)) return false;
                XmlDocument doc = new XmlDocument(); doc.XmlResolver = null; doc.LoadXml(xml);
                if (doc.DocumentElement == null || string.IsNullOrEmpty(doc.DocumentElement.GetAttribute("levelSceneName"))) return false;
                Load.Invoke(uc, new object[] { (PickableBuildButton.LevelSlotEnum)slot, xml, code, name, slot, type, author, false });
                CustomLevelPortal p = uc.slotPortals[slot];
                if (p.snapshotInfo == null || p.snapshotInfo.snapshotName != name || p.snapshotInfo.xml != doc.OuterXml) return false;
                if (saved != null && saved.HasAuthor)
                {
                    CustomLevelPortal.AuthorInfo a = new CustomLevelPortal.AuthorInfo(saved.AuthorId, saved.AuthorName,
                        saved.AuthorPlatformId, (LobbyPlayer.SocialPlatform)saved.AuthorPlatform);
                    p.snapshotInfo.authorInfo = a;
                    p.SetContents(p.snapshotInfo.targetLevel, name, code, doc.OuterXml, uc.GetSpriteForLevel(p.snapshotInfo.targetLevel), a);
                }
                Persist(uc);
                return true;
            }
            catch (Exception e) { LevelLibraryPlugin.LogWarning("Portals: load failed: " + e.Message); return false; }
        }

        private static void Persist(UndergroundComputer uc)
        {
            CustomLevelPortal.SnapshotInfo[] slots = new CustomLevelPortal.SnapshotInfo[uc.slotPortals.Length];
            for (int i = 0; i < slots.Length; i++) slots[i] = uc.slotPortals[i].snapshotInfo;
            StatTracker.Instance.GetSaveFileDataForMainUser().SetPortalInfo(slots);
        }
    }
}
