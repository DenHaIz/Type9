using Type9.Native;

namespace Type9.UI;

/// <summary>
/// Место плашки относительно каретки (физические пиксели, без окон — проверяется тестами). Помнит, где плашка стоит,
/// чтобы она не дёргалась: пока набирается одно слово в одной строке, левый край и сторона (под/над строкой) не меняются.
/// </summary>
internal sealed class PopupPlacer
{
    private bool _active, _above;
    private int _anchorX;
    private Win32.RECT _line;

    /// <summary>
    /// Каретка без набора «перепрыгнула» на несколько строк, а окно стоит на месте — сбой программы, а не движение:
    /// Firefox после запуска на полсекунды отдаёт координаты без смещения страницы. Перенос строки — одна строка,
    /// а прокрутка колесом, клик и клавиши перехода прячут плашку сами.
    /// </summary>
    public static bool IsGlitch(Win32.RECT shown, Win32.RECT now, bool windowMoved) =>
        !windowMoved && Math.Abs(now.Top - shown.Top) > 2.5 * Math.Max(shown.Height, now.Height);

    /// <summary>Плашка скрыта — следующий показ начинается с чистого листа.</summary>
    public void Reset() => _active = false;

    /// <param name="width">Ширина видимой части плашки (без поля под тень).</param>
    /// <param name="sameWord">Продолжается набор того же слова.</param>
    /// <returns>Левый верхний угол видимой части.</returns>
    public Win32.POINT Place(Win32.RECT caret, int width, int height, Win32.RECT work, double scale, bool sameWord)
    {
        int gap = (int)Math.Round(6 * scale), indent = (int)Math.Round(10 * scale);
        bool sameLine = _active && Math.Abs(caret.Top - _line.Top) < Math.Max(4, _line.Height / 2)
                                && Math.Abs(caret.Bottom - _line.Bottom) < Math.Max(4, _line.Height / 2);
        // Каретка ушла влево от начала слова или почти за правый край плашки — привязываемся заново
        bool keepX = sameLine && sameWord && caret.Left >= _anchorX - 2 * scale && caret.Left <= _anchorX + width * 0.7;
        if (!keepX) _anchorX = caret.Left;

        // Дрожание высоты каретки в пределах строки не должно двигать плашку; саму строку берём с запасом — не закрыть текст
        // (зазор до строки больше этого допуска)
        int slack = (int)Math.Round(3 * scale);
        var line = caret;
        if (sameLine)
        {
            line.Top = caret.Top < _line.Top - slack ? caret.Top : _line.Top;
            line.Bottom = caret.Bottom > _line.Bottom + slack ? caret.Bottom : _line.Bottom;
        }

        bool fitsBelow = line.Bottom + gap + height <= work.Bottom;
        bool fitsAbove = line.Top - gap - height >= work.Top;
        bool above = sameLine
            ? (_above ? fitsAbove || !fitsBelow : !fitsBelow && fitsAbove)
            : !fitsBelow && (fitsAbove || line.Top - work.Top > work.Bottom - line.Bottom);

        int y = above ? line.Top - gap - height : line.Bottom + gap;
        int x = Math.Clamp(_anchorX - indent, work.Left, Math.Max(work.Left, work.Right - width));
        y = Math.Clamp(y, work.Top, Math.Max(work.Top, work.Bottom - height));

        _active = true;
        _above = above;
        _line = line;
        return new Win32.POINT(x, y);
    }
}
