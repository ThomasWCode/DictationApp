using DictationApp.Core.Settings;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace DictationApp.Windows.Audio;

/// <summary>
/// Keeps one WASAPI capture client initialised while idle, so a dictation only has to call <c>Start()</c>.
/// <para>
/// On DSP microphones such as Intel Smart Sound, <c>IAudioClient.Initialize</c> takes 0.4–1 s, which cut off the
/// first words of every dictation. Measured on such a laptop: first audio 1061 ms after a cold start, 13–96 ms
/// from an initialised client. An initialised but stopped client does not make Windows show the microphone as in
/// use (checked in the privacy registry), so the indicator still appears only while dictating.
/// </para>
/// After each dictation the client is stopped and reset and kept for the next one. Device changes, errors and the
/// "Keep the microphone ready" setting drop it; <see cref="WasapiAudioCapture"/> then falls back to a cold start
/// and a fresh client is prepared in the background.
/// <para>
/// With "Keep the microphone listening" on, the client is not stopped: it keeps running for <see cref="ListenFor"/>
/// after each dictation and after the app starts (a boot counts as a use), with the last <see cref="PreRoll"/> kept in
/// a ring buffer. A stopped client on such a microphone takes ~240 ms to start after a few seconds idle (measured:
/// 226–253 ms, and audio before <c>Start()</c> returns is lost), which still cut off the first word. A running one
/// starts at once, and the pre-roll catches what was said as the hotkey went down.
/// </para>
/// </summary>
public sealed class WarmMicrophone : IMMNotificationClient, IHostedService, IDisposable
{
    private readonly ISettingsStore _settings;
    private readonly ILogger<WarmMicrophone> _logger;
    private readonly object _lock = new();
    private readonly SemaphoreSlim _prepareGate = new(1, 1);
    private MMDeviceEnumerator? _notifications;
    private PreparedMicrophone? _ready;
    private bool _inUse;
    private bool _stale;
    private bool _started;
    private bool _disposed;
    private long _listenUntil;          // Environment.TickCount64 until which the microphone keeps running; 0: not listening
    private bool _listenSetting;
    private int _listenFaults;          // failures while listening since the last dictation: stops retrying after a few
    private Timer? _expiry;

    public WarmMicrophone(ISettingsStore settings, ILogger<WarmMicrophone> logger)
    {
        _settings = settings;
        _logger = logger;
    }

    /// <summary>How long the microphone keeps running after a use when "Keep the microphone listening" is on.</summary>
    public static readonly TimeSpan ListenFor = TimeSpan.FromHours(1);

    /// <summary>
    /// How much audio from before the hotkey press a dictation gets while listening: about as long as pressing the
    /// chord and its detection take, so the first syllable is caught without picking up much of what came before.
    /// </summary>
    public static readonly TimeSpan PreRoll = TimeSpan.FromMilliseconds(300);

    private const int MaxListenFaults = 3;

    private bool Enabled => _settings.Current.KeepMicrophoneReady;

    private bool Listening => Enabled && _settings.Current.KeepMicrophoneListening;

    /// <summary>A dictation leaves the client running when it ends: the microphone keeps listening.</summary>
    public bool KeepsListening => Listening && !_disposed;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _started = true;
            _listenSetting = _settings.Current.KeepMicrophoneListening;
            _expiry = new Timer(OnExpiry);
        }

        if (Listening)
        {
            // The app starts with Windows: a boot is treated as a use, so the first dictation starts at once too.
            RenewListening();
        }

        _settings.Changed += OnSettingsChanged;
        try
        {
            _notifications = new MMDeviceEnumerator();
            _notifications.RegisterEndpointNotificationCallback(this);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Device change notifications unavailable");
        }

        PrepareInBackground();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Hands the prepared client for <paramref name="deviceId"/> (null: default communications device) to one
    /// capture, or returns null when none is ready (disabled, in use, preparing, or prepared for another device).
    /// </summary>
    public PreparedMicrophone? TryAcquire(string? deviceId)
    {
        lock (_lock)
        {
            if (!_started || _disposed || !Enabled || _inUse || _stale || _ready is null || !string.Equals(_ready.RequestedId, deviceId, StringComparison.Ordinal))
            {
                return null;
            }

            if (_ready.Listening)
            {
                if (!_ready.TryStopListeningThread(out var preRoll))
                {
                    _logger.LogDebug("The listening microphone did not hand over in time; opening the device afresh");
                    return null;
                }

                _ready.PreRollAudio = preRoll;
            }

            _inUse = true;
            return _ready;
        }
    }

    /// <summary>
    /// Prepares a client if none is ready. Called after a dictation had to open the device itself, which also
    /// retries a preparation that failed because the device was busy or blocked at the time.
    /// </summary>
    public void RequestPreparation()
    {
        if (Listening)
        {
            RenewListening(); // a dictation on the cold path is a use too
        }

        PrepareInBackground();
    }

    /// <summary>Takes the client back after a dictation; an unhealthy or outdated one is replaced in the background.</summary>
    public void Release(PreparedMicrophone microphone, bool healthy)
    {
        lock (_lock)
        {
            _inUse = false;
            if (!healthy || _stale || !ReferenceEquals(microphone, _ready))
            {
                if (ReferenceEquals(microphone, _ready))
                {
                    _ready = null;
                }

                _stale = false;
                microphone.Dispose();
            }
            else
            {
                _listenFaults = 0;
            }
        }

        if (Listening)
        {
            RenewListening();
        }

        PrepareInBackground();
        StartListeningIfDue();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _expiry?.Dispose();
            _expiry = null;
            if (!_inUse)
            {
                _ready?.Dispose();
                _ready = null;
            }
        }

        _settings.Changed -= OnSettingsChanged;
        if (_notifications is not null)
        {
            try
            {
                _notifications.UnregisterEndpointNotificationCallback(this);
            }
            catch (Exception)
            {
                // Shutting down.
            }

            _notifications.Dispose();
            _notifications = null;
        }
    }

    private void PrepareInBackground() => Task.Run(Prepare);

    private void Prepare()
    {
        // One at a time: a request that waited finds the client ready, or prepares the newer device selection.
        _prepareGate.Wait();
        try
        {
            PrepareCore();
        }
        finally
        {
            _prepareGate.Release();
        }
    }

    private void PrepareCore()
    {
        string? deviceId;
        lock (_lock)
        {
            if (!_started || _disposed || _inUse)
            {
                return;
            }

            deviceId = _settings.Current.MicrophoneDeviceId;
            if (!Enabled)
            {
                _ready?.Dispose();
                _ready = null;
                return;
            }

            if (_ready is not null && !_stale && string.Equals(_ready.RequestedId, deviceId, StringComparison.Ordinal))
            {
                return;
            }
        }

        PreparedMicrophone fresh;
        var started = Environment.TickCount64;
        try
        {
            fresh = PreparedMicrophone.Create(deviceId);
        }
        catch (Exception ex)
        {
            // No microphone, access blocked, or the device is busy: dictations use the cold path, which reports it.
            _logger.LogDebug(ex, "Could not prepare the microphone");
            return;
        }

        bool superseded;
        bool installed;
        lock (_lock)
        {
            // The device selection may have changed while this one was opening.
            superseded = !string.Equals(_settings.Current.MicrophoneDeviceId, deviceId, StringComparison.Ordinal);
            installed = !_disposed && !_inUse && Enabled && !superseded;
            if (installed)
            {
                _ready?.Dispose();
                _ready = fresh;
                _stale = false;
            }
            else
            {
                fresh.Dispose();
            }
        }

        if (superseded)
        {
            _logger.LogDebug("Prepared microphone discarded: the device selection changed meanwhile");
            PrepareInBackground();
            return;
        }

        if (!installed)
        {
            return;
        }

        _logger.LogInformation("Microphone ready on {Device} ({Elapsed} ms){Fallback}", fresh.Name, Environment.TickCount64 - started, fresh.IsFallback ? "; the chosen microphone is not connected" : string.Empty);
        StartListeningIfDue();
    }

    /// <summary>Keeps the microphone running for another <see cref="ListenFor"/>: called on each use.</summary>
    private void RenewListening()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _listenUntil = Environment.TickCount64 + (long)ListenFor.TotalMilliseconds;
            _expiry?.Change(ListenFor, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Starts the ready client running into the pre-roll buffer, if listening is on and its hour has not run out.</summary>
    private void StartListeningIfDue()
    {
        string name;
        lock (_lock)
        {
            if (_disposed || _inUse || _stale || _ready is not { } ready || ready.Listening || !Listening
                || _listenFaults >= MaxListenFaults || Environment.TickCount64 >= _listenUntil)
            {
                return;
            }

            try
            {
                ready.StartListening(PreRoll, OnListenFault);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not keep the microphone listening");
                return;
            }

            name = ready.Name;
        }

        _logger.LogDebug("Microphone listening on {Device} for up to {Minutes:0} min", name, ListenFor.TotalMinutes);
    }

    /// <summary>Stops the running client (it stays initialised), so Windows no longer shows the microphone in use.</summary>
    private void StopListening(string why)
    {
        lock (_lock)
        {
            if (_inUse || _ready is not { Running: true } ready)
            {
                return;
            }

            ready.StopListening();
        }

        _logger.LogInformation("Microphone stopped listening: {Reason}", why);
    }

    private void OnExpiry(object? state)
    {
        lock (_lock)
        {
            if (_inUse || Environment.TickCount64 < _listenUntil)
            {
                return; // in use (its release renews the hour) or renewed meanwhile
            }

            _listenUntil = 0;
        }

        StopListening("unused for " + ListenFor.TotalMinutes.ToString("0") + " min");
    }

    /// <summary>The listening client failed (sleep, device change, privacy switch): replace it, a few times at most.</summary>
    private void OnListenFault(Exception ex) => Task.Run(() =>
    {
        _logger.LogDebug(ex, "The listening microphone failed");
        lock (_lock)
        {
            _listenFaults++;
        }

        Invalidate("the listening microphone failed");
    });

    /// <summary>Drops the prepared client (now, or when the current dictation releases it) and prepares a new one.</summary>
    private void Invalidate(string why)
    {
        lock (_lock)
        {
            if (_ready is null)
            {
                return;
            }

            if (_inUse)
            {
                _stale = true;
                return;
            }

            _ready.Dispose();
            _ready = null;
        }

        _logger.LogDebug("Prepared microphone dropped: {Reason}", why);
        PrepareInBackground();
    }

    private void OnSettingsChanged(AppSettings settings)
    {
        PreparedMicrophone? ready;
        bool listenTurnedOn;
        lock (_lock)
        {
            ready = _ready;
            listenTurnedOn = settings.KeepMicrophoneListening && !_listenSetting;
            _listenSetting = settings.KeepMicrophoneListening;
        }

        if (listenTurnedOn && settings.KeepMicrophoneReady)
        {
            // Turning it on counts as a use: it listens from now.
            lock (_lock)
            {
                _listenFaults = 0;
            }

            RenewListening();
            StartListeningIfDue();
        }
        else if (!settings.KeepMicrophoneListening)
        {
            StopListening("setting turned off");
        }

        if (!settings.KeepMicrophoneReady || (ready is not null && !string.Equals(ready.RequestedId, settings.MicrophoneDeviceId, StringComparison.Ordinal)))
        {
            Invalidate("settings changed");
        }
        else if (ready is null)
        {
            PrepareInBackground();
        }
    }

    // IMMNotificationClient: called on COM threads, so each handler only records the change and returns.
    void IMMNotificationClient.OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (flow == DataFlow.Capture && role == Role.Communications && _ready is { } ready && FollowsDefault(ready.RequestedId, ready.IsFallback))
        {
            Invalidate("default microphone changed");
        }
    }

    /// <summary>
    /// True for a prepared microphone that is the Windows default: none was chosen, or the chosen one is not connected
    /// and the default stands in for it. Either must follow a change of the default.
    /// </summary>
    internal static bool FollowsDefault(string? requestedId, bool isFallback) => requestedId is null || isFallback;

    void IMMNotificationClient.OnDeviceStateChanged(string deviceId, DeviceState newState)
    {
        if (newState != DeviceState.Active && string.Equals(_ready?.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
        {
            Invalidate("microphone disconnected");
        }
        else if (newState == DeviceState.Active && _ready is null)
        {
            PrepareInBackground();
        }
        else if (newState == DeviceState.Active && _ready is { IsFallback: true } fallback && string.Equals(fallback.RequestedId, deviceId, StringComparison.OrdinalIgnoreCase))
        {
            Invalidate("the chosen microphone is connected again");
        }
    }

    void IMMNotificationClient.OnDeviceRemoved(string deviceId)
    {
        if (string.Equals(_ready?.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
        {
            Invalidate("microphone removed");
        }
    }

    void IMMNotificationClient.OnDeviceAdded(string pwstrDeviceId)
    {
    }

    void IMMNotificationClient.OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
    {
    }
}

/// <summary>Opens the chosen microphone, or the default communications one when it is not connected.</summary>
public static class MicrophoneDevice
{
    /// <param name="fallback">True when <paramref name="requestedId"/> named a device that is not connected (unplugged,
    /// disabled, another PC's) and the default communications microphone was opened instead.</param>
    public static MMDevice Open(MMDeviceEnumerator enumerator, string? requestedId, out bool fallback)
    {
        fallback = false;
        if (!string.IsNullOrEmpty(requestedId))
        {
            try
            {
                var device = enumerator.GetDevice(requestedId);
                if (device.State == DeviceState.Active)
                {
                    return device;
                }

                device.Dispose();
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ArgumentException)
            {
                // Not present on this PC.
            }

            fallback = true;
        }

        return enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
    }
}

/// <summary>
/// An initialised WASAPI capture client (shared mode, event driven, 100 ms buffer): stopped, or running into a
/// pre-roll ring buffer while <see cref="WarmMicrophone"/> keeps it listening.
/// </summary>
public sealed class PreparedMicrophone : IDisposable
{
    private Thread? _listenThread;
    private volatile bool _stopListenThread;
    private PreRollBuffer _ring = new(0);

    private PreparedMicrophone(string? requestedId, bool isFallback, MMDevice device, AudioClient client, AudioCaptureClient captureClient, EventWaitHandle bufferReady)
    {
        RequestedId = requestedId;
        IsFallback = isFallback;
        Device = device;
        DeviceId = device.ID;
        Name = device.FriendlyName;
        Client = client;
        CaptureClient = captureClient;
        BufferReady = bufferReady;

        // The mix format is usually WAVEFORMATEXTENSIBLE; the PCM pipeline (like NAudio's WasapiCapture) wants the
        // plain equivalent, e.g. 32-bit IEEE float, 48 kHz, 2 channels.
        var mix = client.MixFormat;
        Format = mix is WaveFormatExtensible extensible ? extensible.ToStandardWaveFormat() : mix;
    }

    /// <summary>The device the settings asked for; null means the default communications device.</summary>
    public string? RequestedId { get; }

    /// <summary>The chosen device was not connected, so this is the default communications microphone.</summary>
    public bool IsFallback { get; }

    public string DeviceId { get; }

    public string Name { get; }

    public MMDevice Device { get; }

    public AudioClient Client { get; }

    public AudioCaptureClient CaptureClient { get; }

    public EventWaitHandle BufferReady { get; }

    public WaveFormat Format { get; }

    /// <summary>The client is started: by a dictation, or listening between dictations.</summary>
    public bool Running { get; set; }

    /// <summary>Running between dictations, with a thread keeping the last moments in the pre-roll buffer.</summary>
    public bool Listening => _listenThread is not null;

    /// <summary>
    /// Audio (in <see cref="Format"/>) from just before the dictation took the client, for the capture to send first;
    /// null when the client was not listening. The capture takes it.
    /// </summary>
    public byte[]? PreRollAudio { get; set; }

    /// <summary>Starts the client if needed and keeps reading it, holding the last <paramref name="preRoll"/> of audio.</summary>
    internal void StartListening(TimeSpan preRoll, Action<Exception> faulted)
    {
        var bytes = (int)(Format.AverageBytesPerSecond * preRoll.TotalSeconds);
        _ring = new PreRollBuffer(Math.Max(Format.BlockAlign, bytes - bytes % Format.BlockAlign));
        if (!Running)
        {
            Client.Start();
            Running = true;
        }

        _stopListenThread = false;
        _listenThread = new Thread(() => ListenLoop(faulted)) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "mic-listen" };
        _listenThread.Start();
    }

    /// <summary>
    /// Stops the listening thread, leaving the client running and anything not yet read in its buffer for the capture
    /// that takes over. False if the thread did not stop in time (it is left to stop by itself).
    /// </summary>
    internal bool TryStopListeningThread(out byte[] preRoll)
    {
        preRoll = [];
        if (_listenThread is not { } thread)
        {
            return true;
        }

        _stopListenThread = true;
        BufferReady.Set();
        if (thread != Thread.CurrentThread && !thread.Join(1000))
        {
            return false;
        }

        _listenThread = null;
        preRoll = _ring.ToArray();
        return true;
    }

    /// <summary>Stops the listening thread and the client; the client stays initialised for the next dictation.</summary>
    internal void StopListening()
    {
        TryStopListeningThread(out _);
        try
        {
            Client.Stop();
            Client.Reset();
        }
        catch (Exception)
        {
            // Already stopped or the device is gone: the next start reports it.
        }

        Running = false;
    }

    private void ListenLoop(Action<Exception> faulted)
    {
        var bytesPerFrame = Format.BlockAlign;
        var scratch = new byte[Math.Max(bytesPerFrame, Format.AverageBytesPerSecond / 5)];
        try
        {
            while (true)
            {
                BufferReady.WaitOne(100);
                if (_stopListenThread)
                {
                    return; // what is still in the client's buffer is the capture's to read
                }

                var packet = CaptureClient.GetNextPacketSize();
                while (packet != 0)
                {
                    var data = CaptureClient.GetBuffer(out var frames, out var flags);
                    var bytes = frames * bytesPerFrame;
                    if (scratch.Length < bytes)
                    {
                        scratch = new byte[bytes];
                    }

                    if ((flags & AudioClientBufferFlags.Silent) != 0)
                    {
                        Array.Clear(scratch, 0, bytes);
                    }
                    else
                    {
                        System.Runtime.InteropServices.Marshal.Copy(data, scratch, 0, bytes);
                    }

                    CaptureClient.ReleaseBuffer(frames);
                    _ring.Add(scratch, bytes);
                    packet = CaptureClient.GetNextPacketSize();
                }
            }
        }
        catch (Exception ex)
        {
            if (!_stopListenThread)
            {
                faulted(ex);
            }
        }
    }

    /// <summary>Opens and initialises the device: the slow part (0.4–1 s on DSP microphones), done while idle.</summary>
    public static PreparedMicrophone Create(string? requestedId)
    {
        using var enumerator = new MMDeviceEnumerator();
        var device = MicrophoneDevice.Open(enumerator, requestedId, out var fallback);
        AudioClient? client = null;
        EventWaitHandle? bufferReady = null;
        try
        {
            client = device.AudioClient;
            // 100 ms of buffer: slack while the listening thread hands the running client to a dictation. In event-driven
            // shared mode the buffer size does not delay the audio; the events still come every engine period.
            client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.EventCallback, 1_000_000, 0, client.MixFormat, Guid.Empty);
            bufferReady = new EventWaitHandle(false, EventResetMode.AutoReset);
            client.SetEventHandle(bufferReady.SafeWaitHandle.DangerousGetHandle());
            return new PreparedMicrophone(requestedId, fallback, device, client, client.AudioCaptureClient, bufferReady);
        }
        catch
        {
            bufferReady?.Dispose();
            client?.Dispose();
            device.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        TryStopListeningThread(out _);
        try
        {
            Client.Stop();
        }
        catch (Exception)
        {
            // Already stopped or the device is gone.
        }

        Client.Dispose();
        BufferReady.Dispose();
        Device.Dispose();
    }
}

/// <summary>A ring buffer holding the newest bytes written to it, oldest first when read. Not thread-safe.</summary>
internal sealed class PreRollBuffer(int capacity)
{
    private readonly byte[] _ring = new byte[capacity];
    private int _end;
    private bool _full;

    public void Add(byte[] source, int count)
    {
        if (_ring.Length == 0)
        {
            return;
        }

        for (var i = Math.Max(0, count - _ring.Length); i < count;)
        {
            var n = Math.Min(count - i, _ring.Length - _end);
            Buffer.BlockCopy(source, i, _ring, _end, n);
            i += n;
            _end += n;
            if (_end == _ring.Length)
            {
                _end = 0;
                _full = true;
            }
        }
    }

    public byte[] ToArray()
    {
        if (!_full)
        {
            return _ring[.._end];
        }

        var result = new byte[_ring.Length];
        Buffer.BlockCopy(_ring, _end, result, 0, _ring.Length - _end);
        Buffer.BlockCopy(_ring, 0, result, _ring.Length - _end, _end);
        return result;
    }
}
