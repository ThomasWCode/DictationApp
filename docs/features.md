# Features

DictationApp is a Windows tray application. There is no main window: everything happens from the hotkey, the
Flow bar overlay, and the tray menu (Settings, History, Correct last dictation, Pause hotkey, Check for
updates, Open logs folder, Quit). Double-clicking the tray icon opens History.

## Dictating

| Feature | Behaviour |
|---|---|
| Hold-to-talk | Hold the chord (default **Ctrl+Win**), speak, release. Audio is captured from the instant the chord goes down, before the server connection exists, so nothing is lost to connect latency. Releasing ends the recording at once, even while the connection is still being set up; the last fraction of a second before the release is kept. |
| Microphone ready | The microphone is opened once while idle and only started on the key press, so recording begins 15–100 ms after the chord instead of up to 1.5 s (opening DSP microphones such as Intel Smart Sound is slow). Windows shows the microphone as in use only while dictating. The window and browser-URL lookup runs after the microphone has started. A device change, error or turning off Settings › Audio › "Keep the microphone ready" falls back to opening the device on each press. |
| Microphone listening | Off by default. Settings › Audio › "Keep the microphone listening for an hour after each dictation" keeps the microphone running, not just ready, for an hour after each dictation and after the app starts (it starts with Windows, so a boot counts as a use); each use starts the hour again, then it stops until the next dictation. A started-but-idle DSP microphone powers down within a few seconds and then takes ~250 ms to start, cutting off the first word; a running one starts at once, and each dictation also gets the 300 ms before the press. Nothing is sent or saved before the press. Shared mode, so other apps can use the microphone meanwhile, but Windows shows it as in use. |
| Double-tap for hands-free | Tap the chord twice within 400 ms and the dictation the first tap started keeps running with nothing held (its microphone has been on since that first tap); press the chord once to stop. Both ways work all the time, no mode to choose. In hands-free mode only Escape is intercepted (discard, while it records); the keyboard otherwise behaves normally, so tone and level are changed with the Flow bar chips. "Start dictation" in the tray menu starts a hands-free dictation too. |
| Short tap | A lone press shorter than 300 ms (timed from the key presses themselves, however long the start-up takes) is cancelled once the 400 ms double-tap window has passed: nothing is inserted or stored. The streaming session has usually not begun by then; if it has, at most a fraction of a second is billed. |
| Start menu stays closed | When a chord containing Win fires, an unassigned virtual key (0xE8) is injected so Windows treats the Win press as part of a combination. Win alone still opens Start; Win+E, Win+D and friends work normally. |
| Escape | Discard a recording while holding the chord or recording hands-free. Once recording stops, Escape goes to the foreground app. It cannot discard an earlier dictation that is still finishing. |
| Network trouble | A connection that cannot be made or drops never ends the recording: the microphone goes on, the stream reconnects with a growing delay (0.5 s doubling to 4 s) and sends again the audio no finished turn covers, so nothing said during the outage is lost and the new session's turns join the old. The Flow bar reads "Offline · still recording" meanwhile. If the connection is still down when you finish, it gets 3 s more; then the dictation is saved in History with its audio, a toast says so, and it is transcribed again by itself once the PC is online (up to 8 tries, with a toast; the text is copied to the clipboard only if that is within 90 s of the dictation's end, otherwise it waits in History as "Transcribed"). The recording is written to a file even with "Store audio" off, and deleted once the dictation is safely in. |
| Quitting mid-dictation | Quit, sign-out or shutdown during a dictation keeps it in History as Failed ("Interrupted") with its audio and the words heard, for Retry. A dictation cut short by a crash or a power cut is recovered the same way at the next start. |
| Arrow keys while holding | ←/→ cycle the tone (Neutral → Formal → Casual), ↑/↓ cycle the cleanup level. While the chord is held every other key is swallowed so Win+Ctrl+Left cannot switch virtual desktops mid-sentence. |
| Tab to shorten | Tab while the chord is held, then letting go of the chord within 2 s, finishes the dictation shortened, like the phone's →\| button (see Cleanup and tone). The bar shows the →\| sign and "Let go to shorten" for those 2 s; let go later and it finishes normally. Works for a hold, a quick press and a double tap's second press. |
| Remembered style | A tone or level change (arrow keys or chips) is remembered for next time: if an app rule applied, that rule is updated (change it in Teams, Teams remembers); otherwise it becomes the new default. Settings › Style › "Remember tone and cleanup changes" turns this off, making changes apply to one dictation only. |
| 20-minute cap | A dictation is finalised automatically after 20 minutes (configurable 1–180). AssemblyAI bills per session second and caps sessions at 3 h. |
| Flow bar | A dark pill at the bottom centre of the target window's monitor, never focusable (WS_EX_NOACTIVATE). Three modes (Settings › General): **Full** shows a pulsing dot while recording, the state (Listening, Finishing, Cleaning up, Inserting), the level bars, the live transcript, and tone/level chips that can be clicked with the mouse, and lingers for 1.8 s after a dictation to show "Nothing heard", "Discarded", "cleanup skipped" or "Failed". **Minimal** is a 64×28 px pill with only the level bars, gone as soon as the dictation ends. **Hidden** shows nothing. The level bars are the phone's: five white bars on a red pill (amber while offline, breathing blue while the text is finished and inserted), scaled to the room's noise floor and the speaker's own loudness so quiet and loud voices both fill them. The bar window is created hidden at start-up, so the first press does not wait for it to be built. |
| Next dictation | Start another recording once the microphone stops, even during cleanup or insertion. The Flow bar follows the newest recording. Delivery stays in order. A press while already recording or during Retry can still be refused. |
| Speech model | Settings › API defaults to Realtime Agent 3.7 with the `:manual` suffix. Stopping ends the turn. Choose the Agent entry without that suffix for automatic detection. |

Version 0.9.0 switches every existing Universal-3.5 Pro selection to manual once, including deliberate choices.
You can switch back to Pro. Universal Streaming and both Agent modes keep their saved selections.

## Where the text goes

| Situation | Result |
|---|---|
| An editable control has focus | The app sends Ctrl+V or Ctrl+Shift+V. It starts checking for a changed caret reading after 20 ms. A matching ending lets it restore the previous clipboard immediately. If it cannot confirm the paste, the dictation stays available for manual paste. |
| Another app copies something | The new copy takes priority. If the clipboard changes before the paste, use Copy in History. The app also skips restoration if the clipboard has changed since the paste. |
| The clipboard cannot be saved | The app leaves unsupported clipboard contents alone if it cannot save any format. Use Copy in History. |
| The window closed, cannot be brought to the front, or Windows blocks the keystrokes | Nothing is pasted; the text is copied and a toast names the app. |
| Nothing editable has focus (desktop, a button, a list) | Text is copied to the clipboard and a toast says so. |
| Target runs elevated (Run as administrator) | UIPI would silently drop the paste, so the text is copied instead and the toast says "Target is elevated, text copied". |
| Focus moved to another window or website | The app checks the destination again. If its writing settings differ or a newer recording has taken over, it copies the text for review. Otherwise it uses the destination’s paste shortcut. |
| Lists and identifiers | A list after visible text starts on a fresh line. Recognised lowercase acronyms and identifiers such as `btw` and `item_2` keep their case after a sentence break. |
| Spacing before the text | The characters before the cursor are read through UI Automation (about 10 ms): a space is added only after a letter, digit or punctuation mark, and the first letter is capitalised after a sentence end. An empty field (for example a chat box after a message was sent) gets no space; invisible stand-ins such as a rich editor's empty paragraph count as empty, and so does the placeholder of an empty Chromium editor (the Claude app's "Reply to Claude", ChatGPT, Quill editors), which UI Automation would otherwise read as text; an empty line counts as the start of a line, and a caret at the start of a field never reads the page before it. Where the control does not expose its text, the last insertion into that window (within 10 minutes) decides instead, followed by the keys pressed there since: after Enter (a message sent, a new line) no space, after a typed character a space (and a capital after a typed full stop). The log line "Spacing in ..." says which of the two decided. Text left on the clipboard to paste by hand, and History's Copy, never carry the joining space. |
| Sentences and pauses | Automatic mode requests 1 s of silence after terminal punctuation. For longer pauses, cleanup can use markers to rejoin a sentence across turns. Manual mode omits the silence thresholds. |
| Nothing was heard | No record, no audio file, bar shows "Nothing heard". |

Editable detection order: UI Automation focused element (Edit/Document/ComboBox, writable Value pattern, Text
pattern; buttons, list items etc. count as not editable) → a caret in the foreground thread → a process
allowlist (terminals, editors, Office, browsers, chat apps) → editable by default, because a paste into a
non-editable control is harmless, and a paste that cannot be confirmed afterwards leaves the text on the clipboard as
well.

## Cleanup and tone

AssemblyAI transcribes the audio. **Fast replies** can finish a short, complete response such as “Thanks!” locally.
The app still uses remote cleanup for shortening, custom writing hints and **Clean again**.
Formal tone, High cleanup and self-corrections also rule out the fast reply shortcut.
Numbers and lists normally need remote cleanup. A simple spoken bullet list with a count and one word
per item can finish locally, including a short heading such as “Packing list”.
With **None** and **Neutral**, ordinary dictation uses local formatting.

Remote cleanup uses British English spelling for English prose and keeps other languages as spoken.
Fast replies and local fallback convert common spellings such as “favourite”, “colour” and “organise”.
Local formatting skips spelling changes when the transcriber identifies another language.
If no language is reported, it looks for common English words before changing spellings.
It leaves possible names and context-dependent choices such as “program” and “programme” alone.
Saved dictionary terms and replacements take priority. The raw transcript stays unchanged.

Remote cleanup uses OpenAI Responses or Anthropic Messages. The prompt tells the model to edit the transcript
without answering it. If cleanup fails, the app still applies local commands and writing rules.

| Cleanup level | What it does |
|---|---|
| None | Local commands and writing rules. A selected tone, custom hint or shortening may still request a model edit. |
| Light | Removes fillers, false starts, stutters and immediate self-corrections; fixes punctuation and capitalisation. |
| Medium | Light plus grammar and agreement fixes, redundancy removal, run-on splitting. |
| High | Medium plus tighter wording, merged fragments and paragraph breaks at topic shifts; keeps every fact, name and number. |

| Tone | What it does |
|---|---|
| Neutral | Register unchanged, contractions as spoken. |
| Formal | Professional register, expanded contractions, complete sentences. |
| Casual | Relaxed, contractions allowed, short sentences. |

To shorten one dictation, press **Tab** and release the chord within two seconds.
Shortening asks the model to remove repetition and unnecessary lead-ins while keeping details, requests and feelings.
It uses Medium when the cleanup level is None. History remembers the choice for Retry.

One-off shortening can abbreviate phrases such as “by the way” to “btw” in any tone.
In Casual tone it can also clip words such as “tomorrow” to “tmrw”.
When an app rule enables **Concise**, the rule’s **Acronyms** and **Clip words** settings control those substitutions separately.

Spoken commands (both in the LLM prompt and in the regex fallback): "new line", "new paragraph", "bullet
point", "period"/"full stop", "comma", "question mark", "exclamation mark", "colon", "semicolon", "open/close
paren", "scratch that" (drops the preceding clause).

A list can start with “First, buy milk. Second, get bread.” or “One, buy milk. Two, get bread.”
The local formatter also understands repeated “bullet point” and sequential numbered markers such as “1.” and “2)”.
It leaves ordinary phrases like “first prize” and “add a comma after the last word” intact.

At the start of a bullet, `- 2. Cables.` becomes `- 2 cables`. Decimal quantities and numbered lists keep their meaning.
The validator treats “45 boxes— no, 54 boxes” and “45 boxes. No. 54 boxes” as corrections to 54 boxes.
It checks that a later “do not” survives. If the model edit fails, local formatting may retain both counts.

Manual mode skips the extra silence at the end. A confirmed final turn lets cleanup begin before the session summary.
If the ending is uncertain or too much audio is waiting, the app waits for that summary.
When neither confirms the ending, History keeps the recording for Retry.

Each remote model gets up to four seconds within an eight-second total.
The default order is GPT-6 Luna Fast (`gpt-6-luna`), then Claude Haiku 5.5 (`claude-haiku-5-5`).
Either cleanup key works on its own. A missing key or HTTP 401 skips that provider for this request.
A timeout, unavailable model or rejected edit allows the next model to try.

Only `gpt-6-luna` uses OpenAI. All other model IDs use the Anthropic endpoint you configure.
Choose the primary model and list fallback IDs in order under Settings › API.
**Test keys** checks the selected models with available keys and reports missing credentials.

Checks reject incomplete replies, unexpected introductions and large changes in length or wording.
They also look for changed quantities, units, date words, negations and missing list items.
These checks cannot prove that every detail survived. Use **Undo AI edit** to copy the original transcript.
If every attempt fails, the Flow bar shows **cleanup skipped**.

## App-aware rules

Under Settings › App rules, choose **Add app**. Enter a process name such as `editor*` or a host such as `chat.example`.
The first enabled match of each kind wins. Host settings override process settings. Unset fields inherit.
The list starts empty. A dash in a checkbox means the rule inherits that setting.

- **Acronyms** turns “by the way” into “btw”. It defaults on for Casual WhatsApp messages.
- **Clip words** shortens words such as “tomorrow” to “tmrw” in Casual tone.
- **Omit final period** drops a closing full stop but preserves questions, exclamations and ellipses.
- **Concise** requests shortening on every dictation for that target.
- **Fast replies** is on by default. Turn it off to use the normal cleanup path.
- Use **Preview** with a process, optional URL and sample text. It shows the effective settings and local formatting.
  No sample goes to the model.

These are example rules you can add.

| Target | Tone | Level |
|---|---|---|
| `OUTLOOK`, `olk`, host `mail.google.com` | Formal | Medium |
| `ms-teams`, `slack`, `WhatsApp`, host `web.whatsapp.com` | Casual | Light |
| `WINWORD`, host `docs.google.com` | Formal | Medium |
| `Code`, `WindowsTerminal`, `pwsh`, `cmd` | Neutral | None |

Versions 0.1 and 0.2 seeded rules like these into every settings file. Settings schema 3 removes those seeded
entries on upgrade, including ones whose tone or level "Remember tone and cleanup changes" altered on its own.
A seeded rule whose paste mode, hint or on/off switch you changed is kept, as is every rule for another app.

For Chrome, Edge, Brave, Vivaldi, Opera and Firefox the address bar is read through UI Automation (time-boxed
to 250 ms) so host rules work per tab.

## Personal dictionary

The app selects up to 100 saved terms of at most 50 characters each. Starred terms take priority.
Within each group it favours matches to the app, window title, website host and available transcript.
Technical contexts also favour filenames. Usage and recency break ties. Ranking happens locally.
The app sends selected terms to AssemblyAI and includes selected spellings in remote cleanup requests.

Save `processTabPanels.test.ts` to restore the filename from “process tab panels dot test dot t s”
or `process-tab-panels.test.ts`. If two saved names match, the formatter leaves the ambiguous spelling alone.
It also recognises “Whisper Flow” as `Wispr Flow` and restores commands such as `pnpm build` and `pnpm dev`.
Explicit corrections and exact saved spellings take priority.

DictationApp counts uses of selected terms. Editing the dictionary during dictation updates the active session.

Open **Correct last dictation**, fix the text and choose **Find corrections**.
**Add term** saves a starred spelling. Tick **Replace** to apply a phrase correction in every app.
Choose **Save selected** to save your choices and update the edited History text.

In Settings › Dictionary, enter one pair per line, such as `key board => keyboard`.
Edit a line to change the correction or delete it to remove the correction. Select **Save**.
A process rule can override a global pair. A host rule can override both.
Local matching ignores case and protects recognised code, links, quoted text and selected dictionary terms.

### Transfer a writing profile

Use **Export profile** in Settings › Dictionary. The JSON file includes terms, stars, corrections and rules with hints.
It excludes API keys, usage statistics, history and audio. Keep the file private.
On the other device, choose **Import profile**. On Windows, review the changes and choose **Save** or **Cancel**.

Import merges terms and keeps existing stars. Incoming corrections replace matching phrases.
Matching rules are replaced in place. Both platforms recognise host rules.
Windows skips Android package rules and Android skips Windows process rules.

## History

History stores transcripts, inserted text, style, app, window title and browser host in SQLite.
It also records status, duration, audio path, model, failure reason, estimated cost and app writing options.

- **Clean again** sends the saved transcript for a fresh model edit. Tick **Concise** for a shorter version.
  Choose **Copy preview** to use it. The original record stays unchanged. This works without a recording.

- prefix full-text search over transcript, inserted text, window title and process;
- Play/Stop of the stored WAV (16 kHz mono);
- Copy; Re-insert (minimises History and pastes into the window that gets focus, with the same checks, spacing
  and messages as a live dictation);
- Retry for Failed/Pending records with audio: re-streams the WAV at real time (AssemblyAI cannot process a faster
  stream in time, so a retry takes about as long as the recording), cleans it up, copies the result. A retry that
  does not finish keeps the earlier words and can be tried again. A dictation saved because the network let it down
  is retried automatically once online (see Network trouble above);
- Undo AI edit; Delete;
- a footer with count, records with audio and total estimated cost.

Retention: text for 24 h / 14 days / forever, audio separately for 24 h / 14 days / forever. A background
service purges at startup and hourly and also sweeps WAVs no record refers to (after a day), except unfinished
ones. A recording left unfinished by a crash, a kill or a power cut (or by a save that failed) is recovered into
History as Failed at the next start, for Retry. "Store audio" can be switched off entirely. "Delete all history"
deletes every record, every recording in the audio folder (including ones no record refers to) and every log file
(the logger closes today's file for that moment and then starts a new one); a recording still in progress is kept
and counted.

## Settings

Tabs: **General** (Flow bar mode, autostart, update check, GitHub token for a private fork, dictation cap,
language codes), **API** (DPAPI-encrypted AssemblyAI, OpenAI and Anthropic keys, **Test keys**,
speech model, Anthropic endpoint, cleanup model and fallbacks), **Hotkey** (chord recorder,
which only watches the chord while it has focus; accept injected keys), **Audio** (device picker with live meter,
keep the microphone ready, keep it listening; a chosen microphone that is not connected falls back to the default one), **Style**
(default tone and level, remember changes), **Dictionary**, **App rules**, **History & privacy**. Save writes only
what was changed in the window, so terms, remembered styles and use counts changed meanwhile are kept.

## First run, autostart, updates

- A three-step wizard (AssemblyAI key and test, optional OpenAI and Anthropic keys, microphone meter, hotkey test with a Ctrl+Alt
  alternative) runs on first start or when no AssemblyAI key is configured. The hotkey test only watches the chord:
  nothing is recorded, uploaded, pasted or stored.
- Autostart is on by default. An installed build re-registers a per-user Task Scheduler logon task, "DictationApp
  autostart (<user>)" (launching `DictationApp.exe --minimized`), every time it starts, so after installing once
  the app is simply there in the tray after every sign-in; no terminal, no shortcut. The task starts it as you sign
  in; the Run key it replaces made Windows hold it back 16–31 s, and a press before then did nothing. The task never
  stops the app, also runs on battery, and runs it at normal priority; if Task Scheduler refuses, the Run key is used
  instead. An older version's Run key entry is moved to the task, and uninstalling removes both. Development builds
  only register when the Settings checkbox is saved. If the taskbar is not there yet when the app starts, the hotkey
  works at once and the tray icon appears when the taskbar takes it.
- Updates (installed builds only): the app checks GitHub Releases 45 s after start and then daily, and the
  tray menu's "Check for updates…" checks on demand. A newer release is downloaded straight away (a toast says
  so) and a "Restart to update to x.y.z" entry appears in the tray menu. Choose it to apply immediately, or do
  nothing: the update is applied when the app next exits, so the next launch, including the autostart at
  sign-in, is the new version. Only the program folder is replaced; settings, history, audio and the encrypted
  keys live in `%LOCALAPPDATA%\ThomasWCode\DictationApp` and survive every update and reinstall. The repository is
  public, so the updater needs no token; the optional GitHub token (Settings › General) is only for a private fork.

## Privacy and cost

AssemblyAI receives the audio and selected dictionary terms. Replies selected for local cleanup skip the transcript upload.
While you speak, the app may warm a provider connection without sending the transcript.
Remote cleanup sends the transcript, selected terms, app name, website host if available and any writing hint.
If the first edit fails validation or the request times out, another provider may receive the same text.
The app sends `store: false` with OpenAI requests. Each provider has its own data handling policies.
New History records store the browser host without the URL path or query. Windows protects stored keys with DPAPI.

History estimates transcription from session duration. It uses $0.45 per hour for Pro and both agent modes,
and $0.15 per hour for Universal Streaming. A late billing summary can change the estimate after delivery.

The app uses these USD rates per million tokens for accepted cleanup edits.

| Model | Uncached input | Output |
|---|---|---|
| GPT-6 Luna Fast | $0.20 | $1.00 |
| Claude Haiku 5.5 | $0.10 | $0.50 |

History counts cache reads at 10% of the input rate and cache writes at 125%.
Unrecognised models contribute zero to the estimate. Rejected attempts, key tests and previews can incur separate charges.
Check provider dashboards for actual charges.

## Diagnostics

- Logs in `%LOCALAPPDATA%\ThomasWCode\DictationApp\logs` include stage timings in milliseconds since the press.
  Compare release, audio drain, cleanup, delivery and readiness when investigating delays.
  An empty result logs the frame count and whether a signal exceeded the silence threshold.
- `DictationApp.exe --stream-test file.wav` streams a WAV through a real session and prints every turn.
- `DictationApp.exe --simulate file.wav --delay 5` runs a full dictation with the WAV in place of the microphone.
- `DictationApp.exe --check-updates [--github-token T] [--apply-update]` runs the updater headlessly and
  prints the outcome (exit 0 up to date, 10 update downloaded, 1 error).
- Toasts link to `ms-settings:privacy-microphone` when the microphone is blocked or silent.
