using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using Type9.Core;
using Type9.Native;

namespace Type9.Input;

/// <param name="Precise">Позиция каретки известна точно (а не «примерно здесь»).</param>
/// <param name="NoField">Фокус точно не в поле ввода (кнопка, список, вкладка) — подсказывать нечего.</param>
/// <param name="Checked">Поле проверено на «пароль»; если нет — запоминать набранное нельзя.</param>
internal readonly record struct CaretInfo(Win32.RECT Rect, bool Precise, bool IsPassword, bool NoField = false, bool Checked = true);

/// <summary>
/// Определяет позицию каретки в чужом окне: системная каретка (GetGUIThreadInfo: Win32, Office, WPF, Firefox) →
/// MSAA OBJID_CARET (Chromium, Electron, Word) → UI Automation (WinUI/XAML, Терминал) → запомненная позиция.
/// Работает в отдельном потоке. Вызовы в чужой процесс могут зависнуть навсегда (RichEdit в WinForms), поэтому
/// за потоком следит таймер: завис — отвечаем запасным вариантом, поток бросаем и заводим новый.
/// </summary>
internal sealed class CaretLocator : IDisposable
{
    /// <summary>Версия запроса «где каретка сейчас» (плашка уже видна).</summary>
    public const int FollowVersion = -3;

    private const int HangMs = 450;            // дольше этого один поиск не ждём
    private const int BlockMs = 60_000;        // столько не трогаем окно, на котором зависли
    private const int MaxAbandoned = 3;        // больше брошенных потоков не заводим: только системная каретка

    private readonly System.Windows.Threading.Dispatcher _ui;
    private readonly AutoResetEvent _signal = new(false);
    private readonly Timer _guard;
    private readonly List<(int Version, Action<int, CaretInfo> Callback)> _pending = [];
    private readonly int _ownPid = Environment.ProcessId;
    private volatile bool _stop;

    /// <summary>Рабочий поток и то, чем он занят сейчас.</summary>
    private sealed class Worker
    {
        public (int Version, Action<int, CaretInfo> Callback)[]? Busy; // под _signal
        public long Since;
        public IntPtr Focus;
        public bool FollowOnly; // только слежение за кареткой: поле уже проверено при наборе
        public string Source = ""; // чем определили — для журнала
        public volatile bool Remote;     // сейчас внутри вызова в чужой процесс
        public volatile bool Abandoned;
    }
    private Worker _worker = null!;
    private int _abandoned;

    private volatile Blocked? _blocked;
    private sealed record Blocked(IntPtr Window, long Until);

    // Если каретку в этот раз определить не удалось, остаёмся у последней известной позиции в том же поле или у места
    // последнего клика. Смена поля обнуляет и то и другое: у всех полей браузера одно окно, HWND их не различает.
    private sealed record Anchor(IntPtr Window, Win32.RECT Rect, long At);
    private volatile Anchor? _lastPrecise;
    private volatile Anchor? _lastClick;

    public CaretLocator(System.Windows.Threading.Dispatcher ui)
    {
        _ui = ui;
        StartWorker();
        _guard = new Timer(_ => Guard(), null, 100, 100);
    }

    private void StartWorker()
    {
        var w = _worker = new Worker();
        var t = new Thread(() => Loop(w)) { IsBackground = true, Name = "Type9.Caret" };
        t.SetApartmentState(ApartmentState.MTA);
        t.Start();
    }

    /// <summary>Клик мыши (из хука): каретка, скорее всего, теперь здесь.</summary>
    public void NoteClick(Win32.POINT pt)
    {
        _lastPrecise = null;
        _lastClick = new Anchor(IntPtr.Zero, new Win32.RECT { Left = pt.X, Top = pt.Y - 9, Right = pt.X + 1, Bottom = pt.Y + 11 }, Environment.TickCount64);
    }

    /// <summary>Фокус перешёл в другое поле или окно: старые позиции больше не годятся (кроме клика, который его и перевёл).</summary>
    public void NoteFocus()
    {
        _lastPrecise = null;
        if (_lastClick is { } c && Environment.TickCount64 - c.At > 700) _lastClick = null;
    }

    /// <summary>
    /// Запрос позиции каретки. Из запросов подсказок (version ≥ 0) нужен только самый свежий, из служебных — по одному
    /// каждого вида; они друг друга не вытесняют. Все ожидающие получат результат одного определения.
    /// </summary>
    public void Request(int version, Action<int, CaretInfo> callback)
    {
        lock (_signal)
        {
            _pending.RemoveAll(p => version >= 0 ? p.Version >= 0 : p.Version == version);
            _pending.Add((version, callback));
        }
        _signal.Set();
    }

    private void Loop(Worker me)
    {
        while (!_stop && !me.Abandoned)
        {
            _signal.WaitOne();
            if (_stop) break;
            lock (_signal)
            {
                // Нас бросили, пока мы ждали: сигнал предназначался новому потоку
                if (me.Abandoned) { _signal.Set(); break; }
                if (_pending.Count == 0) continue;
                me.Busy = [.. _pending];
                me.Since = Environment.TickCount64;
                me.Focus = IntPtr.Zero;
                me.Source = "";
                me.Remote = false;
                me.FollowOnly = _pending.TrueForAll(p => p.Version == FollowVersion);
                _pending.Clear();
            }

            CaretInfo info;
            try { info = Locate(me); }
            catch (Exception ex)
            {
                Log.Error("CaretLocator", ex);
                info = Fallback(Win32.GetForegroundWindow(), IntPtr.Zero, false) with { Checked = false };
            }

            (int Version, Action<int, CaretInfo> Callback)[] reqs;
            lock (_signal)
            {
                if (me.Abandoned) { _abandoned--; return; } // ответ уже отдан без нас
                reqs = me.Busy!;
                me.Busy = null;
            }
            if (Log.Tracing)
                Log.Trace($"каретка v{string.Join(",", reqs.Select(r => r.Version))} {info.Rect.Left},{info.Rect.Top} h{info.Rect.Height} точно={info.Precise} нет_поля={info.NoField} проверено={info.Checked} за {Environment.TickCount64 - me.Since} мс [{me.Source}]");
            Reply(reqs, info);
        }
    }

    private void Reply((int Version, Action<int, CaretInfo> Callback)[] reqs, CaretInfo info) =>
        _ui.BeginInvoke(() => { foreach (var r in reqs) r.Callback(r.Version, info); });

    /// <summary>Поток завис в чужом процессе: отвечаем без него и заводим новый, а это окно минуту не опрашиваем.</summary>
    private void Guard()
    {
        (int Version, Action<int, CaretInfo> Callback)[] reqs;
        IntPtr focus;
        lock (_signal)
        {
            var w = _worker;
            if (_stop || w.Busy is null || !w.Remote || Environment.TickCount64 - w.Since < HangMs) return;
            reqs = w.Busy;
            focus = w.Focus;
            w.Abandoned = true;
            _abandoned++;
            _blocked = new Blocked(focus, Environment.TickCount64 + BlockMs);
            StartWorker();
            if (_pending.Count > 0) _signal.Set();
        }
        Log.Info($"Каретка: окно [{Win32.GetClassName(focus)}] не отвечает, минуту его не опрашиваем");
        Reply(reqs, Fallback(Win32.GetForegroundWindow(), focus, false) with { Checked = false });
    }

    private bool IsBlocked(IntPtr focus) =>
        _abandoned >= MaxAbandoned || Win32.IsHungAppWindow(focus) ||
        (_blocked is { } b && b.Window == focus && Environment.TickCount64 < b.Until);

    private CaretInfo Locate(Worker me)
    {
        var fg = Win32.GetForegroundWindow();
        uint tid = Win32.GetWindowThreadProcessId(fg, out var pid);

        var gti = new Win32.GUITHREADINFO { cbSize = Marshal.SizeOf<Win32.GUITHREADINFO>() };
        bool haveGti = Win32.GetGUIThreadInfo(tid, ref gti);
        var focus = haveGti && gti.hwndFocus != IntPtr.Zero ? gti.hwndFocus : fg;
        me.Focus = focus;

        // Обычное поле Win32: «пароль» виден по стилю, каретка системная. UI Automation тут не нужен, а у RichEdit
        // в WinForms он может зависнуть
        bool win32Edit = Win32.IsEditClass(focus);
        bool remote = pid != _ownPid && !IsBlocked(focus);

        var caret = haveGti && gti.hwndCaret != IntPtr.Zero ? SystemCaret(gti) : null;
        if (win32Edit)
        {
            bool password = Win32.IsPasswordEdit(focus);
            if (caret is { } ec) return Precise(focus, ec, password, true);
            return Fallback(fg, focus, password);
        }

        me.Remote = remote;
        try
        {
            bool qt = IsQt(focus);
            bool system = caret is not null;
            if (caret is null && remote) caret = MsaaCaret(focus, fg);
            // UI Automation включает в Chromium и Electron режим доступности: он тормозит страницы, а VS Code переходит
            // в «Screen Reader Optimized». Редакторы кода не спрашиваем совсем (каретку отдаёт MSAA, но и не учимся там:
            // поле не проверено на «пароль»), остальных — только при наборе, а не при слежении за кареткой
            bool uia = remote && !IsCodeEditor(pid) && (qt || caret is null || !me.FollowOnly);
            var field = uia ? InspectField(noCaret: caret is null) : null;
            if (Log.Tracing) me.Source = $"{Win32.GetClassName(focus)} {(system ? "GTI" : caret is not null ? "MSAA" : "-")} поле={field?.Kind ?? "?"}";
            bool password = field?.IsPassword ?? false;
            bool isChecked = field is not null || pid == _ownPid;

            if (caret is { } c)
            {
                // Qt ставит системную каретку для экранного диктора, но её высота бывает неточной: уточняем по UI Automation
                if (qt && field is not null) c = RefineQt(c, field, fg);
                return Precise(focus, c, password, isChecked);
            }
            if (field is not null)
            {
                if (field.ReadOnly) return new CaretInfo(default, false, password, NoField: true);
                if (UiaCaret(field, fg) is { } u) return Precise(focus, u, password, true);
                if (field.NotEditable) return new CaretInfo(default, false, password, NoField: true);
            }
            return Fallback(fg, focus, password, Approx(field)) with { Checked = isChecked };
        }
        finally { me.Remote = false; }
    }

    // ------------------------------------------------------------------ источники

    private static Win32.RECT? SystemCaret(in Win32.GUITHREADINFO gti)
    {
        if (gti.rcCaret.Height <= 0) return null;
        var r = Win32.ClientToPhysical(gti.hwndCaret, gti.rcCaret);
        // Некоторые программы держат невидимую «служебную» каретку в углу или вне окна — такую не берём
        return (r.Left != 0 || r.Top != 0) && Inside(gti.hwndCaret, r) ? r : null;
    }

    private static readonly Guid IidAccessible = new("618736e0-3c3d-11cf-810c-00aa00389b71");

    /// <summary>Каретка, которую программа рисует сама и сообщает через MSAA (Chromium, Electron, Word). Физические пиксели.</summary>
    private static Win32.RECT? MsaaCaret(IntPtr focus, IntPtr fg)
    {
        object? o = null;
        try
        {
            var iid = IidAccessible;
            if (Win32.AccessibleObjectFromWindow(focus, Win32.OBJID_CARET, ref iid, out o) != 0 || o is not Accessibility.IAccessible acc) return null;
            if (acc.get_accState(0) is int st && (st & 0x8000 /* STATE_SYSTEM_INVISIBLE */) != 0) return null;
            acc.accLocation(out int x, out int y, out int w, out int h, 0);
            if (h <= 3 || (x == 0 && y == 0)) return null;
            var r = new Win32.RECT { Left = x, Top = y, Right = x + Math.Max(1, w), Bottom = y + h };
            return Inside(fg, r) ? r : null;
        }
        catch (Exception) { return null; } // окно закрылось или не поддерживает
        finally { if (o is not null && Marshal.IsComObject(o)) Marshal.ReleaseComObject(o); }
    }

    private sealed record Field(AutomationElement Element, bool IsPassword, bool NotEditable, bool ReadOnly, Win32.RECT? Bounds, string Kind);

    /// <summary>Элемент с фокусом по UI Automation: пароль ли это и поле ли ввода вообще.</summary>
    private static Field? InspectField(bool noCaret)
    {
        try
        {
            var el = AutomationElement.FocusedElement;
            if (el is null) return null;
            var cur = el.Current;
            bool password = cur.IsPassword;
            var type = cur.ControlType;
            bool control = type == ControlType.Button || type == ControlType.ListItem || type == ControlType.List
                || type == ControlType.TabItem || type == ControlType.Tab || type == ControlType.MenuItem || type == ControlType.Menu
                || type == ControlType.MenuBar || type == ControlType.TreeItem || type == ControlType.Tree || type == ControlType.CheckBox
                || type == ControlType.RadioButton || type == ControlType.Hyperlink || type == ControlType.Image || type == ControlType.Slider
                || type == ControlType.SplitButton || type == ControlType.ScrollBar || type == ControlType.ToolBar;
            // Каретки нет, а поле «только для чтения» (или это сама веб-страница без активного поля) — вводить некуда.
            // Выделение в таком поле за каретку не считаем
            bool readOnly = noCaret && (type == ControlType.Edit || type == ControlType.Document)
                && el.TryGetCurrentPattern(ValuePattern.Pattern, out var vp) && vp is ValuePattern { Current.IsReadOnly: true };
            Win32.RECT? bounds = null;
            var b = cur.BoundingRectangle;
            if (!b.IsEmpty && b.Height > 0)
                bounds = new Win32.RECT { Left = (int)b.Left, Top = (int)b.Top, Right = (int)b.Right, Bottom = (int)b.Bottom };
            return new Field(el, password, control, readOnly, bounds, type.ProgrammaticName);
        }
        catch (Exception) { return null; } // элемент исчез, программа не поддерживает
    }

    private static Win32.RECT? UiaCaret(Field field, IntPtr fg)
    {
        try
        {
            if (!field.Element.TryGetCurrentPattern(TextPattern.Pattern, out var obj) || obj is not TextPattern tp) return null;
            var sel = tp.GetSelection();
            if (sel.Length == 0) return null;
            var range = sel[0];

            // Символ слева от каретки надёжнее самой каретки: у пустого диапазона рамки часто нет или она неверна
            var left = range.Clone();
            left.MoveEndpointByRange(TextPatternRangeEndpoint.End, range, TextPatternRangeEndpoint.End);
            left.MoveEndpointByRange(TextPatternRangeEndpoint.Start, range, TextPatternRangeEndpoint.End);
            int moved = left.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, -1);
            string ch = moved != 0 ? left.GetText(2) : "";
            bool lineStart = moved == 0 || ch.Contains('\n') || ch.Contains('\r') || ch.Contains('\v');
            var lr = moved != 0 ? left.GetBoundingRectangles() : [];

            if (!lineStart && lr.Length > 0) return Accept(lr[^1].Right, lr[^1].Top, lr[^1].Height, fg);

            var own = range.GetBoundingRectangles();
            if (own.Length > 0 && own[0].Height > 3) return Accept(own[0].Left, own[0].Top, own[0].Height, fg);

            // Начало строки: левый край символа справа от каретки
            var right = range.Clone();
            if (right.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, 1) != 0
                && right.GetText(2) is var rt && !rt.Contains('\n') && !rt.Contains('\r')
                && right.GetBoundingRectangles() is { Length: > 0 } rr)
                return Accept(rr[0].Left, rr[0].Top, rr[0].Height, fg);

            // Пустая последняя строка: под строкой с переводом строки, у левого края поля
            if (moved != 0 && lr.Length > 0 && field.Bounds is { } fb)
                return Accept(fb.Left + 4, lr[^1].Bottom, lr[^1].Height, fg);
        }
        catch (Exception) { /* элемент мог исчезнуть */ }
        return null;
    }

    private static Win32.RECT? Accept(double x, double top, double height, IntPtr fg)
    {
        if (height <= 3 || double.IsInfinity(x) || double.IsInfinity(top)) return null;
        var r = new Win32.RECT { Left = (int)x, Top = (int)top, Right = (int)x + 1, Bottom = (int)(top + height) };
        return Inside(fg, r) ? r : null;
    }

    private readonly Dictionary<uint, bool> _editors = [];

    /// <summary>VS Code и его потомки (по имени процесса; результат запоминаем).</summary>
    private bool IsCodeEditor(uint pid)
    {
        lock (_editors)
        {
            if (_editors.TryGetValue(pid, out bool known)) return known;
            string name = "";
            try { using var p = System.Diagnostics.Process.GetProcessById((int)pid); name = p.ProcessName; } catch { /* завершился */ }
            if (_editors.Count > 200) _editors.Clear();
            return _editors[pid] = IsCodeEditorName(name);
        }
    }

    internal static bool IsCodeEditorName(string process) =>
        process.ToLowerInvariant() is "code" or "code - insiders" or "vscodium" or "codium" or "cursor" or "windsurf" or "trae" or "antigravity";

    private static bool IsQt(IntPtr hwnd) =>
        Win32.GetClassName(hwnd) is var c && c.StartsWith("Qt", StringComparison.Ordinal) && c.Contains("QWindow");

    private static Win32.RECT RefineQt(Win32.RECT rect, Field field, IntPtr fg)
    {
        double sc = Scale(rect);
        int line = LineHeight(sc);
        // Позиция от UIA берётся, только если она рядом с системной кареткой (защита от чужих координат)
        if (UiaCaret(field, fg) is { } u && Math.Abs(u.Left - rect.Left) < 3 * line && Math.Abs(u.Top - rect.Top) < 3 * line) return u;
        if (field.Bounds is { } f && f.Height < 3 * line && rect.Left >= f.Left - 4 && rect.Left <= f.Right + 4
            && rect.Top >= f.Top - line && rect.Top <= f.Bottom)
            rect.Bottom = Math.Max(rect.Bottom, f.Bottom - (int)(4 * sc));
        return rect;
    }

    // ------------------------------------------------------------------ запасные варианты

    /// <summary>Масштаб монитора под кареткой (координаты уже физические).</summary>
    private static double Scale(Win32.RECT r) => Win32.MonitorAt(r.Left, r.Top).Scale;

    /// <summary>Высота строки обычного текста в физических пикселях.</summary>
    private static int LineHeight(double scale) => (int)Math.Round(18 * scale);

    /// <summary>Каретка ниже обычной строки (некоторые программы отдают высоту 1–2 px у верха строки) — дотягиваем низ.</summary>
    internal static Win32.RECT MinLine(Win32.RECT r, double scale)
    {
        if (r.Height < (int)Math.Round(14 * scale)) r.Bottom = r.Top + LineHeight(scale);
        return r;
    }

    private CaretInfo Precise(IntPtr focus, Win32.RECT rect, bool isPassword, bool isChecked)
    {
        rect = MinLine(rect, Scale(rect));
        _lastPrecise = new Anchor(focus, rect, Environment.TickCount64);
        return new CaretInfo(rect, true, isPassword, Checked: isChecked);
    }

    private static Win32.RECT? Approx(Field? field) =>
        field?.Bounds is { } b && b.Height < 80
            ? new Win32.RECT { Left = b.Left + 8, Top = b.Top, Right = b.Left + 9, Bottom = b.Bottom } : null;

    /// <summary>
    /// Каретку точно не нашли. По убыванию надёжности: последняя точная позиция или клик в этом поле (что новее),
    /// само поле (если оно невысокое), курсор мыши внутри окна, низ окна по центру.
    /// </summary>
    private CaretInfo Fallback(IntPtr fg, IntPtr focus, bool isPassword, Win32.RECT? approx = null)
    {
        if (isPassword) return new CaretInfo(default, false, true);
        var last = _lastPrecise is { } lp && lp.Window == focus && focus != IntPtr.Zero ? lp : null;
        var click = _lastClick is { } c &&
                    Win32.GetAncestor(Win32.WindowFromPoint(new Win32.POINT(c.Rect.Left, c.Rect.Top + 9)), Win32.GA_ROOT) == fg ? c : null;
        var best = last is null ? click : click is null ? last : click.At > last.At ? click : last;
        if (best is not null) return new CaretInfo(best.Rect, false, false);
        if (approx is { } a) return new CaretInfo(a, false, false);

        Win32.GetCursorPos(out var p);
        if (Win32.GetWindowRect(fg, out var w) && !w.Contains(p.X, p.Y) && w.Width > 0)
            return new CaretInfo(new Win32.RECT { Left = w.Left + w.Width / 2, Top = w.Bottom - 80, Right = w.Left + w.Width / 2 + 1, Bottom = w.Bottom - 60 }, false, false);
        return new CaretInfo(new Win32.RECT { Left = p.X, Top = p.Y + 4, Right = p.X + 1, Bottom = p.Y + 20 }, false, false);
    }

    private static bool Inside(IntPtr hwnd, Win32.RECT r)
    {
        if (!Win32.GetWindowRect(Win32.GetAncestor(hwnd, Win32.GA_ROOT), out var w)) return true;
        int cx = r.Left, cy = (r.Top + r.Bottom) / 2;
        return cx >= w.Left - 2 && cx <= w.Right + 2 && cy >= w.Top - 2 && cy <= w.Bottom + 2;
    }

    public void Dispose()
    {
        _stop = true;
        _guard.Dispose();
        _signal.Set();
    }
}
