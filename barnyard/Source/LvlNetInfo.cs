using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.Serialization;
using System.Text;
using System.Threading;
using CompUCH.Framework;
using UnityEngine;
using UnityEngine.Events;

namespace UCHLevelLibrary
{
    // UCH's own level info (GetLevelInfo records: name, author, plays, rating, difficulty ...) for every LVLNet 2.0
    // catalog level, kept in BepInEx\cache so the Featured / Legal / Non-legal views open instantly. Levels missing from
    // the cache are fetched right away (tournament-legal party maps first), everything is refreshed every 6 hours.
    // Requests: one at a time, never while a LevelNET page request of ours is running or waiting, and only while
    // LVLNet 2.0 is on and this mod's Internet switch allows it. The loop runs on the feature's ticks and mostly sleeps;
    // file reading/writing runs on a thread.
    internal static class LvlNetInfo
    {
        private const int Chunk = 100;
        private const string Header = "#levelinfo1";
        private static readonly TimeSpan RefreshAfter = TimeSpan.FromHours(6);

        private static readonly Dictionary<string, UndergroundComputer.FeaturedLevelData> _byCode =
            new Dictionary<string, UndergroundComputer.FeaturedLevelData>(StringComparer.Ordinal);
        private static string _path;
        private static bool _started, _loadRequested;
        private static long _refreshedTicks;          // UTC ticks of the last complete refresh
        private static volatile bool _loadDone;
        private static List<UndergroundComputer.FeaturedLevelData> _loaded;
        private static long _loadedTicks;
        private static List<UndergroundComputer.FeaturedLevelData> _answer;
        private static bool _answered;
        private static int _requestId;

        // A GetLevelInfo of ours is waiting for its answer.
        internal static bool InFlight;
        // Bumped whenever levels were added or replaced.
        internal static int Version;
        // Levels the current pass still has to fetch (0 = everything in the catalog is known).
        internal static int Pending;

        internal static UndergroundComputer.FeaturedLevelData Get(string code)
        {
            UndergroundComputer.FeaturedLevelData d;
            _byCode.TryGetValue(LvlNetCatalog.NormalizeCode(code), out d);
            return d;
        }

        internal static void Start(Feature owner, string cacheDir)
        {
            if (_started || owner == null) return;
            _started = true;
            _path = Path.Combine(cacheDir, "LevelLibrary_lvlnet_info.tsv");
            if (!_loadRequested)
            {
                _loadRequested = true;
                Background.Run("LevelLibraryInfoLoad", System.Threading.ThreadPriority.Normal, LoadFile);
            }
            Routine.Start(owner, Run(owner.Mod));
        }

        // The feature went off (its routine is already stopped, see the finally block in Run): the next Start begins again.
        internal static void Stopped()
        {
            _started = false;
            Pending = 0;
        }

        private static IEnumerator Run(Mod mod)
        {
            Wait shortWait = new Wait(0.25f);
            Wait idleWait = new Wait(5f);
            while (!_loadDone) yield return shortWait;
            if (_loaded != null)
            {
                for (int i = 0; i < _loaded.Count; i++) _byCode[LvlNetCatalog.NormalizeCode(_loaded[i].code)] = _loaded[i];
                _refreshedTicks = _loadedTicks;
                _loaded = null;
                Version++;
                LvlNetView.OnInfoChanged();
            }

            int checkedCatalog = -1;
            while (true)
            {
                bool stale = DateTime.UtcNow.Ticks - _refreshedTicks > RefreshAfter.Ticks;
                if (!LevelLibraryPlugin.LevelNet2 || !Http.Allowed(mod) || LvlNetCatalog.Count == 0 || (!stale && checkedCatalog == LvlNetCatalog.Version))
                {
                    yield return idleWait;
                    continue;
                }
                checkedCatalog = LvlNetCatalog.Version;
                List<string> codes = Wanted(stale);
                Pending = codes.Count;
                bool failed = false;
                for (int from = 0; from < codes.Count && !failed; from += Chunk)
                {
                    while (!LevelLibraryPlugin.LevelNet2 || LvlNetView.Busy || PortalActions.Busy || GameSparksManager.Instance == null) yield return shortWait;
                    int n = Math.Min(Chunk, codes.Count - from);
                    int id = ++_requestId;
                    _answered = false;
                    _answer = null;
                    InFlight = true;
                    GameSparksQuery q = GameSparksManager.Instance.CreateQuery(false);
                    try
                    {
                        q.GetLevelInfo(codes.GetRange(from, n));
                        q.FinishListeners += new UnityAction<GameSparksQuery>(done => OnAnswer(done, id));
                        float sent = Time.realtimeSinceStartup;
                        while (!_answered && Time.realtimeSinceStartup - sent < 60f) yield return shortWait;
                    }
                    finally
                    {
                        InFlight = false;
                        _requestId++;
                        if (!q.IsDone)
                        {
                            q.ForcePurge();
                            if (GameSparksManager.Instance != null) GameSparksManager.Instance.ReleaseWebRequestLock(q);
                            LevelLibraryPlugin.LogWarning("LVLNet info request ended without an answer (60 s timeout or switched off); latch reset.");
                        }
                    }
                    // a late answer of a timed-out request is ignored
                    if (_answer == null) failed = true;
                    else
                    {
                        for (int i = 0; i < _answer.Count; i++)
                            if (_answer[i] != null && !string.IsNullOrEmpty(_answer[i].code))
                                _byCode[LvlNetCatalog.NormalizeCode(_answer[i].code)] = _answer[i];
                        Version++;
                    }
                    Pending = Math.Max(0, codes.Count - from - n);
                    LvlNetView.OnInfoChanged();
                }
                Pending = 0;
                if (failed)
                {
                    LevelLibraryPlugin.LogWarning("LVLNet 2.0 level info: request failed, retrying in 30 s");
                    checkedCatalog = -1;
                    yield return new Wait(30f);
                    continue;
                }
                if (stale) _refreshedTicks = DateTime.UtcNow.Ticks;
                SaveFile();
            }
        }

        private static void OnAnswer(GameSparksQuery done, int id)
        {
            if (id != _requestId) return;
            object rec;
            if (done != null && !done.HasError && done.ResultData != null && done.ResultData.TryGetValue("records", out rec))
                _answer = rec as List<UndergroundComputer.FeaturedLevelData>;
            else if (done != null) LevelLibraryPlugin.LogWarning("LVLNet 2.0 level info failed: " + done.Error);
            _answered = true;
        }

        // Codes to fetch, best first: tournament-legal party maps, other party maps, challenge maps.
        private static List<string> Wanted(bool all)
        {
            List<string> codes = new List<string>();
            AddWanted(codes, LvlNetCatalog.Select(true, true), all);
            AddWanted(codes, LvlNetCatalog.Select(true, false), all);
            AddWanted(codes, LvlNetCatalog.Select(false, null), all);
            return codes;
        }

        private static void AddWanted(List<string> into, List<LvlNetLevel> levels, bool all)
        {
            for (int i = 0; i < levels.Count; i++)
                if (all || !_byCode.ContainsKey(LvlNetCatalog.NormalizeCode(levels[i].Code)))
                    into.Add(GameSparksQuery.SanitizeSnapshotCode(levels[i].Code));
        }

        // ---- disk cache: one level per line, the public fields of FeaturedLevelData ----

        private static void LoadFile()
        {
            try
            {
                if (!File.Exists(_path)) return;
                string[] lines = File.ReadAllLines(_path, Encoding.UTF8);
                if (lines.Length == 0) return;
                string[] head = lines[0].Split('\t');
                if (head.Length < 2 || head[0] != Header) return;
                long ticks;
                long.TryParse(head[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out ticks);
                List<UndergroundComputer.FeaturedLevelData> list = new List<UndergroundComputer.FeaturedLevelData>(lines.Length);
                for (int i = 1; i < lines.Length; i++)
                {
                    UndergroundComputer.FeaturedLevelData d = Parse(lines[i]);
                    if (d != null) list.Add(d);
                }
                _loadedTicks = ticks;
                _loaded = list;
            }
            catch (Exception e) { LevelLibraryPlugin.LogWarning("LVLNet 2.0 level info cache unreadable: " + e.Message); }
            finally { _loadDone = true; }
        }

        private static UndergroundComputer.FeaturedLevelData Parse(string line)
        {
            string[] p = line.Split('\t');
            if (p.Length != 21 || p[0].Length == 0) return null;
            UndergroundComputer.FeaturedLevelData d = (UndergroundComputer.FeaturedLevelData)
                FormatterServices.GetUninitializedObject(typeof(UndergroundComputer.FeaturedLevelData));
            d.code = p[0];
            d.name = p[1];
            d.authorName = p[2];
            d.authorId = p[3];
            d.authorId_old = p[4];
            d.authorPlatformIds = new Dictionary<string, string>();
            string[] ids = p[5].Split(';');
            for (int i = 0; i < ids.Length; i++)
            {
                int eq = ids[i].IndexOf('=');
                if (eq > 0) d.authorPlatformIds[ids[i].Substring(0, eq)] = ids[i].Substring(eq + 1);
            }
            d.playCount = Int(p[6]);
            d.getCount = Int(p[7]);
            d.timestamp = Long(p[8]);
            d.myVote = Int(p[9]);
            d.rating = Int(p[10]);
            d.isPublished = p[11] == "1";
            d.levelType = (FeaturedQuickFilter.LevelTypes)Int(p[12]);
            d.attemptedPlayers = Int(p[13]);
            d.successfulPlayers = Int(p[14]);
            float rate;
            float.TryParse(p[15], NumberStyles.Float, CultureInfo.InvariantCulture, out rate);
            d.completionRate = rate;
            d.attempts = Int(p[16]);
            d.successes = Int(p[17]);
            d.archived = p[18] == "1";
            d.hasMods = p[19] == "1";
            d.approvalStatus = Int(p[20]);
            return d;
        }

        private static int Int(string s)
        {
            int v;
            int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v);
            return v;
        }

        private static long Long(string s)
        {
            long v;
            long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v);
            return v;
        }

        // Records are replaced, never changed, so the snapshot can be written out on a thread.
        private static void SaveFile()
        {
            List<UndergroundComputer.FeaturedLevelData> snapshot = new List<UndergroundComputer.FeaturedLevelData>(_byCode.Values);
            long ticks = _refreshedTicks;
            string path = _path;
            Background.Run("LevelLibraryInfoSave", System.Threading.ThreadPriority.BelowNormal, () =>
            {
                try
                {
                    StringBuilder sb = new StringBuilder(snapshot.Count * 120);
                    sb.Append(Header).Append('\t').Append(ticks.ToString(CultureInfo.InvariantCulture)).Append('\n');
                    for (int i = 0; i < snapshot.Count; i++) Write(sb, snapshot[i]);
                    string tmp = path + ".tmp";
                    File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
                    if (File.Exists(path)) File.Delete(path);
                    File.Move(tmp, path);
                }
                catch (Exception e) { LevelLibraryPlugin.LogWarning("LVLNet 2.0 level info cache not saved: " + e.Message); }
            });
        }

        private static void Write(StringBuilder sb, UndergroundComputer.FeaturedLevelData d)
        {
            if (d == null || string.IsNullOrEmpty(d.code)) return;
            sb.Append(Clean(d.code)).Append('\t').Append(Clean(d.name)).Append('\t').Append(Clean(d.authorName)).Append('\t')
              .Append(Clean(d.authorId)).Append('\t').Append(Clean(d.authorId_old)).Append('\t');
            if (d.authorPlatformIds != null)
            {
                bool first = true;
                foreach (KeyValuePair<string, string> kv in d.authorPlatformIds)
                {
                    if (!first) sb.Append(';');
                    first = false;
                    sb.Append(CleanId(kv.Key)).Append('=').Append(CleanId(kv.Value));
                }
            }
            CultureInfo ci = CultureInfo.InvariantCulture;
            sb.Append('\t').Append(d.playCount.ToString(ci)).Append('\t').Append(d.getCount.ToString(ci))
              .Append('\t').Append(d.timestamp.ToString(ci)).Append('\t').Append(d.myVote.ToString(ci))
              .Append('\t').Append(d.rating.ToString(ci)).Append('\t').Append(d.isPublished ? '1' : '0')
              .Append('\t').Append(((int)d.levelType).ToString(ci)).Append('\t').Append(d.attemptedPlayers.ToString(ci))
              .Append('\t').Append(d.successfulPlayers.ToString(ci)).Append('\t').Append(d.completionRate.ToString("R", ci))
              .Append('\t').Append(d.attempts.ToString(ci)).Append('\t').Append(d.successes.ToString(ci))
              .Append('\t').Append(d.archived ? '1' : '0').Append('\t').Append(d.hasMods ? '1' : '0')
              .Append('\t').Append(d.approvalStatus.ToString(ci)).Append('\n');
        }

        private static string Clean(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
        }

        private static string CleanId(string s) { return Clean(s).Replace(';', ' ').Replace('=', ' '); }
    }
}
