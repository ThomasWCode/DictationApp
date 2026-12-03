# DictationApp

Hold-to-talk dictation for Windows in the style of Wispr Flow, built on AssemblyAI. Hold **Ctrl+Win**, speak,
release: cleaned-up text lands in whatever text box has focus. If nothing editable has focus the text goes to the
clipboard with a toast. Native .NET 8 + WPF, tray-resident, ~60 MB idle.

- **Speech-to-text**: AssemblyAI Universal-3.5 Pro streaming (WebSocket, 16 kHz PCM), with the personal
  dictionary sent as keyterms. Hold the chord to dictate, or double-tap it for hands-free.
- **Cleanup and tone**: one call to Claude Haiku 5.5 through Anthropic's API (levels None/Light/Medium/High, tones
  Neutral/Formal/Casual) with strict output validation. If Claude is unavailable the raw
  transcript is inserted and the Flow bar shows "cleanup skipped". Tab while holding the chord shortens the
  dictation, as the phone's →| button does. The overlay can be the full bar, a small pill with the phone's level
  bars, or hidden.
- **App-aware**: optional per-application rules (none by default, so every app follows your Style settings; add
  e.g. Outlook → Formal or Teams → Casual), browser tab host detection for Gmail/Docs, tone and level chips on
  the Flow bar, arrow keys to override while holding.
- **History**: every dictation with searchable text and playable audio, retry for failed ones, "Undo AI edit",
  configurable retention.
- **Personal dictionary** with a "Correct last dictation" dialog that diffs your edits into new terms.

Docs: [features](docs/features.md) · [implementation](docs/implementation.md) · [decisions](docs/decisions.md) ·
[original plan](docs/PLAN.md) · [manual test checklist](docs/manual-test-checklist.md)

## Install (no terminal needed)

Download `DictationApp-win-Setup.exe` from the latest [GitHub Release](https://github.com/ThomasWCode/DictationApp/releases)
and run it. It installs per-user into `%LOCALAPPDATA%\DictationApp`, starts the app in the tray, and registers
it to start with Windows (Autostart is on by default and can be turned off in Settings › General). Updates are
checked daily and from the tray menu; a newer release is downloaded at once and applied when you pick
"Restart to update" or the next time the app starts. Settings and history live in
`%LOCALAPPDATA%\ThomasWCode\DictationApp` and survive updates. The repository is public, so the updater needs no
token (the GitHub token in Settings › General is only for a private fork). The executable is unsigned, so
SmartScreen may show "More info → Run anyway" the first time.

To move to another PC, quit the app and copy `%LOCALAPPDATA%\ThomasWCode\DictationApp`. Keep the same Windows user
folder path (otherwise History's recordings no longer match their records and are swept a day later), enter the
API keys again (they are encrypted for this Windows user; setting `ASSEMBLYAI_API_KEY` and `ANTHROPIC_API_KEY` also
works) and pick the microphone again.

## Build and run

```powershell
winget install Microsoft.DotNet.SDK.8
git clone https://github.com/ThomasWCode/DictationApp && cd DictationApp
dotnet build
dotnet test
dotnet run --project src/DictationApp
```

First run opens a wizard for the API key, microphone and hotkey. The key is stored DPAPI-encrypted in
`%LOCALAPPDATA%\ThomasWCode\DictationApp\settings.json`; alternatively set `ASSEMBLYAI_API_KEY`. Logs are in
`%LOCALAPPDATA%\ThomasWCode\DictationApp\logs`, history in `history.db`, audio in `audio\`.

### Command-line switches

| Switch | Purpose |
|---|---|
| `--stream-test file.wav [--output report.txt]` | Streams a WAV through a real session and prints every turn, connect latency and the final text. |
| `--simulate file.wav [--delay 5]` | Runs a complete dictation with the WAV standing in for the microphone: context capture, streaming, cleanup, insertion into the focused window, history. |
| `--settings` | Open Settings on start. |
| `--minimized` | Used by the autostart entry; skips the first-run wizard. |
| `--accept-injected-keys` | Treat synthetic key events as real (automation/testing). |
| `--smoke` | Starts the tray app, constructs and closes every window (Settings, History, first-run, correction, Flow bar) and exits 0/1. Verifies XAML and DI wiring without a user. |
| `--check-updates [--github-token T] [--apply-update]` | Runs the updater headlessly (installed builds only) and prints the outcome; exit 0 up to date, 10 update downloaded, 1 error. |

A WAV for testing can be produced with Windows speech synthesis:

```powershell
Add-Type -AssemblyName System.Speech; $s = New-Object System.Speech.Synthesis.SpeechSynthesizer
$s.SetOutputToWaveFile("sample.wav"); $s.Speak("Hello, this is a test of the dictation app."); $s.Dispose()
```

## Packaging

```powershell
dotnet tool install -g vpk
./build/pack.ps1 -Version 0.1.0     # → artifacts/releases (Velopack Setup.exe + update feed)
```

Tagging `vX.Y.Z` runs the release workflow and attaches the installer to a GitHub Release, which the in-app
update check uses. The executable is unsigned; SmartScreen will show "More info → Run anyway".

## Layout

```
src/DictationApp.Core      platform-independent: transcriber, state machine, cleanup, rules, history (net8.0)
src/DictationApp.Windows   Win32/UIA/WASAPI/clipboard adapters (net8.0-windows)
src/DictationApp           WPF tray app: Flow bar, Settings, History, first-run wizard (net8.0-windows)
tests/                     xUnit: Core and Windows adapter tests
build/                     icon generator, pack.ps1
```

## Porting between the Windows and Android apps

[DictationApp-Android](https://github.com/ThomasWCode/DictationApp-Android)'s `core/` is a line-by-line port of
`DictationApp.Core`. A change to shared behaviour (session lifecycle, cleanup, retry, history, settings,
formatting) is made in both repositories in the same round, each with its own regression test; a deliberate
difference between the apps is recorded in both `docs/decisions.md` files.
