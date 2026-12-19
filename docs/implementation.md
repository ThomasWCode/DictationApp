# Implementation

How the app is built, in the order it was built. The [plan](PLAN.md) defined six phases; the code landed as
eight commits grouped by layer, each phase's acceptance criteria being checked against unit tests, the
`--stream-test` / `--simulate` switches, and the [manual checklist](manual-test-checklist.md).

## Solution layout

```
DictationApp.sln
Directory.Build.props        nullable, LangVersion latest, TreatWarningsAsErrors, EnableWindowsTargeting
Directory.Packages.props     central package versions
src/DictationApp.Core        net8.0 class library, no Windows dependencies
  Abstractions/   IAudioCapture(+Factory), IAudioSink(+Factory), IHotkeyService, IForegroundContextProvider,
                  ITextInserter, IClipboard, INotifier, ISecretStore, IApiKeyProvider
  Transcription/  SessionOptions, Messages (+parser), IStreamingTranscriber, AssemblyAiStreamingTranscriber,
                  TranscriptAssembler
  Cleanup/        CleanupLevel/Tone, SpokenCommandNormaliser, ListFormatter, PromptBuilder, OutputValidator,
                  DetailGuard, WritingRules, ITextPostProcessor + Passthrough + PostProcessorRouter, LlmPostProcessor, LunaClient
  Insertion/      InsertionTextFormatter, PasteVerification
  Rules/          AppRule, AppRulesResolver (LegacyAppRules for the schema-3 migration)
  Dictionary/     DictionaryTerm, KeytermsSelector, CorrectionDiffer
  History/        DictationRecord, RecordStatus, RetentionPolicy, IHistoryRepository, SqliteHistoryRepository,
                  CostEstimator, HistoryMaintenance (orphan sweep, Delete all, crash recovery), WavHeader
  Settings/       AppSettings, ISettingsStore, JsonSettingsStore, SettingsEditTracker, HotkeyChord,
                  SettingsApiKeyProvider, AppPaths, CorrectionPairs, WritingProfile
  Session/        DictationStateMachine, DictationStatusHub, DictationOrchestrator, WritingOptions
src/DictationApp.Windows     net8.0-windows class library
  Native/         NativeMethods (P/Invoke), WindowHelper
  Hotkey/         LowLevelKeyboardHook, HotkeyService, WinKeySuppressor
  Audio/          Pcm16Pipeline, WasapiAudioCapture, WavReplayAudioCapture, WavFileSink, AudioDevices (enumerator,
                  WavPlayer, capture factory)
  Focus/          FocusedEditableDetector, ElevationProbe, ForegroundContextProvider
  Insertion/      ClipboardService, ClipboardPasteInserter
  Security/       DpapiSecretStore
  Startup/        Autostart (logon task, Run key fallback), ScheduledTaskAutostart, RunKeyAutostart, ProcessResponsiveness,
                  TrayIconRetry
src/DictationApp             net8.0-windows WPF WinExe
  Program.cs, App.xaml(.cs), HostFactory, Shell, Cli/CommandLine
  Tray/TrayIcon, Overlay/FlowBar*, Settings/Settings*, History/History*, FirstRun/FirstRun*,
  Dictionary/Correction*, Services/{WpfNotifier, HistoryRetentionService, UpdateCheckService}, Converters
tests/DictationApp.Core.Tests, tests/DictationApp.Windows.Tests
build/make_icon.py, build/app.ico, build/pack.ps1
.github/workflows/ci.yml, release.yml
```

## Step 1: scaffold

- `dotnet new sln` plus hand-written csproj files. Central Package Management pins versions in one place;
  `TreatWarningsAsErrors` keeps the codebase warning-free (WPF's generated code and the MVVM source generators
  are clean under it).
- The icon is produced by `build/make_icon.py`: it rasterises a microphone glyph with supersampling and writes an
  ICO container of PNG images (16–256 px) using only `zlib` and `struct`, so the repo needs no image tool.
- CI: windows-latest builds, tests both projects and publishes a framework-dependent win-x64 build as an
  artifact; ubuntu-latest builds and tests Core to prove it has no Windows dependency.

## Step 2: Core foundations

- **Abstractions** are deliberately tiny. Everything the orchestrator needs from Windows is an interface with
  one job, which is what makes the end-to-end orchestrator tests possible with in-memory fakes.
- **Settings** are a POCO serialised with `System.Text.Json` (enums as strings, indented). Writes go to a temp
  file that is flushed to the disk and then `File.Move(overwrite)`d over settings.json, so neither a crash nor a
  power cut can leave a partial file; an unreadable file is renamed `settings.json.corrupt-<timestamp>` and defaults
  are used. `UpdateAsync` reads, mutates and writes under one lock; a file migrated on load is written back at once.
  The Settings window saves through `SettingsEditTracker`, which merges only what was changed in the window into the
  latest settings.
- **HotkeyChord** stores virtual-key codes, normalises left/right modifiers, sorts modifiers first and renders
  names like `Ctrl+Win`. Up to three keys.
- **AppRulesResolver** layers host overrides on process settings and defaults. It resolves each nullable option
  separately. A tone change during capture recalculates the WhatsApp acronym default.
- **CorrectionPairs** merges literal source phrases ignoring case. Host pairs override process pairs.
  Both override global pairs. Settings merges edits with corrections saved while the window was open.
- **WritingProfile** serialises version 1 JSON using camelCase keys and string enums.
  Only terms with their stars, replacements and rules travel. Import validates the draft before merging.
- **KeytermsSelector** and **CorrectionDiffer** are pure functions; the differ is a classic word-level LCS whose
  replaced runs become candidate terms. It sets the common start and end aside first and refuses a remaining
  stretch over 4,000 × 4,000 words (`IsTooLong`).
- **SqliteHistoryRepository** uses `Microsoft.Data.Sqlite` (bundled e_sqlite3 has FTS5). Schema v1 creates the
  `dictations` table, an FTS5 external-content table over five columns, and insert/update/delete triggers that
  keep the index in sync. Migrations are SQL strings applied in a transaction with the version recorded in
  `schema_version`. Search turns free text into quoted prefix terms (`"isoni"*`), so user input can never break
  the FTS query syntax.
- The nullable SQLite column `writing_options` stores the resolved hint, app corrections and writing switches.
  Retry uses them with the saved tone, level and shortening flag. It reads current dictionary terms and global corrections.
  Older records use empty options. `UpdateCostAsync` updates only the estimate when a late summary arrives.
- **DpapiSecretStore** (Windows project) wraps `ProtectedData` in CurrentUser scope with app-specific entropy.

## Step 3: streaming transcriber

- Settings schema 6 changes every saved `universal-3-5-pro` selection to Realtime Agent 3.7 manual once.
  Both new settings and new sessions default to manual. Other model choices survive migration.
- `SessionOptions.BuildQueryString()` emits `sample_rate`, `speech_model`, `encoding=pcm_s16le`, `format_turns`,
  `keyterms_prompt`, optional prompt, languages and turn settings. The agent’s `:manual` suffix is local.
  The wire request uses the agent model ID with `mode=manual` and omits both turn silence thresholds.
- `AssemblyAiStreamingTranscriber` wraps `ClientWebSocket`: `Authorization: <key>` header, a receive loop that
  reassembles fragmented text frames and dispatches `Begin`/`Turn`/`Termination`/error messages, and a
  `SemaphoreSlim` that serialises sends (ClientWebSocket allows one in-flight send).
- Automatic mode sends a 300 ms silence tail. Manual mode skips it. Both send `ForceEndpoint`,
  wait for a closing turn and send `Terminate`. The handshake has a 2.5 s cap.
- In manual mode the latest formatted final turn can start cleanup before the billing summary.
  It must answer `ForceEndpoint`. A prior partial transcript is optional. A duplicate closed turn does not qualify.
  Its last word needs a positive end timestamp within the audio sent before `ForceEndpoint`.
  The gap must be under nine seconds. This leaves one second of margin before the ten-second safety timeout.
  An uncertain turn or an audio backlog over 1.5 seconds makes the app wait for the summary.
  An unconfirmed ending goes to Retry.
  WAV replays can use the remaining 2.5 s shutdown budget for a late summary. Live dictation gives billing up to 1 s.
- `KeytermsSelector` ranks starred terms first. Within each group direct matches outrank filenames in technical contexts.
  Usage count, last use and addition time break ties. Only existing terms enter the selection.
  The app checks the selection once both the foreground lookup and stream connection finish.
  It updates the stream if the terms or their order changed. Ranking uses the app, title and host locally.
  Cleanup also ranks terms against the transcript.
- `TechnicalVocabulary` matches saved filenames across word boundaries, hyphens and spoken dots.
  It keeps the dot count and extension, skips ambiguous matches and recognises Wispr Flow, `pnpm build` and `pnpm dev`.
- `DetailGuard` recognises a corrected quantity across a dash or sentence break. Signs and decimals remain significant.
  `ListFormatter` joins a split count at the start of a bullet. A matching count alone cannot confirm the item survived.
- `TranscriptAssembler` keeps a `SortedDictionary<turn_order, Turn>`; last delivery wins except that a closed turn
  is never replaced by a partial and a formatted final is never replaced by an unformatted one. `LiveText` and
  `FinalText` both include an open trailing partial (the plan's "trailing partial if the server never closed it").
- Verified live with `--stream-test`: a 10 s synthesised WAV produced four turns with growing `utterance`
  partials and formatted finals, connect-to-Begin of ~960 ms, handshake 890 ms, and the exact expected text.

## Step 4: cleanup

- `PromptBuilder` is a string template of the plan's prompt with the level and tone instructions and one
  few-shot pair per level.
- `LlmPostProcessor` tries a model override first, then the primary model and ordered fallbacks.
  It removes duplicate IDs without regard to case. The default chain is `gpt-6-luna`, then `claude-haiku-5-5`.
  A missing key or HTTP 401 skips only that provider. The next eligible model can still run.
  Each attempt has four seconds within an eight-second total. Exhausting the chain returns locally formatted text.
- `LunaClient` posts to the fixed OpenAI Responses endpoint `https://api.openai.com/v1/responses`.
  It requests `stream: true`, `service_tier: "fast"`, `reasoning.effort: "none"` and `store: false`.
  Only the full response in the `response.completed` event goes through validation and token accounting.
  Partial text never reaches the editor. A broken stream uses the existing fallback chain.
  The four-second attempt limit includes reading the stream. Incoming events never reset the deadline.
  It accepts completed assistant messages with nonempty `output_text` and rejects incomplete responses and refusals.
  Responses includes cached reads in the input count. History subtracts them before pricing the two categories separately.
- The configurable endpoint applies only to Anthropic Messages. Its default is `https://api.anthropic.com`.
  The app selects the provider key by model ID. Only `gpt-6-luna` uses the OpenAI key.
  Both providers receive the same instructions and a transcript wrapped in `<transcript>` tags.
  Warm-up fetches Luna model metadata or requests an Anthropic token count without the transcript.
  The Anthropic NuGet SDK uses the named `IHttpClientFactory` client with retries off.
  Haiku requests disable thinking, set low effort and omit temperature. Text blocks are read by type.
  Linked cancellation tokens and `TimeProvider.CreateTimer` let tests drive timeouts with `FakeTimeProvider`.
  The orchestrator shows a recurring `ConfigurationProblem` once per run, even if another model succeeded.
- Settings schema 5 upgrades the stock schema 4 configuration from Haiku alone to Luna Fast followed by Haiku.
  A different primary ID, a custom endpoint or an existing fallback list preserves the previous selection.
- `PostProcessorRouter` handles ordinary None plus Neutral locally. Explicit shortening, custom hints and
  History previews always request remote cleanup. A confirmed single connection can also finish simple replies locally.
  The fast path limits replies to 120 characters and 16 words. It excludes Formal, High, commands and complex speech.
- Both clients use `OutputValidator` for introductions, length and word overlap.
  `DetailGuard` checks units, quantities, dates, negation and list items. It recognises English numbers through billions.
  An explicit correction can replace one word in a repeated dated phrase.
  “The smaller room on Tuesday? Sorry, I mean the larger room on Tuesday” keeps the second choice.
  A tone edit can retain both phrases. The validator compares the final choice on each side.
  The check preserves later references to the smaller room and checks their order against the dates.
- `WritingRules` protects recognised literal spans and selected keyterms. Local cleanup applies spoken commands.
  Both local and accepted model output get a single pass of phrase substitutions and optional final period removal.
  For a Concise rule, the model is asked to write phrases out. The app applies enabled abbreviations locally.
  It rejects edits that introduce recognised disabled shortenings. Tab alone retains its separate shortening prompt.

## Step 5: state machine and orchestrator

- `DictationStateMachine` uses Stateless with explicit `Permit`/`Ignore` for every trigger in every state, so an
  unexpected event can never throw. It has no clock: whether a release was a tap (`Tap`, cancel) or a hold
  (`ChordUp`, finish) comes from the hotkey service. Escape is permitted only in Arming and Recording.
- `DictationOrchestrator` owns one microphone recording and can keep one earlier dictation finishing.
  Each session owns its state machine. Only the current session publishes the Flow bar state.
  A new recording can begin after capture ends during finalisation, cleanup or insertion.
  Its delivery waits for the previous task. Retry and Re-insert require an idle recorder and no pending delivery.
  1. **ChordDown** → start the WAV sink and the microphone first (anything said before it starts is lost; frames
     go into an unbounded channel), then open the socket with a 3 s timeout, then capture the foreground context
     (window, process, title, editable, elevated, URL: 100 ms or more in browsers) and resolve the app rule.
  2. Wait for the first of: Begin, release, Escape, fault; Escape wins a tie with the release. A tap cancels
     (abort socket, discard WAV). A hold released before Begin stops the microphone at once (its last partial
     frame is delivered by `Stop`), completes the channel, waits for the connection and sends what was recorded.
  3. **Recording**: a sender task drains the channel into the socket; turns update the assembler and the
     status hub; arrow keys and chip clicks change tone/level; a `Task.Delay` on the `TimeProvider` enforces the
     cap. A tap reported after Begin still cancels.
  4. **Finalising**: stop capture, complete the channel, wait ≤1.5 s for the tail to drain, run the handshake
     under the 2.5 s cap. The WAV is finished (sizes written) only after its record is saved, so a crash before
     that leaves the "unfinished" marker that the next start recovers.
  5. **PostProcessing** applies the router. Remote failure retains local formatting.
  6. **Inserting** checks the destination again. A different window or browser host gets a fresh rule lookup.
     A change in writing settings or a newer session taking over sends moved text to the clipboard for review.
     Other compatible targets use their own paste shortcut. Clipboard delivery runs under a gate without cancellation.
     The record is saved before waiting for any remaining billing summary.
- Faults at any point keep the WAV, write a Failed record and toast; `MicrophoneAccessDeniedException` gets a
  toast that deep-links to the Windows privacy page. A watcher warns after 2 s of all-silent frames. When the host
  stops (Quit, sign-out) the session saves what it has as a Failed "Interrupted" record, without network calls.
  One text-free timing line per session logs the milliseconds since the press for each phase.
- `RetryAsync` and `TranscribeWavAsync` re-stream a WAV through a fresh session at real time (AssemblyAI processes
  streamed audio at about 1.25× at most) for History › Retry and `--stream-test`; a retry without a Termination
  summary keeps the earlier words. `SimulateDictationFromWav` runs a normal session with a WAV standing in for the
  microphone.

## Step 6: Windows adapters

- **P/Invoke** declarations live in `NativeMethods` and `ClipboardService`.
  The hook ignores the app’s marked paste events even when automation input is enabled.
- **Keyboard hook**: `SetWindowsHookEx(WH_KEYBOARD_LL)` on a dedicated above-normal-priority thread running
  `GetMessage`. The callback marshals `KBDLLHOOKSTRUCT`, calls a filter delegate and returns 1 to swallow or
  `CallNextHookEx` otherwise, inside a try/catch so nothing can escape into the hook chain. A timer posts a
  re-install message every minute because Windows silently drops slow hooks.
- **HotkeyService** keeps the set of physically held keys (injected events are ignored unless the debug switch
  is on). The chord fires when all chord keys and only chord keys are down and no other key was pressed while
  a modifier was held. Firing a Win chord injects VK 0xE8 down/up through `SendInput`. While the chord is
  physically held, Escape/arrows raise events and every other key is swallowed. A release under 300 ms is a
  tap, measured from the key events themselves. A lone tap raises `ChordUp(Tap)` once the 400 ms double-tap window
  has passed without a second press; a second press inside it raises nothing and continues the first press's
  dictation: released as a tap it makes it hands-free, released after a hold it raises `ChordUp(Hold)`. Any chord
  press while hands-free raises `ChordUp(Hold)` to stop it (that press's own release is ignored). Hands-free, only
  Escape is intercepted, and only until the dictation stops recording (the service watches the status hub); a press
  the orchestrator ignores as busy (the hub flashes) never latches hands-free. `StartHandsFree`/`StopHandsFree` serve
  the tray; `ObserveOnly` turns presses into `ChordObserved` events for chord tests. The clock and the double-tap
  timer are injectable so the tests simulate holds, tap gaps and the window. Handlers are queued on a
  single-consumer channel so their order is preserved and the hook thread never blocks.
- **Audio**: `WasapiCapture` in shared mode with 20 ms buffers delivers the device mix format;
  `Pcm16Pipeline` runs `BufferedWaveProvider → mono mix → WdlResampler(16 kHz) → PCM16` and slices 3200-byte
  frames with a peak level. Our own 16 kHz mono WAVs bypass the float round trip. `Stop` flushes the pipeline's last
  partial frame (zero-padded) on both the kept-ready and the cold path before it returns. A chosen microphone that
  is not connected falls back to the default communications device. `WavFileSink` writes a 44-byte header itself
  and its sizes only on `Complete` (zero until then: the "unfinished" marker `HistoryMaintenance` repairs);
  `WavReplayAudioCapture` paces frames at 100 ms ÷ speed.
- **Focus**: `FocusedEditableDetector` runs the UIA probe on a task with a 350 ms budget (some apps stall UIA; its
  automation object also times calls out after 2 s and is never disposed by a failing probe), then
  `GetGUIThreadInfo().hwndCaret`, then the allowlist. `ElevationProbe` opens the process with
  `PROCESS_QUERY_LIMITED_INFORMATION`, queries `TokenElevation`, and treats access-denied on the token as
  elevated. `ForegroundContextProvider` reads the omnibox by its accessible name per browser, falling back to the
  first Edit whose value looks like a URL.
- **Clipboard** operations run on STA threads. The app snapshots supported formats and writes text under
  one native clipboard lock. It preserves Unicode and ANSI text, locale, HTML, RTF, DIB, PNG and file lists.
  It stops if the sequence changes before the paste or no available format can be saved.
  A focus switch or held modifiers trigger a 30 ms settling delay before the caret check.
  After sending the paste shortcut, `PasteVerification` schedules the first check after 20 ms.
  It allows 350 ms for slow targets. These settings describe scheduling. Actual latency varies.
  A changed reading with a matching suffix allows immediate restoration.
  An unconfirmed paste retains the text for manual use. The app checks the sequence under lock before
  restoring or trimming joining whitespace. `PreserveClipboard` prevents a second fallback write.

## Step 7: WPF app

- `Program.Main` runs `VelopackApp.Build().Run()` first (install hooks), parses switches, and either runs a
  headless mode or takes the single-instance mutex and starts `App`.
- `HostFactory` builds a Generic Host (`DisableDefaults` to skip appsettings/env config) with Serilog rolling
  files, `AddDictationCore` + `AddDictationWindows`, and either the WPF services (notifier, tray, windows, retention
  and update services) or a console notifier.
- MVVM with CommunityToolkit (`[ObservableProperty]`, `[RelayCommand]`). Windows are resolved from DI per
  open; `Shell` keeps one instance of each. `WpfNotifier` and `TrayIcon` resolve each other lazily through
  `IServiceProvider` to avoid a constructor cycle with the orchestrator.
- `FlowBarWindow` sets `WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST` in `OnSourceInitialized`, positions
  itself with `MonitorFromWindow`/`GetMonitorInfo`/`GetDpiForMonitor`, animates the recording dot, flashes its
  border when a chord press is ignored, and lingers 1.8 s after Idle when a badge is set.
- `TrayIcon` uses H.NotifyIcon with a code-built context menu; toasts go through `ShowNotification` and a
  pending action URI is opened on click. When Windows refuses the icon (H.NotifyIcon throws; at sign-in the taskbar
  may not exist yet), start-up carries on and a `DispatcherTimer` tries again on `TrayIconRetry`'s schedule: every
  second for 30 s, then every 5 s, for five minutes in all. H.NotifyIcon also adds the icon itself when Explorer
  announces a new taskbar.
- The chord recorder in Settings collects keys held together (`PreviewKeyDown`/`Up`) and writes the chord
  text, with the hotkey service observing only while it has focus.
- The API tab’s **Test keys** checks AssemblyAI and requests a tiny completion from each eligible cleanup model.
  Missing credentials and HTTP 401 affect only that provider. The results use fixed messages to avoid exposing keys.

- Settings previews use the draft rules and local formatter. History’s **Clean again** calls `RecleanAsync`
  with the saved transcript and no audio. Changing selection cancels the request. Copying the preview leaves History unchanged.

## Step 8: tests

Runnable with `dotnet test DictationApp.sln` (CI runs both projects; counts are not kept here because they change
with every fix):

- Core: assembler, state machine, normaliser, prompt builder, router, validator, cleanup client (scripted
  `HttpMessageHandler`, fake clock for timeouts, incomplete responses, 401/403/retired-model handling), formatter, paste
  verification, rules, keyterms, differ, SQLite repository on a temp DB, history maintenance on real files (5,001
  records, Delete all, crash recovery), settings store and Save merging, chord parsing, session options, message
  parser, cost estimator, and orchestrator scenarios with in-memory fakes (lifecycle, taps, discard, shutdown,
  retry, delivery outcomes, Re-insert).
- Windows: DPAPI round trip, WAV sink (including the unfinished marker), PCM pipeline, hotkey filter behaviour by
  invoking the hook's filter delegate directly with a fake clock and fake timers (no real hook), the tray icon's
  retry schedule.
- Not covered by automated tests: real microphones, UI Automation against real apps, the actual paste into other
  processes, the tray and windows (`--smoke` constructs them), and live AssemblyAI, OpenAI or Anthropic services. See the
  [manual checklist](manual-test-checklist.md).

## Step 9: packaging and release

- `build/pack.ps1` publishes framework-dependent win-x64 and runs `vpk pack` into `artifacts/releases`.
- `release.yml` packs on `v*` tags and attaches the installer to a GitHub Release; `UpdateCheckService` reads the
  same release feed through Velopack's `GithubSource`.

## Verifying on a desktop

```powershell
dotnet test DictationApp.sln
dotnet run --project src/DictationApp -- --smoke                           # tray + every window constructed, exit 0
dotnet run --project src/DictationApp -- --stream-test sample.wav          # real streaming session
dotnet run --project src/DictationApp -- --simulate sample.wav --delay 5   # full pipeline into the focused window
dotnet run --project src/DictationApp                                      # tray app
```

The following observations are from the original build. They do not measure 0.7.0.

1. `dotnet test`: all green.
2. `--stream-test`: a real session with four turns, ~960 ms connect latency, 890 ms handshake, exact text.
3. `--simulate` on a **locked** session: streaming, cleanup fallback and history worked; the clipboard step
   failed because `OpenClipboard` is refused for every process while `LogonUI` is active. That exercised the
   failure path (Failed record with the WAV kept, toast).
4. `--smoke`: tray icon plus all five windows constructed without error.
5. `--simulate` on the **unlocked** desktop with no text box focused: "No text box has focus, text copied"
   toast, record `CopiedOnly`, clipboard held the text.
6. `--simulate` with a Notepad document focused: UIA reported `Document`, the text was pasted, the record was
   `Inserted`, and the clipboard was restored to its previous value afterwards.

Caution when running `--simulate` yourself: it pastes into whatever window is in the foreground when the
delay expires, exactly like a real dictation. Focus a scratch document, not something you care about.

## Update walk-through (0.1.0 → 0.2.0)

How an update actually flows, as exercised on 2026-09-22:

1. `v0.2.0` was tagged; the release workflow packed `DictationApp-win-Setup.exe`, the full `.nupkg` and the
   `releases.win.json` feed and attached them to the GitHub Release.
2. The installed 0.1.0 cannot read a private repository (it predates the token setting), so a build of this
   same code versioned 0.1.9 was installed over it with `Setup.exe --silent`. The install-over kept
   `settings.json` byte-identical.
3. That 0.1.9 was run headlessly: `DictationApp.exe --check-updates --github-token <token> --apply-update`.
   Velopack read the feed, found 0.2.0, downloaded the package into `%LOCALAPPDATA%\DictationApp\packages`,
   and `ApplyUpdatesAndRestart` swapped `%LOCALAPPDATA%\DictationApp\current` and relaunched the app.
4. The relaunched app logged version 0.2.0, re-registered its Run key, and read the same
   `%LOCALAPPDATA%\ThomasWCode\DictationApp\settings.json` (same SHA-256 as before): settings survive because
   they are not in Velopack's folder. Its first automatic check 45 s later failed with a 404 because no GitHub
   token was stored in Settings yet; that is the reminder to add one while the repository is private. (The
   repository has since been made public, so no token is needed.)

Anyone still on 0.1.0 installs 0.2.0 once by running its `Setup.exe`; from then on the updater works.

In the tray the same path is: "Check for updates…" (or the daily check) → toast "Version x downloaded" →
"Restart to update to x" in the menu, or just quit/reboot and the next start is the new version.
