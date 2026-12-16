<p align="center">
  <img src="docs/assets/icon.svg" width="72" height="72" alt="">
</p>

<h1 align="center">Notch</h1>

<p align="center">
  <b>See when AI is using your computer.</b><br>
  A soft glow and a small notch appear whenever an AI agent takes over your mouse or keyboard.
</p>

<p align="center">
  <a href="https://github.com/Nikhil210206/Notch/releases/latest"><img src="https://img.shields.io/github/v/release/Nikhil210206/Notch?label=release&labelColor=0a0a0a&color=FF9F45" alt="Latest release"></a>
  <img src="https://img.shields.io/badge/platform-Windows%20%7C%20macOS-262626?labelColor=0a0a0a" alt="Windows and macOS">
  <a href="LICENSE"><img src="https://img.shields.io/github/license/Nikhil210206/Notch?labelColor=0a0a0a&color=262626" alt="MIT license"></a>
</p>

<p align="center">
  <a href="https://github.com/Nikhil210206/Notch/releases/latest/download/Notch-Windows.zip"><b>Download for Windows</b></a>
  &nbsp;·&nbsp;
  <a href="https://github.com/Nikhil210206/Notch/releases/latest/download/Notch-macOS.zip"><b>Download for macOS</b></a>
  &nbsp;·&nbsp;
  <a href="https://notch-phi-eight.vercel.app">Website</a>
</p>

<br>

<p align="center">
  <img src="docs/assets/screenshot.png" alt="An AI agent picking a restaurant while Notch shows a soft orange glow around the screen and a black notch at the top that reads: AI is using your computer, Clicking, 0:18" width="100%">
</p>

## What it does

AI agents can now take over your computer: they move the mouse, click and type for you. Notch makes that impossible to miss.

- **A soft glow** around the edges of your screen while an agent is in control.
- **A small black notch** at the top that says *AI is using your computer*, with what it's doing right now (clicking, typing, a shortcut, scrolling) and a timer.
- **Fades away** 25 seconds after the agent's last action.

It works with **any agent**, including Claude computer use, ChatGPT agents, Gemini, open-source agents and PyAutoGUI scripts, because it doesn't plug into any of them. It watches for the synthetic input every agent has to send.

## Download

| Platform | Download | Requirements |
|---|---|---|
| Windows | [Notch-Windows.zip](https://github.com/Nikhil210206/Notch/releases/latest/download/Notch-Windows.zip) | Windows 10 or 11 |
| macOS | [Notch-macOS.zip](https://github.com/Nikhil210206/Notch/releases/latest/download/Notch-macOS.zip) | macOS 13 or later, Apple silicon or Intel |

### Windows

1. Unzip `Notch-Windows.zip` anywhere and open `Notch.exe`.
2. If Windows says *Windows protected your PC*, choose **More info**, then **Run anyway**. The app isn't code-signed yet.
3. Notch lives in the system tray. Right-click it and turn on **Start with Windows**.

### macOS

The quickest way is to paste this into Terminal. It installs Notch in Applications and opens it, and macOS won't block it:

```bash
curl -fsSL https://notch-phi-eight.vercel.app/install.sh | bash
```

Allow **Input Monitoring** when asked, then turn on **Open at Login** from the menu bar icon. The script is [`docs/install.sh`](docs/install.sh) if you'd like to read it first.

Or download the app yourself:

1. Unzip `Notch-macOS.zip` and move **Notch** to Applications.
2. Open it. macOS blocks it the first time because the app isn't notarized by Apple yet: go to **System Settings › Privacy & Security** and click **Open Anyway**.
3. Allow **Input Monitoring** when asked, then turn on **Open at Login** from the menu bar icon.

## On a MacBook, it stretches out of the real notch

On MacBooks with a camera notch, Notch extends the notch itself, sideways and at the notch's own height, so it stays inside the menu bar and never covers your screen. The waveform and words sit to the left of the camera; the action and timer sit to the right. On every other screen it draws its own notch.

<p align="center">
  <img src="docs/assets/notch-variants.png" alt="Top: the notch on Windows, reading AI is using your computer, Pressing Ctrl+S, 0:24. Bottom: on a MacBook the camera notch stretches sideways inside the menu bar, with AI is using your computer to the left of the camera and Typing, 42 characters, 0:42 to the right." width="100%">
</p>

## How it works

AI agents control a computer the way any automation does: they send clicks and keystrokes through the operating system, and the system marks that input as synthetic.

- **Windows** marks it as *injected*. Notch watches input with low-level mouse and keyboard hooks and reacts only to injected events.
- **macOS** records which process posted each event. Your keyboard and trackpad have none. Notch listens with a listen-only event tap and reacts only to events another app posted.

The overlay stays out of the way:

- Clicks pass straight through it.
- The notch fades when your pointer comes near it.
- It's left out of screen captures, so agents don't see it in their screenshots.

## Privacy

- **Nothing you type is stored.** Typing becomes a count (*Typing · 42 characters*); shortcuts keep only their key names (*Ctrl+S*).
- **No account, no telemetry.** Notch's only network use is a daily check for a new version (see [Updates](#updates)). Nothing about you or what you type is sent.
- **Small enough to read.** Each app is a single source file: [`windows/Notch.cs`](windows/Notch.cs) and [`macos/Notch.swift`](macos/Notch.swift).

## Settings

Optional. Create `settings.json` in `%APPDATA%\Notch` on Windows or `~/Library/Application Support/Notch` on macOS, then restart Notch:

```json
{ "label": "AI is using your computer", "accent": "#FF9F45", "idleSeconds": 25, "checkForUpdates": true }
```

You can pause Notch for an hour, show a preview or quit it from the tray icon (Windows) or the menu bar icon (macOS).

## Updates

Once a day, Notch asks GitHub which release is the newest. It only reads where GitHub's "latest release" link points, so nothing about you or your computer is sent. When a newer version is out:

- **Update to Notch X** appears at the top of the tray or menu bar menu (on a Mac, with a small orange dot by the icon),
- you get one notification for that version,
- and clicking either downloads the new version, swaps it in and restarts Notch.

You can also choose **Check for Updates…** from the menu at any time, or run Notch with `--update` to check and install straight away. To turn off the daily check, set `"checkForUpdates": false` in `settings.json`.

On a Mac, macOS may ask you to allow Input Monitoring again after an update. If agent typing stops showing, turn Notch off and on in **System Settings › Privacy & Security › Input Monitoring**.

## Good to know

- **Other tools can light it up.** Anything that sends synthetic input will: remote-desktop tools, macro apps, a password manager's auto-type. Keep-awake tools that press hidden keys (F13 to F24) are ignored, and pointer movement alone never starts it.
- **Background-only agents don't trigger it.** Agents that act only through accessibility controls or an API, without moving the mouse or typing, send no synthetic input.
- **Main display only.** The overlay appears on the main display.
- **macOS screen capture.** On recent macOS versions, some screen-capture methods may still include the overlay.

## Build from source

**Windows** uses the C# compiler that comes with Windows (.NET Framework 4.8), so there's nothing to install:

```powershell
powershell -ExecutionPolicy Bypass -File windows\build.ps1
```

This creates `windows\dist\Notch.exe`. Try it with `Notch.exe --demo`.

**macOS** needs the Xcode command line tools (`xcode-select --install`):

```bash
./macos/build.sh
```

This creates `macos/dist/Notch.app` and `macos/dist/Notch-macOS.zip`. Try it with `open macos/dist/Notch.app --args --demo`.

## Releasing

Every push builds both apps with GitHub Actions. To publish a new version, set the number in [`VERSION`](VERSION), commit, then push a matching tag. GitHub builds both apps with that version and publishes a release with the two downloads, and copies people already have will offer the update within a day:

```bash
git tag v1.0.2
git push origin v1.0.2
```

The website is the [`docs/`](docs) folder. Vercel deploys it on every push to `main`.

## License

[MIT](LICENSE)
