// src/Mobile/Pages/TerminalKeyToolbar.xaml.cs（新增）
using ApexShell.Mobile.Security;

namespace ApexShell.Mobile.Pages;

public partial class TerminalKeyToolbar : ContentView
{
    private TerminalPage? page;
    private readonly List<TerminalKeyButton> visible = new();

    public bool IsScrollable { get; set; }

    public void Bind(TerminalPage owner)
    {
        page = owner;
        visible.Clear();
        visible.AddRange(TerminalKeyCatalog.Primary);
        visible.AddRange(TerminalKeyCatalog.SymbolRow);
        Rebuild();
        BindExtraRows();       // §1.7.4：F1–F12 与 A–Z 放进第二行
        RefreshModifiers();
    }

    private void Rebuild()
    {
        Keys.Children.Clear();
        foreach (TerminalKeyButton button in visible)
            Keys.Children.Add(CreateButton(button));
    }

    private View CreateButton(TerminalKeyButton button)
    {
        var label = new Label
        {
            Text = button.Label, FontSize = 13, TextColor = Color.FromArgb("#DCE7FB"),
            HorizontalTextAlignment = TextAlignment.Center, VerticalTextAlignment = TextAlignment.Center,
        };
        var view = new Border
        {
            Content = label, Padding = new Thickness(12, 6), Margin = new Thickness(0, 0, 6, 0),
            StrokeThickness = 0, StrokeShape = new RoundRectangle { CornerRadius = 6 },
            BackgroundColor = Color.FromArgb("#19202B"),
        };
        var tap = new TapGestureRecognizer();
        tap.Tapped += async (_, _) => { if (page is not null) await page.OnToolbarKeyAsync(button); };
        view.GestureRecognizers.Add(tap);

        if (button.IsModifier)
        {
            view.StyleId = "modifier:" + button.Id;   // RefreshModifiers 用它上色
        }
        if (button.Repeatable)
        {
            // 长按连发：PointerGestureRecognizer + 定时器（MAUI 无 RepeatButton）。
            // 关键：① 每次 Pressed 先 Stop 掉上一次的定时器（否则快速连点会叠加多个连发循环）；
            //      ② 首触发延迟 300ms（轻点/滑动不会立刻开始连发）；
            //      ③ Released/PointerExited 必须 Stop 并把引用置空（否则滑出控件后定时器继续写 PTY）。
            var pointer = new PointerGestureRecognizer();
            IDispatcherTimer? repeat = null;
            pointer.PointerPressed += (_, _) =>
            {
                if (page is null) return;
                repeat?.Stop();
                repeat = null;
                long startedAt = Environment.TickCount64;
                bool armed = false;
                IDispatcherTimer timer = Dispatcher.CreateTimer();
                timer.Interval = TimeSpan.FromMilliseconds(90);
                timer.Tick += async (_, _) =>
                {
                    if (!armed)
                    {
                        if (Environment.TickCount64 - startedAt < RepeatArmMs) return;
                        armed = true;
                    }
                    await page.OnToolbarKeyAsync(button);
                };
                timer.Start();
                repeat = timer;
            };
            void Stop()
            {
                repeat?.Stop();
                repeat = null;
            }
            pointer.PointerReleased += (_, _) => Stop();
            pointer.PointerExited += (_, _) => Stop();
            view.GestureRecognizers.Add(pointer);
        }
        return view;
    }

    /// <summary>长按连发的首触发延迟（毫秒）。</summary>
    private const long RepeatArmMs = 300;

    /// <summary>粘滞键指示刷新（页面在滴答/按键/切标签时调用）。</summary>
    internal void RefreshModifiers()
    {
        if (page is null) return;
        ModifierLockMode ctrl = page.Modifiers.Ctrl;
        ModifierLockMode alt = page.Modifiers.Alt;
        Apply("modifier:ctrl", ctrl);
        Apply("modifier:alt", alt);

        void Apply(string styleId, ModifierLockMode mode)
        {
            Border? view = Keys.Children.OfType<Border>().FirstOrDefault(x => x.StyleId == styleId);
            if (view is null) return;
            view.BackgroundColor = mode switch
            {
                ModifierLockMode.Locked => Color.FromArgb("#215FE1"),   // 持续锁定：实心蓝
                ModifierLockMode.Once => Color.FromArgb("#1D54C3"),     // 一次锁定：深蓝
                _ => Color.FromArgb("#19202B"),
            };
        }
    }

    /// <summary>字号徽标（捏合/设置后由页面调用）。</summary>
    internal void SetFontBadge(string text) => FontBadge.Text = text;
}
