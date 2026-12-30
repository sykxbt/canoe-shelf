using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace CanoeShelf
{
    class Link
    {
        public IPAddress Ip;
        public IPAddress Mask;
        public string Kind;
        public long Speed;
        public bool Gateway;

        public bool Contains(IPAddress other)
        {
            byte[] a = Ip.GetAddressBytes(), b = other.GetAddressBytes(), m = Mask.GetAddressBytes();
            for (int i = 0; i < 4; i++) if ((a[i] & m[i]) != (b[i] & m[i])) return false;
            return true;
        }
        public IPAddress Broadcast
        {
            get
            {
                byte[] a = Ip.GetAddressBytes(), m = Mask.GetAddressBytes();
                for (int i = 0; i < 4; i++) a[i] = (byte)(a[i] | ~m[i]);
                return new IPAddress(a);
            }
        }
    }

    class Route
    {
        public IPEndPoint To;
        public string Kind = "";
        public long Speed;
        public long Seen;
    }

    class Peer
    {
        public string Id;
        public string Name;
        public readonly Dictionary<string, Route> Routes = new Dictionary<string, Route>();
    }

    /// <summary>Finds other PCs on the network and opens connections to them over the fastest link.</summary>
    class Peers
    {
        public const int BeaconPort = 48133;
        const int OnlineMs = 12000;
        readonly Config config;
        readonly IPAddress bind;
        readonly Dictionary<string, Peer> peers = new Dictionary<string, Peer>();
        volatile List<Link> links = new List<Link>();
        UdpClient udp;
        public int Port;

        public Peers(Config c, IPAddress bindTo) { config = c; bind = bindTo; }

        public void Start(bool discovery)
        {
            links = ReadLinks();
            if (discovery)
            {
                udp = new UdpClient();
                udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                // Windows reports "port unreachable" replies as errors on the next receive; turn that off.
                udp.Client.IOControl(unchecked((int)0x9800000C), new byte[4], null);
                udp.EnableBroadcast = true;
                udp.Client.Bind(new IPEndPoint(bind, BeaconPort));
                Run(Listen);
            }
            Run(Announce);
            Run(KeepManual);
        }

        static void Run(ThreadStart t) { new Thread(t) { IsBackground = true }.Start(); }

        static List<Link> ReadLinks()
        {
            var list = new List<Link>();
            foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
            {
                try
                {
                    if (n.OperationalStatus != OperationalStatus.Up) continue;
                    bool wifi = n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
                    if (!wifi && n.NetworkInterfaceType != NetworkInterfaceType.Ethernet && n.NetworkInterfaceType != NetworkInterfaceType.GigabitEthernet) continue;
                    var p = n.GetIPProperties();
                    foreach (var u in p.UnicastAddresses)
                    {
                        if (u.Address.AddressFamily != AddressFamily.InterNetwork || u.IPv4Mask == null) continue;
                        if (u.IPv4Mask.Equals(IPAddress.Broadcast) || u.IPv4Mask.Equals(IPAddress.Any)) continue;
                        list.Add(new Link
                        {
                            Ip = u.Address, Mask = u.IPv4Mask, Kind = wifi ? "Wi-Fi" : "Ethernet", Speed = n.Speed,
                            Gateway = p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))
                        });
                    }
                }
                catch (NetworkInformationException) { }
            }
            return list;
        }

        byte[] Beacon(Link l, bool reply)
        {
            return Encoding.UTF8.GetBytes(Json.Write(new Obj().Set("app", "canoe-shelf").Set("v", 1).Set("id", config.Id)
                .Set("name", Environment.MachineName).Set("port", Port).Set("kind", l.Kind).Set("speed", l.Speed).Set("reply", reply)));
        }

        void Announce()
        {
            for (int n = 1; ; n++)
            {
                if (n % 4 == 0) { try { links = ReadLinks(); } catch (Exception) { } }
                if (udp != null)
                    foreach (var l in links)
                    {
                        // A socket per link makes sure the message really leaves through that link.
                        try
                        {
                            using (var s = new UdpClient(new IPEndPoint(l.Ip, 0)))
                            {
                                s.EnableBroadcast = true;
                                var b = Beacon(l, false);
                                s.Send(b, b.Length, new IPEndPoint(l.Broadcast, BeaconPort));
                            }
                        }
                        catch (SocketException) { }
                    }
                Thread.Sleep(2000);
            }
        }

        void Listen()
        {
            while (true)
            {
                try
                {
                    var from = new IPEndPoint(IPAddress.Any, 0);
                    var d = Json.Read(Encoding.UTF8.GetString(udp.Receive(ref from)));
                    var id = Json.Str(d, "id");
                    if (Json.Str(d, "app") != "canoe-shelf" || id == config.Id || id.Length != 64) continue;
                    long port = Json.Num(d, "port");
                    if (port < 1 || port > 65535) continue;
                    bool isNew = Seen(id, Json.Str(d, "name"), new IPEndPoint(from.Address, (int)port), Json.Str(d, "kind"), Json.Num(d, "speed"));
                    var via = links.FirstOrDefault(l => l.Contains(from.Address));
                    if (isNew && via != null && !Json.Bool(d, "reply"))
                    {
                        var b = Beacon(via, true);
                        udp.Send(b, b.Length, new IPEndPoint(from.Address, BeaconPort));
                    }
                }
                catch (SocketException) { Thread.Sleep(200); }
                catch (Exception) { }
            }
        }

        /// <summary>Returns true when this PC was not known, or was offline, a moment ago.</summary>
        public bool Seen(string id, string name, IPEndPoint at, string kind, long speed)
        {
            lock (peers)
            {
                Peer p;
                if (!peers.TryGetValue(id, out p))
                {
                    if (peers.Count >= 200) foreach (var gone in peers.Values.Where(x => !Online(x)).Select(x => x.Id).ToList()) peers.Remove(gone);
                    if (peers.Count >= 200) return false;
                    peers[id] = p = new Peer { Id = id };
                }
                bool was = Online(p);
                p.Name = name.Length > 40 ? name.Substring(0, 40) : name;
                Route r;
                var key = at.Address.ToString();
                if (!p.Routes.TryGetValue(key, out r))
                {
                    if (p.Routes.Count > 8) p.Routes.Clear();
                    p.Routes[key] = r = new Route();
                }
                r.To = at; r.Seen = Clock.Ms;
                if (kind.Length > 0) { r.Kind = kind == "Ethernet" ? "Ethernet" : "Wi-Fi"; r.Speed = speed; }
                return !was;
            }
        }

        static bool Online(Peer p) { return p.Routes.Values.Any(r => Clock.Ms - r.Seen < OnlineMs); }

        public string NameOf(string id)
        {
            lock (peers) { Peer p; return peers.TryGetValue(id, out p) && !string.IsNullOrEmpty(p.Name) ? p.Name : "The other PC"; }
        }

        long Usable(Route r)
        {
            var l = links.FirstOrDefault(x => x.Contains(r.To.Address));
            if (l == null) return 0;
            return r.Speed > 0 ? Math.Min(l.Speed, r.Speed) : l.Speed;
        }

        // Wi-Fi reports its radio speed, which real transfers reach about half of.
        long Rank(Route r)
        {
            var l = links.FirstOrDefault(x => x.Contains(r.To.Address));
            bool wifi = r.Kind == "Wi-Fi" || (l != null && l.Kind == "Wi-Fi");
            return wifi ? Usable(r) / 2 : Usable(r);
        }

        public Link Main
        {
            get { return links.OrderByDescending(l => l.Gateway).ThenByDescending(l => l.Kind == "Ethernet").ThenByDescending(l => l.Speed).FirstOrDefault(); }
        }

        public List<object> Describe()
        {
            lock (peers)
                return peers.Values.Where(Online).OrderBy(p => p.Name).Select(p =>
                {
                    var r = p.Routes.Values.Where(x => Clock.Ms - x.Seen < OnlineMs).OrderByDescending(Rank).First();
                    var l = links.FirstOrDefault(x => x.Contains(r.To.Address));
                    return (object)new Obj().Set("id", p.Id).Set("name", p.Name).Set("ip", r.To.Address.ToString())
                        .Set("kind", r.Kind).Set("speed", r.Speed).Set("myKind", l == null ? "" : l.Kind).Set("mySpeed", l == null ? 0 : l.Speed)
                        .Set("paired", config.IsVerified(p.Id));
                }).ToList();
        }

        /// <summary>Opens a connection and checks that it really is the PC we think it is.</summary>
        public Wire Connect(string id)
        {
            List<Route> routes;
            lock (peers)
            {
                Peer p;
                if (!peers.TryGetValue(id, out p)) throw new IOException("That PC is not on the network");
                routes = p.Routes.Values.OrderByDescending(r => Clock.Ms - r.Seen < OnlineMs).ThenByDescending(Rank).ToList();
            }
            Exception last = null;
            foreach (var r in routes)
            {
                try
                {
                    var w = Open(r.To);
                    if (w.PeerId == id) return w;
                    w.Dispose();
                    last = new IOException("A different PC answered");
                }
                catch (Exception e) { last = e; }
            }
            throw new IOException("Could not connect", last);
        }

        Wire Open(IPEndPoint to)
        {
            // Leave from the matching link, so a VPN cannot pull the traffic into its tunnel.
            var via = links.FirstOrDefault(l => l.Contains(to.Address));
            var tcp = via != null ? new TcpClient(new IPEndPoint(via.Ip, 0)) : new TcpClient(AddressFamily.InterNetwork);
            try
            {
                var a = tcp.BeginConnect(to.Address, to.Port, null, null);
                if (!a.AsyncWaitHandle.WaitOne(4000)) throw new IOException("No answer");
                tcp.EndConnect(a);
                return Wire.Client(tcp, config.Cert);
            }
            catch { tcp.Close(); throw; }
        }

        public Obj Hello(string op)
        {
            var m = Main;
            return new Obj().Set("op", op).Set("name", Environment.MachineName).Set("port", Port)
                .Set("kind", m == null ? "" : m.Kind).Set("speed", m == null ? 0 : m.Speed);
        }

        /// <summary>Contact a PC by address, for networks that block discovery.</summary>
        public string ConnectManual(string address)
        {
            var to = Parse(address);
            using (var w = Open(to))
            {
                if (w.PeerId == config.Id) throw new IOException("That is this PC");
                w.Send(Hello("hello"));
                var d = w.Receive(Wire.SmallMessage);
                Seen(w.PeerId, Json.Str(d, "name"), to, Json.Str(d, "kind"), Json.Num(d, "speed"));
                return w.PeerId;
            }
        }

        public static IPEndPoint Parse(string address)
        {
            var parts = address.Trim().Split(':');
            IPAddress ip; int port = Program.DefaultPort;
            if (parts.Length > 2 || !IPAddress.TryParse(parts[0], out ip) || ip.AddressFamily != AddressFamily.InterNetwork
                || (parts.Length == 2 && !int.TryParse(parts[1], out port)) || port < 1 || port > 65535 || parts[0].Split('.').Length != 4)
                throw new FormatException("Enter an address like 192.168.1.20");
            return new IPEndPoint(ip, port);
        }

        void KeepManual()
        {
            while (true)
            {
                string[] all;
                lock (config.Manual) all = config.Manual.ToArray();
                foreach (var a in all) { try { ConnectManual(a); } catch (Exception) { } }
                Thread.Sleep(4000);
            }
        }
    }
}
