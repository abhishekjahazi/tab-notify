// ClaudeTab - shows Claude Code's state on its Windows Terminal tab (OSC 9;4 progress ring).
//   ClaudeTab.exe busy    spinning ring    (task running)
//   ClaudeTab.exe wait    yellow ring      (Claude needs your permission / answer)
//   ClaudeTab.exe clear   normal tab icon  (finished)
// Finds the claude.exe process it was launched from, attaches to that console and writes the
// escape code there, so each tab shows its own session's state.
// Build: csc /target:winexe /platform:x64 /optimize /out:ClaudeTab.exe ClaudeTab.cs

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

[assembly: System.Reflection.AssemblyTitle("Claude Tab Status")]

static class ClaudeTab
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PROCESSENTRY32W
    {
        public uint dwSize, cntUsage, th32ProcessID; public IntPtr th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID; public int pcPriClassBase; public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32FirstW(IntPtr snap, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32NextW(IntPtr snap, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] static extern bool FreeConsole();
    [DllImport("kernel32.dll")] static extern bool AttachConsole(uint pid);
    [DllImport("kernel32.dll")] static extern uint GetCurrentProcessId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool WriteFile(IntPtr h, byte[] buf, uint len, out uint written, IntPtr overlapped);

    const uint ATTACH_PARENT_PROCESS = 0xFFFFFFFF;

    static int Main(string[] args)
    {
        string mode = args.Length > 0 ? args[0].ToLowerInvariant() : "clear";
        if (mode == "watch") { uint wp; if (args.Length > 1 && uint.TryParse(args[1], out wp)) Watch(wp); return 0; }

        // Drain the hook JSON (Claude pipes it in) and skip the "idle" reminder.
        string input = "";
        try { if (Console.IsInputRedirected) using (var r = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false))) input = r.ReadToEnd(); } catch { }
        // The "idle" reminder means Claude has been sitting at the prompt for a while: whatever the ring
        // shows, nothing is running, so clear it (safety net against a stuck spinner).
        if (mode == "wait" && input.Contains("\"idle_prompt\"")) mode = "clear";
        // A question or plan approval is about to be shown: that's "waiting for you", not "busy".
        if (mode == "busy" && System.Text.RegularExpressions.Regex.IsMatch(input, "\"tool_name\"\\s*:\\s*\"(AskUserQuestion|ExitPlanMode)\"")) mode = "wait";

        // Tell the notifier when you've typed a prompt, a tool has run or a reply is done, so it can
        // close the cards for things you've already dealt with in the terminal.
        bool prompt = System.Text.RegularExpressions.Regex.IsMatch(input, "\"hook_event_name\"\\s*:\\s*\"UserPromptSubmit\"");
        if (prompt || System.Text.RegularExpressions.Regex.IsMatch(input, "\"hook_event_name\"\\s*:\\s*\"(PostToolUse|Stop)\""))
            Forward(input);

        // Slash commands (/resume, /config, /clear ...) get no reply, so no "finished" event would ever
        // stop the spinner. Don't start it for them; it starts when Claude runs its first tool.
        if (prompt && mode == "busy" && System.Text.RegularExpressions.Regex.IsMatch(input, "\"prompt\"\\s*:\\s*\"\\s*/")) return 0;

        // Tool calls made by sub-agents (they carry "agent_id") don't start the spinner. Background
        // agents keep working after Claude's reply is finished, and they end with SubagentStop rather
        // than Stop, so a spinner they started would never stop. While Claude itself is working, its
        // own tool calls keep the spinner going anyway.
        if (mode == "busy" && System.Text.RegularExpressions.Regex.IsMatch(input, "\"agent_id\"\\s*:\\s*\"[^\"]")) return 0;

        string seq;
        switch (mode)
        {
            case "busy": seq = "\x1b]9;4;3;0\x07"; break;    // indeterminate: animated ring
            case "wait": seq = "\x1b]9;4;4;100\x07"; break;  // paused: yellow ring
            default: seq = "\x1b]9;4;0;0\x07"; break;        // clear
        }

        uint target = FindAncestor("claude.exe");
        FreeConsole();
        bool ok = target != 0 && AttachConsole(target);
        if (!ok) ok = AttachConsole(ATTACH_PARENT_PROCESS);
        if (!ok) return 0;

        // GENERIC_READ|GENERIC_WRITE, share read|write, OPEN_EXISTING
        IntPtr h = CreateFileW("CONOUT$", 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (h == new IntPtr(-1)) return 0;
        byte[] b = Encoding.ASCII.GetBytes(seq);
        uint w; WriteFile(h, b, (uint)b.Length, out w, IntPtr.Zero);
        CloseHandle(h);
        FreeConsole();

        if (target != 0)
        {
            SaveState(target, mode);
            if (mode == "busy") StartWatcher(target);
        }
        return 0;
    }

    // ---------- stuck-spinner watcher
    // Pressing Esc to stop Claude sends no "finished" event, so nothing would stop the spinner.
    // While the spinner is on, a small watcher reads the session's console title: Claude Code
    // starts it with a moving glyph while it works and with "✳" when it's idle. Once the title has
    // said idle for a few seconds and the tab is still marked busy, the watcher clears the spinner.

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern uint GetConsoleTitleW(StringBuilder sb, uint size);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr h, uint ms);

    static string StatePath(uint cpid)
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClaudeNotify", "tabs");
        return Path.Combine(dir, cpid + ".txt");
    }

    static void SaveState(uint cpid, string mode)
    {
        try { string p = StatePath(cpid); Directory.CreateDirectory(Path.GetDirectoryName(p)); File.WriteAllText(p, mode); } catch { }
    }

    static string ReadState(uint cpid)
    {
        try { return File.ReadAllText(StatePath(cpid)).Trim(); } catch { return ""; }
    }

    static void StartWatcher(uint cpid)
    {
        try
        {
            bool fresh;
            using (var m = new System.Threading.Mutex(false, "Local\\ClaudeTabWatch-" + cpid, out fresh))
                if (!fresh) return;   // a watcher for this session is already running
            // ShellExecute, so the watcher doesn't hold on to the hook's output pipes.
            var psi = new System.Diagnostics.ProcessStartInfo(System.Reflection.Assembly.GetExecutingAssembly().Location, "watch " + cpid);
            psi.UseShellExecute = true;
            psi.WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden;
            System.Diagnostics.Process.Start(psi);
        }
        catch { }
    }

    static void Watch(uint cpid)
    {
        bool fresh;
        using (var m = new System.Threading.Mutex(true, "Local\\ClaudeTabWatch-" + cpid, out fresh))
        {
            if (!fresh) return;
            IntPtr proc = OpenProcess(0x00100000 /* SYNCHRONIZE */, false, cpid);
            if (proc == IntPtr.Zero) return;
            try
            {
                int idleFor = 0;
                while (WaitForSingleObject(proc, 1000) != 0)   // until Claude exits, checking once a second
                {
                    if (ReadState(cpid) != "busy") return;     // finished, waiting for you, or cleared: done
                    string t = TitleOf(cpid);
                    if (t == null) return;
                    idleFor = t.StartsWith("✳") ? idleFor + 1 : 0;
                    if (idleFor >= 5)
                    {
                        if (ReadState(cpid) == "busy" && WriteTo(cpid, "\x1b]9;4;0;0\x07")) SaveState(cpid, "clear");
                        return;
                    }
                }
            }
            finally { CloseHandle(proc); }
        }
    }

    static string TitleOf(uint cpid)
    {
        FreeConsole();
        if (!AttachConsole(cpid)) return null;
        try { var sb = new StringBuilder(1024); GetConsoleTitleW(sb, (uint)sb.Capacity); return sb.ToString(); }
        finally { FreeConsole(); }
    }

    static bool WriteTo(uint cpid, string seq)
    {
        FreeConsole();
        if (!AttachConsole(cpid)) return false;
        try
        {
            IntPtr h = CreateFileW("CONOUT$", 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (h == new IntPtr(-1)) return false;
            byte[] b = Encoding.ASCII.GetBytes(seq);
            uint w; bool ok = WriteFile(h, b, (uint)b.Length, out w, IntPtr.Zero);
            CloseHandle(h);
            return ok;
        }
        finally { FreeConsole(); }
    }

    static void Forward(string input)
    {
        try
        {
            using (var c = new System.IO.Pipes.NamedPipeClientStream(".", "ClaudeNotify-" + Environment.UserName, System.IO.Pipes.PipeDirection.Out))
            {
                c.Connect(150);   // notifier not running: nothing to close
                byte[] b = Encoding.UTF8.GetBytes("\u0001HOOK\n" + input);
                c.Write(b, 0, b.Length);
                c.Flush();
            }
        }
        catch { }
    }

    static uint FindAncestor(string exe)
    {
        var parent = new Dictionary<uint, uint>();
        var name = new Dictionary<uint, string>();
        IntPtr snap = CreateToolhelp32Snapshot(2 /* TH32CS_SNAPPROCESS */, 0);
        if (snap == new IntPtr(-1)) return 0;
        var e = new PROCESSENTRY32W(); e.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32W));
        if (Process32FirstW(snap, ref e))
            do { parent[e.th32ProcessID] = e.th32ParentProcessID; name[e.th32ProcessID] = e.szExeFile; }
            while (Process32NextW(snap, ref e));
        CloseHandle(snap);

        uint id = GetCurrentProcessId();
        for (int i = 0; i < 20 && parent.ContainsKey(id); i++)
        {
            id = parent[id];
            string n;
            if (name.TryGetValue(id, out n) && string.Equals(n, exe, StringComparison.OrdinalIgnoreCase)) return id;
        }
        return 0;
    }
}
