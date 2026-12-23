# Buoaaa

A free voice assistant for Windows that talks with you live, sees your screen and does the work. Say "Hey Jarvis" or press Ctrl + Space.

![Buoaaa in a live talk](docs/bar.png)

> **Early version (0.9).** The main parts work, but it has been tried on only one PC so far. Watch it while it works.

## Install

1. Download **Buoaaa-0.9.0.zip** from the [latest release](../../releases/latest) and open it.
2. Open **Buoaaa-Setup.exe** and click **Install**. It needs no administrator rights and about 180 MB of space.

The installer isn't signed, so Windows may show "Windows protected your PC". Click **More info**, then **Run anyway**, only if you downloaded it from this page. If Smart App Control is on, Windows may block it completely.

Needs 64-bit Windows 11, or Windows 10 version 2004 or later. To remove it, use Windows Settings › Apps.

## Talk to it

| | |
|---|---|
| By voice | "Hey Jarvis", "Hello Jarvis" or "Wake up Jarvis" |
| By keyboard | **Ctrl + Space**, then talk or type |
| By mouse | Click the glowing cloud |
| Interrupt | Just start talking |
| Stop | **Esc** |

## Works offline, no key needed

`open Chrome` · `open downloads` · `volume 40` · `next song` · `scroll down` · `take a screenshot` · `click Save` · `type hello` · `press ctrl+t` · `show numbers`, then `click 5`

These are recognised on your PC, in English.

## Live talk, with a free Gemini key

Open Settings (the gear), click **Get a free key**, make one at Google AI Studio with your own Google account, paste it and click **Save key**. Then speak English, Hindi, Hinglish or another language:

- "Use the calculator to work out twelve times twelve"
- "Where do I change the font here? Mark it for me"
- "Open YouTube and play some lo-fi"

It answers aloud, shows its own glowing pointer, can draw circles, boxes, arrows and notes on your screen, and pauses while you use the mouse.

Google's free tier has a daily limit for each live model. When one is used up, Buoaaa moves to the next, then takes one request at a time.

## Voices

- **Gemini:** fastest, and free.
- **ElevenLabs:** add your own key in Settings. The free plan is for personal use only.
- **Windows:** works without internet.

## Who decides

- **Ask before risky steps** (the default): asks before things like send, buy, delete and install.
- **Ask before every step.**
- **Allow everything I ask for:** no questions. A misheard request can then act without asking, so use it only while you're watching.

It never types into password boxes, and it stops when the window in front isn't the one it was working in.

## Privacy

- While it waits for its name, sound is handled on your PC and isn't saved. The green light on the icon means the microphone is on. You can turn it off under Settings › Always listen.
- During a live talk, your voice and pictures of your screen go to Google, about one a second while the screen changes. On the free tier Google may use them to improve its products. Click the screen symbol in the bar to stop sharing.
- With an ElevenLabs voice, the words of each reply go to ElevenLabs.
- Your keys are kept in Windows Credential Manager on your PC.

## Limits

- It can't control apps that run as administrator.
- It can make mistakes, such as clicking the wrong thing. Save your work before giving it a bigger job.
- Without headphones it may sometimes hear itself.

## Build it yourself

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
powershell -ExecutionPolicy Bypass -File .\test.ps1
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

The second command makes the installer and the zip in `release`.

| Project | What it does |
|---|---|
| `Buoaaa.App` | Windows, icon, and the conversation itself |
| `Buoaaa.AI` | Gemini live talk, requests, and the tools the AI may use |
| `Buoaaa.Voice` | Wake phrase, microphones, echo removal, voices |
| `Buoaaa.Automation` | Finding apps, reading the screen, clicking and typing |
| `Buoaaa.Data` | Settings and keys |
| `Buoaaa.Core` | Commands and rules shared by the rest |
| `Buoaaa.Setup` | Installer |
| `Buoaaa.Tests` | Tests |

## Credits

Inspired by [OpenSky](https://github.com/saadkamal/opensky) and OpenAI's Skydive. Written from scratch and not connected with OpenAI, OpenSky, Google, ElevenLabs or Marvel. It uses NAudio, CommunityToolkit.Mvvm and Microsoft's .NET libraries.

## License

No licence is given yet. You're welcome to install the app and read the code. Please ask before reusing the code in your own project.
