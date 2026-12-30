using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace CanoeShelf
{
    class Segment
    {
        public int File;
        public long Offset;
        public int Length;
    }

    class Chunk
    {
        public int N;
        public int Length;
        public List<Segment> Segments = new List<Segment>();
    }

    abstract class Transfer
    {
        public string Tid, PeerId, PeerName, Title, Error = "", Where = "";   // Where: the name of the folder it goes to
        public string State;          // starting, sending, receiving, moving, finishing, done, failed, cancelled
        public List<FileItem> Files = new List<FileItem>();
        public List<string> Dirs = new List<string>();
        public int Count;
        public long Total, Moved, Started, Ended, Activity;
        public readonly Meter Speed = new Meter();
        public readonly object Gate = new object();
        public readonly long Order = Interlocked.Increment(ref counter);
        static long counter;

        public bool Over { get { return State == "done" || State == "failed" || State == "cancelled"; } }

        public Obj Describe(string direction)
        {
            lock (Gate)
            {
                long end = Ended > 0 ? Ended : Clock.Ms;
                return new Obj().Set("tid", Tid).Set("dir", direction).Set("peer", PeerName).Set("peerId", PeerId).Set("title", Title)
                    .Set("state", State).Set("error", Error).Set("count", Count).Set("total", Total).Set("moved", Moved)
                    .Set("rate", State == "sending" || State == "receiving" || State == "moving" ? Speed.Rate(Moved) : 0)
                    .Set("ms", Started > 0 ? end - Started : 0).Set("order", Order).Set("where", Where);
            }
        }
    }

    /// <summary>
    /// Sending. The window reads the files and hands them over in chunks of up to 8 MB; four chunks
    /// travel at once, each on its own connection. Small files share a chunk, so thousands of them
    /// do not each wait for a round trip. The other PC confirms each chunk, so a dropped connection
    /// only repeats that chunk.
    /// </summary>
    class Outgoing : Transfer
    {
        public const int ChunkSize = 8 * 1024 * 1024, MaxSegments = 128, Lanes = 4;
        public readonly Wire[] Conns = new Wire[Lanes];
        readonly Dictionary<int, Chunk> pending = new Dictionary<int, Chunk>();
        int file, made;
        long offset, acked;
        public int Busy;
        public string FolderId;

        public Chunk Next()
        {
            lock (Gate)
            {
                if (State != "sending") return null;
                var c = new Chunk { N = made };
                while (file < Files.Count && c.Length < ChunkSize && c.Segments.Count < MaxSegments)
                {
                    var f = Files[file];
                    int len = (int)Math.Min(f.Size - offset, ChunkSize - c.Length);
                    if (len > 0) c.Segments.Add(new Segment { File = file, Offset = offset, Length = len });
                    c.Length += len;
                    offset += len;
                    if (offset >= f.Size) { file++; offset = 0; }
                }
                if (c.Length == 0) return null;
                pending[made++] = c;
                return c;
            }
        }

        public Chunk Pending(int n)
        {
            lock (Gate) { Chunk c; return pending.TryGetValue(n, out c) ? c : null; }
        }

        /// <summary>True when that was the last one.</summary>
        public bool Acked(Chunk c)
        {
            lock (Gate)
            {
                if (pending.Remove(c.N)) acked += c.Length;
                return State == "sending" && acked == Total;
            }
        }

        public void CloseLanes()
        {
            for (int i = 0; i < Lanes; i++) { var w = Interlocked.Exchange(ref Conns[i], null); if (w != null) w.Dispose(); }
        }
    }

    class Incoming : Transfer
    {
        public string Dest, Staging, Result;
        public readonly HashSet<Wire> Lanes = new HashSet<Wire>();
        readonly HashSet<string> have = new HashSet<string>();
        long haveBytes;

        public void Got(Segment s)
        {
            if (have.Add(s.File + ":" + s.Offset + ":" + s.Length)) haveBytes += s.Length;
        }
        public bool Complete { get { return haveBytes == Total; } }
    }

    partial class Engine
    {
        readonly Config config;
        readonly Peers peers;
        readonly Dictionary<string, Outgoing> sending = new Dictionary<string, Outgoing>();
        readonly Dictionary<string, Incoming> receiving = new Dictionary<string, Incoming>();
        TcpListener listener;
        int handshakes;
        public Action<string, string> Notify = (a, b) => { };

        public Engine(Config c, Peers p) { config = c; peers = p; }

        public int Listen(IPAddress bind, int port)
        {
            CleanStaging();
            try { listener = new TcpListener(bind, port); listener.ExclusiveAddressUse = true; listener.Start(64); }
            catch (SocketException) { listener = new TcpListener(bind, 0); listener.Start(64); }
            Run(AcceptLoop);
            Run(Reaper);
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        static void Run(ThreadStart t) { new Thread(t) { IsBackground = true }.Start(); }

        public List<object> Describe()
        {
            var list = new List<Obj>();
            lock (sending) list.AddRange(sending.Values.Select(o => o.Describe("out")));
            lock (receiving) list.AddRange(receiving.Values.Select(i => i.Describe("in")));
            lock (moves) list.AddRange(moves.Values.Select(m => m.Describe("move")));
            return list.OrderByDescending(o => (long)o["order"]).Cast<object>().ToList();
        }

        public bool Active
        {
            get
            {
                lock (sending) if (sending.Values.Any(o => !o.Over)) return true;
                lock (receiving) if (receiving.Values.Any(o => !o.Over)) return true;
                lock (moves) return moves.Values.Any(o => !o.Over);
            }
        }

        // ---------------------------------------------------------------- sending

        public Outgoing Find(string tid) { lock (sending) { Outgoing o; return sending.TryGetValue(tid, out o) ? o : null; } }

        public string Send(string peerId, string folderId, string folderName, List<FileItem> files, List<string> dirs)
        {
            if (files.Count == 0 && dirs.Count == 0) throw new InvalidDataException("Nothing to send");
            if (!config.IsVerified(peerId)) throw new InvalidDataException("Connect to that PC first");
            var tops = files.Select(f => f.Path).Concat(dirs).Select(p => p.Split('/')[0]).Distinct().ToList();
            var o = new Outgoing
            {
                Tid = Util.RandomHex(16), PeerId = peerId, PeerName = peers.NameOf(peerId), FolderId = folderId, Where = folderName, State = "starting", Files = files, Dirs = dirs,
                Count = files.Count, Total = files.Sum(f => f.Size), Activity = Clock.Ms,
                Title = tops.Count == 1 ? tops[0] : tops[0] + " + " + (tops.Count - 1) + " more"
            };
            lock (sending) sending[o.Tid] = o;
            Run(() => Offer(o));
            return o.Tid;
        }

        void Offer(Outgoing o)
        {
            try
            {
                using (var w = peers.Connect(o.PeerId))
                {
                    w.Send(Ask("offer").Set("tid", o.Tid).Set("title", o.Title).Set("count", o.Count).Set("bytes", o.Total).Set("folder", o.FolderId));
                    var a = w.Receive(Wire.SmallMessage);
                    if (!Json.Bool(a, "ok")) { End(o, "failed", Json.Str(a, "error")); return; }
                    w.S.ReadTimeout = w.S.WriteTimeout = 60000;
                    w.Send(new Obj().Set("dirs", o.Dirs).Set("files", o.Files.Select(f => new object[] { f.Path, f.Size, f.Mtime }).ToList()));
                    a = w.Receive(Wire.SmallMessage);
                    if (!Json.Bool(a, "ok")) { End(o, "failed", Json.Str(a, "error")); return; }
                }
                lock (o.Gate)
                {
                    if (o.Over) return;
                    o.Started = o.Activity = Clock.Ms;
                    o.State = "sending";
                }
                if (o.Total == 0) Finish(o);
            }
            catch (Exception e) { Util.Log("offer: " + e); End(o, "failed", "Could not reach " + o.PeerName); }
        }

        void End(Transfer t, string state, string error)
        {
            lock (t.Gate)
            {
                if (t.Over) return;
                t.State = state; t.Error = error ?? ""; t.Ended = Clock.Ms;
            }
            var o = t as Outgoing;
            if (o != null) o.CloseLanes();
        }

        public void Fail(Outgoing o, string error)
        {
            End(o, "failed", error);
            Run(() => TellCancel(o));
        }

        Wire Lane(Outgoing o, int lane)
        {
            var w = o.Conns[lane];
            if (w != null) return w;
            long until = Clock.Ms + 45000;
            while (true)
            {
                if (o.Over) throw new OperationCanceledException();
                try
                {
                    w = peers.Connect(o.PeerId);
                    w.Send(new Obj().Set("op", "data").Set("tid", o.Tid));
                    var a = w.Receive(Wire.SmallMessage);
                    if (!Json.Bool(a, "ok"))
                    {
                        w.Dispose();
                        var why = Json.Str(a, "error");
                        End(o, why == Stopped ? "cancelled" : "failed", why == Stopped ? o.PeerName + " stopped the transfer" : why);
                        throw new OperationCanceledException();
                    }
                    w.S.ReadTimeout = 45000;
                    o.Conns[lane] = w;
                    if (o.Over) { o.CloseLanes(); throw new OperationCanceledException(); }
                    return w;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception)
                {
                    if (w != null) w.Dispose();
                    if (Clock.Ms > until) throw new IOException("Lost the connection to " + o.PeerName);
                    Thread.Sleep(700);
                }
            }
        }

        /// <summary>Passes one chunk from the window to the other PC. Returns "ok", "retry" or "stop".</summary>
        public string Push(Outgoing o, Chunk c, int lane, Stream body)
        {
            var buf = new byte[256 * 1024];
            int left = c.Length, counted = 0;
            bool readingBody = false;
            Interlocked.Increment(ref o.Busy);
            try
            {
                var w = Lane(o, lane);
                var head = new MemoryStream();
                var bw = new BinaryWriter(head);
                bw.Write(c.Segments.Count);
                foreach (var s in c.Segments) { bw.Write(s.File); bw.Write(s.Offset); bw.Write(s.Length); }
                w.S.Write(head.GetBuffer(), 0, (int)head.Length);
                while (left > 0)
                {
                    readingBody = true;
                    int n = body.Read(buf, 0, Math.Min(buf.Length, left));
                    if (n <= 0) throw new EndOfStreamException();
                    readingBody = false;
                    left -= n;
                    w.S.Write(buf, 0, n);
                    counted += n;
                    Interlocked.Add(ref o.Moved, n);
                    o.Activity = Clock.Ms;
                }
                w.S.Flush();
                if (w.ReadExact(1)[0] != 1)
                {
                    End(o, "failed", Json.Str(w.Receive(Wire.SmallMessage), "error"));
                    return "stop";
                }
                if (o.Acked(c)) Run(() => Finish(o));
                return "ok";
            }
            catch (OperationCanceledException) { Drain(body, buf, left); return "stop"; }
            catch (Exception e)
            {
                Util.Log("lane " + lane + ": " + e.Message);
                var w = Interlocked.Exchange(ref o.Conns[lane], null);
                if (w != null) w.Dispose();
                Interlocked.Add(ref o.Moved, -counted);
                if (readingBody) throw;
                Drain(body, buf, left);
                if (o.Over) return "stop";
                if (w == null) { Fail(o, "Lost the connection to " + o.PeerName); return "stop"; }
                return "retry";
            }
            finally { o.Activity = Clock.Ms; Interlocked.Decrement(ref o.Busy); }
        }

        static void Drain(Stream s, byte[] buf, int left)
        {
            try { while (left > 0) { int n = s.Read(buf, 0, Math.Min(buf.Length, left)); if (n <= 0) return; left -= n; } }
            catch (Exception) { }
        }

        void Finish(Outgoing o)
        {
            lock (o.Gate) { if (o.State != "sending") return; o.State = "finishing"; }
            o.CloseLanes();
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using (var w = peers.Connect(o.PeerId))
                    {
                        w.Send(new Obj().Set("op", "done").Set("tid", o.Tid));
                        w.S.ReadTimeout = 120000;
                        var a = w.Receive(Wire.SmallMessage);
                        if (Json.Bool(a, "ok")) End(o, "done", ""); else End(o, "failed", Json.Str(a, "error"));
                        return;
                    }
                }
                catch (Exception)
                {
                    if (attempt >= 5) { End(o, "failed", "Lost the connection before " + o.PeerName + " confirmed"); return; }
                    Thread.Sleep(1500);
                }
            }
        }

        void TellCancel(Outgoing o)
        {
            try { using (var w = peers.Connect(o.PeerId)) { w.Send(new Obj().Set("op", "cancel").Set("tid", o.Tid)); w.Receive(Wire.SmallMessage); } }
            catch (Exception) { }
        }

        public void Cancel(string tid)
        {
            var o = Find(tid);
            if (o != null) { if (!o.Over && o.State != "finishing") { End(o, "cancelled", ""); Run(() => TellCancel(o)); } return; }
            Incoming i;
            lock (receiving) i = receiving.Values.FirstOrDefault(x => x.Tid == tid);
            if (i != null && i.State == "receiving") { End(i, "cancelled", ""); Drop(i); }
            if (i == null) StopMove(tid, null);
        }

        public void ClearFinished()
        {
            lock (sending) foreach (var k in sending.Where(p => p.Value.Over).Select(p => p.Key).ToList()) sending.Remove(k);
            lock (receiving) foreach (var k in receiving.Where(p => p.Value.Over).Select(p => p.Key).ToList()) receiving.Remove(k);
            lock (moves) foreach (var k in moves.Where(p => p.Value.Over).Select(p => p.Key).ToList()) moves.Remove(k);
        }

        // -------------------------------------------------------------- receiving

        void AcceptLoop()
        {
            while (true)
            {
                TcpClient c;
                try { c = listener.AcceptTcpClient(); } catch (Exception) { Thread.Sleep(100); continue; }
                if (Interlocked.Increment(ref handshakes) > 64) { Interlocked.Decrement(ref handshakes); c.Close(); continue; }
                Run(() =>
                {
                    Wire w = null;
                    Dictionary<string, object> m = null;
                    try
                    {
                        // A caller that never finishes its handshake must not hold a slot.
                        using (new Timer(x => { if (m == null) c.Close(); }, null, 15000, Timeout.Infinite))
                        {
                            w = Wire.Server(c, config.Cert);
                            m = w.Receive(Wire.SmallMessage);
                        }
                    }
                    catch (Exception e) { Util.Log("accept: " + e.Message); }
                    finally { Interlocked.Decrement(ref handshakes); }
                    try { if (m != null) Serve(w, m); }
                    catch (Exception e) { Util.Log("serve: " + e.Message); }
                    finally { if (w != null) w.Dispose(); else c.Close(); }
                });
            }
        }

        void Serve(Wire w, Dictionary<string, object> m)
        {
            var op = Json.Str(m, "op");
            if (op == "hello" || op == "pair")
            {
                long port = Json.Num(m, "port");
                var ip = ((IPEndPoint)w.Tcp.Client.RemoteEndPoint).Address;
                if (port > 0 && port < 65536) peers.Seen(w.PeerId, Json.Str(m, "name"), new IPEndPoint(ip, (int)port), Json.Str(m, "kind"), Json.Num(m, "speed"));
            }
            if (op == "hello") { w.Send(peers.Hello("hello")); return; }
            if (m.ContainsKey("v") && Json.Num(m, "v") != Version) { Refuse(w, "The two PCs have different versions of Canoe Shelf"); return; }
            if (op == "pair") { PairAsked(w, m); return; }
            // Everything below touches files, so only PCs allowed on this screen get past here.
            if (!config.IsAllowed(w.PeerId)) { w.Send(new Obj().Set("ok", false).Set("need", "pair").Set("error", Environment.MachineName + " does not allow this PC")); return; }
            if (op == "offer") { Offered(w, m); return; }
            if (FolderRequest(w, op, m)) return;
            Incoming t;
            lock (receiving) receiving.TryGetValue(w.PeerId + Json.Str(m, "tid"), out t);
            // A repeated "done" means our first reply got lost on the way.
            while (op == "done" && t != null && t.State == "finishing") Thread.Sleep(200);
            if (op == "done" && t != null && t.State == "done") { w.Send(new Obj().Set("ok", true)); return; }
            if (op == "cancel")
            {
                if (t != null) { End(t, "cancelled", t.PeerName + " stopped the transfer"); Drop(t); }
                w.Send(new Obj().Set("ok", true));
                return;
            }
            if (t == null || t.State != "receiving") { w.Send(new Obj().Set("ok", false).Set("error", t != null && t.Error.Length > 0 ? t.Error : Stopped)); return; }
            if (op == "data") Data(w, t);
            else if (op == "done") Done(w, t);
        }

        static void Refuse(Wire w, string error) { w.Send(new Obj().Set("ok", false).Set("error", error)); }

        void Offered(Wire w, Dictionary<string, object> m)
        {
            var title = Json.Str(m, "title");
            var folder = FindFolder(Json.Str(m, "folder"), "library");
            var t = new Incoming
            {
                Tid = Json.Str(m, "tid"), PeerId = w.PeerId, PeerName = peers.NameOf(w.PeerId), State = "starting",
                Title = title.Length > 120 ? title.Substring(0, 120) : title, Count = (int)Json.Num(m, "count"), Total = Json.Num(m, "bytes"),
                Activity = Clock.Ms, Dest = folder == null ? null : folder.Path, Where = folder == null ? "" : folder.Name
            };
            if (!IsTid(t.Tid) || t.Total < 0 || t.Count < 0) { Refuse(w, "Bad request"); return; }
            if (folder == null) { Refuse(w, "That folder is no longer shared on " + Environment.MachineName); return; }
            var problem = NoRoom(folder, t.Total);
            if (problem != null) { Refuse(w, problem); return; }
            lock (receiving)
            {
                if (receiving.ContainsKey(w.PeerId + t.Tid)) { Refuse(w, "Bad request"); return; }
                receiving[w.PeerId + t.Tid] = t;
            }
            w.Send(new Obj().Set("ok", true));
            try
            {
                w.S.ReadTimeout = 60000;
                Prepare(t, w.Receive(Wire.ManifestMessage));
                lock (t.Gate) { if (t.Over) throw new IOException("Stopped"); t.State = "receiving"; t.Started = t.Activity = Clock.Ms; }
                w.Send(new Obj().Set("ok", true));
            }
            catch (IOException e)
            {
                // InvalidDataException, a bad file list, is not one of these.
                End(t, "cancelled", w.Closed ? t.PeerName + " stopped the transfer" : e.Message);
                Drop(t);
            }
            catch (Exception e)
            {
                End(t, "failed", e.Message);
                Drop(t);
                Refuse(w, e.Message);
            }
        }

        static void Prepare(Incoming t, Dictionary<string, object> m)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long sum = 0;
            foreach (var d in Json.Arr(m, "dirs")) folders.Add(Util.SafeRelative((string)d));
            foreach (object[] f in Json.Arr(m, "files"))
            {
                var item = new FileItem { Path = Util.SafeRelative((string)f[0]), Size = Convert.ToInt64(f[1]), Mtime = Convert.ToInt64(f[2]) };
                if (item.Size < 0 || !seen.Add(item.Path)) throw new InvalidDataException("Bad file list");
                sum = checked(sum + item.Size);
                t.Files.Add(item);
                var parent = Path.GetDirectoryName(item.Path);
                if (!string.IsNullOrEmpty(parent)) folders.Add(parent);
            }
            // The list has to match what was agreed to.
            if (sum != t.Total || t.Files.Count != t.Count) throw new InvalidDataException("The file list does not match the request");
            t.Staging = MakeStaging(t.Dest, t.Tid);
            foreach (var d in folders) Directory.CreateDirectory(Util.Long(Path.Combine(t.Staging, d)));
        }

        void Data(Wire w, Incoming t)
        {
            lock (t.Gate) t.Lanes.Add(w);
            int counted = 0;
            try
            {
                w.Send(new Obj().Set("ok", true));
                w.S.ReadTimeout = 60000;
                var buf = new byte[1024 * 1024];
                while (true)
                {
                    int n = BitConverter.ToInt32(w.ReadExact(4), 0);
                    if (n == 0) return;
                    if (n < 0 || n > Outgoing.MaxSegments) throw new InvalidDataException("Bad chunk");
                    var h = w.ReadExact(n * 16);
                    var segs = new List<Segment>(n);
                    for (int i = 0; i < n; i++)
                    {
                        var s = new Segment { File = BitConverter.ToInt32(h, i * 16), Offset = BitConverter.ToInt64(h, i * 16 + 4), Length = BitConverter.ToInt32(h, i * 16 + 12) };
                        if (s.File < 0 || s.File >= t.Files.Count || s.Length <= 0 || s.Length > Outgoing.ChunkSize || s.Offset < 0 || s.Offset > t.Files[s.File].Size - s.Length)
                            throw new InvalidDataException("Bad chunk");
                        segs.Add(s);
                    }
                    counted = 0;
                    foreach (var s in segs)
                    {
                        var item = t.Files[s.File];
                        FileStream fs = null;
                        try
                        {
                            try
                            {
                                fs = new FileStream(Util.Long(Path.Combine(t.Staging, item.Path)), FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite, 1);
                                fs.Position = s.Offset;
                            }
                            catch (Exception e) { Broke(w, t, e); return; }
                            int left = s.Length;
                            while (left > 0)
                            {
                                // Data arrives in pieces of up to 16 KB. Writing 1 MB at a time is much easier on the disk.
                                int want = Math.Min(buf.Length, left), have = 0;
                                while (have < want)
                                {
                                    int r = w.S.Read(buf, have, want - have);
                                    if (r <= 0) throw new EndOfStreamException();
                                    have += r; counted += r;
                                    Interlocked.Add(ref t.Moved, r);
                                    t.Activity = Clock.Ms;
                                }
                                try { fs.Write(buf, 0, have); } catch (Exception e) { Broke(w, t, e); return; }
                                left -= have;
                            }
                            if (s.Length == item.Size) { SetDate(fs, item); item.Dated = true; }
                        }
                        finally { if (fs != null) fs.Dispose(); }
                    }
                    lock (t.Gate) foreach (var s in segs) t.Got(s);
                    counted = 0;
                    w.S.WriteByte(1);
                    w.S.Flush();
                }
            }
            finally
            {
                if (counted > 0) Interlocked.Add(ref t.Moved, -counted);
                lock (t.Gate) { t.Lanes.Remove(w); Monitor.PulseAll(t.Gate); }
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetFileTime(SafeFileHandle file, IntPtr created, IntPtr accessed, ref long written);

        static void SetDate(FileStream fs, FileItem f)
        {
            if (f.Mtime <= 0) return;
            long time = 116444736000000000L + f.Mtime * 10000;   // milliseconds since 1970 to Windows file time
            SetFileTime(fs.SafeFileHandle, IntPtr.Zero, IntPtr.Zero, ref time);
        }

        void Broke(Wire w, Incoming t, Exception e)
        {
            if (t.Over) return;
            End(t, "failed", e.Message);
            try { w.S.WriteByte(2); w.Send(new Obj().Set("error", Environment.MachineName + ": " + e.Message)); } catch (Exception) { }
            Run(() => Drop(t));
        }

        static void WaitForLanes(Incoming t)
        {
            lock (t.Gate)
            {
                foreach (var l in t.Lanes) { try { l.Tcp.Close(); } catch (Exception) { } }
                long until = Clock.Ms + 10000;
                while (t.Lanes.Count > 0 && Clock.Ms < until) Monitor.Wait(t.Gate, 500);
            }
        }

        void Done(Wire w, Incoming t)
        {
            lock (t.Gate)
            {
                if (t.State != "receiving") { Refuse(w, "The transfer was stopped"); return; }
                if (!t.Complete) { Refuse(w, "Some data did not arrive"); return; }
                t.State = "finishing";
            }
            try
            {
                WaitForLanes(t);
                // Empty files never travelled, and files sent in pieces still need their date.
                foreach (var f in t.Files.Where(x => !x.Dated))
                {
                    using (var fs = new FileStream(Util.Long(Path.Combine(t.Staging, f.Path)), FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite, 1)) SetDate(fs, f);
                }
                // Same drive, so this is instant and nothing half-finished ever shows up in the folder.
                foreach (var e in Directory.GetFileSystemEntries(Util.Long(t.Staging)))
                {
                    var placed = PutAway(e, t.Dest, Path.GetFileName(e));
                    if (t.Result == null) t.Result = placed;
                }
                Drop(t);
                End(t, "done", "");
                w.Send(new Obj().Set("ok", true));
                Notify("Added to " + t.Where, t.Title);
            }
            catch (Exception e)
            {
                End(t, "failed", e.Message);
                Drop(t);
                Refuse(w, Environment.MachineName + ": " + e.Message);
            }
        }

        const int Version = 1;   // of the messages between PCs
        const string StagingName = ".canoe-incoming", Stopped = "The transfer was stopped";

        /// <summary>Removes the unfinished files of one transfer.</summary>
        static void Drop(Incoming t)
        {
            WaitForLanes(t);
            RemoveStaging(t.Staging);
        }

        public string ResultOf(string tid)
        {
            lock (receiving) { var t = receiving.Values.FirstOrDefault(x => x.Tid == tid); if (t != null) return t.Result; }
            lock (moves) { Move m; return moves.TryGetValue(tid, out m) ? m.Result : null; }
        }

        void Reaper()
        {
            while (true)
            {
                Thread.Sleep(3000);
                // Someone knocking again and again must not grow the list without end.
                lock (receiving) foreach (var old in receiving.Where(p => p.Value.Over).OrderByDescending(p => p.Value.Order).Skip(100).ToList()) receiving.Remove(old.Key);
                lock (moves) foreach (var old in moves.Where(p => p.Value.Over).OrderByDescending(p => p.Value.Order).Skip(100).ToList()) moves.Remove(old.Key);
                List<Incoming> ins; List<Outgoing> outs;
                lock (receiving) ins = receiving.Values.Where(t => t.State == "receiving" && Clock.Ms - t.Activity > 90000).ToList();
                foreach (var t in ins) { End(t, "failed", "Lost the connection to " + t.PeerName); Drop(t); }
                lock (sending) outs = sending.Values.Where(o => o.State == "sending" && o.Busy == 0 && Clock.Ms - o.Activity > 30000).ToList();
                foreach (var o in outs) Fail(o, "The window was closed while sending");
            }
        }
    }
}
