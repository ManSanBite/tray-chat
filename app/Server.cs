using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace TrayChat
{
    // Serves the phone page. TcpListener instead of HttpListener, because that one needs admin rights to listen on the network.
    // Each request gets a short-lived thread. Open pages wait in a list and cost no thread.
    public class Server
    {
        const int MaxRequests = 40, MaxTextBytes = 80000, MaxPhotoBytes = 100 * 1024 * 1024, PingEvery = 10000;
        const string CookieName = "traychat=";
        const string AnyPage = "Access-Control-Allow-Origin: *\r\n"; // safe: browsers don't send the cookie along from other pages, so those need the key

        class Phone { public TcpClient Tcp; public long Last; }

        readonly Store store;
        readonly IPEndPoint endpoint;
        readonly byte[] page;
        readonly string keyFile, backupFile;
        readonly List<Phone> phones = new List<Phone>();
        readonly object pairing = new object();
        Timer ping;
        volatile string keyHash;
        volatile string code;
        volatile Relay backup;
        int wrongCodes, requests;

        public event Action Changed = delegate { };
        public bool Connected { get; private set; }
        public string Problem { get; private set; }
        public bool Paired { get { return keyHash != null; } }
        public bool PairingOpen { get { return code != null; } }
        public Relay Backup { get { return backup; } } // null when it is off

        public Server(Store store, string folder, IPEndPoint endpoint, byte[] page)
        {
            this.store = store;
            this.endpoint = endpoint;
            this.page = page;
            keyFile = Path.Combine(folder, "phone.key");
            backupFile = Path.Combine(folder, "relay.txt");
            if (File.Exists(keyFile)) keyHash = File.ReadAllText(keyFile);
        }

        public void Start()
        {
            store.Added += delegate { ThreadPool.QueueUserWorkItem(delegate { Push(false); }); };
            ping = new Timer(delegate { Push(true); }, null, PingEvery, PingEvery);
            new Thread(Listen) { IsBackground = true }.Start();
            string setup = File.Exists(backupFile) ? File.ReadAllText(backupFile) : "";
            if (Regex.IsMatch(setup, @"^https?://\S+ [\w-]{43}$")) StartBackup(setup);
        }

        // Each time with a new secret, so a phone that was paired before can't follow. An empty address turns the backup off.
        public void UseBackup(string database)
        {
            lock (pairing)
            {
                string setup = database == "" ? "" : database + " " + Relay.NewSecret();
                File.WriteAllText(backupFile, setup);
                StartBackup(setup);
            }
            Disconnect(); // open pages come back within seconds and learn about the change
        }

        void StartBackup(string setup)
        {
            Relay old = backup;
            backup = setup == "" ? null : new Relay(setup, store, Address, () => Changed());
            if (old != null) old.Stop();
            if (backup != null) backup.Start();
        }

        // The address to type on the phone, or null without a network.
        public string Address()
        {
            string ip = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up)
                .Select(n => n.GetIPProperties())
                .Where(p => p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
                .SelectMany(p => p.UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.Address.ToString()).FirstOrDefault();
            return ip == null ? null : "http://" + ip + ":" + endpoint.Port;
        }

        public string OpenPairing()
        {
            lock (pairing)
            {
                wrongCodes = 0;
                return code = (BitConverter.ToUInt32(RandomBytes(4), 0) % 1000000).ToString("D6");
            }
        }

        public void ClosePairing() { lock (pairing) code = null; }

        string Pair(string attempt)
        {
            string key;
            lock (pairing)
            {
                if (code == null) throw new InvalidOperationException("Pairing is closed. On the PC, right-click the chat icon and choose Pair phone.");
                if (attempt != code)
                {
                    if (++wrongCodes == 5) code = null; // guessing the code stops here
                    if (code == null) Changed();
                    throw new InvalidOperationException("Wrong code.");
                }
                key = BitConverter.ToString(RandomBytes(32)).Replace("-", "");
                File.WriteAllText(keyFile, Hash(key));
                keyHash = Hash(key);
                code = null;
            }
            Disconnect(); // only the newest phone keeps access
            if (backup != null) UseBackup(backup.Database);
            return key;
        }

        void Disconnect()
        {
            lock (phones)
            {
                foreach (Phone phone in phones) phone.Tcp.Close();
                phones.Clear();
                Connected = false;
            }
            Changed();
        }

        bool Known(string key)
        {
            Relay relay = backup;
            return keyHash != null && (Hash(key) == keyHash || relay != null && Hash(key) == Hash(relay.Key));
        }

        void Listen()
        {
            while (true)
            {
                var listener = new TcpListener(endpoint);
                try
                {
                    listener.Start();
                    Report(null);
                    while (true)
                    {
                        TcpClient tcp = listener.AcceptTcpClient();
                        new Thread(() => Serve(tcp)) { IsBackground = true }.Start();
                    }
                }
                catch (SocketException e)
                {
                    Report(e.SocketErrorCode == SocketError.AddressAlreadyInUse ? "port " + endpoint.Port + " is used by another program" : e.Message);
                }
                listener.Stop();
                Thread.Sleep(3000);
            }
        }

        void Report(string problem)
        {
            Problem = problem;
            Changed();
        }

        void Serve(TcpClient tcp)
        {
            int running = Interlocked.Increment(ref requests);
            bool stayOpen = false;
            try
            {
                tcp.NoDelay = true;
                tcp.ReceiveTimeout = tcp.SendTimeout = 15000;
                if (running <= MaxRequests) stayOpen = Answer(tcp);
            }
            catch (Exception) { } // cut off mid-request; the page says so and retries
            finally
            {
                Interlocked.Decrement(ref requests);
                if (!stayOpen) tcp.Close();
            }
        }

        bool Answer(TcpClient tcp)
        {
            Stream net = tcp.GetStream();
            try { return Route(tcp, net); }
            catch (Exception e)
            {
                Reply(net, "400 Bad Request", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(e.Message), "");
                return false;
            }
        }

        // Returns true when the connection stays open to push messages.
        bool Route(TcpClient tcp, Stream net)
        {
            var input = new BufferedStream(net);
            string[] request = ReadLine(input).Split(' ');
            string[] target = request[1].Split(new[] { '?' }, 2);
            string method = request[0], path = target[0], query = target.Length > 1 ? target[1] : "";
            string key = query; // the internet page has no cookie for this PC, so it adds its key to the address
            long length = 0;
            for (string line = ReadLine(input); line != ""; line = ReadLine(input))
            {
                string[] header = line.Split(new[] { ':' }, 2);
                if (header[0].Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) length = long.Parse(header[1]);
                if (query == "" && header[0].Equals("Cookie", StringComparison.OrdinalIgnoreCase))
                    foreach (string cookie in header[1].Split(';'))
                        if (cookie.Trim().StartsWith(CookieName)) key = cookie.Trim().Substring(CookieName.Length);
            }

            if (method == "GET" && path == "/")
            {
                Reply(net, "200 OK", "text/html; charset=utf-8", page, "Cache-Control: no-store\r\n" + (Known(key) ? SetCookie(key) : ""));
                return false;
            }
            if (method == "POST" && path == "/pair")
            {
                Reply(net, "200 OK", "text/plain", new byte[0], SetCookie(Pair(ReadText(input, length))));
                return false;
            }
            Relay relay = backup;
            if (method == "GET" && path == "/hello" && relay != null)
            {
                // Proves to the internet page that this is its own PC, and not something else with the same address on another network.
                Reply(net, "200 OK", "text/plain", Encoding.ASCII.GetBytes(relay.Sign("hello/" + query)), "");
                return false;
            }
            if (!Known(key))
            {
                Reply(net, "401 Unauthorized", "text/plain", Encoding.ASCII.GetBytes("This phone isn't paired."), "");
                return false;
            }
            if (method == "GET" && path == "/away")
            {
                Reply(net, "200 OK", "text/plain", Encoding.ASCII.GetBytes(relay == null ? "" : relay.Setup), "Cache-Control: no-store\r\n");
                return false;
            }
            if (method == "GET" && path == "/events")
            {
                Write(net, "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nCache-Control: no-store\r\nConnection: close\r\n" + AnyPage + "\r\n");
                lock (phones) phones.Add(new Phone { Tcp = tcp });
                Push(false);
                return true;
            }
            if (method == "POST" && path == "/text")
            {
                store.AddText(true, ReadText(input, length));
                Reply(net, "200 OK", "text/plain", new byte[0], "");
                return false;
            }
            if (method == "POST" && path == "/photo")
            {
                if (length > MaxPhotoBytes) throw new InvalidDataException("That photo is larger than 100 MB.");
                string temp = Path.GetTempFileName();
                try
                {
                    using (var file = File.Create(temp)) Copy(input, file, length);
                    store.AddPhoto(true, temp);
                }
                finally { File.Delete(temp); }
                Reply(net, "200 OK", "text/plain", new byte[0], "");
                return false;
            }

            long id;
            bool thumbnail = path.StartsWith("/thumb/");
            ChatMessage m = null;
            if (method == "GET" && (thumbnail || path.StartsWith("/photo/")) && long.TryParse(path.Substring(7), out id))
                m = store.After(id - 1).FirstOrDefault(x => x.Id == id && x.Photo != "");
            string photo = m == null ? "" : thumbnail ? store.ThumbnailPath(m) : store.PhotoPath(m);
            if (!File.Exists(photo))
            {
                Reply(net, "404 Not Found", "text/plain", new byte[0], "");
                return false;
            }
            string type = thumbnail || photo.EndsWith(".jpg") ? "image/jpeg" : "image/" + Path.GetExtension(photo).Substring(1);
            using (var file = new FileStream(photo, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                Write(net, Head("200 OK", type, file.Length, "Cache-Control: private, max-age=31536000, immutable\r\n"));
                file.CopyTo(net);
            }
            return false;
        }

        // Sends every open page what it has not had yet, so it is safe to call at any time.
        void Push(bool alive)
        {
            bool changed;
            lock (phones)
            {
                phones.RemoveAll(phone => !Send(phone, alive));
                changed = Connected != phones.Count > 0;
                Connected = phones.Count > 0;
            }
            if (changed) Changed();
        }

        bool Send(Phone phone, bool alive)
        {
            try
            {
                // The page sends nothing more on this connection, so "readable" means it is gone.
                if (!phone.Tcp.Client.Poll(0, SelectMode.SelectRead))
                {
                    Stream net = phone.Tcp.GetStream();
                    foreach (ChatMessage m in store.After(phone.Last))
                    {
                        Write(net, "data: " + Json(m) + "\n\n");
                        phone.Last = m.Id;
                    }
                    if (alive) Write(net, "event: ping\ndata: 1\n\n");
                    return true;
                }
            }
            catch (Exception) { } // sleep or a Wi-Fi drop; the page reconnects by itself
            phone.Tcp.Close();
            return false;
        }

        public static string Json(ChatMessage m)
        {
            var json = new StringBuilder("{\"id\":" + m.Id + ",\"phone\":" + (m.FromPhone ? "true" : "false")
                + ",\"w\":" + m.Width + ",\"h\":" + m.Height + ",\"text\":\"");
            foreach (char c in m.Text)
                if (c < ' ' || c == '"' || c == '\\') json.AppendFormat("\\u{0:x4}", (int)c);
                else json.Append(c);
            return json.Append("\"}").ToString();
        }

        static string ReadLine(Stream input)
        {
            var line = new StringBuilder();
            for (int b = input.ReadByte(); b != '\n'; b = input.ReadByte())
            {
                if (b < 0 || line.Length > 8192) throw new IOException("Bad request.");
                if (b != '\r') line.Append((char)b);
            }
            return line.ToString();
        }

        static string ReadText(Stream input, long length)
        {
            if (length > MaxTextBytes) throw new InvalidDataException("That message is too long. The limit is 20,000 characters.");
            var body = new MemoryStream();
            Copy(input, body, length);
            return Encoding.UTF8.GetString(body.ToArray());
        }

        static void Copy(Stream from, Stream to, long length)
        {
            var buffer = new byte[65536];
            while (length > 0)
            {
                int read = from.Read(buffer, 0, (int)Math.Min(buffer.Length, length));
                if (read == 0) throw new IOException("The upload was cut off.");
                to.Write(buffer, 0, read);
                length -= read;
            }
        }

        static void Reply(Stream net, string status, string type, byte[] body, string headers)
        {
            Write(net, Head(status, type, body.Length, headers));
            net.Write(body, 0, body.Length);
        }

        static string Head(string status, string type, long length, string headers)
        {
            return "HTTP/1.1 " + status + "\r\nContent-Type: " + type + "\r\nContent-Length: " + length
                + "\r\nConnection: close\r\nX-Content-Type-Options: nosniff\r\n" + AnyPage + headers + "\r\n";
        }

        static void Write(Stream net, string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            net.Write(bytes, 0, bytes.Length);
        }

        // 400 days is the longest Chrome allows. Every visit renews it.
        static string SetCookie(string key)
        {
            return "Set-Cookie: " + CookieName + key + "; Path=/; Max-Age=34560000; HttpOnly; SameSite=Strict\r\n";
        }

        static string Hash(string key)
        {
            using (var sha = SHA256.Create()) return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(key)));
        }

        public static byte[] RandomBytes(int count)
        {
            var bytes = new byte[count];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
            return bytes;
        }
    }
}
