using System.Text;

namespace ModularAudioRouter.Core.Media;

public readonly record struct MidiNoteEvent(
    double StartSeconds,
    double EndSeconds,
    int NoteNumber,
    float Velocity,
    int TrackIndex,
    int Channel);

public sealed record MidiTrackInfo(
    int TrackIndex,
    string Name,
    int NoteCount);

public sealed class MidiSongData
{
    public string Name { get; }
    public double DurationSeconds { get; }
    public double InitialBpm { get; }
    public IReadOnlyList<MidiTrackInfo> Tracks { get; }
    public MidiNoteEvent[] Notes { get; } // Sorted by StartSeconds

    public MidiSongData(
        string name,
        double durationSeconds,
        double initialBpm,
        IReadOnlyList<MidiTrackInfo> tracks,
        MidiNoteEvent[] notes)
    {
        Name = name;
        DurationSeconds = Math.Max(0.1, durationSeconds);
        InitialBpm = Math.Clamp(initialBpm, 20.0, 320.0);
        Tracks = tracks;
        Notes = notes;
    }
}

/// <summary>
/// Pure-C# zero-dependency Standard MIDI File (SMF Type 0 &amp; Type 1) parser.
/// Parses MThd / MTrk chunks, running status, VLQ delta ticks, Tempo Maps (0xFF 0x51),
/// Track Names (0xFF 0x03), and Note On/Off pairs into exact wall-clock seconds.
/// </summary>
public static class MidiFileParser
{
    public static MidiSongData ParseFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            throw new FileNotFoundException("MIDI file not found.", filePath);
        }

        byte[] bytes = File.ReadAllBytes(filePath);
        return ParseBytes(bytes, Path.GetFileNameWithoutExtension(filePath));
    }

    public static MidiSongData ParseBytes(ReadOnlySpan<byte> data, string fallbackName = "MIDI Song")
    {
        int pos = 0;
        if (data.Length < 14 ||
            data[0] != (byte)'M' || data[1] != (byte)'T' || data[2] != (byte)'h' || data[3] != (byte)'d')
        {
            throw new InvalidDataException("Not a valid Standard MIDI File (missing MThd header).");
        }

        pos = 4;
        uint headerLen = ReadUInt32BE(data, ref pos);
        if (headerLen < 6 || pos + (int)headerLen > data.Length)
        {
            throw new InvalidDataException("Invalid MIDI header length.");
        }

        ushort format = ReadUInt16BE(data, ref pos);
        ushort trackCount = ReadUInt16BE(data, ref pos);
        ushort division = ReadUInt16BE(data, ref pos);
        pos = 8 + (int)headerLen;

        if ((division & 0x8000) != 0)
        {
            // SMPTE timing fallback
            division = 480;
        }
        int ppqn = Math.Max(1, (int)division);

        var tempoChanges = new List<(long Tick, double MicrosPerQuarter)> { (0L, 500_000.0) }; // Default 120 BPM
        var rawNotes = new List<(long StartTick, long EndTick, int Note, float Vel, int TrackIdx, int Ch)>();
        var trackNames = new Dictionary<int, string>();
        var trackNoteCounts = new Dictionary<int, int>();

        int parsedTrackIdx = 0;
        while (pos + 8 <= data.Length && parsedTrackIdx < Math.Max(1, (int)trackCount))
        {
            string chunkTag = Encoding.ASCII.GetString(data.Slice(pos, 4));
            pos += 4;
            uint chunkLen = ReadUInt32BE(data, ref pos);
            int chunkEnd = Math.Min(data.Length, pos + (int)chunkLen);

            if (chunkTag != "MTrk")
            {
                pos = chunkEnd;
                continue;
            }

            ParseTrack(
                data.Slice(pos, chunkEnd - pos),
                parsedTrackIdx,
                tempoChanges,
                rawNotes,
                trackNames,
                trackNoteCounts);

            parsedTrackIdx++;
            pos = chunkEnd;
        }

        // Build sorted tempo map (Tick -> Cumulative Seconds)
        tempoChanges.Sort((a, b) => a.Tick.CompareTo(b.Tick));
        var tempoSegments = new List<(long Tick, double SecondsAtTick, double SecPerTick)>(tempoChanges.Count);
        long curTick = 0;
        double curSec = 0.0;
        double curSecPerTick = 500_000.0 / 1_000_000.0 / ppqn;

        foreach (var tc in tempoChanges)
        {
            if (tc.Tick > curTick)
            {
                curSec += (tc.Tick - curTick) * curSecPerTick;
                curTick = tc.Tick;
            }
            curSecPerTick = (tc.MicrosPerQuarter / 1_000_000.0) / ppqn;
            if (tempoSegments.Count > 0 && tempoSegments[^1].Tick == curTick)
            {
                tempoSegments[^1] = (curTick, curSec, curSecPerTick);
            }
            else
            {
                tempoSegments.Add((curTick, curSec, curSecPerTick));
            }
        }

        double TickToSeconds(long tick)
        {
            int segIdx = 0;
            for (int i = 1; i < tempoSegments.Count; i++)
            {
                if (tempoSegments[i].Tick <= tick) segIdx = i;
                else break;
            }
            var seg = tempoSegments[segIdx];
            return seg.SecondsAtTick + (tick - seg.Tick) * seg.SecPerTick;
        }

        var notes = new MidiNoteEvent[rawNotes.Count];
        double maxSec = 0.0;
        for (int i = 0; i < rawNotes.Count; i++)
        {
            var rn = rawNotes[i];
            double s = TickToSeconds(rn.StartTick);
            double e = Math.Max(s + 0.02, TickToSeconds(rn.EndTick));
            notes[i] = new MidiNoteEvent(s, e, rn.Note, rn.Vel, rn.TrackIdx, rn.Ch);
            if (e > maxSec) maxSec = e;
        }

        Array.Sort(notes, (a, b) =>
        {
            int cmp = a.StartSeconds.CompareTo(b.StartSeconds);
            return cmp != 0 ? cmp : a.NoteNumber.CompareTo(b.NoteNumber);
        });

        var tracks = new List<MidiTrackInfo>();
        for (int t = 0; t < parsedTrackIdx; t++)
        {
            int nc = trackNoteCounts.TryGetValue(t, out int c) ? c : 0;
            if (nc == 0 && parsedTrackIdx > 1) continue;
            string nm = trackNames.TryGetValue(t, out string? tName) && !string.IsNullOrWhiteSpace(tName)
                ? tName
                : $"Track {t + 1}";
            tracks.Add(new MidiTrackInfo(t, nm, nc));
        }

        double initialBpm = tempoChanges.Count > 0
            ? 60_000_000.0 / Math.Max(50_000.0, tempoChanges[0].MicrosPerQuarter)
            : 120.0;

        // Round duration cleanly up slightly for smooth looping
        double totalDur = maxSec > 0.1 ? maxSec : 4.0;
        return new MidiSongData(fallbackName, totalDur, initialBpm, tracks, notes);
    }

    public static MidiSongData BuildBuiltInDemo(int demoIndex)
    {
        int idx = ((demoIndex % 3) + 3) % 3;
        return idx switch
        {
            0 => BuildBachPreludeDemo(),
            1 => BuildFunkBassDemo(),
            _ => BuildDreamyMaj9Demo(),
        };
    }

    private static MidiSongData BuildBachPreludeDemo()
    {
        // Classic C Major -> Dmin7 -> G7 -> C Major arpeggiated prelude motif (2 bars x 4 = 8s @ 120 BPM)
        int[][] chords =
        [
            [48, 52, 55, 60, 64], // C
            [48, 50, 57, 62, 65], // Dm7/C
            [47, 50, 55, 62, 65], // G7/B
            [48, 52, 55, 60, 64], // C
            [48, 52, 57, 64, 69], // Am/C
            [48, 50, 54, 57, 62], // D7/C
            [47, 50, 55, 59, 62], // G
            [48, 52, 55, 60, 67], // C
        ];

        var notes = new List<MidiNoteEvent>();
        double step = 0.125; // 16th note at 120 BPM
        double t = 0.0;
        for (int c = 0; c < chords.Length; c++)
        {
            int[] ch = chords[c];
            // Bass anchor note on Track 1 (lowest note)
            notes.Add(new MidiNoteEvent(t, t + step * 8 - 0.02, ch[0], 0.80f, 1, 0));
            // 8 ascending/repeating arp notes on Track 0
            ReadOnlySpan<int> pattern = [0, 1, 2, 3, 4, 2, 3, 4];
            for (int k = 0; k < pattern.Length; k++)
            {
                int midi = ch[pattern[k]];
                notes.Add(new MidiNoteEvent(t + k * step, t + (k + 0.85) * step, midi, k == 0 ? 0.90f : 0.72f, 0, 0));
            }
            t += step * 8;
        }

        notes.Sort((a, b) => a.StartSeconds.CompareTo(b.StartSeconds));
        return new MidiSongData(
            "Demo: Classic Prelude Arp",
            t,
            120.0,
            [new MidiTrackInfo(0, "Arp Melody", 64), new MidiTrackInfo(1, "Bass Anchor", 8)],
            notes.ToArray());
    }

    private static MidiSongData BuildFunkBassDemo()
    {
        // Syncopated E minor funk bass + clav riff (4 seconds @ 120 BPM)
        (double Step, double Dur, int Note, float Vel)[] bass =
        [
            (0, 0.8, 40, 0.95f), (1.5, 0.4, 40, 0.72f), (2, 0.7, 43, 0.85f), (3, 0.7, 45, 0.82f),
            (4, 0.8, 47, 0.92f), (5.5, 0.4, 45, 0.75f), (6, 0.7, 43, 0.86f), (7, 0.8, 38, 0.88f),
            (8, 0.8, 40, 0.95f), (9.5, 0.4, 52, 0.90f), (10, 0.7, 50, 0.84f), (11, 0.7, 47, 0.82f),
            (12, 0.8, 45, 0.90f), (13.5, 0.4, 43, 0.78f), (14, 0.7, 42, 0.85f), (15, 0.8, 43, 0.88f),
        ];

        double unit = 0.25; // 8th note at 120 BPM
        var notes = new List<MidiNoteEvent>();
        foreach (var b in bass)
        {
            notes.Add(new MidiNoteEvent(b.Step * unit, (b.Step + b.Dur) * unit, b.Note, b.Vel, 0, 0));
        }

        return new MidiSongData(
            "Demo: Syncopated Funk Bass",
            16 * unit,
            120.0,
            [new MidiTrackInfo(0, "Funk Bass", notes.Count)],
            notes.ToArray());
    }

    private static MidiSongData BuildDreamyMaj9Demo()
    {
        // Lush Fmaj9 -> Em7 -> Dm9 -> Cmaj9 melody + bass (8s @ 96 BPM)
        int[][] voicings =
        [
            [41, 53, 57, 60, 64, 67], // Fmaj9
            [40, 52, 55, 59, 62, 67], // Em7
            [38, 50, 53, 57, 60, 64], // Dm9
            [36, 48, 52, 55, 59, 62], // Cmaj9
        ];

        var notes = new List<MidiNoteEvent>();
        double barSec = 2.0;
        for (int b = 0; b < voicings.Length; b++)
        {
            double t0 = b * barSec;
            int[] v = voicings[b];
            notes.Add(new MidiNoteEvent(t0, t0 + barSec - 0.05, v[0], 0.82f, 1, 0));
            for (int k = 1; k < v.Length; k++)
            {
                double start = t0 + (k - 1) * 0.34;
                notes.Add(new MidiNoteEvent(start, start + 0.55, v[k], 0.75f, 0, 0));
            }
        }

        notes.Sort((a, b) => a.StartSeconds.CompareTo(b.StartSeconds));
        return new MidiSongData(
            "Demo: Dreamy Maj9 Progression",
            voicings.Length * barSec,
            96.0,
            [new MidiTrackInfo(0, "Upper Melody", 20), new MidiTrackInfo(1, "Sub Bass", 4)],
            notes.ToArray());
    }

    private static void ParseTrack(
        ReadOnlySpan<byte> trackData,
        int trackIndex,
        List<(long Tick, double MicrosPerQuarter)> tempoChanges,
        List<(long StartTick, long EndTick, int Note, float Vel, int TrackIdx, int Ch)> rawNotes,
        Dictionary<int, string> trackNames,
        Dictionary<int, int> trackNoteCounts)
    {
        int pos = 0;
        long absTick = 0;
        byte runningStatus = 0;
        var activeNotes = new Dictionary<(int Ch, int Note), (long StartTick, float Vel)>();
        int count = 0;

        while (pos < trackData.Length)
        {
            long delta = ReadVlq(trackData, ref pos);
            absTick += delta;
            if (pos >= trackData.Length) break;

            byte b = trackData[pos];
            byte status;
            if ((b & 0x80) != 0)
            {
                status = b;
                pos++;
                if (status < 0xF0) runningStatus = status;
            }
            else
            {
                status = runningStatus;
                if (status == 0) break;
            }

            if (status == 0xFF) // Meta event
            {
                if (pos >= trackData.Length) break;
                byte metaType = trackData[pos++];
                int metaLen = (int)ReadVlq(trackData, ref pos);
                int metaEnd = Math.Min(trackData.Length, pos + metaLen);

                if (metaType == 0x51 && metaLen == 3 && pos + 3 <= trackData.Length)
                {
                    int micros = (trackData[pos] << 16) | (trackData[pos + 1] << 8) | trackData[pos + 2];
                    if (micros > 0) tempoChanges.Add((absTick, micros));
                }
                else if (metaType == 0x03 && metaLen > 0 && !trackNames.ContainsKey(trackIndex))
                {
                    string name = Encoding.UTF8.GetString(trackData.Slice(pos, metaEnd - pos)).Trim();
                    if (!string.IsNullOrEmpty(name)) trackNames[trackIndex] = name;
                }
                else if (metaType == 0x2F) // End of Track
                {
                    break;
                }

                pos = metaEnd;
            }
            else if (status is 0xF0 or 0xF7) // SysEx
            {
                int syxLen = (int)ReadVlq(trackData, ref pos);
                pos = Math.Min(trackData.Length, pos + syxLen);
            }
            else
            {
                int msgType = status & 0xF0;
                int ch = status & 0x0F;

                if (msgType is 0xC0 or 0xD0)
                {
                    pos = Math.Min(trackData.Length, pos + 1);
                }
                else
                {
                    if (pos + 2 > trackData.Length) break;
                    byte d1 = trackData[pos++];
                    byte d2 = trackData[pos++];

                    if (msgType == 0x90 && d2 > 0) // Note On
                    {
                        var key = (ch, (int)d1);
                        if (activeNotes.TryGetValue(key, out var prev))
                        {
                            rawNotes.Add((prev.StartTick, Math.Max(prev.StartTick + 1, absTick), d1, prev.Vel, trackIndex, ch));
                            count++;
                        }
                        activeNotes[key] = (absTick, d2 / 127f);
                    }
                    else if (msgType == 0x80 || (msgType == 0x90 && d2 == 0)) // Note Off
                    {
                        var key = (ch, (int)d1);
                        if (activeNotes.Remove(key, out var start))
                        {
                            rawNotes.Add((start.StartTick, Math.Max(start.StartTick + 1, absTick), d1, start.Vel, trackIndex, ch));
                            count++;
                        }
                    }
                }
            }
        }

        // Close any still-held notes cleanly at track end
        foreach (var (key, start) in activeNotes)
        {
            rawNotes.Add((start.StartTick, Math.Max(start.StartTick + 1, absTick), key.Note, start.Vel, trackIndex, key.Ch));
            count++;
        }

        trackNoteCounts[trackIndex] = count;
    }

    private static uint ReadUInt32BE(ReadOnlySpan<byte> data, ref int pos)
    {
        uint v = ((uint)data[pos] << 24) | ((uint)data[pos + 1] << 16) | ((uint)data[pos + 2] << 8) | data[pos + 3];
        pos += 4;
        return v;
    }

    private static ushort ReadUInt16BE(ReadOnlySpan<byte> data, ref int pos)
    {
        ushort v = (ushort)((data[pos] << 8) | data[pos + 1]);
        pos += 2;
        return v;
    }

    private static long ReadVlq(ReadOnlySpan<byte> data, ref int pos)
    {
        long value = 0;
        for (int i = 0; i < 4 && pos < data.Length; i++)
        {
            byte b = data[pos++];
            value = (value << 7) | (uint)(b & 0x7F);
            if ((b & 0x80) == 0) break;
        }
        return value;
    }
}
