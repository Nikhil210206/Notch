// Notch for Windows.
//
// Shows a soft orange glow around the screen and a small black notch at the
// top while an AI agent is controlling the mouse or keyboard.
//
// How it knows: agents drive the computer with synthetic input (SendInput).
// Windows marks every such event as "injected". Notch listens to system-wide
// input on its own thread and reacts only to injected events. Input you make
// yourself is ignored, and typed characters are never stored: Notch keeps a
// count of keys and the name of shortcut combinations, nothing else.
//
// Written for the C# 5 compiler that ships with Windows (.NET Framework 4.8),
// so it builds with no SDK installed. See build.ps1.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using WinForms = System.Windows.Forms;
using Gdi = System.Drawing;
using ShapePath = System.Windows.Shapes.Path;

[assembly: System.Reflection.AssemblyTitle("Notch")]
[assembly: System.Reflection.AssemblyDescription("Shows when an AI agent is controlling your computer")]
[assembly: System.Reflection.AssemblyProduct("Notch")]
// The version attributes and BuildInfo.Version come from build.ps1, which reads ../VERSION.

namespace Notch
{
    internal static class Native
    {
        public delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        public struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public POINT pt; }

        [StructLayout(LayoutKind.Sequential)]
        public struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData; public uint flags; public uint time; public IntPtr dwExtraInfo; }

        [StructLayout(LayoutKind.Sequential)]
        public struct KBDLLHOOKSTRUCT { public uint vkCode; public uint scanCode; public uint flags; public uint time; public IntPtr dwExtraInfo; }

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);
        [DllImport("user32.dll")]
        public static extern bool UnhookWindowsHookEx(IntPtr hhk);
        [DllImport("user32.dll")]
        public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll")]
        public static extern int GetMessage(out MSG msg, IntPtr hWnd, uint min, uint max);
        [DllImport("user32.dll")]
        public static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr w, IntPtr l);
        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")]
        public static extern int GetWindowLong(IntPtr hWnd, int index);
        [DllImport("user32.dll")]
        public static extern int SetWindowLong(IntPtr hWnd, int index, int value);
        [DllImport("user32.dll")]
        public static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint affinity);
        [DllImport("user32.dll")]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")]
        public static extern bool GetCursorPos(out POINT p);

        public const int WH_KEYBOARD_LL = 13, WH_MOUSE_LL = 14;
        public const int GWL_EXSTYLE = -20;
        public const int WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x08000000;
        public const uint WDA_EXCLUDEFROMCAPTURE = 0x11;
        public const uint WM_QUIT = 0x12;
        public const uint LLMHF_INJECTED = 0x01, LLKHF_INJECTED = 0x10;
        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        public const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10, SWP_NOOWNERZORDER = 0x200;
    }

    /// <summary>
    /// Listens to system-wide mouse and keyboard input on a thread of its own
    /// and keeps only what injected (synthetic) input says the agent is doing.
    /// </summary>
    internal sealed class InputWatcher
    {
        public struct Snapshot
        {
            public bool Active;
            public string Action;
            public long SinceAction;
            public long RunMs;
        }

        readonly object gate = new object();
        readonly Stopwatch clock = Stopwatch.StartNew();
        Native.HookProc mouseProc, keyProc;
        IntPtr mouseHook, keyHook;
        Thread thread;
        uint threadId;

        long lastTrigger = -10000000, runStart, actionAt = -10000000;
        string action = "";
        int typed;
        long typedAt = -10000000;
        bool ctrl, alt, shift, win;
        bool leftDown, dragging;
        int downX, downY;
        int clicks;
        long lastClickAt = -10000000;
        int lastClickX, lastClickY;

        public volatile bool Paused;
        public long IdleMs = 25000;

        public long Now { get { return clock.ElapsedMilliseconds; } }

        public void Start()
        {
            thread = new Thread(Run);
            thread.IsBackground = true;
            thread.Priority = ThreadPriority.AboveNormal;
            thread.Name = "Notch input watcher";
            thread.Start();
        }

        public void Stop()
        {
            if (threadId != 0) Native.PostThreadMessage(threadId, Native.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        }

        public Snapshot Read()
        {
            lock (gate)
            {
                long now = Now;
                Snapshot s = new Snapshot();
                s.Active = !Paused && now - lastTrigger < IdleMs;
                s.Action = action;
                s.SinceAction = now - actionAt;
                s.RunMs = now - runStart;
                return s;
            }
        }

        void Run()
        {
            threadId = Native.GetCurrentThreadId();
            mouseProc = OnMouse;
            keyProc = OnKey;
            IntPtr module = Native.GetModuleHandle(null);
            mouseHook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, mouseProc, module, 0);
            keyHook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, keyProc, module, 0);
            if (mouseHook == IntPtr.Zero || keyHook == IntPtr.Zero)
                NotchApp.Log("Could not watch input (error " + Marshal.GetLastWin32Error() + ").");
            Native.MSG msg;
            while (Native.GetMessage(out msg, IntPtr.Zero, 0, 0) > 0) { }
            if (mouseHook != IntPtr.Zero) Native.UnhookWindowsHookEx(mouseHook);
            if (keyHook != IntPtr.Zero) Native.UnhookWindowsHookEx(keyHook);
        }

        IntPtr OnMouse(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && !Paused)
            {
                try
                {
                    var data = (Native.MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.MSLLHOOKSTRUCT));
                    if ((data.flags & Native.LLMHF_INJECTED) != 0) HandleMouse((int)wParam, data);
                }
                catch { }
            }
            return Native.CallNextHookEx(mouseHook, nCode, wParam, lParam);
        }

        IntPtr OnKey(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && !Paused)
            {
                try
                {
                    var data = (Native.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.KBDLLHOOKSTRUCT));
                    if ((data.flags & Native.LLKHF_INJECTED) != 0) HandleKey((int)wParam, (int)data.vkCode);
                }
                catch { }
            }
            return Native.CallNextHookEx(keyHook, nCode, wParam, lParam);
        }

        void Set(string text, long now) { action = text; actionAt = now; }

        void Trigger(long now)
        {
            if (now - lastTrigger >= IdleMs) runStart = now;
            lastTrigger = now;
        }

        void HandleMouse(int msg, Native.MSLLHOOKSTRUCT d)
        {
            lock (gate)
            {
                long now = Now;
                int x = d.pt.X, y = d.pt.Y;
                switch (msg)
                {
                    case 0x201: // left button down
                    {
                        leftDown = true;
                        dragging = false;
                        downX = x;
                        downY = y;
                        bool again = now - lastClickAt < 450 && Math.Abs(x - lastClickX) < 8 && Math.Abs(y - lastClickY) < 8;
                        clicks = again ? clicks + 1 : 1;
                        lastClickAt = now;
                        lastClickX = x;
                        lastClickY = y;
                        Set(clicks == 1 ? "Clicking" : clicks == 2 ? "Double-clicking" : "Triple-clicking", now);
                        Trigger(now);
                        break;
                    }
                    case 0x202: // left button up
                    {
                        leftDown = false;
                        if (dragging)
                        {
                            dragging = false;
                            Set("Dragging", now);
                            Trigger(now);
                        }
                        break;
                    }
                    case 0x204: Set("Right-clicking", now); Trigger(now); break;
                    case 0x207: Set("Middle-clicking", now); Trigger(now); break;
                    case 0x20A: // vertical wheel
                    {
                        short delta = (short)((d.mouseData >> 16) & 0xFFFF);
                        Set(delta > 0 ? "Scrolling up" : "Scrolling down", now);
                        Trigger(now);
                        break;
                    }
                    case 0x20E: Set("Scrolling sideways", now); Trigger(now); break;
                    case 0x200: // move: never starts a run on its own (mouse jigglers)
                    {
                        if (leftDown && !dragging && (Math.Abs(x - downX) > 10 || Math.Abs(y - downY) > 10)) dragging = true;
                        if (dragging)
                        {
                            Set("Dragging", now);
                            Trigger(now);
                        }
                        else if (now - lastTrigger < IdleMs && now - actionAt > 600)
                        {
                            Set("Moving the pointer", now);
                        }
                        break;
                    }
                }
            }
        }

        void HandleKey(int msg, int vk)
        {
            bool down = msg == 0x100 || msg == 0x104;
            lock (gate)
            {
                long now = Now;
                if (vk == 0x11 || vk == 0xA2 || vk == 0xA3) { ctrl = down; return; }
                if (vk == 0x12 || vk == 0xA4 || vk == 0xA5) { alt = down; return; }
                if (vk == 0x10 || vk == 0xA0 || vk == 0xA1) { shift = down; return; }
                if (vk == 0x5B || vk == 0x5C) { win = down; return; }
                if (!down) return;
                if (vk >= 0x7C && vk <= 0x87) return; // F13-F24: keep-awake tools press these

                if (ctrl || alt || win)
                {
                    Set("Pressing " + Combo(vk), now);
                    typed = 0;
                    Trigger(now);
                    return;
                }

                string named = NamedKey(vk);
                if (named == null)
                {
                    // A character key, Space, Backspace or a Unicode packet: count it, never keep it.
                    if (now - typedAt > 2000) typed = 0;
                    typed++;
                    typedAt = now;
                    Set(typed == 1 ? "Typing" : "Typing · " + typed + " characters", now);
                    Trigger(now);
                    return;
                }

                Set("Pressing " + (shift ? "Shift+" : "") + named, now);
                typed = 0;
                Trigger(now);
            }
        }

        string Combo(int vk)
        {
            string s = "";
            if (ctrl) s += "Ctrl+";
            if (alt) s += "Alt+";
            if (shift) s += "Shift+";
            if (win) s += "Win+";
            return s + KeyName(vk);
        }

        static string NamedKey(int vk)
        {
            switch (vk)
            {
                case 0x0D: return "Enter";
                case 0x09: return "Tab";
                case 0x1B: return "Esc";
                case 0x2E: return "Delete";
                case 0x2D: return "Insert";
                case 0x25: return "Left arrow";
                case 0x26: return "Up arrow";
                case 0x27: return "Right arrow";
                case 0x28: return "Down arrow";
                case 0x24: return "Home";
                case 0x23: return "End";
                case 0x21: return "Page Up";
                case 0x22: return "Page Down";
                case 0x2C: return "Print Screen";
                case 0x14: return "Caps Lock";
            }
            if (vk >= 0x70 && vk <= 0x7B) return "F" + (vk - 0x6F);
            return null;
        }

        static string KeyName(int vk)
        {
            if ((vk >= 0x41 && vk <= 0x5A) || (vk >= 0x30 && vk <= 0x39)) return ((char)vk).ToString();
            if (vk >= 0x60 && vk <= 0x69) return "Num" + (vk - 0x60);
            string named = NamedKey(vk);
            if (named != null) return named;
            switch (vk)
            {
                case 0x20: return "Space";
                case 0x08: return "Backspace";
                case 0xBA: return ";";
                case 0xBB: return "=";
                case 0xBC: return ",";
                case 0xBD: return "-";
                case 0xBE: return ".";
                case 0xBF: return "/";
                case 0xC0: return "`";
                case 0xDB: return "[";
                case 0xDC: return "\\";
                case 0xDD: return "]";
                case 0xDE: return "'";
            }
            return "a key";
        }
    }

    /// <summary>
    /// Finds out whether a newer Notch is out, and installs it. This is Notch's only network use:
    /// it asks GitHub where "latest release" points and reads the version from the answer.
    /// Nothing about you or what you type is sent.
    /// </summary>
    internal static class Updater
    {
        const string Repo = "https://github.com/Nikhil210206/Notch";

        /// <summary>This copy's path, read at start, before an update renames the file.</summary>
        public static readonly string ExePath = Process.GetCurrentProcess().MainModule.FileName;

        public static string Current { get { return BuildInfo.Version; } }

        /// <summary>The newest released version, such as "1.0.2", or null if there is none.</summary>
        public static string Latest()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var request = (HttpWebRequest)WebRequest.Create(Repo + "/releases/latest");
            request.Method = "HEAD";
            request.AllowAutoRedirect = false; // the redirect itself is the answer: .../releases/tag/v1.0.2
            request.UserAgent = "Notch/" + Current;
            request.Timeout = 15000;
            using (var response = (HttpWebResponse)request.GetResponse())
            {
                string location = response.Headers["Location"] ?? "";
                int at = location.LastIndexOf("/tag/v", StringComparison.Ordinal);
                return at < 0 ? null : location.Substring(at + 6);
            }
        }

        public static bool IsNewer(string version)
        {
            Version a, b;
            return version != null && Version.TryParse(version, out a) && Version.TryParse(Current, out b) && a > b;
        }

        /// <summary>Downloads a release and puts it in place of this copy. Throws if anything fails.</summary>
        public static void Install(string version)
        {
            string work = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "NotchUpdate");
            if (Directory.Exists(work)) Directory.Delete(work, true);
            Directory.CreateDirectory(work);
            string zip = System.IO.Path.Combine(work, "Notch-Windows.zip");
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            using (var web = new WebClient())
            {
                web.Headers[HttpRequestHeader.UserAgent] = "Notch/" + Current;
                web.DownloadFile(Repo + "/releases/download/v" + version + "/Notch-Windows.zip", zip);
            }
            string unpacked = System.IO.Path.Combine(work, "new");
            System.IO.Compression.ZipFile.ExtractToDirectory(zip, unpacked);
            string fresh = System.IO.Path.Combine(unpacked, "Notch.exe");
            if (!File.Exists(fresh)) throw new IOException("The download has no Notch.exe.");

            // A running program can't be overwritten, but it can be renamed out of the way.
            string old = ExePath + ".old";
            if (File.Exists(old)) File.Delete(old);
            File.Move(ExePath, old);
            try { File.Copy(fresh, ExePath); }
            catch { File.Move(old, ExePath); throw; }
            try { Directory.Delete(work, true); } catch { }
        }

        /// <summary>Removes the copy the last update left behind.</summary>
        public static void CleanUp()
        {
            try
            {
                string old = ExePath + ".old";
                if (File.Exists(old)) File.Delete(old);
            }
            catch { }
        }
    }

    /// <summary>The frame, the notch, the tray icon and the loop that ties them to the watcher.</summary>
    internal sealed class NotchApp
    {
        public const string Homepage = "https://github.com/Nikhil210206/Notch";
        const double EdgeSize = 56;
        const double NotchHeight = 32, Flare = 12, NotchWindowWidth = 760, NotchWindowHeight = 44;

        static readonly string[] DemoSteps =
        {
            "Clicking", "Typing · 42 characters", "Pressing Ctrl+S", "Scrolling down", "Double-clicking", "Thinking…"
        };

        public static string DataDir
        {
            get { return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Notch"); }
        }

        readonly Application app;
        readonly InputWatcher watcher = new InputWatcher();
        readonly bool capturable, quiet, demoAtStart, updatedAtStart, updateAtStart;
        readonly double exitAfter;
        bool checkForUpdates = true, updating, balloonIsUpdate;
        string updateVersion; // a newer version, once one is found
        DispatcherTimer updateTimer;

        string label = "AI is using your computer";
        Color accent = Color.FromRgb(0xFF, 0x9F, 0x45);
        Brush accentBrush, notchBrush, whiteBrush, dimBrush;
        FontFamily font = new FontFamily("Segoe UI Variable Text, Segoe UI");

        readonly List<Window> windows = new List<Window>();
        Window top, bottom, left, right, notchWindow;
        FrameworkElement notchRoot;
        Border body;
        StackPanel content;
        TextBlock actionText, timeText;
        Rectangle[] bars;

        DispatcherTimer timer;
        bool visible, dimmed;
        int fadeToken, actionToken, ticks;
        string shownAction, shownTime = "";
        long demoStart, demoUntil = -1, pauseUntil = -1;
        double dpiScale = 1;

        WinForms.NotifyIcon tray;
        WinForms.ToolStripMenuItem statusItem, pauseItem, startupItem, updateItem;

        public NotchApp(Application app, string[] args)
        {
            this.app = app;
            var list = new List<string>(args);
            capturable = list.Contains("--capturable");
            quiet = list.Contains("--quiet");
            demoAtStart = list.Contains("--demo");
            updatedAtStart = list.Contains("--updated");
            updateAtStart = list.Contains("--update"); // check now, and install a newer version straight away
            int i = list.IndexOf("--exit-after");
            if (i >= 0 && i + 1 < list.Count) double.TryParse(list[i + 1], out exitAfter);
            LoadSettings();
            i = list.IndexOf("--idle");
            double idle;
            if (i >= 0 && i + 1 < list.Count && double.TryParse(list[i + 1], out idle)) watcher.IdleMs = (long)(idle * 1000);
        }

        public void Start()
        {
            accentBrush = Freeze(new SolidColorBrush(accent));
            notchBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x0B, 0x0B, 0x0C)));
            whiteBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xFA, 0xFA, 0xFA)));
            dimBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF)));

            BuildWindows();
            Layout();
            BuildTray();
            watcher.Start();
            ListenForSecondLaunch();
            SystemEvents.DisplaySettingsChanged += (s, e) => app.Dispatcher.BeginInvoke(new Action(Layout));

            timer = new DispatcherTimer(DispatcherPriority.Normal, app.Dispatcher);
            timer.Interval = TimeSpan.FromMilliseconds(100);
            timer.Tick += (s, e) => Tick();
            timer.Start();

            if (demoAtStart) StartDemo();
            if (exitAfter > 0)
            {
                var stop = new DispatcherTimer { Interval = TimeSpan.FromSeconds(exitAfter) };
                stop.Tick += (s, e) => Quit();
                stop.Start();
            }
            Welcome();

            Updater.CleanUp();
            if (updatedAtStart) Balloon("Notch is up to date", "Updated to version " + Updater.Current + ".", false);
            if (updateAtStart) CheckForUpdates(true);
            else if (checkForUpdates)
            {
                // First check a minute after start, then once a day.
                updateTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
                updateTimer.Tick += (s, e) => { updateTimer.Interval = TimeSpan.FromHours(24); CheckForUpdates(false); };
                updateTimer.Start();
            }
        }

        // ----- the frame and the notch -----

        void BuildWindows()
        {
            top = MakeWindow(EdgePanel("top"));
            bottom = MakeWindow(EdgePanel("bottom"));
            left = MakeWindow(EdgePanel("left"));
            right = MakeWindow(EdgePanel("right"));
            notchWindow = MakeWindow(NotchPanel());
        }

        void Layout()
        {
            double w = SystemParameters.PrimaryScreenWidth, h = SystemParameters.PrimaryScreenHeight;
            Place(top, 0, 0, w, EdgeSize);
            Place(bottom, 0, h - EdgeSize, w, EdgeSize);
            Place(left, 0, 0, EdgeSize, h);
            Place(right, w - EdgeSize, 0, EdgeSize, h);
            double nw = Math.Min(NotchWindowWidth, w);
            Place(notchWindow, (w - nw) / 2, 0, nw, NotchWindowHeight);
            try { dpiScale = WinForms.Screen.PrimaryScreen.Bounds.Width / w; } catch { dpiScale = 1; }
        }

        static void Place(Window win, double x, double y, double w, double h)
        {
            win.Left = x; win.Top = y; win.Width = w; win.Height = h;
        }

        Window MakeWindow(UIElement panel)
        {
            var win = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                Topmost = true,
                ShowInTaskbar = false,
                ShowActivated = false,
                Focusable = false,
                ResizeMode = ResizeMode.NoResize,
                Content = panel,
                Opacity = 0,
                UseLayoutRounding = true,
                Title = "Notch"
            };
            win.SourceInitialized += (s, e) =>
            {
                IntPtr hwnd = new WindowInteropHelper(win).Handle;
                int ex = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE);
                ex |= Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW | Native.WS_EX_LAYERED | Native.WS_EX_NOACTIVATE;
                Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE, ex);
                // Keep the overlay out of screenshots, so agents never see it.
                if (!capturable) Native.SetWindowDisplayAffinity(hwnd, Native.WDA_EXCLUDEFROMCAPTURE);
            };
            windows.Add(win);
            return win;
        }

        UIElement EdgePanel(string side)
        {
            // A soft glow, strongest at the screen edge and fading inward. No hard line.
            var gradient = new LinearGradientBrush();
            switch (side)
            {
                case "top": gradient.StartPoint = new Point(0, 0); gradient.EndPoint = new Point(0, 1); break;
                case "bottom": gradient.StartPoint = new Point(0, 1); gradient.EndPoint = new Point(0, 0); break;
                case "left": gradient.StartPoint = new Point(0, 0); gradient.EndPoint = new Point(1, 0); break;
                default: gradient.StartPoint = new Point(1, 0); gradient.EndPoint = new Point(0, 0); break;
            }
            // Roughly a Gaussian falloff: bright at the edge, gone by the inner side.
            double[] at = { 0.00, 0.05, 0.12, 0.22, 0.36, 0.55, 0.78, 1.00 };
            byte[] alpha = { 0x99, 0x78, 0x55, 0x36, 0x1E, 0x0D, 0x04, 0x00 };
            for (int i = 0; i < at.Length; i++) gradient.GradientStops.Add(new GradientStop(WithAlpha(accent, alpha[i]), at[i]));
            return new Rectangle { Fill = Freeze(gradient) };
        }

        UIElement NotchPanel()
        {
            // [flare][body][flare]: the flares curve the notch into the top edge.
            var leftFlare = new ShapePath
            {
                Data = Geometry.Parse("M0,0 L12,0 L12,12 Q12,0 0,0 Z"),
                Fill = notchBrush, Width = Flare, Height = Flare, VerticalAlignment = VerticalAlignment.Top
            };
            var rightFlare = new ShapePath
            {
                Data = Geometry.Parse("M0,0 L12,0 Q0,0 0,12 Z"),
                Fill = notchBrush, Width = Flare, Height = Flare, VerticalAlignment = VerticalAlignment.Top
            };

            content = new StackPanel { Orientation = Orientation.Horizontal, Height = NotchHeight - 2, Margin = new Thickness(16, 0, 18, 0) };

            var wave = new StackPanel { Orientation = Orientation.Horizontal, Height = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
            bars = new Rectangle[4];
            for (int i = 0; i < bars.Length; i++)
            {
                bars[i] = new Rectangle
                {
                    Width = 2.5, Height = 3, RadiusX = 1.25, RadiusY = 1.25, Fill = accentBrush,
                    VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(i == 0 ? 0 : 2, 0, 0, 0)
                };
                wave.Children.Add(bars[i]);
            }

            var labelText = Text(label, whiteBrush, FontWeights.Medium);
            labelText.Margin = new Thickness(0, 0, 10, 0);
            actionText = Text("", accentBrush, FontWeights.Normal);
            actionText.MaxWidth = 240;
            actionText.TextTrimming = TextTrimming.CharacterEllipsis;
            actionText.Margin = new Thickness(0, 0, 10, 0);
            timeText = Text("0:00", dimBrush, FontWeights.Normal);
            System.Windows.Documents.Typography.SetNumeralAlignment(timeText, FontNumeralAlignment.Tabular);

            content.Children.Add(wave);
            content.Children.Add(labelText);
            content.Children.Add(actionText);
            content.Children.Add(timeText);

            var canvas = new Canvas();
            canvas.Children.Add(content);
            body = new Border
            {
                Background = notchBrush, CornerRadius = new CornerRadius(0, 0, 13, 13), Height = NotchHeight,
                VerticalAlignment = VerticalAlignment.Top, ClipToBounds = true, Child = canvas
            };

            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top };
            row.Children.Add(leftFlare);
            row.Children.Add(body);
            row.Children.Add(rightFlare);
            notchRoot = row;
            return row;
        }

        TextBlock Text(string text, Brush brush, FontWeight weight)
        {
            var t = new TextBlock
            {
                Text = text, Foreground = brush, FontSize = 12, FontWeight = weight, FontFamily = font,
                VerticalAlignment = VerticalAlignment.Center
            };
            TextOptions.SetTextFormattingMode(t, TextFormattingMode.Display);
            return t;
        }

        // ----- the loop -----

        void Tick()
        {
            ticks++;
            long now = watcher.Now;
            if (watcher.Paused && pauseUntil > 0 && now > pauseUntil) Resume();

            var snap = watcher.Read();
            bool demo = now < demoUntil;
            bool show = snap.Active || demo;
            if (show != visible)
            {
                visible = show;
                Fade(show);
                if (show) shownAction = null;
            }
            if (!visible) return;

            string text;
            long runMs;
            if (demo)
            {
                text = DemoSteps[(int)(((now - demoStart) / 2200) % DemoSteps.Length)];
                runMs = now - demoStart;
            }
            else
            {
                text = snap.SinceAction > 3500 || string.IsNullOrEmpty(snap.Action) ? "Thinking…" : snap.Action;
                runMs = snap.RunMs;
            }
            if (text != shownAction) ShowAction(text, shownAction == null);

            string time = FormatTime(runMs);
            if (time != shownTime)
            {
                bool longer = time.Length != shownTime.Length;
                shownTime = time;
                timeText.Text = time;
                if (longer) ResizeNotch(false);
            }

            DimNearPointer();
            if (ticks % 10 == 0) KeepOnTop();
        }

        void ShowAction(string text, bool immediately)
        {
            shownAction = text;
            int token = ++actionToken;
            if (immediately)
            {
                actionText.BeginAnimation(UIElement.OpacityProperty, null);
                actionText.Opacity = 1;
                actionText.Text = text;
                ResizeNotch(true);
                return;
            }
            var fadeOut = new DoubleAnimation(0, TimeSpan.FromMilliseconds(120));
            fadeOut.Completed += (s, e) =>
            {
                if (token != actionToken) return;
                actionText.Text = shownAction;
                ResizeNotch(false);
                actionText.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(150)));
            };
            actionText.BeginAnimation(UIElement.OpacityProperty, fadeOut);
        }

        void ResizeNotch(bool immediately)
        {
            // Re-measure now: a changed TextBlock only marks itself dirty, so without this
            // the panel would report the width of the previous text.
            content.InvalidateMeasure();
            content.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double target = Math.Ceiling(content.DesiredSize.Width);
            if (immediately || double.IsNaN(body.Width))
            {
                body.BeginAnimation(FrameworkElement.WidthProperty, null);
                body.Width = target;
                return;
            }
            var grow = new DoubleAnimation(target, TimeSpan.FromMilliseconds(450));
            grow.EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut };
            body.BeginAnimation(FrameworkElement.WidthProperty, grow);
        }

        void Fade(bool show)
        {
            int token = ++fadeToken;
            if (show)
            {
                dimmed = false;
                notchRoot.BeginAnimation(UIElement.OpacityProperty, null);
                notchRoot.Opacity = 1;
                StartWave();
            }
            foreach (var w in windows)
            {
                var win = w;
                if (show && !win.IsVisible) { win.Opacity = 0; win.Show(); }
                var a = new DoubleAnimation(show ? 1 : 0, TimeSpan.FromMilliseconds(show ? 300 : 450));
                if (!show)
                {
                    a.Completed += (s, e) =>
                    {
                        if (token != fadeToken) return;
                        win.Hide();
                        StopWave();
                    };
                }
                win.BeginAnimation(Window.OpacityProperty, a);
            }
            if (show) KeepOnTop();
        }

        void StartWave()
        {
            for (int i = 0; i < bars.Length; i++)
            {
                var a = new DoubleAnimation(3, 12, TimeSpan.FromMilliseconds(500));
                a.AutoReverse = true;
                a.RepeatBehavior = RepeatBehavior.Forever;
                a.BeginTime = TimeSpan.FromMilliseconds(150 * i);
                a.EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut };
                Timeline.SetDesiredFrameRate(a, 30);
                bars[i].BeginAnimation(FrameworkElement.HeightProperty, a);
            }
        }

        void StopWave()
        {
            foreach (var b in bars) b.BeginAnimation(FrameworkElement.HeightProperty, null);
        }

        void DimNearPointer()
        {
            Native.POINT p;
            if (!Native.GetCursorPos(out p)) return;
            double x = p.X / dpiScale, y = p.Y / dpiScale;
            double centre = SystemParameters.PrimaryScreenWidth / 2;
            double half = (body.ActualWidth + 2 * Flare) / 2 + 24;
            bool near = x > centre - half && x < centre + half && y < NotchHeight + 24;
            if (near == dimmed) return;
            dimmed = near;
            notchRoot.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(near ? 0.1 : 1, TimeSpan.FromMilliseconds(200)));
        }

        void KeepOnTop()
        {
            foreach (var w in windows)
            {
                IntPtr hwnd = new WindowInteropHelper(w).Handle;
                if (hwnd == IntPtr.Zero || !w.IsVisible) continue;
                Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
            }
        }

        static string FormatTime(long ms)
        {
            long s = Math.Max(0, ms / 1000);
            return (s / 60) + ":" + (s % 60).ToString("00");
        }

        // ----- tray icon and menu -----

        void BuildTray()
        {
            tray = new WinForms.NotifyIcon();
            tray.Icon = Icons.Tray();
            tray.Text = "Notch";
            var menu = new WinForms.ContextMenuStrip();
            statusItem = new WinForms.ToolStripMenuItem("Watching for AI agents") { Enabled = false };
            var preview = new WinForms.ToolStripMenuItem("Show a preview", null, (s, e) => StartDemo());
            pauseItem = new WinForms.ToolStripMenuItem("Pause for 1 hour", null, (s, e) => TogglePause());
            startupItem = new WinForms.ToolStripMenuItem("Start with Windows", null, (s, e) => ToggleStartup());
            startupItem.Checked = StartsWithWindows();
            updateItem = new WinForms.ToolStripMenuItem("Update", null, (s, e) => InstallUpdate()) { Visible = false };
            updateItem.Font = new Gdi.Font(updateItem.Font, Gdi.FontStyle.Bold);
            var check = new WinForms.ToolStripMenuItem("Check for Updates…", null, (s, e) => CheckForUpdates(true));
            var about = new WinForms.ToolStripMenuItem("About Notch " + Updater.Current, null, (s, e) => OpenUrl(Homepage));
            var quit = new WinForms.ToolStripMenuItem("Quit Notch", null, (s, e) => Quit());
            menu.Items.AddRange(new WinForms.ToolStripItem[]
            {
                updateItem, statusItem, new WinForms.ToolStripSeparator(), preview, pauseItem, startupItem,
                new WinForms.ToolStripSeparator(), check, about, quit
            });
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += (s, e) => StartDemo();
            tray.BalloonTipClicked += (s, e) => { if (balloonIsUpdate) InstallUpdate(); };
            tray.Visible = true;
        }

        void Balloon(string title, string text, bool isUpdate)
        {
            balloonIsUpdate = isUpdate;
            tray.ShowBalloonTip(8000, title, text, WinForms.ToolTipIcon.None);
        }

        // ----- updates -----

        void CheckForUpdates(bool manual)
        {
            var t = new Thread(() =>
            {
                string latest = null;
                try { latest = Updater.Latest(); }
                catch (Exception ex) { Log("Update check: " + ex.Message); }
                app.Dispatcher.BeginInvoke(new Action(() => OnUpdateChecked(latest, manual)));
            });
            t.IsBackground = true;
            t.Start();
        }

        void OnUpdateChecked(string latest, bool manual)
        {
            if (Updater.IsNewer(latest))
            {
                updateVersion = latest;
                if (!updating)
                {
                    updateItem.Text = "Update to Notch " + latest;
                    updateItem.Visible = true;
                }
                tray.Text = "Notch: version " + latest + " is available";
                if (updateAtStart) { InstallUpdate(); return; }
                // Tell people once per version; the menu item stays until they update.
                if (manual || FirstTimeToldAbout(latest))
                    Balloon("Notch " + latest + " is available", "Click here to update. Notch restarts in a few seconds.", true);
            }
            else if (manual)
            {
                if (latest == null) Balloon("Couldn't check for updates", "Notch couldn't reach GitHub. Check your connection and try again.", false);
                else Balloon("Notch is up to date", "You have the newest version, " + Updater.Current + ".", false);
            }
        }

        static bool FirstTimeToldAbout(string version)
        {
            try
            {
                string file = System.IO.Path.Combine(DataDir, "update-notified");
                if (File.Exists(file) && File.ReadAllText(file).Trim() == version) return false;
                Directory.CreateDirectory(DataDir);
                File.WriteAllText(file, version);
            }
            catch (Exception ex) { Log(ex.ToString()); }
            return true;
        }

        void InstallUpdate()
        {
            if (updating || updateVersion == null) return;
            updating = true;
            string version = updateVersion;
            updateItem.Text = "Updating to " + version + "…";
            updateItem.Enabled = false;
            var t = new Thread(() =>
            {
                Exception error = null;
                try { Updater.Install(version); }
                catch (Exception ex) { error = ex; }
                app.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (error == null)
                    {
                        try
                        {
                            // The new copy waits for this one to quit, then takes over.
                            Process.Start(new ProcessStartInfo(Updater.ExePath, "--updated --quiet") { UseShellExecute = false });
                            Quit();
                            return;
                        }
                        catch (Exception ex) { error = ex; }
                    }
                    Log("Update: " + error);
                    updating = false;
                    updateItem.Text = "Update to Notch " + version;
                    updateItem.Enabled = true;
                    Balloon("Couldn't update Notch", "Opening the download page so you can update it yourself.", false);
                    OpenUrl(Homepage + "/releases/latest");
                }));
            });
            t.IsBackground = true;
            t.Start();
        }

        void Welcome()
        {
            if (quiet) return;
            try
            {
                string marker = System.IO.Path.Combine(DataDir, "welcomed");
                if (File.Exists(marker)) return;
                Directory.CreateDirectory(DataDir);
                File.WriteAllText(marker, DateTime.UtcNow.ToString("o"));
                Balloon("Notch is running",
                    "It lights up when an AI agent takes over your mouse or keyboard. Right-click the tray icon for options.",
                    false);
            }
            catch (Exception ex) { Log(ex.ToString()); }
        }

        void StartDemo()
        {
            demoStart = watcher.Now;
            demoUntil = demoStart + DemoSteps.Length * 2200;
        }

        void TogglePause()
        {
            if (watcher.Paused) { Resume(); return; }
            watcher.Paused = true;
            pauseUntil = watcher.Now + 60 * 60 * 1000;
            statusItem.Text = "Paused until " + DateTime.Now.AddHours(1).ToShortTimeString();
            pauseItem.Text = "Resume";
        }

        void Resume()
        {
            watcher.Paused = false;
            pauseUntil = -1;
            statusItem.Text = "Watching for AI agents";
            pauseItem.Text = "Pause for 1 hour";
        }

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        static bool StartsWithWindows()
        {
            using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
                return key != null && key.GetValue("Notch") != null;
        }

        void ToggleStartup()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (StartsWithWindows()) key.DeleteValue("Notch", false);
                    else key.SetValue("Notch", "\"" + Process.GetCurrentProcess().MainModule.FileName + "\" --quiet");
                }
            }
            catch (Exception ex) { Log(ex.ToString()); }
            startupItem.Checked = StartsWithWindows();
        }

        static void OpenUrl(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
        }

        void ListenForSecondLaunch()
        {
            // Opening Notch again while it runs shows the preview instead of a second copy.
            var signal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\NotchShowPreview");
            var t = new Thread(() =>
            {
                while (true)
                {
                    signal.WaitOne();
                    app.Dispatcher.BeginInvoke(new Action(StartDemo));
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        public void Quit()
        {
            watcher.Stop();
            if (tray != null) { tray.Visible = false; tray.Dispose(); }
            app.Shutdown();
        }

        // ----- settings and helpers -----

        void LoadSettings()
        {
            // Optional: %APPDATA%\Notch\settings.json
            // { "label": "AI is using your computer", "accent": "#FF9F45", "idleSeconds": 25, "checkForUpdates": true }
            try
            {
                string file = System.IO.Path.Combine(DataDir, "settings.json");
                if (!File.Exists(file)) return;
                var values = new System.Web.Script.Serialization.JavaScriptSerializer()
                    .Deserialize<Dictionary<string, object>>(File.ReadAllText(file));
                object v;
                if (values.TryGetValue("label", out v) && v is string && ((string)v).Trim().Length > 0) label = ((string)v).Trim();
                if (values.TryGetValue("accent", out v) && v is string) accent = (Color)ColorConverter.ConvertFromString((string)v);
                if (values.TryGetValue("idleSeconds", out v)) watcher.IdleMs = (long)(Convert.ToDouble(v) * 1000);
                if (values.TryGetValue("checkForUpdates", out v) && v is bool) checkForUpdates = (bool)v;
            }
            catch (Exception ex) { Log("settings.json: " + ex.Message); }
        }

        static Color WithAlpha(Color c, byte a) { return Color.FromArgb(a, c.R, c.G, c.B); }

        static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }

        public static void Log(string text)
        {
            try
            {
                Directory.CreateDirectory(DataDir);
                File.AppendAllText(System.IO.Path.Combine(DataDir, "notch.log"), DateTime.Now.ToString("s") + "  " + text + Environment.NewLine);
            }
            catch { }
        }
    }

    /// <summary>The app icon: a dark tile with the orange frame and the notch.</summary>
    internal static class Icons
    {
        static readonly Gdi.Color Dark = Gdi.Color.FromArgb(255, 18, 18, 20);
        static readonly Gdi.Color Orange = Gdi.Color.FromArgb(255, 0xFF, 0x9F, 0x45);

        public static Gdi.Bitmap Draw(int s)
        {
            var bmp = new Gdi.Bitmap(s, s, Gdi.Imaging.PixelFormat.Format32bppArgb);
            using (var g = Gdi.Graphics.FromImage(bmp))
            {
                g.SmoothingMode = Gdi.Drawing2D.SmoothingMode.AntiAlias;
                g.PixelOffsetMode = Gdi.Drawing2D.PixelOffsetMode.HighQuality;
                using (var tile = Rounded(0, 0, s, s, s * 0.22f))
                using (var brush = new Gdi.SolidBrush(Dark))
                    g.FillPath(brush, tile);

                float inset = s * 0.17f, stroke = Math.Max(1.4f, s * 0.075f);
                using (var frame = Rounded(inset, inset, s - 2 * inset, s - 2 * inset, s * 0.09f))
                using (var pen = new Gdi.Pen(Orange, stroke))
                    g.DrawPath(pen, frame);

                float nw = s * 0.38f, nh = s * 0.15f, nx = (s - nw) / 2, ny = inset - stroke;
                using (var notch = BottomRounded(nx, ny, nw, nh + stroke, nh * 0.7f))
                using (var brush = new Gdi.SolidBrush(Dark))
                    g.FillPath(brush, notch);
            }
            return bmp;
        }

        public static Gdi.Icon Tray()
        {
            int size = WinForms.SystemInformation.SmallIconSize.Width;
            using (var bmp = Draw(Math.Max(16, size)))
                return Gdi.Icon.FromHandle(bmp.GetHicon());
        }

        /// <summary>Writes a multi-size .ico (PNG entries); build.ps1 embeds it in Notch.exe.</summary>
        public static void Export(string path)
        {
            int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 256 };
            var images = new List<byte[]>();
            foreach (int s in sizes)
            {
                using (var bmp = Draw(s))
                using (var ms = new MemoryStream())
                {
                    bmp.Save(ms, Gdi.Imaging.ImageFormat.Png);
                    images.Add(ms.ToArray());
                }
            }
            using (var file = File.Create(path))
            using (var w = new BinaryWriter(file))
            {
                w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
                int offset = 6 + 16 * sizes.Length;
                for (int i = 0; i < sizes.Length; i++)
                {
                    byte d = (byte)(sizes[i] >= 256 ? 0 : sizes[i]);
                    w.Write(d); w.Write(d); w.Write((byte)0); w.Write((byte)0);
                    w.Write((short)1); w.Write((short)32);
                    w.Write(images[i].Length); w.Write(offset);
                    offset += images[i].Length;
                }
                foreach (var img in images) w.Write(img);
            }
        }

        static Gdi.Drawing2D.GraphicsPath Rounded(float x, float y, float w, float h, float r)
        {
            var p = new Gdi.Drawing2D.GraphicsPath();
            float d = r * 2;
            p.AddArc(x, y, d, d, 180, 90);
            p.AddArc(x + w - d, y, d, d, 270, 90);
            p.AddArc(x + w - d, y + h - d, d, d, 0, 90);
            p.AddArc(x, y + h - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        static Gdi.Drawing2D.GraphicsPath BottomRounded(float x, float y, float w, float h, float r)
        {
            var p = new Gdi.Drawing2D.GraphicsPath();
            float d = r * 2;
            p.AddLine(x, y, x + w, y);
            p.AddArc(x + w - d, y + h - d, d, d, 0, 90);
            p.AddArc(x, y + h - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    public static class Program
    {
        [STAThread]
        public static int Main(string[] args)
        {
            int icon = Array.IndexOf(args, "--export-icon");
            if (icon >= 0 && icon + 1 < args.Length)
            {
                Icons.Export(args[icon + 1]);
                return 0;
            }

            bool first;
            using (var mutex = new Mutex(true, @"Local\NotchAgentOverlay", out first))
            {
                // Right after an update the old copy may still be closing: wait for it.
                if (!first && Array.IndexOf(args, "--updated") >= 0)
                {
                    try { first = mutex.WaitOne(TimeSpan.FromSeconds(15)); }
                    catch (AbandonedMutexException) { first = true; }
                }
                if (!first)
                {
                    try { using (var signal = EventWaitHandle.OpenExisting(@"Local\NotchShowPreview")) signal.Set(); }
                    catch { }
                    return 0;
                }

                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.DispatcherUnhandledException += (s, e) =>
                {
                    NotchApp.Log(e.Exception.ToString());
                    e.Handled = true;
                };
                AppDomain.CurrentDomain.UnhandledException += (s, e) => NotchApp.Log(e.ExceptionObject.ToString());

                var notch = new NotchApp(app, args);
                app.Startup += (s, e) => notch.Start();
                app.Run();
                GC.KeepAlive(mutex);
            }
            return 0;
        }
    }
}
