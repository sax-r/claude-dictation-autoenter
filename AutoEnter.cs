// AutoEnter: po dyktowaniu prawym Ctrl (Claude Code beta) i wklejeniu tekstu od razu wciska Enter.
// Logika: prawy Ctrl trzymany sam >= MIN_HOLD ms -> po puszczeniu "uzbrojenie" na OKNO ms.
// Gdy w tym czasie tekst pola z fokusem się zmieni (odczyt przez UI Automation) i ustabilizuje -> Enter.
// Zapasowo: gdy przyjdzie sztuczne (wstrzyknięte) Ctrl+V -> po PO_WKLEJENIU ms wysyłamy Enter. Raz.
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

class AutoEnter : Form
{
    const int MIN_HOLD = 300;      // ms trzymania prawego Ctrl, żeby uznać to za dyktowanie
    const int OKNO = 6000;         // ms po puszczeniu, w których czekamy na wklejenie
    const int PO_WKLEJENIU = 120;  // ms od wklejenia do Entera

    const int WH_KEYBOARD_LL = 13;
    const int WM_KEYDOWN = 0x100, WM_KEYUP = 0x101, WM_SYSKEYDOWN = 0x104, WM_SYSKEYUP = 0x105;
    const int WM_CLIPBOARDUPDATE = 0x031D;
    const uint LLKHF_INJECTED = 0x10;
    const int VK_RCONTROL = 0xA3, VK_LCONTROL = 0xA2, VK_CONTROL = 0x11, VK_V = 0x56, VK_RETURN = 0x0D, VK_ESCAPE = 0x1B;
    static readonly IntPtr MOJ_ZNACZNIK = (IntPtr)0x4155544F; // "AUTO" w dwExtraInfo, żeby ignorować własne klawisze

    [StructLayout(LayoutKind.Sequential)]
    struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)]
    struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)]
    struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
    // UWAGA: unia musi zawierać MOUSEINPUT (największy człon), inaczej rozmiar INPUT na x64 wychodzi 32 zamiast 40
    // i SendInput zwraca 0 (błąd 87) – nic nie wysyła. To był powód, że Enter "nie działał".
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
    NotifyIcon ikona;
    Timer timerEnter = new Timer();
    bool wlaczony = true;
    bool log = File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "log.on"));
    string logPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "auto-enter.log");

    // stan
    long rctrlOd = 0;          // kiedy wciśnięto prawy Ctrl (0 = nie trzymany)
    bool rctrlSam = false;     // czy w trakcie trzymania nie było innych klawiszy
    long uzbrojonyDo = 0;      // do kiedy czekamy na wklejenie
    bool vWstrzykniete = false;
    volatile int pokolenie = 0; // zmienia się przy każdym uzbrojeniu/rozbrojeniu
    volatile string bazowy = null; // tekst pola w chwili wciśnięcia prawego Ctrl
    IntPtr oknoDyktowania = IntPtr.Zero; // okno na wierzchu w chwili puszczenia prawego Ctrl

    // --- UI Automation: odczyt tekstu pola z fokusem (Claude wstawia tekst bez Ctrl+V i bez schowka) ---
    static string TekstPola()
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

    void CzytajBazowy()
    {
        new System.Threading.Thread(() => { bazowy = TekstPola(); Log("bazowy: " + Skrot(bazowy)); }) { IsBackground = true }.Start();
    }

    void ObserwujPole(int moje)
    {
        new System.Threading.Thread(() =>
        {
            string ostatni = null; long ostatniaZmiana = 0;
            while (pokolenie == moje && Teraz() <= uzbrojonyDo)
            {
                string t = TekstPola();
                if (t != null && bazowy != null && t != bazowy && t.Trim().Length > 0)
                {
                    if (t != ostatni) { ostatni = t; ostatniaZmiana = Teraz(); }
                    else if (Teraz() - ostatniaZmiana >= 250) // tekst stabilny -> wysyłamy
                    {
                        Log("pole zmienione: " + Skrot(ostatni));
                        // Enter, a jeśli pole nadal ma ten tekst (Claude zignorował), ponów do 4 razy
                        for (int proba = 1; proba <= 4 && pokolenie == moje; proba++)
                        {
                            Invoke((Action)(() => { Log("Enter, próba " + proba); WyslijEnter(); }));
                            long koniec = Teraz() + 350;
                            bool wyslane = false;
                            while (Teraz() < koniec)
                            {
                                System.Threading.Thread.Sleep(40);
                                string po = TekstPola();
                                if (po == null || po != ostatni) { wyslane = true; break; }
                            }
                            if (wyslane) { Log("pole wyczyszczone, gotowe"); break; }
                            if (proba == 4) { Log("Enter zignorowany 4 razy – przyciski w pobliżu pola:"); LogujPrzyciski(); }
                        }
                        if (pokolenie == moje) { uzbrojonyDo = 0; pokolenie++; }
                        return;
                    }
                }
                System.Threading.Thread.Sleep(40);
            }
        }) { IsBackground = true }.Start();
    }

    // Diagnostyka: gdyby aplikacja ignorowała Enter, wypisz przyciski wokół pola (kandydaci na "Wyślij")
    void LogujPrzyciski()
    {
        try
        {
            var e = System.Windows.Automation.AutomationElement.FocusedElement;
            var w = System.Windows.Automation.TreeWalker.ControlViewWalker;
            var war = new System.Windows.Automation.PropertyCondition(
                System.Windows.Automation.AutomationElement.ControlTypeProperty, System.Windows.Automation.ControlType.Button);
            for (int i = 0; i < 6 && e != null; i++)
            {
                e = w.GetParent(e);
                if (e == null) break;
                var b = e.FindAll(System.Windows.Automation.TreeScope.Descendants, war);
                if (b.Count < 3) continue;
                foreach (System.Windows.Automation.AutomationElement x in b)
                    Log("  przycisk [" + x.Current.Name + "] id=[" + x.Current.AutomationId + "] aktywny=" + x.Current.IsEnabled);
                break;
            }
        }
        catch (Exception ex) { Log("  błąd odczytu przycisków: " + ex.Message); }
    }

    static string Skrot(string s) { if (s == null) return "null"; s = s.Replace("\n", "⏎"); return s.Length > 40 ? s.Substring(0, 40) + "…(" + s.Length + ")" : s; }

    static long Teraz() { return Environment.TickCount & 0x7FFFFFFF; }

    [STAThread]
    static void Main()
    {
        bool nowy;
        using (var m = new System.Threading.Mutex(true, "AutoEnter_ClaudeDyktowanie", out nowy))
        {
            if (!nowy) return;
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
        var pWl = new ToolStripMenuItem("Włączony") { Checked = true, CheckOnClick = true };
        pWl.CheckedChanged += (s, e) => { wlaczony = pWl.Checked; OdswiezIkone(); };
        menu.Items.Add(pWl);
        menu.Items.Add("Zamknij", null, (s, e) => { ikona.Visible = false; Application.Exit(); });
        ikona = new NotifyIcon { ContextMenuStrip = menu, Visible = true };
        ikona.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) pWl.Checked = !pWl.Checked; };
        OdswiezIkone();

        timerEnter.Interval = PO_WKLEJENIU;
        timerEnter.Tick += (s, e) => { timerEnter.Stop(); WyslijEnter(); };

        procRef = HookProc_;
        hook = SetWindowsHookEx(WH_KEYBOARD_LL, procRef, GetModuleHandle(null), 0);
        Log("start, hook=" + hook);
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        Visible = false;
        if (log) AddClipboardFormatListener(Handle); // tylko diagnostyka
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_CLIPBOARDUPDATE) Log("schowek zmieniony" + (Uzbrojony() ? " (uzbrojony)" : ""));
        base.WndProc(ref m);
    }

    void OdswiezIkone()
    {
        var bmp = new Bitmap(16, 16);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            var kolor = wlaczony ? Color.FromArgb(46, 160, 67) : Color.Gray;
            using (var p = new Pen(kolor, 2.4f))
            {
                // strzałka Enter ↵
                g.DrawLine(p, 13, 2, 13, 10);
                g.DrawLine(p, 13, 10, 3, 10);
                g.DrawLine(p, 3, 10, 7, 6);
                g.DrawLine(p, 3, 10, 7, 14);
            }
        }
        var stara = ikona.Icon;
        ikona.Icon = Icon.FromHandle(bmp.GetHicon());
        ikona.Text = "AutoEnter: " + (wlaczony ? "włączony" : "wyłączony") + " (klik = przełącz)";
    }

    bool Uzbrojony() { return uzbrojonyDo != 0 && Teraz() <= uzbrojonyDo; }

    IntPtr HookProc_(int code, IntPtr w, IntPtr l)
    {
        if (code >= 0)
        {
            var k = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(l, typeof(KBDLLHOOKSTRUCT));
            if (k.dwExtraInfo != MOJ_ZNACZNIK)
            {
                bool down = (int)w == WM_KEYDOWN || (int)w == WM_SYSKEYDOWN;
                bool up = (int)w == WM_KEYUP || (int)w == WM_SYSKEYUP;
                bool wstrz = (k.flags & LLKHF_INJECTED) != 0;
                ObsluzKlawisz((int)k.vkCode, down, up, wstrz);
            }
        }
        return CallNextHookEx(hook, code, w, l);
    }

    void ObsluzKlawisz(int vk, bool down, bool up, bool wstrz)
    {
        if (log && (Uzbrojony() || rctrlOd != 0 || wstrz))
            Log((down ? "dn " : "up ") + vk.ToString("X2") + (wstrz ? " inj" : ""));

        if (!wstrz)
        {
            if (vk == VK_RCONTROL)
            {
                if (down && rctrlOd == 0) { rctrlOd = Teraz(); rctrlSam = true; uzbrojonyDo = 0; pokolenie++; bazowy = null; if (wlaczony) CzytajBazowy(); }
                else if (up && rctrlOd != 0)
                {
                    long trzymal = Teraz() - rctrlOd;
                    rctrlOd = 0;
                    if (wlaczony && rctrlSam && trzymal >= MIN_HOLD)
                    {
                        uzbrojonyDo = Teraz() + OKNO;
                        oknoDyktowania = GetForegroundWindow();
                        vWstrzykniete = false;
                        pokolenie++;
                        ObserwujPole(pokolenie);
                        Log("uzbrojony po " + trzymal + " ms");
                    }
                }
                return;
            }
            if (down)
            {
                if (rctrlOd != 0) rctrlSam = false; // prawy Ctrl + inny klawisz = zwykły skrót
                if (Uzbrojony())
                {
                    // Ty coś naciskasz: Esc anuluje, każdy inny klawisz też (piszesz sam -> nie wysyłamy)
                    uzbrojonyDo = 0; pokolenie++; timerEnter.Stop();
                    Log("rozbrojony przez klawisz " + vk.ToString("X2"));
                }
            }
            return;
        }

        // klawisze wstrzyknięte (od programu do dyktowania)
        if (!Uzbrojony()) return;
        if (vk == VK_V && down && CtrlWcisniety()) vWstrzykniete = true;
        if (vk == VK_V && up && vWstrzykniete)
        {
            uzbrojonyDo = 0; vWstrzykniete = false; pokolenie++;
            Log("wklejenie wykryte -> Enter za " + PO_WKLEJENIU + " ms");
            timerEnter.Stop(); timerEnter.Start();
        }
    }

    static bool CtrlWcisniety()
    {
        return (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0
            || (GetAsyncKeyState(VK_LCONTROL) & 0x8000) != 0
            || (GetAsyncKeyState(VK_RCONTROL) & 0x8000) != 0;
    }

    void WyslijEnter()
    {
        if (!wlaczony) return;
        if (CtrlWcisniety()) { timerEnter.Start(); return; } // poczekaj aż Ctrl puszczony, żeby nie było Ctrl+Enter
        // nie wciskaj Entera w innym oknie niż to, w którym dyktowano
        if (oknoDyktowania != IntPtr.Zero && GetForegroundWindow() != oknoDyktowania) { Log("inne okno na wierzchu – Enter pominięty"); return; }
        ushort skan = (ushort)MapVirtualKey(VK_RETURN, 0); // 0x1C – Chromium bierze z tego KeyboardEvent.code
        var inp = new INPUT[2];
        inp[0].type = 1; inp[0].ki = new KEYBDINPUT { wVk = VK_RETURN, wScan = skan, dwExtraInfo = MOJ_ZNACZNIK };
        inp[1].type = 1; inp[1].ki = new KEYBDINPUT { wVk = VK_RETURN, wScan = skan, dwFlags = 2, dwExtraInfo = MOJ_ZNACZNIK };
        int rozmiar = Marshal.SizeOf(typeof(INPUT));
        uint ile = SendInput(2, inp, rozmiar);
        int blad = Marshal.GetLastWin32Error();
        if (ile == 2) Log("Enter wysłany do " + NazwaOkna());
        else Log("SendInput NIE zadziałał: zwrócił " + ile + "/2, błąd " + blad + ", rozmiar INPUT " + rozmiar);
    }

    static string NazwaOkna()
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
