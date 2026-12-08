using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace BigMapMod
{
    /// <summary>How the rows of the picture are filtered before compression (PNG filter types 0-4 or a per-row choice).
    /// Adaptive is the PNG book's heuristic (least sum of |signed byte| over the five filters). AdaptiveFast does the
    /// same over None, Sub and Up only: on the game's graphics it is as small as Adaptive and costs less.</summary>
    internal enum PngFilter { None = 0, Sub = 1, Up = 2, Average = 3, Paeth = 4, Adaptive = 5, AdaptiveFast = 6 }

    /// <summary>
    /// Writes a PNG of any size the format allows (here up to 65,000 x 65,000 pixels, 8 bits per channel, 1-4
    /// channels) from the top down, a band of rows at a time, without ever holding the picture: the map picture is far
    /// larger than memory or any texture. Single-threaded; see PngBandWriter for the variant with worker threads.
    ///
    /// Rows are collected into segments of about SegmentBytes. Each segment is filtered and compressed on its own
    /// into a run of deflate blocks that ends on a byte boundary (like zlib's Z_SYNC_FLUSH), so segments can be
    /// written one after another into IDAT chunks and the PngBandWriter can compress them in parallel; the zlib
    /// header, the final empty block and the Adler-32 of the whole stream are added at the start and the end. Losing
    /// the dictionary at a segment start costs about 0.01-0.03 % for 4 MB segments, 0.04-0.13 % for 1 MB ones.
    ///
    /// The compressor is our own (PngDeflater), not System.IO.Compression.DeflateStream: the game's Mono (6.13)
    /// implements DeflateStream through the native MonoPosixHelper.dll, ignores the CompressionLevel (always zlib
    /// level 6) and ran at 40-72 MB/s where PngDeflater runs at 90-114 MB/s per thread with files 0.6-1.7 % larger;
    /// it also cannot make independent segments, and the native library has to be found at run time.
    ///
    /// When it is given a path it writes "path.part" and renames it to "path" in Finish, so a picture that was not
    /// finished never looks like a good one. Dispose without Finish deletes the part file; Dispose never throws.
    /// Use:  using (var png = new PngStream(path, w, h, 3)) { ...WriteRows...; png.Finish(); }
    /// </summary>
    internal sealed class PngStream : IDisposable
    {
        internal const int SegmentBytes = 4 << 20;

        private readonly PngFile file;
        private readonly PngSegmentEncoder encoder;
        private readonly byte[] staging;            // raw rows waiting for a segment (only used for small calls)
        private readonly int segmentRows;
        private int staged;
        private byte[] prevRow;                     // last raw row of the previous segment (null before the first)
        private byte[] chunk = new byte[1024];
        private bool started;

        public PngStream(string path, int width, int height, int channels)
            : this(PngFile.Open(path, width, height, channels)) { }

        public PngStream(Stream stream, int width, int height, int channels, bool leaveOpen)
            : this(new PngFile(stream, null, leaveOpen, width, height, channels)) { }

        private PngStream(PngFile f)
        {
            file = f;
            try
            {
                encoder = new PngSegmentEncoder(f.Stride, f.Channels);
                segmentRows = Math.Max(1, SegmentBytes / f.Stride);
                staging = new byte[segmentRows * f.Stride];
            }
            catch
            {
                f.Abort();
                throw;
            }
        }

        public PngFilter Filter { get { return encoder.Filter; } set { encoder.Filter = value; } }
        public int Width { get { return file.Width; } }
        public int Height { get { return file.Height; } }
        public long RowsWritten { get { return file.Rows + staged; } }
        public long BytesWritten { get { return file.Written; } }

        /// <summary>Adds a tEXt chunk (Latin-1). Only before the first row.</summary>
        public void AddText(string keyword, string text)
        {
            if (started)
                throw new InvalidOperationException("PNG text must come before the first row");
            file.AddText(keyword, text);
        }

        /// <summary>Writes rowCount rows (Width * channels bytes each, top row first) from pixels[offset...].</summary>
        public void WriteRows(byte[] pixels, int offset, int rowCount)
        {
            int stride = file.Stride;
            if (pixels == null)
                throw new ArgumentNullException("pixels");
            if (rowCount < 0 || offset < 0 || (long)offset + (long)rowCount * stride > pixels.Length)
                throw new ArgumentOutOfRangeException("rowCount", "the rows do not fit into the array");
            if (RowsWritten + rowCount > file.Height)
                throw new InvalidOperationException("more rows than the picture has (" + file.Height + ")");
            file.CheckOpen();
            started = true;
            while (rowCount > 0)
            {
                if (staged == 0 && rowCount >= segmentRows)
                {
                    // big call: compress straight from the caller's array
                    Encode(pixels, offset, segmentRows);
                    offset += segmentRows * stride;
                    rowCount -= segmentRows;
                    continue;
                }
                int n = Math.Min(rowCount, segmentRows - staged);
                Buffer.BlockCopy(pixels, offset, staging, staged * stride, n * stride);
                staged += n;
                offset += n * stride;
                rowCount -= n;
                if (staged == segmentRows)
                {
                    staged = 0;
                    Encode(staging, 0, segmentRows);
                }
            }
        }

        private void Encode(byte[] raw, int offset, int rows)
        {
            uint adler;
            long filtered;
            int len = encoder.Encode(raw, offset, rows, prevRow, file.Segments == 0, ref chunk, out adler, out filtered);
            if (prevRow == null)
                prevRow = new byte[file.Stride];
            Buffer.BlockCopy(raw, offset + (rows - 1) * file.Stride, prevRow, 0, file.Stride);
            file.WriteSegment(chunk, len, adler, filtered, rows);
        }

        /// <summary>Writes the rest and closes the file (renames the part file). Throws if rows are missing.</summary>
        public void Finish()
        {
            if (RowsWritten != file.Height)
                throw new InvalidOperationException("the picture has " + RowsWritten + " of " + file.Height + " rows");
            if (staged > 0)
            {
                int n = staged;
                staged = 0;
                Encode(staging, 0, n);
            }
            file.Finish();
        }

        public void Dispose()
        {
            file.Abort();
        }
    }

    /// <summary>
    /// The PNG writer with worker threads, for the map export: the main thread renders and reads back band after band
    /// and hands each one over with Enqueue; workers filter and compress bands in parallel and the finished ones are
    /// written in order. Enqueue blocks while maxQueued bands are handed over but not yet written, so memory stays
    /// at about maxQueued bands plus their compressed copies. A worker's error (disk full, ...) is thrown by the next
    /// Enqueue and by Finish. Like PngStream it writes "path.part" and renames it in Finish; Dispose without Finish
    /// stops the workers and deletes the part file, and never throws.
    ///
    /// Enqueue takes the array over: do not touch it afterwards. TakeBuffer hands out arrays whose bands are done,
    /// so a caller that uses it allocates only maxQueued + workers band arrays for the whole picture. Bands of at least
    /// about 1 MB keep the compression good (each band is its own deflate segment).
    ///
    /// InputChannels and InputBottomUp let the bands come as a GPU readback delivers them (RGBA32, bottom row first):
    /// the workers drop the extra channel and turn the rows around, so the main thread only copies the readback.
    /// The bands themselves still go top to bottom through the picture.
    /// </summary>
    internal sealed class PngBandWriter : IDisposable
    {
        private sealed class Job
        {
            public int Seq;
            public byte[] Band;
            public int Rows;
            public byte[] Prev;
            public byte[] Chunk;
            public int ChunkLength;
            public uint Adler;
            public long Filtered;
        }

        private readonly PngFile file;
        private readonly object gate = new object();        // queue, counters, pools, error
        private readonly object writeLock = new object();   // the ordered writing into the file
        private readonly Queue<Job> jobs = new Queue<Job>();
        private readonly Dictionary<int, Job> done = new Dictionary<int, Job>();
        private readonly Stack<byte[]> freeBands = new Stack<byte[]>();
        private readonly Stack<byte[]> freeChunks = new Stack<byte[]>();
        private readonly Thread[] workers;
        private readonly int maxQueued, bandRows;
        private PngFilter filter = PngFilter.AdaptiveFast;
        private int inChannels;
        private bool bottomUp, configured;
        private int nextSeq, nextWrite, inFlight;
        private long rowsQueued;
        private byte[] lastRow;
        private Exception error;
        private bool closing, finished, disposed, started;

        /// <param name="bandRows">rows of the arrays TakeBuffer hands out (Enqueue accepts any count)</param>
        /// <param name="workers">compression threads (1 or more)</param>
        /// <param name="maxQueued">bands handed over and not yet written before Enqueue blocks (at least workers)</param>
        public PngBandWriter(string path, int width, int height, int channels, int bandRows, int workers, int maxQueued)
            : this(PngFile.Open(path, width, height, channels), bandRows, workers, maxQueued) { }

        public PngBandWriter(Stream stream, int width, int height, int channels, bool leaveOpen, int bandRows, int workers, int maxQueued)
            : this(new PngFile(stream, null, leaveOpen, width, height, channels), bandRows, workers, maxQueued) { }

        private PngBandWriter(PngFile f, int bandRows, int workerCount, int queued)
        {
            file = f;
            try
            {
                if (bandRows < 1 || workerCount < 1)
                    throw new ArgumentOutOfRangeException("bandRows", "bandRows and workers must be at least 1");
                if ((long)bandRows * f.Stride > int.MaxValue / 2)
                    throw new ArgumentOutOfRangeException("bandRows", "band too big");
                if ((long)bandRows * f.Width * 4 > int.MaxValue / 2)
                    throw new ArgumentOutOfRangeException("bandRows", "band too big");
                this.bandRows = bandRows;
                inChannels = f.Channels;
                maxQueued = Math.Max(queued, workerCount);
                workers = new Thread[workerCount];
                for (int i = 0; i < workerCount; i++)
                {
                    workers[i] = new Thread(Work);
                    workers[i].IsBackground = true;     // never keeps the game alive
                    workers[i].Name = "BigMapMod PNG " + i;
                }
            }
            catch
            {
                f.Abort();
                throw;
            }
        }

        public PngFilter Filter
        {
            get { return filter; }
            set { if (configured) throw new InvalidOperationException("filter must be set before the first band"); filter = value; }
        }

        /// <summary>Bytes per pixel in the bands (at least the picture's channels, up to 4; the first channels are
        /// kept, e.g. 4 = RGBA rows for an RGB picture). Only before the first TakeBuffer/Enqueue.</summary>
        public int InputChannels
        {
            get { return inChannels; }
            set
            {
                if (configured) throw new InvalidOperationException("input layout must be set before the first band");
                if (value < file.Channels || value > 4) throw new ArgumentOutOfRangeException("value", "input channels " + value);
                inChannels = value;
            }
        }

        /// <summary>true: row 0 of each band is its bottom row (Texture2D / readback order).</summary>
        public bool InputBottomUp
        {
            get { return bottomUp; }
            set { if (configured) throw new InvalidOperationException("input layout must be set before the first band"); bottomUp = value; }
        }

        private int BandBytes { get { return bandRows * file.Width * inChannels; } }

        public int Width { get { return file.Width; } }
        public int Height { get { return file.Height; } }
        public long RowsQueued { get { lock (gate) return rowsQueued; } }

        /// <summary>true while Enqueue would wait for the workers; a coroutine can yield a frame instead of blocking
        /// (false after an error, so the next Enqueue throws it).</summary>
        public bool WouldBlock { get { lock (gate) return error == null && inFlight >= maxQueued; } }
        public long RowsWritten { get { lock (gate) return file.Rows; } }
        public long BytesWritten { get { lock (gate) return file.Written; } }
        /// <summary>true once a worker failed: Finish and the next Enqueue throw its error without waiting.</summary>
        public bool Failed { get { lock (gate) return error != null; } }

        public void AddText(string keyword, string text)
        {
            if (started)
                throw new InvalidOperationException("PNG text must come before the first band");
            file.AddText(keyword, text);
        }

        /// <summary>An array of bandRows rows whose earlier band is done (or a new one).</summary>
        public byte[] TakeBuffer()
        {
            configured = true;
            lock (gate)
            {
                if (freeBands.Count > 0)
                    return freeBands.Pop();
            }
            return new byte[BandBytes];
        }

        /// <summary>Hands the next rows of the picture over (band rows 0..rows-1, top first unless InputBottomUp).
        /// Blocks while maxQueued bands wait.</summary>
        public void Enqueue(byte[] band, int rows)
        {
            int stride = file.Stride, inStride = file.Width * inChannels;
            if (band == null)
                throw new ArgumentNullException("band");
            if (rows < 1 || (long)rows * inStride > band.Length)
                throw new ArgumentOutOfRangeException("rows", "the rows do not fit into the array");
            if (disposed || finished)
                throw new ObjectDisposedException("PngBandWriter");
            configured = true;
            if (!started)
            {
                started = true;
                for (int i = 0; i < workers.Length; i++)
                    workers[i].Start();
            }
            // the band's lowest picture row, as the next band's "row above"
            byte[] last = new byte[stride];
            PngCodec.CopyRow(band, (bottomUp ? 0 : rows - 1) * inStride, file.Width, inChannels, file.Channels, last, 0);
            lock (gate)
            {
                while (error == null && inFlight >= maxQueued)
                    Monitor.Wait(gate);
                if (error != null)
                    throw new IOException("PNG writer failed: " + error.Message, error);
                if (rowsQueued + rows > file.Height)
                    throw new InvalidOperationException("more rows than the picture has (" + file.Height + ")");
                jobs.Enqueue(new Job { Seq = nextSeq++, Band = band, Rows = rows, Prev = lastRow });
                lastRow = last;
                inFlight++;
                rowsQueued += rows;
                Monitor.PulseAll(gate);
            }
        }

        private void Work()
        {
            PngSegmentEncoder encoder = null;
            while (true)
            {
                Job job;
                lock (gate)
                {
                    while (jobs.Count == 0 && !closing && error == null)
                        Monitor.Wait(gate);
                    if (error != null || jobs.Count == 0)
                        return;
                    job = jobs.Dequeue();
                    job.Chunk = freeChunks.Count > 0 ? freeChunks.Pop() : null;
                }
                try
                {
                    if (encoder == null)
                        encoder = new PngSegmentEncoder(file.Stride, file.Channels) { Filter = filter, InputChannels = inChannels, BottomUp = bottomUp };
                    byte[] chunk = job.Chunk ?? new byte[1024];
                    job.ChunkLength = encoder.Encode(job.Band, 0, job.Rows, job.Prev, job.Seq == 0, ref chunk, out job.Adler, out job.Filtered);
                    job.Chunk = chunk;
                    lock (gate)
                    {
                        if (job.Band.Length == BandBytes && freeBands.Count < maxQueued + workers.Length)
                            freeBands.Push(job.Band);
                        job.Band = null;
                        job.Prev = null;
                        done.Add(job.Seq, job);
                    }
                    WriteReady();
                }
                catch (Exception e)
                {
                    Fail(e);
                    return;
                }
            }
        }

        // Writes every finished band that is next in order. Whoever adds a band to "done" calls this afterwards, so
        // no band is left waiting: either the thread already writing sees it, or the adding thread writes it.
        private void WriteReady()
        {
            lock (writeLock)
            {
                while (true)
                {
                    Job job;
                    lock (gate)
                    {
                        if (error != null || !done.TryGetValue(nextWrite, out job))
                            return;
                        done.Remove(nextWrite);
                    }
                    file.WriteSegment(job.Chunk, job.ChunkLength, job.Adler, job.Filtered, job.Rows);
                    lock (gate)
                    {
                        nextWrite++;
                        inFlight--;
                        if (freeChunks.Count < maxQueued)
                            freeChunks.Push(job.Chunk);
                        Monitor.PulseAll(gate);
                    }
                }
            }
        }

        private void Fail(Exception e)
        {
            lock (gate)
            {
                if (error == null)
                    error = e;
                Monitor.PulseAll(gate);
            }
        }

        /// <summary>Waits for all bands, writes the end of the file and closes it (renames the part file).</summary>
        public void Finish()
        {
            if (disposed || finished)
                throw new ObjectDisposedException("PngBandWriter");
            lock (gate)
            {
                if (error == null && rowsQueued != file.Height)
                    throw new InvalidOperationException("the picture has " + rowsQueued + " of " + file.Height + " rows");
                closing = true;
                Monitor.PulseAll(gate);
                while (error == null && inFlight > 0)
                    Monitor.Wait(gate);
                if (error != null)
                    throw new IOException("PNG writer failed: " + error.Message, error);
            }
            if (started)
            {
                foreach (Thread t in workers)
                    t.Join();
            }
            file.Finish();
            finished = true;
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            if (!finished)
            {
                lock (gate)
                {
                    closing = true;
                    if (error == null)
                        error = new ObjectDisposedException("PngBandWriter");
                    Monitor.PulseAll(gate);
                }
                if (started)
                {
                    // a worker finishes at most the band it is compressing (well under a second); a worker stuck in a
                    // write is left behind after 10 s in all (background thread, its file is closed below)
                    DateTime deadline = DateTime.UtcNow.AddSeconds(10);
                    foreach (Thread t in workers)
                    {
                        try
                        {
                            int ms = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                            t.Join(ms > 0 ? ms : 0);
                        }
                        catch { }
                    }
                }
            }
            file.Abort();
        }
    }

    /// <summary>The file side shared by both writers: signature, header, chunks, the zlib frame, end and clean-up.</summary>
    internal sealed class PngFile
    {
        private static readonly byte[] Signature = { 137, 80, 78, 71, 13, 10, 26, 10 };

        private readonly Stream stream;
        private readonly string path;              // final name when we own the file (null for a caller's stream)
        private readonly bool leaveOpen;
        private bool closed;
        private uint adler = 1;

        public readonly int Width, Height, Channels, Stride;
        public long Rows, Written;
        public int Segments;

        public static PngFile Open(string path, int width, int height, int channels)
        {
            Check(width, height, channels);
            if (string.IsNullOrEmpty(path))
                throw new ArgumentNullException("path");
            string part = path + ".part";
            FileStream fs = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20);
            return new PngFile(fs, path, false, width, height, channels);
        }

        private static void Check(int width, int height, int channels)
        {
            if (width < 1 || height < 1 || width > 65000 || height > 65000)
                throw new ArgumentOutOfRangeException("width", "PNG size must be 1..65000 x 1..65000, not " + width + "x" + height);
            if (channels < 1 || channels > 4)
                throw new ArgumentOutOfRangeException("channels", "1 to 4 channels");
        }

        public PngFile(Stream s, string finalPath, bool leaveOpen, int width, int height, int channels)
        {
            Check(width, height, channels);
            if (s == null)
                throw new ArgumentNullException("stream");
            stream = s;
            path = finalPath;
            this.leaveOpen = leaveOpen;
            Width = width;
            Height = height;
            Channels = channels;
            Stride = width * channels;
            try
            {
                stream.Write(Signature, 0, 8);
                Written = 8;
                byte[] ihdr = new byte[13];
                PngCodec.PutBE(ihdr, 0, (uint)width);
                PngCodec.PutBE(ihdr, 4, (uint)height);
                ihdr[8] = 8;                                            // bits per channel
                ihdr[9] = (byte)(channels == 1 ? 0 : channels == 2 ? 4 : channels == 3 ? 2 : 6);
                WriteChunk("IHDR", ihdr, 0, 13);
            }
            catch
            {
                Abort();
                throw;
            }
        }

        public void CheckOpen()
        {
            if (closed)
                throw new ObjectDisposedException("PNG file");
        }

        public void AddText(string keyword, string text)
        {
            CheckOpen();
            if (Segments > 0)
                throw new InvalidOperationException("PNG text must come before the pixels");
            if (string.IsNullOrEmpty(keyword) || keyword.Length > 79)
                throw new ArgumentException("keyword must be 1-79 characters");
            byte[] k = Latin1(keyword);
            byte[] t = Latin1(text ?? "");
            byte[] data = new byte[k.Length + 1 + t.Length];
            Buffer.BlockCopy(k, 0, data, 0, k.Length);
            Buffer.BlockCopy(t, 0, data, k.Length + 1, t.Length);
            WriteChunk("tEXt", data, 0, data.Length);
        }

        // PNG text is Latin-1; other characters become '?' (no Encoding lookup: Mono's code page tables are optional)
        private static byte[] Latin1(string s)
        {
            byte[] b = new byte[s.Length];
            for (int i = 0; i < s.Length; i++)
                b[i] = s[i] < 256 ? (byte)s[i] : (byte)'?';
            return b;
        }

        private void WriteChunk(string type, byte[] data, int offset, int length)
        {
            byte[] head = new byte[8];
            PngCodec.PutBE(head, 0, (uint)length);
            for (int i = 0; i < 4; i++)
                head[4 + i] = (byte)type[i];
            uint crc = PngCodec.Crc32(PngCodec.Crc32(0, head, 4, 4), data, offset, length);
            byte[] tail = new byte[4];
            PngCodec.PutBE(tail, 0, crc);
            stream.Write(head, 0, 8);
            stream.Write(data, offset, length);
            stream.Write(tail, 0, 4);
            Written += 12 + length;
        }

        /// <summary>A finished IDAT chunk from PngSegmentEncoder (length, type, data and CRC already in place).</summary>
        public void WriteSegment(byte[] chunk, int length, uint segmentAdler, long filteredBytes, int rows)
        {
            CheckOpen();
            stream.Write(chunk, 0, length);
            Written += length;
            adler = Segments == 0 ? segmentAdler : PngCodec.Adler32Combine(adler, segmentAdler, filteredBytes);
            Segments++;
            Rows += rows;
        }

        public void Finish()
        {
            CheckOpen();
            if (Rows != Height)
                throw new InvalidOperationException("the picture has " + Rows + " of " + Height + " rows");
            // last IDAT: zlib header if no segment carried it (cannot happen with Height >= 1), the final empty
            // fixed-Huffman block (bits 1,01,0000000 = 03 00) and the Adler-32 of all filtered bytes
            byte[] end = new byte[6];
            end[0] = 0x03;
            end[1] = 0x00;
            PngCodec.PutBE(end, 2, adler);
            WriteChunk("IDAT", end, 0, 6);
            WriteChunk("IEND", end, 0, 0);
            stream.Flush();
            closed = true;
            if (!leaveOpen)
                stream.Close();
            if (path != null)
            {
                if (File.Exists(path))
                    File.Delete(path);
                File.Move(path + ".part", path);
            }
        }

        /// <summary>Closes and, for our own file, deletes the part file. Never throws; nothing happens after Finish.</summary>
        public void Abort()
        {
            if (closed)
                return;
            closed = true;
            try
            {
                if (!leaveOpen)
                    stream.Close();
            }
            catch { }
            if (path != null)
            {
                try { File.Delete(path + ".part"); } catch { }
            }
        }
    }

    /// <summary>Filters a band of raw rows and compresses it into one IDAT chunk (one worker owns one encoder).</summary>
    internal sealed class PngSegmentEncoder
    {
        private readonly int stride, bpp;
        private readonly PngDeflater deflater = new PngDeflater();
        private readonly byte[] zeroRow;
        private readonly byte[][] rowBuf = new byte[2][];
        private byte[] filtered = new byte[0];

        public PngFilter Filter = PngFilter.AdaptiveFast;
        public int InputChannels;       // 0 = the picture's channels
        public bool BottomUp;

        public PngSegmentEncoder(int stride, int bpp)
        {
            this.stride = stride;
            this.bpp = bpp;
            zeroRow = new byte[stride];
        }

        /// <summary>Returns the chunk length in chunk (grown when needed); prev = raw row above (null: first row).</summary>
        public int Encode(byte[] raw, int offset, int rows, byte[] prev, bool first, ref byte[] chunk, out uint adler, out long filteredBytes)
        {
            int line = stride + 1;
            long need = (long)rows * line;
            if (need > int.MaxValue / 2)
                throw new ArgumentOutOfRangeException("rows", "band too big");
            if (filtered.Length < need)
                filtered = new byte[need];
            int inCh = InputChannels == 0 ? bpp : InputChannels;
            int inStride = stride / bpp * inCh;
            byte[] above = prev ?? zeroRow;
            int aboveOff = 0;
            for (int r = 0; r < rows; r++)
            {
                byte[] cur = raw;
                int curOff = offset + (BottomUp ? rows - 1 - r : r) * inStride;
                if (inCh != bpp)
                {
                    // two row buffers in turn, so the row above stays valid
                    byte[] b = rowBuf[r & 1] ?? (rowBuf[r & 1] = new byte[stride]);
                    PngCodec.CopyRow(raw, curOff, stride / bpp, inCh, bpp, b, 0);
                    cur = b;
                    curOff = 0;
                }
                PngCodec.FilterRow(Filter, cur, curOff, above, aboveOff, stride, bpp, filtered, r * line);
                above = cur;
                aboveOff = curOff;
            }
            int n = (int)need;
            adler = PngCodec.Adler32(1, filtered, 0, n);
            filteredBytes = n;
            int head = first ? 10 : 8;              // length + "IDAT" (+ zlib header 78 01 in the first chunk)
            int len = deflater.Compress(filtered, 0, n, ref chunk, head);
            PngCodec.PutBE(chunk, 0, (uint)(len - 8));
            chunk[4] = (byte)'I'; chunk[5] = (byte)'D'; chunk[6] = (byte)'A'; chunk[7] = (byte)'T';
            if (first)
            {
                chunk[8] = 0x78;                    // deflate, 32K window
                chunk[9] = 0x01;                    // fastest; (0x7801 % 31 == 0)
            }
            if (chunk.Length < len + 4)
                Array.Resize(ref chunk, len + 4);
            PngCodec.PutBE(chunk, len, PngCodec.Crc32(0, chunk, 4, len - 4));
            return len + 4;
        }
    }

    /// <summary>CRC-32, Adler-32 and the PNG row filters.</summary>
    internal static class PngCodec
    {
        private static readonly uint[] CrcTable = MakeCrc();
        private static readonly byte[] Abs = MakeAbs();     // |signed byte| for the adaptive filter choice

        private static uint[] MakeCrc()
        {
            // slicing-by-4: 4 tables of 256
            uint[] t = new uint[1024];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int k = 0; k < 8; k++)
                    c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                t[n] = c;
            }
            for (int n = 0; n < 256; n++)
            {
                uint c = t[n];
                for (int k = 1; k < 4; k++)
                {
                    c = t[c & 0xFF] ^ (c >> 8);
                    t[k * 256 + n] = c;
                }
            }
            return t;
        }

        private static byte[] MakeAbs()
        {
            byte[] a = new byte[256];
            for (int i = 0; i < 256; i++)
                a[i] = (byte)(i < 128 ? i : 256 - i);
            return a;
        }

        public static void PutBE(byte[] b, int o, uint v)
        {
            b[o] = (byte)(v >> 24);
            b[o + 1] = (byte)(v >> 16);
            b[o + 2] = (byte)(v >> 8);
            b[o + 3] = (byte)v;
        }

        public static uint Crc32(uint crc, byte[] b, int o, int n)
        {
            uint[] t = CrcTable;
            uint c = ~crc;
            int end = o + n;
            while (o + 4 <= end)
            {
                c ^= (uint)(b[o] | b[o + 1] << 8 | b[o + 2] << 16 | b[o + 3] << 24);
                c = t[768 + (c & 0xFF)] ^ t[512 + ((c >> 8) & 0xFF)] ^ t[256 + ((c >> 16) & 0xFF)] ^ t[c >> 24];
                o += 4;
            }
            while (o < end)
                c = t[(c ^ b[o++]) & 0xFF] ^ (c >> 8);
            return ~c;
        }

        public static uint Adler32(uint adler, byte[] b, int o, int n)
        {
            uint a = adler & 0xFFFF, s = adler >> 16;
            while (n > 0)
            {
                int k = n < 5552 ? n : 5552;        // the largest run that cannot overflow 32 bits
                n -= k;
                int end = o + k;
                while (o + 4 <= end)
                {
                    a += b[o]; s += a;
                    a += b[o + 1]; s += a;
                    a += b[o + 2]; s += a;
                    a += b[o + 3]; s += a;
                    o += 4;
                }
                while (o < end)
                {
                    a += b[o++]; s += a;
                }
                a %= 65521;
                s %= 65521;
            }
            return a | s << 16;
        }

        /// <summary>Adler-32 of A followed by B from both checksums and B's length.</summary>
        // Ported from zlib's adler32.c (adler32_combine_), Copyright (C) 1995-2011, 2016 Mark Adler, under the zlib licence:
        // "This software is provided 'as-is', without any express or implied warranty. In no event will the authors be
        // held liable for any damages arising from the use of this software. Permission is granted to anyone to use this
        // software for any purpose, including commercial applications, and to alter it and redistribute it freely,
        // subject to the following restrictions: 1. The origin of this software must not be misrepresented; you must not
        // claim that you wrote the original software. If you use this software in a product, an acknowledgment in the
        // product documentation would be appreciated but is not required. 2. Altered source versions must be plainly
        // marked as such, and must not be misrepresented as being the original software. 3. This notice may not be
        // removed or altered from any source distribution." This C# version is an altered version of that function.
        public static uint Adler32Combine(uint a1, uint a2, long len2)
        {
            const uint Base = 65521;
            uint rem = (uint)(len2 % Base);
            uint sum1 = a1 & 0xFFFF;
            uint sum2 = (uint)((ulong)rem * sum1 % Base);
            sum1 += (a2 & 0xFFFF) + Base - 1;
            sum2 += (a1 >> 16) + (a2 >> 16) + Base - rem;
            if (sum1 >= Base) sum1 -= Base;
            if (sum1 >= Base) sum1 -= Base;
            if (sum2 >= Base << 1) sum2 -= Base << 1;
            if (sum2 >= Base) sum2 -= Base;
            return sum1 | sum2 << 16;
        }

        /// <summary>Copies one row of width pixels, keeping the first outCh of every inCh bytes.</summary>
        public static void CopyRow(byte[] src, int so, int width, int inCh, int outCh, byte[] dst, int d)
        {
            if (inCh == outCh)
            {
                Buffer.BlockCopy(src, so, dst, d, width * inCh);
                return;
            }
            if (inCh == 4 && outCh == 3)
            {
                for (int x = 0; x < width; x++)
                {
                    dst[d] = src[so];
                    dst[d + 1] = src[so + 1];
                    dst[d + 2] = src[so + 2];
                    d += 3;
                    so += 4;
                }
                return;
            }
            for (int x = 0; x < width; x++)
            {
                for (int c = 0; c < outCh; c++)
                    dst[d + c] = src[so + c];
                d += outCh;
                so += inCh;
            }
        }

        /// <summary>Writes the filter type byte and the filtered row to dst[d...]; up = the raw row above.</summary>
        public static void FilterRow(PngFilter mode, byte[] x, int xo, byte[] up, int uo, int n, int bpp, byte[] dst, int d)
        {
            int type = (int)mode;
            if (mode == PngFilter.Adaptive || mode == PngFilter.AdaptiveFast)
                type = Choose(mode == PngFilter.Adaptive, x, xo, up, uo, n, bpp);
            dst[d++] = (byte)type;
            switch (type)
            {
                case 0:
                    Buffer.BlockCopy(x, xo, dst, d, n);
                    break;
                case 1:
                    for (int i = 0; i < bpp; i++)
                        dst[d + i] = x[xo + i];
                    for (int i = bpp; i < n; i++)
                        dst[d + i] = (byte)(x[xo + i] - x[xo + i - bpp]);
                    break;
                case 2:
                    for (int i = 0; i < n; i++)
                        dst[d + i] = (byte)(x[xo + i] - up[uo + i]);
                    break;
                case 3:
                    for (int i = 0; i < bpp; i++)
                        dst[d + i] = (byte)(x[xo + i] - (up[uo + i] >> 1));
                    for (int i = bpp; i < n; i++)
                        dst[d + i] = (byte)(x[xo + i] - ((x[xo + i - bpp] + up[uo + i]) >> 1));
                    break;
                default:
                    for (int i = 0; i < bpp; i++)
                        dst[d + i] = (byte)(x[xo + i] - up[uo + i]);       // Paeth with a = c = 0 picks b
                    for (int i = bpp; i < n; i++)
                        dst[d + i] = (byte)(x[xo + i] - Paeth(x[xo + i - bpp], up[uo + i], up[uo + i - bpp]));
                    break;
            }
        }

        private static int Paeth(int a, int b, int c)
        {
            int pa = b - c, pb = a - c, pc = a + b - c - c;
            if (pa < 0) pa = -pa;
            if (pb < 0) pb = -pb;
            if (pc < 0) pc = -pc;
            return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
        }

        // least sum of |signed filtered byte|; ties go to the lower type
        private static int Choose(bool all, byte[] x, int xo, byte[] up, int uo, int n, int bpp)
        {
            byte[] abs = Abs;
            long s0 = 0, s1 = 0, s2 = 0, s3 = 0, s4 = 0;
            for (int i = 0; i < bpp; i++)
            {
                int v = x[xo + i], b = up[uo + i];
                s0 += abs[v];
                s1 += abs[v];
                s2 += abs[(v - b) & 0xFF];
                s3 += abs[(v - (b >> 1)) & 0xFF];
                s4 += abs[(v - b) & 0xFF];
            }
            if (all)
            {
                for (int i = bpp; i < n; i++)
                {
                    int v = x[xo + i], a = x[xo + i - bpp], b = up[uo + i], c = up[uo + i - bpp];
                    s0 += abs[v];
                    s1 += abs[(v - a) & 0xFF];
                    s2 += abs[(v - b) & 0xFF];
                    s3 += abs[(v - ((a + b) >> 1)) & 0xFF];
                    s4 += abs[(v - Paeth(a, b, c)) & 0xFF];
                }
            }
            else
            {
                for (int i = bpp; i < n; i++)
                {
                    int v = x[xo + i];
                    s0 += abs[v];
                    s1 += abs[(v - x[xo + i - bpp]) & 0xFF];
                    s2 += abs[(v - up[uo + i]) & 0xFF];
                }
                s3 = s4 = long.MaxValue;
            }
            int best = 0;
            long bs = s0;
            if (s1 < bs) { best = 1; bs = s1; }
            if (s2 < bs) { best = 2; bs = s2; }
            if (s3 < bs) { best = 3; bs = s3; }
            if (s4 < bs) { best = 4; }
            return best;
        }
    }

    /// <summary>
    /// A fast deflate compressor (RFC 1951) in the manner of miniz level 1 / zlib's deflate_fast: greedy LZ77 with one
    /// hash probe per position (4-byte hash, 32K window), dynamic Huffman blocks of up to 32K symbols, stored blocks
    /// when they are smaller (noise). Compress turns one buffer into a run of non-final blocks ending on a byte boundary
    /// (an empty stored block, like Z_SYNC_FLUSH), so such runs can be concatenated into one stream.
    /// </summary>
    internal sealed class PngDeflater
    {
        private const int HashBits = 15;
        private const int Window = 32768;
        private const int MaxMatch = 258;
        private const int BlockSymbols = 1 << 15;
        private const int LitCodes = 286, DistCodes = 30;

        private static readonly byte[] LenExtra = { 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0 };
        private static readonly short[] LenBase = { 3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258 };
        private static readonly byte[] DistExtra = { 0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13 };
        private static readonly int[] DistBase = { 1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193, 257, 385, 513, 769, 1025, 1537, 2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577 };
        private static readonly byte[] ClOrder = { 16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15 };
        private static readonly byte[] LenSym = new byte[MaxMatch + 1];     // match length -> length code - 257
        private static readonly byte[] DistSym = new byte[512];             // like zlib's _dist_code

        static PngDeflater()
        {
            for (int c = 0; c < 29; c++)
            {
                for (int l = LenBase[c]; l < LenBase[c] + (1 << LenExtra[c]) && l <= MaxMatch; l++)
                    LenSym[l] = (byte)c;
            }
            LenSym[MaxMatch] = 28;
            for (int c = 0; c < DistCodes; c++)
            {
                for (int d = DistBase[c] - 1; d < DistBase[c] - 1 + (1 << DistExtra[c]); d++)
                {
                    if (d < 256)
                        DistSym[d] = (byte)c;
                    else
                        DistSym[256 + (d >> 7)] = (byte)c;
                }
            }
        }

        private static int DistCode(int dist)
        {
            int d = dist - 1;
            return d < 256 ? DistSym[d] : DistSym[256 + (d >> 7)];
        }

        private readonly int[] head = new int[1 << HashBits];
        private readonly int[] syms = new int[BlockSymbols];     // literal byte, or (length << 16) | distance
        private readonly int[] litFreq = new int[LitCodes], distFreq = new int[DistCodes], clFreq = new int[19];
        private readonly byte[] litLen = new byte[LitCodes], distLen = new byte[DistCodes], clLen = new byte[19];
        private readonly ushort[] litCode = new ushort[LitCodes], distCode = new ushort[DistCodes], clCode = new ushort[19];
        private readonly byte[] lens = new byte[LitCodes + DistCodes];
        private readonly int[] rle = new int[LitCodes + DistCodes];
        private readonly long[] sortKeys = new long[LitCodes];
        private readonly int[] work = new int[LitCodes];
        private readonly int[] counts = new int[LitCodes + 1];

        private byte[] dst;
        private int pos;
        private ulong bits;
        private int nbits;

        /// <summary>Compresses src[start..start+count) to dst[dstOffset...]; returns the end offset (dst may grow).</summary>
        public int Compress(byte[] src, int start, int count, ref byte[] output, int dstOffset)
        {
            dst = output;
            pos = dstOffset;
            bits = 0;
            nbits = 0;
            for (int i = 0; i < head.Length; i++)
                head[i] = int.MinValue;
            int end = start + count;
            int p = start, blockStart = start, n = 0;
            int last = end - 4;
            int[] h = head, s = syms, lf = litFreq, df = distFreq;
            while (p <= last)
            {
                uint v = (uint)(src[p] | src[p + 1] << 8 | src[p + 2] << 16 | src[p + 3] << 24);
                int hi = (int)((v * 2654435761u) >> (32 - HashBits));
                int cand = h[hi];
                h[hi] = p;
                if (cand >= start && p - cand <= Window
                    && src[cand] == (byte)v && src[cand + 1] == (byte)(v >> 8) && src[cand + 2] == (byte)(v >> 16) && src[cand + 3] == (byte)(v >> 24))
                {
                    int max = end - p < MaxMatch ? end - p : MaxMatch;
                    int len = 4;
                    while (len < max && src[cand + len] == src[p + len])
                        len++;
                    int dist = p - cand;
                    s[n++] = len << 16 | dist;
                    lf[257 + LenSym[len]]++;
                    df[DistCode(dist)]++;
                    p += len;
                }
                else
                {
                    s[n++] = src[p];
                    lf[src[p]]++;
                    p++;
                }
                if (n == BlockSymbols)
                {
                    FlushBlock(src, blockStart, p, n);
                    blockStart = p;
                    n = 0;
                }
            }
            while (p < end)
            {
                s[n++] = src[p];
                lf[src[p]]++;
                p++;
                if (n == BlockSymbols)
                {
                    FlushBlock(src, blockStart, p, n);
                    blockStart = p;
                    n = 0;
                }
            }
            if (n > 0)
                FlushBlock(src, blockStart, p, n);
            // empty stored block: ends the run on a byte boundary
            Ensure(16);
            Put(0, 3);
            AlignToByte();
            dst[pos++] = 0; dst[pos++] = 0; dst[pos++] = 0xFF; dst[pos++] = 0xFF;
            output = dst;
            dst = null;
            return pos;
        }

        private void Ensure(long more)
        {
            if (pos + more + 16 > dst.Length)
            {
                long size = Math.Max((long)dst.Length * 3 / 2, pos + more + 4096);
                if (size > int.MaxValue - 64)
                    size = int.MaxValue - 64;
                Array.Resize(ref dst, (int)size);
            }
        }

        private void Put(uint value, int count)
        {
            bits |= (ulong)value << nbits;
            nbits += count;
            if (nbits >= 32)
            {
                byte[] d = dst;
                int o = pos;
                d[o] = (byte)bits;
                d[o + 1] = (byte)(bits >> 8);
                d[o + 2] = (byte)(bits >> 16);
                d[o + 3] = (byte)(bits >> 24);
                pos = o + 4;
                bits >>= 32;
                nbits -= 32;
            }
        }

        private void AlignToByte()
        {
            while (nbits > 0)
            {
                dst[pos++] = (byte)bits;
                bits >>= 8;
                nbits -= 8;
            }
            bits = 0;
            nbits = 0;
        }

        private void FlushBlock(byte[] src, int from, int to, int n)
        {
            int raw = to - from;
            Ensure(raw + (raw / 65535 + 1) * 5 + 600);
            litFreq[256]++;                                     // end of block
            int used = 0, one = 0;
            for (int i = 0; i < DistCodes; i++)
            {
                if (distFreq[i] != 0) { used++; one = i; }
            }
            // a Huffman code needs two symbols to be complete (zlib refuses some incomplete ones)
            if (used == 0) { distFreq[0] = 1; distFreq[1] = 1; }
            else if (used == 1) distFreq[one == 0 ? 1 : 0] = 1;
            Lengths(litFreq, LitCodes, 15, litLen);
            Lengths(distFreq, DistCodes, 15, distLen);
            int hlit = LitCodes, hdist = DistCodes;
            while (hlit > 257 && litLen[hlit - 1] == 0) hlit--;
            while (hdist > 1 && distLen[hdist - 1] == 0) hdist--;
            Buffer.BlockCopy(litLen, 0, lens, 0, hlit);
            Buffer.BlockCopy(distLen, 0, lens, hlit, hdist);
            int nr = Rle(hlit + hdist);
            used = 0;
            for (int i = 0; i < 19; i++)
            {
                if (clFreq[i] != 0) { used++; one = i; }
            }
            if (used == 1) clFreq[one == 0 ? 1 : 0] = 1;
            Lengths(clFreq, 19, 7, clLen);
            int hclen = 19;
            while (hclen > 4 && clLen[ClOrder[hclen - 1]] == 0) hclen--;

            long cost = 17 + 3 * hclen;
            for (int i = 0; i < nr; i++)
            {
                int sym = rle[i] & 0xFF;
                cost += clLen[sym] + (sym == 16 ? 2 : sym == 17 ? 3 : sym == 18 ? 7 : 0);
            }
            for (int i = 0; i < 256; i++)
                cost += (long)litFreq[i] * litLen[i];
            cost += litLen[256];
            for (int c = 0; c < 29; c++)
                cost += (long)litFreq[257 + c] * (litLen[257 + c] + LenExtra[c]);
            for (int c = 0; c < DistCodes; c++)
                cost += (long)distFreq[c] * (distLen[c] + DistExtra[c]);
            long storedCost = (long)raw * 8 + (raw / 65535 + 1) * (3 + 7 + 32);

            if (cost >= storedCost)
            {
                WriteStored(src, from, raw);
            }
            else
            {
                Codes(litLen, LitCodes, litCode);
                Codes(distLen, DistCodes, distCode);
                Codes(clLen, 19, clCode);
                Put(0, 1);              // not the last block
                Put(2, 2);              // dynamic Huffman
                Put((uint)(hlit - 257), 5);
                Put((uint)(hdist - 1), 5);
                Put((uint)(hclen - 4), 4);
                for (int i = 0; i < hclen; i++)
                    Put(clLen[ClOrder[i]], 3);
                for (int i = 0; i < nr; i++)
                {
                    int sym = rle[i] & 0xFF, extra = rle[i] >> 8;
                    Put(clCode[sym], clLen[sym]);
                    if (sym == 16) Put((uint)extra, 2);
                    else if (sym == 17) Put((uint)extra, 3);
                    else if (sym == 18) Put((uint)extra, 7);
                }
                WriteSymbols(n);
                Put(litCode[256], litLen[256]);
            }
            Array.Clear(litFreq, 0, LitCodes);
            Array.Clear(distFreq, 0, DistCodes);
            Array.Clear(clFreq, 0, 19);
        }

        private void WriteSymbols(int n)
        {
            int[] s = syms;
            ushort[] lc = litCode, dc = distCode;
            byte[] ll = litLen, dl = distLen;
            for (int i = 0; i < n; i++)
            {
                int v = s[i];
                if (v < 256)
                {
                    Put(lc[v], ll[v]);
                    continue;
                }
                int len = v >> 16, dist = v & 0xFFFF;
                int lsym = LenSym[len];
                Put(lc[257 + lsym], ll[257 + lsym]);
                if (LenExtra[lsym] != 0)
                    Put((uint)(len - LenBase[lsym]), LenExtra[lsym]);
                int dsym = DistCode(dist);
                Put(dc[dsym], dl[dsym]);
                if (DistExtra[dsym] != 0)
                    Put((uint)(dist - DistBase[dsym]), DistExtra[dsym]);
            }
        }

        private void WriteStored(byte[] src, int from, int raw)
        {
            while (raw > 0)
            {
                int k = raw < 65535 ? raw : 65535;
                Put(0, 3);              // not last, stored
                AlignToByte();
                dst[pos++] = (byte)k; dst[pos++] = (byte)(k >> 8);
                dst[pos++] = (byte)~k; dst[pos++] = (byte)(~k >> 8);
                Buffer.BlockCopy(src, from, dst, pos, k);
                pos += k;
                from += k;
                raw -= k;
            }
        }

        // code length run-length coding (RFC 1951 3.2.7): items are symbol | extra << 8; counts go to clFreq
        private int Rle(int total)
        {
            int nr = 0, i = 0;
            while (i < total)
            {
                int cur = lens[i], run = 1;
                while (i + run < total && lens[i + run] == cur)
                    run++;
                i += run;
                if (cur == 0)
                {
                    while (run >= 11)
                    {
                        int r = run < 138 ? run : 138;
                        rle[nr++] = 18 | (r - 11) << 8; clFreq[18]++;
                        run -= r;
                    }
                    if (run >= 3)
                    {
                        rle[nr++] = 17 | (run - 3) << 8; clFreq[17]++;
                        run = 0;
                    }
                }
                else
                {
                    rle[nr++] = cur; clFreq[cur]++;
                    run--;
                    while (run >= 3)
                    {
                        int r = run < 6 ? run : 6;
                        rle[nr++] = 16 | (r - 3) << 8; clFreq[16]++;
                        run -= r;
                    }
                }
                while (run > 0)
                {
                    rle[nr++] = cur; clFreq[cur]++;
                    run--;
                }
            }
            return nr;
        }

        // Huffman code lengths limited to maxBits: Moffat-Katajainen in place on the sorted frequencies, then the
        // length counts are squeezed under maxBits the way miniz does (tdefl_huffman_enforce_max_code_size).
        private void Lengths(int[] freq, int n, int maxBits, byte[] lengths)
        {
            int m = 0;
            for (int i = 0; i < n; i++)
            {
                lengths[i] = 0;
                if (freq[i] != 0)
                    sortKeys[m++] = (long)freq[i] << 16 | (uint)i;
            }
            if (m == 0)
                return;
            Array.Sort(sortKeys, 0, m);
            if (m == 1)
            {
                lengths[(int)(sortKeys[0] & 0xFFFF)] = 1;
                return;
            }
            int[] a = work;
            for (int i = 0; i < m; i++)
                a[i] = (int)(sortKeys[i] >> 16);
            MinimumRedundancy(a, m);
            int[] num = counts;
            Array.Clear(num, 0, num.Length);
            for (int i = 0; i < m; i++)
                num[a[i] < m ? a[i] : m]++;
            for (int i = maxBits + 1; i <= m; i++)
                num[maxBits] += num[i];
            long total = 0;
            for (int i = maxBits; i > 0; i--)
                total += (long)num[i] << (maxBits - i);
            while (total != 1L << maxBits)
            {
                num[maxBits]--;
                for (int i = maxBits - 1; i > 0; i--)
                {
                    if (num[i] != 0)
                    {
                        num[i]--;
                        num[i + 1] += 2;
                        break;
                    }
                }
                total--;
            }
            // least frequent symbols get the longest codes
            int k = 0;
            for (int len = maxBits; len > 0; len--)
            {
                for (int j = num[len]; j > 0; j--)
                    lengths[(int)(sortKeys[k++] & 0xFFFF)] = (byte)len;
            }
        }

        private static void MinimumRedundancy(int[] a, int n)
        {
            int root, leaf, next, avbl, used, dpth;
            a[0] += a[1];
            root = 0;
            leaf = 2;
            for (next = 1; next < n - 1; next++)
            {
                if (leaf >= n || a[root] < a[leaf]) { a[next] = a[root]; a[root++] = next; }
                else a[next] = a[leaf++];
                if (leaf >= n || (root < next && a[root] < a[leaf])) { a[next] += a[root]; a[root++] = next; }
                else a[next] += a[leaf++];
            }
            a[n - 2] = 0;
            for (next = n - 3; next >= 0; next--)
                a[next] = a[a[next]] + 1;
            avbl = 1;
            used = dpth = 0;
            root = n - 2;
            next = n - 1;
            while (avbl > 0)
            {
                while (root >= 0 && a[root] == dpth) { used++; root--; }
                while (avbl > used) { a[next--] = dpth; avbl--; }
                avbl = 2 * used;
                dpth++;
                used = 0;
            }
        }

        // canonical codes, bit-reversed because deflate sends Huffman codes from the top bit down into an LSB-first stream
        private static void Codes(byte[] lengths, int n, ushort[] codes)
        {
            int[] count = new int[16], next = new int[16];
            for (int i = 0; i < n; i++)
                count[lengths[i]]++;
            count[0] = 0;
            int code = 0;
            for (int b = 1; b < 16; b++)
            {
                code = (code + count[b - 1]) << 1;
                next[b] = code;
            }
            for (int i = 0; i < n; i++)
            {
                int len = lengths[i];
                if (len == 0)
                {
                    codes[i] = 0;
                    continue;
                }
                int c = next[len]++, r = 0;
                for (int b = 0; b < len; b++)
                {
                    r = r << 1 | (c & 1);
                    c >>= 1;
                }
                codes[i] = (ushort)r;
            }
        }
    }
}
