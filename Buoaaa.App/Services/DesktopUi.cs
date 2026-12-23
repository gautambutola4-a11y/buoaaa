using System.Windows;
using System.Windows.Threading;
using Buoaaa.App.ViewModels;
using Buoaaa.App.Views;
using Buoaaa.Automation;
using Buoaaa.Core;
using CommunityToolkit.Mvvm.Input;

namespace Buoaaa.App.Services;

/// <summary>What the Assistant needs from the bar's window.</summary>
public interface IBarView
{
    IntPtr Handle { get; }
    bool IsOpen { get; }
    bool PointerOver { get; }
    void Expand(bool takeKeyboard);
    void Shrink();
}

/// <summary>Connects desktop actions, which run on worker threads, to the windows on the screen.</summary>
public sealed class DesktopUi(BarViewModel vm, ISettingsService settings) : IDesktopUi
{
    const int HotStop = 2;
    IBarView bar; Overlay overlay; CursorWindow cursor; Native.WinEventProc hook; volatile IntPtr target;
    readonly Dispatcher dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

    /// <summary>Set while a request is being worked on.</summary>
    public bool Busy { get; set; }
    public bool Asking { get; private set; }
    TaskCompletionSource<bool> question;
    /// <summary>Speaks "Shall I proceed?" and similar.</summary>
    public Action<string> Say { get; set; }
    public Action Hush { get; set; }

    public IntPtr Target => target;
    public Permission Permission => settings.Current.Permission;

    public void Attach(IBarView view)
    {
        bar = view; overlay = new Overlay(); cursor = new CursorWindow();
        target = Native.GetForegroundWindow();
        hook = (_, _, h, _, _, _, _) => { if (h != IntPtr.Zero && !Native.IsOurs(h) && Native.Title(h).Length > 0) target = h; };
        Native.SetWinEventHook(3, 3, IntPtr.Zero, hook, 0, 0, 0); // the field keeps the callback alive
    }

    public void Post(Action a) => dispatcher.BeginInvoke(a);
    void Do(Action a) => dispatcher.Invoke(a);

    public void Status(string text) => Post(() => { if (Busy) vm.Hint = text + "…"; });

    public bool Confirm(string text, CancellationToken ct)
    {
        var q = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Do(() =>
        {
            question = q; Asking = true;
            bar.Expand(false);
            vm.ShowCard(text, new CardAction("Don't", false, new RelayCommand(() => q.TrySetResult(false))), new CardAction("Allow", true, new RelayCommand(() => q.TrySetResult(true))));
            vm.Hint = "Waiting for you"; vm.Mood = Mood.Idle;
            Say?.Invoke(Lines.MayI());
        });
        using (ct.Register(() => q.TrySetResult(false))) q.Task.Wait(CancellationToken.None);
        Do(() => { question = null; Asking = false; Hush?.Invoke(); vm.CardVisible = false; if (Busy) vm.Mood = Mood.Thinking; });
        ct.ThrowIfCancellationRequested();
        return q.Task.Result;
    }

    /// <summary>Answers an open question with "no", for example when Esc is pressed.</summary>
    public void Refuse() => question?.TrySetResult(false);

    public void ShowMarks(List<ScreenControl> controls) => Do(() => { if (controls == null) overlay.Clear(); else overlay.Numbers(controls); });
    public void Draw(ScreenMark mark) => Do(() => overlay.Draw(mark));
    public void MoveCursor(int x, int y, string label) => Do(() => cursor.GoTo(x, y));
    public void ClearMarks() => overlay?.Clear();

    public void ClickThrough(bool on) => Do(() => { if (on) Native.AddExStyle(bar.Handle, Native.WS_EX_TRANSPARENT); else Native.RemoveExStyle(bar.Handle, Native.WS_EX_TRANSPARENT); });
    public void HideFromCapture(bool on) => Do(() => { Native.SetWindowDisplayAffinity(bar.Handle, on ? 0x11u : 0u); if (on) overlay.Clear(); });
    public void EscapeIsOurs(bool on) => Do(() => TakeEscape(on && Busy));

    public void TakeEscape(bool on)
    {
        if (on) Native.RegisterHotKey(bar.Handle, HotStop, 0x4000, 0x1B); else Native.UnregisterHotKey(bar.Handle, HotStop);
    }
}
