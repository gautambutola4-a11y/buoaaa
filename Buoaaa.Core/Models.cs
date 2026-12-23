using System.Drawing;

namespace Buoaaa.Core;

/// <summary>The app's public name and links, in one place.</summary>
public static class AppInfo
{
    public const string Name = "Buoaaa";
}

/// <summary>How often the assistant stops to ask "Allow?".</summary>
public enum Permission { AskRisky, AskAll, Always }

public enum Mood { Idle, Listening, Thinking, Speaking }

/// <summary>An error whose message is fit to show to the user.</summary>
public class AssistantException(string message) : Exception(message);

public sealed class NotFoundException(string message) : AssistantException(message);

public sealed class DeclinedException() : AssistantException("Okay, I didn't do it.");

/// <summary>One control on the screen, such as a button, with its place in pixels.</summary>
public sealed class ScreenControl
{
    public int Id;
    public string Name, Kind;
    public Rectangle Box;
}

public sealed class LaunchItem { public string Name, Plain, Target; }

public interface IAppFinder { LaunchItem Find(string query); }

public sealed class LocalCommand { public string Kind, Arg; }

/// <summary>Speech recognised on this PC.</summary>
public sealed class Heard
{
    public string Text;          // without the wake phrase
    public bool IsCommand, Woken;
    public double Confidence;
    public byte[] Wav;
}

/// <summary>A drawing the assistant makes on the screen, in pixels.</summary>
public sealed record ScreenMark(string Kind, int X, int Y, int X2, int Y2, string Label);

/// <summary>What desktop actions need from the window. All calls are safe from any thread.</summary>
public interface IDesktopUi
{
    IntPtr Target { get; }                         // the app the user was in before the assistant
    Permission Permission { get; }
    void Status(string text);
    bool Confirm(string question, CancellationToken ct); // blocks until answered
    void ShowMarks(List<ScreenControl> controls);  // null hides them
    void Draw(ScreenMark mark);
    void MoveCursor(int x, int y, string label);   // the assistant's own glowing cursor
    void ClickThrough(bool on);                    // clicks land under the assistant's own window
    void HideFromCapture(bool on);
    void EscapeIsOurs(bool on);                    // whether Esc stops the assistant
}

public interface IVoice
{
    string Name { get; }

    /// <summary>Finishes when the words have been spoken. False when it was cut short.</summary>
    Task<bool> Say(string text);
    void Hush();
}
