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
        public int Blocks = -1;     // number of <block> elements, -1 = unknown, -2 = file could not be parsed
        public int Mods = -1;       // 1 = any modifier set, 0 = none, -1 = unknown
        public long CreatedTicks;   // UTC file creation time (kept across renames)
        public int Id;              // level number (see LibraryIndex.ComputeIds), 0 = not assigned
    }

    // Indexes the local snapshots folder off the main thread (file stat + LZMA decompress + byte scan).
    // The main thread only reads results under a short lock when the user changes a filter.
    internal static class LibraryIndex
    {
        internal const int ParseFailed = -2;

        private static readonly object Lock = new object();
        private static readonly object RequestLock = new object();
        private static readonly char[] TabSep = { '\t' };
        private static readonly Dictionary<string, LevelMeta> Metas = new Dictionary<string, LevelMeta>(StringComparer.Ordinal);
        private static string _cachePath;
        private static bool _cacheLoaded;
        private static bool _running;
        private static List<string> _pendingNames;
        private static string _pendingFolder;
        private static volatile bool _finished;
        private static volatile bool _dirty;

        // Set while "Local level search" is off: a running scan ends at the next file, nothing new starts.
        internal static volatile bool Stopped = true;

        internal static void Init(string cachePath)
        {
            _cachePath = cachePath;
        }

        // Called on the main thread with the game's list of filenames (without ".snapshot").
        // A request during a running scan is remembered (latest list wins) and runs once the current scan ends,
        // so levels saved meanwhile still get indexed.
        internal static void Request(List<string> names, string folder)
        {
            List<string> copy = new List<string>(names);
            lock (RequestLock)
            {
                if (_running) { _pendingNames = copy; _pendingFolder = folder; return; }
                _running = true;
            }
            try { Background.Run("LevelLibraryIndex", ThreadPriority.BelowNormal, () => Worker(copy, folder)); }
            catch { lock (RequestLock) { _running = false; } throw; }
        }

        private static void Worker(List<string> names, string folder)
        {
            while (true)
            {
                // Signal the main thread only when something it shows changed (metas, IDs, first cache load).
                try { if (Scan(names, folder)) _finished = true; }
                catch { _finished = true; }
                lock (RequestLock)
                {
                    if (Stopped) { _pendingNames = null; _pendingFolder = null; }
                    if (_pendingNames == null) { _running = false; return; }
                    names = _pendingNames;
                    folder = _pendingFolder;
                    _pendingNames = null;
                    _pendingFolder = null;
                }
            }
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

        // One pass over names. Returns true when anything the main thread shows may have changed.
        private static bool Scan(List<string> names, string folder)
        {
            bool visibleChange = false;
            try
            {
                if (!_cacheLoaded) { LoadCache(); LoadIds(); _cacheLoaded = true; visibleChange = true; }
                int changed = 0, seen = 0;
                SnapshotReader reader = new SnapshotReader();
                for (int i = 0; i < names.Count; i++)
                {
                    // Switched off: keep what was read so far; no pruning and no IDs from a partial pass.
                    if (Stopped)
                    {
                        if (changed > 0) { _dirty = true; SaveCache(); }
                        return visibleChange || changed > 0;
                    }
                    string name = names[i];
                    string path = Path.Combine(folder, name + ".snapshot");
                    FileInfo fi;
                    try { fi = new FileInfo(path); if (!fi.Exists) continue; }
                    catch { continue; }
                    seen++;
                    long size = fi.Length, ticks = fi.LastWriteTimeUtc.Ticks, created = fi.CreationTimeUtc.Ticks;
                    LevelMeta old = Get(name);
                    // Cached: parsed before, or known to be unparsable, and the file is unchanged.
                    if (old != null && old.Size == size && old.WriteTicks == ticks && (old.Blocks >= 0 || old.Blocks == ParseFailed))
                    {
                        if (old.CreatedTicks != created) { old.CreatedTicks = created; changed++; }
                        continue;
                    }
                    LevelMeta m = new LevelMeta();
                    m.Size = size;
                    m.WriteTicks = ticks;
                    m.CreatedTicks = created;
                    // A read error (file busy while the game writes it) stays "unknown" and is retried next time;
                    // a file that reads but does not decode/parse is marked so it is not decompressed again.
                    if (reader.Read(path)) reader.Parse(m);
                    lock (Lock) { Metas[name] = m; }
                    changed++;
                }
                // Prune only when the folder is clearly readable (never wipe the cache because it was briefly unreachable).
                int pruned = 0;
                if ((seen > 0 || names.Count == 0) && Directory.Exists(folder)) pruned = PruneMissing(names, folder);
                bool idsChanged = ComputeIds(names);
                if (changed > 0 || pruned > 0) { _dirty = true; SaveCache(); }
                if (changed > 0 || pruned > 0 || idsChanged) visibleChange = true;
            }
            catch (Exception e)
            {
                LevelLibraryPlugin.LogWarning("Index scan failed: " + e.Message);
                visibleChange = true;
            }
            return visibleChange;
        }

        // Drops cache entries whose snapshot file no longer exists. The game's list can be type-filtered
        // (.c / .v only), so a name missing from the list is checked on disk, never dropped just for that.
        private static int PruneMissing(List<string> names, string folder)
        {
            HashSet<string> listed = new HashSet<string>(names, StringComparer.Ordinal);
            List<string> candidates = new List<string>();
            lock (Lock)
            {
                foreach (KeyValuePair<string, LevelMeta> kv in Metas)
                    if (!listed.Contains(kv.Key)) candidates.Add(kv.Key);
            }
            List<string> gone = new List<string>();
            for (int i = 0; i < candidates.Count; i++)
            {
                bool exists;
                try { exists = File.Exists(Path.Combine(folder, candidates[i] + ".snapshot")); }
                catch { exists = true; }
                if (!exists) gone.Add(candidates[i]);
            }
            if (gone.Count == 0) return 0;
            lock (Lock)
            {
                for (int i = 0; i < gone.Count; i++) Metas.Remove(gone[i]);
            }
            return gone.Count;
        }

        // Level IDs. UCH names a new save "<Stage>.<player>.<N>" with N from the local player's per-stage counter.
        //  1. Default-named levels of the local player (the most common player name) keep their N.
        //  2. A level that already got an ID keeps it (stored by file creation time, which survives renames).
        //  3. Everything else (renamed / downloaded) gets the first free number after the levels of its stage
        //     created before it.
        // The data is copied under a short lock, computed without it (the main thread's Filter needs the lock),
        // and the IDs are written back under a short lock. Same result as computing under the lock.
        private static readonly Dictionary<long, int> SavedIds = new Dictionary<long, int>();
        private static bool _idsDirty;

        // Returns true if any level's ID changed.
        private static bool ComputeIds(List<string> names)
        {
            // Snapshot: per listed name (duplicates kept, list order) its meta, stage and creation time.
            int n = names.Count;
            string[] snapNames = new string[n];
            LevelMeta[] snapMetas = new LevelMeta[n];
            string[] snapStages = new string[n];
            long[] snapCreated = new long[n];
            int count = 0;
            lock (Lock)
            {
                for (int i = 0; i < n; i++)
                {
                    LevelMeta m;
                    if (!Metas.TryGetValue(names[i], out m)) continue;
                    snapNames[count] = names[i];
                    snapMetas[count] = m;
                    snapStages[count] = m.Scene ?? "";
                    snapCreated[count] = m.CreatedTicks;
                    count++;
                }
            }

            Dictionary<string, List<int>> byStage = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            Dictionary<string, int> playerCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            int[] defNumber = new int[count];
            string[] defPlayer = new string[count];
            for (int i = 0; i < count; i++)
            {
                List<int> list;
                if (!byStage.TryGetValue(snapStages[i], out list)) { list = new List<int>(); byStage[snapStages[i]] = list; }
                list.Add(i);
                string player;
                defNumber[i] = DefaultNumber(snapNames[i], out player);
                defPlayer[i] = player;
                if (defNumber[i] > 0)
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

            // IDs in the order they are assigned (a name listed twice is assigned twice; the last one wins, as before).
            int[] orderK = new int[count];
            int[] orderId = new int[count];
            int assigned = 0;
            // SavedIds keys touched in this pass with their value before it (missing = not present before).
            Dictionary<long, int> before = new Dictionary<long, int>();
            HashSet<long> wasMissing = new HashSet<long>();
            // Iterate stages in the dictionary's enumeration order, same as the previous implementation.
            foreach (KeyValuePair<string, List<int>> kv in byStage)
            {
                List<int> list = kv.Value;
                list.Sort((a, b) =>
                {
                    int c = snapCreated[a].CompareTo(snapCreated[b]);
                    return c != 0 ? c : string.CompareOrdinal(snapNames[a], snapNames[b]);
                });
                int[] ids = new int[list.Count];
                HashSet<int> used = new HashSet<int>();
                for (int i = 0; i < list.Count; i++)
                {
                    int k = list[i];
                    int num = defNumber[k];
                    if (num > 0 && defPlayer[k] == owner && used.Add(num)) ids[i] = num;
                }
                for (int i = 0; i < list.Count; i++)
                {
                    if (ids[i] != 0) continue;
                    long created = snapCreated[list[i]];
                    int saved;
                    if (created != 0 && SavedIds.TryGetValue(created, out saved) && used.Add(saved)) ids[i] = saved;
                }
                int lo = 0;
                for (int i = 0; i < list.Count; i++)
                {
                    if (ids[i] == 0)
                    {
                        int num = lo + 1;
                        while (used.Contains(num)) num++;
                        used.Add(num);
                        ids[i] = num;
                    }
                    if (ids[i] > lo) lo = ids[i];
                    int k = list[i];
                    orderK[assigned] = k;
                    orderId[assigned] = ids[i];
                    assigned++;
                    long created = snapCreated[k];
                    int prev;
                    bool had = SavedIds.TryGetValue(created, out prev);
                    if (created != 0 && (!had || prev != ids[i]))
                    {
                        if (!before.ContainsKey(created) && !wasMissing.Contains(created))
                        {
                            if (had) before[created] = prev; else wasMissing.Add(created);
                        }
                        SavedIds[created] = ids[i];
                    }
                }
            }

            bool idChanged = false;
            lock (Lock)
            {
                for (int i = 0; i < assigned; i++)
                {
                    LevelMeta m = snapMetas[orderK[i]];
                    if (m.Id != orderId[i]) { m.Id = orderId[i]; idChanged = true; }
                }
            }

            // Only rewrite the IDs file when the stored map really differs after this pass (two levels with the
            // same creation time would otherwise flip the value back and forth and rewrite the file every scan).
            if (wasMissing.Count > 0) _idsDirty = true;
            if (!_idsDirty)
                foreach (KeyValuePair<long, int> kv in before)
                    if (SavedIds[kv.Key] != kv.Value) { _idsDirty = true; break; }
            if (_idsDirty) SaveIds();
            return idChanged;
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

        // Scan thread only (SavedIds is never touched by the main thread).
        private static void SaveIds()
        {
            string p = IdsPath;
            if (p == null) return;
            try
            {
                StringBuilder sb = new StringBuilder();
                foreach (KeyValuePair<long, int> kv in SavedIds) sb.Append(kv.Key).Append('\t').Append(kv.Value).Append('\n');
                Directory.CreateDirectory(Path.GetDirectoryName(p));
                File.WriteAllText(p + ".tmp", sb.ToString(), Encoding.UTF8);
                if (File.Exists(p)) File.Delete(p);
                File.Move(p + ".tmp", p);
                _idsDirty = false;
            }
            catch (Exception e) { LevelLibraryPlugin.LogWarning("Level IDs not saved: " + e.Message); }
        }

        // Reads and decodes snapshots with buffers that live for one scan: one LZMA decoder (its 8 MB window is
        // allocated once instead of once per file), one input buffer and one output stream. The XML is scanned
        // as bytes; only the stage name is turned into a string.
        private sealed class SnapshotReader
        {
            private SevenZip.Compression.LZMA.Decoder _decoder;
            private byte[] _in = new byte[64 * 1024];
            private int _inLength;
            private MemoryStream _out = new MemoryStream(256 * 1024);
            private readonly byte[] _props = new byte[5];
            private const long MaxXmlBytes = 256L * 1024 * 1024;

            // False if the file could not be read (left "unknown", retried on the next scan).
            internal bool Read(string path)
            {
                try
                {
                    // FileShare.Read like File.ReadAllBytes: a file the game is still writing fails here and is retried.
                    using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096))
                    {
                        long len = fs.Length;
                        if (len > int.MaxValue) return false;
                        if (_in.Length < len) _in = new byte[(int)len];
                        int total = 0;
                        while (total < len)
                        {
                            int r = fs.Read(_in, total, (int)len - total);
                            if (r <= 0) break;
                            total += r;
                        }
                        _inLength = total;
                    }
                    return true;
                }
                catch { return false; }
            }

            // Decodes the last read file and fills m; on any decode/parse error m is marked ParseFailed.
            internal void Parse(LevelMeta m)
            {
                try
                {
                    Decompress();
                    ParseXml(_out.GetBuffer(), (int)_out.Length, m);
                }
                catch
                {
                    // The decoder may hold a half-flushed window after an error: start the next file with a fresh one.
                    _decoder = null;
                    m.Scene = "";
                    m.Blocks = ParseFailed;
                    m.Mods = -1;
                }
                // Do not keep an unusually large output buffer alive for the rest of the scan.
                if (_out.Capacity > 16 * 1024 * 1024) _out = new MemoryStream(256 * 1024);
                else _out.SetLength(0);
            }

            // Same steps as SevenZip.Compression.LZMA.SevenZipHelper.Decompress, with reused decoder and streams.
            private void Decompress()
            {
                MemoryStream input = new MemoryStream(_in, 0, _inLength, false);
                if (input.Read(_props, 0, 5) != 5) throw new Exception("input .lzma is too short");
                long outSize = 0L;
                for (int i = 0; i < 8; i++)
                {
                    int b = input.ReadByte();
                    if (b < 0) throw new Exception("Can't Read 1");
                    outSize |= (long)((ulong)(byte)b << 8 * i);
                }
                // A damaged header can claim an absurd size; real snapshots are far below this.
                if (outSize < 0 || outSize > MaxXmlBytes) throw new Exception("implausible snapshot size");
                if (_decoder == null) _decoder = new SevenZip.Compression.LZMA.Decoder();
                _decoder.SetDecoderProperties(_props);
                _out.SetLength(0);
                long inSize = input.Length - input.Position;
                _decoder.Code(input, _out, inSize, outSize, null);
            }
        }

        private static readonly byte[] SceneKey = Encoding.ASCII.GetBytes("levelSceneName=\"");
        private static readonly byte[] BlockKey = Encoding.ASCII.GetBytes("<block ");
        private static readonly byte[] ModsKey = Encoding.ASCII.GetBytes("<mods ");
        private static readonly byte[] CloseKey = Encoding.ASCII.GetBytes("/>");

        // Byte-level equivalent of the former string scan over Encoding.UTF8.GetString(xml): all markers are ASCII,
        // and ASCII bytes never occur inside UTF-8 multi-byte sequences, so positions and matches are the same.
        internal static void ParseXml(byte[] x, int len, LevelMeta m)
        {
            m.Scene = "";
            int a = IndexOf(x, len, SceneKey, 0);
            if (a >= 0)
            {
                a += SceneKey.Length;
                int b = IndexOfByte(x, len, (byte)'"', a);
                if (b > a) m.Scene = Encoding.UTF8.GetString(x, a, b - a);
            }
            int blocks = 0, p = 0;
            while ((p = IndexOf(x, len, BlockKey, p)) >= 0) { blocks++; p += BlockKey.Length; }
            m.Blocks = blocks;
            m.Mods = 0;
            int ms = IndexOf(x, len, ModsKey, 0);
            if (ms >= 0)
            {
                int me = IndexOf(x, len, CloseKey, ms);
                if (me < 0) me = IndexOfByte(x, len, (byte)'>', ms);
                if (me > ms && HasActiveModifier(x, len, ms + 6, me)) m.Mods = 1;
            }
        }

        // Any attribute in <mods ...> whose value is not "0"/"False"/"false"/empty means a modifier is on.
        private static bool HasActiveModifier(byte[] x, int len, int start, int end)
        {
            int p = start;
            while (p < end)
            {
                int q1 = IndexOfByte(x, len, (byte)'"', p);
                if (q1 < 0 || q1 >= end) break;
                int q2 = IndexOfByte(x, len, (byte)'"', q1 + 1);
                if (q2 < 0 || q2 > end) break;
                int vs = q1 + 1, vl = q2 - q1 - 1;
                if (vl > 0 && !Equals(x, vs, vl, "0") && !Equals(x, vs, vl, "False") && !Equals(x, vs, vl, "false")) return true;
                p = q2 + 1;
            }
            return false;
        }

        private static bool Equals(byte[] x, int start, int length, string ascii)
        {
            if (length != ascii.Length) return false;
            for (int i = 0; i < length; i++) if (x[start + i] != (byte)ascii[i]) return false;
            return true;
        }

        private static int IndexOfByte(byte[] x, int len, byte v, int from)
        {
            if (from < 0) from = 0;
            if (from >= len) return -1;
            int i = Array.IndexOf(x, v, from, len - from);
            return i;
        }

        private static int IndexOf(byte[] x, int len, byte[] key, int from)
        {
            int last = len - key.Length;
            byte first = key[0];
            for (int i = from < 0 ? 0 : from; i <= last; i++)
            {
                if (x[i] != first) continue;
                int j = 1;
                while (j < key.Length && x[i + j] == key[j]) j++;
                if (j == key.Length) return i;
            }
            return -1;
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
