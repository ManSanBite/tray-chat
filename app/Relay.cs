using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace TrayChat
{
    // The internet backup. Keeps a copy of the messages in your own Firebase database and picks up the texts a phone leaves there.
    // Everything is sealed with a secret only this PC and the phone have: Google can see when something is sent, not what.
    public class Relay
    {
        const int RetryAfter = 5000, Silence = 75000; // Firebase sends a sign of life every 30 seconds

        // A text from the phone, either on its own ("path":"/1","data":"...") or in a list ("1":"...").
        static readonly Regex Sent = new Regex("\"(?:path\":\"/)?(\\d+)\"(?:,\"data\")?:\"([\\w.-]+)\"");

        readonly Store store;
        readonly Func<string> address;
        readonly Action changed;
        readonly string room;
        readonly byte[] sealing, checking;
        readonly AutoResetEvent news = new AutoResetEvent(true);
        readonly List<string> taken = new List<string>(); // texts that are in the chat now and can leave the database
        volatile HttpWebRequest stream;
        volatile bool stopped, reading, writing;
        bool reported;

        public readonly string Setup, Database, Key; // Setup is all the phone needs. Key lets its internet page talk to this PC directly.
        public bool Connected { get { return reading && writing; } }

        // setup: the address of the database, a space and the secret
        public Relay(string setup, Store store, Func<string> address, Action changed)
        {
            this.store = store;
            this.address = address;
            this.changed = changed;
            Setup = setup;
            Database = setup.Split(' ')[0];
            byte[] secret = FromText(setup.Split(' ')[1]);
            room = Database + "/" + ToText(Hmac(secret, "room"));
            Key = ToText(Hmac(secret, "key"));
            sealing = Hmac(secret, "seal");
            checking = Hmac(secret, "check");
        }

        public void Start()
        {
            store.Added += delegate { news.Set(); };
            NetworkChange.NetworkAddressChanged += Reconnect;
            new Thread(Read) { IsBackground = true }.Start();
            new Thread(Write) { IsBackground = true }.Start();
        }

        // Also empties the database, so a phone that was paired before finds nothing there.
        public void Stop()
        {
            stopped = true;
            NetworkChange.NetworkAddressChanged -= Reconnect;
            Reconnect(null, null);
        }

        void Reconnect(object sender, EventArgs e)
        {
            if (stream != null) stream.Abort();
            news.Set(); // the phone needs this PC's new address
        }

        void Report()
        {
            lock (news)
            {
                if (reported == Connected) return;
                reported = Connected;
            }
            changed();
        }

        // Waits for texts from the phone.
        void Read()
        {
            var seen = new HashSet<string>(); // a text stays in the database until Write removes it, so it can come by twice
            while (!stopped)
            {
                try
                {
                    stream = Request("GET", room + "/in.json");
                    stream.Accept = "text/event-stream";
                    using (WebResponse response = stream.GetResponse())
                    using (var lines = new StreamReader(response.GetResponseStream()))
                    {
                        reading = true;
                        Report();
                        bool all = true; // the first change lists everything that is waiting
                        for (string line = lines.ReadLine(); line != null; line = lines.ReadLine())
                        {
                            if (stopped || line == "event: cancel") stream.Abort(); // cancel: the database rules changed
                            if (stopped || !line.StartsWith("data: {")) continue;
                            if (all) seen.RemoveWhere(id => !line.Contains(id));
                            all = false;
                            foreach (Match text in Sent.Matches(line))
                            {
                                string id = text.Groups[1].Value;
                                if (seen.Contains(id)) continue;
                                Take(id, text.Groups[2].Value);
                                seen.Add(id);
                            }
                        }
                    }
                }
                catch (Exception) { } // no internet, sleep, another network or a full disk; whatever wasn't taken comes again
                reading = false;
                Report();
                Thread.Sleep(RetryAfter);
            }
        }

        // shortcut: a crash between adding a text and removing it from the database adds it twice; the chat file would need the phone's ids to prevent that
        void Take(string id, string value)
        {
            string text = Open("in/" + id, value);
            lock (taken) // Write sees both or neither, so on the phone the text goes from waiting to sent in one step
            {
                try { if (text != null) store.AddText(true, text); }
                catch (ArgumentException) { } // too long, which the phone page refuses to send
                taken.Add(id);
            }
            news.Set();
        }

        // Brings the database in line with the chat. After a failure it works out the same changes again.
        void Write()
        {
            HashSet<string> there = null; // ids of the messages in the database
            string told = null; // the address the phone knows
            while (true)
            {
                news.WaitOne();
                if (stopped) break;
                try
                {
                    if (there == null)
                        there = new HashSet<string>(Regex.Matches(Send("GET", room + "/m.json?shallow=true", null), "\\d+").Cast<Match>().Select(m => m.Value));
                    Dictionary<string, ChatMessage> here;
                    string[] done;
                    lock (taken)
                    {
                        here = store.After(0).ToDictionary(m => m.Id.ToString());
                        done = taken.ToArray();
                    }
                    string now = address() ?? told;
                    var changes = new List<string>();
                    if (now != told) changes.Add(Change("pc", now));
                    changes.AddRange(here.Where(m => !there.Contains(m.Key)).Select(m => Change("m/" + m.Key, Server.Json(m.Value))));
                    changes.AddRange(there.Where(id => !here.ContainsKey(id)).Select(id => Change("m/" + id, null)));
                    changes.AddRange(done.Select(id => Change("in/" + id, null)));
                    if (changes.Count > 0) Send("PATCH", room + ".json?print=silent", "{" + string.Join(",", changes) + "}");
                    there = new HashSet<string>(here.Keys);
                    told = now;
                    lock (taken) taken.RemoveRange(0, done.Length);
                    writing = true;
                    Report();
                }
                catch (Exception)
                {
                    writing = false;
                    Report();
                    Thread.Sleep(RetryAfter);
                    news.Set();
                }
            }
            // shortcut: without internet right now the sealed messages stay behind; delete them in the Firebase console if that matters
            try { Send("DELETE", room + ".json", null); }
            catch (Exception) { }
        }

        string Change(string path, string value)
        {
            return "\"" + path + "\":" + (value == null ? "null" : "\"" + Seal(path, value) + "\"");
        }

        // The path is part of the seal, so nothing can be moved to another place and still open.
        public string Seal(string path, string text)
        {
            using (Aes aes = Aes.Create())
            using (ICryptoTransform encrypt = aes.CreateEncryptor(sealing, aes.IV))
            {
                byte[] plain = Encoding.UTF8.GetBytes(text);
                string body = ToText(aes.IV) + "." + ToText(encrypt.TransformFinalBlock(plain, 0, plain.Length));
                return body + "." + Sign(path + "\n" + body);
            }
        }

        // Null when it wasn't sealed with this secret for this path.
        public string Open(string path, string value)
        {
            string[] parts = value.Split('.');
            if (parts.Length != 3 || Sign(path + "\n" + parts[0] + "." + parts[1]) != parts[2]) return null;
            using (Aes aes = Aes.Create())
            using (ICryptoTransform decrypt = aes.CreateDecryptor(sealing, FromText(parts[0])))
            {
                byte[] body = FromText(parts[1]);
                return Encoding.UTF8.GetString(decrypt.TransformFinalBlock(body, 0, body.Length));
            }
        }

        public string Sign(string text) { return ToText(Hmac(checking, text)); }

        public static string NewSecret() { return ToText(Server.RandomBytes(32)); }

        // Throws when the database can't be reached or its rules refuse.
        public static void Check(string database)
        {
            string room = database + "/" + NewSecret() + ".json";
            Send("PUT", room, "1");
            Send("GET", room, null);
            Send("DELETE", room, null);
        }

        static string Send(string method, string url, string body)
        {
            HttpWebRequest request = Request(method, url);
            if (body != null) using (var writer = new StreamWriter(request.GetRequestStream())) writer.Write(body);
            using (WebResponse response = request.GetResponse())
            using (var reader = new StreamReader(response.GetResponseStream())) return reader.ReadToEnd();
        }

        static HttpWebRequest Request(string method, string url)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.Method = method;
            request.Timeout = 30000;
            request.ReadWriteTimeout = Silence;
            request.ServicePoint.Expect100Continue = false;
            request.ServicePoint.ConnectionLimit = 8; // with the usual 2, a request can end up queueing behind the one that never ends
            return request;
        }

        static byte[] Hmac(byte[] key, string text)
        {
            using (var hmac = new HMACSHA256(key)) return hmac.ComputeHash(Encoding.UTF8.GetBytes(text));
        }

        // Base64 with characters that are safe in addresses and in Firebase.
        static string ToText(byte[] bytes) { return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_'); }

        static byte[] FromText(string text)
        {
            return Convert.FromBase64String(text.Replace('-', '+').Replace('_', '/') + new string('=', (4 - text.Length % 4) % 4));
        }
    }
}
