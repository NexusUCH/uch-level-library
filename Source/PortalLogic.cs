using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Xml;
using System.Xml.Serialization;

namespace UCHLevelLibrary
{
    public sealed class PortalBackup
    {
        public int Version = 1;
        public List<PortalSlotBackup> Slots = new List<PortalSlotBackup>();
    }

    public sealed class PortalSlotBackup
    {
        public bool Empty, HasAuthor;
        public int TargetLevel, LevelType, AuthorPlatform;
        public string Name, Code, Xml, LocalFile, AuthorId, AuthorName, AuthorPlatformId;
    }

    internal sealed class LegalCandidate
    {
        internal string Code;
        internal bool Party, Legal;
    }

    // No Unity dependency: shared by the runtime and offline harness.
    internal static class PortalLogic
    {
        internal static float TopBarHeight(float nativeHeight, float screenWidth, float pixelsPerUnit)
        {
            return Math.Min(nativeHeight, screenWidth * 0.60f / (Math.Max(0.001f, pixelsPerUnit) * 5.91f));
        }

        internal static float FitAboveOrRight(float height, float screenWidth, float screenHeight,
            float pixelsX, float pixelsY, float searchRight, float searchTop)
        {
            float above = Math.Max(0, screenHeight - 30 - searchTop - 8) / Math.Max(0.001f, pixelsY);
            float right = Math.Max(0, screenWidth - 30 - searchRight - 8) / (Math.Max(0.001f, pixelsX) * 5.91f);
            return Math.Min(height, Math.Max(above, right));
        }

        internal static string Normalize(string code)
        {
            StringBuilder b = new StringBuilder();
            foreach (char c in code ?? "") if (char.IsLetterOrDigit(c)) b.Append(char.ToUpperInvariant(c));
            return b.ToString();
        }

        // Fisher-Yates: every ordered N-subset has the same probability. Shuffling all eligible
        // candidates also supplies a uniformly ordered reserve for failed downloads.
        internal static List<string> Select(List<LegalCandidate> catalog, IEnumerable<string> current, int n, Random rng)
        {
            List<string> pool = ShuffledPool(catalog, current, n, rng);
            return pool == null ? null : pool.GetRange(0, n);
        }

        internal static List<string> ShuffledPool(List<LegalCandidate> catalog, IEnumerable<string> current, int n, Random rng)
        {
            if (n < 0) throw new ArgumentOutOfRangeException("n");
            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string code in current) seen.Add(Normalize(code));
            List<string> pool = new List<string>();
            foreach (LegalCandidate c in catalog)
                if (c.Party && c.Legal && Normalize(c.Code).Length == 8 && seen.Add(Normalize(c.Code))) pool.Add(c.Code);
            if (pool.Count < n) return null;
            for (int i = pool.Count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                string t = pool[i]; pool[i] = pool[j]; pool[j] = t;
            }
            return pool;
        }

        internal static string Serialize(PortalBackup backup)
        {
            using (StringWriter s = new StringWriter())
            {
                using (XmlWriter writer = XmlWriter.Create(s, new XmlWriterSettings { NewLineHandling = NewLineHandling.Entitize, Indent = true }))
                    new XmlSerializer(typeof(PortalBackup)).Serialize(writer, backup);
                return s.ToString();
            }
        }

        internal static PortalBackup Deserialize(string text)
        {
            using (StringReader s = new StringReader(text))
            {
                PortalBackup b = (PortalBackup)new XmlSerializer(typeof(PortalBackup)).Deserialize(s);
                if (b.Version != 1 || b.Slots == null || b.Slots.Count == 0 || b.Slots.Exists(x => x == null))
                    throw new InvalidDataException("Unsupported or empty portal backup");
                return b;
            }
        }

        internal static PortalBackup SaveOnce(string path, PortalBackup backup)
        {
            if (File.Exists(path)) return Deserialize(File.ReadAllText(path, Encoding.UTF8));
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temp = path + ".tmp";
            // Serialize as UTF-16 (StringWriter's XML declaration), so file and declaration agree.
            byte[] bytes = Encoding.Unicode.GetBytes(Serialize(backup));
            using (FileStream f = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            { f.Write(Encoding.Unicode.GetPreamble(), 0, Encoding.Unicode.GetPreamble().Length); f.Write(bytes, 0, bytes.Length); f.Flush(true); }
            File.Move(temp, path); // Never replace the original, including after another Random press.
            return backup;
        }

        internal static void CompleteRevert(string path, bool success)
        {
            if (success && File.Exists(path)) File.Delete(path);
        }
    }

    internal sealed class RequestLatch
    {
        private int _generation;
        private double _deadline;
        internal bool Busy { get; private set; }
        internal int Start(double now, double timeout) { Busy = true; _deadline = now + timeout; return ++_generation; }
        internal bool Accept(int generation) { return Busy && generation == _generation; }
        internal void Reset() { Busy = false; ++_generation; }
        internal bool Expire(double now) { if (!Busy || now < _deadline) return false; Reset(); return true; }
    }
}
