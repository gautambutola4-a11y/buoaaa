// Compiled with the C# compiler that ships with Windows (C# 5), so the installer itself needs nothing.
// Built twice: with the app inside it as Buoaaa-Setup.exe, and without it as the small Uninstall.exe.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

[assembly: AssemblyTitle("Buoaaa Setup")]
[assembly: AssemblyProduct("Buoaaa")]
[assembly: AssemblyCompany("Buoaaa")]
[assembly: AssemblyVersion("0.9.0.0")]

namespace Buoaaa.Setup
{
    /// <summary>Installs for one Windows account; needs no administrator rights.</summary>
    static class Program
    {
        const string App = "Buoaaa", ExeName = "Buoaaa.exe", Remover = "Uninstall.exe", ListName = "files.txt";
        const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Buoaaa", RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        static string dir, startMenu, desktop; static bool testing;
        static string Exe { get { return Path.Combine(dir, ExeName); } }

        static void Places(string root)
        {
            testing = root != null; // tests install into their own folder and leave the registry alone
            dir = Path.Combine(testing ? root : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", App);
            startMenu = testing ? Path.Combine(root, "Start") : Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            desktop = testing ? Path.Combine(root, "Desktop") : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        }

        [STAThread]
        static int Main(string[] args)
        {
            int i = Array.IndexOf(args, "--test-root");
            Places(i >= 0 && i + 1 < args.Length ? args[i + 1] : null);
            bool remove = args.Contains("--uninstall") || !HasPayload;
            if (args.Contains("--silent"))
            {
                try { if (remove) Remove(); else Install(true, false, p => { }); return 0; }
                catch (Exception e) { Console.Error.WriteLine(e); return 1; }
            }
            if (remove) return RunUninstall(args.Contains("--from-temp"));
            if (!Environment.Is64BitOperatingSystem || WindowsBuild < 19041)
            {
                MessageBox.Show("Buoaaa needs 64-bit Windows 11, or Windows 10 version 2004 or later.", App);
                return 1;
            }
            new Application().Run(new SetupWindow());
            return 0;
        }

        static bool HasPayload { get { return Assembly.GetExecutingAssembly().GetManifestResourceNames().Contains("app"); } }

        static int WindowsBuild
        {
            get
            {
                using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                {
                    int n; return k != null && int.TryParse(k.GetValue("CurrentBuildNumber") as string, out n) ? n : int.MaxValue;
                }
            }
        }

        // ---------- install ----------
        public static void Install(bool onDesktop, bool atStart, Action<double> progress)
        {
            CloseRunning();
            Directory.CreateDirectory(dir);
            var before = Listed(); var now = new List<string>();
            using (var from = Assembly.GetExecutingAssembly().GetManifestResourceStream("app"))
            using (var zip = new ZipArchive(from, ZipArchiveMode.Read))
            {
                double total = Math.Max(1, zip.Entries.Sum(e => e.Length)), done = 0;
                foreach (var e in zip.Entries.Where(e => e.Name.Length > 0))
                {
                    string name = e.FullName.Replace('/', '\\'), file = Inside(name);
                    Directory.CreateDirectory(Path.GetDirectoryName(file));
                    e.ExtractToFile(file, true);
                    now.Add(name); done += e.Length; progress(done / total);
                }
            }
            foreach (string old in before.Except(now, StringComparer.OrdinalIgnoreCase)) File.Delete(Inside(old)); // left over from an older version
            File.WriteAllLines(Path.Combine(dir, ListName), now);

            Shortcut(startMenu);
            if (onDesktop) Shortcut(desktop);
            if (testing) return;

            using (var k = Registry.CurrentUser.CreateSubKey(UninstallKey))
            {
                k.SetValue("DisplayName", App); k.SetValue("Publisher", App); k.SetValue("DisplayIcon", Exe);
                k.SetValue("DisplayVersion", Assembly.GetExecutingAssembly().GetName().Version.ToString(3));
                k.SetValue("UninstallString", "\"" + Path.Combine(dir, Remover) + "\" --uninstall"); k.SetValue("InstallLocation", dir);
                k.SetValue("EstimatedSize", (int)(now.Sum(f => new FileInfo(Inside(f)).Length) / 1024), RegistryValueKind.DWord);
                k.SetValue("NoModify", 1, RegistryValueKind.DWord); k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }
            if (atStart) using (var k = Registry.CurrentUser.CreateSubKey(RunKey)) k.SetValue(App, "\"" + Exe + "\" --quiet");
        }

        /// <summary>The full path of an installed file. Names that would leave the app's folder are refused.</summary>
        static string Inside(string name)
        {
            string root = Path.GetFullPath(dir) + "\\", file = Path.GetFullPath(Path.Combine(dir, name));
            if (!file.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Unexpected file name: " + name);
            return file;
        }

        static string[] Listed()
        {
            string f = Path.Combine(dir, ListName);
            return File.Exists(f) ? File.ReadAllLines(f).Where(l => l.Length > 0).ToArray() : new string[0];
        }

        static void Shortcut(string folder)
        {
            Directory.CreateDirectory(folder);
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
            dynamic link = shell.CreateShortcut(Path.Combine(folder, App + ".lnk"));
            link.TargetPath = Exe; link.WorkingDirectory = dir; link.Description = "Voice assistant for Windows"; link.Save();
        }

        /// <summary>Asks an installed copy to quit so its files can be replaced.</summary>
        static void CloseRunning()
        {
            var mine = Process.GetProcessesByName(App).Where(p => { try { return string.Equals(p.MainModule.FileName, Exe, StringComparison.OrdinalIgnoreCase); } catch (Exception) { return false; } }).ToArray();
            if (mine.Length == 0) return;
            EventWaitHandle quit; bool apart = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BUOAAA_HOME")); // set only while testing
            if (EventWaitHandle.TryOpenExisting(apart ? "Buoaaa-test.Quit" : "Buoaaa.Quit", out quit)) using (quit) quit.Set();
            if (!mine.All(p => p.WaitForExit(8000))) throw new InvalidOperationException("Buoaaa is still running. Quit it from the tray next to the clock, then try again.");
        }

        public static void Start() { Process.Start(new ProcessStartInfo(Exe) { WorkingDirectory = dir }); }

        // ---------- uninstall ----------
        static int RunUninstall(bool fromTemp)
        {
            if (!fromTemp)
            {
                if (MessageBox.Show("Remove Buoaaa from this PC? Its settings and saved keys are removed too.", App, MessageBoxButton.OKCancel) != MessageBoxResult.OK) return 0;
                // A program can't delete its own file, so a temporary copy does the work.
                string temp = Path.Combine(Path.GetTempPath(), "Buoaaa-uninstall.exe");
                File.Copy(Assembly.GetExecutingAssembly().Location, temp, true);
                Process.Start(temp, "--uninstall --from-temp");
                return 0;
            }
            Thread.Sleep(800);
            try { Remove(); MessageBox.Show("Buoaaa has been removed.", App); return 0; }
            catch (Exception e) { MessageBox.Show("I couldn't remove everything: " + e.Message, App); return 1; }
        }

        static void Remove()
        {
            CloseRunning();
            if (File.Exists(Exe)) // the app knows where its settings and keys are
                using (var p = Process.Start(new ProcessStartInfo(Exe, "--forget") { UseShellExecute = false })) p.WaitForExit(15000);

            // Only files the installer made; anything else in the folder is left alone.
            var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string name in Listed())
            {
                string f = Inside(name);
                if (File.Exists(f)) File.Delete(f);
                for (string d = Path.GetDirectoryName(f); d.Length > dir.Length; d = Path.GetDirectoryName(d)) folders.Add(d);
            }
            foreach (string f in new[] { Path.Combine(dir, ListName), Path.Combine(startMenu, App + ".lnk"), Path.Combine(desktop, App + ".lnk") })
                if (File.Exists(f)) File.Delete(f);
            foreach (string d in folders.OrderByDescending(d => d.Length).Concat(new[] { dir }))
                if (Directory.Exists(d) && !Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d);
            if (testing) return;
            Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false);
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true)) if (k != null) k.DeleteValue(App, false);
        }
    }

    class SetupWindow : Window
    {
        static SolidColorBrush Paint(byte r, byte g, byte b) { return new SolidColorBrush(Color.FromRgb(r, g, b)); }
        static readonly Brush ink = Paint(0x07, 0x0B, 0x11), fore = Paint(0xF1, 0xF5, 0xFA), soft = Paint(0x9F, 0xAD, 0xBF), accent = Paint(0x37, 0xB2, 0xFF);

        static TextBlock Label(string s, double size, Brush color)
        {
            return new TextBlock { Text = s, FontSize = size, Foreground = color, TextWrapping = TextWrapping.Wrap };
        }

        static CheckBox Check(string s, bool on)
        {
            return new CheckBox { Content = Label(s, 14, fore), IsChecked = on, VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 5, 0, 5) };
        }

        public SetupWindow()
        {
            Title = "Install Buoaaa"; Width = 460; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterScreen; Background = ink; FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"); UseLayoutRounding = true;
            var p = new StackPanel { Margin = new Thickness(32, 28, 32, 28) }; Content = p;

            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("icon"))
            {
                var pictures = new IconBitmapDecoder(s, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames.OrderBy(f => f.PixelWidth).ToArray();
                Icon = pictures.First();
                p.Children.Add(new Image { Source = pictures.Last(), Width = 84, Height = 84, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(-6, 0, 0, 0) });
            }
            var title = Label("Buoaaa", 27, fore); title.FontWeight = FontWeights.SemiBold; title.Margin = new Thickness(0, 12, 0, 4); p.Children.Add(title);
            var text = Label("A free voice assistant for your PC. Say “Hey Jarvis” or press Ctrl + Space, and ask.", 14.5, soft); text.LineHeight = 21; p.Children.Add(text);

            var desk = Check("Add a desktop shortcut", true); desk.Margin = new Thickness(0, 18, 0, 5);
            var start = Check("Start with Windows", false);
            p.Children.Add(desk); p.Children.Add(start);
            var note = Label("It keeps the microphone on to hear its name. You can switch that off in Settings.", 13, soft); note.Margin = new Thickness(0, 10, 0, 0); note.LineHeight = 19; p.Children.Add(note);
            var bar = new ProgressBar { Height = 4, Maximum = 1, Foreground = accent, Background = Paint(0x1A, 0x22, 0x30), BorderThickness = new Thickness(0), Margin = new Thickness(0, 20, 0, 0), Visibility = Visibility.Collapsed }; p.Children.Add(bar);

            var face = new FrameworkElementFactory(typeof(Border)); face.SetValue(Border.CornerRadiusProperty, new CornerRadius(9)); face.SetValue(Border.PaddingProperty, new Thickness(22, 10, 22, 11));
            face.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
            face.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
            var template = new ControlTemplate(typeof(Button)) { VisualTree = face };
            var faded = new Trigger { Property = IsEnabledProperty, Value = false }; faded.Setters.Add(new Setter(OpacityProperty, .5)); template.Triggers.Add(faded);
            var lit = new Trigger { Property = IsMouseOverProperty, Value = true }; lit.Setters.Add(new Setter(OpacityProperty, .88)); template.Triggers.Add(lit);
            var go = new Button { Content = "Install", Template = template, Background = accent, Foreground = ink, FontSize = 14.5, FontWeight = FontWeights.SemiBold, IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 24, 0, 0) };
            p.Children.Add(go);

            bool done = false;
            go.Click += async delegate
            {
                if (done) { Program.Start(); Close(); return; }
                bool d = desk.IsChecked == true, s = start.IsChecked == true;
                go.IsEnabled = desk.IsEnabled = start.IsEnabled = false; text.Text = "Installing…"; bar.Visibility = Visibility.Visible;
                try
                {
                    await Task.Run(() => Program.Install(d, s, v => Dispatcher.BeginInvoke(new Action(() => bar.Value = v))));
                    done = true; title.Text = "Buoaaa is ready"; go.Content = "Open Buoaaa";
                    text.Text = "Find it in the Start menu any time. To ask it anything, add a free Gemini key in its Settings.";
                    desk.Visibility = start.Visibility = note.Visibility = Visibility.Collapsed;
                }
                catch (Exception e) { text.Text = "It couldn't be installed. " + e.Message; go.Content = "Try again"; desk.IsEnabled = start.IsEnabled = true; }
                bar.Visibility = Visibility.Collapsed; go.IsEnabled = true;
            };
        }
    }
}
