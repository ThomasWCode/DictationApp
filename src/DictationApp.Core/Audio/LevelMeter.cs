namespace DictationApp.Core.Audio;

/// <summary>
/// Turns each frame's peak into the height of the Flow bar's level bars (0..1), scaled to how loudly the user speaks: a
/// quiet voice on a laptop's microphone moves the bars as much as a loud one, and a quiet room leaves them still. A fixed
/// scale could not do both: the same speech peaks 30 dB apart from one microphone, room or distance to the next. Levels
/// are compared in decibels:
/// <list type="bullet">
/// <item>The background noise is the third-quietest of the last <see cref="NoiseFrames"/> frames (three seconds): a pause
/// shows it, a stray quiet frame does not, and a noisier room is picked up within three seconds.</item>
/// <item>A frame <see cref="SpeechAboveNoiseDb"/> above the noise is speech, and moves the average speaking level. The
/// first second of speech sets it outright; after that each frame moves it a little, and a tap or a cough hardly more
/// than a syllable does.</item>
/// <item>The bars are full <see cref="HeadroomDb"/> above the average speaking level, and empty just above the noise but
/// always 12 to 25 dB below that level: ordinary speech fills most of them, a quiet room leaves them still, and a long
/// sentence without a pause (which the noise reading catches up with) keeps them moving.</item>
/// </list>
/// Until it has heard speech the meter has nothing to measure against, and keeps the bars down. The orchestrator keeps one
/// meter for the microphone, so each dictation starts where the last left off. The same meter as the Android app's.
/// </summary>
public sealed class LevelMeter
{
    /// <summary>A peak of about three steps of the 16-bit scale or less: no real microphone in a real room is this quiet.</summary>
    public const float SilenceDb = -80f;

    /// <summary>Frames the noise is read from: three seconds.</summary>
    public const int NoiseFrames = 30;

    /// <summary>The noise is the (this + 1)-th quietest frame, so one or two stray quiet frames cannot pull it down.</summary>
    public const int NoiseRank = 2;

    public const float SpeechAboveNoiseDb = 10f;

    /// <summary>Speech frames averaged plainly before the moving average takes over: the first second of speech.</summary>
    public const int WarmupFrames = 10;

    /// <summary>How far each speech frame moves the average towards itself afterwards, weighting the last second or two.</summary>
    public const float SpeechRate = 0.08f;

    /// <summary>A speech frame moves the average as if it were at most this far from it (a tap, a cough, a pop).</summary>
    public const float OutlierDb = 10f;

    /// <summary>Full bars this far above the average speaking level.</summary>
    public const float HeadroomDb = 5f;

    /// <summary>Empty bars this far above the noise, so a quiet room leaves them still...</summary>
    public const float NoiseMarginDb = 6f;

    /// <summary>...but at least this far below the average speaking level, so speech the noise reading has caught up with shows.</summary>
    public const float EmptyMinBelowSpeechDb = 12f;

    /// <summary>...and at most this far below it, so the quieter syllables of a voice in a silent room do not fill the bars.</summary>
    public const float EmptyMaxBelowSpeechDb = 25f;

    private readonly object _lock = new();
    private readonly float[] _recent = new float[NoiseFrames];
    private readonly float[] _sorted = new float[NoiseFrames];
    private int _count;
    private int _next;
    private float _speech;
    private int _speechFrames;

    /// <summary>Takes the peak (0..1) of the next 100 ms frame and returns the height of the bars for it (0..1).</summary>
    public float Add(float peak)
    {
        var level = peak > 0f ? 20f * MathF.Log10(peak) : float.NegativeInfinity;

        // Digital silence (a microphone starting up, a device switching) is not the room: nothing to show or learn.
        if (level <= SilenceDb)
        {
            return 0f;
        }

        lock (_lock)
        {
            _recent[_next] = level;
            _next = (_next + 1) % NoiseFrames;
            if (_count < NoiseFrames)
            {
                _count++;
            }

            Array.Copy(_recent, _sorted, _count);
            Array.Sort(_sorted, 0, _count);
            var noise = _sorted[Math.Min(NoiseRank, _count - 1)];

            if (level > noise + SpeechAboveNoiseDb)
            {
                if (_speechFrames < WarmupFrames)
                {
                    _speechFrames++;
                    _speech += (level - _speech) / _speechFrames;
                }
                else
                {
                    _speech += Math.Clamp(level - _speech, -OutlierDb, OutlierDb) * SpeechRate;
                }
            }

            if (_speechFrames == 0)
            {
                return 0f;
            }

            var top = _speech + HeadroomDb;
            var bottom = Math.Clamp(noise + NoiseMarginDb, _speech - EmptyMaxBelowSpeechDb, _speech - EmptyMinBelowSpeechDb);
            return Math.Clamp((level - bottom) / (top - bottom), 0f, 1f);
        }
    }
}
