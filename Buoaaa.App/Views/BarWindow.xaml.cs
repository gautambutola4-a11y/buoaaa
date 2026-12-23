using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using Buoaaa.App.Services;
using Buoaaa.App.ViewModels;
using Buoaaa.Automation;
using Buoaaa.Core;

namespace Buoaaa.App.Views;

/// <summary>The floating icon that opens into a bar.</summary>
public partial class BarWindow : Window, IBarView
{
    const double PillH = 60, OpenW = 490, Pad = 15;
    const int HotOpen = 1, HotStop = 2;

    readonly BarViewModel vm; readonly Assistant assistant; readonly ISettingsService settings;

    public IntPtr Handle { get; private set; }
    public bool IsOpen { get; private set; }
    public bool PointerOver => IsMouseOver;

    public BarWindow(BarViewModel vm, Assistant assistant, ISettingsService settings)
    {
        this.vm = vm; this.assistant = assistant; this.settings = settings;
        InitializeComponent();
        DataContext = vm;
        Place();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; assistant.Dismiss(); } };
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.Card)) CardScroll.ScrollToEnd(); };
    }

    void Place()
    {
        var a = SystemParameters.WorkArea; var s = settings.Current;
        double cx = s.X ?? a.Left + a.Width / 2, cy = s.Y ?? a.Bottom - 50;
        var v = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        cx = Math.Max(v.Left + Width / 2, Math.Min(v.Right - Width / 2, cx));
        cy = Math.Max(v.Top + 45, Math.Min(v.Bottom - 45, cy));
        // The card goes on whichever side of the pill has room.
        bool below = cy < v.Top + v.Height / 2;
        DockPanel.SetDock(PillBox, below ? Dock.Top : Dock.Bottom); DockPanel.SetDock(CardBox, below ? Dock.Top : Dock.Bottom);
        double half = Pad + PillH / 2;
        Left = cx - Width / 2; Top = below ? cy - half : cy + half - Height;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        Handle = new WindowInteropHelper(this).Handle;
        Native.AddExStyle(Handle, Native.WS_EX_TOOLWINDOW);
        HwndSource.FromHwnd(Handle).AddHook(Messages);
        assistant.HotkeyText = Native.RegisterHotKey(Handle, HotOpen, 0x4002, 0x20) ? "Ctrl + Space"
            : Native.RegisterHotKey(Handle, HotOpen, 0x4003, 0x20) ? "Ctrl + Alt + Space" : null;
        assistant.Attach(this);
    }

    IntPtr Messages(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        if (msg != 0x0312) return IntPtr.Zero;
        handled = true;
        if (w.ToInt32() == HotStop) assistant.Dismiss(); else assistant.Summon();
        return IntPtr.Zero;
    }

    // ---------- mouse ----------
    void OrbDown(object s, MouseButtonEventArgs e) { e.Handled = true; if (!Drag()) assistant.Summon(); }
    void OrbKey(object s, KeyEventArgs e) { if (e.Key is Key.Enter or Key.Space) { e.Handled = true; assistant.Summon(); } }
    void PillDown(object s, MouseButtonEventArgs e) { if (IsOpen) Drag(); }

    /// <summary>Returns true when the window really moved, false for a plain click.</summary>
    bool Drag()
    {
        double x = Left, y = Top;
        if (Mouse.LeftButton == MouseButtonState.Pressed) DragMove();
        if (Math.Abs(Left - x) + Math.Abs(Top - y) < 4) { Left = x; Top = y; return false; }
        bool below = DockPanel.GetDock(PillBox) == Dock.Top; double half = Pad + PillH / 2;
        settings.Current.X = Left + Width / 2; settings.Current.Y = below ? Top + half : Top + Height - half;
        assistant.Save(); Place();
        return true;
    }

    // ---------- opening and closing ----------
    public void Expand(bool takeKeyboard)
    {
        if (!IsOpen) { IsOpen = true; Tools.Visibility = Visibility.Visible; Slide(OpenW, 1); }
        if (takeKeyboard) { Activate(); Native.Focus(Handle); Input.Focus(); }
    }

    public void Shrink()
    {
        IsOpen = false;
        bool hadFocus = IsActive;
        Slide(PillH, 0);
        if (hadFocus) Native.Focus(((IDesktopUi)App.Services.GetService(typeof(DesktopUi))).Target);
    }

    void Slide(double width, double opacity)
    {
        var time = TimeSpan.FromMilliseconds(SystemParameters.ClientAreaAnimation ? 190 : 1);
        var a = new DoubleAnimation(width, time) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        a.Completed += (_, _) => { if (!IsOpen) Tools.Visibility = Visibility.Collapsed; };
        Pill.BeginAnimation(WidthProperty, a);
        Tools.BeginAnimation(OpacityProperty, new DoubleAnimation(opacity, time));
    }
}
