// RGB Sync - one place to drive every RGB device in the PC through OpenRGB's SDK server.
// Build with build.ps1 (uses the C# compiler that ships with Windows / .NET Framework 4).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("RGB Sync")]
[assembly: System.Reflection.AssemblyProduct("RGB Sync")]
[assembly: System.Reflection.AssemblyVersion("1.1.1.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.1.1.0")]
[assembly: System.Reflection.AssemblyInformationalVersion("1.1.1")]

namespace RgbSync
{
    // ------------------------------------------------------------------
    // OpenRGB SDK protocol client (TCP, default port 6742)
    // ------------------------------------------------------------------
    class OrgbDevice
    {
        public int Index;
        public int Type;
        public string Name = "";
        public string Vendor = "";
        public string Serial = "";
        public string Location = "";
        public int LedCount;
        public List<ZoneInfo> Zones = new List<ZoneInfo>();
        public string Key { get { return Name + "|" + Serial + "|" + Location; } }
    }

    class ZoneInfo
    {
        public string Name = "";
        public int Min, Max, Count;
        // Fan / ARGB header channels: OpenRGB can't detect how many LEDs are plugged in
        public bool Resizable { get { return Min != Max; } }
    }

    class PacketReader
    {
        readonly byte[] b;
        int pos;
        public PacketReader(byte[] data) { b = data; }
        void Need(long n) { if (n < 0 || pos + n > b.Length) throw new InvalidDataException("Controller data from OpenRGB ended early"); }
        public ushort U16() { Need(2); ushort v = BitConverter.ToUInt16(b, pos); pos += 2; return v; }
        public uint U32() { Need(4); uint v = BitConverter.ToUInt32(b, pos); pos += 4; return v; }
        public int I32() { Need(4); int v = BitConverter.ToInt32(b, pos); pos += 4; return v; }
        public void Skip(long n) { Need(n); pos += (int)n; }
        public string Str()
        {
            int len = U16();
            Need(len);
            string s = Encoding.UTF8.GetString(b, pos, len).TrimEnd('\0');
            pos += len;
            return s;
        }
    }

    class OpenRgbClient : IDisposable
    {
        // Highest protocol version this client knows how to parse.
        const int MaxProtocol = 3;
        const uint REQUEST_CONTROLLER_COUNT = 0;
        const uint REQUEST_CONTROLLER_DATA = 1;
        const uint REQUEST_PROTOCOL_VERSION = 40;
        const uint SET_CLIENT_NAME = 50;
        const uint DEVICE_LIST_UPDATED = 100;
        const uint RGBCONTROLLER_UPDATELEDS = 1050;
        const uint RGBCONTROLLER_SETCUSTOMMODE = 1100;
        const uint RGBCONTROLLER_RESIZEZONE = 1000;

        TcpClient tcp;
        NetworkStream ns;
        public int Protocol;
        public bool DeviceListChanged;

        public void Connect(string host, int port)
        {
            tcp = new TcpClient();
            tcp.NoDelay = true;
            IAsyncResult ar = tcp.BeginConnect(host, port, null, null);
            if (!ar.AsyncWaitHandle.WaitOne(1000))
                throw new IOException("connection timed out");
            tcp.EndConnect(ar);
            ns = tcp.GetStream();
            ns.ReadTimeout = 10000;
            ns.WriteTimeout = 5000;
            Send(0, SET_CLIENT_NAME, Encoding.ASCII.GetBytes("RGB Sync\0"));
            Send(0, REQUEST_PROTOCOL_VERSION, BitConverter.GetBytes((uint)MaxProtocol));
            byte[] r = Receive(REQUEST_PROTOCOL_VERSION, 0, 1500);   // protocol-0 servers never answer
            Protocol = (r == null || r.Length < 4) ? 0 : Math.Min(MaxProtocol, (int)BitConverter.ToUInt32(r, 0));
        }

        void Send(uint dev, uint id, byte[] data)
        {
            int len = data == null ? 0 : data.Length;
            byte[] pkt = new byte[16 + len];
            pkt[0] = (byte)'O'; pkt[1] = (byte)'R'; pkt[2] = (byte)'G'; pkt[3] = (byte)'B';
            BitConverter.GetBytes(dev).CopyTo(pkt, 4);
            BitConverter.GetBytes(id).CopyTo(pkt, 8);
            BitConverter.GetBytes((uint)len).CopyTo(pkt, 12);
            if (len > 0) Buffer.BlockCopy(data, 0, pkt, 16, len);
            ns.Write(pkt, 0, pkt.Length);
        }

        void ReadExact(byte[] buf, int n)
        {
            int got = 0;
            while (got < n)
            {
                int r = ns.Read(buf, got, n - got);
                if (r <= 0) throw new IOException("OpenRGB closed the connection");
                got += r;
            }
        }

        bool ReadPacket(int timeoutMs, out uint dev, out uint id, out byte[] data)
        {
            dev = 0; id = 0; data = null;
            Stopwatch sw = Stopwatch.StartNew();
            while (!ns.DataAvailable)
            {
                if (sw.ElapsedMilliseconds >= timeoutMs) return false;
                if (tcp.Client.Poll(0, SelectMode.SelectRead) && tcp.Client.Available == 0)
                    throw new IOException("OpenRGB closed the connection");
                Thread.Sleep(2);
            }
            byte[] h = new byte[16];
            ReadExact(h, 16);
            if (h[0] != 'O' || h[1] != 'R' || h[2] != 'G' || h[3] != 'B')
                throw new InvalidDataException("unexpected data from OpenRGB");
            dev = BitConverter.ToUInt32(h, 4);
            id = BitConverter.ToUInt32(h, 8);
            uint size = BitConverter.ToUInt32(h, 12);
            if (size > 64 * 1024 * 1024) throw new InvalidDataException("packet from OpenRGB is too large");
            data = new byte[size];
            ReadExact(data, (int)size);
            return true;
        }

        byte[] Receive(uint wantId, uint wantDev, int timeoutMs)
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (true)
            {
                int left = Math.Max(0, timeoutMs - (int)sw.ElapsedMilliseconds);
                uint dev, id; byte[] data;
                if (!ReadPacket(left, out dev, out id, out data)) return null;
                if (id == DEVICE_LIST_UPDATED) { DeviceListChanged = true; continue; }
                if (id == wantId && dev == wantDev) return data;
            }
        }

        // Drain anything the server pushed to us (device list change notifications).
        public void Poll()
        {
            uint dev, id; byte[] data;
            while (ReadPacket(0, out dev, out id, out data))
                if (id == DEVICE_LIST_UPDATED) DeviceListChanged = true;
        }

        public int GetControllerCount()
        {
            Send(0, REQUEST_CONTROLLER_COUNT, null);
            byte[] r = Receive(REQUEST_CONTROLLER_COUNT, 0, 5000);
            if (r == null || r.Length < 4) throw new IOException("OpenRGB did not answer");
            return (int)BitConverter.ToUInt32(r, 0);
        }

        public OrgbDevice GetController(int idx)
        {
            Send((uint)idx, REQUEST_CONTROLLER_DATA, Protocol > 0 ? BitConverter.GetBytes((uint)Protocol) : null);
            byte[] r = Receive(REQUEST_CONTROLLER_DATA, (uint)idx, 15000);
            if (r == null) throw new IOException("OpenRGB did not send device " + idx);

            PacketReader p = new PacketReader(r);
            OrgbDevice d = new OrgbDevice();
            d.Index = idx;
            p.U32();                         // data size
            d.Type = p.I32();
            d.Name = p.Str();
            if (Protocol >= 1) d.Vendor = p.Str();
            p.Str();                         // description
            p.Str();                         // version
            d.Serial = p.Str();
            d.Location = p.Str();

            int modes = p.U16();
            p.I32();                         // active mode
            for (int m = 0; m < modes; m++)
            {
                p.Str();                     // name
                p.I32(); p.U32();            // value, flags
                p.U32(); p.U32();            // speed min/max
                if (Protocol >= 3) { p.U32(); p.U32(); }   // brightness min/max
                p.U32(); p.U32();            // colors min/max
                p.U32();                     // speed
                if (Protocol >= 3) p.U32();  // brightness
                p.U32(); p.U32();            // direction, color mode
                int cols = p.U16();
                p.Skip(cols * 4L);
            }

            int zones = p.U16();
            for (int z = 0; z < zones; z++)
            {
                ZoneInfo zi = new ZoneInfo();
                zi.Name = p.Str();
                p.I32();                     // type
                zi.Min = (int)p.U32(); zi.Max = (int)p.U32(); zi.Count = (int)p.U32();
                d.Zones.Add(zi);
                int matrixLen = p.U16();
                if (matrixLen > 0)
                {
                    uint mh = p.U32(), mw = p.U32();
                    p.Skip((long)mh * mw * 4);
                }
            }

            int leds = p.U16();
            for (int l = 0; l < leds; l++) { p.Str(); p.U32(); }
            d.LedCount = leds;
            return d;
        }

        public void SetCustomMode(int idx) { Send((uint)idx, RGBCONTROLLER_SETCUSTOMMODE, null); }

        public void ResizeZone(int idx, int zone, int size)
        {
            byte[] d = new byte[8];
            BitConverter.GetBytes(zone).CopyTo(d, 0);
            BitConverter.GetBytes(size).CopyTo(d, 4);
            Send((uint)idx, RGBCONTROLLER_RESIZEZONE, d);
        }

        // rgb = 3 bytes per LED
        public void UpdateLeds(int idx, byte[] rgb)
        {
            int n = rgb.Length / 3;
            byte[] d = new byte[6 + n * 4];
            BitConverter.GetBytes((uint)d.Length).CopyTo(d, 0);
            BitConverter.GetBytes((ushort)n).CopyTo(d, 4);
            for (int i = 0; i < n; i++)
            {
                d[6 + i * 4] = rgb[i * 3];
                d[7 + i * 4] = rgb[i * 3 + 1];
                d[8 + i * 4] = rgb[i * 3 + 2];
            }
            Send((uint)idx, RGBCONTROLLER_UPDATELEDS, d);
        }

        public void Dispose()
        {
            try { if (tcp != null) tcp.Close(); } catch { }
            tcp = null; ns = null;
        }
    }

    // ------------------------------------------------------------------
    // Settings
    // ------------------------------------------------------------------
    class DeviceSlot
    {
        public string Key = "";
        public string Name = "";
        public bool Enabled = true;
        public bool Reverse;
        // white balance: how much of each channel this device gets (percent)
        public int GainR = 100, GainG = 100, GainB = 100;
        // live info, filled in when OpenRGB reports the device
        public int Index = -1;
        public int Leds;
        public int Type = -1;
        public List<ZoneInfo> Zones = new List<ZoneInfo>();
        // LED counts the user set for resizable zones (zone index -> LEDs); re-applied on every scan
        public Dictionary<int, int> ZoneSizes = new Dictionary<int, int>();
        // Color channel order per zone (index into Engine.OrderNames); for strips wired GRB etc.
        public Dictionary<int, int> ZoneOrder = new Dictionary<int, int>();
    }

    class Settings
    {
        public int Effect = 1;
        public Color Color = Color.FromArgb(0, 0, 255);
        public int Brightness = 100;
        public int Speed = 35;
        public int WaveCount = 1;
        public bool ReverseDirection;
        public bool EqualDeviceSize = true;
        public bool ColorCorrection = true;
        public string Host = "127.0.0.1";
        public int Port = 6742;
        public List<DeviceSlot> Devices = new List<DeviceSlot>();   // lock(this) when touching

        public static string FilePath { get { return Path.Combine(Application.StartupPath, "RgbSync.ini"); } }

        public static Settings Load()
        {
            Settings s = new Settings();
            try
            {
                if (!File.Exists(FilePath)) return s;
                foreach (string line in File.ReadAllLines(FilePath))
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim(), v = line.Substring(eq + 1);
                    int n;
                    bool isNum = int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out n);
                    switch (k)
                    {
                        case "effect": if (isNum) s.Effect = Clamp(n, 0, Effects.Names.Length - 1); break;
                        case "color":
                            int c;
                            if (int.TryParse(v, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out c))
                                s.Color = Color.FromArgb((c >> 16) & 255, (c >> 8) & 255, c & 255);
                            break;
                        case "brightness": if (isNum) s.Brightness = Clamp(n, 0, 100); break;
                        case "speed": if (isNum) s.Speed = Clamp(n, 1, 100); break;
                        case "waves": if (isNum) s.WaveCount = Clamp(n, 1, 6); break;
                        case "reverse": s.ReverseDirection = v == "1"; break;
                        case "equal": s.EqualDeviceSize = v == "1"; break;
                        case "gamma": s.ColorCorrection = v == "1"; break;
                        case "host": s.Host = v.Trim(); break;
                        case "port": if (isNum) s.Port = n; break;
                        case "device":
                            string[] parts = v.Split('\t');
                            if (parts.Length >= 4)
                            {
                                DeviceSlot d = new DeviceSlot { Enabled = parts[0] == "1", Reverse = parts[1] == "1", Name = parts[2], Key = parts[3] };
                                int g;
                                if (parts.Length >= 7)
                                {
                                    if (int.TryParse(parts[4], out g)) d.GainR = Clamp(g, 0, 100);
                                    if (int.TryParse(parts[5], out g)) d.GainG = Clamp(g, 0, 100);
                                    if (int.TryParse(parts[6], out g)) d.GainB = Clamp(g, 0, 100);
                                }
                                if (parts.Length >= 8)
                                    foreach (string zs in parts[7].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                                    {
                                        string[] kv = zs.Split(':');
                                        int zi, zn;
                                        if (kv.Length == 2 && int.TryParse(kv[0], out zi) && int.TryParse(kv[1], out zn) && zi >= 0 && zn >= 0)
                                            d.ZoneSizes[zi] = zn;
                                    }
                                if (parts.Length >= 9)
                                    foreach (string zs in parts[8].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                                    {
                                        string[] kv = zs.Split(':');
                                        int zi, zo;
                                        if (kv.Length == 2 && int.TryParse(kv[0], out zi) && int.TryParse(kv[1], out zo) && zi >= 0 && zo >= 0 && zo < 6)
                                            d.ZoneOrder[zi] = zo;
                                    }
                                s.Devices.Add(d);
                            }
                            break;
                    }
                }
            }
            catch { }
            return s;
        }

        public void Save()
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("effect=" + Effect);
                sb.AppendLine("color=" + ((Color.R << 16) | (Color.G << 8) | Color.B).ToString("X6"));
                sb.AppendLine("brightness=" + Brightness);
                sb.AppendLine("speed=" + Speed);
                sb.AppendLine("waves=" + WaveCount);
                sb.AppendLine("reverse=" + (ReverseDirection ? 1 : 0));
                sb.AppendLine("equal=" + (EqualDeviceSize ? 1 : 0));
                sb.AppendLine("gamma=" + (ColorCorrection ? 1 : 0));
                sb.AppendLine("host=" + Host);
                sb.AppendLine("port=" + Port);
                lock (this)
                    foreach (DeviceSlot d in Devices)
                        sb.AppendLine("device=" + (d.Enabled ? 1 : 0) + "\t" + (d.Reverse ? 1 : 0) + "\t" + d.Name + "\t" + d.Key
                            + "\t" + d.GainR + "\t" + d.GainG + "\t" + d.GainB
                            + "\t" + string.Join(",", d.ZoneSizes.Select(z => z.Key + ":" + z.Value))
                            + "\t" + string.Join(",", d.ZoneOrder.Select(z => z.Key + ":" + z.Value)));
                File.WriteAllText(FilePath, sb.ToString());
            }
            catch { }
        }

        static int Clamp(int v, int lo, int hi) { return v < lo ? lo : v > hi ? hi : v; }
    }

    // ------------------------------------------------------------------
    // Effects: every LED gets a position t in [0,1) along the user's device order
    // ------------------------------------------------------------------
    static class Effects
    {
        public static readonly string[] Names = { "Static color", "Rainbow wave", "Spectrum cycle", "Breathing", "Off" };
        public const int Static = 0, Rainbow = 1, Spectrum = 2, Breathing = 3, Off = 4;

        public static void Hsv(double h, out double r, out double g, out double b)
        {
            h -= Math.Floor(h);
            double x = h * 6;
            int i = (int)x;
            double f = x - i, q = 1 - f;
            switch (i % 6)
            {
                case 0: r = 1; g = f; b = 0; break;
                case 1: r = q; g = 1; b = 0; break;
                case 2: r = 0; g = 1; b = f; break;
                case 3: r = 0; g = q; b = 1; break;
                case 4: r = f; g = 0; b = 1; break;
                default: r = 1; g = 0; b = q; break;
            }
        }

        static int To8(double x) { int v = (int)Math.Round(x * 255); return v < 0 ? 0 : v > 255 ? 255 : v; }

        public static Color At(Settings s, double t, double time)
        {
            double sp = s.Speed / 100.0, r = 0, g = 0, b = 0;
            Color c = s.Color;
            switch (s.Effect)
            {
                case Static:
                    r = c.R / 255.0; g = c.G / 255.0; b = c.B / 255.0;
                    break;
                case Rainbow:
                    {
                        double rate = 0.03 + sp * 1.0;     // rainbow revolutions per second
                        double dir = s.ReverseDirection ? -1 : 1;
                        Hsv(t * s.WaveCount - dir * time * rate, out r, out g, out b);
                        break;
                    }
                case Spectrum:
                    Hsv(time * (0.01 + sp * 0.4), out r, out g, out b);
                    break;
                case Breathing:
                    {
                        double hz = 0.08 + sp * 0.8;
                        double lv = (1 - Math.Cos(2 * Math.PI * time * hz)) / 2;
                        lv *= lv;
                        r = c.R / 255.0 * lv; g = c.G / 255.0 * lv; b = c.B / 255.0 * lv;
                        break;
                    }
            }
            double bri = s.Brightness / 100.0;
            return Color.FromArgb(To8(r * bri), To8(g * bri), To8(b * bri));
        }

        public static bool IsAnimated(int effect) { return effect == Rainbow || effect == Spectrum || effect == Breathing; }
    }

    // ------------------------------------------------------------------
    // Engine thread: keeps the OpenRGB connection alive and streams frames
    // ------------------------------------------------------------------
    class Engine
    {
        public static readonly Stopwatch Clock = Stopwatch.StartNew();
        readonly Settings s;
        public event Action<string> Status;
        public event Action DevicesChanged;
        public event Action OpenRgbMissing;   // raised once when OpenRGB is neither running nor found
        volatile bool stop, rescan = true;
        Thread thread;
        bool triedLaunch, askedToInstall;
        readonly Dictionary<int, byte[]> lastSent = new Dictionary<int, byte[]>();
        readonly Dictionary<int, double> lastSentAt = new Dictionary<int, double>();

        public Engine(Settings settings) { s = settings; }

        public void Start() { thread = new Thread(Run); thread.IsBackground = true; thread.Name = "RGB engine"; thread.Start(); }
        public void Stop() { stop = true; if (thread != null) thread.Join(2000); }
        public void Rescan() { rescan = true; }

        void Say(string msg) { Action<string> h = Status; if (h != null) h(msg); }

        void Nap(int ms) { for (int i = 0; i < ms / 50 && !stop && !rescan; i++) Thread.Sleep(50); }

        public static void Log(string msg)
        {
            try
            {
                string path = Path.Combine(Application.StartupPath, "RgbSync.log");
                if (File.Exists(path) && new FileInfo(path).Length > 512 * 1024) File.Delete(path);
                File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + msg + Environment.NewLine);
            }
            catch { }
        }

        void Run()
        {
            OpenRgbClient c = null;
            double lastScan = 0;
            string lastError = null;
            while (!stop)
            {
                try
                {
                    if (c == null)
                    {
                        c = new OpenRgbClient();
                        try { c.Connect(s.Host, s.Port); }
                        catch (Exception)
                        {
                            c.Dispose(); c = null;
                            Say(TryLaunchOpenRgb());
                            rescan = false;
                            Nap(2000);
                            continue;
                        }
                        Log("Connected to OpenRGB at " + s.Host + ":" + s.Port + " (protocol " + c.Protocol + ")");
                        rescan = true;
                        lastError = null;
                    }

                    double now = Clock.Elapsed.TotalSeconds;
                    bool noDevices;
                    lock (s) noDevices = !s.Devices.Any(d => d.Index >= 0);
                    if (rescan || c.DeviceListChanged || (noDevices && now - lastScan > 3))
                    {
                        rescan = false;
                        c.DeviceListChanged = false;
                        lastScan = now;
                        Say("Scanning devices…");
                        Scan(c);
                    }

                    c.Poll();
                    Render(c, Clock.Elapsed.TotalSeconds);
                }
                catch (Exception ex)
                {
                    if (ex.Message != lastError) Log("Error: " + ex);
                    lastError = ex.Message;
                    Say("Lost connection to OpenRGB (" + ex.Message + "). Retrying…");
                    if (c != null) c.Dispose();
                    c = null;
                    MarkAllMissing();
                    Nap(2000);
                    continue;
                }
                Thread.Sleep(Effects.IsAnimated(s.Effect) ? 33 : 100);
            }
            if (c != null) c.Dispose();
        }

        string TryLaunchOpenRgb()
        {
            bool running = Process.GetProcessesByName("OpenRGB").Length > 0;
#if SCREENSHOT_TEST
            running = false;
#endif
            if (running)
                return "OpenRGB is open but its SDK server is off. In OpenRGB: SDK Server tab → Start Server.";
            if (triedLaunch)
                return "Waiting for OpenRGB to start its SDK server…";
            triedLaunch = true;
            List<string> candidates = new List<string> {
                // a portable OpenRGB folder placed next to RgbSync.exe comes first
                Path.Combine(Application.StartupPath, "OpenRGB\\OpenRGB.exe"),
                Path.Combine(Application.StartupPath, "OpenRGB.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OpenRGB\\OpenRGB.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "OpenRGB\\OpenRGB.exe"),
            };
            candidates.AddRange(InstalledOpenRgbPaths());
#if SCREENSHOT_TEST
            candidates.Clear();   // test build: behave as if OpenRGB is not on this PC
#endif
            string exe = candidates.FirstOrDefault(File.Exists);
            if (exe == null)
            {
                triedLaunch = false;   // keep checking, so a fresh install is picked up
                if (!askedToInstall)
                {
                    askedToInstall = true;
                    Action h = OpenRgbMissing; if (h != null) h();
                }
                return "OpenRGB wasn't found. Install it from openrgb.org (or keep the OpenRGB folder next to RgbSync.exe).";
            }
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(exe, "--server --startminimized");
                psi.UseShellExecute = true;
                psi.WorkingDirectory = Path.GetDirectoryName(exe);
                Process.Start(psi);
                Log("Started " + exe + " --server --startminimized");
                return "Starting OpenRGB in the background (hardware detection takes a few seconds)…";
            }
            catch (Exception ex)
            {
                Log("Could not start OpenRGB: " + ex.Message);
                return "Couldn't start OpenRGB: " + ex.Message;
            }
        }

        // Where Windows' "installed apps" list says OpenRGB lives (covers installs outside Program Files).
        static IEnumerable<string> InstalledOpenRgbPaths()
        {
            List<string> found = new List<string>();
            string[] roots = { @"Software\Microsoft\Windows\CurrentVersion\Uninstall", @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" };
            foreach (RegistryKey hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
                foreach (string root in roots)
                    try
                    {
                        using (RegistryKey k = hive.OpenSubKey(root))
                        {
                            if (k == null) continue;
                            foreach (string name in k.GetSubKeyNames())
                                using (RegistryKey app = k.OpenSubKey(name))
                                {
                                    if (app == null) continue;
                                    string display = app.GetValue("DisplayName") as string;
                                    string loc = app.GetValue("InstallLocation") as string;
                                    if (display != null && display.Trim().Equals("OpenRGB", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(loc))
                                        found.Add(Path.Combine(loc.Trim('"'), "OpenRGB.exe"));
                                }
                        }
                    }
                    catch { }
            return found;
        }

        void MarkAllMissing()
        {
            lock (s) foreach (DeviceSlot d in s.Devices) d.Index = -1;
            Action h = DevicesChanged; if (h != null) h();
        }

        void Scan(OpenRgbClient c) { Scan(c, true); }

        void Scan(OpenRgbClient c, bool applySizes)
        {
            int count = c.GetControllerCount();
            List<OrgbDevice> devs = new List<OrgbDevice>();
            for (int i = 0; i < count; i++) devs.Add(c.GetController(i));

            lock (s)
            {
                foreach (DeviceSlot slot in s.Devices) slot.Index = -1;
                HashSet<string> liveKeys = new HashSet<string>(devs.Select(d => d.Key));
                foreach (OrgbDevice d in devs)
                {
                    DeviceSlot slot = s.Devices.FirstOrDefault(x => x.Index < 0 && x.Key == d.Key)
                        // same device whose location string changed (e.g. a different USB port)
                        ?? s.Devices.FirstOrDefault(x => x.Index < 0 && x.Name == d.Name && !liveKeys.Contains(x.Key));
                    if (slot == null) { slot = new DeviceSlot(); s.Devices.Add(slot); }
                    slot.Key = d.Key; slot.Name = d.Name; slot.Index = d.Index; slot.Leds = d.LedCount; slot.Type = d.Type;
                    slot.Zones = d.Zones;
                }
            }

            // Apply the LED counts the user chose for fan/ARGB channels, then read the devices again.
            if (applySizes)
            {
                bool resized = false;
                List<KeyValuePair<DeviceSlot, OrgbDevice>> pairs;
                lock (s) pairs = devs.Select(d => new KeyValuePair<DeviceSlot, OrgbDevice>(s.Devices.First(x => x.Index == d.Index), d)).ToList();
                foreach (var pr in pairs)
                {
                    Dictionary<int, int> sizes;
                    lock (s) sizes = new Dictionary<int, int>(pr.Key.ZoneSizes);
                    foreach (var z in sizes)
                    {
                        if (z.Key >= pr.Value.Zones.Count) continue;
                        ZoneInfo zi = pr.Value.Zones[z.Key];
                        if (!zi.Resizable || zi.Count == z.Value || z.Value < zi.Min || z.Value > zi.Max) continue;
                        Log("Resizing " + pr.Value.Name + " / " + zi.Name + " from " + zi.Count + " to " + z.Value + " LEDs");
                        c.ResizeZone(pr.Value.Index, z.Key, z.Value);
                        resized = true;
                    }
                }
                if (resized)
                {
                    Thread.Sleep(300);
                    Scan(c, false);
                    return;
                }
            }
            foreach (OrgbDevice d in devs)
                if (d.LedCount > 0) c.SetCustomMode(d.Index);
            lastSent.Clear();
            lastSentAt.Clear();

            StringBuilder sb = new StringBuilder("Found " + devs.Count + " device(s):");
            foreach (OrgbDevice d in devs)
            {
                sb.Append(Environment.NewLine + "    [" + d.Index + "] " + d.Name + " — " + d.LedCount + " LEDs, type " + MainForm.TypeName(d.Type) + ", " + d.Location);
                for (int z = 0; z < d.Zones.Count; z++)
                    sb.Append(Environment.NewLine + "        zone " + z + " '" + d.Zones[z].Name + "': " + d.Zones[z].Count + " LEDs"
                        + (d.Zones[z].Resizable ? " (resizable " + d.Zones[z].Min + "–" + d.Zones[z].Max + ")" : ""));
            }
            Log(sb.ToString());

            s.Save();
            Action h = DevicesChanged; if (h != null) h();
            int leds = devs.Sum(d => d.LedCount);
            Say(devs.Count == 0
                ? "Connected to OpenRGB, but it hasn't found any devices yet…"
                : "Connected to OpenRGB — " + devs.Count + " device" + (devs.Count == 1 ? "" : "s") + ", " + leds + " LEDs.");
        }

        // Returns the enabled, connected devices in wave order.
        public static List<DeviceSlot> ActiveSlots(Settings s)
        {
            lock (s) return s.Devices.Where(d => d.Enabled && d.Index >= 0 && d.Leds > 0).ToList();
        }

        // Position along the wave (0..1) of LED i of device k.
        public static double Position(Settings s, List<DeviceSlot> active, int k, int ledsBefore, int totalLeds, int i)
        {
            DeviceSlot d = active[k];
            int li = d.Reverse ? d.Leds - 1 - i : i;
            if (s.EqualDeviceSize) return (k + (li + 0.5) / d.Leds) / active.Count;
            return (ledsBefore + li + 0.5) / totalLeds;
        }

        // When set, every device shows plain white so their tints can be matched.
        public volatile bool ShowWhite;

        // Screen colors are gamma-encoded, LEDs are linear: without this, mid values
        // (like the green in an azure blue) come out far too strong on the LEDs.
        static byte Correct(byte v, int gain, bool gamma)
        {
            double x = v / 255.0;
            if (gamma) x = Math.Pow(x, 2.2);
            x *= gain / 100.0;
            return (byte)Math.Round(Math.Max(0, Math.Min(1, x)) * 255);
        }

        public static readonly string[] OrderNames = { "RGB", "RBG", "GRB", "GBR", "BRG", "BGR" };

        static void Put(byte[] a, int p, int order, byte r, byte g, byte b)
        {
            switch (order)
            {
                case 1: a[p] = r; a[p + 1] = b; a[p + 2] = g; break;
                case 2: a[p] = g; a[p + 1] = r; a[p + 2] = b; break;
                case 3: a[p] = g; a[p + 1] = b; a[p + 2] = r; break;
                case 4: a[p] = b; a[p + 1] = r; a[p + 2] = g; break;
                case 5: a[p] = b; a[p + 1] = g; a[p + 2] = r; break;
                default: a[p] = r; a[p + 1] = g; a[p + 2] = b; break;
            }
        }

        // Color order for each LED of a device (LEDs are laid out zone after zone), or null if all RGB.
        int[] LedOrders(DeviceSlot d)
        {
            lock (s)
            {
                if (!d.ZoneOrder.Values.Any(o => o != 0)) return null;
                int[] orders = new int[d.Leds];
                int start = 0;
                for (int z = 0; z < d.Zones.Count && start < d.Leds; z++)
                {
                    int o;
                    if (!d.ZoneOrder.TryGetValue(z, out o)) o = 0;
                    int end = Math.Min(d.Leds, start + d.Zones[z].Count);
                    for (int i = start; i < end; i++) orders[i] = o;
                    start = end;
                }
                return orders;
            }
        }

        void Render(OpenRgbClient c, double time)
        {
            List<DeviceSlot> active = ActiveSlots(s);
            int total = active.Sum(d => d.Leds);
            int before = 0;
            bool white = ShowWhite, gamma = s.ColorCorrection;
            byte whiteLevel = (byte)Math.Round(s.Brightness * 2.55);
            for (int k = 0; k < active.Count; k++)
            {
                DeviceSlot d = active[k];
                int gr, gg, gb;
                lock (s) { gr = d.GainR; gg = d.GainG; gb = d.GainB; }
                int[] orders = LedOrders(d);
                byte[] rgb = new byte[d.Leds * 3];
                for (int i = 0; i < d.Leds; i++)
                {
                    Color col = white
                        ? Color.FromArgb(whiteLevel, whiteLevel, whiteLevel)
                        : Effects.At(s, Position(s, active, k, before, total, i), time);
                    Put(rgb, i * 3, orders == null ? 0 : orders[i],
                        Correct(col.R, gr, gamma), Correct(col.G, gg, gamma), Correct(col.B, gb, gamma));
                }
                before += d.Leds;

                byte[] prev; double at;
                bool same = lastSent.TryGetValue(d.Index, out prev) && prev.SequenceEqual(rgb);
                bool stale = !lastSentAt.TryGetValue(d.Index, out at) || time - at > 2;
                if (!same || stale)
                {
                    c.UpdateLeds(d.Index, rgb);
                    lastSent[d.Index] = rgb;
                    lastSentAt[d.Index] = time;
                }
            }
        }
    }

    // ------------------------------------------------------------------
    // UI
    // ------------------------------------------------------------------
    class PreviewPanel : Panel
    {
        public Settings S;
        public PreviewPanel() { DoubleBuffered = true; ResizeRedraw = true; }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Parent.BackColor);
            if (S == null) return;
            double time = Engine.Clock.Elapsed.TotalSeconds;
            int w = ClientSize.Width, h = ClientSize.Height;
            const int step = 3;
            for (int x = 0; x < w; x += step)
                using (SolidBrush br = new SolidBrush(Effects.At(S, (x + step / 2.0) / w, time)))
                    g.FillRectangle(br, x, 0, step, h);

            // device boundaries, so you can see which part of the wave each device gets
            List<DeviceSlot> active = Engine.ActiveSlots(S);
            int total = active.Sum(d => d.Leds), before = 0;
            using (Pen pen = new Pen(Parent.BackColor, 2))
                for (int k = 0; k < active.Count - 1; k++)
                {
                    before += active[k].Leds;
                    double t = S.EqualDeviceSize ? (k + 1.0) / active.Count : (double)before / total;
                    int x = (int)(t * w);
                    g.DrawLine(pen, x, 0, x, h);
                }
        }
    }

    class MainForm : Form
    {
        static readonly Color Bg = Color.FromArgb(27, 40, 56);          // dark navy
        static readonly Color Panel2 = Color.FromArgb(22, 32, 45);      // inset panels
        static readonly Color HeaderBg = Color.FromArgb(23, 26, 33);    // top bar
        static readonly Color BtnBg = Color.FromArgb(42, 71, 94);       // blue-tinted button
        static readonly Color Green = Color.FromArgb(91, 140, 26);      // primary action
        static readonly Color GreenHover = Color.FromArgb(117, 176, 34);
        static readonly Color Fg = Color.FromArgb(199, 213, 224);
        static readonly Color Dim = Color.FromArgb(143, 152, 160);
        static readonly Color Accent = Color.FromArgb(103, 193, 245);

        static readonly string[] TypeNames = {
            "Motherboard", "RAM", "GPU", "Cooler", "LED strip", "Keyboard", "Mouse", "Mousemat", "Headset",
            "Headset stand", "Gamepad", "Light", "Speaker", "Virtual", "Storage", "Case", "Microphone",
            "Accessory", "Keypad" };
        public static string TypeName(int t) { return t >= 0 && t < TypeNames.Length ? TypeNames[t] : "Other"; }

        readonly Settings s;
        readonly Engine engine;
        readonly bool startHidden;
        Label status;
        PreviewPanel preview;
        ComboBox effectBox;
        Button colorBtn;
        TrackBar briBar, speedBar, waveBar;
        Label briVal, speedVal, waveVal;
        CheckBox revBox, equalBox, autostartBox;
        ListView list;
        NotifyIcon tray;
        bool populating;

        public MainForm(Settings settings, bool hidden)
        {
            s = settings;
            startHidden = hidden;
            engine = new Engine(s);

            SuspendLayout();
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "RGB Sync " + Program.Version;
            Icon = Program.AppIcon;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(600, 716);
            BackColor = Bg;
            ForeColor = Fg;
            Font = new Font("Segoe UI", 9F);

            Label title = Lbl("RGB SYNC", 20, 12, 300);
            title.Font = new Font("Segoe UI Semibold", 16F);
            title.ForeColor = Color.White;
            title.Height = 34;
            status = Lbl("Starting…", 22, 46, 560);
            status.ForeColor = Dim;

            preview = new PreviewPanel { S = s, Location = new Point(22, 86), Size = new Size(556, 30) };
            Controls.Add(preview);

            Field("Effect", 22, 136);
            effectBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(110, 132), Width = 200, FlatStyle = FlatStyle.Flat, BackColor = Panel2, ForeColor = Fg };
            effectBox.Items.AddRange(Effects.Names);
            effectBox.SelectedIndex = s.Effect;
            effectBox.SelectedIndexChanged += delegate { s.Effect = effectBox.SelectedIndex; UpdateEnabled(); s.Save(); };
            Controls.Add(effectBox);

            Field("Color", 22, 174);
            colorBtn = FlatButton("", 110, 168, 56, 30);
            colorBtn.BackColor = colorBtn.FlatAppearance.MouseOverBackColor = s.Color;
            colorBtn.FlatAppearance.BorderSize = 1;
            colorBtn.FlatAppearance.BorderColor = Panel2;
            colorBtn.Click += delegate
            {
                using (ColorDialog dlg = new ColorDialog { Color = s.Color, FullOpen = true })
                    if (dlg.ShowDialog(this) == DialogResult.OK) SetColor(dlg.Color);
            };
            Color[] presets = {
                Color.FromArgb(255, 0, 0), Color.FromArgb(255, 80, 0), Color.FromArgb(255, 200, 0), Color.FromArgb(0, 255, 40),
                Color.FromArgb(0, 255, 220), Color.FromArgb(0, 0, 255), Color.FromArgb(130, 0, 255), Color.FromArgb(255, 0, 160),
                Color.FromArgb(255, 255, 255) };
            for (int i = 0; i < presets.Length; i++)
            {
                Color pc = presets[i];
                Button b = FlatButton("", 180 + i * 30, 172, 22, 22);
                b.BackColor = pc;
                b.FlatAppearance.MouseOverBackColor = pc;
                b.FlatAppearance.BorderSize = 1;
                b.FlatAppearance.BorderColor = Panel2;
                b.Click += delegate { SetColor(pc); };
            }

            briBar = Slider("Brightness", 214, 0, 100, s.Brightness, out briVal);
            briBar.ValueChanged += delegate { s.Brightness = briBar.Value; briVal.Text = s.Brightness + "%"; s.Save(); };
            briVal.Text = s.Brightness + "%";
            speedBar = Slider("Speed", 252, 1, 100, s.Speed, out speedVal);
            speedBar.ValueChanged += delegate { s.Speed = speedBar.Value; speedVal.Text = s.Speed.ToString(); s.Save(); };
            speedVal.Text = s.Speed.ToString();
            waveBar = Slider("Rainbows", 290, 1, 6, s.WaveCount, out waveVal);
            waveBar.ValueChanged += delegate { s.WaveCount = waveBar.Value; waveVal.Text = "× " + s.WaveCount; s.Save(); };
            waveVal.Text = "× " + s.WaveCount;

            revBox = Check("Reverse wave direction", 110, 328, s.ReverseDirection);
            revBox.CheckedChanged += delegate { s.ReverseDirection = revBox.Checked; s.Save(); };
            equalBox = Check("Give each device an equal share of the wave", 290, 328, s.EqualDeviceSize);
            equalBox.CheckedChanged += delegate { s.EqualDeviceSize = equalBox.Checked; s.Save(); };

            Label devTitle = Lbl("DEVICES", 22, 370, 200);
            devTitle.Font = new Font("Segoe UI Semibold", 10F);
            devTitle.ForeColor = Color.White;
            Label devHint = Lbl("Order the list the way the devices sit around your case — the wave travels top to bottom. Untick a device to leave it alone.", 22, 396, 556);
            devHint.ForeColor = Dim;
            devHint.Height = 36;

            list = new ListView
            {
                View = View.Details, CheckBoxes = true, FullRowSelect = true, HideSelection = false, MultiSelect = false,
                HeaderStyle = ColumnHeaderStyle.Nonclickable, BorderStyle = BorderStyle.None,
                BackColor = Panel2, ForeColor = Fg, Location = new Point(22, 436), Size = new Size(440, 230), OwnerDraw = true
            };
            list.Columns.Add("Device", 230);
            list.Columns.Add("Type", 90);
            list.Columns.Add("LEDs", 45);
            list.Columns.Add("Direction", 70);
            list.DrawColumnHeader += (o, e) =>
            {
                using (SolidBrush br = new SolidBrush(HeaderBg)) e.Graphics.FillRectangle(br, e.Bounds);
                TextRenderer.DrawText(e.Graphics, e.Header.Text, list.Font, new Rectangle(e.Bounds.X + 4, e.Bounds.Y, e.Bounds.Width - 4, e.Bounds.Height), Dim, TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
            };
            list.DrawItem += (o, e) => { e.DrawDefault = true; };
            list.DrawSubItem += (o, e) => { e.DrawDefault = true; };
            list.ItemChecked += (o, e) =>
            {
                if (populating) return;
                DeviceSlot slot = (DeviceSlot)e.Item.Tag;
                lock (s) slot.Enabled = e.Item.Checked;
                s.Save();
            };
            Controls.Add(list);

            FlatButton("▲  Move up", 474, 436, 104, 30).Click += delegate { MoveSelected(-1); };
            FlatButton("▼  Move down", 474, 470, 104, 30).Click += delegate { MoveSelected(1); };
            FlatButton("⇄  Flip device", 474, 504, 104, 30).Click += delegate { Flip(); };
            FlatButton("◐  Calibrate…", 474, 538, 104, 30).Click += delegate { Calibrate(); };
            FlatButton("#  LED setup…", 474, 572, 104, 30).Click += delegate { EditLedCounts(); };
            FlatButton("↻  Rescan", 474, 606, 104, 30).Click += delegate { engine.Rescan(); };
            FlatButton("Forget missing", 474, 640, 104, 26).Click += delegate { ForgetMissing(); };

            autostartBox = Check("Start with Windows (in the tray)", 22, 682, IsAutostart());
            autostartBox.CheckedChanged += delegate { SetAutostart(autostartBox.Checked); };
            CheckBox gammaBox = Check("Color correction (match LEDs to screen colors)", 260, 682, s.ColorCorrection);
            gammaBox.CheckedChanged += delegate { s.ColorCorrection = gammaBox.Checked; s.Save(); };

            tray = new NotifyIcon { Icon = Program.AppIcon, Text = "RGB Sync", Visible = true };
            ContextMenu menu = new ContextMenu();
            menu.MenuItems.Add("Open", delegate { ShowFromTray(); });
            menu.MenuItems.Add("-");
            menu.MenuItems.Add("Exit", delegate { Close(); });
            tray.ContextMenu = menu;
            tray.DoubleClick += delegate { ShowFromTray(); };

            System.Windows.Forms.Timer anim = new System.Windows.Forms.Timer { Interval = 33 };
            anim.Tick += delegate { if (Visible && WindowState != FormWindowState.Minimized) preview.Invalidate(); };
            anim.Start();

            ResumeLayout(false);

            engine.Status += msg => Ui(delegate { status.Text = msg; tray.Text = Truncate("RGB Sync — " + msg, 63); });
            engine.DevicesChanged += () => Ui(RefreshList);
            engine.OpenRgbMissing += () => Ui(OfferOpenRgbInstall);
            RefreshList();
            UpdateEnabled();
            ActiveControl = list;   // no bright selection highlight on the effect box at startup

            if (startHidden) { WindowState = FormWindowState.Minimized; ShowInTaskbar = false; }
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            engine.Start();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (startHidden) Hide();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (WindowState == FormWindowState.Minimized && Visible)
            {
                Hide();
                tray.ShowBalloonTip(2000, "RGB Sync", "Still running in the tray.", ToolTipIcon.None);
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            engine.Stop();
            s.Save();
            tray.Visible = false;
            base.OnFormClosing(e);
        }

        void ShowFromTray()
        {
            ShowInTaskbar = true;
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
        }

        void Ui(MethodInvoker a)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(a); } catch (InvalidOperationException) { }
        }

        static string Truncate(string t, int n) { return t.Length <= n ? t : t.Substring(0, n - 1) + "…"; }

        void SetColor(Color c)
        {
            s.Color = Color.FromArgb(c.R, c.G, c.B);
            colorBtn.BackColor = colorBtn.FlatAppearance.MouseOverBackColor = s.Color;
            if (s.Effect != Effects.Static && s.Effect != Effects.Breathing) effectBox.SelectedIndex = Effects.Static;
            s.Save();
        }

        void UpdateEnabled()
        {
            int e = s.Effect;
            colorBtn.Enabled = e == Effects.Static || e == Effects.Breathing;
            speedBar.Enabled = Effects.IsAnimated(e);
            waveBar.Enabled = revBox.Enabled = e == Effects.Rainbow;
        }

        void RefreshList()
        {
            populating = true;
            int sel = list.SelectedIndices.Count > 0 ? list.SelectedIndices[0] : -1;
            list.BeginUpdate();
            list.Items.Clear();
            lock (s)
                foreach (DeviceSlot d in s.Devices)
                {
                    bool live = d.Index >= 0;
                    ListViewItem it = new ListViewItem(live ? d.Name : d.Name + "  (not connected)");
                    it.Checked = d.Enabled;
                    it.Tag = d;
                    it.SubItems.Add(live ? TypeName(d.Type) : "");
                    it.SubItems.Add(live ? d.Leds.ToString() : "");
                    it.SubItems.Add(d.Reverse ? "Reversed" : "Normal");
                    if (!live) it.ForeColor = Dim;
                    list.Items.Add(it);
                }
            if (sel >= 0 && sel < list.Items.Count) list.Items[sel].Selected = true;
            list.EndUpdate();
            populating = false;
        }

        void MoveSelected(int delta)
        {
            if (list.SelectedIndices.Count == 0) return;
            int i = list.SelectedIndices[0], j = i + delta;
            lock (s)
            {
                if (j < 0 || j >= s.Devices.Count) return;
                DeviceSlot t = s.Devices[i]; s.Devices[i] = s.Devices[j]; s.Devices[j] = t;
            }
            list.Items[i].Selected = false;
            RefreshList();
            list.Items[j].Selected = true;
            list.Items[j].EnsureVisible();
            list.Focus();
            s.Save();
        }

        void Flip()
        {
            if (list.SelectedIndices.Count == 0) return;
            DeviceSlot d = (DeviceSlot)list.SelectedItems[0].Tag;
            lock (s) d.Reverse = !d.Reverse;
            RefreshList();
            s.Save();
        }

        void Calibrate()
        {
            if (list.SelectedItems.Count == 0)
            {
                MessageBox.Show(this, "Select a device in the list first.", "Calibrate");
                return;
            }
            DeviceSlot d = (DeviceSlot)list.SelectedItems[0].Tag;
            using (Form f = new Form())
            {
                f.AutoScaleDimensions = new SizeF(96F, 96F);
                f.AutoScaleMode = AutoScaleMode.Dpi;
                f.Text = "Calibrate — " + d.Name;
                f.Icon = Program.AppIcon;
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.MaximizeBox = f.MinimizeBox = false;
                f.ShowInTaskbar = false;
                f.StartPosition = FormStartPosition.CenterParent;
                f.ClientSize = new Size(440, 268);
                f.BackColor = Bg; f.ForeColor = Fg; f.Font = Font;

                Label hint = new Label
                {
                    Text = "All devices are showing white. Lower the channel that's too strong on this device "
                         + "(usually green or blue) until its white matches your other devices.",
                    Location = new Point(16, 12), Size = new Size(408, 52), ForeColor = Dim
                };
                f.Controls.Add(hint);

                string[] names = { "Red", "Green", "Blue" };
                Color[] tints = { Color.FromArgb(255, 90, 90), Color.FromArgb(90, 230, 110), Color.FromArgb(100, 150, 255) };
                TrackBar[] bars = new TrackBar[3];
                for (int i = 0; i < 3; i++)
                {
                    int ch = i;
                    f.Controls.Add(new Label { Text = names[i], Location = new Point(16, 76 + i * 40), Size = new Size(60, 22), ForeColor = tints[i] });
                    Label val = new Label { Location = new Point(380, 76 + i * 40), Size = new Size(50, 22) };
                    f.Controls.Add(val);
                    int start;
                    lock (s) start = ch == 0 ? d.GainR : ch == 1 ? d.GainG : d.GainB;
                    TrackBar t = new TrackBar
                    {
                        Minimum = 0, Maximum = 100, Value = start, TickStyle = TickStyle.None, AutoSize = false,
                        Location = new Point(76, 72 + i * 40), Size = new Size(300, 30), BackColor = Bg
                    };
                    val.Text = start + "%";
                    t.ValueChanged += delegate
                    {
                        lock (s) { if (ch == 0) d.GainR = t.Value; else if (ch == 1) d.GainG = t.Value; else d.GainB = t.Value; }
                        val.Text = t.Value + "%";
                    };
                    bars[i] = t;
                    f.Controls.Add(t);
                }

                CheckBox whiteBox = new CheckBox { Text = "Show white on every device", Checked = true, AutoSize = true, Location = new Point(16, 196), FlatStyle = FlatStyle.Flat };
                whiteBox.CheckedChanged += delegate { engine.ShowWhite = whiteBox.Checked; };
                f.Controls.Add(whiteBox);

                Button reset = new Button { Text = "Reset", Location = new Point(250, 226), Size = new Size(84, 30) };
                StyleButton(reset, false);
                reset.Click += delegate { foreach (TrackBar t in bars) t.Value = 100; };
                Button done = new Button { Text = "Done", Location = new Point(340, 226), Size = new Size(84, 30), DialogResult = DialogResult.OK };
                StyleButton(done, true);
                f.Controls.Add(reset);
                f.Controls.Add(done);
                f.AcceptButton = done;

                engine.ShowWhite = true;
                try { f.ShowDialog(this); }
                finally { engine.ShowWhite = false; }
            }
            s.Save();
        }

        void EditLedCounts()
        {
            if (list.SelectedItems.Count == 0)
            {
                MessageBox.Show(this, "Select a device in the list first.", "LED count");
                return;
            }
            DeviceSlot d = (DeviceSlot)list.SelectedItems[0].Tag;
            List<ZoneInfo> zones;
            lock (s) zones = d.Zones;
            if (d.Index < 0 || zones.Count == 0)
            {
                MessageBox.Show(this, "That device isn't connected right now.", "LED count");
                return;
            }

            using (Form f = new Form())
            {
                f.AutoScaleDimensions = new SizeF(96F, 96F);
                f.AutoScaleMode = AutoScaleMode.Dpi;
                f.Text = "LED setup — " + d.Name;
                f.Icon = Program.AppIcon;
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.MaximizeBox = f.MinimizeBox = false;
                f.ShowInTaskbar = false;
                f.StartPosition = FormStartPosition.CenterParent;
                f.BackColor = Bg; f.ForeColor = Fg; f.Font = Font;

                Label hint = new Label
                {
                    Text = "Fan and ARGB channels can't detect what's plugged in, so enter the total number of LEDs "
                         + "on each channel (all fans chained on it added together).\n\n"
                         + "Corsair fans, per fan:  SP Elite = 8,  LL = 16,  QL = 34,  HD = 12,  ML Pro = 4.\n"
                         + "Not sure? Set it high, see which LEDs light up, then lower it until none are left over.\n\n"
                         + "Color order: if red and green look swapped on something (red shows green), set it to GRB.",
                    Location = new Point(16, 12), Size = new Size(428, 136), ForeColor = Dim
                };
                f.Controls.Add(hint);

                int y = 154;
                f.Controls.Add(new Label { Text = "LEDs", Location = new Point(214, y), Size = new Size(80, 20), ForeColor = Dim });
                f.Controls.Add(new Label { Text = "Color order", Location = new Point(304, y), Size = new Size(120, 20), ForeColor = Dim });
                y += 24;
                Dictionary<int, NumericUpDown> inputs = new Dictionary<int, NumericUpDown>();
                Dictionary<int, ComboBox> orderInputs = new Dictionary<int, ComboBox>();
                for (int z = 0; z < zones.Count; z++)
                {
                    ZoneInfo zi = zones[z];
                    f.Controls.Add(new Label { Text = zi.Name, Location = new Point(16, y + 3), Size = new Size(194, 22), AutoEllipsis = true });
                    if (zi.Resizable)
                    {
                        NumericUpDown n = new NumericUpDown
                        {
                            Minimum = zi.Min, Maximum = zi.Max, Value = Math.Max(zi.Min, Math.Min(zi.Max, zi.Count)),
                            Location = new Point(214, y), Width = 76, BackColor = Panel2, ForeColor = Fg, BorderStyle = BorderStyle.FixedSingle
                        };
                        inputs[z] = n;
                        f.Controls.Add(n);
                    }
                    else
                        f.Controls.Add(new Label { Text = zi.Count + " (fixed)", Location = new Point(214, y + 3), Size = new Size(84, 22), ForeColor = Dim });

                    ComboBox oc = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(304, y), Width = 80, FlatStyle = FlatStyle.Flat, BackColor = Panel2, ForeColor = Fg };
                    oc.Items.AddRange(Engine.OrderNames);
                    int cur;
                    lock (s) if (!d.ZoneOrder.TryGetValue(z, out cur)) cur = 0;
                    oc.SelectedIndex = cur;
                    orderInputs[z] = oc;
                    f.Controls.Add(oc);
                    y += 32;
                }

                y += 12;
                Button cancel = new Button { Text = "Cancel", Location = new Point(270, y), Size = new Size(84, 30), DialogResult = DialogResult.Cancel };
                StyleButton(cancel, false);
                Button apply = new Button { Text = "Apply", Location = new Point(360, y), Size = new Size(84, 30), DialogResult = DialogResult.OK };
                StyleButton(apply, true);
                f.Controls.Add(cancel);
                f.Controls.Add(apply);
                f.AcceptButton = apply;
                f.CancelButton = cancel;
                f.ClientSize = new Size(460, y + 44);

                if (f.ShowDialog(this) != DialogResult.OK) return;
                lock (s)
                {
                    foreach (var kv in inputs)
                        d.ZoneSizes[kv.Key] = (int)kv.Value.Value;
                    foreach (var kv in orderInputs)
                    {
                        if (kv.Value.SelectedIndex > 0) d.ZoneOrder[kv.Key] = kv.Value.SelectedIndex;
                        else d.ZoneOrder.Remove(kv.Key);
                    }
                }
            }
            s.Save();
            status.Text = "Updating LED count…";
            engine.Rescan();
        }

        // OpenRGB isn't on this PC: offer to install it with winget (Windows' package manager),
        // falling back to the download page. RGB Sync notices the new install by itself.
        void OfferOpenRgbInstall()
        {
            if (!Visible) ShowFromTray();
            DialogResult r = MessageBox.Show(this,
                "RGB Sync uses the free program OpenRGB to talk to your lights, and it isn't installed on this PC.\n\n" +
                "Install OpenRGB now?\n\nA window will show the progress, and Windows will ask you to approve the installer.",
                "Install OpenRGB", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r != DialogResult.Yes) return;

            status.Text = "Installing OpenRGB…";
            Thread t = new Thread(() =>
            {
                int code = -1;
                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo("winget", "install --id OpenRGB.OpenRGB --exact --source winget");
                    psi.UseShellExecute = true;   // visible console so the user can follow (and answer) it
                    using (Process p = Process.Start(psi)) { p.WaitForExit(); code = p.ExitCode; }
                }
                catch (Exception ex) { Engine.Log("winget could not run: " + ex.Message); }
                Engine.Log("winget install OpenRGB.OpenRGB exit code " + code);
                Ui(delegate
                {
                    if (code == 0) { status.Text = "OpenRGB installed — starting it…"; return; }
                    if (MessageBox.Show(this, "OpenRGB couldn't be installed automatically.\n\nOpen the OpenRGB download page instead?",
                            "Install OpenRGB", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                        try { Process.Start(new ProcessStartInfo("https://openrgb.org") { UseShellExecute = true }); } catch { }
                });
            });
            t.IsBackground = true;
            t.Start();
        }

        void ForgetMissing()
        {
            lock (s) s.Devices.RemoveAll(d => d.Index < 0);
            RefreshList();
            s.Save();
        }

        // ---- autostart (HKCU Run key) ----
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        static bool IsAutostart()
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
                return k != null && k.GetValue("RGB Sync") != null;
        }
        void SetAutostart(bool on)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (on) k.SetValue("RGB Sync", "\"" + Application.ExecutablePath + "\" --minimized");
                    else k.DeleteValue("RGB Sync", false);
                }
            }
            catch (Exception ex) { MessageBox.Show(this, "Couldn't change the startup setting: " + ex.Message, "RGB Sync"); }
        }

        // ---- small control helpers ----
        Label Lbl(string text, int x, int y, int w)
        {
            Label l = new Label { Text = text, Location = new Point(x, y), Size = new Size(w, 22), ForeColor = Fg, BackColor = Color.Transparent };
            Controls.Add(l);
            return l;
        }

        static void StyleButton(Button b, bool primary)
        {
            b.FlatStyle = FlatStyle.Flat;
            b.Cursor = Cursors.Hand;
            b.FlatAppearance.BorderSize = 0;
            b.BackColor = primary ? Green : BtnBg;
            b.ForeColor = primary ? Color.White : Accent;
            b.FlatAppearance.MouseOverBackColor = primary ? GreenHover : Accent;
            b.FlatAppearance.MouseDownBackColor = primary ? Green : Color.FromArgb(80, 160, 210);
            if (!primary)
            {
                b.MouseEnter += delegate { b.ForeColor = Color.White; };
                b.MouseLeave += delegate { b.ForeColor = Accent; };
            }
        }

        Label Field(string text, int x, int y)
        {
            Label l = Lbl(text.ToUpperInvariant(), x, y, 86);
            l.ForeColor = Dim;
            l.Font = new Font("Segoe UI Semibold", 8F);
            return l;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            base.OnPaintBackground(e);
            // dark top bar behind the title and status, like a launcher header
            int h = (status.Bottom + preview.Top) / 2;
            using (SolidBrush br = new SolidBrush(HeaderBg)) e.Graphics.FillRectangle(br, 0, 0, ClientSize.Width, h);
        }

        Button FlatButton(string text, int x, int y, int w, int h)
        {
            Button b = new Button { Text = text, Location = new Point(x, y), Size = new Size(w, h) };
            StyleButton(b, false);
            Controls.Add(b);
            return b;
        }

        CheckBox Check(string text, int x, int y, bool value)
        {
            CheckBox c = new CheckBox { Text = text, Location = new Point(x, y), AutoSize = true, Checked = value, ForeColor = Fg, FlatStyle = FlatStyle.Flat };
            Controls.Add(c);
            return c;
        }

        TrackBar Slider(string label, int y, int min, int max, int value, out Label valueLabel)
        {
            Field(label, 22, y + 6);
            TrackBar t = new TrackBar
            {
                Minimum = min, Maximum = max, Value = Math.Max(min, Math.Min(max, value)), TickStyle = TickStyle.None,
                AutoSize = false, Location = new Point(104, y), Size = new Size(400, 30), BackColor = Bg
            };
            Controls.Add(t);
            valueLabel = Lbl("", 512, y + 4, 66);
            return t;
        }
    }

    static class Program
    {
        public const string Version = "1.1.1";   // kept in step with the assembly attributes by release.ps1
        public static Icon AppIcon;

        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

        static Icon MakeIcon()
        {
            using (Bitmap bmp = new Bitmap(32, 32))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    for (int a = 0; a < 360; a += 10)
                    {
                        double r, gg, b;
                        Effects.Hsv(a / 360.0, out r, out gg, out b);
                        using (SolidBrush br = new SolidBrush(Color.FromArgb((int)(r * 255), (int)(gg * 255), (int)(b * 255))))
                            g.FillPie(br, 1, 1, 30, 30, a - 90, 11);
                    }
                    using (SolidBrush br = new SolidBrush(Color.FromArgb(22, 22, 26))) g.FillEllipse(br, 9, 9, 14, 14);
                }
                IntPtr h = bmp.GetHicon();
                Icon icon = (Icon)Icon.FromHandle(h).Clone();
                DestroyIcon(h);
                return icon;
            }
        }

        [STAThread]
        static void Main(string[] args)
        {
            bool created;
            using (Mutex m = new Mutex(true,
#if SCREENSHOT_TEST
                "RgbSync-screenshot-test",
#else
                "RgbSync-single-instance",
#endif
                out created))
            {
                if (!created)
                {
                    MessageBox.Show("RGB Sync is already running — look for it in the system tray.", "RGB Sync");
                    return;
                }
                try { SetProcessDPIAware(); } catch { }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                AppIcon = MakeIcon();
                bool hidden = args.Any(a => a == "--minimized");
                Application.Run(new MainForm(Settings.Load(), hidden));
            }
        }
    }
}
