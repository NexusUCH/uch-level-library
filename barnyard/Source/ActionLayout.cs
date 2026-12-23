using System;
using System.Collections.Generic;

namespace UCHLevelLibrary
{
    internal struct UiBounds
    {
        internal float X, Y, W, H;
        internal UiBounds(float x, float y, float w, float h) { X = x; Y = y; W = w; H = h; }
        internal float Right { get { return X + W; } }
        internal float Top { get { return Y + H; } }
        internal UiBounds Inflate(float gap) { return new UiBounds(X-gap, Y-gap, W+gap*2, H+gap*2); }
        internal bool Intersects(UiBounds b) { return W > 0 && H > 0 && b.W > 0 && b.H > 0 && X < b.Right && Right > b.X && Y < b.Top && Top > b.Y; }
        internal bool Contains(UiBounds b) { return b.X >= X && b.Right <= Right && b.Y >= Y && b.Top <= Top; }
    }

    internal struct ActionPair
    {
        internal UiBounds Random, Revert;
        internal bool Fits;
    }

    // Hover/idle audits may read live geometry, but only an explicit window/view
    // invalidation may run the placement factory (including its font/size metrics).
    internal sealed class PlacementLock
    {
        private bool _pending = true;
        private ActionPair _pair;
        internal void Invalidate() { _pending = true; }
        internal ActionPair Resolve(Func<ActionPair> place)
        {
            if (_pending) { _pair = place(); _pending = false; }
            return _pair;
        }
    }

    internal static class ActionLayout
    {
        internal const float Safety = 10f, Gap = 32f;

        // No resizing: try the native footer first, then actual obstacle edges if another
        // mod/popup occupies it. Failure hides the pair, never covers a control or shrinks text.
        internal static ActionPair Place(UiBounds window, UiBounds preferred, float width, float height,
            IList<UiBounds> obstacles)
        {
            float span = width*2 + Gap;
            if (Clear(window, new UiBounds(preferred.X,preferred.Y,span,height), obstacles))
                return Pair(preferred.X,preferred.Y,width,height);
            List<float> xs = new List<float> { preferred.X, window.X+Safety, window.Right-span-Safety };
            List<float> ys = new List<float> { preferred.Y, window.Y+Safety, window.Top-height-Safety };
            foreach (UiBounds b in obstacles)
            {
                xs.Add(b.Right+Safety); xs.Add(b.X-span-Safety);
                ys.Add(b.Top+Safety); ys.Add(b.Y-height-Safety);
            }
            double best = double.MaxValue;
            ActionPair result = new ActionPair();
            foreach (float x in xs) foreach (float y in ys)
            {
                double score = Math.Abs(x-preferred.X) + Math.Abs(y-preferred.Y)*2;
                if (score >= best || !Clear(window,new UiBounds(x,y,span,height),obstacles)) continue;
                result = Pair(x,y,width,height); best = score;
            }
            return result;
        }

        private static ActionPair Pair(float x, float y, float w, float h)
        {
            return new ActionPair { Fits=true, Random=new UiBounds(x,y,w,h), Revert=new UiBounds(x+w+Gap,y,w,h) };
        }

        private static bool Clear(UiBounds window, UiBounds pair, IList<UiBounds> obstacles)
        {
            if (pair.W <= 0 || pair.H <= 0 || !window.Contains(pair.Inflate(Safety))) return false;
            foreach (UiBounds obstacle in obstacles) if (pair.Inflate(Safety-0.01f).Intersects(obstacle)) return false;
            return true;
        }
    }

    internal static class HoverIsolation
    {
        internal static bool Owns(object hoveredPick, object button) { return ReferenceEquals(hoveredPick,button); }
        internal static bool Distinct(object first, object second)
        { return first != null && second != null && !ReferenceEquals(first,second); }
    }
}
