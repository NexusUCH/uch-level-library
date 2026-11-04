using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace UCHLevelLibrary
{
    // Metadata for one local snapshot file, read once on a background thread and cached on disk.
    internal sealed class LevelMeta
    {
        public long Size;
        public long WriteTicks;     // UTC
        public string Scene = "";   // levelSceneName, e.g. "BlankLevel"
        public int Blocks = -1;     // number of <block> elements, -1 = unknown
        public int Mods = -1;       // 1 = any modifier set, 0 = none, -1 = unknown
        public long CreatedTicks;   // UTC file creation time (kept across renames)
        public int Id;              // level number (see LibraryIndex.ComputeIds), 0 = not assigned
    }

    // Indexes the local snapshots folder off the main thread (file stat + LZMA decompress + string scan).
    // The main thread only reads results under a short lock when the user changes a filter.
    internal static class LibraryIndex
    {
        private static readonly object Lock = new object();
        private static readonly char[] TabSep = { '\t' };
        private static readonly Dictionary<string, LevelMeta> Metas = new Dictionary<string, LevelMeta>(StringComparer.Ordinal);
        private static string _cachePath;
        private static bool _cacheLoaded;
        private static Thread _thread;
        private static volatile bool _finished;
        private static volatile bool _dirty;

        internal static bool ScanFinishedFlag { get { return _finished; } }

        internal static void Init(string cachePath)
        {
            _cachePath = cachePath;
        }

        // Called on the main thread with the game's list of filenames (without ".snapshot").
        internal static void Request(List<string> names, string folder)
        {
            if (_thread != null && _thread.IsAlive) return;
            List<string> copy = new List<string>(names);
            _thread = new Thread(() => Scan(copy, folder));
            _thread.IsBackground = true;
            _thread.Priority = ThreadPriority.BelowNormal;
            _thread.Name = "LevelLibraryIndex";
            _thread.Start();
        }

        // Main thread: consume the "scan finished" signal once.
        internal static bool TakeFinished()
        {
            if (!_finished) return false;
            _finished = false;
            return true;
        }

        internal static LevelMeta Get(string name)
        {
            LevelMeta m;
            lock (Lock) { Metas.TryGetValue(name, out m); }
            return m;
        }

        // Fills dst with metas for names (null where unknown); one lock for the whole list.
        internal static void GetMany(List<string> names, LevelMeta[] dst)
        {
            lock (Lock)
            {
                for (int i = 0; i < names.Count; i++)
                {
                    LevelMeta m;
                    Metas.TryGetValue(names[i], out m);
                    dst[i] = m;
                }
            }
        }

        internal static List<string> DistinctScenes()
        {
            HashSet<string> set = new HashSet<string>(StringComparer.Ordinal);
            lock (Lock)
            {
                foreach (KeyValuePair<string, LevelMeta> kv in Metas)
                    if (!string.IsNullOrEmpty(kv.Value.Scene)) set.Add(kv.Value.Scene);
            }
            List<string> list = new List<string>(set);
            list.Sort(StringComparer.OrdinalIgnoreCase);
            return list;
        }

        private static void Scan(List<string> names, string folder)
        {
            try
            {
                if (!_cacheLoaded) { LoadCache(); LoadIds(); _cacheLoaded = true; }
                int changed = 0;
                for (int i = 0; i < names.Count; i++)
                {
                    string name = names[i];
                    string path = Path.Combine(folder, name + ".snapshot");
                    FileInfo fi;
                    try { fi = new FileInfo(path); if (!fi.Exists) continue; }
                    catch { continue; }
                    long size = fi.Length, ticks = fi.LastWriteTimeUtc.Ticks, created = fi.CreationTimeUtc.Ticks;
                    LevelMeta old = Get(name);
                    if (old != null && old.Size == size && old.WriteTicks == ticks && old.Blocks >= 0)
                    {
                        if (old.CreatedTicks != created) { old.CreatedTicks = created; changed++; }
                        continue;
                    }
                    LevelMeta m = new LevelMeta();
                    m.Size = size;
                    m.WriteTicks = ticks;
                    m.CreatedTicks = created;
                    try { ParseSnapshot(File.ReadAllBytes(path), m); }
                    catch { }
                    lock (Lock) { Metas[name] = m; }
                    changed++;
                }
                ComputeIds(names);
                if (changed > 0) { _dirty = true; SaveCache(); }
            }
            catch (Exception e)
            {
                LevelLibraryPlugin.LogWarning("Index scan failed: " + e.Message);
            }
            _finished = true;
        }

        // Level IDs. UCH names a new save "<Stage>.<player>.<N>" with N from the local player's per-stage counter.
        //  1. Default-named levels of the local player (the most common player name) keep their N.
        //  2. A level that already got an ID keeps it (stored by file creation time, which survives renames).
        //  3. Everything else (renamed / downloaded) gets the first free number after the levels of its stage
        //     created before it.
        private static readonly Dictionary<long, int> SavedIds = new Dictionary<long, int>();
        private static bool _idsDirty;

        private static void ComputeIds(List<string> names)
        {
            Dictionary<string, List<string>> byStage = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            Dictionary<string, int> playerCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            lock (Lock)
            {
                for (int i = 0; i < names.Count; i++)
                {
                    LevelMeta m;
                    if (!Metas.TryGetValue(names[i], out m)) continue;
                    string stage = m.Scene ?? "";
                    List<string> list;
                    if (!byStage.TryGetValue(stage, out list)) { list = new List<string>(); byStage[stage] = list; }
                    list.Add(names[i]);
                    string player;
                    if (DefaultNumber(names[i], out player) > 0)
                    {
                        int c;
                        playerCounts.TryGetValue(player, out c);
                        playerCounts[player] = c + 1;
                    }
                }
                string owner = null;
                int best = 0;
                foreach (KeyValuePair<string, int> kv in playerCounts)
                    if (kv.Value > best) { best = kv.Value; owner = kv.Key; }

                foreach (KeyValuePair<string, List<string>> kv in byStage)
                {
                    List<string> list = kv.Value;
                    list.Sort((a, b) =>
                    {
                        int c = Metas[a].CreatedTicks.CompareTo(Metas[b].CreatedTicks);
                        return c != 0 ? c : string.CompareOrdinal(a, b);
                    });
                    int[] ids = new int[list.Count];
                    HashSet<int> used = new HashSet<int>();
                    for (int i = 0; i < list.Count; i++)
                    {
                        string player;
                        int n = DefaultNumber(list[i], out player);
                        if (n > 0 && player == owner && used.Add(n)) ids[i] = n;
                    }
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (ids[i] != 0) continue;
                        long created = Metas[list[i]].CreatedTicks;
                        int saved;
                        if (created != 0 && SavedIds.TryGetValue(created, out saved) && used.Add(saved)) ids[i] = saved;
                    }
                    int lo = 0;
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (ids[i] == 0)
                        {
                            int n = lo + 1;
                            while (used.Contains(n)) n++;
                            used.Add(n);
                            ids[i] = n;
                        }
                        if (ids[i] > lo) lo = ids[i];
                        LevelMeta m = Metas[list[i]];
                        m.Id = ids[i];
                        int prev;
                        if (m.CreatedTicks != 0 && (!SavedIds.TryGetValue(m.CreatedTicks, out prev) || prev != ids[i]))
                        {
                            SavedIds[m.CreatedTicks] = ids[i];
                            _idsDirty = true;
                        }
                    }
                }
            }
            if (_idsDirty) SaveIds();
        }

        // "Blank Level.Nexus.108.c" -> 108 (player "Nexus"); 0 if not a game-default "<Stage>.<player>.<N>" name.
        internal static int DefaultNumber(string file, out string player)
        {
            player = null;
            string name = file;
            if (name.EndsWith(".c", StringComparison.Ordinal) || name.EndsWith(".v", StringComparison.Ordinal))
                name = name.Substring(0, name.Length - 2);
            int dot = name.LastIndexOf('.');
            if (dot <= 0 || dot == name.Length - 1) return 0;
            int dot2 = name.LastIndexOf('.', dot - 1);
            if (dot2 < 0) return 0;
            int v = 0;
            for (int i = dot + 1; i < name.Length; i++)
            {
                char c = name[i];
                if (c < '0' || c > '9') return 0;
                if (v > 100000000) return 0;
                v = v * 10 + (c - '0');
            }
            player = name.Substring(dot2 + 1, dot - dot2 - 1);
            return v;
        }

        private static string IdsPath { get { return _cachePath == null ? null : Path.Combine(Path.GetDirectoryName(_cachePath), "LevelLibrary_ids.tsv"); } }

        private static void LoadIds()
        {
            string p = IdsPath;
            if (p == null || !File.Exists(p)) return;
            try
            {
                string[] lines = File.ReadAllLines(p, Encoding.UTF8);
                for (int i = 0; i < lines.Length; i++)
                {
                    string[] f = lines[i].Split(TabSep);
                    long t; int id;
                    if (f.Length >= 2 && long.TryParse(f[0], out t) && int.TryParse(f[1], out id)) SavedIds[t] = id;
                }
            }
            catch (Exception e) { LevelLibraryPlugin.LogWarning("Level IDs unreadable: " + e.Message); }
        }

        private static void SaveIds()
        {
            string p = IdsPath;
            if (p == null) return;
            try
            {
                StringBuilder sb = new StringBuilder();
                lock (Lock)
                {
                    foreach (KeyValuePair<long, int> kv in SavedIds) sb.Append(kv.Key).Append('\t').Append(kv.Value).Append('\n');
                }
                Directory.CreateDirectory(Path.GetDirectoryName(p));
                File.WriteAllText(p + ".tmp", sb.ToString(), Encoding.UTF8);
                if (File.Exists(p)) File.Delete(p);
                File.Move(p + ".tmp", p);
                _idsDirty = false;
            }
            catch (Exception e) { LevelLibraryPlugin.LogWarning("Level IDs not saved: " + e.Message); }
        }

        private static void ParseSnapshot(byte[] raw, LevelMeta m)
        {
            byte[] xmlBytes = SevenZip.Compression.LZMA.SevenZipHelper.Decompress(raw);
            string x = Encoding.UTF8.GetString(xmlBytes);
            m.Scene = Attr(x, 0, "levelSceneName");
            int blocks = 0, p = 0;
            while ((p = x.IndexOf("<block ", p, StringComparison.Ordinal)) >= 0) { blocks++; p += 7; }
            m.Blocks = blocks;
            m.Mods = 0;
            int ms = x.IndexOf("<mods ", StringComparison.Ordinal);
            if (ms >= 0)
            {
                int me = x.IndexOf("/>", ms, StringComparison.Ordinal);
                if (me < 0) me = x.IndexOf('>', ms);
                if (me > ms && HasActiveModifier(x, ms + 6, me)) m.Mods = 1;
            }
        }

        // Any attribute in <mods ...> whose value is not "0"/"False" means a modifier is on.
        private static bool HasActiveModifier(string x, int start, int end)
        {
            int p = start;
            while (p < end)
            {
                int q1 = x.IndexOf('"', p);
                if (q1 < 0 || q1 >= end) break;
                int q2 = x.IndexOf('"', q1 + 1);
                if (q2 < 0 || q2 > end) break;
                string v = x.Substring(q1 + 1, q2 - q1 - 1);
                if (v != "0" && v != "False" && v != "false" && v.Length > 0) return true;
                p = q2 + 1;
            }
            return false;
        }

        private static string Attr(string x, int from, string attr)
        {
            string key = attr + "=\"";
            int a = x.IndexOf(key, from, StringComparison.Ordinal);
            if (a < 0) return "";
            a += key.Length;
            int b = x.IndexOf('"', a);
            return b > a ? x.Substring(a, b - a) : "";
        }

        private static void LoadCache()
        {
            if (string.IsNullOrEmpty(_cachePath) || !File.Exists(_cachePath)) return;
            try
            {
                string[] lines = File.ReadAllLines(_cachePath, Encoding.UTF8);
                lock (Lock)
                {
                    for (int i = 0; i < lines.Length; i++)
                    {
                        string[] f = lines[i].Split(TabSep);
                        if (f.Length < 6) continue;
                        LevelMeta m = new LevelMeta();
                        if (!long.TryParse(f[1], out m.Size) || !long.TryParse(f[2], out m.WriteTicks)) continue;
                        m.Scene = f[3];
                        int.TryParse(f[4], out m.Blocks);
                        int.TryParse(f[5], out m.Mods);
                        if (f.Length > 6) long.TryParse(f[6], out m.CreatedTicks);
                        Metas[f[0]] = m;
                    }
                }
            }
            catch (Exception e) { LevelLibraryPlugin.LogWarning("Index cache unreadable: " + e.Message); }
        }

        private static void SaveCache()
        {
            if (string.IsNullOrEmpty(_cachePath) || !_dirty) return;
            try
            {
                StringBuilder sb = new StringBuilder();
                lock (Lock)
                {
                    foreach (KeyValuePair<string, LevelMeta> kv in Metas)
                    {
                        LevelMeta m = kv.Value;
                        sb.Append(kv.Key).Append('\t').Append(m.Size).Append('\t').Append(m.WriteTicks).Append('\t')
                          .Append(m.Scene).Append('\t').Append(m.Blocks).Append('\t').Append(m.Mods).Append('\t')
                          .Append(m.CreatedTicks).Append('\n');
                    }
                }
                Directory.CreateDirectory(Path.GetDirectoryName(_cachePath));
                string tmp = _cachePath + ".tmp";
                File.WriteAllText(tmp, sb.ToString(), Encoding.UTF8);
                if (File.Exists(_cachePath)) File.Delete(_cachePath);
                File.Move(tmp, _cachePath);
                _dirty = false;
            }
            catch (Exception e) { LevelLibraryPlugin.LogWarning("Index cache not saved: " + e.Message); }
        }
    }
}
