// AutoEnter: after Claude's push-to-talk dictation (hold Right Ctrl) inserts the text, press Enter automatically.
// Logic: Right Ctrl held alone >= MIN_HOLD ms -> on release we are "armed" for ARM_WINDOW ms.
// While armed, if the focused field's text changes (read via UI Automation) and stays stable -> Enter.
// Fallback: if an injected Ctrl+V arrives while armed -> Enter after AFTER_PASTE ms. Once.
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

class AutoEnter : Form
{
    const int MIN_HOLD = 300;      // ms Right Ctrl must be held to count as dictation
    const int ARM_WINDOW = 6000;   // ms after release during which we wait for the text
    const int AFTER_PASTE = 120;   // ms from a detected Ctrl+V paste to Enter

    const int WH_KEYBOARD_LL = 13;
    const int WM_KEYDOWN = 0x100, WM_KEYUP = 0x101, WM_SYSKEYDOWN = 0x104, WM_SYSKEYUP = 0x105;
    const int WM_CLIPBOARDUPDATE = 0x031D;
    const uint LLKHF_INJECTED = 0x10;
    const int VK_RCONTROL = 0xA3, VK_LCONTROL = 0xA2, VK_CONTROL = 0x11, VK_V = 0x56, VK_RETURN = 0x0D;
    static readonly IntPtr OUR_MARKER = (IntPtr)0x4155544F; // "AUTO" in dwExtraInfo, so we ignore our own keystrokes

    [StructLayout(LayoutKind.Sequential)]
    struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)]
    struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)]
    struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
    // NOTE: the union must include MOUSEINPUT (its largest member), otherwise sizeof(INPUT) on x64 is 32 instead of 40
    // and SendInput silently returns 0 (error 87) without sending anything.
    [StructLayout(LayoutKind.Explicit)]
    struct INPUT { [FieldOffset(0)] public uint type; [FieldOffset(8)] public MOUSEINPUT mi; [FieldOffset(8)] public KEYBDINPUT ki; }

    delegate IntPtr HookProc(int code, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int id, HookProc fn, IntPtr mod, uint thread);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr w, IntPtr l);
    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("user32.dll")] static extern uint MapVirtualKey(uint code, uint mapType);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] static extern bool AddClipboardFormatListener(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("kernel32.dll")] static extern IntPtr GetModuleHandle(string name);

    static HookProc procRef;
    IntPtr hook;
    NotifyIcon trayIcon;
    Timer enterTimer = new Timer();
    bool enabled = true;
    bool log = File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "log.on"));
    string logPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "auto-enter.log");

    // state
    long rctrlSince = 0;           // when Right Ctrl went down (0 = not held)
    bool rctrlAlone = false;       // no other keys pressed while Right Ctrl was held
    long armedUntil = 0;           // until when we wait for the text
    bool injectedV = false;
    volatile int generation = 0;   // bumped on every arm/disarm
    volatile string baseline = null; // field text at the moment Right Ctrl was pressed
    IntPtr dictationWindow = IntPtr.Zero; // foreground window when Right Ctrl was released

    // --- UI Automation: read the focused field's text (Claude inserts text without Ctrl+V or the clipboard) ---
    static string FieldText()
    {
        try
        {
            var e = System.Windows.Automation.AutomationElement.FocusedElement;
            if (e == null) return null;
            object p;
            if (e.TryGetCurrentPattern(System.Windows.Automation.ValuePattern.Pattern, out p))
                return ((System.Windows.Automation.ValuePattern)p).Current.Value;
            if (e.TryGetCurrentPattern(System.Windows.Automation.TextPattern.Pattern, out p))
                return ((System.Windows.Automation.TextPattern)p).DocumentRange.GetText(20000);
        }
        catch { }
        return null;
    }

    void ReadBaseline()
    {
        new System.Threading.Thread(() => { baseline = FieldText(); Log("baseline: " + Short(baseline)); }) { IsBackground = true }.Start();
    }

    void WatchField(int mine)
    {
        new System.Threading.Thread(() =>
        {
            string last = null; long lastChange = 0;
            while (generation == mine && Now() <= armedUntil)
            {
                string t = FieldText();
                if (t != null && baseline != null && t != baseline && t.Trim().Length > 0)
                {
                    if (t != last) { last = t; lastChange = Now(); }
                    else if (Now() - lastChange >= 250) // text is stable -> send
                    {
                        Log("field changed: " + Short(last));
                        // Press Enter; if the field still holds the text (app ignored it), retry up to 4 times
                        for (int attempt = 1; attempt <= 4 && generation == mine; attempt++)
                        {
                            Invoke((Action)(() => { Log("Enter, attempt " + attempt); SendEnter(); }));
                            long until = Now() + 350;
                            bool sent = false;
                            while (Now() < until)
                            {
                                System.Threading.Thread.Sleep(40);
                                string after = FieldText();
                                if (after == null || after != last) { sent = true; break; }
                            }
                            if (sent) { Log("field cleared, done"); break; }
                            if (attempt == 4) { Log("Enter ignored 4 times - buttons near the field:"); LogButtons(); }
                        }
                        if (generation == mine) { armedUntil = 0; generation++; }
                        return;
                    }
                }
                System.Threading.Thread.Sleep(40);
            }
        }) { IsBackground = true }.Start();
    }

    // Diagnostics: if the app ignores Enter, list buttons around the field (candidates for "Send")
    void LogButtons()
    {
        try
        {
            var e = System.Windows.Automation.AutomationElement.FocusedElement;
            var walker = System.Windows.Automation.TreeWalker.ControlViewWalker;
            var cond = new System.Windows.Automation.PropertyCondition(
                System.Windows.Automation.AutomationElement.ControlTypeProperty, System.Windows.Automation.ControlType.Button);
            for (int i = 0; i < 6 && e != null; i++)
            {
                e = walker.GetParent(e);
                if (e == null) break;
                var buttons = e.FindAll(System.Windows.Automation.TreeScope.Descendants, cond);
                if (buttons.Count < 3) continue;
                foreach (System.Windows.Automation.AutomationElement b in buttons)
                    Log("  button [" + b.Current.Name + "] id=[" + b.Current.AutomationId + "] enabled=" + b.Current.IsEnabled);
                break;
            }
        }
        catch (Exception ex) { Log("  error reading buttons: " + ex.Message); }
    }

    static string Short(string s) { if (s == null) return "null"; s = s.Replace("\n", "⏎"); return s.Length > 40 ? s.Substring(0, 40) + "…(" + s.Length + ")" : s; }

    static long Now() { return Environment.TickCount & 0x7FFFFFFF; }

    [STAThread]
    static void Main()
    {
        bool isNew;
        using (var m = new System.Threading.Mutex(true, "AutoEnter_ClaudeDictation", out isNew))
        {
            if (!isNew) return;
            Application.EnableVisualStyles();
            Application.Run(new AutoEnter());
        }
    }

    AutoEnter()
    {
        ShowInTaskbar = false;
        WindowState = FormWindowState.Minimized;
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        Opacity = 0;

        var menu = new ContextMenuStrip();
        var itemEnabled = new ToolStripMenuItem("Enabled") { Checked = true, CheckOnClick = true };
        itemEnabled.CheckedChanged += (s, e) => { enabled = itemEnabled.Checked; UpdateIcon(); };
        menu.Items.Add(itemEnabled);
        menu.Items.Add("Exit", null, (s, e) => { trayIcon.Visible = false; Application.Exit(); });
        trayIcon = new NotifyIcon { ContextMenuStrip = menu, Visible = true };
        trayIcon.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) itemEnabled.Checked = !itemEnabled.Checked; };
        UpdateIcon();

        enterTimer.Interval = AFTER_PASTE;
        enterTimer.Tick += (s, e) => { enterTimer.Stop(); SendEnter(); };

        procRef = HookCallback;
        hook = SetWindowsHookEx(WH_KEYBOARD_LL, procRef, GetModuleHandle(null), 0);
        Log("start, hook=" + hook);
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        Visible = false;
        if (log) AddClipboardFormatListener(Handle); // diagnostics only
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_CLIPBOARDUPDATE) Log("clipboard changed" + (IsArmed() ? " (armed)" : ""));
        base.WndProc(ref m);
    }

    void UpdateIcon()
    {
        var bmp = new Bitmap(16, 16);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            var color = enabled ? Color.FromArgb(46, 160, 67) : Color.Gray;
            using (var p = new Pen(color, 2.4f))
            {
                // Enter arrow ↵
                g.DrawLine(p, 13, 2, 13, 10);
                g.DrawLine(p, 13, 10, 3, 10);
                g.DrawLine(p, 3, 10, 7, 6);
                g.DrawLine(p, 3, 10, 7, 14);
            }
        }
        trayIcon.Icon = Icon.FromHandle(bmp.GetHicon());
        trayIcon.Text = "AutoEnter: " + (enabled ? "on" : "off") + " (click to toggle)";
    }

    bool IsArmed() { return armedUntil != 0 && Now() <= armedUntil; }

    IntPtr HookCallback(int code, IntPtr w, IntPtr l)
    {
        if (code >= 0)
        {
            var k = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(l, typeof(KBDLLHOOKSTRUCT));
            if (k.dwExtraInfo != OUR_MARKER)
            {
                bool down = (int)w == WM_KEYDOWN || (int)w == WM_SYSKEYDOWN;
                bool up = (int)w == WM_KEYUP || (int)w == WM_SYSKEYUP;
                bool injected = (k.flags & LLKHF_INJECTED) != 0;
                HandleKey((int)k.vkCode, down, up, injected);
            }
        }
        return CallNextHookEx(hook, code, w, l);
    }

    void HandleKey(int vk, bool down, bool up, bool injected)
    {
        if (log && (IsArmed() || rctrlSince != 0 || injected))
            Log((down ? "dn " : "up ") + vk.ToString("X2") + (injected ? " inj" : ""));

        if (!injected)
        {
            if (vk == VK_RCONTROL)
            {
                if (down && rctrlSince == 0) { rctrlSince = Now(); rctrlAlone = !OtherModifierDown(); armedUntil = 0; generation++; baseline = null; if (enabled) ReadBaseline(); }
                else if (up && rctrlSince != 0)
                {
                    long held = Now() - rctrlSince;
                    rctrlSince = 0;
                    // Ctrl+Shift (or Alt/Win) dictation = a different mode: insert only, no Enter
                    if (OtherModifierDown()) rctrlAlone = false;
                    if (enabled && rctrlAlone && held >= MIN_HOLD)
                    {
                        armedUntil = Now() + ARM_WINDOW;
                        dictationWindow = GetForegroundWindow();
                        injectedV = false;
                        generation++;
                        WatchField(generation);
                        Log("armed after " + held + " ms");
                    }
                }
                return;
            }
            if (down)
            {
                if (rctrlSince != 0) rctrlAlone = false; // Right Ctrl + another key = a normal shortcut
                if (IsArmed())
                {
                    // The user pressed something (Esc or any other key): cancel, don't send
                    armedUntil = 0; generation++; enterTimer.Stop();
                    Log("disarmed by key " + vk.ToString("X2"));
                }
            }
            return;
        }

        // injected keys (from the dictation tool)
        if (!IsArmed()) return;
        if (vk == VK_V && down && CtrlDown()) injectedV = true;
        if (vk == VK_V && up && injectedV)
        {
            armedUntil = 0; injectedV = false; generation++;
            Log("paste detected -> Enter in " + AFTER_PASTE + " ms");
            enterTimer.Stop(); enterTimer.Start();
        }
    }

    static bool OtherModifierDown()
    {
        foreach (int vk in new[] { 0x10, 0xA0, 0xA1, 0x12, 0xA4, 0xA5, 0x5B, 0x5C, VK_LCONTROL }) // Shift, Alt, Win, Left Ctrl
            if ((GetAsyncKeyState(vk) & 0x8000) != 0) return true;
        return false;
    }

    static bool CtrlDown()
    {
        return (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0
            || (GetAsyncKeyState(VK_LCONTROL) & 0x8000) != 0
            || (GetAsyncKeyState(VK_RCONTROL) & 0x8000) != 0;
    }

    void SendEnter()
    {
        if (!enabled) return;
        if (CtrlDown()) { enterTimer.Start(); return; } // wait until Ctrl is released, so it's not Ctrl+Enter
        // never press Enter in a different window than the one where the dictation happened
        if (dictationWindow != IntPtr.Zero && GetForegroundWindow() != dictationWindow) { Log("different window in front - Enter skipped"); return; }
        ushort scan = (ushort)MapVirtualKey(VK_RETURN, 0); // 0x1C - Chromium derives KeyboardEvent.code from it
        var inp = new INPUT[2];
        inp[0].type = 1; inp[0].ki = new KEYBDINPUT { wVk = VK_RETURN, wScan = scan, dwExtraInfo = OUR_MARKER };
        inp[1].type = 1; inp[1].ki = new KEYBDINPUT { wVk = VK_RETURN, wScan = scan, dwFlags = 2, dwExtraInfo = OUR_MARKER };
        int size = Marshal.SizeOf(typeof(INPUT));
        uint count = SendInput(2, inp, size);
        int err = Marshal.GetLastWin32Error();
        if (count == 2) Log("Enter sent to " + ForegroundProcessName());
        else Log("SendInput FAILED: returned " + count + "/2, error " + err + ", INPUT size " + size);
    }

    static string ForegroundProcessName()
    {
        try { uint pid; GetWindowThreadProcessId(GetForegroundWindow(), out pid); return Process.GetProcessById((int)pid).ProcessName; }
        catch { return "?"; }
    }

    void Log(string s)
    {
        if (!log) return;
        try { File.AppendAllText(logPath, DateTime.Now.ToString("HH:mm:ss.fff") + " " + s + Environment.NewLine); } catch { }
    }
}
