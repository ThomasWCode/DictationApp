using System.Diagnostics;
using System.Threading.Channels;
using DictationApp.Core.Abstractions;
using DictationApp.Core.Audio;
using DictationApp.Core.Cleanup;
using DictationApp.Core.Dictionary;
using DictationApp.Core.History;
using DictationApp.Core.Insertion;
using DictationApp.Core.Rules;
using DictationApp.Core.Settings;
using DictationApp.Core.Transcription;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DictationApp.Core.Session;

/// <summary>
/// Hosted service that owns the dictation state machine and runs one <see cref="DictationSession"/> at a
/// time. Hotkey events arrive on arbitrary threads and are funnelled through a single-reader channel so
/// every decision is made sequentially. Audio frames flow through a second channel to the socket sender.
/// </summary>
public sealed class DictationOrchestrator : BackgroundService
{
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan HandshakeCap = TimeSpan.FromSeconds(2.5);
    public static readonly TimeSpan SilentMicWarningAfter = TimeSpan.FromSeconds(2);
    public const string MicrophonePrivacyUri = "ms-settings:privacy-microphone";

    /// <summary>
    /// Replay pace for Retry: real time. AssemblyAI processes streamed audio at about 1.25x real time at most and then
    /// ends the session with a short handshake, so the old 4x replay left the end of any recording longer than a few
    /// seconds unprocessed and the retry came back silently cut off (and a recording over ~7 minutes could overflow
    /// the server's 5-minute buffer). A retry therefore takes about as long as the recording.
    /// </summary>
    public const double RetryReplaySpeed = 1.0;

    /// <summary>A window lookup normally takes tens of milliseconds; one that takes this long (a hung app) is given up.</summary>
    public static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Failure reason of a dictation that was still running when the app closed.</summary>
    public const string InterruptedReason = "Interrupted: DictationApp was closed during the dictation";

    /// <summary>Failure reason of a dictation saved for a retry because the network let it down.</summary>
    public const string OfflineReason = "Offline: ";

    /// <summary>An automatic retry copies its text only within this long of the dictation's end; later it goes to History alone.</summary>
    public static readonly TimeSpan AutoCopyWindow = TimeSpan.FromSeconds(90);

    /// <summary>After the user finishes, how long a stream that is down may take to come back before the dictation is saved for a retry.</summary>
    public static readonly TimeSpan ReleaseReconnectGrace = TimeSpan.FromSeconds(3);

    /// <summary>Reconnection delays: from this, doubling up to <see cref="ReconnectMaxDelay"/>.</summary>
    public static readonly TimeSpan ReconnectFirstDelay = TimeSpan.FromMilliseconds(500);

    public static readonly TimeSpan ReconnectMaxDelay = TimeSpan.FromSeconds(4);

    /// <summary>Audio a connection may still have to process when the dictation finishes without the summary being checked.</summary>
    public const long BacklogToleranceMs = 1500;

    /// <summary>The most audio kept for sending again after a reconnection (about 9.6 MB).</summary>
    public static readonly TimeSpan MaxKeptAudio = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Silence before AssemblyAI may end a turn at terminal punctuation. Its default (100 ms) suits voice agents:
    /// a pause to think mid-sentence became a full stop and a new capitalised sentence. Dictation needs no early
    /// turn ends, because releasing the hotkey force-ends the last turn at once.
    /// </summary>
    public const int DictationMinTurnSilenceMs = 1000;

    /// <summary>Silence after which a turn ends even without terminal punctuation (default 1000 ms).</summary>
    public const int DictationMaxTurnSilenceMs = 3600;

    private readonly IHotkeyService _hotkeys;
    private readonly IAudioCaptureFactory _captures;
    private readonly IAudioSinkFactory _sinks;
    private readonly IStreamingTranscriberFactory _transcribers;
    private readonly IForegroundContextProvider _foreground;
    private readonly ITextInserter _inserter;
    private readonly IClipboard _clipboard;
    private readonly INotifier _notifier;
    private readonly ITextPostProcessor _postProcessor;
    private readonly IHistoryRepository _history;
    private readonly ISettingsStore _settings;
    private readonly DictationStatusHub _hub;
    private readonly InsertionTextFormatter _formatter;
    private readonly AppPaths _paths;
    private readonly TimeProvider _time;
    private readonly ILogger<DictationOrchestrator> _logger;
    private volatile DictationStateMachine _machine;
    private Task _finishing = Task.CompletedTask;
    private readonly Channel<ControlEvent> _events = Channel.CreateUnbounded<ControlEvent>(new UnboundedChannelOptions { SingleReader = true });
    private readonly SemaphoreSlim _replayGate = new(1, 1);
    private readonly HashSet<string> _reportedCleanupProblems = [];

    /// <summary>One for the microphone, so each dictation's bars start from the speaking level the last one learned.</summary>
    private readonly LevelMeter _levels = new();

    // Clipboard writers take turns (a paste with its snapshot and restore, Re-insert, a Retry's copy), so one can never
    // restore the clipboard over another's text.
    private readonly SemaphoreSlim _clipboardGate = new(1, 1);

    // A dictation and a Retry both stream to AssemblyAI and end on the clipboard: one at a time. A press during a
    // retry flashes busy, and a retry during a dictation is refused. Guards _session's start and _retrying.
    private readonly object _startLock = new();
    private bool _retrying;
    private CancellationTokenSource? _retryCancel; // the running Retry's, so deleting its record can stop it
    private long _retryRecordId;
    private DictationSession? _session;
    private Task? _sessionTask;
    private readonly IRetryScheduler _retries;
    private readonly TimeSpan _connectTimeout;
    private readonly TimeSpan _releaseGrace;

    // Until when new streaming connections are refused, as if offline (SimulateNetworkOutage).
    private DateTimeOffset _simulatedOutageUntil;

    public DictationOrchestrator(
        IHotkeyService hotkeys,
        IAudioCaptureFactory captures,
        IAudioSinkFactory sinks,
        IStreamingTranscriberFactory transcribers,
        IForegroundContextProvider foreground,
        ITextInserter inserter,
        IClipboard clipboard,
        INotifier notifier,
        ITextPostProcessor postProcessor,
        IHistoryRepository history,
        ISettingsStore settings,
        DictationStatusHub hub,
        InsertionTextFormatter formatter,
        AppPaths paths,
        ILogger<DictationOrchestrator> logger,
        TimeProvider? time = null,
        DictationStateMachine? machine = null,
        IRetryScheduler? retries = null,
        TimeSpan? connectTimeout = null,
        TimeSpan? releaseGrace = null)
    {
        _retries = retries ?? new RetryQueue();
        _connectTimeout = connectTimeout ?? ConnectTimeout;
        _releaseGrace = releaseGrace ?? ReleaseReconnectGrace;
        _hotkeys = hotkeys;
        _captures = captures;
        _sinks = sinks;
        _transcribers = transcribers;
        _foreground = foreground;
        _inserter = inserter;
        _clipboard = clipboard;
        _notifier = notifier;
        _postProcessor = postProcessor;
        _history = history;
        _settings = settings;
        _hub = hub;
        _formatter = formatter;
        _paths = paths;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _machine = Watch(machine ?? new DictationStateMachine());
    }

    private DictationStateMachine Watch(DictationStateMachine machine)
    {
        machine.ChordDownIgnored += () => _hub.Flash();
        machine.Transitioned += t => _logger.LogDebug("State {From} --{Trigger}--> {To}", t.From, t.Trigger, t.To);
        return machine;
    }

    public DictationState State => _machine.State;

    /// <summary>Exposed for tests and the tray: the task running the current session, if any.</summary>
    public Task? CurrentSessionTask => _sessionTask;

    /// <summary>Programmatic chord press (tray menu, tests).</summary>
    public void SimulateChordDown() => _events.Writer.TryWrite(new ControlEvent(ControlKind.ChordDown));

    /// <summary>Programmatic release (tests); always a hold. The tray stops through the hotkey service.</summary>
    public void SimulateChordUp() => _events.Writer.TryWrite(new ControlEvent(ControlKind.ChordUp, Release: ChordRelease.Hold));

    public void SimulateEscape() => _events.Writer.TryWrite(new ControlEvent(ControlKind.Escape));

    /// <summary>
    /// Runs a full dictation (context capture, streaming, cleanup, insertion) with a WAV file standing in
    /// for the microphone. The session releases itself when the file ends. Used by <c>--simulate</c>.
    /// </summary>
    public void SimulateDictationFromWav(string wavPath) => _events.Writer.TryWrite(new ControlEvent(ControlKind.SimulatedStart, WavPath: wavPath));

    /// <summary>
    /// Re-streams a stored WAV through the transcriber (at <see cref="RetryReplaySpeed"/>), cleans it up and copies the
    /// result to the clipboard. Used by "Retry" in History for Failed/Pending records. A retry whose streaming session
    /// ended without its Termination summary may be missing its end, so it counts as failed: the record keeps its
    /// earlier words and stays retryable.
    /// </summary>
    public async Task<bool> RetryAsync(long recordId, CancellationToken ct) =>
        await RetryRecordAsync(recordId, automatic: false, ct).ConfigureAwait(false) == RetryResult.Done;

    private async Task<RetryResult> RetryRecordAsync(long recordId, bool automatic, CancellationToken ct)
    {
        var record = await _history.GetAsync(recordId, ct).ConfigureAwait(false);

        // Already transcribed (Retry in History got there first): the automatic retry must not copy and bill it again.
        if (automatic && record is not null && record.Status != RecordStatus.Failed)
        {
            return RetryResult.GiveUp;
        }

        if (record is null || string.IsNullOrEmpty(record.AudioPath) || !File.Exists(record.AudioPath))
        {
            if (!automatic)
            {
                _notifier.Toast("Retry", "No audio is stored for this dictation.", ToastKind.Warning);
            }

            return RetryResult.GiveUp;
        }

        using var retryCancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        string? busy = null;
        lock (_startLock)
        {
            if (_retrying)
            {
                busy = "A retry is already running.";
            }
            else if (!_finishing.IsCompleted || !_machine.IsIdle || _session is not null)
            {
                busy = "Finish the current dictation first.";
            }
            else
            {
                _retrying = true; // until this retry ends; closing History does not end it
                // Registered with the reservation: CancelRetry (the record is being deleted) stops the retry however soon
                // after the start it comes.
                _retryCancel = retryCancel;
                _retryRecordId = recordId;
            }
        }

        if (busy is not null)
        {
            if (!automatic)
            {
                _notifier.Toast("Retry", busy, ToastKind.Warning);
            }

            return RetryResult.TryLater;
        }

        var token = retryCancel.Token;
        try
        {
            var settings = _settings.Current;
            var transcript = await TranscribeWavAsync(record.AudioPath, RetryReplaySpeed, null, token, TermContext(record, record.RawTranscript)).ConfigureAwait(false);
            record.CostEstimate = (record.CostEstimate ?? 0m) + CostEstimator.SttCost(settings.SpeechModel, BilledDuration(transcript.Termination, transcript.WallClock));
            record.UpdatedAt = _time.GetUtcNow();
            if (transcript.Termination is null)
            {
                _logger.LogWarning("Retry of record {Id} ended without a Termination summary; keeping the earlier transcript", recordId);
                record.FailureReason = (automatic ? OfflineReason : string.Empty) + "retry: the transcription did not finish";
                await _history.UpdateAsync(record, token).ConfigureAwait(false);
                if (!automatic)
                {
                    _notifier.Toast("Retry failed", "The transcription did not finish. The recording is kept; try Retry again.", ToastKind.Warning);
                }

                return RetryResult.TryLater;
            }

            if (string.IsNullOrWhiteSpace(transcript.Text))
            {
                record.FailureReason = "retry: nothing heard";
                await _history.UpdateAsync(record, token).ConfigureAwait(false);
                _notifier.Toast(automatic ? "Saved dictation" : "Retry", "Nothing was heard in the recording.", ToastKind.Warning);
                return RetryResult.GiveUp;
            }

            var request = WritingOptions.For(record).Request(record, settings, CleanupTerms(settings, record, transcript.Text),
                transcript.PauseMarkedText, record.Shortened) with { IsEnglish = transcript.IsEnglish };
            var result = await _postProcessor.ProcessAsync(transcript.Text, request, token).ConfigureAwait(false);
            ReportCleanupProblem(result);

            // An automatic retry takes over the clipboard only soon after the dictation: later, the user has moved on and
            // the text waits in History instead.
            var copy = !automatic || _time.GetUtcNow() - (record.CreatedAt + TimeSpan.FromMilliseconds(record.DurationMs)) <= AutoCopyWindow;
            if (copy)
            {
                await _clipboardGate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    await _clipboard.SetTextAsync(result.Text, token).ConfigureAwait(false);
                }
                finally
                {
                    _clipboardGate.Release();
                }
            }

            record.RawTranscript = transcript.Text;
            record.CleanedText = result.Applied ? result.Text : string.Empty;
            record.InsertedText = result.Text;
            record.LlmModel = result.Model;
            record.Status = copy ? RecordStatus.CopiedOnly : RecordStatus.Transcribed;
            record.FailureReason = result.Applied ? null : result.FailureReason;
            record.UpdatedAt = _time.GetUtcNow();
            record.CostEstimate += CostEstimator.LlmCost(result.Model, result.PromptTokens, result.CompletionTokens, result.CacheReadTokens, result.CacheWriteTokens);
            // The recording was kept only so it could be transcribed: with "Store audio" off it goes now that it has been.
            var audio = record.AudioPath;
            var dropAudio = !settings.StoreAudio;
            if (dropAudio)
            {
                record.AudioPath = null;
            }

            await _history.UpdateAsync(record, token).ConfigureAwait(false);
            if (dropAudio)
            {
                try
                {
                    File.Delete(audio);
                }
                catch (IOException)
                {
                    // The orphan sweep takes it later.
                }
            }

            if (automatic)
            {
                _notifier.Toast("Saved dictation transcribed", copy ? "The dictation recorded while offline is on the clipboard." : "The dictation recorded while offline is in History.", ToastKind.Success);
            }
            else
            {
                _notifier.Toast("Retry complete", "Text copied to the clipboard.", ToastKind.Success);
            }

            return RetryResult.Done;
        }
        catch (OperationCanceledException) when (retryCancel.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            _logger.LogInformation("Retry of record {Id} stopped: the dictation is being deleted", recordId);
            return RetryResult.GiveUp;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Retry of record {Id} failed", recordId);
            record.FailureReason = (automatic ? OfflineReason : string.Empty) + "retry: " + ex.Message;
            await _history.UpdateAsync(record, CancellationToken.None).ConfigureAwait(false);
            if (!automatic)
            {
                _notifier.Toast("Retry failed", ex.Message, ToastKind.Error);
            }

            var network = ex is System.Net.WebSockets.WebSocketException or TimeoutException or System.Net.Http.HttpRequestException or System.Net.Sockets.SocketException or IOException || ex.InnerException is System.Net.Sockets.SocketException;
            return network ? RetryResult.TryLater : RetryResult.GiveUp;
        }
        finally
        {
            lock (_startLock)
            {
                _retrying = false;
                _retryCancel = null;
            }
        }
    }

    /// <summary>
    /// Stops a running Retry of <paramref name="recordId"/> (any Retry when null) before its record or recording is deleted:
    /// otherwise it would keep streaming the deleted audio and then put the deleted dictation on the clipboard.
    /// </summary>
    public void CancelRetry(long? recordId = null)
    {
        CancellationTokenSource? cancel;
        lock (_startLock)
        {
            cancel = _retrying && (recordId is null || recordId == _retryRecordId) ? _retryCancel : null;
        }

        try
        {
            cancel?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The retry finished meanwhile.
        }
    }

    /// <summary>Streams a WAV file through a fresh transcriber session. Used by retry and <c>--stream-test</c>.</summary>
    public async Task<WavTranscription> TranscribeWavAsync(string wavPath, double speed, Action<TurnMessage>? onTurn, CancellationToken ct, string? termContext = null)
    {
        await _replayGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var settings = _settings.Current;
            var assembler = new TranscriptAssembler();
            using var capture = _captures.CreateWavReplay(wavPath, speed);
            await using var transcriber = _transcribers.Create();
            var frames = Channel.CreateUnbounded<AudioFrame>(new UnboundedChannelOptions { SingleReader = true });
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            long bytes = 0;
            capture.FrameCaptured += f =>
            {
                Interlocked.Add(ref bytes, f.Pcm16.Length);
                frames.Writer.TryWrite(new AudioFrame(f.Pcm16.ToArray(), f.Peak, f.Position));
            };
            capture.Completed += () => { frames.Writer.TryComplete(); done.TrySetResult(); };
            capture.Faulted += ex => { frames.Writer.TryComplete(ex); done.TrySetException(ex); };
            transcriber.TurnReceived += t =>
            {
                assembler.Ingest(t);
                onTurn?.Invoke(t);
            };
            transcriber.Faulted += ex => done.TrySetException(ex);

            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(ConnectTimeout + TimeSpan.FromSeconds(2));
            var options = BuildSessionOptions(settings, termContext);
            var sw = Stopwatch.StartNew();
            try
            {
                await transcriber.ConnectAsync(options, connectCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // A failure Retry reports, as in a dictation; left as a cancellation it escaped Retry's handlers.
                throw new TimeoutException("Connection timed out");
            }

            capture.Start();
            var sender = SendFramesAsync(frames.Reader, transcriber, ct);
            await done.Task.WaitAsync(ct).ConfigureAwait(false);
            await sender.ConfigureAwait(false);
            var termination = await transcriber.ShutdownAsync(HandshakeCap, ct).ConfigureAwait(false);
            var duration = TimeSpan.FromSeconds((double)Interlocked.Read(ref bytes) / (AudioFrame.SampleRate * 2));
            return new WavTranscription(assembler.FinalText, duration, transcriber.ConnectLatency, termination, sw.Elapsed, assembler.PauseMarkedText, assembler.IsEnglish);
        }
        finally
        {
            _replayGate.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        ApplyHotkeySettings(_settings.Current);
        _settings.Changed += OnSettingsChanged;
        _hotkeys.ChordDown += OnChordDown;
        _hotkeys.ChordUp += OnChordUp;
        _hotkeys.EscapePressed += OnEscape;
        _hotkeys.ArrowPressed += OnArrow;
        _hotkeys.ShortenPressed += OnShortenPressed;
        _hotkeys.KeyTyped += OnKeyTyped;
        _hub.ToneOverrideRequested += OnToneOverride;
        _hub.LevelOverrideRequested += OnLevelOverride;
        _hub.Publish(DictationStatus.Idle with { Tone = _settings.Current.DefaultTone, CleanupLevel = _settings.Current.DefaultCleanupLevel, HotkeyEnabled = _hotkeys.Enabled });

        try
        {
            await _history.InitialiseAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "History database could not be initialised; dictations will not be recorded");
        }

        try
        {
            await foreach (var ev in _events.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    Dispatch(ev, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "Unhandled error dispatching {Event}", ev.Kind);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _settings.Changed -= OnSettingsChanged;
            _hotkeys.ChordDown -= OnChordDown;
            _hotkeys.ChordUp -= OnChordUp;
            _hotkeys.EscapePressed -= OnEscape;
            _hotkeys.ArrowPressed -= OnArrow;
            _hotkeys.ShortenPressed -= OnShortenPressed;
            _hotkeys.KeyTyped -= OnKeyTyped;
            _hub.ToneOverrideRequested -= OnToneOverride;
            _hub.LevelOverrideRequested -= OnLevelOverride;

            // Closing the app is not a discard: the running session sees the cancelled token and keeps what it has
            // (a Failed record with its audio and the words heard, for Retry after the restart).
            if (_sessionTask is { } t)
            {
                try
                {
                    await Task.WhenAll(t, _finishing).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Shutting down; best effort.
                }
            }
        }
    }

    private bool CanOverlap() => _finishing.IsCompleted && _sessionTask is { IsCompleted: false } &&
        _session is { SimulatedWavPath: null, RecordingEnded.IsCompleted: true } &&
        _machine.State is DictationState.Finalising or DictationState.PostProcessing or DictationState.Inserting;

    private void Dispatch(ControlEvent ev, CancellationToken ct)
    {
        switch (ev.Kind)
        {
            case ControlKind.ChordDown:
                lock (_startLock)
                {
                    if (_retrying)
                    {
                        _logger.LogInformation("Hotkey press ignored: a retry is streaming");
                        _hub.Flash(); // a Retry is streaming (see _startLock)
                    }
                    else if (_machine.IsIdle || _session is { ReleasedAsTap: true } || CanOverlap())
                    {
                        // A press that arrives while the previous session is being torn down (socket abort, WAV discard),
                        // or while a tap is still being cancelled, chains behind it instead of flashing "busy".
                        var previous = _sessionTask;
                        // Only the microphone owner may publish. A second recording can start as soon as
                        // capture stops, but its text waits for the first delivery and clipboard restore.
                        if (CanOverlap())
                        {
                            _finishing = previous!;
                            previous = null;
                        }
                        else if (_session is { BillingOnly: true })
                        {
                            previous = null;
                        }

                        if (_sessionTask is not null)
                        {
                            _machine = Watch(new DictationStateMachine());
                        }

                        var session = new DictationSession(_time.GetUtcNow(), _machine, _finishing);
                        _session = session;
                        _sessionTask = Task.Run(async () =>
                        {
                            if (previous is { IsCompleted: false })
                            {
                                try
                                {
                                    await previous.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                                }
                                catch (Exception)
                                {
                                    // Previous session is stuck or faulted; start anyway.
                                }
                            }

                            await RunSessionAsync(session, ct).ConfigureAwait(false);
                        }, CancellationToken.None);
                    }
                    else
                    {
                        // Logged so a press that "did nothing" can be told apart from one the hook never saw.
                        _logger.LogInformation("Hotkey press ignored: busy ({State})", _machine.State);
                        _machine.Fire(DictationTrigger.ChordDown); // ignored + flash
                    }
                }

                break;
            case ControlKind.SimulatedStart:
                lock (_startLock)
                {
                    if (!_retrying && _machine.IsIdle && (_sessionTask is null || _sessionTask.IsCompleted) && ev.WavPath is not null)
                    {
                        var simulated = new DictationSession(_time.GetUtcNow(), _machine, _finishing) { SimulatedWavPath = ev.WavPath };
                        _session = simulated;
                        _sessionTask = Task.Run(() => RunSessionAsync(simulated, ct), CancellationToken.None);
                    }
                }

                break;
            case ControlKind.ChordUp:
                _session?.Release(ev.Release == ChordRelease.Tap, ev.Release == ChordRelease.Shorten);
                break;
            case ControlKind.Escape:
                _session?.Escape();
                break;
            case ControlKind.ShortenPressed:
                if (_session is { } sh && _machine.State is DictationState.Arming or DictationState.Recording)
                {
                    // The bar says that letting go now shortens, for as long as the hotkey service would count it so.
                    var until = _time.GetUtcNow() + HotkeyTiming.ShortenWindow;
                    sh.ShortenHintUntil = until;
                    PublishSession(sh, _machine.State, null);
                    _ = ClearShortenHintAsync(sh, until);
                }

                break;
            case ControlKind.Arrow:
                if (_session is { } s && _machine.State is DictationState.Arming or DictationState.Recording)
                {
                    bool remember;
                    lock (s.StyleLock)
                    {
                        switch (ev.Arrow)
                        {
                            case ArrowDirection.Left:
                                s.Tone = s.Tone.Previous();
                                break;
                            case ArrowDirection.Right:
                                s.Tone = s.Tone.Next();
                                break;
                            case ArrowDirection.Up:
                                s.Level = s.Level.Next();
                                break;
                            case ArrowDirection.Down:
                                s.Level = s.Level.Previous();
                                break;
                        }

                        var toneKey = ev.Arrow is ArrowDirection.Left or ArrowDirection.Right;
                        remember = CanRememberStyleNow(s, tone: toneKey, level: !toneKey);
                    }

                    PublishSession(s, _machine.State, null);
                    if (remember)
                    {
                        RememberStyle(s);
                    }
                }

                break;
            case ControlKind.ToneOverride:
                if (_session is { } ts && ev.Tone is { } tone)
                {
                    bool remember;
                    lock (ts.StyleLock)
                    {
                        ts.Tone = tone;
                        remember = CanRememberStyleNow(ts, tone: true, level: false);
                    }

                    PublishSession(ts, _machine.State, null);
                    if (remember)
                    {
                        RememberStyle(ts);
                    }
                }

                break;
            case ControlKind.LevelOverride:
                if (_session is { } ls && ev.Level is { } level)
                {
                    bool remember;
                    lock (ls.StyleLock)
                    {
                        ls.Level = level;
                        remember = CanRememberStyleNow(ls, tone: false, level: true);
                    }

                    PublishSession(ls, _machine.State, null);
                    if (remember)
                    {
                        RememberStyle(ls);
                    }
                }

                break;
        }
    }

    private async Task RunSessionAsync(DictationSession session, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || session.Machine.Fire(DictationTrigger.ChordDown) != DictationState.Arming)
        {
            // The app is closing, or a chained press found the previous session still running after the wait.
            if (ReferenceEquals(_session, session))
            {
                _session = null;
            }

            return;
        }

        var settings = _settings.Current;
        IAudioCapture? capture = null;
        IAudioSink? sink = null;
        var record = new DictationRecord { CreatedAt = session.StartedAt, UpdatedAt = session.StartedAt, Status = RecordStatus.Pending };
        using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task<StreamEnd>? stream = null;
        try
        {
            // The press is answered before anything that can fail: the hotkey service takes an Idle for this dictation's
            // end only once it has answered, so a microphone that cannot open would otherwise leave a tap or a double tap
            // latched (the next press then swallowed as a "stop").
            session.Tone = settings.DefaultTone;
            session.Level = settings.DefaultCleanupLevel;
            PublishSession(session, DictationState.Arming, "Listening");

            // 1. Microphone first: anything said before it starts is lost. Frames buffer in the channel until the
            // socket is ready, and nothing here moves focus, so the window lookup below still sees the target. The
            // recording is always written to a file, whatever the network does: with "Store audio" off it is deleted once
            // the dictation is safely in, and kept until then so a dictation the network let down can be transcribed again.
            sink = _sinks.Create(_paths.NewAudioPath(session.StartedAt));

            capture = session.SimulatedWavPath is null
                ? _captures.CreateMicrophone(settings.MicrophoneDeviceId)
                : _captures.CreateWavReplay(session.SimulatedWavPath, 1.0);
            if (session.SimulatedWavPath is not null)
            {
                capture.Completed += () => session.Release();
            }

            var activeSink = sink;
            capture.FrameCaptured += frame =>
            {
                var copy = new AudioFrame(frame.Pcm16.ToArray(), frame.Peak, frame.Position);
                activeSink.Write(copy.Pcm16.Span);
                session.Frames.Writer.TryWrite(copy);
                session.OnFrame(copy);
                session.LastLevel = _levels.Add(copy.Peak);
                if (Publishes(session))
                {
                    _hub.Update(s => s with { Level = session.LastLevel });
                }
            };
            capture.Faulted += session.Fault;
            capture.Start();
            session.Mark("mic");

            // The cleanup's connection (and, the first time, its client) is made ready while the user speaks, so the
            // call after the release does not pay for it.
            _ = _postProcessor.WarmUpAsync(CancellationToken.None);

            // 2. The stream to AssemblyAI: it connects (its ~0.8 s TLS and session setup overlaps the window lookup below)
            // and reconnects whenever the connection cannot be made or drops, while the microphone keeps recording. A
            // network problem never ends the recording; it is told when the user finishes (see StreamAsync).
            stream = StreamAsync(session, settings, streamCts.Token);

            // 3. Where the user is: target window, editability, browser URL and app rule (tone and level). The lookup can
            // be slow (an app that answers UI Automation late), so a release, a discard or a fault meanwhile stops the
            // microphone at once rather than when the lookup returns: nothing said after the release is recorded.
            // Bounded too: an app that never answers (hung) must not hold the session, and its microphone, before the
            // duration cap is even running; the insertion looks at the window again anyway.
            var deadline = Task.Delay(LookupTimeout, _time);
            var lookup = Task.Run(SafeCapture, CancellationToken.None);
            var ended = await Task.WhenAny(lookup, deadline, session.Released, session.Escaped, session.Faulted).ConfigureAwait(false);
            if (ended != lookup && ended != deadline)
            {
                capture.Stop();
            }

            session.Context = await Task.WhenAny(lookup, deadline).ConfigureAwait(false) == lookup ? await lookup.ConfigureAwait(false) : LookupTimedOut();
            session.Mark("lookup");
            RefreshKeyterms(session, _settings.Current);
            // The bar already shows Listening, so an arrow key or chip may have changed the tone or level meanwhile:
            // that choice wins over the rule's, and is remembered now that it is known which rule it belongs to.
            var rule = AppRulesResolver.Resolve(session.Context, settings.AppRules, settings.DefaultTone, settings.DefaultCleanupLevel, settings.PasteMode);
            bool rememberEarlyChange;
            lock (session.StyleLock)
            {
                session.Rule = rule;
                if (!session.ToneChangedBeforeRule)
                {
                    session.Tone = rule.Tone;
                }

                if (!session.LevelChangedBeforeRule)
                {
                    session.Level = rule.Level;
                }

                session.RuleResolved = true;
                rememberEarlyChange = session.ToneChangedBeforeRule || session.LevelChangedBeforeRule;
            }

            if (rememberEarlyChange)
            {
                RememberStyle(session);
            }

            record.ProcessName = session.Context.ProcessName;
            record.WindowTitle = session.Context.WindowTitle;
            record.Url = session.Context.UrlHost;
            record.WritingOptions = WritingOptions.From(rule).Save();
            _logger.LogInformation("Dictation started in {Process} rule={Rule} editable={Editable}/{Reason} elevated={Elevated}", session.Context.ProcessName, session.Rule.MatchedBy.Split(':')[0], session.Context.IsEditable, session.Context.EditableReason, session.Context.IsElevated);
            // The stream may have connected during the lookup: the bar shows what the state is now.
            PublishSession(session, session.Machine.State, session.Machine.State == DictationState.Arming ? "Listening" : null);
            var silentMicTask = WatchForSilentMicrophoneAsync(session, ct);

            // 4. Recording, until the user finishes or discards it, the cap, a microphone fault or the app closing.
            using var capCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var capTask = Task.Delay(settings.MaxDictationDuration, _time, capCts.Token);
            var end = await Task.WhenAny(session.Released, session.Escaped, session.Faulted, capTask).ConfigureAwait(false);
            capCts.Cancel();
            session.Mark("release");

            // A discard wins over a release that arrived with it (Escape, then letting go, during a slow start).
            if (session.Escaped.IsCompleted)
            {
                await DiscardAsync(session, capture, sink, session.Transcriber, "Discarded").ConfigureAwait(false);
                return;
            }

            // The cap task is linked to the app's token, so closing the app lands here too: not the time limit.
            ct.ThrowIfCancellationRequested(); // the app is closing: kept as an interrupted dictation below
            if (end == session.Faulted)
            {
                await FailAsync(session, record, capture, sink, session.Transcriber, session.Faulted.Result, ct).ConfigureAwait(false);
                return;
            }

            if (end == capTask)
            {
                session.Machine.Fire(DictationTrigger.CapReached);
                _notifier.Toast("Dictation limit", $"Stopped after {settings.MaxDictationMinutes} minutes.", ToastKind.Info);
            }
            else if (session.ReleasedAsTap)
            {
                // A lone tap cancels, before or after the streaming session began.
                session.Machine.Fire(DictationTrigger.Tap);
                _logger.LogInformation("Short tap: cancelled the dictation");
                await DiscardAsync(session, capture, sink, session.Transcriber, null).ConfigureAwait(false);
                return;
            }

            // Released (or capped before the stream ever connected): the dictation finishes.
            if (session.Machine.State is DictationState.Arming or DictationState.Recording)
            {
                session.Machine.Fire(DictationTrigger.ChordUp);
            }

            // 5. Finalising. The release ends the recording: stop the microphone now (its last partial frame is
            // delivered by Stop). Nothing said after the release is recorded; the stream sends what is left, reconnecting
            // for a short while if it is down.
            PublishSession(session, DictationState.Finalising, "Finishing");
            capture.Stop();
            if (session.Rule.Tone != session.Tone)
            {
                session.Rule = AppRulesResolver.Resolve(session.Context, settings.AppRules, settings.DefaultTone,
                    settings.DefaultCleanupLevel, settings.PasteMode, session.Tone);
                record.WritingOptions = WritingOptions.From(session.Rule).Save();
            }

            session.Frames.Writer.TryComplete();
            session.EndRecording(_time.GetUtcNow(), _releaseGrace);
            StreamEnd streamEnd;
            try
            {
                streamEnd = await stream.WaitAsync(_releaseGrace + _connectTimeout + TimeSpan.FromSeconds(1.5), _time, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                streamCts.Cancel();
                streamEnd = new StreamEnd(null, null, new TimeoutException("The connection did not come back"));
            }

            ct.ThrowIfCancellationRequested();
            if (streamEnd.Transcriber is not { } transcriber)
            {
                await SaveForRetryAsync(session, record, capture, sink, streamEnd.Error ?? new TimeoutException("No connection")).ConfigureAwait(false);
                return;
            }

            // The handshake runs on while the cleanup starts: once the closing turn is in, the transcript is whole and
            // only the Termination summary (the billed length) is still to come. Without a closing turn in time, the
            // whole handshake is waited for as before, so a tail still on its way is not lost.
            var turnsClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.Mark("drained");
            var handshake = transcriber.ShutdownAsync(HandshakeCap, ct, () => turnsClosed.TrySetResult());
            // Not with a backlog: its summary must be read before the transcript can be trusted (see below).
            var early = streamEnd.BacklogMs <= BacklogToleranceMs && await Task.WhenAny(turnsClosed.Task, handshake).ConfigureAwait(false) == turnsClosed.Task;
            TerminationMessage? termination = null;
            if (early)
            {
                session.Mark("turns");
            }
            else
            {
                try
                {
                    termination = await handshake.ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException or IOException or System.Net.Http.HttpRequestException)
                {
                    await SaveForRetryAsync(session, record, capture, sink, ex).ConfigureAwait(false);
                    return;
                }

                ct.ThrowIfCancellationRequested(); // shutdown treats the app closing like its time cap and returns null
                session.Mark("handshake");

                // A socket fault after the last frame went out: without a Termination summary the transcript may be
                // missing its tail, so it is kept for a retry rather than pasted.
                if (termination is null && streamEnd.Fault!.Task.IsCompleted)
                {
                    await SaveForRetryAsync(session, record, capture, sink, streamEnd.Fault.Task.Result).ConfigureAwait(false);
                    return;
                }
            }

            // Audio sent again after a long outage could not all be kept: words may be missing, so the whole recording is
            // transcribed again instead.
            // A connection that came back late was sent the outage's audio at network speed, faster than the server works
            // through it: unless its summary shows all of that audio processed, the end of the transcript may be missing.
            if (streamEnd.BacklogMs > BacklogToleranceMs
                && (termination is null || (long)(termination.AudioDurationSeconds * 1000) + BacklogToleranceMs < streamEnd.SegmentAudioMs))
            {
                await SaveForRetryAsync(session, record, capture, sink, new IOException("The transcriber could not catch up with the audio sent after the connection came back")).ConfigureAwait(false);
                return;
            }

            if (session.LostAudio)
            {
                await SaveForRetryAsync(session, record, capture, sink, new IOException("The connection was down too long to send the recording again")).ConfigureAwait(false);
                return;
            }

            if (termination is null && !early)
            {
                await SaveForRetryAsync(session, record, capture, sink, new IOException("The last words could not be confirmed")).ConfigureAwait(false);
                return;
            }
            record.DurationMs = (int)(session.AudioDuration.TotalMilliseconds);

            // The transcription is paid for now: if the app closes during the cleanup, the record keeps its cost. Without
            // the summary yet (the early start), the recording's length stands in until it arrives.
            record.CostEstimate = SttCostOf(session, settings.SpeechModel, termination);
            var rawText = session.Assembler.FinalText;
            record.RawTranscript = rawText;
            if (!session.Assembler.HasOpenTurn && session.Assembler.ClosedText != rawText)
            {
                _logger.LogInformation("Trailing partial included in final text");
            }

            // The recording is finished (Complete) only once its record is saved: until then its header keeps the
            // "unfinished" marker, so a crash or kill during cleanup or insertion leaves a file the next start
            // recovers into History instead of an orphan the sweep deletes.
            record.AudioPath = settings.StoreAudio ? sink.Path : null;

            if (string.IsNullOrWhiteSpace(rawText))
            {
                _logger.LogInformation("Empty recording: {Frames} frames, signal above silence={Signal}", session.FrameCount, session.MaxPeak >= 1e-4f);
                session.Machine.Fire(DictationTrigger.NothingHeard);
                sink.Discard();
                record.AudioPath = null;
                _logger.LogInformation("Nothing heard (ms since the press: {Timings})", session.Timings());
                PublishIdle(session, "Nothing heard");
                return;
            }

            session.Machine.Fire(DictationTrigger.HandshakeComplete);

            // 5. Post-processing.
            PublishSession(session, DictationState.PostProcessing, "Cleaning up");
            record.Tone = session.Tone;
            record.Level = session.Level;
            record.Shortened = session.Shorten || session.Rule.Concise;
            var keyterms = CleanupTerms(settings, record, rawText);
            var request = WritingOptions.From(session.Rule).Request(record, settings, keyterms,
                session.Assembler.PauseMarkedText, record.Shortened, confirmed: !session.Assembler.HasOpenTurn && session.Connections == 1)
                with { IsEnglish = session.Assembler.IsEnglish };
            session.Mark("cleanupStart");
            var result = await _postProcessor.ProcessAsync(rawText, request, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            session.Mark("cleanup");
            ReportCleanupProblem(result);
            record.CleanedText = result.Applied ? result.Text : string.Empty;
            record.LlmModel = result.Model;
            record.FailureReason = result.Applied ? null : result.FailureReason;
            var badge = result.Applied || result.Local || result.FailureReason is null ? null : "cleanup skipped";
            session.Machine.Fire(DictationTrigger.PostProcessed);

            // 6. Inserting. Re-verify the foreground window; keep the tone chosen at the start.
            PublishSession(session, DictationState.Inserting, "Inserting");
            await session.Previous.WaitAsync(ct).ConfigureAwait(false);
            var target = await CaptureWithinAsync().ConfigureAwait(false);
            var pasteMode = session.Rule.PasteMode;
            var moved = target.WindowHandle != 0 && (target.WindowHandle != session.Context.WindowHandle ||
                (target.UrlHost is not null && target.UrlHost != session.Context.UrlHost));
            if (!moved)
            {
                target = session.Context with { IsEditable = target.WindowHandle == 0 ? session.Context.IsEditable : target.IsEditable, EditableReason = target.WindowHandle == 0 ? session.Context.EditableReason : target.EditableReason };
            }
            else
            {
                // Tone and cleanup stay as chosen at the start, but the paste keystroke belongs to the window the text
                // lands in (e.g. Ctrl+Shift+V for an app whose rule asks for plain-text paste).
                _logger.LogInformation("Foreground changed during dictation: {From} -> {To}", session.Context.ProcessName, target.ProcessName);
                var destination = AppRulesResolver.Resolve(target, settings.AppRules, settings.DefaultTone, settings.DefaultCleanupLevel, settings.PasteMode);
                pasteMode = destination.PasteMode;
                if (!Publishes(session) || destination.Tone != session.Rule.Tone || destination.Level != session.Rule.Level ||
                    destination.Concise != session.Rule.Concise || WritingOptions.From(destination) != WritingOptions.From(session.Rule))
                {
                    target = target with { IsEditable = false, EditableReason = "style changed" };
                }
            }

            var text = FormatForInsertion(result.Text, target);
            record.InsertedText = text;

            // Insertion is the commit point: once it starts it runs to the end (paste, then clipboard restore), even if
            // the app is closing meanwhile, so it takes no cancellation token.
            session.Mark("deliver");
            var insertion = await DeliverAsync(text, target, pasteMode).ConfigureAwait(false);
            session.Mark("insert");
            if (insertion.Outcome != InsertionOutcome.Inserted)
            {
                record.InsertedText = text.TrimStart(); // what went on the clipboard, without the joining space
            }

            switch (insertion.Outcome)
            {
                case InsertionOutcome.Inserted:
                    record.Status = RecordStatus.Inserted;
                    if (insertion.LeftOnClipboard)
                    {
                        badge = badge is null ? "also copied" : badge + " · also copied";
                    }

                    session.Machine.Fire(DictationTrigger.Inserted);
                    break;
                case InsertionOutcome.CopiedOnly:
                    record.Status = RecordStatus.CopiedOnly;
                    session.Machine.Fire(DictationTrigger.CopiedOnly);
                    break;
                default:
                    record.Status = RecordStatus.Failed;
                    record.FailureReason = AppendReason(record.FailureReason, insertion.Reason);
                    session.Machine.Fire(DictationTrigger.Failed);
                    break;
            }

            // On a local reply the summary may still be in flight. Commit before waiting for billing.
            if (early && handshake.IsCompletedSuccessfully)
            {
                termination = handshake.Result;
            }

            var audioSeconds = termination?.AudioDurationSeconds ?? session.AudioDuration.TotalSeconds;
            var cleanupCost = CostEstimator.LlmCost(result.Model, result.PromptTokens, result.CompletionTokens, result.CacheReadTokens, result.CacheWriteTokens);
            record.CostEstimate = SttCostOf(session, settings.SpeechModel, termination) + cleanupCost;
            record.UpdatedAt = _time.GetUtcNow();
            var saved = await SaveRecordAsync(record).ConfigureAwait(false);
            if (saved)
            {
                if (record.AudioPath is not null)
                {
                    sink.Complete();
                }
                else
                {
                    sink.Discard();
                }
            }

            _ = BumpDictionaryUsageAsync(keyterms, rawText);
            var reconcile = early && termination is null;
            session.BillingOnly = reconcile;
            session.Mark("ready");
            PublishIdle(session, badge);
            if (reconcile)
            {
                try
                {
                    var summary = await handshake.WaitAsync(TimeSpan.FromSeconds(1), _time, CancellationToken.None).ConfigureAwait(false);
                    if (saved && summary is not null && record.Status != RecordStatus.Failed)
                    {
                        await _history.UpdateCostAsync(record.Id, SttCostOf(session, settings.SpeechModel, summary) + cleanupCost).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Kept estimated cost after insertion");
                }
            }

            _logger.LogInformation("Dictation {Status}: {Words} words, {Duration:0.0}s audio, {Connections} connection(s), llm={Model} (ms since the press: {Timings})", record.Status, CountWords(text), audioSeconds, session.Connections, result.Model ?? "none", session.Timings());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await SaveInterruptedAsync(session, record, capture, sink, session.Transcriber).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Dictation session crashed in state {State}", session.Machine.State);
            if (!session.Machine.IsIdle)
            {
                session.Machine.Fire(DictationTrigger.Failed);
            }

            await FailAsync(session, record, capture, sink, session.Transcriber, ex, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                // A stream still reconnecting must not go on (and upload a discarded recording) after the session.
                streamCts.Cancel();
                if (stream is not null)
                {
                    await stream.ContinueWith(_ => { }, TaskScheduler.Default).ConfigureAwait(false);
                }

                capture?.Dispose();
                sink?.Dispose();
                if (session.Transcriber is { } current)
                {
                    await current.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Cleanup error");
            }

            if (!session.Machine.IsIdle)
            {
                session.Machine.Fire(DictationTrigger.Failed);
            }

            lock (_startLock)
            {
                if (ReferenceEquals(_session, session))
                {
                    _session = null;
                    if (_hub.Current.State != DictationState.Idle)
                    {
                        PublishIdle(null);
                    }
                }
            }
        }
    }

    /// <summary>How <see cref="StreamAsync"/> ended: every frame sent on <see cref="Transcriber"/> (whose fault may still come), or no connection in time.</summary>
    /// <remarks><see cref="SegmentAudioMs"/>: the audio this connection was sent; <see cref="BacklogMs"/>: how much of it the
    /// server had not yet been able to process when the last frame went out (it keeps up with about 1.25x real time).</remarks>
    private sealed record StreamEnd(IStreamingTranscriber? Transcriber, TaskCompletionSource<Exception>? Fault, Exception? Error, long SegmentAudioMs = 0, long BacklogMs = 0);

    /// <summary>
    /// Streams the recording to AssemblyAI for as long as it lasts, reconnecting whenever the connection cannot be made or
    /// drops: the microphone never waits for the network. Audio not yet covered by a closed turn is kept, so a new
    /// connection is sent it again and nothing said during an outage is lost; the new session's turns go after the
    /// closed ones. Ends with the transcriber once every frame of the finished recording is sent, or without one when the
    /// recording has ended and no connection came within the release grace (<see cref="ReleaseReconnectGrace"/>).
    /// </summary>
    private async Task<StreamEnd> StreamAsync(DictationSession session, AppSettings settings, CancellationToken ct)
    {
        // Runs synchronously up to the first wait, so the connection has started before the window lookup does.
        var backoff = ReconnectFirstDelay;
        Exception? lastError = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            // While no connection takes the frames, they go into the bounded buffer, not an unbounded queue.
            session.DrainToKept();
            var budget = session.ReconnectBudget(_time.GetUtcNow());
            if (budget is { } b && b <= TimeSpan.Zero)
            {
                return new StreamEnd(null, null, lastError ?? new TimeoutException("No connection"));
            }

            var t = _transcribers.Create();
            session.SentTerms = null;
            session.AttachTranscriber(t);
            var fault = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
            var segmentStartMs = new long[1];
            Action<TurnMessage> onTurn = turn =>
            {
                if (session.Assembler.Ingest(turn) && Publishes(session))
                {
                    _hub.Update(s => s with { LiveText = session.Assembler.LiveText });
                }

                // The words a closed turn covers will not be needed again after a reconnection.
                if (turn.EndOfTurn && turn.Words is { Count: > 0 } words)
                {
                    session.ConfirmUntil(Volatile.Read(ref segmentStartMs[0]) + (long)words[^1].End);
                }
            };
            Action<Exception> onFault = ex => fault.TrySetResult(ex);
            t.TurnReceived += onTurn;
            t.Faulted += onFault;
            session.DropStream = ex => fault.TrySetResult(ex);
            var connected = false;
            using (var timeoutCts = new CancellationTokenSource(budget is { } left && left < _connectTimeout ? left : _connectTimeout, _time))
            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token))
            {
                try
                {
                    if (_time.GetUtcNow() < _simulatedOutageUntil)
                    {
                        throw new IOException("Simulated outage");
                    }

                    var options = BuildSessionOptions(settings, TermContext(session.Context));
                    await t.ConnectAsync(options, connectCts.Token).ConfigureAwait(false);
                    session.SentTerms = options.Keyterms;
                    RefreshKeyterms(session, _settings.Current);
                    connected = true;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    lastError = new TimeoutException("Connection timed out");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    lastError = ex;
                }
            }

            if (!connected)
            {
                t.TurnReceived -= onTurn;
                t.Faulted -= onFault;
                await DisposeQuietlyAsync(t).ConfigureAwait(false);
                GoOffline(session, lastError);
                // The user finishing cuts a wait in progress short: the grace is better spent trying again at once. Once
                // finished, a failed attempt still waits, so one that fails at once does not spin.
                var wait = session.ReconnectBudget(_time.GetUtcNow()) is { } remaining && remaining < backoff ? remaining : backoff;
                if (wait > TimeSpan.Zero)
                {
                    if (session.RecordingEnded.IsCompleted)
                    {
                        await Task.Delay(wait, _time, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        try
                        {
                            await session.RecordingEnded.WaitAsync(wait, _time, ct).ConfigureAwait(false);
                        }
                        catch (TimeoutException)
                        {
                        }
                    }
                }

                backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, ReconnectMaxDelay.Ticks));
                continue;
            }

            Volatile.Write(ref segmentStartMs[0], session.StartSegment(_time.GetUtcNow()));
            if (session.Connections == 1)
            {
                session.Mark("begin");
                _logger.LogInformation("Connect latency {Latency} ms", t.ConnectLatency?.TotalMilliseconds ?? -1);
                if (session.Machine.State == DictationState.Arming)
                {
                    session.Machine.Fire(DictationTrigger.BeginReceived);
                    PublishSession(session, DictationState.Recording, null);
                }
            }
            else
            {
                _logger.LogInformation("Reconnected (connection {Count}); sending again from {Ms} ms", session.Connections, segmentStartMs[0]);
            }

            if (session.Offline)
            {
                session.Offline = false;
                if (Publishes(session))
                {
                    _hub.Update(s => s with { StreamOffline = false });
                }
            }

            backoff = ReconnectFirstDelay;
            if (await SendAllAsync(session, t, fault, ct).ConfigureAwait(false))
            {
                return new StreamEnd(t, fault, null, session.AudioSentSinceSegmentMs(), session.BacklogMs(_time.GetUtcNow()));
            }

            lastError = await fault.Task.ConfigureAwait(false);
            t.TurnReceived -= onTurn;
            t.Faulted -= onFault;
            await DisposeQuietlyAsync(t).ConfigureAwait(false);
            GoOffline(session, lastError);
        }
    }

    /// <summary>Sends the audio a new connection needs (kept from before an outage), then every frame as it comes. False on a fault.</summary>
    private static async Task<bool> SendAllAsync(DictationSession session, IStreamingTranscriber t, TaskCompletionSource<Exception> fault, CancellationToken ct)
    {
        try
        {
            foreach (var frame in session.KeptFrames())
            {
                if (fault.Task.IsCompleted)
                {
                    return false;
                }

                await t.SendAudioAsync(frame.Pcm16, ct).ConfigureAwait(false);
            }

            var reader = session.Frames.Reader;
            while (true)
            {
                var more = reader.WaitToReadAsync(ct).AsTask();
                if (await Task.WhenAny(more, fault.Task).ConfigureAwait(false) == fault.Task)
                {
                    return false;
                }

                if (!await more.ConfigureAwait(false))
                {
                    return true; // completed and empty: everything was sent
                }

                while (reader.TryRead(out var frame))
                {
                    session.Keep(frame); // first: a frame taken from the queue must not be lost to a fault
                    if (fault.Task.IsCompleted)
                    {
                        return false;
                    }

                    await t.SendAudioAsync(frame.Pcm16, ct).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            fault.TrySetResult(ex); // a send on a dead socket is a fault like any other
            return false;
        }
    }

    private static async Task DisposeQuietlyAsync(IStreamingTranscriber t)
    {
        try
        {
            await t.AbortAsync().ConfigureAwait(false);
            await t.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Already broken: nothing to tidy.
        }
    }

    /// <summary>The Flow bar says the stream is down while the recording goes on; the user is told what happened when they finish.</summary>
    private void GoOffline(DictationSession session, Exception? error)
    {
        if (!session.Offline)
        {
            session.Offline = true;
            _logger.LogWarning("Streaming connection down ({Reason}); still recording, reconnecting", error?.Message ?? "unknown");
            if (Publishes(session))
            {
                _hub.Update(s => s with { StreamOffline = true });
            }
        }
    }

    /// <summary>
    /// Test and support hook: drops the current dictation's connection as a network fault would, and refuses new
    /// connections for <paramref name="outage"/>, so the reconnection and the retry after the dictation can be tried
    /// without touching the PC's network.
    /// </summary>
    public void SimulateNetworkOutage(TimeSpan outage)
    {
        _simulatedOutageUntil = _time.GetUtcNow() + outage;
        Volatile.Read(ref _session)?.DropStream?.Invoke(new IOException("Simulated network fault"));
    }

    /// <summary>
    /// The recording is whole but its transcript is not (the connection was down when the user finished and did not come
    /// back in time, or dropped at the very end): keep it as a Failed record with its audio and the words heard so far,
    /// say so now that the user has finished, and transcribe it again by itself once the PC is online.
    /// </summary>
    private async Task SaveForRetryAsync(DictationSession session, DictationRecord record, IAudioCapture? capture, IAudioSink? sink, Exception error)
    {
        _logger.LogWarning(error, "Dictation kept for a retry");
        capture?.Stop();
        session.Frames.Writer.TryComplete();
        if (session.Transcriber is { } t)
        {
            await DisposeQuietlyAsync(t).ConfigureAwait(false);
        }

        if (sink is not null && sink.BytesWritten > 0)
        {
            record.AudioPath = sink.Path;
        }
        else
        {
            sink?.Discard();
        }

        record.Status = RecordStatus.Failed;
        record.FailureReason = OfflineReason + error.Message;
        record.RawTranscript = session.Assembler.FinalText;
        record.Tone = session.Tone;
        record.Level = session.Level;
        record.Shortened = session.Shorten || session.Rule.Concise;
        record.DurationMs = (int)session.AudioDuration.TotalMilliseconds;
        if (session.Connections > 0)
        {
            record.CostEstimate = CostEstimator.SttCost(_settings.Current.SpeechModel, session.AudioDuration);
        }

        record.UpdatedAt = _time.GetUtcNow();
        if (!session.Machine.IsIdle)
        {
            session.Machine.Fire(DictationTrigger.Failed);
        }

        if (record.AudioPath is not null)
        {
            if (await SaveRecordAsync(record).ConfigureAwait(false))
            {
                sink?.Complete();
                _retries.Schedule(record.Id);
                _notifier.Toast("Network dropped", "Your recording is saved. It will be transcribed and copied to the clipboard when you are back online.", ToastKind.Warning);
            }
            else
            {
                // Left unfinished on purpose: the next start recovers it into History for Retry.
                _notifier.Toast("Network dropped", "History could not be written; the recording is kept and will be listed in History after a restart.", ToastKind.Warning);
            }
        }
        else if (!string.IsNullOrWhiteSpace(record.RawTranscript))
        {
            var saved = await SaveRecordAsync(record).ConfigureAwait(false);
            _notifier.Toast("Network dropped", saved ? "What was heard so far is saved in History." : "History could not be written (see the log).", ToastKind.Warning);
        }
        else
        {
            _notifier.Toast("Network dropped", "Nothing was recorded.", ToastKind.Warning);
        }

        PublishIdle(session, "Saved for retry");
    }

    /// <summary>
    /// The automatic retry of a dictation the network let down (<see cref="SaveForRetryAsync"/>), run by
    /// <see cref="AutoRetryService"/> once the PC is online: the same as Retry in History, but quiet about failures it will
    /// try again (<see cref="RetryResult.TryLater"/>: busy, the network, an unfinished transcription);
    /// <paramref name="lastAttempt"/> says so when it gives up.
    /// </summary>
    public async Task<RetryResult> RetryAutomaticallyAsync(long recordId, bool lastAttempt, CancellationToken ct)
    {
        var result = await RetryRecordAsync(recordId, automatic: true, ct).ConfigureAwait(false);
        if (result == RetryResult.TryLater && lastAttempt)
        {
            _notifier.Toast("Saved dictation", "It could not be transcribed yet. Use Retry in History.", ToastKind.Warning);
        }

        return result;
    }

    private async Task DiscardAsync(DictationSession session, IAudioCapture? capture, IAudioSink? sink, IStreamingTranscriber? transcriber, string? badge)
    {
        if (!session.Machine.IsIdle)
        {
            session.Machine.Fire(DictationTrigger.Escape);
        }

        capture?.Stop();
        session.Frames.Writer.TryComplete();
        sink?.Discard();
        if (transcriber is not null)
        {
            await transcriber.AbortAsync().ConfigureAwait(false);
        }

        PublishIdle(session, badge);
    }

    /// <summary>
    /// The app is closing (tray Quit, sign-out, shutdown) while a dictation runs: keep what was recorded as a Failed
    /// record with its audio and the words heard so far, so Retry can finish it after the restart. No network call, no
    /// paste, no toast; this has to fit in the host's shutdown time.
    /// </summary>
    /// <summary>
    /// What the transcription cost: the summary's billed length, or the recording's without a summary. After a
    /// reconnection the last session's summary covers only its part, so the recording's length is the estimate.
    /// </summary>
    private static decimal SttCostOf(DictationSession session, string speechModel, TerminationMessage? termination)
    {
        var audio = termination is null ? session.AudioDuration : TimeSpan.FromSeconds(termination.AudioDurationSeconds);
        return CostEstimator.SttCost(speechModel, session.Connections > 1 ? session.AudioDuration : BilledDuration(termination, audio));
    }

    private async Task SaveInterruptedAsync(DictationSession session, DictationRecord record, IAudioCapture? capture, IAudioSink? sink, IStreamingTranscriber? transcriber)
    {
        _logger.LogWarning("DictationApp closed during a dictation (state {State}); keeping it for Retry", session.Machine.State);
        try
        {
            capture?.Stop();
            session.Frames.Writer.TryComplete();
            if (transcriber is not null)
            {
                await transcriber.AbortAsync().ConfigureAwait(false);
            }

            if (sink is not null && sink.BytesWritten > 0)
            {
                record.AudioPath = sink.Path;
            }
            else
            {
                sink?.Discard();
            }

            record.Status = RecordStatus.Failed;
            record.FailureReason = InterruptedReason;
            record.RawTranscript = session.Assembler.FinalText;
            record.Tone = session.Tone;
            record.Level = session.Level;
            record.Shortened = session.Shorten || session.Rule.Concise;
            record.DurationMs = (int)session.AudioDuration.TotalMilliseconds;
            record.UpdatedAt = _time.GetUtcNow();
            if ((record.AudioPath is not null || !string.IsNullOrWhiteSpace(record.RawTranscript)) && await SaveRecordAsync(record).ConfigureAwait(false) && record.AudioPath is not null)
            {
                sink?.Complete();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not keep the interrupted dictation");
        }

        if (!session.Machine.IsIdle)
        {
            session.Machine.Fire(DictationTrigger.Failed);
        }
    }

    private async Task FailAsync(DictationSession session, DictationRecord record, IAudioCapture? capture, IAudioSink? sink, IStreamingTranscriber? transcriber, Exception error, CancellationToken ct)
    {
        _logger.LogWarning(error, "Dictation failed");
        capture?.Stop();
        session.Frames.Writer.TryComplete();
        if (transcriber is not null)
        {
            await transcriber.AbortAsync().ConfigureAwait(false);
        }

        if (sink is not null && sink.BytesWritten > 0)
        {
            record.AudioPath = sink.Path; // finished below once the record is saved
        }
        else
        {
            sink?.Discard();
        }

        record.Status = RecordStatus.Failed;
        record.FailureReason = error.Message;
        record.RawTranscript = session.Assembler.FinalText;
        if (transcriber?.ConnectLatency is not null)
        {
            // The streaming session was open and billed; no summary, so the audio sent is the best estimate.
            record.CostEstimate ??= CostEstimator.SttCost(_settings.Current.SpeechModel, session.AudioDuration);
        }

        record.Tone = session.Tone;
        record.Level = session.Level;
        record.Shortened = session.Shorten || session.Rule.Concise;
        record.DurationMs = (int)session.AudioDuration.TotalMilliseconds;
        record.UpdatedAt = _time.GetUtcNow();
        if (!session.Machine.IsIdle)
        {
            session.Machine.Fire(DictationTrigger.Failed);
        }

        var isNetwork = error is System.Net.WebSockets.WebSocketException or TimeoutException or System.Net.Http.HttpRequestException or System.Net.Sockets.SocketException || error.InnerException is System.Net.Sockets.SocketException;
        if (error is MicrophoneAccessDeniedException)
        {
            _notifier.Toast("Microphone blocked", "Allow microphone access in Windows privacy settings.", ToastKind.Error, MicrophonePrivacyUri);
        }
        else if (record.AudioPath is not null)
        {
            if (await SaveRecordAsync(record).ConfigureAwait(false))
            {
                sink?.Complete();
                _notifier.Toast(
                    isNetwork ? "Network error" : "Dictation failed",
                    isNetwork ? "Saved to History. Use Retry when you are back online." : error.Message + " The recording is saved in History.",
                    ToastKind.Warning);
            }
            else
            {
                // Left unfinished on purpose: the next start recovers it into History for Retry.
                _notifier.Toast("Dictation failed", error.Message + " History could not be written; the recording is kept and will be listed in History after a restart.", ToastKind.Warning);
            }
        }
        else if (!string.IsNullOrWhiteSpace(record.RawTranscript))
        {
            // No audio ("Store audio" off, or nothing recorded) but some words were heard: keep them in History,
            // where they can still be copied. Retry needs audio, so it stays unavailable for this record.
            _notifier.Toast(
                "Dictation failed",
                error.Message + (await SaveRecordAsync(record).ConfigureAwait(false) ? " What was heard so far is saved in History." : " History could not be written (see the log)."),
                ToastKind.Warning);
        }
        else
        {
            _notifier.Toast("Dictation failed", error.Message, ToastKind.Error);
        }

        PublishIdle(session, "Failed");
    }

    /// <summary>
    /// History's Re-insert: into the window that has focus now, with the same checks, spacing, paste keystroke and outcome
    /// toasts as a live dictation. The record itself is not changed.
    /// </summary>
    public async Task<InsertionResult> ReInsertAsync(string text, CancellationToken ct)
    {
        if (!_finishing.IsCompleted || !_machine.IsIdle)
        {
            _notifier.Toast("Re-insert", "Finish the current dictation first.", ToastKind.Warning);
            return new InsertionResult(InsertionOutcome.Failed, "A dictation is running");
        }

        ct.ThrowIfCancellationRequested();
        var target = SafeCapture();

        // The stored text carries the spacing of where it first went; the new field decides afresh.
        var formatted = FormatForInsertion(text.TrimStart(), target);
        var insertion = await DeliverAsync(formatted, target, PasteModeFor(target, _settings.Current)).ConfigureAwait(false);
        _logger.LogInformation("Re-insert into {Process}: {Outcome}", target.ProcessName, insertion.Outcome);
        return insertion;
    }

    /// <summary>
    /// Delivers <paramref name="text"/> into <paramref name="target"/>: a paste when it looks editable and is not
    /// elevated, the clipboard otherwise, and the clipboard as well when the paste fails. Shows the toast for a copy or a
    /// failure, and forgets the spacing memory of a window the text did not reach. Never cancelled half-way.
    /// </summary>
    private async Task<InsertionResult> DeliverAsync(string text, ForegroundContext target, PasteMode pasteMode)
    {
        InsertionResult insertion;
        var copiedAfterFailure = false;
        var pasted = target.IsEditable && !target.IsElevated;
        await _clipboardGate.WaitAsync().ConfigureAwait(false);
        try
        {
            // Copied text will be pasted by hand somewhere else, so it carries no joining space.
            insertion = pasted
                ? await _inserter.InsertAsync(text, target, pasteMode, CancellationToken.None).ConfigureAwait(false)
                : await CopyAsync(text.TrimStart(), target.EditableReason == "style changed" ? "Destination changed. Check the wording before pasting." : target.IsElevated ? "Target is elevated, text copied" : "No text box has focus, text copied").ConfigureAwait(false);
            if (insertion.Outcome == InsertionOutcome.Failed && pasted && !insertion.PreserveClipboard)
            {
                copiedAfterFailure = (await CopyAsync(text.TrimStart(), null).ConfigureAwait(false)).Outcome == InsertionOutcome.CopiedOnly;
            }
            else if (pasted && !insertion.PreserveClipboard && (insertion.Outcome == InsertionOutcome.CopiedOnly || insertion.LeftOnClipboard) && text.Length > 0 && char.IsWhiteSpace(text[0]))
            {
                // The inserter left its text on the clipboard for the user to paste by hand (the paste could not be sent or
                // confirmed): the same text without the joining space, which would start an empty box with a space.
                await ReplaceClipboardAsync(text.TrimStart()).ConfigureAwait(false);
            }
        }
        finally
        {
            _clipboardGate.Release();
        }

        switch (insertion.Outcome)
        {
            case InsertionOutcome.CopiedOnly:
                _notifier.Toast("Copied to clipboard", insertion.Reason ?? "Paste it where you need it.", ToastKind.Info);
                break;
            case InsertionOutcome.Failed:
                _notifier.Toast("Could not insert", (insertion.Reason ?? "Unknown error") + (copiedAfterFailure ? ". Text copied to the clipboard." : ". Use Copy in History."), ToastKind.Warning);
                break;
        }

        if (insertion.Outcome != InsertionOutcome.Inserted)
        {
            _formatter.Reset(target.WindowHandle); // what is before the caret there is not what was remembered
        }

        return insertion;
    }

    private async Task ReplaceClipboardAsync(string text)
    {
        try
        {
            await _clipboard.SetTextAsync(text, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The text is on the clipboard already, only with its joining space.
            _logger.LogWarning(ex, "Could not take the joining space off the text left on the clipboard");
        }
    }

    private async Task<InsertionResult> CopyAsync(string text, string? reason)
    {
        try
        {
            await _clipboard.SetTextAsync(text, CancellationToken.None).ConfigureAwait(false);
            return new InsertionResult(InsertionOutcome.CopiedOnly, reason);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not put the text on the clipboard");
            return new InsertionResult(InsertionOutcome.Failed, AppendReason(reason, "the clipboard could not be set: " + ex.Message));
        }
    }

    /// <summary>
    /// What AssemblyAI bills: the time the streaming session was open, from its Termination summary; otherwise the
    /// measured fallback. The audio length alone misses the connection and handshake time and, for a paced replay,
    /// is not what was billed either.
    /// </summary>
    public static TimeSpan BilledDuration(TerminationMessage? termination, TimeSpan fallback) =>
        termination is { SessionDurationSeconds: > 0 } t ? TimeSpan.FromSeconds(t.SessionDurationSeconds) : fallback;

    /// <summary>A failure reason added after another (cleanup, then insertion) is appended, never overwrites it.</summary>
    private static string? AppendReason(string? existing, string? added) =>
        string.IsNullOrEmpty(existing) ? added : string.IsNullOrEmpty(added) ? existing : existing + "; " + added;

    /// <summary>
    /// A cleanup settings problem that will recur (rejected key, a model the key may not use, a retired model) is shown
    /// once per app run, even when a fallback model covered for it: otherwise the preferred model could silently stop
    /// being used, and with the Minimal Flow bar a rejected key would show nothing at all.
    /// </summary>
    private void ReportCleanupProblem(PostProcessResult result)
    {
        if (result.ConfigurationProblem is not { } problem)
        {
            return;
        }

        lock (_reportedCleanupProblems)
        {
            if (!_reportedCleanupProblems.Add(problem))
            {
                return;
            }
        }

        _notifier.Toast(result.Applied ? "Cleanup model problem" : "Cleanup skipped", problem, ToastKind.Warning);
    }

    /// <summary>False when History could not be written (logged); callers then say so instead of "saved".</summary>
    private async Task<bool> SaveRecordAsync(DictationRecord record)
    {
        try
        {
            if (record.Id == 0)
            {
                await _history.InsertAsync(record, CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                await _history.UpdateAsync(record, CancellationToken.None).ConfigureAwait(false);
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not write history record");
            return false;
        }
    }

    private async Task BumpDictionaryUsageAsync(IReadOnlyList<string> keyterms, string text)
    {
        if (keyterms.Count == 0 || string.IsNullOrEmpty(text))
        {
            return;
        }

        var used = keyterms.Where(k => text.Contains(k, StringComparison.OrdinalIgnoreCase)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (used.Count == 0)
        {
            return;
        }

        try
        {
            var now = _time.GetUtcNow();
            await _settings.UpdateAsync(s =>
            {
                foreach (var term in s.Dictionary.Where(t => used.Contains(t.Term.Trim())))
                {
                    term.UseCount++;
                    term.LastUsedAt = now;
                }
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not update dictionary usage");
        }
    }

    private async Task WatchForSilentMicrophoneAsync(DictationSession session, CancellationToken ct)
    {
        try
        {
            await Task.Delay(SilentMicWarningAfter, _time, ct).ConfigureAwait(false);
            if (_machine.State is DictationState.Arming or DictationState.Recording && session.FrameCount > 10 && session.MaxPeak < 1e-4f)
            {
                _logger.LogWarning("Microphone delivered {Frames} silent frames", session.FrameCount);
                _notifier.Toast("No sound from microphone", "Check the input device or Windows microphone privacy settings.", ToastKind.Warning, MicrophonePrivacyUri);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task SendFramesAsync(ChannelReader<AudioFrame> frames, IStreamingTranscriber transcriber, CancellationToken ct)
    {
        try
        {
            await foreach (var frame in frames.ReadAllAsync(ct).ConfigureAwait(false))
            {
                await transcriber.SendAudioAsync(frame.Pcm16, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ChannelClosedException)
        {
        }
    }

    /// <summary>The paste mode the app rules give <paramref name="target"/> (used when text lands somewhere other than where it started).</summary>
    public static PasteMode PasteModeFor(ForegroundContext target, AppSettings settings) =>
        AppRulesResolver.Resolve(target, settings.AppRules, settings.DefaultTone, settings.DefaultCleanupLevel, settings.PasteMode).PasteMode;

    // Rank only existing dictionary entries. Never include the title itself in a provider request.
    private static string TermContext(ForegroundContext target) =>
        $"{target.ProcessName} {target.UrlHost} {target.WindowTitle}";

    private static string TermContext(DictationRecord record, string text) =>
        $"{record.ProcessName} {record.Url} {record.WindowTitle} {text}";

    private static IReadOnlyList<string> CleanupTerms(AppSettings settings, DictationRecord record, string text) =>
        KeytermsSelector.Select(settings.Dictionary, context: TermContext(record, text));

    // Lookup and Begin race by design. Whichever finishes second can refresh an oversubscribed dictionary.
    private void RefreshKeyterms(DictationSession session, AppSettings settings)
    {
        if (session.SentTerms is not { } sent)
        {
            return;
        }

        var terms = KeytermsSelector.Select(settings.Dictionary, context: TermContext(session.Context));
        if (!sent.SequenceEqual(terms))
        {
            session.SentTerms = terms;
            _ = session.PushKeytermsAsync(terms, _logger);
        }
    }

    private SessionOptions BuildSessionOptions(AppSettings settings, string? termContext) => new()
    {
        SpeechModel = settings.SpeechModel,
        Keyterms = KeytermsSelector.Select(settings.Dictionary, context: termContext),
        LanguageCodes = string.IsNullOrWhiteSpace(settings.LanguageCodes) ? null : settings.LanguageCodes,
        MinTurnSilenceMs = DictationMinTurnSilenceMs,
        MaxTurnSilenceMs = DictationMaxTurnSilenceMs,
    };

    private string? SafeReadTextBeforeCaret(ForegroundContext target)
    {
        try
        {
            return _foreground.ReadTextBeforeCaret(target);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Reading the text before the caret failed");
            return null;
        }
    }

    /// <summary>
    /// Joins <paramref name="text"/> to what is before the caret in <paramref name="target"/> (see
    /// <see cref="InsertionTextFormatter"/>) and logs how that was decided: a stray space in an empty box cannot be traced
    /// without knowing whether the control or the memory of the last insertion said something was there. The character
    /// is logged by kind only, never as text.
    /// </summary>
    private string FormatForInsertion(string text, ForegroundContext target)
    {
        var formatted = _formatter.FormatDetailed(text, target.WindowHandle, target.IsEditable ? SafeReadTextBeforeCaret(target) : null);
        _logger.LogDebug("Spacing in {Process}: basis={Basis} tail={Tail} space={Space}", target.ProcessName, formatted.Basis, DescribeTail(formatted.Tail), formatted.Text.StartsWith(' '));
        return formatted.Text;
    }

    private static string DescribeTail(string? tail) => string.IsNullOrEmpty(tail)
        ? "none"
        : char.IsLetter(tail[0]) ? "letter" : char.IsDigit(tail[0]) ? "digit" : $"U+{(int)tail[0]:X4}";

    /// <summary>The window in front now, or <see cref="ForegroundContext.Unknown"/> after <see cref="LookupTimeout"/>.</summary>
    private async Task<ForegroundContext> CaptureWithinAsync()
    {
        var deadline = Task.Delay(LookupTimeout, _time);
        var lookup = Task.Run(SafeCapture, CancellationToken.None);
        return await Task.WhenAny(lookup, deadline).ConfigureAwait(false) == lookup ? await lookup.ConfigureAwait(false) : LookupTimedOut();
    }

    private ForegroundContext LookupTimedOut()
    {
        _logger.LogWarning("Window lookup took over {Seconds} s; going on without it", LookupTimeout.TotalSeconds);
        return ForegroundContext.Unknown;
    }

    private ForegroundContext SafeCapture()
    {
        try
        {
            return _foreground.Capture();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Foreground capture failed; assuming editable");
            return ForegroundContext.Unknown;
        }
    }

    /// <summary>
    /// True while <paramref name="session"/> may publish status: it is the current session, or there is none (a
    /// replacement gave up). A session a newer press has replaced (a tap still being cancelled) stays silent: the hotkey
    /// service reads the status stream, and that session's level updates and closing Idle would otherwise look like the
    /// new dictation answering its press and then ending, so the new press's tap was dropped and it recorded on with
    /// nothing able to stop it.
    /// </summary>
    private bool Publishes(DictationSession session) => ReferenceEquals(Volatile.Read(ref _session), session);

    private void PublishSession(DictationSession session, DictationState state, string? badge)
    {
        if (Publishes(session))
        {
            _hub.Publish(new DictationStatus(state, session.Assembler.LiveText, session.LastLevel, session.Tone, session.Level, badge, session.StartedAt, session.Context.ProcessName, _hotkeys.Enabled, session.Offline, _time.GetUtcNow() < session.ShortenHintUntil));
        }
    }

    /// <summary>Preview a fresh cleanup without replaying the recording or changing History.</summary>
    public async Task<string?> RecleanAsync(DictationRecord record, bool concise, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(record.RawTranscript))
        {
            return null;
        }

        var settings = _settings.Current;
        var request = WritingOptions.For(record).Request(record, settings, CleanupTerms(settings, record, record.RawTranscript),
            null, concise, force: true);
        var result = await _postProcessor.ProcessAsync(record.RawTranscript, request, ct).ConfigureAwait(false);
        ReportCleanupProblem(result);
        return result.Applied ? result.Text : null;
    }

    /// <summary>A session's closing Idle, unless a newer press has replaced it (see <see cref="Publishes"/>).</summary>
    private void PublishIdle(DictationSession session, string? badge)
    {
        lock (_startLock)
        {
            if (Publishes(session))
            {
                PublishIdle(badge);
            }
        }
    }

    private void PublishIdle(string? badge)
    {
        var s = _settings.Current;
        _hub.Publish(DictationStatus.Idle with { Tone = s.DefaultTone, CleanupLevel = s.DefaultCleanupLevel, Badge = badge, HotkeyEnabled = _hotkeys.Enabled });
    }

    private void ApplyHotkeySettings(AppSettings settings)
    {
        try
        {
            _hotkeys.Configure(settings.HotkeyChord);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not apply hotkey {Chord}", settings.Hotkey);
        }
    }

    private void OnSettingsChanged(AppSettings settings)
    {
        ApplyHotkeySettings(settings);
        if (_session is { } s && _machine.State is DictationState.Recording)
        {
            RefreshKeyterms(s, settings);
        }

        if (_machine.IsIdle)
        {
            PublishIdle(_hub.Current.Badge);
        }
    }

    /// <summary>
    /// True when a style change can be remembered at once. Before the app rule is resolved it is only noted, and
    /// the session remembers it against the right rule (or the defaults) once resolved. Call under StyleLock.
    /// </summary>
    private static bool CanRememberStyleNow(DictationSession session, bool tone, bool level)
    {
        if (session.RuleResolved)
        {
            return true;
        }

        session.ToneChangedBeforeRule |= tone;
        session.LevelChangedBeforeRule |= level;
        return false;
    }

    /// <summary>
    /// Persists a tone/level change so the next dictation in the same context starts from it: the matched
    /// app rule is updated, or the global defaults when no rule matched. Off when RememberStyleChanges is false.
    /// </summary>
    private void RememberStyle(DictationSession session)
    {
        if (!_settings.Current.RememberStyleChanges)
        {
            return;
        }

        var matched = session.Rule.MatchedRule;
        _ = Task.Run(async () =>
        {
            // Each change starts one of these saves and they may finish in any order, so each writes the session's
            // latest tone and level rather than the values of the change that started it: the last to run wins with
            // the newest choice, never an older one.
            var tone = session.Tone;
            var level = session.Level;
            try
            {
                await _settings.UpdateAsync(s =>
                {
                    tone = session.Tone;
                    level = session.Level;
                    var rule = matched is null
                        ? null
                        : s.AppRules.FirstOrDefault(r =>
                            string.Equals(r.ProcessGlob, matched.ProcessGlob, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(r.UrlHost, matched.UrlHost, StringComparison.OrdinalIgnoreCase));
                    if (rule is not null)
                    {
                        rule.Tone = tone;
                        rule.Level = level;
                    }
                    else
                    {
                        s.DefaultTone = tone;
                        s.DefaultCleanupLevel = level;
                    }
                }).ConfigureAwait(false);
                _logger.LogInformation("Remembered tone={Tone} level={Level} for {Scope}", tone, level, matched?.DisplayTarget ?? "defaults");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not remember the style change");
            }
        });
    }

    private void OnChordDown() => _events.Writer.TryWrite(new ControlEvent(ControlKind.ChordDown));

    private void OnChordUp(ChordRelease release) => _events.Writer.TryWrite(new ControlEvent(ControlKind.ChordUp, Release: release));

    private void OnEscape() => _events.Writer.TryWrite(new ControlEvent(ControlKind.Escape));

    private void OnArrow(ArrowDirection direction) => _events.Writer.TryWrite(new ControlEvent(ControlKind.Arrow, direction));

    private void OnShortenPressed() => _events.Writer.TryWrite(new ControlEvent(ControlKind.ShortenPressed));

    /// <summary>Takes the "let go to shorten" hint off the bar once its window has passed, unless Tab renewed it.</summary>
    private async Task ClearShortenHintAsync(DictationSession session, DateTimeOffset until)
    {
        try
        {
            await Task.Delay(HotkeyTiming.ShortenWindow, _time).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return;
        }

        if (session.ShortenHintUntil == until && _machine.State is DictationState.Arming or DictationState.Recording && ReferenceEquals(_session, session))
        {
            PublishSession(session, _machine.State, null);
        }
    }

    /// <summary>
    /// The user pressed a key in <paramref name="window"/>: the memory of what is before the caret there follows it.
    /// Without this, a chat box whose caret cannot be read got a leading space after a message was sent with Enter,
    /// because the memory still ended with the sent message's full stop.
    /// </summary>
    private void OnKeyTyped(nint window, TypedKey key, char? character) => _formatter.Typed(window, key, character);

    private void OnToneOverride(Tone tone) => _events.Writer.TryWrite(new ControlEvent(ControlKind.ToneOverride, Tone: tone));

    private void OnLevelOverride(CleanupLevel level) => _events.Writer.TryWrite(new ControlEvent(ControlKind.LevelOverride, Level: level));

    private static int CountWords(string s) => s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    private enum ControlKind
    {
        ChordDown,
        ChordUp,
        Escape,
        Arrow,
        ToneOverride,
        LevelOverride,
        SimulatedStart,
        ShortenPressed,
    }

    private sealed record ControlEvent(ControlKind Kind, ArrowDirection? Arrow = null, Tone? Tone = null, CleanupLevel? Level = null, string? WavPath = null, ChordRelease Release = ChordRelease.Hold);

    /// <summary>Mutable per-dictation state shared between the control loop and the session task.</summary>
    private sealed class DictationSession(DateTimeOffset startedAt, DictationStateMachine machine, Task previous)
    {
        public DictationStateMachine Machine { get; } = machine;

        public Task Previous { get; } = previous;

        public volatile bool BillingOnly;

        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _escaped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<Exception> _faulted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly List<(string Phase, long Ms)> _marks = [];
        private int _releaseKind = -1; // -1 not released, 0 hold, 1 tap
        private long _bytes;
        private IStreamingTranscriber? _transcriber;
        private bool _offline;
        private const long BytesPerSecond = AudioFrame.SampleRate * 2L;
        private readonly TaskCompletionSource _recordingEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly LinkedList<(long StartMs, AudioFrame Frame)> _kept = new();
        private long _keptBytes;
        private long _sentBytes;
        private bool _keptOverflowed;
        private DateTimeOffset? _recordingEndedAt;
        private TimeSpan _grace = ReleaseReconnectGrace;
        private DateTimeOffset _segmentConnectedAt;
        private long _segmentStartMs;

        public DateTimeOffset StartedAt { get; } = startedAt;

        /// <summary>When set, this WAV replaces the microphone (test/simulation mode).</summary>
        public string? SimulatedWavPath { get; init; }

        public Channel<AudioFrame> Frames { get; } = Channel.CreateUnbounded<AudioFrame>(new UnboundedChannelOptions { SingleReader = true });

        public TranscriptAssembler Assembler { get; } = new();

        public volatile ForegroundContext Context = ForegroundContext.Unknown;
        public volatile IReadOnlyList<string>? SentTerms;

        public ResolvedRule Rule { get; set; } = new(Tone.Neutral, CleanupLevel.Light, PasteMode.CtrlV, null, "default");

        /// <summary>Guards Rule, Tone and Level while the rule is resolved alongside arrow keys and chips.</summary>
        public object StyleLock { get; } = new();

        public bool RuleResolved { get; set; }

        /// <summary>The user changed the tone before the app rule was known, so the rule's tone does not apply.</summary>
        public bool ToneChangedBeforeRule { get; set; }

        /// <summary>The user changed the cleanup level before the app rule was known.</summary>
        public bool LevelChangedBeforeRule { get; set; }

        public Tone Tone { get; set; }

        public CleanupLevel Level { get; set; }

        public float LastPeak { get; private set; }

        /// <summary>The level bars' height for the latest frame, from the orchestrator's <see cref="LevelMeter"/>.</summary>
        public float LastLevel { get; set; }

        public float MaxPeak { get; private set; }

        public int FrameCount { get; private set; }

        public TimeSpan AudioDuration => TimeSpan.FromSeconds((double)Interlocked.Read(ref _bytes) / (AudioFrame.SampleRate * 2));

        public Task Released => _released.Task;

        public Task Escaped => _escaped.Task;

        public Task<Exception> Faulted => _faulted.Task;

        /// <summary>Notes when a phase was reached, for the one timing line logged per dictation (no text).</summary>
        public void Mark(string phase)
        {
            lock (_marks)
            {
                if (!_marks.Exists(m => m.Phase == phase))
                {
                    _marks.Add((phase, _clock.ElapsedMilliseconds));
                }
            }
        }

        /// <summary>For example "mic 21, lookup 180, begin 902, release 3410, handshake 4120, cleanup 4800, insert 5130".</summary>
        public string Timings()
        {
            lock (_marks)
            {
                return string.Join(", ", _marks.Select(m => $"{m.Phase} {m.Ms}"));
            }
        }

        /// <summary>True when the first release of this session was a lone tap (the dictation is being cancelled).</summary>
        public bool ReleasedAsTap => Volatile.Read(ref _releaseKind) == 1;

        /// <summary>Finished shortened (Tab while holding the chord): the cleanup cuts what speaking added, keeping every detail.</summary>
        public bool Shorten { get; private set; }

        /// <summary>Until when the bar says that letting go shortens (Tab was pressed while holding the chord).</summary>
        public DateTimeOffset ShortenHintUntil { get; set; }

        /// <summary>The first release decides; later ones (a stray key-up, the tray) change nothing.</summary>
        public void Release(bool tap = false, bool shorten = false)
        {
            if (Interlocked.CompareExchange(ref _releaseKind, tap ? 1 : 0, -1) == -1)
            {
                Shorten = shorten && !tap;
                _released.TrySetResult();
            }
        }

        public void Escape() => _escaped.TrySetResult();

        public void Fault(Exception ex) => _faulted.TrySetResult(ex);

        public void OnFrame(AudioFrame frame)
        {
            Interlocked.Add(ref _bytes, frame.Pcm16.Length);
            LastPeak = frame.Peak;
            MaxPeak = Math.Max(MaxPeak, frame.Peak);
            FrameCount++;
        }

        public void AttachTranscriber(IStreamingTranscriber transcriber) => Volatile.Write(ref _transcriber, transcriber);

        /// <summary>The current streaming connection, if any.</summary>
        public IStreamingTranscriber? Transcriber => Volatile.Read(ref _transcriber);

        /// <summary>Drops the current connection as a network fault would (the simulated outage).</summary>
        public Action<Exception>? DropStream { get; set; }

        /// <summary>The stream is down and reconnecting; the recording goes on.</summary>
        public bool Offline
        {
            get => Volatile.Read(ref _offline);
            set => Volatile.Write(ref _offline, value);
        }

        /// <summary>Streaming connections made so far (more than one after a reconnection).</summary>
        public int Connections { get; private set; }

        /// <summary>Audio that could not be kept for sending again was needed after a reconnection: words may be missing.</summary>
        public bool LostAudio { get; private set; }

        /// <summary>Completes when the microphone stops (see <see cref="EndRecording"/>).</summary>
        public Task RecordingEnded => _recordingEnded.Task;

        /// <summary>The microphone stopped (released, capped): from now a connection has <paramref name="grace"/> to come.</summary>
        public void EndRecording(DateTimeOffset now, TimeSpan grace)
        {
            lock (_kept)
            {
                _grace = grace;
                _recordingEndedAt = now;
            }

            _recordingEnded.TrySetResult();
        }

        /// <summary>Null while recording (reconnect for as long as it lasts); afterwards what is left of the grace.</summary>
        public TimeSpan? ReconnectBudget(DateTimeOffset now)
        {
            lock (_kept)
            {
                return _recordingEndedAt is { } ended ? _grace - (now - ended) : null;
            }
        }

        /// <summary>A frame about to be sent: kept until a closed turn covers it, the oldest dropped past <see cref="MaxKeptAudio"/>.</summary>
        public void Keep(AudioFrame frame)
        {
            lock (_kept)
            {
                _kept.AddLast((_sentBytes * 1000 / BytesPerSecond, frame));
                _sentBytes += frame.Pcm16.Length;
                _keptBytes += frame.Pcm16.Length;
                while (_keptBytes > (long)MaxKeptAudio.TotalSeconds * BytesPerSecond && _kept.Count > 1)
                {
                    _keptBytes -= _kept.First!.Value.Frame.Pcm16.Length;
                    _kept.RemoveFirst();
                    _keptOverflowed = true;
                }
            }
        }

        /// <summary>A closed turn ends at <paramref name="ms"/> into the recording: the frames before it will not be needed again.</summary>
        public void ConfirmUntil(long ms)
        {
            lock (_kept)
            {
                while (_kept.First is { } first && first.Value.StartMs + first.Value.Frame.Pcm16.Length * 1000L / BytesPerSecond <= ms)
                {
                    _keptBytes -= first.Value.Frame.Pcm16.Length;
                    _kept.RemoveFirst();
                }

                // Everything before the turn's end is covered, so older drops no longer matter.
                if (_kept.First is null || _kept.First.Value.StartMs <= ms)
                {
                    _keptOverflowed = false;
                }
            }
        }

        public IReadOnlyList<AudioFrame> KeptFrames()
        {
            lock (_kept)
            {
                return _kept.Select(k => k.Frame).ToList();
            }
        }

        /// <summary>
        /// A connection was made: returns where its audio starts in the recording. A reconnection sends the kept frames
        /// again, so the transcript drops its open turn (heard again) and numbers the new session's turns after the closed ones.
        /// </summary>
        public long StartSegment(DateTimeOffset now)
        {
            lock (_kept)
            {
                Connections++;
                if (Connections > 1)
                {
                    Assembler.StartSegment();
                }

                // Audio dropped from the buffer (an outage longer than it holds) never reaches this connection.
                if (_keptOverflowed)
                {
                    LostAudio = true;
                }

                _segmentConnectedAt = now;
                _segmentStartMs = _kept.First?.Value.StartMs ?? _sentBytes * 1000 / BytesPerSecond;
                return _segmentStartMs;
            }
        }

        /// <summary>Frames waiting in the queue go into the bounded buffer (while no connection is taking them).</summary>
        public void DrainToKept()
        {
            while (Frames.Reader.TryRead(out var frame))
            {
                Keep(frame);
            }
        }

        /// <summary>The audio the current connection has been sent.</summary>
        public long AudioSentSinceSegmentMs()
        {
            lock (_kept)
            {
                return _sentBytes * 1000 / BytesPerSecond - _segmentStartMs;
            }
        }

        /// <summary>What the current connection was sent beyond what the server can have processed by <paramref name="now"/> (about 1.25x real time).</summary>
        public long BacklogMs(DateTimeOffset now)
        {
            lock (_kept)
            {
                return Math.Max(0, AudioSentSinceSegmentMs() - (long)(1.25 * (now - _segmentConnectedAt).TotalMilliseconds));
            }
        }

        public async Task PushKeytermsAsync(IReadOnlyList<string> keyterms, ILogger logger)
        {
            if (_transcriber is not { IsConnected: true } t)
            {
                return;
            }

            try
            {
                await t.UpdateConfigurationAsync(keyterms, null, CancellationToken.None).ConfigureAwait(false);
                logger.LogInformation("Pushed {Count} keyterms mid-session", keyterms.Count);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "UpdateConfiguration failed");
            }
        }
    }
}

public sealed record WavTranscription(string Text, TimeSpan AudioDuration, TimeSpan? ConnectLatency, TerminationMessage? Termination, TimeSpan WallClock, string? PauseMarkedText = null, bool? IsEnglish = null);
