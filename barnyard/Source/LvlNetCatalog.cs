using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using CompUCH.Framework;

namespace UCHLevelLibrary
{
    // One level of the LVLNet 2.0 catalog (lvlnet.compuch.com).
    internal sealed class LvlNetLevel
    {
        public string Code = "";      // share code as the site lists it, e.g. "ZN3K-5RUF"
        public string Name = "";
        public bool Party;            // mode "party" (Versus); false = "challenge"
        public bool Legal;            // tournament_legal
        public bool UnderReview;
        public string Creators = "";  // usernames, comma separated
        public int Order;             // position in the site's list (newest first); party before challenge
    }

    // One-shot process-wide catalog load (party + challenge), reusing a cache younger than 30 minutes and cached in
    // BepInEx\cache, so the tournament-legal list is there offline and right after startup.
    // The list comes from Barnyard's own LVLNet client (LevelNet.List), which honours this mod's Internet switch.
    internal static class LvlNetCatalog
    {
        private static readonly string[] Modes = { "party", "challenge" };
        private static readonly Wait InternetWait = new Wait(5f);
        private static readonly TimeSpan MinSyncInterval = TimeSpan.FromMinutes(30);
        private static readonly object Lock = new object();
        private static Dictionary<string, LvlNetLevel> _byCode = new Dictionary<string, LvlNetLevel>(StringComparer.Ordinal);
        private static string _cachePath;
        private static long _syncedTicks;     // UTC ticks of the data in _byCode / the cache file
        private static bool _started, _cacheRequested;
        private static volatile bool _cacheLoaded;
        internal static volatile bool Completed;

        internal static volatile string Status = "not loaded";

        // Bumped whenever the catalog contents change (cache loaded, sync finished).
        private static int _version;
        internal static int Version { get { return Thread.VolatileRead(ref _version); } }

        internal static int Count { get { lock (Lock) { return _byCode.Count; } } }

        // "zn3k-5ruf" / "ZN3K5RUF" -> "ZN3K5RUF"
        internal static string NormalizeCode(string code)
        {
            if (string.IsNullOrEmpty(code)) return "";
            StringBuilder sb = new StringBuilder(code.Length);
            for (int i = 0; i < code.Length; i++)
            {
                char c = code[i];
                if (char.IsLetterOrDigit(c)) sb.Append(char.ToUpperInvariant(c));
            }
            return sb.ToString();
        }

        internal static LvlNetLevel Get(string code)
        {
            LvlNetLevel l;
            lock (Lock) { _byCode.TryGetValue(NormalizeCode(code), out l); }
            return l;
        }

        internal static bool IsLegal(string code)
        {
            LvlNetLevel l = Get(code);
            return l != null && l.Legal;
        }

        // All levels matching mode / legality (null = don't care), in the site's order.
        internal static List<LvlNetLevel> Select(bool? party, bool? legal)
        {
            List<LvlNetLevel> list = new List<LvlNetLevel>();
            lock (Lock)
            {
                foreach (KeyValuePair<string, LvlNetLevel> kv in _byCode)
                {
                    LvlNetLevel l = kv.Value;
                    if (party.HasValue && l.Party != party.Value) continue;
                    if (legal.HasValue && l.Legal != legal.Value) continue;
                    list.Add(l);
                }
            }
            list.Sort((a, b) => a.Order.CompareTo(b.Order));
            return list;
        }

        // Loads the cache, then refreshes from the site if the cache is older than MinSyncInterval. Safe to call often.
        // owner: the feature that needs the list; the load stops with it and starts over with the next caller.
        internal static void Start(Feature owner, string cacheDir)
        {
            if (_started || owner == null) return;
            _started = true;
            if (!Completed) Status = "Loading LVLNet catalog...";
            LevelLibraryPlugin.LogInfo("Catalog sync started (one-shot).");
            _cachePath = Path.Combine(cacheDir, "LevelLibrary_lvlnet.tsv");
            Routine.Start(owner, SyncRoutine(owner));
        }

        private static IEnumerator SyncRoutine(Feature owner)
        {
            HttpCall call = null;
            bool ended = false;
            try
            {
                if (!_cacheRequested)
                {
                    _cacheRequested = true;
                    Background.Run("LevelLibraryLvlNetCache", ThreadPriority.Normal, LoadCache);
                }
                while (!_cacheLoaded) yield return null;
                if (_syncedTicks > 0 && DateTime.UtcNow.Ticks - _syncedTicks < MinSyncInterval.Ticks)
                {
                    Status = Count + " LVLNet 2.0 levels (cached " + Age(_syncedTicks) + " ago)";
                    Completed = ended = true;
                    LevelLibraryPlugin.LogInfo(Status);
                    yield break;
                }
                if (!Http.Allowed(owner.Mod))
                {
                    Status = "this mod's internet is switched off" + (Count > 0 ? "; using " + Count + " cached levels" : "");
                    Completed = true;
                    LevelLibraryPlugin.LogInfo("LVLNet 2.0: " + Status);
                    while (!Http.Allowed(owner.Mod)) yield return InternetWait;
                }

                Dictionary<string, LvlNetLevel> map = new Dictionary<string, LvlNetLevel>(StringComparer.Ordinal);
                for (int i = 0; i < Modes.Length; i++)
                {
                    IReadOnlyList<LevelNetInfo> levels = null;
                    string error = null;
                    bool answered = false;
                    call = LevelNet.List(owner, new LevelQuery { Mode = Modes[i] }, (list, why) => { levels = list; error = why; answered = true; });
                    while (!answered && !call.Done) yield return null;
                    call = null;
                    if (levels == null)
                    {
                        Status = "LVLNet 2.0 sync failed (" + Modes[i] + "): " + (error ?? "cancelled") + (Count > 0 ? "; using " + Count + " cached levels" : "");
                        Completed = ended = true;
                        LevelLibraryPlugin.LogWarning(Status);
                        yield break;
                    }
                    AddLevels(map, levels, i == 0);
                }
                Store(map);
                Completed = ended = true;
            }
            finally
            {
                if (call != null) call.Cancel();
                if (!ended) _started = false;
            }
        }

        private static void Store(Dictionary<string, LvlNetLevel> map)
        {
            long now = DateTime.UtcNow.Ticks;
            lock (Lock) { _byCode = map; _syncedTicks = now; }
            Interlocked.Increment(ref _version);
            int legal = 0;
            foreach (KeyValuePair<string, LvlNetLevel> kv in map) if (kv.Value.Legal) legal++;
            Status = map.Count + " LVLNet 2.0 levels synced (" + legal + " tournament legal)";
            Background.Run("LevelLibraryLvlNetSave", ThreadPriority.BelowNormal, SaveCache);
        }

        private static void AddLevels(Dictionary<string, LvlNetLevel> map, IReadOnlyList<LevelNetInfo> levels, bool party)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < levels.Count; i++)
            {
                LevelNetInfo o = levels[i];
                string key = NormalizeCode(o.Code);
                if (key.Length == 0) continue;
                LvlNetLevel l = new LvlNetLevel();
                l.Code = o.Code.Trim();
                l.Name = Clean(o.Name ?? "");
                l.Party = party;
                l.Legal = o.TournamentLegal;
                l.UnderReview = o.UnderReview;
                l.Order = map.Count;
                sb.Length = 0;
                for (int k = 0; o.Creators != null && k < o.Creators.Count; k++)
                {
                    string u = Clean(o.Creators[k] ?? "");
                    if (u.Length == 0) continue;
                    if (sb.Length > 0) sb.Append(", ");
                    sb.Append(u);
                }
                l.Creators = sb.ToString();
                map[key] = l;
            }
        }
        // No tabs / line breaks in cached text fields.
        private static string Clean(string s)
        {
            return s.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim();
        }

        private static string Age(long ticks)
        {
            TimeSpan age = new TimeSpan(Math.Max(0L, DateTime.UtcNow.Ticks - ticks));
            return age.TotalMinutes < 1 ? "<1 min" : age.TotalHours < 1 ? (int)age.TotalMinutes + " min" : (int)age.TotalHours + " h";
        }

        // Cache file: "#synced\t<utc ticks>" then one level per line: code, name, party, legal, underReview, creators.
        private static void LoadCache()
        {
            try
            {
                if (_cachePath == null || !File.Exists(_cachePath)) return;
                string[] lines = File.ReadAllLines(_cachePath, Encoding.UTF8);
                Dictionary<string, LvlNetLevel> map = new Dictionary<string, LvlNetLevel>(StringComparer.Ordinal);
                long synced = 0;
                for (int i = 0; i < lines.Length; i++)
                {
                    string[] f = lines[i].Split('\t');
                    if (f.Length >= 2 && f[0] == "#synced") { long.TryParse(f[1], out synced); continue; }
                    if (f.Length < 6) continue;
                    string key = NormalizeCode(f[0]);
                    if (key.Length == 0) continue;
                    LvlNetLevel l = new LvlNetLevel();
                    l.Code = f[0];
                    l.Name = f[1];
                    l.Party = f[2] == "1";
                    l.Legal = f[3] == "1";
                    l.UnderReview = f[4] == "1";
                    l.Creators = f[5];
                    l.Order = map.Count;
                    map[key] = l;
                }
                lock (Lock)
                {
                    if (_byCode.Count == 0) { _byCode = map; _syncedTicks = synced; }
                }
                Interlocked.Increment(ref _version);
                Status = map.Count + " LVLNet 2.0 levels (cached)";
            }
            catch (Exception e) { LevelLibraryPlugin.LogWarning("LVLNet 2.0 cache unreadable: " + e.Message); }
            finally { _cacheLoaded = true; }
        }

        private static void SaveCache()
        {
            if (_cachePath == null) return;
            try
            {
                List<LvlNetLevel> all = Select(null, null);
                StringBuilder sb = new StringBuilder();
                sb.Append("#synced\t").Append(_syncedTicks).Append('\n');
                for (int i = 0; i < all.Count; i++)
                {
                    LvlNetLevel l = all[i];
                    sb.Append(l.Code).Append('\t').Append(l.Name).Append('\t').Append(l.Party ? '1' : '0').Append('\t')
                      .Append(l.Legal ? '1' : '0').Append('\t').Append(l.UnderReview ? '1' : '0').Append('\t').Append(l.Creators).Append('\n');
                }
                Directory.CreateDirectory(Path.GetDirectoryName(_cachePath));
                string tmp = _cachePath + ".tmp";
                File.WriteAllText(tmp, sb.ToString(), Encoding.UTF8);
                if (File.Exists(_cachePath)) File.Delete(_cachePath);
                File.Move(tmp, _cachePath);
            }
            catch (Exception e) { LevelLibraryPlugin.LogWarning("LVLNet 2.0 cache not saved: " + e.Message); }
        }
    }
}
