using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using UnityEngine;
using UnityEngine.Networking;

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

    // One-shot process-wide catalog load (party + challenge), reusing a cache younger than 30 minutes; parses off the main thread
    // and caches it in BepInEx\cache, so the tournament-legal list is there offline and right after startup.
    // Main-thread cost: one coroutine waiting on two web requests; no per-frame work.
    internal static class LvlNetCatalog
    {
        private const string BaseUrl = "https://lvlnet.compuch.com/api/levels?mode=";
        private static readonly TimeSpan MinSyncInterval = TimeSpan.FromMinutes(30);
        private static readonly object Lock = new object();
        private static Dictionary<string, LvlNetLevel> _byCode = new Dictionary<string, LvlNetLevel>(StringComparer.Ordinal);
        private static string _cachePath;
        private static long _syncedTicks;     // UTC ticks of the data in _byCode / the cache file
        private static bool _started;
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

        // Loads the cache, then refreshes from the site if the cache is older than MinSyncInterval. Safe to call twice.
        internal static void Start(MonoBehaviour host, string cacheDir)
        {
            if (_started || host == null) return;
            _started = true;
            Status = "Loading LVLNet catalog...";
            LevelLibraryPlugin.LogInfo("Catalog sync started (one-shot).");
            _cachePath = Path.Combine(cacheDir, "LevelLibrary_lvlnet.tsv");
            Thread t = new Thread(LoadCache);
            t.IsBackground = true;
            t.Name = "LevelLibraryLvlNetCache";
            t.Start();
            host.StartCoroutine(SyncRoutine(t));
        }

        private static IEnumerator SyncRoutine(Thread cacheLoad)
        {
            while (cacheLoad.IsAlive) yield return null;
            if (_syncedTicks > 0 && DateTime.UtcNow.Ticks - _syncedTicks < MinSyncInterval.Ticks)
            {
                Status = Count + " LVLNet 2.0 levels (cached " + Age(_syncedTicks) + " ago)";
                Completed = true;
                LevelLibraryPlugin.LogInfo(Status);
                yield break;
            }

            string[] modes = { "party", "challenge" };
            string[] bodies = new string[modes.Length];
            for (int i = 0; i < modes.Length; i++)
            {
                UnityWebRequest req = UnityWebRequest.Get(BaseUrl + modes[i]);
                req.timeout = 30;
                yield return req.SendWebRequest();
                if (req.result == UnityWebRequest.Result.Success) bodies[i] = req.downloadHandler.text;
                else Status = "LVLNet 2.0 sync failed (" + modes[i] + "): " + req.error + (Count > 0 ? "; using " + Count + " cached levels" : "");
                req.Dispose();
                if (bodies[i] == null) { Completed = true; LevelLibraryPlugin.LogWarning(Status); yield break; }
            }

            string party = bodies[0], challenge = bodies[1];
            Thread parse = new Thread(() => ParseAndStore(party, challenge));
            parse.IsBackground = true;
            parse.Name = "LevelLibraryLvlNetParse";
            parse.Start();
        }

        private static void ParseAndStore(string partyJson, string challengeJson)
        {
            try
            {
                Dictionary<string, LvlNetLevel> map = new Dictionary<string, LvlNetLevel>(StringComparer.Ordinal);
                AddLevels(map, partyJson, true);
                AddLevels(map, challengeJson, false);
                long now = DateTime.UtcNow.Ticks;
                lock (Lock) { _byCode = map; _syncedTicks = now; }
                Interlocked.Increment(ref _version);
                SaveCache();
                int legal = 0;
                foreach (KeyValuePair<string, LvlNetLevel> kv in map) if (kv.Value.Legal) legal++;
                Status = map.Count + " LVLNet 2.0 levels synced (" + legal + " tournament legal)";
            }
            catch (Exception e)
            {
                Status = "LVLNet 2.0 data unreadable: " + e.Message;
                LevelLibraryPlugin.LogWarning(Status);
            }
            finally { Completed = true; }
        }

        private static void AddLevels(Dictionary<string, LvlNetLevel> map, string json, bool party)
        {
            List<object> arr = JsonLite.Parse(json) as List<object>;
            if (arr == null) throw new FormatException("expected a JSON array (" + (party ? "party" : "challenge") + ")");
            for (int i = 0; i < arr.Count; i++)
            {
                Dictionary<string, object> o = arr[i] as Dictionary<string, object>;
                if (o == null || True(o, "hidden")) continue;
                string code = Str(o, "code");
                string key = NormalizeCode(code);
                if (key.Length == 0) continue;
                LvlNetLevel l = new LvlNetLevel();
                l.Code = code.Trim();
                l.Name = Clean(Html(Str(o, "name")));
                l.Party = party;
                l.Legal = True(o, "tournament_legal");
                l.UnderReview = True(o, "under_review");
                l.Order = map.Count;
                List<object> creators = Get(o, "creators") as List<object>;
                if (creators != null)
                {
                    StringBuilder sb = new StringBuilder();
                    for (int k = 0; k < creators.Count; k++)
                    {
                        Dictionary<string, object> c = creators[k] as Dictionary<string, object>;
                        string u = c != null ? Clean(Html(Str(c, "username"))) : "";
                        if (u.Length == 0) continue;
                        if (sb.Length > 0) sb.Append(", ");
                        sb.Append(u);
                    }
                    l.Creators = sb.ToString();
                }
                map[key] = l;
            }
        }

        private static object Get(Dictionary<string, object> o, string key)
        {
            object v;
            return o.TryGetValue(key, out v) ? v : null;
        }

        private static string Str(Dictionary<string, object> o, string key) { return Get(o, key) as string ?? ""; }

        private static bool True(Dictionary<string, object> o, string key)
        {
            object v = Get(o, key);
            return v is bool && (bool)v;
        }

        // The site HTML-escapes names ("Bunnies Aren&#39;t Falcons").
        private static string Html(string s)
        {
            if (s.IndexOf('&') < 0) return s;
            StringBuilder sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '&')
                {
                    int semi = s.IndexOf(';', i + 1);
                    if (semi > i && semi - i <= 8)
                    {
                        string ent = s.Substring(i + 1, semi - i - 1);
                        string rep = null;
                        if (ent == "amp") rep = "&";
                        else if (ent == "lt") rep = "<";
                        else if (ent == "gt") rep = ">";
                        else if (ent == "quot") rep = "\"";
                        else if (ent == "apos") rep = "'";
                        else if (ent.Length > 1 && ent[0] == '#')
                        {
                            int n;
                            bool ok = ent[1] == 'x' || ent[1] == 'X'
                                ? int.TryParse(ent.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out n)
                                : int.TryParse(ent.Substring(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out n);
                            if (ok && n > 0 && n < 0x110000) rep = char.ConvertFromUtf32(n);
                        }
                        if (rep != null) { sb.Append(rep); i = semi; continue; }
                    }
                }
                sb.Append(s[i]);
            }
            return sb.ToString();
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

    // Minimal JSON reader: objects -> Dictionary<string, object>, arrays -> List<object>, strings, double, bool, null.
    internal static class JsonLite
    {
        internal static object Parse(string s)
        {
            int i = 0;
            object v = Value(s, ref i);
            Skip(s, ref i);
            if (i != s.Length) throw new FormatException("trailing data at " + i);
            return v;
        }

        private static void Skip(string s, ref int i)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        }

        private static object Value(string s, ref int i)
        {
            Skip(s, ref i);
            if (i >= s.Length) throw new FormatException("unexpected end");
            char c = s[i];
            if (c == '{') return Obj(s, ref i);
            if (c == '[') return Arr(s, ref i);
            if (c == '"') return Str(s, ref i);
            if (Lit(s, ref i, "true")) return true;
            if (Lit(s, ref i, "false")) return false;
            if (Lit(s, ref i, "null")) return null;
            return Num(s, ref i);
        }

        private static bool Lit(string s, ref int i, string word)
        {
            if (string.CompareOrdinal(s, i, word, 0, word.Length) != 0) return false;
            i += word.Length;
            return true;
        }

        private static Dictionary<string, object> Obj(string s, ref int i)
        {
            Dictionary<string, object> d = new Dictionary<string, object>(StringComparer.Ordinal);
            i++;
            Skip(s, ref i);
            if (i < s.Length && s[i] == '}') { i++; return d; }
            while (true)
            {
                Skip(s, ref i);
                string key = Str(s, ref i);
                Skip(s, ref i);
                if (i >= s.Length || s[i] != ':') throw new FormatException("':' expected at " + i);
                i++;
                d[key] = Value(s, ref i);
                Skip(s, ref i);
                if (i >= s.Length) throw new FormatException("unexpected end in object");
                if (s[i] == ',') { i++; continue; }
                if (s[i] == '}') { i++; return d; }
                throw new FormatException("',' or '}' expected at " + i);
            }
        }

        private static List<object> Arr(string s, ref int i)
        {
            List<object> a = new List<object>();
            i++;
            Skip(s, ref i);
            if (i < s.Length && s[i] == ']') { i++; return a; }
            while (true)
            {
                a.Add(Value(s, ref i));
                Skip(s, ref i);
                if (i >= s.Length) throw new FormatException("unexpected end in array");
                if (s[i] == ',') { i++; continue; }
                if (s[i] == ']') { i++; return a; }
                throw new FormatException("',' or ']' expected at " + i);
            }
        }

        private static string Str(string s, ref int i)
        {
            if (i >= s.Length || s[i] != '"') throw new FormatException("string expected at " + i);
            i++;
            StringBuilder sb = new StringBuilder();
            while (i < s.Length)
            {
                char c = s[i++];
                if (c == '"') return sb.ToString();
                if (c != '\\') { sb.Append(c); continue; }
                if (i >= s.Length) break;
                char e = s[i++];
                switch (e)
                {
                    case 'n': sb.Append('\n'); break;
                    case 't': sb.Append('\t'); break;
                    case 'r': sb.Append('\r'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'u':
                        if (i + 4 > s.Length) throw new FormatException("bad \\u escape");
                        sb.Append((char)int.Parse(s.Substring(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                        i += 4;
                        break;
                    default: sb.Append(e); break;
                }
            }
            throw new FormatException("unterminated string");
        }

        private static double Num(string s, ref int i)
        {
            int start = i;
            while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0) i++;
            if (i == start) throw new FormatException("unexpected '" + s[start] + "' at " + start);
            return double.Parse(s.Substring(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture);
        }
    }
}
