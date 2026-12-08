using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;

namespace BigMapMod
{
    /// <summary>
    /// What the dirty-tile scan of TilemapManager.endTileRefresh needs from the game (see TileView.Scan).
    /// Free of game references, so that the test program can drive the scan with a model of the game.
    /// </summary>
    internal interface IDirtyHost
    {
        /// <summary>rowTileMaps[row].gameObject.activeSelf, and false for a row KeepRowMeshes hides (RowKeeper)</summary>
        bool RowShown(int row);

        /// <summary>
        /// The work the game does for one non-zero entry: look the tile (x, y) up and refresh it on the row's tilemap.
        /// False when there is no such tile; the game then leaves the entry where it is.
        /// </summary>
        bool Refresh(int row, int x, int y);
    }

    /// <summary>
    /// Remembers which part of the game's dirty-tile grid can hold entries, so that the per-frame scan only looks there.
    ///
    /// TilemapManager keeps a grid dirtyTiles[row, column]: a non-zero entry is a tile that has to be redrawn. Every
    /// frame the game walks the whole visible part of it (on a 1200 map at full zoom-out about 1200 rows x 480 columns),
    /// although in a normal frame no entry at all is set. This class keeps, for every row, a column range lo..hi
    /// with one rule: every non-zero entry of the row lies inside its range (lo > hi: the row is empty).
    /// The scan then visits exactly the non-zero entries the game's loop visits, in the same order; the game's loop
    /// does nothing for zero entries, so nothing else changes. Everything the outcome depends on besides the grid
    /// (which rows are shown, the column bounds, whether a tile exists) is read at the moment of the scan, as the
    /// game does, so entries the game leaves behind on purpose are found again as soon as the reason goes away.
    ///
    /// Keeping the rule needs to know every write of a non-zero entry (Mark). Writes of zero and a range that is
    /// too wide do not break it; when something is not known the whole grid counts as possibly dirty (Track).
    /// </summary>
    internal sealed class DirtyRows
    {
        private int[,] grid;
        private int rows, cols;
        private int[] lo = new int[0], hi = new int[0];

        /// <summary>Whether the ranges belong to this grid.</summary>
        public bool Tracks(int[,] g)
        {
            return g == grid && g != null;
        }

        /// <summary>Starts over with a grid about which nothing is known: every row may hold entries anywhere.</summary>
        public void Track(int[,] g)
        {
            generation++;
            grid = g;
            rows = g != null ? g.GetLength(0) : 0;
            cols = g != null ? g.GetLength(1) : 0;
            if (lo.Length != rows)
            {
                lo = new int[rows];
                hi = new int[rows];
            }
            for (int i = 0; i < rows; i++)
            {
                lo[i] = 0;
                hi[i] = cols - 1;
            }
        }

        /// <summary>Drops the grid: the next call has to Track it again (as possibly dirty everywhere).</summary>
        public void Forget()
        {
            grid = null;
        }

        /// <summary>The whole grid was set to zero.</summary>
        public void Clean()
        {
            for (int i = 0; i < rows; i++)
            {
                lo[i] = cols;
                hi[i] = -1;
            }
        }

        /// <summary>grid[row, column] is about to be written. Outside the grid the game's write fails, nothing to note.</summary>
        public void Mark(int row, int column)
        {
            if ((uint)row >= (uint)rows || (uint)column >= (uint)cols)
                return;
            if (lo[row] > hi[row])
            {
                lo[row] = column;
                hi[row] = column;
            }
            else if (column < lo[row])
                lo[row] = column;
            else if (column > hi[row])
                hi[row] = column;
        }

        /// <summary>Rows whose range is not empty (for tests and the log).</summary>
        public int RowsWithEntries()
        {
            int n = 0;
            for (int i = 0; i < rows; i++)
            {
                if (lo[i] <= hi[i])
                    n++;
            }
            return n;
        }

        /// <summary>
        /// The two loops of endTileRefresh over rows 0..lastRow and columns left..right, restricted to the ranges.
        /// mul is the game's packing factor (x + y * mul). The caller makes sure the game's loops would not run
        /// outside the grid (lastRow &lt; rows, and 0 &lt;= left, right &lt; cols unless left &gt; right).
        /// An exception of the host leaves the ranges valid (entries are only ever cleared here).
        /// </summary>
        public void Scan(int lastRow, int left, int right, int mul, IDirtyHost host)
        {
            for (int i = 0; i <= lastRow; i++)
            {
                if (lo[i] > hi[i] || !host.RowShown(i))
                    continue;
                ServeRow(i, left, right, mul, host);
            }
        }

        /// <summary>
        /// The game's inner loop for one shown row: every non-zero entry of columns left..right gets its refresh, then
        /// the row's range shrinks to the entries left. Row i must be inside the grid (as in Scan).
        /// </summary>
        public void ServeRow(int i, int left, int right, int mul, IDirtyHost host)
        {
            int[,] g = grid;
            // hi[i] is read on every step: should a refresh ever mark an entry further right in this row,
            // the game's loop would still reach it, and so does this one
            for (int j = Math.Max(lo[i], left); j <= right && j <= hi[i]; j++)
            {
                int v = g[i, j];
                if (v != 0 && host.Refresh(i, v % mul, v / mul))
                    g[i, j] = 0;
            }
            int a = lo[i], b = hi[i];
            while (a <= b && g[i, a] == 0)
                a++;
            while (b >= a && g[i, b] == 0)
                b--;
            if (a > b)
            {
                a = cols;
                b = -1;
            }
            lo[i] = a;
            hi[i] = b;
        }

        /// <summary>Counts Track calls: a change means that nothing remembered about the grid holds any more.</summary>
        public int Generation { get { return generation; } }

        private int generation;

        /// <summary>Whether row i can hold entries (its range is not empty).</summary>
        public bool HasEntries(int i)
        {
            return lo[i] <= hi[i];
        }

        /// <summary>Whether the game's loop would refresh something in row i: a non-zero entry in columns left..right.</summary>
        public bool HasWork(int i, int left, int right)
        {
            int[,] g = grid;
            int end = Math.Min(hi[i], right);
            for (int j = Math.Max(lo[i], left); j <= end; j++)
            {
                if (g[i, j] != 0)
                    return true;
            }
            return false;
        }
    }

    /// <summary>
    /// TileRedrawRowsPerFrame: when the camera is far out, the dirty-tile scan refreshes the entries of at most N terrain
    /// rows per frame (round robin over the rows); the other rows keep their entries for a later frame. Each refreshed
    /// tile makes Unity rebuild the whole mesh of its row (one chunk per row on big maps), about 0.6-0.95 ms per row at the
    /// far zoom, and the sea animation dirties 180-210 rows in view per engine picture. A row that waits shows its
    /// newest state with its next refresh: a grid entry only names its tile, and the tile is read when it is refreshed.
    ///
    /// The rules of a budgeted scan (Scan with far = true), for the rows the game's loop would look at (shown rows):
    ///  1. a row that was hidden at the last scan and is shown now gets its refresh in this scan, as in the game;
    ///  2. a row marked as urgent (TileView: the editor's brush or a building placed nearby) gets its refresh in this scan;
    ///  3. the others share N per frame in round robin, from where the last frame stopped.
    /// Rule 3 serves a waiting row within ceil(rows / N) frames: every frame the cursor passes N rows with work or
    /// reaches the row (the bound the tests check, with rows = lastRow + 1; in practice the rows with work count).
    /// The game's rules (DirtyRows.Scan, everything at once) hold in every other case: budget off or switched off by a
    /// failure, the first scan after the grid became unknown or was cleared, after the whole map was marked (map
    /// start, rotation: Full), and when the camera is not far out. Leaving the far zoom with rows waiting does not
    /// redraw them all in one frame: for DrainFrames frames the limit becomes max(N, waiting / DrainFrames), so the
    /// rows waiting at that moment are all served, then the game's rules hold again.
    /// Free of game references (the test program drives it with a model of the game).
    /// </summary>
    internal sealed class RowBudget
    {
        public const int DrainFrames = 4;

        /// <summary>Config value N (0 or less: no limit, the game's scan).</summary>
        public int RowsPerFrame;

        /// <summary>Switch: config, fingerprints, and cleared for the session by a failure (Failure says why).</summary>
        public bool On;

        public string Failure;

        // ---- counters for the diagnostic log (no allocation, plain fields) ----
        /// <summary>Rows refreshed by the dirty-tile scan in the current frame (all rules, budgeted scans only).</summary>
        public int ServedThisFrame;
        /// <summary>Shown rows with work left after the last budgeted scan.</summary>
        public int Waiting;
        /// <summary>Frames the longest-waiting of them has waited so far; MaxWait: the most since the last map start.</summary>
        public int LongestWait, MaxWait;
        /// <summary>Row refreshes put off (sum of Waiting over budgeted scans), budgeted scans, rows refreshed in them.</summary>
        public long Deferred, Scans, Served;

        /// <summary>Tests only: the budget's own bookkeeping throws in this budgeted scan (counted from 1), 0 = never.</summary>
        public long FailAt = 0;

        /// <summary>While set, rows that wait when the far zoom ends are not spread over DrainFrames frames: the next scan
        /// follows the game's rules and redraws everything shown at once (the map image export takes a picture soon).</summary>
        public bool NoDrain;

        private bool full = true;               // the next scan follows the game's rules
        private int generation = -1;            // DirtyRows.Generation the state belongs to
        private bool wasFar;                    // the last scan was a budgeted one at the far zoom
        private int frame = int.MinValue, used; // frame of the last scan, rows rule 3 served in it
        private int cursor;
        private int drainEnd = int.MinValue, drainLimit;
        private bool shownKnown;
        private bool[] shownBefore = new bool[0], urgent = new bool[0], now = new bool[0];
        private bool anyUrgent;                 // some urgent[] may be set
        private int[] since = new int[0];       // frame of a waiting row's first wait, -1 = not waiting
        private readonly GameCalls calls = new GameCalls();

        /// <summary>The next scan follows the game's rules (the whole map was marked, the grid was cleared).</summary>
        public void Full()
        {
            full = true;
        }

        /// <summary>A map is created or loaded: nothing remembered holds, the next scan follows the game's rules.</summary>
        public void Reset()
        {
            full = true;
            wasFar = false;
            drainEnd = int.MinValue;
            shownKnown = false;
            cursor = 0;
            MaxWait = 0;
            Waiting = 0;
            LongestWait = 0;
            ClearUrgent();
        }

        private void ClearUrgent()
        {
            if (anyUrgent)
                Array.Clear(urgent, 0, urgent.Length);
            anyUrgent = false;
        }

        /// <summary>Rule 2 for this row until it is refreshed (rows outside the known rows are ignored).</summary>
        public void Urgent(int row)
        {
            if ((uint)row < (uint)urgent.Length)
            {
                urgent[row] = true;
                anyUrgent = true;
            }
        }

        /// <summary>
        /// Replaces DirtyRows.Scan (same arguments, same preconditions). far: the camera is at or below the budget's
        /// scale; frameNo: the frame (several scans in one frame share its N). An exception of the game (host) goes on to
        /// the caller with the ranges valid, as in DirtyRows.Scan. An exception of the budget itself switches it off for
        /// the session (Failure), and the scan is then done by the game's rules.
        /// </summary>
        public void Scan(DirtyRows d, int lastRow, int left, int right, int mul, IDirtyHost host, int frameNo, bool far)
        {
            if (!On || RowsPerFrame <= 0)
            {
                d.Scan(lastRow, left, right, mul, host);
                return;
            }
            if (frameNo != frame)
            {
                frame = frameNo;
                used = 0;
                ServedThisFrame = 0;
            }
            calls.Host = host;
            calls.InGame = false;
            try
            {
                if (Budgeted(d, lastRow, far, frameNo))
                {
                    Scans++;
                    if (Scans == FailAt)
                        throw new InvalidOperationException("test failure");
                    Run(d, lastRow, left, right, mul, frameNo);
                    return;
                }
            }
            catch (Exception e)
            {
                if (calls.InGame)
                    throw;                          // the game's own call failed, as it would in its own loop
                On = false;
                Failure = "tiles: the redraw budget failed and is off for the rest of the session, terrain is redrawn as in the game again: " + e;
                Reset();
            }
            finally
            {
                calls.Host = null;
            }
            Waiting = 0;                            // the game's scan leaves nothing waiting on purpose
            LongestWait = 0;
            ClearUrgent();                          // it redraws every shown row; marks from before must not jump the queue later
            d.Scan(lastRow, left, right, mul, host);
        }

        /// <summary>Decides between the budget and the game's rules for this scan (and keeps the state that goes with it).</summary>
        private bool Budgeted(DirtyRows d, int lastRow, bool far, int frameNo)
        {
            if (d.Generation != generation)
            {
                generation = d.Generation;
                full = true;                        // every row may hold entries anywhere: the game's scan, once
            }
            if (full)
            {
                full = false;
                wasFar = false;
                drainEnd = int.MinValue;
                shownKnown = false;
                return false;
            }
            if (far)
            {
                drainEnd = int.MinValue;
                if (!wasFar)
                    shownKnown = false;             // the far zoom starts here: rule 1 needs one scan to know the rows
                wasFar = true;
                return true;
            }
            if (wasFar)
            {
                wasFar = false;
                shownKnown = false;
                if (Waiting > 0)
                {
                    drainEnd = frameNo + DrainFrames;
                    drainLimit = Math.Max(RowsPerFrame, (Waiting + DrainFrames - 1) / DrainFrames);
                }
            }
            if (NoDrain)
                drainEnd = int.MinValue;
            return frameNo < drainEnd && frameNo >= drainEnd - DrainFrames;
        }

        private void Run(DirtyRows d, int lastRow, int left, int right, int mul, int frameNo)
        {
            int n = lastRow + 1;
            if (shownBefore.Length < n)
            {
                // once per bigger map, not per frame
                bool[] u = new bool[n];
                Array.Copy(urgent, u, urgent.Length);
                urgent = u;
                shownBefore = new bool[n];
                now = new bool[n];
                since = new int[n];
                for (int i = 0; i < n; i++)
                    since[i] = -1;
                shownKnown = false;
            }
            int limit = wasFar ? RowsPerFrame : drainLimit;
            // which rows are shown, all of them first: should a refresh below fail (the game's exception), the next scan
            // still knows which rows came into view since this one
            for (int i = 0; i < n; i++)
            {
                bool shown = calls.RowShown(i);
                now[i] = shown && shownKnown && !shownBefore[i];
                shownBefore[i] = shown;
            }
            shownKnown = true;
            // rules 1 and 2
            for (int i = 0; i < n; i++)
            {
                if (!d.HasEntries(i))
                {
                    urgent[i] = false;
                    since[i] = -1;
                    continue;
                }
                if (!shownBefore[i])
                {
                    since[i] = -1;                  // a hidden row does not wait: it is served when it is shown again
                    continue;
                }
                if (now[i] || urgent[i])
                {
                    urgent[i] = false;
                    Serve(d, i, left, right, mul);
                }
            }
            // rule 3
            int k = 0, r = cursor < n ? cursor : 0;
            while (k < n && used < limit)
            {
                if (shownBefore[r] && d.HasWork(r, left, right))
                {
                    Serve(d, r, left, right, mul);
                    used++;
                }
                r = r + 1 < n ? r + 1 : 0;
                k++;
            }
            cursor = r;
            // what waits
            int waiting = 0, longest = 0;
            for (int i = 0; i < n; i++)
            {
                if (!shownBefore[i] || !d.HasWork(i, left, right))
                {
                    since[i] = -1;
                    continue;
                }
                waiting++;
                if (since[i] < 0)
                    since[i] = frameNo;
                int w = frameNo - since[i] + 1;
                if (w > longest)
                    longest = w;
            }
            Waiting = waiting;
            LongestWait = longest;
            if (longest > MaxWait)
                MaxWait = longest;
            Deferred += waiting;
        }

        private void Serve(DirtyRows d, int i, int left, int right, int mul)
        {
            if (d.HasWork(i, left, right))
            {
                ServedThisFrame++;
                Served++;
            }
            since[i] = -1;
            d.ServeRow(i, left, right, mul, calls);
        }

        /// <summary>Forwards to the game's host and notes while a game call runs (its exceptions belong to the game).</summary>
        private sealed class GameCalls : IDirtyHost
        {
            public IDirtyHost Host;
            public bool InGame;

            public bool RowShown(int row)
            {
                InGame = true;
                bool b = Host.RowShown(row);
                InGame = false;
                return b;
            }

            public bool Refresh(int row, int x, int y)
            {
                InGame = true;
                bool b = Host.Refresh(row, x, y);
                InGame = false;
                return b;
            }
        }
    }

    /// <summary>
    /// RadarOnlyWhenChanged: GameMap.ApplyRadarMap hands the radar picture of every engine buffer to the radar texture
    /// (SetPixelData + Apply), although it rarely changes. This remembers the bytes of the last upload: Same says whether
    /// an upload of these bytes would change nothing. The engine fills a pool of three buffers again and again, so the
    /// same array can come back with other contents: only the bytes count, compared 8 at a time.
    /// Free of game references (the test program measures and checks it).
    /// </summary>
    internal sealed class RadarBytes
    {
        private byte[] last = new byte[0];
        private int length = -1;                // bytes of the last upload, -1 = none known

        /// <summary>The copy of the last upload (its first Uploaded count bytes; it may be longer).</summary>
        public byte[] Data { get { return last; } }

        public void Forget()
        {
            length = -1;
        }

        /// <summary>Whether the first count bytes of data are those of the last upload.</summary>
        public unsafe bool Same(byte[] data, int count)
        {
            if (length < 0 || count != length || data == null || data.Length < count)
                return false;
            fixed (byte* a = data, b = last)
            {
                long* p = (long*)a, q = (long*)b;
                int words = count >> 3;
                int i = 0;
                for (; i + 4 <= words; i += 4)
                {
                    if (p[i] != q[i] || p[i + 1] != q[i + 1] || p[i + 2] != q[i + 2] || p[i + 3] != q[i + 3])
                        return false;
                }
                for (; i < words; i++)
                {
                    if (p[i] != q[i])
                        return false;
                }
                for (int j = words << 3; j < count; j++)
                {
                    if (a[j] != b[j])
                        return false;
                }
            }
            return true;
        }

        /// <summary>The first count bytes of data were uploaded (the array grows only when the radar gets bigger).</summary>
        public void Uploaded(byte[] data, int count)
        {
            length = -1;
            if (data == null || count < 0 || data.Length < count)
                return;
            if (last.Length < count)
                last = new byte[count];
            Buffer.BlockCopy(data, 0, last, 0, count);
            length = count;
        }
    }

    /// <summary>What the row filter needs from the game's row tilemaps (TileView.GameRows); free of game references.</summary>
    internal interface IRowObjects
    {
        /// <summary>rowTileMaps[row].gameObject.activeSelf</summary>
        bool Active(int row);

        /// <summary>rowTileMaps[row].gameObject.SetActive(on)</summary>
        void SetActive(int row, bool on);

        /// <summary>The row's TilemapRenderer.forceRenderingOff = off</summary>
        void ForceOff(int row, bool off);

        /// <summary>The row's TilemapRenderer.maxFrameAge</summary>
        int FrameAge(int row);

        void SetFrameAge(int row, int frames);
    }

    /// <summary>
    /// KeepRowMeshes: TilemapManager.filterRows shows and hides whole terrain rows with GameObject.SetActive. A row that is
    /// switched on again is a Tilemap whose chunk meshes Unity very likely builds anew, and while the view moves up or
    /// down or zooms that happens to 64/zoom rows per second. This class makes the same decisions with the same loops
    /// and the same rowTileMapsVisible, but hides a row with TilemapRenderer.forceRenderingOff: its GameObject stays
    /// active, and with a high maxFrameAge the renderer keeps the meshes of a hidden row for its return.
    ///
    /// A row draws when its GameObject is active and forceRenderingOff is off. The rule kept at every moment: for every
    /// row the measure looks after, rowTileMapsVisible[row] says whether it draws, exactly as the game's array says
    /// whether the row is active. Rows the game itself switched off (the state at a map start) stay inactive until they
    /// are shown, then they are switched on as the game would. Restore turns everything back into the game's own form
    /// (forceRenderingOff off, GameObject active exactly when visible, the game's maxFrameAge), so the game's code can
    /// take over at any moment: before every ResetTilemap (map start, size change), on normal maps and after a failure.
    /// Free of game references (the test program drives it with a model of the game).
    /// </summary>
    internal sealed class RowKeeper
    {
        /// <summary>maxFrameAge of the rows the measure looks after: about 4.8 hours at 60 frames per second.</summary>
        public const int KeptFrames = 1 << 20;

        private IRowObjects rows;                   // the rows the state below belongs to (null: none)
        private int end;                            // rows 1..end-1
        private bool[] hidden = new bool[0];        // rows hidden with forceRenderingOff
        private int[] age = new int[0];             // each row's maxFrameAge before it was raised

        /// <summary>The rows the measure currently looks after (null: everything is in the game's own form).</summary>
        public IRowObjects Rows { get { return rows; } }

        /// <summary>Whether the measure hides this row (the row then does not draw, whatever its GameObject is).</summary>
        public bool Hidden(int row)
        {
            return rows != null && (uint)row < (uint)end && hidden[row];
        }

        /// <summary>
        /// Replaces TilemapManager.filterRows(top, bottom, left, right, extraRows) for rows 1..last (last = the smaller of
        /// GameMap.tilemapSize and rowTileMaps.Length - 1): the game's loops, the game's changes of visible, only the
        /// call that shows or hides a row differs. The caller sets the four bounds and checks visible.Length > last.
        /// The first call for a set of rows raises their maxFrameAge. An exception leaves rows and visible in a state
        /// Restore can bring back.
        /// </summary>
        public void Filter(IRowObjects objects, int last, int top, int bottom, List<bool> extraRows, bool[] visible)
        {
            if (!ReferenceEquals(objects, rows))
            {
                if (rows != null)
                    throw new InvalidOperationException("the rows of another map are still hidden");
                Take(objects, last + 1);
            }
            else if (last + 1 > end)
                throw new InvalidOperationException("more rows (" + last + ") than when the measure took them (" + (end - 1) + ")");
            int n = last + 1;
            int i;
            for (i = 1; i < top && i < n; i++)
            {
                if (visible[i])
                    Hide(i, visible);
            }
            for (; i <= bottom && i < n; i++)
            {
                if (!visible[i])
                    Show(i, visible);
            }
            if (extraRows != null)
            {
                for (int j = 0; j < extraRows.Count; j++)
                {
                    if (i >= n)
                        break;
                    if (!extraRows[j])
                    {
                        if (visible[i])
                            Hide(i, visible);
                    }
                    else if (!visible[i])
                        Show(i, visible);
                    i++;
                }
            }
            for (; i < n; i++)
            {
                if (visible[i])
                    Hide(i, visible);
            }
        }

        private void Take(IRowObjects objects, int n)
        {
            if (hidden.Length < n)
            {
                hidden = new bool[n];
                age = new int[n];
            }
            for (int i = 0; i < n; i++)
            {
                hidden[i] = false;
                age[i] = -1;
            }
            rows = objects;
            end = n;
            for (int i = 1; i < n; i++)
            {
                age[i] = objects.FrameAge(i);
                objects.SetFrameAge(i, KeptFrames);
            }
        }

        private void Hide(int i, bool[] visible)
        {
            hidden[i] = true;                       // first: Restore must look at this row should the next call fail
            rows.ForceOff(i, true);
            visible[i] = false;
        }

        private void Show(int i, bool[] visible)
        {
            if (hidden[i])
            {
                rows.ForceOff(i, false);
                hidden[i] = false;
            }
            if (!rows.Active(i))
                rows.SetActive(i, true);            // a row the game switched off (map start), as the game does
            visible[i] = true;
        }

        /// <summary>
        /// Back to the game's own form: every hidden row gets forceRenderingOff off and its GameObject active exactly when
        /// visible says so (null: inactive); every row its own maxFrameAge again. Returns the number of rows that failed
        /// (they are left as they are); the measure lets go of the rows in any case.
        /// </summary>
        public int Restore(bool[] visible)
        {
            IRowObjects o = rows;
            if (o == null)
                return 0;
            rows = null;
            int failed = 0;
            for (int i = 1; i < end; i++)
            {
                try
                {
                    if (hidden[i])
                    {
                        hidden[i] = false;
                        o.ForceOff(i, false);
                        bool on = visible != null && i < visible.Length && visible[i];
                        if (o.Active(i) != on)
                            o.SetActive(i, on);
                    }
                    if (age[i] >= 0)
                    {
                        int a = age[i];
                        age[i] = -1;
                        o.SetFrameAge(i, a);
                    }
                }
                catch (Exception)
                {
                    failed++;
                }
            }
            end = 0;
            return failed;
        }
    }

    /// <summary>The loops of TilemapManager.filterRows in the game's own form (for the tests and as the reference).</summary>
    internal static class GameRowFilter
    {
        public static void Run(IRowObjects rows, int last, int top, int bottom, List<bool> extraRows, bool[] visible)
        {
            int n = last + 1;
            int i;
            for (i = 1; i < top && i < n; i++)
                Set(rows, i, false, visible);
            for (; i <= bottom && i < n; i++)
                Set(rows, i, true, visible);
            if (extraRows != null)
            {
                for (int j = 0; j < extraRows.Count; j++)
                {
                    if (i >= n)
                        break;
                    Set(rows, i, extraRows[j], visible);
                    i++;
                }
            }
            for (; i < n; i++)
                Set(rows, i, false, visible);
        }

        private static void Set(IRowObjects rows, int i, bool on, bool[] visible)
        {
            if (visible[i] != on)
            {
                rows.SetActive(i, on);
                visible[i] = on;
            }
        }
    }

    /// <summary>What the object container filter needs from ObjectPool's containers (TileView.GameContainers).</summary>
    internal interface IContainers
    {
        /// <summary>ContainerRows.Length</summary>
        int Count { get; }

        /// <summary>ContainerRows[id].isActive</summary>
        bool IsActive(int id);

        /// <summary>ContainerRows[id].isActive = on (the field only, as the game's PoolRow.SetActive writes it)</summary>
        void SetIsActive(int id, bool on);

        /// <summary>If the container has children: parentObj.SetActive(on) and true. Without children: nothing, false.</summary>
        bool SetIfFilled(int id, bool on);

        /// <summary>parentObj.SetActive(isActive) if the two differ.</summary>
        void Sync(int id);
    }

    /// <summary>
    /// The rectangle of object containers ObjectPool.filterRows(top, bottom, left, right) leaves active: rows
    /// max(top, 1)..min(bottom, size) and the 20-column chunks k with 20k &lt;= right and 20k + 19 &gt;= left
    /// (setupPoolRows gives chunk k the columns 20k..20k+19). Every other container of rows 1..size is inactive.
    /// Step visits only the containers in the old XOR the new rectangle, which are exactly the ones whose state changes.
    /// </summary>
    internal sealed class ContainerBoxes
    {
        public const int Width = 20;

        private bool valid;
        private int size, chunks, top, bottom, first, last;    // rows top..bottom, chunks first..last (empty if reversed)

        /// <summary>The containers of rows 1..size are known to be as the last call left them, for this size.</summary>
        public bool Fits(int mapSize, int poolChunks)
        {
            return valid && mapSize == size && poolChunks == chunks;
        }

        public void Forget()
        {
            valid = false;
        }

        /// <summary>After a completed game loop (or Step) with these arguments.</summary>
        public void Remember(int t, int b, int l, int r, int mapSize, int poolChunks)
        {
            size = mapSize;
            chunks = poolChunks;
            Normalize(t, b, l, r, out top, out bottom, out first, out last);
            valid = true;
        }

        private void Normalize(int t, int b, int l, int r, out int rowA, out int rowB, out int chunkA, out int chunkB)
        {
            rowA = Math.Max(1, t);
            rowB = Math.Min(size, b);
            // the game's test: off if left > 20k + 19 or right < 20k
            chunkA = l <= 0 ? 0 : l / Width;
            chunkB = r < 0 ? -1 : Math.Min(chunks - 1, r / Width);
        }

        /// <summary>
        /// From the remembered rectangle to the one of these arguments: every container in exactly one of the two gets
        /// its new state through the host (only if it differs, as the game's loop checks). Needs Fits. The remembered
        /// rectangle is the new one afterwards; an exception leaves it unknown (Forget).
        /// </summary>
        public void Step(int t, int b, int l, int r, IContainerSwitch host)
        {
            int nt, nb, nf, nl;
            Normalize(t, b, l, r, out nt, out nb, out nf, out nl);
            if (nt == top && nb == bottom && nf == first && nl == last)
                return;
            valid = false;
            // rows of the old rectangle: chunks that are not in the new one go off
            for (int i = top; i <= bottom; i++)
            {
                bool both = i >= nt && i <= nb;
                for (int k = first; k <= last; k++)
                {
                    if (!both || k < nf || k > nl)
                        Set(host, i * chunks + k, false);
                }
            }
            // rows of the new rectangle: chunks that were not in the old one go on
            for (int i = nt; i <= nb; i++)
            {
                bool both = i >= top && i <= bottom;
                for (int k = nf; k <= nl; k++)
                {
                    if (!both || k < first || k > last)
                        Set(host, i * chunks + k, true);
                }
            }
            top = nt;
            bottom = nb;
            first = nf;
            last = nl;
            valid = true;
        }

        private static void Set(IContainerSwitch host, int id, bool on)
        {
            if (host.IsActive(id) != on)
                host.Set(id, on);
        }
    }

    internal interface IContainerSwitch
    {
        bool IsActive(int id);

        void Set(int id, bool on);
    }

    /// <summary>
    /// ObjectPool.filterRows on big maps, and the lazy object filter on all maps (LazyObjectFilter). The game's loop walks
    /// all 1200 x 61 containers of a 1200 map once per moving frame and calls GameObject.SetActive on every container
    /// that crosses the view edge, although 90-95 % of them are empty.
    ///  - Lazy: a call with the same view as the last completed one changes nothing and is left out.
    ///  - Incremental (big maps): with the last view known, only the containers in the old XOR the new rectangle are
    ///    visited (ContainerBoxes). isActive is set exactly as the game sets it, the GameObject only for containers with
    ///    children; an empty container gets its real state when its first child arrives (AddObj postfix, while Desync).
    /// Whenever the last view is not known (map start, size change, new containers, a failure) the game's loop runs.
    /// Free of game references (the test program drives it with a model of the game).
    /// </summary>
    internal sealed class ObjectFilter : IContainerSwitch
    {
        /// <summary>Map sizes above this count as big.</summary>
        public const int GameSize = 400;

        public bool Lazy, Incremental;

        /// <summary>Some empty container may have a GameObject state that differs from its isActive.</summary>
        public bool Desync;

        /// <summary>What went wrong (for one log line by the caller, who clears it), null if nothing.</summary>
        public string Failure;

        private readonly ContainerBoxes boxes = new ContainerBoxes();
        private object pool;                        // the view of the last completed call ...
        private int top, bottom, left, right, size;
        private bool valid;                         // ... and whether every container still is as it left them
        private IContainers current;                // during Step

        /// <summary>
        /// Prefix of ObjectPool.filterRows: true if the call is done (the game's loop is left out), false if the game's
        /// loop has to run. size: GameMap.tilemapSize, chunks: Bridge.PoolChunks.
        /// </summary>
        public bool Before(object p, int t, int b, int l, int r, int mapSize, int chunks, IContainers c)
        {
            if (!Lazy && !Incremental)
                return false;
            bool known = valid && ReferenceEquals(p, pool) && mapSize == size;
            if (known && Lazy && t == top && b == bottom && l == left && r == right)
                return true;
            if (known && Incremental && mapSize > GameSize && boxes.Fits(mapSize, chunks) && c.Count >= (mapSize + 1) * chunks)
            {
                try
                {
                    current = c;
                    boxes.Step(t, b, l, r, this);
                    return true;                    // After records the view
                }
                catch (Exception e)
                {
                    Incremental = false;
                    valid = false;
                    boxes.Forget();
                    Failure = "objects: the incremental container filter failed and is off for the rest of the session, " +
                              "the game's own filter takes over: " + e;
                    Desync = true;                  // a container with children may be half way
                    Resync(c);
                    return false;
                }
                finally
                {
                    current = null;
                }
            }
            if (Desync && mapSize <= GameSize)
                Resync(c);                          // a normal map: every container as the game would have it
            valid = false;                          // stays so if the game's loop fails half way
            boxes.Forget();
            return false;
        }

        /// <summary>Postfix: after a completed (or left out) call the containers match this view.</summary>
        public void After(object p, int t, int b, int l, int r, int mapSize, int chunks)
        {
            pool = p;
            top = t;
            bottom = b;
            left = l;
            right = r;
            size = mapSize;
            valid = Lazy || Incremental;
            if (valid)
                boxes.Remember(t, b, l, r, mapSize, chunks);
        }

        /// <summary>A map is created or loaded.</summary>
        public void MapStarting()
        {
            valid = false;
            boxes.Forget();
        }

        /// <summary>Postfix of setupPoolRows: new containers, all active, GameObjects too.</summary>
        public void NewContainers()
        {
            valid = false;
            boxes.Forget();
            Desync = false;
        }

        /// <summary>Every container's GameObject to its isActive. Desync stays set if that fails.</summary>
        public void Resync(IContainers c)
        {
            try
            {
                int n = c.Count;
                for (int id = 0; id < n; id++)
                    c.Sync(id);
                Desync = false;
            }
            catch (Exception e)
            {
                if (Failure == null)
                    Failure = "objects: could not bring the object containers back to the game's state (new objects still get it): " + e.Message;
            }
        }

        bool IContainerSwitch.IsActive(int id)
        {
            return current.IsActive(id);
        }

        void IContainerSwitch.Set(int id, bool on)
        {
            current.SetIsActive(id, on);
            if (!current.SetIfFilled(id, on))
                Desync = true;
        }
    }
}
