using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace CanoeShelf
{
    /// <summary>One PC asking to use the folders of another. Lives only while somebody has to answer.</summary>
    class Pairing
    {
        public string Id = Util.RandomHex(8), PeerId, PeerName, Code;
        public bool Incoming, Yes;
        public readonly ManualResetEvent Answered = new ManualResetEvent(false);
    }

    /// <summary>Moving things from a downloads folder to a library, here or on the other PC.</summary>
    class Move : Transfer
    {
        public bool Remote;             // runs on the other PC, this only follows it
        public string Job, Result;
        public Folder To;
        public List<string> Sources = new List<string>();
    }

    /// <summary>The folders of this PC, what is in them, and who may use them.</summary>
    partial class Engine
    {
        const int ListMessage = 16 * 1024 * 1024, MaxListed = 5000;
        readonly Dictionary<string, Move> moves = new Dictionary<string, Move>();
        readonly List<Pairing> pairings = new List<Pairing>();
        static readonly object stagingGate = new object();
        readonly Tries tries = new Tries();

        static bool IsTid(string s) { return System.Text.RegularExpressions.Regex.IsMatch(s, "^[0-9a-f]{32}$"); }
        static Obj Ask(string op) { return new Obj().Set("op", op).Set("v", Version); }

        // ----------------------------------------------------------- asking the other PC

        /// <summary>One question to a PC whose code was compared here. A refusal becomes an InvalidDataException.</summary>
        public Dictionary<string, object> Request(string peerId, Obj question)
        {
            if (!config.IsVerified(peerId)) return new Obj().Set("ok", false).Set("need", "pair").Set("error", "Connect to that PC first");
            using (var w = peers.Connect(peerId))
            {
                w.Send(question);
                w.S.ReadTimeout = 30000;
                return w.Receive(ListMessage);
            }
        }

        public object RemoteFolders(string peerId) { return Request(peerId, Ask("folders")); }
        public object RemoteList(string peerId, string folder) { return Request(peerId, Ask("list").Set("folder", folder)); }

        /// <summary>Answers questions about folders. The caller has already checked that this PC is allowed.</summary>
        bool FolderRequest(Wire w, string op, Dictionary<string, object> m)
        {
            Obj reply;
            try
            {
                switch (op)
                {
                    case "folders": reply = new Obj().Set("folders", DescribeFolders(false)); break;
                    case "list": reply = List(Json.Str(m, "folder")); break;
                    case "move":
                        reply = new Obj().Set("job", StartMove(w.PeerId, peers.NameOf(w.PeerId), Json.Str(m, "from"), Json.Arr(m, "names").OfType<string>().ToList(), Json.Str(m, "to")));
                        break;
                    case "job":
                    {
                        Move j;
                        lock (moves) moves.TryGetValue(Json.Str(m, "job"), out j);
                        if (j == null || j.PeerId != w.PeerId) throw new InvalidDataException("That move is no longer known");
                        lock (j.Gate) reply = new Obj().Set("state", j.State).Set("moved", j.Moved).Set("total", j.Total).Set("why", j.Error);
                        break;
                    }
                    case "stopmove": StopMove(Json.Str(m, "job"), w.PeerId); reply = new Obj(); break;
                    default: return false;
                }
                reply.Set("ok", true);
            }
            catch (InvalidDataException e) { reply = new Obj().Set("ok", false).Set("error", e.Message); }
            catch (IOException e) { reply = new Obj().Set("ok", false).Set("error", Environment.MachineName + ": " + e.Message); }
            catch (UnauthorizedAccessException e) { reply = new Obj().Set("ok", false).Set("error", Environment.MachineName + ": " + e.Message); }
            w.S.WriteTimeout = 30000;
            w.Send(reply);
            return true;
        }

        // --------------------------------------------------------------------- pairing

        public List<object> DescribePairings()
        {
            lock (pairings) return pairings.Where(p => !p.Answered.WaitOne(0))
                .Select(p => (object)new Obj().Set("id", p.Id).Set("peer", p.PeerName).Set("code", p.Code).Set("incoming", p.Incoming)).ToList();
        }

        public void AnswerPairing(string id, bool yes)
        {
            lock (pairings)
            {
                var p = pairings.FirstOrDefault(x => x.Id == id);
                if (p == null || p.Answered.WaitOne(0)) return;
                if (p.Incoming) tries.Answered();
                p.Yes = yes;
                p.Answered.Set();
            }
        }

        /// <summary>Asks to use the folders of another PC. Returns when both people have answered.</summary>
        public void Pair(string peerId)
        {
            var p = new Pairing { PeerId = peerId, PeerName = peers.NameOf(peerId) };
            lock (pairings) if (pairings.Any(x => x.PeerId == peerId && !x.Incoming)) return;
            try
            {
                using (var w = peers.Connect(peerId))
                {
                    var nonce = Util.RandomHex(32);
                    w.Send(peers.Hello("pair").Set("v", Version).Set("commit", Util.Hash(nonce)));
                    var a = w.Receive(Wire.SmallMessage);
                    if (!Json.Bool(a, "ok")) throw new InvalidDataException(Json.Str(a, "error"));
                    w.Send(new Obj().Set("nonce", nonce));
                    p.Code = Util.PairCode(config.Id, peerId, nonce, Json.Str(a, "nonce"));
                    lock (pairings) pairings.Add(p);
                    // Both have to say yes, in either order. Any PC can call itself by any name, so this side has to compare too.
                    long until = Clock.Ms + 130000;
                    bool there = false;
                    while (!there || !p.Answered.WaitOne(0))
                    {
                        if (p.Answered.WaitOne(0) && !p.Yes) return;
                        if (Clock.Ms > until) throw new InvalidDataException("Nobody answered in time");
                        if (!there && w.Tcp.Client.Poll(200000, System.Net.Sockets.SelectMode.SelectRead))
                        {
                            a = w.Receive(Wire.SmallMessage);
                            if (!Json.Bool(a, "ok")) throw new InvalidDataException(Json.Str(a, "error"));
                            there = true;
                        }
                        else if (there) p.Answered.WaitOne(200);
                    }
                    if (p.Yes) config.Verify(peerId);
                }
            }
            finally { lock (pairings) pairings.Remove(p); }
        }

        void PairAsked(Wire w, Dictionary<string, object> m)
        {
            var name = peers.NameOf(w.PeerId);
            lock (config.Folders) if (config.Folders.Count == 0) { Refuse(w, "Add a folder on " + Environment.MachineName + " first, under This PC"); return; }
            bool tell;
            if (!tries.Another(out tell))
            {
                if (tell) Notify("Too many tries to connect to this PC", "New PCs have to wait " + Tries.Minutes + " minutes. If this was not you, someone on your network may be trying to get in.");
                Refuse(w, "Too many tries. Wait " + Tries.Minutes + " minutes, then try again");
                return;
            }
            var p = new Pairing { PeerId = w.PeerId, PeerName = name, Incoming = true };
            var commit = Json.Str(m, "commit");
            var nonce = Util.RandomHex(32);
            w.Send(new Obj().Set("ok", true).Set("nonce", nonce));
            var theirs = Json.Str(w.Receive(Wire.SmallMessage), "nonce");
            if (theirs.Length != 64 || Util.Hash(theirs) != commit) return;
            p.Code = Util.PairCode(w.PeerId, config.Id, theirs, nonce);
            lock (pairings)
            {
                if (pairings.Count(x => x.Incoming) >= 3 || pairings.Any(x => x.Incoming && x.PeerId == w.PeerId)) { Refuse(w, "Another request is already waiting on " + Environment.MachineName); return; }
                pairings.Add(p);
            }
            try
            {
                Notify(name + " wants to use the folders on this PC", "Click to answer.");
                long until = Clock.Ms + 120000;
                while (!p.Answered.WaitOne(300))
                {
                    if (w.Closed) return;
                    if (Clock.Ms > until) { Refuse(w, "No answer on " + Environment.MachineName); return; }
                }
                if (!p.Yes) { Refuse(w, Environment.MachineName + " said no"); return; }
                config.Allow(w.PeerId, name);
                w.Send(new Obj().Set("ok", true));
            }
            finally { lock (pairings) pairings.Remove(p); }
        }

        /// <summary>Takes the permission back, and stops whatever that PC is doing here.</summary>
        public void Revoke(string peerId)
        {
            config.Revoke(peerId);
            List<Incoming> ins; List<string> jobs;
            lock (receiving) ins = receiving.Values.Where(t => t.PeerId == peerId && !t.Over).ToList();
            lock (moves) jobs = moves.Values.Where(j => !j.Remote && j.PeerId == peerId && !j.Over).Select(j => j.Tid).ToList();
            foreach (var t in ins) { End(t, "cancelled", "No longer allowed"); Drop(t); }
            foreach (var j in jobs) StopMove(j, null);
        }

        // --------------------------------------------------------------------- folders

        public Folder FindFolder(string id, string kind)
        {
            lock (config.Folders) return config.Folders.FirstOrDefault(f => f.Id == id && (kind == null || f.Kind == kind));
        }

        static string Slash(string p) { return p.EndsWith("\\") ? p : p + "\\"; }
        static bool Inside(string p, string dir) { return Slash(p).StartsWith(Slash(dir), StringComparison.OrdinalIgnoreCase); }

        static readonly System.Text.RegularExpressions.Regex LibraryName = new System.Text.RegularExpressions.Regex(
            @"^((4k|uhd|hd|kids|family)[ ._-]?)?(movies?|films?|tv|tv[ ._-]?(shows?|series)|shows|series|anime|cartoons|documentaries|music)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        /// <summary>
        /// Adds a picked folder and returns what to tell the person, if anything. For the main Plex folder, the
        /// libraries inside it (Movies, TV and so on) are added instead, because that is where files belong.
        /// </summary>
        public string PickedFolder(string path, string kind)
        {
            path = Path.GetFullPath(path);
            var inside = new List<string>();
            // Inside a folder that is a library itself, "Kids" or "Film" is just a title.
            if (kind != "inbox" && Directory.Exists(path) && !LibraryName.IsMatch(Path.GetFileName(path.TrimEnd('\\'))))
                inside = new DirectoryInfo(path).EnumerateDirectories()
                    .Where(d => LibraryName.IsMatch(d.Name) && (d.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) == 0)
                    .Select(d => d.FullName).OrderBy(d => d).ToList();
            if (inside.Count == 0) { AddFolder(path, kind); return ""; }
            lock (config.Folders) inside.RemoveAll(d => config.Folders.Any(f => string.Equals(f.Path, d, StringComparison.OrdinalIgnoreCase)));
            if (inside.Count == 0) throw new InvalidDataException("The folders inside it are already in the list");
            foreach (var d in inside) AddFolder(d, kind);
            return "Added " + string.Join(", ", inside.Select(Path.GetFileName));
        }

        void AddFolder(string path, string kind)
        {
            path = Path.GetFullPath(path);
            if (path.Length > 3) path = path.TrimEnd('\\');
            if (!Directory.Exists(path)) throw new InvalidDataException("That folder does not exist");
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (Inside(windows, path) || Inside(path, windows)) throw new InvalidDataException("Pick a folder made for movies or downloads, not the whole system drive or Windows itself");
            lock (config.Folders)
            {
                if (config.Folders.Any(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException("That folder is already in the list");
                var name = Path.GetFileName(path);
                config.Folders.Add(new Folder { Id = Util.RandomHex(8), Name = string.IsNullOrEmpty(name) ? path : name, Path = path, Kind = kind == "inbox" ? "inbox" : "library" });
            }
            config.Save();
        }

        public void RenameFolder(string id, string name)
        {
            name = name.Trim();
            var f = FindFolder(id, null);
            if (f == null || name.Length == 0) return;
            f.Name = name.Length > 40 ? name.Substring(0, 40) : name;
            config.Save();
        }

        /// <summary>Takes the folder off the list. Nothing on the disk changes.</summary>
        public void RemoveFolder(string id)
        {
            lock (config.Folders) config.Folders.RemoveAll(f => f.Id == id);
            config.Save();
        }

        static long Free(string path)
        {
            try { return new DriveInfo(Path.GetPathRoot(path)).AvailableFreeSpace; }
            catch (Exception) { return -1; }   // a network folder has no drive letter to check
        }

        static string NoRoom(Folder f, long bytes)
        {
            if (!Directory.Exists(f.Path)) return "The folder " + f.Name + " cannot be found on " + Environment.MachineName;
            long free = Free(f.Path);
            return free >= 0 && free - 100L * 1024 * 1024 < bytes ? "Not enough free space on " + Environment.MachineName : null;
        }

        public List<object> DescribeFolders(bool here)
        {
            List<Folder> all;
            lock (config.Folders) all = config.Folders.ToList();
            return all.Select(f =>
            {
                var o = new Obj().Set("id", f.Id).Set("name", f.Name).Set("kind", f.Kind).Set("free", Free(f.Path)).Set("missing", !Directory.Exists(f.Path));
                if (here) o.Set("path", f.Path);   // the other PC has no use for the full path
                return (object)o;
            }).ToList();
        }

        /// <summary>What a person would call the contents: no hidden things, links, or folders that are on the list themselves.</summary>
        List<FileSystemInfo> Entries(Folder f)
        {
            List<string> listed;
            lock (config.Folders) listed = config.Folders.Where(x => x != f).Select(x => x.Path).ToList();
            var skip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint;
            return new DirectoryInfo(Util.Long(f.Path)).EnumerateFileSystemInfos()
                .Where(e => (e.Attributes & skip) == 0 && e.Name != StagingName && !listed.Any(l => Inside(l, Path.Combine(f.Path, e.Name)))).Take(MaxListed).ToList();
        }

        static readonly string[] Unfinished = { ".part", ".partial", ".crdownload", ".download", ".opdownload", ".!ut", ".!qb", ".!bt", ".bc!", ".aria2", ".tmp" };

        static bool Busy(FileInfo f)
        {
            if (Unfinished.Contains(f.Extension.ToLowerInvariant())) return true;
            try { using (new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete)) return false; }   // fails while anyone is writing
            catch (UnauthorizedAccessException) { return false; }
            catch (IOException) { return true; }
        }

        class Measure { public long Size; public int Count; public bool Busy, Partial; }

        /// <summary>Adds up a file or folder. Without a time limit it is complete, and a link inside is an error.</summary>
        static Measure Look(FileSystemInfo e, Func<bool> late)
        {
            var m = new Measure();
            if (e.Name.StartsWith("_UNPACK_", StringComparison.OrdinalIgnoreCase)) m.Busy = true;
            var todo = new Stack<FileSystemInfo>();
            todo.Push(e);
            while (todo.Count > 0)
            {
                if (late != null && late()) { m.Partial = true; return m; }
                var x = todo.Pop();
                if ((x.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    if (late == null) throw new InvalidDataException(e.Name + " contains a link to another place, so move it by hand");
                    continue;
                }
                var f = x as FileInfo;
                if (f != null) { m.Size += f.Length; m.Count++; if (!m.Busy && Busy(f)) m.Busy = true; }
                else foreach (var child in ((DirectoryInfo)x).EnumerateFileSystemInfos()) todo.Push(child);
            }
            return m;
        }

        public Obj List(string id)
        {
            var f = FindFolder(id, null);
            if (f == null) throw new InvalidDataException("That folder is no longer shared");
            if (!Directory.Exists(f.Path)) throw new InvalidDataException("The folder " + f.Name + " cannot be found");
            var clock = Stopwatch.StartNew();
            Func<bool> late = () => clock.ElapsedMilliseconds > 5000;
            var items = new List<object>();
            var epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            foreach (var e in Entries(f).OrderByDescending(x => x.LastWriteTimeUtc))
            {
                var o = new Obj().Set("name", e.Name).Set("folder", e is DirectoryInfo).Set("date", (long)(e.LastWriteTimeUtc - epoch).TotalMilliseconds);
                if (f.Kind == "inbox")
                {
                    Measure m;
                    try { m = Look(e, late); }
                    catch (IOException) { m = new Measure { Partial = true }; }
                    catch (UnauthorizedAccessException) { m = new Measure { Partial = true }; }
                    o.Set("size", m.Partial ? -1 : m.Size).Set("count", m.Count).Set("busy", m.Busy);
                }
                else o.Set("size", e is FileInfo ? ((FileInfo)e).Length : -1).Set("count", 0).Set("busy", false);   // a library can be huge
                items.Add(o);
            }
            return new Obj().Set("items", items);
        }

        // ---------------------------------------------------------------------- moving

        /// <summary>Starts a move on this PC and returns its id. Names must be things the list shows.</summary>
        public string StartMove(string peerId, string peerName, string fromId, List<string> names, string toId)
        {
            Folder from = FindFolder(fromId, "inbox"), to = FindFolder(toId, "library");
            if (from == null || to == null) throw new InvalidDataException("That folder is no longer shared");
            var wanted = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
            var picked = Entries(from).Where(e => wanted.Contains(e.Name)).ToList();
            if (picked.Count == 0 || picked.Count != wanted.Count) throw new InvalidDataException("Some of these are no longer there");
            var m = new Move { Tid = Util.RandomHex(16), PeerId = peerId, PeerName = peerName, To = to, Where = to.Name, State = "moving", Started = Clock.Ms, Activity = Clock.Ms };
            foreach (var e in picked)
            {
                var look = Look(e, null);
                if (look.Busy) throw new InvalidDataException(e.Name + " is still downloading, or open in another program");
                m.Total += look.Size;
                m.Count += look.Count;
                m.Sources.Add(Path.Combine(from.Path, e.Name));
            }
            m.Title = picked[0].Name + (picked.Count > 1 ? " + " + (picked.Count - 1) + " more" : "");
            if (!Directory.Exists(to.Path)) throw new InvalidDataException("The folder " + to.Name + " cannot be found");
            lock (moves)
            {
                if (moves.Values.Any(o => !o.Over && !o.Remote && o.Sources.Intersect(m.Sources, StringComparer.OrdinalIgnoreCase).Any())) throw new InvalidDataException("That is already being moved");
                moves[m.Tid] = m;
            }
            Run(() => RunMove(m));
            return m.Tid;
        }

        void RunMove(Move m)
        {
            string staging = null;
            var kept = new List<string>();
            try
            {
                foreach (var src in m.Sources)
                {
                    if (m.Over) return;
                    var name = Path.GetFileName(src);
                    string placed;
                    if (Volume(src) == Volume(m.To.Path))
                    {
                        placed = PutAway(src, m.To.Path, name);
                    }
                    else
                    {
                        // Another drive: copy to a hidden folder first, so Plex never sees half a movie, and
                        // remove the original only once the copy is complete and in place.
                        if (staging == null)
                        {
                            var problem = NoRoom(m.To, m.Total);
                            if (problem != null) throw new InvalidDataException(problem);
                            staging = MakeStaging(m.To.Path, m.Tid);
                        }
                        var copied = new List<FileItem>();
                        var dirs = new List<string>();
                        Copy(m, src, Path.Combine(staging, name), copied, dirs);
                        if (m.Over) return;
                        placed = PutAway(Path.Combine(staging, name), m.To.Path, name);
                        if (!RemoveOriginal(copied, dirs)) kept.Add(name);
                    }
                    if (m.Result == null) m.Result = placed;
                }
                lock (m.Gate) m.Moved = m.Total;
                End(m, "done", kept.Count == 0 ? "" : "copied, but the original of " + kept[0] + (kept.Count > 1 ? " and " + (kept.Count - 1) + " more" : "") + " could not be removed");
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { Util.Log("move: " + e); End(m, "failed", e.Message); }
            finally { RemoveStaging(staging); }
        }

        static void Copy(Move m, string src, string dst, List<FileItem> copied, List<string> dirs)
        {
            if (Directory.Exists(Util.Long(src)))
            {
                Directory.CreateDirectory(Util.Long(dst));
                foreach (var e in Directory.GetFileSystemEntries(Util.Long(src))) Copy(m, e, Path.Combine(dst, Path.GetFileName(e)), copied, dirs);
                dirs.Add(src);   // after what is inside, so removing in this order works
                return;
            }
            var info = new FileInfo(Util.Long(src));
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException(info.Name + " is a link");
            var item = new FileItem { Path = src, Size = info.Length, Mtime = info.LastWriteTimeUtc.Ticks };
            var buf = new byte[1024 * 1024];
            long done = 0;
            using (var i = new FileStream(Util.Long(src), FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan))
            using (var o = new FileStream(Util.Long(dst), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1))
            {
                for (int n; (n = i.Read(buf, 0, buf.Length)) > 0;)
                {
                    if (m.Over) throw new OperationCanceledException();
                    o.Write(buf, 0, n);
                    done += n;
                    Interlocked.Add(ref m.Moved, n);
                }
                o.Flush(true);
            }
            if (done != item.Size) throw new IOException(info.Name + " changed while it was being copied");
            File.SetLastWriteTimeUtc(Util.Long(dst), info.LastWriteTimeUtc);
            copied.Add(item);
        }

        /// <summary>Removes exactly the files that were copied, if they have not changed since.</summary>
        static bool RemoveOriginal(List<FileItem> copied, List<string> dirs)
        {
            bool all = true;
            foreach (var f in copied)
            {
                try
                {
                    var i = new FileInfo(Util.Long(f.Path));
                    if (i.Length != f.Size || i.LastWriteTimeUtc.Ticks != f.Mtime) { all = false; continue; }
                    if (i.IsReadOnly) i.IsReadOnly = false;
                    i.Delete();
                }
                catch (Exception) { all = false; }
            }
            foreach (var d in dirs) { try { Directory.Delete(Util.Long(d)); } catch (Exception) { all = false; } }   // only works when empty
            return all;
        }

        public void StopMove(string tid, string onlyFor)
        {
            Move m;
            lock (moves) if (!moves.TryGetValue(tid, out m) || (onlyFor != null && m.PeerId != onlyFor)) return;
            if (m.Remote) { var job = m.Job; Run(() => { try { Request(m.PeerId, Ask("stopmove").Set("job", job)); } catch (Exception) { } }); }
            else End(m, "cancelled", "");
        }

        /// <summary>Asks the other PC to move something between its own folders, and follows how it goes.</summary>
        public object RemoteMove(string peerId, string from, List<string> names, string to, string where)
        {
            var a = Request(peerId, Ask("move").Set("from", from).Set("names", names).Set("to", to));
            if (!Json.Bool(a, "ok")) return a;
            var m = new Move
            {
                Tid = Util.RandomHex(16), Remote = true, Job = Json.Str(a, "job"), PeerId = peerId, PeerName = peers.NameOf(peerId), Where = where, State = "moving",
                Title = names[0] + (names.Count > 1 ? " + " + (names.Count - 1) + " more" : ""), Started = Clock.Ms
            };
            lock (moves) moves[m.Tid] = m;
            Run(() => Follow(m));
            return new Obj().Set("ok", true).Set("tid", m.Tid);
        }

        void Follow(Move m)
        {
            for (long heard = Clock.Ms; !m.Over; Thread.Sleep(600))
            {
                try
                {
                    var a = Request(m.PeerId, Ask("job").Set("job", m.Job));
                    heard = Clock.Ms;
                    if (!Json.Bool(a, "ok")) { End(m, "failed", Json.Str(a, "error")); return; }
                    lock (m.Gate) { m.Total = Json.Num(a, "total"); m.Moved = Json.Num(a, "moved"); }
                    var state = Json.Str(a, "state");
                    if (state == "done" || state == "failed" || state == "cancelled") End(m, state, Json.Str(a, "why"));
                }
                catch (Exception)
                {
                    if (Clock.Ms - heard > 60000) End(m, "failed", "Lost touch with " + m.PeerName + ". The move may still finish there.");
                }
            }
        }

        // ----------------------------------------------------------- putting files in place

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool MoveFileEx(string from, string to, int flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool GetVolumePathName(string path, StringBuilder volume, int size);

        static string Volume(string path)
        {
            var b = new StringBuilder(1024);
            return GetVolumePathName(path, b, b.Capacity) ? b.ToString().ToLowerInvariant() : path;
        }

        /// <summary>
        /// Renames into a folder without ever replacing anything. A folder that is already there is added to,
        /// so new episodes join the season; a file that is already there stays, and the new one gets a number.
        /// </summary>
        static string PutAway(string src, string dir, string name)
        {
            for (int attempt = 0; ; attempt++)
            {
                var target = Path.Combine(dir, name);
                if (Directory.Exists(Util.Long(src)) && Directory.Exists(Util.Long(target)))
                {
                    foreach (var e in Directory.GetFileSystemEntries(Util.Long(src))) PutAway(e, target, Path.GetFileName(e));
                    try { Directory.Delete(Util.Long(src)); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                    return target;
                }
                target = Util.Unique(dir, name);
                if (MoveFileEx(Util.Long(src), Util.Long(target), 0)) return target;   // 0: do not replace, do not copy to another drive
                int code = Marshal.GetLastWin32Error();
                if ((code == 80 || code == 183) && attempt < 5) continue;   // somebody took the name a moment ago
                if (code == 5 || code == 32) throw new IOException(name + " is open in another program, or this PC may not move it");
                throw new IOException(name + ": " + new Win32Exception(code).Message);
            }
        }

        static string MakeStaging(string dest, string tid)
        {
            lock (stagingGate)
            {
                var root = Path.Combine(dest, StagingName);
                Directory.CreateDirectory(Util.Long(root)).Attributes |= FileAttributes.Hidden;
                File.WriteAllText(Util.Long(Path.Combine(root, ".plexignore")), "*\n");
                var staging = Path.Combine(root, tid);
                Directory.CreateDirectory(Util.Long(staging));
                return staging;
            }
        }

        static void RemoveStaging(string staging)
        {
            if (staging == null) return;
            lock (stagingGate)
            {
                try { if (Directory.Exists(Util.Long(staging))) Directory.Delete(Util.Long(staging), true); } catch (Exception) { }
                try
                {
                    var root = Util.Long(Path.GetDirectoryName(staging));
                    if (!Directory.Exists(root) || Directory.GetDirectories(root).Length > 0) return;
                    File.Delete(Path.Combine(root, ".plexignore"));
                    Directory.Delete(root);   // only works when empty
                }
                catch (Exception) { }
            }
        }

        /// <summary>Unfinished copies left by a crash: only folders named the way we name them.</summary>
        void CleanStaging()
        {
            List<string> all;
            lock (config.Folders) all = config.Folders.Where(f => f.Kind == "library").Select(f => Path.Combine(f.Path, StagingName)).ToList();
            foreach (var root in all)
            {
                try { if (Directory.Exists(root)) foreach (var d in Directory.GetDirectories(root)) if (IsTid(Path.GetFileName(d))) RemoveStaging(d); }
                catch (Exception) { }
            }
        }
    }
}
