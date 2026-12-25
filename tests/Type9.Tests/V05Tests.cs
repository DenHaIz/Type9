using Type9.Input;
using Type9.Native;
using Type9.UI;
using Xunit;

namespace Type9.Tests;

/// <summary>v0.5: место плашки подсказок и пересчёт координат чужих окон.</summary>
public class V05Tests
{
    private static readonly Win32.RECT Work = new() { Left = 0, Top = 0, Right = 1920, Bottom = 1140 };
    private static Win32.RECT Caret(int x, int y, int h = 30) => new() { Left = x, Top = y, Right = x + 1, Bottom = y + h };
    private const int W = 435, H = 160;

    private static Win32.RECT Shell(Win32.POINT p) => new() { Left = p.X, Top = p.Y, Right = p.X + W, Bottom = p.Y + H };
    private static bool Overlaps(Win32.RECT a, Win32.RECT b) => a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom;

    [Fact]
    public void Popup_goes_below_the_line()
    {
        var p = new PopupPlacer().Place(Caret(300, 200), W, H, Work, 1.5, false);
        Assert.Equal(200 + 30 + 9, p.Y);
        Assert.Equal(300 - 15, p.X);
    }

    [Fact]
    public void Popup_goes_above_when_no_room_below()
    {
        var p = new PopupPlacer().Place(Caret(300, 1080), W, H, Work, 1.5, false);
        Assert.Equal(1080 - 9 - H, p.Y);
    }

    [Theory]
    [InlineData(1.0)] [InlineData(1.25)] [InlineData(1.5)] [InlineData(2.0)]
    public void Popup_never_covers_the_line_and_stays_on_screen(double scale)
    {
        for (int y = 0; y <= 1110; y += 7)
        for (int x = 0; x < 1920; x += 97)
        {
            var c = Caret(x, y);
            var s = Shell(new PopupPlacer().Place(c, W, H, Work, scale, false));
            Assert.False(Overlaps(s, c), $"закрывает строку: {x},{y}");
            Assert.True(s.Left >= Work.Left && s.Right <= Work.Right && s.Top >= Work.Top && s.Bottom <= Work.Bottom, $"за экраном: {x},{y}");
        }
    }

    [Fact]
    public void Popup_works_on_monitor_with_negative_coordinates()
    {
        var left = new Win32.RECT { Left = -2560, Top = -300, Right = 0, Bottom = 1100 };
        var s = Shell(new PopupPlacer().Place(Caret(-20, 500), W, H, left, 1.25, false));
        Assert.True(s.Right <= 0 && s.Left >= -2560);
    }

    [Fact]
    public void Popup_stays_still_while_the_same_word_is_typed()
    {
        var pl = new PopupPlacer();
        var a = pl.Place(Caret(300, 200), W, H, Work, 1.5, false);
        for (int i = 1; i <= 8; i++)
            Assert.Equal(a, pl.Place(Caret(300 + i * 12, 200 + i % 2), W, H, Work, 1.5, true)); // высота каретки дрожит на 1 px
        // следующее слово — новое место
        Assert.NotEqual(a.X, pl.Place(Caret(420, 200), W, H, Work, 1.5, false).X);
    }

    [Fact]
    public void Popup_follows_to_the_new_line_even_inside_a_word()
    {
        var pl = new PopupPlacer();
        pl.Place(Caret(900, 200), W, H, Work, 1.5, false);
        var p = pl.Place(Caret(120, 230), W, H, Work, 1.5, true); // слово перенеслось на следующую строку
        Assert.Equal(new Win32.POINT(105, 269), p);
    }

    [Fact]
    public void Popup_does_not_jump_between_sides()
    {
        var pl = new PopupPlacer();
        var c = Caret(300, 960);
        int bottom = pl.Place(c, W, H, Work, 1.0, false).Y + H;   // три варианта: снизу не помещается — над строкой
        Assert.True(bottom <= 960);
        Assert.Equal(bottom, pl.Place(c, W, 100, Work, 1.0, true).Y + 100); // один вариант поместился бы снизу, но остаёмся сверху
        pl.Reset();
        Assert.True(pl.Place(c, W, 100, Work, 1.0, false).Y > 960);
    }

    [Fact]
    public void Popup_reanchors_when_caret_leaves_it()
    {
        var pl = new PopupPlacer();
        pl.Place(Caret(300, 200), W, H, Work, 1.0, false);
        Assert.Equal(690, pl.Place(Caret(700, 200), W, H, Work, 1.0, true).X); // очень длинное слово
        Assert.Equal(90, pl.Place(Caret(100, 200), W, H, Work, 1.0, true).X);  // вернулись к началу
    }

    [Fact]
    public void Virtual_coordinates_of_dpi_unaware_window_are_scaled()
    {
        // Замер на ноутбуке (150%): окно 100,80 1050×840, для самой программы — 67,53 700×560
        var own = new Win32.RECT { Left = 67, Top = 53, Right = 767, Bottom = 613 };
        var real = new Win32.RECT { Left = 100, Top = 80, Right = 1150, Bottom = 920 };
        Assert.Equal(new Win32.POINT(100 + 150, 80 + 75), Win32.MapPoint(new Win32.POINT(167, 103), own, real));
        // Обычное окно не меняется
        Assert.Equal(new Win32.POINT(400, 300), Win32.MapPoint(new Win32.POINT(400, 300), real, real));
        Assert.Equal(new Win32.POINT(5, 6), Win32.MapPoint(new Win32.POINT(5, 6), default, real));
    }

    [Fact]
    public void Short_caret_is_extended_to_a_text_line()
    {
        Assert.Equal(27, CaretLocator.MinLine(Caret(10, 10, 2), 1.5).Height);
        Assert.Equal(30, CaretLocator.MinLine(Caret(10, 10, 30), 1.5).Height);
    }

    [Fact]
    public void Focus_event_in_the_middle_of_a_word_is_ignored()
    {
        Assert.True(InputEngine.IsSpuriousFocus(Win32.EVENT_OBJECT_FOCUS, true, 50));
        Assert.False(InputEngine.IsSpuriousFocus(Win32.EVENT_OBJECT_FOCUS, true, 900));          // пауза — поле могли сменить
        Assert.False(InputEngine.IsSpuriousFocus(Win32.EVENT_OBJECT_FOCUS, false, 50));         // другое окно
        Assert.False(InputEngine.IsSpuriousFocus(Win32.EVENT_SYSTEM_FOREGROUND, true, 50));
    }

    [Theory]
    [InlineData("Code", true)] [InlineData("Cursor", true)] [InlineData("chrome", false)] [InlineData("Telegram", false)] [InlineData("", false)]
    public void Code_editors_are_not_queried_with_ui_automation(string process, bool expected) =>
        Assert.Equal(expected, CaretLocator.IsCodeEditorName(process));
}

public class CaretGlitchTests
{
    private static Win32.RECT R(int x, int y, int h = 32) => new() { Left = x, Top = y, Right = x + 1, Bottom = y + h };

    [Fact] // Firefox после запуска: 172,462 → 81,313 (потеряно смещение страницы 91,149)
    public void Firefox_lost_page_offset_is_ignored() => Assert.True(PopupPlacer.IsGlitch(R(172, 462), R(81, 313), false));

    [Theory]
    [InlineData(900, 462, 100, 494, false)] // перенос на следующую строку
    [InlineData(172, 462, 185, 462, false)] // следующая буква
    [InlineData(172, 494, 172, 430, false)] // чат поднял строку на две
    [InlineData(172, 462, 672, 962, true)]  // окно передвинули
    public void Real_moves_are_followed(int x1, int y1, int x2, int y2, bool moved) =>
        Assert.False(PopupPlacer.IsGlitch(R(x1, y1), R(x2, y2), moved));
}

public class LayoutV05Tests
{
    [Theory]
    [InlineData(733, 609)] // 100% на обычном экране
    [InlineData(612, 446)] // 130% на ноутбуке 1920×1200 при 150%
    [InlineData(480, 380)] // крупный масштаб на маленьком экране
    public void Phrase_columns_fit_and_group_list_keeps_room(double w, double h)
    {
        var (left, preview) = SettingsWindow.PhraseLayout(w, h);
        Assert.True(w - left - 16 >= 240, $"редактор {w - left - 16}");
        Assert.True(preview == 0 || (preview >= 190 && preview <= left - 36 && h - preview >= 345));
    }

    [Fact]
    public void Preview_is_full_size_on_a_normal_screen() => Assert.Equal((300, 264), SettingsWindow.PhraseLayout(733, 609));

    [Theory]
    [InlineData(2)] [InlineData(3)] [InlineData(5)] [InlineData(6)] [InlineData(7)] [InlineData(8)]
    public void Radial_number_never_sits_level_with_the_label(int n)
    {
        var c = new System.Windows.Point(220, 220);
        for (int i = 0; i < n; i++)
        {
            var label = RadialGeometry.At(c, 149, RadialGeometry.SectorCenter(i, n));
            var num = RadialGeometry.NumberPos(c, 149, 192, i, n);
            // подпись не шире 150: сбоку номеру хватает 80 от её середины
            Assert.True(Math.Abs(num.Y - label.Y) >= 30 || Math.Abs(num.X - label.X) >= 80, $"{n}/{i}: {num.Y - label.Y:0}");
        }
    }
}
