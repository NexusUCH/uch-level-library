using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using CompUCH.Framework;
using UnityEngine;

namespace UCHLevelLibrary
{
    // The three switches on Barnyard's Mods page. The gates are what every hook and tick reads.
    internal static class Parts
    {
        internal static Mod Mod;
        internal static Feature Local, LvlNet, Portals;
        internal static bool LocalOn, LvlNetOn, PortalsOn;

        // The features share one computer screen. Work that must happen once (per frame, per click, per page change) is done
        // by the first feature that is on.
        internal static bool LocalLeads { get { return LocalOn; } }
        internal static bool LvlNetLeads { get { return LvlNetOn && !LocalOn; } }
        internal static bool PortalsLead { get { return PortalsOn && !LocalOn && !LvlNetOn; } }

        internal static Feature Lead { get { return LocalOn ? Local : LvlNetOn ? LvlNet : Portals; } }
    }

    // What a routine yields to pause; yielding anything else waits one frame.
    internal sealed class Wait
    {
        internal readonly float Seconds;
        internal Wait(float seconds) { Seconds = seconds; }
    }

    // A multi-step job driven by its feature's Ticks.Update instead of a Unity coroutine: it stops with the feature, and
    // the job's finally blocks run at that moment.
    internal sealed class Routine
    {
        private static readonly List<Routine> All = new List<Routine>();
        private readonly Feature _owner;
        private readonly IEnumerator _body;
        private float _resumeAt;
        private bool _ended;

        private Routine(Feature owner, IEnumerator body) { _owner = owner; _body = body; }

        // Runs up to the first yield right away, like StartCoroutine.
        internal static void Start(Feature owner, IEnumerator body)
        {
            Routine r = new Routine(owner, body);
            All.Add(r);
            r.Step();
        }

        internal static void Tick(Feature owner)
        {
            if (All.Count == 0) return;
            float now = Time.realtimeSinceStartup;
            int count = All.Count;
            for (int i = 0; i < count && i < All.Count; i++)
                if (!All[i]._ended && ReferenceEquals(All[i]._owner, owner) && now >= All[i]._resumeAt) All[i].Step();
            All.RemoveAll(x => x._ended);
        }

        internal static void StopAll(Feature owner)
        {
            Routine[] all = All.ToArray();
            for (int i = 0; i < all.Length; i++)
                if (!all[i]._ended && ReferenceEquals(all[i]._owner, owner)) all[i].End();
        }

        private void Step()
        {
            bool more = false;
            try { more = _body.MoveNext(); }
            catch (Exception e) { LevelLibraryPlugin.LogWarning("Background step failed: " + e); }
            if (!more) { End(); return; }
            Wait wait = _body.Current as Wait;
            _resumeAt = wait != null ? Time.realtimeSinceStartup + wait.Seconds : 0f;
        }

        private void End()
        {
            if (_ended) return;
            _ended = true;
            try { ((IDisposable)_body).Dispose(); }
            catch (Exception e) { LevelLibraryPlugin.LogWarning("Background clean-up failed: " + e); }
        }
    }

    // The only place in this mod that starts a thread. It is used for the local level index (reading and unpacking
    // thousands of snapshot files) and for this mod's own cache files; never for game objects or the network.
    // The index scan stops at the next file when its feature goes off, the cache jobs end after one file.
    internal static class Background
    {
        internal static void Run(string name, System.Threading.ThreadPriority priority, ThreadStart job)
        {
            Thread t = new Thread(job);
            t.IsBackground = true;
            t.Priority = priority;
            t.Name = name;
            t.Start();
        }
    }
}
