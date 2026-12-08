// =============================================================================
//  ĐIỀU KHIỂN PC TỪ ĐIỆN THOẠI  -  phiên bản 1.0
//
//  Chạy trên máy tính Windows. Trên điện thoại mở trình duyệt (Chrome/Safari),
//  vào địa chỉ hiện trên cửa sổ chương trình (cùng mạng LAN/Wi-Fi, hoặc qua
//  Tailscale khi ở xa), nhập mã PIN là xem được màn hình, điều khiển chuột,
//  bàn phím (gõ được tiếng Việt), chép/dán chữ, khóa/tắt máy.
//
//  Không cần cài thêm gì: chạy TaoVaChay.bat để tạo DieuKhienPC.exe bằng
//  trình biên dịch csc.exe có sẵn trong .NET Framework của Windows.
// =============================================================================
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("Dieu khien PC tu dien thoai")]
[assembly: System.Reflection.AssemblyProduct("DieuKhienPC")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.0.0.0")]

namespace DieuKhienPC
{
    static class Program
    {
        public const string Version = "1.0";

        [STAThread]
        static void Main(string[] args)
        {
            Native.MakeDpiAware();
            bool minimized = false;
            foreach (string a in args) if (a.ToLowerInvariant() == "/min") minimized = true;
            bool first;
            using (Mutex mx = new Mutex(true, "DieuKhienPC_MotPhienBan", out first))
            {
                if (!first)
                {
                    MessageBox.Show("Chương trình Điều khiển PC đang chạy rồi (xem dưới thanh Taskbar).",
                        "Điều khiển PC", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Config cfg = Config.Load();
                Server srv = new Server(cfg);
                Application.Run(new MainForm(cfg, srv, minimized));
            }
        }
    }

    // ------------------------------------------------------------------ Cài đặt
    class Config
    {
        public string Pin = "";
        public int Port = 8765;
        public bool KeepAwake = true;

        static string FilePath()
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DieuKhienPC");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "caidat.txt");
        }

        public static Config Load()
        {
            Config c = new Config();
            try
            {
                string f = FilePath();
                if (File.Exists(f))
                {
                    foreach (string line in File.ReadAllLines(f, Encoding.UTF8))
                    {
                        int i = line.IndexOf('=');
                        if (i <= 0) continue;
                        string k = line.Substring(0, i).Trim().ToLowerInvariant();
                        string v = line.Substring(i + 1).Trim();
                        int n;
                        if (k == "pin") c.Pin = v;
                        else if (k == "port" && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out n) && n > 0 && n < 65536) c.Port = n;
                        else if (k == "keepawake") c.KeepAwake = v == "1";
                    }
                }
            }
            catch { }
            if (c.Pin.Length < 4 || c.Pin.Length > 12 || !Util.AllDigits(c.Pin)) { c.Pin = Rand.Pin(); c.Save(); }
            return c;
        }

        public void Save()
        {
            try
            {
                File.WriteAllText(FilePath(), "pin=" + Pin + "\r\nport=" + Util.I(Port) + "\r\nkeepawake=" + (KeepAwake ? "1" : "0") + "\r\n", Encoding.UTF8);
            }
            catch { }
        }
    }

    // ------------------------------------------------------------- Máy chủ web
    class Session { public string Token; public string Ip; public DateTime LastSeen; }
    class FailInfo { public int Count; public DateTime BlockedUntil; public DateTime LastFail; }

    class Server
    {
        readonly Config cfg;
        TcpListener listener;
        volatile bool running;
        public int Port;
        public event Action<string> Log;
        public Control Ui;                       // cửa sổ chính, dùng để đọc/ghi clipboard

        readonly object sync = new object();
        readonly Dictionary<string, Session> sessions = new Dictionary<string, Session>();
        readonly Dictionary<string, FailInfo> fails = new Dictionary<string, FailInfo>();

        readonly object inputLock = new object();
        readonly HashSet<string> held = new HashSet<string>();   // phím/nút chuột đang được giữ
        DateTime lastInput = DateTime.UtcNow;
        Point lastMove;
        DateTime lastMoveAt = DateTime.MinValue;
        readonly byte[] page;

        public Server(Config c)
        {
            cfg = c;
            page = Encoding.UTF8.GetBytes(WebPage.Html);
        }

        void L(string s)
        {
            Action<string> h = Log;
            if (h != null) { try { h(s); } catch { } }
        }

        public bool Start(out string error)
        {
            error = null;
            for (int p = cfg.Port; p < cfg.Port + 20 && p < 65536; p++)
            {
                try
                {
                    TcpListener l = new TcpListener(IPAddress.Any, p);
                    l.Start();
                    listener = l;
                    Port = p;
                    break;
                }
                catch (SocketException) { }
            }
            if (listener == null)
            {
                error = "Không mở được cổng mạng " + cfg.Port + " (có thể đang bị chương trình khác dùng).";
                return false;
            }
            running = true;
            Thread t = new Thread(AcceptLoop); t.IsBackground = true; t.Name = "nhan-ket-noi"; t.Start();
            Thread w = new Thread(Watchdog); w.IsBackground = true; w.Name = "canh-gac"; w.Start();
            return true;
        }

        public void Stop()
        {
            running = false;
            try { if (listener != null) listener.Stop(); } catch { }
            lock (inputLock) ReleaseAll();
        }

        public void ClearSessions() { lock (sync) sessions.Clear(); }

        public List<string> ActiveIps(int seconds)
        {
            List<string> r = new List<string>();
            DateTime lim = DateTime.UtcNow.AddSeconds(-seconds);
            lock (sync)
                foreach (Session s in sessions.Values)
                    if (s.LastSeen > lim && !r.Contains(s.Ip)) r.Add(s.Ip);
            return r;
        }

        void AcceptLoop()
        {
            while (running)
            {
                TcpClient c;
                try { c = listener.AcceptTcpClient(); }
                catch { if (!running) return; Thread.Sleep(100); continue; }
                Thread t = new Thread(Serve);
                t.IsBackground = true;
                t.Start(c);
            }
        }

        void Serve(object o)
        {
            TcpClient client = (TcpClient)o;
            string ip = "?";
            try
            {
                IPEndPoint ep = client.Client.RemoteEndPoint as IPEndPoint;
                if (ep != null) ip = ep.Address.ToString();
                client.NoDelay = true;
                client.ReceiveTimeout = 65000;
                client.SendTimeout = 20000;
                NetworkStream ns = client.GetStream();
                BufferedStream input = new BufferedStream(ns, 16384);
                while (running)
                {
                    Request req = Request.Read(input);
                    if (req == null) break;
                    req.Ip = ip;
                    Response res;
                    try { res = Handle(req); }
                    catch (Exception ex) { res = Response.Text(500, "Lỗi: " + ex.Message); }
                    bool keep = !string.Equals(req.Header("Connection"), "close", StringComparison.OrdinalIgnoreCase);
                    res.WriteTo(ns, keep);
                    if (!keep) break;
                }
            }
            catch (IOException) { }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
            catch (Exception ex) { L("Lỗi kết nối " + ip + ": " + ex.Message); }
            finally { try { client.Close(); } catch { } }
        }

        Response Handle(Request q)
        {
            string p = q.Path;
            if (p == "/" || p == "/index.html")
            {
                Response r = new Response();
                r.ContentType = "text/html; charset=utf-8";
                r.Body = page;
                return r;
            }
            if (p == "/api/login") return q.Method == "POST" ? Login(q) : Response.Text(405, "");
            if (!p.StartsWith("/api/")) return Response.Text(404, "Không có trang này");

            Session s = Auth(q);
            if (s == null) return Response.Text(401, "Cần nhập mã PIN");
            switch (p)
            {
                case "/api/info": return Info();
                case "/api/frame": return Frame(q);
                case "/api/input": return q.Method == "POST" ? Input(q) : Response.Text(405, "");
                case "/api/clip": return q.Method == "POST" ? ClipSet(q) : ClipGet();
                case "/api/logout":
                    lock (sync) sessions.Remove(s.Token);
                    lock (inputLock) ReleaseAll();
                    L(q.Ip + " đã ngắt kết nối");
                    return Response.Empty(204);
            }
            return Response.Text(404, "Không có");
        }

        Session Auth(Request q)
        {
            string t = q.Header("X-Token");
            if (string.IsNullOrEmpty(t)) return null;
            lock (sync)
            {
                Session s;
                if (!sessions.TryGetValue(t, out s)) return null;
                s.LastSeen = DateTime.UtcNow;
                s.Ip = q.Ip;
                return s;
            }
        }

        Response Login(Request q)
        {
            string pin = Encoding.UTF8.GetString(q.Body).Trim();
            DateTime now = DateTime.UtcNow;
            lock (sync)
            {
                FailInfo f;
                fails.TryGetValue(q.Ip, out f);
                if (f != null && (now - f.LastFail).TotalHours > 1 && f.BlockedUntil < now) { fails.Remove(q.Ip); f = null; }
                if (f != null && f.BlockedUntil > now)
                {
                    int wait = (int)Math.Ceiling((f.BlockedUntil - now).TotalSeconds);
                    return Response.Json(429, "{\"ok\":false,\"wait\":" + Util.I(wait) + "}");
                }
                if (pin.Length > 0 && Util.SameText(pin, cfg.Pin))
                {
                    fails.Remove(q.Ip);
                    string token = Rand.Hex(16);
                    Session s = new Session();
                    s.Token = token; s.Ip = q.Ip; s.LastSeen = now;
                    sessions[token] = s;
                    PruneSessions();
                    L(q.Ip + " đã kết nối bằng mã PIN");
                    return Response.Json(200, "{\"ok\":true,\"token\":\"" + token + "\"}");
                }
                if (f == null) { f = new FailInfo(); fails[q.Ip] = f; }
                f.Count++;
                f.LastFail = now;
                if (f.Count >= 5) f.BlockedUntil = now.AddSeconds(Math.Min(3600, 30 << Math.Min(7, f.Count - 5)));
                L(q.Ip + " nhập sai mã PIN (lần " + f.Count + ")");
                return Response.Json(403, "{\"ok\":false}");
            }
        }

        void PruneSessions()
        {
            // gọi trong lock(sync)
            DateTime lim = DateTime.UtcNow.AddDays(-7);
            List<string> old = new List<string>();
            foreach (KeyValuePair<string, Session> kv in sessions) if (kv.Value.LastSeen < lim) old.Add(kv.Key);
            foreach (string k in old) sessions.Remove(k);
            while (sessions.Count > 30)
            {
                string oldest = null; DateTime t = DateTime.MaxValue;
                foreach (KeyValuePair<string, Session> kv in sessions) if (kv.Value.LastSeen < t) { t = kv.Value.LastSeen; oldest = kv.Key; }
                sessions.Remove(oldest);
            }
        }

        Response Info()
        {
            int primary;
            Rectangle[] scr = Plat.Screens(out primary);
            StringBuilder sb = new StringBuilder();
            sb.Append("{\"name\":").Append(Util.JsonStr(Environment.MachineName));
            sb.Append(",\"version\":\"").Append(Program.Version).Append("\",\"screens\":[");
            for (int i = 0; i < scr.Length; i++)
            {
                if (i > 0) sb.Append(',');
                Rectangle b = scr[i];
                sb.Append("{\"x\":").Append(Util.I(b.X)).Append(",\"y\":").Append(Util.I(b.Y));
                sb.Append(",\"w\":").Append(Util.I(b.Width)).Append(",\"h\":").Append(Util.I(b.Height));
                sb.Append(",\"primary\":").Append(i == primary ? "true" : "false").Append('}');
            }
            sb.Append("]}");
            return Response.Json(200, sb.ToString());
        }

        static Rectangle Region(string sp)
        {
            int primary;
            Rectangle[] scr = Plat.Screens(out primary);
            int s = Util.ParseInt(sp, primary);
            if (s == -1) return Plat.VirtualScreen();
            if (s < 0 || s >= scr.Length) s = primary;
            return scr[s];
        }

        Response Frame(Request q)
        {
            Rectangle reg = Region(q.Q("s"));
            int w = Util.Clamp(Util.ParseInt(q.Q("w"), 1280), 160, Math.Max(160, reg.Width));
            int quality = Util.Clamp(Util.ParseInt(q.Q("q"), 55), 10, 95);
            string have = q.Q("h") ?? "";
            Response r;
            try
            {
                string hash;
                byte[] jpg = Capture.Grab(reg, w, quality, have, out hash);
                if (jpg == null) r = Response.Empty(204);
                else { r = new Response(); r.ContentType = "image/jpeg"; r.Body = jpg; }
                r.AddHeader("X-Hash", hash);
            }
            catch (Exception)
            {
                r = Response.Text(503, "Không chụp được màn hình (máy đang khóa hoặc có hộp thoại UAC)");
            }
            Point c = Plat.CursorPos();
            r.AddHeader("X-Cur", Util.F((c.X - reg.X + 0.5) / reg.Width) + "," + Util.F((c.Y - reg.Y + 0.5) / reg.Height));
            r.AddHeader("X-Size", Util.I(reg.Width) + "," + Util.I(reg.Height));
            return r;
        }

        // Mỗi dòng trong nội dung là 1 lệnh:
        //  m nx ny   di chuột tới vị trí (0..1 theo màn hình đang xem)
        //  r dx dy   di chuột tương đối (điểm ảnh)
        //  d|u|c L/R/M   nhấn / nhả / nhấp chuột      w|h n   con lăn dọc / ngang
        //  k vk [cash]   bấm phím (c=Ctrl a=Alt s=Shift w=Win)     kd|ku vk  giữ / nhả phím
        //  t chữ     gõ chữ Unicode (đã mã hóa URL)    b n   Backspace n lần
        //  x  nhả hết    p  giữ kết nối    a lock|restart|shutdown
        Response Input(Request q)
        {
            Rectangle reg = Region(q.Q("s"));
            string body = Encoding.UTF8.GetString(q.Body);
            lock (inputLock)
            {
                lastInput = DateTime.UtcNow;
                foreach (string raw in body.Split('\n'))
                {
                    string line = raw.TrimEnd('\r');
                    if (line.Length == 0) continue;
                    try { Exec(line, reg); }
                    catch (Exception ex) { Debug.WriteLine(ex.Message); }
                }
            }
            return Response.Empty(204);
        }

        void Exec(string line, Rectangle reg)
        {
            string[] a = line.Split(' ');
            switch (a[0])
            {
                case "m":
                    {
                        double nx = Util.D(a[1]), ny = Util.D(a[2]);
                        int x = reg.X + Util.Clamp((int)Math.Floor(nx * reg.Width), 0, reg.Width - 1);
                        int y = reg.Y + Util.Clamp((int)Math.Floor(ny * reg.Height), 0, reg.Height - 1);
                        MoveTo(x, y);
                        break;
                    }
                case "r":
                    {
                        int dx = Util.ParseInt(a[1], 0), dy = Util.ParseInt(a[2], 0);
                        Point c = (DateTime.UtcNow - lastMoveAt).TotalMilliseconds < 80 ? lastMove : Plat.CursorPos();
                        MoveTo(c.X + dx, c.Y + dy);
                        break;
                    }
                case "d": Plat.MouseButton(a[1], true); held.Add("B" + a[1]); break;
                case "u": Plat.MouseButton(a[1], false); held.Remove("B" + a[1]); break;
                case "c":
                    {
                        int n = a.Length > 2 ? Util.Clamp(Util.ParseInt(a[2], 1), 1, 3) : 1;
                        for (int i = 0; i < n; i++) { Plat.MouseButton(a[1], true); Plat.MouseButton(a[1], false); }
                        held.Remove("B" + a[1]);
                        break;
                    }
                case "w": Plat.Wheel(Util.ParseInt(a[1], 0), false); break;
                case "h": Plat.Wheel(Util.ParseInt(a[1], 0), true); break;
                case "k": Plat.KeyCombo((ushort)Util.ParseInt(a[1], 0), a.Length > 2 ? a[2] : "", held); break;
                case "kd":
                    {
                        ushort vk = (ushort)Util.ParseInt(a[1], 0);
                        if (vk != 0 && held.Add("K" + vk)) Plat.Key(vk, true);
                        break;
                    }
                case "ku":
                    {
                        ushort vk = (ushort)Util.ParseInt(a[1], 0);
                        Plat.Key(vk, false);
                        held.Remove("K" + vk);
                        break;
                    }
                case "t":
                    if (line.Length > 2) Plat.TypeText(Uri.UnescapeDataString(line.Substring(2)));
                    break;
                case "b":
                    {
                        int n = Util.Clamp(Util.ParseInt(a[1], 0), 0, 500);
                        for (int i = 0; i < n; i++) Plat.KeyCombo(8, "", held);
                        break;
                    }
                case "x": ReleaseAll(); break;
                case "p": break;
                case "a": DoAction(a.Length > 1 ? a[1] : ""); break;
            }
        }

        void MoveTo(int x, int y)
        {
            Plat.MoveTo(x, y);
            lastMove = new Point(x, y);
            lastMoveAt = DateTime.UtcNow;
        }

        void ReleaseAll()
        {
            // gọi trong lock(inputLock)
            foreach (string h in held)
            {
                try
                {
                    if (h[0] == 'K') Plat.Key((ushort)Util.ParseInt(h.Substring(1), 0), false);
                    else Plat.MouseButton(h.Substring(1), false);
                }
                catch { }
            }
            held.Clear();
        }

        void Watchdog()
        {
            while (running)
            {
                Thread.Sleep(2000);
                lock (inputLock)
                {
                    if (held.Count > 0 && (DateTime.UtcNow - lastInput).TotalSeconds > 20)
                    {
                        ReleaseAll();
                        L("Đã tự nhả phím/chuột đang giữ (mất tín hiệu từ điện thoại)");
                    }
                }
            }
        }

        void DoAction(string a)
        {
            switch (a)
            {
                case "lock": L("Điện thoại yêu cầu KHÓA MÁY"); Plat.LockScreen(); break;
                case "restart": L("Điện thoại yêu cầu KHỞI ĐỘNG LẠI"); Plat.Run("shutdown.exe", "/r /t 0"); break;
                case "shutdown": L("Điện thoại yêu cầu TẮT MÁY"); Plat.Run("shutdown.exe", "/s /t 0"); break;
            }
        }

        Response ClipGet()
        {
            return Response.Text(200, Plat.GetClipboard(Ui));
        }

        Response ClipSet(Request q)
        {
            string text = Encoding.UTF8.GetString(q.Body);
            return Plat.SetClipboard(Ui, text) ? Response.Empty(204) : Response.Text(500, "Không ghi được clipboard");
        }
    }

    // ------------------------------------------------------- Đọc/ghi HTTP thô
    class Request
    {
        public string Method = "", Path = "/", Query = "", Ip = "";
        public readonly Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public byte[] Body = new byte[0];
        Dictionary<string, string> query;

        public string Header(string k)
        {
            string v;
            return Headers.TryGetValue(k, out v) ? v : null;
        }

        public string Q(string k)
        {
            if (query == null)
            {
                query = new Dictionary<string, string>();
                foreach (string part in Query.Split('&'))
                {
                    if (part.Length == 0) continue;
                    int i = part.IndexOf('=');
                    string key = i < 0 ? part : part.Substring(0, i);
                    string val = i < 0 ? "" : part.Substring(i + 1);
                    try { query[Uri.UnescapeDataString(key)] = Uri.UnescapeDataString(val.Replace('+', ' ')); }
                    catch { }
                }
            }
            string v;
            return query.TryGetValue(k, out v) ? v : null;
        }

        public static Request Read(Stream s)
        {
            string line = ReadLine(s);
            while (line != null && line.Length == 0) line = ReadLine(s);
            if (line == null) return null;
            string[] parts = line.Split(' ');
            if (parts.Length < 2) return null;
            Request r = new Request();
            r.Method = parts[0].ToUpperInvariant();
            string target = parts[1];
            int qi = target.IndexOf('?');
            r.Path = qi >= 0 ? target.Substring(0, qi) : target;
            r.Query = qi >= 0 ? target.Substring(qi + 1) : "";
            int total = 0;
            while (true)
            {
                string h = ReadLine(s);
                if (h == null) return null;
                if (h.Length == 0) break;
                total += h.Length;
                if (total > 32768) return null;
                int c = h.IndexOf(':');
                if (c > 0) r.Headers[h.Substring(0, c).Trim()] = h.Substring(c + 1).Trim();
            }
            int len = Util.ParseInt(r.Header("Content-Length"), 0);
            if (len > 0)
            {
                if (len > 4 * 1024 * 1024) return null;
                r.Body = new byte[len];
                int off = 0;
                while (off < len)
                {
                    int n = s.Read(r.Body, off, len - off);
                    if (n <= 0) return null;
                    off += n;
                }
            }
            return r;
        }

        static string ReadLine(Stream s)
        {
            StringBuilder sb = new StringBuilder();
            while (true)
            {
                int b = s.ReadByte();
                if (b < 0) return sb.Length > 0 ? sb.ToString() : null;
                if (b == '\n')
                {
                    if (sb.Length > 0 && sb[sb.Length - 1] == '\r') sb.Length--;
                    return sb.ToString();
                }
                sb.Append((char)b);
                if (sb.Length > 8192) return null;
            }
        }
    }

    class Response
    {
        public int Status = 200;
        public string ContentType = "text/plain; charset=utf-8";
        public byte[] Body = new byte[0];
        readonly List<KeyValuePair<string, string>> headers = new List<KeyValuePair<string, string>>();

        public void AddHeader(string k, string v) { headers.Add(new KeyValuePair<string, string>(k, v)); }

        public static Response Text(int status, string text)
        {
            Response r = new Response();
            r.Status = status;
            r.Body = Encoding.UTF8.GetBytes(text ?? "");
            return r;
        }

        public static Response Json(int status, string json)
        {
            Response r = Text(status, json);
            r.ContentType = "application/json; charset=utf-8";
            return r;
        }

        public static Response Empty(int status)
        {
            Response r = new Response();
            r.Status = status;
            return r;
        }

        public void WriteTo(Stream s, bool keep)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(Util.I(Status)).Append(' ').Append(Reason(Status)).Append("\r\n");
            int bodyLen = Status == 204 ? 0 : Body.Length;
            if (Status != 204)
            {
                sb.Append("Content-Type: ").Append(ContentType).Append("\r\n");
                sb.Append("Content-Length: ").Append(Util.I(bodyLen)).Append("\r\n");
            }
            sb.Append("Cache-Control: no-store\r\n");
            sb.Append("X-Content-Type-Options: nosniff\r\n");
            sb.Append("X-Frame-Options: DENY\r\n");
            sb.Append("Connection: ").Append(keep ? "keep-alive" : "close").Append("\r\n");
            foreach (KeyValuePair<string, string> h in headers) sb.Append(h.Key).Append(": ").Append(h.Value).Append("\r\n");
            sb.Append("\r\n");
            byte[] head = Encoding.ASCII.GetBytes(sb.ToString());
            byte[] all = new byte[head.Length + bodyLen];
            Buffer.BlockCopy(head, 0, all, 0, head.Length);
            if (bodyLen > 0) Buffer.BlockCopy(Body, 0, all, head.Length, bodyLen);
            s.Write(all, 0, all.Length);
            s.Flush();
        }

        static string Reason(int s)
        {
            switch (s)
            {
                case 200: return "OK";
                case 204: return "No Content";
                case 401: return "Unauthorized";
                case 403: return "Forbidden";
                case 404: return "Not Found";
                case 405: return "Method Not Allowed";
                case 429: return "Too Many Requests";
                case 500: return "Internal Server Error";
                case 503: return "Service Unavailable";
            }
            return "OK";
        }
    }

    // --------------------------------------------------------- Chụp màn hình
    static class Capture
    {
        static ImageCodecInfo jpeg;
        [ThreadStatic] static Bitmap full;
        [ThreadStatic] static Bitmap small;
        [ThreadStatic] static int[] buf;

        // Trả về null nếu màn hình không đổi so với lần trước (cùng mã hash).
        public static byte[] Grab(Rectangle reg, int outW, int quality, string have, out string hash)
        {
            if (full == null || full.Width != reg.Width || full.Height != reg.Height)
            {
                if (full != null) full.Dispose();
                full = new Bitmap(reg.Width, reg.Height, PixelFormat.Format32bppRgb);
            }
            using (Graphics g = Graphics.FromImage(full)) Plat.CopyScreen(g, reg);
            ulong h = Hash(full);
            h = Mix(h, (ulong)outW);
            h = Mix(h, (ulong)quality);
            h = Mix(h, (ulong)(uint)reg.X);
            h = Mix(h, (ulong)(uint)reg.Y);
            hash = h.ToString("x16", CultureInfo.InvariantCulture);
            if (hash == have) return null;
            if (outW >= reg.Width) return Encode(full, quality);

            int outH = Math.Max(1, (int)Math.Round(reg.Height * (double)outW / reg.Width));
            if (small == null || small.Width != outW || small.Height != outH)
            {
                if (small != null) small.Dispose();
                small = new Bitmap(outW, outH, PixelFormat.Format24bppRgb);
            }
            using (Graphics g = Graphics.FromImage(small))
            using (ImageAttributes ia = new ImageAttributes())
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                ia.SetWrapMode(WrapMode.TileFlipXY);
                g.DrawImage(full, new Rectangle(0, 0, outW, outH), 0, 0, full.Width, full.Height, GraphicsUnit.Pixel, ia);
            }
            return Encode(small, quality);
        }

        static ulong Mix(ulong h, ulong v)
        {
            h ^= v;
            h *= 1099511628211UL;
            return h;
        }

        static ulong Hash(Bitmap b)
        {
            BitmapData d = b.LockBits(new Rectangle(0, 0, b.Width, b.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                int n = d.Stride / 4 * b.Height;
                if (buf == null || buf.Length < n) buf = new int[n];
                Marshal.Copy(d.Scan0, buf, 0, n);
                ulong h = 14695981039346656037UL;
                for (int i = 0; i < n; i++)
                {
                    h ^= (uint)(buf[i] & 0xFFFFFF);
                    h *= 1099511628211UL;
                }
                return h;
            }
            finally { b.UnlockBits(d); }
        }

        static byte[] Encode(Bitmap b, int quality)
        {
            if (jpeg == null)
                foreach (ImageCodecInfo c in ImageCodecInfo.GetImageEncoders())
                    if (c.MimeType == "image/jpeg") jpeg = c;
            using (EncoderParameters ep = new EncoderParameters(1))
            using (MemoryStream ms = new MemoryStream())
            {
                ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
                b.Save(ms, jpeg, ep);
                return ms.ToArray();
            }
        }
    }

    // ------------------------------------------------- Lớp làm việc với Windows
    static class Plat
    {
        public static Rectangle[] Screens(out int primary)
        {
            Screen[] all = Screen.AllScreens;
            Rectangle[] r = new Rectangle[all.Length];
            primary = 0;
            for (int i = 0; i < all.Length; i++)
            {
                r[i] = all[i].Bounds;
                if (all[i].Primary) primary = i;
            }
            return r;
        }

        public static Rectangle VirtualScreen() { return SystemInformation.VirtualScreen; }

        public static void CopyScreen(Graphics g, Rectangle reg)
        {
            g.CopyFromScreen(reg.X, reg.Y, 0, 0, reg.Size, CopyPixelOperation.SourceCopy);
        }

        public static Point CursorPos()
        {
            try
            {
                Native.POINT p;
                return Native.GetCursorPos(out p) ? new Point(p.X, p.Y) : Point.Empty;
            }
            catch { return Point.Empty; }
        }

        const uint INPUT_MOUSE = 0, INPUT_KEYBOARD = 1;
        const uint MOUSEEVENTF_MOVE = 0x0001, MOUSEEVENTF_LEFTDOWN = 0x0002, MOUSEEVENTF_LEFTUP = 0x0004;
        const uint MOUSEEVENTF_RIGHTDOWN = 0x0008, MOUSEEVENTF_RIGHTUP = 0x0010;
        const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020, MOUSEEVENTF_MIDDLEUP = 0x0040;
        const uint MOUSEEVENTF_WHEEL = 0x0800, MOUSEEVENTF_HWHEEL = 0x1000;
        const uint MOUSEEVENTF_VIRTUALDESK = 0x4000, MOUSEEVENTF_ABSOLUTE = 0x8000;
        const uint KEYEVENTF_EXTENDEDKEY = 0x0001, KEYEVENTF_KEYUP = 0x0002, KEYEVENTF_UNICODE = 0x0004;

        static Native.INPUT MouseIn(uint flags, int dx, int dy, int data)
        {
            Native.INPUT i = new Native.INPUT();
            i.type = INPUT_MOUSE;
            i.u.mi.dx = dx;
            i.u.mi.dy = dy;
            i.u.mi.mouseData = unchecked((uint)data);
            i.u.mi.dwFlags = flags;
            return i;
        }

        static Native.INPUT KeyIn(ushort vk, bool up)
        {
            Native.INPUT i = new Native.INPUT();
            i.type = INPUT_KEYBOARD;
            i.u.ki.wVk = vk;
            i.u.ki.wScan = (ushort)Native.MapVirtualKey(vk, 0);
            uint f = up ? KEYEVENTF_KEYUP : 0;
            if (IsExtended(vk)) f |= KEYEVENTF_EXTENDEDKEY;
            i.u.ki.dwFlags = f;
            return i;
        }

        static Native.INPUT UniIn(char c, bool up)
        {
            Native.INPUT i = new Native.INPUT();
            i.type = INPUT_KEYBOARD;
            i.u.ki.wVk = 0;
            i.u.ki.wScan = c;
            i.u.ki.dwFlags = KEYEVENTF_UNICODE | (up ? KEYEVENTF_KEYUP : 0);
            return i;
        }

        static void Send(Native.INPUT[] arr)
        {
            if (arr.Length == 0) return;
            Native.SendInput((uint)arr.Length, arr, Marshal.SizeOf(typeof(Native.INPUT)));
        }

        static bool IsExtended(ushort vk)
        {
            switch (vk)
            {
                case 0x21: case 0x22: case 0x23: case 0x24:             // PgUp PgDn End Home
                case 0x25: case 0x26: case 0x27: case 0x28:             // mũi tên
                case 0x2C: case 0x2D: case 0x2E:                        // PrtSc Insert Delete
                case 0x5B: case 0x5C: case 0x5D:                        // Win, Menu
                case 0x6F: case 0x90: case 0xA3: case 0xA5:             // NumPad /, NumLock, Ctrl/Alt phải
                    return true;
            }
            return vk >= 0xA6 && vk <= 0xB7;                            // phím trình duyệt, âm lượng, media
        }

        public static void MoveTo(int x, int y)
        {
            int vx = Native.GetSystemMetrics(76), vy = Native.GetSystemMetrics(77);
            int vw = Native.GetSystemMetrics(78), vh = Native.GetSystemMetrics(79);
            if (vw < 2 || vh < 2) { Native.SetCursorPos(x, y); return; }
            x = Math.Max(vx, Math.Min(vx + vw - 1, x));
            y = Math.Max(vy, Math.Min(vy + vh - 1, y));
            int nx = (int)(((long)(x - vx) * 65536) / vw) + 1;
            int ny = (int)(((long)(y - vy) * 65536) / vh) + 1;
            Send(new Native.INPUT[] { MouseIn(MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, nx, ny, 0) });
        }

        public static void MouseButton(string b, bool down)
        {
            bool swap = Native.GetSystemMetrics(23) != 0;          // người dùng đảo nút chuột (tay trái)
            uint f;
            if (b == "M") f = down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP;
            else if ((b == "R") != swap) f = down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP;
            else f = down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP;
            Send(new Native.INPUT[] { MouseIn(f, 0, 0, 0) });
        }

        public static void Wheel(int delta, bool horizontal)
        {
            if (delta == 0) return;
            delta = Math.Max(-2400, Math.Min(2400, delta));
            Send(new Native.INPUT[] { MouseIn(horizontal ? MOUSEEVENTF_HWHEEL : MOUSEEVENTF_WHEEL, 0, 0, delta) });
        }

        public static void Key(ushort vk, bool down)
        {
            if (vk == 0) return;
            Send(new Native.INPUT[] { KeyIn(vk, !down) });
        }

        public static void KeyCombo(ushort vk, string mods, HashSet<string> held)
        {
            if (vk == 0) return;
            List<ushort> m = new List<ushort>();
            if (mods.IndexOf('c') >= 0) m.Add(0x11);
            if (mods.IndexOf('a') >= 0) m.Add(0x12);
            if (mods.IndexOf('s') >= 0) m.Add(0x10);
            if (mods.IndexOf('w') >= 0) m.Add(0x5B);
            List<Native.INPUT> list = new List<Native.INPUT>();
            List<ushort> pressed = new List<ushort>();
            foreach (ushort k in m)
                if (!held.Contains("K" + k)) { list.Add(KeyIn(k, false)); pressed.Add(k); }
            list.Add(KeyIn(vk, false));
            list.Add(KeyIn(vk, true));
            for (int i = pressed.Count - 1; i >= 0; i--) list.Add(KeyIn(pressed[i], true));
            Send(list.ToArray());
        }

        public static void TypeText(string s)
        {
            List<Native.INPUT> list = new List<Native.INPUT>();
            foreach (char c in s)
            {
                if (c == '\r') continue;
                if (c == '\n') { list.Add(KeyIn(0x0D, false)); list.Add(KeyIn(0x0D, true)); }
                else if (c == '\t') { list.Add(KeyIn(0x09, false)); list.Add(KeyIn(0x09, true)); }
                else { list.Add(UniIn(c, false)); list.Add(UniIn(c, true)); }
                if (list.Count >= 64) { Send(list.ToArray()); list.Clear(); Thread.Sleep(2); }
            }
            Send(list.ToArray());
        }

        public static void LockScreen() { Native.LockWorkStation(); }

        public static void Run(string exe, string args)
        {
            ProcessStartInfo psi = new ProcessStartInfo(exe, args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            Process.Start(psi);
        }

        public static string GetClipboard(Control ui)
        {
            string text = null;
            MethodInvoker f = delegate
            {
                for (int i = 0; i < 5 && text == null; i++)
                {
                    try { text = Clipboard.ContainsText() ? Clipboard.GetText() : ""; }
                    catch { Thread.Sleep(60); }
                }
            };
            OnStaThread(ui, f);
            return text ?? "";
        }

        public static bool SetClipboard(Control ui, string text)
        {
            bool ok = false;
            MethodInvoker f = delegate
            {
                try
                {
                    if (string.IsNullOrEmpty(text)) Clipboard.Clear();
                    else Clipboard.SetDataObject(text, true, 6, 80);
                    ok = true;
                }
                catch { ok = false; }
            };
            OnStaThread(ui, f);
            return ok;
        }

        static void OnStaThread(Control ui, MethodInvoker f)
        {
            if (ui != null && ui.IsHandleCreated && !ui.IsDisposed) { ui.Invoke(f); return; }
            Thread t = new Thread(delegate() { f(); });
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join(3000);
        }
    }

    // ------------------------------------------------------ Gọi hàm Windows API
    static class Native
    {
        [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        public struct MOUSEINPUT { public int dx; public int dy; public uint mouseData; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }

        [StructLayout(LayoutKind.Sequential)]
        public struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }

        [StructLayout(LayoutKind.Explicit)]
        public struct INPUTUNION { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }

        [StructLayout(LayoutKind.Sequential)]
        public struct INPUT { public uint type; public INPUTUNION u; }

        [DllImport("user32.dll", SetLastError = true)] public static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
        [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll")] public static extern uint MapVirtualKey(uint code, uint mapType);
        [DllImport("user32.dll")] public static extern bool LockWorkStation();
        [DllImport("kernel32.dll")] public static extern uint SetThreadExecutionState(uint flags);
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr value);
        [DllImport("shcore.dll")] static extern int SetProcessDpiAwareness(int value);

        public const uint ES_CONTINUOUS = 0x80000000, ES_SYSTEM_REQUIRED = 0x00000001, ES_DISPLAY_REQUIRED = 0x00000002;

        // Để chụp đúng toàn màn hình và bấm chuột đúng chỗ khi Windows phóng to chữ 125%, 150%...
        public static void MakeDpiAware()
        {
            try { if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return; } catch { }
            try { if (SetProcessDpiAwareness(2) == 0) return; } catch { }
            try { SetProcessDPIAware(); } catch { }
        }
    }

    // --------------------------------------------------------- Địa chỉ mạng
    static class NetInfo
    {
        public static List<KeyValuePair<string, string>> Addresses()
        {
            List<KeyValuePair<string, string>> main = new List<KeyValuePair<string, string>>();
            List<KeyValuePair<string, string>> other = new List<KeyValuePair<string, string>>();
            List<KeyValuePair<string, string>> ts = new List<KeyValuePair<string, string>>();
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    IPInterfaceProperties props = ni.GetIPProperties();
                    bool gw = false;
                    foreach (GatewayIPAddressInformation g in props.GatewayAddresses)
                        if (g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)) gw = true;
                    string desc = (ni.Description + " " + ni.Name).ToLowerInvariant();
                    bool virt = desc.Contains("virtual") || desc.Contains("vmware") || desc.Contains("hyper-v") || desc.Contains("vbox") || desc.Contains("loopback");
                    foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        byte[] b = ua.Address.GetAddressBytes();
                        if (b[0] == 127 || (b[0] == 169 && b[1] == 254)) continue;
                        string ip = ua.Address.ToString();
                        if ((b[0] == 100 && b[1] >= 64 && b[1] <= 127) || desc.Contains("tailscale")) ts.Add(new KeyValuePair<string, string>(ip, "(Tailscale)"));
                        else if (gw && !virt) main.Add(new KeyValuePair<string, string>(ip, ""));
                        else if (!virt) other.Add(new KeyValuePair<string, string>(ip, ""));
                    }
                }
            }
            catch { }
            main.AddRange(other);
            main.AddRange(ts);
            if (main.Count > 5) main.RemoveRange(5, main.Count - 5);
            return main;
        }
    }

    // ------------------------------------------------------- Cửa sổ chương trình
    class MainForm : Form
    {
        readonly Config cfg;
        readonly Server srv;
        readonly bool startMin;
        readonly Label lblUrls, lblStatus;
        readonly TextBox txtPin, txtLog;
        readonly CheckBox chkAwake, chkAuto;
        readonly System.Windows.Forms.Timer timer;
        string lastActive = null;
        int tick;
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        public MainForm(Config cfg, Server srv, bool startMin)
        {
            this.cfg = cfg;
            this.srv = srv;
            this.startMin = startMin;

            SuspendLayout();
            AutoScaleDimensions = new SizeF(96f, 96f);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "Điều khiển PC từ điện thoại";
            Font = new Font("Segoe UI", 10f);
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(600, 540);
            MinimumSize = new Size(480, 440);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            TableLayoutPanel t = new TableLayoutPanel();
            t.Dock = DockStyle.Fill;
            t.Padding = new Padding(14, 10, 14, 10);
            t.ColumnCount = 1;
            t.RowCount = 8;
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            for (int i = 0; i < 8; i++) t.RowStyles.Add(i == 6 ? new RowStyle(SizeType.Percent, 100f) : new RowStyle(SizeType.AutoSize));

            Label l1 = new Label();
            l1.AutoSize = true;
            l1.Text = "Trên điện thoại, mở trình duyệt Chrome/Safari và gõ địa chỉ:";
            l1.Margin = new Padding(0, 0, 0, 2);

            lblUrls = new Label();
            lblUrls.AutoSize = true;
            lblUrls.Font = new Font("Consolas", 15f, FontStyle.Bold);
            lblUrls.ForeColor = Color.FromArgb(0, 84, 200);
            lblUrls.Margin = new Padding(0, 0, 0, 8);
            lblUrls.Text = "(đang khởi động...)";

            FlowLayoutPanel pinRow = new FlowLayoutPanel();
            pinRow.AutoSize = true;
            pinRow.WrapContents = false;
            pinRow.Margin = new Padding(0, 0, 0, 6);
            Label lp = new Label();
            lp.AutoSize = true;
            lp.Text = "Mã PIN:";
            lp.Margin = new Padding(0, 9, 6, 0);
            txtPin = new TextBox();
            txtPin.Font = new Font("Consolas", 16f, FontStyle.Bold);
            txtPin.Width = 140;
            txtPin.MaxLength = 12;
            txtPin.TextAlign = HorizontalAlignment.Center;
            txtPin.Text = cfg.Pin;
            Button bSave = new Button();
            bSave.Text = "Lưu mã";
            bSave.AutoSize = true;
            bSave.Margin = new Padding(8, 4, 0, 0);
            bSave.Click += delegate { SavePin(txtPin.Text.Trim()); };
            Button bNew = new Button();
            bNew.Text = "Tạo mã mới";
            bNew.AutoSize = true;
            bNew.Margin = new Padding(6, 4, 0, 0);
            bNew.Click += delegate { string p = Rand.Pin(); txtPin.Text = p; SavePin(p); };
            pinRow.Controls.AddRange(new Control[] { lp, txtPin, bSave, bNew });

            FlowLayoutPanel opts = new FlowLayoutPanel();
            opts.AutoSize = true;
            opts.FlowDirection = FlowDirection.TopDown;
            opts.WrapContents = false;
            chkAwake = new CheckBox();
            chkAwake.AutoSize = true;
            chkAwake.Text = "Giữ máy không ngủ, không tắt màn hình khi chương trình đang chạy";
            chkAwake.Checked = cfg.KeepAwake;
            chkAwake.CheckedChanged += delegate { cfg.KeepAwake = chkAwake.Checked; cfg.Save(); ApplyAwake(); };
            chkAuto = new CheckBox();
            chkAuto.AutoSize = true;
            chkAuto.Text = "Tự chạy chương trình mỗi khi đăng nhập Windows";
            chkAuto.Checked = GetAutoStart();
            chkAuto.CheckedChanged += delegate { SetAutoStart(chkAuto.Checked); };
            Button bFw = new Button();
            bFw.Text = "Mở tường lửa cho chương trình (khi điện thoại không vào được)...";
            bFw.AutoSize = true;
            bFw.Margin = new Padding(0, 6, 0, 0);
            bFw.Click += delegate { OpenFirewall(); };
            opts.Controls.AddRange(new Control[] { chkAwake, chkAuto, bFw });

            lblStatus = new Label();
            lblStatus.AutoSize = true;
            lblStatus.Font = new Font("Segoe UI", 10.5f, FontStyle.Bold);
            lblStatus.Margin = new Padding(0, 10, 0, 4);
            lblStatus.Text = "Chưa có điện thoại nào kết nối";

            Label lLog = new Label();
            lLog.AutoSize = true;
            lLog.Text = "Nhật ký:";
            lLog.ForeColor = Color.DimGray;

            txtLog = new TextBox();
            txtLog.Multiline = true;
            txtLog.ReadOnly = true;
            txtLog.ScrollBars = ScrollBars.Vertical;
            txtLog.Dock = DockStyle.Fill;
            txtLog.BackColor = SystemColors.Window;
            txtLog.Font = new Font("Segoe UI", 9f);

            Label hint = new Label();
            hint.AutoSize = true;
            hint.ForeColor = Color.DimGray;
            hint.Margin = new Padding(0, 6, 0, 0);
            hint.Text = "• Điện thoại phải cùng mạng với máy tính (cùng Wi-Fi / mạng cơ quan).\r\n" +
                        "  Ở xa thì cài Tailscale trên cả máy tính và điện thoại, dùng địa chỉ (Tailscale).\r\n" +
                        "• Đóng cửa sổ này là tắt điều khiển từ xa.";

            t.Controls.Add(l1, 0, 0);
            t.Controls.Add(lblUrls, 0, 1);
            t.Controls.Add(pinRow, 0, 2);
            t.Controls.Add(opts, 0, 3);
            t.Controls.Add(lblStatus, 0, 4);
            t.Controls.Add(lLog, 0, 5);
            t.Controls.Add(txtLog, 0, 6);
            t.Controls.Add(hint, 0, 7);
            Controls.Add(t);
            ResumeLayout(false);
            PerformLayout();

            srv.Ui = this;
            srv.Log += AddLog;
            timer = new System.Windows.Forms.Timer();
            timer.Interval = 1000;
            timer.Tick += delegate { UpdateStatus(); };
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            string err;
            if (!srv.Start(out err))
            {
                MessageBox.Show(this, err, "Điều khiển PC", MessageBoxButtons.OK, MessageBoxIcon.Error);
                Close();
                return;
            }
            ShowUrls();
            AddLog("Đã bật (cổng " + srv.Port + "). Đang chờ điện thoại kết nối...");
            ApplyAwake();
            UpdateStatus();
            timer.Start();
            ActiveControl = txtLog;            // không bôi đen sẵn ô mã PIN
            txtPin.Select(0, 0);
            if (startMin) WindowState = FormWindowState.Minimized;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            timer.Stop();
            srv.Stop();
            try { Native.SetThreadExecutionState(Native.ES_CONTINUOUS); } catch { }
            base.OnFormClosing(e);
        }

        void ApplyAwake()
        {
            try
            {
                Native.SetThreadExecutionState(cfg.KeepAwake
                    ? (Native.ES_CONTINUOUS | Native.ES_SYSTEM_REQUIRED | Native.ES_DISPLAY_REQUIRED)
                    : Native.ES_CONTINUOUS);
            }
            catch { }
        }

        void SavePin(string p)
        {
            if (p.Length < 4 || p.Length > 12 || !Util.AllDigits(p))
            {
                MessageBox.Show(this, "Mã PIN phải gồm 4 đến 12 chữ số (nên dùng 6 số trở lên).", "Điều khiển PC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                txtPin.Text = cfg.Pin;
                return;
            }
            if (p == cfg.Pin) { AddLog("Mã PIN không đổi."); return; }
            cfg.Pin = p;
            cfg.Save();
            srv.ClearSessions();
            AddLog("Đã đổi mã PIN. Điện thoại đang kết nối phải nhập mã mới.");
        }

        void ShowUrls()
        {
            List<string> lines = new List<string>();
            foreach (KeyValuePair<string, string> ip in NetInfo.Addresses())
                lines.Add("http://" + ip.Key + ":" + srv.Port + (ip.Value.Length > 0 ? "  " + ip.Value : ""));
            if (lines.Count == 0) lines.Add("(máy tính chưa kết nối mạng)");
            string s = string.Join("\r\n", lines.ToArray());
            if (lblUrls.Text != s) lblUrls.Text = s;
        }

        void UpdateStatus()
        {
            List<string> ips = srv.ActiveIps(6);
            string now = string.Join(", ", ips.ToArray());
            if (now != lastActive)
            {
                lastActive = now;
                if (ips.Count > 0)
                {
                    lblStatus.Text = "● Đang được điều khiển từ: " + now;
                    lblStatus.ForeColor = Color.Firebrick;
                    Text = "● Đang được điều khiển - Điều khiển PC";
                }
                else
                {
                    lblStatus.Text = "Chưa có điện thoại nào đang kết nối";
                    lblStatus.ForeColor = SystemColors.ControlText;
                    Text = "Điều khiển PC từ điện thoại";
                }
            }
            if (++tick % 10 == 0) ShowUrls();
        }

        void AddLog(string s)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<string>(AddLog), s); } catch { }
                return;
            }
            if (txtLog.TextLength > 30000) txtLog.Text = txtLog.Text.Substring(txtLog.TextLength - 15000);
            txtLog.AppendText(DateTime.Now.ToString("HH:mm:ss") + "   " + s + "\r\n");
        }

        void OpenFirewall()
        {
            string exe = Application.ExecutablePath;
            string args = "/c netsh advfirewall firewall delete rule name=\"Dieu Khien PC\" >nul 2>&1 & " +
                          "netsh advfirewall firewall add rule name=\"Dieu Khien PC\" dir=in action=allow program=\"" + exe + "\" enable=yes profile=any";
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", args);
                psi.Verb = "runas";
                psi.UseShellExecute = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                Process p = Process.Start(psi);
                if (p != null && p.WaitForExit(15000))
                    AddLog(p.ExitCode == 0 ? "Đã mở tường lửa cho chương trình." : "Lệnh mở tường lửa báo lỗi (mã " + p.ExitCode + ").");
            }
            catch (Exception ex) { AddLog("Chưa mở được tường lửa: " + ex.Message); }
        }

        static bool GetAutoStart()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
                    return k != null && k.GetValue("DieuKhienPC") != null;
            }
            catch { return false; }
        }

        void SetAutoStart(bool on)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (on) k.SetValue("DieuKhienPC", "\"" + Application.ExecutablePath + "\" /min");
                    else k.DeleteValue("DieuKhienPC", false);
                }
                AddLog(on ? "Đã bật tự chạy khi đăng nhập Windows (chạy thu nhỏ dưới Taskbar)." : "Đã tắt tự chạy.");
            }
            catch (Exception ex) { AddLog("Không đổi được chế độ tự chạy: " + ex.Message); }
        }
    }

    // ------------------------------------------------------------- Tiện ích
    static class Rand
    {
        static readonly RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider();

        public static byte[] Bytes(int n)
        {
            byte[] b = new byte[n];
            lock (rng) rng.GetBytes(b);
            return b;
        }

        public static string Hex(int n)
        {
            StringBuilder sb = new StringBuilder();
            foreach (byte x in Bytes(n)) sb.Append(x.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        public static string Pin()
        {
            uint v = BitConverter.ToUInt32(Bytes(4), 0) % 1000000u;
            return v.ToString("000000", CultureInfo.InvariantCulture);
        }
    }

    static class Util
    {
        public static int ParseInt(string s, int def)
        {
            int v;
            return s != null && int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : def;
        }

        public static double D(string s)
        {
            double v;
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : 0;
        }

        public static int Clamp(int v, int a, int b) { return v < a ? a : (v > b ? b : v); }

        public static bool AllDigits(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            foreach (char c in s) if (c < '0' || c > '9') return false;
            return true;
        }

        public static bool SameText(string a, string b)
        {
            if (a == null || b == null) return false;
            int d = a.Length ^ b.Length;
            for (int i = 0; i < a.Length && i < b.Length; i++) d |= a[i] ^ b[i];
            return d == 0;
        }

        public static string I(int v) { return v.ToString(CultureInfo.InvariantCulture); }
        public static string F(double v) { return v.ToString("0.#####", CultureInfo.InvariantCulture); }

        public static string JsonStr(string s)
        {
            StringBuilder sb = new StringBuilder("\"");
            foreach (char c in s ?? "")
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.Append('"').ToString();
        }
    }

    // ---------------------------------------------- Trang web gửi cho điện thoại
    static class WebPage
    {
        public const string Html = @"<!doctype html>
<html lang=""vi"">
<head>
<meta charset=""utf-8"">
<meta name=""viewport"" content=""width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no,viewport-fit=cover,interactive-widget=resizes-content"">
<meta name=""mobile-web-app-capable"" content=""yes"">
<meta name=""apple-mobile-web-app-capable"" content=""yes"">
<meta name=""apple-mobile-web-app-title"" content=""Điều khiển PC"">
<meta name=""theme-color"" content=""#0b0d12"">
<title>Điều khiển PC</title>
<link rel=""icon"" href=""data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 64 64'%3E%3Crect x='4' y='8' width='44' height='30' rx='3' fill='none' stroke='%232f7cf6' stroke-width='5'/%3E%3Crect x='38' y='24' width='22' height='34' rx='4' fill='%23e9edf2'/%3E%3C/svg%3E"">
<style>
:root{--bg:#0e1116;--pn:#1a1f29;--ln:#2b3240;--tx:#e9edf2;--mu:#8f9aaa;--ac:#2f7cf6;--lk:#8b5cf6;--bad:#e5484d}
*{box-sizing:border-box;-webkit-tap-highlight-color:transparent}
html,body{margin:0;height:100%;background:var(--bg);color:var(--tx);font:15px/1.4 system-ui,-apple-system,""Segoe UI"",Roboto,Arial,sans-serif;overflow:hidden;overscroll-behavior:none;-webkit-user-select:none;user-select:none;-webkit-touch-callout:none}
body{position:fixed;inset:0}
[hidden]{display:none!important}
button{font:inherit;color:inherit;background:var(--pn);border:1px solid var(--ln);border-radius:9px;height:38px;min-width:40px;padding:0 10px;touch-action:manipulation;cursor:pointer;white-space:nowrap}
button:active{filter:brightness(1.35)}
button.on{background:var(--ac);border-color:var(--ac);color:#fff}
button.lk{background:var(--lk);border-color:var(--lk);color:#fff;text-decoration:underline}
button.bad{border-color:#7a2d31;color:#ffb4b6}
.mu{color:var(--mu)}
/* Đăng nhập */
#login{position:absolute;inset:0;display:flex;align-items:center;justify-content:center;padding:20px;overflow:auto}
.card{width:100%;max-width:340px;text-align:center}
.card h1{font-size:22px;margin:10px 0 4px}
.card input[type=password]{width:100%;height:54px;font-size:26px;text-align:center;letter-spacing:6px;border-radius:12px;border:1px solid var(--ln);background:var(--pn);color:var(--tx);margin:18px 0 12px;-webkit-user-select:text;user-select:text;outline:none}
.card input[type=password]:focus{border-color:var(--ac)}
.card .chk{display:flex;gap:8px;align-items:center;justify-content:center;color:var(--mu);margin-bottom:14px}
.card .primary{width:100%;height:50px;background:var(--ac);border-color:var(--ac);font-weight:600;font-size:17px;color:#fff}
.msg{min-height:22px;color:#ffb36b;margin-top:12px}
/* Ứng dụng */
#app{position:absolute;left:0;top:0;width:100%;height:100%;display:flex;flex-direction:column}
#top{display:flex;align-items:center;gap:6px;padding:5px 6px;padding-left:max(6px,env(safe-area-inset-left));padding-right:max(6px,env(safe-area-inset-right));background:#0b0d12;border-bottom:1px solid var(--ln);flex:none}
#top .sp{flex:1}
#top>button{height:34px}
.seg{display:flex}
.seg button{border-radius:0;height:34px}
.seg button:first-child{border-radius:9px 0 0 9px}
.seg button:last-child{border-radius:0 9px 9px 0;border-left:none}
.ico{width:20px;height:20px;display:block;fill:none;stroke:currentColor;stroke-width:2;stroke-linecap:round;stroke-linejoin:round}
#stat{display:flex;align-items:center;gap:5px;font-size:12px;color:var(--mu);white-space:nowrap;overflow:hidden}
#stat i{width:8px;height:8px;border-radius:50%;background:#666;display:inline-block;flex:none}
#stat.ok i{background:#22c55e}
#stat.bad i{background:var(--bad)}
#stage{position:relative;flex:1;overflow:hidden;background:#000;touch-action:none;min-height:60px}
#view{position:absolute;left:0;top:0;transform-origin:0 0;will-change:transform}
#scr{position:absolute;left:0;top:0;width:100%;height:100%;display:block;background:#15181e}
#cur{position:absolute;left:0;top:0;width:0;height:0;pointer-events:none}
#cur svg{position:absolute;left:-1px;top:-1px;width:16px;height:24px;transform-origin:1px 1px;overflow:visible}
#wheel{position:absolute;right:max(3px,env(safe-area-inset-right));top:50%;transform:translateY(-50%);height:min(260px,72%);width:30px;border-radius:15px;background:#ffffff1c;border:1px solid #ffffff30;display:flex;flex-direction:column;align-items:center;justify-content:space-between;padding:6px 0;color:#fffc;font-size:11px;touch-action:none}
#wheel .g{flex:1;width:4px;margin:6px 0;border-radius:2px;background:repeating-linear-gradient(#fff7 0 3px,transparent 3px 9px)}
#banner{position:absolute;left:10px;right:46px;top:10px;background:#000d;border:1px solid #f59e0b;color:#ffd28a;border-radius:10px;padding:8px 10px;font-size:13px;pointer-events:none}
.rip{position:absolute;width:38px;height:38px;margin:-19px 0 0 -19px;border-radius:50%;border:2px solid #fff;pointer-events:none;animation:rip .45s ease-out forwards}
.rip.r{border-color:#f59e0b}
@keyframes rip{from{transform:scale(.3);opacity:1}to{transform:scale(1.3);opacity:0}}
#pad,#keys{flex:none;background:#0b0d12;border-top:1px solid var(--ln);padding:6px;padding-left:max(6px,env(safe-area-inset-left));padding-right:max(6px,env(safe-area-inset-right))}
#pad{display:flex;gap:6px}
#pad button{flex:1;height:44px}
#keys .tabs{display:flex;gap:5px;margin-bottom:6px}
#keys .tabs button{height:30px;font-size:13px;flex:1;padding:0 6px}
#keys .tabs button.x{flex:0 0 44px}
#keys .grid{display:flex;flex-wrap:wrap;gap:5px}
#keys .grid button{flex:1 0 auto;min-width:46px;height:38px;padding:0 8px;font-size:14px}
#keys .grid button.kbtn{background:#203a66;border-color:#2f5596}
#keys .grid.one{flex-wrap:nowrap;overflow-x:auto;scrollbar-width:none}
#keys .grid.one::-webkit-scrollbar{display:none}
#keys .grid.one button{flex:0 0 auto}
#app.compact #pad{display:none}
#kbf{position:fixed;left:0;top:0;width:2px;height:2px;overflow:hidden;opacity:.01;pointer-events:none;z-index:-1;margin:0}
#kb{width:2px;height:2px;font-size:16px;border:0;padding:0}
#sheet{position:fixed;inset:0;background:#000a;display:flex;align-items:flex-end;justify-content:center;z-index:10}
#panel{width:100%;max-width:560px;max-height:90%;overflow:auto;background:var(--pn);border-radius:16px 16px 0 0;padding:14px 14px max(14px,env(safe-area-inset-bottom));-webkit-overflow-scrolling:touch}
#panel h3{margin:14px 0 6px;font-size:12px;font-weight:600;color:var(--mu);text-transform:uppercase;letter-spacing:.04em}
#panel h3:first-child{margin-top:0}
#panel .row{display:flex;flex-wrap:wrap;gap:6px}
#panel .row button{flex:1 0 auto}
#panel .val{min-width:60px;display:flex;align-items:center;justify-content:center;font-weight:600}
#panel textarea{width:100%;min-height:120px;border-radius:10px;border:1px solid var(--ln);background:#11151c;color:var(--tx);font-family:inherit;font-size:16px;line-height:1.4;padding:8px;margin-bottom:8px;-webkit-user-select:text;user-select:text}
#panel .help{font-size:13px;color:var(--mu);line-height:1.55}
#panel .help b{color:var(--tx)}
#toast{position:fixed;left:50%;top:calc(env(safe-area-inset-top) + 58px);transform:translateX(-50%);background:#000e;border:1px solid var(--ln);color:#fff;padding:8px 14px;border-radius:20px;font-size:14px;opacity:0;transition:opacity .2s;pointer-events:none;z-index:20;max-width:90%;text-align:center}
#toast.show{opacity:1}
@media (max-height:500px){
#top{padding-top:3px;padding-bottom:3px}
#top>button,.seg button{height:30px}
#pad{padding-top:4px;padding-bottom:4px}
#pad button{height:36px}
#keys{padding-top:4px;padding-bottom:4px}
#keys .tabs{margin-bottom:4px}
#keys .tabs button{height:26px}
#keys .grid{gap:4px}
#keys .grid button{height:31px;min-width:40px;font-size:13px;padding:0 6px}
}
</style>
</head>
<body>
<div id=""login"">
  <div class=""card"">
    <svg viewBox=""0 0 64 64"" width=""64"" height=""64"" aria-hidden=""true""><rect x=""5"" y=""9"" width=""44"" height=""30"" rx=""3"" fill=""none"" stroke=""#2f7cf6"" stroke-width=""4""/><path d=""M19 47h16M27 39v8"" stroke=""#2f7cf6"" stroke-width=""4"" stroke-linecap=""round""/><rect x=""40"" y=""26"" width=""19"" height=""31"" rx=""4"" fill=""#0e1116"" stroke=""#e9edf2"" stroke-width=""3.5""/><circle cx=""49.5"" cy=""51"" r=""1.8"" fill=""#e9edf2""/></svg>
    <h1>Điều khiển PC</h1>
    <div class=""mu"">Nhập mã PIN đang hiện trên cửa sổ chương trình ở máy tính</div>
    <input id=""pin"" type=""password"" inputmode=""numeric"" autocomplete=""off"" maxlength=""12"" placeholder=""••••••"">
    <label class=""chk""><input type=""checkbox"" id=""remember"" checked> Ghi nhớ trên điện thoại này</label>
    <button id=""bLogin"" class=""primary"">Kết nối</button>
    <div class=""msg"" id=""lmsg""></div>
  </div>
</div>

<div id=""app"" hidden>
  <div id=""top"">
    <button id=""bMenu"" aria-label=""Menu""><svg class=""ico"" viewBox=""0 0 24 24""><path d=""M4 6h16M4 12h16M4 18h16""/></svg></button>
    <div class=""seg""><button id=""mTouch"">Chạm</button><button id=""mPad"">Touchpad</button></div>
    <button id=""bKeys"" aria-label=""Bàn phím""><svg class=""ico"" viewBox=""0 0 24 24""><rect x=""2"" y=""6"" width=""20"" height=""12"" rx=""2""/><path d=""M6 10h.01M10 10h.01M14 10h.01M18 10h.01M7 14h10""/></svg></button>
    <span class=""sp""></span>
    <span id=""stat""><i></i><b>…</b></span>
    <button id=""bFull"" aria-label=""Toàn màn hình""><svg class=""ico"" viewBox=""0 0 24 24""><path d=""M4 9V4h5M20 9V4h-5M4 15v5h5M20 15v5h-5""/></svg></button>
  </div>
  <div id=""stage"">
    <div id=""view""><canvas id=""scr"" width=""16"" height=""9""></canvas><div id=""cur""><svg viewBox=""0 0 16 24""><path d=""M1 1v19l5-5 3.5 7 3-1.5-3.5-7H16z"" fill=""#fff"" stroke=""#000"" stroke-width=""1.3"" stroke-linejoin=""round""/></svg></div></div>
    <div id=""wheel""><span>▲</span><div class=""g""></div><span>▼</span></div>
    <div id=""banner"" hidden></div>
  </div>
  <div id=""pad"" hidden><button id=""pL"">Chuột trái</button><button id=""pDrag"">Giữ kéo</button><button id=""pR"">Chuột phải</button></div>
  <div id=""keys"" hidden></div>
  <form id=""kbf"" action=""javascript:void(0)""><input id=""kb"" type=""text"" autocomplete=""off"" autocorrect=""off"" autocapitalize=""off"" spellcheck=""false""></form>
</div>

<div id=""sheet"" hidden><div id=""panel""></div></div>
<div id=""toast""></div>

<script>
'use strict';
/* ===================== Tiện ích chung ===================== */
const $ = s => document.querySelector(s);
const sleep = ms => new Promise(r => setTimeout(r, ms));
const clamp = (v, a, b) => Math.min(b, Math.max(a, v));
const st = {
  get(k) { try { return localStorage.getItem(k); } catch (e) { return null; } },
  set(k, v) { try { if (v == null) localStorage.removeItem(k); else localStorage.setItem(k, String(v)); } catch (e) {} },
  sget(k) { try { return sessionStorage.getItem(k); } catch (e) { return null; } },
  sset(k, v) { try { if (v == null) sessionStorage.removeItem(k); else sessionStorage.setItem(k, String(v)); } catch (e) {} }
};
const QUAL = { low: { f: 0.55, q: 40 }, mid: { f: 0.85, q: 55 }, high: { f: 1.35, q: 75 } };
const S = {
  token: null, name: 'PC', version: '', screens: [], si: 0, sw: 1920, sh: 1080,
  mode: st.get('dk_mode') === 'pad' ? 'pad' : 'touch',
  quality: QUAL[st.get('dk_q')] ? st.get('dk_q') : 'mid',
  sens: clamp(parseFloat(st.get('dk_sens')) || 1, 0.25, 4),
  view: { s: 1, tx: 0, ty: 0 }, base: { w: 1, h: 1 }, W: 1, H: 1,
  cur: { x: -1, y: -1 }, acc: { x: 0, y: 0 }, lastLocal: 0, lastInput: 0, lastTap: null,
  hash: '', loop: 0, dragLock: false, btnHeld: 0, relog: false
};
const cv = $('#scr'), ctx = cv.getContext('2d'), stage = $('#stage'), curEl = $('#cur'), curSvg = curEl.querySelector('svg');

let toastT = 0;
function toast(msg) { const t = $('#toast'); t.textContent = msg; t.classList.add('show'); clearTimeout(toastT); toastT = setTimeout(() => t.classList.remove('show'), 2600); }
function banner(msg) { const b = $('#banner'); if (!msg) { if (!b.hidden) b.hidden = true; return; } b.textContent = msg; b.hidden = false; }
function setStat(ok, text) { const s = $('#stat'); s.className = ok ? 'ok' : 'bad'; s.lastElementChild.textContent = text; }

async function api(path, opt) {
  opt = Object.assign({ cache: 'no-store' }, opt || {});
  opt.headers = Object.assign({ 'X-Token': S.token || '' }, opt.headers || {});
  let tm = 0;
  if (opt.timeout && window.AbortController) { const c = new AbortController(); opt.signal = c.signal; tm = setTimeout(() => c.abort(), opt.timeout); }
  try {
    const r = await fetch(path, opt);
    if (r.status === 401) { const e = new Error('auth'); e.auth = true; throw e; }
    return r;
  } finally { clearTimeout(tm); }
}

/* ===================== Đăng nhập ===================== */
function showLogin(msg) {
  stopLoop(); closeSheet();
  $('#app').hidden = true; $('#login').hidden = false;
  if (msg != null) $('#lmsg').textContent = msg;
}
async function doLogin(pin, auto) {
  $('#lmsg').textContent = 'Đang kết nối…';
  let r, j = {};
  try {
    r = await fetch('/api/login', { method: 'POST', body: pin, cache: 'no-store' });
    try { j = await r.json(); } catch (e) {}
  } catch (e) { showLogin('Không kết nối được máy tính. Kiểm tra chương trình trên máy đã mở và điện thoại cùng mạng.'); return false; }
  if (r.ok && j.token) {
    S.token = j.token; st.sset('dk_token', j.token);
    st.set('dk_pin', $('#remember').checked ? pin : null);
    $('#lmsg').textContent = '';
    try { await startApp(); return true; } catch (e) { showLogin('Không mở được: ' + e.message); return false; }
  }
  if (r.status === 429) showLogin('Nhập sai nhiều lần. Đợi ' + (j.wait || 60) + ' giây rồi thử lại.');
  else { if (auto) st.set('dk_pin', null); showLogin(auto ? 'Mã PIN trên máy tính đã đổi, hãy nhập mã mới.' : 'Sai mã PIN.'); }
  return false;
}
function sessionLost() {
  if (S.relog) return;
  S.relog = true; S.token = null; st.sset('dk_token', null); stopLoop();
  const pin = st.get('dk_pin');
  const p = pin ? doLogin(pin, true) : Promise.resolve(showLogin('Phiên làm việc đã hết, hãy nhập lại mã.'));
  p.then(() => { S.relog = false; }, () => { S.relog = false; });
}
async function logout() {
  closeSheet(); releaseRemote();
  try { await api('/api/logout', { method: 'POST', timeout: 3000 }); } catch (e) {}
  S.token = null; st.sset('dk_token', null); st.set('dk_pin', null); $('#pin').value = '';
  showLogin('Đã ngắt kết nối.');
}
async function startApp() {
  const r = await api('/api/info', { timeout: 6000 });
  const info = await r.json();
  S.name = info.name || 'PC'; S.version = info.version || '';
  S.screens = info.screens && info.screens.length ? info.screens : [{ x: 0, y: 0, w: 1920, h: 1080, primary: true }];
  document.title = 'Điều khiển ' + S.name;
  let pi = S.screens.findIndex(s => s.primary); if (pi < 0) pi = 0;
  const sv = parseInt(st.get('dk_si'), 10);
  S.si = ((sv === -1 && S.screens.length > 1) || (sv >= 0 && sv < S.screens.length)) ? sv : pi;
  screenSize();
  $('#login').hidden = true; $('#app').hidden = false;
  setMode(S.mode, true);
  S.view.s = 1; S.cur = { x: -1, y: -1 };
  fit();
  startLoop();
}
function screenSize() {
  if (S.si === -1) {
    let x0 = 1e9, y0 = 1e9, x1 = -1e9, y1 = -1e9;
    for (const s of S.screens) { x0 = Math.min(x0, s.x); y0 = Math.min(y0, s.y); x1 = Math.max(x1, s.x + s.w); y1 = Math.max(y1, s.y + s.h); }
    S.sw = x1 - x0; S.sh = y1 - y0;
  } else { const s = S.screens[S.si]; S.sw = s.w; S.sh = s.h; }
}

/* ===================== Bố cục & khung nhìn ===================== */
let compact = false;   // màn hình thấp: phím đặc biệt gom 1 hàng cuộn ngang
function fit() {
  if ($('#app').hidden) return;
  const app = $('#app'), vv = window.visualViewport;
  if (vv) { app.style.height = vv.height + 'px'; app.style.transform = vv.offsetTop > 0 ? 'translateY(' + vv.offsetTop + 'px)' : ''; }
  else app.style.height = window.innerHeight + 'px';
  const c = (vv ? vv.height : window.innerHeight) < 330 && !$('#keys').hidden;
  if (c !== compact) { compact = c; app.classList.toggle('compact', c); if (!$('#keys').hidden) buildKeys(); }
  const r = stage.getBoundingClientRect();
  if (r.width < 10 || r.height < 10) return;
  S.W = r.width; S.H = r.height;
  const ar = S.sw / S.sh;
  let bw = S.W, bh = bw / ar;
  if (bh > S.H) { bh = S.H; bw = bh * ar; }
  S.base.w = bw; S.base.h = bh;
  const v = $('#view'); v.style.width = bw + 'px'; v.style.height = bh + 'px';
  clampView(); applyView(); drawCursor();
}
function clampView() {
  const v = S.view, w = S.base.w * v.s, h = S.base.h * v.s;
  v.tx = w <= S.W ? (S.W - w) / 2 : clamp(v.tx, S.W - w, 0);
  v.ty = h <= S.H ? (S.H - h) / 2 : clamp(v.ty, S.H - h, 0);
}
function applyView() {
  $('#view').style.transform = 'translate(' + S.view.tx + 'px,' + S.view.ty + 'px) scale(' + S.view.s + ')';
  curSvg.style.transform = 'scale(' + (1 / S.view.s) + ')';
}
function resetZoom() { S.view.s = 1; clampView(); applyView(); }

/* ===================== Nhận hình màn hình ===================== */
function wantW() {
  const dpr = Math.min(window.devicePixelRatio || 1, 2);
  const w = Math.round(S.base.w * S.view.s * dpr * QUAL[S.quality].f / 160) * 160;
  return clamp(w, 480, S.sw);
}
function stopLoop() { S.loop++; }
function startLoop() { S.loop++; S.hash = ''; frameLoop(S.loop); }
async function frameLoop(id) {
  let fails = 0;
  while (id === S.loop) {
    if (document.hidden) { await sleep(400); continue; }
    const t0 = performance.now();
    try {
      const r = await api('/api/frame?s=' + S.si + '&w=' + wantW() + '&q=' + QUAL[S.quality].q + '&h=' + S.hash, { timeout: 8000 });
      if (id !== S.loop) return;
      fails = 0;
      const sz = r.headers.get('X-Size');
      if (sz) { const a = sz.split(','), w = +a[0], h = +a[1]; if (w > 0 && h > 0 && (w !== S.sw || h !== S.sh)) { S.sw = w; S.sh = h; fit(); } }
      const c = r.headers.get('X-Cur'); if (c) serverCursor(c);
      if (r.status === 503) {
        banner('Máy tính đang ở màn hình khóa hoặc có hộp thoại quản trị (UAC) nên không xem được. Cần người ở máy mở khóa/bấm Yes.');
        setStat(true, 'đang khóa'); await sleep(1500); continue;
      }
      banner(null);
      S.hash = r.headers.get('X-Hash') || '';
      if (r.status === 200) await drawFrame(await r.blob());
      setStat(true, Math.round(performance.now() - t0) + ' ms');
      const idle = performance.now() - S.lastInput;
      await sleep(r.status === 204 ? (idle < 2500 ? 30 : idle < 30000 ? 150 : 400) : (idle < 2500 ? 0 : 80));
    } catch (e) {
      if (id !== S.loop) return;
      if (e.auth) { sessionLost(); return; }
      fails++; setStat(false, 'mất kết nối'); await sleep(Math.min(4000, 400 * fails));
    }
  }
}
async function drawFrame(blob) {
  let img = null;
  if (window.createImageBitmap) { try { img = await createImageBitmap(blob); } catch (e) { img = null; } }
  if (!img) img = await new Promise((res, rej) => {
    const u = URL.createObjectURL(blob), im = new Image();
    im.onload = () => { URL.revokeObjectURL(u); res(im); };
    im.onerror = () => { URL.revokeObjectURL(u); rej(new Error('img')); };
    im.src = u;
  });
  if (cv.width !== img.width || cv.height !== img.height) { cv.width = img.width; cv.height = img.height; }
  ctx.drawImage(img, 0, 0);
  if (img.close) img.close();
}

/* ===================== Gửi lệnh chuột/phím ===================== */
const Q = []; let sending = false;
function send(line) {
  const n = Q.length, last = n ? Q[n - 1] : '';
  const c = line.split(' ')[0], lc = last.split(' ')[0];
  if (n && c === lc && (c === 'r' || c === 'm' || c === 't' || c === 'b' || c === 'w')) {
    if (c === 'm') Q[n - 1] = line;
    else if (c === 't') Q[n - 1] = last + line.slice(2);
    else if (c === 'r') { const a = last.split(' '), b = line.split(' '); Q[n - 1] = 'r ' + (+a[1] + +b[1]) + ' ' + (+a[2] + +b[2]); }
    else Q[n - 1] = c + ' ' + (+last.slice(2) + +line.slice(2));
  } else Q.push(line);
  if (c !== 'p') S.lastInput = performance.now();
  flush();
}
async function flush() {
  if (sending || !Q.length || !S.token) return;
  sending = true;
  const body = Q.splice(0).join('\n');
  try {
    await api('/api/input?s=' + S.si, { method: 'POST', body: body, headers: { 'Content-Type': 'text/plain;charset=utf-8' }, timeout: 5000 });
  } catch (e) {
    Q.length = 0; sending = false;
    if (e.auth) { sessionLost(); return; }
    toast('Lệnh chưa tới được máy tính');
  }
  sending = false;
  if (Q.length) flush();
}
function releaseRemote() {
  for (const m in MODVK) M[m] = 0;
  renderMods();
  S.dragLock = false; S.btnHeld = 0;
  document.querySelectorAll('#pad .on').forEach(b => b.classList.remove('on'));
  if (!S.token) return;
  try { fetch('/api/input?s=' + S.si, { method: 'POST', body: 'x', keepalive: true, headers: { 'X-Token': S.token, 'Content-Type': 'text/plain' } }).catch(() => {}); } catch (e) {}
}

/* ===================== Con trỏ chuột ===================== */
const inside = n => n.x >= 0 && n.x <= 1 && n.y >= 0 && n.y <= 1;
const clampN = n => ({ x: clamp(n.x, 0, 1), y: clamp(n.y, 0, 1) });
function toN(x, y) { const v = S.view; return { x: (x - v.tx) / (S.base.w * v.s), y: (y - v.ty) / (S.base.h * v.s) }; }
function moveAbs(n) { send('m ' + n.x.toFixed(5) + ' ' + n.y.toFixed(5)); S.cur = { x: n.x, y: n.y }; S.lastLocal = performance.now(); drawCursor(); }
function drawCursor() {
  const c = S.cur;
  if (!inside(c)) { curEl.style.display = 'none'; return; }
  curEl.style.display = '';
  curEl.style.transform = 'translate(' + (c.x * S.base.w) + 'px,' + (c.y * S.base.h) + 'px)';
}
function serverCursor(s) {
  if (performance.now() - S.lastLocal < 700) return;
  const a = s.split(','), x = parseFloat(a[0]), y = parseFloat(a[1]);
  if (isNaN(x) || isNaN(y) || (x === S.cur.x && y === S.cur.y)) return;
  S.cur = { x: x, y: y }; drawCursor();
}
function followCursor() {
  if (S.view.s <= 1.01 || !inside(S.cur)) return;
  const v = S.view, m = 48;
  const px = v.tx + S.cur.x * S.base.w * v.s, py = v.ty + S.cur.y * S.base.h * v.s;
  let ch = false;
  if (px < m) { v.tx += m - px; ch = true; } else if (px > S.W - m) { v.tx -= px - (S.W - m); ch = true; }
  if (py < m) { v.ty += m - py; ch = true; } else if (py > S.H - m) { v.ty -= py - (S.H - m); ch = true; }
  if (ch) { clampView(); applyView(); }
}
function ripple(x, y, right) {
  const d = document.createElement('i'); d.className = 'rip' + (right ? ' r' : '');
  d.style.left = x + 'px'; d.style.top = y + 'px'; stage.appendChild(d);
  setTimeout(() => d.remove(), 460);
}

/* ===================== Cử chỉ trên màn hình ===================== */
const P = new Map();
let G = null;
const dist = (a, b) => Math.hypot(a.x - b.x, a.y - b.y);
const mid = (a, b) => ({ x: (a.x + b.x) / 2, y: (a.y + b.y) / 2 });
function pt(e) { const r = stage.getBoundingClientRect(); return { x: e.clientX - r.left, y: e.clientY - r.top }; }

stage.addEventListener('pointerdown', e => {
  if (e.target.closest('#wheel')) return;
  e.preventDefault();
  try { stage.setPointerCapture(e.pointerId); } catch (_) {}
  const p = pt(e); P.set(e.pointerId, p);
  if (P.size === 1) {
    G = { type: 'one', sx: p.x, sy: p.y, lx: p.x, ly: p.y, lt: performance.now(), moved: false, drag: false, long: false };
    G.timer = setTimeout(onLong, 550);
  } else if (P.size === 2) {
    if (G && G.type === 'one') { clearTimeout(G.timer); if (G.drag) send('u L'); }
    const pts = [...P.values()];
    G = { type: 'pinch', d0: Math.max(10, dist(pts[0], pts[1])), m0: mid(pts[0], pts[1]), s0: S.view.s, tx0: S.view.tx, ty0: S.view.ty };
  }
});
stage.addEventListener('pointermove', e => {
  if (!P.has(e.pointerId) || !G) return;
  const p = pt(e); P.set(e.pointerId, p);
  if (G.type === 'one') oneMove(p);
  else if (G.type === 'pinch' && P.size >= 2) pinchMove();
});
function endPtr(e) {
  if (!P.has(e.pointerId)) return;
  P.delete(e.pointerId);
  if (!G) return;
  if (G.type === 'one') {
    clearTimeout(G.timer);
    if (G.drag) { send('u L'); releaseOneShot(); }
    else if (e.type === 'pointerup' && !G.moved && !G.long) tap(G.sx, G.sy);
    G = null;
  } else if (P.size === 0) G = null;
}
stage.addEventListener('pointerup', endPtr);
stage.addEventListener('pointercancel', endPtr);
stage.addEventListener('contextmenu', e => e.preventDefault());

function oneMove(p) {
  const now = performance.now(), dt = Math.max(1, now - G.lt);
  let dx = p.x - G.lx, dy = p.y - G.ly;
  G.lx = p.x; G.ly = p.y; G.lt = now;
  if (!G.moved) {
    if (Math.hypot(p.x - G.sx, p.y - G.sy) < 9) return;
    G.moved = true; clearTimeout(G.timer);
    if (G.long) return;
    if (S.mode === 'touch') {
      const n = toN(G.sx, G.sy);
      if (!inside(n)) { G.long = true; return; }
      moveAbs(n); send('d L'); G.drag = true;
    } else { dx = p.x - G.sx; dy = p.y - G.sy; }
  }
  if (G.long) return;
  if (S.mode === 'touch') moveAbs(clampN(toN(p.x, p.y)));
  else padMove(dx, dy, dt);
}
function padMove(dx, dy, dt) {
  const v = Math.hypot(dx, dy) / dt;
  const gain = 1 + Math.min(2.5, Math.max(0, v - 0.15) * 1.6);
  const k = S.sw / (S.base.w * S.view.s) * S.sens * gain;
  S.acc.x += dx * k; S.acc.y += dy * k;
  const ix = Math.trunc(S.acc.x), iy = Math.trunc(S.acc.y);
  if (!ix && !iy) return;
  S.acc.x -= ix; S.acc.y -= iy;
  send('r ' + ix + ' ' + iy);
  if (!inside(S.cur)) S.cur = { x: 0.5, y: 0.5 };
  S.cur = { x: clamp(S.cur.x + ix / S.sw, 0, 1), y: clamp(S.cur.y + iy / S.sh, 0, 1) };
  S.lastLocal = performance.now(); drawCursor(); followCursor();
}
function tap(x, y) {
  if (S.mode === 'touch') {
    let n = toN(x, y);
    if (!inside(n)) return;
    const now = performance.now(), lt = S.lastTap;
    if (lt && now - lt.t < 450 && Math.hypot(x - lt.x, y - lt.y) < 30) n = lt.n; // nhấp đúp: giữ đúng 1 điểm
    S.lastTap = { t: now, x: x, y: y, n: n };
    ripple(x, y);
    moveAbs(n); send('c L');
  } else {
    if (S.btnHeld) return;
    ripple(x, y);
    if (S.dragLock) { setDragLock(false); return; }
    send('c L');
  }
  releaseOneShot();
}
function onLong() {
  if (!G || G.type !== 'one' || G.moved) return;
  G.long = true;
  if (S.mode === 'touch') { const n = toN(G.sx, G.sy); if (!inside(n)) return; moveAbs(n); }
  else if (S.btnHeld) return;
  if (navigator.vibrate) { try { navigator.vibrate(20); } catch (e) {} }
  ripple(G.sx, G.sy, true);
  send('c R'); releaseOneShot();
}
function pinchMove() {
  const pts = [...P.values()];
  const m = mid(pts[0], pts[1]), d = dist(pts[0], pts[1]), v = S.view;
  v.s = clamp(G.s0 * d / G.d0, 1, 8);
  const cx = (G.m0.x - G.tx0) / G.s0, cy = (G.m0.y - G.ty0) / G.s0;
  v.tx = m.x - cx * v.s; v.ty = m.y - cy * v.s;
  clampView(); applyView();
}

/* Dải con lăn chuột bên phải */
const wheel = $('#wheel'); let W = null;
wheel.addEventListener('pointerdown', e => {
  e.preventDefault(); e.stopPropagation();
  try { wheel.setPointerCapture(e.pointerId); } catch (_) {}
  W = { id: e.pointerId, y0: e.clientY, y: e.clientY, acc: 0, moved: false };
});
wheel.addEventListener('pointermove', e => {
  e.stopPropagation();
  if (!W || e.pointerId !== W.id) return;
  W.acc += e.clientY - W.y; W.y = e.clientY;
  if (Math.abs(e.clientY - W.y0) > 6) W.moved = true;
  while (Math.abs(W.acc) >= 16) { const d = W.acc > 0 ? 1 : -1; send('w ' + (-120 * d)); W.acc -= 16 * d; }
});
function wheelEnd(e) {
  e.stopPropagation();
  if (!W || e.pointerId !== W.id) return;
  if (!W.moved && e.type === 'pointerup') { const r = wheel.getBoundingClientRect(); send('w ' + (e.clientY < r.top + r.height / 2 ? 120 : -120)); }
  W = null;
}
wheel.addEventListener('pointerup', wheelEnd);
wheel.addEventListener('pointercancel', wheelEnd);

/* Nút chuột ở chế độ Touchpad */
function holdButton(el, b) {
  el.addEventListener('pointerdown', e => {
    e.preventDefault();
    try { el.setPointerCapture(e.pointerId); } catch (_) {}
    if (el.classList.contains('on')) return;
    el.classList.add('on'); S.btnHeld++; send('d ' + b);
  });
  const up = () => {
    if (!el.classList.contains('on')) return;
    el.classList.remove('on'); S.btnHeld = Math.max(0, S.btnHeld - 1); send('u ' + b); releaseOneShot();
  };
  el.addEventListener('pointerup', up); el.addEventListener('pointercancel', up);
}
holdButton($('#pL'), 'L'); holdButton($('#pR'), 'R');
function setDragLock(on) {
  if (S.dragLock === on) return;
  S.dragLock = on; $('#pDrag').classList.toggle('on', on);
  send(on ? 'd L' : 'u L');
  if (!on) releaseOneShot();
}
$('#pDrag').addEventListener('pointerdown', e => { e.preventDefault(); setDragLock(!S.dragLock); });

/* Giữ bàn phím điện thoại không bị đóng khi chạm màn hình / nút */
for (const el of [stage, $('#pad')]) {
  el.addEventListener('touchstart', e => { if (e.cancelable) e.preventDefault(); }, { passive: false });
  el.addEventListener('mousedown', e => e.preventDefault());
}
$('#keys').addEventListener('touchstart', e => { if (!e.target.closest('.kbtn') && e.cancelable) e.preventDefault(); }, { passive: false });
$('#keys').addEventListener('mousedown', e => { if (!e.target.closest('.kbtn')) e.preventDefault(); });

/* ===================== Phím bổ trợ Ctrl/Alt/Shift/Win ===================== */
const MODVK = { ctrl: 17, alt: 18, shift: 16, win: 91 };
const M = { ctrl: 0, alt: 0, shift: 0, win: 0 }, MT = {};
function modTap(m) {
  const now = performance.now();
  if (M[m] === 0) { M[m] = 1; MT[m] = now; send('kd ' + MODVK[m]); }
  else if (M[m] === 1 && now - MT[m] < 450) M[m] = 2;
  else { M[m] = 0; send('ku ' + MODVK[m]); }
  renderMods();
}
function releaseOneShot() {
  let ch = false;
  for (const m in MODVK) if (M[m] === 1) { M[m] = 0; send('ku ' + MODVK[m]); ch = true; }
  if (ch) renderMods();
}
const anyMod = () => M.ctrl || M.alt || M.win;
function renderMods() {
  document.querySelectorAll('[data-mod]').forEach(b => { const v = M[b.dataset.mod]; b.classList.toggle('on', v === 1); b.classList.toggle('lk', v === 2); });
}
setInterval(() => { if (S.token && (S.dragLock || S.btnHeld || M.ctrl || M.alt || M.shift || M.win)) send('p'); }, 5000);

/* ===================== Bàn phím ===================== */
const PAGES = {
  'Phím': [['Gõ chữ ⌨', { kb: 1 }], ['Esc', { k: 27 }], ['Tab', { k: 9 }], ['Ctrl', { mod: 'ctrl' }], ['Alt', { mod: 'alt' }], ['Shift', { mod: 'shift' }], ['Win', { mod: 'win' }],
    ['Enter', { k: 13 }], ['⌫', { k: 8, rep: 1 }], ['Del', { k: 46, rep: 1 }], ['←', { k: 37, rep: 1 }], ['↑', { k: 38, rep: 1 }], ['↓', { k: 40, rep: 1 }], ['→', { k: 39, rep: 1 }],
    ['Home', { k: 36 }], ['End', { k: 35 }], ['PgUp', { k: 33, rep: 1 }], ['PgDn', { k: 34, rep: 1 }], ['Space', { k: 32 }]],
  'Tổ hợp': [['Ctrl+C', { k: 67, m: 'c' }], ['Ctrl+V', { k: 86, m: 'c' }], ['Ctrl+X', { k: 88, m: 'c' }], ['Ctrl+Z', { k: 90, m: 'c' }], ['Ctrl+Y', { k: 89, m: 'c' }],
    ['Ctrl+A', { k: 65, m: 'c' }], ['Ctrl+S', { k: 83, m: 'c' }], ['Ctrl+F', { k: 70, m: 'c' }], ['Ctrl+P', { k: 80, m: 'c' }], ['Alt+Tab', { k: 9, m: 'a' }], ['Alt+F4', { k: 115, m: 'a' }],
    ['Win+D', { k: 68, m: 'w' }], ['Win+E', { k: 69, m: 'w' }], ['Win+R', { k: 82, m: 'w' }], ['Task Manager', { k: 27, m: 'cs' }], ['PrtSc', { k: 44 }],
    ['Vol −', { k: 174, rep: 1 }], ['Vol +', { k: 175, rep: 1 }], ['Tắt tiếng', { k: 173 }]],
  'F1–F12': [...Array(12)].map((_, i) => ['F' + (i + 1), { k: 112 + i }]).concat([['Ctrl', { mod: 'ctrl' }], ['Alt', { mod: 'alt' }], ['Shift', { mod: 'shift' }], ['Ins', { k: 45 }], ['Menu chuột phải', { k: 93 }]])
};
let page = 'Phím';
function buildKeys() {
  const box = $('#keys'); box.innerHTML = '';
  const grid = document.createElement('div'); grid.className = 'grid';
  if (compact) {
    grid.classList.add('one');
    grid.appendChild(keyBtn('✕', { close: 1 }));
    const seen = new Set();
    for (const name of Object.keys(PAGES)) for (const [label, a] of PAGES[name]) {
      if (a.kb || seen.has(label)) continue;
      seen.add(label); grid.appendChild(keyBtn(label, a));
    }
    box.append(grid);
  } else {
    const tabs = document.createElement('div'); tabs.className = 'tabs';
    for (const name of Object.keys(PAGES)) {
      const b = document.createElement('button'); b.textContent = name; if (name === page) b.className = 'on';
      b.addEventListener('pointerdown', e => { e.preventDefault(); page = name; buildKeys(); setTimeout(fit, 0); });
      tabs.appendChild(b);
    }
    const x = document.createElement('button'); x.textContent = '✕'; x.className = 'x';
    x.addEventListener('pointerdown', e => { e.preventDefault(); showKeys(false); });
    tabs.appendChild(x);
    for (const [label, a] of PAGES[page]) grid.appendChild(keyBtn(label, a));
    box.append(tabs, grid);
  }
  renderMods();
}
function keyBtn(label, a) {
  const b = document.createElement('button'); b.textContent = label;
  if (a.mod) b.dataset.mod = a.mod;
  if (a.kb) { b.className = 'kbtn'; b.addEventListener('click', openKb); return b; }
  let t1 = 0, t2 = 0, pd = null;
  const fire = () => {
    if (a.close) showKeys(false);
    else if (a.mod) modTap(a.mod);
    else { send('k ' + a.k + (a.m ? ' ' + a.m : '')); releaseOneShot(); }
  };
  const stop = () => { clearTimeout(t1); clearInterval(t2); t1 = t2 = 0; };
  b.addEventListener('pointerdown', e => {
    e.preventDefault();
    try { b.setPointerCapture(e.pointerId); } catch (_) {}
    const g = b.parentElement;
    // Hàng cuộn ngang: chỉ bấm khi nhấc tay mà không kéo; hàng thường: bấm ngay khi chạm
    pd = { x: e.clientX, sl: g.scrollLeft, moved: false, fired: false, scroll: g.classList.contains('one') };
    if (!pd.scroll) { fire(); pd.fired = true; }
    if (a.rep) t1 = setTimeout(() => {
      if (!pd || pd.moved) return;
      if (!pd.fired) { fire(); pd.fired = true; }
      t2 = setInterval(() => send('k ' + a.k), 70);
    }, 420);
  });
  b.addEventListener('pointermove', e => {
    if (!pd || !pd.scroll) return;
    const dx = e.clientX - pd.x;
    if (!pd.moved && Math.abs(dx) > 8) { pd.moved = true; stop(); }
    if (pd.moved) b.parentElement.scrollLeft = pd.sl - dx;
  });
  b.addEventListener('pointerup', () => { if (pd && pd.scroll && !pd.moved && !pd.fired) fire(); stop(); pd = null; });
  b.addEventListener('pointercancel', () => { stop(); pd = null; });
  return b;
}
function showKeys(on) {
  $('#keys').hidden = !on; $('#bKeys').classList.toggle('on', on);
  if (on) buildKeys(); else kb.blur();
  setTimeout(fit, 60);
}

/* Ô nhập ẩn: gõ chữ bằng bàn phím điện thoại (có tiếng Việt), đồng bộ từng thay đổi sang máy tính */
const kb = $('#kb'), SENT = ' ';
let kbLast = SENT, composing = false;
function kbReset() { kb.value = SENT; kbLast = SENT; try { kb.setSelectionRange(1, 1); } catch (e) {} }
function openKb() { if ($('#keys').hidden) showKeys(true); kbReset(); kb.focus(); }
kb.addEventListener('compositionstart', () => { composing = true; });
kb.addEventListener('compositionend', () => { composing = false; kbSync(); });
kb.addEventListener('input', kbSync);
function kbSync() {
  const v = kb.value;
  if (v === kbLast) return;
  let p = 0; const n = Math.min(v.length, kbLast.length);
  while (p < n && v[p] === kbLast[p]) p++;
  const del = kbLast.length - p, ins = v.slice(p);
  if (anyMod() && del === 0 && ins.length === 1 && /^[a-z0-9]$/i.test(ins)) {   // Ctrl/Alt/Win + chữ cái
    send('k ' + ins.toUpperCase().charCodeAt(0)); releaseOneShot();
    kb.value = kbLast; return;
  }
  if (del > 0) send('b ' + del);
  if (ins) send('t ' + encodeURIComponent(ins));
  kbLast = v;
  if (!v.length) kbReset();
  else if (!composing && v.length > 60 && /\s$/.test(v)) kbReset();
  releaseOneShot();
}
const KEYMAP = { Enter: 13, Tab: 9, Escape: 27, ArrowLeft: 37, ArrowUp: 38, ArrowRight: 39, ArrowDown: 40, Delete: 46, Home: 36, End: 35, PageUp: 33, PageDown: 34, Insert: 45 };
kb.addEventListener('keydown', e => {
  if (e.isComposing || e.keyCode === 229) return;
  let vk = KEYMAP[e.key];
  if (!vk && /^F([1-9]|1[0-2])$/.test(e.key)) vk = 111 + parseInt(e.key.slice(1), 10);
  if (!vk && (e.ctrlKey || e.altKey || e.metaKey) && e.key.length === 1 && /[a-z0-9]/i.test(e.key)) vk = e.key.toUpperCase().charCodeAt(0);
  if (!vk) return;
  e.preventDefault();
  const m = (e.ctrlKey ? 'c' : '') + (e.altKey ? 'a' : '') + (e.shiftKey && vk !== 13 ? 's' : '') + (e.metaKey ? 'w' : '');
  send('k ' + vk + (m ? ' ' + m : ''));
  releaseOneShot();
  if (vk === 13) kbReset();
});
$('#kbf').addEventListener('submit', e => { e.preventDefault(); send('k 13'); releaseOneShot(); kbReset(); });

/* ===================== Menu ===================== */
function mk(tag, cls, text) { const e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; }
function btn(label, on, fn, cls) { const b = mk('button', ((on ? 'on ' : '') + (cls || '')).trim() || null, label); b.addEventListener('click', fn); return b; }
function row(items) { const r = mk('div', 'row'); items.forEach(i => r.appendChild(i)); return r; }
function closeSheet() { $('#sheet').hidden = true; }
$('#sheet').addEventListener('click', e => { if (e.target.id === 'sheet') closeSheet(); });
const HELP = '<b>Chế độ Chạm</b>: chạm = nhấp chuột trái · chạm 2 lần = nhấp đúp · chạm giữ = chuột phải · kéo 1 ngón = kéo thả.<br>' +
  '<b>Chế độ Touchpad</b>: kéo 1 ngón = di chuột · chạm = nhấp trái · chạm giữ = chuột phải · nút <b>Giữ kéo</b> để kéo thả.<br>' +
  '<b>Hai ngón</b>: phóng to, thu nhỏ, di chuyển khung nhìn.<br>' +
  '<b>Dải bên phải</b>: con lăn chuột (kéo lên/xuống; chạm nửa trên/dưới = 1 nấc).<br>' +
  '<b>Bàn phím</b>: gõ được tiếng Việt. Ctrl/Alt/Shift/Win: chạm 1 lần = giữ cho phím kế tiếp, chạm nhanh 2 lần = khóa giữ (chạm lại để nhả).<br>' +
  'Mẹo: xoay ngang điện thoại; trong menu trình duyệt chọn “Thêm vào màn hình chính” để lần sau mở nhanh.';
async function openMenu(refresh) {
  if (refresh) {
    try { const r = await api('/api/info', { timeout: 3000 }); const info = await r.json(); if (info.screens && info.screens.length) S.screens = info.screens; }
    catch (e) { if (e.auth) { sessionLost(); return; } }
    if (S.si >= S.screens.length || (S.si === -1 && S.screens.length < 2)) setScreen(Math.max(0, S.screens.findIndex(s => s.primary)), true);
  }
  const p = $('#panel'); p.innerHTML = '';
  p.appendChild(mk('h3', null, 'Màn hình của máy ' + S.name));
  const sb = S.screens.map((s, i) => btn('Màn ' + (i + 1) + (s.primary ? ' (chính)' : '') + ' · ' + s.w + '×' + s.h, S.si === i, () => setScreen(i)));
  if (S.screens.length > 1) sb.push(btn('Tất cả', S.si === -1, () => setScreen(-1)));
  p.appendChild(row(sb));
  p.appendChild(mk('h3', null, 'Chất lượng hình'));
  p.appendChild(row([['low', 'Nhanh (mạng yếu)'], ['mid', 'Vừa'], ['high', 'Nét']].map(a => btn(a[1], S.quality === a[0], () => { S.quality = a[0]; st.set('dk_q', a[0]); S.hash = ''; openMenu(false); }))));
  p.appendChild(mk('h3', null, 'Độ nhạy touchpad'));
  p.appendChild(row([btn('−', false, () => setSens(-0.25)), mk('span', 'val', S.sens.toFixed(2)), btn('+', false, () => setSens(0.25))]));
  p.appendChild(mk('h3', null, 'Tiện ích'));
  p.appendChild(row([btn('Clipboard (chép/dán chữ)', false, openClip), btn('Thu về vừa khung', false, () => { resetZoom(); closeSheet(); })]));
  p.appendChild(mk('h3', null, 'Máy tính'));
  p.appendChild(row([
    btn('Khóa máy', false, () => act('lock', 'Khóa máy tính?\nSau khi khóa sẽ KHÔNG mở khóa từ xa được.')),
    btn('Khởi động lại', false, () => act('restart', 'Khởi động lại máy tính?\nChương trình này tắt theo; cần mở lại trên máy mới điều khiển tiếp được.'), 'bad'),
    btn('Tắt máy', false, () => act('shutdown', 'Tắt máy tính?\nSau khi tắt sẽ không điều khiển được nữa.'), 'bad')
  ]));
  p.appendChild(mk('h3', null, 'Cách dùng'));
  const h = mk('div', 'help'); h.innerHTML = HELP; p.appendChild(h);
  p.appendChild(mk('h3', null, 'Phiên bản ' + S.version));
  p.appendChild(row([btn('Ngắt kết nối', false, logout), btn('Đóng', false, closeSheet)]));
  $('#sheet').hidden = false;
}
function setSens(d) { S.sens = clamp(Math.round((S.sens + d) * 100) / 100, 0.25, 4); st.set('dk_sens', S.sens); openMenu(false); }
function setScreen(i, keepOpen) {
  S.si = i; st.set('dk_si', i); screenSize();
  S.view.s = 1; S.cur = { x: -1, y: -1 }; S.hash = '';
  fit();
  if (!keepOpen) closeSheet();
}
function act(a, question) { if (!confirm(question)) return; send('a ' + a); closeSheet(); toast('Đã gửi lệnh tới máy tính'); }
function openClip() {
  const p = $('#panel'); p.innerHTML = '';
  p.appendChild(mk('h3', null, 'Clipboard – chép/dán chữ giữa điện thoại và máy tính'));
  const ta = mk('textarea'); ta.placeholder = 'Gõ hoặc dán chữ vào đây rồi bấm “Gửi sang máy tính”…';
  p.appendChild(ta);
  p.appendChild(row([
    btn('Lấy từ máy tính', false, async () => {
      try { const r = await api('/api/clip', { timeout: 5000 }); ta.value = await r.text(); ta.focus(); ta.select(); toast(ta.value ? 'Đã lấy. Chạm giữ vào chữ để sao chép.' : 'Clipboard máy tính đang trống'); }
      catch (e) { toast('Không lấy được clipboard'); }
    }),
    btn('Gửi sang máy tính', false, async () => {
      try { const r = await api('/api/clip', { method: 'POST', body: ta.value, headers: { 'Content-Type': 'text/plain;charset=utf-8' }, timeout: 5000 }); toast(r.ok ? 'Đã gửi. Bấm “Dán” hoặc Ctrl+V trên máy tính.' : 'Máy tính chưa nhận được'); }
      catch (e) { toast('Không gửi được'); }
    }),
    btn('Dán (Ctrl+V)', false, () => { send('k 86 c'); toast('Đã bấm Ctrl+V trên máy tính'); })
  ]));
  p.appendChild(mk('h3', null, ''));
  p.appendChild(row([btn('Quay lại menu', false, () => openMenu(false)), btn('Đóng', false, closeSheet)]));
  $('#sheet').hidden = false;
}

/* ===================== Thanh trên cùng ===================== */
function setMode(m, quiet) {
  S.mode = m; st.set('dk_mode', m);
  $('#mTouch').classList.toggle('on', m === 'touch'); $('#mPad').classList.toggle('on', m === 'pad');
  $('#pad').hidden = m !== 'pad';
  if (m !== 'pad' && S.dragLock) setDragLock(false);
  setTimeout(fit, 30);
  if (!quiet) toast(m === 'pad' ? 'Touchpad: kéo 1 ngón để di chuột, chạm để nhấp' : 'Chạm: chạm vào đâu là nhấp vào đó');
}
$('#mTouch').addEventListener('click', () => setMode('touch'));
$('#mPad').addEventListener('click', () => setMode('pad'));
$('#bMenu').addEventListener('click', () => openMenu(true));
$('#bKeys').addEventListener('click', () => { if ($('#keys').hidden) openKb(); else showKeys(false); });
const docEl = document.documentElement;
if (!(docEl.requestFullscreen || docEl.webkitRequestFullscreen)) $('#bFull').style.display = 'none';
$('#bFull').addEventListener('click', () => {
  const d = document;
  if (d.fullscreenElement || d.webkitFullscreenElement) { (d.exitFullscreen || d.webkitExitFullscreen).call(d); return; }
  try { const r = (docEl.requestFullscreen || docEl.webkitRequestFullscreen).call(docEl); if (r && r.catch) r.catch(() => {}); } catch (e) {}
});
document.addEventListener('fullscreenchange', () => setTimeout(fit, 120));
document.addEventListener('gesturestart', e => e.preventDefault());

window.addEventListener('resize', () => fit());
if (window.visualViewport) { visualViewport.addEventListener('resize', () => fit()); visualViewport.addEventListener('scroll', () => fit()); }
window.addEventListener('orientationchange', () => setTimeout(() => { resetZoom(); fit(); }, 300));
document.addEventListener('visibilitychange', () => { if (document.hidden) releaseRemote(); else S.hash = ''; });
window.addEventListener('pagehide', releaseRemote);

/* ===================== Khởi động ===================== */
$('#bLogin').addEventListener('click', () => { const p = $('#pin').value.trim(); if (p) doLogin(p, false); else $('#pin').focus(); });
$('#pin').addEventListener('keydown', e => { if (e.key === 'Enter') $('#bLogin').click(); });
(async () => {
  const tok = st.sget('dk_token');
  if (tok) { S.token = tok; try { await startApp(); return; } catch (e) { S.token = null; st.sset('dk_token', null); } }
  const pin = st.get('dk_pin');
  if (pin) { await doLogin(pin, true); return; }
  showLogin('');
})();
</script>
</body>
</html>
";
    }
}
