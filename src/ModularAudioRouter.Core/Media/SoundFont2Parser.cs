using System.Buffers.Binary;
using System.Text;

namespace ModularAudioRouter.Core.Media;

public sealed class SoundFontZone
{
    public int KeyLow { get; init; } = 0;
    public int KeyHigh { get; init; } = 127;
    public int VelLow { get; init; } = 0;
    public int VelHigh { get; init; } = 127;
    public int SampleStart { get; init; }
    public int SampleEnd { get; init; }
    public int LoopStart { get; init; }
    public int LoopEnd { get; init; }
    public int SampleRate { get; init; } = 44100;
    public int RootKey { get; init; } = 60;
    public float FineTuneCents { get; init; }
    public bool LoopEnabled { get; init; }
    public float Pan { get; init; } // -1..+1
    public float AttackSeconds { get; init; } = 0.008f;
    public float ReleaseSeconds { get; init; } = 0.35f;
}

public sealed class SoundFontPreset
{
    public int Bank { get; }
    public int Program { get; }
    public string Name { get; }
    public IReadOnlyList<SoundFontZone> Zones { get; }

    public string DisplayLabel => $"{Bank:000}:{Program:000} {Name}";

    public SoundFontPreset(int bank, int program, string name, IReadOnlyList<SoundFontZone> zones)
    {
        Bank = bank;
        Program = program;
        Name = name;
        Zones = zones;
    }
}

public sealed class SoundFontBank
{
    public string BankName { get; }
    public float[] SamplePool { get; }
    public IReadOnlyList<SoundFontPreset> Presets { get; }

    public SoundFontBank(string bankName, float[] samplePool, IReadOnlyList<SoundFontPreset> presets)
    {
        BankName = bankName;
        SamplePool = samplePool;
        Presets = presets;
    }
}

/// <summary>
/// Pure-C# zero-dependency SoundFont 2 (.sf2 RIFF/sfbk) parser + built-in synthesized sample bank.
/// Loads 16-bit PCM sample pools and resolves phdr -> pbag/pgen -> inst -> ibag/igen -> shdr zones
/// (key ranges, velocity ranges, root keys, fine tune, loop points, pan, and envelope times).
/// </summary>
public static class SoundFont2Parser
{
    public static SoundFontBank ParseFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            throw new FileNotFoundException("SoundFont (.sf2) file not found.", filePath);
        }

        byte[] bytes = File.ReadAllBytes(filePath);
        return ParseBytes(bytes, Path.GetFileNameWithoutExtension(filePath));
    }

    public static SoundFontBank ParseBytes(ReadOnlySpan<byte> data, string fallbackName = "SoundFont")
    {
        if (data.Length < 12 ||
            Encoding.ASCII.GetString(data.Slice(0, 4)) != "RIFF" ||
            Encoding.ASCII.GetString(data.Slice(8, 4)) != "sfbk")
        {
            throw new InvalidDataException("Not a valid SoundFont 2 (.sf2) file (missing RIFF/sfbk header).");
        }

        string bankName = fallbackName;
        float[] samplePool = [];
        ReadOnlySpan<byte> phdr = default, pbag = default, pgen = default;
        ReadOnlySpan<byte> inst = default, ibag = default, igen = default, shdr = default;

        int pos = 12;
        while (pos + 8 <= data.Length)
        {
            string id = Encoding.ASCII.GetString(data.Slice(pos, 4));
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 4, 4));
            pos += 8;
            int end = Math.Min(data.Length, pos + (int)size);

            if (id == "LIST" && pos + 4 <= end)
            {
                string listType = Encoding.ASCII.GetString(data.Slice(pos, 4));
                int subPos = pos + 4;
                while (subPos + 8 <= end)
                {
                    string subId = Encoding.ASCII.GetString(data.Slice(subPos, 4));
                    uint subSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(subPos + 4, 4));
                    subPos += 8;
                    int subEnd = Math.Min(end, subPos + (int)subSize);
                    ReadOnlySpan<byte> payload = data.Slice(subPos, subEnd - subPos);

                    if (listType == "INFO" && subId == "INAM")
                    {
                        string parsedName = ReadNullTermAscii(payload);
                        if (!string.IsNullOrWhiteSpace(parsedName)) bankName = parsedName;
                    }
                    else if (listType == "sdta" && subId == "smpl")
                    {
                        int count = payload.Length / 2;
                        samplePool = new float[count];
                        for (int i = 0; i < count; i++)
                        {
                            short s16 = BinaryPrimitives.ReadInt16LittleEndian(payload.Slice(i * 2, 2));
                            samplePool[i] = s16 / 32768.0f;
                        }
                    }
                    else if (listType == "pdta")
                    {
                        switch (subId)
                        {
                            case "phdr": phdr = payload; break;
                            case "pbag": pbag = payload; break;
                            case "pgen": pgen = payload; break;
                            case "inst": inst = payload; break;
                            case "ibag": ibag = payload; break;
                            case "igen": igen = payload; break;
                            case "shdr": shdr = payload; break;
                        }
                    }

                    subPos = subEnd + (int)(subSize & 1); // RIFF word alignment
                }
            }

            pos = end + (int)(size & 1);
        }

        if (samplePool.Length == 0 || shdr.Length < 46 || phdr.Length < 38 || inst.Length < 22)
        {
            throw new InvalidDataException("SoundFont (.sf2) is missing required sample or preset tables.");
        }

        // Parse Sample Headers (46 bytes each, last entry is terminal EOS)
        int shdrCount = shdr.Length / 46;
        var samples = new SampleHeader[shdrCount];
        for (int i = 0; i < shdrCount; i++)
        {
            ReadOnlySpan<byte> r = shdr.Slice(i * 46, 46);
            samples[i] = new SampleHeader
            {
                Start = (int)BinaryPrimitives.ReadUInt32LittleEndian(r.Slice(20, 4)),
                End = (int)BinaryPrimitives.ReadUInt32LittleEndian(r.Slice(24, 4)),
                LoopStart = (int)BinaryPrimitives.ReadUInt32LittleEndian(r.Slice(28, 4)),
                LoopEnd = (int)BinaryPrimitives.ReadUInt32LittleEndian(r.Slice(32, 4)),
                SampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(r.Slice(36, 4)),
                OriginalPitch = r[40],
                PitchCorrectionCents = (sbyte)r[41],
            };
        }

        // Parse Instrument Headers (22 bytes each)
        int instCount = Math.Max(0, (inst.Length / 22) - 1);
        var instZonesByIdx = new List<SoundFontZone>[instCount];
        for (int i = 0; i < instCount; i++)
        {
            int bagStart = BinaryPrimitives.ReadUInt16LittleEndian(inst.Slice(i * 22 + 20, 2));
            int bagEnd = BinaryPrimitives.ReadUInt16LittleEndian(inst.Slice((i + 1) * 22 + 20, 2));
            instZonesByIdx[i] = ResolveInstrumentZones(bagStart, bagEnd, ibag, igen, samples, samplePool.Length);
        }

        // Parse Presets (38 bytes each, last entry is terminal EOP)
        int presetCount = Math.Max(0, (phdr.Length / 38) - 1);
        var presets = new List<SoundFontPreset>(presetCount);
        for (int p = 0; p < presetCount; p++)
        {
            ReadOnlySpan<byte> pr = phdr.Slice(p * 38, 38);
            string pName = ReadNullTermAscii(pr.Slice(0, 20));
            int program = BinaryPrimitives.ReadUInt16LittleEndian(pr.Slice(20, 2));
            int bank = BinaryPrimitives.ReadUInt16LittleEndian(pr.Slice(22, 2));
            int bagStart = BinaryPrimitives.ReadUInt16LittleEndian(pr.Slice(24, 2));
            int bagEnd = BinaryPrimitives.ReadUInt16LittleEndian(phdr.Slice((p + 1) * 38 + 24, 2));

            var resolvedZones = ResolvePresetZones(bagStart, bagEnd, pbag, pgen, instZonesByIdx);
            if (resolvedZones.Count > 0)
            {
                presets.Add(new SoundFontPreset(bank, program, string.IsNullOrWhiteSpace(pName) ? $"Preset {program}" : pName, resolvedZones));
            }
        }

        if (presets.Count == 0)
        {
            throw new InvalidDataException("SoundFont (.sf2) contains no playable presets.");
        }

        presets.Sort((a, b) =>
        {
            int bankCmp = a.Bank.CompareTo(b.Bank);
            return bankCmp != 0 ? bankCmp : a.Program.CompareTo(b.Program);
        });

        return new SoundFontBank(bankName, samplePool, presets);
    }

    /// <summary>
    /// Synthesizes 4 warm, ready-to-play sample instruments (Grand Piano, Lush Strings, Upright Bass, Retro 16-Bit Lead)
    /// so the SoundFont Player works immediately before the user loads an external .sf2 file.
    /// </summary>
    public static SoundFontBank BuildBuiltInBank()
    {
        const int sr = 44100;
        var pool = new List<float>(sr * 4);
        var presets = new List<SoundFontPreset>();

        // 1. Grand Piano (C4 = 261.63 Hz, warm hammered decay)
        int pStart = pool.Count;
        int pLen = (int)(sr * 1.6);
        for (int i = 0; i < pLen; i++)
        {
            double t = i / (double)sr;
            double f = 261.6256;
            double env = Math.Exp(-t * 2.2) * (1.0 - Math.Exp(-t * 260.0));
            double s =
                0.56 * Math.Sin(2 * Math.PI * f * t) +
                0.28 * Math.Sin(2 * Math.PI * f * 2.001 * t) * Math.Exp(-t * 1.1) +
                0.15 * Math.Sin(2 * Math.PI * f * 3.003 * t) * Math.Exp(-t * 2.4) +
                0.08 * Math.Sin(2 * Math.PI * f * 4.006 * t) * Math.Exp(-t * 4.2) +
                0.05 * Math.Sin(2 * Math.PI * f * 6.012 * t) * Math.Exp(-t * 7.5);
            pool.Add((float)(s * env * 0.85));
        }
        presets.Add(new SoundFontPreset(0, 0, "Built-In Grand Piano",
        [
            new SoundFontZone
            {
                SampleStart = pStart, SampleEnd = pool.Count - 1,
                LoopStart = pStart, LoopEnd = pool.Count - 1,
                SampleRate = sr, RootKey = 60, LoopEnabled = false,
                AttackSeconds = 0.004f, ReleaseSeconds = 0.45f,
            }
        ]));

        // 2. Warm Lush Strings (exact integer-cycle loop at C4 for zero-click infinite sustain!)
        int sStart = pool.Count;
        double sFreq = 261.6256;
        int cycles = 128;
        int sLen = (int)Math.Round(cycles * sr / sFreq);
        double exactFreq = cycles * (double)sr / sLen;
        for (int i = 0; i < sLen; i++)
        {
            double t = i / (double)sr;
            double sum = 0.0;
            for (int h = 1; h <= 14; h++)
            {
                double det = (h % 2 == 0) ? 1.0 : 1.0;
                sum += (1.0 / Math.Pow(h, 1.15)) * Math.Sin(2 * Math.PI * exactFreq * h * det * t + h * 0.7);
            }
            pool.Add((float)(sum * 0.45));
        }
        presets.Add(new SoundFontPreset(0, 48, "Built-In Lush Strings",
        [
            new SoundFontZone
            {
                SampleStart = sStart, SampleEnd = pool.Count - 1,
                LoopStart = sStart, LoopEnd = pool.Count - 1,
                SampleRate = sr, RootKey = 60, LoopEnabled = true,
                AttackSeconds = 0.14f, ReleaseSeconds = 0.65f,
            }
        ]));

        // 3. Upright Wood Bass (C2 = 65.41 Hz)
        int bStart = pool.Count;
        int bLen = (int)(sr * 1.4);
        for (int i = 0; i < bLen; i++)
        {
            double t = i / (double)sr;
            double f = 65.4064;
            double env = Math.Exp(-t * 2.6) * (1.0 - Math.Exp(-t * 180.0));
            double s =
                0.70 * Math.Sin(2 * Math.PI * f * t) +
                0.30 * Math.Sin(2 * Math.PI * f * 2.0 * t) * Math.Exp(-t * 3.0) +
                0.14 * Math.Sin(2 * Math.PI * f * 3.0 * t) * Math.Exp(-t * 6.5);
            pool.Add((float)(s * env * 0.90));
        }
        presets.Add(new SoundFontPreset(0, 32, "Built-In Upright Bass",
        [
            new SoundFontZone
            {
                SampleStart = bStart, SampleEnd = pool.Count - 1,
                LoopStart = bStart, LoopEnd = pool.Count - 1,
                SampleRate = sr, RootKey = 36, LoopEnabled = false,
                AttackSeconds = 0.005f, ReleaseSeconds = 0.25f,
            }
        ]));

        // 4. Retro 16-Bit SNES Lead (exact looped harmonic pulse-bell at C4)
        int rStart = pool.Count;
        int rCycles = 64;
        int rLen = (int)Math.Round(rCycles * sr / sFreq);
        double rExactFreq = rCycles * (double)sr / rLen;
        for (int i = 0; i < rLen; i++)
        {
            double t = i / (double)sr;
            double s =
                0.55 * Math.Sin(2 * Math.PI * rExactFreq * t) +
                0.35 * Math.Sin(2 * Math.PI * rExactFreq * 3.0 * t) +
                0.22 * Math.Sin(2 * Math.PI * rExactFreq * 5.0 * t) +
                0.14 * Math.Sin(2 * Math.PI * rExactFreq * 7.0 * t);
            pool.Add((float)(s * 0.65));
        }
        presets.Add(new SoundFontPreset(0, 80, "Built-In Retro 16-Bit Lead",
        [
            new SoundFontZone
            {
                SampleStart = rStart, SampleEnd = pool.Count - 1,
                LoopStart = rStart, LoopEnd = pool.Count - 1,
                SampleRate = sr, RootKey = 60, LoopEnabled = true,
                AttackSeconds = 0.008f, ReleaseSeconds = 0.22f,
            }
        ]));

        return new SoundFontBank("Built-In Starter SoundFont", pool.ToArray(), presets);
    }

    private static List<SoundFontZone> ResolveInstrumentZones(
        int bagStart, int bagEnd,
        ReadOnlySpan<byte> ibag, ReadOnlySpan<byte> igen,
        SampleHeader[] samples, int poolLength)
    {
        var zones = new List<SoundFontZone>();
        int bagCount = ibag.Length / 4;
        int genCount = igen.Length / 4;
        if (bagStart >= bagEnd || bagEnd > bagCount) return zones;

        ZoneProps globalProps = ZoneProps.Default();
        for (int b = bagStart; b < bagEnd; b++)
        {
            int gStart = BinaryPrimitives.ReadUInt16LittleEndian(ibag.Slice(b * 4, 2));
            int gEnd = (b + 1 < bagCount) ? BinaryPrimitives.ReadUInt16LittleEndian(ibag.Slice((b + 1) * 4, 2)) : genCount;
            if (gEnd > genCount) gEnd = genCount;

            ZoneProps zp = b == bagStart ? ZoneProps.Default() : globalProps;
            int sampleId = -1;

            for (int g = gStart; g < gEnd; g++)
            {
                ushort op = BinaryPrimitives.ReadUInt16LittleEndian(igen.Slice(g * 4, 2));
                short amt = BinaryPrimitives.ReadInt16LittleEndian(igen.Slice(g * 4 + 2, 2));
                ApplyGen(ref zp, op, amt, ref sampleId, out _);
            }

            if (sampleId < 0)
            {
                if (b == bagStart) globalProps = zp; // Instrument Global Zone
                continue;
            }

            if (sampleId >= samples.Length) continue;
            SampleHeader sh = samples[sampleId];

            int sStart = Math.Clamp(sh.Start + zp.StartOffset, 0, Math.Max(0, poolLength - 1));
            int sEnd = Math.Clamp(sh.End + zp.EndOffset, sStart, Math.Max(0, poolLength - 1));
            int lStart = Math.Clamp(sh.LoopStart + zp.LoopStartOffset, sStart, sEnd);
            int lEnd = Math.Clamp(sh.LoopEnd + zp.LoopEndOffset, lStart, sEnd);
            if (sEnd <= sStart + 4) continue;

            int rootKey = zp.OverridingRootKey >= 0 ? zp.OverridingRootKey : (sh.OriginalPitch <= 127 ? sh.OriginalPitch : 60);
            float fineCents = sh.PitchCorrectionCents + zp.CoarseTune * 100f + zp.FineTune;
            bool loopOn = (zp.SampleModes & 1) != 0 && lEnd > lStart + 4;

            zones.Add(new SoundFontZone
            {
                KeyLow = zp.KeyLow,
                KeyHigh = zp.KeyHigh,
                VelLow = zp.VelLow,
                VelHigh = zp.VelHigh,
                SampleStart = sStart,
                SampleEnd = sEnd,
                LoopStart = lStart,
                LoopEnd = lEnd,
                SampleRate = sh.SampleRate > 1000 ? sh.SampleRate : 44100,
                RootKey = Math.Clamp(rootKey, 0, 127),
                FineTuneCents = fineCents,
                LoopEnabled = loopOn,
                Pan = Math.Clamp(zp.Pan / 500f, -1f, 1f),
                AttackSeconds = TimecentsToSeconds(zp.AttackTc, 0.008f),
                ReleaseSeconds = TimecentsToSeconds(zp.ReleaseTc, 0.35f),
            });
        }

        return zones;
    }

    private static List<SoundFontZone> ResolvePresetZones(
        int bagStart, int bagEnd,
        ReadOnlySpan<byte> pbag, ReadOnlySpan<byte> pgen,
        List<SoundFontZone>[] instZonesByIdx)
    {
        var result = new List<SoundFontZone>();
        int bagCount = pbag.Length / 4;
        int genCount = pgen.Length / 4;
        if (bagStart >= bagEnd || bagEnd > bagCount) return result;

        ZoneProps globalP = ZoneProps.Default();
        for (int b = bagStart; b < bagEnd; b++)
        {
            int gStart = BinaryPrimitives.ReadUInt16LittleEndian(pbag.Slice(b * 4, 2));
            int gEnd = (b + 1 < bagCount) ? BinaryPrimitives.ReadUInt16LittleEndian(pbag.Slice((b + 1) * 4, 2)) : genCount;
            if (gEnd > genCount) gEnd = genCount;

            ZoneProps pz = b == bagStart ? ZoneProps.Default() : globalP;
            int instId = -1;
            int dummySample = -1;

            for (int g = gStart; g < gEnd; g++)
            {
                ushort op = BinaryPrimitives.ReadUInt16LittleEndian(pgen.Slice(g * 4, 2));
                short amt = BinaryPrimitives.ReadInt16LittleEndian(pgen.Slice(g * 4 + 2, 2));
                ApplyGen(ref pz, op, amt, ref dummySample, out int maybeInst);
                if (maybeInst >= 0) instId = maybeInst;
            }

            if (instId < 0)
            {
                if (b == bagStart) globalP = pz;
                continue;
            }

            if (instId >= instZonesByIdx.Length) continue;
            foreach (SoundFontZone iz in instZonesByIdx[instId])
            {
                int kLow = Math.Max(iz.KeyLow, pz.KeyLow);
                int kHigh = Math.Min(iz.KeyHigh, pz.KeyHigh);
                int vLow = Math.Max(iz.VelLow, pz.VelLow);
                int vHigh = Math.Min(iz.VelHigh, pz.VelHigh);
                if (kLow > kHigh || vLow > vHigh) continue;

                result.Add(new SoundFontZone
                {
                    KeyLow = kLow,
                    KeyHigh = kHigh,
                    VelLow = vLow,
                    VelHigh = vHigh,
                    SampleStart = iz.SampleStart,
                    SampleEnd = iz.SampleEnd,
                    LoopStart = iz.LoopStart,
                    LoopEnd = iz.LoopEnd,
                    SampleRate = iz.SampleRate,
                    RootKey = iz.RootKey,
                    FineTuneCents = iz.FineTuneCents + pz.CoarseTune * 100f + pz.FineTune,
                    LoopEnabled = iz.LoopEnabled,
                    Pan = Math.Clamp(iz.Pan + pz.Pan / 500f, -1f, 1f),
                    AttackSeconds = iz.AttackSeconds,
                    ReleaseSeconds = iz.ReleaseSeconds,
                });
            }
        }

        return result;
    }

    private static void ApplyGen(ref ZoneProps z, ushort op, short amt, ref int sampleId, out int instId)
    {
        instId = -1;
        switch (op)
        {
            case 0: z.StartOffset += amt; break;
            case 1: z.EndOffset += amt; break;
            case 2: z.LoopStartOffset += amt; break;
            case 3: z.LoopEndOffset += amt; break;
            case 4: z.StartOffset += amt * 32768; break;
            case 12: z.EndOffset += amt * 32768; break;
            case 17: z.Pan = amt; break;
            case 34: z.AttackTc = amt; break;
            case 38: z.ReleaseTc = amt; break;
            case 41: instId = (ushort)amt; break;
            case 43: // keyRange (lo byte = low, hi byte = high)
                z.KeyLow = amt & 0xFF;
                z.KeyHigh = (amt >> 8) & 0xFF;
                break;
            case 44: // velRange
                z.VelLow = amt & 0xFF;
                z.VelHigh = (amt >> 8) & 0xFF;
                break;
            case 45: z.LoopStartOffset += amt * 32768; break;
            case 50: z.LoopEndOffset += amt * 32768; break;
            case 51: z.CoarseTune = amt; break;
            case 52: z.FineTune = amt; break;
            case 53: sampleId = (ushort)amt; break;
            case 54: z.SampleModes = amt; break;
            case 58: z.OverridingRootKey = amt; break;
        }
    }

    private static float TimecentsToSeconds(int tc, float defaultSec)
    {
        if (tc <= -32000) return defaultSec;
        return Math.Clamp((float)Math.Pow(2.0, tc / 1200.0), 0.001f, 10.0f);
    }

    private static string ReadNullTermAscii(ReadOnlySpan<byte> span)
    {
        int len = span.IndexOf((byte)0);
        if (len < 0) len = span.Length;
        return Encoding.ASCII.GetString(span.Slice(0, len)).Trim();
    }

    private struct SampleHeader
    {
        public int Start;
        public int End;
        public int LoopStart;
        public int LoopEnd;
        public int SampleRate;
        public byte OriginalPitch;
        public sbyte PitchCorrectionCents;
    }

    private struct ZoneProps
    {
        public int KeyLow, KeyHigh, VelLow, VelHigh;
        public int StartOffset, EndOffset, LoopStartOffset, LoopEndOffset;
        public int CoarseTune, FineTune, OverridingRootKey, SampleModes, Pan;
        public int AttackTc, ReleaseTc;

        public static ZoneProps Default() => new()
        {
            KeyLow = 0,
            KeyHigh = 127,
            VelLow = 0,
            VelHigh = 127,
            OverridingRootKey = -1,
            AttackTc = -32768,
            ReleaseTc = -32768,
        };
    }
}
