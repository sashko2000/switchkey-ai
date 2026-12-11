using System.Runtime.InteropServices;
using static KeyboardSwitcher.Native;

namespace KeyboardSwitcher;

/// <summary>
/// Learning from corrections: the switch that records them, the proposed rules (found by counting or by the model),
/// and the rules already learned. Nothing is sent to the model until "Ask the model" is pressed.
/// </summary>
internal sealed class LearnWindow
{
    public interface IHost : NetModelsWindow.IHost
    {
        /// <summary>Turn recording on or off (saves the setting).</summary>
        void SetLearning(bool on);
        /// <summary>Also record every automatic switch (saves the setting).</summary>
        void SetLogSwitches(bool on);
        /// <summary>Add and remove rules, save the settings and update the detector.</summary>
        void ChangeRules(IReadOnlyList<LearnRule> add, IReadOnlyList<LearnRule> remove);
        /// <summary>Ask the current model; user(budget) builds the request; done(answer, error) on the main thread.</summary>
        void AskModel(string system, Func<int, string> user, Action<string?, string?> done);
        /// <summary>The current model's title and whether it is a network one.</summary>
        (string Title, bool Network) LearnModel { get; }
    }

    private const string ClassName = "KeyboardSwitcherLearn";
    private const int ID_ENABLE = 400, ID_COUNT = 401, ID_LIST = 402, ID_FIND = 403, ID_ASK = 404, ID_APPLY = 405, ID_MINE = 406,
        ID_OPEN = 407, ID_CLEAR = 408, ID_STATUS = 409, ID_ALL = 410, ID_LOG_SW = 411, ID_CLOSE = 2;
    private const uint LBS_EXTENDEDSEL = 0x800, LB_GETSELCOUNT = 0x0190, LB_GETSELITEMS = 0x0191, LB_SETSEL = 0x0185,
        BS_AUTOCHECKBOX = 0x3, BM_GETCHECK = 0xF0, BM_SETCHECK = 0xF1;
    private static WndProc? _classProc;

    public static LearnWindow? Current { get; private set; }

    private readonly IHost _host;
    private IntPtr _hwnd, _font;
    private readonly Dictionary<int, IntPtr> _ctl = new();
    private double _scale = 1;
    private List<LearnRule> _rules = new();
    private bool _mine;          // the list shows the learned rules (the Apply button removes them)
    private bool _busy;

    public IntPtr Hwnd => _hwnd;
    private LearnWindow(IHost host) => _host = host;
    private int S(int v) => (int)Math.Round(v * _scale);

    public static void Open(IHost host, IntPtr icon)
    {
        if (Current is { } c && c._hwnd != IntPtr.Zero) { ShowWindow(c._hwnd, SW_RESTORE); SetForegroundWindow(c._hwnd); return; }
        var w = new LearnWindow(host);
        Current = w;
        w.Create(icon);
        if (w._hwnd == IntPtr.Zero) Current = null;
    }

    private void Create(IntPtr icon)
    {
        var hInst = GetModuleHandle(null);
        if (_classProc == null)
        {
            _classProc = StaticProc;
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_classProc),
                hInstance = hInst, hIcon = icon, hIconSm = icon,
                hbrBackground = GetSysColorBrush(COLOR_BTNFACE),
                lpszClassName = ClassName,
            };
            RegisterClassEx(ref wc);
        }
        _scale = GetDpiForSystem() / 96.0;
        _font = CreateFont(-(int)Math.Round(9 * GetDpiForSystem() / 72.0), 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
        const uint style = WS_OVERLAPPED | WS_CAPTION | WS_SYSMENU;
        const uint exStyle = WS_EX_CONTROLPARENT;
        var rc = new RECT { Right = S(700), Bottom = S(500) };
        AdjustWindowRectEx(ref rc, style, false, exStyle);
        int w = rc.Right - rc.Left, h = rc.Bottom - rc.Top;
        int x = (GetSystemMetrics(0) - w) / 2, y = (GetSystemMetrics(1) - h) / 2;

        var oldCtx = SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_SYSTEM_AWARE);
        try
        {
            _hwnd = CreateWindowEx(exStyle, ClassName, L.T("lw.title"), style, x, y, w, h, IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero) { Log.Write("Learning window was not created: " + Marshal.GetLastWin32Error()); return; }

            Ctl(ID_ENABLE, "BUTTON", L.T("lw.enable"), BS_AUTOCHECKBOX | WS_TABSTOP, 10, 10, 680, 22);
            Ctl(ID_LOG_SW, "BUTTON", L.T("lw.log_switches"), BS_AUTOCHECKBOX | WS_TABSTOP, 28, 34, 662, 22);
            Ctl(ID_COUNT, "STATIC", "", SS_NOPREFIX, 28, 58, 662, 20);
            Ctl(0, "STATIC", L.T("lw.help"), SS_NOPREFIX, 10, 82, 680, 52);
            Ctl(ID_LIST, "LISTBOX", "", LBS_NOTIFY | LBS_EXTENDEDSEL | LBS_NOINTEGRALHEIGHT | WS_VSCROLL | WS_HSCROLL | WS_TABSTOP | WS_BORDER, 10, 138, 680, 216);
            Ctl(ID_FIND, "BUTTON", L.T("lw.find"), BS_PUSHBUTTON | WS_TABSTOP, 10, 362, 160, 28);
            Ctl(ID_ASK, "BUTTON", L.T("lw.ask"), BS_PUSHBUTTON | WS_TABSTOP, 176, 362, 160, 28);
            Ctl(ID_ALL, "BUTTON", L.T("lw.select_all"), BS_PUSHBUTTON | WS_TABSTOP, 342, 362, 110, 28);
            Ctl(ID_APPLY, "BUTTON", L.T("lw.apply"), BS_DEFPUSHBUTTON | WS_TABSTOP, 458, 362, 232, 28);
            Ctl(ID_STATUS, "STATIC", "", SS_NOPREFIX, 10, 396, 680, 62);
            Ctl(ID_MINE, "BUTTON", L.T("lw.mine"), BS_PUSHBUTTON | WS_TABSTOP, 10, 462, 160, 28);
            Ctl(ID_OPEN, "BUTTON", L.T("lw.open"), BS_PUSHBUTTON | WS_TABSTOP, 176, 462, 130, 28);
            Ctl(ID_CLEAR, "BUTTON", L.T("lw.clear"), BS_PUSHBUTTON | WS_TABSTOP, 312, 462, 130, 28);
            Ctl(ID_CLOSE, "BUTTON", L.T("aw.close"), BS_PUSHBUTTON | WS_TABSTOP, 600, 462, 90, 28);
        }
        finally { if (oldCtx != IntPtr.Zero) SetThreadDpiAwarenessContext(oldCtx); }

        SendMessage(_ctl[ID_ENABLE], BM_SETCHECK, (IntPtr)(_host.Settings.LearnFromCorrections ? 1 : 0), IntPtr.Zero);
        SendMessage(_ctl[ID_LOG_SW], BM_SETCHECK, (IntPtr)(_host.Settings.LearnLogSwitches ? 1 : 0), IntPtr.Zero);
        EnableWindow(_ctl[ID_LOG_SW], _host.Settings.LearnFromCorrections);
        SendMessage(_ctl[ID_LIST], LB_SETHORIZONTALEXTENT, (IntPtr)S(1400), IntPtr.Zero);
        Refresh();
        Find();
        ShowWindow(_hwnd, SW_SHOW);
        SetForegroundWindow(_hwnd);
    }

    private const uint LB_SETHORIZONTALEXTENT = 0x0194, WS_HSCROLL = 0x00100000;

    private IntPtr Ctl(int id, string cls, string text, uint style, int x, int y, int w, int h, uint ex = 0)
    {
        var c = CreateWindowEx(ex, cls, text, WS_CHILD | WS_VISIBLE | style, S(x), S(y), S(w), S(h), _hwnd, (IntPtr)id, GetModuleHandle(null), IntPtr.Zero);
        SendMessage(c, WM_SETFONT, _font, (IntPtr)1);
        if (id != 0) _ctl[id] = c;
        return c;
    }

    /// <summary>Journal size and the rule counts.</summary>
    public void Refresh()
    {
        if (_hwnd == IntPtr.Zero) return;
        var s = _host.Settings;
        int auto = LearnLog.CountAuto();
        SetWindowText(_ctl[ID_COUNT], L.T("lw.count", LearnLog.Count(), s.UserWords.Count, s.NeverSwitch.Count)
            + (auto > 0 ? " " + L.T("lw.count_auto", auto) : ""));
    }

    private static string Describe(LearnRule r) =>
        L.T("lw.rule_" + r.Type, r.Word, r.Lang.ToUpperInvariant()) + (r.Count > 1 ? $"  ×{r.Count}" : "") + (r.Why.Length > 0 ? "    (" + r.Why + ")" : "");

    private void Show(List<LearnRule> rules, bool mine, string status)
    {
        _rules = rules;
        _mine = mine;
        var lb = _ctl[ID_LIST];
        SendMessage(lb, LB_RESETCONTENT, IntPtr.Zero, IntPtr.Zero);
        foreach (var r in rules) SendMessage(lb, LB_ADDSTRING, IntPtr.Zero, Describe(r));
        SetWindowText(_ctl[ID_APPLY], L.T(mine ? "lw.remove" : "lw.apply"));
        SetStatus(status);
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        int sel = (int)SendMessage(_ctl[ID_LIST], LB_GETSELCOUNT, IntPtr.Zero, IntPtr.Zero);
        EnableWindow(_ctl[ID_APPLY], sel > 0 && !_busy);
        EnableWindow(_ctl[ID_ASK], !_busy);
        EnableWindow(_ctl[ID_FIND], !_busy);
        EnableWindow(_ctl[ID_ALL], _rules.Count > 0);
    }

    private void Find()
    {
        var s = _host.Settings;
        var events = LearnLog.Read();
        var rules = LearnAnalysis.Propose(events, s.NeverSwitch, s.UserWords);
        int fixes = events.Count(e => e.Kind != "auto");
        // The same text after every press would look like nothing happened: say what was checked and when
        string status = rules.Count > 0 ? L.T("lw.found", rules.Count)
            : events.Count == 0 ? L.T("lw.empty")
            : L.T("lw.nothing_counts", fixes, events.Count - fixes);
        Show(rules, false, status + "\n" + L.T("lw.checked", DateTime.Now.ToString("HH:mm:ss")));
    }

    private void Ask()
    {
        var events = LearnLog.Read();
        if (events.Count == 0) { SetStatus(L.T("lw.empty")); return; }
        var (title, network) = _host.LearnModel;
        // The journal holds what was typed: confirm before it leaves the computer
        if (network && MessageBox(_hwnd, L.T("lw.net_confirm", title), L.T("lw.title"), 0x24) != 6) return;
        var s = _host.Settings;
        var never = s.NeverSwitch.ToList();
        var user = s.UserWords.ToList();
        _busy = true;
        UpdateButtons();
        SetStatus(L.T("lw.asking", title));
        var started = DateTime.Now;
        _host.AskModel(LearnAnalysis.SystemPrompt, budget => LearnAnalysis.Prompt(events, never, user, budget), (answer, error) =>
        {
            _busy = false;
            if (_hwnd == IntPtr.Zero) return;
            if (error != null) { SetStatus(L.T("note.failed", error)); UpdateButtons(); return; }
            var fromModel = LearnAnalysis.ParseModelAnswer(answer ?? "")
                .Where(r => r.Type == "never" ? !never.Contains(r.Word, StringComparer.OrdinalIgnoreCase)
                                              : !user.Contains($"{r.Lang}:{r.Word}", StringComparer.OrdinalIgnoreCase))
                .ToList();
            Log.Write($"Learning: the model proposed {fromModel.Count} rules in {(DateTime.Now - started).TotalSeconds:F1} s");
            // The counted rules first, then the model's new ones
            var counted = LearnAnalysis.Propose(events, never, user);
            var merged = counted.Concat(fromModel.Where(m => counted.All(c => c.Key != m.Key))).ToList();
            Show(merged, false, fromModel.Count > 0 ? L.T("lw.model_found", fromModel.Count) : L.T("lw.model_nothing"));
        });
    }

    private List<LearnRule> Selected()
    {
        var lb = _ctl[ID_LIST];
        int n = (int)SendMessage(lb, LB_GETSELCOUNT, IntPtr.Zero, IntPtr.Zero);
        if (n <= 0) return new();
        var idx = new int[n];
        var h = GCHandle.Alloc(idx, GCHandleType.Pinned);
        try { n = (int)SendMessage(lb, LB_GETSELITEMS, (IntPtr)n, h.AddrOfPinnedObject()); }
        finally { h.Free(); }
        return idx.Take(Math.Max(0, n)).Where(i => i >= 0 && i < _rules.Count).Select(i => _rules[i]).ToList();
    }

    private void Apply()
    {
        var sel = Selected();
        if (sel.Count == 0) return;
        if (_mine)
        {
            _host.ChangeRules(Array.Empty<LearnRule>(), sel);
            ShowMine(L.T("lw.removed", sel.Count));
        }
        else
        {
            _host.ChangeRules(sel, Array.Empty<LearnRule>());
            var left = _rules.Where(r => !sel.Contains(r)).ToList();
            Show(left, false, L.T("lw.applied", sel.Count));
        }
        Refresh();
    }

    /// <summary>The learned rules: the user's words and the never-switch list.</summary>
    private void ShowMine(string? status = null)
    {
        var s = _host.Settings;
        var list = new List<LearnRule>();
        foreach (var e in s.UserWords)
            if (UserWord.TryParse(e, out var lang, out var w)) list.Add(new LearnRule("always", UserWord.Code(lang), w, ""));
        foreach (var w in s.NeverSwitch) list.Add(new LearnRule("never", "", w, ""));
        Show(list, true, status ?? L.T("lw.mine_hint"));
    }

    private void SetStatus(string text)
    {
        if (_hwnd != IntPtr.Zero && _ctl.TryGetValue(ID_STATUS, out var h)) SetWindowText(h, text);
    }

    // ------------------------------------------------------------------ messages

    public bool PreTranslate(ref MSG msg)
    {
        if (msg.message != WM_KEYDOWN || _hwnd == IntPtr.Zero) return false;
        if ((int)msg.wParam == VK_ESCAPE) { Close(); return true; }
        return false;
    }

    private void OnCommand(int id, int code)
    {
        switch (id)
        {
            case ID_ENABLE when code == BN_CLICKED:
                {
                    bool on = SendMessage(_ctl[ID_ENABLE], BM_GETCHECK, IntPtr.Zero, IntPtr.Zero) == (IntPtr)1;
                    _host.SetLearning(on);
                    EnableWindow(_ctl[ID_LOG_SW], on);
                    break;
                }
            case ID_LOG_SW when code == BN_CLICKED:
                _host.SetLogSwitches(SendMessage(_ctl[ID_LOG_SW], BM_GETCHECK, IntPtr.Zero, IntPtr.Zero) == (IntPtr)1);
                break;
            case ID_LIST when code == 1 /* LBN_SELCHANGE */: UpdateButtons(); break;
            case ID_FIND when code == BN_CLICKED: Find(); break;
            case ID_ASK when code == BN_CLICKED: Ask(); break;
            case ID_ALL when code == BN_CLICKED:
                SendMessage(_ctl[ID_LIST], LB_SETSEL, (IntPtr)1, (IntPtr)(-1));
                UpdateButtons();
                break;
            case ID_APPLY when code == BN_CLICKED: Apply(); break;
            case ID_MINE when code == BN_CLICKED: if (_mine) Find(); else ShowMine(); break;
            case ID_OPEN when code == BN_CLICKED:
                if (File.Exists(LearnLog.FilePath))
                    try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("notepad.exe", $"\"{LearnLog.FilePath}\"") { UseShellExecute = true }); }
                    catch (Exception ex) { Log.Write("Failed to open: " + ex.Message); }
                else SetStatus(L.T("lw.empty"));
                break;
            case ID_CLEAR when code == BN_CLICKED:
                if (MessageBox(_hwnd, L.T("lw.clear_confirm"), L.T("lw.title"), 0x24) != 6) break;
                LearnLog.Clear();
                Refresh();
                if (!_mine) Show(new(), false, L.T("lw.cleared"));
                break;
            case ID_CLOSE when code == BN_CLICKED: Close(); break;
        }
        if (id == ID_MINE && code == BN_CLICKED) SetWindowText(_ctl[ID_MINE], L.T(_mine ? "lw.proposals" : "lw.mine"));
    }

    [DllImport("gdi32.dll")] private static extern int SetBkMode(IntPtr hdc, int mode);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int MessageBox(IntPtr hWnd, string text, string caption, uint type);

    private static IntPtr StaticProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        var self = Current;
        if (self != null && (self._hwnd == hWnd || self._hwnd == IntPtr.Zero))
        {
            try
            {
                switch (msg)
                {
                    case WM_CTLCOLORSTATIC:
                        SetBkMode(wParam, 1);
                        return GetSysColorBrush(COLOR_BTNFACE);
                    case WM_COMMAND:
                        self.OnCommand((int)wParam & 0xFFFF, ((int)wParam >> 16) & 0xFFFF);
                        return IntPtr.Zero;
                    case WM_CLOSE:
                        self.Close();
                        return IntPtr.Zero;
                    case WM_DESTROY:
                        self._hwnd = IntPtr.Zero;
                        self._ctl.Clear();
                        if (Current == self) Current = null;
                        return IntPtr.Zero;
                    case WM_NCDESTROY:
                        if (self._font != IntPtr.Zero) { DeleteObject(self._font); self._font = IntPtr.Zero; }
                        break;
                }
            }
            catch (Exception ex) { Log.Write("Error in the learning window: " + ex); }
        }
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    public void Close()
    {
        if (_hwnd != IntPtr.Zero) DestroyWindow(_hwnd);
    }
}
