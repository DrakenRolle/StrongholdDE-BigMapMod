using System;
using UnityEngine;

namespace BigMapMod
{
    /// <summary>
    /// Shared state between the patched game code (Assembly-CSharp) and the plugin.
    /// The preloader patcher rewrites the game so that it reads these fields instead of the constant 400,
    /// and so that engine calls go through <see cref="Slots"/> when a big-map engine is active.
    /// With the default values the game behaves exactly as without the mod.
    /// </summary>
    public static class Bridge
    {
        /// <summary>Row stride of the engine that is currently active (400 = original engine).</summary>
        public static int Stride = 400;

        /// <summary>Largest stride that can become active in this session; sizes the game's arrays.</summary>
        public static int MaxStride = 400;

        /// <summary>MaxStride + 1 (tile map rows).</summary>
        public static int MaxRows1 = 401;

        /// <summary>Size of the dirty-tile grid (original: 500 for a 400 map).</summary>
        public static int DirtySize = 500;

        /// <summary>Multiplier used to pack a tile coordinate into one int (original: 1000).</summary>
        public static int DirtyMul = 1000;

        /// <summary>Length of the tile transfer buffer in shorts (original: 5,250,000 = 250,000 records). The engine
        /// writes into it without a bound, so it has to hold a whole tick: every tile record and every object record.</summary>
        public static int TileBufferShorts = 5250000;

        /// <summary>Column chunks per row in the game's object pool (original: 21, each 20 columns wide).</summary>
        public static int PoolChunks = 21;

        /// <summary>Number of row containers in the object pool (original: 8505 = 405 rows * 21 chunks).</summary>
        public static int PoolSize = 8505;

        /// <summary>Offset added to every row based sorting order. Unity sorting orders are 16 bit, and a row
        /// needs 49 values, so maps with more than 652 rows have to start in the negative range.</summary>
        public static int SortBase = 0;

        /// <summary>Native entry points of the big-map engine, in ordinal name order. Zero = use the original engine.</summary>
        public static IntPtr[] Slots = new IntPtr[256];

        /// <summary>
        /// Object limits of the largest engine of this session (the preloader reads them from the patch table and
        /// passes them in BIGMAP_LIMITS). The record buffers are sized for them; the plugin does not switch to an
        /// engine whose limits they do not cover.
        /// </summary>
        public static LimitSet MaxLimits = LimitSet.Game;

        /// <summary>
        /// What the preloader found out about the game's code (IL fingerprints for the plugin's hooks, pool sizing), from
        /// BIGMAP_SHAPES (Shapes.cs). Null: nothing handed over, no hook that needs a fingerprint is installed.
        /// </summary>
        public static ShapeSet Shapes;

        static Bridge()
        {
            Shapes = ShapeSet.Parse(Environment.GetEnvironmentVariable("BIGMAP_SHAPES"));
            int n;
            string s = Environment.GetEnvironmentVariable("BIGMAP_SIZE");
            if (s != null && int.TryParse(s, out n))
                Configure(n, LimitSet.Parse(Environment.GetEnvironmentVariable("BIGMAP_LIMITS")));
        }

        public static bool IsUsableSize(int n)
        {
            return n > 400 && n <= 1200 && n % 80 == 0;
        }

        /// <summary>Sets the array sizes for the largest map size of this session (object limits of the game).</summary>
        public static void Configure(int maxSize)
        {
            Configure(maxSize, null);
        }

        /// <summary>Sets the array sizes for the largest map size of this session and the object limits of its engine
        /// (null: the game's limits).</summary>
        public static void Configure(int maxSize, LimitSet limits)
        {
            if (!IsUsableSize(maxSize))
                return;
            MaxStride = maxSize;
            MaxRows1 = maxSize + 1;
            DirtySize = maxSize + 100;
            DirtyMul = maxSize + 100 >= 1000 ? 4096 : 1000;
            PoolChunks = Math.Max(21, maxSize / 20 + 1);
            PoolSize = (maxSize + 5) * PoolChunks;
            MaxLimits = limits ?? LimitSet.Game;
            // tile records plus max(150000, 50000 + 2 * object records of the limits); see LimitSet.RecordRoom
            TileBufferShorts = LimitSet.BufferShorts(maxSize, MaxLimits);
        }

        public static int SortBaseFor(int stride)
        {
            return stride * 49 + 48 > 20000 ? -32000 : 0;
        }

        public static void SetSort(Renderer r, int value)
        {
            r.sortingOrder = value + SortBase;
        }

        /// <summary>For the fixed "on top of everything" orders (cursor sprites: 20000, 20001, 1000000).</summary>
        public static void SetSortTop(Renderer r, int value)
        {
            r.sortingOrder = SortBase == 0 ? value : 32000 + (value & 1);
        }

        public static int GetSort(Renderer r)
        {
            return r.sortingOrder - SortBase;
        }
    }
}
