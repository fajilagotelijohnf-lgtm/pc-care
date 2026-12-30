// How Windows is set up: what is already right, what could be better, and a switch for the few things that are safe to change.
//  - Reading: every group of facts is read in parallel; what Windows does not answer in time stays "Unknown".
//  - Judging: one function turns the facts into items. It never touches Windows, so tests can try any situation.
//  - Changing: only the fixes in the table below, one at a time, checked afterwards and written down with a way back.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace LaptopCare
{
    public static class Optimizer
    {
        // ---- the facts; null means unknown --------------------------------------------------------------------------

        internal sealed class Screen { public string Device; public int Hz; public bool Dynamic; }
        internal sealed class VideoApp { public string Name, Path; public int Choice; public bool Heavy; }  // Choice: 0 Windows decides, 1 power saving, 2 high performance

        internal sealed class Facts
        {
            public bool Desktop, ReadOnlyDisplay;
            public bool ScreenRead; public Screen Screen;                                               // no Screen: the PC's own one is off
            public Guid? Plan; public uint? ScreenBattery, ScreenPlugged, SleepBattery, SleepPlugged, LidBattery, LidPlugged, EnergySaver; // seconds; lid: 0 nothing, 1 sleep, 2 hibernate, 3 shut down; percent
            public Guid? ModeBattery, ModePlugged; public bool? FastStartup, Hibernation;
            public bool? Transparency, Animations;
            public bool EdgeInstalled; public Startup.Item EdgeStart; public int EdgeProcesses; public bool EdgeWindow; public Dictionary<string, Elevated.ServiceState> Services;
            public Dictionary<string, int?> Sense; public bool? Trim, Protection, PageFileByWindows; public long? Optimized, RestorePoint, CopiesGone, CopyGone;   // when Windows last removed all restore points to make room, and when only the oldest one
            public List<VideoApp> Apps; public string Card; public bool? Scheduling, ChromeGraphics;
            public string Antivirus; public bool? AntivirusOn, Firewall, SmartScreen, RestartWaiting; public long? Updated, PausedUntil;
        }

        internal interface IMachine
        {
            Facts Read(string group);                                                                   // null: everything
            Startup.IValues Values { get; }
            void SetBattery(Guid plan, Guid area, Guid setting, uint value);                            // a power setting for "on battery"
            void To60(Screen screen);                                                                   // the only refresh rate this app ever sets
            int[] Animations { get; set; }                                                              // the seven values behind the one switch in Settings
            void ColorsChanged();
            Args Admin(string task, RpcContext ctx);
        }

        // ---- judging ------------------------------------------------------------------------------------------------

        internal sealed class Item
        {
            public string Id, Title, Status, Current, Recommended, Detail, OpenSettings; public object List; public bool OnlyShown; // OnlyShown: there is a fix, but not for this situation
            public string Group { get { return Id.Substring(0, Id.IndexOf('-')); } }
            public Fix Fix { get { Fix f; return (Status == "recommended" || Status == "optional") && !OnlyShown && Fixes.TryGetValue(Id, out f) ? f : null; } }
            public object Json { get { var f = Fix; return new { id = Id, group = Group, title = Title, status = Status, current = Current, recommended = Recommended, detail = Detail, canFix = f != null, fixLabel = f == null ? null : f.Label, needsAdmin = f != null && f.NeedsAdmin, reversible = f != null && f.Undo != null, openSettings = OpenSettings, list = List }; } }
        }

        static readonly object[] Groups = new object[]
        {
            new { id = "display", title = "Display" }, new { id = "power", title = "Power" }, new { id = "look", title = "Look And Feel" }, new { id = "background", title = "Background Activity" },
            new { id = "storage", title = "Storage" }, new { id = "graphics", title = "Graphics" }, new { id = "security", title = "Security" }
        };

        static readonly Guid Balanced = Guid.Empty, Efficiency = new Guid("961cc777-2547-4f9d-8174-7d86181b8a7a"), Better = new Guid("3af9b8d9-7c97-431d-ad78-34a8bfea439f"), Performance = new Guid("ded574b5-45a0-4f42-8737-46345c09c238");
        static string ModeName(Guid g) { return g == Balanced ? "Balanced" : g == Efficiency ? "Best Power Efficiency" : g == Better ? "Better Performance" : g == Performance ? "Best Performance" : "Custom"; }

        static string Plural(long n, string one, string many) { return n.ToString("N0", CultureInfo.InvariantCulture) + " " + (n == 1 ? one : many); }
        static string After(uint seconds) { return seconds == 0 ? "Never" : seconds < 60 ? "After " + Plural(seconds, "Second", "Seconds") : seconds % 3600 == 0 ? "After " + Plural(seconds / 3600, "Hour", "Hours") : "After " + Plural((seconds + 30) / 60, "Minute", "Minutes"); }
        static string Lid(uint action) { return action == 0 ? "Nothing Happens" : action == 1 ? "Sleep" : action == 2 ? "Hibernate" : action == 3 ? "Shut Down" : "Custom"; }
        static string Day(long ms) { return Time.FromMs(ms).ToLocalTime().ToString("MMMM d, yyyy", CultureInfo.InvariantCulture); }
        static bool Within(long ms, int days) { return Time.NowMs - ms <= days * 86400000L; }

        // The list while it is being filled.
        sealed class Page
        {
            public readonly List<Item> Items = new List<Item>();
            public Item Add(string id, string title, string status, string current, string recommended, string detail, string open)
            {
                var i = new Item { Id = id, Title = title, Status = status, Current = current, Recommended = status == "good" || status == "info" ? null : recommended, Detail = detail, OpenSettings = open };
                Items.Add(i); return i;
            }
            public void Unknown(string id, string title, string open) { Add(id, title, "info", "Unknown", null, "Windows did not answer this time." + (open == null ? "" : " You can look it up in Settings."), open); }
        }

        internal static List<Item> Judge(Facts f)
        {
            var page = new Page(); JudgeDisplay(f, page); JudgePower(f, page); JudgeLook(f, page); JudgeBackground(f, page); JudgeStorage(f, page); JudgeGraphics(f, page); JudgeSecurity(f, page);
            if (f.Desktop) page.Items.RemoveAll(i => i.Id.StartsWith("display-") || i.Id.EndsWith("-battery") || i.Id == "power-lid-plugged" || i.Id == "power-energy-saver" || i.Id == "power-mode" || i.Id == "power-hibernation");
            return page.Items;
        }

        static void JudgeDisplay(Facts f, Page page)
        {
            const string open = "ms-settings:display-advanced"; string rate = "Screen Refresh Rate", dynamic = "Dynamic Refresh Rate"; var s = f.Screen;
            if (!f.ScreenRead) { page.Unknown("display-refresh", rate, open); page.Unknown("display-dynamic", dynamic, open); return; }
            if (f.ReadOnlyDisplay)
            {
                page.Add("display-refresh", rate, "info", s == null ? "External Display" : s.Hz + " Hz", null, "See Device for each connected display. PC Care leaves the refresh rate unchanged.", open);
                return;
            }
            if (s == null) { page.Add("display-refresh", rate, "info", "Screen Is Off", null, "Only an outside screen is in use, so there is nothing to check on the PC's own one.", open); return; }
            // 59 is how Windows names 59.94 Hz, which is the same setting for the eye and the battery.
            if (s.Hz == 60 || s.Hz == 59) page.Add("display-refresh", rate, "good", s.Hz + " Hz", null, "The PC's screen runs at 60 Hz, as it should.", open);
            else page.Add("display-refresh", rate, "recommended", s.Hz + " Hz", "60 Hz", "The PC's screen should run at 60 Hz. This only brings it back to 60 Hz; the size of everything stays the same.", open);
            if (!s.Dynamic) page.Add("display-dynamic", dynamic, "good", "Off", null, "The refresh rate stays the same all the time.", open);
            else page.Add("display-dynamic", dynamic, "recommended", "On", "Off", "Windows changes the refresh rate by itself. Turn this off in Settings, so the screen stays at 60 Hz.", open);
        }

        static void JudgePower(Facts f, Page page)
        {
            const string open = "ms-settings:powersleep";
            Action<string, string, uint?, uint, uint, string, string> idle = (id, title, seconds, best, fine, good, bad) =>
            {
                if (seconds == null) { page.Unknown(id, title, open); return; }
                bool never = seconds == 0; var status = !never && seconds <= best ? "good" : !never && seconds <= fine ? "optional" : "recommended";
                page.Add(id, title, status, After(seconds.Value), After(best), status == "good" ? good : bad, open);
            };
            idle("power-screen-battery", "Screen Off On Battery", f.ScreenBattery, 300, 600, "The screen turns off when you step away, so the battery lasts longer.", "The screen keeps using the battery while nobody looks at it.");
            idle("power-sleep-battery", "Sleep On Battery", f.SleepBattery, 900, 1800, "The PC sleeps when you step away, so the battery is not empty when you come back.", "The PC stays awake for a long time on battery and can be empty when you come back.");
            if (f.LidBattery == null) page.Unknown("power-lid-battery", "Closing The Lid On Battery", open);
            else if (f.LidBattery == 0) page.Add("power-lid-battery", "Closing The Lid On Battery", "recommended", Lid(0), "Sleep", "With the lid closed the PC keeps running. In a bag it gets hot and runs empty.", open);
            else page.Add("power-lid-battery", "Closing The Lid On Battery", "good", Lid(f.LidBattery.Value), null, "The PC rests when the lid is closed, so it does not get hot in a bag.", open);
            const string saver = "Below this level Windows dims the screen and does less in the background, so the last part of the battery lasts longer.";
            if (f.EnergySaver == null) page.Unknown("power-energy-saver", "Energy Saver", "ms-settings:batterysaver");
            else page.Add("power-energy-saver", "Energy Saver", f.EnergySaver >= 20 ? "good" : f.EnergySaver == 0 ? "recommended" : "optional", f.EnergySaver == 0 ? "Never Turns On" : f.EnergySaver >= 100 ? "Always On" : "Turns On At " + f.EnergySaver + "%", "Turns On At 30%", f.EnergySaver == 0 ? "Windows does not save power when the battery gets low. From 30% on it can dim the screen and do less in the background." : saver, "ms-settings:batterysaver");

            Action<string, string, uint?, Func<uint, string>, string, string> plugged = (id, title, value, name, good, other) =>
            {
                if (value == null) page.Unknown(id, title, open); else page.Add(id, title, value == 0 ? "good" : "info", name(value.Value), null, value == 0 ? good : other, open);
            };
            plugged("power-screen-plugged", "Screen Off When Plugged In", f.ScreenPlugged, After, "The screen stays on while connected to power.", "Before a live event, set this to Never, so the screen does not go dark.");
            plugged("power-sleep-plugged", "Sleep When Plugged In", f.SleepPlugged, After, "The PC stays awake while connected to power.", "Before a live event or a long export, set this to Never, so the PC stays awake.");
            plugged("power-lid-plugged", "Closing The Lid When Plugged In", f.LidPlugged, Lid, "Work goes on with the lid closed while the charger is in, for example on an outside screen.", "Closing the lid stops the work, also while the charger is in.");

            if (f.ModeBattery == null || f.ModePlugged == null) page.Unknown("power-mode", "Power Mode", open);
            else
            {
                bool hungry = f.ModeBattery == Performance || f.ModeBattery == Better, held = f.ModePlugged == Efficiency;
                page.Add("power-mode", "Power Mode", hungry || held ? "optional" : "good", ModeName(f.ModePlugged.Value) + " Plugged In, " + ModeName(f.ModeBattery.Value) + " On Battery", hungry ? "Best Power Efficiency On Battery" : "Balanced Plugged In",
                    hungry ? "On battery this mode uses more power, so the battery is empty sooner. You can choose another one in Settings." : held ? "With the charger in, Windows still holds the processor back to save power. Balanced lets it work freely, for example during an export." : "With the charger in, the processor can work freely. On battery, Windows saves power.", open);
            }
            if (f.FastStartup == null) page.Unknown("power-fast-startup", "Fast Startup", null);
            else if (f.FastStartup == false) page.Add("power-fast-startup", "Fast Startup", "good", "Off", null, "Shut Down really ends everything, so each start is a fresh one.", null);
            else page.Add("power-fast-startup", "Fast Startup", "optional", "On", "Off", "Windows keeps a part of itself from the last time, so problems can survive a shutdown. You can turn it off in Control Panel, under Power Options, Choose What The Power Buttons Do.", null);
            if (f.Hibernation != null) page.Add("power-hibernation", "Hibernation", f.Hibernation.Value ? "good" : "info", f.Hibernation.Value ? "Available" : "Off", null, f.Hibernation.Value ? "When the battery is almost empty, Windows can save your open work to the drive. This was left on for that reason." : "Windows cannot save your open work to the drive when the battery is almost empty.", null);
        }

        static void JudgeLook(Facts f, Page page)
        {
            const string open = "ms-settings:easeofaccess-visualeffects";
            if (f.Transparency == null) page.Unknown("look-transparency", "Transparency Effects", open);
            else if (f.Transparency == false) page.Add("look-transparency", "Transparency Effects", "good", "Off", null, "Menus and the taskbar have a solid color, so the graphics chip does not have to blur what is behind them.", open);
            else page.Add("look-transparency", "Transparency Effects", "optional", "On", "Off", "The graphics chip blurs what is behind menus and the taskbar. Turned off, they have a solid color.", open);
            if (f.Animations == null) page.Unknown("look-animations", "Animation Effects", open);
            else if (f.Animations == false) page.Add("look-animations", "Animation Effects", "good", "Off", null, "Windows and menus simply appear, without sliding or fading.", open);
            else page.Add("look-animations", "Animation Effects", "optional", "On", "Off", "Windows and menus slide and fade. Turned off, they simply appear. This is a matter of taste.", open);
        }

        static string Mode(string mode) { return mode == "manual" ? "Starts Only When Needed" : mode == "delayed" ? "Starts A Little Later" : mode == "automatic" ? "Starts With Windows" : mode == "disabled" ? "Turned Off" : "Custom"; }

        static void JudgeBackground(Facts f, Page page)
        {
            if (f.EdgeInstalled)
            {
                if (f.EdgeStart == null || !f.EdgeStart.Enabled) page.Add("background-edge-boost", "Edge Startup Boost", "good", "Off", null, "Edge does not load itself when you sign in. It opens when you open it.", "ms-settings:startupapps");
                else page.Add("background-edge-boost", "Edge Startup Boost", "recommended", "On", "Off", "Edge loads itself in the background each time you sign in, also when you do not use it.", "ms-settings:startupapps");
                if (f.EdgeProcesses == 0) page.Add("background-edge-running", "Edge In The Background", "good", "Not Running", null, "Edge uses no memory while it is closed.", null);
                else if (f.EdgeWindow) page.Add("background-edge-running", "Edge In The Background", "info", "Open Now", null, "Edge has a window open, so it is meant to run. Close it and look here again to see if it stays.", null);
                else page.Add("background-edge-running", "Edge In The Background", "optional", "Running Without A Window", "Closed When You Close It", "Edge keeps " + Plural(f.EdgeProcesses, "process", "processes") + " running although no window is open. To stop that, open Edge, go to Settings, System And Performance, and turn off running in the background when Edge is closed.", null);
            }
            foreach (var rule in Elevated.ServiceTable)
            {
                Elevated.ServiceState s; if (f.Services == null || !f.Services.TryGetValue(rule.Key, out s)) continue; // not on this PC
                string id = "background-service-" + rule.Key, title = rule.Title + " Service"; bool best = s.Mode == rule.Best || s.Mode == "manual";
                if (s.Mode == "disabled" || s.Mode == "other") page.Add(id, title, "info", Mode(s.Mode), null, "This was set up differently in Windows' Services. PC Care leaves it alone.", null);
                else page.Add(id, title, best ? "good" : s.Mode == "automatic" && rule.Best == "manual" ? "recommended" : "optional", Mode(s.Mode), Mode(rule.Best), best && s.Mode != rule.Best ? "Its background service runs only when something needs it." : rule.Why, null);
            }
        }

        static void JudgeStorage(Facts f, Page page)
        {
            const string open = "ms-settings:storagepolicies", about = "ms-settings:about";
            if (f.Sense == null) page.Unknown("storage-sense", "Storage Sense", open);
            else
            {
                Func<string, bool> on = n => (f.Sense[n] ?? (n == "08" ? 1 : 0)) != 0; bool bin = on("08"), downloads = on("32"); Func<string, string> after = n => on(n) ? " after " + Plural(f.Sense[n].Value, "day", "days") : "";
                var cloud = on("01") && on("02") && on("128") ? " OneDrive files you have not opened for " + f.Sense["128"] + " days are kept online only, so they need internet." : "";
                if (!on("01")) page.Add("storage-sense", "Storage Sense", "optional", "Off", "Temporary Files Only", "Windows can clean its own temporary files when the drive gets full. This turns it on for those only, never for Downloads or the Recycle Bin.", open);
                else if (downloads) page.Add("storage-sense", "Storage Sense", "recommended", bin ? "Also Cleans Downloads And The Recycle Bin" : "Also Cleans Downloads", "Temporary Files Only", "Windows deletes files in Downloads by itself" + after("512") + ". With temporary files only, they stay until you remove them." + cloud, open);
                else if (bin) page.Add("storage-sense", "Storage Sense", "recommended", "Also Empties The Recycle Bin", "Temporary Files Only", "Windows removes files from the Recycle Bin by itself" + after("256") + ". With temporary files only, they stay there until you empty it." + cloud, open);
                else if (!on("04")) page.Add("storage-sense", "Storage Sense", "optional", "On, But Cleans Nothing", "Temporary Files Only", "Windows can clean its own temporary files when the drive gets full, never Downloads or the Recycle Bin." + cloud, open);
                else page.Add("storage-sense", "Storage Sense", "good", "Temporary Files Only", null, "Windows cleans its own temporary files, never Downloads or the Recycle Bin." + cloud, open);
            }
            if (f.Trim == null) page.Unknown("storage-trim", "SSD Upkeep (TRIM)", null);
            else if (f.Trim.Value) page.Add("storage-trim", "SSD Upkeep (TRIM)", "good", "On", null, "Windows tells the SSD which space is free, so it can keep writing at a steady pace.", null);
            else page.Add("storage-trim", "SSD Upkeep (TRIM)", "recommended", "Off", "On", "Windows does not tell the SSD which space is free, so writing can slow down over time. Ask someone who knows Windows well to turn it on again.", null);
            if (f.Optimized == null) page.Add("storage-optimize", "Last Drive Optimization", "optional", "Not Known", "Within 30 Days", "Windows has no note of the last one. It normally does this by itself about once a week.", null);
            else if (Within(f.Optimized.Value, 30)) page.Add("storage-optimize", "Last Drive Optimization", "good", Day(f.Optimized.Value), null, "Windows takes care of the SSD by itself about once a week.", null);
            else page.Add("storage-optimize", "Last Drive Optimization", "recommended", Day(f.Optimized.Value), "Within 30 Days", "Windows normally does this by itself about once a week, but the last time is more than 30 days ago.", null);
            if (f.Protection == null) page.Unknown("storage-restore", "Restore Point", about);
            else if (f.Protection == false) page.Add("storage-restore", "Restore Point", "recommended", "System Protection Is Off", "On", "Windows cannot go back to an earlier day when something goes wrong. In Settings, open System Protection and turn it on for drive C.", about).OnlyShown = true; // the switch itself is the owner's
            else if (f.RestorePoint == null) page.Add("storage-restore", "Restore Point", "optional", "On, Last One Not Known", "Within 30 Days", "Windows can go back to a restore point when something goes wrong. Your own files are not part of it.", about);
            else if (f.CopiesGone > f.RestorePoint) page.Add("storage-restore", "Restore Point", "optional", "Removed By Windows", "A New One", "Windows removed the last one by itself, because the space for restore points was full. Make a new one before a big change. Your own files are not part of it.", about);
            else if (f.CopyGone > f.RestorePoint) page.Add("storage-restore", "Restore Point", "optional", "Last Made On " + Day(f.RestorePoint.Value), "A New One", "Windows has removed old ones since then, because the space for them was full, so this one may be gone too. Make a new one before a big change. Your own files are not part of it.", about);
            else page.Add("storage-restore", "Restore Point", Within(f.RestorePoint.Value, 30) ? "good" : "optional", "Last Made On " + Day(f.RestorePoint.Value), "Within 30 Days", "Windows removes old restore points when their space is full. Make a new one before a big change.", about);
            if (f.PageFileByWindows != null) page.Add("storage-page-file", "Page File", f.PageFileByWindows.Value ? "good" : "info", f.PageFileByWindows.Value ? "Managed By Windows" : "Set By Hand", null, "Windows uses a part of the drive when memory is full, which big video projects need. Leave this as it is.", about);
        }

        static void JudgeGraphics(Facts f, Page page)
        {
            const string open = "ms-settings:display-advancedgraphics"; bool nvidia = f.Card != null && f.Card.IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) >= 0;
            if (nvidia && f.Apps != null && f.Apps.Any(a => a.Heavy))
            {
                var heavy = f.Apps.Where(a => a.Heavy).ToList(); var missing = heavy.Where(a => a.Choice != 2).Select(a => a.Name).ToList();
                var i = page.Add("graphics-video-apps", "Video Apps On The NVIDIA Card", missing.Count == 0 ? "good" : "optional", missing.Count == 0 ? "All Set" : (heavy.Count - missing.Count) + " Of " + heavy.Count + " Set", "All Set", missing.Count == 0 ? "Windows is set to prefer the high-performance GPU for these apps." : "Not set to the NVIDIA card: " + string.Join(", ", missing) + ". Windows will prefer the high-performance GPU when they next open. It is the same choice as High Performance in Graphics settings.", open);
                i.List = f.Apps.Select(a => new { name = a.Name, value = a.Choice == 2 ? "NVIDIA" : a.Choice == 1 ? "Power Saving" : "Windows Decides" }).ToList();
            }
            if (nvidia && f.Scheduling != null) page.Add("graphics-scheduling", "Hardware Graphics Scheduling", f.Scheduling.Value ? "good" : "info", f.Scheduling.Value ? "On" : "Off", null, f.Scheduling.Value ? "The NVIDIA card plans its own work, which is the normal setting for it." : "Windows plans the work of the NVIDIA card. Both ways are fine.", open);
            if (f.ChromeGraphics == true) page.Add("graphics-chrome", "Chrome Uses The Graphics Chip", "good", "On", null, "Pages and videos in Chrome are drawn by the graphics chip, which leaves the processor free.", null);
            else if (f.ChromeGraphics == false) page.Add("graphics-chrome", "Chrome Uses The Graphics Chip", "optional", "Off", "On", "The processor draws pages and videos in Chrome. In Chrome, open Settings, System, and turn on graphics acceleration.", null);
        }

        static void JudgeSecurity(Facts f, Page page)
        {
            const string open = "ms-settings:windowsdefender", update = "ms-settings:windowsupdate";
            Action<string, string, bool?, string, string, string> check = (id, title, on, name, good, bad) =>
            {
                if (on == null) page.Unknown(id, title, open); else page.Add(id, title, on.Value ? "good" : "recommended", (on.Value ? "On" : "Off") + (name == null ? "" : ", " + name), "On", on.Value ? good : bad, open);
            };
            check("security-antivirus", "Virus Protection", f.AntivirusOn, f.Antivirus, "Files are checked while you use them.", "Files are not checked while you use them. Open Windows Security and turn protection on.");
            check("security-firewall", "Firewall", f.Firewall, null, "Other devices cannot connect to this PC unless you allow it.", "Other devices on the same network may reach this PC. Open Windows Security and turn the firewall on.");
            check("security-smartscreen", "SmartScreen", f.SmartScreen, null, "Windows warns you before it opens an unknown download.", "Windows does not warn you about unknown downloads. Open Windows Security and turn it on.");
            if (f.PausedUntil != null) page.Add("security-updates", "Windows Updates", "recommended", "Paused Until " + Day(f.PausedUntil.Value), "On", "Updates close security holes. You can resume them in Settings when it suits you.", update);
            else if (f.Updated == null) page.Unknown("security-updates", "Windows Updates", update);
            else if (Within(f.Updated.Value, 45)) page.Add("security-updates", "Windows Updates", "good", "Last One On " + Day(f.Updated.Value), null, "Windows got an update in the last 45 days. New ones come about once a month.", update);
            else page.Add("security-updates", "Windows Updates", "recommended", "Last One On " + Day(f.Updated.Value), "Within 45 Days", "Updates come about once a month and close security holes. Look for new ones in Settings.", update);
            if (f.RestartWaiting == null) page.Unknown("security-restart", "Restart For Updates", update);
            else if (f.RestartWaiting == false) page.Add("security-restart", "Restart For Updates", "good", "Not Needed", null, "No update is waiting for a restart.", update);
            else page.Add("security-restart", "Restart For Updates", "recommended", "Restart Waiting", "Restart When It Suits You", "An update is ready and needs a restart. Do it when it suits you, not during an event.", update);
        }

        // ---- the fixes ----------------------------------------------------------------------------------------------

        internal sealed class Fix
        {
            public string Label, Done, Message; public bool NeedsAdmin, Slow;      // Slow: Windows notes the result later, so it is not checked right away
            public Func<IMachine, Facts, RpcContext, Applied> Apply;
            public Action<IMachine, Args, RpcContext> Undo;                        // null: there is no way back, or it would break a rule
        }
        internal sealed class Applied { public object Before; public string Message; public bool Nothing; }

        const string NotKept = "Windows did not keep the change, so nothing is different.";
        static readonly Guid VideoArea = new Guid("7516b95f-f776-4464-8c53-06167f40cc99"), ScreenOff = new Guid("3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e"), SleepArea = new Guid("238c9fa8-0aad-41ed-83f4-97be242c8f20"), SleepAfter = new Guid("29f6c1db-86da-48c5-9fdb-f2b67b1f44da"),
            ButtonArea = new Guid("4f971e89-eebd-4455-a8de-9e59040e7347"), LidAction = new Guid("5ca83367-6e45-459f-a27b-476b1d01c936"), SaverArea = new Guid("de830923-a562-41af-a086-e3a2c6bad2da"), SaverLevel = new Guid("e69653ca-cf7f-4f05-aa73-cb833fa90ad4");
        const string Personalize = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", SenseKey = @"HKCU\Software\Microsoft\Windows\CurrentVersion\StorageSense\Parameters\StoragePolicy";

        internal static readonly Dictionary<string, Fix> Fixes = BuildFixes();

        static Dictionary<string, Fix> BuildFixes()
        {
            var all = new Dictionary<string, Fix>
            {
                // No way back on purpose: undo would raise the refresh rate again, and the screen stays at 60 Hz.
                { "display-refresh", new Fix { Label = "Set To 60 Hz", Done = "Screen Set To 60 Hz", Message = "The screen runs at 60 Hz again.", Apply = (m, f, c) => { m.To60(f.Screen); return new Applied(); } } },
                { "power-screen-battery", Battery("Set To 5 Minutes", "Screen Turns Off After 5 Minutes On Battery", "On battery, the screen now turns off after 5 minutes.", VideoArea, ScreenOff, 300, f => f.ScreenBattery) },
                { "power-sleep-battery", Battery("Set To 15 Minutes", "Sleep After 15 Minutes On Battery", "On battery, the PC now sleeps after 15 minutes.", SleepArea, SleepAfter, 900, f => f.SleepBattery) },
                { "power-lid-battery", Battery("Set To Sleep", "Closing The Lid On Battery Means Sleep", "On battery, closing the lid now puts the PC to sleep.", ButtonArea, LidAction, 1, f => f.LidBattery) },
                { "power-energy-saver", Battery("Set To 30%", "Energy Saver Turns On At 30%", "Energy saver now turns on at 30%.", SaverArea, SaverLevel, 30, f => f.EnergySaver) },
                { "look-transparency", new Fix { Label = "Turn Off", Done = "Transparency Effects Turned Off", Message = "Menus and the taskbar now have a solid color.",
                    Apply = (m, f, c) => { var before = Write(m, Personalize, new Dictionary<string, int> { { "EnableTransparency", 0 } }); m.ColorsChanged(); return new Applied { Before = before }; }, Undo = (m, b, c) => { PutBack(m, Personalize, b); m.ColorsChanged(); } } },
                { "look-animations", new Fix { Label = "Turn Off", Done = "Animation Effects Turned Off", Message = "Windows and menus now appear without sliding or fading.",
                    Apply = (m, f, c) => { var before = m.Animations; m.Animations = new int[before.Length]; return new Applied { Before = new { values = before } }; },
                    Undo = (m, b, c) => { var old = b.Strings("values").Select(x => x == "0" ? 0 : 1).ToArray(); if (old.Length != m.Animations.Length) throw new UserError("This change cannot be undone from here."); m.Animations = old; if (!m.Animations.SequenceEqual(old)) throw new UserError(NotKept); } } },
                { "background-edge-boost", new Fix { Label = "Turn Off", Done = "Edge Startup Boost Turned Off", Message = "Edge no longer loads itself when you sign in.",
                    Apply = (m, f, c) => new Applied { Before = new { values = Startup.Switch(m.Values, f.EdgeStart, false) } }, Undo = (m, b, c) => Startup.Restore(m.Values, b.List("values")) } },
                { "storage-sense", new Fix { Label = "Temporary Files Only", Done = "Storage Sense Set To Temporary Files Only", Message = "Windows now cleans only its own temporary files by itself.", Apply = (m, f, c) => new Applied { Before = Write(m, SenseKey, SenseFix(f.Sense)) }, Undo = (m, b, c) => { PutBack(m, SenseKey, b); m.Values.Set(SenseKey, SenseChanged, 1); } } },
                { "storage-optimize", new Fix { Label = "Optimize Now", Done = "Drive Optimized", NeedsAdmin = true, Slow = true, Apply = (m, f, c) => new Applied { Message = m.Admin("trim-drive", c).Str("message") } } },
                { "storage-restore", new Fix { Label = "Create One Now", Done = "Restore Point Created", NeedsAdmin = true, Slow = true, Apply = (m, f, c) => { var r = m.Admin("create-restore-point", c); return new Applied { Message = r.Str("message"), Nothing = r.Obj("data").Has("created") && !r.Obj("data").Bool("created") }; } } }
            };
            all.Add("graphics-video-apps", new Fix
            {
                Label = "Use NVIDIA", Done = "Video Apps Set To The NVIDIA Card",
                Apply = (m, f, c) =>
                {
                    var before = new Dictionary<string, string>(); var apps = f.Apps.Where(a => a.Heavy && a.Choice != 2).ToList();
                    try { foreach (var a in apps) { var old = m.Values.Get(GraphicsKey, a.Path) as string; m.Values.Set(GraphicsKey, a.Path, HighPerformance(old)); before[a.Path] = old; } }
                    catch { foreach (var b in before) m.Values.Set(GraphicsKey, b.Key, b.Value); throw; }
                    return new Applied { Message = string.Join(", ", apps.Select(a => a.Name)) + (apps.Count == 1 ? " uses" : " use") + " the NVIDIA card from the next time " + (apps.Count == 1 ? "it opens." : "they open."), Before = new { apps = before.Select(x => new { path = x.Key, text = x.Value }).ToList() } };
                },
                Undo = (m, b, c) => { foreach (var x in b.List("apps")) { var old = x.Str("text"); m.Values.Set(GraphicsKey, x.Str("path"), old); if (m.Values.Get(GraphicsKey, x.Str("path")) as string != old) throw new UserError(NotKept); } }
            });
            foreach (var rule in Elevated.ServiceTable) all.Add("background-service-" + rule.Key, Service(rule));
            return all;
        }

        // What Settings, Display, Graphics writes for one app: "GpuPreference=2;" beside choices of other kinds, which stay.
        internal const string GraphicsKey = @"HKCU\Software\Microsoft\DirectX\UserGpuPreferences";
        internal static int GraphicsChoice(string text) { var m = Regex.Match(text ?? "", @"\bGpuPreference=(\d)"); return m.Success ? int.Parse(m.Groups[1].Value) : 0; }
        internal static string HighPerformance(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "GpuPreference=2;";
            return Regex.IsMatch(text, @"\bGpuPreference=\d+") ? Regex.Replace(text, @"\bGpuPreference=\d+", "GpuPreference=2") : text.TrimEnd(' ', ';') + ";GpuPreference=2;";
        }

        static Fix Battery(string label, string done, string message, Guid area, Guid setting, uint value, Func<Facts, uint?> read)
        {
            return new Fix
            {
                Label = label, Done = done, Message = message,
                Apply = (m, f, c) =>
                {
                    var plan = f.Plan.Value; var old = read(f).Value; // both are known, or the item would say "Unknown" and have no fix
                    try { m.SetBattery(plan, area, setting, value); } catch { try { m.SetBattery(plan, area, setting, old); } catch (UserError) { } throw; }
                    return new Applied { Before = new { plan = plan.ToString(), value = old } };
                },
                Undo = (m, b, c) => { Guid plan; if (!Guid.TryParse(b.Str("plan"), out plan) || !b.Has("value")) throw new UserError("This change cannot be undone from here."); m.SetBattery(plan, area, setting, (uint)b.Long("value")); var now = m.Read("power"); if (now.Plan == plan && read(now) != (uint)b.Long("value")) throw new UserError(NotKept); }
            };
        }

        static Fix Service(Elevated.ServiceRule rule)
        {
            return new Fix
            {
                Label = rule.Best == "manual" ? "Start Only When Needed" : "Start A Little Later", Done = rule.Title + (rule.Best == "manual" ? " Starts Only When Needed" : " Starts A Little Later"), NeedsAdmin = true,
                Apply = (m, f, c) => { var before = f.Services[rule.Key].Mode; return new Applied { Message = m.Admin(Elevated.ServiceTask(rule.Key, rule.Best), c).Str("message"), Before = new { mode = before } }; },
                Undo = (m, b, c) => { var mode = b.Str("mode"); if (mode != "automatic" && mode != "delayed") throw new UserError("This change cannot be undone from here."); m.Admin(Elevated.ServiceTask(rule.Key, mode), c); }
            };
        }

        // Writes several numbers of one key. When one of them fails, the ones before it are put back.
        static object Write(IMachine m, string key, Dictionary<string, int> values)
        {
            var before = values.Keys.ToDictionary(n => n, n => (object)(m.Values.Get(key, n) as int?)); var done = new List<string>();
            try { foreach (var v in values) { m.Values.Set(key, v.Key, v.Value); done.Add(v.Key); } }
            catch { foreach (var n in done) m.Values.Set(key, n, before[n]); throw; }
            return before;
        }

        static void PutBack(IMachine m, string key, Args before)
        {
            foreach (var n in before.Raw.Keys.Where(n => n != SenseChanged)) { var old = before.Has(n) ? before.Int(n) : (int?)null; m.Values.Set(key, n, old); if (m.Values.Get(key, n) as int? != old) throw new UserError(NotKept); }
        }

        // The numbers are Windows' own names: 01 the main switch, 04 temporary files, 08 and 256 the Recycle Bin and its days,
        // 32 and 512 Downloads and its days. "Never" in Settings is 0 in both. When and how often it runs stays as it is.
        const string SenseChanged = "StoragePoliciesChanged";                   // Settings raises this flag after every change
        static Dictionary<string, int> SenseFix(Dictionary<string, int?> now)
        {
            var w = new Dictionary<string, int>();
            if (now["01"] != 1) { w["01"] = 1; w["StoragePoliciesNotified"] = 1; } // the main switch in Settings sets both
            if (now["04"] != 1) w["04"] = 1;
            foreach (var n in new[] { "08", "256", "32", "512" }) if (now[n] != 0) w[n] = 0; // also when nothing is written there: for the Recycle Bin, Windows then takes 30 days
            w[SenseChanged] = 1; return w;
        }

        static readonly object Gate = new object();

        internal static object FixOne(IMachine m, string id, RpcContext ctx)
        {
            lock (Gate) // one change at a time
            {
                if (id == null || !Fixes.ContainsKey(id)) throw new UserError("This setting cannot be changed from here.");
                var group = id.Substring(0, id.IndexOf('-')); var facts = m.Read(group); var item = Judge(facts).FirstOrDefault(i => i.Id == id);
                if (item != null && item.Status == "good") return new { item = item.Json, historyId = (string)null, message = "This was already set." };
                var fix = item == null ? null : item.Fix; if (fix == null) throw new UserError("PC Care cannot change this right now. Look at the list again.");
                var applied = fix.Apply(m, facts, ctx); var now = Judge(m.Read(group)).FirstOrDefault(i => i.Id == id); // null: Windows does not show it any more, so nobody knows
                for (int retry = 0; retry < 3 && !fix.Slow && (now == null || now.Current == "Unknown"); retry++)
                    now = Judge(m.Read(group)).FirstOrDefault(i => i.Id == id);
                if (!fix.Slow && (now == null || now.Status != "good"))
                {
                    if (fix.Undo != null) fix.Undo(m, new Args(Json.Parse(Json.Write(applied.Before))), ctx);
                    throw new UserError(NotKept);
                }
                var message = applied.Message ?? fix.Message;
                return new { item = (now ?? item).Json, historyId = applied.Nothing ? null : Journal.Add("optimize", fix.Done, message, 0, 0, fix.Undo == null ? null : "optimizer", fix.Undo == null ? null : new { id, before = applied.Before }), message };
            }
        }

        internal static string Undo(IMachine m, Args d, RpcContext ctx)
        {
            Fix fix; if (!Fixes.TryGetValue(d.Str("id", ""), out fix) || fix.Undo == null) throw new UserError("This change cannot be undone from here.");
            lock (Gate) fix.Undo(m, d.Obj("before"), ctx);
            return "This is set as it was before.";
        }

        // ---- reading and changing the real Windows ------------------------------------------------------------------

        internal sealed class Windows : IMachine
        {
            readonly Startup.IValues _v = new Startup.WindowsValues();
            public Startup.IValues Values { get { return _v; } }

            public Facts Read(string group)
            {
                var parts = new Dictionary<string, Func<Action<Facts>>[]>
                {
                    { "display", new Func<Action<Facts>>[] { ReadScreen } }, { "power", new Func<Action<Facts>>[] { ReadPower } }, { "look", new Func<Action<Facts>>[] { ReadLook } }, { "background", new Func<Action<Facts>>[] { ReadEdge, ReadServices } },
                    { "storage", new Func<Action<Facts>>[] { ReadStorage, ReadOptimized, ReadRestorePoint, ReadCopies } }, { "graphics", new Func<Action<Facts>>[] { ReadVideoApps, ReadCard, ReadChrome } }, { "security", new Func<Action<Facts>>[] { ReadAntivirus, ReadProtection, ReadUpdated } }
                };
                var jobs = parts.Where(p => group == null || p.Key == group).SelectMany(p => p.Value).Select(read => Task.Run(() => { try { return read(); } catch (Exception e) { Log.Error("optimizer " + read.Method.Name, e); return f => { }; } })).ToArray();
                Task.WaitAll(jobs, 2500);
                var facts = new Facts { Desktop = !BatteryDevice.Read().Present, ReadOnlyDisplay = true }; foreach (var j in jobs) if (j.Status == TaskStatus.RanToCompletion) j.Result(facts);
                return facts;
            }

            int? Number(string path, string name) { return _v.Get(path, name) as int?; }

            // ---- display ----

            // Reads the active screens and finds the PC's own panel by how it is connected.
            Action<Facts> ReadScreen()
            {
                const uint active = 0x2 | 0x10 | 0x40; uint paths, modes; // active paths, with virtual modes and virtual refresh rates
                if (Api.GetDisplayConfigBufferSizes(active, out paths, out modes) != 0) return f => { };
                var p = new byte[72 * paths]; var m = new byte[64 * modes]; if (Api.QueryDisplayConfig(active, ref paths, p, ref modes, m, IntPtr.Zero) != 0) return f => { };
                Screen screen = null;
                for (int i = 0; i < paths && screen == null; i++)
                {
                    uint link = BitConverter.ToUInt32(p, i * 72 + 36); if (link != 0x80000000 && link != 11 && link != 13 && link != 6) continue; // internal, embedded DisplayPort, embedded UDI, LVDS
                    var name = new byte[84]; BitConverter.GetBytes(1).CopyTo(name, 0); BitConverter.GetBytes(84).CopyTo(name, 4); Array.Copy(p, i * 72, name, 8, 12); // the name of this path's source
                    if (Api.DisplayConfigGetDeviceInfo(name) != 0) return f => { };
                    var device = Encoding.Unicode.GetString(name, 20, 64).TrimEnd('\0'); var mode = Mode(device); if (mode == null || BitConverter.ToInt32(mode, 184) < 2) return f => { }; // 0 and 1 mean "the usual one"
                    screen = new Screen { Device = device, Hz = BitConverter.ToInt32(mode, 184), Dynamic = (BitConverter.ToUInt32(p, i * 72 + 68) & 0x10) != 0 }; // 0x10: boosted refresh rate
                }
                return f => { f.ScreenRead = true; f.Screen = screen; };
            }

            // Windows' DEVMODE record of the mode in use. The refresh rate is at 184, and at 72 it says which of its fields count.
            static byte[] Mode(string device) { var b = new byte[220]; BitConverter.GetBytes((short)220).CopyTo(b, 68); return Api.EnumDisplaySettingsExW(device, -1, b, 0) ? b : null; }

            // Asks for the mode in use with another refresh rate; colors, width and height stay the same. 2 is a dry run that changes
            // nothing, 1 uses the mode and keeps it.
            static int Change(Screen screen, int hz, uint how)
            {
                var mode = Mode(screen.Device); if (mode == null) return -1; // Windows takes "no mode" for "back to the saved one", so never pass that on
                BitConverter.GetBytes(hz).CopyTo(mode, 184); BitConverter.GetBytes(0x40000 | 0x80000 | 0x100000 | 0x400000).CopyTo(mode, 72);
                return Api.ChangeDisplaySettingsExW(screen.Device, mode, IntPtr.Zero, how, IntPtr.Zero);
            }

            internal static bool Offers(Screen screen, int hz) { return Change(screen, hz, 2) == 0; }

            public void To60(Screen screen)
            {
                if (!Offers(screen, 60)) throw new UserError("This screen does not offer 60 Hz at this size. Nothing was changed.");
                if (Change(screen, 60, 1) != 0) throw new UserError(NotKept);
            }

            // ---- power ----

            static Guid? Plan() { IntPtr p; if (Api.PowerGetActiveScheme(IntPtr.Zero, out p) != 0) return null; try { return (Guid)Marshal.PtrToStructure(p, typeof(Guid)); } finally { Api.LocalFree(p); } }
            static uint? OnBattery(Guid plan, Guid area, Guid setting) { uint v; return Api.PowerReadDCValueIndex(IntPtr.Zero, ref plan, ref area, ref setting, out v) == 0 ? v : (uint?)null; }
            static uint? OnCharger(Guid plan, Guid area, Guid setting) { uint v; return Api.PowerReadACValueIndex(IntPtr.Zero, ref plan, ref area, ref setting, out v) == 0 ? v : (uint?)null; }

            Action<Facts> ReadPower()
            {
                var plan = Plan(); const string modes = @"HKLM\SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes"; Guid battery, plugged; bool both = Guid.TryParse(_v.Get(modes, "ActiveOverlayDcPowerScheme") as string, out battery) & Guid.TryParse(_v.Get(modes, "ActiveOverlayAcPowerScheme") as string, out plugged);
                var fast = Number(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Power", "HiberbootEnabled"); bool hibernate = Disk.Find(Path.Combine(Known.SystemDrive, "hiberfil.sys")).Name != null; // Windows never lets go of this file, so only the folder's list shows it
                return f =>
                {
                    f.Plan = plan; f.FastStartup = !hibernate ? false : fast == null ? (bool?)null : fast != 0; f.Hibernation = hibernate; if (both) { f.ModeBattery = battery; f.ModePlugged = plugged; }
                    if (plan == null) return; var g = plan.Value;
                    f.ScreenBattery = OnBattery(g, VideoArea, ScreenOff); f.ScreenPlugged = OnCharger(g, VideoArea, ScreenOff); f.SleepBattery = OnBattery(g, SleepArea, SleepAfter); f.SleepPlugged = OnCharger(g, SleepArea, SleepAfter);
                    f.LidBattery = OnBattery(g, ButtonArea, LidAction); f.LidPlugged = OnCharger(g, ButtonArea, LidAction); f.EnergySaver = OnBattery(g, SaverArea, SaverLevel);
                };
            }

            public void SetBattery(Guid plan, Guid area, Guid setting, uint value)
            {
                PowerCfg("/setdcvalueindex " + plan.ToString("D") + " " + area.ToString("D") + " " + setting.ToString("D") + " " + value.ToString(CultureInfo.InvariantCulture));
                if (Plan() == plan) PowerCfg("/setactive " + plan.ToString("D")); // tells Windows to read the plan in use again; another plan is never switched on
            }

            static void PowerCfg(string arguments)
            {
                using (var p = Process.Start(new ProcessStartInfo(Path.Combine(Known.Windows, @"System32\powercfg.exe"), arguments) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true }))
                {
                    var output = p.StandardOutput.ReadToEndAsync(); var error = p.StandardError.ReadToEndAsync();
                    if (!p.WaitForExit(10000)) { p.Kill(); throw new UserError("Windows did not answer in time. Look at the list again to see the setting."); }
                    if (p.ExitCode != 0) { Log.Write("powercfg", "code " + p.ExitCode + " for " + arguments + ": " + error.Result.Trim()); throw new UserError("Windows did not allow this change. Nothing was changed."); }
                }
            }

            // ---- look ----

            Action<Facts> ReadLook()
            {
                var clear = Number(Personalize, "EnableTransparency"); int moving = 0; bool known = Api.SystemParametersInfoW(0x1042, 0, ref moving, 0);
                return f => { f.Transparency = clear == null || clear != 0; f.Animations = known ? moving != 0 : (bool?)null; };
            }

            // Menus, combo boxes, lists, selection, tooltips, windows, and what is inside windows. Settings switches all seven together.
            static readonly uint[] Moving = { 0x1002, 0x1004, 0x1006, 0x1014, 0x1016, 0x48, 0x1042 };

            public int[] Animations
            {
                get
                {
                    return Moving.Select(what =>
                    {
                        if (what == 0x48) { var info = new Api.AnimationInfo { Size = 8 }; if (!Api.SystemParametersInfoW(what, 8, ref info, 0)) throw new UserError("Windows did not answer. Nothing was changed."); return info.Minimize; }
                        int on = 0; if (!Api.SystemParametersInfoW(what, 0, ref on, 0)) throw new UserError("Windows did not answer. Nothing was changed."); return on;
                    }).ToArray();
                }
                set
                {
                    for (int i = 0; i < Moving.Length; i++) // each "set" is the number after its "get"; 3: save it, and tell the open programs
                        if (Moving[i] == 0x48) { var info = new Api.AnimationInfo { Size = 8, Minimize = value[i] }; Api.SystemParametersInfoW(0x49, 8, ref info, 3); } else Api.SystemParametersInfoW(Moving[i] + 1, 0, new IntPtr(value[i]), 3);
                }
            }

            public void ColorsChanged() { IntPtr answer; Api.SendMessageTimeoutW(new IntPtr(0xFFFF), 0x1A, IntPtr.Zero, "ImmersiveColorSet", 2, 1000, out answer); } // what Settings sends, so open windows redraw

            // ---- background ----

            Action<Facts> ReadEdge()
            {
                bool there = File.Exists(Path.Combine(Known.ProgramFilesX86, @"Microsoft\Edge\Application\msedge.exe")) || File.Exists(Path.Combine(Known.ProgramFiles, @"Microsoft\Edge\Application\msedge.exe"));
                var start = Startup.Scan(_v, null, null).FirstOrDefault(i => !i.NeedsAdmin && i.Value.StartsWith("MicrosoftEdgeAutoLaunch", StringComparison.OrdinalIgnoreCase));
                var ids = new HashSet<int>(); foreach (var p in Process.GetProcessesByName("msedge")) using (p) ids.Add(p.Id);
                bool window = false; if (ids.Count > 0) Api.EnumWindows((h, x) => { int pid; Api.GetWindowThreadProcessId(h, out pid); if (Api.IsWindowVisible(h) && ids.Contains(pid)) window = true; return !window; }, IntPtr.Zero);
                return f => { f.EdgeInstalled = there; f.EdgeStart = start; f.EdgeProcesses = ids.Count; f.EdgeWindow = window; };
            }

            Action<Facts> ReadServices()
            {
                Elevated.IServices all = new Elevated.WindowsServices(); var found = new Dictionary<string, Elevated.ServiceState>(); foreach (var rule in Elevated.ServiceTable) { var s = all.Find(rule); if (s != null) found[rule.Key] = s; }
                return f => f.Services = found;
            }

            // ---- storage ----

            Action<Facts> ReadStorage()
            {
                var sense = new[] { "01", "02", "04", "08", "32", "128", "256", "512" }.ToDictionary(n => n, n => Number(SenseKey, n)); var trimOff = Number(@"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem", "DisableDeleteNotification");
                var protection = Number(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore", "RPSessionInterval"); var pages = _v.Get(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management", "PagingFiles") as string[];
                return f => { f.Sense = sense; f.Trim = (trimOff ?? 0) == 0; f.Protection = protection == null ? (bool?)null : protection != 0; f.PageFileByWindows = pages == null ? (bool?)null : pages.Any(p => p.StartsWith("?:", StringComparison.Ordinal)); };
            }

            // The newest event that fits. "when" gets the details that come with the event.
            static long? Newest(string log, string provider, int id, Func<string[], bool> when, int look = 400)
            {
                var q = new EventLogQuery(log, PathType.LogName, "*[System[Provider[@Name='" + provider + "'] and (EventID=" + id + ")]]") { ReverseDirection = true };
                using (var r = new EventLogReader(q))
                    for (int i = 0; i < look; i++)
                        using (var e = r.ReadEvent()) { if (e == null) return null; if (when(e.Properties.Select(p => Convert.ToString(p.Value, CultureInfo.InvariantCulture)).ToArray())) return Time.Ms(e.TimeCreated); }
                return null;
            }

            Action<Facts> ReadOptimized() { var at = Newest("Application", "Microsoft-Windows-Defrag", 258, p => p.Length > 1 && p[1].IndexOf("(" + Known.SystemDrive[0] + ":)", StringComparison.OrdinalIgnoreCase) >= 0 && p[0] != "analysis"); return f => f.Optimized = at; }
            // A restore point is a shadow copy of the drive. Windows notes when one had to go: 33 is the oldest one, 25, 35 and 36 are all of them.
            Action<Facts> ReadCopies()
            {
                long? all = null, one = null; long from = Time.NowMs - 60 * 86400000L;
                var q = new EventLogQuery("System", PathType.LogName, "*[System[Provider[@Name='volsnap'] and (EventID=25 or EventID=33 or EventID=35 or EventID=36)]]") { ReverseDirection = true };
                using (var r = new EventLogReader(q))
                    for (int i = 0; i < 400 && all == null; i++)
                        using (var e = r.ReadEvent())
                        {
                            if (e == null) break; long at = Time.Ms(e.TimeCreated) ?? 0; if (at < from) break;
                            if (e.Properties.Count < 2 || !(Convert.ToString(e.Properties[1].Value, CultureInfo.InvariantCulture) ?? "").StartsWith(Known.SystemDrive.Substring(0, 2), StringComparison.OrdinalIgnoreCase)) continue;
                            if (e.Id != 33) all = at; else if (one == null) one = at;
                        }
                return f => { f.CopiesGone = all; f.CopyGone = one; };
            }
            Action<Facts> ReadRestorePoint() { var at = Newest("Application", "System Restore", 8194, p => true); return f => f.RestorePoint = at; }

            // ---- graphics ----

            // Heavy: apps that gain from the NVIDIA card. OBS is only shown, because recording this screen can work better on the Intel chip.
            static readonly object[][] VideoApps =
            {
                new object[] { "Premiere Pro", Known.ProgramFiles, @"Adobe\Adobe Premiere Pro *\Adobe Premiere Pro.exe", true }, new object[] { "After Effects", Known.ProgramFiles, @"Adobe\Adobe After Effects *\Support Files\AfterFX.exe", true },
                new object[] { "Media Encoder", Known.ProgramFiles, @"Adobe\Adobe Media Encoder *\Adobe Media Encoder.exe", true }, new object[] { "DaVinci Resolve", Known.ProgramFiles, @"Blackmagic Design\DaVinci Resolve\Resolve.exe", true },
                new object[] { "CapCut", Known.Local, @"CapCut\Apps\*\CapCut.exe", true }, new object[] { "vMix", Known.ProgramFilesX86, @"vMix\vMix64.exe", true }, new object[] { "dslrBooth", Known.ProgramFiles, @"dslrBooth\dslrBooth.exe", true }, new object[] { "OBS Studio", Known.ProgramFiles, @"obs-studio\bin\64bit\obs64.exe", false }
            };

            // The program behind a pattern with at most one *; of several versions the newest.
            static string Find(string root, string pattern)
            {
                int star = pattern.IndexOf('*'); if (star < 0) return File.Exists(Path.Combine(root, pattern)) ? Path.Combine(root, pattern) : null;
                int from = pattern.LastIndexOf('\\', star), to = pattern.IndexOf('\\', star); var folder = Path.Combine(root, pattern.Substring(0, from)); if (!Directory.Exists(folder)) return null;
                Func<string, Version> version = d => { Version v; var n = Regex.Match(Path.GetFileName(d), @"\d+(\.\d+){0,3}$").Value; return Version.TryParse(n.Contains(".") ? n : n + ".0", out v) ? v : new Version(0, 0); };
                return Directory.GetDirectories(folder, pattern.Substring(from + 1, to - from - 1)).OrderByDescending(version).Select(d => Path.Combine(d, pattern.Substring(to + 1))).FirstOrDefault(File.Exists);
            }

            Action<Facts> ReadVideoApps()
            {
                var apps = new List<VideoApp>();
                foreach (var a in VideoApps)
                {
                    var exe = Find((string)a[1], (string)a[2]); if (exe == null) continue;
                    apps.Add(new VideoApp { Name = (string)a[0], Path = exe, Heavy = (bool)a[3], Choice = GraphicsChoice(_v.Get(GraphicsKey, exe) as string) });
                }
                return f => f.Apps = apps;
            }

            // Asks the graphics kernel, because the registry holds a value only after someone changed the setting.
            Action<Facts> ReadCard()
            {
                string card = null; bool? scheduling = null; var e = new Api.Adapters(); if (Api.D3DKMTEnumAdapters2(ref e) != 0 || e.Count == 0) return f => { };
                const int size = 20, text = 520 * 4; e.List = Marshal.AllocHGlobal(size * (int)e.Count); var buffer = Marshal.AllocHGlobal(text);
                try
                {
                    if (Api.D3DKMTEnumAdapters2(ref e) != 0) return f => { };
                    for (int i = 0; i < e.Count; i++)
                    {
                        uint h = (uint)Marshal.ReadInt32(e.List, i * size); var q = new Api.Question { Adapter = h, What = 8, Data = buffer, Size = text }; // names
                        if (Api.D3DKMTQueryAdapterInfo(ref q) == 0)
                        {
                            var name = Marshal.PtrToStringUni(buffer); Marshal.WriteInt32(buffer, 0); q = new Api.Question { Adapter = h, What = 70, Data = buffer, Size = 4 }; bool known = Api.D3DKMTQueryAdapterInfo(ref q) == 0; int caps = Marshal.ReadInt32(buffer); // WDDM 2.7: 1 supported, 2 on
                            if (name != null && (card == null || name.IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) >= 0)) { card = name; scheduling = known && (caps & 1) != 0 ? (caps & 2) != 0 : (bool?)null; }
                        }
                        Api.D3DKMTCloseAdapter(ref h);
                    }
                }
                finally { Marshal.FreeHGlobal(buffer); Marshal.FreeHGlobal(e.List); }
                return f => { f.Card = card; f.Scheduling = scheduling; };
            }

            Action<Facts> ReadChrome()
            {
                var file = Path.Combine(Known.Local, @"Google\Chrome\User Data\Local State"); if (!File.Exists(file)) return f => { };
                string text; using (var r = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), Encoding.UTF8)) text = r.ReadToEnd();
                bool off = Regex.IsMatch(text, "\"hardware_acceleration_mode\"\\s*:\\s*{\\s*\"enabled\"\\s*:\\s*false"); return f => f.ChromeGraphics = !off; // on unless the owner turned it off
            }

            // ---- security ----

            Action<Facts> ReadAntivirus()
            {
                var found = Elevated.Query(@"root\SecurityCenter2", "SELECT displayName, productState FROM AntiVirusProduct").Select(o => new { Name = Convert.ToString(o["displayName"]), On = (Convert.ToUInt32(o["productState"]) & 0xF000) == 0x1000 }).OrderByDescending(x => x.On).FirstOrDefault();
                return f => { if (found != null) { f.Antivirus = found.Name; f.AntivirusOn = found.On; } };
            }

            Action<Facts> ReadProtection()
            {
                var wall = new[] { "DomainProfile", "StandardProfile", "PublicProfile" }.Select(p => Number(@"HKLM\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\" + p, "EnableFirewall")).ToList();
                var smart = _v.Get(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer", "SmartScreenEnabled") as string; var policy = Number(@"HKLM\SOFTWARE\Policies\Microsoft\Windows\System", "EnableSmartScreen"); // neither is there while it is simply on
                bool waiting = Elevated.UpdateWaiting() != null; DateTimeOffset until; bool paused = DateTimeOffset.TryParse(_v.Get(@"HKLM\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings", "PauseUpdatesExpiryTime") as string, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out until) && until > DateTimeOffset.UtcNow;
                return f => { f.Firewall = wall.Any(x => x == null) ? (bool?)null : wall.All(x => x == 1); f.SmartScreen = policy != null ? policy != 0 : !"Off".Equals(smart, StringComparison.OrdinalIgnoreCase); f.RestartWaiting = waiting; if (paused) f.PausedUntil = Time.Ms(until.UtcDateTime); };
            }

            // Windows' own updates only: virus definitions, Defender's program, the monthly removal tool, drivers and Store apps do not count.
            internal static bool IsWindowsUpdate(string[] p) { return p.Length > 0 && !Regex.IsMatch(p[0], "KB2267602|KB4052623|KB5007651|KB890830") && Regex.IsMatch(p[0], @"\(KB\d+\)|^Windows 1\d, version") && !p.Contains("855e8a7c-ecb4-4ca3-b045-1dfa50104289", StringComparer.OrdinalIgnoreCase); }
            Action<Facts> ReadUpdated() { var at = Newest("System", "Microsoft-Windows-WindowsUpdateClient", 19, IsWindowsUpdate); return f => f.Updated = at; }

            public Args Admin(string task, RpcContext ctx)
            {
                var r = new Args(Json.Parse(Json.Write(Rpc.Invoke("admin.run", new Args(new Dictionary<string, object> { { "tasks", new object[] { task } }, { "journal", false } }), ctx)))).List("results")[0];
                if (!r.Bool("ok")) throw new UserError(r.Str("message"));
                return r;
            }
        }

        public static void Register()
        {
            IMachine m = new Windows();
            Rpc.On("optimizer.get", (a, c) => { var items = Judge(m.Read(null)); Func<string, int> count = s => items.Count(i => i.Status == s); return new { groups = Groups, summary = new { good = count("good"), recommended = count("recommended"), optional = count("optional") }, items = items.Select(i => i.Json).ToList() }; });
            Rpc.On("optimizer.fix", (a, c) => FixOne(m, a.Str("id"), c));
            Journal.OnUndo("optimizer", (d, c) => Undo(m, d, c));
        }

        static class Api
        {
            [StructLayout(LayoutKind.Sequential)] public struct AnimationInfo { public int Size, Minimize; }
            [StructLayout(LayoutKind.Sequential)] public struct Adapters { public uint Count; public IntPtr List; }
            [StructLayout(LayoutKind.Sequential)] public struct Question { public uint Adapter; public int What; public IntPtr Data; public uint Size; }
            public delegate bool EachWindow(IntPtr window, IntPtr x);
            [DllImport("user32.dll")] public static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
            [DllImport("user32.dll")] public static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] byte[] paths, ref uint modeCount, [Out] byte[] modes, IntPtr topology);
            [DllImport("user32.dll")] public static extern int DisplayConfigGetDeviceInfo([In, Out] byte[] request);
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool EnumDisplaySettingsExW(string device, int mode, [In, Out] byte[] result, uint flags);
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int ChangeDisplaySettingsExW(string device, byte[] mode, IntPtr window, uint flags, IntPtr more);
            [DllImport("user32.dll")] public static extern bool SystemParametersInfoW(uint what, uint size, ref int value, uint save);
            [DllImport("user32.dll")] public static extern bool SystemParametersInfoW(uint what, uint size, ref AnimationInfo value, uint save);
            [DllImport("user32.dll")] public static extern bool SystemParametersInfoW(uint what, uint size, IntPtr value, uint save);
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr SendMessageTimeoutW(IntPtr window, uint message, IntPtr w, string l, uint flags, uint timeout, out IntPtr answer);
            [DllImport("user32.dll")] public static extern bool EnumWindows(EachWindow each, IntPtr x);
            [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr window);
            [DllImport("user32.dll")] public static extern int GetWindowThreadProcessId(IntPtr window, out int pid);
            [DllImport("powrprof.dll")] public static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr plan);
            [DllImport("powrprof.dll")] public static extern uint PowerReadACValueIndex(IntPtr root, ref Guid plan, ref Guid area, ref Guid setting, out uint value);
            [DllImport("powrprof.dll")] public static extern uint PowerReadDCValueIndex(IntPtr root, ref Guid plan, ref Guid area, ref Guid setting, out uint value);
            [DllImport("kernel32.dll")] public static extern IntPtr LocalFree(IntPtr p);
            [DllImport("gdi32.dll")] public static extern int D3DKMTEnumAdapters2(ref Adapters list);
            [DllImport("gdi32.dll")] public static extern int D3DKMTQueryAdapterInfo(ref Question question);
            [DllImport("gdi32.dll")] public static extern int D3DKMTCloseAdapter(ref uint adapter);
        }
    }
}
