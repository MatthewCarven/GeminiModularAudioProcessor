using System.Text.Json;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Media;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// Standard MIDI File (.mid) Player &amp; Multi-Track CV Sequencer.
/// Loads any SMF Type 0 / Type 1 MIDI file (or plays 3 built-in musical demos), supports track isolation,
/// tempo speed scaling or external Clock sync, looping, scrubbing, and emits calibrated 1V/Oct Top Pitch CV,
/// Gate Out (with clean retrigger dips), Velocity CV, Lowest Bass Pitch CV, and Note Trigger pulses!
/// Zero allocations and zero locks on the real-time audio thread.
/// </summary>
public sealed class MidiFilePlayerModule : ModuleBase
{
    public const int InClockSync = 0;
    public const int InResetTrig = 1;

    public const int OutPitchCv = 0;
    public const int OutGate = 1;
    public const int OutVelocityCv = 2;
    public const int OutBassPitchCv = 3;
    public const int OutNoteTrig = 4;

    public const int ParamSpeed = 0;
    public const int ParamTranspose = 1;
    public const int ParamLoop = 2;
    public const int ParamDemoPreset = 3;

    public static readonly string[] DemoNames =
    [
        "Demo: Classic Prelude Arp",
        "Demo: Syncopated Funk Bass",
        "Demo: Dreamy Maj9 Progression",
    ];

    private MidiSongData _song;
    private string _filePath = string.Empty;
    private string? _statusError;
    private int _selectedTrack = -1; // -1 = All Tracks Merged
    private volatile bool _isPlaying;

    private double _playheadSeconds;
    private double _pendingSeekSeconds = -1.0;
    private float _prevClockIn;
    private float _prevResetIn;
    private int _samplesSinceClock;
    private double _externalSpeedScale = 1.0;

    private int _lastTopNote = 60;
    private int _lastBassNote = 48;
    private float _lastVelocity = 0.8f;
    private int _lastActiveCount;
    private int _retrigDipRemaining;
    private int _noteTrigRemaining;
    private double _lastPlayedStartSec = -1.0;

    private float _livePlayheadSec;
    private int _liveTopMidi = 60;

    public override string TypeId => "midi_player";
    public override string DisplayName => "MIDI File (.mid) Player";
    public override ModuleCategory Category => ModuleCategory.Input;

    public MidiSongData Song => Volatile.Read(ref _song);
    public string FilePath => _filePath;
    public string? StatusError => _statusError;
    public bool IsPlaying => _isPlaying;
    public int SelectedTrackIndex => Volatile.Read(ref _selectedTrack);
    public double PositionSeconds => Volatile.Read(ref _livePlayheadSec);
    public double DurationSeconds => Song.DurationSeconds;
    public int LiveTopMidiNote => Volatile.Read(ref _liveTopMidi);

    public MidiFilePlayerModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InClockSync, "Clock Sync In", PortKind.Cv, PortDirection.Input, "Optional external clock (matches playback speed to incoming clock tempo)"),
                new PortDescriptor(InResetTrig, "Reset Trig", PortKind.Cv, PortDirection.Input, "Rising edge (>0.5) rewinds playhead to 0:00"),
            ],
            [
                new PortDescriptor(OutPitchCv, "Pitch CV (Top)", PortKind.Cv, PortDirection.Output, "1V/Oct primary / highest active MIDI note (0.0 V = C4)"),
                new PortDescriptor(OutGate, "Gate Out", PortKind.Cv, PortDirection.Output, "1.0 V while note active (brief 2 ms dip on new notes for clean ADSR retrigger)"),
                new PortDescriptor(OutVelocityCv, "Velocity CV", PortKind.Cv, PortDirection.Output, "Normalized MIDI note velocity (0..1 V)"),
                new PortDescriptor(OutBassPitchCv, "Bass Pitch CV", PortKind.Cv, PortDirection.Output, "1V/Oct lowest active MIDI note (splits melody & bass automatically)"),
                new PortDescriptor(OutNoteTrig, "Note Trig", PortKind.Cv, PortDirection.Output, "5 ms trigger pulse on every MIDI Note On"),
            ],
            [
                new ParameterDescriptor(ParamSpeed, "speed", "Speed", 0.25f, 2.0f, 1.0f, "x"),
                new ParameterDescriptor(ParamTranspose, "transpose", "Transpose", -24f, 24f, 0f, "st"),
                new ParameterDescriptor(ParamLoop, "loop", "Loop", 0f, 1f, 1f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamDemoPreset, "demo_idx", "Built-In Demo", 0f, DemoNames.Length - 1, 0f, "", ParameterScale.Enum, DemoNames),
            ])
    {
        _song = MidiFileParser.BuildBuiltInDemo(0);
    }

    protected override void OnParameterChanged(int paramIndex, float value)
    {
        if (paramIndex == ParamDemoPreset && string.IsNullOrEmpty(_filePath))
        {
            LoadDemo((int)MathF.Round(value), autoPlay: _isPlaying);
        }
    }

    public bool LoadMidiFile(string path, bool autoPlay = true)
    {
        _statusError = null;
        try
        {
            MidiSongData parsed = MidiFileParser.ParseFile(path);
            _filePath = path.Trim();
            Volatile.Write(ref _song, parsed);
            Volatile.Write(ref _selectedTrack, -1);
            Seek(0.0);
            if (autoPlay) _isPlaying = true;
            return true;
        }
        catch (Exception ex)
        {
            _statusError = ex.Message;
            return false;
        }
    }

    public void LoadDemo(int demoIdx, bool autoPlay = true)
    {
        _statusError = null;
        _filePath = string.Empty;
        Volatile.Write(ref _song, MidiFileParser.BuildBuiltInDemo(demoIdx));
        Volatile.Write(ref _selectedTrack, -1);
        Seek(0.0);
        if (autoPlay) _isPlaying = true;
    }

    public void SetSelectedTrack(int trackIndex)
    {
        Volatile.Write(ref _selectedTrack, trackIndex);
    }

    public void Play() => _isPlaying = true;
    public void Pause() => _isPlaying = false;

    public void Stop()
    {
        _isPlaying = false;
        Seek(0.0);
    }

    public void Seek(double seconds)
    {
        double clamped = Math.Clamp(seconds, 0.0, Math.Max(0.01, Song.DurationSeconds));
        Volatile.Write(ref _pendingSeekSeconds, clamped);
        Volatile.Write(ref _livePlayheadSec, (float)clamped);
    }

    public override void Reset()
    {
        base.Reset();
        _playheadSeconds = 0.0;
        _pendingSeekSeconds = -1.0;
        _prevClockIn = 0f;
        _prevResetIn = 0f;
        _samplesSinceClock = 0;
        _externalSpeedScale = 1.0;
        _retrigDipRemaining = 0;
        _noteTrigRemaining = 0;
        _lastActiveCount = 0;
        _lastPlayedStartSec = -1.0;
        Volatile.Write(ref _livePlayheadSec, 0f);
    }

    public override void Process(in ProcessContext ctx)
    {
        MidiSongData song = Volatile.Read(ref _song);
        MidiNoteEvent[] notes = song.Notes;
        int trackFilter = Volatile.Read(ref _selectedTrack);

        float speed = Math.Clamp(GetParameter(ParamSpeed), 0.25f, 2.0f);
        float transposeSemi = MathF.Round(GetParameter(ParamTranspose));
        bool loop = GetParameter(ParamLoop) >= 0.5f;

        float[]? clockIn = ctx.IsInputConnected(InClockSync) ? ctx.GetCvIn(InClockSync).Values : null;
        float[]? resetIn = ctx.IsInputConnected(InResetTrig) ? ctx.GetCvIn(InResetTrig).Values : null;

        float[] outPitch = ctx.GetCvOut(OutPitchCv).Values;
        float[] outGate = ctx.GetCvOut(OutGate).Values;
        float[] outVel = ctx.GetCvOut(OutVelocityCv).Values;
        float[] outBass = ctx.GetCvOut(OutBassPitchCv).Values;
        float[] outTrig = ctx.GetCvOut(OutNoteTrig).Values;

        double pendingSeek = Interlocked.Exchange(ref _pendingSeekSeconds, -1.0);
        if (pendingSeek >= 0.0)
        {
            _playheadSeconds = pendingSeek;
            _lastPlayedStartSec = pendingSeek - 1e-6;
        }

        double invSr = 1.0 / ctx.SampleRate;
        int dipSamples = Math.Max(8, (int)(0.002 * ctx.SampleRate));   // 2 ms gate retrigger dip
        int trigSamples = Math.Max(8, (int)(0.005 * ctx.SampleRate));  // 5 ms note trigger pulse
        bool playing = _isPlaying;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            if (resetIn is not null)
            {
                float r = resetIn[i];
                if (r >= 0.5f && _prevResetIn < 0.5f)
                {
                    _playheadSeconds = 0.0;
                    _lastPlayedStartSec = -1.0;
                }
                _prevResetIn = r;
            }

            // Optional external clock tempo lock (assumes incoming 8th-note clock from Master Clock)
            if (clockIn is not null)
            {
                _samplesSinceClock++;
                float c = clockIn[i];
                if (c >= 0.5f && _prevClockIn < 0.5f)
                {
                    if (_samplesSinceClock > 64 && _samplesSinceClock < ctx.SampleRate * 3)
                    {
                        double extBpm = 30.0 * ctx.SampleRate / _samplesSinceClock;
                        double ratio = Math.Clamp(extBpm / Math.Max(30.0, song.InitialBpm), 0.25, 3.0);
                        _externalSpeedScale = _externalSpeedScale * 0.65 + ratio * 0.35;
                    }
                    _samplesSinceClock = 0;
                }
                _prevClockIn = c;
            }
            else
            {
                _externalSpeedScale = 1.0;
            }

            if (playing)
            {
                double dt = invSr * speed * _externalSpeedScale;
                double prevT = _playheadSeconds;
                _playheadSeconds += dt;
                if (_playheadSeconds >= song.DurationSeconds)
                {
                    if (loop)
                    {
                        _playheadSeconds %= song.DurationSeconds;
                        _lastPlayedStartSec = -1.0;
                    }
                    else
                    {
                        _playheadSeconds = song.DurationSeconds;
                        _isPlaying = false;
                        playing = false;
                    }
                }

                // Evaluate active notes at current playhead (fast scan on sorted array — typically <= few hundred notes)
                int activeCount = 0;
                int topNote = -1;
                int bassNote = 128;
                float topVel = _lastVelocity;
                bool triggeredNewNote = false;
                double newestStart = _lastPlayedStartSec;

                for (int n = 0; n < notes.Length; n++)
                {
                    ref readonly MidiNoteEvent ev = ref notes[n];
                    if (ev.StartSeconds > _playheadSeconds) break; // Sorted by StartSeconds!
                    if (ev.EndSeconds <= _playheadSeconds) continue;
                    if (trackFilter >= 0 && ev.TrackIndex != trackFilter) continue;

                    activeCount++;
                    if (ev.NoteNumber > topNote)
                    {
                        topNote = ev.NoteNumber;
                        topVel = ev.Velocity;
                    }
                    if (ev.NoteNumber < bassNote)
                    {
                        bassNote = ev.NoteNumber;
                    }

                    if (ev.StartSeconds > _lastPlayedStartSec && ev.StartSeconds >= prevT - 0.002)
                    {
                        triggeredNewNote = true;
                        if (ev.StartSeconds > newestStart) newestStart = ev.StartSeconds;
                    }
                }

                if (activeCount > 0)
                {
                    if (triggeredNewNote)
                    {
                        if (_lastActiveCount > 0) _retrigDipRemaining = dipSamples;
                        _noteTrigRemaining = trigSamples;
                        _lastPlayedStartSec = newestStart;
                    }
                    _lastTopNote = topNote;
                    _lastBassNote = bassNote;
                    _lastVelocity = topVel;
                }
                _lastActiveCount = activeCount;
            }
            else
            {
                _lastActiveCount = 0;
            }

            float topCv = (_lastTopNote - 60 + transposeSemi) / 12.0f;
            float bassCv = (_lastBassNote - 60 + transposeSemi) / 12.0f;
            bool gateOutHigh = playing && _lastActiveCount > 0 && _retrigDipRemaining <= 0;
            if (_retrigDipRemaining > 0) _retrigDipRemaining--;

            float trigVal = 0f;
            if (_noteTrigRemaining > 0)
            {
                trigVal = 1f;
                _noteTrigRemaining--;
            }

            outPitch[i] = topCv;
            outBass[i] = bassCv;
            outGate[i] = gateOutHigh ? 1f : 0f;
            outVel[i] = _lastVelocity;
            outTrig[i] = trigVal;
        }

        Volatile.Write(ref _livePlayheadSec, (float)_playheadSeconds);
        Volatile.Write(ref _liveTopMidi, _lastTopNote);
        UpdateCvMeter(ctx.GetCvOut(OutPitchCv));
    }

    public override void WriteCustomState(Utf8JsonWriter writer)
    {
        writer.WriteString("filePath", _filePath);
        writer.WriteNumber("selectedTrack", Volatile.Read(ref _selectedTrack));
        writer.WriteBoolean("isPlaying", _isPlaying);
    }

    public override void ReadCustomState(JsonElement element)
    {
        if (element.TryGetProperty("filePath", out JsonElement fp) && fp.ValueKind == JsonValueKind.String)
        {
            string? path = fp.GetString();
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                LoadMidiFile(path, autoPlay: false);
            }
        }
        if (element.TryGetProperty("selectedTrack", out JsonElement tr) && tr.TryGetInt32(out int tIdx))
        {
            Volatile.Write(ref _selectedTrack, tIdx);
        }
        if (element.TryGetProperty("isPlaying", out JsonElement pl) && pl.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            _isPlaying = pl.GetBoolean();
        }
    }
}
