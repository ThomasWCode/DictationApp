using System.Collections.Concurrent;
using DictationApp.Core.Abstractions;
using DictationApp.Core.Cleanup;
using DictationApp.Core.History;
using DictationApp.Core.Insertion;
using DictationApp.Core.Session;
using DictationApp.Core.Settings;
using DictationApp.Core.Transcription;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace DictationApp.Core.Tests;

/// <summary>End-to-end orchestration with in-memory fakes for every platform seam.</summary>
public sealed class DictationOrchestratorTests : IAsyncDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "DictationAppTests", Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 9, 22, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeHotkey _hotkey = new();
    private readonly FakeCapture _capture = new();
    private readonly FakeCaptureFactory _captures;
    private readonly FakeSinkFactory _sinks = new();
    private readonly FakeTranscriber _transcriber = new();
    private readonly FakeForeground _foreground = new();
    private readonly FakeInserter _inserter = new();
    private readonly FakeClipboard _clipboard = new();
    private readonly FakeNotifier _notifier = new();
    private readonly FakePostProcessor _post = new();
    private readonly InMemoryHistory _history = new();
    private readonly JsonSettingsStore _settings;
    private readonly DictationStatusHub _hub = new();
    private readonly CapturingLogger<DictationOrchestrator> _log = new();
    private readonly DictationOrchestrator _orchestrator;
    private readonly RecordingRetries _retries = new();

    public DictationOrchestratorTests()
    {
        Directory.CreateDirectory(_dir);
        _captures = new FakeCaptureFactory(_capture);
        _settings = new JsonSettingsStore(Path.Combine(_dir, "settings.json"), NullLogger<JsonSettingsStore>.Instance);
        _orchestrator = new DictationOrchestrator(
            _hotkey,
            _captures,
            _sinks,
            new FakeTranscriberFactory(_transcriber),
            _foreground,
            _inserter,
            _clipboard,
            _notifier,
            _post,
            _history,
            _settings,
            _hub,
            new InsertionTextFormatter(_clock),
            new AppPaths(_dir),
            _log,
            _clock,
            retries: _retries);
    }

    private sealed class RecordingRetries : IRetryScheduler
    {
        public List<long> Scheduled { get; } = [];

        public void Schedule(long recordId) => Scheduled.Add(recordId);
    }

    public async ValueTask DisposeAsync()
    {
        await _orchestrator.StopAsync(CancellationToken.None);
        _orchestrator.Dispose();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private async Task StartAsync()
    {
        await _orchestrator.StartAsync(CancellationToken.None);
        await WaitFor(() => _hotkey.Configured, "hotkey configured");
    }

    private static async Task WaitFor(Func<bool> condition, string what, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("Timed out waiting for " + what);
            }

            await Task.Delay(10);
        }
    }

    private Task WaitForState(DictationState state) => WaitFor(() => _orchestrator.State == state, "state " + state);

    private async Task WaitForCaptureAsync()
    {
        // Arming acknowledges the hotkey before the microphone is opened.
        await WaitForState(DictationState.Arming);
        await WaitFor(() => _capture.IsRunning, "microphone started");
    }

    private async Task WaitForIdleSession()
    {
        try
        {
            await WaitFor(() => _orchestrator.State == DictationState.Idle, "idle");
        }
        catch (TimeoutException e)
        {
            throw new TimeoutException(e.Message + " (state " + _orchestrator.State + "; log: " + string.Join(" | ", _log.Messages.TakeLast(8)) + ")");
        }
        if (_orchestrator.CurrentSessionTask is { } t)
        {
            await t.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Happy_path_inserts_cleaned_text_and_records_history()
    {
        await StartAsync();
        _hotkey.PressChord();
        await WaitForCaptureAsync();
        Assert.Equal(DictationState.Arming, _hub.Current.State);

        // Audio captured before the socket is ready must be buffered, not lost.
        _capture.Emit(1);
        _transcriber.CompleteConnect();
        await WaitForState(DictationState.Recording);
        await WaitFor(() => _transcriber.FramesReceived == 1, "buffered frame flushed");

        _capture.Emit(2);
        _transcriber.RaiseTurn(0, "hello world", endOfTurn: false);
        await WaitFor(() => _hub.Current.LiveText == "hello world", "live text");
        _transcriber.RaiseTurn(0, "Hello world.", endOfTurn: true, formatted: true);

        _clock.Advance(TimeSpan.FromSeconds(3));
        _hotkey.ReleaseChord();
        await WaitForIdleSession();

        Assert.True(_transcriber.ShutdownCalled);
        Assert.Equal(2, _transcriber.FramesReceived);
        Assert.Equal("Hello world. [cleaned]", _inserter.LastText);
        var record = Assert.Single(_history.Records);
        Assert.Equal(RecordStatus.Inserted, record.Status);
        Assert.Equal("Hello world.", record.RawTranscript);
        Assert.Equal("Hello world. [cleaned]", record.InsertedText);
        Assert.Equal("fake-model", record.LlmModel);
        Assert.Equal("notepad", record.ProcessName);
        Assert.NotNull(record.AudioPath);
        Assert.True(_sinks.Last!.Completed);
        Assert.Equal(2 * AudioFrame.BytesPerFrame, _sinks.Last.BytesWritten);
        Assert.Empty(_notifier.Toasts);
        Assert.Equal(DictationState.Idle, _hub.Current.State);
    }

    [Fact]
    public async Task Short_tap_cancels_before_billing()
    {
        await StartAsync();
        _hotkey.PressChord();
        await WaitForState(DictationState.Arming);
        _hotkey.ReleaseChord(ChordRelease.Tap);
        await WaitForIdleSession();

        Assert.True(_transcriber.Aborted);
        Assert.False(_transcriber.ShutdownCalled);
        Assert.True(_sinks.Last!.Discarded);
        Assert.Empty(_history.Records);
        Assert.Null(_inserter.LastText);
        Assert.False(_capture.IsRunning);
    }

    [Fact]
    public async Task Tap_is_cancelled_even_when_the_session_began_first()
    {
        // The tap verdict comes from the key times, so a fast connection cannot turn it into a dictation.
        await StartAsync();
        _hotkey.PressChord();
        await WaitForState(DictationState.Arming);
        _transcriber.CompleteConnect();
        await WaitForState(DictationState.Recording);
        _transcriber.RaiseTurn(0, "Accidental.", endOfTurn: true, formatted: true);
        _hotkey.ReleaseChord(ChordRelease.Tap);
        await WaitForIdleSession();

        Assert.True(_transcriber.Aborted);
        Assert.Null(_inserter.LastText);
        Assert.Empty(_history.Records);
        Assert.True(_sinks.Last!.Discarded);
        Assert.Null(_hub.Current.Badge);
    }

    [Fact]
    public async Task Slow_window_lookup_does_not_turn_a_hold_into_a_tap_or_a_tap_into_a_hold()
    {
        // The release is classified by the hotkey service when the key goes up; how long the start-up work (window
        // lookup, microphone) takes no longer matters.
        using var lookup = new ManualResetEventSlim();
        _foreground.OnCapture = () => lookup.Wait(TimeSpan.FromSeconds(5));
        await StartAsync();
        _hotkey.PressChord();
        await WaitForState(DictationState.Arming);
        _hotkey.ReleaseChord(ChordRelease.Hold);
        _clock.Advance(TimeSpan.FromSeconds(1));
        lookup.Set();
        await WaitFor(() => _orchestrator.State == DictationState.Finalising, "hold finalising");
        _transcriber.CompleteConnect();
        await WaitForIdleSession();

        Assert.True(_transcriber.ShutdownCalled);
        Assert.False(_transcriber.Aborted);
    }

    [Fact]
    public async Task A_dictation_that_fails_to_start_answers_the_press_before_its_idle()
    {
        // The hotkey service takes an Idle for a dictation's end only once that dictation has answered the press with
        // Arming; a microphone that cannot open must still answer first, or a tap or double tap stays latched.
        await StartAsync();
        _capture.StartError = new InvalidOperationException("no microphone");
        var seen = new ConcurrentQueue<DictationState>();
        _hub.Changed += s => seen.Enqueue(s.State);

        _hotkey.PressChord();
        await WaitFor(() => seen.Contains(DictationState.Idle), "the failed start ended");

        var states = seen.ToArray();
        Assert.Equal(DictationState.Arming, states[0]);
        Assert.Equal(DictationState.Idle, states[^1]);
        Assert.Equal("Failed", _hub.Current.Badge);
    }

    [Fact]
    public async Task A_release_during_a_slow_window_lookup_stops_the_microphone_at_once()
    {
        using var lookup = new ManualResetEventSlim();
        _foreground.OnCapture = () => lookup.Wait(TimeSpan.FromSeconds(5));
        await StartAsync();
        _hotkey.PressChord();
        await WaitFor(() => _capture.IsRunning, "microphone started");

        _hotkey.ReleaseChord(ChordRelease.Hold);
        await WaitFor(() => !_capture.IsRunning, "microphone stopped while the lookup is still running");

        lookup.Set();
        _transcriber.CompleteConnect();
        await WaitForIdleSession();
    }

    [Fact]
    public async Task A_window_lookup_that_never_returns_does_not_hold_the_dictation()
    {
        // A hung app must not keep a dictation recording before its time limit is even running.
        using var hung = new ManualResetEventSlim();
        var lookups = 0;
        _foreground.OnCapture = () =>
        {
            Interlocked.Increment(ref lookups);
            hung.Wait(TimeSpan.FromSeconds(30));
        };
        await StartAsync();
        _hotkey.PressChord();
        await WaitFor(() => Volatile.Read(ref lookups) == 1, "the lookup started");
        // Connected first: the clock moving on would otherwise time out the connection too (it runs on the same clock).
        _transcriber.CompleteConnect();
        await WaitForState(DictationState.Recording);
        _clock.Advance(DictationOrchestrator.LookupTimeout);
        _transcriber.RaiseTurn(0, "Still here.", endOfTurn: true, formatted: true);
        _hotkey.ReleaseChord();
        await WaitFor(() => Volatile.Read(ref lookups) == 2, "the insertion's lookup started");
        _clock.Advance(DictationOrchestrator.LookupTimeout);
        await WaitForIdleSession();
        hung.Set();

        Assert.Equal("Still here.", Assert.Single(_history.Records).RawTranscript);
    }

    [Fact]
    public async Task Deleting_a_dictation_stops_its_retry()
    {
        await StartAsync();
        var wav = Path.Combine(_dir, "old.wav");
        await File.WriteAllBytesAsync(wav, new byte[100]);
        var id = await _history.InsertAsync(new DictationRecord { Status = RecordStatus.Failed, AudioPath = wav, CreatedAt = _clock.GetUtcNow(), UpdatedAt = _clock.GetUtcNow() });
        _transcriber.CompleteConnect();
        _transcriber.OnConnected = () => _transcriber.RaiseTurn(0, "Deleted text.", endOfTurn: true, formatted: true);
        _capture.CompleteOnStart = true;
        _post.Gate = new TaskCompletionSource();
        var retry = _orchestrator.RetryAsync(id, CancellationToken.None);
        await WaitFor(() => _post.LastRequest is not null, "the retry is cleaning up");

        _orchestrator.CancelRetry(id);

        Assert.False(await retry.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(_clipboard.Text);
        Assert.DoesNotContain(_notifier.Toasts, t => t.Title.StartsWith("Retry", StringComparison.Ordinal));
        _post.Gate.SetResult();
    }

    [Fact]
    public async Task A_retry_whose_connection_times_out_reports_a_failure()
    {
        await StartAsync();
        var wav = Path.Combine(_dir, "old.wav");
        await File.WriteAllBytesAsync(wav, new byte[100]);
        var id = await _history.InsertAsync(new DictationRecord { Status = RecordStatus.Failed, AudioPath = wav, CreatedAt = _clock.GetUtcNow(), UpdatedAt = _clock.GetUtcNow() });
        // What the connection's own time limit raises: a cancellation, though nobody cancelled the Retry.
        _transcriber.FailConnect(new OperationCanceledException());

        Assert.False(await _orchestrator.RetryAsync(id, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Contains(_notifier.Toasts, t => t.Title == "Retry failed");
        Assert.Equal("retry: Connection timed out", (await _history.GetAsync(id, CancellationToken.None))!.FailureReason);
    }

    [Fact]
    public async Task A_press_while_a_retry_streams_flashes_busy_and_starts_nothing()
    {
        await StartAsync();
        var wav = Path.Combine(_dir, "old.wav");
        await File.WriteAllBytesAsync(wav, new byte[100]);
        var id = await _history.InsertAsync(new DictationRecord { Status = RecordStatus.Failed, AudioPath = wav, CreatedAt = _clock.GetUtcNow(), UpdatedAt = _clock.GetUtcNow() });
        _transcriber.CompleteConnect();
        _transcriber.OnConnected = () => _transcriber.RaiseTurn(0, "Recovered text.", endOfTurn: true, formatted: true);
        _capture.CompleteOnStart = true;
        _post.Gate = new TaskCompletionSource();
        var flashes = 0;
        _hub.Flashed += () => Interlocked.Increment(ref flashes);

        var retry = _orchestrator.RetryAsync(id, CancellationToken.None);
        await WaitFor(() => _post.LastRequest is not null, "the retry is cleaning up");
        _hotkey.PressChord();
        await WaitFor(() => Volatile.Read(ref flashes) == 1, "busy flash");
        Assert.Equal(DictationState.Idle, _orchestrator.State);

        _post.Gate.SetResult();
        Assert.True(await retry);
        _hotkey.ReleaseChord();
    }

    [Fact]
    public async Task A_tap_being_cancelled_publishes_nothing_once_a_new_press_has_replaced_it()
    {
        // The hotkey service reads the status stream: the replaced session's level updates and closing Idle must not look
        // like the new dictation answering its press and then ending, or the new press's tap would be dropped and it
        // would record on with nothing able to stop it.
        using var lookup = new ManualResetEventSlim();
        var lookups = 0;
        _foreground.OnCapture = () =>
        {
            if (Interlocked.Increment(ref lookups) == 1)
            {
                lookup.Wait(TimeSpan.FromSeconds(5)); // the tap's session starts slowly
            }
        };
        await StartAsync();
        _hotkey.PressChord();
        await WaitForCaptureAsync();
        await WaitFor(() => _hub.Current.StartedAt is not null, "the tap's dictation published");
        var tapStartedAt = _hub.Current.StartedAt;
        _hotkey.ReleaseChord(ChordRelease.Tap);
        _clock.Advance(TimeSpan.FromSeconds(1));
        _hotkey.PressChord();
        await Task.Delay(50);

        var seen = new ConcurrentQueue<DictationStatus>();
        _hub.Changed += seen.Enqueue;
        _capture.Emit(1); // the tap's microphone is still running
        lookup.Set();
        await WaitFor(() => seen.Any(s => s.State == DictationState.Arming && s.StartedAt is { } at && at != tapStartedAt), "the new dictation answered");

        Assert.DoesNotContain(seen, s => s.State == DictationState.Idle);
        Assert.DoesNotContain(seen, s => s.StartedAt == tapStartedAt);
        _hotkey.ReleaseChord(ChordRelease.Tap);
        await WaitForIdleSession();
    }

    [Fact]
    public async Task A_new_press_while_a_tap_is_being_cancelled_starts_a_dictation_instead_of_flashing_busy()
    {
        using var lookup = new ManualResetEventSlim();
        var lookups = 0;
        _foreground.OnCapture = () =>
        {
            if (Interlocked.Increment(ref lookups) == 1)
            {
                lookup.Wait(TimeSpan.FromSeconds(5)); // the tap's session is stuck in a slow window lookup
            }
        };
        var flashes = 0;
        _hub.Flashed += () => flashes++;
        await StartAsync();
        _hotkey.PressChord();
        await WaitForState(DictationState.Arming);
        _hotkey.ReleaseChord(ChordRelease.Tap);
        await Task.Delay(50);
        _hotkey.PressChord();                     // a new press after the double-tap window
        await Task.Delay(50);
        lookup.Set();

        await WaitFor(() => Volatile.Read(ref lookups) == 2, "second dictation started");
        Assert.Equal(0, flashes);
        _transcriber.CompleteConnect();
        await WaitForState(DictationState.Recording);
        _transcriber.RaiseTurn(0, "Second.", endOfTurn: true, formatted: true);
        _hotkey.ReleaseChord();
        await WaitForIdleSession();
        Assert.Equal("Second. [cleaned]", _inserter.LastText);
    }

    [Fact]
    public async Task Release_before_begin_stops_the_microphone_at_once()
    {
        // Nothing said after the release is recorded or uploaded, even while the connection is still being set up.
        await StartAsync();
        _hotkey.PressChord();
        await WaitForCaptureAsync();
        _capture.Emit(1);
        _hotkey.ReleaseChord();
        await WaitFor(() => !_capture.IsRunning, "microphone stopped at the release");
        Assert.False(_transcriber.IsConnected);
        _capture.Emit(2);                         // a real microphone delivers nothing after Stop
        _transcriber.RaiseTurnsOnConnect("Pre-release words.");
        _transcriber.CompleteConnect();
        await WaitForIdleSession();

        Assert.Equal(1, _transcriber.FramesReceived);
        Assert.Equal(AudioFrame.BytesPerFrame, _sinks.Last!.BytesWritten);
        Assert.Equal("Pre-release words. [cleaned]", _inserter.LastText);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_last_partial_frame_delivered_by_stop_reaches_the_stream_and_the_recording(bool releaseBeforeBegin)
    {
        _capture.FrameOnStop = 9;
        await StartAsync();
        _hotkey.PressChord();
        await WaitForCaptureAsync();
        _capture.Emit(1);
        if (!releaseBeforeBegin)
        {
            _transcriber.CompleteConnect();
            await WaitForState(DictationState.Recording);
        }

        _transcriber.RaiseTurnsOnConnect("Last word.");
        _hotkey.ReleaseChord();
        if (releaseBeforeBegin)
        {
            await WaitFor(() => !_capture.IsRunning, "stopped");
            _transcriber.CompleteConnect();
        }
        else
        {
            _transcriber.RaiseTurn(0, "Last word.", endOfTurn: true, formatted: true);
        }

        await WaitForIdleSession();
        Assert.Equal(2, _transcriber.FramesReceived);
        Assert.Equal(2 * AudioFrame.BytesPerFrame, _sinks.Last!.BytesWritten);
    }

    [Fact]
    public async Task Escape_then_release_during_a_slow_start_discards()
    {
        // Both arrive before the session looks: the discard wins over the release.
        using var lookup = new ManualResetEventSlim();
        _foreground.OnCapture = () => lookup.Wait(TimeSpan.FromSeconds(5));
        await StartAsync();
        _hotkey.PressChord();
        await WaitForState(DictationState.Arming);
        _hotkey.Escape();
        _hotkey.ReleaseChord();
        await Task.Delay(50);
        lookup.Set();
        await WaitForIdleSession();

        Assert.True(_transcriber.Aborted);
        Assert.Empty(_history.Records);
        Assert.Null(_inserter.LastText);
        Assert.Equal("Discarded", _hub.Current.Badge);
    }

    [Fact]
    public void Manual_speech_uses_the_agent_without_automatic_silence_overrides()
    {
        var query = new SessionOptions { SpeechModel = AppSettings.SpeechModelAgentManual, MinTurnSilenceMs = 1000, MaxTurnSilenceMs = 3600 }.BuildQueryString();
        Assert.Contains("speech_model=assemblyai-stt-3-7-realtime-agent&mode=manual", query);
        Assert.DoesNotContain("turn_silence", query);
    }

    [Fact]
    public async Task A_second_recording_starts_during_cleanup_and_delivers_in_order()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _post.Gate = gate;
        await StartAsync();
        _hotkey.PressChord();
        _transcriber.CompleteConnect();
        await WaitForState(DictationState.Recording);
        _transcriber.RaiseTurn(0, "First.", true, true);
        _hotkey.ReleaseChord();
        await WaitFor(() => _post.LastRequest != null, "cleanup started");
        _hotkey.PressChord();
        await WaitForState(DictationState.Recording);
        _post.Gate = null;
        _transcriber.RaiseTurn(0, "Second.", true, true);
        _hotkey.ReleaseChord();
        await WaitForState(DictationState.Inserting);
        Assert.Null(_inserter.LastText);
        gate.SetResult();
        await WaitForIdleSession();
        Assert.Equal(new[] { "First.", "Second." }, _history.Records.Select(r => r.RawTranscript));
    }

    [Fact]
    public async Task A_missing_summary_without_confirmed_turn_preserves_audio_for_retry()
    {
        _transcriber.NoTermination = true;
        await StartAsync();
        _hotkey.PressChord();
        _transcriber.CompleteConnect();
        await WaitForState(DictationState.Recording);
        _capture.Emit(1);
        _transcriber.RaiseTurn(0, "Partial", false);
        _hotkey.ReleaseChord();
        await WaitForIdleSession();
        Assert.Null(_inserter.LastText);
        Assert.True(Assert.Single(_history.Records).HasAudio);
        Assert.Single(_retries.Scheduled);
    }

    [Fact]
    public async Task Reclean_uses_saved_rules_and_does_not_replace_the_original()
    {
        await _settings.UpdateAsync(s => s.AppRules = [new Core.Rules.AppRule { ProcessGlob = "*", Acronyms = true, Hint = "chat" }]);
        await StartAsync();
        _hotkey.PressChord();
        _transcriber.CompleteConnect();
        await WaitForState(DictationState.Recording);
        _transcriber.RaiseTurn(0, "By the way.", true, true);
        _hotkey.ReleaseChord();
        await WaitForIdleSession();
        var record = Assert.Single(_history.Records);
        await _settings.UpdateAsync(s => s.AppRules.Clear());
        Assert.NotNull(await _orchestrator.RecleanAsync(record, true, CancellationToken.None));
        Assert.True(_post.LastRequest!.Acronyms);
        Assert.True(_post.LastRequest.ForceRemote);
        Assert.True(_post.LastRequest.Concise);
        Assert.Equal("chat", _post.LastRequest.AppHint);
        Assert.False(record.Shortened);
        Assert.Equal("By the way.", record.RawTranscript);
    }

    [Fact]
    public async Task Escape_after_the_release_is_ignored_and_the_dictation_finishes()
    {
        _post.Gate = new TaskCompletionSource();
        await StartAsync();
        _hotkey.PressChord();
        await WaitForState(DictationState.Arming);
        _transcriber.CompleteConnect();
        await WaitForState(DictationState.Recording);
        _transcriber.RaiseTurn(0, "Keep me.", endOfTurn: true, formatted: true);
        _hotkey.ReleaseChord();
        await WaitForState(DictationState.PostProcessing);
        _hotkey.Escape();
        await Task.Delay(50);
        _post.Gate.SetResult();
        await WaitForIdleSession();

        Assert.Equal("Keep me. [cleaned]", _inserter.LastText);
        Assert.Equal(RecordStatus.Inserted, Assert.Single(_history.Records).Status);
    }

    [Fact]
    public async Task Escape_after_the_time_cap_is_ignored_and_the_dictation_finishes()
    {
        await _settings.UpdateAsync(s => s.MaxDictationMinutes = 1);
        _post.Gate = new TaskCompletionSource();
        await StartAsync();
        _hotkey.PressChord();
        await WaitForState(DictationState.Arming);
        _transcriber.CompleteConnect();
        await WaitForState(DictationState.Recording);
        _transcriber.RaiseTurn(0, "A long one.", endOfTurn: true, formatted: true);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await WaitForState(DictationState.PostProcessing);
        _hotkey.Escape();
        await Task.Delay(50);
        _post.Gate.SetResult();
        await WaitForIdleSession();

        Assert.Equal("A long one. [cleaned]", _inserter.LastText);
        Assert.Contains(_notifier.Toasts, t => t.Title == "Dictation limit");
    }

    [Fact]
    public async Task Closing_the_app_during_the_cleanup_keeps_the_transcription_cost()
    {
        _post.Gate = new TaskCompletionSource();
        await StartAsync();
        _hotkey.PressChord();
        await WaitForState(DictationState.Arming);
        _transcriber.CompleteConnect();
        await WaitForState(DictationState.Recording);
        _capture.Emit(1);
        _transcriber.RaiseTurn(0, "Keep my cost.", endOfTurn: true, formatted: true);
        _clock.Advance(TimeSpan.FromSeconds(2));
        _hotkey.ReleaseChord();
        await WaitForState(DictationState.PostProcessing);

        await _orchestrator.StopAsync(CancellationToken.None);

        var record = Assert.Single(_history.Records);
        Assert.Equal(DictationOrchestrator.InterruptedReason, record.FailureReason);
        Assert.True(record.CostEstimate > 0m, $"cost {record.CostEstimate}");
    }

    [Fact]
    public async Task Closing_the_app_mid_dictation_keeps_it_for_retry()
    {
        await StartAsync();
        _hotkey.PressChord();
        await WaitForState(DictationState.Arming);
        _transcriber.CompleteConnect();
        await WaitForState(DictationState.Recording);
        _capture.Emit(1);
        _transcriber.RaiseTurn(0, "half a thought", endOfTurn: false);
        await WaitFor(() => _hub.Current.LiveText == "half a thought", "live text");

        await _orchestrator.StopAsync(CancellationToken.None);

        var record = Assert.Single(_history.Records);
        Assert.Equal(RecordStatus.Failed, record.Status);
        Assert.Equal(DictationOrchestrator.InterruptedReason, record.FailureReason);
        Assert.Equal("half a thought", record.RawTranscript);
        Assert.NotNull(record.AudioPath);
        Assert.True(_sinks.Last!.Completed);
        Assert.Null(_inserter.LastText);
        Assert.DoesNotContain(_notifier.Toasts, t => t.Title == "Dictation limit");
    }

    [Fact]
    public async Task Escape_discards_the_dictation()
    {
        await StartAsync();
        _hotkey.PressChord();
        await WaitForState(DictationState.Arming);
        _transcriber.CompleteConnect();
        await WaitForState(DictationState.Recording);
        _transcriber.RaiseTurn(0, "Secret.", endOfTurn: true, formatted: true);
        _hotkey.Escape();
        await WaitForIdleSession();

        Assert.True(_transcriber.Aborted);
        Assert.True(_sinks.Last!.Discarded);
        Assert.Empty(_history.Records);
        Assert.Null(_inserter.LastText);
        Assert.Equal("Discarded", _hub.Current.Badge);
    }

    [Fact]
    public async Task Non_editable_target_goes_to_clipboard_with_toast()
    {
        _foreground.Context = _foreground.Context with { IsEditable = false, EditableReason = "uia:Button" };
        await StartAsync();
        _hotkey.PressChord();
        await WaitForState(DictationState.Arming);
        _transcriber.CompleteConnect();
        await WaitForState(DictationState.Recording);
        _transcriber.RaiseTurn(0, "Copy me.", endOfTurn: true, formatted: true);
        _clock.Advance(TimeSpan.FromSeconds(2));
        _hotkey.ReleaseChord();
        await WaitForIdleSession();

        Assert.Null(_inserter.LastText);
        Assert.Equal("Copy me. [cleaned]", _clipboard.Text);
        Assert.Equal(RecordStatus.CopiedOnly, Assert.Single(_history.Records).Status);
        Assert.Contains(_notifier.Toasts, t => t.Title == "Copied to clipboard");
    }

    [Fact]
    public async Task Elevated_target_is_never_pasted_into()
    {
        _foreground.Context = _foreground.Context with { IsElevated = true };
        await StartAsync();
        _hotkey.PressChord();
        await WaitForState(DictationState.Arming);
        _transcriber.CompleteConnect();
        await WaitForState(DictationState.Recording);
        _transcriber.RaiseTurn(0, "Admin text.", endOfTurn: true, formatted: true);
        _clock.Advance(TimeSpan.FromSeconds(2));
        _hotkey.ReleaseChord();
        await WaitForIdleSession();

        Assert.Null(_inserter.LastText);
        Assert.Equal("Admin text. [cleaned]", _clipboard.Text);
        Assert.Contains(_notifier.Toasts, t => t.Message.Contains("elevated", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_connection_that_never_comes_keeps_recording_and_saves_the_dictation_for_a_retry()
    {
        await StartAsync();
        _hotkey.PressChord();
        await WaitForCaptureAsync();
        _capture.Emit(1);
        _transcriber.FailConnect(new System.Net.WebSockets.WebSocketException("offline"));
        await WaitFor(() => _hub.Current.StreamOffline, "offline shown");

        // Still recording: the microphone goes on.
        Assert.True(_capture.IsRunning);
        _capture.Emit(2);
        _clock.Advance(TimeSpan.FromSeconds(2));
        _hotkey.ReleaseChord();
        await WaitForState(DictationState.Finalising); // the release is handled before the clock moves on
        _clock.Advance(DictationOrchestrator.ReleaseReconnectGrace + TimeSpan.FromSeconds(1));
        await WaitForIdleSession();

        var record = Assert.Single(_history.Records);
        Assert.Equal(RecordStatus.Failed, record.Status);
        Assert.StartsWith(DictationOrchestrator.OfflineReason, record.FailureReason);
        Assert.NotNull(record.AudioPath);
        Assert.True(_sinks.Last!.Completed);
        Assert.Equal([record.Id], _retries.Scheduled);
        Assert.Contains(_notifier.Toasts, t => t.Title == "Network dropped" && t.Message.Contains("when you are back online", StringComparison.Ordinal));
        Assert.Equal("Saved for retry", _hub.Current.Badge);
        Assert.Null(_inserter.LastText);
    }

    [Fact]
    public async Task Ranked_terms_follow_the_window_and_transcript_without_adding_the_title()
    {
        await _settings.UpdateAsync(s =>
        {
            s.Dictionary = Enumerable.Range(1, 100).Select(n => new Core.Dictionary.DictionaryTerm
            {
                Term = $"unused{n}", UseCount = 10,
            }).ToList();
            s.Dictionary.Add(new() { Term = "DailyBoard" });
            s.Dictionary.Add(new() { Term = "ProjectLog" });
        });
        _foreground.Context = _foreground.Context with { WindowTitle = "DailyBoard private title" };
        await StartAsync();
        await DictateAsync("Open ProjectLog.");

        var speech = _transcriber.UpdatedTerms ?? _transcriber.Options!.Keyterms;
        Assert.Equal(100, speech.Count);
        Assert.Contains("DailyBoard", speech);
        Assert.DoesNotContain("DailyBoard private title", speech);
        Assert.Contains("DailyBoard", _post.LastRequest!.Keyterms);
        Assert.Contains("ProjectLog", _post.LastRequest.Keyterms);
        Assert.DoesNotContain("DailyBoard private title", _post.LastRequest.Keyterms);
    }

    [Fact]
    public async Task Sessions_wait_for_a_real_pause_before_ending_a_turn()
    {
        await _settings.UpdateAsync(s => s.SpeechModel = AppSettings.SpeechModelPro);
        await StartAsync();
        _hotkey.PressChord();
        await WaitFor(() => _transcriber.Options is not null, "connect");

        // AssemblyAI's 100 ms default split sentences at every pause to think.
        Assert.Equal(DictationOrchestrator.DictationMinTurnSilenceMs, _transcriber.Options!.MinTurnSilenceMs);
        Assert.Equal(DictationOrchestrator.DictationMaxTurnSilenceMs, _transcriber.Options.MaxTurnSilenceMs);
        Assert.Contains("min_turn_silence=1000", _transcriber.Options.BuildQueryString());
        _hotkey.Escape();
        await WaitForIdleSession();
    }

    [Fact]
    public async Task No_leading_space_when_the_field_is_empty_again()
    {
        await StartAsync();
        await DictateAsync("First message.");
        Assert.StartsWith("First message.", _inserter.LastText);

        // The message was sent: the control reports an empty field, so the memory of the last insertion is ignored.
        _foreground.TextBeforeCaret = "";
        await DictateAsync("Second message.");
        Assert.StartsWith("Second message.", _inserter.LastText);
        Assert.Equal(_foreground.Context.WindowHandle, _foreground.CaretTarget?.WindowHandle);

        // Unreadable controls keep the old behaviour.
        _foreground.TextBeforeCaret = null;
        await DictateAsync("Third.");
        Assert.StartsWith(" Third.", _inserter.LastText);
    }

    [Fact]
    public async Task The_spacing_decision_is_logged_by_kind_and_never_as_text()
    {
        await StartAsync();
        _foreground.TextBeforeCaret = "";      // an empty box
        await DictateAsync("Secret words.");
        _foreground.TextBeforeCaret = "ret.";  // text before the caret that ends in a full stop
        await DictateAsync("More words.");
        _foreground.TextBeforeCaret = null;    // an unreadable control: the last insertion stands in (it ended in "]")
        await DictateAsync("Last words.");

        var lines = _log.Messages.Where(m => m.StartsWith("Spacing in ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(3, lines.Length);
        Assert.EndsWith("basis=Caret tail=none space=False", lines[0], StringComparison.Ordinal);
        Assert.EndsWith("basis=Caret tail=U+002E space=True", lines[1], StringComparison.Ordinal);
        Assert.EndsWith("basis=Memory tail=U+005D space=True", lines[2], StringComparison.Ordinal);
        Assert.DoesNotContain(lines, l => l.Contains("words", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Keys_pressed_in_the_window_update_what_the_memory_says_is_before_the_caret()
    {
        await StartAsync();
        var window = _foreground.Context.WindowHandle;
        await DictateAsync("First message.");  // the control cannot be read: remembered, the next text would be joined
        _hotkey.Type(window, TypedKey.LineBreak); // Enter: the message was sent and the box is empty

        await DictateAsync("second message.");
        Assert.Equal("Second message. [cleaned]", _inserter.LastText); // no space, and a capital after the line break

        _hotkey.Type(window, TypedKey.LineBreak);
        _hotkey.Type(window, TypedKey.Character); // a word typed on the new line: the next text is joined to it
        await DictateAsync("third.");
        Assert.Equal(" third. [cleaned]", _inserter.LastText);

        _hotkey.Type(window + 1, TypedKey.LineBreak); // a key in another window leaves this one's memory alone
        await DictateAsync("Fourth.");
        Assert.Equal(" Fourth. [cleaned]", _inserter.LastText);

        _hotkey.Type(window, TypedKey.Character, '.'); // a full stop typed by hand: the next sentence gets its capital
        await DictateAsync("fifth.");
        Assert.Equal(" Fifth. [cleaned]", _inserter.LastText);
    }

    [Fact]
    public async Task Text_left_on_the_clipboard_to_paste_by_hand_has_no_joining_space()
    {
        await StartAsync();
        await DictateAsync("First.");          // remembered: the next text is joined with a space

        // The paste could not be confirmed, so the text stays on the clipboard: the user may paste it into an empty box.
        _inserter.Result = new InsertionResult(InsertionOutcome.Inserted, "Pasted into notepad; also on the clipboard", LeftOnClipboard: true);
        await DictateAsync("Second.");
        Assert.Equal(" Second. [cleaned]", _inserter.LastText); // the paste itself keeps its joining space
        Assert.Equal("Second. [cleaned]", _clipboard.Text);

        // The paste could not be sent at all: the same, and History keeps what was copied.
        _inserter.Result = new InsertionResult(InsertionOutcome.CopiedOnly, "Could not bring notepad to the front, text copied");
        await DictateAsync("Third.");
        Assert.Equal(" Third. [cleaned]", _inserter.LastText);
        Assert.Equal("Third. [cleaned]", _clipboard.Text);
        Assert.Equal("Third. [cleaned]", _history.Records[^1].InsertedText);
    }

    [Fact]
    public async Task A_paste_that_could_not_be_confirmed_leaves_the_text_on_the_clipboard_too()
    {
        _inserter.Result = new InsertionResult(InsertionOutcome.Inserted, "Pasted into notepad; also on the clipboard", LeftOnClipboard: true);
        await StartAsync();
        await DictateAsync("Unsure.");

        Assert.Equal(RecordStatus.Inserted, Assert.Single(_history.Records).Status);
        Assert.Equal("also copied", _hub.Current.Badge);
        Assert.Empty(_notifier.Toasts);
    }

    [Fact]
    public async Task A_paste_the_target_refused_is_copied_with_a_toast_and_forgets_the_spacing_memory()
    {
        await StartAsync();
        await DictateAsync("First.");                  // remembered: the next text would get a leading space
        _inserter.Result = new InsertionResult(InsertionOutcome.CopiedOnly, "Could not bring notepad to the front, text copied");
        await DictateAsync("Second.");
        Assert.Equal(RecordStatus.CopiedOnly, _history.Records[^1].Status);
        Assert.Contains(_notifier.Toasts, t => t.Title == "Copied to clipboard" && t.Message.Contains("front", StringComparison.Ordinal));

        _inserter.Result = new InsertionResult(InsertionOutcome.Inserted);
        await DictateAsync("Third.");
        Assert.Equal("Third. [cleaned]", _inserter.LastText); // "Second." never landed there, so no leading space
    }

    [Fact]
    public async Task A_failed_paste_puts_the_text_on_the_clipboard_and_says_so()
    {
        _inserter.Result = new InsertionResult(InsertionOutcome.Failed, "Clipboard busy");
        await StartAsync();
        await DictateAsync("Keep me.");

        Assert.Equal("Keep me. [cleaned]", _clipboard.Text);
        var record = Assert.Single(_history.Records);
        Assert.Equal(RecordStatus.Failed, record.Status);
        Assert.Contains("Clipboard busy", record.FailureReason);
        Assert.Contains(_notifier.Toasts, t => t.Title == "Could not insert" && t.Message.Contains("copied", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Re_insert_uses_the_same_checks_and_toasts_as_a_live_dictation()
    {
        await StartAsync();
        _foreground.TextBeforeCaret = "";
        var ok = await _orchestrator.ReInsertAsync(" Earlier text.", CancellationToken.None);
        Assert.Equal(InsertionOutcome.Inserted, ok.Outcome);
        Assert.Equal("Earlier text.", _inserter.LastText); // the stored leading space is decided afresh

        _foreground.Context = _foreground.Context with { IsEditable = false, EditableReason = "uia:Button" };
        var copied = await _orchestrator.ReInsertAsync("Earlier text.", CancellationToken.None);
        Assert.Equal(InsertionOutcome.CopiedOnly, copied.Outcome);
        Assert.Equal("Earlier text.", _clipboard.Text);
        Assert.Contains(_notifier.Toasts, t => t.Title == "Copied to clipboard");
        Assert.Empty(_history.Records); // the record is not touched
    }

    [Fact]
    public async Task Re_insert_waits_for_a_running_dictation()
    {
        await StartAsync();
        _hotkey.PressChord();
        await WaitForState(DictationState.Arming);

        var result = await _orchestrator.ReInsertAsync("Text.", CancellationToken.None);

        Assert.Equal(InsertionOutcome.Failed, result.Outcome);
        Assert.Contains(_notifier.Toasts, t => t.Message.Contains("Finish the current dictation", StringComparison.Ordinal));
        _hotkey.Escape();
        await WaitForIdleSession();
    }

    [Fact]
    public async Task The_recording_is_finished_only_after_its_record_is_saved()
    {
        // Until then its header keeps the "unfinished" marker, so a crash during cleanup or insertion leaves a file the
        // next start recovers into History instead of an orphan the sweep deletes.
        _sinks.Probe = () => _history.Records.Count;
        await StartAsync();
        await DictateAsync("Saved first.");

        Assert.Equal(1, _sinks.Last!.ProbeAtComplete);
    }

    [Fact]
    public async Task A_recurring_cleanup_problem_is_reported_once_per_run()
    {
        // Even when a fallback model covered for it: otherwise the preferred model could silently stop being used.
        _post.Problem = "The Anthropic key may not use a.";
        await StartAsync();
        await DictateAsync("One.");
        await DictateAsync("Two.");

        Assert.Single(_notifier.Toasts, t => t.Message == "The Anthropic key may not use a.");
        Assert.All(_history.Records, r => Assert.Null(r.FailureReason));
    }

    private async Task DictateAsync(string text)
    {
        _hotkey.PressChord();
        await WaitForState(DictationState.Arming);
        _transcriber.CompleteConnect();
        await WaitForState(DictationState.Recording);
        _transcriber.RaiseTurn(0, text, endOfTurn: true, formatted: true);
        _clock.Advance(TimeSpan.FromSeconds(2));
        _hotkey.ReleaseChord();
        await WaitForIdleSession();
    }

    [Fact]
    public async Task A_release_after_tab_finishes_with_a_shortening_cleanup_even_at_level_none()
    {
        await _settings.UpdateAsync(s =>
        {
            s.DefaultCleanupLevel = CleanupLevel.None;
            s.AppRules = [];
        });
        await StartAsync();
        _hotkey.PressChord();
        await WaitForState(DictationState.Arming);
        _transcriber.CompleteConnect();
        await WaitForState(DictationState.Recording);
        _transcriber.RaiseTurn(0, "A long message.", endOfTurn: true, formatted: true);
        _clock.Advance(TimeSpan.FromSeconds(2));
        _hotkey.ReleaseChord(ChordRelease.Shorten);
        await WaitForIdleSession();

        var request = _post.LastRequest!;
        Assert.True(request.Concise);
        Assert.Equal(CleanupLevel.Medium, request.Level);
        var record = Assert.Single(_history.Records);
        Assert.True(record.Shortened);
        Assert.Equal(CleanupLevel.None, record.Level);
    }

    [Fact]
    public async Task Tab_shows_let_go_to_shorten_for_as_long_as_a_release_would_shorten()
    {
        await StartAsync();
        _hotkey.PressChord();
        await WaitForState(DictationState.Arming);
        _transcriber.CompleteConnect();
        await WaitForState(DictationState.Recording);
        _hotkey.Tab();
        await WaitFor(() => _hub.Current.Shortening, "the shorten hint");

        _clock.Advance(HotkeyTiming.ShortenWindow);
        await WaitFor(() => !_hub.Current.Shortening, "the hint to go");
        Assert.Equal(DictationState.Recording, _hub.Current.State);
        _hotkey.Escape();
        await WaitForIdleSession();
    }

    [Fact]
    public async Task A_plain_release_does_not_shorten()
    {
        await StartAsync();
        await DictateAsync("Words.");

        Assert.False(_post.LastRequest!.Concise);
        Assert.False(Assert.Single(_history.Records).Shortened);
    }

    [Fact]
    public async Task A_retry_of_a_shortened_dictation_shortens_it_again()
    {
        await StartAsync();
        var wav = Path.Combine(_dir, "short.wav");
        await File.WriteAllBytesAsync(wav, new byte[100]);
        var id = await _history.InsertAsync(new DictationRecord { Status = RecordStatus.Failed, AudioPath = wav, Level = CleanupLevel.None, Shortened = true, CreatedAt = _clock.GetUtcNow(), UpdatedAt = _clock.GetUtcNow() });
        _transcriber.CompleteConnect();
        _transcriber.OnConnected = () => _transcriber.RaiseTurn(0, "Saved words.", endOfTurn: true, formatted: true);
        _capture.CompleteOnStart = true;

        Assert.True(await _orchestrator.RetryAsync(id, CancellationToken.None));
        Assert.True(_post.LastRequest!.Concise);
        Assert.Equal(CleanupLevel.Medium, _post.LastRequest.Level);
    }

    [Fact]
    public async Task Microphone_and_connection_start_before_the_window_lookup()
    {
        bool? micRunning = null;
        bool? connecting = null;
        _foreground.OnCapture = () =>
        {
            micRunning ??= _capture.IsRunning;
            connecting ??= _transcriber.ConnectStarted;
        };
        await StartAsync();
        _hotkey.PressChord();
        await WaitFor(() => micRunning is not null, "window lookup");

        // Anything said before the microphone starts is lost, so the lookup (UI Automation, browser URL) comes after.
        Assert.True(micRunning);
        Assert.True(connecting);
        _hotkey.Escape();
        await WaitForIdleSession();
    }

    [Fact]
    public async Task Socket_failure_during_shutdown_keeps_audio_as_failed_instead_of_pasting()
    {
        await StartAsync();
        _hotkey.PressChord();
        await WaitForState(DictationState.Arming);
        _transcriber.CompleteConnect();
        await WaitForState(DictationState.Recording);
        _capture.Emit(1);
        _transcriber.RaiseTurn(0, "the start of a longer", endOfTurn: false);
        _transcriber.ShutdownError = new System.Net.WebSockets.WebSocketException("Streaming connection lost during shutdown");
        _clock.Advance(TimeSpan.FromSeconds(2));
        _hotkey.ReleaseChord();
        await WaitForIdleSession();

        Assert.Null(_inserter.LastText);
        var record = Assert.Single(_history.Records);
        Assert.Equal(RecordStatus.Failed, record.Status);
        Assert.NotNull(record.AudioPath);
        Assert.Contains(_notifier.Toasts, t => t.Title == "Network dropped");
        Assert.Equal([record.Id], _retries.Scheduled);
    }

    [Fact]
    public async Task Fault_after_release_without_summary_is_not_pasted()
    {
        await StartAsync();
        _hotkey.PressChord();
        await WaitForState(DictationState.Arming);
        _transcriber.CompleteConnect();
        await WaitForState(DictationState.Recording);
        _capture.Emit(1);
        _transcriber.RaiseTurn(0, "cut off", endOfTurn: false);
        _transcriber.FaultBeforeShutdown = true;
        _clock.Advance(TimeSpan.FromSeconds(2));
        _hotkey.ReleaseChord();
        await WaitForIdleSession();

        Assert.Null(_inserter.LastText);
        Assert.Equal(RecordStatus.Failed, Assert.Single(_history.Records).Status);
    }

    [Fact]
    public async Task Paste_mode_follows_the_window_the_text_lands_in()
    {
        await _settings.UpdateAsync(s => s.AppRules = [new Core.Rules.AppRule { ProcessGlob = "WINWORD", PasteMode = PasteMode.CtrlShiftV }]);
        await StartAsync();
        _hotkey.PressChord();
        await WaitForState(DictationState.Arming);
        _transcriber.CompleteConnect();
        await WaitForState(DictationState.Recording);
        _capture.Emit(1);
        _transcriber.RaiseTurn(0, "Moved windows.", endOfTurn: true, formatted: true);
        _foreground.Context = new ForegroundContext(99, 8, "WINWORD", "Document1 - Word", null, true, false, "uia:Document");
        _clock.Advance(TimeSpan.FromSeconds(2));
        _hotkey.ReleaseChord();
        await WaitForIdleSession();

        Assert.Equal(PasteMode.CtrlShiftV, _inserter.LastPasteMode);
    }

    [Fact]
    public async Task A_drop_mid_recording_keeps_the_words_and_the_audio_even_with_store_audio_off()
    {
        await _settings.UpdateAsync(s => s.StoreAudio = false);
        await StartAsync();
        _hotkey.PressChord();
        await WaitForState(DictationState.Arming);
        _transcriber.CompleteConnect();
        await WaitForState(DictationState.Recording);
        _capture.Emit(1);
        _transcriber.RaiseTurn(0, "Half a sentence.", endOfTurn: true);
        await WaitFor(() => _hub.Current.LiveText == "Half a sentence.", "live text");
        _transcriber.Fault(new System.Net.WebSockets.WebSocketException("dropped"));
        await WaitFor(() => _hub.Current.StreamOffline, "offline shown");
        _capture.Emit(2);
        _clock.Advance(TimeSpan.FromSeconds(2));
        _hotkey.ReleaseChord();
        await WaitForState(DictationState.Finalising); // the release is handled before the clock moves on
        _clock.Advance(DictationOrchestrator.ReleaseReconnectGrace + TimeSpan.FromSeconds(1));
        await WaitForIdleSession();

        var record = Assert.Single(_history.Records);
        Assert.Equal(RecordStatus.Failed, record.Status);
        Assert.Equal("Half a sentence.", record.RawTranscript);
        // Kept for the retry even with "Store audio" off; it goes once the retry has transcribed it.
        Assert.NotNull(record.AudioPath);
        Assert.Equal([record.Id], _retries.Scheduled);
    }

    [Fact]
    public async Task A_discard_while_offline_stops_reconnecting()
    {
        await StartAsync();
        _hotkey.PressChord();
        await WaitForState(DictationState.Arming);
        _transcriber.FailConnect(new System.Net.WebSockets.WebSocketException("offline"));
        await WaitFor(() => _hub.Current.StreamOffline, "offline shown");
        _hotkey.Escape();
        await WaitForIdleSession();
        var calls = _transcriber.ConnectCalls;

        // Time passes and the network would be back: the discarded dictation's stream must be gone.
        _clock.Advance(TimeSpan.FromSeconds(30));
        await Task.Delay(200);
        Assert.Equal(calls, _transcriber.ConnectCalls);
        Assert.Empty(_history.Records);
    }

    [Fact]
    public async Task A_backlog_the_server_did_not_process_is_saved_for_a_retry_not_pasted()
    {
        await StartAsync();
        _hotkey.PressChord();
        await WaitForCaptureAsync();
        for (var i = 1; i <= 20; i++)
        {
            _capture.Emit((byte)i); // 2 s said while offline
        }

        _transcriber.FailConnect(new System.Net.WebSockets.WebSocketException("offline"));
        await WaitFor(() => _hub.Current.StreamOffline, "offline shown");
        // The connection comes back at the release: the 2 s go out at once, and the summary says only 0.2 s was processed.
        _transcriber.ProcessedSeconds = 0.2;
        _transcriber.RaiseTurnsOnConnect("Only the start.");
        _clock.Advance(TimeSpan.FromSeconds(2));
        _hotkey.ReleaseChord();
        await WaitForState(DictationState.Finalising);
        await WaitFor(() => _transcriber.ConnectCalls >= 2, "reconnecting");
        _transcriber.CompleteConnect();
        await WaitForIdleSession();

        Assert.Null(_inserter.LastText);
        var record = Assert.Single(_history.Records);
        Assert.Equal(RecordStatus.Failed, record.Status);
        Assert.Contains("catch up", record.FailureReason);
    }

    [Fact]
    public async Task Offline_with_nothing_recorded_only_says_so()
    {
        await StartAsync();
        _hotkey.PressChord();
        await WaitForState(DictationState.Arming);
        _transcriber.FailConnect(new System.Net.WebSockets.WebSocketException("offline"));
        await WaitFor(() => _hub.Current.StreamOffline, "offline shown");
        _clock.Advance(TimeSpan.FromSeconds(2));
        _hotkey.ReleaseChord();
        await WaitForState(DictationState.Finalising); // the release is handled before the clock moves on
        _clock.Advance(DictationOrchestrator.ReleaseReconnectGrace + TimeSpan.FromSeconds(1));
        await WaitForIdleSession();

        Assert.Empty(_history.Records);
        Assert.Empty(_retries.Scheduled);
        Assert.Contains(_notifier.Toasts, t => t.Title == "Network dropped" && t.Message == "Nothing was recorded.");
    }

    [Fact]
    public async Task A_dropped_connection_reconnects_sends_the_unheard_audio_again_and_joins_the_turns()
    {
        await StartAsync();
        _hotkey.PressChord();
        await WaitForState(DictationState.Arming);
        _transcriber.CompleteConnect();
        await WaitForState(DictationState.Recording);
        _capture.Emit(1);
        await WaitFor(() => _transcriber.Sent.Count == 1, "frame 1 sent");
        // Turn 0 closes over frame 1 (0-100 ms); frame 2 belongs to the open turn 1 when the connection drops.
        _transcriber.RaiseTurn(0, "Hello.", endOfTurn: true, formatted: true, endMs: 100);
        _capture.Emit(2);
        await WaitFor(() => _transcriber.Sent.Count == 2, "frame 2 sent");
        _transcriber.RaiseTurn(1, "wor", endOfTurn: false);
        _transcriber.Fault(new System.Net.WebSockets.WebSocketException("dropped"));
        await WaitFor(() => _hub.Current.StreamOffline, "offline shown");
        _capture.Emit(3); // said during the outage
        _clock.Advance(TimeSpan.FromSeconds(1)); // the reconnection delay
        await WaitFor(() => _transcriber.ConnectCalls == 2, "reconnecting");
        lock (_transcriber.Sent)
        {
            _transcriber.Sent.Clear();
        }

        _transcriber.CompleteConnect();
        await WaitFor(() => !_hub.Current.StreamOffline, "back online");
        _capture.Emit(4);
        // Frame 1 is covered by a closed turn; frames 2 and 3 are sent again, then the live frame 4.
        await WaitFor(() => { lock (_transcriber.Sent) { return _transcriber.Sent.SequenceEqual(new byte[] { 2, 3, 4 }); } }, "frames sent again");
        _transcriber.RaiseTurn(0, "World.", endOfTurn: true, formatted: true);
        _clock.Advance(TimeSpan.FromSeconds(2));
        _hotkey.ReleaseChord();
        await WaitForIdleSession();

        Assert.Equal("Hello. World.", Assert.Single(_history.Records).RawTranscript);
        Assert.NotNull(_inserter.LastText);
        Assert.Empty(_retries.Scheduled);
    }

    [Fact]
    public async Task Nothing_heard_writes_no_record_and_removes_audio()
    {
        await StartAsync();
        _hotkey.PressChord();
        await WaitForState(DictationState.Arming);
        _transcriber.CompleteConnect();
        await WaitForState(DictationState.Recording);
        _clock.Advance(TimeSpan.FromSeconds(2));
        _hotkey.ReleaseChord();
        await WaitForIdleSession();

        Assert.Empty(_history.Records);
        Assert.True(_sinks.Last!.Discarded);
        Assert.Equal("Nothing heard", _hub.Current.Badge);
    }

    [Fact]
    public async Task Cleanup_failure_inserts_raw_text_with_badge()
    {
        _post.Fail = true;
        await StartAsync();
        _hotkey.PressChord();
        await WaitForState(DictationState.Arming);
        _transcriber.CompleteConnect();
        await WaitForState(DictationState.Recording);
        _transcriber.RaiseTurn(0, "Raw stays raw.", endOfTurn: true, formatted: true);
        _clock.Advance(TimeSpan.FromSeconds(2));
        _hotkey.ReleaseChord();
        await WaitForIdleSession();

        Assert.Equal("Raw stays raw.", _inserter.LastText);
        Assert.Equal("cleanup skipped", _hub.Current.Badge);
        var record = Assert.Single(_history.Records);
        Assert.Equal(string.Empty, record.CleanedText);
        Assert.Equal("gateway-down", record.FailureReason);
    }

    [Fact]
    public async Task Arrow_keys_override_tone_and_level_and_are_remembered_as_defaults()
    {
        await StartAsync();
        _hotkey.PressChord();
        await WaitForState(DictationState.Arming);
        _transcriber.CompleteConnect();
        await WaitForState(DictationState.Recording);
        _hotkey.Arrow(ArrowDirection.Right);
        await WaitFor(() => _hub.Current.Tone == Tone.Formal, "tone override");
        _hotkey.Arrow(ArrowDirection.Up);
        await WaitFor(() => _hub.Current.CleanupLevel == CleanupLevel.Medium, "level override");
        _transcriber.RaiseTurn(0, "Text.", endOfTurn: true, formatted: true);
        _clock.Advance(TimeSpan.FromSeconds(2));
        _hotkey.ReleaseChord();
        await WaitForIdleSession();

        Assert.Equal(Tone.Formal, _post.LastRequest!.Tone);
        Assert.Equal(CleanupLevel.Medium, _post.LastRequest.Level);
        Assert.Equal(Tone.Formal, _history.Records[0].Tone);

        // No app rule matched "notepad", so the change becomes the new global default.
        await WaitFor(() => _settings.Current.DefaultTone == Tone.Formal && _settings.Current.DefaultCleanupLevel == CleanupLevel.Medium, "remembered defaults");
        await WaitFor(() => _hub.Current.Tone == Tone.Formal, "idle chips show remembered tone");
    }

    [Fact]
    public async Task Style_changes_are_per_dictation_when_remembering_is_off()
    {
        await _settings.UpdateAsync(s => s.RememberStyleChanges = false);
        await StartAsync();
        _hotkey.PressChord();
        await WaitForState(DictationState.Arming);
        _transcriber.CompleteConnect();
        await WaitForState(DictationState.Recording);
        _hotkey.Arrow(ArrowDirection.Right);
        await WaitFor(() => _hub.Current.Tone == Tone.Formal, "tone override");
        _transcriber.RaiseTurn(0, "Text.", endOfTurn: true, formatted: true);
        _clock.Advance(TimeSpan.FromSeconds(2));
        _hotkey.ReleaseChord();
        await WaitForIdleSession();

        Assert.Equal(Tone.Formal, _post.LastRequest!.Tone);
        Assert.Equal(Tone.Neutral, _settings.Current.DefaultTone);
        Assert.Equal(Tone.Neutral, _hub.Current.Tone);
    }

    [Fact]
    public async Task Style_change_under_an_app_rule_updates_that_rule_not_the_defaults()
    {
        await _settings.UpdateAsync(s => s.AppRules = [new Core.Rules.AppRule { ProcessGlob = "notepad", Tone = Tone.Casual, Level = CleanupLevel.High }]);
        await StartAsync();
        _hotkey.PressChord();
        await WaitForState(DictationState.Arming);
        _transcriber.CompleteConnect();
        await WaitForState(DictationState.Recording);
        await WaitFor(() => _hub.Current.Tone == Tone.Casual, "rule applied");
        _hotkey.Arrow(ArrowDirection.Right); // Casual -> Neutral
        await WaitFor(() => _hub.Current.Tone == Tone.Neutral, "tone override");
        _transcriber.RaiseTurn(0, "Text.", endOfTurn: true, formatted: true);
        _clock.Advance(TimeSpan.FromSeconds(2));
        _hotkey.ReleaseChord();
        await WaitForIdleSession();

        await WaitFor(() => _settings.Current.AppRules[0].Tone == Tone.Neutral, "rule updated");
        Assert.Equal(CleanupLevel.High, _settings.Current.AppRules[0].Level);
        Assert.Equal(Tone.Neutral, _settings.Current.DefaultTone);
        Assert.Equal(CleanupLevel.Light, _settings.Current.DefaultCleanupLevel);
    }

    [Fact]
    public async Task Style_change_during_the_window_lookup_wins_over_the_rule_and_is_remembered_for_it()
    {
        await _settings.UpdateAsync(s => s.AppRules = [new Core.Rules.AppRule { ProcessGlob = "notepad", Tone = Tone.Casual, Level = CleanupLevel.High }]);
        var pressed = false;
        _foreground.OnCapture = () =>
        {
            if (pressed)
            {
                return;
            }

            // The bar shows Listening (default Neutral) before the lookup finishes; Right makes it Formal.
            pressed = true;
            _hotkey.Arrow(ArrowDirection.Right);
            Assert.True(SpinWait.SpinUntil(() => _hub.Current.Tone == Tone.Formal, TimeSpan.FromSeconds(5)), "arrow handled during lookup");
        };
        await StartAsync();
        _hotkey.PressChord();
        await WaitForState(DictationState.Arming);
        _transcriber.CompleteConnect();
        await WaitForState(DictationState.Recording);
        _transcriber.RaiseTurn(0, "Text.", endOfTurn: true, formatted: true);
        _clock.Advance(TimeSpan.FromSeconds(2));
        _hotkey.ReleaseChord();
        await WaitForIdleSession();

        // The tone chosen during the lookup is kept; the rule still sets the level, which was not touched.
        Assert.Equal(Tone.Formal, _post.LastRequest!.Tone);
        Assert.Equal(CleanupLevel.High, _post.LastRequest.Level);
        await WaitFor(() => _settings.Current.AppRules[0].Tone == Tone.Formal, "rule updated");
        Assert.Equal(CleanupLevel.High, _settings.Current.AppRules[0].Level);
        Assert.Equal(Tone.Neutral, _settings.Current.DefaultTone);
        Assert.Equal(CleanupLevel.Light, _settings.Current.DefaultCleanupLevel);
    }

    [Fact]
    public async Task Second_chord_press_during_dictation_flashes_and_is_ignored()
    {
        await StartAsync();
        var flashes = 0;
        _hub.Flashed += () => flashes++;
        _hotkey.PressChord();
        await WaitForState(DictationState.Arming);
        _transcriber.CompleteConnect();
        await WaitForState(DictationState.Recording);
        _hotkey.PressChord();
        await WaitFor(() => flashes == 1, "flash");
        Assert.Equal(DictationState.Recording, _orchestrator.State);
        _hotkey.Escape();
        await WaitForIdleSession();
    }

    [Fact]
    public async Task The_cleanup_starts_once_the_closing_turn_is_in_before_the_summary()
    {
        _transcriber.SummaryGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await StartAsync();
        _hotkey.PressChord();
        await WaitForState(DictationState.Arming);
        _transcriber.CompleteConnect();
        await WaitForState(DictationState.Recording);
        _capture.Emit(1);
        _transcriber.RaiseTurn(0, "Early words.", endOfTurn: true, formatted: true);
        _clock.Advance(TimeSpan.FromSeconds(2));
        _hotkey.ReleaseChord();

        // Pasted while the summary is still on its way.
        await WaitFor(() => _inserter.LastText is not null, "pasted before the summary");
        _transcriber.SummaryGate.SetResult();
        await WaitForIdleSession();

        var record = Assert.Single(_history.Records);
        Assert.Equal("Early words.", record.RawTranscript);
        // The summary still sets the billed length (2 s), once it arrives.
        Assert.Equal(CostEstimator.SttCost(_settings.Current.SpeechModel, TimeSpan.FromSeconds(2)) + CostEstimator.LlmCost(null, null, null), record.CostEstimate);
    }

    [Fact]
    public async Task An_automatic_retry_copies_the_text_and_drops_audio_kept_only_for_it()
    {
        await _settings.UpdateAsync(s => s.StoreAudio = false);
        await StartAsync();
        var wav = Path.Combine(_dir, "kept.wav");
        await File.WriteAllBytesAsync(wav, new byte[100]);
        var id = await _history.InsertAsync(new DictationRecord { Status = RecordStatus.Failed, AudioPath = wav, FailureReason = DictationOrchestrator.OfflineReason + "x", CreatedAt = _clock.GetUtcNow(), UpdatedAt = _clock.GetUtcNow() });
        _transcriber.CompleteConnect();
        _transcriber.OnConnected = () => _transcriber.RaiseTurn(0, "Saved words.", endOfTurn: true, formatted: true);
        _capture.CompleteOnStart = true;

        Assert.Equal(RetryResult.Done, await _orchestrator.RetryAutomaticallyAsync(id, lastAttempt: false, CancellationToken.None));
        Assert.Equal("Saved words. [cleaned]", _clipboard.Text);
        Assert.Contains(_notifier.Toasts, t => t.Title == "Saved dictation transcribed");
        Assert.Null((await _history.GetAsync(id))!.AudioPath);
        Assert.False(File.Exists(wav));
    }

    [Fact]
    public async Task An_automatic_retry_long_after_the_dictation_transcribes_without_copying()
    {
        await StartAsync();
        var wav = Path.Combine(_dir, "late.wav");
        await File.WriteAllBytesAsync(wav, new byte[100]);
        var id = await _history.InsertAsync(new DictationRecord { Status = RecordStatus.Failed, AudioPath = wav, CreatedAt = _clock.GetUtcNow(), UpdatedAt = _clock.GetUtcNow() });
        _clock.Advance(TimeSpan.FromMinutes(5));
        _transcriber.CompleteConnect();
        _transcriber.OnConnected = () => _transcriber.RaiseTurn(0, "Late words.", endOfTurn: true, formatted: true);
        _capture.CompleteOnStart = true;

        Assert.Equal(RetryResult.Done, await _orchestrator.RetryAutomaticallyAsync(id, lastAttempt: false, CancellationToken.None));
        Assert.Null(_clipboard.Text);
        var record = await _history.GetAsync(id);
        Assert.Equal(RecordStatus.Transcribed, record!.Status);
        Assert.Contains(_notifier.Toasts, t => t.Title == "Saved dictation transcribed" && t.Message.Contains("in History", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_automatic_retry_of_a_dictation_already_retried_gives_up_quietly()
    {
        await StartAsync();
        var id = await _history.InsertAsync(new DictationRecord { Status = RecordStatus.CopiedOnly, AudioPath = Path.Combine(_dir, "x.wav"), CreatedAt = _clock.GetUtcNow(), UpdatedAt = _clock.GetUtcNow() });

        Assert.Equal(RetryResult.GiveUp, await _orchestrator.RetryAutomaticallyAsync(id, lastAttempt: false, CancellationToken.None));
        Assert.Empty(_notifier.Toasts);
        Assert.False(_transcriber.ConnectStarted);
    }

    [Fact]
    public async Task An_automatic_retry_that_cannot_connect_tries_later_quietly()
    {
        await StartAsync();
        var wav = Path.Combine(_dir, "kept.wav");
        await File.WriteAllBytesAsync(wav, new byte[100]);
        var id = await _history.InsertAsync(new DictationRecord { Status = RecordStatus.Failed, AudioPath = wav, CreatedAt = _clock.GetUtcNow(), UpdatedAt = _clock.GetUtcNow() });
        _transcriber.FailConnect(new System.Net.WebSockets.WebSocketException("offline"));

        Assert.Equal(RetryResult.TryLater, await _orchestrator.RetryAutomaticallyAsync(id, lastAttempt: false, CancellationToken.None));
        Assert.Empty(_notifier.Toasts);
        Assert.True(File.Exists(wav));
    }

    [Fact]
    public async Task Retry_re_streams_audio_and_copies_result()
    {
        await StartAsync();
        var wav = Path.Combine(_dir, "old.wav");
        await File.WriteAllBytesAsync(wav, new byte[100]);
        var id = await _history.InsertAsync(new DictationRecord { Status = RecordStatus.Failed, AudioPath = wav, CreatedAt = _clock.GetUtcNow(), UpdatedAt = _clock.GetUtcNow() });
        _transcriber.CompleteConnect();
        _transcriber.OnConnected = () => _transcriber.RaiseTurn(0, "Recovered text.", endOfTurn: true, formatted: true);
        _capture.CompleteOnStart = true;

        var ok = await _orchestrator.RetryAsync(id, CancellationToken.None);

        Assert.True(ok);
        var record = await _history.GetAsync(id);
        Assert.Equal(RecordStatus.CopiedOnly, record!.Status);
        Assert.Equal("Recovered text. [cleaned]", record.InsertedText);
        Assert.Equal("Recovered text. [cleaned]", _clipboard.Text);

        // Paced at real time (AssemblyAI cannot keep up with a faster stream) and billed for the session, not the audio.
        Assert.Equal(DictationOrchestrator.RetryReplaySpeed, _captures.LastReplaySpeed);
        Assert.Equal(1.0, DictationOrchestrator.RetryReplaySpeed);
        Assert.Equal(CostEstimator.SttCost(_settings.Current.SpeechModel, TimeSpan.FromSeconds(2)), record.CostEstimate);
    }

    [Fact]
    public async Task Retry_that_ends_without_a_summary_keeps_the_earlier_words_and_stays_retryable()
    {
        await StartAsync();
        var wav = Path.Combine(_dir, "old.wav");
        await File.WriteAllBytesAsync(wav, new byte[100]);
        var id = await _history.InsertAsync(new DictationRecord { Status = RecordStatus.Failed, AudioPath = wav, RawTranscript = "the earlier, longer words", CreatedAt = _clock.GetUtcNow(), UpdatedAt = _clock.GetUtcNow() });
        _transcriber.CompleteConnect();
        _transcriber.OnConnected = () => _transcriber.RaiseTurn(0, "The earlier", endOfTurn: false);
        _transcriber.NoTermination = true;
        _capture.CompleteOnStart = true;

        var ok = await _orchestrator.RetryAsync(id, CancellationToken.None);

        Assert.False(ok);
        var record = await _history.GetAsync(id);
        Assert.Equal(RecordStatus.Failed, record!.Status);
        Assert.Equal("the earlier, longer words", record.RawTranscript);
        Assert.Contains("did not finish", record.FailureReason);
        Assert.Null(_clipboard.Text);
        Assert.Contains(_notifier.Toasts, t => t.Title == "Retry failed");
    }

    [Fact]
    public async Task Cost_is_estimated_from_the_billed_session_not_the_audio_length()
    {
        await StartAsync();
        await DictateAsync("Billed.");

        // The fake session reports 1.5 s of audio in a 2 s session: AssemblyAI bills the session.
        Assert.Equal(CostEstimator.SttCost(_settings.Current.SpeechModel, TimeSpan.FromSeconds(2)) + CostEstimator.LlmCost("fake-model", 50, 10), Assert.Single(_history.Records).CostEstimate);
    }

    // ---- fakes -------------------------------------------------------------------------------------

    private sealed class FakeHotkey : IHotkeyService
    {
        public event Action? ChordDown;

        public event Action<ChordRelease>? ChordUp;

        public event Action? EscapePressed;

        public event Action<ArrowDirection>? ArrowPressed;

        public event Action? ShortenPressed;

        public event Action<nint, TypedKey, char?>? KeyTyped;

        public bool IsChordHeld { get; private set; }

        public bool Enabled { get; set; } = true;

        public bool Configured { get; private set; }

        public void Configure(HotkeyChord chord) => Configured = true;

        public void PressChord()
        {
            IsChordHeld = true;
            ChordDown?.Invoke();
        }

        public void ReleaseChord(ChordRelease release = ChordRelease.Hold)
        {
            IsChordHeld = false;
            ChordUp?.Invoke(release);
        }

        public void Escape() => EscapePressed?.Invoke();

        public void Arrow(ArrowDirection d) => ArrowPressed?.Invoke(d);

        public void Tab() => ShortenPressed?.Invoke();

        public void Type(nint window, TypedKey key, char? character = null) => KeyTyped?.Invoke(window, key, character);
    }

    private sealed class FakeCapture : IAudioCapture
    {
        public event Action<AudioFrame>? FrameCaptured;

        public event Action<Exception>? Faulted;

        public event Action? Completed;

        public bool IsRunning { get; private set; }

        public bool CompleteOnStart { get; set; }

        /// <summary>When set, Start throws it, like a microphone that cannot be opened.</summary>
        public Exception? StartError { get; set; }

        /// <summary>When set, Stop delivers one last frame of this fill first, like the microphone's partial tail.</summary>
        public byte? FrameOnStop { get; set; }

        public void Start()
        {
            if (StartError is { } error)
            {
                throw error;
            }

            IsRunning = true;
            if (CompleteOnStart)
            {
                Task.Run(() =>
                {
                    Emit(1);
                    Completed?.Invoke();
                });
            }
        }

        public void Stop()
        {
            if (IsRunning && FrameOnStop is { } fill)
            {
                Emit(fill);
            }

            IsRunning = false;
        }

        public void Dispose() => Stop();

        /// <summary>A frame from the microphone; like a real one, nothing arrives once it is stopped.</summary>
        public void Emit(byte fill)
        {
            if (!IsRunning)
            {
                return;
            }

            var bytes = new byte[AudioFrame.BytesPerFrame];
            Array.Fill(bytes, fill);
            FrameCaptured?.Invoke(new AudioFrame(bytes, 0.5f, TimeSpan.Zero));
        }

        public void Fault(Exception ex) => Faulted?.Invoke(ex);
    }

    private sealed class FakeCaptureFactory(FakeCapture capture) : IAudioCaptureFactory
    {
        public double? LastReplaySpeed { get; private set; }

        public IAudioCapture CreateMicrophone(string? deviceId) => capture;

        public IAudioCapture CreateWavReplay(string wavPath, double speed)
        {
            LastReplaySpeed = speed;
            return capture;
        }
    }

    private sealed class MemorySink(string path, Func<int>? probe) : IAudioSink
    {
        public string Path { get; } = path;

        public long BytesWritten { get; private set; }

        public bool Completed { get; private set; }

        public bool Discarded { get; private set; }

        /// <summary>What the factory's probe said when the recording was finished (the number of saved records, say).</summary>
        public int? ProbeAtComplete { get; private set; }

        public void Write(ReadOnlySpan<byte> pcm16) => BytesWritten += pcm16.Length;

        public void Complete()
        {
            Completed = true;
            ProbeAtComplete = probe?.Invoke();
        }

        public void Discard() => Discarded = true;

        public void Dispose()
        {
        }
    }

    private sealed class FakeSinkFactory : IAudioSinkFactory
    {
        public MemorySink? Last { get; private set; }

        public Func<int>? Probe { get; set; }

        public IAudioSink Create(string path) => Last = new MemorySink(path, Probe);
    }

    private sealed class FakeTranscriber : IStreamingTranscriber
    {
        private TaskCompletionSource<BeginMessage> _connect = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public event Action<TurnMessage>? TurnReceived;

        public event Action<Exception>? Faulted;

        public bool IsConnected { get; private set; }

        public TimeSpan? ConnectLatency => TimeSpan.FromMilliseconds(5);

        public int FramesReceived { get; private set; }

        /// <summary>The fill byte of every frame sent, in order.</summary>
        public List<byte> Sent { get; } = [];

        public int ConnectCalls => Volatile.Read(ref _connectCalls);

        private int _connectCalls;

        public bool ShutdownCalled { get; private set; }

        public bool Aborted { get; private set; }

        public Action? OnConnected { get; set; }

        public void CompleteConnect() => _connect.TrySetResult(new BeginMessage { Id = "s1" });

        /// <summary>The transcript the server returns for audio that was buffered before Begin.</summary>
        public void RaiseTurnsOnConnect(string text) => OnConnected = () => RaiseTurn(0, text, endOfTurn: true, formatted: true);

        public void FailConnect(Exception ex) => _connect.TrySetException(ex);

        public void RaiseTurn(int order, string text, bool endOfTurn, bool formatted = false, double? endMs = null) =>
            TurnReceived?.Invoke(new TurnMessage { TurnOrder = order, Utterance = text, Transcript = text, EndOfTurn = endOfTurn, TurnIsFormatted = formatted, Words = endMs is { } end ? [new WordInfo { Text = text, End = end }] : null });

        public void Fault(Exception ex) => Faulted?.Invoke(ex);

        public bool ConnectStarted { get; private set; }

        public SessionOptions? Options { get; private set; }

        public async Task<BeginMessage> ConnectAsync(SessionOptions options, CancellationToken ct)
        {
            ConnectStarted = true;
            Interlocked.Increment(ref _connectCalls);
            Options = options;
            var begin = await _connect.Task.WaitAsync(ct);
            IsConnected = true;
            OnConnected?.Invoke();
            return begin;
        }

        public ValueTask SendAudioAsync(ReadOnlyMemory<byte> pcm16, CancellationToken ct)
        {
            if (pcm16.Length == AudioFrame.BytesPerFrame && pcm16.Span[0] != 0)
            {
                FramesReceived++;
                lock (Sent)
                {
                    Sent.Add(pcm16.Span[0]);
                }
            }

            return ValueTask.CompletedTask;
        }

        public IReadOnlyList<string>? UpdatedTerms { get; private set; }

        public Task UpdateConfigurationAsync(IReadOnlyList<string>? keyterms, string? prompt, CancellationToken ct)
        {
            UpdatedTerms = keyterms;
            return Task.CompletedTask;
        }

        /// <summary>When set, shutdown fails like a socket that dropped during the handshake.</summary>
        public Exception? ShutdownError { get; set; }

        /// <summary>Raise a socket fault after the release, when the session no longer awaits it, and return no summary.</summary>
        public bool FaultBeforeShutdown { get; set; }

        /// <summary>The handshake hits its cap without a Termination summary (and without a fault).</summary>
        public bool NoTermination { get; set; }

        /// <summary>The audio the Termination summary says was processed.</summary>
        public double ProcessedSeconds { get; set; } = 1.5;

        /// <summary>When set, the closing turn is reported at once and the summary waits for this gate (the real order).</summary>
        public TaskCompletionSource? SummaryGate { get; set; }

        public async Task<TerminationMessage?> ShutdownAsync(TimeSpan hardCap, CancellationToken ct, Action? turnsClosed = null)
        {
            if (SummaryGate is { } gate)
            {
                ShutdownCalled = true;
                IsConnected = false;
                turnsClosed?.Invoke();
                await gate.Task;
                return new TerminationMessage { AudioDurationSeconds = 1.5, SessionDurationSeconds = 2 };
            }

            return await ShutdownWithoutTurnsAsync();
        }

        private Task<TerminationMessage?> ShutdownWithoutTurnsAsync()
        {
            ShutdownCalled = true;
            IsConnected = false;
            if (ShutdownError is { } error)
            {
                return Task.FromException<TerminationMessage?>(error);
            }

            if (FaultBeforeShutdown)
            {
                Fault(new System.Net.WebSockets.WebSocketException("socket dropped"));
                return Task.FromResult<TerminationMessage?>(null);
            }

            if (NoTermination)
            {
                return Task.FromResult<TerminationMessage?>(null);
            }

            return Task.FromResult<TerminationMessage?>(new TerminationMessage { AudioDurationSeconds = ProcessedSeconds, SessionDurationSeconds = 2 });
        }

        public Task AbortAsync()
        {
            Aborted = true;
            IsConnected = false;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            _connect = new TaskCompletionSource<BeginMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<string> _messages = new();

        public IReadOnlyCollection<string> Messages => _messages;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _messages.Enqueue(formatter(state, exception));
    }

    private sealed class FakeTranscriberFactory(FakeTranscriber transcriber) : IStreamingTranscriberFactory
    {
        public IStreamingTranscriber Create() => transcriber;
    }

    private sealed class FakeForeground : IForegroundContextProvider
    {
        public ForegroundContext Context { get; set; } = new(42, 7, "notepad", "Untitled - Notepad", null, true, false, "uia:Edit");

        /// <summary>Called on every lookup, so a test can see what was already running at that moment.</summary>
        public Action? OnCapture { get; set; }

        public ForegroundContext Capture()
        {
            OnCapture?.Invoke();
            return Context;
        }

        /// <summary>What the focused control reports before its caret; null means it does not say.</summary>
        public string? TextBeforeCaret { get; set; }

        public ForegroundContext? CaretTarget { get; private set; }

        public string? ReadTextBeforeCaret(ForegroundContext target)
        {
            CaretTarget = target;
            return TextBeforeCaret;
        }
    }

    private sealed class FakeInserter : ITextInserter
    {
        public string? LastText { get; private set; }

        public PasteMode? LastPasteMode { get; private set; }

        /// <summary>What the paste reports (Inserted by default).</summary>
        public InsertionResult Result { get; set; } = new(InsertionOutcome.Inserted);

        public Task<InsertionResult> InsertAsync(string text, ForegroundContext target, PasteMode pasteMode, CancellationToken ct)
        {
            LastText = text;
            LastPasteMode = pasteMode;
            return Task.FromResult(Result);
        }
    }

    private sealed class FakeClipboard : IClipboard
    {
        public string? Text { get; private set; }

        public Task SetTextAsync(string text, CancellationToken ct = default)
        {
            Text = text;
            return Task.CompletedTask;
        }

        public Task<string?> GetTextAsync(CancellationToken ct = default) => Task.FromResult(Text);
    }

    private sealed class FakeNotifier : INotifier
    {
        public List<(string Title, string Message, ToastKind Kind)> Toasts { get; } = [];

        public void Toast(string title, string message, ToastKind kind = ToastKind.Info, string? actionUri = null) => Toasts.Add((title, message, kind));
    }

    private sealed class FakePostProcessor : ITextPostProcessor
    {
        public bool Fail { get; set; }

        /// <summary>When set, cleanup waits for it, holding the session in PostProcessing.</summary>
        public TaskCompletionSource? Gate { get; set; }

        /// <summary>A recurring settings problem the cleanup reports (rejected key, blocked or retired model).</summary>
        public string? Problem { get; set; }

        public PostProcessRequest? LastRequest { get; private set; }

        public async Task<PostProcessResult> ProcessAsync(string rawTranscript, PostProcessRequest request, CancellationToken ct)
        {
            LastRequest = request;
            if (Gate is { } gate)
            {
                await gate.Task.WaitAsync(ct);
            }

            return Fail
                ? new PostProcessResult(rawTranscript, false, null, "gateway-down", ConfigurationProblem: Problem)
                : new PostProcessResult(rawTranscript + " [cleaned]", true, "fake-model", null, 50, 10, Problem);
        }
    }

    private sealed class InMemoryHistory : IHistoryRepository
    {
        private long _next = 1;

        public List<DictationRecord> Records { get; } = [];

        public Task InitialiseAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task<long> InsertAsync(DictationRecord record, CancellationToken ct = default)
        {
            record.Id = _next++;
            Records.Add(record);
            return Task.FromResult(record.Id);
        }

        public Task UpdateAsync(DictationRecord record, CancellationToken ct = default)
        {
            var i = Records.FindIndex(r => r.Id == record.Id);
            if (i >= 0)
            {
                Records[i] = record;
            }

            return Task.CompletedTask;
        }

        public Task UpdateCostAsync(long id, decimal cost)
        {
            Records.Single(r => r.Id == id).CostEstimate = cost;
            return Task.CompletedTask;
        }

        public Task<DictationRecord?> GetAsync(long id, CancellationToken ct = default) => Task.FromResult(Records.FirstOrDefault(r => r.Id == id));

        public Task<IReadOnlyList<DictationRecord>> SearchAsync(string? query, int limit = 200, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DictationRecord>>(Records.ToArray());

        public Task<DictationRecord?> GetLatestAsync(CancellationToken ct = default) => Task.FromResult(Records.LastOrDefault());

        public Task DeleteAsync(long id, CancellationToken ct = default)
        {
            Records.RemoveAll(r => r.Id == id);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>> DeleteOlderThanAsync(DateTimeOffset olderThan, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>([]);

        public Task<IReadOnlyList<string>> ClearAudioOlderThanAsync(DateTimeOffset olderThan, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>([]);

        public Task<HistoryStats> GetStatsAsync(CancellationToken ct = default) => Task.FromResult(new HistoryStats(Records.Count, 0, 0, 0));

        public Task<IReadOnlyList<string>> DeleteAllAsync(CancellationToken ct = default)
        {
            Records.Clear();
            return Task.FromResult<IReadOnlyList<string>>([]);
        }

        public Task<IReadOnlyList<string>> GetReferencedAudioPathsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>(Records.Where(r => r.AudioPath is not null).Select(r => r.AudioPath!).ToArray());
    }
}
