using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Type9.Input;
using Type9.Native;
using Type9.Prediction;
using Type9.Themes;

namespace Type9.UI;

/// <summary>Плашка с вариантами у каретки. Не активируется и не перехватывает фокус.</summary>
internal sealed class SuggestionPopup : Window
{
    private const double ItemH = 30, Pad = 4, ShadowMargin = 14;

    private readonly Grid _root;
    private readonly TranslateTransform _rootShift = new();
    private readonly ScaleTransform _scale = new(1, 1);
    private readonly BitmapCache _shadowCache = new();
    private readonly StackPanel _items = new();
    private readonly Border _highlight;
    private readonly TranslateTransform _highlightShift = new();
    private readonly TextBlock _hint;
    private IntPtr _hwnd;
    private bool _visible;
    private int _selected;
    private IReadOnlyList<Suggestion> _current = [];

    public event Action<int>? ItemClicked;

    public bool IsShown => _visible;

    public SuggestionPopup()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        Focusable = false;
        FontFamily = new FontFamily("Segoe UI");

        var shadow = new Border
        {
            CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 3, Opacity = 0.35, Color = Colors.Black },
            CacheMode = _shadowCache, // тень не пересчитывается при анимации появления
        };
        shadow.SetResourceReference(Border.BackgroundProperty, "B.Surface");
        shadow.SetResourceReference(Border.BorderBrushProperty, "B.Line");

        _highlight = new Border
        {
            Height = ItemH, VerticalAlignment = VerticalAlignment.Top, CornerRadius = new CornerRadius(7),
            RenderTransform = _highlightShift,
        };
        _highlight.SetResourceReference(Border.BackgroundProperty, "B.AccentSoft");

        var accentBar = new Border { Width = 3, Height = 14, CornerRadius = new CornerRadius(1.5), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(3, 0, 0, 0) };
        accentBar.SetResourceReference(Border.BackgroundProperty, "B.AccentFg");
        _highlight.Child = accentBar;

        var list = new Grid { Margin = new Thickness(Pad) };
        list.Children.Add(_highlight);
        list.Children.Add(_items);

        _hint = new TextBlock { FontSize = 11.5, Margin = new Thickness(12, 0, 12, 6) };
        _hint.SetResourceReference(TextBlock.TextProperty, "S.Pop.Hint");
        _hint.SetResourceReference(TextBlock.ForegroundProperty, "B.FgMuted");

        var stack = new StackPanel { MinWidth = 190 };
        stack.Children.Add(list);
        stack.Children.Add(_hint);

        _root = new Grid { Margin = new Thickness(ShadowMargin), RenderTransform = _rootShift, Opacity = 0 };
        UiScale.AnimateTo(_scale, false);
        UiScale.Changed += () => UiScale.AnimateTo(_scale, false);
        _root.Children.Add(shadow);
        _root.Children.Add(stack);
        // Масштаб — на самом внешнем элементе (вместе с полем под тень): округление совпадает с пикселями
        Content = new Grid { LayoutTransform = _scale, Children = { _root } };
        UiScale.PixelAlign(this);

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            Win32.MakeNoActivate(_hwnd);
        };
    }

    /// <summary>Элементы одной строки — создаются один раз и переиспользуются (плашка обновляется на каждое нажатие).</summary>
    private sealed class Row
    {
        public required Grid Root;
        public required Run Marker, Typed, Rest;
        public required TextBlock Badge;
    }

    private readonly List<Row> _rows = [];

    public void SetItems(IReadOnlyList<Suggestion> items, int selected)
    {
        _current = items;
        while (_rows.Count < items.Count) _rows.Add(CreateRow(_rows.Count));
        // Лишние строки убираем из дерева, но не уничтожаем — пригодятся на следующем нажатии
        while (_items.Children.Count > items.Count) _items.Children.RemoveAt(_items.Children.Count - 1);
        for (int i = 0; i < items.Count; i++)
        {
            var s = items[i];
            var r = _rows[i];
            var marker = s.Kind switch { SuggestionKind.NextWord => "→ ", SuggestionKind.Correction => "✎ ", _ => "" };
            if (r.Marker.Text != marker) r.Marker.Text = marker;
            if (r.Typed.Text != s.Typed) r.Typed.Text = s.Typed;
            if (r.Rest.Text != s.Rest) r.Rest.Text = s.Rest;
            if (i >= _items.Children.Count) _items.Children.Add(r.Root);
        }
        _hint.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Select(selected, animate: false);
    }

    private Row CreateRow(int index)
    {
        var row = new Grid { Height = ItemH, Background = Brushes.Transparent, Cursor = Cursors.Hand };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var text = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 10, 0), FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 380 };
        var marker = new Run { FontSize = 12 };
        marker.SetResourceReference(TextElement.ForegroundProperty, "B.FgMuted");
        var typed = new Run();
        typed.SetResourceReference(TextElement.ForegroundProperty, "B.FgMuted");
        var rest = new Run { FontWeight = FontWeights.SemiBold };
        rest.SetResourceReference(TextElement.ForegroundProperty, "B.Fg");
        text.Inlines.Add(marker);
        text.Inlines.Add(typed);
        text.Inlines.Add(rest);
        row.Children.Add(text);

        var tag = new Border { CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 1, 6, 2), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, BorderThickness = new Thickness(1) };
        tag.SetResourceReference(Border.BorderBrushProperty, "B.Line");
        var tagText = new TextBlock { FontSize = 11.5 };
        tagText.SetResourceReference(TextBlock.ForegroundProperty, "B.FgMuted");
        tag.Child = tagText;
        Grid.SetColumn(tag, 1);
        row.Children.Add(tag);

        row.MouseLeftButtonDown += (_, e) => { e.Handled = true; ItemClicked?.Invoke(index); };
        // Наведение — только лёгкая подсветка; выбранный для Tab вариант меняют лишь ↑/↓ (иначе UI и Tab расходятся)
        var hover = new Border { CornerRadius = new CornerRadius(7), Opacity = 0, IsHitTestVisible = false };
        hover.SetResourceReference(Border.BackgroundProperty, "B.Hover");
        Grid.SetColumnSpan(hover, 2);
        row.Children.Insert(0, hover);
        row.MouseEnter += (_, _) => hover.Animate(OpacityProperty, 1, Motion.Fast, Motion.EaseOut);
        row.MouseLeave += (_, _) => hover.Animate(OpacityProperty, 0, Motion.Normal, Motion.EaseOut);
        return new Row { Root = row, Marker = marker, Typed = typed, Rest = rest, Badge = tagText };
    }

    public void Select(int index, bool animate = true)
    {
        _selected = Math.Clamp(index, 0, Math.Max(0, _current.Count - 1));
        double y = _selected * ItemH;
        if (animate) _highlightShift.Animate(TranslateTransform.YProperty, y, Motion.Normal, Motion.EaseOutStrong);
        else
        {
            _highlightShift.BeginAnimation(TranslateTransform.YProperty, null);
            _highlightShift.Y = y;
        }
        // Подсказка клавиши «Tab» — у выбранного варианта
        for (int i = 0; i < _current.Count && i < _rows.Count; i++)
        {
            var badge = Badge(i);
            if (_rows[i].Badge.Text != badge) _rows[i].Badge.Text = badge;
        }
    }

    /// <summary>Подсказка внизу упоминает CapsLock, если он листает варианты.</summary>
    public bool CapsLockCycles
    {
        set => _hint.SetResourceReference(TextBlock.TextProperty, value ? "S.Pop.HintCaps" : "S.Pop.Hint");
    }

    /// <summary>Клавиша варианта: у выбранного — Tab, у остальных — Tab+номер.</summary>
    private string Badge(int i) =>
        i != _selected ? $"Tab+{i + 1}" : _current[i].Kind == SuggestionKind.Abbreviation ? "Tab ⇢" : "Tab";

    /// <summary>Показывает плашку под (или над) кареткой. Координаты — физические пиксели экрана.</summary>
    /// <param name="sameWord">Продолжается набор того же слова: плашка стоит на месте, а не едет за каждой буквой.</param>
    public void ShowAt(CaretInfo caret, bool fixedCorner, bool sameWord = false)
    {
        bool appearing = !_visible;
        _caretInfo = caret;
        _fixedCorner = fixedCorner;
        if (appearing)
        {
            _placer.Reset();
            if (_hwnd == IntPtr.Zero) new WindowInteropHelper(this).EnsureHandle();
            // Сначала место, потом показ: иначе плашка на кадр мелькает там, где была в прошлый раз
            if (!IsVisible) Reposition(false);
            Show();
            _visible = true;
        }
        UpdateLayout();
        Reposition(sameWord && !appearing);
        if (appearing)
        {
            _root.Animate(OpacityProperty, 1, Motion.Normal, Motion.EaseOut);
            _rootShift.Animate(TranslateTransform.YProperty, 0, Motion.Normal, Motion.EaseOutStrong, -6);
        }
        else if (_root.Opacity < 1) _root.Animate(OpacityProperty, 1, Motion.Fast, Motion.EaseOut);
    }

    /// <summary>Каретка сдвинулась без набора (прокрутка, перенос строки, окно подвинули) — плашка идёт за ней.</summary>
    public void Follow(CaretInfo caret)
    {
        if (!_visible || _fixedCorner || caret.Rect.Equals(_caretInfo.Rect)) return;
        _caretInfo = caret;
        Reposition(true);
    }

    private readonly PopupPlacer _placer = new();
    private CaretInfo _caretInfo;
    private bool _fixedCorner, _placing;

    private void Reposition(bool sameWord)
    {
        if (_hwnd == IntPtr.Zero || _placing) return;
        _placing = true;
        try
        {
            var caret = _caretInfo.Rect;
            var (work, scale) = Win32.MonitorAt(caret.Left, (caret.Top + caret.Bottom) / 2);
            // Плашка переезжает на монитор с другим масштабом: сначала ставим её туда, WPF пересчитает размер,
            // и только потом считаем место — иначе она оказывается сдвинутой или закрывает строку
            if (IsVisible && Math.Abs(UiScale.DeviceScale(this) - scale) > 0.01)
            {
                Win32.SetWindowPos(_hwnd, Win32.HWND_TOPMOST, caret.Left, caret.Bottom, 0, 0, Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
                UpdateLayout();
            }
            // Текстура тени — в разрешении экрана с учётом масштаба интерфейса (иначе на 125–150% она размыта)
            double cache = VisualTreeHelper.GetDpi(this).DpiScaleX;
            if (Math.Abs(_shadowCache.RenderAtScale - cache) > 0.001) _shadowCache.RenderAtScale = cache;

            int w = (int)Math.Ceiling(ActualWidth * scale), h = (int)Math.Ceiling(ActualHeight * scale);
            int m = (int)Math.Round(ShadowMargin * UiScale.Current * scale);
            int vw = Math.Max(1, w - 2 * m), vh = Math.Max(1, h - 2 * m);
            Win32.POINT p;
            if (_fixedCorner)
            {
                int edge = (int)(16 * scale);
                p = new Win32.POINT(work.Right - vw - edge, work.Bottom - vh - edge);
            }
            else p = _placer.Place(caret, vw, vh, work, scale, sameWord);
            _shell = new Win32.RECT { Left = p.X, Top = p.Y, Right = p.X + vw, Bottom = p.Y + vh };
            Win32.SetWindowPos(_hwnd, Win32.HWND_TOPMOST, p.X - m, p.Y - m, 0, 0, Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
        }
        finally { _placing = false; }
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        // Размер мог поменяться позже показа (масштаб экрана, шрифты): над кареткой это сдвинуло бы нижний край на строку
        if (_visible) Reposition(true);
    }

    private Win32.RECT _shell;

    /// <summary>Видимая часть плашки на экране (без прозрачного поля под тень: клики там — не наши).</summary>
    public Win32.RECT ScreenRect => _visible ? _shell : default;

    public void HideAnimated()
    {
        if (!_visible) return;
        _visible = false;
        _root.Animate(OpacityProperty, 0, Motion.Fast, Motion.EaseIn, completed: (_, _) =>
        {
            if (!_visible) Hide();
        });
    }
}
