using System.Runtime.InteropServices;
using static KeyboardSwitcher.Native;

namespace KeyboardSwitcher;

/// <summary>
/// Watches the keyboard on a separate thread and fixes words typed in the wrong layout.
/// Typed text is never stored or sent anywhere: only the current word is kept in memory.
/// </summary>
internal sealed class KeyboardMonitor : IDisposable
{
    private sealed record LastWord(List<KeyStroke> Keys, Lang TypedIn, Lang Shown, int SeparatorVk, bool Auto);

    /// <summary>
    /// A word erased with Backspace. If the same keys are typed again in another layout, the user corrected the layout
    /// by hand: an automatic switch is then undone for good (as with Ctrl+Alt+Z), and the correction goes to the
    /// learning journal. Whole - the finished word was erased; otherwise the word was erased while being typed (Keys is
    /// then the beginning of the retyped word).
    /// </summary>
    /// EraseLang - the layout when the erasing ended (null - unknown: selected with the mouse).
    private sealed record Retype(List<KeyStroke> Keys, Lang Shown, Lang TypedIn, bool Auto, bool Whole, DateTime Time, Lang? EraseLang = null);

    /// <summary>Words whose automatic switch was undone by retyping (in this session): the second time - for good.</summary>
    private readonly Dictionary<string, int> _undone = new(StringComparer.OrdinalIgnoreCase);

    private Retype? _retype;
    private LastWord? _erasing;      // a finished word being erased with Backspace
    private int _eraseLeft;          // how many more Backspaces erase it completely
    private List<KeyStroke>? _partial;   // the word being typed when Backspace was pressed (until it is fully erased)
    private Lang _partialLang;

    /// <summary>
    /// The last finished words in this window, kept through mouse clicks and arrows: a word selected with the mouse or
    /// Shift+arrows and erased (or typed over) is found here when the same keys are typed again in another layout.
    /// </summary>
    private sealed record Typed(List<KeyStroke> Keys, Lang TypedIn, Lang Shown, bool Auto, DateTime Time);
    private readonly List<Typed> _history = new();
    private DateTime _editTime;      // the last click, arrow, Delete... (the text could be selected and erased)
    private const int HistorySize = 20;

    /// <summary>Retyping must follow the erasing within this time.</summary>
    internal static readonly TimeSpan RetypeWindow = TimeSpan.FromSeconds(60);

    private readonly LayoutDetector _detector;
    private readonly object _sync = new();
    private readonly List<KeyStroke> _word = new();
    private IntPtr _wordHwnd;
    private LastWord? _last;
    private LastWord? _prev;         // the word before the current one (if separated by a single space) - for single-letter words
    private Lang? _prevLang;         // the language of the last word in this window
    private Lang? _lastCyrillic;     // which Cyrillic layout was used last (Russian/Ukrainian)
    private int _sinceCyrillic = 99; // words since the last Russian/Ukrainian word
    private readonly List<string> _recent = new();   // the last few words as shown (context for the learning journal)

    /// <summary>Record corrections for learning (the Corrected event is raised only when this is on).</summary>
    public bool Learning { get; set; }

    /// <summary>With Learning: also report every automatic switch (kind "auto").</summary>
    public bool LogSwitches { get; set; }

    private void ReportAuto(List<KeyStroke> keys, Lang from, Lang to, string result, string reason, IntPtr fg)
    {
        if (!Learning || !LogSwitches) return;
        var e = new LearnEvent(DateTime.Now, "auto", Layouts.TextFor(keys, from), result, UserWord.Code(from), UserWord.Code(to),
            string.Join(" ", _recent), AppOf(fg), reason);
        ThreadPool.QueueUserWorkItem(_ => Corrected?.Invoke(e));
    }

    /// <summary>The user corrected a word (only while Learning is on). Raised outside the hook.</summary>
    public event Action<LearnEvent>? Corrected;

    private Thread? _thread;
    private uint _threadId;
    private IntPtr _kbHook, _mouseHook;
    private HookProc? _kbProc, _mouseProc;   // keep references so the garbage collector doesn't collect the delegates

    private bool _overflow;          // word longer than 64 keys - leave it alone until the next separator
    private bool _caps;              // Caps Lock state (tracked ourselves)
    private IntPtr _exclHwnd;        // cache: window and whether it is excluded
    private bool _exclValue;
    private HashSet<string> _excluded = new(StringComparer.OrdinalIgnoreCase);

    public volatile bool AutoSwitch = true;

    /// <summary>Our hotkeys (MOD_* modifiers, key): pressing them doesn't reset the word.</summary>
    public volatile HashSet<(uint mods, int vk)> Hotkeys = new();

    /// <summary>Raised when the user undoes an auto-correction of a word (to remember it).</summary>
    public event Action<string>? WordRejected;

    /// <summary>Is the focus in a code editor (no auto-correction there).</summary>
    public readonly CodeEditorProbe Editors = new();

    public KeyboardMonitor(LayoutDetector detector) => _detector = detector;

    public void SetExcludedApps(IEnumerable<string> apps)
    {
        lock (_sync) { _excluded = new HashSet<string>(apps, StringComparer.OrdinalIgnoreCase); _exclHwnd = IntPtr.Zero; }
    }

    public void Start()
    {
        // Warm-up (JIT and dictionaries) so that the first word in the hook is processed quickly
        _detector.ShouldSwitch(Layouts.KeysFor("ghbdtn", Lang.En)!, Lang.En, Layouts.AllLangs, out _, out _, out _);
        Input.InstalledLangs();
        _caps = (GetKeyState(VK_CAPITAL) & 1) != 0;

        var ready = new ManualResetEventSlim();
        Exception? error = null;
        _thread = new Thread(() =>
        {
            try
            {
                _threadId = GetCurrentThreadId();
                _kbProc = KeyboardProc;
                _mouseProc = MouseProc;
                var hMod = GetModuleHandle(null);
                _kbHook = SetWindowsHookEx(WH_KEYBOARD_LL, _kbProc, hMod, 0);
                if (_kbHook == IntPtr.Zero) throw new InvalidOperationException("SetWindowsHookEx: error " + Marshal.GetLastWin32Error());
                _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, hMod, 0);
            }
            catch (Exception ex) { error = ex; }
            ready.Set();
            if (error != null) return;
            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0) { TranslateMessage(ref msg); DispatchMessage(ref msg); }
            UnhookWindowsHookEx(_kbHook);
            if (_mouseHook != IntPtr.Zero) UnhookWindowsHookEx(_mouseHook);
        })
        { IsBackground = true, Name = "KeyboardHook", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
        ready.Wait();
        if (error != null) throw error;
    }

    public void Dispose()
    {
        if (_threadId != 0) PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        _thread?.Join(1000);
        Editors.Dispose();
    }

    // ------------------------------------------------------------------ hook

    private IntPtr MouseProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int m = (int)wParam;
            if (m is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN)
                lock (_sync) { ResetAll(); _editTime = DateTime.Now; }
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private IntPtr KeyboardProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = (int)wParam;
            if (msg is WM_KEYDOWN or WM_SYSKEYDOWN)
            {
                var data = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                // Leave injected keystrokes (ours and others') alone
                if ((data.flags & LLKHF_INJECTED) == 0)
                {
                    try
                    {
                        if (OnKeyDown((int)data.vkCode)) return (IntPtr)1; // the key was "swallowed"
                    }
                    catch (Exception ex) { Log.Write("Error in the keyboard handler: " + ex.Message); }
                }
            }
        }
        return CallNextHookEx(_kbHook, nCode, wParam, lParam);
    }

    private static bool IsModifier(int vk) => vk is VK_SHIFT or VK_CONTROL or VK_MENU or VK_LSHIFT or VK_RSHIFT
        or VK_LCONTROL or VK_RCONTROL or VK_LMENU or VK_RMENU or VK_LWIN or VK_RWIN or VK_CAPITAL;

    /// <returns>true - the key must be swallowed (we send it ourselves after the correction).</returns>
    private bool OnKeyDown(int vk)
    {
        if (vk == VK_CAPITAL) { _caps = !_caps; return false; }
        if (IsModifier(vk)) return false;

        var fg = GetForegroundWindow();
        lock (_sync)
        {
            if (fg != _wordHwnd) { ResetAll(); _history.Clear(); _wordHwnd = fg; }

            // Ctrl/Alt/Win combinations are commands, not text
            uint mods = (IsDown(VK_CONTROL) ? MOD_CONTROL : 0) | (IsDown(VK_MENU) ? MOD_ALT : 0)
                      | (IsDown(VK_LWIN) || IsDown(VK_RWIN) ? MOD_WIN : 0);
            if (mods != 0 || Hotkeys.Contains((0, vk)))
            {
                if (mods != 0) mods |= IsDown(VK_SHIFT) ? MOD_SHIFT : 0;
                if (vk == VK_BACK && mods == MOD_CONTROL && !_overflow) { CtrlBackspace(); return false; }
                if (!Hotkeys.Contains((mods, vk)) && !Hotkeys.Contains((0, vk)))
                {
                    // Win+Space etc. switch the layout between erasing and retyping
                    var r = _retype;
                    ResetAll();
                    _retype = r;
                    _editTime = DateTime.Now;   // Ctrl+A, Ctrl+Shift+Left...
                }
                return false;
            }

            if (Layouts.IsWordKey(vk, Input.InstalledLangs().Contains(Lang.Hi)))
            {
                if (_word.Count > 0) _partial = null;   // the word was only edited, not erased
                _erasing = null;                         // the previous word was erased only partly
                if (_word.Count == 0)
                {
                    Editors.Check(fg);   // the answer comes from a background thread before the word ends
                    _prev = _last?.SeparatorVk == VK_SPACE ? _last : null;
                    _last = null;
                }
                if (_overflow) return false;
                if (_word.Count >= 64) { _word.Clear(); _overflow = true; return false; }
                _word.Add(new KeyStroke(vk, IsDown(VK_SHIFT), _caps));
                return false;
            }

            if (vk == VK_BACK)
            {
                if (_overflow) return false;
                Backspace();
                return false;
            }

            if (vk is VK_SPACE or VK_RETURN or VK_TAB)
            {
                if (_overflow || _word.Count == 0) { _overflow = false; _word.Clear(); _last = null; _prev = null; return false; }
                var keys = new List<KeyStroke>(_word);
                _word.Clear();
                var prev = _prev;
                _prev = null;

                var lang = Input.CurrentLang();
                if (lang == null) { _last = null; _prevLang = null; return false; }
                var cands = Input.InstalledLangs();
                bool allowed = AutoSwitch && !IsExcluded(fg) && !Editors.InCodeEditor && cands.Contains(lang.Value);

                // The same keys typed again after erasing, in another layout: a correction by hand
                if (CheckRetype(keys, lang.Value, cands, fg)) allowed = false;

                // Single letter ("z" -> "я"): only if the previous word was in another language
                if (keys.Count == 1)
                {
                    // "у меня AMD b Intel": a Cyrillic sentence a moment ago, and the English word before is a real word
                    // (not "a b c")
                    Lang? context = _sinceCyrillic <= 3 && prev != null && prev.Keys.Count >= 2 ? _detector.Priority is Lang.Ru or Lang.Uk ? _detector.Priority : _lastCyrillic : null;
                    if (allowed && _detector.ShouldSwitchSingle(keys[0], lang.Value, _prevLang, cands, out var singleLang, out var single, context))
                    {
                        // Switch the layout and type the same keys again (inserting Unicode characters in Notepad
                        // with a Cyrillic layout produced "аааа" instead of "мама")
                        Input.SwitchAndRetype(singleLang, 1, keys, single, vk);
                        ReportAuto(keys, lang.Value, singleLang, single, context != null && _prevLang == lang.Value ? "single-context" : "single", fg);
                        _last = vk == VK_SPACE ? new LastWord(keys, lang.Value, singleLang, vk, Auto: true) : null;
                        _prevLang = singleLang;
                        WordDone(keys, lang.Value, singleLang, true);
                        return true;
                    }
                    _last = vk == VK_SPACE ? new LastWord(keys, lang.Value, lang.Value, vk, Auto: false) : null;
                    _prevLang = lang.Value;
                    WordDone(keys, lang.Value, lang.Value, false);
                    return false;
                }

                // "документыю": the English period key in the Russian layout - "документы."
                if (allowed && _detector.FixTrailingPunctuation(keys, lang.Value, out var punct)
                    && Layouts.KeysFor(punct, lang.Value) is { } punctKeys)
                {
                    Input.SwitchAndRetype(lang.Value, keys.Count, punctKeys, punct, vk);
                    ReportAuto(keys, lang.Value, lang.Value, punct, "trailing-punct", fg);
                    _last = null;   // nothing to undo with Ctrl+Alt+Z
                    _prevLang = lang.Value;
                    if (lang.Value is Lang.Ru or Lang.Uk) _lastCyrillic = lang.Value;
                    WordDone(keys, lang.Value, lang.Value, false);
                    return true;
                }

                if (allowed && _detector.ShouldSwitch(keys, lang.Value, cands, out var other, out var converted, out var why,
                        preferred: _prevLang != null && _prevLang != lang.Value ? _prevLang : _detector.Priority ?? _lastCyrillic, run: RunLang()))
                {
                    if (other != Lang.En) _lastCyrillic = other;
                    int backspaces = keys.Count;
                    string text = converted;
                    var retype = keys;
                    // "z ghbdtn" -> "я привет": fix the single-letter word before it as well
                    if (prev != null && prev.Keys.Count == 1 && prev.Shown == lang.Value && !prev.Auto
                        && LayoutDetector.IsSingleLetterWord(prev.Keys[0], other) && !LayoutDetector.IsSingleLetterWord(prev.Keys[0], lang.Value)
                        && !_detector.IsNeverSwitch(Layouts.TextFor(prev.Keys, lang.Value)))
                    {
                        backspaces += 2;
                        text = Layouts.CharFor(prev.Keys[0], other) + " " + converted;
                        retype = new List<KeyStroke> { prev.Keys[0], new KeyStroke(VK_SPACE, false, false) };
                        retype.AddRange(keys);
                    }
                    // The separator (Space/Enter) is swallowed and re-sent after the corrected word
                    // Switch the layout and type the same keys again (inserting Unicode characters in Notepad
                    // with a Cyrillic layout produced "аааа" instead of "мама")
                    Input.SwitchAndRetype(other, backspaces, retype, text, vk);
                    ReportAuto(keys, lang.Value, other, converted, why, fg);
                    // Undo is possible only after Space: after Enter/Tab the message is already sent or focus has moved
                    _last = vk == VK_SPACE ? new LastWord(keys, lang.Value, other, vk, Auto: true) : null;
                    _prevLang = other;
                    WordDone(keys, lang.Value, other, true);
                    return true;
                }
                _last = vk == VK_SPACE ? new LastWord(keys, lang.Value, lang.Value, vk, Auto: false) : null;
                _prevLang = lang.Value;
                if (lang.Value is Lang.Ru or Lang.Uk) _lastCyrillic = lang.Value;
                WordDone(keys, lang.Value, lang.Value, false);
                return false;
            }

            // Arrows, Home, Delete etc. - the word has ended
            ResetAll();
            if (vk is >= 0x21 and <= 0x28 or 0x2E) _editTime = DateTime.Now;   // PageUp..Down arrows, Delete
            return false;
        }
    }

    private void Backspace()
    {
        if (_word.Count > 0)
        {
            if (_partial == null) { _partial = new List<KeyStroke>(_word); _partialLang = Input.CurrentLang() ?? Lang.En; }
            _word.RemoveAt(_word.Count - 1);
            if (_word.Count == 0 && _partial.Count >= 2)
                _retype = new Retype(_partial, _partialLang, _partialLang, false, false, DateTime.Now, Input.CurrentLang());
            if (_word.Count == 0) _partial = null;
            return;
        }
        if (_erasing == null && _last != null)
        {
            // The first Backspace after "word " removes the space, then the letters
            _erasing = _last;
            _eraseLeft = _last.Keys.Count + (_last.SeparatorVk != 0 ? 1 : 0);
            _retype = null;
        }
        _last = null;
        _prev = null;
        if (_erasing == null) { _retype = null; _editTime = DateTime.Now; return; }   // a selection or further back
        if (--_eraseLeft > 0) return;
        ErasedWhole(_erasing);
        _erasing = null;
    }

    /// <summary>Ctrl+Backspace erases the word being typed or the previous one at once.</summary>
    private void CtrlBackspace()
    {
        if (_word.Count > 0)
        {
            var now = Input.CurrentLang();
            if (_word.Count >= 2) _retype = new Retype(new List<KeyStroke>(_word), now ?? Lang.En, now ?? Lang.En, false, false, DateTime.Now, now);
            _word.Clear();
            _partial = null;
            return;
        }
        var w = _erasing ?? _last;
        _erasing = null;
        _last = null;
        _prev = null;
        if (w != null) ErasedWhole(w); else _retype = null;
    }

    private void ErasedWhole(LastWord w)
    {
        _retype = new Retype(w.Keys, w.Shown, w.TypedIn, w.Auto, true, DateTime.Now, Input.CurrentLang());
        if (_recent.Count > 0) _recent.RemoveAt(_recent.Count - 1);
    }

    /// <summary>
    /// Was the finished word a retyped erased one (same keys, another layout)? Undoes an automatic switch for good
    /// (returns true - don't switch this word) and records the correction for learning.
    /// </summary>
    private bool CheckRetype(List<KeyStroke> keys, Lang lang, IReadOnlyCollection<Lang> cands, IntPtr fg)
    {
        var r = _retype;
        _retype = null;
        if (r == null || r.Shown == lang || DateTime.Now - r.Time > RetypeWindow || !Matches(r.Keys, keys, r.Whole))
        {
            // Selected with the mouse (or Shift+arrows) and erased or typed over: a word typed before the last edit
            r = null;
            // (single letters only with Backspace: "c" in Russian and English is too common a coincidence)
            if (keys.Count < 2 || DateTime.Now - _editTime > RetypeWindow) return false;
            for (int i = _history.Count - 1; i >= 0; i--)
            {
                var h = _history[i];
                if (h.Time >= _editTime || h.Shown == lang || DateTime.Now - h.Time > TimeSpan.FromMinutes(5) || !Matches(h.Keys, keys, true)) continue;
                r = new Retype(h.Keys, h.Shown, h.TypedIn, h.Auto, true, h.Time);
                _history.RemoveAt(i);
                break;
            }
            if (r == null) return false;
        }
        string wrong = Layouts.TextFor(keys, r.Shown), right = Layouts.TextFor(keys, lang);
        if (wrong == right) return false;

        // Undo: the app switched the word, the user erased it, changed the layout back himself and typed it again.
        // (Retyping in whatever layout happens to be on is not an undo: "Syncfusion" erased and typed again while
        // the layout was Russian.) The first time only this word is left alone; the second time - for good.
        bool undo = r.Auto && lang == r.TypedIn && r.EraseLang == r.Shown;
        bool forGood = false;
        if (undo)
        {
            _undone[right] = _undone.TryGetValue(right, out int n) ? n + 1 : 1;
            forGood = _undone[right] >= 2;
            if (forGood) _detector.AddNeverSwitch(right);
        }
        // The retyped word will be switched by the app itself: typed in the wrong layout again, not a correction
        bool switchesNow = !undo && _detector.ShouldSwitch(keys, lang, cands, out _, out _, out _);
        // The app would have produced this very text from the erased word: it was not the app's mistake (the user was
        // faster, or the auto-correction was off there - code editor, Visual Studio starting)
        bool wouldHave = !r.Auto && _detector.ShouldSwitch(keys, r.Shown, cands, out _, out var conv, out _) && conv == right;
        string kind = undo ? "undo" : wouldHave ? "missed" : "manual";
        var learn = Learning && !switchesNow ? new LearnEvent(DateTime.Now, kind, wrong, right, UserWord.Code(r.Shown), UserWord.Code(lang),
            string.Join(" ", _recent), AppOf(fg)) : null;
        if (!switchesNow)
            Log.Write(undo ? $"Automatic switch undone by retyping the word{(forGood ? " (the second time: never switched again)" : "")}"
                           : "Layout corrected by retyping a word");
        if (forGood || learn != null)
            ThreadPool.QueueUserWorkItem(_ =>
            {
                if (forGood) WordRejected?.Invoke(right);
                if (learn != null) Corrected?.Invoke(learn);
            });
        return undo;
    }

    /// <summary>The language of the last two words, if both were real words (2+ letters) of one language, typed just now.</summary>
    private Lang? RunLang()
    {
        if (_history.Count < 2) return null;
        var a = _history[^1];
        var b = _history[^2];
        return a.Shown == b.Shown && a.Keys.Count >= 2 && b.Keys.Count >= 2 && DateTime.Now - b.Time < TimeSpan.FromSeconds(30) ? a.Shown : null;
    }

    /// <summary>The same keys (the layout doesn't matter); not whole - erased keys are the beginning of the new word.</summary>
    private static bool Matches(List<KeyStroke> erased, List<KeyStroke> keys, bool whole)
    {
        if (whole ? erased.Count != keys.Count : erased.Count > keys.Count) return false;
        for (int i = 0; i < erased.Count; i++) if (erased[i].Vk != keys[i].Vk) return false;
        return true;
    }

    /// <summary>A word was finished (as shown on the screen).</summary>
    private void WordDone(List<KeyStroke> keys, Lang typedIn, Lang lang, bool auto)
    {
        _sinceCyrillic = lang is Lang.Ru or Lang.Uk ? 0 : Math.Min(_sinceCyrillic + 1, 99);
        if (keys.Count <= 64)
        {
            _history.Add(new Typed(keys, typedIn, lang, auto, DateTime.Now));
            if (_history.Count > HistorySize) _history.RemoveAt(0);
        }
        if (!Learning) { _recent.Clear(); return; }
        _recent.Add(Layouts.TextFor(keys, lang));
        if (_recent.Count > 4) _recent.RemoveAt(0);
    }

    private void ResetAll()
    {
        _recent.Clear();
        _retype = null;
        _erasing = null;
        _partial = null;
        _word.Clear();
        _last = null;
        _prev = null;
        _prevLang = null;
        _overflow = false;
    }


    private static string AppOf(IntPtr hwnd)
    {
        GetWindowThreadProcessId(hwnd, out uint pid);
        return ProcessFileName(pid);
    }

    public void SetUserWords(IEnumerable<string> words)
    {
        lock (_sync) _detector.SetUserWords(words);
    }

    private bool IsExcluded(IntPtr hwnd)
    {
        if (_excluded.Count == 0) return false;
        if (hwnd == _exclHwnd) return _exclValue;
        GetWindowThreadProcessId(hwnd, out uint pid);
        _exclHwnd = hwnd;
        _exclValue = _excluded.Contains(ProcessFileName(pid));
        return _exclValue;
    }

    // ------------------------------------------------------------------ commands (from the main thread)

    /// <summary>
    /// Convert the current or just typed word to another layout.
    /// If the word was auto-corrected - undo the correction.
    /// </summary>
    /// <returns>false - nothing to convert (then the selected text can be converted).</returns>
    public bool ConvertLastWord()
    {
        IntPtr fg = GetForegroundWindow();
        int backspaces, sep;
        string text;
        List<KeyStroke> keys;
        Lang target;
        string? rejected = null;
        LearnEvent? learn = null;

        lock (_sync)
        {
            if (fg != _wordHwnd) return false;
            if (_word.Count > 0)
            {
                var lang = Input.CurrentLang() ?? Lang.En;
                target = _detector.BestTarget(_word, lang, Input.InstalledLangs());
                backspaces = _word.Count;
                text = Layouts.TextFor(_word, target);
                keys = new List<KeyStroke>(_word);
                sep = 0;
                if (Learning)
                    learn = new LearnEvent(DateTime.Now, "manual", Layouts.TextFor(_word, lang), text, UserWord.Code(lang), UserWord.Code(target),
                        string.Join(" ", _recent), AppOf(fg));
                // the word stays the same set of keys and the layout changes - everything stays consistent
            }
            else if (_last != null)
            {
                // Undo of auto-correction - back to the original layout, otherwise - to the most plausible other one
                target = _last.Auto ? _last.TypedIn : _detector.BestTarget(_last.Keys, _last.Shown, Input.InstalledLangs());
                backspaces = _last.Keys.Count + (_last.SeparatorVk != 0 ? 1 : 0);
                text = Layouts.TextFor(_last.Keys, target);
                keys = new List<KeyStroke>(_last.Keys);
                sep = _last.SeparatorVk;
                if (_last.Auto)
                {
                    rejected = Layouts.TextFor(_last.Keys, _last.TypedIn);
                    _detector.AddNeverSwitch(rejected);
                }
                if (Learning)
                {
                    var before = _recent.Count > 0 ? string.Join(" ", _recent.Take(_recent.Count - 1)) : "";
                    learn = new LearnEvent(DateTime.Now, _last.Auto ? "undo" : "manual", Layouts.TextFor(_last.Keys, _last.Shown), text,
                        UserWord.Code(_last.Shown), UserWord.Code(target), before, AppOf(fg));
                    if (_recent.Count > 0) _recent[^1] = text;
                }
                _last = _last with { Shown = target, Auto = false };
            }
            else return false;
        }

        Input.WaitModifiersReleased();
        // Switch the layout and type the same keys again (inserting Unicode characters in Notepad
        // with a Cyrillic layout produced "аааа" instead of "мама")
        Input.SwitchAndRetype(target, backspaces, keys, text, sep);

        if (rejected != null) WordRejected?.Invoke(rejected);
        if (learn != null) Corrected?.Invoke(learn);
        return true;
    }

    /// <summary>Which layout to convert the selected text to: pick the most plausible one by dictionaries.</summary>
    public Lang BestTextTarget(string text, Lang from)
    {
        var cands = Input.InstalledLangs().Where(l => l != from).ToList();
        if (cands.Count == 0) return from == Lang.En ? Lang.Ru : Lang.En;
        if (cands.Count == 1) return cands[0];
        var best = cands[0];
        double bestScore = double.MinValue;
        lock (_sync)
        {
            foreach (var to in cands)
            {
                double score = 0;
                foreach (var w in Layouts.ConvertText(text, from, to).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                {
                    var core = LayoutDetector.Core(w, to);
                    if (core.Length == 0) continue;
                    int r = _detector.Rank(core, to);
                    score += r > 0 ? 3 : _detector.Score(core, to);
                }
                if (to == _lastCyrillic) score += 0.5;
                if (score > bestScore) { bestScore = score; best = to; }
            }
            // Same result in several layouts - the preferred one
            if (_detector.Priority is Lang p && p != best && cands.Contains(p)
                && Layouts.ConvertText(text, from, p) == Layouts.ConvertText(text, from, best)) best = p;
        }
        return best;
    }

    /// <summary>Preferred layout: "en", "ru", "uk", "hi" or empty.</summary>
    public void SetPriority(string code)
    {
        Lang? l = code switch { "en" => Lang.En, "ru" => Lang.Ru, "uk" => Lang.Uk, "hi" => Lang.Hi, _ => null };
        lock (_sync) _detector.Priority = l;
    }

    public void SetNeverSwitch(IEnumerable<string> words)
    {
        lock (_sync) _detector.SetNeverSwitch(words);
    }

    /// <summary>Fix the layout of individual words in a text (for selected text before the model).</summary>
    public string FixLayoutInText(string text)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        int i = 0;
        while (i < text.Length)
        {
            int j = i;
            while (j < text.Length && !char.IsWhiteSpace(text[j])) j++;
            if (j > i)
            {
                var token = text[i..j];
                var lang = Layouts.GuessLang(token);
                var keys = Layouts.KeysFor(token, lang);
                string? conv = null;
                lock (_sync)
                {
                    if (keys != null && _detector.ShouldSwitch(keys, lang, Layouts.AllLangs, out _, out var c, out _, preferred: _detector.Priority ?? _lastCyrillic)) conv = c;
                }
                sb.Append(conv ?? token);
            }
            while (j < text.Length && char.IsWhiteSpace(text[j])) sb.Append(text[j++]);
            i = j;
        }
        return sb.ToString();
    }

    public void ResetWord()
    {
        lock (_sync) ResetAll();
    }
}
