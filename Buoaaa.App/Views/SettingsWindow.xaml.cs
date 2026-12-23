using System.Windows;
using Buoaaa.App.Controls;
using Buoaaa.App.ViewModels;
using Buoaaa.Core;

namespace Buoaaa.App.Views;

/// <summary>Keys are read from the password boxes only when Save is clicked, and are never shown again.</summary>
public partial class SettingsWindow : Window
{
    readonly SettingsViewModel vm;

    public SettingsWindow(SettingsViewModel vm, ISettingsService settings)
    {
        this.vm = vm;
        InitializeComponent();
        DataContext = vm; Icon = Orb.Icon(64);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height - 40);
        if (settings.HasKey) vm.GeminiMessage = "A key is saved. Paste a new one to replace it.";
        if (vm.HasElevenKey) vm.ElevenMessage = "A key is saved. Paste a new one to replace it.";
        Loaded += async (_, _) => await vm.LoadEleven();
    }

    async void SaveGemini(object s, RoutedEventArgs e) { if (vm.Checking) return; await vm.SaveGemini(GeminiKey.Password); GeminiKey.Clear(); }
    async void SaveEleven(object s, RoutedEventArgs e) { if (vm.Checking) return; await vm.SaveEleven(ElevenKey.Password); ElevenKey.Clear(); }
}
