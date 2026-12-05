// osms-veyra.exe: Veyra and its capture card in OpenStreamMS sessions.
//
// A Remote Desktop session (every OpenStreamMS session) only sees its own "Remote Audio": the
// capture card's audio input isn't there, so Veyra opens the card's picture but plays no sound.
// The card's video works in any session. So:
//
//   service  Windows service, as SYSTEM in session 0, where the card's audio input is visible.
//            It serves that audio on \\.\pipe\osms-veyra-audio (WASAPI shared capture).
//   watch    Runs in a session (started by the sessionStart hook). While Veyra is open there,
//            it plays the card's audio on the session's default output ("Remote Audio"), which is
//            what Sunshine streams. One per session.
//   launch   The "Veyra" app in Moonlight: opens Veyra, plays the audio like watch (if no watcher
//            is running) and exits when Veyra closes, so the stream goes back to the app list.
//   stop     Asks this session's watcher to exit (sessionStop hook).
//   broker   The service in the foreground, for tests.
//
// Built at install time by install.ps1 with the C# compiler of the .NET Framework (C# 5), as a
// Windows app: no console window shows up in the session. The test modes log to %TEMP%.
//
// Pipe protocol, little endian:
//   client → "OSVA", int32 version (1), int32 n, n bytes UTF-8: capture device hint (may be empty)
//   server → "OSVA", int32 status (0 = ok), then
//            ok:    int32 rate, int32 channels, int32 bits, int32 float (1/0), int32 n, n bytes name
//            error: int32 n, n bytes UTF-8 message
//            then audio blocks: int32 n, n bytes of interleaved frames
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace OsmsVeyra
{
    static class Program
    {
        public const string PipeName = "osms-veyra-audio";
        public const string ServiceName = "OsmsVeyraAudio";
        public static readonly byte[] Magic = Encoding.ASCII.GetBytes("OSVA");

        [STAThread]
        static int Main(string[] args)
        {
            string mode = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            try
            {
                switch (mode)
                {
                    case "service":
                        Log.Open(Path.Combine(Config.ExtensionRoot, "logs", "service.log"));
                        ServiceBase.Run(new AudioService());
                        return 0;
                    case "broker":
                        Log.Open(args.Length > 1 ? args[1] : Path.Combine(Path.GetTempPath(), "osms-veyra-broker.log"));
                        Broker.Run(new ManualResetEvent(false));
                        return 0;
                    case "test":
                    {
                        // Diagnostics: plays the card's audio in this session for a while, Veyra or not.
                        int seconds;
                        if (args.Length < 2 || !int.TryParse(args[1], out seconds)) seconds = 15;
                        Log.Open(args.Length > 2 ? args[2] : Path.Combine(Path.GetTempPath(), "osms-veyra.log"));
                        var relay = new Relay();
                        relay.Start();
                        Thread.Sleep(seconds * 1000);
                        relay.Stop();
                        Log.Write("test: " + relay.Received + " bytes received (" + relay.Format + "), " +
                                  relay.Gaps + " gaps, " + relay.Trims + " trims, output " + relay.Output);
                        return relay.Received > 0 ? 0 : 1;
                    }
                    case "watch":
                        Log.Open(Path.Combine(Path.GetTempPath(), "osms-veyra.log"));
                        return Session.Watch(false);
                    case "launch":
                        Log.Open(Path.Combine(Path.GetTempPath(), "osms-veyra.log"));
                        return Session.Launch();
                    case "stop":
                        return Session.StopWatcher();
                    default:
                        Console.Error.WriteLine("usage: osms-veyra service|broker [log]|watch|launch|stop|test [seconds] [log]");
                        return 2;
                }
            }
            catch (Exception ex)
            {
                Log.Write("fatal: " + ex);
                return 1;
            }
        }
    }

    // ── Settings ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Optional %ProgramData%\OpenStreamMS\extensions\veyra\config.txt (key=value, # comments),
    /// editable by administrators:
    ///   device=  part of the name (or the id) of the card's audio input, when it can't be guessed
    ///   delayMs= extra delay for the audio, 0-1000, to line it up with Veyra's picture
    ///   veyra=   full path of Veyra.exe, when it isn't installed in a usual place
    /// </summary>
    static class Config
    {
        /// <summary>The extension's folder: the program runs from its bin folder.</summary>
        public static string ExtensionRoot
        {
            get { return Path.GetDirectoryName(AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)); }
        }

        public static string Get(string key)
        {
            try
            {
                string file = Path.Combine(ExtensionRoot, "config.txt");
                if (!File.Exists(file)) return "";
                foreach (string raw in File.ReadAllLines(file))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    int eq = line.IndexOf('=');
                    if (eq > 0 && string.Equals(line.Substring(0, eq).Trim(), key, StringComparison.OrdinalIgnoreCase))
                        return line.Substring(eq + 1).Trim();
                }
            }
            catch (Exception ex) { Log.Write("config.txt: " + ex.Message); }
            return "";
        }

        public static int DelayMs
        {
            get
            {
                int ms;
                return int.TryParse(Get("delayMs"), out ms) ? Math.Max(0, Math.Min(1000, ms)) : 0;
            }
        }
    }

    static class Log
    {
        static readonly object Gate = new object();
        static string _file;

        public static void Open(string file)
        {
            _file = file;
            if (file == null) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                var fi = new FileInfo(file);
                if (fi.Exists && fi.Length > 1024 * 1024) fi.Delete();
            }
            catch { }
        }

        public static void Write(string msg)
        {
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " [" +
                          Process.GetCurrentProcess().SessionId + "] " + msg;
            lock (Gate)
            {
                if (_file == null) { Console.WriteLine(line); return; }
                try { File.AppendAllText(_file, line + Environment.NewLine); } catch { }
            }
        }
    }

    // ── Service (session 0, SYSTEM) ──────────────────────────────────────────

    class AudioService : ServiceBase
    {
        readonly ManualResetEvent _stop = new ManualResetEvent(false);
        Thread _thread;

        public AudioService() { ServiceName = Program.ServiceName; CanStop = true; CanShutdown = true; }

        protected override void OnStart(string[] args)
        {
            _stop.Reset();
            _thread = new Thread(() => Broker.Run(_stop)) { IsBackground = true, Name = "broker" };
            _thread.Start();
        }

        protected override void OnStop() { Halt(); }
        protected override void OnShutdown() { Halt(); }

        void Halt()
        {
            _stop.Set();
            Broker.Unblock();
            if (_thread != null) _thread.Join(3000);
        }
    }

    static class Broker
    {
        static volatile bool _stopping;

        public static void Run(ManualResetEvent stop)
        {
            _stopping = false;
            Log.Write("serving \\\\.\\pipe\\" + Program.PipeName);
            var security = new PipeSecurity();
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                                                      PipeAccessRights.FullControl, AccessControlType.Allow));
            // Whoever runs it (SYSTEM as a service; the broker mode for tests) creates more instances.
            security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User,
                                                      PipeAccessRights.FullControl, AccessControlType.Allow));
            // Any signed-in user may listen: the sessions use different accounts (osms-… users).
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                                                      PipeAccessRights.ReadWrite, AccessControlType.Allow));
            while (!stop.WaitOne(0))
            {
                NamedPipeServerStream pipe;
                try
                {
                    pipe = new NamedPipeServerStream(Program.PipeName, PipeDirection.InOut,
                        NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                        PipeOptions.None, 4096, 65536, security);
                }
                catch (Exception ex)
                {
                    Log.Write("cannot create the pipe: " + ex.Message);
                    if (stop.WaitOne(2000)) break;
                    continue;
                }
                try { pipe.WaitForConnection(); }
                catch (Exception ex)
                {
                    pipe.Dispose();
                    if (!stop.WaitOne(0)) Log.Write("pipe: " + ex.Message);
                    continue;
                }
                if (stop.WaitOne(0) || _stopping) { pipe.Dispose(); break; }
                var client = pipe;
                new Thread(() => Serve(client, stop)) { IsBackground = true, Name = "client" }.Start();
            }
            Log.Write("stopped");
        }

        /// <summary>Wakes the WaitForConnection of Run so it sees the stop request.</summary>
        public static void Unblock()
        {
            _stopping = true;
            try
            {
                using (var c = new NamedPipeClientStream(".", Program.PipeName, PipeDirection.InOut))
                    c.Connect(500);
            }
            catch { }
        }

        static void Serve(NamedPipeServerStream pipe, ManualResetEvent stop)
        {
            string who = "client";
            try
            {
                uint pid;
                if (Native.GetNamedPipeClientProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out pid))
                {
                    uint sid;
                    who = "pid " + pid + (Native.ProcessIdToSessionId(pid, out sid) ? ", session " + sid : "");
                }

                byte[] head = Wire.ReadExactly(pipe, 12);
                if (!Wire.HasMagic(head)) throw new IOException("bad request");
                int n = BitConverter.ToInt32(head, 8);
                if (n < 0 || n > 1024) throw new IOException("bad request");
                string hint = Encoding.UTF8.GetString(Wire.ReadExactly(pipe, n)).Trim();

                string config = Config.Get("device");
                if (config.Length > 0) hint = config;

                string error;
                Wasapi.Device dev = Wasapi.FindCaptureCard(hint, out error);
                if (dev == null)
                {
                    Log.Write(who + ": " + error);
                    Wire.SendError(pipe, error);
                    return;
                }
                using (dev)
                    Capture(pipe, dev, who, stop);
            }
            catch (IOException) { /* the session went away */ }
            catch (Exception ex) { Log.Write(who + ": " + ex.Message); }
            finally { pipe.Dispose(); }
        }

        static void Capture(NamedPipeServerStream pipe, Wasapi.Device dev, string who, ManualResetEvent stop)
        {
            using (var cap = new Wasapi.CaptureStream(dev))
            {
                var f = cap.Format;
                Wire.SendOk(pipe, f, dev.Name);
                Log.Write(who + ": playing '" + dev.Name + "' (" + f + ")");
                cap.Start();
                var block = new byte[4 + 65536];
                long sent = 0;
                try
                {
                    while (!stop.WaitOne(0))
                    {
                        int bytes = cap.Read(block, 4, block.Length - 4);
                        if (bytes < 0) { Log.Write(who + ": the capture device went away"); break; }
                        if (bytes == 0) { Thread.Sleep(3); continue; }
                        BitConverter.GetBytes(bytes).CopyTo(block, 0);
                        pipe.Write(block, 0, 4 + bytes);
                        sent += bytes;
                    }
                }
                finally
                {
                    Log.Write(who + ": done, " + (sent / Math.Max(1, f.BlockAlign) / Math.Max(1, f.Rate)) + " s sent");
                }
            }
        }
    }

    static class Wire
    {
        public static bool HasMagic(byte[] b)
        {
            return b.Length >= 4 && b[0] == Program.Magic[0] && b[1] == Program.Magic[1] &&
                   b[2] == Program.Magic[2] && b[3] == Program.Magic[3];
        }

        public static byte[] ReadExactly(Stream s, int n)
        {
            var b = new byte[n];
            int got = 0;
            while (got < n)
            {
                int r = s.Read(b, got, n - got);
                if (r <= 0) throw new IOException("closed");
                got += r;
            }
            return b;
        }

        static void Int(MemoryStream m, int v) { m.Write(BitConverter.GetBytes(v), 0, 4); }

        static void Str(MemoryStream m, string s)
        {
            byte[] b = Encoding.UTF8.GetBytes(s ?? "");
            Int(m, b.Length);
            m.Write(b, 0, b.Length);
        }

        public static void SendRequest(Stream s, string hint)
        {
            var m = new MemoryStream();
            m.Write(Program.Magic, 0, 4);
            Int(m, 1);
            Str(m, hint);
            s.Write(m.ToArray(), 0, (int)m.Length);
            s.Flush();
        }

        public static void SendOk(Stream s, Wasapi.Format f, string name)
        {
            var m = new MemoryStream();
            m.Write(Program.Magic, 0, 4);
            Int(m, 0);
            Int(m, f.Rate); Int(m, f.Channels); Int(m, f.Bits); Int(m, f.IsFloat ? 1 : 0);
            Str(m, name);
            s.Write(m.ToArray(), 0, (int)m.Length);
            s.Flush();
        }

        public static void SendError(Stream s, string message)
        {
            var m = new MemoryStream();
            m.Write(Program.Magic, 0, 4);
            Int(m, 1);
            Str(m, message);
            s.Write(m.ToArray(), 0, (int)m.Length);
            s.Flush();
        }

        public static string ReadString(Stream s)
        {
            int n = BitConverter.ToInt32(ReadExactly(s, 4), 0);
            if (n < 0 || n > 4096) throw new IOException("bad string");
            return Encoding.UTF8.GetString(ReadExactly(s, n));
        }
    }

    // ── Session side (as the session's user) ─────────────────────────────────

    static class Session
    {
        const string MutexName = "Local\\osms-veyra-audio";
        const string StopEventName = "Local\\osms-veyra-audio-stop";
        static readonly string[] VeyraProcesses = { "Veyra", "veyra_qml_ui" };

        /// <summary>The Moonlight app: open Veyra here, play its audio and wait until it closes.</summary>
        public static int Launch()
        {
            string exe = FindVeyra();
            if (exe == null)
            {
                Log.Write("Veyra.exe not found");
                Native.MessageBox(IntPtr.Zero,
                    "Veyra isn't installed for this Windows user (" + Environment.UserName + ").\n\n" +
                    "Install it from github.com/Likely7/Veyra-NRVideo while signed in as this user, " +
                    "or set veyra= in %ProgramData%\\OpenStreamMS\\extensions\\veyra\\config.txt.",
                    "Veyra", 0x10 | 0x40000);
                return 1;
            }

            int mine = Process.GetCurrentProcess().SessionId;
            foreach (string name in VeyraProcesses)
                foreach (var p in Process.GetProcessesByName(name))
                    if (p.SessionId != mine)
                        Log.Write("Veyra is also open in Windows session " + p.SessionId +
                                  ": if the card is busy there, close it to use the card here");

            if (!VeyraRunning())
            {
                Log.Write("opening " + exe);
                Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = Path.GetDirectoryName(exe), UseShellExecute = false });
            }
            return Watch(true);
        }

        /// <summary>
        /// Plays the card's audio in this session while Veyra is open. With untilVeyraCloses, returns
        /// once Veyra has closed (waiting up to 60 s for it to show up); otherwise runs until stop.
        /// </summary>
        public static int Watch(bool untilVeyraCloses)
        {
            if (Native.GetSystemMetrics(0x1000 /* SM_REMOTESESSION */) == 0)
            {
                // The PC's own desktop sees the card's audio input: Veyra plays it by itself.
                Log.Write("not a remote session: the audio isn't relayed here");
                return untilVeyraCloses ? WaitForVeyra() : 0;
            }

            bool owner;
            using (var mutex = new Mutex(true, MutexName, out owner))
            {
                if (!owner)
                {
                    // A watcher already plays the audio in this session.
                    return untilVeyraCloses ? WaitForVeyra() : 0;
                }
                using (var stop = new EventWaitHandle(false, EventResetMode.ManualReset, StopEventName))
                {
                    stop.Reset();
                    Log.Write(untilVeyraCloses ? "launch: relaying while Veyra is open" : "watching for Veyra");
                    Relay relay = null;
                    var started = Stopwatch.StartNew();
                    bool seen = false;
                    try
                    {
                        while (!stop.WaitOne(1000))
                        {
                            bool running = VeyraRunning();
                            if (running) seen = true;
                            if (running && relay == null) { relay = new Relay(); relay.Start(); }
                            else if (!running && relay != null) { relay.Stop(); relay = null; }
                            if (untilVeyraCloses && !running && (seen || started.Elapsed.TotalSeconds > 60)) break;
                        }
                    }
                    finally
                    {
                        if (relay != null) relay.Stop();
                        mutex.ReleaseMutex();
                    }
                    Log.Write("watcher done");
                }
            }
            return 0;
        }

        public static int StopWatcher()
        {
            try
            {
                using (var e = EventWaitHandle.OpenExisting(StopEventName)) e.Set();
            }
            catch (WaitHandleCannotBeOpenedException) { }
            return 0;
        }

        static int WaitForVeyra()
        {
            var started = Stopwatch.StartNew();
            bool seen = false;
            while (true)
            {
                bool running = VeyraRunning();
                if (running) seen = true;
                if (!running && (seen || started.Elapsed.TotalSeconds > 60)) return 0;
                Thread.Sleep(1000);
            }
        }

        public static bool VeyraRunning()
        {
            int mine = Process.GetCurrentProcess().SessionId;
            foreach (string name in VeyraProcesses)
                foreach (var p in Process.GetProcessesByName(name))
                    if (p.SessionId == mine) return true;
            return false;
        }

        /// <summary>Veyra.exe of this user: config.txt, then the usual install folders (newest first).</summary>
        static string FindVeyra()
        {
            string configured = Config.Get("veyra");
            if (configured.Length > 0 && File.Exists(configured)) return configured;

            var roots = new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetEnvironmentVariable("ProgramFiles(x86)") ?? "",
            };
            string best = null;
            DateTime bestTime = DateTime.MinValue;
            foreach (string root in roots)
            {
                if (root.Length == 0 || !Directory.Exists(root)) continue;
                string[] dirs;
                try { dirs = Directory.GetDirectories(root, "Veyra*"); } catch { continue; }
                foreach (string dir in dirs)
                {
                    string exe = Path.Combine(dir, "Veyra.exe");
                    if (!File.Exists(exe)) continue;
                    DateTime t = File.GetLastWriteTimeUtc(exe);
                    if (t > bestTime) { best = exe; bestTime = t; }
                }
            }
            return best;
        }

        /// <summary>
        /// The capture device Veyra uses ("captureDeviceName" in its preferences), as a hint for
        /// the service: USB cards name their audio input after it, e.g. "Digital Audio (UGREEN 25773)".
        /// </summary>
        public static string CaptureDeviceHint()
        {
            try
            {
                int mine = Process.GetCurrentProcess().SessionId;
                foreach (string name in VeyraProcesses)
                    foreach (var p in Process.GetProcessesByName(name))
                    {
                        if (p.SessionId != mine) continue;
                        string exe = Native.ImagePath(p.Id);
                        if (exe == null) continue;
                        string hint = HintFromInstall(Path.GetDirectoryName(exe));
                        if (hint.Length > 0) return hint;
                    }
            }
            catch (Exception ex) { Log.Write("preferences: " + ex.Message); }
            return "";
        }

        static string HintFromInstall(string dir)
        {
            // Walk up from the running exe (…\versions\2.2.3) to the install folder.
            for (int i = 0; i < 4 && dir != null; i++, dir = Path.GetDirectoryName(dir))
            {
                string local = Path.Combine(dir, "runtime_local");
                if (!Directory.Exists(local)) continue;
                string newest = null;
                DateTime t = DateTime.MinValue;
                foreach (string f in Directory.GetFiles(local, "qml-preferences*.json", SearchOption.AllDirectories))
                {
                    DateTime w = File.GetLastWriteTimeUtc(f);
                    if (w > t) { newest = f; t = w; }
                }
                if (newest == null) return "";
                var m = Regex.Match(File.ReadAllText(newest), "\"captureDeviceName\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
                return m.Success ? Regex.Unescape(m.Groups[1].Value) : "";
            }
            return "";
        }
    }

    /// <summary>Pulls the card's audio from the service and plays it on this session's default output.</summary>
    class Relay
    {
        readonly ManualResetEvent _stop = new ManualResetEvent(false);
        Thread _thread;
        volatile NamedPipeClientStream _pipe;

        // For the test mode.
        public long Received;
        public int Gaps, Trims;
        public string Format = "-", Output = "-";

        public void Start()
        {
            _thread = new Thread(Run) { IsBackground = true, Name = "relay" };
            _thread.Start();
        }

        public void Stop()
        {
            _stop.Set();
            var p = _pipe;
            if (p != null) try { p.Dispose(); } catch { }
            if (_thread != null) _thread.Join(3000);
        }

        void Run()
        {
            string lastError = null;
            while (!_stop.WaitOne(0))
            {
                string error = null;
                try { error = Once(); }
                catch (Exception ex) { error = ex.Message; }
                if (_stop.WaitOne(0)) break;
                if (error != null && error != lastError) Log.Write(error);
                lastError = error;
                _stop.WaitOne(2000);
            }
        }

        /// <summary>One connection to the service. Returns why it ended.</summary>
        string Once()
        {
            string hint = Session.CaptureDeviceHint();
            using (var pipe = new NamedPipeClientStream(".", Program.PipeName, PipeDirection.InOut))
            {
                try { pipe.Connect(2000); }
                catch (System.TimeoutException) { return "the OsmsVeyraAudio service isn't answering (is the extension installed and enabled?)"; }
                _pipe = pipe;
                try
                {
                    Wire.SendRequest(pipe, hint);
                    byte[] head = Wire.ReadExactly(pipe, 8);
                    if (!Wire.HasMagic(head)) return "the service answered something else";
                    if (BitConverter.ToInt32(head, 4) != 0) return "service: " + Wire.ReadString(pipe);
                    byte[] fb = Wire.ReadExactly(pipe, 16);
                    var f = new Wasapi.Format(BitConverter.ToInt32(fb, 0), BitConverter.ToInt32(fb, 4),
                                              BitConverter.ToInt32(fb, 8), BitConverter.ToInt32(fb, 12) != 0);
                    string name = Wire.ReadString(pipe);
                    if (f.Rate < 8000 || f.Rate > 384000 || f.Channels < 1 || f.Channels > 16 || f.Bits % 8 != 0 || f.Bits == 0)
                        return "bad format from the service";
                    return Play(pipe, f, name);
                }
                finally { _pipe = null; }
            }
        }

        string Play(Stream pipe, Wasapi.Format f, string name)
        {
            int delay = Config.DelayMs;
            Format = name + ", " + f;
            var ring = new Ring(f.BlockAlign * f.Rate * 2);
            var ended = new Flag();
            var reader = new Thread(() =>
            {
                try
                {
                    var buf = new byte[65536];
                    while (true)
                    {
                        int n = BitConverter.ToInt32(Wire.ReadExactly(pipe, 4), 0);
                        if (n <= 0 || n > buf.Length) break;
                        int got = 0;
                        while (got < n)
                        {
                            int r = pipe.Read(buf, got, n - got);
                            if (r <= 0) throw new IOException("closed");
                            got += r;
                        }
                        ring.Write(buf, 0, n);
                        Interlocked.Add(ref Received, n);
                    }
                }
                catch { }
                ended.Set = true;
            }) { IsBackground = true, Name = "pipe" };
            reader.Start();

            Native.timeBeginPeriod(1);
            try
            {
                while (!_stop.WaitOne(0) && !ended.Set)
                {
                    string why = Render(f, ring, delay, ended);
                    if (why != null)
                    {
                        // Usually the session's "Remote Audio" was replaced (the session reconnected).
                        Log.Write("output: " + why);
                        if (_stop.WaitOne(500)) break;
                    }
                }
            }
            finally { Native.timeEndPeriod(1); }
            return ended.Set && !_stop.WaitOne(0) ? "the service closed the stream" : null;
        }

        /// <summary>Plays from the ring on the default output until it fails, the stream ends or stop.</summary>
        string Render(Wasapi.Format f, Ring ring, int delayMs, Flag ended)
        {
            Wasapi.Device dev = Wasapi.DefaultOutput();
            if (dev == null) return "this session has no audio output";
            using (dev)
            using (var r = new Wasapi.RenderStream(dev, f, 200 + delayMs))
            {
                Output = dev.Name;
                Log.Write("playing on '" + dev.Name + "' (" + f + ")" + (delayMs > 0 ? ", delay " + delayMs + " ms" : ""));
                int ms = f.Rate / 1000;
                int target = Math.Min(r.BufferFrames - 10 * ms, (40 + delayMs) * ms);   // queued in the device
                int keep = 20 * ms, trimAbove = 80 * ms;                               // in the ring
                int silent = 0, trimmed = 0;
                var buf = new byte[r.BufferFrames * f.BlockAlign];
                ring.Clear();
                r.WriteSilence(target);
                r.Start();
                var report = Stopwatch.StartNew();
                while (!_stop.WaitOne(0) && !ended.Set)
                {
                    int pad = r.Padding();
                    if (pad < 0) return "the output went away";
                    int frames = ring.Count / f.BlockAlign;
                    if (frames > trimAbove)
                    {
                        // The card's clock runs a bit faster than the output's: drop the excess.
                        ring.Skip((frames - keep) * f.BlockAlign);
                        frames = keep;
                        trimmed++;
                        Trims++;
                    }
                    int space = target - pad;
                    if (space > 0)
                    {
                        int n = Math.Min(space, frames);
                        if (n > 0)
                        {
                            ring.Read(buf, n * f.BlockAlign);
                            if (!r.Write(buf, n)) return "the output went away";
                        }
                        else if (pad < 10 * ms)
                        {
                            // The card's clock runs a bit slower: one gap back up to the target.
                            r.WriteSilence(target - pad);
                            silent++;
                            Gaps++;
                        }
                    }
                    if (report.Elapsed.TotalMinutes >= 10)
                    {
                        if (silent > 0 || trimmed > 0) Log.Write("last 10 min: " + silent + " gaps, " + trimmed + " trims");
                        silent = trimmed = 0;
                        report.Restart();
                    }
                    Thread.Sleep(2);
                }
                r.Stop();
            }
            return null;
        }
    }

    class Flag { public volatile bool Set; }

    /// <summary>Byte ring buffer, one writer and one reader.</summary>
    class Ring
    {
        readonly byte[] _b;
        int _head, _count;
        readonly object _gate = new object();

        public Ring(int capacity) { _b = new byte[capacity]; }

        public int Count { get { lock (_gate) return _count; } }

        public void Clear() { lock (_gate) { _head = 0; _count = 0; } }

        public void Write(byte[] src, int offset, int n)
        {
            lock (_gate)
            {
                if (n > _b.Length) { offset += n - _b.Length; n = _b.Length; }
                int over = _count + n - _b.Length;
                if (over > 0) SkipLocked(over);
                int tail = (_head + _count) % _b.Length;
                int first = Math.Min(n, _b.Length - tail);
                Buffer.BlockCopy(src, offset, _b, tail, first);
                Buffer.BlockCopy(src, offset + first, _b, 0, n - first);
                _count += n;
            }
        }

        public void Read(byte[] dst, int n)
        {
            lock (_gate)
            {
                n = Math.Min(n, _count);
                int first = Math.Min(n, _b.Length - _head);
                Buffer.BlockCopy(_b, _head, dst, 0, first);
                Buffer.BlockCopy(_b, 0, dst, first, n - first);
                SkipLocked(n);
            }
        }

        public void Skip(int n) { lock (_gate) SkipLocked(Math.Min(n, _count)); }

        void SkipLocked(int n) { _head = (_head + n) % _b.Length; _count -= n; }
    }

    // ── WASAPI ───────────────────────────────────────────────────────────────

    static class Wasapi
    {
        public sealed class Format
        {
            public readonly int Rate, Channels, Bits;
            public readonly bool IsFloat;
            public Format(int rate, int channels, int bits, bool isFloat) { Rate = rate; Channels = channels; Bits = bits; IsFloat = isFloat; }
            public int BlockAlign { get { return Channels * Bits / 8; } }
            public override string ToString() { return Rate + " Hz, " + Channels + " ch, " + Bits + "-bit " + (IsFloat ? "float" : "PCM"); }

            /// <summary>WAVEFORMATEXTENSIBLE in unmanaged memory; free with Marshal.FreeCoTaskMem.</summary>
            public IntPtr ToNative()
            {
                IntPtr p = Marshal.AllocCoTaskMem(40);
                var b = new byte[40];
                BitConverter.GetBytes((ushort)0xFFFE).CopyTo(b, 0);
                BitConverter.GetBytes((ushort)Channels).CopyTo(b, 2);
                BitConverter.GetBytes(Rate).CopyTo(b, 4);
                BitConverter.GetBytes(Rate * BlockAlign).CopyTo(b, 8);
                BitConverter.GetBytes((ushort)BlockAlign).CopyTo(b, 12);
                BitConverter.GetBytes((ushort)Bits).CopyTo(b, 14);
                BitConverter.GetBytes((ushort)22).CopyTo(b, 16);
                BitConverter.GetBytes((ushort)Bits).CopyTo(b, 18);
                int mask = Channels == 1 ? 0x4 : Channels == 2 ? 0x3 : (1 << Channels) - 1;
                BitConverter.GetBytes(mask).CopyTo(b, 20);
                (IsFloat ? SubtypeFloat : SubtypePcm).ToByteArray().CopyTo(b, 24);
                Marshal.Copy(b, 0, p, 40);
                return p;
            }

            public static Format FromNative(IntPtr p)
            {
                int tag = (ushort)Marshal.ReadInt16(p, 0);
                int channels = (ushort)Marshal.ReadInt16(p, 2);
                int rate = Marshal.ReadInt32(p, 4);
                int bits = (ushort)Marshal.ReadInt16(p, 14);
                bool isFloat = tag == 3;
                if (tag == 0xFFFE)
                {
                    var g = new byte[16];
                    Marshal.Copy(p + 24, g, 0, 16);
                    isFloat = new Guid(g) == SubtypeFloat;
                }
                return new Format(rate, channels, bits, isFloat);
            }
        }

        static readonly Guid SubtypePcm = new Guid("00000001-0000-0010-8000-00aa00389b71");
        static readonly Guid SubtypeFloat = new Guid("00000003-0000-0010-8000-00aa00389b71");
        static readonly Guid IidAudioClient = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
        static readonly Guid IidCaptureClient = new Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
        static readonly Guid IidRenderClient = new Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
        static PropertyKey FriendlyNameKey = new PropertyKey(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 14);
        static PropertyKey ContainerIdKey = new PropertyKey(new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), 2);

        const int eRender = 0, eCapture = 1, eMultimedia = 1, DEVICE_STATE_ACTIVE = 1, CLSCTX_ALL = 23;

        public sealed class Device : IDisposable
        {
            public readonly IMMDevice Com;
            public readonly string Id, Name;
            public readonly Guid Container;
            public Device(IMMDevice com)
            {
                Com = com;
                string id;
                Check(com.GetId(out id));
                Id = id;
                IPropertyStore props;
                Name = id;
                Container = Guid.Empty;
                if (com.OpenPropertyStore(0, out props) == 0)
                {
                    Name = ReadString(props, FriendlyNameKey) ?? id;
                    Container = ReadGuid(props, ContainerIdKey);
                    Marshal.ReleaseComObject(props);
                }
            }
            public void Dispose() { Marshal.ReleaseComObject(Com); }
        }

        static IMMDeviceEnumerator Enumerator()
        {
            return (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
        }

        public static Device DefaultOutput()
        {
            var en = Enumerator();
            try
            {
                IMMDevice d;
                return en.GetDefaultAudioEndpoint(eRender, eMultimedia, out d) == 0 ? new Device(d) : null;
            }
            finally { Marshal.ReleaseComObject(en); }
        }

        static List<Device> Inputs()
        {
            var list = new List<Device>();
            var en = Enumerator();
            try
            {
                IMMDeviceCollection col;
                Check(en.EnumAudioEndpoints(eCapture, DEVICE_STATE_ACTIVE, out col));
                int count;
                Check(col.GetCount(out count));
                for (int i = 0; i < count; i++)
                {
                    IMMDevice d;
                    if (col.Item(i, out d) == 0) list.Add(new Device(d));
                }
                Marshal.ReleaseComObject(col);
            }
            finally { Marshal.ReleaseComObject(en); }
            return list;
        }

        /// <summary>
        /// The capture card's audio input: the id or a part of the name given in hint; else the
        /// input that sits in the same physical device as a video capture device (a webcam's
        /// microphone would also match, so the video device's name must contain the hint if there's one).
        /// </summary>
        public static Device FindCaptureCard(string hint, out string error)
        {
            error = null;
            List<Device> inputs = Inputs();
            Device found = null;
            if (hint.Length > 0)
            {
                foreach (var d in inputs)
                    if (string.Equals(d.Id, hint, StringComparison.OrdinalIgnoreCase)) found = d;
                if (found == null)
                    foreach (var d in inputs)
                        if (d.Name.IndexOf(hint, StringComparison.OrdinalIgnoreCase) >= 0) { found = d; break; }
            }
            if (found == null)
            {
                var videos = VideoDevices.Containers(hint);
                foreach (var d in inputs)
                    if (d.Container != Guid.Empty && videos.Contains(d.Container)) { found = d; break; }
            }
            foreach (var d in inputs)
                if (d != found) d.Dispose();
            if (found == null)
            {
                var names = new List<string>();
                foreach (var d in Inputs()) { names.Add(d.Name); d.Dispose(); }
                error = "no audio input for the capture card" + (hint.Length > 0 ? " '" + hint + "'" : "") +
                        ". Inputs: " + (names.Count == 0 ? "none" : string.Join(", ", names.ToArray())) +
                        ". Set device= in config.txt.";
            }
            return found;
        }

        static string ReadString(IPropertyStore props, PropertyKey key)
        {
            var v = new PropVariant();
            if (props.GetValue(ref key, out v) != 0) return null;
            try { return v.vt == 31 /* VT_LPWSTR */ ? Marshal.PtrToStringUni(v.p) : null; }
            finally { Native.PropVariantClear(ref v); }
        }

        static Guid ReadGuid(IPropertyStore props, PropertyKey key)
        {
            var v = new PropVariant();
            if (props.GetValue(ref key, out v) != 0) return Guid.Empty;
            try
            {
                if (v.vt != 72 /* VT_CLSID */ || v.p == IntPtr.Zero) return Guid.Empty;
                var g = new byte[16];
                Marshal.Copy(v.p, g, 0, 16);
                return new Guid(g);
            }
            finally { Native.PropVariantClear(ref v); }
        }

        static IAudioClient Activate(Device dev)
        {
            Guid iid = IidAudioClient;
            object o;
            Check(dev.Com.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out o));
            return (IAudioClient)o;
        }

        public static void Check(int hr)
        {
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);
        }

        public sealed class CaptureStream : IDisposable
        {
            readonly IAudioClient _client;
            readonly IAudioCaptureClient _capture;
            public readonly Format Format;

            public CaptureStream(Device dev)
            {
                _client = Activate(dev);
                IntPtr mix;
                Check(_client.GetMixFormat(out mix));
                try
                {
                    Format = Format.FromNative(mix);
                    Check(_client.Initialize(0 /* shared */, 0, 200000 /* 20 ms */, 0, mix, IntPtr.Zero));
                }
                finally { Marshal.FreeCoTaskMem(mix); }
                Guid iid = IidCaptureClient;
                object o;
                Check(_client.GetService(ref iid, out o));
                _capture = (IAudioCaptureClient)o;
            }

            public void Start() { Check(_client.Start()); }

            /// <summary>Copies what's captured into dst; 0 = nothing yet, -1 = the device went away.</summary>
            public int Read(byte[] dst, int offset, int max)
            {
                int total = 0;
                while (true)
                {
                    uint next;
                    int hr = _capture.GetNextPacketSize(out next);
                    if (hr < 0) return total > 0 ? total : -1;
                    if (next == 0) return total;
                    int bytes = (int)next * Format.BlockAlign;
                    if (total + bytes > max) return total;
                    IntPtr data;
                    uint frames, flags;
                    ulong pos, qpc;
                    hr = _capture.GetBuffer(out data, out frames, out flags, out pos, out qpc);
                    if (hr < 0) return total > 0 ? total : -1;
                    bytes = (int)frames * Format.BlockAlign;
                    if (total + bytes > max) bytes = max - total;
                    if ((flags & 2 /* SILENT */) != 0) Array.Clear(dst, offset + total, bytes);
                    else Marshal.Copy(data, dst, offset + total, bytes);
                    _capture.ReleaseBuffer(frames);
                    total += bytes;
                }
            }

            public void Dispose()
            {
                try { _client.Stop(); } catch { }
                Marshal.ReleaseComObject(_capture);
                Marshal.ReleaseComObject(_client);
            }
        }

        public sealed class RenderStream : IDisposable
        {
            readonly IAudioClient _client;
            readonly IAudioRenderClient _render;
            readonly Format _format;
            public readonly int BufferFrames;

            public RenderStream(Device dev, Format f, int bufferMs)
            {
                _format = f;
                _client = Activate(dev);
                IntPtr wf = f.ToNative();
                try
                {
                    // The service sends the card's format; Windows converts it to the output's.
                    const int AUTOCONVERTPCM = unchecked((int)0x80000000), SRC_DEFAULT_QUALITY = 0x08000000;
                    Check(_client.Initialize(0, AUTOCONVERTPCM | SRC_DEFAULT_QUALITY, bufferMs * 10000L, 0, wf, IntPtr.Zero));
                }
                finally { Marshal.FreeCoTaskMem(wf); }
                uint frames;
                Check(_client.GetBufferSize(out frames));
                BufferFrames = (int)frames;
                Guid iid = IidRenderClient;
                object o;
                Check(_client.GetService(ref iid, out o));
                _render = (IAudioRenderClient)o;
            }

            public void Start() { Check(_client.Start()); }
            public void Stop() { try { _client.Stop(); } catch { } }

            public int Padding()
            {
                uint pad;
                return _client.GetCurrentPadding(out pad) < 0 ? -1 : (int)pad;
            }

            public bool Write(byte[] src, int frames)
            {
                IntPtr data;
                if (_render.GetBuffer((uint)frames, out data) < 0) return false;
                Marshal.Copy(src, 0, data, frames * _format.BlockAlign);
                return _render.ReleaseBuffer((uint)frames, 0) >= 0;
            }

            public bool WriteSilence(int frames)
            {
                frames = Math.Min(frames, BufferFrames - Math.Max(0, Padding()));
                if (frames <= 0) return true;
                IntPtr data;
                if (_render.GetBuffer((uint)frames, out data) < 0) return false;
                return _render.ReleaseBuffer((uint)frames, 2 /* SILENT */) >= 0;
            }

            public void Dispose()
            {
                Stop();
                Marshal.ReleaseComObject(_render);
                Marshal.ReleaseComObject(_client);
            }
        }
    }

    /// <summary>Container ids of the video capture devices (whose name contains hint, if any).</summary>
    static class VideoDevices
    {
        static readonly Guid KsCategoryVideoCamera = new Guid("E5323777-F976-4f5b-9B55-B94699C46E44");
        static readonly Guid KsCategoryCapture = new Guid("65E8773D-8F56-11D0-A3B9-00A0C9223196");

        public static HashSet<Guid> Containers(string hint)
        {
            var set = new HashSet<Guid>();
            foreach (var cat in new[] { KsCategoryVideoCamera, KsCategoryCapture })
            {
                Guid c = cat;
                IntPtr info = Native.SetupDiGetClassDevs(ref c, IntPtr.Zero, IntPtr.Zero, 0x2 | 0x10 /* PRESENT | DEVICEINTERFACE */);
                if (info == new IntPtr(-1)) continue;
                try
                {
                    var data = new Native.SP_DEVINFO_DATA { cbSize = Marshal.SizeOf(typeof(Native.SP_DEVINFO_DATA)) };
                    for (int i = 0; Native.SetupDiEnumDeviceInfo(info, i, ref data); i++)
                    {
                        // Only cameras: a USB card has a video function (class Camera or Image).
                        Guid cls = data.ClassGuid;
                        if (cls != new Guid("ca3e7ab9-b4c3-4ae6-8251-579ef933890f") /* Camera */ &&
                            cls != new Guid("6bdd1fc6-810f-11d0-bec7-08002be2092f") /* Image */) continue;
                        if (hint.Length > 0)
                        {
                            string name = Native.DeviceString(info, ref data, Native.DevpkeyFriendlyName) ??
                                          Native.DeviceString(info, ref data, Native.DevpkeyDeviceDesc) ?? "";
                            if (name.IndexOf(hint, StringComparison.OrdinalIgnoreCase) < 0) continue;
                        }
                        Guid container = Native.DeviceGuid(info, ref data, Native.DevpkeyContainerId);
                        if (container != Guid.Empty) set.Add(container);
                    }
                }
                finally { Native.SetupDiDestroyDeviceInfoList(info); }
            }
            return set;
        }
    }

    // ── Interop ──────────────────────────────────────────────────────────────

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumeratorCom { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int Item(int index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore props);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetAt(int index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PropertyKey
    {
        public Guid fmtid;
        public int pid;
        public PropertyKey(Guid f, int p) { fmtid = f; pid = p; }
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    struct PropVariant
    {
        [FieldOffset(0)] public short vt;
        [FieldOffset(8)] public IntPtr p;
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint frames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
        [PreserveSig] int ReleaseBuffer(uint frames);
        [PreserveSig] int GetNextPacketSize(out uint frames);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioRenderClient
    {
        [PreserveSig] int GetBuffer(uint frames, out IntPtr data);
        [PreserveSig] int ReleaseBuffer(uint frames, uint flags);
    }

    static class Native
    {
        [DllImport("ole32.dll")] public static extern int PropVariantClear(ref PropVariant v);
        [DllImport("winmm.dll")] public static extern uint timeBeginPeriod(uint ms);
        [DllImport("winmm.dll")] public static extern uint timeEndPeriod(uint ms);
        [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int MessageBox(IntPtr hwnd, string text, string caption, uint type);
        [DllImport("kernel32.dll")] public static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint pid);
        [DllImport("kernel32.dll")] public static extern bool ProcessIdToSessionId(uint pid, out uint session);
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);

        public static string ImagePath(int pid)
        {
            IntPtr h = OpenProcess(0x1000 /* QUERY_LIMITED_INFORMATION */, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : null;
            }
            finally { CloseHandle(h); }
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SP_DEVINFO_DATA { public int cbSize; public Guid ClassGuid; public int DevInst; public IntPtr Reserved; }

        [StructLayout(LayoutKind.Sequential)]
        public struct DEVPROPKEY
        {
            public Guid fmtid;
            public int pid;
            public DEVPROPKEY(Guid f, int p) { fmtid = f; pid = p; }
        }

        public static DEVPROPKEY DevpkeyFriendlyName = new DEVPROPKEY(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 14);
        public static DEVPROPKEY DevpkeyDeviceDesc = new DEVPROPKEY(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 2);
        public static DEVPROPKEY DevpkeyContainerId = new DEVPROPKEY(new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), 2);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr SetupDiGetClassDevs(ref Guid cls, IntPtr enumerator, IntPtr parent, int flags);
        [DllImport("setupapi.dll")]
        public static extern bool SetupDiEnumDeviceInfo(IntPtr info, int index, ref SP_DEVINFO_DATA data);
        [DllImport("setupapi.dll")]
        public static extern bool SetupDiDestroyDeviceInfoList(IntPtr info);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode)]
        static extern bool SetupDiGetDevicePropertyW(IntPtr info, ref SP_DEVINFO_DATA data, ref DEVPROPKEY key,
            out int type, byte[] buffer, int size, out int required, int flags);

        public static string DeviceString(IntPtr info, ref SP_DEVINFO_DATA data, DEVPROPKEY key)
        {
            var buf = new byte[1024];
            int type, req;
            if (!SetupDiGetDevicePropertyW(info, ref data, ref key, out type, buf, buf.Length, out req, 0) || type != 0x12 /* STRING */)
                return null;
            return Encoding.Unicode.GetString(buf, 0, Math.Max(0, req - 2));
        }

        public static Guid DeviceGuid(IntPtr info, ref SP_DEVINFO_DATA data, DEVPROPKEY key)
        {
            var buf = new byte[16];
            int type, req;
            if (!SetupDiGetDevicePropertyW(info, ref data, ref key, out type, buf, buf.Length, out req, 0) || type != 0x0D /* GUID */)
                return Guid.Empty;
            return new Guid(buf);
        }
    }
}
