# Manual test checklist

Run on an unlocked Windows 10/11 desktop with a microphone and a valid AssemblyAI key. For every row check:
hold/release works, live text appears on the Flow bar, text is inserted, the previous clipboard content is
restored where the paste can be read back (otherwise the dictation stays on the clipboard and the bar says "also
copied"), and the Start menu stays closed (Ctrl+Win chord). Record the Windows and app versions with the results.

Automated coverage that does not need a desktop: `dotnet test DictationApp.sln` and
`DictationApp.exe --stream-test sample.wav` (real streaming session). `DictationApp.exe --simulate sample.wav --delay 5`
runs the whole pipeline with a WAV in place of the microphone and pastes into whatever has focus after 5 s.

## Version 0.9.0

- [ ] Confirm a fresh installation uses Realtime Agent 3.7 manual.
- [ ] Upgrade a Pro installation. Check that manual is selected. Switch back to Pro, restart and check it stays selected.
- [ ] Upgrade with automatic Agent or Universal Streaming selected. Check the model stays unchanged.
- [ ] In manual mode, finish a short phrase before any partial text appears. Check the complete ending in History.
- [ ] Pause for ten seconds, add another word and stop. Check that the last word survives or the recording awaits Retry.
- [ ] Check “Send 45 boxes— no, 54 boxes” and “Send 45 boxes. No. 54 boxes.” An accepted correction keeps 54.
- [ ] Say “bullet point two cables, bullet point one charger”. Check for `- 2 cables` and `- 1 charger`.
- [ ] Save `processTabPanels.test.ts`. Check “process tab panels dot test dot t s” and `process-tab-panels.test.ts` restore its spelling.
- [ ] Check “Whisper Flow”, “p n p m build” and “p n p m dev” become `Wispr Flow`, `pnpm build` and `pnpm dev`.
- [ ] In a test profile with over 100 terms, star a rare filename. Check its spoken form restores the saved spelling.
- [ ] Repeat with an unstarred filename matching the active window title. Check for the exact spelling in History.
- [ ] Restore the original speech model and remove the test terms.

## Version 0.8.1

- [ ] With cleanup set to None, a tone edit can retain both parts of a spoken correction.

Use a scratch document and invented phrases. Keep profiles, logs and recordings private.
The profiles contain plain text. Live transcription and model previews can incur charges.

| Case | Expected | Result |
|---|---|---|
| Upgrade from Haiku alone with the default endpoint | Settings › API lists `gpt-6-luna` first and `claude-haiku-5-5` second. A custom model list survives upgrade. | |
| Use **Test keys** with the default models | Each available provider gets a separate result. A missing or rejected key leaves the other provider available. | |
| Request a Formal edit with only one cleanup provider available | History shows that provider’s model after an accepted edit. | |
| Dictate “Use the smaller room on Tuesday. Sorry, I mean the larger room on Tuesday. Keep the smaller room on Wednesday.” | An accepted correction retains the larger room on Tuesday and the smaller one on Wednesday. | |
| Start a second recording during cleanup of the first | The bar follows the second recording. Both texts arrive in order. | |
| Press Escape during that second recording | Only the second recording is discarded. | |
| Move focus to a different host with a different style while cleaning | A toast asks you to review the copied text. No automatic paste occurs. | |
| Copy fresh text before the first paste restores the clipboard | The newer copy survives. Repeat with an unreadable field. | |
| Paste over a clipboard containing formatted text or an image | After a verified paste, the previous supported formats are available again. | |
| Select the real-time agent in automatic and manual modes | Check the first and last words in each mode. Compare release and delivery times in logs. | |
| Preview a Casual WhatsApp rule with “By the way” | The default preview uses “btw”. Turning off Acronyms keeps the phrase. | |
| Give a browser process and a matching host different corrections for the same phrase | The host correction wins. Unset fields inherit the process settings. | |
| Dictate “Thanks!” with Light, Neutral and Fast replies | A confirmed simple reply needs no cleanup model. Check that no failure badge appears. | |
| Dictate “First, buy milk. Second, get bread.” after a heading | Both items appear on separate lines below the heading. | |
| Dictate “Send 45 boxes. Actually, make that 54 boxes.” | Check that any accepted rewrite retains the correction. | |
| Tick Replace in Correct last dictation and save while Settings is open | The saved pair survives Save. Edit it and then delete it in Dictionary. | |
| Exchange a profile with Android using invented terms and hints | Stars merge and matching pairs and host rules update. Incompatible targets are skipped. The file contains no keys or history. | |
| Import a malformed pair | The existing terms and rules remain unchanged. | |
| Clean again with no saved audio, then Copy preview | Only the preview is copied. The saved transcript and insertion stay unchanged. | |
| Change selection during Clean again | The previous result never appears under the newly selected record. | |

## Insertion targets

| Target | Expected | Result |
|---|---|---|
| Notepad (Win11) | UIA reports Edit/Document; text pasted at caret | |
| Word, Outlook desktop (new + classic) | Rich paste OK; default tone chip (Formal only if you added an app rule) | |
| Chrome/Edge Gmail compose | A `mail.google.com` rule applies if configured. The session start log only identifies the rule kind. | |
| Chrome/Edge: plain textarea | Inserted | |
| Claude desktop app and claude.ai (TipTap): dictate into the empty prompt box, send, dictate again | No leading space either time (the log says `Spacing in ...: basis=Caret tail=none space=False`); a second dictation into the same box is joined with one space | |
| Claude prompt box: Shift+Enter for a new line, then dictate | No space at the start of the new line | |
| ChatGPT and a Quill editor (Gemini, Slack in Chrome), empty box | No leading space | |
| Claude app: start a new chat (empty box on the home screen), dictate | No leading space | |
| A form field right after a label on the same line (e.g. "Name: [box]"), empty or with the caret at its start | No leading space | |
| Chromium caret reads, automated | `dotnet test tests/DictationApp.Windows.Tests --filter Category=Interactive` passes (opens an offscreen Chrome or Edge window for about a minute) | |
| Chrome/Edge: address bar (omnibox) | Inserted into omnibox | |
| Teams, Slack, WhatsApp desktop | Electron; default tone chip (Casual only if you added an app rule) | |
| VS Code | Level None (no LLM call, see log) | |
| Windows Terminal, PowerShell console | Caret fallback / allowlist; inserted | |
| Elevated Notepad (Run as administrator) | Toast "Target is elevated, text copied"; clipboard holds text | |
| Desktop / Explorer with no edit focus | Toast "No text box has focus, text copied" | |
| Chrome/Edge page with no field focused | Paste goes nowhere; bar shows "also copied"; clipboard holds the text | |
| Switch to another window during "Inserting" (e.g. a temporary delay build) | No paste into the wrong place: pasted into the new foreground or copied with a toast naming the app | |
| Target window closed during "Cleaning up" | Toast "... was closed, text copied"; record CopiedOnly | |

## Hotkey edge cases

| Case | Expected | Result |
|---|---|---|
| Tap chord < 300 ms | Cancelled after the 400 ms double-tap window; no history record; log shows "Short tap" | |
| Tap chord while the window lookup is slow (a heavy browser page) | Still a tap: cancelled, not a "Nothing heard" dictation | |
| Win+E while app running | Explorer opens; no dictation | |
| Win alone | Start menu opens | |
| Win+Ctrl+Left during dictation | Virtual desktop does NOT switch; tone chip changes | |
| Esc during dictation (held or hands-free) | Bar shows "Discarded"; nothing inserted or stored | |
| Esc right after releasing (while "Finishing"/"Cleaning up") | Ignored by DictationApp (reaches the app); the dictation is inserted | |
| Esc after the time cap ended a hands-free dictation | Ignored; the dictation is inserted | |
| Custom chord (e.g. Ctrl+Alt, F8, CapsLock) | Works after Save | |
| Double-tap toggle mode | Tap twice starts (words spoken right after the second tap are kept), tap once stops | |
| Tray "Start dictation" | Runs hands-free: Esc discards, the chord or "Stop dictation" stops | |
| 5-minute dictation | Many turns concatenated in order; nothing lost at release | |
| Chord pressed again mid-dictation | Bar flashes; ignored; log says "Hotkey press ignored" | |
| Tab while holding, let go within 2 s | Bar shows →\| and "Let go to shorten"; the inserted text is shortened; History marks it | |
| Tab while holding, let go after 2 s | The hint goes after 2 s; the text is not shortened; Tab never reaches the app | |
| Tab on a quick press (under 300 ms) | Shortened, not cancelled as a tap | |
| "Keep the microphone listening" on, dictate after 10 s idle | The first word is kept; Windows shows the microphone in use | |
| Same, another app records meanwhile (Voice Recorder) | Both record | |
| Same, an hour after the last dictation | The microphone indicator goes; the next dictation still starts | |
| Pause hotkey (tray) | Chord does nothing until unpaused | |
| First-run wizard hotkey step | "Detected!" then "It works. Nothing was recorded."; no history record, no clipboard change | |
| Settings chord recorder | Pressing the current chord in the box records it and starts no dictation | |
| Quit from the tray during a hands-free dictation | No "Dictation limit" toast; History shows a Failed "Interrupted" record with audio; Retry works | |
| End the process (Task Manager) during a dictation, then start the app | Within ~15 s a "Dictation recovered" toast; History shows it as Failed; Retry works | |

## Flow bar

| Case | Expected | Result |
|---|---|---|
| Bar never steals focus | Caret stays in target while bar visible | |
| First press after start-up | The bar is on screen as the chord goes down (log: "Flow bar on screen … ms after the press") | |
| Level bars, quiet and loud speech | The five bars move with the voice and reach most of the height for both | |
| Click tone/level chip with mouse | Chip highlights; applies to this dictation only | |
| "cleanup skipped" badge | Shown when remote cleanup fails. Local commands and writing rules still apply. | |
| "Nothing heard" badge | Silent dictation; no history record, no WAV left behind | |
| Multi-monitor | Bar appears on the monitor of the target window | |

## History and audio

| Case | Expected | Result |
|---|---|---|
| Every dictation listed with playable WAV | Play/Stop works | |
| Search | Prefix search over raw and inserted text | |
| Re-insert | Pastes into the window that gets focus after History minimises; no stray leading space in an empty field | |
| Copy a dictation that was added after existing text, paste it into an empty box | No leading space (History itself still shows the joining space it was inserted with) | |
| Re-insert with no text box focused | Toast "No text box has focus, text copied"; History status says so | |
| Retry on a Failed record of ~30 s | Takes about 30 s; the full text (compare with Play) is copied; status CopiedOnly | |
| Press the hotkey while that Retry runs (History window closed or open) | The bar flashes busy; no dictation starts; the Retry finishes | |
| Delete a record while its Retry runs, or Delete all history in Settings | The Retry stops: no "Retry complete" toast and nothing copied; a new dictation starts normally | |
| Retry with Wi-Fi off halfway | Toast "Retry failed"; record keeps its earlier words and stays retryable | |
| Undo AI edit | Raw transcript copied; record marked | |
| Retention 24 h / 14 d / forever | Old records and WAVs purged hourly and at startup | |
| "Store audio" off | No WAV written; Play disabled | |
| Delete all history (first copy an extra WAV into the audio folder, and play one in History) | Records, every WAV (the extra one too) and the log files gone; a new log file for today appears at the next dictation and keeps growing; status counts what was removed | |
| Correct last dictation from Settings › Dictionary, then Save Settings | The new starred terms are still there afterwards | |

## Network, privacy, install

| Case | Expected | Result |
|---|---|---|
| Wi-Fi off before dictation | Toast "Network error, saved to history"; WAV kept; Retry later works | |
| Wi-Fi off mid-dictation | Same; partial transcript kept | |
| Mic blocked in Settings > Privacy | Toast with link to ms-settings:privacy-microphone | |
| Mic muted / silent | Toast "No sound from microphone" after 2 s | |
| Fresh install (Setup.exe) | Installs to %LOCALAPPDATA%, first-run wizard shown | |
| Autostart on | Task "DictationApp autostart (<user>)" present, no Run key entry; app is in the tray as soon as you sign in | |
| Restart the PC and sign in | No "could not start" box; the tray icon is there once the taskbar is; the log says "Tray icon created" | |
| App priority | Task Manager › Details: DictationApp at Normal priority, no Efficiency mode leaf | |
| v+1 release | Update downloaded; applied on restart | |
| Uninstall | Logon task and Run key entry removed | |
