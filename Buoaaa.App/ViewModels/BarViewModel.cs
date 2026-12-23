using System.Collections.ObjectModel;
using System.Windows.Input;
using Buoaaa.Core;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Buoaaa.App.ViewModels;

public sealed record CardAction(string Text, bool Primary, ICommand Command);

/// <summary>Everything the floating bar shows. The Assistant changes it; the view only displays it.</summary>
public sealed partial class BarViewModel : ObservableObject
{
    [ObservableProperty] public partial Mood Mood { get; set; }
    [ObservableProperty] public partial double Level { get; set; }
    [ObservableProperty] public partial bool Waiting { get; set; }
    [ObservableProperty] public partial string Hint { get; set; } = "Ask or say anything";
    [ObservableProperty] public partial string OrbTip { get; set; } = "Click to talk";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HintVisible))] public partial string Input { get; set; } = "";
    [ObservableProperty] public partial bool InputLocked { get; set; }
    [ObservableProperty] public partial string Card { get; set; } = "";
    [ObservableProperty] public partial bool CardVisible { get; set; }
    /// <summary>A live talk is on.</summary>
    [ObservableProperty] public partial bool InLive { get; set; }
    /// <summary>The AI sees the screen during live talks.</summary>
    [ObservableProperty] public partial bool ShareScreen { get; set; }

    public bool HintVisible => string.IsNullOrEmpty(Input);
    public ObservableCollection<CardAction> Actions { get; } = [];

    public ICommand Talk { get; set; }
    public ICommand Submit { get; set; }
    public ICommand OpenSettings { get; set; }
    public ICommand Close { get; set; }

    public void ShowCard(string text, params CardAction[] actions)
    {
        Card = text; Actions.Clear();
        foreach (var a in actions) Actions.Add(a);
        CardVisible = true;
    }
}
