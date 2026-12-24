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
[assembly: System.Reflection.AssemblyVersion("1.3.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.3.0.0")]
[assembly: System.Reflection.AssemblyInformationalVersion("1.3.0")]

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
        // Modes as OpenRGB described them, raw, so one can be sent back unchanged with UpdateMode.
        public List<string> ModeNames = new List<string>();
        public List<byte[]> ModeData = new List<byte[]>();
        public List<ModeLayout> ModeLayouts = new List<ModeLayout>();
        public int FindMode(string name) { return ModeNames.FindIndex(m => string.Equals(m, name, StringComparison.OrdinalIgnoreCase)); }
        public string Key { get { return Name + "|" + Serial + "|" + Location; } }
    }

    // Where the editable fields of a mode sit inside its raw bytes (-1 = not present).
    class ModeLayout
    {
        public int SpeedOff = -1, SpeedMin, SpeedMax;
        public int BrightOff = -1, BrightMin, BrightMax;
        public int ColorsOff = -1, ColorCount;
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
        public int Pos { get { return pos; } }
        public byte[] Slice(int from) { byte[] r = new byte[pos - from]; Buffer.BlockCopy(b, from, r, 0, r.Length); return r; }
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
        const uint RGBCONTROLLER_UPDATEMODE = 1101;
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
                int modeStart = p.Pos;
                ModeLayout ml = new ModeLayout();
                d.ModeNames.Add(p.Str());    // name
                p.I32(); p.U32();            // value, flags
                ml.SpeedMin = (int)p.U32(); ml.SpeedMax = (int)p.U32();
                if (Protocol >= 3) { ml.BrightMin = (int)p.U32(); ml.BrightMax = (int)p.U32(); }
                p.U32(); p.U32();            // colors min/max
                ml.SpeedOff = p.Pos - modeStart;
                p.U32();                     // speed
                if (Protocol >= 3) { ml.BrightOff = p.Pos - modeStart; p.U32(); }
                p.U32(); p.U32();            // direction, color mode
                int cols = p.U16();
                ml.ColorsOff = p.Pos - modeStart; ml.ColorCount = cols;
                p.Skip(cols * 4L);
                d.ModeData.Add(p.Slice(modeStart));
                d.ModeLayouts.Add(ml);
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

        // Switch a device to one of its own modes, sending the mode back as OpenRGB described it.
        public void UpdateMode(int idx, int mode, byte[] modeData)
        {
            byte[] d = new byte[8 + modeData.Length];
            BitConverter.GetBytes((uint)d.Length).CopyTo(d, 0);
            BitConverter.GetBytes(mode).CopyTo(d, 4);
            Buffer.BlockCopy(modeData, 0, d, 8, modeData.Length);
            Send((uint)idx, RGBCONTROLLER_UPDATEMODE, d);
        }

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
        // How RGB Sync drives the device: 0 = automatic, 1 = Direct (custom) mode, 2 = the device's Static mode.
        // Some controllers ignore Direct mode in some OpenRGB versions (ASRock Polychrome USB), but still take
        // per-LED colours in Static mode.
        public int DriveMode;
        public static readonly string[] DriveModeNames = { "Automatic", "Direct", "Static" };
        // A device can have its own effect and colour instead of following the main one.
        public bool Own;
        public int Effect = 1;
        public Color Color = Color.FromArgb(0, 0, 255);

        public static bool PrefersStatic(string name, string location, int type)
        {
            return type == 0 && name.StartsWith("ASRock", StringComparison.OrdinalIgnoreCase)
                && location.StartsWith("HID", StringComparison.OrdinalIgnoreCase);
        }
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
                                if (parts.Length >= 10 && int.TryParse(parts[9], out g) && g >= 0 && g < DeviceSlot.DriveModeNames.Length)
                                    d.DriveMode = g;
                                if (parts.Length >= 13)
                                {
                                    d.Own = parts[10] == "1";
                                    if (int.TryParse(parts[11], out g)) d.Effect = Clamp(g, 0, Effects.Names.Length - 1);
                                    if (int.TryParse(parts[12], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g))
                                        d.Color = Color.FromArgb((g >> 16) & 255, (g >> 8) & 255, g & 255);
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
                sb.AppendLine("color=" + Hex(Color));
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
                            + "\t" + string.Join(",", d.ZoneOrder.Select(z => z.Key + ":" + z.Value))
                            + "\t" + d.DriveMode
                            + "\t" + (d.Own ? 1 : 0) + "\t" + d.Effect + "\t" + Hex(d.Color));
                File.WriteAllText(FilePath, sb.ToString());
            }
            catch { }
        }

        static int Clamp(int v, int lo, int hi) { return v < lo ? lo : v > hi ? hi : v; }
        static string Hex(Color c) { return ((c.R << 16) | (c.G << 8) | c.B).ToString("X6"); }

        // The effect and colour a device is showing: its own, or the main ones.
        public int EffectOf(DeviceSlot d) { lock (this) return d.Own ? d.Effect : Effect; }
        public Color ColorOf(DeviceSlot d) { lock (this) return d.Own ? d.Color : Color; }
        public bool AnyAnimated()
        {
            lock (this)
                return Effects.IsAnimated(Effect) || Devices.Any(d => d.Own && d.Enabled && Effects.IsAnimated(d.Effect));
        }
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

        public static Color At(Settings s, double t, double time) { return At(s, s.Effect, s.Color, t, time); }

        public static Color At(Settings s, int effect, Color c, double t, double time)
        {
            double sp = s.Speed / 100.0, r = 0, g = 0, b = 0;
            switch (effect)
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
        // Devices driven in their Static mode: each update rewrites the mode on the controller,
        // and doing that 30 times a second makes the LEDs flicker, so they get fewer updates.
        readonly Dictionary<int, OrgbDevice> staticDriven = new Dictionary<int, OrgbDevice>();
        // Which of its own modes (and at what speed) each Static-driven device was last put in.
        readonly Dictionary<int, string> hwApplied = new Dictionary<int, string>();
        public static double StaticInterval = 0.5;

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
                Thread.Sleep(s.AnyAnimated() ? 33 : 100);
            }
            if (c != null) c.Dispose();
        }

        string TryLaunchOpenRgb()
        {
            bool running = Process.GetProcessesByName("OpenRGB").Length > 0;
#if FAKE_NO_OPENRGB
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
#if FAKE_NO_OPENRGB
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
            List<OrgbDevice> nowStatic = new List<OrgbDevice>();
            foreach (OrgbDevice d in devs)
            {
                if (d.LedCount == 0) continue;
                int drive;
                lock (s) drive = s.Devices.First(x => x.Index == d.Index).DriveMode;
                bool useStatic = drive == 2 || (drive == 0 && DeviceSlot.PrefersStatic(d.Name, d.Location, d.Type));
                int st = d.FindMode("Static");
                if (useStatic && st >= 0)
                {
                    Log("Using " + d.Name + "'s Static mode instead of Direct");
                    c.UpdateMode(d.Index, st, d.ModeData[st]);
                    nowStatic.Add(d);
                }
                else c.SetCustomMode(d.Index);
            }
            lastSent.Clear();
            lastSentAt.Clear();
            staticDriven.Clear();
            hwApplied.Clear();
            foreach (OrgbDevice d in nowStatic) { staticDriven[d.Index] = d; hwApplied[d.Index] = "Static"; }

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
                int effect = s.EffectOf(d);
                Color color = s.ColorOf(d);
                byte[] rgb = new byte[d.Leds * 3];
                for (int i = 0; i < d.Leds; i++)
                {
                    Color col = white
                        ? Color.FromArgb(whiteLevel, whiteLevel, whiteLevel)
                        : Effects.At(s, effect, color, Position(s, active, k, before, total, i), time);
                    Put(rgb, i * 3, orders == null ? 0 : orders[i],
                        Correct(col.R, gr, gamma), Correct(col.G, gg, gamma), Correct(col.B, gb, gamma));
                }
                before += d.Leds;

                OrgbDevice hw;
                bool isStatic = staticDriven.TryGetValue(d.Index, out hw);
                if (isStatic)
                {
                    // Streaming colours to a device in Static mode makes it blink on every update, so for
                    // animated effects let the device run its own matching effect, which it does smoothly.
                    string want = HardwareModeFor(hw, white ? Effects.Static : effect);
                    if (want != "Static")
                    {
                        ApplyHardwareMode(c, hw, want, color, gr, gg, gb, gamma, orders);
                        continue;
                    }
                    ApplyHardwareMode(c, hw, "Static", color, gr, gg, gb, gamma, orders);
                }

                byte[] prev; double at;
                bool same = lastSent.TryGetValue(d.Index, out prev) && prev.SequenceEqual(rgb);
                bool stale = !lastSentAt.TryGetValue(d.Index, out at) || (time - at > 2 && !isStatic);
                bool tooSoon = isStatic && lastSentAt.TryGetValue(d.Index, out at) && time - at < StaticInterval;
                if ((!same || stale) && !tooSoon)
                {
                    c.UpdateLeds(d.Index, rgb);
                    lastSent[d.Index] = rgb;
                    lastSentAt[d.Index] = time;
                }
            }
        }

        // The device's own mode that matches an effect, or "Static" when it has none.
        static string HardwareModeFor(OrgbDevice d, int effect)
        {
            string[] wanted;
            switch (effect)
            {
                case Effects.Rainbow: wanted = new[] { "Rainbow", "Rainbow Wave", "Wave", "Spectrum Cycle" }; break;
                case Effects.Spectrum: wanted = new[] { "Spectrum Cycle", "Color Cycle", "Rainbow" }; break;
                case Effects.Breathing: wanted = new[] { "Breathing" }; break;
                default: return "Static";
            }
            foreach (string w in wanted) if (d.FindMode(w) >= 0) return d.ModeNames[d.FindMode(w)];
            return "Static";
        }

        static void PutU32(byte[] a, int off, int v) { if (off >= 0 && off + 4 <= a.Length) BitConverter.GetBytes(v).CopyTo(a, off); }

        // Put a Static-driven device in one of its own modes, with RGB Sync's speed, brightness and colour.
        void ApplyHardwareMode(OpenRgbClient c, OrgbDevice d, string name, Color col, int gr, int gg, int gb, bool gamma, int[] orders)
        {
            int mi = d.FindMode(name);
            if (mi < 0) return;
            ModeLayout ml = d.ModeLayouts[mi];
            double sp = s.Speed / 100.0, bri = s.Brightness / 100.0;
            int speed = (int)Math.Round(ml.SpeedMin + (ml.SpeedMax - ml.SpeedMin) * sp);
            int bright = (int)Math.Round(ml.BrightMin + (ml.BrightMax - ml.BrightMin) * bri);
            byte r = Correct(col.R, gr, gamma), g = Correct(col.G, gg, gamma), b = Correct(col.B, gb, gamma);
            string key = name == "Static" ? "Static"
                : name + "|" + speed + "|" + bright + (name == "Breathing" ? "|" + r + "," + g + "," + b : "");
            string cur;
            if (hwApplied.TryGetValue(d.Index, out cur) && cur == key) return;

            byte[] m = (byte[])d.ModeData[mi].Clone();
            if (name != "Static")
            {
                if (ml.SpeedMin != ml.SpeedMax) PutU32(m, ml.SpeedOff, speed);
                if (ml.BrightMin != ml.BrightMax) PutU32(m, ml.BrightOff, bright);
                for (int i = 0; i < ml.ColorCount; i++)
                {
                    int o = ml.ColorsOff + i * 4;
                    m[o] = r; m[o + 1] = g; m[o + 2] = b; m[o + 3] = 0;
                }
            }
            c.UpdateMode(d.Index, mi, m);
            hwApplied[d.Index] = key;
            lastSent.Remove(d.Index);   // colours get sent again for Static / Breathing

            // Breathing and similar modes on these boards take their colour from the LEDs.
            if (name == "Breathing")
            {
                byte[] rgb = new byte[d.LedCount * 3];
                for (int i = 0; i < d.LedCount; i++)
                    Put(rgb, i * 3, orders == null || i >= orders.Length ? 0 : orders[i], (byte)Math.Round(r * bri), (byte)Math.Round(g * bri), (byte)Math.Round(b * bri));
                c.UpdateLeds(d.Index, rgb);
            }
        }
    }

    // ------------------------------------------------------------------
    // UI
    // ------------------------------------------------------------------
    // ------------------------------------------------------------------
    // Console-style controls (black background, outlined tiles, dark-red selection)
    // ------------------------------------------------------------------
    static class Theme
    {
        public static readonly Color Bg = Color.Black;
        public static readonly Color HeaderBg = Color.FromArgb(14, 14, 14);
        public static readonly Color Bar = Color.FromArgb(22, 22, 22);
        public static readonly Color Tile = Color.FromArgb(40, 40, 40);
        public static readonly Color TileOff = Color.FromArgb(16, 16, 16);
        public static readonly Color Line = Color.FromArgb(62, 62, 62);
        public static readonly Color Hover = Color.FromArgb(56, 56, 56);
        public static readonly Color Sel = Color.FromArgb(112, 22, 22);
        public static readonly Color SelHover = Color.FromArgb(142, 32, 32);
        public static readonly Color Fg = Color.FromArgb(232, 232, 232);
        public static readonly Color Dim = Color.FromArgb(130, 130, 130);

        public static bool IsLight(Color c) { return c.R * 0.3 + c.G * 0.59 + c.B * 0.11 > 150; }
    }

    // Hue/saturation wheel: red at the right, going anticlockwise through yellow, green, cyan, blue, magenta.
    class ColorWheel : Control
    {
        Bitmap cache;
        double hue, sat;
        public event Action<Color> Picked;

        public ColorWheel() { DoubleBuffered = true; ResizeRedraw = true; Cursor = Cursors.Cross; }

        public void SetColor(Color c)
        {
            double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
            double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
            sat = max <= 0 ? 0 : d / max;
            if (d > 0)
            {
                double h = max == r ? ((g - b) / d) % 6 : max == g ? (b - r) / d + 2 : (r - g) / d + 4;
                h /= 6; if (h < 0) h += 1;
                hue = h;
            }
            Invalidate();
        }

        int Diameter { get { return Math.Max(0, Math.Min(ClientSize.Width, ClientSize.Height) - 2); } }

        void Build()
        {
            int d = Diameter;
            if (d < 10 || (cache != null && cache.Width == d)) return;
            if (cache != null) cache.Dispose();
            cache = new Bitmap(d, d, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            int[] px = new int[d * d];
            double rad = d / 2.0;
            for (int y = 0; y < d; y++)
                for (int x = 0; x < d; x++)
                {
                    double dx = x + 0.5 - rad, dy = y + 0.5 - rad, dist = Math.Sqrt(dx * dx + dy * dy);
                    if (dist > rad) continue;
                    double h = Math.Atan2(-dy, dx) / (2 * Math.PI); if (h < 0) h += 1;
                    double s = dist / rad, r, g, b;
                    Effects.Hsv(h, out r, out g, out b);
                    r = 1 - s * (1 - r); g = 1 - s * (1 - g); b = 1 - s * (1 - b);
                    int a = (int)(255 * Math.Min(1, rad - dist));    // soft edge
                    px[y * d + x] = (a << 24) | ((int)(r * 255) << 16) | ((int)(g * 255) << 8) | (int)(b * 255);
                }
            var data = cache.LockBits(new Rectangle(0, 0, d, d), System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            Marshal.Copy(px, 0, data.Scan0, px.Length);
            cache.UnlockBits(data);
        }

        void Origin(out int ox, out int oy) { int d = Diameter; ox = (ClientSize.Width - d) / 2; oy = (ClientSize.Height - d) / 2; }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            Build();
            if (cache == null) return;
            int ox, oy; Origin(out ox, out oy);
            g.DrawImageUnscaled(cache, ox, oy);
            double rad = cache.Width / 2.0, ang = hue * 2 * Math.PI;
            int mx = (int)(ox + rad + Math.Cos(ang) * sat * rad), my = (int)(oy + rad - Math.Sin(ang) * sat * rad);
            int m = Math.Max(6, cache.Width / 40);
            g.DrawRectangle(Pens.Black, mx - m - 1, my - m - 1, 2 * m + 2, 2 * m + 2);
            g.DrawRectangle(Pens.White, mx - m, my - m, 2 * m, 2 * m);
        }

        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) Pick(e.Location); }
        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); if (e.Button == MouseButtons.Left) Pick(e.Location); }

        void Pick(Point p)
        {
            int d = Diameter; if (d < 10) return;
            int ox, oy; Origin(out ox, out oy);
            double rad = d / 2.0, dx = p.X - (ox + rad), dy = p.Y - (oy + rad);
            sat = Math.Min(1, Math.Sqrt(dx * dx + dy * dy) / rad);
            hue = Math.Atan2(-dy, dx) / (2 * Math.PI); if (hue < 0) hue += 1;
            Invalidate();
            double r, g, b;
            Effects.Hsv(hue, out r, out g, out b);
            r = 1 - sat * (1 - r); g = 1 - sat * (1 - g); b = 1 - sat * (1 - b);
            Action<Color> h = Picked;
            if (h != null) h(Color.FromArgb((int)Math.Round(r * 255), (int)Math.Round(g * 255), (int)Math.Round(b * 255)));
        }
    }

    // Fader: vertical = intensity-style gradient slot with arrow markers; horizontal = filled bar with caption.
    class Fader : Control
    {
        public int Minimum = 0, Maximum = 100, Step = 1;
        public bool Vertical;
        public string Caption = "";
        public Func<int, string> Format = v => v.ToString();
        public event Action ValueChanged;
        int value;

        public Fader() { DoubleBuffered = true; ResizeRedraw = true; Cursor = Cursors.Hand; }

        public int Value
        {
            get { return value; }
            set
            {
                int v = Math.Max(Minimum, Math.Min(Maximum, value));
                if (v == this.value) return;
                this.value = v;
                Invalidate();
                Action h = ValueChanged; if (h != null) h();
            }
        }

        double Fraction { get { return Maximum == Minimum ? 0 : (value - Minimum) / (double)(Maximum - Minimum); } }

        Rectangle Slot()
        {
            if (!Vertical) return new Rectangle(0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
            int bw = Math.Max(8, ClientSize.Width / 2), pad = Math.Max(6, ClientSize.Width / 8);
            return new Rectangle((ClientSize.Width - bw) / 2, pad, bw, ClientSize.Height - 2 * pad);
        }

        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            Rectangle r = Slot();
            Color fg = Enabled ? Theme.Fg : Theme.Dim;
            if (Vertical)
            {
                using (LinearGradientBrush br = new LinearGradientBrush(r, Color.White, Color.Black, 90f)) g.FillRectangle(br, r);
                using (Pen p = new Pen(Theme.Line)) g.DrawRectangle(p, r);
                int y = r.Bottom - (int)Math.Round(Fraction * r.Height);
                int a = Math.Max(4, r.Width / 4);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (SolidBrush br = new SolidBrush(fg))
                {
                    g.FillPolygon(br, new[] { new Point(r.Left - a - 2, y - a), new Point(r.Left - 2, y), new Point(r.Left - a - 2, y + a) });
                    g.FillPolygon(br, new[] { new Point(r.Right + a + 2, y - a), new Point(r.Right + 2, y), new Point(r.Right + a + 2, y + a) });
                }
            }
            else
            {
                using (SolidBrush br = new SolidBrush(Theme.Bar)) g.FillRectangle(br, r);
                int w = (int)Math.Round(Fraction * r.Width);
                using (SolidBrush br = new SolidBrush(Enabled ? Color.FromArgb(78, 78, 78) : Color.FromArgb(40, 40, 40))) g.FillRectangle(br, r.X, r.Y, w, r.Height);
                using (SolidBrush br = new SolidBrush(fg)) g.FillRectangle(br, Math.Min(r.Right - 3, r.X + w), r.Y, 3, r.Height + 1);
                using (Pen p = new Pen(Theme.Line)) g.DrawRectangle(p, r);
                TextRenderer.DrawText(g, Caption, Font, new Rectangle(r.X + 8, r.Y, r.Width / 2, r.Height), fg, TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
                TextRenderer.DrawText(g, Format(value), Font, new Rectangle(r.X, r.Y, r.Width - 10, r.Height), fg, TextFormatFlags.VerticalCenter | TextFormatFlags.Right);
            }
        }

        void SetFrom(Point p)
        {
            Rectangle r = Slot();
            double f = Vertical ? (r.Bottom - p.Y) / (double)r.Height : p.X / (double)r.Width;
            f = Math.Max(0, Math.Min(1, f));
            int v = Minimum + (int)Math.Round(f * (Maximum - Minimum) / Step) * Step;
            Value = v;
        }

        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left && Enabled) SetFrom(e.Location); }
        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); if (e.Button == MouseButtons.Left && Enabled) SetFrom(e.Location); }
        protected override void OnMouseWheel(MouseEventArgs e) { base.OnMouseWheel(e); if (Enabled) Value += e.Delta > 0 ? Step : -Step; }
    }

    // Square button with an icon on top and a caption underneath; dark red when selected.
    class IconButton : Control
    {
        public string Glyph = "", FallbackGlyph = "";
        public string Caption = "";
        public bool TextOnly;
        public Action<Graphics, Rectangle> Painter;
        bool selected, hover;
        static Font glyphFont;
        static bool glyphFontChecked;

        public IconButton() { DoubleBuffered = true; ResizeRedraw = true; Cursor = Cursors.Hand; BackColor = Theme.Bar; }

        public bool Selected { get { return selected; } set { if (selected != value) { selected = value; Invalidate(); } } }

        static Font GlyphFont
        {
            get
            {
                if (!glyphFontChecked)
                {
                    glyphFontChecked = true;
                    Font f = new Font("Segoe MDL2 Assets", 15F);
                    if (f.Name == "Segoe MDL2 Assets") glyphFont = f; else f.Dispose();
                }
                return glyphFont;
            }
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = false; Invalidate(); }
        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            bool hot = hover && Enabled;
            Color bg = selected ? (hot ? Theme.SelHover : Theme.Sel) : (hot ? Theme.Hover : BackColor);
            g.Clear(bg);
            Color fg = Enabled ? Theme.Fg : Color.FromArgb(80, 80, 80);
            Rectangle all = ClientRectangle;
            if (TextOnly)
            {
                TextRenderer.DrawText(g, Caption, Font, all, fg, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }
            int capH = Font.Height + 4;
            Rectangle icon = new Rectangle(all.X + 4, all.Y + 4, all.Width - 8, all.Height - capH - 6);
            if (Painter != null)
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                int s = Math.Min(icon.Width, icon.Height);
                Painter(g, new Rectangle(icon.X + (icon.Width - s) / 2, icon.Y + (icon.Height - s) / 2, s, s));
                g.SmoothingMode = SmoothingMode.Default;
            }
            else if (GlyphFont != null)
                TextRenderer.DrawText(g, Glyph, GlyphFont, icon, fg, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            else
                TextRenderer.DrawText(g, FallbackGlyph, new Font("Segoe UI Symbol", 15F), icon, fg, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            TextRenderer.DrawText(g, Caption, Font, new Rectangle(all.X, all.Bottom - capH - 2, all.Width, capH), fg, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }

    // Colour palette tiles for the Presets tab.
    class SwatchGrid : Control
    {
        public static readonly string[] Names = { "Red", "Orange", "Amber", "Yellow", "Lime", "Green", "Mint", "Cyan",
                                                  "Sky", "Blue", "Indigo", "Purple", "Magenta", "Pink", "Warm white", "White" };
        public static readonly Color[] Colors = {
            Color.FromArgb(255, 0, 0), Color.FromArgb(255, 80, 0), Color.FromArgb(255, 140, 0), Color.FromArgb(255, 210, 0),
            Color.FromArgb(140, 255, 0), Color.FromArgb(0, 255, 0), Color.FromArgb(0, 255, 120), Color.FromArgb(0, 255, 255),
            Color.FromArgb(0, 150, 255), Color.FromArgb(0, 0, 255), Color.FromArgb(70, 0, 255), Color.FromArgb(140, 0, 255),
            Color.FromArgb(255, 0, 255), Color.FromArgb(255, 0, 120), Color.FromArgb(255, 190, 120), Color.FromArgb(255, 255, 255) };
        public event Action<Color> Picked;
        public SwatchGrid() { DoubleBuffered = true; ResizeRedraw = true; Cursor = Cursors.Hand; }

        Rectangle Cell(int i)
        {
            int gap = 4, cw = (ClientSize.Width - gap * 3) / 4, ch = (ClientSize.Height - gap * 3) / 4;
            return new Rectangle((i % 4) * (cw + gap), (i / 4) * (ch + gap), cw, ch);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            for (int i = 0; i < Colors.Length; i++)
            {
                Rectangle r = Cell(i);
                using (SolidBrush br = new SolidBrush(Theme.Tile)) g.FillRectangle(br, r);
                int strip = Math.Max(10, r.Height / 8);
                Rectangle sw = new Rectangle(r.X + 10, r.Y + strip + 8, r.Width - 20, r.Height - strip - 40);
                using (SolidBrush br = new SolidBrush(Colors[i])) { g.FillRectangle(br, r.X, r.Y, r.Width, strip); g.FillRectangle(br, sw); }
                TextRenderer.DrawText(g, (i + 1).ToString(), Font, new Point(r.X + 2, r.Y - 1), Theme.IsLight(Colors[i]) ? Color.Black : Color.White);
                TextRenderer.DrawText(g, Names[i], Font, new Rectangle(r.X, r.Bottom - 28, r.Width, 24), Theme.Fg, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            for (int i = 0; i < Colors.Length; i++)
                if (Cell(i).Contains(e.Location)) { Action<Color> h = Picked; if (h != null) h(Colors[i]); return; }
        }
    }

    // Numbered device tiles in wave order. The strip across the top of each tile shows its LEDs live.
    class DeviceGrid : Control
    {
        public Settings S;
        public int Columns = 5, MinRows = 5;
        public DeviceSlot Selected;                                         // the tile clicked last
        public readonly HashSet<DeviceSlot> Picked = new HashSet<DeviceSlot>();  // every selected tile
        public event Action SelectionChanged, ToggleRequested;

        public bool AllPicked { get { List<DeviceSlot> all = Slots(); return all.Count > 0 && all.All(Picked.Contains); } }

        public void SelectAll(bool all)
        {
            Picked.Clear();
            if (all) foreach (DeviceSlot d in Slots()) Picked.Add(d);
            Selected = all ? Slots().FirstOrDefault() : null;
            Changed();
        }

        // Drop tiles that are no longer in the list.
        public void Prune()
        {
            List<DeviceSlot> all = Slots();
            Picked.RemoveWhere(d => !all.Contains(d));
            if (Selected != null && !Picked.Contains(Selected)) Selected = Picked.FirstOrDefault();
        }

        void Changed() { Invalidate(); Action h = SelectionChanged; if (h != null) h(); }

        public static readonly string[] EffectCaptions = { "Static", "Rainbow", "Cycle", "Breathe", "Off" };

        public DeviceGrid() { DoubleBuffered = true; ResizeRedraw = true; }

        int Rows(int count) { return Math.Max(MinRows, (count + Columns - 1) / Columns); }

        Rectangle Cell(int i, int rows)
        {
            int gap = 3, cw = (ClientSize.Width - gap * (Columns - 1)) / Columns, ch = (ClientSize.Height - gap * (rows - 1)) / rows;
            return new Rectangle((i % Columns) * (cw + gap), (i / Columns) * (ch + gap), cw, ch);
        }

        List<DeviceSlot> Slots() { lock (S) return S.Devices.ToList(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            if (S == null) return;
            List<DeviceSlot> slots = Slots();
            int rows = Rows(slots.Count);

            // what each enabled device is showing right now
            Dictionary<DeviceSlot, Color[]> live = new Dictionary<DeviceSlot, Color[]>();
            List<DeviceSlot> active = Engine.ActiveSlots(S);
            int total = active.Sum(d => d.Leds), before = 0;
            double time = Engine.Clock.Elapsed.TotalSeconds;
            for (int k = 0; k < active.Count; k++)
            {
                Color[] cols = new Color[active[k].Leds];
                                int eff = S.EffectOf(active[k]);
                Color col = S.ColorOf(active[k]);
                for (int i = 0; i < cols.Length; i++) cols[i] = Effects.At(S, eff, col, Engine.Position(S, active, k, before, total, i), time);
                live[active[k]] = cols;
                before += active[k].Leds;
            }

            using (Font small = new Font(Font.FontFamily, 7.5F))
            using (Pen line = new Pen(Theme.Line))
                for (int i = 0; i < rows * Columns; i++)
                {
                    Rectangle r = Cell(i, rows);
                    if (i >= slots.Count)
                    {
                        g.DrawRectangle(line, r.X, r.Y, r.Width - 1, r.Height - 1);
                        TextRenderer.DrawText(g, (i + 1).ToString(), small, new Point(r.X + 2, r.Y + 1), Color.FromArgb(70, 70, 70));
                        continue;
                    }
                    DeviceSlot d = slots[i];
                    bool connected = d.Index >= 0, on = connected && d.Enabled;
                    using (SolidBrush br = new SolidBrush(on ? Theme.Tile : Theme.TileOff)) g.FillRectangle(br, r);

                    int strip = Math.Max(12, r.Height / 8);
                    Color[] cols;
                    Color first = Color.FromArgb(45, 45, 45);
                    if (live.TryGetValue(d, out cols) && cols.Length > 0)
                    {
                        // physical LED order, so a flipped device shows its wave running the other way
                        for (int j = 0; j < cols.Length; j++)
                        {
                            int x0 = r.X + j * r.Width / cols.Length, x1 = r.X + (j + 1) * r.Width / cols.Length;
                            using (SolidBrush br = new SolidBrush(cols[j])) g.FillRectangle(br, x0, r.Y, Math.Max(1, x1 - x0), strip);
                        }
                        first = cols[0];
                    }
                    else using (SolidBrush br = new SolidBrush(first)) g.FillRectangle(br, r.X, r.Y, r.Width, strip);

                    TextRenderer.DrawText(g, (i + 1).ToString(), small, new Point(r.X + 2, r.Y), Theme.IsLight(first) ? Color.Black : Color.White);
                    Rectangle body = new Rectangle(r.X + 4, r.Y + strip + 2, r.Width - 8, r.Height - strip - 22);
                    TextRenderer.DrawText(g, d.Name, Font, body, on ? Theme.Fg : Theme.Dim,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis);
                    string sub = !connected ? "not connected" : !d.Enabled ? "OFF" : d.Leds + " LEDs" + (d.Reverse ? "  ⇄" : "");
                    if (d.Own && on) sub = "own " + EffectCaptions[Math.Max(0, Math.Min(EffectCaptions.Length - 1, d.Effect))] + (d.Reverse ? "  ⇄" : "");
                    TextRenderer.DrawText(g, sub, small, new Rectangle(r.X, r.Bottom - 20, r.Width, 18), !d.Enabled && connected ? Color.FromArgb(200, 70, 70) : Theme.Dim,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

                    if (Picked.Contains(d))
                        using (Pen p = new Pen(Color.White, 2)) g.DrawRectangle(p, r.X + 1, r.Y + 1, r.Width - 2, r.Height - 2);
                }
        }

        DeviceSlot HitTest(Point p)
        {
            List<DeviceSlot> slots = Slots();
            int rows = Rows(slots.Count);
            for (int i = 0; i < slots.Count; i++) if (Cell(i, rows).Contains(p)) return slots[i];
            return null;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            DeviceSlot d = HitTest(e.Location);
            bool ctrl = (ModifierKeys & (Keys.Control | Keys.Shift)) != 0;
            if (d == null)
            {
                if (ctrl) return;
                Picked.Clear(); Selected = null;
            }
            else if (ctrl)
            {
                if (Picked.Remove(d)) { if (Selected == d) Selected = Picked.FirstOrDefault(); }
                else { Picked.Add(d); Selected = d; }
            }
            else { Picked.Clear(); Picked.Add(d); Selected = d; }
            Changed();
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            if (HitTest(e.Location) != null) { Action h = ToggleRequested; if (h != null) h(); }
        }
    }

    class MainForm : Form
    {
        static readonly Color Bg = Theme.Bg;
        static readonly Color Panel2 = Theme.Tile;
        static readonly Color Fg = Theme.Fg;
        static readonly Color Dim = Theme.Dim;

        static readonly string[] TypeNames = {
            "Motherboard", "RAM", "GPU", "Cooler", "LED strip", "Keyboard", "Mouse", "Mousemat", "Headset",
            "Headset stand", "Gamepad", "Light", "Speaker", "Virtual", "Storage", "Case", "Microphone",
            "Accessory", "Keypad" };
        public static string TypeName(int t) { return t >= 0 && t < TypeNames.Length ? TypeNames[t] : "Other"; }

        readonly Settings s;
        readonly Engine engine;
        readonly bool startHidden;
        Label status, rgbLabel, colorBox, briLabel;
        ColorWheel wheel;
        SwatchGrid swatches;
        IconButton tabWheel, tabPresets;
        IconButton[] effectButtons;
        Fader briFader, speedFader, waveFader;
        CheckBox revBox, equalBox, autostartBox;
        DeviceGrid grid;
        List<IconButton> deviceTools = new List<IconButton>(), oneDeviceTools = new List<IconButton>();
        IconButton selectAllButton;
        Label editingLabel;
        Color shownColor;
        NotifyIcon tray;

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
            ClientSize = new Size(1000, 704);
            BackColor = Bg;
            ForeColor = Fg;
            Font = new Font("Segoe UI", 9F);

            // ---- top bar ----
            Label title = Lbl("RGB SYNC", 14, 8, 100);
            title.Font = new Font("Segoe UI Semibold", 11F);
            title.ForeColor = Color.White;
            status = Lbl("Starting…", 116, 10, 870);
            status.ForeColor = Dim;
            status.AutoEllipsis = true;

            // ---- colour: Wheel / Presets tabs ----
            tabWheel = Tab("Wheel", 96, 46);
            tabPresets = Tab("Presets", 248, 46);
            tabWheel.Click += delegate { ShowPicker(true); };
            tabPresets.Click += delegate { ShowPicker(false); };

            wheel = new ColorWheel { Location = new Point(16, 90), Size = new Size(400, 400), BackColor = Bg };
            wheel.Picked += c => SetColor(c, false);
            Controls.Add(wheel);
            swatches = new SwatchGrid { Location = new Point(16, 90), Size = new Size(400, 400), BackColor = Bg, Visible = false };
            swatches.Picked += c => SetColor(c, true);
            Controls.Add(swatches);

            briFader = new Fader { Vertical = true, Location = new Point(428, 84), Size = new Size(56, 410), BackColor = Bg, Value = s.Brightness };
            briFader.Value = s.Brightness;
            briFader.ValueChanged += delegate { s.Brightness = briFader.Value; briLabel.Text = s.Brightness + "%"; s.Save(); };
            Controls.Add(briFader);
            briLabel = Lbl(s.Brightness + "%", 428, 496, 56);
            briLabel.TextAlign = ContentAlignment.MiddleCenter;

            colorBox = new Label { Location = new Point(16, 504), Size = new Size(110, 18), BorderStyle = BorderStyle.None };
            Controls.Add(colorBox);
            rgbLabel = Lbl("", 134, 502, 112);
            editingLabel = Lbl("", 246, 502, 178);
            editingLabel.TextAlign = ContentAlignment.TopRight;
            editingLabel.AutoEllipsis = true;

            // ---- effects row ----
            string[] effNames = DeviceGrid.EffectCaptions;
            effectButtons = new IconButton[effNames.Length];
            for (int i = 0; i < effNames.Length; i++)
            {
                int eff = i;
                IconButton b = new IconButton { Caption = effNames[i], Location = new Point(12 + i * 95, 534), Size = new Size(93, 62) };
                b.Click += delegate { SetEffect(eff); };
                effectButtons[i] = b;
                Controls.Add(b);
            }
            effectButtons[Effects.Static].Painter = (g, r) =>
            {
                using (SolidBrush br = new SolidBrush(shownColor)) g.FillRectangle(br, r.X + 4, r.Y + 4, r.Width - 8, r.Height - 8);
                g.DrawRectangle(Pens.Gray, r.X + 4, r.Y + 4, r.Width - 8, r.Height - 8);
            };
            effectButtons[Effects.Rainbow].Painter = (g, r) =>
            {
                for (int x = 0; x < r.Width; x++)
                {
                    double t = x / (double)r.Width, rr, gg, bb;
                    Effects.Hsv(t, out rr, out gg, out bb);
                    int y = r.Y + r.Height / 2 + (int)(Math.Sin(t * Math.PI * 2) * r.Height / 4);
                    using (SolidBrush br = new SolidBrush(Color.FromArgb((int)(rr * 255), (int)(gg * 255), (int)(bb * 255))))
                        g.FillRectangle(br, r.X + x, y - 3, 1, 7);
                }
            };
            effectButtons[Effects.Spectrum].Painter = (g, r) =>
            {
                for (int a = 0; a < 360; a += 15)
                {
                    double rr, gg, bb;
                    Effects.Hsv(a / 360.0, out rr, out gg, out bb);
                    using (SolidBrush br = new SolidBrush(Color.FromArgb((int)(rr * 255), (int)(gg * 255), (int)(bb * 255))))
                        g.FillPie(br, r.X + 4, r.Y + 4, r.Width - 8, r.Height - 8, -a, 16);
                }
            };
            effectButtons[Effects.Breathing].Painter = (g, r) =>
            {
                for (int k = 3; k >= 1; k--)
                {
                    int inset = 4 + (3 - k) * r.Width / 8;
                    using (SolidBrush br = new SolidBrush(Color.FromArgb(70 * (4 - k), shownColor)))
                        g.FillEllipse(br, r.X + inset, r.Y + inset, r.Width - 2 * inset, r.Height - 2 * inset);
                }
            };
            effectButtons[Effects.Off].Glyph = "";
            effectButtons[Effects.Off].FallbackGlyph = "⏻";

            speedFader = new Fader { Caption = "SPEED", Minimum = 1, Maximum = 100, Location = new Point(12, 606), Size = new Size(472, 28), BackColor = Bg };
            speedFader.Value = s.Speed;
            speedFader.ValueChanged += delegate { s.Speed = speedFader.Value; s.Save(); };
            Controls.Add(speedFader);
            waveFader = new Fader { Caption = "RAINBOWS", Minimum = 1, Maximum = 6, Location = new Point(12, 640), Size = new Size(472, 28), BackColor = Bg, Format = v => "× " + v };
            waveFader.Value = s.WaveCount;
            waveFader.ValueChanged += delegate { s.WaveCount = waveFader.Value; s.Save(); };
            Controls.Add(waveFader);
            revBox = Check("Reverse direction", 12, 676, s.ReverseDirection);
            revBox.CheckedChanged += delegate { s.ReverseDirection = revBox.Checked; s.Save(); };
            equalBox = Check("Equal share of the wave per device", 180, 676, s.EqualDeviceSize);
            equalBox.CheckedChanged += delegate { s.EqualDeviceSize = equalBox.Checked; s.Save(); };

            // ---- devices: toolbar + tile grid ----
            selectAllButton = Tool("\uE8B3", "☑", "Select all", 0, 0);
            selectAllButton.Click += delegate { grid.SelectAll(!grid.AllPicked); };
            Tool("", "←", "Earlier", 1, 2).Click += delegate { MoveSelected(-1); };
            Tool("", "→", "Later", 2, 2).Click += delegate { MoveSelected(1); };
            Tool("", "⇄", "Flip", 3, 1).Click += delegate { Flip(); };
            Tool("", "⏻", "On / Off", 4, 1).Click += delegate { ToggleSelected(); };
            Tool("", "◐", "Calibrate", 5, 2).Click += delegate { Calibrate(); };
            Tool("", "#", "LED setup", 6, 2).Click += delegate { EditLedCounts(); };
            Tool("", "↻", "Rescan", 7, 0).Click += delegate { engine.Rescan(); };
            Tool("", "✕", "Forget", 8, 0).Click += delegate { ForgetMissing(); };

            grid = new DeviceGrid { S = s, Location = new Point(512, 116), Size = new Size(476, 500), BackColor = Bg };
            grid.SelectionChanged += delegate { UpdateTools(); ShowCurrent(); };
            grid.ToggleRequested += ToggleSelected;
            Controls.Add(grid);
            Label hint = Lbl("Click a tile, then pick an effect or colour to give that device its own (Ctrl+click picks several). Select all, then an effect, puts every device back on one effect. Double-click turns a tile on or off. Tiles are in wave order: 1 → 2 → 3 …", 512, 622, 476);
            hint.ForeColor = Dim;
            hint.Height = 48;

            autostartBox = Check("Start with Windows (in the tray)", 512, 676, IsAutostart());
            autostartBox.CheckedChanged += delegate { SetAutostart(autostartBox.Checked); };
            CheckBox gammaBox = Check("Color correction", 760, 676, s.ColorCorrection);
            gammaBox.CheckedChanged += delegate { s.ColorCorrection = gammaBox.Checked; s.Save(); };

            tray = new NotifyIcon { Icon = Program.AppIcon, Text = "RGB Sync", Visible = true };
            ContextMenu menu = new ContextMenu();
            menu.MenuItems.Add("Open", delegate { ShowFromTray(); });
            menu.MenuItems.Add("-");
            menu.MenuItems.Add("Exit", delegate { Close(); });
            tray.ContextMenu = menu;
            tray.DoubleClick += delegate { ShowFromTray(); };

            System.Windows.Forms.Timer anim = new System.Windows.Forms.Timer { Interval = 40 };
            anim.Tick += delegate { if (Visible && WindowState != FormWindowState.Minimized) grid.Invalidate(); };
            anim.Start();

            ResumeLayout(false);

            engine.Status += msg => Ui(delegate { status.Text = msg; tray.Text = Truncate("RGB Sync — " + msg, 63); });
            engine.DevicesChanged += () => Ui(RefreshList);
            engine.OpenRgbMissing += () => Ui(OfferOpenRgbInstall);
            ShowPicker(true);
            RefreshList();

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

        // ---- colour and effect ----
        void ShowPicker(bool wheelTab)
        {
            wheel.Visible = wheelTab;
            swatches.Visible = !wheelTab;
            tabWheel.Selected = wheelTab;
            tabPresets.Selected = !wheelTab;
        }

        // The devices the effect and colour controls change, or null for the main effect: that is when
        // no tile is selected (devices with their own effect keep it) or every tile is (they all rejoin it).
        List<DeviceSlot> Targets()
        {
            List<DeviceSlot> all;
            lock (s) all = s.Devices.ToList();
            List<DeviceSlot> picked = all.Where(grid.Picked.Contains).ToList();
            return picked.Count == 0 || picked.Count == all.Count ? null : picked;
        }

        static bool TakesColor(int effect) { return effect == Effects.Static || effect == Effects.Breathing; }

        // Change the main effect/colour, or the selected devices' own, then show the result.
        void Change(Action<DeviceSlot> own, Action main)
        {
            List<DeviceSlot> targets = Targets();
            lock (s)
            {
                if (targets == null)
                {
                    main();
                    if (grid.AllPicked) foreach (DeviceSlot d in s.Devices) d.Own = false;
                }
                else
                    foreach (DeviceSlot d in targets)
                    {
                        if (!d.Own) { d.Own = true; d.Effect = s.Effect; d.Color = s.Color; }
                        own(d);
                    }
            }
            ShowCurrent();
            grid.Invalidate();
            s.Save();
        }

        void SetColor(Color c, bool moveWheel)
        {
            c = Color.FromArgb(c.R, c.G, c.B);
            Change(d => { d.Color = c; if (!TakesColor(d.Effect)) d.Effect = Effects.Static; },
                   () => { s.Color = c; if (!TakesColor(s.Effect)) s.Effect = Effects.Static; });
        }

        void SetEffect(int effect)
        {
            Change(d => d.Effect = effect, () => s.Effect = effect);
        }

        // Show the effect and colour of what is selected.
        void ShowCurrent()
        {
            List<DeviceSlot> targets = Targets();
            int effect;
            if (targets == null)
            {
                lock (s) { effect = s.Effect; shownColor = s.Color; }
                int own;
                lock (s) own = s.Devices.Count(d => d.Own);
                editingLabel.Text = grid.AllPicked ? "Editing: all devices"
                    : own > 0 ? "Editing: main (" + own + " have own)" : "Editing: all devices";
            }
            else
            {
                DeviceSlot d = targets.Contains(grid.Selected) ? grid.Selected : targets[0];
                effect = s.EffectOf(d);
                shownColor = s.ColorOf(d);
                editingLabel.Text = "Editing: " + (targets.Count == 1 ? d.Name : targets.Count + " devices");
            }
            editingLabel.ForeColor = targets == null ? Dim : Color.White;
            wheel.SetColor(shownColor);
            colorBox.BackColor = shownColor;
            rgbLabel.Text = "R: " + shownColor.R + "   G: " + shownColor.G + "   B: " + shownColor.B;
            for (int i = 0; i < effectButtons.Length; i++) effectButtons[i].Selected = i == effect;
            effectButtons[Effects.Static].Invalidate();
            effectButtons[Effects.Breathing].Invalidate();
            speedFader.Enabled = Effects.IsAnimated(effect);
            waveFader.Enabled = revBox.Enabled = effect == Effects.Rainbow;
        }

        // ---- devices ----
        void RefreshList()
        {
            grid.Prune();
            grid.Invalidate();
            UpdateTools();
            ShowCurrent();
        }

        void UpdateTools()
        {
            foreach (IconButton b in deviceTools) b.Enabled = grid.Picked.Count > 0;
            foreach (IconButton b in oneDeviceTools) b.Enabled = grid.Picked.Count == 1;
            selectAllButton.Selected = grid.AllPicked;
        }

        void MoveSelected(int delta)
        {
            DeviceSlot d = grid.Selected;
            if (d == null) return;
            lock (s)
            {
                int i = s.Devices.IndexOf(d), j = i + delta;
                if (i < 0 || j < 0 || j >= s.Devices.Count) return;
                s.Devices[i] = s.Devices[j]; s.Devices[j] = d;
            }
            grid.Invalidate();
            s.Save();
        }

        void Flip()
        {
            if (grid.Picked.Count == 0) return;
            lock (s) foreach (DeviceSlot d in grid.Picked) d.Reverse = !d.Reverse;
            grid.Invalidate();
            s.Save();
        }

        void ToggleSelected()
        {
            if (grid.Picked.Count == 0) return;
            // if any picked tile is off, turn them all on; otherwise turn them all off
            lock (s)
            {
                bool on = grid.Picked.Any(d => !d.Enabled);
                foreach (DeviceSlot d in grid.Picked) d.Enabled = on;
            }
            grid.Invalidate();
            s.Save();
        }

        void Calibrate()
        {
            if (grid.Selected == null)
            {
                MessageBox.Show(this, "Click a device tile first.", "Calibrate");
                return;
            }
            DeviceSlot d = grid.Selected;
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
            if (grid.Selected == null)
            {
                MessageBox.Show(this, "Click a device tile first.", "LED count");
                return;
            }
            DeviceSlot d = grid.Selected;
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

                y += 8;
                f.Controls.Add(new Label { Text = "Control mode", Location = new Point(16, y + 3), Size = new Size(194, 22) });
                ComboBox dm = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(214, y), Width = 170, FlatStyle = FlatStyle.Flat, BackColor = Panel2, ForeColor = Fg };
                dm.Items.AddRange(DeviceSlot.DriveModeNames);
                lock (s) dm.SelectedIndex = d.DriveMode;
                f.Controls.Add(dm);
                y += 28;
                f.Controls.Add(new Label
                {
                    Text = "If this device stays dark, try Static. Automatic uses Static for ASRock motherboards, Direct for everything else.",
                    Location = new Point(16, y), Size = new Size(428, 34), ForeColor = Dim
                });
                y += 40;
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
                    d.DriveMode = dm.SelectedIndex;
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

        // Dialog buttons: dark red for the main action, dark grey otherwise.
        static void StyleButton(Button b, bool primary)
        {
            b.FlatStyle = FlatStyle.Flat;
            b.Cursor = Cursors.Hand;
            b.FlatAppearance.BorderSize = 1;
            b.FlatAppearance.BorderColor = Theme.Line;
            b.BackColor = primary ? Theme.Sel : Theme.Tile;
            b.ForeColor = Theme.Fg;
            b.FlatAppearance.MouseOverBackColor = primary ? Theme.SelHover : Theme.Hover;
            b.FlatAppearance.MouseDownBackColor = primary ? Theme.Sel : Theme.Tile;
        }

        IconButton Tab(string text, int x, int y)
        {
            IconButton t = new IconButton { TextOnly = true, Caption = text, Location = new Point(x, y), Size = new Size(150, 34), BackColor = Theme.Bar };
            Controls.Add(t);
            return t;
        }

        // needs: 0 = always usable, 1 = needs a selected tile, 2 = needs exactly one selected tile
        IconButton Tool(string glyph, string fallback, string caption, int slot, int needs)
        {
            IconButton b = new IconButton { Glyph = glyph, FallbackGlyph = fallback, Caption = caption, BackColor = Bg,
                                            Location = new Point(512 + slot * 53, 46), Size = new Size(51, 62) };
            Controls.Add(b);
            if (needs == 1) deviceTools.Add(b);
            if (needs == 2) oneDeviceTools.Add(b);
            return b;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            base.OnPaintBackground(e);
            int top = status.Bottom + 6;
            using (SolidBrush br = new SolidBrush(Theme.HeaderBg)) e.Graphics.FillRectangle(br, 0, 0, ClientSize.Width, top);
            using (Pen p = new Pen(Theme.Line))
            {
                e.Graphics.DrawLine(p, 0, top, ClientSize.Width, top);
                int x = grid.Left - (grid.Left - briFader.Right) / 2;          // divider between colour and devices
                e.Graphics.DrawLine(p, x, top, x, ClientSize.Height);
            }
            // strip behind the effect buttons
            Rectangle row = Rectangle.FromLTRB(0, effectButtons[0].Top - 4, grid.Left - (grid.Left - briFader.Right) / 2, effectButtons[0].Bottom + 4);
            using (SolidBrush br = new SolidBrush(Theme.Bar)) e.Graphics.FillRectangle(br, row);
        }

        CheckBox Check(string text, int x, int y, bool value)
        {
            CheckBox c = new CheckBox { Text = text, Location = new Point(x, y), AutoSize = true, Checked = value, ForeColor = Fg, FlatStyle = FlatStyle.Flat };
            Controls.Add(c);
            return c;
        }
    }

    static class Program
    {
        public const string Version = "1.3.0";   // kept in step with the assembly attributes by release.ps1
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
                Settings settings = Settings.Load();
#if SCREENSHOT_TEST
                // test build: show saved devices as connected, without talking to any hardware
                for (int i = 0; i < settings.Devices.Count; i++) { settings.Devices[i].Index = i; settings.Devices[i].Leds = 12 + 6 * i; settings.Devices[i].Type = i; }
#endif
                Application.Run(new MainForm(settings, hidden));
            }
        }
    }
}
