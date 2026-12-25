// ClaudeNotifyUI — "Terminal" notification cards: monospace, near-black, dashed header rule,
// accent "claude" tag, the command types itself out, a block cursor blinks while Claude waits,
// clickable key hints, and a thin accent line that drains until the card closes.
// Old Glass version: backup\ClaudeNotifyUI.glass.cs

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Media;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Shell;
using System.Windows.Threading;

namespace ClaudeNotify
{
    static class Dwm
    {
        [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int val, int size);
        public static void Set(IntPtr h, int attr, int v) { try { DwmSetWindowAttribute(h, attr, ref v, 4); } catch { } }
        public static int Bgr(Color c) { return c.R | (c.G << 8) | (c.B << 16); }   // COLORREF 0x00BBGGRR
    }

    class ToastManager
    {
        readonly Application app;
        readonly List<Toast> toasts = new List<Toast>();   // index 0 = newest (bottom)
        DateTime lastActivity = DateTime.UtcNow;
        const int MaxVisible = 5;
        const double Gap = 10, Edge = 14;

        public ToastManager(Application app)
        {
            this.app = app;
            var idle = new DispatcherTimer { Interval = TimeSpan.FromMinutes(10) };
            idle.Tick += delegate { if (toasts.Count == 0 && (DateTime.UtcNow - lastActivity).TotalHours > 6) app.Shutdown(); };
            idle.Start();
            SystemParameters.StaticPropertyChanged += (s, e) =>
            {
                if (e.PropertyName != "WorkArea") return;
                foreach (var t in toasts) { t.TargetLeft = SystemParameters.WorkArea.Right - t.Width - Edge; t.BeginAnimation(Window.LeftProperty, null); t.Left = t.TargetLeft; }
                Layout(false);
            };
        }

        // ---- duplicate control (the notifier is one process, so these checks can't race)
        readonly Dictionary<string, DateTime> recent = new Dictionary<string, DateTime>();      // exact same event
        readonly Dictionary<string, DateTime> lastUrgent = new Dictionary<string, DateTime>();  // per session: needs-you card
        readonly Dictionary<string, DateTime> lastStop = new Dictionary<string, DateTime>();    // per session: reply finished

        static bool Within(Dictionary<string, DateTime> m, string k, TimeSpan span)
        {
            DateTime t; return m.TryGetValue(k, out t) && DateTime.UtcNow - t < span;
        }

        // Returns why the card must not be shown, or null to show it.
        string DuplicateReason(string sid, string kind, string ntype, string title, string body, bool urgent)
        {
            if (Within(recent, sid + "|" + kind + "|" + title + "|" + body, TimeSpan.FromSeconds(30)))
                return "same event already received";
            if (kind == "Notification")
            {
                bool idle = ntype == "idle_prompt" || title.StartsWith("Waiting");
                if (idle && (Within(lastStop, sid, TimeSpan.FromMinutes(30)) || Within(lastUrgent, sid, TimeSpan.FromMinutes(30))))
                    return "reminder for a reply that already had a card";
                if (!idle && urgent && Within(lastUrgent, sid, TimeSpan.FromSeconds(120)))
                    return "reminder for a request that already has a card";
            }
            return null;
        }

        public void Show(Dictionary<string, object> d)
        {
            lastActivity = DateTime.UtcNow;
            string sid = J.Str(d, "sid"), kind = J.Str(d, "kind");
            bool urgent = d.ContainsKey("urgent") && d["urgent"] is bool && (bool)d["urgent"];
            bool silent = d.ContainsKey("silent") && d["silent"] is bool && (bool)d["silent"];
            if (sid.Length > 0)
            {
                string why = DuplicateReason(sid, kind, J.Str(d, "ntype"), J.Str(d, "title"), J.Str(d, "body"), urgent);
                if (why != null) { Client.Log("  (not shown: " + why + ")"); return; }
                var now = DateTime.UtcNow;
                recent[sid + "|" + kind + "|" + J.Str(d, "title") + "|" + J.Str(d, "body")] = now;
                if (urgent) lastUrgent[sid] = now;
                if (kind == "Stop") lastStop[sid] = now;
                if (recent.Count > 500) recent.Clear();
            }
            if (silent) return;   // you're on that tab; remembered above so no reminder follows

            var t = new Toast(d, this);
            toasts.Insert(0, t);
            var wa = SystemParameters.WorkArea;
            t.TargetLeft = wa.Right - t.Width - Edge;
            t.Left = t.TargetLeft + Toast.SlideDistance;
            t.Top = wa.Bottom;
            t.Show();
            t.UpdateLayout();
            MakeRoom(t);
            Layout(true);
            t.AnimateIn();
            PlaySound(t.Urgent);
            Client.Log(string.Format("  card shown: {0} ({1} on screen)", kind, toasts.Count));
        }

        public void Removed(Toast t) { toasts.Remove(t); Layout(false); }

        // Keeps the stack tidy without ever losing a card that is waiting for you:
        //  - more than MaxVisible cards: close the oldest information-only cards (never the new one)
        //  - stack taller than the screen: close the oldest information-only card, and only if none
        //    is left, the oldest card of all.
        void MakeRoom(Toast newest)
        {
            while (toasts.Count > MaxVisible)
            {
                int idx = toasts.FindLastIndex(x => !x.Urgent && x != newest);
                if (idx < 0) break;
                Evict(idx);
            }
            double avail = SystemParameters.WorkArea.Height - 2 * Edge;
            while (toasts.Count > 1 && StackHeight() > avail)
            {
                int idx = toasts.FindLastIndex(x => !x.Urgent && x != newest);
                if (idx < 0) idx = toasts.Count - 1;
                Evict(idx);
            }
        }

        double StackHeight()
        {
            double h = 0;
            foreach (var x in toasts) h += x.ActualHeight + Gap;
            return h - Gap;
        }

        void Evict(int idx)
        {
            var old = toasts[idx];
            toasts.RemoveAt(idx);
            Client.Log("  older card closed to make room: " + old.Kind + (old.Urgent ? " (screen full)" : ""));
            old.Dismiss(true);
        }

        // A hook event forwarded by ClaudeTab: close the cards you've already dealt with in the terminal.
        public void OnHook(Dictionary<string, object> p)
        {
            string sid = J.Str(p, "session_id"), ev = J.Str(p, "hook_event_name");
            if (sid.Length == 0) return;
            string tool = J.Str(p, "tool_name"), detail = Client.DetailKey(J.Obj(p, "tool_input"));
            var close = new List<Toast>();
            foreach (var t in toasts)
            {
                if (t.Sid != sid) continue;
                bool hit;
                switch (ev)
                {
                    case "UserPromptSubmit":   // you typed in that tab: all its cards are old news
                        hit = true; break;
                    case "PostToolUse":        // the tool you approved / the question you answered has run
                        hit = t.Urgent && ((t.Tool == tool && (t.Kind == "PreToolUse" || t.Detail == detail)) || t.Kind == "Notification");
                        break;
                    case "Stop":               // Claude finished: nothing in that session is waiting any more
                        hit = t.Urgent && t.Kind != "StopFailure"; break;
                    default: hit = false; break;
                }
                if (hit) close.Add(t);
            }
            if (ev == "UserPromptSubmit") { lastStop.Remove(sid); lastUrgent.Remove(sid); }
            if (close.Count == 0) return;
            foreach (var t in close) t.Dismiss(false);
            Client.Log(string.Format("  closed {0} card(s) after {1} in that tab", close.Count, ev));
        }

        void Layout(bool fresh)
        {
            var wa = SystemParameters.WorkArea;
            double y = wa.Bottom - Edge;
            for (int i = 0; i < toasts.Count; i++)
            {
                var t = toasts[i];
                y -= t.ActualHeight;
                if (fresh && i == 0) { t.BeginAnimation(Window.TopProperty, null); t.Top = y; }
                else t.BeginAnimation(Window.TopProperty, new DoubleAnimation(y, TimeSpan.FromMilliseconds(340)) { EasingFunction = new QuinticEase { EasingMode = EasingMode.EaseOut } });
                y -= Gap;
            }
        }

        static void PlaySound(bool urgent)
        {
            try
            {
                string f = urgent ? @"C:\Windows\Media\Windows Notify Calendar.wav" : @"C:\Windows\Media\Windows Notify System Generic.wav";
                if (File.Exists(f)) new SoundPlayer(f).Play(); else SystemSounds.Asterisk.Play();
            }
            catch { }
        }

        public static void FocusTerminal(int wtPid)
        {
            try
            {
                Process p = null;
                if (wtPid > 0) { try { p = Process.GetProcessById(wtPid); } catch { } }
                if (p == null || p.MainWindowHandle == IntPtr.Zero)
                    foreach (var x in Process.GetProcessesByName("WindowsTerminal")) if (x.MainWindowHandle != IntPtr.Zero) { p = x; break; }
                if (p == null) return;
                IntPtr h = p.MainWindowHandle;
                if (Native.IsIconic(h)) Native.ShowWindow(h, 9);
                Native.SetForegroundWindow(h);
            }
            catch { }
        }
    }

    // Types text into a TextBlock one character at a time. The untyped part is already in the
    // layout (transparent), so the card never changes height while typing.
    class Typer
    {
        readonly Run typed, rest;
        readonly string text;
        DispatcherTimer timer;
        DateTime start;
        double totalMs;

        public Typer(TextBlock tb, string text, Brush fg, FrameworkElement cursor)
        {
            this.text = text;
            typed = new Run("") { Foreground = fg };
            rest = new Run(text) { Foreground = Brushes.Transparent };
            tb.Inlines.Add(typed);
            if (cursor != null) tb.Inlines.Add(new InlineUIContainer(cursor) { BaselineAlignment = BaselineAlignment.TextBottom });
            tb.Inlines.Add(rest);
        }

        public void Start(int delayMs)
        {
            totalMs = Math.Max(220, Math.Min(760, text.Length * 18));
            start = DateTime.UtcNow.AddMilliseconds(delayMs);
            timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(15) };
            timer.Tick += delegate
            {
                double f = (DateTime.UtcNow - start).TotalMilliseconds / totalMs;
                if (f < 0) return;
                int n = f >= 1 ? text.Length : (int)Math.Ceiling(f * text.Length);
                typed.Text = text.Substring(0, n);
                rest.Text = text.Substring(n);
                if (n >= text.Length) timer.Stop();
            };
            timer.Start();
        }

        public void Finish() { if (timer != null) timer.Stop(); typed.Text = text; rest.Text = ""; }
    }

    class Toast : Window
    {
        public const double SlideDistance = 40;
        const double Fs = 12.5, Lh = 19;
        static readonly FontFamily Mono = new FontFamily("Cascadia Mono, Cascadia Code, Consolas");
        static readonly SolidColorBrush BgB = B(0x0B, 0x0D, 0x10), LineB = B(0x2A, 0x30, 0x38), TextB = B(0xC9, 0xD1, 0xD9),
                                        BrightB = B(0xE6, 0xED, 0xF3), MutedB = B(0x6E, 0x76, 0x81), HoverB = B(0x1A, 0x1F, 0x26);
        static readonly Color LineC = Color.FromRgb(0x2A, 0x30, 0x38);

        public bool Urgent;
        public double TargetLeft;
        public readonly Border Root;
        public readonly string Sid, Kind, Tool, Detail;
        readonly ToastManager mgr;
        readonly int wtPid, cpid;
        readonly string[] names;
        readonly Color accent;
        readonly SolidColorBrush accentB;
        readonly ScaleTransform drain = new ScaleTransform(1, 1);
        readonly List<Typer> typers = new List<Typer>();
        AnimationClock timer;
        bool closing;
        FrameworkElement closeBtn;
        IntPtr hwnd;

        static SolidColorBrush B(byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); return x; }
        static bool Flag(Dictionary<string, object> d, string k) { return d.ContainsKey(k) && d[k] is bool && (bool)d[k]; }

        static TextBlock Txt(Brush fg)
        {
            return new TextBlock { FontFamily = Mono, FontSize = Fs, LineHeight = Lh, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, Foreground = fg };
        }

        // Short keyword shown in the accent colour at the start of the status line.
        static string Label(string kind, string title)
        {
            switch (kind)
            {
                case "PermissionRequest": return "permission";
                case "PreToolUse": return title.StartsWith("Plan") ? "plan" : "question";
                case "Elicitation": return "input";
                case "Notification":
                    if (title.StartsWith("Permission")) return "permission";
                    if (title.StartsWith("Waiting")) return "idle";
                    if (title.StartsWith("Input")) return "input";
                    return "notice";
                case "PermissionDenied": return "blocked";
                case "StopFailure": return "error";
                case "SubagentStop": return "agent";
                case "TaskCompleted": return "task";
                default: return "done";
            }
        }

        static string ShortPath(string folder)
        {
            string f = (folder ?? "").TrimEnd('\\', '/');
            if (f.Length == 0) return "";
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\');
            if (string.Equals(f, home, StringComparison.OrdinalIgnoreCase)) return "~";
            string name = System.IO.Path.GetFileName(f);
            if (name.Length == 0) name = f;
            return f.StartsWith(home + "\\", StringComparison.OrdinalIgnoreCase) ? "~/" + name : name;
        }

        public Toast(Dictionary<string, object> d, ToastManager mgr)
        {
            this.mgr = mgr;
            Urgent = Flag(d, "urgent");
            bool mono = Flag(d, "mono");
            object wp; wtPid = d.TryGetValue("wtPid", out wp) && wp != null ? Convert.ToInt32(wp) : 0;
            object cp; cpid = d.TryGetValue("cpid", out cp) && cp != null ? Convert.ToInt32(cp) : 0;
            Sid = J.Str(d, "sid"); Kind = J.Str(d, "kind"); Tool = J.Str(d, "tool"); Detail = J.Str(d, "detail");
            names = new[] { J.Str(d, "tab"), J.Str(d, "session"), System.IO.Path.GetFileName(J.Str(d, "folder").TrimEnd('\\', '/')) };
            try { accent = (Color)ColorConverter.ConvertFromString(J.Str(d, "accent")); } catch { accent = Color.FromRgb(0x9C, 0xA3, 0xAF); }
            accentB = new SolidColorBrush(accent); accentB.Freeze();

            string kind = J.Str(d, "kind"), title = J.Str(d, "title"), body = J.Str(d, "body"), tab = J.Str(d, "tab"), folder = J.Str(d, "folder");
            string sub = "";
            int dot = title.IndexOf(" \u00B7 ");
            if (dot >= 0) sub = title.Substring(dot + 3);

            // ---- window: non-layered so DWM gives it rounded corners, a border and a shadow
            WindowStyle = WindowStyle.None; AllowsTransparency = false; ResizeMode = ResizeMode.NoResize;
            Background = BgB; Topmost = true; ShowInTaskbar = false; ShowActivated = false; Focusable = false;
            Width = 420; SizeToContent = SizeToContent.Height; UseLayoutRounding = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
            WindowChrome.SetWindowChrome(this, new WindowChrome
            {
                CaptionHeight = 0, GlassFrameThickness = new Thickness(-1), ResizeBorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(0), UseAeroCaptionButtons = false
            });
            SourceInitialized += delegate { ApplyFrame(); };

            Root = new Border { Opacity = 0, Cursor = Cursors.Hand, Background = BgB };
            var outer = new Grid();
            outer.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            outer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var col = new StackPanel { Margin = new Thickness(14, 10, 14, 12) };
            outer.Children.Add(col);

            // ---- header:  [claude] ~/folder  Tab name ............ 12:41 PM  ✕
            var head = new Grid();
            foreach (var w in new[] { GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto })
                head.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
            var tagText = Txt(BgB); tagText.Text = "claude"; tagText.FontWeight = FontWeights.Bold; tagText.LineHeight = 16;
            var tag = new Border { Background = accentB, CornerRadius = new CornerRadius(3), Padding = new Thickness(6, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, Child = tagText };
            head.Children.Add(tag);
            string shortPath = ShortPath(folder);
            if (shortPath.Length > 0)
            {
                var path = Txt(MutedB); path.Text = shortPath; path.Margin = new Thickness(10, 0, 0, 0); path.MaxWidth = 120;
                path.TextTrimming = TextTrimming.CharacterEllipsis; path.VerticalAlignment = VerticalAlignment.Center; path.ToolTip = folder;
                Grid.SetColumn(path, 1); head.Children.Add(path);
            }
            var tabT = Txt(BrightB); tabT.Text = tab; tabT.Margin = new Thickness(10, 0, 0, 0);
            tabT.TextTrimming = TextTrimming.CharacterEllipsis; tabT.VerticalAlignment = VerticalAlignment.Center; tabT.ToolTip = tab;
            Grid.SetColumn(tabT, 2); head.Children.Add(tabT);
            var time = Txt(MutedB); time.Text = J.Str(d, "time"); time.Margin = new Thickness(10, 0, 0, 0); time.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(time, 3); head.Children.Add(time);
            var xText = Txt(TextB); xText.Text = "\u2715"; xText.FontSize = 11; xText.HorizontalAlignment = HorizontalAlignment.Center; xText.VerticalAlignment = VerticalAlignment.Center;
            var close = new Border { Width = 22, Height = 20, CornerRadius = new CornerRadius(3), Margin = new Thickness(6, -2, -6, -2), Background = Brushes.Transparent, Opacity = 0, Cursor = Cursors.Arrow, Child = xText, ToolTip = "Dismiss" };
            close.MouseEnter += delegate { close.Background = HoverB; };
            close.MouseLeave += delegate { close.Background = Brushes.Transparent; };
            close.MouseLeftButtonUp += (s, e) => { e.Handled = true; Dismiss(false); };
            closeBtn = close;
            Grid.SetColumn(close, 4); head.Children.Add(close);
            col.Children.Add(head);

            // ---- dashed rule
            col.Children.Add(new Rectangle
            {
                Height = 1, Margin = new Thickness(0, 7, 0, 8), SnapsToDevicePixels = true,
                Fill = new DrawingBrush(new GeometryDrawing(new SolidColorBrush(LineC), null, new RectangleGeometry(new Rect(0, 0, 3, 1))))
                {
                    TileMode = TileMode.Tile, Viewport = new Rect(0, 0, 6, 1), ViewportUnits = BrushMappingMode.Absolute,
                    Viewbox = new Rect(0, 0, 6, 1), ViewboxUnits = BrushMappingMode.Absolute
                }
            });

            // ---- status line:  permission  Bash wants approval
            string label = Label(kind, title);
            string what = title;
            if (label == "permission") what = sub.Length > 0 ? sub + " wants approval" : "Claude needs your approval";
            var status = Txt(TextB); status.TextTrimming = TextTrimming.CharacterEllipsis;
            status.Inlines.Add(new Run(label) { Foreground = accentB, FontWeight = FontWeights.Bold });
            status.Inlines.Add(new Run("  " + what));
            col.Children.Add(status);

            // ---- body: "$ command" for shell tools, "› text" otherwise; types itself out
            if (body.Length > 0)
            {
                string first = body, rest = "";
                if (mono)
                {
                    int nl = body.IndexOf('\n');
                    if (nl >= 0) { first = body.Substring(0, nl).TrimEnd(); rest = body.Substring(nl + 1).Trim(); }
                }
                bool shell = mono && (sub.IndexOf("Bash", StringComparison.OrdinalIgnoreCase) >= 0 || sub.IndexOf("PowerShell", StringComparison.OrdinalIgnoreCase) >= 0);
                var line = Txt(TextB);
                line.TextWrapping = TextWrapping.Wrap; line.TextTrimming = TextTrimming.CharacterEllipsis; line.MaxHeight = Lh * 3 + 3; line.Margin = new Thickness(0, 2, 0, 0);
                line.Inlines.Add(new Run(shell ? "$ " : "\u203A ") { Foreground = accentB });
                typers.Add(new Typer(line, first, mono ? BrightB : TextB, Urgent && rest.Length == 0 ? MakeCursor() : null));
                col.Children.Add(line);
                if (rest.Length > 0)
                {
                    var note = Txt(MutedB); note.Text = "# " + rest.Replace("\n", " ");
                    note.TextWrapping = TextWrapping.Wrap; note.TextTrimming = TextTrimming.CharacterEllipsis; note.MaxHeight = Lh * 2 + 3;
                    col.Children.Add(note);
                }
            }

            // ---- key hints (clickable)
            if (Urgent)
            {
                var keys = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
                keys.Children.Add(MakeKey("enter", "go to tab", () => { GoToTab(); Dismiss(false); }));
                keys.Children.Add(MakeKey("esc", "later", () => Dismiss(false)));
                col.Children.Add(keys);
            }

            // ---- draining accent line (routine cards only)
            var bar = new Border { Height = 2, Background = accentB, Opacity = Urgent ? 0 : 0.85, RenderTransform = drain, RenderTransformOrigin = new Point(0, 0.5) };
            Grid.SetRow(bar, 1);
            outer.Children.Add(bar);

            Root.Child = outer;
            Content = Root;

            // ---- interactions
            Root.MouseLeftButtonUp += (s, e) => { if (!e.Handled) { GoToTab(); Dismiss(false); } };
            Root.ToolTip = "Click to go to this tab";
            MouseEnter += delegate
            {
                closeBtn.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(120)));
                if (hwnd != IntPtr.Zero) Dwm.Set(hwnd, 34, Dwm.Bgr(accent));       // border lights up in the event colour
                if (timer != null && timer.Controller != null) timer.Controller.Pause();
            };
            MouseLeave += delegate
            {
                closeBtn.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(200)));
                if (hwnd != IntPtr.Zero) Dwm.Set(hwnd, 34, Dwm.Bgr(LineC));
                if (timer != null && timer.Controller != null) timer.Controller.Resume();
            };
        }

        void GoToTab()
        {
            Client.Log("click: " + Kind + " [" + names[0] + "]");
            // If the tab's previous ring state can't be read, put back what this event implies.
            Navigator.Go(wtPid, cpid, names, Urgent ? "4;100" : "0;0");
        }

        FrameworkElement MakeCursor()
        {
            var c = new Border { Width = 7, Height = 14, Background = accentB, Margin = new Thickness(1, 0, 0, -2) };
            var blink = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromSeconds(1), RepeatBehavior = RepeatBehavior.Forever };
            blink.KeyFrames.Add(new DiscreteDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            blink.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(530))));
            c.BeginAnimation(OpacityProperty, blink);
            return c;
        }

        FrameworkElement MakeKey(string key, string text, Action onClick)
        {
            var kt = Txt(accentB); kt.Text = key; kt.LineHeight = 16;
            var kbd = new Border { BorderBrush = LineB, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3), Padding = new Thickness(5, 0, 5, 1), VerticalAlignment = VerticalAlignment.Center, Child = kt };
            var lt = Txt(TextB); lt.Text = text; lt.Margin = new Thickness(7, 0, 0, 0); lt.VerticalAlignment = VerticalAlignment.Center;
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(kbd); row.Children.Add(lt);
            var hit = new Border { Background = Brushes.Transparent, Padding = new Thickness(0, 2, 18, 2), Cursor = Cursors.Hand, Child = row };
            hit.MouseEnter += delegate { lt.Foreground = BrightB; kbd.Background = HoverB; kbd.BorderBrush = accentB; };
            hit.MouseLeave += delegate { lt.Foreground = TextB; kbd.Background = null; kbd.BorderBrush = LineB; };
            hit.MouseLeftButtonUp += (s, e) => { e.Handled = true; onClick(); };
            return hit;
        }

        void ApplyFrame()
        {
            hwnd = new WindowInteropHelper(this).Handle;
            long ex = Native.GetWindowLongPtr(hwnd, -20).ToInt64();
            Native.SetWindowLongPtr(hwnd, -20, new IntPtr(ex | 0x08000000 /*NOACTIVATE*/ | 0x80 /*TOOLWINDOW*/));
            var src = HwndSource.FromHwnd(hwnd);
            if (src != null && src.CompositionTarget != null) src.CompositionTarget.BackgroundColor = Color.FromRgb(0x0B, 0x0D, 0x10);
            Dwm.Set(hwnd, 20, 1);                 // dark mode frame
            Dwm.Set(hwnd, 33, 2);                 // rounded corners
            Dwm.Set(hwnd, 34, Dwm.Bgr(LineC));    // thin grey border
        }

        public void AnimateIn()
        {
            BeginAnimation(LeftProperty, new DoubleAnimation(TargetLeft + SlideDistance, TargetLeft, TimeSpan.FromMilliseconds(320)) { EasingFunction = new QuinticEase { EasingMode = EasingMode.EaseOut } });
            Root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)) { BeginTime = TimeSpan.FromMilliseconds(30) });
            foreach (var t in typers) t.Start(160);

            if (!Urgent)
            {
                timer = new DoubleAnimation(1, 0, TimeSpan.FromSeconds(7)).CreateClock();
                timer.Completed += delegate { if (timer.CurrentState != ClockState.Active) Dismiss(false); };
                drain.ApplyAnimationClock(ScaleTransform.ScaleXProperty, timer);
            }
        }

        public void Dismiss(bool quick)
        {
            if (closing) return;
            closing = true;
            if (timer != null && timer.Controller != null) { try { timer.Controller.Pause(); } catch { } }
            var dur = TimeSpan.FromMilliseconds(quick ? 140 : 220);
            var slide = new DoubleAnimation(TargetLeft + SlideDistance, dur) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
            slide.Completed += delegate { Close(); mgr.Removed(this); };
            Root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, dur));
            BeginAnimation(LeftProperty, slide);
        }
    }

    // ======================================================================= entry
    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--daemon") { Daemon.Run(); return 0; }
            if (args.Length > 0 && args[0] == "--demo") { Client.Demo(); return 0; }
            if (args.Length > 1 && args[0] == "--render") { RenderTest(args[1]); return 0; }
            // Diagnostic: --goto <claudePid> [wtPid]  runs the same "go to tab" a click does.
            if (args.Length > 1 && args[0] == "--goto") { Navigator.RunNow(0, int.Parse(args[1]), new string[0], "3;0"); return 0; }
            return Client.Run(args);
        }

        // Diagnostic: show sample cards in-process and save what WPF rendered to PNG files.
        static void RenderTest(string png)
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var mgr = new ToastManager(app);
            string now = DateTime.Now.ToString("h:mm tt");
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var samples = new[] {
                new Dictionary<string, object> { { "kind", "Stop" }, { "title", "Claude finished" }, { "body", "Login API added and all 24 tests pass. The new endpoints are documented in README and ready for review." },
                    { "tab", "api-server" }, { "folder", home + @"\projects\api-server" }, { "accent", "#34D399" }, { "urgent", false }, { "mono", false }, { "time", now } },
                new Dictionary<string, object> { { "kind", "PreToolUse" }, { "title", "Claude has a question" }, { "body", "Which notification design should I build?" },
                    { "tab", "web-app" }, { "folder", @"D:\work\web-app" }, { "accent", "#4F9DFF" }, { "urgent", true }, { "mono", false }, { "time", now } },
                new Dictionary<string, object> { { "kind", "PermissionDenied" }, { "title", "Action blocked \u00B7 Bash" }, { "body", "rm -rf build\nBlocked by auto mode" },
                    { "tab", "Refactor login flow" }, { "folder", home + @"\projects\auth" }, { "accent", "#FB7185" }, { "urgent", false }, { "mono", true }, { "time", now } },
                new Dictionary<string, object> { { "kind", "PermissionRequest" }, { "title", "Permission needed \u00B7 Bash" }, { "body", "npm install express jsonwebtoken" },
                    { "tab", "Refactor login flow" }, { "folder", home + @"\projects\auth" }, { "accent", "#F5A524" }, { "urgent", true }, { "mono", true }, { "time", now } },
            };
            app.Dispatcher.BeginInvoke(new Action(() =>
            {
                foreach (var s in samples) mgr.Show(s);
                var tm = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1800) };
                tm.Tick += delegate
                {
                    tm.Stop();
                    int idx = 0;
                    foreach (Window w in app.Windows)
                    {
                        var el = ((Toast)w).Root;
                        double wd = el.ActualWidth, ht = el.ActualHeight, pad = 20;
                        var dpi = VisualTreeHelper.GetDpi(el);
                        var rtb = new RenderTargetBitmap((int)((wd + pad * 2) * dpi.DpiScaleX), (int)((ht + pad * 2) * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
                        var dv = new DrawingVisual();
                        using (var dc = dv.RenderOpen())
                        {
                            dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb(0x1E, 0x3A, 0x8A), Color.FromRgb(0x2E, 0x10, 0x65), 30), null, new Rect(0, 0, wd + pad * 2, ht + pad * 2));
                            var card = new Rect(pad, pad, wd, ht);
                            dc.PushClip(new RectangleGeometry(card, 8, 8));
                            dc.DrawRectangle(new VisualBrush(el), null, card);
                            dc.Pop();
                            dc.DrawRoundedRectangle(null, new Pen(new SolidColorBrush(Color.FromRgb(0x2A, 0x30, 0x38)), 1), card, 8, 8);
                        }
                        rtb.Render(dv);
                        var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(rtb));
                        using (var fs = File.Create(png.Replace(".png", "-" + (idx++) + ".png"))) enc.Save(fs);
                    }
                    app.Shutdown();
                };
                tm.Start();
            }));
            app.Run();
        }
    }
}
