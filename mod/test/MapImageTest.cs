using System;
using System.Collections.Generic;
using System.IO;
using BigMapMod;

/// <summary>
/// PatcherTest mapimage &lt;out folder&gt;: the game-free part of the map image export (MapImagePlan.cs) and the PNG
/// writer behind it.
/// - geometry: for map sizes 160 .. 1200, scales 100/50/25, whole map and test piece, several GPU limits and Grid
///   offsets: every output pixel lies in exactly one piece, the pieces sit on the picture's grid, the camera
///   positions are exact floats, the map and its margins are inside the picture;
/// - assembly: synthetic pieces (as the GPU read-back would deliver them: bottom-up or top-down, RGBA or BGRA,
///   with junk outside the picture) through MapImageBands and PngBandWriter into PNG files, with the empty top rows
///   found and cut as the export does it. The files and a manifest go to the out folder; check_mapimage.py decodes
///   them with PIL and compares every pixel with the pattern;
/// - the read-back orientation test, the file names and the folder rules.
/// </summary>
public static unsafe class MapImageTest
{
    private static int failures, checks;

    private static void Check(bool ok, string what)
    {
        checks++;
        if (!ok)
        {
            failures++;
            if (failures < 40) Console.WriteLine("FAIL " + what);
        }
    }

    public static int Run(string outDir)
    {
        Directory.CreateDirectory(outDir);
        Geometry();
        PixelCoverage();
        Orientation();
        Simulated();
        DiskFull();
        HungDrive();
        DriverProtocol();
        Names();
        using (StreamWriter manifest = new StreamWriter(Path.Combine(outDir, "manifest.txt")))
            Assembly(outDir, manifest);
        Console.WriteLine("mapimage: " + checks + " checks, " + (failures == 0 ? "all passed" : failures + " FAILED"));
        return failures == 0 ? 0 : 1;
    }

    /// <summary>
    /// The same inside the game's own Mono runtime (work/export/review_picture/mt): the world simulation, the names and
    /// the PNG assembly; the pure plan arithmetic (Geometry, PixelCoverage) is left out for time.
    /// </summary>
    public static int RunMono(string outDir)
    {
        Directory.CreateDirectory(outDir);
        Orientation();
        Simulated();
        DiskFull();
        Names();
        using (StreamWriter manifest = new StreamWriter(Path.Combine(outDir, "manifest.txt")))
            Assembly(outDir, manifest);
        Console.WriteLine("mapimage (mono): " + checks + " checks, " + (failures == 0 ? "all passed" : failures + " FAILED"));
        return failures == 0 ? 0 : 1;
    }

    private static readonly int[] Scales = { 100, 50, 25 };

    private static IEnumerable<int> Sizes()
    {
        foreach (int s in new[] { 160, 200, 300, 400 }) yield return s;
        for (int s = 480; s <= 1200; s += 80) yield return s;
    }

    // ---------------------------------------------------------------- geometry

    private static void Geometry()
    {
        int plans = 0;
        foreach (int size in Sizes())
            foreach (int sc in Scales)
                foreach (bool test in new[] { false, true })
                    foreach (int max in new[] { 16384, 8192, 4096, 2048 })
                        foreach (double[] d in new[] { new[] { 0.0, 0.0 }, new[] { 0.37, -0.5 }, new[] { -3.0, 2.25 } })
                        {
                            string what = "S" + size + "/" + sc + (test ? "/test" : "") + "/max" + max + "/d" + d[0] + "," + d[1];
                            double l, r, b, t;
                            MapImageLayout.World(size, d[0], d[1], test, sc, out l, out r, out b, out t);
                            MapImagePlan p = new MapImagePlan(l, r, b, t, sc, max);
                            CheckPlan(p, l, r, b, t, what);
                            Check(p.PieceWidth <= max && p.PieceHeight <= max, what + ": piece within the GPU limit");
                            double gl, gr, gb, gt;
                            MapImagePlan.MapGround(size, out gl, out gr, out gb, out gt);
                            gl += d[0]; gr += d[0]; gb += d[1]; gt += d[1];
                            double right = p.Left + p.RenderWidth / 64.0, bottom = p.Top - p.RenderHeight / 64.0;
                            if (!test)
                            {
                                Check(p.Left <= gl - MapImageLayout.SideMargin && right >= gr + MapImageLayout.SideMargin &&
                                      bottom <= gb - MapImageLayout.BottomMargin && p.Top >= gt + MapImageLayout.TopMargin, what + ": ground and margins inside");
                                // the top margin lies inside the bands the export looks at for the first content row
                                int marginRows = (int)Math.Ceiling(MapImageLayout.TopMargin * 64 / p.Factor);
                                int mb = MapImageLayout.MarginBands(p);
                                Check(mb == p.Bands || mb * p.RowsPerBand > marginRows, what + ": margin bands cover the margin");
                                // nominal size: 32 px per map size unit in x (whole map) at scale 100
                                Check(p.Width >= (size * 32 + 8 * 64) / p.Factor && p.Width <= (size * 32 + 8 * 64 + 64 + 2 * p.Factor) / p.Factor, what + ": width " + p.Width);
                            }
                            else
                            {
                                Check(p.Width <= MapImageLayout.TestPixels + 1 && p.Height <= MapImageLayout.TestPixels + 1, what + ": test piece size " + p.Width + "x" + p.Height);
                                double cx = d[0], cy = size / 4.0 + d[1];
                                Check(p.Left <= cx && right >= cx && bottom <= cy && p.Top >= cy, what + ": test piece holds the map's middle");
                                Check(p.Width >= Math.Min(MapImageLayout.TestPixels, (gr - gl) * 64 / p.Factor) - 1, what + ": test piece as wide as possible");
                            }
                            MapImagePiece m = MapImageLayout.Middle(p);
                            Check(m.Band >= 0 && m.Band < p.Bands && m.Column >= 0 && m.Column < p.Columns, what + ": middle piece exists");
                            // the orientation test's second camera position is exact in float as well
                            float sy = (float)(m.CamY + 37 * p.Factor / 64.0);
                            Check(sy == m.CamY + 37 * p.Factor / 64.0, what + ": shifted camera exact");
                            plans++;
                        }
        // odd rectangles and GPU limits, small bands
        Random rnd = new Random(7);
        for (int i = 0; i < 20000; i++)
        {
            double l = -400 + rnd.NextDouble() * 300, r = l + 1 + rnd.NextDouble() * 700;
            double b = rnd.NextDouble() * 300, t = b + 1 + rnd.NextDouble() * 400;
            int sc = Scales[rnd.Next(3)];
            int max = new[] { 256, 2048, 4096, 8192, 16384 }[rnd.Next(5)];
            MapImagePlan p = new MapImagePlan(l, r, b, t, sc, max, new[] { 16, 256, 512, 1024 }[rnd.Next(4)]);
            CheckPlan(p, l, r, b, t, "random " + i);
            plans++;
        }
        Console.WriteLine("geometry: " + plans + " plans checked");
        foreach (int size in new[] { 160, 400, 1200 })
            foreach (int sc in Scales)
            {
                double l, r, b, t;
                MapImageLayout.World(size, 0, 0, false, sc, out l, out r, out b, out t);
                MapImagePlan p = new MapImagePlan(l, r, b, t, sc, 16384);
                Console.WriteLine(string.Format("  S{0,5} {1,3}%: picture {2,6} x {3,-6} pieces {4}x{5} ({6} x {7} = {8}), band {9} MB RGB",
                    size, sc, p.Width, p.Height, p.PieceWidth, p.PieceHeight, p.Columns, p.Bands, p.Columns * p.Bands,
                    (long)p.Width * p.RowsPerBand * 3 / 1048576));
            }
    }

    private static void CheckPlan(MapImagePlan p, double l, double r, double b, double t, string what)
    {
        const double ppu = MapImagePlan.PixelsPerUnit;
        Check(p.Left <= l && p.Left + p.RenderWidth / ppu >= r, what + ": width covers the rectangle");
        Check(p.Top >= t && p.Top - p.RenderHeight / ppu <= b, what + ": height covers the rectangle");
        Check(p.Left > l - 1 / ppu && p.Top < t + 1 / ppu, what + ": at most one pixel more than needed at left/top");
        Check(Frac(p.Left * ppu) == 0, what + ": left edge on a whole pixel");
        Check(Frac(p.Top * ppu) == MapImagePlan.PhaseY, what + ": top edge a quarter pixel off");
        Check(p.RenderWidth % p.Factor == 0 && p.RenderHeight % p.Factor == 0, what + ": rendered size divisible by the factor");
        Check(p.PieceWidth % p.PieceHeight == 0, what + ": piece width a multiple of its height");
        Check((p.PieceHeight & (p.PieceHeight - 1)) == 0, what + ": piece height a power of two");
        Check(p.PieceHeight % (p.Factor * 4) == 0 && p.PieceWidth % (p.Factor * 4) == 0, what + ": piece divisible for halving");
        Check(p.RowsPerBand * p.Factor == p.PieceHeight, what + ": rows per band");
        // exactly once: the column intervals tile [0, Width), the band intervals tile [0, Height), so their product
        // tiles the picture
        int x = 0;
        for (int c = 0; c < p.Columns; c++)
        {
            Check(c * (p.PieceWidth / p.Factor) == x, what + ": column " + c + " starts where the last ended");
            int n = p.PieceColumns(c);
            Check(n >= 1 && n <= p.PieceWidth / p.Factor, what + ": column " + c + " width");
            x += n;
        }
        Check(x == p.Width, what + ": columns end at the picture's width");
        int y = 0;
        for (int band = 0; band < p.Bands; band++)
        {
            Check(band * p.RowsPerBand == y, what + ": band " + band + " starts where the last ended");
            int n = p.BandRows(band);
            Check(n >= 1 && n <= p.RowsPerBand, what + ": band " + band + " height");
            y += n;
        }
        Check(y == p.Height, what + ": bands end at the picture's height");
        // the camera maths in float, as the GPU gets it
        float size = p.OrthographicSize;
        Check(size == p.PieceHeight / 2.0 / ppu, what + ": orthographic size exact");
        float aspect = (float)p.PieceWidth / p.PieceHeight;
        float halfW = size * aspect;
        Check(halfW == p.PieceWidth / 2.0 / ppu, what + ": half width exact");
        for (int band = 0; band < p.Bands; band++)
            for (int c = 0; c < p.Columns; c++)
            {
                MapImagePiece pc = p.Piece(band, c);
                float cx = (float)pc.CamX, cy = (float)pc.CamY;
                Check(cx == pc.CamX && cy == pc.CamY, what + ": camera position exact in float (" + band + "," + c + ")");
                Check((double)(cx - halfW) == p.Left + pc.X / ppu, what + ": piece left edge on the picture grid");
                Check((double)(cy + size) == p.Top - pc.Y / ppu, what + ": piece top edge on the picture grid");
                Check(pc.X == c * p.PieceWidth && pc.Y == band * p.PieceHeight, what + ": piece origin");
                double l1, r1, b1, t1;
                p.PieceWorld(pc, out l1, out r1, out b1, out t1);
                Check(Math.Abs((l1 + r1) / 2 - pc.CamX) < 1e-9 && Math.Abs((b1 + t1) / 2 - pc.CamY) < 1e-9, what + ": piece world rectangle around the camera");
            }
    }

    private static double Frac(double v)
    {
        return v - Math.Floor(v);
    }

    /// <summary>Counts, pixel by pixel, how often each output pixel is written by CopyToBand over all pieces.</summary>
    private static void PixelCoverage()
    {
        List<MapImagePlan> plans = new List<MapImagePlan>();
        foreach (int size in new[] { 160, 200, 300, 400 })
            foreach (int sc in Scales)
                foreach (int max in new[] { 16384, 2048 })
                {
                    double l, r, b, t;
                    MapImageLayout.World(size, 0.25, -0.75, false, sc, out l, out r, out b, out t);
                    plans.Add(new MapImagePlan(l, r, b, t, sc, max));
                }
        foreach (int size in new[] { 800, 1200 })
        {
            double l, r, b, t;
            MapImageLayout.World(size, 0, 0, false, 25, out l, out r, out b, out t);
            plans.Add(new MapImagePlan(l, r, b, t, 25, 16384));
            MapImageLayout.World(size, 0, 0, true, 100, out l, out r, out b, out t);
            plans.Add(new MapImagePlan(l, r, b, t, 100, 16384));
        }
        Random rnd = new Random(11);
        for (int i = 0; i < 300; i++)
        {
            double l = -40 + rnd.NextDouble() * 30, r = l + 0.3 + rnd.NextDouble() * 60;
            double b = rnd.NextDouble() * 30, t = b + 0.3 + rnd.NextDouble() * 40;
            plans.Add(new MapImagePlan(l, r, b, t, Scales[rnd.Next(3)], 256, 16));
        }
        long pixels = 0;
        foreach (MapImagePlan p in plans)
        {
            byte[] count = new byte[(long)p.Width * p.Height];
            int ow = p.PieceWidth / p.Factor;
            for (int band = 0; band < p.Bands; band++)
                for (int c = 0; c < p.Columns; c++)
                {
                    int y0 = band * p.RowsPerBand, x0 = c * ow;
                    for (int y = 0; y < p.BandRows(band); y++)
                    {
                        long row = (long)(y0 + y) * p.Width + x0;
                        for (int x = 0; x < p.PieceColumns(c); x++)
                            count[row + x]++;
                    }
                }
            long bad = 0;
            for (long i = 0; i < count.LongLength; i++)
                if (count[i] != 1) bad++;
            Check(bad == 0, "pixel coverage " + p.Width + "x" + p.Height + " at " + p.Scale + "%: " + bad + " pixels not covered exactly once");
            pixels += count.LongLength;
        }
        Console.WriteLine("pixel coverage: " + plans.Count + " pictures, " + pixels / 1000000 + " Mpx, every pixel once");
    }

    // ---------------------------------------------------------------- orientation

    private static byte Scene(int x, int y, int ch)
    {
        // something with structure in both directions, not periodic in 37 rows
        int v = (x * 3 + y * y * 7 + ch * 59 + ((x / 13) ^ (y / 11)) * 17) & 255;
        return (byte)v;
    }

    private static void Orientation()
    {
        const int w = 96, h = 128, k = 37, top = 500;
        foreach (bool bottomUp in new[] { true, false })
        {
            byte[] a = new byte[w * h * 4], b = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int row = bottomUp ? h - 1 - y : y;
                    for (int ch = 0; ch < 3; ch++)
                    {
                        a[(row * w + x) * 4 + ch] = Scene(x, top + y, ch);
                        // camera k rows higher: picture row y shows what was at y - k
                        b[(row * w + x) * 4 + ch] = Scene(x, top + y - k, ch);
                    }
                    a[(row * w + x) * 4 + 3] = b[(row * w + x) * 4 + 3] = 255;
                }
            double up, down;
            fixed (byte* pa = a, pb = b) MapImagePlan.ShiftDifference(pa, pb, w, h, k, out up, out down);
            Check(bottomUp ? up == 0 && down > 8 : down == 0 && up > 8, "orientation " + (bottomUp ? "bottom-up" : "top-down") + ": " + up + " / " + down);
        }
        byte[] flat = new byte[w * h * 4];
        for (int i = 0; i < flat.Length; i++) flat[i] = (byte)(i % 4 == 3 ? 255 : 90);
        double u2, d2;
        fixed (byte* pf = flat) MapImagePlan.ShiftDifference(pf, pf, w, h, k, out u2, out d2);
        Check(u2 == 0 && d2 == 0, "orientation of one colour is undecided (both 0)");
        // the content row finder: zero rows on top, then content (bottom-up and top-down read-back)
        MapImagePlan p = new MapImagePlan(0, 5, 0, 5, 100, 256, 16);
        int ow = p.PieceWidth, oh = p.PieceHeight;
        foreach (bool bottomUp in new[] { true, false })
            foreach (int first in new[] { 0, 3, p.BandRows(0) - 1, p.BandRows(0) })
            {
                byte[] piece = new byte[ow * oh * 4];
                for (int y = 0; y < oh; y++)
                    for (int x = 0; x < ow; x++)
                    {
                        int row = bottomUp ? oh - 1 - y : y;
                        bool inPicture = x < p.PieceColumns(0) && y < p.BandRows(0);
                        // outside the picture: junk the finder must not look at; inside: black but alpha from the first row
                        piece[(row * ow + x) * 4 + 3] = (byte)(!inPicture ? 77 : y >= first && x == p.PieceColumns(0) - 1 ? 1 : 0);
                    }
                int found;
                fixed (byte* pp = piece) found = p.FirstContentRow(pp, ow, oh, bottomUp, 0, 0);
                Check(found == first, "first content row " + first + (bottomUp ? " bottom-up" : " top-down") + ": found " + found);
            }
    }

    // ---------------------------------------------------------------- simulated GPU, the world as the ground truth
    //
    // The checks above compare the assembled picture with a pattern defined in picture coordinates, so they cannot see a
    // camera that looks at the wrong place of the world, a piece that is flipped against its neighbours, or a halving
    // that mixes pixels of two pieces. Here the ground truth is the world: a scene defined in world units (point-sampled
    // texels on the tiles' half-texel grid in y and on the objects' whole-texel grid, an empty margin above a sloped
    // line). Every piece is "rendered" from the plan's camera position and orthographic size in float32, as the vertex
    // stage gets them, halved like the export's bilinear blits, stored in either row order and channel order, and then
    // run through the export's own steps: the orientation test on the middle piece, the top cut over the margin bands
    // and the band assembly. The result must equal, byte for byte, the picture computed directly from world coordinates
    // in double (pixel centre = Left + (x + 0.5) / 64, Top - (y + 0.5) / 64).
    // A model, not the GPU: it proves the arithmetic and the order of the pieces, not Unity's rasteriser.

    private static double simTop0, simSlope;

    /// <summary>RGBA (r in the low byte) of the scene at a world point; 0 above the content line.</summary>
    private static uint SimColour(double wx, double wy)
    {
        if (wy >= simTop0 - simSlope * wx)
            return 0;
        int region = ((int)Math.Floor(wx / 3.0) + (int)Math.Floor(wy / 2.0)) & 1;
        long tx = (long)Math.Floor(wx * 64);
        long ty = region == 0 ? (long)Math.Floor(wy * 64 - 0.5) : (long)Math.Floor(wy * 64);   // tiles : objects
        uint h = (uint)(tx * 73856093L) ^ (uint)(ty * 19349663L) ^ (uint)(region * 83492791);
        h ^= h >> 13;
        h *= 0x5bd1e995;
        h ^= h >> 15;
        return (h & 0x00FFFFFFu) | 0xFF000000u;
    }

    /// <summary>One bilinear halving of a top-down RGBA picture (the mean of 2 x 2, rounded).</summary>
    private static uint[] SimHalve(uint[] src, int w, int h)
    {
        uint[] dst = new uint[(w / 2) * (h / 2)];
        for (int y = 0; y < h / 2; y++)
            for (int x = 0; x < w / 2; x++)
            {
                uint a = src[(2 * y) * w + 2 * x], b = src[(2 * y) * w + 2 * x + 1], c = src[(2 * y + 1) * w + 2 * x], d = src[(2 * y + 1) * w + 2 * x + 1];
                uint o = 0;
                for (int s = 0; s < 32; s += 8)
                    o |= ((((a >> s) & 255) + ((b >> s) & 255) + ((c >> s) & 255) + ((d >> s) & 255) + 2) >> 2) << s;
                dst[y * (w / 2) + x] = o;
            }
        return dst;
    }

    /// <summary>A piece as the export reads it back: camera at (camX, camY), in float32, halved to the output size.</summary>
    private static void SimRender(MapImagePlan p, double camX, double camY, bool bottomUp, bool bgra, byte[] dst)
    {
        int pw = p.PieceWidth, ph = p.PieceHeight;
        float cx = (float)camX, cy = (float)camY, size = p.OrthographicSize;
        float halfW = size * ((float)pw / ph);
        float left = cx - halfW, top = cy + size;
        uint[] pic = new uint[pw * ph];
        for (int j = 0; j < ph; j++)
        {
            float wy = top - (j + 0.5f) / 64f;
            for (int i = 0; i < pw; i++)
                pic[j * pw + i] = SimColour(left + (i + 0.5f) / 64f, wy);
        }
        int w = pw, h = ph;
        while (w > pw / p.Factor)
        {
            pic = SimHalve(pic, w, h);
            w /= 2;
            h /= 2;
        }
        for (int j = 0; j < h; j++)
        {
            int row = bottomUp ? h - 1 - j : j;
            for (int i = 0; i < w; i++)
            {
                uint c = pic[j * w + i];
                int o = (row * w + i) * 4;
                dst[o + (bgra ? 2 : 0)] = (byte)c;
                dst[o + 1] = (byte)(c >> 8);
                dst[o + (bgra ? 0 : 2)] = (byte)(c >> 16);
                dst[o + 3] = (byte)(c >> 24);
            }
        }
    }

    private static void SimExport(string name, double l, double r, double b, double t, int sc, int max, bool bottomUp, bool bgra,
        double top0, double slope)
    {
        simTop0 = top0;
        simSlope = slope;
        MapImagePlan p = new MapImagePlan(l, r, b, t, sc, max);
        int ow = p.PieceWidth / p.Factor, oh = p.PieceHeight / p.Factor;
        byte[] a = new byte[ow * oh * 4], piece = new byte[ow * oh * 4];

        // the orientation test of MapExport.Orientation, on the real camera positions
        MapImagePiece mid = MapImageLayout.Middle(p);
        SimRender(p, mid.CamX, mid.CamY, bottomUp, bgra, a);
        SimRender(p, mid.CamX, mid.CamY + 37 * p.Factor / (double)MapImagePlan.PixelsPerUnit, bottomUp, bgra, piece);
        double up, down;
        fixed (byte* pa = a, pp = piece) MapImagePlan.ShiftDifference(pa, pp, ow, oh, 37, out up, out down);
        int decided = up * 8 < down && up < 2 ? 1 : down * 8 < up && down < 2 ? 0 : -1;
        Check(decided == (bottomUp ? 1 : 0) && (bottomUp ? up : down) == 0,
            name + ": orientation decided " + decided + " (difference bottom-up " + up + ", top-down " + down + ")");

        // the top cut of MapExport.Run step 4
        int cut = 0;
        int margin = MapImageLayout.MarginBands(p);
        bool found = false;
        for (int band = 0; band < margin && !found; band++)
        {
            int least = p.BandRows(band);
            for (int c = 0; c < p.Columns; c++)
            {
                MapImagePiece pc = p.Piece(band, c);
                SimRender(p, pc.CamX, pc.CamY, bottomUp, bgra, piece);
                fixed (byte* pp = piece) least = Math.Min(least, p.FirstContentRow(pp, ow, oh, bottomUp, band, c));
            }
            if (least < p.BandRows(band))
            {
                cut = band * p.RowsPerBand + least;
                found = true;
            }
        }

        // the bands of MapExport.Run step 6, collected instead of written
        MapImageBands bands = new MapImageBands(p, cut, p.Width * 3 * 7);
        int stride = p.Width * 3;
        byte[] picture = new byte[(long)stride * bands.Height];
        int at = 0;
        for (int band = bands.FirstBand; band < p.Bands; band++)
        {
            bands.Begin(band);
            for (int c = 0; c < p.Columns; c++)
            {
                MapImagePiece pc = p.Piece(band, c);
                SimRender(p, pc.CamX, pc.CamY, bottomUp, bgra, piece);
                fixed (byte* pp = piece) bands.Copy(pp, ow, oh, bottomUp, bgra, c);
            }
            while (bands.Pending)
                bands.FeedOne(delegate { return new byte[bands.ChunkRows * stride]; },
                    delegate (byte[] buf, int rows) { Buffer.BlockCopy(buf, 0, picture, at, rows * stride); at += rows * stride; });
        }
        Check(at == picture.Length, name + ": rows handed over " + at / stride + " of " + bands.Height);

        // the truth: every output pixel from world coordinates in double, halved the same way
        int f = p.Factor, rw = p.RenderWidth;
        long bad = 0, content = 0;
        int firstContent = -1;
        uint[] block = new uint[rw * f];
        for (int y = 0; y < p.Height; y++)
        {
            for (int v = 0; v < f; v++)
            {
                double wy = p.Top - (y * f + v + 0.5) / MapImagePlan.PixelsPerUnit;
                for (int x = 0; x < rw; x++)
                    block[v * rw + x] = SimColour(p.Left + (x + 0.5) / MapImagePlan.PixelsPerUnit, wy);
            }
            uint[] row = block;
            int w = rw, h = f;
            while (h > 1)
            {
                row = SimHalve(row, w, h);
                w /= 2;
                h /= 2;
            }
            for (int x = 0; x < p.Width; x++)
            {
                uint c = row[x];
                if (c != 0 && firstContent < 0)
                    firstContent = y;
                if (c != 0)
                    content++;
                if (y < cut)
                {
                    if (c != 0) bad++;                 // the cut removed something that is there
                    continue;
                }
                long o = (long)(y - cut) * stride + x * 3;
                if (picture[o] != (byte)c || picture[o + 1] != (byte)(c >> 8) || picture[o + 2] != (byte)(c >> 16))
                    bad++;
            }
        }
        Check(bad == 0, name + ": " + bad + " pixels differ from the world");
        Check(found ? cut == firstContent : firstContent >= margin * p.RowsPerBand || firstContent < 0,
            name + ": cut " + cut + " (found " + found + "), first row with content " + firstContent);
        Check(content > 0, name + ": the scene shows something");
        Console.WriteLine("  sim " + name + ": " + p.Width + "x" + p.Height + " at " + sc + " %, pieces " + p.PieceWidth + "x" + p.PieceHeight + " (" +
            p.Columns + " x " + p.Bands + "), cut " + cut + ", orientation " + up.ToString("0.0") + "/" + down.ToString("0.0") + ", " + bad + " bad");
    }

    private static void Simulated()
    {
        double l, r, b, t, gl, gr, gb, gt;
        // a whole 160 map: every scale, both row orders and channel orders, small pieces (GPU limit 2048) so that many
        // pieces, bands, last columns and last bands meet; the content line slopes, so the first content row lies in a
        // later column and not on a band boundary
        MapImagePlan.MapGround(160, out gl, out gr, out gb, out gt);
        MapImageLayout.World(160, 0, 0, false, 100, out l, out r, out b, out t);
        SimExport("160@100", l, r, b, t, 100, 2048, true, false, gt + 10.3, -0.031);
        MapImageLayout.World(160, 0, 0, false, 50, out l, out r, out b, out t);
        SimExport("160@50", l, r, b, t, 50, 2048, false, true, gt + 7.9, 0.017);
        MapImageLayout.World(160, 0, 0, false, 25, out l, out r, out b, out t);
        SimExport("160@25", l, r, b, t, 25, 2048, true, true, gt + 11.1, 0.05);
        // the far corners of a 1200 map: largest coordinates (float precision) and negative x (Math.Floor of negatives)
        MapImagePlan.MapGround(1200, out gl, out gr, out gb, out gt);
        SimExport("1200 top right@100", gr - 30, gr + 4, gt - 20, gt + 32, 100, 2048, false, false, gt + 12.6, 0.0);
        SimExport("1200 top right@25", gr - 30, gr + 4, gt - 20, gt + 32, 25, 16384, true, false, gt + 12.6, 0.0);
        SimExport("1200 bottom left@50", gl - 4, gl + 30, gb - 4, gb + 20, 50, 2048, true, true, gt, 0.0);
        // the 1200 test piece at 25 % (its real geometry, no cut)
        MapImageLayout.World(1200, 0, 0, true, 25, out l, out r, out b, out t);
        SimExport("1200 test piece@25 (rows 0..63)", l, r, t - 1, t, 25, 16384, true, false, gt + 50, 0.0);
    }

    // ---------------------------------------------------------------- a full disk (review attack)

    /// <summary>A file that takes `room` bytes and then fails like a full disk.</summary>
    private sealed class FullDisk : Stream
    {
        private long room;
        public FullDisk(long room) { this.room = room; }
        public override bool CanRead { get { return false; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanWrite { get { return true; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
        public override void SetLength(long value) { throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count > room) throw new IOException("There is not enough space on the disk.");
            room -= count;
        }
    }

    /// <summary>
    /// What the export's waiting loops rely on when the disk fills up in the middle of the picture: the writer reports
    /// Failed, WouldBlock turns false (so the band loop goes on to Enqueue, which throws), Finish throws at once instead
    /// of waiting, and Dispose returns.
    /// </summary>
    private static void DiskFull()
    {
        const int w = 3000, h = 4000, rows = 50;
        System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        PngBandWriter png = new PngBandWriter(new FullDisk(2 << 20), w, h, 3, false, rows, 2, 4);
        Random rnd = new Random(3);
        bool threw = false;
        int fed = 0;
        try
        {
            for (; fed < h; fed += rows)
            {
                // the export's band loop: wait while WouldBlock, then hand over (noise, so it does not compress away)
                while (png.WouldBlock && clock.Elapsed.TotalSeconds < 20)
                    System.Threading.Thread.Sleep(1);
                byte[] buf = png.TakeBuffer();
                rnd.NextBytes(buf);
                png.Enqueue(buf, rows);
            }
        }
        catch (IOException)
        {
            threw = true;
        }
        Check(threw && fed < h, "full disk: Enqueue throws the writer's error (" + fed + " rows handed over)");
        Check(png.Failed && !png.WouldBlock, "full disk: Failed set, WouldBlock off");
        bool finishThrew = false;
        System.Diagnostics.Stopwatch f = System.Diagnostics.Stopwatch.StartNew();
        try { png.Finish(); }
        catch (IOException) { finishThrew = true; }
        catch (InvalidOperationException) { finishThrew = true; }
        Check(finishThrew && f.Elapsed.TotalSeconds < 1, "full disk: Finish throws at once (" + f.Elapsed.TotalMilliseconds.ToString("0") + " ms)");
        png.Dispose();
        Check(clock.Elapsed.TotalSeconds < 20, "full disk: no wait for ever");
        Console.WriteLine("full disk: stopped after " + fed + " rows, " + clock.Elapsed.TotalMilliseconds.ToString("0") + " ms");
    }

    /// <summary>A drive that stops answering: Write blocks (until the test lets it go) once `room` bytes are in.</summary>
    private sealed class StuckDrive : Stream
    {
        private long room;
        public readonly System.Threading.ManualResetEventSlim Release = new System.Threading.ManualResetEventSlim(false);
        public volatile bool Stuck, Closed;
        public StuckDrive(long room) { this.room = room; }
        public override bool CanRead { get { return false; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanWrite { get { return true; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
        public override void SetLength(long value) { throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count > room)
            {
                Stuck = true;
                Release.Wait();
                throw new IOException("The specified network name is no longer available.");
            }
            room -= count;
        }
        protected override void Dispose(bool disposing) { Closed = true; base.Dispose(disposing); }
    }

    /// <summary>
    /// What the export's waiting loops (MapExport.Run, steps 6 and 8) rely on when the target drive stops answering in
    /// the middle of the picture (network drive gone, USB drive asleep): no error ever comes, WouldBlock stays on, no
    /// row reaches the file any more. The export's WriterWatch must see "no progress" (here after 0.5 s instead of 60),
    /// and the clean-up (PngBandWriter.Dispose, run by the export's finally on the game's main thread) must give the
    /// game back within its 10 s bound although a worker is still stuck in Write. Without these the game would stay
    /// held (timeScale 0, no input) for as long as the drive does not answer.
    /// </summary>
    private static void HungDrive()
    {
        const int w = 3000, h = 4000, rows = 50;
        StuckDrive drive = new StuckDrive(2 << 20);
        PngBandWriter png = new PngBandWriter(drive, w, h, 3, false, rows, 2, 4);
        Random rnd = new Random(5);
        System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        bool watchFired = false;
        int fed = 0;
        long lastRows = -1;
        System.Diagnostics.Stopwatch since = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            for (; fed < h && clock.Elapsed.TotalSeconds < 30; fed += rows)
            {
                // the export's band loop: WriterWatch.Begin, then wait frame by frame while WouldBlock, checking the watch
                lastRows = -1;
                while (png.WouldBlock)
                {
                    long now = png.RowsWritten;
                    if (now != lastRows)
                    {
                        lastRows = now;
                        since.Reset();
                        since.Start();
                    }
                    else if (since.Elapsed.TotalSeconds > 0.5)
                        throw new IOException("the file is not being written: no progress (" + now + " rows in the file)");
                    System.Threading.Thread.Sleep(5);
                }
                byte[] buf = png.TakeBuffer();
                rnd.NextBytes(buf);
                png.Enqueue(buf, rows);
            }
        }
        catch (IOException)
        {
            watchFired = true;
        }
        Check(watchFired && drive.Stuck && fed < h, "stuck drive: the watch stops the export (" + fed + " rows handed over)");
        Check(!png.Failed && png.WouldBlock, "stuck drive: no error from the writer, WouldBlock stays on (the watch is the only way out)");
        // step 8's rule: Finish only when every row is in the file or a worker failed; neither is true here
        Check(png.RowsWritten < h && !png.Failed, "stuck drive: step 8 would not call Finish (it would wait inside it)");
        System.Diagnostics.Stopwatch d = System.Diagnostics.Stopwatch.StartNew();
        png.Dispose();
        double secs = d.Elapsed.TotalSeconds;
        Check(secs < 11.0, "stuck drive: Dispose gives the game back within its bound (" + secs.ToString("0.0") + " s)");
        Check(drive.Closed && png.Failed, "stuck drive: the file is closed and the writer is marked failed");
        drive.Release.Set();                    // let the stuck worker end (a background thread in the game)
        Console.WriteLine("stuck drive: watch after " + fed + " rows, Dispose " + secs.ToString("0.0") + " s");
    }

    // ---------------------------------------------------------------- the runner's protocol

    /// <summary>What the model export did: restores, iterator steps, how it ended.</summary>
    private sealed class ModelRun
    {
        public int Restores, Holds, Steps;
        public bool Abort, FileOpen, FileRemoved;
        public int ThrowAt = -1;
    }

    private static IEnumerator<object> ModelEscape(ModelRun m, int holdFrames)
    {
        // MapExport.StopAfterEscape: waits while the key is held, then throws
        for (int i = 0; i < holdFrames; i++)
            yield return null;
        throw new OperationCanceledException("stopped with Escape");
    }

    /// <summary>
    /// The shape of MapExport.Run: one try/finally, yields inside nested waiting loops (the hold, the pieces, the
    /// Escape wait), errors as exceptions; the finally closes the file and restores the game.
    /// </summary>
    private static IEnumerator<object> ModelExport(ModelRun m, int escapeHold)
    {
        bool fileOpen = false;
        try
        {
            m.Holds++;
            for (int step = 0; step < 12; step++)
            {
                m.Steps++;
                if (m.ThrowAt == step)
                    throw new InvalidOperationException("failure at step " + step);
                if (m.Abort)
                {
                    IEnumerator<object> stop = ModelEscape(m, escapeHold);
                    while (stop.MoveNext()) yield return stop.Current;
                }
                if (step == 4)
                {
                    fileOpen = true;
                    m.FileOpen = true;
                }
                yield return step;
            }
        }
        finally
        {
            if (fileOpen)
                m.FileRemoved = true;           // PngBandWriter.Dispose deletes the .part file
            m.Restores++;                       // ExportHold.Restore
        }
    }

    /// <summary>MapImageRunner.Drive and StopWork, step for step; stopAt = the yield after which the runner is destroyed.</summary>
    private static Exception ModelDrive(IEnumerator<object> work, ModelRun m, int stopAt, int abortAt)
    {
        Exception error = null;
        int yields = 0;
        while (work != null)
        {
            try
            {
                if (!work.MoveNext())
                    break;
            }
            catch (Exception e)
            {
                error = e;
                break;
            }
            yields++;
            if (yields == abortAt)
                m.Abort = true;                 // MapImageRunner.Update: Escape pressed
            if (yields == stopAt)
            {
                // OnDestroy / OnApplicationQuit: StopWork, the coroutine never resumes
                work.Dispose();
                return new ObjectDisposedException("runner");
            }
        }
        work.Dispose();                         // StopWork after the loop
        return error;
    }

    /// <summary>
    /// The claim the whole fail-safe rests on: whatever way the export ends (finished, an error at any step, Escape at any
    /// frame including while it waits for the key to be let go, the runner destroyed at any frame, the game quitting),
    /// the export's finally runs exactly once, and the file is removed whenever it was opened and not finished. This is
    /// a model with the same shape as MapExport.Run and MapImageRunner.Drive (C# iterator semantics, not Unity).
    /// </summary>
    private static void DriverProtocol()
    {
        int cases = 0;
        // finished
        ModelRun ok = new ModelRun();
        Check(ModelDrive(ModelExport(ok, 2), ok, -1, -1) == null && ok.Restores == 1 && ok.Steps == 12, "protocol: finished, one restore");
        cases++;
        for (int k = 0; k < 12; k++)
        {
            ModelRun m = new ModelRun { ThrowAt = k };
            Exception e = ModelDrive(ModelExport(m, 2), m, -1, -1);
            Check(e is InvalidOperationException && m.Restores == 1, "protocol: error at step " + k + ", one restore");
            Check(m.FileOpen == m.FileRemoved, "protocol: error at step " + k + ", file removed if opened");
            cases++;
        }
        for (int a = 1; a <= 14; a++)
        {
            for (int hold = 0; hold <= 3; hold++)
            {
                ModelRun m = new ModelRun();
                Exception e = ModelDrive(ModelExport(m, hold), m, -1, a);
                bool aborted = e is OperationCanceledException;
                Check(m.Restores == 1, "protocol: Escape after yield " + a + " (held " + hold + " frames), one restore");
                Check(aborted || (a >= 12 && e == null), "protocol: Escape after yield " + a + " ends the export (" + (e != null ? e.GetType().Name : "none") + ")");
                Check(m.FileOpen == m.FileRemoved || e == null, "protocol: Escape after yield " + a + ", file removed if opened");
                cases++;
            }
        }
        for (int s = 1; s <= 20; s++)
        {
            for (int a = -1; a <= 6; a += 7)
            {
                ModelRun m = new ModelRun();
                ModelDrive(ModelExport(m, 3), m, s, a);
                Check(m.Restores == 1, "protocol: runner destroyed after yield " + s + (a > 0 ? " while waiting for Escape" : "") + ", one restore");
                Check(m.FileOpen == m.FileRemoved || m.Steps == 12, "protocol: runner destroyed after yield " + s + ", file removed if opened");
                cases++;
            }
        }
        // Restore twice (Dispose after the iterator already ended) must not restore again
        ModelRun twice = new ModelRun();
        IEnumerator<object> it = ModelExport(twice, 0);
        while (it.MoveNext()) { }
        it.Dispose();
        it.Dispose();
        Check(twice.Restores == 1, "protocol: Dispose after the end restores nothing more");
        Console.WriteLine("protocol: " + (cases + 1) + " ways to end an export, each restored exactly once");
    }

    // ---------------------------------------------------------------- names

    private static void Names()
    {
        DateTime when = new DateTime(2026, 12, 6, 21, 5, 9);
        Check(MapImageNames.FileName("Dark Forest.map", 400, when, "") == "Dark Forest_400_2026-12-06_21-05-09.png", "name of a map file");
        Check(MapImageNames.FileName("Meine Burg.SAV", 1200, when, "_test") == "Meine Burg_1200_2026-12-06_21-05-09_test.png", "name of a save, test suffix");
        Check(MapImageNames.FileName("a/b:c?*<>|\"d\t", 160, when, "") == "a_b_c______d_160_2026-12-06_21-05-09.png",
              "bad characters: " + MapImageNames.FileName("a/b:c?*<>|\"d\t", 160, when, ""));
        Check(MapImageNames.FileName("", 400, when, "") == "map_400_2026-12-06_21-05-09.png", "empty name");
        Check(MapImageNames.FileName(null, 400, when, "") == "map_400_2026-12-06_21-05-09.png", "no name");
        Check(MapImageNames.FileName(" ... ", 400, when, "") == "map_400_2026-12-06_21-05-09.png", "dots only");
        Check(MapImageNames.FileName("con", 400, when, "") == "_con_400_2026-12-06_21-05-09.png", "device name");
        Check(MapImageNames.FileName("COM1", 400, when, "") == "_COM1_400_2026-12-06_21-05-09.png", "device name COM1");
        Check(MapImageNames.FileName("COMMON", 400, when, "") == "COMMON_400_2026-12-06_21-05-09.png", "not a device name");
        Check(MapImageNames.FileName("Burg.", 400, when, "") == "Burg_400_2026-12-06_21-05-09.png", "trailing dot");
        string longName = MapImageNames.FileName(new string('x', 200), 400, when, "");
        Check(longName.Length == 80 + "_400_2026-12-06_21-05-09.png".Length, "long name cut to 80");
        Check(MapImageNames.FileName("Bodiam Ä ü ß", 400, when, "") == "Bodiam Ä ü ß_400_2026-12-06_21-05-09.png", "umlauts kept");
        foreach (char c in Path.GetInvalidFileNameChars())
            Check(MapImageNames.FileName("a" + c + "b", 400, when, "").IndexOf(c) < 0, "invalid char " + (int)c + " removed");

        string save = @"C:\Users\someone\AppData\LocalLow\Firefly Studios\Stronghold Definitive Edition";
        Check(MapImageNames.Folder("", save) == save + @"\MapImages", "default folder: " + MapImageNames.Folder("", save));
        Check(MapImageNames.Folder("   ", save) == save + @"\MapImages", "blank folder");
        Check(MapImageNames.Folder(@"D:\Pictures\Maps", save) == @"D:\Pictures\Maps", "absolute folder");
        Check(MapImageNames.Folder("\"D:\\Pictures\\Maps\"", save) == @"D:\Pictures\Maps", "quoted folder");
        Check(MapImageNames.Folder("Bilder", save) == save + @"\Bilder", "relative folder");
        Check(MapImageNames.Folder(@"..\Bilder", save) == Path.GetFullPath(save + @"\..\Bilder"), "relative folder upwards");
        string temp = Environment.GetEnvironmentVariable("TEMP");
        if (!string.IsNullOrEmpty(temp))
            Check(MapImageNames.Folder(@"%TEMP%\x", save) == Path.GetFullPath(temp + @"\x"), "environment variable");

        HashSet<string> files = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"D:\p\m_400_t.png", @"D:\p\m_400_t_2.png.part" };
        Check(MapImageNames.Unique(@"D:\p", "m_400_t.png", files.Contains) == @"D:\p\m_400_t_3.png", "unique name skips files and part files");
        Check(MapImageNames.Unique(@"D:\p", "n.png", files.Contains) == @"D:\p\n.png", "free name kept");
        Check(MapImageNames.EstimateBytes(38976, 21521) > 1500L << 20, "space estimate above the measured 1.5 GB of a 1200 map");
    }

    // ---------------------------------------------------------------- assembly through the PNG writer

    // the pattern of the test pictures at picture pixel (x, y) before the cut; rows above "first" are empty (0)
    internal static byte Pattern(int x, int y, int ch)
    {
        return (byte)((x * 7 + y * 13 + ch * 101 + (x >> 8) * 3 + (y >> 8) * 5) & 255);
    }

    private static void Assembly(string outDir, StreamWriter manifest)
    {
        int n = 0;
        // small pictures, many pieces and bands, every layout
        foreach (int sc in Scales)
            foreach (bool bottomUp in new[] { true, false })
                foreach (bool bgra in new[] { false, true })
                    foreach (int first in new[] { 0, 5, 16, 37 })
                    {
                        MapImagePlan p = new MapImagePlan(-10.3, 37.9, 3.1, 29.7, sc, 256, 16);
                        Write(outDir, manifest, "small_" + n++, p, bottomUp, bgra, first, 2, p.Width * 3 * 5);
                    }
        // the real geometry of a few maps (whole map), with the empty top as the GPU leaves it
        foreach (int[] m in new[] { new[] { 160, 100 }, new[] { 400, 25 }, new[] { 400, 50 }, new[] { 1200, 25 } })
        {
            double l, r, b, t;
            MapImageLayout.World(m[0], 0, 0, false, m[1], out l, out r, out b, out t);
            MapImagePlan p = new MapImagePlan(l, r, b, t, m[1], 16384);
            // the map starts below the margin: ~ the 32 margin units minus the tallest sprites
            int first = (int)(20 * 64 / p.Factor);
            Write(outDir, manifest, "map" + m[0] + "_" + m[1], p, true, false, first, 4, 8 << 20);
        }
        // a test piece of a 1200 map at 100 %: no cut
        {
            double l, r, b, t;
            MapImageLayout.World(1200, 0, 0, true, 100, out l, out r, out b, out t);
            MapImagePlan p = new MapImagePlan(l, r, b, t, 100, 16384);
            Write(outDir, manifest, "test1200_100", p, true, true, 0, 4, 8 << 20);
        }
        Console.WriteLine("assembly: " + (n + 5) + " pictures written to " + outDir);
    }

    private static void Write(string outDir, StreamWriter manifest, string name, MapImagePlan p, bool bottomUp, bool bgra, int first, int workers, int chunkBytes)
    {
        int ow = p.PieceWidth / p.Factor, oh = p.PieceHeight / p.Factor;
        byte[] piece = new byte[ow * oh * 4];
        int r = bgra ? 2 : 0, bl = bgra ? 0 : 2;
        // the export's top cut: render the margin bands, find the first row with anything in it
        int cut = 0;
        bool found = false;
        int margin = first == 0 && name.StartsWith("test") ? 0 : Math.Max(MapImageLayout.MarginBands(p), first / p.RowsPerBand + 1);
        for (int band = 0; band < margin && band < p.Bands && !found; band++)
        {
            int least = p.BandRows(band);
            for (int c = 0; c < p.Columns; c++)
            {
                Fill(piece, p, band, c, bottomUp, r, bl, first);
                fixed (byte* pp = piece) least = Math.Min(least, p.FirstContentRow(pp, ow, oh, bottomUp, band, c));
            }
            if (least < p.BandRows(band))
            {
                cut = band * p.RowsPerBand + least;
                found = true;
            }
        }
        Check(cut == first, name + ": cut " + cut + ", expected " + first);
        MapImageBands bands = new MapImageBands(p, cut, chunkBytes);
        string path = Path.Combine(outDir, name + ".png");
        long fed = 0;
        using (PngBandWriter png = new PngBandWriter(path, p.Width, bands.Height, 3, bands.ChunkRows, workers, workers + 2))
        {
            for (int band = bands.FirstBand; band < p.Bands; band++)
            {
                bands.Begin(band);
                for (int c = 0; c < p.Columns; c++)
                {
                    Fill(piece, p, band, c, bottomUp, r, bl, first);
                    fixed (byte* pp = piece) bands.Copy(pp, ow, oh, bottomUp, bgra, c);
                }
                while (bands.Pending)
                    bands.FeedOne(png.TakeBuffer, delegate (byte[] a, int rows) { fed += rows; png.Enqueue(a, rows); });
            }
            png.Finish();
        }
        Check(fed == p.Height - cut, name + ": rows handed over " + fed + " of " + (p.Height - cut));
        Check(File.Exists(path) && !File.Exists(path + ".part"), name + ": file finished");
        manifest.WriteLine(name + ".png " + p.Width + " " + (p.Height - cut) + " " + cut + " " + first);
    }

    /// <summary>What the GPU read-back of piece (band, c) would hold: the pattern inside the picture, empty above row first, junk outside.</summary>
    private static void Fill(byte[] piece, MapImagePlan p, int band, int c, bool bottomUp, int r, int bl, int first)
    {
        int ow = p.PieceWidth / p.Factor, oh = p.PieceHeight / p.Factor;
        int x0 = c * ow, y0 = band * p.RowsPerBand;
        for (int y = 0; y < oh; y++)
        {
            int row = bottomUp ? oh - 1 - y : y;
            int py = y0 + y;
            for (int x = 0; x < ow; x++)
            {
                int px = x0 + x, s = (row * ow + x) * 4;
                if (px >= p.Width || py >= p.Height)
                {
                    piece[s] = piece[s + 1] = piece[s + 2] = piece[s + 3] = 0xA5;      // outside the picture
                }
                else if (py < first)
                {
                    piece[s] = piece[s + 1] = piece[s + 2] = piece[s + 3] = 0;         // empty margin
                }
                else
                {
                    piece[s + r] = Pattern(px, py, 0);
                    piece[s + 1] = Pattern(px, py, 1);
                    piece[s + bl] = Pattern(px, py, 2);
                    piece[s + 3] = 255;
                }
            }
        }
    }
}
