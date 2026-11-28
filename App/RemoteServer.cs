using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace NowPlaying
{
    // Mini serveur web local : sert la page « télécommande » au téléphone et reçoit ses commandes.
    // Toutes les commandes exigent la clé secrète contenue dans le QR code.
    sealed class RemoteServer
    {
        public const int BasePort = 5317, PortCount = 10;

        readonly string _token;
        readonly Func<string> _state;
        readonly Func<byte[]> _art;
        readonly Func<string, string, Task> _cmd;
        TcpListener _listener;
        CancellationTokenSource _cts;
        static byte[] _html, _icon;

        public int Port { get; private set; }
        public bool IsRunning => _listener != null;

        public RemoteServer(string token, Func<string> state, Func<byte[]> art, Func<string, string, Task> cmd)
        {
            _token = token; _state = state; _art = art; _cmd = cmd;
        }

        public void Start()
        {
            if (IsRunning) return;
            for (int p = BasePort; p < BasePort + PortCount && _listener == null; p++)
            {
                try
                {
                    var l = new TcpListener(IPAddress.Any, p);
                    l.Start();
                    _listener = l; Port = p;
                }
                catch (SocketException) { }
            }
            if (_listener == null) throw new IOException("Aucun port libre pour la télécommande");
            _cts = new CancellationTokenSource();
            _ = AcceptLoop(_listener, _cts.Token);
        }

        public void Stop()
        {
            _cts?.Cancel();
            try { _listener?.Stop(); } catch { }
            _listener = null;
        }

        async Task AcceptLoop(TcpListener l, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient c;
                try { c = await l.AcceptTcpClientAsync(ct); }
                catch { break; }
                _ = Task.Run(() => Handle(c));
            }
        }

        async Task Handle(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.NoDelay = true;
                    var s = client.GetStream();
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));

                    // Lecture des en-têtes (les requêtes n'ont pas de corps : tout passe dans l'adresse)
                    var buf = new byte[8192];
                    int n = 0, end = -1;
                    while (end < 0)
                    {
                        if (n == buf.Length) return;
                        int r = await s.ReadAsync(buf.AsMemory(n), cts.Token);
                        if (r <= 0) return;
                        n += r;
                        end = HeaderEnd(buf, n);
                    }
                    var line = Encoding.ASCII.GetString(buf, 0, end).Split("\r\n")[0].Split(' ');
                    if (line.Length < 2) return;
                    string method = line[0], target = line[1], path = target, query = "";
                    int qi = target.IndexOf('?');
                    if (qi >= 0) { path = target.Substring(0, qi); query = target.Substring(qi + 1); }
                    await Route(s, method, path, ParseQuery(query), cts.Token);
                }
                catch { }
            }
        }

        async Task Route(Stream s, string method, string path, Dictionary<string, string> q, CancellationToken ct)
        {
            switch (path)
            {
                case "/":
                case "/index.html":
                    await Send(s, 200, "text/html; charset=utf-8", Html(), "no-cache", ct); return;
                case "/icon.png":
                    await Send(s, 200, "image/png", Icon(), "max-age=86400", ct); return;
                case "/manifest.webmanifest":
                    await Send(s, 200, "application/manifest+json", Encoding.UTF8.GetBytes(
                        "{\"name\":\"En ce moment\",\"short_name\":\"En ce moment\",\"start_url\":\"/\",\"display\":\"standalone\"," +
                        "\"background_color\":\"#07070b\",\"theme_color\":\"#07070b\",\"icons\":[{\"src\":\"/icon.png\",\"sizes\":\"256x256\",\"type\":\"image/png\"}]}"),
                        "max-age=86400", ct); return;
            }

            if (!path.StartsWith("/api/")) { await Send(s, 404, "text/plain", Encoding.UTF8.GetBytes("Introuvable"), "no-store", ct); return; }
            if (!Authorized(q)) { await Send(s, 403, "application/json", Encoding.UTF8.GetBytes("{\"error\":\"token\"}"), "no-store", ct); return; }

            switch (path)
            {
                case "/api/state":
                    await Send(s, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(_state()), "no-store", ct); return;
                case "/api/art":
                    var art = _art();
                    if (art == null) await Send(s, 404, "text/plain", Array.Empty<byte>(), "no-store", ct);
                    else await Send(s, 200, "image/jpeg", art, "private, max-age=31536000", ct);   // l'adresse change à chaque pochette
                    return;
                case "/api/cmd":
                    if (method != "POST") { await Send(s, 405, "text/plain", Array.Empty<byte>(), "no-store", ct); return; }
                    q.TryGetValue("a", out var a);
                    q.TryGetValue("v", out var v);
                    await _cmd(a ?? "", v);
                    await Send(s, 200, "application/json", Encoding.UTF8.GetBytes("{}"), "no-store", ct); return;
            }
            await Send(s, 404, "text/plain", Array.Empty<byte>(), "no-store", ct);
        }

        bool Authorized(Dictionary<string, string> q)
        {
            if (!q.TryGetValue("k", out var k) || k == null) return false;
            return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(k), Encoding.UTF8.GetBytes(_token));
        }

        static async Task Send(Stream s, int code, string type, byte[] body, string cache, CancellationToken ct)
        {
            string reason = code switch { 200 => "OK", 403 => "Forbidden", 404 => "Not Found", 405 => "Method Not Allowed", _ => "Error" };
            var head = $"HTTP/1.1 {code} {reason}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\n" +
                       $"Cache-Control: {cache}\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\n";
            await s.WriteAsync(Encoding.ASCII.GetBytes(head), ct);
            if (body.Length > 0) await s.WriteAsync(body, ct);
            await s.FlushAsync(ct);
        }

        static int HeaderEnd(byte[] b, int n)
        {
            for (int i = 3; i < n; i++)
                if (b[i - 3] == '\r' && b[i - 2] == '\n' && b[i - 1] == '\r' && b[i] == '\n') return i - 3;
            return -1;
        }

        static Dictionary<string, string> ParseQuery(string q)
        {
            var d = new Dictionary<string, string>();
            foreach (var part in q.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int i = part.IndexOf('=');
                string k = Uri.UnescapeDataString(i < 0 ? part : part.Substring(0, i));
                string v = i < 0 ? "" : Uri.UnescapeDataString(part.Substring(i + 1).Replace('+', ' '));
                d[k] = v;
            }
            return d;
        }

        static byte[] Html() => _html ??= Resource("NowPlaying.Remote.html");
        static byte[] Icon() => _icon ??= Resource("NowPlaying.icon.png");

        static byte[] Resource(string name)
        {
            using var st = Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
            if (st == null) return Array.Empty<byte>();
            using var ms = new MemoryStream();
            st.CopyTo(ms);
            return ms.ToArray();
        }

        // Adresse du PC sur le réseau local (celle du Wi-Fi / Ethernet qui mène à la box)
        public static string LocalIp()
        {
            string best = null; int bestScore = -1;
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                IPInterfaceProperties props;
                try { props = ni.GetIPProperties(); } catch { continue; }
                bool gateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                string desc = (ni.Name + " " + ni.Description).ToLowerInvariant();
                bool virt = new[] { "virtual", "vmware", "hyper-v", "vethernet", "wsl", "vpn", "tap", "bluetooth" }.Any(desc.Contains);
                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    string ip = ua.Address.ToString();
                    if (ip.StartsWith("169.254.") || ip.StartsWith("127.")) continue;
                    int score = (gateway ? 4 : 0) + (virt ? 0 : 2) + (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 1 : 0);
                    if (score > bestScore) { best = ip; bestScore = score; }
                }
            }
            return best;
        }
    }
}
