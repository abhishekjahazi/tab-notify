// ClaudeNotify — modern animated notification cards for Claude Code.
//
//   ClaudeNotify.exe            hook mode: reads the hook JSON on stdin, works out the event, the
//                               Windows Terminal tab title and the project folder, and sends a card
//                               to the background notifier (starting it if needed).
//   ClaudeNotify.exe --daemon   the background notifier that draws and animates the cards.
//   ClaudeNotify.exe --demo     shows one card of every type.
//
// Env options: CLAUDE_NOTIFY_SUBAGENTS=0 (no agent cards), CLAUDE_NOTIFY_ALWAYS=1 (notify even for the tab you're on)
// Build: see build.cmd next to this file.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Media;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

[assembly: System.Reflection.AssemblyTitle("Claude Notify")]
[assembly: System.Reflection.AssemblyVersion("2.0.0.0")]

namespace ClaudeNotify
{
    // ======================================================================= native
    static class Native
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct PROCESSENTRY32W
        {
            public uint dwSize, cntUsage, th32ProcessID; public IntPtr th32DefaultHeapID;
            public uint th32ModuleID, cntThreads, th32ParentProcessID; public int pcPriClassBase; public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
        }
        [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern bool Process32FirstW(IntPtr snap, ref PROCESSENTRY32W e);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern bool Process32NextW(IntPtr snap, ref PROCESSENTRY32W e);
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll")] public static extern bool FreeConsole();
        [DllImport("kernel32.dll")] public static extern bool AttachConsole(uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern uint GetConsoleTitleW(StringBuilder sb, uint size);
        [DllImport("kernel32.dll")] public static extern uint GetCurrentProcessId();
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextW(IntPtr h, StringBuilder sb, int max);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] public static extern IntPtr GetWindowLongPtr(IntPtr h, int i);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] public static extern IntPtr SetWindowLongPtr(IntPtr h, int i, IntPtr v);

        public class Proc { public uint Pid, Parent; public string Name; }
        public static Dictionary<uint, Proc> Snapshot()
        {
            var map = new Dictionary<uint, Proc>();
            IntPtr snap = CreateToolhelp32Snapshot(2, 0);
            if (snap == new IntPtr(-1)) return map;
            var e = new PROCESSENTRY32W(); e.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32W));
            if (Process32FirstW(snap, ref e))
                do { map[e.th32ProcessID] = new Proc { Pid = e.th32ProcessID, Parent = e.th32ParentProcessID, Name = e.szExeFile }; }
                while (Process32NextW(snap, ref e));
            CloseHandle(snap);
            return map;
        }
        public static uint FindAncestor(Dictionary<uint, Proc> map, string exe)
        {
            uint id = GetCurrentProcessId();
            for (int i = 0; i < 25 && map.ContainsKey(id); i++)
            {
                id = map[id].Parent;
                Proc p;
                if (map.TryGetValue(id, out p) && string.Equals(p.Name, exe, StringComparison.OrdinalIgnoreCase)) return id;
            }
            return 0;
        }
    }

    // ======================================================================= helpers
    static class J
    {
        public static readonly JavaScriptSerializer Ser = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 200 };
        public static Dictionary<string, object> Obj(object o) { return o as Dictionary<string, object>; }
        public static Dictionary<string, object> Obj(Dictionary<string, object> d, string k) { object v; return d != null && d.TryGetValue(k, out v) ? v as Dictionary<string, object> : null; }
        public static IList List(Dictionary<string, object> d, string k) { object v; return d != null && d.TryGetValue(k, out v) ? v as IList : null; }
        public static string Str(Dictionary<string, object> d, string k)
        {
            object v;
            if (d == null || !d.TryGetValue(k, out v) || v == null) return "";
            return v as string ?? (v is Dictionary<string, object> || v is IList ? "" : Convert.ToString(v));
        }
        public static string First(Dictionary<string, object> d, params string[] keys)
        {
            foreach (var k in keys) { var s = Str(d, k); if (s.Trim().Length > 0) return s; }
            return "";
        }
        public static Dictionary<string, object> Parse(string s)
        {
            try { return Obj(Ser.DeserializeObject(s)); } catch { return null; }
        }
    }

    // ======================================================================= hook client
    static class Client
    {
        public static readonly string PipeName = "ClaudeNotify-" + Environment.UserName;
        static readonly string Dir = AppDomain.CurrentDomain.BaseDirectory;
        public static readonly string LogDir = MakeLogDir();
        static string MakeLogDir()
        {
            string d = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClaudeNotify");
            try { Directory.CreateDirectory(d); return d; } catch { return System.IO.Path.GetTempPath(); }
        }

        public static int Run(string[] args)
        {
            string raw = "";
            try
            {
                using (var stdin = Console.OpenStandardInput())
                using (var r = new StreamReader(stdin, new UTF8Encoding(false)))
                    if (IsRedirected()) raw = r.ReadToEnd();
            }
            catch { }
            var p = J.Parse(raw) ?? new Dictionary<string, object>();
            string kind = J.Str(p, "hook_event_name");
            if (kind.Length == 0) kind = args.Length > 0 ? args[0] : "Stop";

            Dictionary<string, object> card;
            try { card = Build(p, kind); }
            catch (Exception ex) { Log("build error: " + ex.Message); card = null; }
            if (card == null) return 0;

            Log(string.Format("{0} [{1}] {2} | {3}", kind, card["tab"], card["title"], ((string)card["body"]).Replace("\r", "").Replace("\n", " / ")));

            // You're already looking at this tab: don't show a card. It is still sent (silently), so the
            // notifier knows about it and won't show a reminder for it later.
            bool silent = Environment.GetEnvironmentVariable("CLAUDE_NOTIFY_ALWAYS") != "1" &&
                IsActiveTab(Convert.ToInt32(card["cpid"]), RingAfter(kind, J.Str(card, "ntype")),
                            J.Str(card, "tab"), J.Str(card, "session"), System.IO.Path.GetFileName(J.Str(card, "folder").TrimEnd('\\', '/')));
            if (silent) { Log("  (not shown: this tab is active)"); card["silent"] = true; }

            if (!Send(card) && !silent)
            {
                Log("  notifier unreachable - falling back to Windows toast");
                Fallback(raw);
            }
            return 0;
        }

        static bool IsRedirected() { try { return Console.IsInputRedirected; } catch { return false; } }

        // ---------- event -> card
        static Dictionary<string, object> Build(Dictionary<string, object> p, string kind)
        {
            string cwd = J.Str(p, "cwd");
            string folder = cwd.Length > 0 ? System.IO.Path.GetFileName(cwd.TrimEnd('\\', '/')) : "Claude Code";
            if (folder.Length == 0) folder = cwd;
            string sid = J.Str(p, "session_id"); if (sid.Length == 0) sid = "nosession";

            List<string> tail = ReadTail(J.Str(p, "transcript_path"));
            string session = AiTitle(tail);

            uint wtPid, cpid;
            string tab = TabTitle(out wtPid, out cpid);
            if (tab.Length == 0) tab = session.Length > 0 ? session : folder;

            var tin = J.Obj(p, "tool_input");
            string tool = J.Str(p, "tool_name");
            string title = "", body = "", accent = "#9CA3AF", glyph = "\uEA8F";
            bool urgent = false, mono = false;
            string stamp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "claude-notify-perm-" + Regex.Replace(sid, @"[^\w-]", "") + ".txt");

            switch (kind)
            {
                case "PermissionRequest":
                    // Questions and plan approvals already get their own card from PreToolUse.
                    if (tool == "AskUserQuestion" || tool == "ExitPlanMode") { Log(kind + " [" + tab + "] " + tool + " skipped (question card already shown)"); return null; }
                    urgent = true; mono = true; accent = "#F5A524"; glyph = "\uE72E";
                    title = "Permission needed" + (tool.Length > 0 ? " \u00B7 " + tool : "");
                    body = ToolDetail(tin); if (body.Length == 0) body = tool;
                    try { File.WriteAllText(stamp, DateTime.UtcNow.ToString("o")); } catch { }
                    break;
                case "PreToolUse":
                    urgent = true;
                    if (tool == "ExitPlanMode")
                    {
                        accent = "#A78BFA"; glyph = "\uE9D5"; title = "Plan ready for approval";
                        body = J.Str(tin, "plan"); if (body.Length == 0) body = "Claude has a plan and is waiting for your approval.";
                    }
                    else
                    {
                        accent = "#4F9DFF"; glyph = "\uE897"; title = "Claude has a question";
                        var qs = J.List(tin, "questions");
                        body = qs != null && qs.Count > 0 ? J.Str(J.Obj(qs[0]), "question") : "";
                        if (body.Length == 0) body = "Claude is waiting for your answer.";
                        if (qs != null && qs.Count > 1) body += "  (+" + (qs.Count - 1) + " more)";
                    }
                    break;
                case "Elicitation":
                    urgent = true; accent = "#4F9DFF"; glyph = "\uE765"; title = "Input requested";
                    body = J.First(p, "message", "prompt", "mcp_server_name"); if (body.Length == 0) body = "A tool is asking for your input.";
                    break;
                case "Notification":
                {
                    string type = J.Str(p, "notification_type"), msg = J.Str(p, "message");
                    if (type == "permission_prompt" || msg.IndexOf("permission", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        try
                        {
                            if (File.Exists(stamp) && (DateTime.UtcNow - DateTime.Parse(File.ReadAllText(stamp).Trim(), null, System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime()).TotalSeconds < 60)
                            { Log(kind + "/" + type + " [" + tab + "] skipped (already shown)"); return null; }
                        }
                        catch { }
                        urgent = true; accent = "#F5A524"; glyph = "\uE72E"; title = "Permission needed";
                    }
                    else if (type == "idle_prompt") { accent = "#9CA3AF"; glyph = "\uE823"; title = "Waiting for you"; }
                    else if (type.Contains("elicitation")) { urgent = true; accent = "#4F9DFF"; glyph = "\uE765"; title = "Input requested"; }
                    else { accent = "#9CA3AF"; glyph = "\uEA8F"; title = "Claude Code"; }
                    body = msg.Length > 0 ? msg : "Claude is waiting for your input.";
                    break;
                }
                case "PermissionDenied":
                {
                    mono = true; accent = "#FB7185"; glyph = "\uE733";
                    title = "Action blocked" + (tool.Length > 0 ? " \u00B7 " + tool : "");
                    body = ToolDetail(tin);
                    string why = J.First(p, "reason", "message");
                    if (why.Length > 0) body = (body.Length > 0 ? body + "\n" : "") + why;
                    break;
                }
                case "StopFailure":
                {
                    urgent = true; accent = "#F87171"; glyph = "\uE7BA"; title = "Stopped with an error";
                    var err = J.Obj(p, "error");
                    body = err != null ? J.First(err, "message", "type") : J.First(p, "error", "error_message", "message", "reason");
                    if (body.Length == 0) body = "The task ended unexpectedly. Check the terminal.";
                    break;
                }
                case "SubagentStop":
                {
                    if (Environment.GetEnvironmentVariable("CLAUDE_NOTIFY_SUBAGENTS") == "0") return null;
                    accent = "#818CF8"; glyph = "\uE99A";
                    string agent = J.First(p, "agent_type", "subagent_type", "agent_name");
                    // No agent type = Claude Code's own hidden helpers (e.g. the next-prompt suggestion
                    // that runs right after every reply). Only real agents get a card.
                    if (agent.Length == 0)
                    {
                        try { File.WriteAllText(System.IO.Path.Combine(LogDir, "subagent-skipped.json"), J.Ser.Serialize(p)); } catch { }
                        Log(kind + " [" + tab + "] internal helper skipped");
                        return null;
                    }
                    title = "Agent finished" + (agent.Length > 0 ? " \u00B7 " + agent : "");
                    body = J.First(p, "last_assistant_message", "result"); if (body.Length == 0) body = "A sub-agent completed its work.";
                    break;
                }
                case "TaskCompleted":
                {
                    accent = "#2DD4BF"; glyph = "\uE73A"; title = "Task completed";
                    body = J.First(p, "task_subject", "subject", "title", "task_title", "description", "content");
                    var task = J.Obj(p, "task");
                    if (body.Length == 0 && task != null) body = J.First(task, "subject", "title", "description", "content");
                    if (body.Length == 0) body = "A task was marked complete.";
                    break;
                }
                default: // Stop
                    accent = "#34D399"; glyph = "\uE73E"; title = "Claude finished";
                    body = J.Str(p, "last_assistant_message");
                    if (body.Length == 0) body = LastAssistantText(tail);
                    if (body.Length == 0) body = "Reply ready.";
                    break;
            }

            return new Dictionary<string, object> {
                { "kind", kind }, { "title", title }, { "body", Clean(body, mono) }, { "tab", tab }, { "folder", cwd.Length > 0 ? cwd : folder },
                { "session", session }, { "accent", accent }, { "glyph", glyph }, { "urgent", urgent }, { "mono", mono },
                { "wtPid", (int)wtPid }, { "cpid", (int)cpid }, { "sid", sid }, { "tool", tool }, { "detail", DetailKey(tin) },
                { "ntype", J.Str(p, "notification_type") }, { "time", DateTime.Now.ToString("h:mm tt") }
            };
        }

        // Identifies one tool call (its command / path), so its card can be closed once the call has run.
        public static string DetailKey(Dictionary<string, object> tin)
        {
            string d = tin == null ? "" : ToolDetail(tin).Trim();
            return d.Length > 500 ? d.Substring(0, 500) : d;
        }

        static string ToolDetail(Dictionary<string, object> tin)
        {
            string d = J.First(tin, "command", "file_path", "notebook_path", "url", "pattern", "path", "query", "description", "prompt", "skill");
            if (d.Length == 0 && tin != null)
                foreach (var kv in tin) { var s = kv.Value as string; if (s != null && s.Trim().Length > 0) { d = s; break; } }
            return d;
        }

        static string Clean(string s, bool mono)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (!mono)
            {
                s = Regex.Replace(s, "```[\\s\\S]*?```", "[code]");
                s = Regex.Replace(s, @"\[([^\]]+)\]\([^)]+\)", "$1");
                s = Regex.Replace(s, @"[`*#>|_]+", "");
                s = Regex.Replace(s, @"\s+", " ");
            }
            s = s.Trim();
            int max = mono ? 220 : 240;
            if (s.Length > max) s = s.Substring(0, max - 1).TrimEnd() + "\u2026";
            return s;
        }

        // ---------- transcript
        static List<string> ReadTail(string path)
        {
            var lines = new List<string>();
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return lines;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    long take = Math.Min(fs.Length, 1536 * 1024);
                    fs.Seek(-take, SeekOrigin.End);
                    var buf = new byte[take];
                    int n = 0; while (n < take) { int r = fs.Read(buf, n, (int)(take - n)); if (r <= 0) break; n += r; }
                    lines.AddRange(Encoding.UTF8.GetString(buf, 0, n).Split('\n'));
                }
            }
            catch { }
            return lines;
        }
        static string AiTitle(List<string> tail)
        {
            for (int i = tail.Count - 1; i >= 0; i--)
                if (tail[i].Contains("\"type\":\"ai-title\"")) { var o = J.Parse(tail[i]); var t = J.Str(o, "aiTitle"); if (t.Length > 0) return t; }
            return "";
        }
        static string LastAssistantText(List<string> tail)
        {
            for (int i = tail.Count - 1; i >= 0; i--)
            {
                if (!tail[i].Contains("\"type\":\"assistant\"")) continue;
                var o = J.Parse(tail[i]);
                var content = J.List(J.Obj(o, "message"), "content");
                if (content == null) continue;
                var sb = new StringBuilder();
                foreach (var c in content) { var d = J.Obj(c); if (J.Str(d, "type") == "text") sb.Append(J.Str(d, "text")).Append(' '); }
                if (sb.ToString().Trim().Length > 0) return sb.ToString();
            }
            return "";
        }

        // ---------- Windows Terminal tab title
        static string TabTitle(out uint wtPid, out uint claudePid)
        {
            wtPid = 0; claudePid = 0;
            try
            {
                var map = Native.Snapshot();
                uint claude = Native.FindAncestor(map, "claude.exe");
                if (claude == 0) claude = Native.FindAncestor(map, "node.exe");
                wtPid = Native.FindAncestor(map, "WindowsTerminal.exe");
                claudePid = claude;
                if (claude == 0) return "";
                Native.FreeConsole();
                if (!Native.AttachConsole(claude)) return "";
                var sb = new StringBuilder(1024);
                Native.GetConsoleTitleW(sb, (uint)sb.Capacity);
                Native.FreeConsole();
                string t = sb.ToString();
                // Strip leading spinner / status glyphs Claude puts in front of the title
                int k = 0;
                while (k < t.Length && !char.IsLetterOrDigit(t[k])) k++;
                t = t.Substring(k).Trim();
                if (Regex.IsMatch(t, @"(?i)^(administrator:\s*)?(c:\\|.*\\(cmd|powershell|pwsh|claude)\.exe$)")) return "";
                return t;
            }
            catch { return ""; }
        }

        // True when a Windows Terminal window is in front AND its selected tab is this session's tab.
        // (A Windows Terminal window's title is always the title of its selected tab.)
        // Matches the selected tab against every name this session might show: the title Claude sets,
        // the session's auto title, and the project folder (tabs can be renamed in Windows Terminal).
        // The tab ring state this event leaves behind (what ClaudeTab sets for it), used to put the
        // ring back after the active-tab marker check.
        static string RingAfter(string kind, string ntype)
        {
            switch (kind)
            {
                case "Stop": case "StopFailure": return "0;0";
                case "PermissionRequest": case "Elicitation": case "PreToolUse": return "4;100";
                case "Notification": return ntype == "idle_prompt" ? "0;0" : "4;100";
                default: return "3;0";   // agent / task / blocked happen while Claude keeps working
            }
        }

        static bool IsActiveTab(int cpid, string ringAfter, params string[] names)
        {
            try
            {
                IntPtr fg = Native.GetForegroundWindow();
                uint pid; Native.GetWindowThreadProcessId(fg, out pid);
                string proc = Process.GetProcessById((int)pid).ProcessName;
                if (!Regex.IsMatch(proc, "^(WindowsTerminal|conhost|OpenConsole)$", RegexOptions.IgnoreCase)) return false;
                var sb = new StringBuilder(1024);
                Native.GetWindowTextW(fg, sb, sb.Capacity);
                string shown = NormTitle(sb.ToString());
                if (shown.Length == 0) return false;
                foreach (var n in names)
                    if (NormTitle(n).Length > 0 && string.Equals(shown, NormTitle(n), StringComparison.OrdinalIgnoreCase)) return true;
                // Names differ (e.g. the tab was renamed): ask Windows Terminal directly with the ring marker.
                if (cpid > 0 && string.Equals(proc, "WindowsTerminal", StringComparison.OrdinalIgnoreCase))
                {
                    bool? sel = Navigator.TabIsSelected(cpid, fg, ringAfter);
                    if (sel == true) { Log("  (selected tab '" + shown + "' is this session: found by marker)"); return true; }
                    if (sel == false) { Log("  (selected tab is '" + shown + "', another session: checked by marker)"); return false; }
                }
                Log("  (selected tab is '" + shown + "'; this session is '" + string.Join("' / '", names) + "')");
                return false;
            }
            catch { return false; }
        }

        public static string NormTitle(string t)
        {
            if (string.IsNullOrEmpty(t)) return "";
            t = Regex.Replace(t, @"\s+-\s+Windows Terminal$", "", RegexOptions.IgnoreCase);
            int k = 0;
            while (k < t.Length && !char.IsLetterOrDigit(t[k])) k++;   // spinner / status glyphs
            return t.Substring(k).Trim();
        }

        // ---------- delivery
        public static bool Send(Dictionary<string, object> card)
        {
            byte[] data = Encoding.UTF8.GetBytes(J.Ser.Serialize(card));
            if (TrySend(data, 300)) return true;
            StartDaemon();
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 6000) { if (TrySend(data, 500)) return true; Thread.Sleep(150); }
            return false;
        }
        static bool TrySend(byte[] data, int timeout)
        {
            try
            {
                using (var c = new NamedPipeClientStream(".", PipeName, PipeDirection.Out))
                {
                    c.Connect(timeout);
                    c.Write(data, 0, data.Length);
                    c.Flush();
                    return true;
                }
            }
            catch { return false; }
        }
        static void StartDaemon()
        {
            string exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
            // Create it outside Claude's process tree so it survives the hook and the tab closing.
            try
            {
                using (var mc = new System.Management.ManagementClass("Win32_Process"))
                {
                    var r = mc.InvokeMethod("Create", new object[] { "\"" + exe + "\" --daemon", Dir, null, null });
                    if (Convert.ToInt32(r) == 0) return;
                }
            }
            catch { }
            try { Process.Start(new ProcessStartInfo(exe, "--daemon") { UseShellExecute = false, CreateNoWindow = true }); } catch { }
        }
        static void Fallback(string raw)
        {
            try
            {
                string ps1 = System.IO.Path.Combine(Dir, "claude-notify.ps1");
                if (!File.Exists(ps1)) return;
                var psi = new ProcessStartInfo("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -File \"" + ps1 + "\"")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true };
                var pr = Process.Start(psi);
                var w = new StreamWriter(pr.StandardInput.BaseStream, new UTF8Encoding(false));
                w.Write(raw); w.Close();
            }
            catch { }
        }

        public static void Log(string msg)
        {
            try
            {
                string f = System.IO.Path.Combine(LogDir, "notify.log");
                var fi = new FileInfo(f);
                if (fi.Exists && fi.Length > 512 * 1024) File.Copy(f, f + ".old", true);
                if (fi.Exists && fi.Length > 512 * 1024) File.WriteAllText(f, "");
                File.AppendAllText(f, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + msg + Environment.NewLine, new UTF8Encoding(false));
            }
            catch { }
        }

        public static void Demo()
        {
            uint wt, cp; string tab = TabTitle(out wt, out cp); if (tab.Length == 0) tab = "Demo tab";
            string folder = Environment.CurrentDirectory;
            string sid = "demo-" + DateTime.Now.Ticks;
            Func<string, string, string, string, string, bool, bool, Dictionary<string, object>> mk = (kind, title, body, accent, glyph, urgent, mono) =>
                new Dictionary<string, object> { { "kind", kind }, { "title", title }, { "body", body }, { "tab", tab }, { "folder", folder }, { "accent", accent },
                    { "glyph", glyph }, { "urgent", urgent }, { "mono", mono }, { "wtPid", (int)wt }, { "cpid", (int)cp }, { "sid", sid },
                    { "time", DateTime.Now.ToString("h:mm tt") } };
            var cards = new[] {
                mk("Stop", "Claude finished", "Login API added and all 24 tests pass. Ready for review.", "#34D399", "\uE73E", false, false),
                mk("TaskCompleted", "Task completed", "Write unit tests for the auth module", "#2DD4BF", "\uE73A", false, false),
                mk("SubagentStop", "Agent finished \u00B7 Explore", "Found 3 files that reference the payment gateway.", "#818CF8", "\uE99A", false, false),
                mk("PermissionDenied", "Action blocked \u00B7 Bash", "rm -rf build\nBlocked by auto mode", "#FB7185", "\uE733", false, true),
                mk("PreToolUse", "Claude has a question", "Which database should I use for the new service?  (+1 more)", "#4F9DFF", "\uE897", true, false),
                mk("PermissionRequest", "Permission needed \u00B7 Bash", "npm install express jsonwebtoken", "#F5A524", "\uE72E", true, true),
            };
            foreach (var c in cards) { Send(c); Thread.Sleep(450); }
        }
    }

    // ======================================================================= daemon
    static class Daemon
    {
        public const string HookPrefix = "\u0001HOOK\n";

        public static void Run()
        {
            bool created;
            var mutex = new Mutex(true, @"Local\ClaudeNotifyDaemon-" + Environment.UserName, out created);
            if (!created) return;

            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var mgr = new ToastManager(app);
            var t = new Thread(() => PipeLoop(mgr, app.Dispatcher)) { IsBackground = true, Name = "pipe" };
            t.Start();
            app.Run();
            GC.KeepAlive(mutex);
        }

        static void PipeLoop(ToastManager mgr, Dispatcher ui)
        {
            while (true)
            {
                try
                {
                    using (var s = new NamedPipeServerStream(Client.PipeName, PipeDirection.In, 4, PipeTransmissionMode.Byte, PipeOptions.None))
                    {
                        s.WaitForConnection();
                        string text;
                        using (var r = new StreamReader(s, Encoding.UTF8)) text = r.ReadToEnd();
                        // ClaudeTab forwards some raw hook events (prompt sent, tool ran, reply done) so the
                        // notifier can close cards you've already dealt with in the terminal.
                        if (text.StartsWith(HookPrefix))
                        {
                            var h = J.Parse(text.Substring(HookPrefix.Length));
                            if (h != null) ui.BeginInvoke(new Action(() => mgr.OnHook(h)));
                            continue;
                        }
                        var d = J.Parse(text);
                        if (d != null) ui.BeginInvoke(new Action(() => mgr.Show(d)));
                    }
                }
                catch { Thread.Sleep(200); }
            }
        }
    }

}
