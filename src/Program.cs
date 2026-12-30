using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Canoe Shelf")]
[assembly: AssemblyProduct("Canoe Shelf")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]

namespace CanoeShelf
{
    static class Program
    {
        public const int DefaultPort = 48134;
        public static bool Headless;
        static Config config;
        static Peers peers;
        static Engine engine;
        static string key;
        static int uiPort;
        static long lastPoll = -100000;
        static NotifyIcon tray;
        static Control ui;

        static string Arg(string[] a, string name, string fallback)
        {
            int i = Array.IndexOf(a, name);
            return i >= 0 && i + 1 < a.Length ? a[i + 1] : fallback;
        }

        [STAThread]
        static int Main(string[] args)
        {
            // The switches are for tests; a normal start uses none of them.
            Headless = args.Contains("--headless");
            var data = Path.GetFullPath(Arg(args, "--data", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CanoeShelf")));
            var bind = IPAddress.Parse(Arg(args, "--bind", "0.0.0.0"));

            string tag;
            using (var sha = System.Security.Cryptography.SHA256.Create())
                tag = "CanoeShelf-" + Util.Hex(sha.ComputeHash(Encoding.UTF8.GetBytes(data.ToLowerInvariant()))).Substring(0, 16);
            bool first;
            using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, tag, out first))
            {
                if (!first) { show.Set(); return 0; }   // already running: bring up its window

                ThreadPool.SetMinThreads(32, 32);
                config = new Config(data);
                key = Arg(args, "--key", Util.RandomHex(16));
                peers = new Peers(config, bind);
                engine = new Engine(config, peers);
                peers.Port = engine.Listen(bind, int.Parse(Arg(args, "--port", DefaultPort.ToString())));
                peers.Start(!args.Contains("--no-discovery"));
                StartUi(int.Parse(Arg(args, "--ui-port", "47830")));

                if (Headless)
                {
                    Console.WriteLine("READY " + new Uri("http://localhost:" + uiPort + "/#k=" + key) + " port " + peers.Port);
                    Thread.Sleep(Timeout.Infinite);
                }

                Application.EnableVisualStyles();
                ui = new Control();
                var force = ui.Handle;
                BuildTray();
                engine.Notify = (title, text) => ui.BeginInvoke((Action)(() => { if (!WindowOpen) tray.ShowBalloonTip(8000, title, text.Length == 0 ? " " : text, ToolTipIcon.None); }));
                new Thread(() => { while (true) { show.WaitOne(); ui.BeginInvoke((Action)OpenWindow); } }) { IsBackground = true }.Start();
                if (!args.Contains("--tray")) OpenWindow();
                Application.Run();
                tray.Visible = false;
                return 0;
            }
        }

        static bool WindowOpen { get { return Clock.Ms - Interlocked.Read(ref lastPoll) < 3000; } }

        // ------------------------------------------------------------ tray, window

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        static void BuildTray()
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("Open Canoe Shelf", null, (s, e) => OpenWindow());
            var auto = new ToolStripMenuItem("Start with Windows");
            auto.Click += (s, e) =>
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                    if (auto.Checked) k.DeleteValue("CanoeShelf", false); else k.SetValue("CanoeShelf", "\"" + Application.ExecutablePath + "\" --tray");
            };
            menu.Items.Add(auto);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Quit", null, (s, e) =>
            {
                if (engine.Active && MessageBox.Show("Files are still being sent or moved. Quit anyway?", "Canoe Shelf", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
                Application.Exit();
            });
            menu.Opening += (s, e) => { using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) auto.Checked = k != null && k.GetValue("CanoeShelf") != null; };
            tray = new NotifyIcon { Icon = new Icon(Resource("app.ico"), SystemInformation.SmallIconSize), Text = "Canoe Shelf", ContextMenuStrip = menu, Visible = true };
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) OpenWindow(); };
            tray.BalloonTipClicked += (s, e) => OpenWindow();
        }

        static void OpenWindow()
        {
            var url = "http://localhost:" + uiPort + "/#k=" + key;
            foreach (var exe in new[] { @"Microsoft\Edge\Application\msedge.exe", @"Google\Chrome\Application\chrome.exe" })
                foreach (var root in new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.LocalApplicationData })
                {
                    var path = Path.Combine(Environment.GetFolderPath(root), exe);
                    if (!File.Exists(path)) continue;
                    Process.Start(new ProcessStartInfo(path, "--app=\"" + url + "\" --user-data-dir=\"" + Path.Combine(config.Dir, "window") +
                        "\" --window-size=1040,720 --no-first-run --no-default-browser-check --disable-extensions --disable-sync") { UseShellExecute = false });
                    return;
                }
            Process.Start(url);
        }

        static void Show(string path)
        {
            if (path == null || Headless) return;
            if (Directory.Exists(path)) Process.Start("explorer.exe", "\"" + path + "\"");
            else if (File.Exists(path)) Process.Start("explorer.exe", "/select,\"" + path + "\"");
        }

        static volatile string notice = "";   // what came of the last picked folder; shown once

        static void PickFolder(string kind)
        {
            using (var top = new Form { TopMost = true, ShowInTaskbar = false, Opacity = 0, StartPosition = FormStartPosition.CenterScreen })
            using (var d = new FolderBrowserDialog { Description = kind == "inbox" ? "Where do new downloads arrive on this PC?" : "Pick your main Plex folder to add the Movies and TV folders inside it, or pick just one of them" })
            {
                top.Show();
                if (d.ShowDialog(top) != DialogResult.OK) return;
                try { notice = engine.PickedFolder(d.SelectedPath, kind); } catch (Exception e) { notice = e.Message; }
            }
        }

        static Stream Resource(string name) { return Assembly.GetExecutingAssembly().GetManifestResourceStream(name); }

        // -------------------------------------------- the window's page and its API

        static void StartUi(int port)
        {
            HttpListener http = null;
            for (int i = 0; ; i++)
            {
                http = new HttpListener();
                http.Prefixes.Add("http://localhost:" + (port + i) + "/");
                http.IgnoreWriteExceptions = true;
                try { http.Start(); uiPort = port + i; break; }
                catch (HttpListenerException) { if (i > 50) throw; }
            }
            var h = http;
            new Thread(() =>
            {
                while (true)
                {
                    HttpListenerContext c;
                    try { c = h.GetContext(); } catch (HttpListenerException) { continue; }
                    ThreadPool.QueueUserWorkItem(x => Handle(c));
                }
            }) { IsBackground = true }.Start();
        }

        static readonly Dictionary<string, string> Pages = new Dictionary<string, string> {
            { "/", "index.html|text/html; charset=utf-8" }, { "/app.css", "app.css|text/css; charset=utf-8" }, { "/app.js", "app.js|text/javascript; charset=utf-8" },
            { "/inter.woff2", "inter.woff2|font/woff2" }, { "/icon.png", "icon.png|image/png" } };

        static void Handle(HttpListenerContext c)
        {
            var path = c.Request.Url.AbsolutePath;
            try
            {
                string page;
                if (Pages.TryGetValue(path, out page))
                {
                    var p = page.Split('|');
                    c.Response.ContentType = p[1];
                    c.Response.Headers["Cache-Control"] = "no-store";
                    c.Response.Headers["Content-Security-Policy"] = "default-src 'self'; style-src 'self' 'unsafe-inline'; frame-ancestors 'none'";
                    using (var s = Resource(p[0])) s.CopyTo(c.Response.OutputStream);
                    c.Response.Close();
                    return;
                }
                // Other websites can reach localhost too. They cannot know the key.
                if (!path.StartsWith("/api/") || c.Request.Headers["X-Key"] != key) { c.Response.StatusCode = 403; c.Response.Close(); return; }
                object reply;
                try { reply = Api(path.Substring(5), c.Request); }
                catch (InvalidDataException e) { reply = new Obj().Set("error", e.Message); }
                catch (FormatException e) { reply = new Obj().Set("error", e.Message); }
                catch (IOException e) { reply = new Obj().Set("error", e.Message); }
                catch (UnauthorizedAccessException e) { reply = new Obj().Set("error", e.Message); }
                var b = Encoding.UTF8.GetBytes(Json.Write(reply ?? new Obj()));
                c.Response.ContentType = "application/json";
                c.Response.Headers["Cache-Control"] = "no-store";
                c.Response.ContentLength64 = b.Length;
                c.Response.OutputStream.Write(b, 0, b.Length);
                c.Response.Close();
            }
            catch (Exception e) { Util.Log(path + ": " + e.Message); try { c.Response.Abort(); } catch (Exception) { } }
        }

        static Dictionary<string, object> Body(HttpListenerRequest r)
        {
            using (var s = new StreamReader(r.InputStream, Encoding.UTF8)) return Json.Read(s.ReadToEnd());
        }

        static object ChunkReply(string status, Chunk c)
        {
            var o = new Obj().Set("status", status);
            if (c != null) o.Set("n", c.N).Set("segs", c.Segments.Select(s => new object[] { s.File, s.Offset, s.Length }).ToList());
            return o;
        }

        static object Api(string op, HttpListenerRequest r)
        {
            switch (op)
            {
                case "state":
                    Interlocked.Exchange(ref lastPoll, Clock.Ms);
                    var m = peers.Main;
                    var said = notice;
                    notice = "";
                    return new Obj().Set("me", new Obj().Set("name", Environment.MachineName).Set("ip", m == null ? "" : m.Ip.ToString() + (peers.Port == DefaultPort ? "" : ":" + peers.Port))
                            .Set("kind", m == null ? "" : m.Kind).Set("speed", m == null ? 0 : m.Speed))
                        .Set("folders", engine.DescribeFolders(true)).Set("allowed", config.DescribeAllowed()).Set("pairings", engine.DescribePairings())
                        .Set("peers", peers.Describe()).Set("transfers", engine.Describe()).Set("notice", said);

                case "folders": return engine.RemoteFolders(Json.Str(Body(r), "peer"));
                case "list":
                {
                    var d = Body(r);
                    return Json.Str(d, "peer") == "me" ? engine.List(Json.Str(d, "folder")) : engine.RemoteList(Json.Str(d, "peer"), Json.Str(d, "folder"));
                }
                case "move":
                {
                    var d = Body(r);
                    var names = Json.Arr(d, "names").OfType<string>().ToList();
                    if (names.Count == 0) throw new InvalidDataException("Nothing is ticked");
                    if (Json.Str(d, "peer") == "me") return new Obj().Set("tid", engine.StartMove("me", "", Json.Str(d, "from"), names, Json.Str(d, "to")));
                    return engine.RemoteMove(Json.Str(d, "peer"), Json.Str(d, "from"), names, Json.Str(d, "to"), Json.Str(d, "where"));
                }
                case "pair": engine.Pair(Json.Str(Body(r), "peer")); return null;
                case "pairanswer":
                {
                    var d = Body(r);
                    engine.AnswerPairing(Json.Str(d, "id"), Json.Bool(d, "yes"));
                    return null;
                }
                case "revoke": engine.Revoke(Json.Str(Body(r), "id")); return null;
                case "addfolder":
                {
                    var d = Body(r);
                    var kind = Json.Str(d, "kind");
                    if (Headless) notice = engine.PickedFolder(Json.Str(d, "path"), kind); else ui.BeginInvoke((Action)(() => PickFolder(kind)));
                    return null;
                }
                case "renamefolder":
                {
                    var d = Body(r);
                    engine.RenameFolder(Json.Str(d, "id"), Json.Str(d, "name"));
                    return null;
                }
                case "removefolder": engine.RemoveFolder(Json.Str(Body(r), "id")); return null;

                case "send":
                {
                    var d = Body(r);
                    var files = Json.Arr(d, "files").Cast<object[]>().Select(f => new FileItem { Path = (string)f[0], Size = Convert.ToInt64(f[1]), Mtime = Convert.ToInt64(f[2]) }).ToList();
                    return new Obj().Set("tid", engine.Send(Json.Str(d, "peer"), Json.Str(d, "folder"), Json.Str(d, "where"), files, Json.Arr(d, "dirs").Cast<string>().ToList()));
                }
                case "next":
                {
                    var o = engine.Find(r.QueryString["tid"] ?? "");
                    if (o != null) o.Activity = Clock.Ms;
                    var c = o == null ? null : o.Next();
                    return ChunkReply(c == null ? "end" : "ok", c);
                }
                case "push":
                {
                    var o = engine.Find(r.QueryString["tid"] ?? "");
                    var c = o == null ? null : o.Pending(int.Parse(r.QueryString["n"]));
                    int lane = int.Parse(r.QueryString["lane"]);
                    if (c == null || lane < 0 || lane >= Outgoing.Lanes || r.ContentLength64 != c.Length) return ChunkReply("end", null);
                    var status = engine.Push(o, c, lane, r.InputStream);
                    if (status == "retry") return ChunkReply("retry", null);
                    var next = status == "ok" ? o.Next() : null;
                    return ChunkReply(next == null ? "end" : "ok", next);
                }
                case "fail":
                {
                    var d = Body(r);
                    var o = engine.Find(Json.Str(d, "tid"));
                    if (o != null) engine.Fail(o, Json.Str(d, "error"));
                    return null;
                }
                case "cancel": engine.Cancel(Json.Str(Body(r), "tid")); return null;
                case "clear": engine.ClearFinished(); return null;
                case "connect":
                {
                    var a = Json.Str(Body(r), "address").Trim();
                    Peers.Parse(a);
                    string id;
                    try { id = peers.ConnectManual(a); }
                    catch (Exception e) { return new Obj().Set("error", e.Message == "That is this PC" ? e.Message : "Nothing answered at " + a); }
                    lock (config.Manual) config.Manual.Add(a);
                    config.Save();
                    return new Obj().Set("id", id);
                }
                case "forget": config.Forget(Json.Str(Body(r), "id")); return null;
                case "open":
                {
                    var d = Body(r);
                    var f = engine.FindFolder(Json.Str(d, "folder"), null);
                    Show(f != null ? f.Path : engine.ResultOf(Json.Str(d, "tid")));
                    return null;
                }
            }
            throw new InvalidDataException("Unknown request");
        }
    }
}
