using System;
using System.Threading;

namespace BigMapMod
{
    /// <summary>
    /// The rule that decides on which engine ticks the engine makes a picture (see PictureSkip). Plain arithmetic
    /// without game references, so that the test program can check it.
    ///
    /// A tick with a picture costs drawMs, one without costs plainMs; the game asks for a tick every tickMs. The
    /// simulation thread should be busy at most Load of that time, so one picture every n ticks with
    ///     (drawMs + (n - 1) * plainMs) / n  &lt;=  Load * tickMs,
    /// which holds for n = ceil(drawMs / (Load * tickMs - plainMs)). Zoomed in a picture is cheap and n = 1, the
    /// game behaves as it always did; far out on a big map n grows until the simulation keeps its speed.
    /// </summary>
    internal static class PicturePolicy
    {
        public const double Load = 0.6;
        /// <summary>Pictures without skipping after a map start, an engine switch or a rotation.</summary>
        public const int HoldPictures = 12;
        /// <summary>Ticks with a picture that are measured before any is left out.</summary>
        public const int MinSamples = 3;
        /// <summary>A sample counts at most this many times the average (but at least this many ms).</summary>
        public const float MaxJump = 4f;

        /// <summary>
        /// Running average, a new sample weighs half. One long tick (the editor works out the whole map after a
        /// brush stroke, the game loads something) must not make the next pictures look expensive, so a sample is
        /// cut to MaxJump times the average. A real change (zooming out from a few rows to the whole map) still
        /// gets through within a few samples.
        /// </summary>
        public static float Average(float average, int samples, float sample)
        {
            if (samples <= 0)
                return sample;
            float s = Math.Min(sample, MaxJump * Math.Max(average, 1f));
            return 0.5f * (average + s);
        }

        /// <summary>n: one picture every n ticks. 1 as long as there is not enough to go by.</summary>
        public static int Every(float drawMs, int drawSamples, float plainMs, float tickMs, int maxTicks)
        {
            if (maxTicks <= 1 || drawSamples < MinSamples || !(tickMs > 0f))
                return 1;
            double budget = Math.Max(1.0, Load * tickMs - plainMs);
            double n = Math.Ceiling(drawMs / budget);
            return n <= 1.0 ? 1 : n >= maxTicks ? maxTicks : (int)n;
        }

        /// <summary>Whether the coming tick makes a picture.</summary>
        public static bool Picture(int ticksSinceLastPicture, int every)
        {
            return ticksSinceLastPicture + 1 >= every;
        }

        /// <summary>Ticks the game may owe at most: a quarter of a second of game time, but at least 4.</summary>
        public static int BacklogCap(float fixedDeltaTime)
        {
            if (!(fixedDeltaTime > 0f))
                return int.MaxValue;
            return Math.Max(4, (int)Math.Ceiling(0.25 / fixedDeltaTime));
        }

        /// <summary>
        /// The state of the rule for the active engine. Decide and Done are called on the simulation thread only,
        /// around each tick; Hold may be called from any thread (the main thread asks for it on a map start or a
        /// rotation while a tick may be running).
        /// </summary>
        internal sealed class Schedule
        {
            private int hold;                           // pictures still to be made without skipping
            private int sinceLast;                      // ticks without a picture since the last one
            public float DrawMs, PlainMs;               // running averages of ticks with and without a picture
            public int DrawSamples, PlainSamples;
            public int Every = 1;

            /// <summary>The next HoldPictures pictures are made without skipping.</summary>
            public void Hold()
            {
                Interlocked.Exchange(ref hold, HoldPictures);
            }

            public int Holding { get { return Volatile.Read(ref hold); } }

            /// <summary>
            /// Whether the coming tick makes a picture. mustDraw: the game needs every picture now (multiplayer,
            /// a rotation is under way).
            /// </summary>
            public bool Decide(float tickMs, int maxTicks, bool mustDraw)
            {
                Every = mustDraw || Holding > 0 ? 1 : PicturePolicy.Every(DrawMs, DrawSamples, PlainMs, tickMs, maxTicks);
                return Picture(sinceLast, Every);
            }

            /// <summary>The tick is over. picture: the engine's picture counter moved (not just what was asked for).</summary>
            public void Done(bool picture, float ms)
            {
                if (picture)
                {
                    DrawMs = Average(DrawMs, DrawSamples, ms);
                    DrawSamples++;
                    sinceLast = 0;
                    int h;
                    do
                    {
                        h = Volatile.Read(ref hold);
                        if (h <= 0)
                            return;
                    } while (Interlocked.CompareExchange(ref hold, h - 1, h) != h);
                }
                else
                {
                    PlainMs = Average(PlainMs, PlainSamples, ms);
                    PlainSamples++;
                    sinceLast++;
                }
            }
        }
    }
}
