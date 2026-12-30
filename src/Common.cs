using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Web.Script.Serialization;

namespace CanoeShelf
{
    static class Json
    {
        static JavaScriptSerializer Make()
        {
            return new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 20 };
        }
        public static string Write(object o) { return Make().Serialize(o); }
        public static Dictionary<string, object> Read(string s)
        {
            var d = Make().DeserializeObject(s) as Dictionary<string, object>;
            if (d == null) throw new InvalidDataException("Expected a JSON object");
            return d;
        }
        public static string Str(Dictionary<string, object> d, string k)
        {
            object v;
            return d.TryGetValue(k, out v) && v != null ? Convert.ToString(v) : "";
        }
        public static long Num(Dictionary<string, object> d, string k)
        {
            object v;
            return d.TryGetValue(k, out v) && v != null ? Convert.ToInt64(v) : 0;
        }
        public static bool Bool(Dictionary<string, object> d, string k)
        {
            object v;
            return d.TryGetValue(k, out v) && v is bool && (bool)v;
        }
        public static object[] Arr(Dictionary<string, object> d, string k)
        {
            object v;
            return d.TryGetValue(k, out v) && v is object[] ? (object[])v : new object[0];
        }
    }

    class Obj : Dictionary<string, object>
    {
        public Obj Set(string k, object v) { this[k] = v; return this; }
    }

    class FileItem
    {
        public string Path;
        public long Size;
        public long Mtime;
        public bool Dated;
    }

    /// <summary>A folder picked on this PC. "library" receives files; from "inbox" they can be moved to a library.</summary>
    class Folder
    {
        public string Id, Name, Path, Kind;
    }

    /// <summary>Settings and this PC's permanent identity (a self-signed certificate).</summary>
    class Config
    {
        public readonly string Dir;
        public X509Certificate2 Cert;
        public string Id;
        public readonly List<Folder> Folders = new List<Folder>();                                   // also the lock for itself
        public readonly HashSet<string> Manual = new HashSet<string>();                              // also the lock for itself
        readonly Dictionary<string, string> allowed = new Dictionary<string, string>();              // PCs that may use the folders here, and their names
        readonly HashSet<string> verified = new HashSet<string>();                                   // PCs whose code was compared here before using them
        readonly object gate = new object(), people = new object();

        public Config(string dir)
        {
            Dir = dir;
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "settings.json");
            if (File.Exists(file))
            {
                try
                {
                    var d = Json.Read(File.ReadAllText(file));
                    foreach (Dictionary<string, object> f in Json.Arr(d, "folders"))
                        Folders.Add(new Folder { Id = Json.Str(f, "id"), Name = Json.Str(f, "name"), Path = Json.Str(f, "path"), Kind = Json.Str(f, "kind") == "inbox" ? "inbox" : "library" });
                    foreach (Dictionary<string, object> a in Json.Arr(d, "allowed")) allowed[Json.Str(a, "id")] = Json.Str(a, "name");
                    foreach (var v in Json.Arr(d, "verified")) verified.Add((string)v);
                    foreach (var m in Json.Arr(d, "manual")) Manual.Add((string)m);
                }
                catch (Exception) { }
            }
            LoadIdentity();
        }

        public bool IsAllowed(string id) { lock (people) return id != null && allowed.ContainsKey(id); }
        public bool IsVerified(string id) { lock (people) return id != null && verified.Contains(id); }
        public void Allow(string id, string name) { lock (people) allowed[id] = name; Save(); }
        public void Revoke(string id) { lock (people) allowed.Remove(id); Save(); }
        public void Verify(string id) { lock (people) verified.Add(id); Save(); }
        public void Forget(string id) { lock (people) verified.Remove(id); Save(); }
        public List<object> DescribeAllowed()
        {
            lock (people) return allowed.OrderBy(a => a.Value).Select(a => (object)new Obj().Set("id", a.Key).Set("name", a.Value)).ToList();
        }

        public void Save()
        {
            lock (gate)
            {
                var file = Path.Combine(Dir, "settings.json");
                List<string> ver, manual;
                List<object> folders;
                var allow = DescribeAllowed();
                lock (people) ver = new List<string>(verified);
                lock (Manual) manual = new List<string>(Manual);
                lock (Folders) folders = Folders.Select(f => (object)new Obj().Set("id", f.Id).Set("name", f.Name).Set("path", f.Path).Set("kind", f.Kind)).ToList();
                File.WriteAllText(file + ".tmp", Json.Write(new Obj().Set("folders", folders).Set("allowed", allow).Set("verified", ver).Set("manual", manual)));
                if (File.Exists(file)) File.Replace(file + ".tmp", file, null); else File.Move(file + ".tmp", file);
            }
        }

        void LoadIdentity()
        {
            var file = Path.Combine(Dir, "identity.bin");
            byte[] pfx = null;
            if (File.Exists(file))
            {
                try { pfx = ProtectedData.Unprotect(File.ReadAllBytes(file), null, DataProtectionScope.CurrentUser); }
                catch (CryptographicException) { }
            }
            if (pfx == null)
            {
                using (var rsa = new RSACng(2048))
                {
                    var req = new CertificateRequest("CN=Canoe Shelf", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                    using (var c = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddYears(30)))
                        pfx = c.Export(X509ContentType.Pfx, "");
                }
                File.WriteAllBytes(file, ProtectedData.Protect(pfx, null, DataProtectionScope.CurrentUser));
            }
            Cert = new X509Certificate2(pfx, "", X509KeyStorageFlags.UserKeySet);
            Id = Util.Fingerprint(Cert);
        }

    }

    static class Util
    {
        public static string Fingerprint(X509Certificate c)
        {
            using (var sha = SHA256.Create()) return Hex(sha.ComputeHash(c.GetRawCertData()));
        }

        public static string Hex(byte[] b)
        {
            return BitConverter.ToString(b).Replace("-", "").ToLowerInvariant();
        }

        public static string RandomHex(int bytes)
        {
            var b = new byte[bytes];
            using (var r = RandomNumberGenerator.Create()) r.GetBytes(b);
            return Hex(b);
        }

        public static string Hash(string s)
        {
            using (var sha = SHA256.Create()) return Hex(sha.ComputeHash(Encoding.UTF8.GetBytes(s)));
        }

        /// <summary>
        /// Six digits shown on both PCs, so people can check nobody sits in between. They depend on both
        /// identities and on a random number from each side. The one asking commits to its number (by sending
        /// its hash) before it learns the other one, so neither side can search for a code it wants.
        /// </summary>
        public static string PairCode(string askerId, string hostId, string askerNonce, string hostNonce)
        {
            var s = "canoe-shelf code|" + askerId + "|" + hostId + "|" + askerNonce + "|" + hostNonce;
            using (var sha = SHA256.Create())
            {
                var n = BitConverter.ToUInt64(sha.ComputeHash(Encoding.UTF8.GetBytes(s)), 0) % 1000000UL;
                var t = n.ToString("D6");
                return t.Substring(0, 3) + " " + t.Substring(3);
            }
        }

        static readonly HashSet<string> Reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "CON","PRN","AUX","NUL","COM1","COM2","COM3","COM4","COM5","COM6","COM7","COM8","COM9",
            "LPT1","LPT2","LPT3","LPT4","LPT5","LPT6","LPT7","LPT8","LPT9" };

        /// <summary>A path from the other PC must stay inside the folder we give it.</summary>
        public static string SafeRelative(string path)
        {
            if (string.IsNullOrEmpty(path) || path.Length > 4000) throw new InvalidDataException("Bad file name");
            var parts = path.Split('/');
            foreach (var p in parts)
            {
                if (p.Length == 0 || p.Length > 255 || p == "." || p == ".." || p.EndsWith(".") || p.EndsWith(" "))
                    throw new InvalidDataException("Bad file name: " + path);
                foreach (var ch in p)
                    if (ch < 32 || "<>:\"/\\|?*".IndexOf(ch) >= 0) throw new InvalidDataException("Bad file name: " + path);
                if (Reserved.Contains(p.Split('.')[0].TrimEnd(' '))) throw new InvalidDataException("Bad file name: " + path);
            }
            return string.Join("\\", parts);
        }

        public static string Long(string full)
        {
            if (full.StartsWith(@"\\?\")) return full;
            return full.StartsWith(@"\\") ? @"\\?\UNC\" + full.Substring(2) : @"\\?\" + full;
        }

        public static string Unique(string dir, string name)
        {
            var target = Path.Combine(dir, name);
            string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
            if (stem.Length == 0) { stem = name; ext = ""; }
            for (int i = 2; File.Exists(Long(target)) || Directory.Exists(Long(target)); i++)
                target = Path.Combine(dir, stem + " (" + i + ")" + ext);
            return target;
        }

        public static void Log(string s)
        {
            if (Program.Headless) Console.WriteLine(s);
        }
    }

    /// <summary>One encrypted connection. Messages are a 4 byte length followed by JSON.</summary>
    class Wire : IDisposable
    {
        public const int SmallMessage = 64 * 1024;
        public const int ManifestMessage = 256 * 1024 * 1024;
        public readonly TcpClient Tcp;
        public readonly SslStream S;
        public string PeerId;

        Wire(TcpClient tcp)
        {
            Tcp = tcp;
            tcp.NoDelay = true;
            S = new SslStream(tcp.GetStream(), false,
                (o, cert, chain, errors) => { if (cert != null) PeerId = Util.Fingerprint(cert); return cert != null; },
                (o, host, locals, remote, issuers) => locals.Count > 0 ? locals[0] : null);
            S.ReadTimeout = 15000;
            S.WriteTimeout = 15000;
        }

        public static Wire Server(TcpClient tcp, X509Certificate2 cert)
        {
            var w = new Wire(tcp);
            try
            {
                w.S.AuthenticateAsServer(cert, true, System.Security.Authentication.SslProtocols.Tls12, false);
                if (w.PeerId == null) throw new IOException("No identity");
                return w;
            }
            catch { w.Dispose(); throw; }
        }

        public static Wire Client(TcpClient tcp, X509Certificate2 cert)
        {
            var w = new Wire(tcp);
            try
            {
                w.S.AuthenticateAsClient("canoe-shelf", new X509CertificateCollection { cert }, System.Security.Authentication.SslProtocols.Tls12, false);
                if (w.PeerId == null) throw new IOException("No identity");
                return w;
            }
            catch { w.Dispose(); throw; }
        }

        public void Send(object o)
        {
            var body = Encoding.UTF8.GetBytes(Json.Write(o));
            var all = new byte[body.Length + 4];
            BitConverter.GetBytes(body.Length).CopyTo(all, 0);
            body.CopyTo(all, 4);
            S.Write(all, 0, all.Length);
            S.Flush();
        }

        public Dictionary<string, object> Receive(int max)
        {
            var len = BitConverter.ToInt32(ReadExact(4), 0);
            if (len < 2 || len > max) throw new InvalidDataException("Bad message");
            return Json.Read(Encoding.UTF8.GetString(ReadExact(len)));
        }

        public byte[] ReadExact(int n)
        {
            var b = new byte[Math.Min(n, 1 << 20)];
            int got = 0;
            while (got < n)
            {
                // Grow as data arrives, so a large claimed length costs nothing by itself.
                if (got == b.Length) Array.Resize(ref b, (int)Math.Min((long)n, (long)b.Length * 2));
                int r = S.Read(b, got, b.Length - got);
                if (r <= 0) throw new EndOfStreamException();
                got += r;
            }
            return b;
        }

        public bool Closed
        {
            get
            {
                try { return Tcp.Client.Poll(0, SelectMode.SelectRead) && Tcp.Client.Available == 0; }
                catch (Exception) { return true; }
            }
        }

        public void Dispose()
        {
            try { S.Dispose(); } catch (Exception) { }
            try { Tcp.Close(); } catch (Exception) { }
        }
    }

    /// <summary>Speed over the last couple of seconds.</summary>
    class Meter
    {
        readonly Queue<KeyValuePair<long, long>> samples = new Queue<KeyValuePair<long, long>>();
        public double Rate(long total)
        {
            lock (samples)
            {
                long now = Clock.Ms;
                samples.Enqueue(new KeyValuePair<long, long>(now, total));
                while (samples.Count > 2 && now - samples.Peek().Key > 2500) samples.Dequeue();
                var first = samples.Peek();
                return now - first.Key < 200 ? 0 : Math.Max(0, (total - first.Value) * 1000.0 / (now - first.Key));
            }
        }
    }

    /// <summary>
    /// A six digit code is only worth something when it cannot be tried often. Somebody in between could start over
    /// until the codes on both screens match, and hang up before anything shows here. So every start counts, whoever
    /// makes it, until a person here answers one.
    /// </summary>
    class Tries
    {
        public const int Max = 5, Minutes = 10;
        readonly Queue<long> starts = new Queue<long>();
        bool told;

        /// <summary>True when one more is fine. Tell is true once, when it stops being fine.</summary>
        public bool Another(out bool tell)
        {
            lock (starts)
            {
                while (starts.Count > 0 && Clock.Ms - starts.Peek() > Minutes * 60000L) { starts.Dequeue(); told = false; }
                bool fine = starts.Count < Max;
                if (fine) starts.Enqueue(Clock.Ms);
                tell = !fine && !told;
                if (tell) told = true;
                return fine;
            }
        }

        public void Answered() { lock (starts) { starts.Clear(); told = false; } }
    }

    static class Clock
    {
        static readonly System.Diagnostics.Stopwatch w = System.Diagnostics.Stopwatch.StartNew();
        public static long Ms { get { return w.ElapsedMilliseconds; } }
    }
}
