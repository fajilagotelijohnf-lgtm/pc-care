// The window: one WebView2 page that can only load the app's own files, and a message bridge to the request table in Core.cs.
// No local web server, no network: the page is served from the web folder beside the exe, everything else is refused.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

namespace LaptopCare
{
    static class Program
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int RegisterWindowMessageW(string name);
        [DllImport("user32.dll")] static extern bool PostMessageW(IntPtr h, int msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int pid);
        public static readonly int ShowMessage = RegisterWindowMessageW("LaptopCare.Show");

        [STAThread]
        static int Main(string[] args)
        {
            if (Elevated.IsHelper(args)) return Elevated.Main(args);
            bool first; using (new Mutex(true, @"Local\LaptopCare.Window", out first))
            {
                if (!first) { AllowSetForegroundWindow(-1); PostMessageW(new IntPtr(0xFFFF), ShowMessage, IntPtr.Zero, IntPtr.Zero); return 0; } // the open window comes to the front instead
                AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.Error("app", e.ExceptionObject as Exception ?? new Exception("unknown"));
                Application.ThreadException += (s, e) => Log.Error("window", e.Exception);
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
                ThreadPool.SetMinThreads(16, 16);
                RegisterAll();
                Task.Run(() => { try { Organizer.Recover(); } catch (Exception e) { Log.Error("recover", e); } });   // a move that a power cut stopped gets its place in the history
                Application.Run(new Window(args));
            }
            return 0;
        }

        // Every module has a static Register() that adds its requests.
        public static void RegisterAll()
        {
            foreach (var t in typeof(Program).Assembly.GetTypes().Where(t => t.Namespace == "LaptopCare"))
            {
                var m = t.GetMethod("Register", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static, null, Type.EmptyTypes, null);
                if (m != null) try { m.Invoke(null, null); } catch (Exception e) { Log.Error("register " + t.Name, e.InnerException ?? e); }
            }
        }
    }

    sealed class Window : Form
    {
        const string Host = "laptop-care.example", Start = "https://" + Host + "/index.html";   // .example never exists on the internet
        readonly WebView2 _view = new WebView2 { Dock = DockStyle.Fill };
        readonly Label _notice = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, Font = new Font("Segoe UI", 11f), Visible = false, Padding = new Padding(40) };
        readonly ConcurrentDictionary<long, KeyValuePair<string, CancellationTokenSource>> _running = new ConcurrentDictionary<long, KeyValuePair<string, CancellationTokenSource>>();
        readonly string[] _args; bool _closeAnyway, _ready;

        // Requests that change something. The window asks before it closes while one of these runs.
        static readonly string[] Changing = { "cleaner.clean", "organizer.apply", "organizer.applySaved", "organizer.savePlan", "explorer.recycle", "history.undo", "admin.run", "optimizer.fix", "startup.set", "cleaner.checkWindows", "device.driveDetails" };

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attribute, ref int value, int size);
        [DllImport("user32.dll")] static extern bool FlashWindowEx(ref FlashInfo info);
        [StructLayout(LayoutKind.Sequential)] struct FlashInfo { public int Size; public IntPtr Window; public uint Flags; public uint Count; public int Timeout; }

        public Window(string[] args)
        {
            _args = args; Text = AppInfo.Name; AutoScaleMode = AutoScaleMode.Dpi; StartPosition = FormStartPosition.Manual;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            Controls.Add(_view); Controls.Add(_notice);
            _view.DefaultBackgroundColor = BackColor = Dark ? Color.FromArgb(18, 23, 21) : Color.FromArgb(233, 236, 234); _notice.ForeColor = Dark ? Color.Gainsboro : Color.FromArgb(23, 33, 30);
            SystemEvents.UserPreferenceChanged += OnPreference;
            Load += async (s, e) => { Place(); Dress(); try { await Open(); } catch (Exception x) { Log.Error("webview", x); Tell(x is WebView2RuntimeNotFoundException ? "PC Care needs Microsoft Edge WebView2, which comes with Windows 11.\nInstall it from Microsoft, then open PC Care again." : "The window could not be opened.\n" + x.Message); } };
        }

        // ---- look and place -----------------------------------------------------------------------------------------

        static bool Dark { get { try { using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize")) return k != null && Convert.ToInt32(k.GetValue("AppsUseLightTheme", 1)) == 0; } catch { return false; } } }

        void OnPreference(object s, UserPreferenceChangedEventArgs e) { if (e.Category == UserPreferenceCategory.General && IsHandleCreated) BeginInvoke(new Action(Dress)); }

        // The title bar takes the color of the page under it (Windows 11).
        void Dress()
        {
            int dark = Dark ? 1 : 0, caption = Dark ? 0x00151712 /* 0x00BBGGRR */ : 0x00EAECE9, text = Dark ? 0x00DCE3DE : 0x001E2117;
            DwmSetWindowAttribute(Handle, 20, ref dark, 4); DwmSetWindowAttribute(Handle, 35, ref caption, 4); DwmSetWindowAttribute(Handle, 36, ref text, 4);
            BackColor = Dark ? Color.FromArgb(18, 23, 21) : Color.FromArgb(233, 236, 234);
        }

        void Place()
        {
            float scale = DeviceDpi / 96f; MinimumSize = new Size((int)(980 * scale), (int)(640 * scale));
            var area = Screen.PrimaryScreen.WorkingArea; var size = new Size(Math.Min(area.Width, (int)(1280 * scale)), Math.Min(area.Height, (int)(840 * scale)));
            var saved = Settings.All.Obj("window"); var bounds = new Rectangle(saved.Int("x"), saved.Int("y"), saved.Int("w"), saved.Int("h"));
            bool usable = bounds.Width >= 400 && bounds.Height >= 300 && Screen.AllScreens.Any(x => { var v = Rectangle.Intersect(x.WorkingArea, bounds); return v.Width > 200 && v.Height > 150; });
            Bounds = usable ? bounds : new Rectangle(area.X + (area.Width - size.Width) / 2, area.Y + (area.Height - size.Height) / 2, size.Width, size.Height);
            if (saved.Bool("max")) WindowState = FormWindowState.Maximized;
        }

        void Tell(string message) { _view.Visible = false; _notice.Text = message; _notice.Visible = true; }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Program.ShowMessage) Front();
            base.WndProc(ref m);
        }

        void Front() { if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal; Show(); Activate(); }

        // ---- a calibration needs the owner at the charger -----------------------------------------------------------

        NotifyIcon _tray; string _called;

        // The page shows the reminder itself. When the window is not in front, the taskbar button flashes and Windows shows a message, once per reminder.
        void Call(object state)
        {
            var s = new Args(Json.Parse(Json.Write(state))); var needs = s.Str("needs"); var title = s.Bool("active") && (needs == "plug" || needs == "unplug") ? s.Str("title") : null;
            try
            {
                if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action(() =>
                {
                    if (title == _called) return; _called = title;
                    if (_tray != null) _tray.Visible = false;
                    if (title == null || ActiveForm == this) return;
                    var flash = new FlashInfo { Size = Marshal.SizeOf(typeof(FlashInfo)), Window = Handle, Flags = 3 | 12 }; FlashWindowEx(ref flash);   // the button and the title bar, until the window comes to the front
                    if (_tray == null) { _tray = new NotifyIcon { Icon = Icon, Text = AppInfo.Name }; _tray.BalloonTipClicked += (o, e) => Front(); _tray.MouseClick += (o, e) => Front(); }
                    var text = s.Str("message") ?? title; if (text.Length > 250) text = text.Substring(0, text.LastIndexOf(". ", 250, StringComparison.Ordinal) + 1); if (text == "") text = title;
                    _tray.Visible = true; _tray.ShowBalloonTip(20000, title, text, ToolTipIcon.Info);
                }));
            }
            catch (InvalidOperationException) { } // the window is closing
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // While something is being cleaned or moved, the page asks first. Windows shutting down is never held up.
            if (!_closeAnyway && _ready && e.CloseReason == CloseReason.UserClosing)
            {
                var busy = _running.Values.Select(r => r.Key).Where(m => Changing.Contains(m)).Distinct().ToList();
                var calibration = Rpc.Ask("battery.calibration.state"); if (calibration != null && calibration.Bool("active")) busy.Add("battery.calibration");
                if (busy.Count > 0) { e.Cancel = true; _closeAnyway = true; Post(new { @event = "app.closeAsked", data = new { busy } }); return; } // a second try closes, even when the page does not answer
            }
            foreach (var r in _running.Values) r.Value.Cancel();
            try { var b = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds; Settings.Set("window", new { x = b.X, y = b.Y, w = b.Width, h = b.Height, max = WindowState == FormWindowState.Maximized }); } catch (Exception x) { Log.Error("window", x); }
            for (int i = 0; i < 50 && _running.Values.Any(r => Changing.Contains(r.Key)); i++) Thread.Sleep(100); // let the file being moved right now finish
            SystemEvents.UserPreferenceChanged -= OnPreference; if (_tray != null) _tray.Dispose();
            base.OnFormClosing(e);
        }

        // ---- the page -----------------------------------------------------------------------------------------------

        async Task Open()
        {
            var environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(AppInfo.DataDir, "window"), new CoreWebView2EnvironmentOptions("--disable-background-networking --disable-component-update --disable-features=Translate"));
            await _view.EnsureCoreWebView2Async(environment);
            var core = _view.CoreWebView2; var s = core.Settings;
            s.AreDefaultContextMenusEnabled = s.AreDevToolsEnabled = s.AreHostObjectsAllowed = s.IsStatusBarEnabled = s.AreBrowserAcceleratorKeysEnabled = s.IsGeneralAutofillEnabled = s.IsPasswordAutosaveEnabled = s.IsSwipeNavigationEnabled = false;
            s.IsBuiltInErrorPageEnabled = false; s.IsZoomControlEnabled = true;
            core.Profile.PreferredColorScheme = CoreWebView2PreferredColorScheme.Auto;
            core.SetVirtualHostNameToFolderMapping(Host, Path.Combine(AppInfo.ExeDir, "web"), CoreWebView2HostResourceAccessKind.DenyCors);
            core.NavigationStarting += (o, e) => { if (!Ours(e.Uri)) e.Cancel = true; };
            core.FrameNavigationStarting += (o, e) => e.Cancel = true;
            core.NewWindowRequested += (o, e) => e.Handled = true;
            core.DownloadStarting += (o, e) => e.Cancel = true;
            core.PermissionRequested += (o, e) => e.State = CoreWebView2PermissionState.Deny;
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (o, e) => { if (!Ours(e.Request.Uri) && !e.Request.Uri.StartsWith("data:", StringComparison.Ordinal)) e.Response = environment.CreateWebResourceResponse(null, 403, "Blocked", ""); };
            core.ProcessFailed += (o, e) => { Log.Write("webview", "process failed: " + e.ProcessFailedKind); if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited || e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive) BeginInvoke(new Action(core.Reload)); };
            core.WebMessageReceived += (o, e) => { if (Ours(e.Source)) Receive(e.WebMessageAsJson); };
            bool minimized = false;
            Resize += (o, e) => {
                bool next = WindowState == FormWindowState.Minimized;
                if (next == minimized) return;
                minimized = next;
                if (_ready) Post(new { @event = "app.minimized", data = next });
            };
            core.NavigationCompleted += (o, e) => { _ready = e.IsSuccess;
                minimized = WindowState == FormWindowState.Minimized;
                if (_ready && minimized) Post(new { @event = "app.minimized", data = true });
                if (!e.IsSuccess) Tell("The window could not be opened. Install PC Care again."); };
            core.Navigate(Start);
        }

        static bool Ours(string uri) { return uri != null && uri.StartsWith("https://" + Host + "/", StringComparison.OrdinalIgnoreCase); }

        // {id, method, params} from the page, or {cancel: id}.
        void Receive(string json)
        {
            Args a; try { a = new Args(Json.Parse(json)); } catch { return; }
            if (a.Has("cancel")) { KeyValuePair<string, CancellationTokenSource> r; if (_running.TryGetValue(a.Long("cancel"), out r)) r.Value.Cancel(); return; }
            long id = a.Long("id"); var method = a.Str("method") ?? "";
            if (method == "app.close") { _closeAnyway = a.Obj("params").Bool("anyway"); if (_closeAnyway) BeginInvoke(new Action(Close)); return; }
            if (method == "app.minimize") { _closeAnyway = false; WindowState = FormWindowState.Minimized; return; }
            var cancel = new CancellationTokenSource(); _running[id] = new KeyValuePair<string, CancellationTokenSource>(method, cancel);
            Task.Factory.StartNew(() =>
            {
                object reply;
                try { reply = new { id, ok = true, result = Rpc.Invoke(method, a.Obj("params"), new RpcContext { Cancel = cancel.Token, Emit = (name, data) => { Post(new { @event = name, data, id }); if (name == "battery.calibration") Call(data); } }) }; }
                catch (Exception e)
                {
                    var inner = e; while (inner is AggregateException && inner.InnerException != null) inner = inner.InnerException;
                    if (inner is OperationCanceledException) reply = new { id, ok = false, error = new { kind = "stopped", message = "Stopped." } };
                    else if (inner is UserError) reply = new { id, ok = false, error = new { kind = "user", message = inner.Message } };
                    else { Log.Error(method, inner); reply = new { id, ok = false, error = new { kind = "fault", message = "This did not work. The reason was saved in the app's log." } }; }
                }
                KeyValuePair<string, CancellationTokenSource> done; if (_running.TryRemove(id, out done)) done.Value.Dispose();
                Post(reply);
            }, TaskCreationOptions.LongRunning);
        }

        void Post(object message)
        {
            string json; try { json = Json.Write(message); } catch (Exception e) { Log.Error("answer", e); return; }
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action(() => { try { if (_view.CoreWebView2 != null) _view.CoreWebView2.PostWebMessageAsJson(json); } catch (Exception e) { Log.Error("post", e); } })); }
            catch (InvalidOperationException) { } // the window is closing
        }
    }

    // Small things the page may ask the app itself.
    public static class App
    {
        // Windows' own pages and tools the page may open. Names only: the page never sends a path or a command.
        static readonly Regex SettingsPage = new Regex(@"^ms-settings:[a-z][a-z0-9\-]{0,60}$", RegexOptions.Compiled);
        static readonly string[] Choices = { "welcomeSeen" };

        static void Open(string file, string arguments = "") { Process.Start(new ProcessStartInfo(file, arguments) { UseShellExecute = true }); }

        public static void Register()
        {
            Rpc.On("app.info", (a, c) => new { name = AppInfo.Name, version = AppInfo.Version, freeBytes = Disk.FreeBytes(Known.SystemDrive), totalBytes = Disk.TotalBytes(Known.SystemDrive), choices = Settings.All.Raw.Where(x => Choices.Contains(x.Key)).ToDictionary(x => x.Key, x => x.Value) });
            Rpc.On("app.space", (a, c) => new { freeBytes = Disk.FreeBytes(Known.SystemDrive), totalBytes = Disk.TotalBytes(Known.SystemDrive) });
            Rpc.On("app.choose", (a, c) => { var name = a.Str("name"); if (!Choices.Contains(name)) throw new UserError("That choice is not known."); Settings.Set(name, a.Bool("value")); return new { ok = true }; });
            Rpc.On("app.openSettings", (a, c) => { var page = a.Str("page") ?? a.Str("uri") ?? ""; if (!SettingsPage.IsMatch(page)) throw new UserError("That Settings page cannot be opened from here."); Open(page); return new { ok = true }; });
            Rpc.On("app.openTool", (a, c) =>
            {
                switch (a.Str("tool"))
                {
                    case "startup": Open(Path.Combine(Known.Windows, @"System32\Taskmgr.exe"), "/0 /startup"); break;
                    case "task-manager": Open(Path.Combine(Known.Windows, @"System32\Taskmgr.exe")); break;
                    case "recycle-bin": Open(Path.Combine(Known.Windows, "explorer.exe"), "shell:RecycleBinFolder"); break;
                    case "downloads": Open(Path.Combine(Known.Windows, "explorer.exe"), "shell:Downloads"); break;
                    default: throw new UserError("That tool cannot be opened from here.");
                }
                return new { ok = true };
            });
        }
    }
}
