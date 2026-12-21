# DictationApp

Hold-to-talk dictation for Windows in the style of Wispr Flow, built on AssemblyAI. Hold **Ctrl+Win**, speak,
release: cleaned-up text lands in whatever text box has focus. If nothing editable has focus the text goes to the
clipboard with a toast. Native .NET 8 + WPF, tray-resident, ~60 MB idle.

## Dictation in 0.10.1

- **British English** spelling applies to dictated prose. Fast replies handle common spellings locally.

- **Record again** once the microphone stops. The previous dictation can finish processing while you speak.
  The app delivers the results in order.
- **Realtime Agent 3.7** uses manual turns by default. Finishing the recording asks AssemblyAI to close the turn.
  Upgrading switches every Universal-3.5 Pro selection to manual once. Other choices stay as they are.
  You can switch back in Settings › API. Double-tap the chord for hands-free recording.
- **Cleanup** can format simple replies locally. Remote edits default to GPT-6 Luna Fast, then Claude Haiku 5.5.
  Luna streams its reply to reduce waiting time. The app checks the complete text before inserting it once.
  Local formatting still works if neither is available. Press Tab just before releasing the chord to shorten a dictation.
- **App rules** control tone, cleanup, paste mode, abbreviations and corrections per process or website.
  Preview a sample locally. Use the Flow bar chips or arrow keys to change tone and cleanup while recording.
- **History** lets you search, play recordings, retry failed dictations or undo an AI edit.
  **Clean again** previews another edit of the saved transcript without replaying the audio.
- **Correct last dictation** proposes dictionary terms and optional phrase replacements.
  Starred terms come first. The app uses context to prioritise other matches and restore saved filenames.
  Settings › Dictionary can exchange terms, corrections and compatible rules with Android.
  Keep exported profiles private. They contain your words and app hints.

Docs: [features](docs/features.md) · [implementation](docs/implementation.md) · [decisions](docs/decisions.md) ·
[original plan](docs/PLAN.md) · [manual test checklist](docs/manual-test-checklist.md)

## Install (no terminal needed)

Download `DictationApp-win-Setup.exe` from the latest [GitHub Release](https://github.com/werkeln/DictationApp/releases)
and run it. It installs per-user into `%LOCALAPPDATA%\DictationApp`, starts the app in the tray, and registers
it to start with Windows (Autostart is on by default and can be turned off in Settings › General). Updates are
checked daily and from the tray menu; a newer release is downloaded at once and applied when you pick
"Restart to update" or the next time the app starts. Settings and history live in
`%LOCALAPPDATA%\ThomasWCode\DictationApp` and survive updates. The repository is public, so the updater needs no
token (the GitHub token in Settings › General is only for a private fork). The executable is unsigned, so
SmartScreen may show "More info → Run anyway" the first time.

To move to another PC, quit the app and copy `%LOCALAPPDATA%\ThomasWCode\DictationApp`. Keep the same Windows user
folder path (otherwise History's recordings no longer match their records and are swept a day later).
Enter your keys again and pick the microphone again.

## API keys

Enter keys in the first-run wizard or Settings › API. Windows DPAPI protects saved keys for your Windows account.
Saved keys take priority over environment variables.

| Service | Purpose | Environment variable |
|---|---|---|
| AssemblyAI | Required for transcription | `ASSEMBLYAI_API_KEY` |
| OpenAI | Optional, GPT-6 Luna Fast (`gpt-6-luna`) | `DICTATIONAPP_OPENAI_API_KEY` |
| Anthropic | Optional, Claude Haiku 5.5 (`claude-haiku-5-5`) | `CLAUDE_DICTATIONAPP_API_KEY` |

Either cleanup key works alone with the default models. With both keys, a fallback can send the transcript
to both providers. Without either key, only local commands and formatting run after transcription.
See [privacy and cost](docs/features.md#privacy-and-cost).

On upgrade, the standard Haiku-only configuration adopts the new model order. Custom endpoints and model lists stay in place.
If you supplied the Anthropic key through the environment, set `CLAUDE_DICTATIONAPP_API_KEY` in your Windows user variables.
The app checks user variables before process variables for cleanup keys. AssemblyAI uses the process environment.

## Build and run

```powershell
winget install Microsoft.DotNet.SDK.8
git clone https://github.com/werkeln/DictationApp && cd DictationApp
dotnet build
dotnet test
dotnet run --project src/DictationApp
```

First run opens a wizard for keys, microphone and hotkey. Settings are in
`%LOCALAPPDATA%\ThomasWCode\DictationApp\settings.json`. Logs are in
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

[DictationApp-Android](https://github.com/werkeln/DictationApp-Android)'s `core/` is a line-by-line port of
`DictationApp.Core`. A change to shared behaviour (session lifecycle, cleanup, retry, history, settings,
formatting) is made in both repositories in the same round, each with its own regression test; a deliberate
difference between the apps is recorded in both `docs/decisions.md` files.
