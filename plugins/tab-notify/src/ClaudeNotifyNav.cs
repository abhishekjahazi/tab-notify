// ClaudeNotifyNav — takes you to the Windows Terminal tab a notification came from.
//
// How the tab is found (in order):
//   1. Marker: briefly sets a unique progress value (OSC 9;4) on that Claude session's own console,
//      finds the tab whose progress ring shows that value through UI Automation, selects it and
//      puts the ring back. Works even when the tab was renamed, and with several WT windows.
//   2. Title: matches tab names against the session's live console title, the title at the time
//      of the event, the session title and the folder name.
//   3. Classic console (cmd/conhost): brings that console window to the front.
//   4. Otherwise: brings Windows Terminal to the front.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;

namespace ClaudeNotify
{
    static class Navigator
    {
        const string WtClass = "CASCADIA_HOSTING_WINDOW_CLASS";
        static readonly object gate = new object();
        static readonly Random rng = new Random();

        [DllImport("kernel32.dll")] static extern IntPtr GetConsoleWindow();
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);
        [DllImport("kernel32.dll")] static extern bool WriteFile(IntPtr h, byte[] buf, uint len, out uint written, IntPtr overlapped);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
        [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr h);

        /// <param name="restore">progress state to put back if the tab's previous state can't be read</param>
        public static void Go(int wtPid, int cpid, string[] names, string restore)
        {
            var th = new Thread(() =>
            {
                lock (gate)
                {
                    try { Run(wtPid, cpid, names, restore); }
                    catch (Exception ex) { Client.Log("  go to tab failed: " + ex.Message); }
                }
            }) { IsBackground = true, Name = "navigate" };
            th.SetApartmentState(ApartmentState.MTA);
            th.Start();
        }

        // Is this Claude session's tab the selected tab of the given Windows Terminal window?
        // Works for renamed tabs. Returns null when it can't tell (not a WT window, no console).
        public static bool? TabIsSelected(int cpid, IntPtr wtWindow, string restore)
        {
            lock (gate)
            {
                AutomationElement win = AutomationElement.FromHandle(wtWindow);
                if (win == null || win.Current.ClassName != WtClass) return null;
                int marker = rng.Next(11, 90);
                if (!WriteOsc(cpid, "1;" + marker)) return null;
                AutomationElement tab = null;
                try
                {
                    var t0 = Stopwatch.StartNew();
                    while (tab == null && t0.ElapsedMilliseconds < 700) { tab = FindRing(win, marker); if (tab == null) Thread.Sleep(40); }
                }
                finally { WriteOsc(cpid, restore); }
                if (tab == null) return false;   // marker didn't show up in this window: the session is elsewhere
                object sel;
                return tab.TryGetCurrentPattern(SelectionItemPattern.Pattern, out sel) && ((SelectionItemPattern)sel).Current.IsSelected;
            }
        }

        public static void RunNow(int wtPid, int cpid, string[] names, string restore)
        {
            lock (gate) { try { Run(wtPid, cpid, names, restore); } catch (Exception ex) { Client.Log("  go to tab failed: " + ex.Message); } }
        }

        static void Run(int wtPid, int cpid, string[] names, string restore)
        {
            var sw = Stopwatch.StartNew();
            var wins = TerminalWindows(wtPid);
            AutomationElement tab = null, win = null;
            string how = "";

            // 1. marker
            if (cpid > 0 && wins.Count > 0)
            {
                var before = RingStates(wins);
                int marker = rng.Next(11, 90);
                if (WriteOsc(cpid, "1;" + marker))
                {
                    var t0 = Stopwatch.StartNew();
                    while (tab == null && t0.ElapsedMilliseconds < 1500)
                    {
                        foreach (var w in wins) { tab = FindRing(w, marker); if (tab != null) { win = w; break; } }
                        if (tab == null) Thread.Sleep(50);
                    }
                    string prev;
                    if (tab != null && before.TryGetValue(Key(tab), out prev)) restore = prev;
                    WriteOsc(cpid, restore);
                    if (tab != null) how = "marker";
                }
            }

            // 2. title
            if (tab == null && wins.Count > 0)
            {
                var cands = new List<string>();
                string live = cpid > 0 ? ConsoleTitle(cpid) : "";
                foreach (var n in new[] { live }) if (Client.NormTitle(n).Length > 0) cands.Add(Client.NormTitle(n));
                foreach (var n in names) if (Client.NormTitle(n).Length > 0) cands.Add(Client.NormTitle(n));
                for (int pass = 0; pass < 2 && tab == null; pass++)
                    foreach (var w in wins)
                    {
                        foreach (AutomationElement t in Tabs(w))
                        {
                            string tn = Client.NormTitle(t.Current.Name);
                            if (tn.Length == 0) continue;
                            foreach (var c in cands)
                            {
                                bool hit = pass == 0 ? string.Equals(tn, c, StringComparison.OrdinalIgnoreCase)
                                                     : (c.Length >= 4 && tn.Length >= 4 && (tn.IndexOf(c, StringComparison.OrdinalIgnoreCase) >= 0 || c.IndexOf(tn, StringComparison.OrdinalIgnoreCase) >= 0));
                                if (hit) { tab = t; win = w; break; }
                            }
                            if (tab != null) break;
                        }
                        if (tab != null) break;
                    }
                if (tab != null) how = "title";
            }

            if (tab != null)
            {
                object sel;
                if (tab.TryGetCurrentPattern(SelectionItemPattern.Pattern, out sel)) ((SelectionItemPattern)sel).Select();
                Foreground(new IntPtr(win.Current.NativeWindowHandle));
                Client.Log(string.Format("  opened tab '{0}' (found by {1}, {2} ms)", tab.Current.Name, how, sw.ElapsedMilliseconds));
                return;
            }

            // 3. classic console window
            IntPtr cw = cpid > 0 ? ConsoleWindowOf(cpid) : IntPtr.Zero;
            if (cw != IntPtr.Zero && IsWindowVisible(cw)) { Foreground(cw); Client.Log("  opened the console window"); return; }

            // 4. any terminal window
            if (wins.Count > 0) { Foreground(new IntPtr(wins[0].Current.NativeWindowHandle)); Client.Log("  tab not found (it may have been closed); opened Windows Terminal"); return; }
            ToastManager.FocusTerminal(wtPid);
            Client.Log("  tab not found; no Windows Terminal window");
        }

        // ---------- UI Automation
        static List<AutomationElement> TerminalWindows(int wtPid)
        {
            var list = new List<AutomationElement>();
            foreach (AutomationElement w in AutomationElement.RootElement.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ClassNameProperty, WtClass)))
                if (w.Current.ProcessId == wtPid) list.Insert(0, w); else list.Add(w);
            return list;
        }

        static AutomationElementCollection Tabs(AutomationElement win)
        {
            return win.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem));
        }

        static AutomationElementCollection Rings(AutomationElement scope)
        {
            return scope.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "HeaderProgressRing"));
        }

        static string Key(AutomationElement e) { return string.Join(",", e.GetRuntimeId()); }

        static AutomationElement TabOf(AutomationElement e)
        {
            var walker = TreeWalker.ControlViewWalker;
            for (var p = walker.GetParent(e); p != null; p = walker.GetParent(p))
                if (p.Current.ControlType == ControlType.TabItem) return p;
            return null;
        }

        // What each tab's progress ring shows right now, as the OSC 9;4 parameters that recreate it.
        static Dictionary<string, string> RingStates(List<AutomationElement> wins)
        {
            var map = new Dictionary<string, string>();
            foreach (var w in wins)
                foreach (AutomationElement t in Tabs(w))
                {
                    string state = "0;0";
                    var rings = Rings(t);
                    if (rings.Count > 0)
                    {
                        object rv;
                        if (rings[0].TryGetCurrentPattern(RangeValuePattern.Pattern, out rv))
                        {
                            int v = (int)Math.Round(((RangeValuePattern)rv).Current.Value);
                            state = v >= 100 ? "4;100" : "1;" + v;
                        }
                        else state = "3;0";   // spinning
                    }
                    map[Key(t)] = state;
                }
            return map;
        }

        static AutomationElement FindRing(AutomationElement win, int marker)
        {
            foreach (AutomationElement r in Rings(win))
            {
                object rv;
                if (r.TryGetCurrentPattern(RangeValuePattern.Pattern, out rv) && Math.Abs(((RangeValuePattern)rv).Current.Value - marker) < 0.5)
                    return TabOf(r);
            }
            return null;
        }

        // ---------- console helpers (the notifier has no console of its own, so it borrows one briefly)
        static bool WriteOsc(int cpid, string args)
        {
            Native.FreeConsole();
            if (!Native.AttachConsole((uint)cpid)) return false;
            try
            {
                IntPtr h = CreateFileW("CONOUT$", 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
                if (h == new IntPtr(-1)) return false;
                byte[] b = Encoding.ASCII.GetBytes("\x1b]9;4;" + args + "\x07");
                uint n; bool ok = WriteFile(h, b, (uint)b.Length, out n, IntPtr.Zero);
                Native.CloseHandle(h);
                return ok;
            }
            finally { Native.FreeConsole(); }
        }

        static string ConsoleTitle(int cpid)
        {
            Native.FreeConsole();
            if (!Native.AttachConsole((uint)cpid)) return "";
            try { var sb = new StringBuilder(1024); Native.GetConsoleTitleW(sb, (uint)sb.Capacity); return sb.ToString(); }
            finally { Native.FreeConsole(); }
        }

        static IntPtr ConsoleWindowOf(int cpid)
        {
            Native.FreeConsole();
            if (!Native.AttachConsole((uint)cpid)) return IntPtr.Zero;
            try { return GetConsoleWindow(); }
            finally { Native.FreeConsole(); }
        }

        // ---------- focus
        public static void Foreground(IntPtr h)
        {
            if (h == IntPtr.Zero) return;
            if (Native.IsIconic(h)) Native.ShowWindow(h, 9);   // SW_RESTORE
            Native.SetForegroundWindow(h);
            if (Native.GetForegroundWindow() != h)
            {
                // Windows only lets the app that got the last input change the foreground window; a
                // tap of Alt counts as that input.
                keybd_event(0x12, 0, 0, UIntPtr.Zero);
                keybd_event(0x12, 0, 2, UIntPtr.Zero);
                Native.SetForegroundWindow(h);
                BringWindowToTop(h);
            }
        }
    }
}
