using System;
using System.Globalization;
using System.IO;

namespace BigMapMod
{
    // The game-free part of the map image export: where the picture lies in the world, how it is cut into
    // pieces, how the pieces become rows of the PNG, and the file name. No Unity types, so the console test
    // (PatcherTest mapimage) proves all of it.

    /// <summary>
    /// One rendered piece of the map image: its place in the picture (in rendered pixels, that is at
    /// scale 100, counted from the picture's top left corner) and the world position of the capture
    /// camera that renders it.
    /// </summary>
    internal struct MapImagePiece
    {
        public int Band;
        public int Column;
        public int X;
        public int Y;
        public double CamX;
        public double CamY;
    }

    /// <summary>
    /// Pure arithmetic of the map image: where the picture lies in the world, how big it is, and how it
    /// is cut into pieces that one orthographic camera renders each.
    ///
    /// The world is drawn at 64 pixels per unit (every sprite of the game has pixelsPerUnit 64). The
    /// picture's pixel grid sits on whole 1/64 units in x and a quarter pixel off in y:
    /// - x: tiles and objects both have their sprite corners on whole pixels, so pixel centres hit
    ///   texel centres (crisp for the point-filtered tiles and the bilinear units alike).
    /// - y: the tile sprites have their pivot half a texel off (12,956 of 13,782 AllTileSprites
    ///   sprites, py * height = n + 0.5), the objects do not. A grid on whole pixels would put every
    ///   pixel centre of a tile exactly on a texel edge, where float rounding picks the texel and
    ///   neighbouring pieces can pick differently; a grid on half pixels does the same to the
    ///   point-sampled team-colour masks of units. A quarter pixel keeps every pixel centre a quarter
    ///   texel away from every edge, so all pieces pick the same texels; the price is that bilinear
    ///   unit and tree sprites are blended 75/25 between two texel rows.
    /// Pieces are powers of two high and a whole multiple of that wide, so the camera's
    /// orthographicSize (height / 128) and its width (size * aspect) are exact floats, and every camera
    /// position is a multiple of 1/256 unit, which a float holds exactly on any map up to 1200.
    /// </summary>
    internal sealed class MapImagePlan
    {
        public const int PixelsPerUnit = 64;
        public const double PhaseY = 0.25;

        public readonly int Scale;
        public readonly int Factor;
        public readonly double Left;
        public readonly double Top;
        public readonly int RenderWidth;
        public readonly int RenderHeight;
        public readonly int Width;
        public readonly int Height;
        public readonly int PieceWidth;
        public readonly int PieceHeight;
        public readonly int Columns;
        public readonly int Bands;

        /// <param name="left">world x of the left edge of everything that must be in the picture</param>
        /// <param name="right">world x of the right edge</param>
        /// <param name="bottom">world y of the bottom edge</param>
        /// <param name="top">world y of the top edge</param>
        /// <param name="scalePercent">100, 50 or 25</param>
        /// <param name="maxTexture">SystemInfo.maxTextureSize</param>
        /// <param name="outBandRows">rows of the output picture per band (power of two)</param>
        public MapImagePlan(double left, double right, double bottom, double top, int scalePercent, int maxTexture,
            int outBandRows = 1024)
        {
            if (scalePercent != 100 && scalePercent != 50 && scalePercent != 25)
                throw new ArgumentException("scale must be 100, 50 or 25, not " + scalePercent);
            if (!(right > left) || !(top > bottom))
                throw new ArgumentException("empty world rectangle");
            if (outBandRows < 16 || (outBandRows & (outBandRows - 1)) != 0)
                throw new ArgumentException("band rows must be a power of two");
            Scale = scalePercent;
            Factor = 100 / scalePercent;
            // Grid: x on whole pixels, y a quarter pixel off (see the class comment).
            Left = Math.Floor(left * PixelsPerUnit) / PixelsPerUnit;
            Top = (Math.Ceiling(top * PixelsPerUnit - PhaseY) + PhaseY) / PixelsPerUnit;
            RenderWidth = RoundUp((int)Math.Ceiling((right - Left) * PixelsPerUnit - 1e-9), Factor);
            RenderHeight = RoundUp((int)Math.Ceiling((Top - bottom) * PixelsPerUnit - 1e-9), Factor);
            Width = RenderWidth / Factor;
            Height = RenderHeight / Factor;
            // Piece: a power of two high (band rows in rendered pixels), up to 8192 wide in whole
            // multiples of the height, never larger than the GPU allows.
            int limit = Math.Min(8192, FloorPow2(Math.Max(256, maxTexture)));
            int ph = Math.Min(outBandRows * Factor, limit);
            while (ph > 256 && ph / 2 >= RenderHeight) ph /= 2;      // small maps: no needless rows
            int k = Math.Max(1, limit / ph);
            while (k > 1 && ph * (k - 1) >= RenderWidth) k--;          // small maps: no needless columns
            PieceHeight = ph;
            PieceWidth = ph * k;
            Columns = (RenderWidth + PieceWidth - 1) / PieceWidth;
            Bands = (RenderHeight + PieceHeight - 1) / PieceHeight;
        }

        /// <summary>Output rows of a full band (every band but the last).</summary>
        public int RowsPerBand { get { return PieceHeight / Factor; } }

        /// <summary>Output rows the band holds (the last band may be shorter).</summary>
        public int BandRows(int band)
        {
            int rows = PieceHeight / Factor;
            return Math.Min(rows, Height - band * rows);
        }

        /// <summary>Output columns the piece contributes (the last column may be narrower).</summary>
        public int PieceColumns(int column)
        {
            int cols = PieceWidth / Factor;
            return Math.Min(cols, Width - column * cols);
        }

        public MapImagePiece Piece(int band, int column)
        {
            MapImagePiece p;
            p.Band = band;
            p.Column = column;
            p.X = column * PieceWidth;
            p.Y = band * PieceHeight;
            p.CamX = Left + (p.X + PieceWidth / 2.0) / PixelsPerUnit;
            p.CamY = Top - (p.Y + PieceHeight / 2.0) / PixelsPerUnit;
            return p;
        }

        /// <summary>World rectangle a piece shows (rendered, including the part cut off at the picture's edge).</summary>
        public void PieceWorld(MapImagePiece p, out double l, out double r, out double b, out double t)
        {
            l = Left + p.X / (double)PixelsPerUnit;
            r = l + PieceWidth / (double)PixelsPerUnit;
            t = Top - p.Y / (double)PixelsPerUnit;
            b = t - PieceHeight / (double)PixelsPerUnit;
        }

        /// <summary>Camera orthographicSize of every piece (half its height in world units).</summary>
        public float OrthographicSize
        {
            get { return (float)(PieceHeight / 2.0 / PixelsPerUnit); }
        }

        /// <summary>
        /// Copies one read-back piece into the RGB band buffer.
        /// src: 4 bytes per pixel, srcW x srcH, rows bottom-up when bottomUp (Unity's texture layout),
        /// channel order RGBA, or BGRA when bgra. band: 3 bytes per pixel, Width x BandRows(band), top-down.
        /// </summary>
        public unsafe void CopyToBand(byte* src, int srcW, int srcH, bool bottomUp, bool bgra, byte[] band, int bandIndex, int column)
        {
            int rows = BandRows(bandIndex);
            int cols = PieceColumns(column);
            int dstX = column * (PieceWidth / Factor);
            if (srcW < cols || srcH < rows) throw new ArgumentException("piece smaller than its place in the picture");
            if (band.Length < (long)rows * Width * 3) throw new ArgumentException("band buffer too small");
            int r = bgra ? 2 : 0, b = bgra ? 0 : 2;
            fixed (byte* bp = band)
            {
                for (int y = 0; y < rows; y++)
                {
                    int sy = bottomUp ? srcH - 1 - y : y;
                    byte* s = src + (long)sy * srcW * 4;
                    byte* d = bp + ((long)y * Width + dstX) * 3;
                    for (int x = 0; x < cols; x++, s += 4, d += 3)
                    {
                        d[0] = s[r];
                        d[1] = s[1];
                        d[2] = s[b];
                    }
                }
            }
        }

        /// <summary>
        /// First row of a read-back piece (counted from the picture's top of the band) in which any byte of
        /// the columns that belong to the picture is not 0, or BandRows when there is none. Used on the top
        /// bands to cut away the empty part of the margin above the map before the PNG header (which needs
        /// the height) is written. Any byte, alpha included: the background is cleared to (0,0,0,0) and every
        /// sprite pixel leaves something, even a black one.
        /// </summary>
        public unsafe int FirstContentRow(byte* src, int srcW, int srcH, bool bottomUp, int bandIndex, int column)
        {
            int rows = BandRows(bandIndex);
            int cols = PieceColumns(column);
            for (int y = 0; y < rows; y++)
            {
                int sy = bottomUp ? srcH - 1 - y : y;
                uint* s = (uint*)(src + (long)sy * srcW * 4);
                for (int x = 0; x < cols; x++)
                    if (s[x] != 0) return y;
            }
            return rows;
        }

        /// <summary>
        /// Share of sampled pixels that are not background (any colour channel above 8), and whether
        /// all sampled pixels are equal. Samples every step-th pixel in both directions.
        /// </summary>
        public static unsafe void Stats(byte* src, int w, int h, int step, out double contentShare, out bool uniform)
        {
            long n = 0, content = 0;
            uniform = true;
            int first = -1;
            for (int y = step / 2; y < h; y += step)
            {
                for (int x = step / 2; x < w; x += step)
                {
                    long s = ((long)y * w + x) * 4;
                    int rgb = src[s] | (src[s + 1] << 8) | (src[s + 2] << 16);
                    if (first < 0) first = rgb;
                    else if (rgb != first) uniform = false;
                    if (src[s] > 8 || src[s + 1] > 8 || src[s + 2] > 8) content++;
                    n++;
                }
            }
            contentShare = n == 0 ? 0 : (double)content / n;
        }

        /// <summary>Average of the first three channels over every step-th pixel (for the log).</summary>
        public static unsafe void Average(byte* src, int w, int h, int step, out double c0, out double c1, out double c2)
        {
            double a = 0, b = 0, c = 0;
            long n = 0;
            for (int y = step / 2; y < h; y += step)
            {
                for (int x = step / 2; x < w; x += step)
                {
                    long s = ((long)y * w + x) * 4;
                    a += src[s];
                    b += src[s + 1];
                    c += src[s + 2];
                    n++;
                }
            }
            c0 = n == 0 ? 0 : a / n;
            c1 = n == 0 ? 0 : b / n;
            c2 = n == 0 ? 0 : c / n;
        }

        /// <summary>
        /// Which way round the read-back rows are. a is a piece, b the same piece rendered with the camera
        /// k pixels higher, so everything moved k picture rows down. If the buffer starts with the bottom
        /// row, b's row i holds what a's row i+k held; if it starts with the top row, a's row i-k. The mean
        /// absolute difference of both readings over the rows they share: the right one is 0 (the same
        /// texels land on the same pixels, the grid phase is unchanged), the wrong one is not, unless the
        /// piece has no vertical structure at all (one colour), which the caller treats as undecided.
        /// </summary>
        public static unsafe void ShiftDifference(byte* a, byte* b, int w, int h, int k, out double bottomUp, out double topDown)
        {
            if (k <= 0 || k >= h) throw new ArgumentException("shift must be inside the piece");
            bottomUp = Diff(b, 0, a, k, w, h - k);
            topDown = Diff(b, k, a, 0, w, h - k);
        }

        private static unsafe double Diff(byte* p, int pRow, byte* q, int qRow, int w, int rows)
        {
            long sum = 0, n = 0;
            for (int y = 0; y < rows; y += 2)
            {
                byte* x1 = p + (long)(pRow + y) * w * 4;
                byte* x2 = q + (long)(qRow + y) * w * 4;
                for (int x = 1; x < w; x += 3)
                {
                    int o = x * 4;
                    sum += Math.Abs(x1[o] - x2[o]) + Math.Abs(x1[o + 1] - x2[o + 1]) + Math.Abs(x1[o + 2] - x2[o + 2]);
                    n += 3;
                }
            }
            return n == 0 ? 0 : (double)sum / n;
        }

        /// <summary>
        /// Share of a world rectangle (the piece) that lies inside another (the map's ground).
        /// </summary>
        public static double Overlap(double l1, double r1, double b1, double t1, double l2, double r2, double b2, double t2)
        {
            double w = Math.Min(r1, r2) - Math.Max(l1, l2);
            double h = Math.Min(t1, t2) - Math.Max(b1, b2);
            if (w <= 0 || h <= 0) return 0;
            return w * h / ((r1 - l1) * (t1 - b1));
        }

        /// <summary>
        /// Map ground in world units for map size S with the Grid at the origin (isometric, cell size
        /// (1, 0.5), GameMap.createRowsAndTiles): row r has its tile centres at y = 3S/8 - r/4, even rows
        /// have S/2 tiles from x = -S/4 + 1/2, odd rows S/2 + 1 tiles from x = -S/4. So the diamonds
        /// cover x from -S/4 - 1/2 to S/4 + 1/2 and y from S/8 - 1/4 to 3S/8.
        /// </summary>
        public static void MapGround(int size, out double left, out double right, out double bottom, out double top)
        {
            left = -size / 4.0 - 0.5;
            right = size / 4.0 + 0.5;
            bottom = size / 8.0 - 0.25;
            top = size * 3 / 8.0;
        }

        private static int RoundUp(int v, int m)
        {
            return (v + m - 1) / m * m;
        }

        private static int FloorPow2(int v)
        {
            int p = 1;
            while (p * 2 <= v) p *= 2;
            return p;
        }
    }

    /// <summary>What part of the world the export covers.</summary>
    internal static class MapImageLayout
    {
        // Margins around the ground, in world units: on top the tallest sprite (the castle, 626 px above its
        // pivot) on the highest land (up to about 832 px); at the sides and below a little for sprites that
        // reach over the edge tiles.
        public const double TopMargin = 32, SideMargin = 4, BottomMargin = 4;
        /// <summary>Output pixels per side of the debug export [MapImage] TestPiece.</summary>
        public const int TestPixels = 4096;

        /// <summary>
        /// The world rectangle of the picture for map size S. dx, dy: where the game's Grid really is
        /// against the expected origin (checked in the game). testPiece: only the middle TestPixels x
        /// TestPixels output pixels (or less on small maps).
        /// </summary>
        public static void World(int size, double dx, double dy, bool testPiece, int scalePercent,
            out double l, out double r, out double b, out double t)
        {
            MapImagePlan.MapGround(size, out l, out r, out b, out t);
            l += dx - SideMargin;
            r += dx + SideMargin;
            b += dy - BottomMargin;
            t += dy + TopMargin;
            if (!testPiece)
                return;
            double half = TestPixels * (100 / scalePercent) / 2.0 / MapImagePlan.PixelsPerUnit;
            double cx = dx, cy = size / 4.0 + dy;
            l = Math.Max(l, cx - half);
            r = Math.Min(r, cx + half);
            b = Math.Max(b, cy - half);
            t = Math.Min(t, cy + half);
        }

        /// <summary>Bands that can hold nothing but the empty margin above the map (rendered once more only to find where the map starts).</summary>
        public static int MarginBands(MapImagePlan p)
        {
            int marginRows = (int)Math.Ceiling(TopMargin * MapImagePlan.PixelsPerUnit / p.Factor) + 1;
            return Math.Min(p.Bands, marginRows / p.RowsPerBand + 1);
        }

        /// <summary>The piece in the middle of the picture: the export's self-check and stillness check.</summary>
        public static MapImagePiece Middle(MapImagePlan p)
        {
            return p.Piece(p.Bands / 2, p.Columns / 2);
        }
    }

    /// <summary>
    /// Turns the pieces of the export into the rows of the PNG: one band (a row of pieces, top-down RGB over the
    /// picture's whole width) at a time, from which the writer gets chunks of a few MB. The rows above Cut (the empty
    /// part of the top margin) are never handed over.
    /// </summary>
    internal sealed class MapImageBands
    {
        public readonly MapImagePlan Plan;
        public readonly int Cut;
        public readonly int ChunkRows;
        public readonly byte[] Band;
        private int band = -1, next, end;

        public MapImageBands(MapImagePlan plan, int cut, int chunkBytes)
        {
            if (cut < 0 || cut >= plan.Height)
                throw new ArgumentException("cut " + cut + " outside the picture's " + plan.Height + " rows");
            Plan = plan;
            Cut = cut;
            ChunkRows = Math.Max(1, Math.Min(plan.RowsPerBand, chunkBytes / (plan.Width * 3)));
            Band = new byte[(long)plan.Width * plan.RowsPerBand * 3 > int.MaxValue ? 0 : plan.Width * plan.RowsPerBand * 3];
            if (Band.Length == 0)
                throw new ArgumentException("band too big");
        }

        /// <summary>Rows of the written picture.</summary>
        public int Height { get { return Plan.Height - Cut; } }

        /// <summary>First band that holds rows of the written picture.</summary>
        public int FirstBand { get { return Cut / Plan.RowsPerBand; } }

        /// <summary>Starts band b: its pieces go into Band, then its rows below the cut go out in chunks.</summary>
        public void Begin(int b)
        {
            if (b < FirstBand || b >= Plan.Bands)
                throw new ArgumentOutOfRangeException("b");
            if (band >= 0 && next < end)
                throw new InvalidOperationException("band " + band + " was not handed over completely");
            band = b;
            next = Math.Max(0, Cut - b * Plan.RowsPerBand);
            end = Plan.BandRows(b);
        }

        public unsafe void Copy(byte* src, int srcW, int srcH, bool bottomUp, bool bgra, int column)
        {
            Plan.CopyToBand(src, srcW, srcH, bottomUp, bgra, Band, band, column);
        }

        /// <summary>Rows of the current band still to be handed over.</summary>
        public bool Pending { get { return band >= 0 && next < end; } }

        /// <summary>
        /// Hands the next chunk of the current band to the writer. take: an array of at least ChunkRows rows
        /// (PngBandWriter.TakeBuffer); enqueue: (array, rows), PngBandWriter.Enqueue.
        /// </summary>
        public void FeedOne(Func<byte[]> take, Action<byte[], int> enqueue)
        {
            if (!Pending)
                throw new InvalidOperationException("nothing to hand over");
            int rows = Math.Min(ChunkRows, end - next);
            int stride = Plan.Width * 3;
            byte[] buf = take();
            Buffer.BlockCopy(Band, next * stride, buf, 0, rows * stride);
            next += rows;
            enqueue(buf, rows);
        }
    }

    /// <summary>File name and folder of the export.</summary>
    internal static class MapImageNames
    {
        /// <summary>&lt;map name&gt;_&lt;size&gt;_&lt;date-time&gt;.png, safe for Windows whatever the map is called.</summary>
        public static string FileName(string mapName, int size, DateTime when, string suffix)
        {
            string n = mapName ?? "";
            n = n.Trim();
            foreach (string ext in new[] { ".map", ".sav", ".msv" })
                if (n.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                    n = n.Substring(0, n.Length - ext.Length);
            const string bad = "<>:\"/\\|?*";
            char[] chars = n.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
                if (chars[i] < 32 || bad.IndexOf(chars[i]) >= 0)
                    chars[i] = '_';
            n = new string(chars).Trim().TrimEnd('.', ' ');
            if (n.Length > 80)
                n = n.Substring(0, 80).TrimEnd('.', ' ');
            // names Windows keeps for devices (CON, NUL, COM1 ...) cannot be used as files, with any extension
            string upper = n.ToUpperInvariant();
            if (upper == "CON" || upper == "PRN" || upper == "AUX" || upper == "NUL" ||
                ((upper.StartsWith("COM") || upper.StartsWith("LPT")) && upper.Length == 4 && char.IsDigit(upper[3])))
                n = "_" + n;
            if (n.Length == 0)
                n = "map";
            return n + "_" + size + "_" + when.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture) + (suffix ?? "") + ".png";
        }

        /// <summary>
        /// The folder for the pictures: [MapImage] Folder if set (environment variables expanded; a relative
        /// path counts from the game's save folder), otherwise "MapImages" in the game's save folder, next to
        /// its Maps folder.
        /// </summary>
        public static string Folder(string configured, string saveFolder)
        {
            string c = (configured ?? "").Trim().Trim('"');
            if (c.Length == 0)
                return Path.GetFullPath(Path.Combine(saveFolder, "MapImages"));
            c = Environment.ExpandEnvironmentVariables(c);
            return Path.GetFullPath(Path.IsPathRooted(c) ? c : Path.Combine(saveFolder, c));
        }

        /// <summary>The path in the folder; with _2, _3 ... before .png if the name is taken (two exports in one second).</summary>
        public static string Unique(string folder, string fileName, Func<string, bool> exists)
        {
            string p = Path.Combine(folder, fileName);
            string stem = Path.GetFileNameWithoutExtension(fileName), ext = Path.GetExtension(fileName);
            for (int i = 2; exists(p) || exists(p + ".part"); i++)
                p = Path.Combine(folder, stem + "_" + i + ext);
            return p;
        }

        /// <summary>Rough upper estimate of the file size (bytes) for the free-space check: 2.5 bytes per pixel.</summary>
        public static long EstimateBytes(int width, int height)
        {
            return (long)width * height * 5 / 2 + (16 << 20);
        }
    }
}
