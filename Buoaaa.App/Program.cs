using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Buoaaa.AI;
using Buoaaa.App.Controls;
using Buoaaa.App.Services;
using Buoaaa.App.ViewModels;
using Buoaaa.App.Views;
using Buoaaa.Automation;
using Buoaaa.Core;
using Buoaaa.Data;
using Buoaaa.Voice;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Forms = System.Windows.Forms;

namespace Buoaaa.App;

/// <summary>The running application and its services.</summary>
public sealed class App : Application
{
    public static IServiceProvider Services { get; internal set; }

    public App()
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Buoaaa;component/Resources/Theme.xaml") });
    }
}

public static class Program
{
    /// <summary>Everything the app is made of. Tests use the same list and swap a few parts.</summary>
    public static void AddServices(IServiceCollection s, ISettingsService settings)
    {
        s.AddSingleton(settings);
        s.AddSingleton<ApplicationLauncher>(); s.AddSingleton<ScreenReader>(); s.AddSingleton<DesktopController>(); s.AddSingleton<Toolbox>();
        s.AddSingleton<DesktopUi>(); s.AddSingleton<IDesktopUi>(p => p.GetRequiredService<DesktopUi>());
        s.AddSingleton<WakeWordService>(); s.AddSingleton<WindowsVoice>(); s.AddSingleton<SpeechPlayer>(); s.AddSingleton<ISpeechOutput>(p => p.GetRequiredService<SpeechPlayer>());
        s.AddSingleton<ElevenLabsClient>(); s.AddSingleton(p => new ElevenVoice(p.GetRequiredService<ElevenLabsClient>(), p.GetRequiredService<SpeechPlayer>(), p.GetRequiredService<WindowsVoice>()));
        s.AddSingleton<VoiceService>(); s.AddSingleton<GeminiChat>();
        s.AddSingleton<Func<IMicrophone>[]>([() => new EchoFreeMicrophone(), () => new PlainMicrophone()]);
        s.AddSingleton<LiveTalk>(); s.AddSingleton<BarViewModel>(); s.AddSingleton<Assistant>(); s.AddSingleton<BarWindow>();
        s.AddTransient<SettingsViewModel>(); s.AddTransient<SettingsWindow>();
    }

    [STAThread]
    static void Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--write-icon") { Orb.WriteIcon(args[1]); return; }

        string own = SettingsService.Moved ? AppInfo.Name + "-test" : AppInfo.Name; // a test copy never meets the real one
        var settings = new SettingsService(SettingsService.DefaultFolder, new CredentialStore(own));
        if (args.Contains("--forget")) { settings.Forget(); return; } // the uninstaller asks for this

        using var single = new Mutex(true, own + ".SingleInstance", out bool first);
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, own + ".Show");
        using var quit = new EventWaitHandle(false, EventResetMode.AutoReset, own + ".Quit");
        if (args.Contains("--quit")) { if (!first) quit.Set(); return; }
        if (!first) { show.Set(); return; } // already running: bring it up instead

        settings.Load(SettingsService.OldFile);

        var app = new App();
        var builder = new HostApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true, ApplicationName = AppInfo.Name });
        AddServices(builder.Services, settings);
        using var host = builder.Build();
        App.Services = host.Services;
        host.Start();

        var assistant = host.Services.GetRequiredService<Assistant>(); var bar = host.Services.GetRequiredService<BarWindow>();
        SettingsWindow window = null;
        void OpenSettings()
        {
            if (window == null) { window = host.Services.GetRequiredService<SettingsWindow>(); window.Closed += (_, _) => window = null; window.Show(); }
            assistant.MakeRoom();
            window.Activate();
        }
        assistant.SettingsWanted += OpenSettings;
        bar.Show();

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Ask " + AppInfo.Name, null, (_, _) => bar.Expand(true));
        Forms.ToolStripMenuItem Switch(string text, Func<bool> get, Action<bool> set)
        {
            var i = new Forms.ToolStripMenuItem(text) { CheckOnClick = true };
            i.Click += (_, _) => { set(i.Checked); assistant.Save(); assistant.SettingsChanged(); };
            menu.Opening += (_, _) => i.Checked = get();
            menu.Items.Add(i);
            return i;
        }
        var s = settings.Current;
        Switch("Always listening", () => s.AlwaysListen, v => s.AlwaysListen = v);
        Switch("Live talk", () => s.Live, v => s.Live = v);
        Switch("Let it see my screen", () => s.ShareScreen, v => s.ShareScreen = v);
        Switch("Allow everything", () => s.Permission == Permission.Always, v => s.Permission = v ? Permission.Always : Permission.AskRisky);
        menu.Items.Add("Settings", null, (_, _) => OpenSettings());
        menu.Items.Add("Quit " + AppInfo.Name, null, (_, _) => app.Shutdown());
        using var tray = new Forms.NotifyIcon { Text = AppInfo.Name, Visible = true, ContextMenuStrip = menu, Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath) };
        tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) bar.Expand(true); };

        new Thread(() =>
        {
            while (WaitHandle.WaitAny([show, quit]) == 0) app.Dispatcher.BeginInvoke(() => bar.Expand(true));
            app.Dispatcher.BeginInvoke(app.Shutdown); // the installer is replacing this copy
        }) { IsBackground = true, Name = "Other instances" }.Start();

        app.DispatcherUnhandledException += (_, e) => { e.Handled = true; Debug.WriteLine(e.Exception); MessageBox.Show(e.Exception.Message, AppInfo.Name); };
        if (!args.Contains("--quiet")) app.Dispatcher.BeginInvoke(assistant.Welcome, DispatcherPriority.ApplicationIdle);
        app.Run();
        assistant.Stop();
        tray.Visible = false;
        host.StopAsync().GetAwaiter().GetResult();
    }
}
