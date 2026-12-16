# Notch

**See when AI is using your computer.**

Notch adds a soft orange glow around your screen and a small black notch at the top whenever an AI agent takes over your mouse or keyboard. The notch shows what the agent is doing right now (clicking, typing, a shortcut, scrolling) and how long it has been working. When the agent stops, Notch fades away.

It works with any agent (Claude computer use, ChatGPT agents, Gemini, open-source agents, PyAutoGUI scripts) because it doesn't plug into any of them.

**Website:** https://notch-phi-eight.vercel.app

## Download

| | |
|---|---|
| Windows 10 and 11 | [Notch-Windows.zip](https://github.com/Nikhil210206/Notch/releases/latest/download/Notch-Windows.zip) |
| macOS 13 or later (Apple silicon and Intel) | [Notch-macOS.zip](https://github.com/Nikhil210206/Notch/releases/latest/download/Notch-macOS.zip) |

**Windows:** unzip and open `Notch.exe`. If Windows says "Windows protected your PC", choose **More info**, then **Run anyway** (the app isn't code-signed yet). Notch lives in the system tray; right-click it and turn on **Start with Windows**.

**macOS:** unzip and move Notch to Applications. The first time, open it from **System Settings > Privacy & Security > Open Anyway** (the app isn't notarized yet). Allow **Input Monitoring** when asked, then turn on **Open at Login** from the menu bar icon.

## How it works

AI agents control a computer the way any automation does: they send clicks and keystrokes through the operating system.

- **Windows** marks that input as *injected*. Notch watches system-wide input with low-level hooks and reacts only to injected events.
- **macOS** records which process posted each event. Events from your keyboard and trackpad carry no process. Notch listens with a listen-only event tap and reacts only to events another app posted.

While an agent is active, Notch shows:

- a soft glow around the edges of the screen
- a black notch at the top center with a small waveform, the text *AI is using your computer*, the current action and a timer

On a MacBook with a camera notch, the overlay grows out of the real notch: the waveform and timer sit beside the camera and the words sit just below it.

The overlay never gets in the way:

- clicks pass straight through it
- the notch fades out when your pointer comes near it
- it's excluded from screen capture, so agents don't see it in their screenshots
- it fades out 25 seconds after the last agent action

## Privacy

- Notch never stores what you type. For typing it keeps a count ("Typing · 42 characters"); for shortcuts it keeps the key names ("Ctrl+S").
- Your own input is ignored beyond the system's "synthetic" flag.
- No network requests, no telemetry, no account.
- Each app is one source file: [`windows/Notch.cs`](windows/Notch.cs) and [`macos/Notch.swift`](macos/Notch.swift).

## Settings

Optional. Create `settings.json` in `%APPDATA%\Notch` (Windows) or `~/Library/Application Support/Notch` (macOS), then restart Notch:

```json
{ "label": "AI is using your computer", "accent": "#FF9F45", "idleSeconds": 25 }
```

## Good to know

- Anything that sends synthetic input lights it up too: remote-desktop tools, macro apps, a password manager's auto-type. Keep-awake tools that press hidden keys (F13 to F24) are ignored, and pointer movement alone never starts it.
- Agents that act only in the background (through accessibility controls or an API, without moving the mouse or typing) don't trigger it.
- The overlay appears on the main display.
- On recent macOS versions, some screen-capture methods may still include the overlay.

## Build from source

**Windows** uses the C# compiler that ships with Windows (.NET Framework 4.8), so nothing needs installing:

```powershell
powershell -ExecutionPolicy Bypass -File windows\build.ps1
```

Output: `windows\dist\Notch.exe`. Try it with `Notch.exe --demo`.

**macOS** needs the Xcode command line tools (`xcode-select --install`):

```bash
./macos/build.sh
```

Output: `macos/dist/Notch.app` and `macos/dist/Notch-macOS.zip`. Try it with `open macos/dist/Notch.app --args --demo`.

## Releasing

Every push builds both apps with GitHub Actions. Pushing a version tag also publishes a release with the two downloads the website links to:

```bash
git tag v1.0.0
git push origin v1.0.0
```

The website is the `docs/` folder. Vercel deploys it on every push to `main`.

## License

[MIT](LICENSE)
