using System;
using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Tilemaps;

namespace BigMapMod
{
    /// <summary>
    /// The map image export: the whole map that is open right now (map editor or a running single player game,
    /// normal or big map) as one PNG, pixel for pixel as the game draws it at scale 1.0 (a tile is 64 x 32 pixels),
    /// or at 50 or 25 percent.
    ///
    /// How: ExportHold brings the game into a state in which the engine and Unity hold the whole map (every row and
    /// object container shown through the game's own filter methods, every object delivered by the engine) and holds
    /// it still. A capture camera (MapImageCapture) renders the world piece by piece into a render texture; the
    /// pieces of one band (a row of pieces) are read back into one RGB band (MapImageBands) and handed in chunks to
    /// the streaming PNG writer (PngBandWriter), which compresses on worker threads. The picture is far larger than
    /// any texture, so it never exists in one piece in memory. Afterwards everything is put back.
    ///
    /// The checks that guard against a wrong picture: the Grid is where the camera maths expects it, the middle of
    /// the map renders as more than one colour, the read-back rows' order is measured (not assumed), every piece
    /// over the ground has content, and the middle piece is rendered again at the end to see whether anything moved.
    /// Any failed check stops the export, the unfinished file is removed and the game is restored.
    /// </summary>
    internal static class MapExport
    {
        internal static ConfigEntry<int> Scale;
        internal static ConfigEntry<string> Folder;
        internal static ConfigEntry<bool> TestPiece;

        private const int ShiftRows = 37;               // orientation test: output rows the second render is moved by
        private const double FrameBudget = 0.15;        // seconds of export work per frame, so the progress keeps moving
        private const int ChunkBytes = 8 << 20;         // rows handed to the PNG writer at once

        /// <summary>Config and hooks. Called once from Plugin.Awake; never throws.</summary>
        public static void Init(ConfigFile cfg, ManualLogSource log)
        {
            try
            {
                Scale = cfg.Bind("MapImage", "Scale", 100,
                    new ConfigDescription("Size of the map picture (button \"Export map as picture\" in the game's menu, or the hotkey) in percent " +
                        "of the game's own scale. 100 = one tile is 64 x 32 pixels, as in the game at normal zoom: a 400 map becomes about " +
                        "13,000 x 7,000 pixels (about 150 MB), a 1200 map about 39,000 x 20,000 pixels (up to 1.5 GB, opened comfortably only by " +
                        "programs such as IrfanView 64-bit or GIMP). 50 and 25 make the picture 4 and 16 times smaller; 50 is recommended " +
                        "for maps of 800 and more.",
                        new AcceptableValueList<int>(100, 50, 25)));
                Folder = cfg.Bind("MapImage", "Folder", "",
                    "Folder for the map pictures. Empty = the folder \"MapImages\" next to the game's \"Maps\" folder (in the game's save " +
                    "folder). A relative path counts from that save folder.");
                TestPiece = cfg.Bind("MapImage", "TestPiece", false,
                    "For testing: export only the middle 4096 x 4096 pixels of the map. Quick, and the file is small enough to send.");
            }
            catch (Exception e)
            {
                log.LogError("Could not read the map image settings: " + e);
            }
            Harmony h = new Harmony("de.bigmapmod.mapimage");
            try
            {
                ExportHold.Hook(h);
            }
            catch (Exception e)
            {
                // the button and the hotkey stay; they tell the player that the export cannot run
                log.LogError("Could not install the map image export's game hooks, exports will be refused: " + e);
            }
            try
            {
                MapImageUi.Install(h, cfg);
            }
            catch (Exception e)
            {
                log.LogError("Could not install the map image button and hotkey: " + e);
            }
        }

        private static int ScalePercent()
        {
            int v = Scale != null ? Scale.Value : 100;
            return v == 50 || v == 25 ? v : 100;
        }

        private static void Log(string s)
        {
            Plugin.L.LogInfo(s);
        }

        private static string F(double v, string format)
        {
            return v.ToString(format, CultureInfo.InvariantCulture);
        }

        /// <summary>Name of the loaded map for the file name: the file the editor or the save came from, else the map's name.</summary>
        private static string MapLabel()
        {
            GameData g = GameData.Instance;
            string name = g != null ? g.currentFileName : null;
            if (string.IsNullOrEmpty(name) && g != null)
                name = g.currentMapName;
            if (string.IsNullOrEmpty(name))
                name = "unsaved map";
            // Not Path.GetFileName: in the game's Mono it throws for '"', '<', '>', '|' and control characters, which a
            // map's display name may hold (MapImageNames.FileName replaces them)
            name = name.Trim();
            return name.Substring(name.LastIndexOfAny(new[] { '\\', '/' }) + 1);
        }

        /// <summary>
        /// The whole export. Stepped by MapImageRunner; whatever it yields is passed on to Unity. Everything it
        /// changes is put back in the finally block, which runs on success, on an exception and on Dispose.
        /// (C# allows no yield inside a try with a catch: errors are exceptions that end the iterator.)
        /// </summary>
        internal static IEnumerator Run(MapImageJob job)
        {
            ExportHold.Session s = null;
            MapImageCapture cap = null;
            PngBandWriter png = null;
            Stopwatch total = Stopwatch.StartNew(), phase = Stopwatch.StartNew(), frame = new Stopwatch();
            double tHold = 0, tCheck = 0, tTop = 0, tBands = 0, tFinish = 0, tRender = 0, tCopy = 0;
            try
            {
                int scale = ScalePercent();
                bool test = TestPiece != null && TestPiece.Value;
                string label = MapLabel();
                string why;
                s = ExportHold.Begin(label, out why);
                if (s == null)
                    throw new MapImageRefused(why);
                job.Report(0.005f);

                // ---- 1. the whole map shown and held still
                while (!ExportHold.Step(s))
                {
                    if (job.AbortRequested)
                    {
                        IEnumerator stop = StopAfterEscape();
                        while (stop.MoveNext()) yield return stop.Current;
                    }
                    yield return null;
                }
                tHold = Lap(phase);
                job.Report(0.03f);

                // ---- 2. where the map lies in the world
                int size = s.Size;
                double dx, dy;
                GridOffset(size, out dx, out dy);
                double wl, wr, wb, wt;
                MapImageLayout.World(size, dx, dy, test, scale, out wl, out wr, out wb, out wt);
                double gl, gr, gb, gt;
                MapImagePlan.MapGround(size, out gl, out gr, out gb, out gt);
                gl += dx; gr += dx; gb += dy; gt += dy;
                MapImagePlan plan = new MapImagePlan(wl, wr, wb, wt, scale, SystemInfo.maxTextureSize);
                Log("map image: world x " + F(wl, "0.###") + ".." + F(wr, "0.###") + ", y " + F(wb, "0.###") + ".." + F(wt, "0.###") +
                    (test ? " (test piece: the middle " + MapImageLayout.TestPixels + " pixels)" : "") + "; picture " + plan.Width + "x" + plan.Height +
                    " at " + scale + " % (" + F(plan.Width * (double)plan.Height / 1e6, "0.0") + " Mpx), pieces " + plan.PieceWidth + "x" + plan.PieceHeight +
                    " rendered, " + plan.Columns + " x " + plan.Bands + " = " + plan.Columns * plan.Bands + " pieces, " + plan.RowsPerBand + " rows per band");

                // ---- 3. the capture camera and its self-check in the middle of the map
                cap = MapImageCapture.Create(Camera.main, plan, Log);
                cap.HideHelpers();
                int ow = cap.OutWidth, oh = cap.OutHeight;
                MapImagePiece mid = MapImageLayout.Middle(plan);
                yield return new WaitForEndOfFrame();
                cap.RenderNow(mid.CamX, mid.CamY);
                double share;
                bool uniform;
                cap.Stats(out share, out uniform);
                if (uniform)
                {
                    // Camera.Render of a disabled camera may do nothing in this pipeline: let the camera take part in
                    // one of the game's frames instead
                    Log("map image: Camera.Render gave one colour (" + AverageText(cap) + "), trying through the game's frames");
                    cap.Arm(mid.CamX, mid.CamY);
                    yield return new WaitForEndOfFrame();
                    cap.Collect();
                    cap.Stats(out share, out uniform);
                    if (uniform)
                        throw new InvalidOperationException("nothing was rendered: the middle of the map came out as one colour (" + AverageText(cap) + ")");
                    cap.FramePath = true;
                }
                byte[] first = cap.Snapshot();
                uint stillPrint = cap.Fingerprint();
                Log("map image: self-check piece " + mid.Band + "," + mid.Column + " at (" + F(mid.CamX, "0.###") + ", " + F(mid.CamY, "0.###") + "): " +
                    ow + "x" + oh + ", average colour " + AverageText(cap) + ", content " + F(share, "0.000") +
                    ", rendering " + (cap.FramePath ? "through the game's frames" : "with Camera.Render"));

                // Which way round are the read-back rows? The same piece again with the camera ShiftRows rows higher.
                double shiftY = mid.CamY + ShiftRows * plan.Factor / (double)MapImagePlan.PixelsPerUnit;
                if (cap.FramePath)
                {
                    cap.Arm(mid.CamX, shiftY);
                    yield return new WaitForEndOfFrame();
                    cap.Collect();
                }
                else
                    cap.RenderNow(mid.CamX, shiftY);
                Orientation(cap, first, ow, oh);
                first = null;
                tCheck = Lap(phase);
                job.Report(0.05f);

                // ---- 4. where the map starts: the empty part of the top margin is not written
                int cut = 0;
                if (!test)
                {
                    int margin = MapImageLayout.MarginBands(plan);
                    bool found = false;
                    for (int b = 0; b < margin && !found; b++)
                    {
                        int least = plan.BandRows(b);
                        for (int c = 0; c < plan.Columns; c++)
                        {
                            if (job.AbortRequested)
                            {
                                IEnumerator stop = StopAfterEscape();
                                while (stop.MoveNext()) yield return stop.Current;
                            }
                            ExportHold.Check(s);
                            MapImagePiece p = plan.Piece(b, c);
                            if (cap.FramePath)
                            {
                                cap.Arm(p.CamX, p.CamY);
                                yield return new WaitForEndOfFrame();
                                cap.Collect();
                            }
                            else
                            {
                                if (!frame.IsRunning || frame.Elapsed.TotalSeconds > FrameBudget)
                                {
                                    yield return new WaitForEndOfFrame();
                                    frame.Reset();
                                    frame.Start();
                                }
                                cap.RenderNow(p.CamX, p.CamY);
                            }
                            least = Math.Min(least, cap.FirstContentRow(b, c));
                        }
                        if (least < plan.BandRows(b))
                        {
                            cut = b * plan.RowsPerBand + least;
                            found = true;
                        }
                    }
                    if (found)
                        Log("map image: the map starts at picture row " + cut + " (" + margin + " margin bands looked at); the rows above are left out");
                    else
                        Log("map image: nothing found in the top " + margin + " bands; the picture keeps its whole top margin");
                }
                tTop = Lap(phase);
                job.Report(0.08f);

                // ---- 5. the file
                MapImageBands bands = new MapImageBands(plan, cut, ChunkBytes);
                string folder = MapImageNames.Folder(Folder != null ? Folder.Value : "", Application.persistentDataPath);
                Directory.CreateDirectory(folder);
                string path = MapImageNames.Unique(folder, MapImageNames.FileName(label, size, job.Started, test ? "_test" : ""), File.Exists);
                CheckSpace(folder, plan.Width, bands.Height);
                int workers = Math.Max(1, Math.Min(4, Environment.ProcessorCount - 2));
                job.OutputPath = path;
                png = new PngBandWriter(path, plan.Width, bands.Height, 3, bands.ChunkRows, workers, workers + 2);
                WriterWatch watch = new WriterWatch(png);
                png.AddText("Software", "BigMapMod map image export");
                png.AddText("Title", label);
                png.AddText("Comment", "map size " + size + ", scale " + scale + " %, world x " + F(plan.Left, "0.######") + ", top y " +
                    F(plan.Top - cut * plan.Factor / (double)MapImagePlan.PixelsPerUnit, "0.######") + ", " + MapImagePlan.PixelsPerUnit / plan.Factor + " pixels per unit");
                Log("map image: writing " + plan.Width + "x" + bands.Height + " to " + path + " (" + workers + " workers, chunks of " + bands.ChunkRows +
                    " rows, " + bands.Band.Length / 1048576 + " MB band buffer)");

                // ---- 6. the bands, top to bottom
                int bandCount = plan.Bands - bands.FirstBand;
                for (int b = bands.FirstBand; b < plan.Bands; b++)
                {
                    Stopwatch bandClock = Stopwatch.StartNew();
                    double render = 0, copy = 0;
                    bands.Begin(b);
                    for (int c = 0; c < plan.Columns; c++)
                    {
                        if (job.AbortRequested)
                        {
                            IEnumerator stop = StopAfterEscape();
                            while (stop.MoveNext()) yield return stop.Current;
                        }
                        ExportHold.Check(s);
                        MapImagePiece p = plan.Piece(b, c);
                        Stopwatch pc = Stopwatch.StartNew();
                        if (cap.FramePath)
                        {
                            cap.Arm(p.CamX, p.CamY);
                            yield return new WaitForEndOfFrame();
                            pc.Reset();
                            pc.Start();
                            cap.Collect();
                        }
                        else
                        {
                            if (!frame.IsRunning || frame.Elapsed.TotalSeconds > FrameBudget)
                            {
                                job.Report(0.08f + 0.89f * ((b - bands.FirstBand) + c / (float)plan.Columns) / bandCount);
                                yield return new WaitForEndOfFrame();
                                frame.Reset();
                                frame.Start();
                                pc.Reset();
                                pc.Start();
                            }
                            cap.RenderNow(p.CamX, p.CamY);
                        }
                        render += Lap(pc);
                        CheckPiece(cap, plan, p, gl, gr, gb, gt);
                        cap.CopyTo(bands, c);
                        copy += Lap(pc);
                    }
                    while (bands.Pending)
                    {
                        // the writer's threads are behind: wait frame by frame, but not for ever (a drive that stopped
                        // answering) and not past Escape, because the game stands still meanwhile
                        watch.Begin();
                        while (png.WouldBlock)
                        {
                            if (job.AbortRequested)
                            {
                                IEnumerator stop = StopAfterEscape();
                                while (stop.MoveNext()) yield return stop.Current;
                            }
                            watch.Check();
                            yield return null;
                        }
                        bands.FeedOne(png.TakeBuffer, png.Enqueue);
                    }
                    tRender += render;
                    tCopy += copy;
                    job.Report(0.08f + 0.89f * (b + 1 - bands.FirstBand) / bandCount);
                    Log("map image: band " + (b + 1) + "/" + plan.Bands + " done (" + F(bandClock.Elapsed.TotalMilliseconds, "0") + " ms: render and read " +
                        F(render * 1000, "0") + ", copy " + F(copy * 1000, "0") + "), " + F(png.BytesWritten / 1048576.0, "0.0") + " MB written");
                }
                tBands = Lap(phase);

                // ---- 7. did anything move? the middle piece once more
                if (cap.FramePath)
                {
                    cap.Arm(mid.CamX, mid.CamY);
                    yield return new WaitForEndOfFrame();
                    cap.Collect();
                }
                else
                {
                    yield return new WaitForEndOfFrame();
                    cap.RenderNow(mid.CamX, mid.CamY);
                }
                bool still = cap.Fingerprint() == stillPrint;
                if (still)
                    Log("map image: scene stayed still: yes");
                else
                    Plugin.L.LogWarning("map image: scene stayed still: no; something changed during the export, seams between bands are possible");
                cap.Dispose();
                cap = null;

                // ---- 8. the rest of the file: wait for the writer's threads without holding up the frames. Finish is
                // called only when every row is in the file or a worker has failed (then it throws that error at once):
                // waiting inside Finish would block the game's main thread for as long as the drive does not answer.
                watch.Begin();
                while (png.RowsWritten < bands.Height && !png.Failed)
                {
                    job.Report(0.97f + 0.03f * png.RowsWritten / bands.Height);
                    if (job.AbortRequested)
                    {
                        IEnumerator stop = StopAfterEscape();
                        while (stop.MoveNext()) yield return stop.Current;
                    }
                    watch.Check();
                    yield return null;
                }
                png.Finish();
                job.Width = plan.Width;
                job.Height = bands.Height;
                job.Bytes = new FileInfo(path).Length;
                job.Completed = true;
                tFinish = Lap(phase);
                double secs = total.Elapsed.TotalSeconds;
                Log("map image: done in " + F(secs, "0.0") + " s (hold " + F(tHold, "0.0") + ", checks " + F(tCheck, "0.0") + ", top " + F(tTop, "0.0") +
                    ", bands " + F(tBands, "0.0") + " of which render and read " + F(tRender, "0.0") + " and copy " + F(tCopy, "0.0") + ", finish " +
                    F(tFinish, "0.0") + "); " + F(plan.Width * (double)bands.Height / 1e6, "0.0") + " Mpx at " +
                    F(plan.Width * (double)bands.Height / 1e6 / Math.Max(0.001, secs), "0.0") + " Mpx/s; file " + F(job.Bytes / 1048576.0, "0.0") + " MB: " + path);
            }
            finally
            {
                // the order matters little; each part looks after itself
                if (png != null)
                {
                    try { png.Dispose(); }
                    catch (Exception e) { Plugin.L.LogError("map image: closing the file failed: " + e); }
                }
                if (cap != null)
                {
                    try { cap.Dispose(); }
                    catch (Exception e) { Plugin.L.LogError("map image: removing the capture camera failed: " + e); }
                }
                ExportHold.Restore(s);
            }
        }

        private static double Lap(Stopwatch w)
        {
            double t = w.Elapsed.TotalSeconds;
            w.Reset();
            w.Start();
            return t;
        }

        /// <summary>
        /// Watches the PNG writer while the export waits for it: if no row reaches the file for WriterTimeout seconds (a
        /// network or USB drive that stopped answering), the export stops instead of holding the game for ever.
        /// </summary>
        private sealed class WriterWatch
        {
            private const double WriterTimeout = 60;
            private readonly PngBandWriter png;
            private readonly Stopwatch since = Stopwatch.StartNew();
            private long rows = -1;

            public WriterWatch(PngBandWriter png)
            {
                this.png = png;
            }

            /// <summary>A new wait starts: the time the export spent rendering does not count against the writer.</summary>
            public void Begin()
            {
                rows = -1;
            }

            public void Check()
            {
                long now = png.RowsWritten;
                if (now != rows)
                {
                    rows = now;
                    since.Reset();
                    since.Start();
                }
                else if (since.Elapsed.TotalSeconds > WriterTimeout)
                    throw new IOException("the file is not being written: no progress for " + WriterTimeout + " s (" + now + " rows in the file)");
            }
        }

        /// <summary>Waits (at most 3 s) until Escape is let go, then ends the export: a held Escape would open the game's menu.</summary>
        private static IEnumerator StopAfterEscape()
        {
            Stopwatch w = Stopwatch.StartNew();
            while (Input.GetKey(KeyCode.Escape) && w.Elapsed.TotalSeconds < 3)
                yield return null;
            throw new OperationCanceledException("stopped with Escape");
        }

        /// <summary>
        /// Where the game's Grid really is. The map maths (MapImagePlan.MapGround) assumes an isometric Grid with cell
        /// size (1, 0.5) at the origin; three cells of the bottom and top rows tell. A shift is taken over and logged; any
        /// other layout stops the export, because the picture would show the wrong part of the world.
        /// </summary>
        private static void GridOffset(int size, out double dx, out double dy)
        {
            Tilemap tm = TilemapManager.instance != null ? TilemapManager.instance.gameTileMap : null;
            if (tm == null)
                throw new InvalidOperationException("the game's tile map is missing");
            Vector3 left = tm.GetCellCenterWorld(new Vector3Int(0, size / 2 - 1, 0));            // bottom row, first tile
            Vector3 right = tm.GetCellCenterWorld(new Vector3Int(size / 2 - 1, 0, 0));           // bottom row, last tile
            Vector3 top = tm.GetCellCenterWorld(new Vector3Int(size / 2 - 1, size - 1, 0));      // top row, first tile
            dx = left.x - (-size / 4.0 + 0.5);
            dy = left.y - size / 8.0;
            double ex = right.x - left.x - (size / 2.0 - 1), ey = right.y - left.y;
            double tx = top.x - left.x - (-0.5), ty = top.y - left.y - (size / 4.0 - 0.25);
            string cells = "cells (" + F(left.x, "0.###") + ", " + F(left.y, "0.###") + "), (" + F(right.x, "0.###") + ", " + F(right.y, "0.###") +
                           "), (" + F(top.x, "0.###") + ", " + F(top.y, "0.###") + ")";
            if (Math.Abs(ex) > 0.01 || Math.Abs(ey) > 0.01 || Math.Abs(tx) > 0.01 || Math.Abs(ty) > 0.01)
                throw new InvalidOperationException("the map is not laid out as the export expects: " + cells);
            Log("map image: grid offset " + F(dx, "0.####") + ", " + F(dy, "0.####") + " (" + cells + ")");
        }

        /// <summary>
        /// Decides from two renders of the middle piece (the second ShiftRows output rows higher) whether the read-back
        /// rows start at the bottom or at the top of the piece. Stops the export when the answer is not clear.
        /// </summary>
        private static unsafe void Orientation(MapImageCapture cap, byte[] first, int w, int h)
        {
            double up, down;
            fixed (byte* a = first)
                MapImagePlan.ShiftDifference(a, cap.Pixels, w, h, ShiftRows, out up, out down);
            string line = "map image: read-back rows " + "(difference bottom-up " + F(up, "0.000") + ", top-down " + F(down, "0.000") + ")";
            if (up * 8 < down && up < 2)
                cap.BottomUp = true;
            else if (down * 8 < up && down < 2)
                cap.BottomUp = false;
            else
                throw new InvalidOperationException("could not tell which way round the read-back rows are " + line.Substring(line.IndexOf('(')));
            Log(line.Replace("rows (", "rows " + (cap.BottomUp ? "bottom-up" : "top-down") + " ("));
        }

        /// <summary>A piece that lies mostly over the ground must show something: missing rows, objects or a camera that renders nothing end here.</summary>
        private static void CheckPiece(MapImageCapture cap, MapImagePlan plan, MapImagePiece p, double gl, double gr, double gb, double gt)
        {
            double l, r, b, t;
            plan.PieceWorld(p, out l, out r, out b, out t);
            double expected = MapImagePlan.Overlap(l, r, b, t, gl, gr, gb, gt);
            if (expected <= 0.5)
                return;
            double share;
            bool uniform;
            cap.Stats(out share, out uniform);
            if (uniform || share < 0.5 * expected)
                throw new InvalidOperationException("piece " + p.Band + "," + p.Column + " came out empty (content " + F(share, "0.000") +
                                                    ", expected " + F(expected, "0.000") + (uniform ? ", one colour " + AverageText(cap) : "") + ")");
        }

        private static unsafe string AverageText(MapImageCapture cap)
        {
            double a, b, c;
            MapImagePlan.Average(cap.Pixels, cap.OutWidth, cap.OutHeight, 7, out a, out b, out c);
            if (cap.Bgra)
            {
                double x = a;
                a = c;
                c = x;
            }
            return F(a, "0") + "/" + F(b, "0") + "/" + F(c, "0");
        }

        /// <summary>Stops before the first byte when the disk cannot take the picture.</summary>
        private static void CheckSpace(string folder, int width, int height)
        {
            long need = MapImageNames.EstimateBytes(width, height);
            long free;
            try
            {
                free = new DriveInfo(Path.GetPathRoot(folder)).AvailableFreeSpace;
            }
            catch (Exception e)
            {
                Log("map image: free disk space unknown (" + e.Message + "), up to " + need / 1048576 + " MB are needed");
                return;
            }
            Log("map image: " + free / 1048576 + " MB free on " + Path.GetPathRoot(folder) + ", up to " + need / 1048576 + " MB needed");
            if (free < need)
                throw new MapImageRefused((MapImageUi.German ? "Nicht genug Platz auf dem Laufwerk: " : "Not enough disk space: ") +
                                          free / 1048576 + " MB " + (MapImageUi.German ? "frei, bis zu " : "free, up to ") + need / 1048576 +
                                          (MapImageUi.German ? " MB nötig (Einstellung [MapImage] Scale verkleinert das Bild)." : " MB needed ([MapImage] Scale makes the picture smaller)."));
        }
    }
}
