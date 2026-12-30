using System.Numerics;
using Hexa.NET.ImGui;
using ModularAudioRouter.App.Platform;
using ModularAudioRouter.App.UI.Widgets;
using ModularAudioRouter.Audio.Windows;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Media;
using ModularAudioRouter.Core.Modules;
using ModularAudioRouter.Core.Plugins;

namespace ModularAudioRouter.App.UI.Renderers;

public static class ModuleNodeRenderers
{
    private static readonly Dictionary<int, bool> _sceneStoreArmedByNode = [];
    private static readonly Dictionary<int, bool> _subPatchMacroEditOpen = [];
    private static readonly Dictionary<int, (int Slot, int InnerNodeIdx, int ParamIdx)> _subPatchMacroPicker = [];
    private static readonly Dictionary<int, string> _clapParamSearchByNode = [];
    private static AppController? _activeRenderController;

    /// <summary>
    /// Deterministic inner content width for each module node so right-aligned output pin labels
    /// sit flush against the right edge of the node with zero frame-to-frame width creep.
    /// </summary>
    public static float GetNodeBodyWidth(IAudioModule module) => module switch
    {
        StickyNoteModule sn => sn.WidthPx,
        SubPatchModule => 255f,
        StemWriterModule => 305f,
        StudioMixer8ChModule => 396f,
        EqualizerModule => 308f,
        SpectrumAnalyzerModule or PlaylistDeckModule or SpectrogramModule => 290f,
        KeyboardCvModule or EuclideanRhythmModule or ClapPluginHostModule => 285f,
        PossibilitySeqModule or PossibilitySelectorModule or PossibilityAudioRouterModule or XyMacroControllerModule or SliceSamplerModule or OscBridgeModule => 275f,
        MixerModule => 268f,
        SequencerModule => 265f,
        SceneMorphModule => 255f,
        VocoderModule or AudioLooperModule => 250f,
        GranularCloudModule or MultibandSplitterModule or TapeMachineModule or VocalTunerHarmonizerModule or CursedVocalTrainerModule or ConvolutionReverbModule or DualFunctionGenModule or AudioToClockModule or Acid303SynthModule or MidiFilePlayerModule or SoundFontPlayerModule or SpectralFreezeModule or MultibandOttModule or MidiOutModule => 245f,
        ChordSynthModule or KaraokeRemoverModule or TuringMachineModule or CvLogicBernoulliModule or ModalResonatorModule or WavetableSynthModule or GlitchStutterModule or VowelFormantFilterModule or Binaural3DPannerModule => 235f,
        FileReaderModule or MeterScopeModule or DiskWriterModule or BrickwallLimiterModule or ArpeggiatorModule => 230f,
        AudioInputModule or SpeakerOutModule or StereoImagerModule or VocalStripModule => 225f,
        FmVoiceModule or RingModFreqShifterModule or AmpCabModule or VoiceToCvModule => 220f,
        SvfFilterModule or CompressorModule or QuantizerModule or PluckedStringModule or PhaserModule or NoiseGateModule or DjIsolatorModule => 215f,
        AdsrModule or DistortionModule or PitchShifterModule or SpatialPannerModule or SpringReverbModule => 205f,
        ChorusFlangerModule => 200f,
        EchoModule or ReverbModule or ClockModule or CrossfaderModule => 195f,
        CvUtilityModule => 190f,
        OscillatorModule or KickDrumModule or SnareDrumModule or HiHatModule or ClapModule or GainPanModule => 185f,
        LfoModule => 180f,
        _ => 180f,
    };

    public static void RenderModuleBody(IAudioModule module, AppController controller, out bool commitUndo)
    {
        commitUndo = false;
        _activeRenderController = controller;
        ImGui.PushID(module.Id);
        try
        {
            switch (module)
            {
                case FileReaderModule fr:
                    RenderFileReader(fr, controller, ref commitUndo);
                    break;
                case PlaylistDeckModule pdeck:
                    RenderPlaylistDeck(pdeck, controller, ref commitUndo);
                    break;
                case SliceSamplerModule sampler:
                    RenderSliceSampler(sampler, controller, ref commitUndo);
                    break;
                case ModalResonatorModule modal:
                    RenderModalResonator(modal, ref commitUndo);
                    break;
                case WavetableSynthModule wt:
                    RenderWavetableSynth(wt, ref commitUndo);
                    break;
                case Acid303SynthModule acid:
                    RenderAcid303(acid, ref commitUndo);
                    break;
                case MidiFilePlayerModule mid:
                    RenderMidiPlayer(mid, controller, ref commitUndo);
                    break;
                case SoundFontPlayerModule sf2:
                    RenderSoundFontPlayer(sf2, controller, ref commitUndo);
                    break;
                case AudioInputModule ai:
                    RenderAudioInput(ai, controller, ref commitUndo);
                    break;
                case OscillatorModule osc:
                    RenderOscillator(osc, ref commitUndo);
                    break;
                case KickDrumModule kick:
                    RenderKickDrum(kick, ref commitUndo);
                    break;
                case SnareDrumModule snare:
                    RenderSnareDrum(snare, ref commitUndo);
                    break;
                case HiHatModule hh:
                    RenderHiHat(hh, ref commitUndo);
                    break;
                case ClapModule clap:
                    RenderClap(clap, ref commitUndo);
                    break;
                case PluckedStringModule harp:
                    RenderPluckedString(harp, ref commitUndo);
                    break;
                case ChordSynthModule chord:
                    RenderChordSynth(chord, ref commitUndo);
                    break;
                case FmVoiceModule fm:
                    RenderFmVoice(fm, ref commitUndo);
                    break;
                case LfoModule lfo:
                    RenderLfo(lfo, ref commitUndo);
                    break;
                case CvUtilityModule cvu:
                    RenderCvUtility(cvu, ref commitUndo);
                    break;
                case ClockModule clk:
                    RenderClock(clk, ref commitUndo);
                    break;
                case SequencerModule seq:
                    RenderSequencer(seq, ref commitUndo);
                    break;
                case AdsrModule adsr:
                    RenderAdsr(adsr, ref commitUndo);
                    break;
                case QuantizerModule quant:
                    RenderQuantizer(quant, ref commitUndo);
                    break;
                case PossibilitySeqModule pseq:
                    RenderPossibilitySeq(pseq, ref commitUndo);
                    break;
                case PossibilitySelectorModule psel:
                    RenderPossibilitySelector(psel, ref commitUndo);
                    break;
                case PossibilityAudioRouterModule prouter:
                    RenderPossibilityAudioRouter(prouter, ref commitUndo);
                    break;
                case KeyboardCvModule kbd:
                    RenderKeyboardCv(kbd, controller, ref commitUndo);
                    break;
                case SvfFilterModule svf:
                    RenderSvfFilter(svf, controller, ref commitUndo);
                    break;
                case EqualizerModule eq:
                    RenderEqualizer(eq, controller, ref commitUndo);
                    break;
                case EchoModule echo:
                    RenderEcho(echo, ref commitUndo);
                    break;
                case ReverbModule rev:
                    RenderReverb(rev, ref commitUndo);
                    break;
                case CompressorModule comp:
                    RenderCompressor(comp, ref commitUndo);
                    break;
                case ChorusFlangerModule ch:
                    RenderChorus(ch, ref commitUndo);
                    break;
                case DistortionModule dist:
                    RenderDistortion(dist, ref commitUndo);
                    break;
                case VocoderModule voc:
                    RenderVocoder(voc, ref commitUndo);
                    break;
                case PitchShifterModule ps:
                    RenderPitchShifter(ps, ref commitUndo);
                    break;
                case GranularCloudModule gc:
                    RenderGranularCloud(gc, ref commitUndo);
                    break;
                case SpectralFreezeModule sf:
                    RenderSpectralFreeze(sf, ref commitUndo);
                    break;
                case GlitchStutterModule gs:
                    RenderGlitchStutter(gs, ref commitUndo);
                    break;
                case MultibandOttModule ott:
                    RenderMultibandOtt(ott, ref commitUndo);
                    break;
                case VowelFormantFilterModule vf:
                    RenderVowelFilter(vf, ref commitUndo);
                    break;
                case Binaural3DPannerModule b3d:
                    RenderBinaural3D(b3d, ref commitUndo);
                    break;
                case ClapPluginHostModule clapHost:
                    RenderClapHost(clapHost, controller, ref commitUndo);
                    break;
                case OscBridgeModule oscBridge:
                    RenderOscBridge(oscBridge, controller, ref commitUndo);
                    break;
                case MultibandSplitterModule mb:
                    RenderMultibandSplitter(mb, controller, ref commitUndo);
                    break;
                case StereoImagerModule img:
                    RenderStereoImager(img, ref commitUndo);
                    break;
                case BrickwallLimiterModule lim:
                    RenderBrickwallLimiter(lim, ref commitUndo);
                    break;
                case PhaserModule ph:
                    RenderPhaser(ph, ref commitUndo);
                    break;
                case RingModFreqShifterModule rm:
                    RenderRingModFreqShifter(rm, ref commitUndo);
                    break;
                case SpatialPannerModule sp:
                    RenderSpatialPanner(sp, ref commitUndo);
                    break;
                case AudioLooperModule looper:
                    RenderAudioLooper(looper, ref commitUndo);
                    break;
                case NoiseGateModule gate:
                    RenderNoiseGate(gate, ref commitUndo);
                    break;
                case DjIsolatorModule dj:
                    RenderDjIsolator(dj, ref commitUndo);
                    break;
                case AmpCabModule amp:
                    RenderAmpCab(amp, ref commitUndo);
                    break;
                case TapeMachineModule tape:
                    RenderTapeMachine(tape, ref commitUndo);
                    break;
                case SpringReverbModule spring:
                    RenderSpringReverb(spring, ref commitUndo);
                    break;
                case ConvolutionReverbModule conv:
                    RenderConvolutionReverb(conv, controller, ref commitUndo);
                    break;
                case KaraokeRemoverModule kar:
                    RenderKaraokeRemover(kar, ref commitUndo);
                    break;
                case VocalTunerHarmonizerModule tuner:
                    RenderVocalTuner(tuner, ref commitUndo);
                    break;
                case VocalStripModule vstrip:
                    RenderVocalStrip(vstrip, ref commitUndo);
                    break;
                case CursedVocalTrainerModule cursed:
                    RenderCursedVocalTrainer(cursed, ref commitUndo);
                    break;
                case VoiceToCvModule v2c:
                    RenderVoiceToCv(v2c, ref commitUndo);
                    break;
                case SceneMorphModule smorph:
                    RenderSceneMorph(smorph, controller, ref commitUndo);
                    break;
                case XyMacroControllerModule xy:
                    RenderXyMacro(xy, controller, ref commitUndo);
                    break;
                case EuclideanRhythmModule euc:
                    RenderEuclideanRhythm(euc, ref commitUndo);
                    break;
                case DualFunctionGenModule fg:
                    RenderDualFunctionGen(fg, ref commitUndo);
                    break;
                case TuringMachineModule tm:
                    RenderTuringMachine(tm, ref commitUndo);
                    break;
                case AudioToClockModule a2c:
                    RenderAudioToClock(a2c, ref commitUndo);
                    break;
                case ArpeggiatorModule arp:
                    RenderArpeggiator(arp, ref commitUndo);
                    break;
                case CvLogicBernoulliModule cvl:
                    RenderCvLogic(cvl, ref commitUndo);
                    break;
                case CrossfaderModule xf:
                    RenderCrossfader(xf, ref commitUndo);
                    break;
                case GainPanModule gp:
                    RenderGainPan(gp, ref commitUndo);
                    break;
                case MixerModule mix:
                    RenderMixer(mix, ref commitUndo);
                    break;
                case StudioMixer8ChModule mix8:
                    RenderStudioMixer8Ch(mix8, ref commitUndo);
                    break;
                case MeterScopeModule ms:
                    RenderMeterScope(ms);
                    break;
                case SpectrumAnalyzerModule spec:
                    RenderSpectrumAnalyzer(spec, controller);
                    break;
                case SpectrogramModule wf:
                    RenderSpectrogram(wf, controller, ref commitUndo);
                    break;
                case SpeakerOutModule spk:
                    RenderSpeakerOut(spk, controller, ref commitUndo);
                    break;
                case DiskWriterModule dw:
                    RenderDiskWriter(dw, controller, ref commitUndo);
                    break;
                case StemWriterModule sw:
                    RenderStemWriter(sw, controller, ref commitUndo);
                    break;
                case MidiOutModule mo:
                    RenderMidiOut(mo, controller, ref commitUndo);
                    break;
                case StickyNoteModule sn:
                    RenderStickyNote(sn, ref commitUndo);
                    break;
                case SubPatchModule sp:
                    RenderSubPatch(sp, controller, ref commitUndo);
                    break;
                default:
                    RenderGenericParameters(module, 180f, ref commitUndo);
                    break;
            }
        }
        finally
        {
            ImGui.PopID();
            _activeRenderController = null;
        }
    }

    private static void RenderFileReader(FileReaderModule fr, AppController controller, ref bool commitUndo)
    {
        const float w = 230f;
        string name = string.IsNullOrEmpty(fr.FilePath) ? "(Drop media file or Browse)" : Path.GetFileName(fr.FilePath);
        ImGui.TextUnformatted(Truncate(name, 30));

        if (ImGui.Button("Open File...", new Vector2(105f, 0f)))
        {
            string? picked = NativeFileDialog.OpenFile(
                "Select Audio or Video File (FFmpeg Audio-Only Decode)",
                "All Media Files\0*.mp3;*.wav;*.flac;*.ogg;*.opus;*.m4a;*.aac;*.wma;*.mp4;*.mkv;*.mov;*.webm;*.avi\0All Files (*.*)\0*.*\0\0");
            if (!string.IsNullOrWhiteSpace(picked))
            {
                fr.LoadFile(picked, autoPlay: true);
                commitUndo = true;
            }
        }

        ImGui.SameLine();
        if (fr.IsPlaying)
        {
            if (ImGui.Button("Pause", new Vector2(56f, 0f))) fr.Pause();
        }
        else
        {
            if (ImGui.Button("Play", new Vector2(56f, 0f))) fr.Play();
        }

        ImGui.SameLine();
        if (ImGui.Button("Stop", new Vector2(52f, 0f))) fr.Stop();

        // Track selector if media has multiple audio streams (e.g. MKV/MP4)
        MediaProbeResult? probe = fr.ProbeResult;
        if (probe is not null && probe.AudioStreams.Count > 1)
        {
            ImGui.SetNextItemWidth(w);
            string preview = probe.AudioStreams[Math.Clamp(fr.SelectedTrackIndex, 0, probe.AudioStreams.Count - 1)].DisplayLabel;
            if (ImGui.BeginCombo("##track", Truncate(preview, 28)))
            {
                for (int i = 0; i < probe.AudioStreams.Count; i++)
                {
                    if (ImGui.Selectable(probe.AudioStreams[i].DisplayLabel, i == fr.SelectedTrackIndex))
                    {
                        fr.SelectTrack(i);
                        commitUndo = true;
                    }
                }
                ImGui.EndCombo();
            }
        }

        // Scrub bar
        float dur = (float)Math.Max(0.01, fr.DurationSeconds);
        float pos = Math.Clamp((float)fr.PositionSeconds, 0f, dur);
        ImGui.SetNextItemWidth(w);
        if (ImGui.SliderFloat("##seek", ref pos, 0f, dur, $"{FormatTime(pos)} / {FormatTime(dur)}", ImGuiSliderFlags.NoInput))
        {
            fr.Seek(pos);
        }
        ValueInputPopup.AttachToLastSlider(
            $"{fr.DisplayName} — Seek Position",
            pos, 0f, dur, 0f, ValueInputKind.Float, "s",
            val => fr.Seek(val),
            commitUndo: false);

        RenderParamSlider(fr, FileReaderModule.ParamGainDb, w, ref commitUndo);
        RenderParamCheckbox(fr, FileReaderModule.ParamLoop, ref commitUndo);

        if (!string.IsNullOrEmpty(fr.StatusError))
        {
            ImGui.TextColored(new Vector4(1f, 0.4f, 0.4f, 1f), Truncate(fr.StatusError, 32));
        }

        MeterWidgets.DrawStereoHorizontalMeter(fr.MeterPeakLeft, fr.MeterPeakRight, w);
    }

    private static void RenderAudioInput(AudioInputModule ai, AppController controller, ref bool commitUndo)
    {
        const float w = 225f;
        int modeIdx = (int)ai.CaptureMode;
        string modeLabel = modeIdx == 0 ? "Microphone" : "System Audio (Loopback)";
        ImGui.SetNextItemWidth(w);
        if (ImGui.BeginCombo("##aimode", $"Mode: {modeLabel}"))
        {
            if (ImGui.Selectable("Microphone", modeIdx == 0))
            {
                bool wasCap = ai.IsCapturing;
                controller.InputManager.StopCapture(ai.Id);
                ai.CaptureMode = AudioCaptureMode.Microphone;
                ai.DeviceId = string.Empty;
                if (wasCap) controller.ToggleAudioInputCapture(ai);
                commitUndo = true;
            }
            if (ImGui.Selectable("System Audio (Loopback)", modeIdx == 1))
            {
                bool wasCap = ai.IsCapturing;
                controller.InputManager.StopCapture(ai.Id);
                ai.CaptureMode = AudioCaptureMode.SystemLoopback;
                ai.DeviceId = string.Empty;
                if (wasCap) controller.ToggleAudioInputCapture(ai);
                commitUndo = true;
            }
            ImGui.EndCombo();
        }

        IReadOnlyList<AudioDeviceInfo> devices = ai.CaptureMode == AudioCaptureMode.SystemLoopback
            ? controller.RenderDevices
            : controller.CaptureDevices;

        string currentDevName = string.IsNullOrEmpty(ai.DeviceId)
            ? "(Default Device)"
            : devices.FirstOrDefault(d => d.Id == ai.DeviceId)?.FriendlyName ?? "(Selected)";

        ImGui.SetNextItemWidth(w);
        if (ImGui.BeginCombo("##aidev", Truncate(currentDevName, 26)))
        {
            if (ImGui.Selectable("(Default Device)", string.IsNullOrEmpty(ai.DeviceId)))
            {
                ai.DeviceId = string.Empty;
                if (ai.IsCapturing) { controller.InputManager.StopCapture(ai.Id); controller.ToggleAudioInputCapture(ai); }
                commitUndo = true;
            }
            foreach (AudioDeviceInfo dev in devices)
            {
                if (ImGui.Selectable(dev.FriendlyName, ai.DeviceId == dev.Id))
                {
                    ai.DeviceId = dev.Id;
                    if (ai.IsCapturing) { controller.InputManager.StopCapture(ai.Id); controller.ToggleAudioInputCapture(ai); }
                    commitUndo = true;
                }
            }
            ImGui.EndCombo();
        }

        string btnText = ai.IsCapturing ? "Stop Capture" : "Start Capture";
        if (ImGui.Button(btnText, new Vector2(w, 0f)))
        {
            controller.ToggleAudioInputCapture(ai);
        }

        RenderParamSlider(ai, AudioInputModule.ParamGainDb, w, ref commitUndo);
        RenderParamCheckbox(ai, AudioInputModule.ParamMute, ref commitUndo);

        if (ai.IsCapturing)
        {
            ImGui.TextDisabled($"ASRC Sync: {ai.LiveBufferFillMs:0.0} ms ({ai.LiveDriftPpm:+0;-0;0} ppm)");
        }

        if (!string.IsNullOrEmpty(ai.StatusError))
        {
            ImGui.TextColored(new Vector4(1f, 0.4f, 0.4f, 1f), Truncate(ai.StatusError, 30));
        }

        MeterWidgets.DrawStereoHorizontalMeter(ai.MeterPeakLeft, ai.MeterPeakRight, w);
    }

    private static void RenderOscillator(OscillatorModule osc, ref bool commitUndo)
    {
        const float w = 185f;
        RenderParamEnum(osc, OscillatorModule.ParamWaveform, w, ref commitUndo);
        RenderParamSlider(osc, OscillatorModule.ParamFreqHz, w, ref commitUndo);
        RenderParamSlider(osc, OscillatorModule.ParamFineCents, w, ref commitUndo);
        RenderParamSlider(osc, OscillatorModule.ParamPitchCvDepth, w, ref commitUndo);
        RenderParamSlider(osc, OscillatorModule.ParamFmDepthHz, w, ref commitUndo);
        RenderParamSlider(osc, OscillatorModule.ParamLevel, w, ref commitUndo);
        RenderParamEnum(osc, OscillatorModule.ParamAmpCvMode, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(osc.MeterPeakLeft, osc.MeterPeakRight, w);
    }

    private static void RenderKickDrum(KickDrumModule kick, ref bool commitUndo)
    {
        const float w = 185f;
        if (ImGui.Button("Hit Kick", new Vector2(w, 0f))) kick.TriggerManualHit();
        RenderParamSlider(kick, KickDrumModule.ParamTuneHz, w, ref commitUndo);
        RenderParamSlider(kick, KickDrumModule.ParamDecayMs, w, ref commitUndo);
        RenderParamSlider(kick, KickDrumModule.ParamPitchSweep, w, ref commitUndo);
        RenderParamSlider(kick, KickDrumModule.ParamPitchDecayMs, w, ref commitUndo);
        RenderParamSlider(kick, KickDrumModule.ParamClick, w, ref commitUndo);
        RenderParamSlider(kick, KickDrumModule.ParamDrive, w, ref commitUndo);
        RenderParamSlider(kick, KickDrumModule.ParamLevel, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(kick.MeterPeakLeft, kick.MeterPeakRight, w);
    }

    private static void RenderSnareDrum(SnareDrumModule snare, ref bool commitUndo)
    {
        const float w = 185f;
        if (ImGui.Button("Hit Snare", new Vector2(w, 0f))) snare.TriggerManualHit();
        RenderParamSlider(snare, SnareDrumModule.ParamToneHz, w, ref commitUndo);
        RenderParamSlider(snare, SnareDrumModule.ParamSnappy, w, ref commitUndo);
        RenderParamSlider(snare, SnareDrumModule.ParamDecayMs, w, ref commitUndo);
        RenderParamSlider(snare, SnareDrumModule.ParamWireBrightHz, w, ref commitUndo);
        RenderParamSlider(snare, SnareDrumModule.ParamDrive, w, ref commitUndo);
        RenderParamSlider(snare, SnareDrumModule.ParamLevel, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(snare.MeterPeakLeft, snare.MeterPeakRight, w);
    }

    private static void RenderHiHat(HiHatModule hh, ref bool commitUndo)
    {
        const float w = 185f;
        if (ImGui.Button("Closed", new Vector2(89f, 0f))) hh.TriggerManualClosed();
        ImGui.SameLine();
        if (ImGui.Button("Open", new Vector2(88f, 0f))) hh.TriggerManualOpen();
        RenderParamSlider(hh, HiHatModule.ParamClosedDecayMs, w, ref commitUndo);
        RenderParamSlider(hh, HiHatModule.ParamOpenDecayMs, w, ref commitUndo);
        RenderParamSlider(hh, HiHatModule.ParamMetalToneHz, w, ref commitUndo);
        RenderParamSlider(hh, HiHatModule.ParamBrightnessHz, w, ref commitUndo);
        RenderParamSlider(hh, HiHatModule.ParamNoiseMix, w, ref commitUndo);
        RenderParamSlider(hh, HiHatModule.ParamLevel, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(hh.MeterPeakLeft, hh.MeterPeakRight, w);
    }

    private static void RenderClap(ClapModule clap, ref bool commitUndo)
    {
        const float w = 185f;
        if (ImGui.Button("Hit Clap", new Vector2(w, 0f))) clap.TriggerManualHit();
        RenderParamSlider(clap, ClapModule.ParamToneHz, w, ref commitUndo);
        RenderParamSlider(clap, ClapModule.ParamResonance, w, ref commitUndo);
        RenderParamSlider(clap, ClapModule.ParamSpreadMs, w, ref commitUndo);
        RenderParamSlider(clap, ClapModule.ParamDecayMs, w, ref commitUndo);
        RenderParamSlider(clap, ClapModule.ParamStereoWidth, w, ref commitUndo);
        RenderParamSlider(clap, ClapModule.ParamLevel, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(clap.MeterPeakLeft, clap.MeterPeakRight, w);
    }

    private static void RenderPluckedString(PluckedStringModule harp, ref bool commitUndo)
    {
        const float w = 215f;
        if (ImGui.Button("Pluck String", new Vector2(w, 0f))) harp.TriggerManualPluck();
        SynthPackWidgets.DrawPluckedStringsVisualizer(harp, w, 50f);
        RenderParamSlider(harp, PluckedStringModule.ParamTuneHz, w, ref commitUndo);
        RenderParamSlider(harp, PluckedStringModule.ParamDecaySec, w, ref commitUndo);
        RenderParamSlider(harp, PluckedStringModule.ParamDamping, w, ref commitUndo);
        RenderParamSlider(harp, PluckedStringModule.ParamPluckPos, w, ref commitUndo);
        RenderParamSlider(harp, PluckedStringModule.ParamHardness, w, ref commitUndo);
        RenderParamSlider(harp, PluckedStringModule.ParamBodyRes, w, ref commitUndo);
        RenderParamSlider(harp, PluckedStringModule.ParamStereoWidth, w, ref commitUndo);
        RenderParamSlider(harp, PluckedStringModule.ParamLevel, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(harp.MeterPeakLeft, harp.MeterPeakRight, w);
    }

    private static void RenderChordSynth(ChordSynthModule chord, ref bool commitUndo)
    {
        const float w = 235f;
        SynthPackWidgets.DrawChordPianoDiagram(chord, w, 48f);
        RenderParamEnum(chord, ChordSynthModule.ParamWaveform, w, ref commitUndo);
        RenderParamSlider(chord, ChordSynthModule.ParamRootHz, w, ref commitUndo);
        RenderParamEnum(chord, ChordSynthModule.ParamChordType, w, ref commitUndo);
        RenderParamEnum(chord, ChordSynthModule.ParamInversion, w, ref commitUndo);
        RenderParamSlider(chord, ChordSynthModule.ParamDetuneCents, w, ref commitUndo);
        RenderParamSlider(chord, ChordSynthModule.ParamSubLevel, w, ref commitUndo);
        RenderParamSlider(chord, ChordSynthModule.ParamStereoSpread, w, ref commitUndo);
        RenderParamSlider(chord, ChordSynthModule.ParamLevel, w, ref commitUndo);
        RenderParamEnum(chord, ChordSynthModule.ParamAmpCvMode, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(chord.MeterPeakLeft, chord.MeterPeakRight, w);
    }

    private static void RenderFmVoice(FmVoiceModule fm, ref bool commitUndo)
    {
        const float w = 220f;
        if (ImGui.Button("Hit FM Note", new Vector2(w, 0f))) fm.TriggerManualHit();

        // One-click classic DX7 operator voice presets
        const float pBtnW = 51f;
        if (ImGui.Button("EP", new Vector2(pBtnW, 0f)))
        {
            fm.SetParameter(FmVoiceModule.ParamModRatio, 1.0f);
            fm.SetParameter(FmVoiceModule.ParamFmIndex, 2.2f);
            fm.SetParameter(FmVoiceModule.ParamIndexDecayMs, 380f);
            fm.SetParameter(FmVoiceModule.ParamFeedback, 0.08f);
            fm.SetParameter(FmVoiceModule.ParamAmpDecayMs, 1600f);
            fm.SetParameter(FmVoiceModule.ParamSustain, 0.35f);
            fm.TriggerManualHit();
            commitUndo = true;
        }
        ImGui.SameLine(0f, 5f);
        if (ImGui.Button("Bell", new Vector2(pBtnW, 0f)))
        {
            fm.SetParameter(FmVoiceModule.ParamModRatio, 3.50f);
            fm.SetParameter(FmVoiceModule.ParamFmIndex, 3.8f);
            fm.SetParameter(FmVoiceModule.ParamIndexDecayMs, 520f);
            fm.SetParameter(FmVoiceModule.ParamFeedback, 0.05f);
            fm.SetParameter(FmVoiceModule.ParamAmpDecayMs, 1900f);
            fm.SetParameter(FmVoiceModule.ParamSustain, 0.0f);
            fm.TriggerManualHit();
            commitUndo = true;
        }
        ImGui.SameLine(0f, 5f);
        if (ImGui.Button("Tube", new Vector2(pBtnW, 0f)))
        {
            fm.SetParameter(FmVoiceModule.ParamModRatio, 2.76f);
            fm.SetParameter(FmVoiceModule.ParamFmIndex, 5.0f);
            fm.SetParameter(FmVoiceModule.ParamIndexDecayMs, 680f);
            fm.SetParameter(FmVoiceModule.ParamFeedback, 0.15f);
            fm.SetParameter(FmVoiceModule.ParamAmpDecayMs, 2400f);
            fm.SetParameter(FmVoiceModule.ParamSustain, 0.0f);
            fm.TriggerManualHit();
            commitUndo = true;
        }
        ImGui.SameLine(0f, 5f);
        if (ImGui.Button("Bass", new Vector2(pBtnW, 0f)))
        {
            fm.SetParameter(FmVoiceModule.ParamModRatio, 0.50f);
            fm.SetParameter(FmVoiceModule.ParamFmIndex, 4.4f);
            fm.SetParameter(FmVoiceModule.ParamIndexDecayMs, 140f);
            fm.SetParameter(FmVoiceModule.ParamFeedback, 0.55f);
            fm.SetParameter(FmVoiceModule.ParamAmpDecayMs, 420f);
            fm.SetParameter(FmVoiceModule.ParamSustain, 0.20f);
            fm.TriggerManualHit();
            commitUndo = true;
        }

        SynthPackWidgets.DrawFmOperatorDiagram(fm, w, 48f);
        RenderParamSlider(fm, FmVoiceModule.ParamFreqHz, w, ref commitUndo);
        RenderParamSlider(fm, FmVoiceModule.ParamModRatio, w, ref commitUndo);
        RenderParamSlider(fm, FmVoiceModule.ParamFmIndex, w, ref commitUndo);
        RenderParamSlider(fm, FmVoiceModule.ParamIndexDecayMs, w, ref commitUndo);
        RenderParamSlider(fm, FmVoiceModule.ParamFeedback, w, ref commitUndo);
        RenderParamSlider(fm, FmVoiceModule.ParamAmpDecayMs, w, ref commitUndo);
        RenderParamSlider(fm, FmVoiceModule.ParamSustain, w, ref commitUndo);
        RenderParamSlider(fm, FmVoiceModule.ParamStereoShimmer, w, ref commitUndo);
        RenderParamSlider(fm, FmVoiceModule.ParamLevel, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(fm.MeterPeakLeft, fm.MeterPeakRight, w);
    }

    private static void RenderSvfFilter(SvfFilterModule svf, AppController controller, ref bool commitUndo)
    {
        const float w = 215f;
        RenderBypassToggle(svf, ref commitUndo);
        FilterCurveWidget.DrawFilterResponse(svf, controller.Engine.SampleRate, w, 78f);
        ImGui.TextUnformatted($"Live: {svf.LiveCutoffHz:0} Hz | Res {svf.LiveResonance:0.00}");
        RenderParamEnum(svf, SvfFilterModule.ParamMode, w, ref commitUndo);
        RenderParamSlider(svf, SvfFilterModule.ParamCutoffHz, w, ref commitUndo);
        RenderParamSlider(svf, SvfFilterModule.ParamResonance, w, ref commitUndo);
        RenderParamSlider(svf, SvfFilterModule.ParamDrive, w, ref commitUndo);
        RenderParamSlider(svf, SvfFilterModule.ParamCutoffCvDepth, w, ref commitUndo);
        RenderParamSlider(svf, SvfFilterModule.ParamResCvDepth, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(svf.MeterPeakLeft, svf.MeterPeakRight, w);
    }

    private static void RenderLfo(LfoModule lfo, ref bool commitUndo)
    {
        const float w = 180f;
        RenderParamEnum(lfo, LfoModule.ParamWaveform, w, ref commitUndo);
        RenderParamSlider(lfo, LfoModule.ParamRateHz, w, ref commitUndo);
        RenderParamSlider(lfo, LfoModule.ParamDepth, w, ref commitUndo);
        RenderParamEnum(lfo, LfoModule.ParamPolarity, w, ref commitUndo);
        RenderParamSlider(lfo, LfoModule.ParamRateCvDepth, w, ref commitUndo);
        RenderParamSlider(lfo, LfoModule.ParamPhaseDeg, w, ref commitUndo);
        MeterWidgets.DrawCvBar(lfo.MeterCv, w);
        ImGui.TextUnformatted($"CV: {lfo.MeterCv:+0.00;-0.00; 0.00}");
    }

    private static void RenderCvUtility(CvUtilityModule cvu, ref bool commitUndo)
    {
        const float w = 190f;
        ImGui.TextUnformatted("-- Envelope Follower --");
        RenderParamSlider(cvu, CvUtilityModule.ParamAttackMs, w, ref commitUndo);
        RenderParamSlider(cvu, CvUtilityModule.ParamReleaseMs, w, ref commitUndo);
        RenderParamSlider(cvu, CvUtilityModule.ParamEnvGain, w, ref commitUndo);
        ImGui.TextUnformatted("-- CV Math / Attenuverter --");
        RenderParamEnum(cvu, CvUtilityModule.ParamMathOp, w, ref commitUndo);
        RenderParamSlider(cvu, CvUtilityModule.ParamScale, w, ref commitUndo);
        RenderParamSlider(cvu, CvUtilityModule.ParamOffset, w, ref commitUndo);
        RenderParamEnum(cvu, CvUtilityModule.ParamClamp, w, ref commitUndo);
        MeterWidgets.DrawCvBar(cvu.MeterCv, w);
    }

    private static void RenderClock(ClockModule clk, ref bool commitUndo)
    {
        const float w = 195f;
        bool running = clk.GetParameter(ClockModule.ParamRun) >= 0.5f;
        if (ImGui.Button(running ? "Stop" : "Start", new Vector2(92f, 0f)))
        {
            clk.SetParameter(ClockModule.ParamRun, running ? 0f : 1f);
            commitUndo = true;
        }
        ImGui.SameLine();
        if (ImGui.Button("Reset", new Vector2(95f, 0f)))
        {
            clk.TriggerManualReset();
        }

        CvVisualWidgets.DrawClockLeds(clk, w);
        RenderParamSlider(clk, ClockModule.ParamBpm, w, ref commitUndo);
        RenderParamSlider(clk, ClockModule.ParamSwing, w, ref commitUndo);
        RenderParamSlider(clk, ClockModule.ParamPulseWidth, w, ref commitUndo);
        RenderParamSlider(clk, ClockModule.ParamBpmCvDepth, w, ref commitUndo);
    }

    private static void RenderSequencer(SequencerModule seq, ref bool commitUndo)
    {
        const float w = 265f;
        CvVisualWidgets.DrawSequencerStepGrid(seq, w, 72f, out bool gridCommit);
        if (gridCommit) commitUndo = true;

        ImGui.TextDisabled("Drag bars=Pitch | LClick=Gate | RClick=Accent");

        if (ImGui.Button("Random", new Vector2(84f, 0f)))
        {
            seq.RandomizePattern();
            commitUndo = true;
        }
        ImGui.SameLine();
        if (ImGui.Button("Arp Motif", new Vector2(84f, 0f)))
        {
            seq.LoadMusicalDefaultPattern();
            commitUndo = true;
        }
        ImGui.SameLine();
        if (ImGui.Button("Clear", new Vector2(81f, 0f)))
        {
            seq.ClearPattern();
            commitUndo = true;
        }

        int steps = Math.Clamp((int)MathF.Round(seq.GetParameter(SequencerModule.ParamStepCount)), 2, SequencerModule.MaxSteps);
        ImGui.SetNextItemWidth(w);
        if (ImGui.SliderInt("##steps", ref steps, 2, 16, "Steps: %d", ImGuiSliderFlags.NoInput))
        {
            seq.SetParameter(SequencerModule.ParamStepCount, steps);
        }
        bool openedSteps = ValueInputPopup.AttachToLastSlider(
            $"{seq.DisplayName} — Steps",
            steps, 2f, 16f, seq.Parameters[SequencerModule.ParamStepCount].Default, ValueInputKind.Integer, "",
            val => seq.SetParameter(SequencerModule.ParamStepCount, val));
        if (!openedSteps && ImGui.IsItemDeactivatedAfterEdit()) commitUndo = true;

        RenderParamEnum(seq, SequencerModule.ParamDirection, w, ref commitUndo);
        RenderParamSlider(seq, SequencerModule.ParamRangeOctaves, w, ref commitUndo);
        RenderParamSlider(seq, SequencerModule.ParamGlideMs, w, ref commitUndo);
        RenderParamSlider(seq, SequencerModule.ParamGateLength, w, ref commitUndo);
    }

    private static void RenderAdsr(AdsrModule adsr, ref bool commitUndo)
    {
        const float w = 205f;
        AdsrCurveWidget.DrawEnvelopeCurve(adsr, w, 68f);

        ImGui.Button("Hold Manual Gate", new Vector2(w, 0f));
        adsr.ManualGateHeld = ImGui.IsItemActive();

        RenderParamSlider(adsr, AdsrModule.ParamAttackMs, w, ref commitUndo);
        RenderParamSlider(adsr, AdsrModule.ParamDecayMs, w, ref commitUndo);
        RenderParamSlider(adsr, AdsrModule.ParamSustain, w, ref commitUndo);
        RenderParamSlider(adsr, AdsrModule.ParamReleaseMs, w, ref commitUndo);
        RenderParamSlider(adsr, AdsrModule.ParamCurve, w, ref commitUndo);
        ImGui.TextUnformatted($"Stage: {adsr.LiveStage}  ({adsr.LiveLevel:0.00})");
    }

    private static void RenderQuantizer(QuantizerModule quant, ref bool commitUndo)
    {
        const float w = 215f;
        CvVisualWidgets.DrawQuantizerKeyboard(quant, w, 46f, out bool kbdCommit);
        if (kbdCommit) commitUndo = true;

        ImGui.TextUnformatted($"Note: {quant.FormatLiveNoteName()}  ({quant.MeterCv:+0.000;-0.000; 0.000} V)");
        RenderParamEnum(quant, QuantizerModule.ParamScale, w, ref commitUndo);
        RenderParamEnum(quant, QuantizerModule.ParamRootNote, w, ref commitUndo);

        int oct = (int)MathF.Round(quant.GetParameter(QuantizerModule.ParamOctaveShift));
        ImGui.SetNextItemWidth(w);
        if (ImGui.SliderInt("##qoct", ref oct, -3, 3, "Octave Shift: %+d", ImGuiSliderFlags.NoInput))
        {
            quant.SetParameter(QuantizerModule.ParamOctaveShift, oct);
        }
        bool openedOct = ValueInputPopup.AttachToLastSlider(
            $"{quant.DisplayName} — Octave Shift",
            oct, -3f, 3f, quant.Parameters[QuantizerModule.ParamOctaveShift].Default, ValueInputKind.Integer, "oct",
            val => quant.SetParameter(QuantizerModule.ParamOctaveShift, val));
        if (!openedOct && ImGui.IsItemDeactivatedAfterEdit()) commitUndo = true;

        RenderParamSlider(quant, QuantizerModule.ParamInputScale, w, ref commitUndo);
    }

    private static void RenderPossibilitySeq(PossibilitySeqModule seq, ref bool commitUndo)
    {
        const float w = 275f;
        PossibilityWidgets.DrawPossibilitySeqGrid(seq, w, out bool gridCommit);
        if (gridCommit) commitUndo = true;

        int steps = Math.Clamp((int)MathF.Round(seq.GetParameter(PossibilitySeqModule.ParamSteps)), 1, PossibilityMath.MaxSteps);
        ImGui.SetNextItemWidth(w);
        if (ImGui.SliderInt("##psteps", ref steps, 1, 16, "Steps: %d", ImGuiSliderFlags.NoInput))
        {
            seq.SetParameter(PossibilitySeqModule.ParamSteps, steps);
        }
        bool openedPSteps = ValueInputPopup.AttachToLastSlider(
            $"{seq.DisplayName} — Steps",
            steps, 1f, 16f, seq.Parameters[PossibilitySeqModule.ParamSteps].Default, ValueInputKind.Integer, "",
            val => seq.SetParameter(PossibilitySeqModule.ParamSteps, val));
        if (!openedPSteps && ImGui.IsItemDeactivatedAfterEdit()) commitUndo = true;

        RenderParamEnum(seq, PossibilitySeqModule.ParamMode, w, ref commitUndo);
        RenderParamCheckbox(seq, PossibilitySeqModule.ParamBalanced, ref commitUndo);
        ImGui.SameLine();
        if (ImGui.Button("Reroll", new Vector2(85f, 0f)))
        {
            seq.TriggerManualReroll();
        }

        RenderSeedStepper(seq, PossibilitySeqModule.ParamSeed, w, ref commitUndo);
    }

    private static void RenderPossibilitySelector(PossibilitySelectorModule sel, ref bool commitUndo)
    {
        const float w = 275f;
        int steps = Math.Clamp((int)MathF.Round(sel.GetParameter(PossibilitySelectorModule.ParamSteps)), 1, PossibilityMath.MaxSteps);
        PossibilityWidgets.DrawPossibilityRouteGrid(sel.RouteEngine, steps, w, out bool gridCommit);
        if (gridCommit) commitUndo = true;

        ImGui.SetNextItemWidth(w);
        if (ImGui.SliderInt("##pssteps", ref steps, 1, 16, "Steps: %d", ImGuiSliderFlags.NoInput))
        {
            sel.SetParameter(PossibilitySelectorModule.ParamSteps, steps);
        }
        bool openedPsSteps = ValueInputPopup.AttachToLastSlider(
            $"{sel.DisplayName} — Steps",
            steps, 1f, 16f, sel.Parameters[PossibilitySelectorModule.ParamSteps].Default, ValueInputKind.Integer, "",
            val => sel.SetParameter(PossibilitySelectorModule.ParamSteps, val));
        if (!openedPsSteps && ImGui.IsItemDeactivatedAfterEdit()) commitUndo = true;

        RenderParamEnum(sel, PossibilitySelectorModule.ParamMode, w, ref commitUndo);
        RenderParamCheckbox(sel, PossibilitySelectorModule.ParamBalanced, ref commitUndo);
        ImGui.SameLine();
        if (ImGui.Button("Reroll", new Vector2(85f, 0f)))
        {
            sel.RouteEngine.TriggerManualReroll();
        }

        RenderSeedStepper(sel, PossibilitySelectorModule.ParamSeed, w, ref commitUndo);

        if (ImGui.TreeNode("Output Weights (W1-W4)"))
        {
            RenderParamSlider(sel, PossibilitySelectorModule.ParamWeight1, w - 20f, ref commitUndo);
            RenderParamSlider(sel, PossibilitySelectorModule.ParamWeight2, w - 20f, ref commitUndo);
            RenderParamSlider(sel, PossibilitySelectorModule.ParamWeight3, w - 20f, ref commitUndo);
            RenderParamSlider(sel, PossibilitySelectorModule.ParamWeight4, w - 20f, ref commitUndo);
            ImGui.TreePop();
        }
    }

    private static void RenderPossibilityAudioRouter(PossibilityAudioRouterModule router, ref bool commitUndo)
    {
        const float w = 275f;
        int steps = Math.Clamp((int)MathF.Round(router.GetParameter(PossibilityAudioRouterModule.ParamSteps)), 1, PossibilityMath.MaxSteps);
        PossibilityWidgets.DrawPossibilityRouteGrid(router.RouteEngine, steps, w, out bool gridCommit);
        if (gridCommit) commitUndo = true;

        ImGui.SetNextItemWidth(w);
        if (ImGui.SliderInt("##prsteps", ref steps, 1, 16, "Steps: %d", ImGuiSliderFlags.NoInput))
        {
            router.SetParameter(PossibilityAudioRouterModule.ParamSteps, steps);
        }
        bool openedPrSteps = ValueInputPopup.AttachToLastSlider(
            $"{router.DisplayName} — Steps",
            steps, 1f, 16f, router.Parameters[PossibilityAudioRouterModule.ParamSteps].Default, ValueInputKind.Integer, "",
            val => router.SetParameter(PossibilityAudioRouterModule.ParamSteps, val));
        if (!openedPrSteps && ImGui.IsItemDeactivatedAfterEdit()) commitUndo = true;

        RenderParamEnum(router, PossibilityAudioRouterModule.ParamMode, w, ref commitUndo);
        RenderParamSlider(router, PossibilityAudioRouterModule.ParamCrossfadeMs, w, ref commitUndo);
        RenderParamCheckbox(router, PossibilityAudioRouterModule.ParamBalanced, ref commitUndo);
        ImGui.SameLine();
        if (ImGui.Button("Reroll", new Vector2(85f, 0f)))
        {
            router.RouteEngine.TriggerManualReroll();
        }

        RenderSeedStepper(router, PossibilityAudioRouterModule.ParamSeed, w, ref commitUndo);

        if (ImGui.TreeNode("Output Weights (W1-W4)"))
        {
            RenderParamSlider(router, PossibilityAudioRouterModule.ParamWeight1, w - 20f, ref commitUndo);
            RenderParamSlider(router, PossibilityAudioRouterModule.ParamWeight2, w - 20f, ref commitUndo);
            RenderParamSlider(router, PossibilityAudioRouterModule.ParamWeight3, w - 20f, ref commitUndo);
            RenderParamSlider(router, PossibilityAudioRouterModule.ParamWeight4, w - 20f, ref commitUndo);
            ImGui.TreePop();
        }

        MeterWidgets.DrawStereoHorizontalMeter(router.MeterPeakLeft, router.MeterPeakRight, w);
    }

    private static void RenderSeedStepper(IAudioModule mod, int seedParamIdx, float width, ref bool commitUndo)
    {
        int seed = Math.Max(0, (int)MathF.Round(mod.GetParameter(seedParamIdx)));
        ImGui.SetNextItemWidth(width - 96f);
        if (ImGui.InputInt("Seed##seed", ref seed, 1, 10))
        {
            mod.SetParameter(seedParamIdx, Math.Clamp(seed, 0, 9999));
            commitUndo = true;
        }
    }

    private static void RenderEqualizer(EqualizerModule eq, AppController controller, ref bool commitUndo)
    {
        const float w = 308f;
        RenderBypassToggle(eq, ref commitUndo);

        // Real-time CV-modulated frequency response plot
        EqCurveWidget.DrawResponseCurve(eq, controller.Engine.SampleRate, w, 96f);

        // Compact 5-band gain sliders + Freq/Q row with clean horizontal breathing room
        string[] labels = ["B1 Low", "B2 LoM", "B3 Mid", "B4 HiM", "B5 Hi "];
        for (int b = 0; b < EqualizerModule.BandCount; b++)
        {
            ImGui.PushID(b);
            int bandIdx = b;
            int gainIdx = EqualizerModule.BandGainParam(bandIdx);
            int freqIdx = EqualizerModule.BandFreqParam(bandIdx);
            int qIdx = EqualizerModule.BandQParam(bandIdx);
            float gain = eq.GetParameter(gainIdx);
            float freq = eq.GetParameter(freqIdx);

            ImGui.SetNextItemWidth(142f);
            if (ImGui.SliderFloat("##g", ref gain, -18f, 18f, $"{labels[b]} {gain:+0.0;-0.0;0.0} dB", ImGuiSliderFlags.NoInput))
            {
                eq.SetParameter(gainIdx, gain);
            }
            bool openedGain = ValueInputPopup.AttachToLastSlider(
                $"{eq.DisplayName} — {labels[b].Trim()} Gain",
                gain, -18f, 18f, eq.Parameters[gainIdx].Default, ValueInputKind.Float, "dB",
                val => eq.SetParameter(gainIdx, val));
            if (!openedGain && ImGui.IsItemDeactivatedAfterEdit()) commitUndo = true;

            ImGui.SameLine(0f, 6f);
            ImGui.SetNextItemWidth(94f);
            if (ImGui.SliderFloat("##f", ref freq, 20f, 18000f, $"{freq:0} Hz", ImGuiSliderFlags.Logarithmic | ImGuiSliderFlags.NoInput))
            {
                eq.SetParameter(freqIdx, freq);
            }
            bool openedFreq = ValueInputPopup.AttachToLastSlider(
                $"{eq.DisplayName} — {labels[b].Trim()} Freq",
                freq, 20f, 18000f, eq.Parameters[freqIdx].Default, ValueInputKind.Float, "Hz",
                val => eq.SetParameter(freqIdx, val));
            if (!openedFreq && ImGui.IsItemDeactivatedAfterEdit()) commitUndo = true;

            ImGui.SameLine(0f, 6f);
            float q = eq.GetParameter(qIdx);
            ImGui.SetNextItemWidth(60f);
            if (ImGui.SliderFloat("##q", ref q, 0.3f, 10f, $"Q {q:0.0}", ImGuiSliderFlags.Logarithmic | ImGuiSliderFlags.NoInput))
            {
                eq.SetParameter(qIdx, q);
            }
            bool openedQ = ValueInputPopup.AttachToLastSlider(
                $"{eq.DisplayName} — {labels[b].Trim()} Q",
                q, 0.3f, 10f, eq.Parameters[qIdx].Default, ValueInputKind.Float, "",
                val => eq.SetParameter(qIdx, val));
            if (!openedQ && ImGui.IsItemDeactivatedAfterEdit()) commitUndo = true;
            ImGui.PopID();
        }

        DrawNodeSeparator(w);
        ImGui.TextUnformatted("CV Pitch Separation & Shift");
        RenderParamSlider(eq, EqualizerModule.ParamSpreadBase, w, ref commitUndo);
        RenderParamSlider(eq, EqualizerModule.ParamSpreadCvDepth, w, ref commitUndo);
        RenderParamSlider(eq, EqualizerModule.ParamShiftCvDepth, w, ref commitUndo);
        RenderParamSlider(eq, EqualizerModule.ParamBandGainCvDepth, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(eq.MeterPeakLeft, eq.MeterPeakRight, w);
    }

    private static void RenderEcho(EchoModule echo, ref bool commitUndo)
    {
        const float w = 195f;
        RenderBypassToggle(echo, ref commitUndo);
        RenderParamSlider(echo, EchoModule.ParamDelayMs, w, ref commitUndo);
        RenderParamSlider(echo, EchoModule.ParamFeedback, w, ref commitUndo);
        RenderParamSlider(echo, EchoModule.ParamDampingHz, w, ref commitUndo);
        RenderParamSlider(echo, EchoModule.ParamMix, w, ref commitUndo);
        RenderParamCheckbox(echo, EchoModule.ParamPingPong, ref commitUndo);
        RenderParamSlider(echo, EchoModule.ParamTimeCvDepthMs, w, ref commitUndo);
        RenderParamSlider(echo, EchoModule.ParamFeedbackCvDepth, w, ref commitUndo);
        RenderParamSlider(echo, EchoModule.ParamMixCvDepth, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(echo.MeterPeakLeft, echo.MeterPeakRight, w);
    }

    private static void RenderReverb(ReverbModule rev, ref bool commitUndo)
    {
        const float w = 195f;
        RenderBypassToggle(rev, ref commitUndo);
        RenderParamSlider(rev, ReverbModule.ParamRoomSize, w, ref commitUndo);
        RenderParamSlider(rev, ReverbModule.ParamDamping, w, ref commitUndo);
        RenderParamSlider(rev, ReverbModule.ParamPreDelayMs, w, ref commitUndo);
        RenderParamSlider(rev, ReverbModule.ParamWidth, w, ref commitUndo);
        RenderParamSlider(rev, ReverbModule.ParamMix, w, ref commitUndo);
        RenderParamCheckbox(rev, ReverbModule.ParamFreeze, ref commitUndo);
        RenderParamSlider(rev, ReverbModule.ParamRoomCvDepth, w, ref commitUndo);
        RenderParamSlider(rev, ReverbModule.ParamMixCvDepth, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(rev.MeterPeakLeft, rev.MeterPeakRight, w);
    }

    private static void RenderCompressor(CompressorModule comp, ref bool commitUndo)
    {
        const float w = 215f;
        RenderBypassToggle(comp, ref commitUndo);
        StudioFxWidgets.DrawCompressorCurveAndGrMeter(comp, w, 78f);
        ImGui.TextUnformatted($"GR: -{comp.LiveGainReductionDb:0.0} dB  |  Det: {comp.LiveDetectorDb:0.0} dB");
        RenderParamSlider(comp, CompressorModule.ParamThresholdDb, w, ref commitUndo);
        RenderParamSlider(comp, CompressorModule.ParamRatio, w, ref commitUndo);
        RenderParamSlider(comp, CompressorModule.ParamAttackMs, w, ref commitUndo);
        RenderParamSlider(comp, CompressorModule.ParamReleaseMs, w, ref commitUndo);
        RenderParamSlider(comp, CompressorModule.ParamKneeDb, w, ref commitUndo);
        RenderParamSlider(comp, CompressorModule.ParamMakeupDb, w, ref commitUndo);
        RenderParamSlider(comp, CompressorModule.ParamMix, w, ref commitUndo);
        RenderParamSlider(comp, CompressorModule.ParamSidechainHpHz, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(comp.MeterPeakLeft, comp.MeterPeakRight, w);
    }

    private static void RenderChorus(ChorusFlangerModule ch, ref bool commitUndo)
    {
        const float w = 200f;
        RenderBypassToggle(ch, ref commitUndo);
        RenderParamEnum(ch, ChorusFlangerModule.ParamMode, w, ref commitUndo);
        RenderParamSlider(ch, ChorusFlangerModule.ParamRateHz, w, ref commitUndo);
        RenderParamSlider(ch, ChorusFlangerModule.ParamDepthMs, w, ref commitUndo);
        RenderParamSlider(ch, ChorusFlangerModule.ParamBaseDelayMs, w, ref commitUndo);
        RenderParamSlider(ch, ChorusFlangerModule.ParamFeedback, w, ref commitUndo);
        RenderParamSlider(ch, ChorusFlangerModule.ParamStereoSpread, w, ref commitUndo);
        RenderParamSlider(ch, ChorusFlangerModule.ParamMix, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(ch.MeterPeakLeft, ch.MeterPeakRight, w);
    }

    private static void RenderDistortion(DistortionModule dist, ref bool commitUndo)
    {
        const float w = 205f;
        RenderBypassToggle(dist, ref commitUndo);
        StudioFxWidgets.DrawWaveshaperCurve(dist, w, 64f);
        RenderParamEnum(dist, DistortionModule.ParamMode, w, ref commitUndo);
        RenderParamSlider(dist, DistortionModule.ParamDrive, w, ref commitUndo);
        RenderParamSlider(dist, DistortionModule.ParamToneHz, w, ref commitUndo);
        RenderParamSlider(dist, DistortionModule.ParamBitDepth, w, ref commitUndo);
        RenderParamSlider(dist, DistortionModule.ParamDownsample, w, ref commitUndo);
        RenderParamSlider(dist, DistortionModule.ParamMix, w, ref commitUndo);
        RenderParamSlider(dist, DistortionModule.ParamOutputDb, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(dist.MeterPeakLeft, dist.MeterPeakRight, w);
    }

    private static void RenderVocoder(VocoderModule voc, ref bool commitUndo)
    {
        const float w = 250f;
        RenderBypassToggle(voc, ref commitUndo);
        ImGui.SameLine(0f, 12f);
        RenderParamCheckbox(voc, VocoderModule.ParamHold, ref commitUndo);

        SpectralFxWidgets.DrawVocoderBandBars(voc, w, 68f);
        string shiftSign = voc.LiveFormantShiftOct >= 0f ? "+" : "";
        ImGui.TextUnformatted($"Formant: {shiftSign}{voc.LiveFormantShiftOct:0.00} oct  |  16 Bands");

        RenderParamSlider(voc, VocoderModule.ParamFormantShift, w, ref commitUndo);
        RenderParamSlider(voc, VocoderModule.ParamBandQ, w, ref commitUndo);
        RenderParamSlider(voc, VocoderModule.ParamAttackMs, w, ref commitUndo);
        RenderParamSlider(voc, VocoderModule.ParamReleaseMs, w, ref commitUndo);
        RenderParamSlider(voc, VocoderModule.ParamSibilance, w, ref commitUndo);
        RenderParamSlider(voc, VocoderModule.ParamModGainDb, w, ref commitUndo);
        RenderParamSlider(voc, VocoderModule.ParamOutputDb, w, ref commitUndo);
        RenderParamSlider(voc, VocoderModule.ParamMix, w, ref commitUndo);
        RenderParamSlider(voc, VocoderModule.ParamShiftCvDepth, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(voc.MeterPeakLeft, voc.MeterPeakRight, w);
    }

    private static void RenderPitchShifter(PitchShifterModule ps, ref bool commitUndo)
    {
        const float w = 205f;
        RenderBypassToggle(ps, ref commitUndo);
        SpectralFxWidgets.DrawPitchShifterMonitor(ps, w, 34f);

        // One-click musical interval snap buttons
        ReadOnlySpan<(string Label, float Semi)> snaps = [("-12", -12f), ("-7", -7f), ("0", 0f), ("+7", 7f), ("+12", 12f)];
        const float btnW = 37f;
        for (int i = 0; i < snaps.Length; i++)
        {
            if (i > 0) ImGui.SameLine(0f, 5f);
            if (ImGui.Button(snaps[i].Label, new Vector2(btnW, 0f)))
            {
                ps.SetParameter(PitchShifterModule.ParamSemitones, snaps[i].Semi);
                ps.SetParameter(PitchShifterModule.ParamFineCents, 0f);
                commitUndo = true;
            }
        }

        RenderParamSlider(ps, PitchShifterModule.ParamSemitones, w, ref commitUndo);
        RenderParamSlider(ps, PitchShifterModule.ParamFineCents, w, ref commitUndo);
        RenderParamSlider(ps, PitchShifterModule.ParamWindowMs, w, ref commitUndo);
        RenderParamSlider(ps, PitchShifterModule.ParamFeedback, w, ref commitUndo);
        RenderParamSlider(ps, PitchShifterModule.ParamStereoDetune, w, ref commitUndo);
        RenderParamSlider(ps, PitchShifterModule.ParamMix, w, ref commitUndo);
        RenderParamSlider(ps, PitchShifterModule.ParamPitchCvDepth, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(ps.MeterPeakLeft, ps.MeterPeakRight, w);
    }

    private static void RenderGranularCloud(GranularCloudModule gc, ref bool commitUndo)
    {
        const float w = 245f;
        RenderBypassToggle(gc, ref commitUndo);
        ImGui.SameLine(0f, 12f);
        bool freeze = gc.GetParameter(GranularCloudModule.ParamFreeze) >= 0.5f;
        if (ImGui.Button(freeze ? "UNFREEZE BUFFER" : "FREEZE BUFFER", new Vector2(158f, 0f)))
        {
            gc.SetParameter(GranularCloudModule.ParamFreeze, freeze ? 0f : 1f);
            commitUndo = true;
        }

        SpectralFxWidgets.DrawGranularCloudVisualizer(gc, w, 66f);
        ImGui.TextUnformatted($"Grains: {gc.LiveActiveGrains,2}/{GranularCloudModule.MaxGrains}  |  4.0s {(gc.LiveFrozen ? "[FROZEN]" : "[LIVE]")}");

        RenderParamSlider(gc, GranularCloudModule.ParamPosition, w, ref commitUndo);
        RenderParamSlider(gc, GranularCloudModule.ParamGrainSizeMs, w, ref commitUndo);
        RenderParamSlider(gc, GranularCloudModule.ParamDensityHz, w, ref commitUndo);
        RenderParamSlider(gc, GranularCloudModule.ParamSpray, w, ref commitUndo);
        RenderParamSlider(gc, GranularCloudModule.ParamPitchSt, w, ref commitUndo);
        RenderParamSlider(gc, GranularCloudModule.ParamPitchJitter, w, ref commitUndo);
        RenderParamSlider(gc, GranularCloudModule.ParamReverseProb, w, ref commitUndo);
        RenderParamSlider(gc, GranularCloudModule.ParamStereoSpread, w, ref commitUndo);
        RenderParamSlider(gc, GranularCloudModule.ParamMix, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(gc.MeterPeakLeft, gc.MeterPeakRight, w);
    }

    private static void RenderMultibandSplitter(MultibandSplitterModule mb, AppController controller, ref bool commitUndo)
    {
        const float w = 245f;
        MasteringAndModWidgets.DrawMultibandCrossoverCurve(mb, controller.Engine.SampleRate, w, 74f);
        RenderParamSlider(mb, MultibandSplitterModule.ParamLowMidHz, w, ref commitUndo);
        RenderParamSlider(mb, MultibandSplitterModule.ParamMidHighHz, w, ref commitUndo);

        (string Name, int GainIdx, int MuteIdx, int SoloIdx)[] bands =
        [
            ("Low ", MultibandSplitterModule.ParamLowGainDb, MultibandSplitterModule.ParamLowMute, MultibandSplitterModule.ParamLowSolo),
            ("Mid ", MultibandSplitterModule.ParamMidGainDb, MultibandSplitterModule.ParamMidMute, MultibandSplitterModule.ParamMidSolo),
            ("High", MultibandSplitterModule.ParamHighGainDb, MultibandSplitterModule.ParamHighMute, MultibandSplitterModule.ParamHighSolo),
        ];

        for (int b = 0; b < bands.Length; b++)
        {
            ImGui.PushID(b);
            var band = bands[b];
            float g = mb.GetParameter(band.GainIdx);
            ImGui.SetNextItemWidth(148f);
            if (ImGui.SliderFloat("##mbg", ref g, -24f, 12f, $"{band.Name}: {g:+0.0;-0.0;0.0} dB", ImGuiSliderFlags.NoInput))
            {
                mb.SetParameter(band.GainIdx, g);
            }
            bool opened = ValueInputPopup.AttachToLastSlider(
                $"{mb.DisplayName} — {band.Name.Trim()} Band Gain",
                g, -24f, 12f, 0f, ValueInputKind.Float, "dB",
                val => mb.SetParameter(band.GainIdx, val));
            if (!opened && ImGui.IsItemDeactivatedAfterEdit()) commitUndo = true;

            ImGui.SameLine(0f, 6f);
            bool mute = mb.GetParameter(band.MuteIdx) >= 0.5f;
            if (ImGui.Checkbox("M", ref mute))
            {
                mb.SetParameter(band.MuteIdx, mute ? 1f : 0f);
                commitUndo = true;
            }
            ImGui.SameLine(0f, 5f);
            bool solo = mb.GetParameter(band.SoloIdx) >= 0.5f;
            if (ImGui.Checkbox("S", ref solo))
            {
                mb.SetParameter(band.SoloIdx, solo ? 1f : 0f);
                commitUndo = true;
            }
            ImGui.PopID();
        }

        MeterWidgets.DrawStereoHorizontalMeter(mb.MeterPeakLeft, mb.MeterPeakRight, w);
    }

    private static void RenderStereoImager(StereoImagerModule img, ref bool commitUndo)
    {
        const float w = 225f;
        RenderBypassToggle(img, ref commitUndo);
        ImGui.SameLine(0f, 12f);
        RenderParamCheckbox(img, StereoImagerModule.ParamSwapLr, ref commitUndo);

        MasteringAndModWidgets.DrawVectorscopeAndCorrelation(img, w, 92f);
        RenderParamSlider(img, StereoImagerModule.ParamWidth, w, ref commitUndo);
        RenderParamSlider(img, StereoImagerModule.ParamMidGainDb, w, ref commitUndo);
        RenderParamSlider(img, StereoImagerModule.ParamSideGainDb, w, ref commitUndo);
        RenderParamSlider(img, StereoImagerModule.ParamBassMonoHz, w, ref commitUndo);
        RenderParamSlider(img, StereoImagerModule.ParamBalance, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(img.MeterPeakLeft, img.MeterPeakRight, w);
    }

    private static void RenderBrickwallLimiter(BrickwallLimiterModule lim, ref bool commitUndo)
    {
        const float w = 230f;
        RenderBypassToggle(lim, ref commitUndo);
        ImGui.SameLine(0f, 12f);
        RenderParamCheckbox(lim, BrickwallLimiterModule.ParamAutoRelease, ref commitUndo);

        MasteringAndModWidgets.DrawLimiterGrAndLufs(lim, w, 62f);
        RenderParamSlider(lim, BrickwallLimiterModule.ParamDriveDb, w, ref commitUndo);
        RenderParamSlider(lim, BrickwallLimiterModule.ParamCeilingDb, w, ref commitUndo);
        RenderParamSlider(lim, BrickwallLimiterModule.ParamLookAheadMs, w, ref commitUndo);
        RenderParamSlider(lim, BrickwallLimiterModule.ParamReleaseMs, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(lim.MeterPeakLeft, lim.MeterPeakRight, w);
    }

    private static void RenderPhaser(PhaserModule ph, ref bool commitUndo)
    {
        const float w = 215f;
        RenderBypassToggle(ph, ref commitUndo);
        MasteringAndModWidgets.DrawPhaserSweepBar(ph, w, 34f);
        RenderParamEnum(ph, PhaserModule.ParamStages, w, ref commitUndo);
        RenderParamSlider(ph, PhaserModule.ParamRateHz, w, ref commitUndo);
        RenderParamSlider(ph, PhaserModule.ParamCenterHz, w, ref commitUndo);
        RenderParamSlider(ph, PhaserModule.ParamDepthOct, w, ref commitUndo);
        RenderParamSlider(ph, PhaserModule.ParamFeedback, w, ref commitUndo);
        RenderParamSlider(ph, PhaserModule.ParamStereoPhaseDeg, w, ref commitUndo);
        RenderParamSlider(ph, PhaserModule.ParamMix, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(ph.MeterPeakLeft, ph.MeterPeakRight, w);
    }

    private static void RenderRingModFreqShifter(RingModFreqShifterModule rm, ref bool commitUndo)
    {
        const float w = 220f;
        RenderBypassToggle(rm, ref commitUndo);
        string sign = rm.LiveFreqHz >= 0f ? "+" : "";
        ImGui.SameLine(0f, 10f);
        ImGui.TextDisabled($"Live: {sign}{rm.LiveFreqHz:0.0} Hz");

        RenderParamEnum(rm, RingModFreqShifterModule.ParamMode, w, ref commitUndo);
        RenderParamSlider(rm, RingModFreqShifterModule.ParamFreqHz, w, ref commitUndo);
        RenderParamSlider(rm, RingModFreqShifterModule.ParamFineHz, w, ref commitUndo);
        RenderParamSlider(rm, RingModFreqShifterModule.ParamFeedback, w, ref commitUndo);
        RenderParamSlider(rm, RingModFreqShifterModule.ParamMix, w, ref commitUndo);
        RenderParamSlider(rm, RingModFreqShifterModule.ParamFreqCvDepth, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(rm.MeterPeakLeft, rm.MeterPeakRight, w);
    }

    private static void RenderSpatialPanner(SpatialPannerModule sp, ref bool commitUndo)
    {
        const float w = 205f;
        RenderBypassToggle(sp, ref commitUndo);
        MasteringAndModWidgets.DrawSpatialArc(sp, w, 54f);
        RenderParamEnum(sp, SpatialPannerModule.ParamShape, w, ref commitUndo);
        RenderParamSlider(sp, SpatialPannerModule.ParamRateHz, w, ref commitUndo);
        RenderParamSlider(sp, SpatialPannerModule.ParamDepth, w, ref commitUndo);
        RenderParamSlider(sp, SpatialPannerModule.ParamStereoPhaseDeg, w, ref commitUndo);
        RenderParamSlider(sp, SpatialPannerModule.ParamHaasMs, w, ref commitUndo);
        RenderParamSlider(sp, SpatialPannerModule.ParamHaasBassSafeHz, w, ref commitUndo);
        RenderParamSlider(sp, SpatialPannerModule.ParamMix, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(sp.MeterPeakLeft, sp.MeterPeakRight, w);
    }

    private static void RenderAudioLooper(AudioLooperModule looper, ref bool commitUndo)
    {
        const float w = 250f;
        RenderBypassToggle(looper, ref commitUndo);
        LiveAndTapeWidgets.DrawLooperRingAndWaveform(looper, w, 62f);

        LooperTransportState st = looper.LiveState;
        string recLabel = st switch
        {
            LooperTransportState.Recording => "End Rec",
            LooperTransportState.Playing => "Overdub",
            LooperTransportState.Overdubbing => "End Dub",
            _ => "Record",
        };
        if (ImGui.Button(recLabel, new Vector2(68f, 0f))) looper.TriggerRecOverdub();
        ImGui.SameLine(0f, 4f);
        string playLabel = st is LooperTransportState.Playing or LooperTransportState.Overdubbing ? "Stop" : "Play";
        if (ImGui.Button(playLabel, new Vector2(54f, 0f))) looper.TriggerPlayStop();
        ImGui.SameLine(0f, 4f);
        ImGui.BeginDisabled(!looper.LiveCanUndo);
        if (ImGui.Button("Undo", new Vector2(54f, 0f))) looper.TriggerUndo();
        ImGui.EndDisabled();
        ImGui.SameLine(0f, 4f);
        if (ImGui.Button("Clear", new Vector2(58f, 0f))) looper.TriggerClear();

        RenderParamCheckbox(looper, AudioLooperModule.ParamReverse, ref commitUndo);
        ImGui.SameLine(0f, 10f);
        RenderParamCheckbox(looper, AudioLooperModule.ParamHalfSpeed, ref commitUndo);

        RenderParamSlider(looper, AudioLooperModule.ParamMix, w, ref commitUndo);
        RenderParamSlider(looper, AudioLooperModule.ParamFeedback, w, ref commitUndo);

        RenderParamCheckbox(looper, AudioLooperModule.ParamClockSync, ref commitUndo);
        int beats = Math.Clamp((int)MathF.Round(looper.GetParameter(AudioLooperModule.ParamSyncBeats)), 1, 32);
        ImGui.SetNextItemWidth(w);
        if (ImGui.SliderInt("##lbeats", ref beats, 1, 32, "Sync Beats: %d", ImGuiSliderFlags.NoInput))
        {
            looper.SetParameter(AudioLooperModule.ParamSyncBeats, beats);
        }
        bool opened = ValueInputPopup.AttachToLastSlider(
            $"{looper.DisplayName} — Sync Beats",
            beats, 1f, 32f, 8f, ValueInputKind.Integer, "beats",
            val => looper.SetParameter(AudioLooperModule.ParamSyncBeats, val));
        if (!opened && ImGui.IsItemDeactivatedAfterEdit()) commitUndo = true;

        MeterWidgets.DrawStereoHorizontalMeter(looper.MeterPeakLeft, looper.MeterPeakRight, w);
    }

    private static void RenderNoiseGate(NoiseGateModule gate, ref bool commitUndo)
    {
        const float w = 215f;
        RenderBypassToggle(gate, ref commitUndo);
        LiveAndTapeWidgets.DrawNoiseGateMeter(gate, w, 34f);
        RenderParamSlider(gate, NoiseGateModule.ParamThresholdDb, w, ref commitUndo);
        RenderParamSlider(gate, NoiseGateModule.ParamHysteresisDb, w, ref commitUndo);
        RenderParamSlider(gate, NoiseGateModule.ParamRangeDb, w, ref commitUndo);
        RenderParamSlider(gate, NoiseGateModule.ParamAttackMs, w, ref commitUndo);
        RenderParamSlider(gate, NoiseGateModule.ParamHoldMs, w, ref commitUndo);
        RenderParamSlider(gate, NoiseGateModule.ParamReleaseMs, w, ref commitUndo);
        RenderParamSlider(gate, NoiseGateModule.ParamKeyHpHz, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(gate.MeterPeakLeft, gate.MeterPeakRight, w);
    }

    private static void RenderDjIsolator(DjIsolatorModule dj, ref bool commitUndo)
    {
        const float w = 215f;
        RenderBypassToggle(dj, ref commitUndo);

        // Instant -inf dB Club Kill Latch Buttons (Low / Mid / High)
        (string Label, int ParamIdx)[] kills =
        [
            ("KILL L", DjIsolatorModule.ParamKillLow),
            ("KILL M", DjIsolatorModule.ParamKillMid),
            ("KILL H", DjIsolatorModule.ParamKillHigh),
        ];
        const float kBtnW = 68f;
        for (int i = 0; i < kills.Length; i++)
        {
            if (i > 0) ImGui.SameLine(0f, 5f);
            bool killed = dj.GetParameter(kills[i].ParamIdx) >= 0.5f;
            if (killed)
            {
                ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.75f, 0.16f, 0.18f, 1.0f));
                ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.85f, 0.22f, 0.24f, 1.0f));
            }
            if (ImGui.Button(kills[i].Label, new Vector2(kBtnW, 0f)))
            {
                dj.SetParameter(kills[i].ParamIdx, killed ? 0f : 1f);
                commitUndo = true;
            }
            if (killed) ImGui.PopStyleColor(2);
        }

        RenderParamSlider(dj, DjIsolatorModule.ParamLowDb, w, ref commitUndo);
        RenderParamSlider(dj, DjIsolatorModule.ParamMidDb, w, ref commitUndo);
        RenderParamSlider(dj, DjIsolatorModule.ParamHighDb, w, ref commitUndo);
        DrawNodeSeparator(w);
        LiveAndTapeWidgets.DrawDjFilterBar(dj, w);
        RenderParamSlider(dj, DjIsolatorModule.ParamBipolarFilter, w, ref commitUndo);
        RenderParamSlider(dj, DjIsolatorModule.ParamFilterRes, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(dj.MeterPeakLeft, dj.MeterPeakRight, w);
    }

    private static void RenderAmpCab(AmpCabModule amp, ref bool commitUndo)
    {
        const float w = 220f;
        RenderBypassToggle(amp, ref commitUndo);
        RenderParamEnum(amp, AmpCabModule.ParamChannel, w, ref commitUndo);
        RenderParamSlider(amp, AmpCabModule.ParamGain, w, ref commitUndo);
        RenderParamSlider(amp, AmpCabModule.ParamBassDb, w, ref commitUndo);
        RenderParamSlider(amp, AmpCabModule.ParamMidDb, w, ref commitUndo);
        RenderParamSlider(amp, AmpCabModule.ParamTrebleDb, w, ref commitUndo);
        RenderParamSlider(amp, AmpCabModule.ParamPresenceDb, w, ref commitUndo);
        RenderParamEnum(amp, AmpCabModule.ParamCabModel, w, ref commitUndo);
        RenderParamSlider(amp, AmpCabModule.ParamMasterDb, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(amp.MeterPeakLeft, amp.MeterPeakRight, w);
    }

    private static void RenderTapeMachine(TapeMachineModule tape, ref bool commitUndo)
    {
        const float w = 245f;
        RenderBypassToggle(tape, ref commitUndo);
        ImGui.SameLine(0f, 10f);
        RenderParamCheckbox(tape, TapeMachineModule.ParamTapeStopLatch, ref commitUndo);

        LiveAndTapeWidgets.DrawReelToReelDeck(tape, w, 74f);

        // Tactile momentary Tape Stop button (hold to wind reels down, release to spin right back up!)
        bool powerCut = tape.LivePowerCut;
        if (powerCut)
        {
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.72f, 0.22f, 0.14f, 1.0f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0.85f, 0.24f, 0.16f, 1.0f));
        }
        ImGui.Button("HOLD TAPE STOP (Cut Power)", new Vector2(w, 0f));
        tape.ManualStopHeld = ImGui.IsItemActive();
        if (powerCut) ImGui.PopStyleColor(2);

        RenderParamSlider(tape, TapeMachineModule.ParamDrive, w, ref commitUndo);
        RenderParamSlider(tape, TapeMachineModule.ParamWow, w, ref commitUndo);
        RenderParamSlider(tape, TapeMachineModule.ParamFlutter, w, ref commitUndo);
        RenderParamSlider(tape, TapeMachineModule.ParamHeadBumpDb, w, ref commitUndo);
        RenderParamSlider(tape, TapeMachineModule.ParamToneHz, w, ref commitUndo);
        RenderParamSlider(tape, TapeMachineModule.ParamHiss, w, ref commitUndo);
        RenderParamSlider(tape, TapeMachineModule.ParamStopTimeMs, w, ref commitUndo);
        RenderParamSlider(tape, TapeMachineModule.ParamStartTimeMs, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(tape.MeterPeakLeft, tape.MeterPeakRight, w);
    }

    private static void RenderSpringReverb(SpringReverbModule spring, ref bool commitUndo)
    {
        const float w = 205f;
        RenderBypassToggle(spring, ref commitUndo);
        RenderParamSlider(spring, SpringReverbModule.ParamDwell, w, ref commitUndo);
        RenderParamSlider(spring, SpringReverbModule.ParamDrip, w, ref commitUndo);
        RenderParamSlider(spring, SpringReverbModule.ParamToneHz, w, ref commitUndo);
        RenderParamSlider(spring, SpringReverbModule.ParamSlapbackMs, w, ref commitUndo);
        RenderParamSlider(spring, SpringReverbModule.ParamDrive, w, ref commitUndo);
        RenderParamSlider(spring, SpringReverbModule.ParamMix, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(spring.MeterPeakLeft, spring.MeterPeakRight, w);
    }

    private static void RenderKaraokeRemover(KaraokeRemoverModule kar, ref bool commitUndo)
    {
        const float w = 235f;
        RenderBypassToggle(kar, ref commitUndo);
        VocalPackWidgets.DrawKaraokeBandDisplay(kar, w);
        RenderParamEnum(kar, KaraokeRemoverModule.ParamMode, w, ref commitUndo);
        RenderParamSlider(kar, KaraokeRemoverModule.ParamCancelDepth, w, ref commitUndo);
        RenderParamSlider(kar, KaraokeRemoverModule.ParamLowCutHz, w, ref commitUndo);
        RenderParamSlider(kar, KaraokeRemoverModule.ParamHighCutHz, w, ref commitUndo);
        RenderParamSlider(kar, KaraokeRemoverModule.ParamBassKeep, w, ref commitUndo);
        RenderParamSlider(kar, KaraokeRemoverModule.ParamBackingWidth, w, ref commitUndo);
        RenderParamSlider(kar, KaraokeRemoverModule.ParamOutputGainDb, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(kar.MeterPeakLeft, kar.MeterPeakRight, w);
    }

    private static void RenderVocalTuner(VocalTunerHarmonizerModule tuner, ref bool commitUndo)
    {
        const float w = 245f;
        RenderBypassToggle(tuner, ref commitUndo);
        VocalPackWidgets.DrawVocalTunerMeter(tuner, w);
        RenderParamEnum(tuner, VocalTunerHarmonizerModule.ParamKey, w, ref commitUndo);
        RenderParamEnum(tuner, VocalTunerHarmonizerModule.ParamScale, w, ref commitUndo);
        RenderParamSlider(tuner, VocalTunerHarmonizerModule.ParamRetuneMs, w, ref commitUndo);
        RenderParamSlider(tuner, VocalTunerHarmonizerModule.ParamAmount, w, ref commitUndo);
        RenderParamSlider(tuner, VocalTunerHarmonizerModule.ParamHumanize, w, ref commitUndo);
        DrawNodeSeparator(w);
        RenderParamEnum(tuner, VocalTunerHarmonizerModule.ParamHarm1, w, ref commitUndo);
        RenderParamEnum(tuner, VocalTunerHarmonizerModule.ParamHarm2, w, ref commitUndo);
        RenderParamSlider(tuner, VocalTunerHarmonizerModule.ParamHarmMix, w, ref commitUndo);
        RenderParamSlider(tuner, VocalTunerHarmonizerModule.ParamHarmSpread, w, ref commitUndo);
        RenderParamSlider(tuner, VocalTunerHarmonizerModule.ParamWetMix, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(tuner.MeterPeakLeft, tuner.MeterPeakRight, w);
    }

    private static void RenderVocalStrip(VocalStripModule strip, ref bool commitUndo)
    {
        const float w = 225f;
        RenderBypassToggle(strip, ref commitUndo);
        VocalPackWidgets.DrawVocalStripMeters(strip, w);
        RenderParamSlider(strip, VocalStripModule.ParamHpfHz, w, ref commitUndo);
        RenderParamSlider(strip, VocalStripModule.ParamDeEssAmount, w, ref commitUndo);
        RenderParamSlider(strip, VocalStripModule.ParamDeEssFreqHz, w, ref commitUndo);
        DrawNodeSeparator(w);
        RenderParamSlider(strip, VocalStripModule.ParamOptoComp, w, ref commitUndo);
        RenderParamSlider(strip, VocalStripModule.ParamWarmthDb, w, ref commitUndo);
        RenderParamSlider(strip, VocalStripModule.ParamPresenceDb, w, ref commitUndo);
        RenderParamSlider(strip, VocalStripModule.ParamAirExciter, w, ref commitUndo);
        RenderParamSlider(strip, VocalStripModule.ParamOutputDb, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(strip.MeterPeakLeft, strip.MeterPeakRight, w);
    }

    private static void RenderCursedVocalTrainer(CursedVocalTrainerModule trainer, ref bool commitUndo)
    {
        const float w = 245f;
        RenderBypassToggle(trainer, ref commitUndo);
        ImGui.SameLine();
        if (ImGui.SmallButton("Reset Streak"))
        {
            trainer.ResetStreak();
        }
        VocalPackWidgets.DrawCursedVocalDisplay(trainer, w);

        // One-click training stage presets (Warmup -> Laggy -> Jammer -> Cursed Boss)
        float btnW = (w - 12f) * 0.25f;
        if (ImGui.Button("Warmup", new Vector2(btnW, 0f))) { trainer.ApplyPreset(CursedVocalPreset.Warmup); commitUndo = true; }
        ImGui.SameLine(0f, 4f);
        if (ImGui.Button("Laggy", new Vector2(btnW, 0f))) { trainer.ApplyPreset(CursedVocalPreset.LaggyMonitor); commitUndo = true; }
        ImGui.SameLine(0f, 4f);
        if (ImGui.Button("Jammer", new Vector2(btnW, 0f))) { trainer.ApplyPreset(CursedVocalPreset.SpeechJammer); commitUndo = true; }
        ImGui.SameLine(0f, 4f);
        if (ImGui.Button("Cursed", new Vector2(btnW, 0f))) { trainer.ApplyPreset(CursedVocalPreset.CursedBoss); commitUndo = true; }

        RenderParamEnum(trainer, CursedVocalTrainerModule.ParamMode, w, ref commitUndo);
        RenderParamSlider(trainer, CursedVocalTrainerModule.ParamDelayMs, w, ref commitUndo);
        RenderParamSlider(trainer, CursedVocalTrainerModule.ParamExposureMix, w, ref commitUndo);
        RenderParamSlider(trainer, CursedVocalTrainerModule.ParamCurseDrift, w, ref commitUndo);
        RenderParamSlider(trainer, CursedVocalTrainerModule.ParamDetuneCents, w, ref commitUndo);
        DrawNodeSeparator(w);
        RenderParamSlider(trainer, CursedVocalTrainerModule.ParamFeedback, w, ref commitUndo);
        RenderParamSlider(trainer, CursedVocalTrainerModule.ParamAutoRampSec, w, ref commitUndo);
        RenderParamSlider(trainer, CursedVocalTrainerModule.ParamToneTilt, w, ref commitUndo);
        RenderParamSlider(trainer, CursedVocalTrainerModule.ParamSafetyCeilingDb, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(trainer.MeterPeakLeft, trainer.MeterPeakRight, w);
    }

    private static void RenderVoiceToCv(VoiceToCvModule v2c, ref bool commitUndo)
    {
        const float w = 220f;
        VocalPackWidgets.DrawVoiceToCvDisplay(v2c, w);
        RenderParamSlider(v2c, VoiceToCvModule.ParamThresholdDb, w, ref commitUndo);
        RenderParamSlider(v2c, VoiceToCvModule.ParamGlideMs, w, ref commitUndo);
        RenderParamEnum(v2c, VoiceToCvModule.ParamQuantizeScale, w, ref commitUndo);
        RenderParamEnum(v2c, VoiceToCvModule.ParamRootKey, w, ref commitUndo);
        RenderParamSlider(v2c, VoiceToCvModule.ParamOctaveShift, w, ref commitUndo);
        RenderParamSlider(v2c, VoiceToCvModule.ParamEnvGain, w, ref commitUndo);
        MeterWidgets.DrawCvBar(v2c.MeterCv, w);
    }

    private static void RenderPlaylistDeck(PlaylistDeckModule deck, AppController controller, ref bool commitUndo)
    {
        const float w = 290f;
        int count = deck.TrackCount;
        int curIdx = deck.CurrentIndex;
        string header = count > 0
            ? $"[{curIdx + 1}/{count}] {Truncate(deck.CurrentTrackTitle, 28)}"
            : "(Empty Playlist — Add Folder/Files)";
        ImGui.TextUnformatted(header);

        // Action bar: + Folder (non-blocking SDL3 native Explorer folder picker!), + Files, Clear
        if (ImGui.Button("+ Folder", new Vector2(92f, 0f)))
        {
            int deckNodeId = deck.Id;
            NativeFileDialog.OpenFolderAsync(folder =>
            {
                if (string.IsNullOrWhiteSpace(folder)) return;
                controller.EnqueueMainThreadAction(() =>
                {
                    if (controller.Engine.Graph.Nodes.FirstOrDefault(n => n.Id == deckNodeId)?.Module is not PlaylistDeckModule liveDeck)
                    {
                        return;
                    }
                    int added = liveDeck.AddFolder(folder, includeSubdirectories: false, autoPlayIfEmpty: true);
                    controller.SetStatus(added > 0
                        ? $"Added {added} tracks from {Path.GetFileName(folder)}"
                        : "No audio/video media files found in selected folder.");
                    if (added > 0) controller.CommitUndoSnapshot();
                });
            }, Environment.GetFolderPath(Environment.SpecialFolder.MyMusic));
        }
        ImGui.SameLine(0f, 4f);
        if (ImGui.Button("+ Files", new Vector2(92f, 0f)))
        {
            IReadOnlyList<string> picked = NativeFileDialog.OpenMultipleFiles(
                "Add Audio or Video Files to Playlist",
                "All Media Files\0*.mp3;*.wav;*.flac;*.ogg;*.opus;*.m4a;*.aac;*.wma;*.mp4;*.mkv;*.mov;*.webm;*.avi\0All Files (*.*)\0*.*\0\0");
            if (picked.Count > 0)
            {
                int added = deck.AddFiles(picked, autoPlayIfEmpty: true);
                controller.SetStatus($"Queued {added} track(s) in Playlist Deck");
                if (added > 0) commitUndo = true;
            }
        }
        ImGui.SameLine(0f, 4f);
        if (ImGui.Button("Clear", new Vector2(98f, 0f)) && count > 0)
        {
            deck.ClearPlaylist();
            commitUndo = true;
        }

        // Clickable 96-bin waveform overview + scrub
        ConsolePackWidgets.DrawClickableWaveform(deck, w, 46f);

        // Transport row: Prev | Play/Pause | Stop | Next | Time
        if (ImGui.Button("|<", new Vector2(36f, 0f))) deck.PreviousTrack();
        ImGui.SameLine(0f, 4f);
        if (deck.IsPlaying)
        {
            if (ImGui.Button("Pause", new Vector2(64f, 0f))) deck.Pause();
        }
        else
        {
            if (ImGui.Button("Play", new Vector2(64f, 0f))) deck.Play();
        }
        ImGui.SameLine(0f, 4f);
        if (ImGui.Button("Stop", new Vector2(52f, 0f))) deck.Stop();
        ImGui.SameLine(0f, 4f);
        if (ImGui.Button(">|", new Vector2(36f, 0f))) deck.NextTrack();
        ImGui.SameLine(0f, 8f);
        ImGui.TextDisabled($"{FormatTime((float)deck.PositionSeconds)}/{FormatTime((float)deck.DurationSeconds)}");

        // Compact scrollable track queue
        if (count > 0)
        {
            IReadOnlyList<PlaylistTrackItem> snapshot = deck.GetTracksSnapshot();
            float listH = MathF.Min(86f, MathF.Max(34f, snapshot.Count * 20f + 6f));
            if (ImGui.BeginChild("##pl_queue", new Vector2(w, listH), ImGuiChildFlags.Borders))
            {
                for (int i = 0; i < snapshot.Count; i++)
                {
                    bool selected = i == curIdx;
                    string lbl = $"{i + 1:00}. {Truncate(snapshot[i].Title, 32)}##tr{i}";
                    if (ImGui.Selectable(lbl, selected))
                    {
                        deck.SelectTrack(i, autoPlay: true);
                    }
                    if (ImGui.BeginPopupContextItem($"##trpop{i}"))
                    {
                        if (ImGui.MenuItem("Play Track")) deck.SelectTrack(i, autoPlay: true);
                        if (ImGui.MenuItem("Remove from Queue"))
                        {
                            deck.RemoveTrack(i);
                            commitUndo = true;
                        }
                        ImGui.EndPopup();
                    }
                }
            }
            ImGui.EndChild();
        }

        DrawNodeSeparator(w);

        // Speed / Tempo row with quick 1.0x reset button
        float spd = deck.GetParameter(PlaylistDeckModule.ParamSpeed);
        ImGui.SetNextItemWidth(w - 50f);
        if (ImGui.SliderFloat("##plspd", ref spd, 0.50f, 2.00f, $"Tempo / Speed: {spd:0.00}x", ImGuiSliderFlags.NoInput))
        {
            deck.SetParameter(PlaylistDeckModule.ParamSpeed, spd);
        }
        bool openedSpd = ValueInputPopup.AttachToLastSlider(
            $"{deck.DisplayName} — Tempo / Speed",
            spd, 0.50f, 2.00f, 1.00f, ValueInputKind.Float, "x",
            val => deck.SetParameter(PlaylistDeckModule.ParamSpeed, val));
        if (!openedSpd && ImGui.IsItemDeactivatedAfterEdit()) commitUndo = true;

        ImGui.SameLine(0f, 4f);
        if (ImGui.Button("1.0x", new Vector2(46f, 0f)))
        {
            deck.SetParameter(PlaylistDeckModule.ParamSpeed, 1.0f);
            commitUndo = true;
        }

        RenderParamCheckbox(deck, PlaylistDeckModule.ParamKeyLock, ref commitUndo);
        ImGui.SameLine(0f, 14f);
        RenderParamCheckbox(deck, PlaylistDeckModule.ParamShuffle, ref commitUndo);

        RenderParamEnum(deck, PlaylistDeckModule.ParamRepeatMode, w, ref commitUndo);
        RenderParamSlider(deck, PlaylistDeckModule.ParamGainDb, w, ref commitUndo);
        RenderParamSlider(deck, PlaylistDeckModule.ParamSpeedCvDepth, w, ref commitUndo);

        if (!string.IsNullOrEmpty(deck.StatusError))
        {
            ImGui.TextColored(new Vector4(1f, 0.4f, 0.4f, 1f), Truncate(deck.StatusError, 38));
        }

        MeterWidgets.DrawStereoHorizontalMeter(deck.MeterPeakLeft, deck.MeterPeakRight, w);
    }

    private static void RenderStudioMixer8Ch(StudioMixer8ChModule mix, ref bool commitUndo)
    {
        const float w = 396f;
        ImGui.TextDisabled("Ch  Meter    Gain        Pan     AuxA   AuxB   M  S");

        for (int ch = 0; ch < StudioMixer8ChModule.ChannelCount; ch++)
        {
            ImGui.PushID(ch);
            int chIdx = ch;

            ImGui.TextUnformatted($"{ch + 1}");
            ImGui.SameLine(0f, 5f);
            ConsolePackWidgets.DrawInlineChannelMeter(mix.GetChannelPeak(ch), 34f, 16f);

            ImGui.SameLine(0f, 4f);
            int gainP = StudioMixer8ChModule.ChGainParam(chIdx);
            float g = mix.GetParameter(gainP);
            ImGui.SetNextItemWidth(76f);
            if (ImGui.SliderFloat("##g", ref g, -60f, 12f, $"{g:+0.0;-0.0;0.0}dB", ImGuiSliderFlags.NoInput))
            {
                mix.SetParameter(gainP, g);
            }
            bool openedG = ValueInputPopup.AttachToLastSlider(
                $"{mix.DisplayName} — Ch {ch + 1} Gain",
                g, -60f, 12f, 0f, ValueInputKind.Float, "dB",
                val => mix.SetParameter(gainP, val));
            if (!openedG && ImGui.IsItemDeactivatedAfterEdit()) commitUndo = true;

            ImGui.SameLine(0f, 4f);
            int panP = StudioMixer8ChModule.ChPanParam(chIdx);
            float pan = mix.GetParameter(panP);
            ImGui.SetNextItemWidth(48f);
            if (ImGui.SliderFloat("##p", ref pan, -1f, 1f, pan < -0.05f ? $"L{-pan:0.0}" : pan > 0.05f ? $"R{pan:0.0}" : "C", ImGuiSliderFlags.NoInput))
            {
                mix.SetParameter(panP, pan);
            }
            bool openedP = ValueInputPopup.AttachToLastSlider(
                $"{mix.DisplayName} — Ch {ch + 1} Pan",
                pan, -1f, 1f, 0f, ValueInputKind.Float, "",
                val => mix.SetParameter(panP, val));
            if (!openedP && ImGui.IsItemDeactivatedAfterEdit()) commitUndo = true;

            ImGui.SameLine(0f, 4f);
            int auxAP = StudioMixer8ChModule.ChAuxAParam(chIdx);
            float auxA = mix.GetParameter(auxAP);
            ImGui.SetNextItemWidth(52f);
            if (ImGui.SliderFloat("##aa", ref auxA, 0f, 1f, $"A{(int)(auxA * 100)}%", ImGuiSliderFlags.NoInput))
            {
                mix.SetParameter(auxAP, auxA);
            }
            bool openedA = ValueInputPopup.AttachToLastSlider(
                $"{mix.DisplayName} — Ch {ch + 1} Aux A Send",
                auxA, 0f, 1f, 0f, ValueInputKind.Float, "",
                val => mix.SetParameter(auxAP, val));
            if (!openedA && ImGui.IsItemDeactivatedAfterEdit()) commitUndo = true;

            ImGui.SameLine(0f, 4f);
            int auxBP = StudioMixer8ChModule.ChAuxBParam(chIdx);
            float auxB = mix.GetParameter(auxBP);
            ImGui.SetNextItemWidth(52f);
            if (ImGui.SliderFloat("##ab", ref auxB, 0f, 1f, $"B{(int)(auxB * 100)}%", ImGuiSliderFlags.NoInput))
            {
                mix.SetParameter(auxBP, auxB);
            }
            bool openedB = ValueInputPopup.AttachToLastSlider(
                $"{mix.DisplayName} — Ch {ch + 1} Aux B Send",
                auxB, 0f, 1f, 0f, ValueInputKind.Float, "",
                val => mix.SetParameter(auxBP, val));
            if (!openedB && ImGui.IsItemDeactivatedAfterEdit()) commitUndo = true;

            ImGui.SameLine(0f, 4f);
            bool muted = mix.GetParameter(StudioMixer8ChModule.ChMuteParam(chIdx)) >= 0.5f;
            if (muted) ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.75f, 0.18f, 0.18f, 1f));
            if (ImGui.Button("M", new Vector2(22f, 0f)))
            {
                mix.SetParameter(StudioMixer8ChModule.ChMuteParam(chIdx), muted ? 0f : 1f);
                commitUndo = true;
            }
            if (muted) ImGui.PopStyleColor();

            ImGui.SameLine(0f, 3f);
            bool soloed = mix.GetParameter(StudioMixer8ChModule.ChSoloParam(chIdx)) >= 0.5f;
            if (soloed) ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.85f, 0.62f, 0.12f, 1f));
            if (ImGui.Button("S", new Vector2(22f, 0f)))
            {
                mix.SetParameter(StudioMixer8ChModule.ChSoloParam(chIdx), soloed ? 0f : 1f);
                commitUndo = true;
            }
            if (soloed) ImGui.PopStyleColor();

            ImGui.PopID();
        }

        DrawNodeSeparator(w);

        // Aux A & Aux B return controls side-by-side
        float halfW = (w - 8f) * 0.5f;
        float retA = mix.GetParameter(StudioMixer8ChModule.ParamAuxAReturnDb);
        ImGui.SetNextItemWidth(halfW);
        if (ImGui.SliderFloat("##reta", ref retA, -60f, 12f, $"Aux A Ret: {retA:+0.0;-0.0;0.0} dB", ImGuiSliderFlags.NoInput))
        {
            mix.SetParameter(StudioMixer8ChModule.ParamAuxAReturnDb, retA);
        }
        bool openedRA = ValueInputPopup.AttachToLastSlider(
            $"{mix.DisplayName} — Aux A Return", retA, -60f, 12f, 0f, ValueInputKind.Float, "dB",
            val => mix.SetParameter(StudioMixer8ChModule.ParamAuxAReturnDb, val));
        if (!openedRA && ImGui.IsItemDeactivatedAfterEdit()) commitUndo = true;

        ImGui.SameLine(0f, 8f);
        float retB = mix.GetParameter(StudioMixer8ChModule.ParamAuxBReturnDb);
        ImGui.SetNextItemWidth(halfW);
        if (ImGui.SliderFloat("##retb", ref retB, -60f, 12f, $"Aux B Ret: {retB:+0.0;-0.0;0.0} dB", ImGuiSliderFlags.NoInput))
        {
            mix.SetParameter(StudioMixer8ChModule.ParamAuxBReturnDb, retB);
        }
        bool openedRB = ValueInputPopup.AttachToLastSlider(
            $"{mix.DisplayName} — Aux B Return", retB, -60f, 12f, 0f, ValueInputKind.Float, "dB",
            val => mix.SetParameter(StudioMixer8ChModule.ParamAuxBReturnDb, val));
        if (!openedRB && ImGui.IsItemDeactivatedAfterEdit()) commitUndo = true;

        RenderParamSlider(mix, StudioMixer8ChModule.ParamMasterGainDb, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(mix.MeterPeakLeft, mix.MeterPeakRight, w);
    }

    private static void RenderSceneMorph(SceneMorphModule morph, AppController controller, ref bool commitUndo)
    {
        const float w = 255f;
        bool storeArmed = _sceneStoreArmedByNode.TryGetValue(morph.Id, out bool armed) && armed;

        // Store arm button + status summary
        if (storeArmed)
        {
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.85f, 0.45f, 0.12f, 1f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.95f, 0.55f, 0.18f, 1f));
        }
        if (ImGui.Button(storeArmed ? "STORE ARMED (Click Slot)" : "Store Snapshot", new Vector2(150f, 0f)))
        {
            storeArmed = !storeArmed;
            _sceneStoreArmedByNode[morph.Id] = storeArmed;
        }
        if (storeArmed) ImGui.PopStyleColor(2);

        ImGui.SameLine(0f, 6f);
        int activeIdx = morph.ActiveSceneIndex;
        string activeTxt = activeIdx >= 0 ? $"Scene {SceneMorphModule.SceneLabels[activeIdx]}" : $"{morph.StoredSceneCount}/8 Saved";
        ImGui.TextDisabled(activeTxt);

        // 2x4 Scene Pads (A-D / E-H)
        const float padW = 59f;
        const float padH = 26f;
        for (int s = 0; s < SceneMorphModule.SceneCount; s++)
        {
            if (s % 4 != 0) ImGui.SameLine(0f, 6f);

            bool hasData = morph.HasScene(s);
            bool isActive = s == activeIdx;
            int pushed = 0;

            if (storeArmed)
            {
                ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.55f, 0.30f, 0.10f, 1f));
                pushed = 1;
            }
            else if (isActive && hasData)
            {
                ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.18f, 0.62f, 0.42f, 1f));
                ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.24f, 0.72f, 0.50f, 1f));
                pushed = 2;
            }
            else if (hasData)
            {
                ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.22f, 0.36f, 0.56f, 1f));
                ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.28f, 0.46f, 0.68f, 1f));
                pushed = 2;
            }

            string padLabel = hasData ? $"{SceneMorphModule.SceneLabels[s]}*##sc{s}" : $"{SceneMorphModule.SceneLabels[s]}##sc{s}";
            if (ImGui.Button(padLabel, new Vector2(padW, padH)))
            {
                if (storeArmed)
                {
                    morph.StoreScene(s);
                    _sceneStoreArmedByNode[morph.Id] = false;
                    controller.SetStatus($"Stored patch snapshot into Scene {SceneMorphModule.SceneLabels[s]}");
                    commitUndo = true;
                }
                else if (hasData)
                {
                    morph.RecallScene(s);
                    controller.SetStatus($"Morphing to Scene {SceneMorphModule.SceneLabels[s]}");
                }
                else
                {
                    // Convenience: clicking an empty slot stores current patch straight into it!
                    morph.StoreScene(s);
                    controller.SetStatus($"Saved initial snapshot into Scene {SceneMorphModule.SceneLabels[s]}");
                    commitUndo = true;
                }
            }

            if (pushed > 0) ImGui.PopStyleColor(pushed);

            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip(hasData
                    ? $"Scene {SceneMorphModule.SceneLabels[s]} ({morph.GetSceneName(s)})\nL-Click: Recall & Glide | R-Click: Overwrite / Clear"
                    : $"Scene {SceneMorphModule.SceneLabels[s]} (Empty)\nL-Click: Save Current Patch Snapshot Here");
            }

            if (ImGui.BeginPopupContextItem($"##scpop{s}"))
            {
                if (ImGui.MenuItem($"Store Current Patch -> {SceneMorphModule.SceneLabels[s]}"))
                {
                    morph.StoreScene(s);
                    _sceneStoreArmedByNode[morph.Id] = false;
                    controller.SetStatus($"Stored snapshot into Scene {SceneMorphModule.SceneLabels[s]}");
                    commitUndo = true;
                }
                if (hasData && ImGui.MenuItem($"Recall {SceneMorphModule.SceneLabels[s]} Instantly"))
                {
                    morph.RecallScene(s, instant: true);
                }
                if (hasData && ImGui.MenuItem($"Clear Scene {SceneMorphModule.SceneLabels[s]}"))
                {
                    morph.ClearScene(s);
                    commitUndo = true;
                }
                ImGui.EndPopup();
            }
        }

        DrawNodeSeparator(w);
        ConsolePackWidgets.DrawSceneMorphBar(morph, w);
        RenderParamSlider(morph, SceneMorphModule.ParamMorphAb, w, ref commitUndo);

        // Compact side-by-side Scene A & Scene B crossfade selectors
        float halfW = (w - 6f) * 0.5f;
        RenderParamEnum(morph, SceneMorphModule.ParamSceneA, halfW, ref commitUndo);
        ImGui.SameLine(0f, 6f);
        RenderParamEnum(morph, SceneMorphModule.ParamSceneB, halfW, ref commitUndo);

        RenderParamSlider(morph, SceneMorphModule.ParamMorphTimeMs, w, ref commitUndo);
        RenderParamEnum(morph, SceneMorphModule.ParamMorphCurve, w, ref commitUndo);
        RenderParamSlider(morph, SceneMorphModule.ParamMorphCvDepth, w, ref commitUndo);
    }

    private static void RenderXyMacro(XyMacroControllerModule xy, AppController controller, ref bool commitUndo)
    {
        const float w = 275f;
        PerformancePackWidgets.DrawXyTouchpad(xy, w, 148f, ref commitUndo);

        // Kaoss Spring-Back + Smooth Glide + MIDI CC Controller picker
        RenderParamCheckbox(xy, XyMacroControllerModule.ParamSpringReturn, ref commitUndo);
        ImGui.SameLine(0f, 10f);
        ImGui.SetNextItemWidth(118f);
        float sm = xy.GetParameter(XyMacroControllerModule.ParamSmoothMs);
        if (ImGui.SliderFloat("##xysm", ref sm, 1f, 250f, $"Glide {sm:0}ms", ImGuiSliderFlags.NoInput))
        {
            xy.SetParameter(XyMacroControllerModule.ParamSmoothMs, sm);
        }
        bool openedSm = ValueInputPopup.AttachToLastSlider(
            $"{xy.DisplayName} — Glide Smooth", sm, 1f, 250f, 18f, ValueInputKind.Float, "ms",
            val => xy.SetParameter(XyMacroControllerModule.ParamSmoothMs, val));
        if (!openedSm && ImGui.IsItemDeactivatedAfterEdit()) commitUndo = true;

        // Global USB MIDI CC device selector for direct MIDI Learn
        ImGui.SetNextItemWidth(w - 48f);
        if (ImGui.BeginCombo("##xy_mididev", $"MIDI CC: {Truncate(controller.MidiManager.GlobalCcDeviceName, 22)}"))
        {
            if (ImGui.Selectable("None (Use Keyboard MIDI)", controller.MidiManager.GlobalCcDeviceIndex < 0))
            {
                controller.ConnectGlobalMidiCcDevice(-1);
            }
            foreach (MidiDeviceInfo dev in controller.MidiDevices)
            {
                if (ImGui.Selectable($"{dev.ProductName}##mcc{dev.DeviceIndex}", controller.MidiManager.GlobalCcDeviceIndex == dev.DeviceIndex))
                {
                    controller.ConnectGlobalMidiCcDevice(dev.DeviceIndex);
                }
            }
            ImGui.EndCombo();
        }
        ImGui.SameLine(0f, 4f);
        if (ImGui.Button("Scan##xy", new Vector2(44f, 0f)))
        {
            controller.RefreshAudioDevices();
        }

        DrawNodeSeparator(w);

        // 4 Macro Sliders with per-knob MIDI Learn badges!
        int armedSlot = xy.MidiLearnArmedSource;
        for (int m = 0; m < 4; m++)
        {
            MacroSourceSlot slot = (MacroSourceSlot)((int)MacroSourceSlot.Macro1 + m);
            int paramIdx = XyMacroControllerModule.ParamMacro1 + m;
            int cc = xy.GetLearnedCc(slot);
            bool isArmed = armedSlot == (int)slot;

            ImGui.PushID(m);
            float val = xy.GetParameter(paramIdx);
            ImGui.SetNextItemWidth(w - 58f);
            string fmt = cc >= 0 ? $"M{m + 1} (CC{cc}): {val:0.00}" : $"Macro {m + 1}: {val:0.00}";
            if (ImGui.SliderFloat("##msl", ref val, 0f, 1f, fmt, ImGuiSliderFlags.NoInput))
            {
                xy.SetParameter(paramIdx, val);
            }
            bool openedM = ValueInputPopup.AttachToLastSlider(
                $"{xy.DisplayName} — Macro {m + 1}", val, 0f, 1f, 0.5f, ValueInputKind.Float, "",
                v => xy.SetParameter(paramIdx, v));
            if (!openedM && ImGui.IsItemDeactivatedAfterEdit()) commitUndo = true;

            ImGui.SameLine(0f, 4f);
            if (isArmed)
            {
                ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.85f, 0.45f, 0.10f, 1f));
            }
            if (ImGui.Button(isArmed ? "Twist!" : (cc >= 0 ? $"CC{cc}" : "Learn"), new Vector2(54f, 0f)))
            {
                xy.ArmMidiLearn(slot);
            }
            if (isArmed) ImGui.PopStyleColor();
            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip(cc >= 0
                    ? $"Bound to MIDI CC #{cc}\nL-Click: Re-Learn | R-Click: Clear"
                    : "Click then twist any USB MIDI knob/fader to bind");
            }
            if (cc >= 0 && ImGui.BeginPopupContextItem($"##clrcc{m}"))
            {
                if (ImGui.MenuItem($"Clear MIDI CC #{cc}"))
                {
                    xy.ClearLearnedCc(slot);
                    commitUndo = true;
                }
                ImGui.EndPopup();
            }
            ImGui.PopID();
        }

        // Compact Active Macro Mapping list + hint
        IReadOnlyList<MacroMappingEntry> mappings = xy.GetMappingsSnapshot();
        DrawNodeSeparator(w);
        ImGui.TextDisabled(mappings.Count == 0
            ? "Right-click any slider -> Map to XY/Macro"
            : $"Mapped Targets ({mappings.Count}): (R-Click to remove)");

        if (mappings.Count > 0)
        {
            float listH = MathF.Min(72f, mappings.Count * 19f + 6f);
            if (ImGui.BeginChild("##xy_maps", new Vector2(w, listH), ImGuiChildFlags.Borders))
            {
                for (int i = 0; i < mappings.Count; i++)
                {
                    MacroMappingEntry entry = mappings[i];
                    PatchNode? targetNode = controller.Engine.Graph.Nodes.FirstOrDefault(n => n.Id == entry.TargetNodeId);
                    string nodeName = targetNode is not null ? Truncate(targetNode.CustomLabel ?? targetNode.Module.DisplayName, 14) : $"#{entry.TargetNodeId}";
                    string line = $"{XyMacroControllerModule.SourceNames[(int)entry.Source]} -> {nodeName}.{entry.TargetParamKey}##mp{i}";
                    ImGui.Selectable(line, false);
                    if (ImGui.BeginPopupContextItem($"##mrem{i}"))
                    {
                        if (ImGui.MenuItem("Invert Sweep Range"))
                        {
                            xy.AddOrUpdateMapping(entry.Source, entry.TargetNodeId, entry.TargetParamKey, entry.RangeMax, entry.RangeMin);
                            commitUndo = true;
                        }
                        if (ImGui.MenuItem("Remove Mapping"))
                        {
                            xy.RemoveMappingAt(i);
                            commitUndo = true;
                        }
                        ImGui.EndPopup();
                    }
                }
            }
            ImGui.EndChild();
        }
    }

    private static void RenderEuclideanRhythm(EuclideanRhythmModule euc, ref bool commitUndo)
    {
        const float w = 285f;
        PerformancePackWidgets.DrawEuclideanRings(euc, w, 152f);

        // Quick musical groove preset row
        string[] presetLabels = ["4/4", "Tresillo", "Afro 12", "Broken", "Rand"];
        const float pBtnW = 53f;
        for (int p = 0; p < presetLabels.Length; p++)
        {
            if (p > 0) ImGui.SameLine(0f, 5f);
            if (ImGui.Button(presetLabels[p], new Vector2(pBtnW, 0f)))
            {
                euc.ApplyGroovePreset(p);
                commitUndo = true;
            }
        }

        DrawNodeSeparator(w);
        ImGui.TextDisabled("Lane   Steps     Hits     Rot     Prob");

        for (int l = 0; l < EuclideanRhythmModule.LaneCount; l++)
        {
            ImGui.PushID(l);
            int laneIdx = l;
            int stP = EuclideanRhythmModule.LaneStepsParam(laneIdx);
            int htP = EuclideanRhythmModule.LaneHitsParam(laneIdx);
            int rtP = EuclideanRhythmModule.LaneRotateParam(laneIdx);
            int prP = EuclideanRhythmModule.LaneProbParam(laneIdx);

            int steps = Math.Clamp((int)MathF.Round(euc.GetParameter(stP)), 1, 16);
            int hits = Math.Clamp((int)MathF.Round(euc.GetParameter(htP)), 0, steps);
            int rot = Math.Clamp((int)MathF.Round(euc.GetParameter(rtP)), 0, Math.Max(0, steps - 1));
            float prob = euc.GetParameter(prP);

            ImGui.TextUnformatted($"L{l + 1}");
            ImGui.SameLine(0f, 6f);

            ImGui.SetNextItemWidth(62f);
            if (ImGui.SliderInt("##st", ref steps, 1, 16, $"St:{steps}", ImGuiSliderFlags.NoInput))
            {
                euc.SetParameter(stP, steps);
                if (hits > steps) euc.SetParameter(htP, steps);
            }
            bool oSt = ValueInputPopup.AttachToLastSlider(
                $"{euc.DisplayName} — L{l + 1} Steps", steps, 1, 16, euc.Parameters[stP].Default, ValueInputKind.Integer, "",
                v => euc.SetParameter(stP, v));
            if (!oSt && ImGui.IsItemDeactivatedAfterEdit()) commitUndo = true;

            ImGui.SameLine(0f, 4f);
            ImGui.SetNextItemWidth(62f);
            if (ImGui.SliderInt("##ht", ref hits, 0, steps, $"Ht:{hits}", ImGuiSliderFlags.NoInput))
            {
                euc.SetParameter(htP, hits);
            }
            bool oHt = ValueInputPopup.AttachToLastSlider(
                $"{euc.DisplayName} — L{l + 1} Hits", hits, 0, steps, euc.Parameters[htP].Default, ValueInputKind.Integer, "",
                v => euc.SetParameter(htP, v));
            if (!oHt && ImGui.IsItemDeactivatedAfterEdit()) commitUndo = true;

            ImGui.SameLine(0f, 4f);
            ImGui.SetNextItemWidth(60f);
            if (ImGui.SliderInt("##rt", ref rot, 0, Math.Max(1, steps - 1), $"Rt:{rot}", ImGuiSliderFlags.NoInput))
            {
                euc.SetParameter(rtP, rot);
            }
            bool oRt = ValueInputPopup.AttachToLastSlider(
                $"{euc.DisplayName} — L{l + 1} Rotate", rot, 0, 15, euc.Parameters[rtP].Default, ValueInputKind.Integer, "",
                v => euc.SetParameter(rtP, v));
            if (!oRt && ImGui.IsItemDeactivatedAfterEdit()) commitUndo = true;

            ImGui.SameLine(0f, 4f);
            ImGui.SetNextItemWidth(62f);
            if (ImGui.SliderFloat("##pr", ref prob, 0f, 1f, $"{(int)(prob * 100)}%", ImGuiSliderFlags.NoInput))
            {
                euc.SetParameter(prP, prob);
            }
            bool oPr = ValueInputPopup.AttachToLastSlider(
                $"{euc.DisplayName} — L{l + 1} Prob", prob, 0f, 1f, 1f, ValueInputKind.Float, "",
                v => euc.SetParameter(prP, v));
            if (!oPr && ImGui.IsItemDeactivatedAfterEdit()) commitUndo = true;

            ImGui.PopID();
        }
    }

    private static void RenderSliceSampler(SliceSamplerModule sampler, AppController controller, ref bool commitUndo)
    {
        const float w = 275f;

        // Top action row: Load File | Live Rec Take | Demo Kit
        if (ImGui.Button("Load File...", new Vector2(96f, 0f)))
        {
            string? picked = NativeFileDialog.OpenFile(
                "Load Audio / Video Sample to Auto-Slice",
                "All Media Files\0*.wav;*.mp3;*.flac;*.ogg;*.opus;*.m4a;*.aac;*.mp4;*.mkv;*.webm\0All Files (*.*)\0*.*\0\0");
            if (!string.IsNullOrWhiteSpace(picked))
            {
                controller.SetStatus($"Loading & slicing {Path.GetFileName(picked)}...");
                sampler.LoadFileAsync(picked, (ok, msg) =>
                {
                    controller.EnqueueMainThreadAction(() =>
                    {
                        controller.SetStatus(msg);
                        if (ok) controller.CommitUndoSnapshot();
                    });
                });
            }
        }
        ImGui.SameLine(0f, 4f);
        bool rec = sampler.IsRecording;
        if (rec) ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.82f, 0.16f, 0.18f, 1f));
        if (ImGui.Button(rec ? "Stop Rec" : "Rec Take", new Vector2(92f, 0f)))
        {
            if (rec) sampler.StopLiveRecording();
            else sampler.StartLiveRecording();
        }
        if (rec) ImGui.PopStyleColor();
        ImGui.SameLine(0f, 4f);
        if (ImGui.Button("Demo Kit", new Vector2(79f, 0f)))
        {
            sampler.LoadBuiltInDemoKit();
            commitUndo = true;
        }

        // Waveform with 8 transient slice markers
        SoundDesignWidgets.DrawSliceSamplerWaveform(sampler, w, 56f);

        // 2x4 Tactile MPC Pad Grid
        const float padW = 64f;
        const float padH = 28f;
        for (int p = 0; p < SliceSamplerModule.PadCount; p++)
        {
            if (p % 4 != 0) ImGui.SameLine(0f, 6f);
            float flash = sampler.GetPadFlash(p);
            Vector4 padCol = flash > 0.08f
                ? new Vector4(0.24f + 0.65f * flash, 0.52f + 0.35f * flash, 0.72f - 0.35f * flash, 1f)
                : new Vector4(0.20f, 0.25f, 0.34f, 1f);
            ImGui.PushStyleColor(ImGuiCol.Button, padCol);
            if (ImGui.Button($"PAD {p + 1}##mp{p}", new Vector2(padW, padH)))
            {
                sampler.TriggerPadFromUi(p);
            }
            ImGui.PopStyleColor();
        }

        DrawNodeSeparator(w);
        RenderParamSlider(sampler, SliceSamplerModule.ParamPitchSemi, w, ref commitUndo);
        RenderParamCheckbox(sampler, SliceSamplerModule.ParamReverse, ref commitUndo);
        ImGui.SameLine(0f, 12f);
        RenderParamCheckbox(sampler, SliceSamplerModule.ParamChoke, ref commitUndo);
        RenderParamEnum(sampler, SliceSamplerModule.ParamSliceMode, w, ref commitUndo);
        RenderParamSlider(sampler, SliceSamplerModule.ParamSensitivity, w, ref commitUndo);
        RenderParamSlider(sampler, SliceSamplerModule.ParamAttackMs, w, ref commitUndo);
        RenderParamSlider(sampler, SliceSamplerModule.ParamDecayMs, w, ref commitUndo);
        RenderParamSlider(sampler, SliceSamplerModule.ParamGainDb, w, ref commitUndo);

        if (!string.IsNullOrEmpty(sampler.StatusError))
        {
            ImGui.TextColored(new Vector4(1f, 0.4f, 0.4f, 1f), Truncate(sampler.StatusError, 34));
        }
        MeterWidgets.DrawStereoHorizontalMeter(sampler.MeterPeakLeft, sampler.MeterPeakRight, w);
    }

    private static void RenderConvolutionReverb(ConvolutionReverbModule conv, AppController controller, ref bool commitUndo)
    {
        const float w = 245f;
        RenderBypassToggle(conv, ref commitUndo);
        SoundDesignWidgets.DrawConvolutionIrWaveform(conv, w, 48f);

        RenderParamEnum(conv, ConvolutionReverbModule.ParamIrPreset, w, ref commitUndo);
        if (ImGui.Button("Load Custom IR (.wav / Audio)...", new Vector2(w, 0f)))
        {
            string? picked = NativeFileDialog.OpenFile(
                "Select Impulse Response (.wav / .flac / .aiff / .mp3)",
                "Impulse Responses\0*.wav;*.flac;*.aiff;*.aif;*.ogg;*.mp3\0All Files (*.*)\0*.*\0\0");
            if (!string.IsNullOrWhiteSpace(picked))
            {
                controller.SetStatus($"Convolving IR {Path.GetFileName(picked)}...");
                conv.LoadIrFileAsync(picked, (ok, msg) =>
                {
                    controller.EnqueueMainThreadAction(() =>
                    {
                        controller.SetStatus(msg);
                        if (ok) controller.CommitUndoSnapshot();
                    });
                });
            }
        }

        RenderParamSlider(conv, ConvolutionReverbModule.ParamPreDelayMs, w, ref commitUndo);
        RenderParamSlider(conv, ConvolutionReverbModule.ParamIrTrim, w, ref commitUndo);
        RenderParamSlider(conv, ConvolutionReverbModule.ParamLowCutHz, w, ref commitUndo);
        RenderParamSlider(conv, ConvolutionReverbModule.ParamHighCutHz, w, ref commitUndo);
        RenderParamSlider(conv, ConvolutionReverbModule.ParamWidth, w, ref commitUndo);
        RenderParamSlider(conv, ConvolutionReverbModule.ParamMix, w, ref commitUndo);

        if (!string.IsNullOrEmpty(conv.StatusError))
        {
            ImGui.TextColored(new Vector4(1f, 0.4f, 0.4f, 1f), Truncate(conv.StatusError, 32));
        }
        MeterWidgets.DrawStereoHorizontalMeter(conv.MeterPeakLeft, conv.MeterPeakRight, w);
    }

    private static void RenderSpectrogram(SpectrogramModule spec, AppController controller, ref bool commitUndo)
    {
        const float w = 290f;
        SoundDesignWidgets.DrawSpectrogramWaterfall(spec, controller.Engine.SampleRate, w, 150f);

        ImGui.TextUnformatted($"Peak: {Core.Dsp.Radix2Fft.FormatFrequencyWithNote(spec.LivePeakHz)}");
        ImGui.SameLine(w - 72f);
        RenderParamCheckbox(spec, SpectrogramModule.ParamFreeze, ref commitUndo);

        RenderParamEnum(spec, SpectrogramModule.ParamPalette, w, ref commitUndo);
        RenderParamSlider(spec, SpectrogramModule.ParamFloorDb, w, ref commitUndo);
        RenderParamSlider(spec, SpectrogramModule.ParamScrollSpeed, w, ref commitUndo);
    }

    private static void RenderCrossfader(CrossfaderModule xf, ref bool commitUndo)
    {
        const float w = 195f;
        StudioFxWidgets.DrawCrossfadeBar(xf.LivePosition, w);
        RenderParamSlider(xf, CrossfaderModule.ParamPosition, w, ref commitUndo);
        RenderParamEnum(xf, CrossfaderModule.ParamCurve, w, ref commitUndo);
        RenderParamSlider(xf, CrossfaderModule.ParamMorphCvDepth, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(xf.MeterPeakLeft, xf.MeterPeakRight, w);
    }

    private static void RenderGainPan(GainPanModule gp, ref bool commitUndo)
    {
        const float w = 185f;
        RenderBypassToggle(gp, ref commitUndo);
        RenderParamSlider(gp, GainPanModule.ParamGainDb, w, ref commitUndo);
        RenderParamSlider(gp, GainPanModule.ParamPan, w, ref commitUndo);
        RenderParamEnum(gp, GainPanModule.ParamGainCvMode, w, ref commitUndo);
        RenderParamSlider(gp, GainPanModule.ParamGainCvDepth, w, ref commitUndo);
        RenderParamSlider(gp, GainPanModule.ParamPanCvDepth, w, ref commitUndo);
        RenderParamCheckbox(gp, GainPanModule.ParamMute, ref commitUndo);
        ImGui.SameLine();
        RenderParamCheckbox(gp, GainPanModule.ParamPhaseInvert, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(gp.MeterPeakLeft, gp.MeterPeakRight, w);
    }

    private static void RenderMixer(MixerModule mix, ref bool commitUndo)
    {
        const float w = 268f;
        for (int ch = 0; ch < MixerModule.ChannelCount; ch++)
        {
            ImGui.PushID(ch);
            int chIdx = ch;
            int gainParam = MixerModule.ChGainParam(chIdx);
            float g = mix.GetParameter(gainParam);
            ImGui.SetNextItemWidth(164f);
            if (ImGui.SliderFloat("##cg", ref g, -60f, 12f, $"Ch {ch + 1}: {g:+0.0;-0.0;0.0} dB", ImGuiSliderFlags.NoInput))
            {
                mix.SetParameter(gainParam, g);
            }
            bool openedCh = ValueInputPopup.AttachToLastSlider(
                $"{mix.DisplayName} — Channel {ch + 1} Gain",
                g, -60f, 12f, mix.Parameters[gainParam].Default, ValueInputKind.Float, "dB",
                val => mix.SetParameter(gainParam, val));
            if (!openedCh && ImGui.IsItemDeactivatedAfterEdit()) commitUndo = true;

            ImGui.SameLine(0f, 8f);
            bool mute = mix.GetParameter(MixerModule.ChMuteParam(ch)) >= 0.5f;
            if (ImGui.Checkbox("M", ref mute))
            {
                mix.SetParameter(MixerModule.ChMuteParam(ch), mute ? 1f : 0f);
                commitUndo = true;
            }
            ImGui.SameLine(0f, 6f);
            bool solo = mix.GetParameter(MixerModule.ChSoloParam(ch)) >= 0.5f;
            if (ImGui.Checkbox("S", ref solo))
            {
                mix.SetParameter(MixerModule.ChSoloParam(ch), solo ? 1f : 0f);
                commitUndo = true;
            }
            ImGui.PopID();
        }

        DrawNodeSeparator(w);
        RenderParamSlider(mix, MixerModule.ParamMasterGainDb, w, ref commitUndo);
        MeterWidgets.DrawStereoHorizontalMeter(mix.MeterPeakLeft, mix.MeterPeakRight, w);
    }

    private static void RenderMeterScope(MeterScopeModule ms)
    {
        const float w = 230f;
        ScopeWidget.DrawDualScope(ms, w, 90f);
        MeterWidgets.DrawStereoHorizontalMeter(ms.MeterPeakLeft, ms.MeterPeakRight, w, 8f, ms.PeakHoldLeft, ms.PeakHoldRight);
        ImGui.TextUnformatted($"L:{AudioConstants.LinearToDb(ms.MeterPeakLeft):0.0}dB  R:{AudioConstants.LinearToDb(ms.MeterPeakRight):0.0}dB");
        ImGui.TextUnformatted($"CV: {ms.MeterCv:+0.00;-0.00; 0.00}  [{ms.CvMin:+0.00}..{ms.CvMax:+0.00}]");
        if (ms.Clipped)
        {
            if (ImGui.Button("CLIP! (Click to Reset)", new Vector2(w, 0f)))
            {
                ms.ResetPeakHoldAndClip();
            }
        }
    }

    private static void RenderSpectrumAnalyzer(SpectrumAnalyzerModule spec, AppController controller)
    {
        const float w = 290f;
        SpectrumWidget.DrawSpectrum(spec, controller.Engine.SampleRate, w, 118f);
        MeterWidgets.DrawStereoHorizontalMeter(spec.MeterPeakLeft, spec.MeterPeakRight, w, 6f);
    }

    private static void RenderKeyboardCv(KeyboardCvModule kbd, AppController controller, ref bool commitUndo)
    {
        const float w = 285f;
        KeyboardWidget.DrawTwoOctavePiano(kbd, w, 58f);

        string gateStr = kbd.IsGateHigh ? "GATE ON" : "idle";
        ImGui.TextUnformatted($"Note: {kbd.FormatActiveNoteName()} ({kbd.MeterCv:+0.000;-0.000; 0.000} V) | {gateStr}");

        int oct = Math.Clamp((int)MathF.Round(kbd.GetParameter(KeyboardCvModule.ParamOctave)), 1, 6);
        if (ImGui.Button("Oct -", new Vector2(56f, 0f)) && oct > 1)
        {
            kbd.SetParameter(KeyboardCvModule.ParamOctave, oct - 1);
            commitUndo = true;
        }
        ImGui.SameLine();
        ImGui.TextUnformatted($"C{oct}-C{oct + 2}");
        ImGui.SameLine();
        if (ImGui.Button("Oct +", new Vector2(56f, 0f)) && oct < 6)
        {
            kbd.SetParameter(KeyboardCvModule.ParamOctave, oct + 1);
            commitUndo = true;
        }
        ImGui.SameLine();
        if (ImGui.Button("Panic", new Vector2(56f, 0f)))
        {
            kbd.AllNotesOff();
        }

        // USB MIDI device selector
        ImGui.SetNextItemWidth(w - 58f);
        if (ImGui.BeginCombo("##mididev", Truncate(kbd.MidiDeviceName, 26)))
        {
            if (ImGui.Selectable("None (Mouse / QWERTY)", kbd.MidiDeviceIndex < 0))
            {
                controller.ConnectMidiToKeyboard(kbd, -1);
                commitUndo = true;
            }
            foreach (MidiDeviceInfo dev in controller.MidiDevices)
            {
                if (ImGui.Selectable(dev.ProductName, kbd.MidiDeviceIndex == dev.DeviceIndex))
                {
                    controller.ConnectMidiToKeyboard(kbd, dev.DeviceIndex);
                    commitUndo = true;
                }
            }
            ImGui.EndCombo();
        }
        ImGui.SameLine();
        if (ImGui.Button("Scan"))
        {
            controller.RefreshAudioDevices();
        }

        float mod = kbd.ModWheelValue;
        ImGui.SetNextItemWidth(w);
        if (ImGui.SliderFloat("##modw", ref mod, 0f, 1f, "Mod Wheel: %.2f", ImGuiSliderFlags.NoInput))
        {
            kbd.ModWheelValue = mod;
        }
        ValueInputPopup.AttachToLastSlider(
            $"{kbd.DisplayName} — Mod Wheel",
            mod, 0f, 1f, 0f, ValueInputKind.Float, "",
            val => kbd.ModWheelValue = val,
            commitUndo: false);

        RenderParamCheckbox(kbd, KeyboardCvModule.ParamQwertyArmed, ref commitUndo);
        ImGui.TextDisabled("QWERTY: Z..M (low oct) | Q..I (high oct)");
        RenderParamSlider(kbd, KeyboardCvModule.ParamGlideMs, w, ref commitUndo);
        RenderParamSlider(kbd, KeyboardCvModule.ParamBendSemitones, w, ref commitUndo);
    }

    private static void RenderSpeakerOut(SpeakerOutModule spk, AppController controller, ref bool commitUndo)
    {
        const float w = 225f;
        IReadOnlyList<AudioDeviceInfo> devices = controller.RenderDevices;

        string fullDeviceLabel;
        string comboPreview;
        if (string.IsNullOrEmpty(spk.DeviceId))
        {
            fullDeviceLabel = $"Default ({controller.OutputDriver.ActiveDeviceName})";
            comboPreview = Truncate($"Def: {controller.OutputDriver.ActiveDeviceName}", 22);
        }
        else
        {
            AudioDeviceInfo? match = devices.FirstOrDefault(d => d.Id == spk.DeviceId);
            fullDeviceLabel = match?.FriendlyName ?? (string.IsNullOrEmpty(spk.DeviceName) ? "(Selected Device)" : $"{spk.DeviceName} (Offline)");
            comboPreview = Truncate(fullDeviceLabel, 22);
        }

        ImGui.SetNextItemWidth(w - 52f);
        if (ImGui.BeginCombo("##spkdev", comboPreview))
        {
            if (ImGui.Selectable($"(Default: {controller.OutputDriver.ActiveDeviceName})", string.IsNullOrEmpty(spk.DeviceId)))
            {
                controller.SetSpeakerOutputDevice(spk, null, null);
                commitUndo = true;
            }
            foreach (AudioDeviceInfo dev in devices)
            {
                string label = dev.IsDefault ? $"{dev.FriendlyName} [Default]" : dev.FriendlyName;
                if (ImGui.Selectable(label, spk.DeviceId == dev.Id))
                {
                    controller.SetSpeakerOutputDevice(spk, dev.Id, dev.FriendlyName);
                    commitUndo = true;
                }
            }
            ImGui.EndCombo();
        }
        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip(fullDeviceLabel);
        }

        ImGui.SameLine(0f, 6f);
        if (ImGui.Button("Scan", new Vector2(46f, 0f)))
        {
            controller.RefreshAudioDevices();
        }

        RenderParamSlider(spk, SpeakerOutModule.ParamVolumeDb, w, ref commitUndo);
        RenderParamCheckbox(spk, SpeakerOutModule.ParamMute, ref commitUndo);
        ImGui.SameLine();
        RenderParamCheckbox(spk, SpeakerOutModule.ParamSoftLimit, ref commitUndo);

        if (!string.IsNullOrEmpty(spk.StatusError))
        {
            ImGui.TextColored(new Vector4(1f, 0.4f, 0.4f, 1f), Truncate(spk.StatusError, 30));
        }

        MeterWidgets.DrawStereoHorizontalMeter(spk.MeterPeakLeft, spk.MeterPeakRight, w, 9f);
        if (spk.Clipped)
        {
            if (ImGui.Button("CLIPPED - Reset", new Vector2(w, 0f)))
            {
                spk.ResetClip();
            }
        }
    }

    private static void RenderDiskWriter(DiskWriterModule dw, AppController controller, ref bool commitUndo)
    {
        const float w = 230f;
        string? previewPath = dw.IsRecording && !string.IsNullOrWhiteSpace(dw.LastOutputPath)
            ? dw.LastOutputPath
            : dw.ResolveOutputPath();
        string displayFile = string.IsNullOrWhiteSpace(previewPath) ? "(Choose output file)" : Path.GetFileName(previewPath);
        ImGui.TextUnformatted(Truncate(displayFile, 28));
        if (!string.IsNullOrWhiteSpace(previewPath) && ImGui.IsItemHovered())
        {
            ImGui.SetTooltip(previewPath);
        }

        if (ImGui.Button("Browse Output...", new Vector2(w, 0f)))
        {
            string ext = OutputAudioFormatInfo.GetExtension(dw.Format);
            string? picked = NativeFileDialog.SaveFile(
                "Choose Output Audio File",
                "Audio Files\0*.wav;*.flac;*.mp3;*.ogg;*.opus;*.m4a\0All Files (*.*)\0*.*\0\0",
                ext,
                Path.GetFileName(dw.OutputPath));
            if (!string.IsNullOrWhiteSpace(picked))
            {
                dw.OutputPath = picked;
                commitUndo = true;
            }
        }

        bool appendTimestamp = dw.AppendTimestamp;
        if (ImGui.Checkbox("Append Date/Time##dwts", ref appendTimestamp))
        {
            dw.AppendTimestamp = appendTimestamp;
            commitUndo = true;
        }
        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("Automatically appends \" YYYY-MM-DD HH-mm\" before the file extension.");
        }

        // Format dropdown
        ImGui.SetNextItemWidth(w);
        if (ImGui.BeginCombo("##dwfmt", OutputAudioFormatInfo.GetDisplayName(dw.Format)))
        {
            foreach (OutputAudioFormat fmt in OutputAudioFormatInfo.AllFormats)
            {
                if (ImGui.Selectable(OutputAudioFormatInfo.GetDisplayName(fmt), dw.Format == fmt))
                {
                    dw.Format = fmt;
                    dw.BitrateKbps = OutputAudioFormatInfo.GetDefaultBitrateKbps(fmt);
                    commitUndo = true;
                }
            }
            ImGui.EndCombo();
        }

        if (OutputAudioFormatInfo.UsesBitrate(dw.Format))
        {
            int[] rates = [128, 192, 256, 320];
            ImGui.SetNextItemWidth(w);
            if (ImGui.BeginCombo("##dwbr", $"{dw.BitrateKbps} kbps"))
            {
                foreach (int r in rates)
                {
                    if (ImGui.Selectable($"{r} kbps", dw.BitrateKbps == r))
                    {
                        dw.BitrateKbps = r;
                        commitUndo = true;
                    }
                }
                ImGui.EndCombo();
            }
        }

        // Live Record / Stop button
        if (dw.IsRecording)
        {
            if (ImGui.Button($"STOP REC ({FormatTime((float)dw.RecordedSeconds)})", new Vector2(w, 0f)))
            {
                string recordedFile = Path.GetFileName(dw.LastOutputPath ?? dw.OutputPath);
                dw.StopLiveRecording();
                controller.SetStatus($"Saved live recording -> {recordedFile}");
            }
        }
        else
        {
            if (ImGui.Button("Record Live", new Vector2(110f, 0f)))
            {
                if (dw.StartLiveRecording())
                {
                    string recordedFile = Path.GetFileName(dw.LastOutputPath ?? dw.OutputPath);
                    controller.SetStatus($"Recording live to {recordedFile}");
                }
            }

            ImGui.SameLine();
            if (ImGui.Button("Offline Render...", new Vector2(112f, 0f)))
            {
                controller.OfflineRenderTargetNodeId = dw.Id;
                controller.OpenOfflineRenderRequested = true;
            }
        }

        RenderParamSlider(dw, DiskWriterModule.ParamGainDb, w, ref commitUndo);
        RenderParamCheckbox(dw, DiskWriterModule.ParamSoftLimit, ref commitUndo);

        if (dw.DroppedSamples > 0)
        {
            ImGui.TextColored(new Vector4(1f, 0.7f, 0.2f, 1f), $"Dropped: {dw.DroppedSamples}");
        }
        if (!string.IsNullOrEmpty(dw.StatusError))
        {
            ImGui.TextColored(new Vector4(1f, 0.4f, 0.4f, 1f), Truncate(dw.StatusError, 30));
        }

        MeterWidgets.DrawStereoHorizontalMeter(dw.MeterPeakLeft, dw.MeterPeakRight, w);
    }

    private static void RenderGenericParameters(IAudioModule module, float width, ref bool commitUndo)
    {
        if (module.SupportsBypass)
        {
            RenderBypassToggle(module, ref commitUndo);
        }

        for (int i = 0; i < module.Parameters.Count; i++)
        {
            ParameterDescriptor desc = module.Parameters[i];
            switch (desc.Scale)
            {
                case ParameterScale.Bool:
                    RenderParamCheckbox(module, i, ref commitUndo);
                    break;
                case ParameterScale.Enum:
                    RenderParamEnum(module, i, width, ref commitUndo);
                    break;
                default:
                    RenderParamSlider(module, i, width, ref commitUndo);
                    break;
            }
        }
    }

    private static void RenderBypassToggle(IAudioModule module, ref bool commitUndo)
    {
        bool bypassed = module.Bypassed;
        if (ImGui.Checkbox("Bypass", ref bypassed))
        {
            module.Bypassed = bypassed;
            commitUndo = true;
        }
    }

    private static void RenderSpectralFreeze(SpectralFreezeModule sf, ref bool commitUndo)
    {
        const float w = 245f;
        SpectralPackWidgets.DrawSpectralFreezeEnvelope(sf, w, 56f);

        bool frozen = sf.GetParameter(SpectralFreezeModule.ParamFreeze) >= 0.5f;
        if (frozen) ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.56f, 0.24f, 0.76f, 1f));
        if (ImGui.Button(frozen ? "UNFREEZE SPECTRUM" : "FREEZE SPECTRUM", new Vector2(w, 0f)))
        {
            sf.SetParameter(SpectralFreezeModule.ParamFreeze, frozen ? 0f : 1f);
            commitUndo = true;
        }
        if (frozen) ImGui.PopStyleColor();

        DrawNodeSeparator(w);
        RenderParamSlider(sf, SpectralFreezeModule.ParamBlur, w, ref commitUndo);
        RenderParamSlider(sf, SpectralFreezeModule.ParamMorphAb, w, ref commitUndo);
        RenderParamSlider(sf, SpectralFreezeModule.ParamBinShift, w, ref commitUndo);
        RenderParamSlider(sf, SpectralFreezeModule.ParamTilt, w, ref commitUndo);
        RenderParamSlider(sf, SpectralFreezeModule.ParamStereoWidth, w, ref commitUndo);
        RenderParamSlider(sf, SpectralFreezeModule.ParamMix, w, ref commitUndo);
    }

    private static void RenderGlitchStutter(GlitchStutterModule gs, ref bool commitUndo)
    {
        const float w = 235f;
        SpectralPackWidgets.DrawGlitchPlayheadBar(gs, w);

        bool active = gs.IsStuttering;
        if (active) ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.84f, 0.24f, 0.24f, 1f));
        ImGui.Button("HOLD STUTTER", new Vector2(148f, 0f));
        gs.SetManualHold(ImGui.IsItemActive());
        if (active) ImGui.PopStyleColor();

        ImGui.SameLine(0f, 6f);
        bool latched = gs.IsManualLatched;
        if (latched) ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.78f, 0.45f, 0.14f, 1f));
        if (ImGui.Button(latched ? "LATCHED" : "Latch", new Vector2(81f, 0f)))
        {
            gs.ToggleManualLatch();
        }
        if (latched) ImGui.PopStyleColor();

        DrawNodeSeparator(w);
        RenderParamEnum(gs, GlitchStutterModule.ParamMode, w, ref commitUndo);
        RenderParamEnum(gs, GlitchStutterModule.ParamDivision, w, ref commitUndo);
        RenderParamSlider(gs, GlitchStutterModule.ParamBpm, w, ref commitUndo);
        RenderParamSlider(gs, GlitchStutterModule.ParamAutoChance, w, ref commitUndo);
        RenderParamSlider(gs, GlitchStutterModule.ParamPitchStep, w, ref commitUndo);
        RenderParamSlider(gs, GlitchStutterModule.ParamGateDuty, w, ref commitUndo);
        RenderParamSlider(gs, GlitchStutterModule.ParamFilterSweep, w, ref commitUndo);
        RenderParamSlider(gs, GlitchStutterModule.ParamMix, w, ref commitUndo);
    }

    private static void RenderMultibandOtt(MultibandOttModule ott, ref bool commitUndo)
    {
        const float w = 245f;
        SpectralPackWidgets.DrawMultibandOttMeters(ott, w, 68f);
        DrawNodeSeparator(w);
        RenderParamSlider(ott, MultibandOttModule.ParamDepth, w, ref commitUndo);
        RenderParamSlider(ott, MultibandOttModule.ParamTimeScale, w, ref commitUndo);
        RenderParamSlider(ott, MultibandOttModule.ParamUpwardAmt, w, ref commitUndo);
        RenderParamSlider(ott, MultibandOttModule.ParamDownwardAmt, w, ref commitUndo);
        DrawNodeSeparator(w);
        RenderParamSlider(ott, MultibandOttModule.ParamLowGainDb, w, ref commitUndo);
        RenderParamSlider(ott, MultibandOttModule.ParamMidGainDb, w, ref commitUndo);
        RenderParamSlider(ott, MultibandOttModule.ParamHighGainDb, w, ref commitUndo);
        RenderParamSlider(ott, MultibandOttModule.ParamInGainDb, w, ref commitUndo);
        RenderParamSlider(ott, MultibandOttModule.ParamLowMidHz, w, ref commitUndo);
        RenderParamSlider(ott, MultibandOttModule.ParamMidHighHz, w, ref commitUndo);
    }

    private static void RenderVowelFilter(VowelFormantFilterModule vf, ref bool commitUndo)
    {
        const float w = 235f;
        SpectralPackWidgets.DrawInteractiveVowelPad(vf, w, 92f, out bool padCommit);
        if (padCommit) commitUndo = true;

        // Quick 1-click vowel preset buttons (I / E / A / O / U)
        ReadOnlySpan<char> vowels = ['I', 'E', 'A', 'O', 'U'];
        for (int i = 0; i < vowels.Length; i++)
        {
            if (i > 0) ImGui.SameLine(0f, 4f);
            if (ImGui.Button($"{vowels[i]}##vw{i}", new Vector2(43.8f, 0f)))
            {
                vf.SetVowelPreset(vowels[i]);
                commitUndo = true;
            }
        }

        DrawNodeSeparator(w);
        RenderParamSlider(vf, VowelFormantFilterModule.ParamVowelX, w, ref commitUndo);
        RenderParamSlider(vf, VowelFormantFilterModule.ParamVowelY, w, ref commitUndo);
        RenderParamSlider(vf, VowelFormantFilterModule.ParamFormantShift, w, ref commitUndo);
        RenderParamSlider(vf, VowelFormantFilterModule.ParamResonance, w, ref commitUndo);
        RenderParamSlider(vf, VowelFormantFilterModule.ParamDrive, w, ref commitUndo);
        RenderParamSlider(vf, VowelFormantFilterModule.ParamStereoSpread, w, ref commitUndo);
        RenderParamSlider(vf, VowelFormantFilterModule.ParamMix, w, ref commitUndo);
    }

    private static void RenderBinaural3D(Binaural3DPannerModule b3d, ref bool commitUndo)
    {
        const float w = 235f;
        SpectralPackWidgets.DrawInteractiveBinauralRadar(b3d, w, 128f, out bool radarCommit);
        if (radarCommit) commitUndo = true;

        DrawNodeSeparator(w);
        RenderParamSlider(b3d, Binaural3DPannerModule.ParamAzimuthDeg, w, ref commitUndo);
        RenderParamSlider(b3d, Binaural3DPannerModule.ParamElevationDeg, w, ref commitUndo);
        RenderParamSlider(b3d, Binaural3DPannerModule.ParamDistanceM, w, ref commitUndo);
        RenderParamSlider(b3d, Binaural3DPannerModule.ParamOrbitHz, w, ref commitUndo);
        RenderParamSlider(b3d, Binaural3DPannerModule.ParamHeadShadow, w, ref commitUndo);
        RenderParamSlider(b3d, Binaural3DPannerModule.ParamRoomCue, w, ref commitUndo);
        RenderParamSlider(b3d, Binaural3DPannerModule.ParamOutputDb, w, ref commitUndo);
    }

    private static void RenderMidiOut(MidiOutModule mo, AppController controller, ref bool commitUndo)
    {
        const float w = 245f;
        ExternalPackWidgets.DrawMidiOutActivityBar(mo, w);

        string curDev = Truncate(mo.MidiDeviceName, 24);
        ImGui.SetNextItemWidth(w - 30f);
        if (ImGui.BeginCombo("##midi_out_dev", curDev))
        {
            if (ImGui.Selectable("None (Disconnected)", mo.MidiDeviceIndex < 0))
            {
                controller.ConnectMidiOut(mo, -1);
                commitUndo = true;
            }
            foreach (MidiDeviceInfo dev in controller.MidiOutputDevices)
            {
                if (ImGui.Selectable($"{dev.ProductName}##mo_{dev.DeviceIndex}", mo.MidiDeviceIndex == dev.DeviceIndex))
                {
                    controller.ConnectMidiOut(mo, dev.DeviceIndex);
                    commitUndo = true;
                }
            }
            ImGui.EndCombo();
        }
        ImGui.SameLine(0f, 4f);
        if (ImGui.Button("R##moref", new Vector2(26f, 0f)))
        {
            controller.RefreshAudioDevices();
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Refresh Windows MIDI Output ports");

        float halfW = (w - 4f) * 0.5f;
        if (ImGui.Button("Test Note (C4)", new Vector2(halfW, 0f)))
        {
            mo.TriggerTestNote(60, 104);
        }
        ImGui.SameLine(0f, 4f);
        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.65f, 0.22f, 0.22f, 1f));
        if (ImGui.Button("Panic / All Off", new Vector2(halfW, 0f)))
        {
            mo.Panic();
        }
        ImGui.PopStyleColor();

        DrawNodeSeparator(w);

        RenderParamSlider(mo, MidiOutModule.ParamChannel, w, ref commitUndo);
        RenderParamSlider(mo, MidiOutModule.ParamOctave, w, ref commitUndo);
        RenderParamSlider(mo, MidiOutModule.ParamCcANum, w, ref commitUndo);
        RenderParamSlider(mo, MidiOutModule.ParamCcBNum, w, ref commitUndo);
        RenderParamSlider(mo, MidiOutModule.ParamCcRateHz, w, ref commitUndo);
        RenderParamSlider(mo, MidiOutModule.ParamGateThresh, w, ref commitUndo);

        RenderParamCheckbox(mo, MidiOutModule.ParamSendClock, ref commitUndo);
        ImGui.SameLine(0f, 8f);
        RenderParamCheckbox(mo, MidiOutModule.ParamCcBipolar, ref commitUndo);

        if (!string.IsNullOrEmpty(mo.StatusError))
        {
            ImGui.TextColored(new Vector4(1f, 0.45f, 0.45f, 1f), Truncate(mo.StatusError, 34));
        }
    }

    private static void RenderOscBridge(OscBridgeModule osc, AppController controller, ref bool commitUndo)
    {
        const float w = 275f;
        ExternalPackWidgets.DrawOscStatusAndMeters(osc, w);

        bool running = osc.IsNetworkRunning;
        if (running)
        {
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.18f, 0.56f, 0.34f, 1f));
            if (ImGui.Button($"Stop UDP (Port {osc.BoundListenPort})", new Vector2(w - 78f, 0f)))
            {
                osc.StopNetwork();
                controller.SetStatus("OSC UDP Bridge stopped.");
            }
            ImGui.PopStyleColor();
        }
        else
        {
            if (ImGui.Button("Start OSC UDP Bridge", new Vector2(w - 78f, 0f)))
            {
                if (osc.StartNetwork(out string? err))
                {
                    controller.SetStatus($"OSC listening on UDP :{osc.BoundListenPort} -> {osc.TargetHost}:{osc.TargetPort}");
                }
                else
                {
                    controller.SetStatus($"OSC start failed: {err}");
                }
            }
        }
        ImGui.SameLine(0f, 4f);
        if (ImGui.Button("Ping", new Vector2(74f, 0f)))
        {
            if (osc.SendTestPing(out string? err))
            {
                controller.SetStatus($"Sent /mar/ping -> {osc.TargetHost}:{osc.TargetPort}");
            }
            else
            {
                controller.SetStatus($"OSC ping failed: {err}");
            }
        }

        int listenPort = osc.ListenPort;
        ImGui.SetNextItemWidth(76f);
        if (ImGui.InputInt("RX##osclp", ref listenPort, 0, 0))
        {
            osc.ListenPort = Math.Clamp(listenPort, 1024, 65535);
            commitUndo = true;
        }
        ImGui.SameLine(0f, 6f);
        string host = osc.TargetHost;
        ImGui.SetNextItemWidth(100f);
        if (ImGui.InputText("##oschost", ref host, 64))
        {
            osc.TargetHost = host;
            commitUndo = true;
        }
        ImGui.SameLine(0f, 4f);
        int targetPort = osc.TargetPort;
        ImGui.SetNextItemWidth(58f);
        if (ImGui.InputInt("##osctp", ref targetPort, 0, 0))
        {
            osc.TargetPort = Math.Clamp(targetPort, 1, 65535);
            commitUndo = true;
        }

        if (ImGui.TreeNode("OSC Addresses (In 1-4 / Out 1-4)"))
        {
            for (int c = 0; c < OscBridgeModule.ChannelCount; c++)
            {
                string inAddr = osc.GetInAddress(c);
                ImGui.SetNextItemWidth(w - 50f);
                if (ImGui.InputText($"In{c + 1}##oscin{c}", ref inAddr, 64))
                {
                    osc.SetInAddress(c, inAddr);
                    commitUndo = true;
                }
            }
            for (int c = 0; c < OscBridgeModule.ChannelCount; c++)
            {
                string outAddr = osc.GetOutAddress(c);
                ImGui.SetNextItemWidth(w - 50f);
                if (ImGui.InputText($"Out{c + 1}##oscout{c}", ref outAddr, 64))
                {
                    osc.SetOutAddress(c, outAddr);
                    commitUndo = true;
                }
            }
            ImGui.TreePop();
        }

        DrawNodeSeparator(w);

        RenderParamSlider(osc, OscBridgeModule.ParamSendRateHz, w, ref commitUndo);
        RenderParamSlider(osc, OscBridgeModule.ParamSmoothMs, w, ref commitUndo);
        RenderParamCheckbox(osc, OscBridgeModule.ParamTxEnabled, ref commitUndo);
        RenderParamCheckbox(osc, OscBridgeModule.ParamRemoteParams, ref commitUndo);

        if (!string.IsNullOrEmpty(osc.StatusError))
        {
            ImGui.TextColored(new Vector4(1f, 0.45f, 0.45f, 1f), Truncate(osc.StatusError, 38));
        }
    }

    private static void RenderClapHost(ClapPluginHostModule host, AppController controller, ref bool commitUndo)
    {
        const float w = 285f;
        const string clapFilter = "CLAP Audio Plugins (*.clap)\0*.clap\0All Files (*.*)\0*.*\0\0";

        ExternalPackWidgets.DrawClapHostBanner(host, w);

        if (ImGui.Button("Browse .clap...", new Vector2(104f, 0f)))
        {
            string? file = NativeFileDialog.OpenFile("Load CLAP Audio Plugin", clapFilter);
            if (!string.IsNullOrWhiteSpace(file))
            {
                if (host.LoadPluginFile(file))
                {
                    controller.SetStatus($"Loaded CLAP: {host.LoadedDescriptor?.Name ?? Path.GetFileName(file)}");
                    commitUndo = true;
                }
                else
                {
                    controller.SetStatus($"CLAP load failed: {host.StatusError}");
                }
            }
        }
        ImGui.SameLine(0f, 4f);
        if (ImGui.Button("Scan", new Vector2(48f, 0f)))
        {
            controller.ScanInstalledClapPlugins();
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Scan %CommonProgramFiles%\\CLAP & %LocalAppData%\\Programs\\Common\\CLAP");

        ImGui.SameLine(0f, 4f);
        if (host.SupportsNativeGui)
        {
            bool guiOpen = host.IsNativeGuiOpen;
            if (guiOpen) ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.18f, 0.56f, 0.34f, 1f));
            if (ImGui.Button(guiOpen ? "Close UI" : "Open UI", new Vector2(74f, 0f)))
            {
                string title = host.LoadedDescriptor?.Name ?? "CLAP Plugin";
                host.ToggleNativeGui(title);
            }
            if (guiOpen) ImGui.PopStyleColor();
        }
        else
        {
            ImGui.BeginDisabled();
            ImGui.Button("No GUI", new Vector2(74f, 0f));
            ImGui.EndDisabled();
        }

        ImGui.SameLine(0f, 4f);
        if (ImGui.Button("Eject", new Vector2(47f, 0f)) && host.HasPlugin)
        {
            host.UnloadPlugin();
            commitUndo = true;
        }

        IReadOnlyList<ClapPluginDescriptorInfo> catalog = controller.InstalledClapPlugins;
        if (catalog.Count > 0)
        {
            string curLabel = host.LoadedDescriptor?.Name ?? $"Select Installed CLAP ({catalog.Count})...";
            ImGui.SetNextItemWidth(w);
            if (ImGui.BeginCombo("##clap_cat", Truncate(curLabel, 34)))
            {
                for (int i = 0; i < catalog.Count; i++)
                {
                    ClapPluginDescriptorInfo item = catalog[i];
                    bool selected = string.Equals(host.LoadedPluginId, item.PluginId, StringComparison.Ordinal);
                    string lbl = string.IsNullOrWhiteSpace(item.Vendor)
                        ? $"{item.Name}##cc{i}"
                        : $"{item.Name} ({item.Vendor})##cc{i}";
                    if (ImGui.Selectable(lbl, selected))
                    {
                        if (host.LoadPluginFile(item.FilePath, item.PluginId))
                        {
                            controller.SetStatus($"Loaded CLAP: {item.Name}");
                            commitUndo = true;
                        }
                        else
                        {
                            controller.SetStatus($"CLAP load failed: {host.StatusError}");
                        }
                    }
                }
                ImGui.EndCombo();
            }
        }

        DrawNodeSeparator(w);

        RenderParamSlider(host, ClapPluginHostModule.ParamInGainDb, w, ref commitUndo);
        RenderParamSlider(host, ClapPluginHostModule.ParamOutGainDb, w, ref commitUndo);
        RenderParamSlider(host, ClapPluginHostModule.ParamMix, w, ref commitUndo);

        IReadOnlyList<ClapParameterDescriptor> pList = host.PluginParameters;
        if (pList.Count > 0)
        {
            DrawNodeSeparator(w);

            if (ImGui.TreeNode($"CV Modulation Targets ({ClapPluginHostModule.ModSlotCount})"))
            {
                for (int s = 0; s < ClapPluginHostModule.ModSlotCount; s++)
                {
                    int curIdx = host.GetModTargetParamIndex(s);
                    string preview = (uint)curIdx < (uint)pList.Count ? Truncate(pList[curIdx].Name, 22) : "(None)";
                    ImGui.SetNextItemWidth(w - 18f);
                    if (ImGui.BeginCombo($"##cmod_{s}", $"CV{s + 1}: {preview}"))
                    {
                        if (ImGui.Selectable("(None)", curIdx < 0))
                        {
                            host.SetModTargetParamIndex(s, -1);
                            commitUndo = true;
                        }
                        for (int p = 0; p < pList.Count; p++)
                        {
                            if (pList[p].IsReadOnly) continue;
                            if (ImGui.Selectable($"{pList[p].Name}##cm{s}_{p}", p == curIdx))
                            {
                                host.SetModTargetParamIndex(s, p);
                                commitUndo = true;
                            }
                        }
                        ImGui.EndCombo();
                    }
                    RenderParamSlider(host, ClapPluginHostModule.ParamModDepth1 + s, w - 18f, ref commitUndo);
                }
                ImGui.TreePop();
            }

            if (ImGui.TreeNode($"Plugin Parameters ({pList.Count})"))
            {
                _clapParamSearchByNode.TryGetValue(host.Id, out string? filter);
                filter ??= string.Empty;
                ImGui.SetNextItemWidth(w - 18f);
                if (ImGui.InputTextWithHint("##clap_flt", "Filter params...", ref filter, 48))
                {
                    _clapParamSearchByNode[host.Id] = filter;
                }

                float listH = MathF.Min(160f, MathF.Max(46f, pList.Count * 24f));
                if (ImGui.BeginChild("##clap_plist", new Vector2(w - 12f, listH), ImGuiChildFlags.Borders))
                {
                    int shown = 0;
                    for (int i = 0; i < pList.Count && shown < 64; i++)
                    {
                        ClapParameterDescriptor pd = pList[i];
                        if (!string.IsNullOrEmpty(filter) &&
                            !pd.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                            !pd.ModulePath.Contains(filter, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        shown++;
                        float cur = (float)host.GetPluginParameterValue(pd.Id);
                        float min = (float)pd.MinValue;
                        float max = (float)pd.MaxValue;
                        string formatted = host.FormatPluginParameterValue(pd.Id, cur);
                        ImGui.SetNextItemWidth(w - 34f);
                        if (ImGui.SliderFloat($"##cp_{pd.Id}", ref cur, min, max, $"{Truncate(pd.Name, 16)}: {formatted}", ImGuiSliderFlags.NoInput))
                        {
                            double next = pd.IsStepped ? Math.Round(cur) : cur;
                            host.SetPluginParameterValue(pd.Id, next);
                        }
                        if (ImGui.IsItemDeactivatedAfterEdit()) commitUndo = true;
                    }
                }
                ImGui.EndChild();
                ImGui.TreePop();
            }
        }

        if (!string.IsNullOrEmpty(host.StatusError))
        {
            ImGui.TextColored(new Vector4(1f, 0.45f, 0.45f, 1f), Truncate(host.StatusError, 38));
        }

        MeterWidgets.DrawStereoHorizontalMeter(host.MeterPeakLeft, host.MeterPeakRight, w);
    }

    private static void RenderModalResonator(ModalResonatorModule modal, ref bool commitUndo)
    {
        const float w = 235f;
        InstrumentPackWidgets.DrawModalSpectrum(modal, w, 46f);
        if (ImGui.Button("Strike Mallet", new Vector2(w, 0f)))
        {
            modal.TriggerManualStrike();
        }
        DrawNodeSeparator(w);
        RenderParamEnum(modal, ModalResonatorModule.ParamMaterial, w, ref commitUndo);
        RenderParamSlider(modal, ModalResonatorModule.ParamTuneHz, w, ref commitUndo);
        RenderParamSlider(modal, ModalResonatorModule.ParamStructure, w, ref commitUndo);
        RenderParamSlider(modal, ModalResonatorModule.ParamBrightness, w, ref commitUndo);
        RenderParamSlider(modal, ModalResonatorModule.ParamDamping, w, ref commitUndo);
        RenderParamSlider(modal, ModalResonatorModule.ParamPosition, w, ref commitUndo);
        RenderParamSlider(modal, ModalResonatorModule.ParamStereoWidth, w, ref commitUndo);
        RenderParamSlider(modal, ModalResonatorModule.ParamLevel, w, ref commitUndo);
    }

    private static void RenderWavetableSynth(WavetableSynthModule wt, ref bool commitUndo)
    {
        const float w = 235f;
        InstrumentPackWidgets.DrawWavetable3DPreview(wt, w, 56f);
        DrawNodeSeparator(w);
        RenderParamEnum(wt, WavetableSynthModule.ParamBank, w, ref commitUndo);
        RenderParamSlider(wt, WavetableSynthModule.ParamFreqHz, w, ref commitUndo);
        RenderParamSlider(wt, WavetableSynthModule.ParamPosition, w, ref commitUndo);
        RenderParamSlider(wt, WavetableSynthModule.ParamUnisonDetune, w, ref commitUndo);
        RenderParamSlider(wt, WavetableSynthModule.ParamSubLevel, w, ref commitUndo);
        RenderParamSlider(wt, WavetableSynthModule.ParamAttackMs, w, ref commitUndo);
        RenderParamSlider(wt, WavetableSynthModule.ParamReleaseMs, w, ref commitUndo);
        RenderParamSlider(wt, WavetableSynthModule.ParamFmDepth, w, ref commitUndo);
        RenderParamSlider(wt, WavetableSynthModule.ParamLevel, w, ref commitUndo);
    }

    private static void RenderAcid303(Acid303SynthModule acid, ref bool commitUndo)
    {
        const float w = 245f;
        InstrumentPackWidgets.DrawAcid303StepStrip(acid, w, out bool stepEdited);
        if (stepEdited) commitUndo = true;

        RenderParamCheckbox(acid, Acid303SynthModule.ParamUseInternalSeq, ref commitUndo);
        ImGui.SameLine(0f, 18f);
        if (ImGui.SmallButton("Rand Acid"))
        {
            acid.TriggerRandomizePattern();
            commitUndo = true;
        }

        DrawNodeSeparator(w);
        RenderParamEnum(acid, Acid303SynthModule.ParamWaveform, w, ref commitUndo);
        RenderParamSlider(acid, Acid303SynthModule.ParamTuneHz, w, ref commitUndo);
        RenderParamSlider(acid, Acid303SynthModule.ParamCutoffHz, w, ref commitUndo);
        RenderParamSlider(acid, Acid303SynthModule.ParamResonance, w, ref commitUndo);
        RenderParamSlider(acid, Acid303SynthModule.ParamEnvMod, w, ref commitUndo);
        RenderParamSlider(acid, Acid303SynthModule.ParamDecayMs, w, ref commitUndo);
        RenderParamSlider(acid, Acid303SynthModule.ParamAccent, w, ref commitUndo);
        RenderParamSlider(acid, Acid303SynthModule.ParamOverdrive, w, ref commitUndo);
        RenderParamSlider(acid, Acid303SynthModule.ParamLevel, w, ref commitUndo);
    }

    private static void RenderMidiPlayer(MidiFilePlayerModule mid, AppController controller, ref bool commitUndo)
    {
        const float w = 245f;
        MidiSongData song = mid.Song;
        ImGui.TextUnformatted(Truncate(song.Name, 32));
        InstrumentPackWidgets.DrawMidiPianoRoll(mid, w, 52f);

        if (ImGui.Button(mid.IsPlaying ? "Pause" : "Play", new Vector2(68f, 0f)))
        {
            if (mid.IsPlaying) mid.Pause();
            else mid.Play();
        }
        ImGui.SameLine(0f, 4f);
        if (ImGui.Button("Stop", new Vector2(54f, 0f)))
        {
            mid.Stop();
        }
        ImGui.SameLine(0f, 4f);
        if (ImGui.Button("Open .mid...", new Vector2(115f, 0f)))
        {
            string? picked = NativeFileDialog.OpenFile(
                "Load Standard MIDI File (.mid)",
                "MIDI Files (*.mid;*.midi)\0*.mid;*.midi\0All Files (*.*)\0*.*\0\0");
            if (!string.IsNullOrWhiteSpace(picked))
            {
                if (mid.LoadMidiFile(picked, autoPlay: true))
                {
                    controller.SetStatus($"Loaded MIDI: {Path.GetFileName(picked)} ({mid.Song.Notes.Length} notes)");
                    commitUndo = true;
                }
                else
                {
                    controller.SetStatus($"MIDI load failed: {mid.StatusError}");
                }
            }
        }

        ImGui.TextDisabled($"{FormatTime((float)mid.PositionSeconds)} / {FormatTime((float)mid.DurationSeconds)} | {song.InitialBpm:0} BPM | {song.Notes.Length} notes");

        // Track isolation selector
        int selTrack = mid.SelectedTrackIndex;
        string trackPreview = selTrack < 0
            ? "Track: All Merged"
            : $"Track: {song.Tracks.FirstOrDefault(t => t.TrackIndex == selTrack)?.Name ?? $"#{selTrack + 1}"}";
        ImGui.SetNextItemWidth(w);
        if (ImGui.BeginCombo("##mid_trk", Truncate(trackPreview, 28)))
        {
            if (ImGui.Selectable("All Tracks Merged", selTrack < 0))
            {
                mid.SetSelectedTrack(-1);
                commitUndo = true;
            }
            foreach (MidiTrackInfo trk in song.Tracks)
            {
                if (ImGui.Selectable($"{trk.Name} ({trk.NoteCount} notes)##t{trk.TrackIndex}", selTrack == trk.TrackIndex))
                {
                    mid.SetSelectedTrack(trk.TrackIndex);
                    commitUndo = true;
                }
            }
            ImGui.EndCombo();
        }

        if (string.IsNullOrEmpty(mid.FilePath))
        {
            RenderParamEnum(mid, MidiFilePlayerModule.ParamDemoPreset, w, ref commitUndo);
        }
        else if (ImGui.SmallButton("Switch Back to Built-In Demos"))
        {
            mid.LoadDemo(0, autoPlay: true);
            commitUndo = true;
        }

        DrawNodeSeparator(w);
        RenderParamSlider(mid, MidiFilePlayerModule.ParamSpeed, w, ref commitUndo);
        RenderParamSlider(mid, MidiFilePlayerModule.ParamTranspose, w, ref commitUndo);
        RenderParamCheckbox(mid, MidiFilePlayerModule.ParamLoop, ref commitUndo);

        if (!string.IsNullOrEmpty(mid.StatusError))
        {
            ImGui.TextColored(new Vector4(1f, 0.4f, 0.4f, 1f), Truncate(mid.StatusError, 36));
        }
    }

    private static void RenderSoundFontPlayer(SoundFontPlayerModule sf2, AppController controller, ref bool commitUndo)
    {
        const float w = 245f;
        SoundFontBank bank = sf2.Bank;
        ImGui.TextUnformatted(Truncate(bank.BankName, 32));
        InstrumentPackWidgets.DrawSoundFontVoiceLeds(sf2, w);

        if (ImGui.Button("Load .sf2...", new Vector2(100f, 0f)))
        {
            string? picked = NativeFileDialog.OpenFile(
                "Load SoundFont 2 Bank (.sf2)",
                "SoundFont 2 (*.sf2)\0*.sf2\0All Files (*.*)\0*.*\0\0");
            if (!string.IsNullOrWhiteSpace(picked))
            {
                if (sf2.LoadSf2File(picked))
                {
                    controller.SetStatus($"Loaded SoundFont: {sf2.Bank.BankName} ({sf2.Bank.Presets.Count} presets)");
                    commitUndo = true;
                }
                else
                {
                    controller.SetStatus($"SoundFont load failed: {sf2.StatusError}");
                }
            }
        }
        ImGui.SameLine(0f, 4f);
        if (ImGui.Button("Test C4", new Vector2(68f, 0f)))
        {
            sf2.TriggerTestNote();
        }
        ImGui.SameLine(0f, 4f);
        if (ImGui.Button("Built-In", new Vector2(69f, 0f)))
        {
            sf2.LoadBuiltInBank(0);
            commitUndo = true;
        }

        // Preset selector
        int pIdx = sf2.SelectedPresetIndex;
        string pPreview = bank.Presets.Count > 0 ? bank.Presets[pIdx].DisplayLabel : "(No Presets)";
        ImGui.SetNextItemWidth(w);
        if (ImGui.BeginCombo("##sf2_preset", Truncate(pPreview, 29)))
        {
            for (int i = 0; i < bank.Presets.Count; i++)
            {
                if (ImGui.Selectable($"{bank.Presets[i].DisplayLabel}##sfp{i}", i == pIdx))
                {
                    sf2.SelectPreset(i);
                    commitUndo = true;
                }
            }
            ImGui.EndCombo();
        }

        DrawNodeSeparator(w);
        RenderParamSlider(sf2, SoundFontPlayerModule.ParamTranspose, w, ref commitUndo);
        RenderParamSlider(sf2, SoundFontPlayerModule.ParamCutoffHz, w, ref commitUndo);
        RenderParamSlider(sf2, SoundFontPlayerModule.ParamResonance, w, ref commitUndo);
        RenderParamSlider(sf2, SoundFontPlayerModule.ParamAttackMs, w, ref commitUndo);
        RenderParamSlider(sf2, SoundFontPlayerModule.ParamReleaseMs, w, ref commitUndo);
        RenderParamSlider(sf2, SoundFontPlayerModule.ParamStereoWidth, w, ref commitUndo);
        RenderParamSlider(sf2, SoundFontPlayerModule.ParamLevel, w, ref commitUndo);

        if (!string.IsNullOrEmpty(sf2.StatusError))
        {
            ImGui.TextColored(new Vector4(1f, 0.4f, 0.4f, 1f), Truncate(sf2.StatusError, 36));
        }
    }

    private static void RenderDualFunctionGen(DualFunctionGenModule fg, ref bool commitUndo)
    {
        const float w = 245f;
        EurorackCvWidgets.DrawDualFunctionScope(fg, w, 62f);

        if (ImGui.Button("Trig A", new Vector2(78f, 0f))) fg.TriggerManualA();
        ImGui.SameLine(0f, 6f);
        if (ImGui.Button("Trig B", new Vector2(78f, 0f))) fg.TriggerManualB();
        ImGui.SameLine(0f, 6f);
        if (ImGui.Button("Both", new Vector2(77f, 0f)))
        {
            fg.TriggerManualA();
            fg.TriggerManualB();
        }

        DrawNodeSeparator(w);
        ImGui.TextColored(new Vector4(0.95f, 0.72f, 0.30f, 1f), "Channel A (EOR)");
        ImGui.SameLine(0f, 14f);
        RenderParamCheckbox(fg, DualFunctionGenModule.ParamACycle, ref commitUndo);
        RenderParamSlider(fg, DualFunctionGenModule.ParamARiseMs, w, ref commitUndo);
        RenderParamSlider(fg, DualFunctionGenModule.ParamAFallMs, w, ref commitUndo);
        RenderParamSlider(fg, DualFunctionGenModule.ParamAShape, w, ref commitUndo);
        RenderParamSlider(fg, DualFunctionGenModule.ParamAAtten, w, ref commitUndo);

        DrawNodeSeparator(w);
        ImGui.TextColored(new Vector4(0.32f, 0.80f, 0.96f, 1f), "Channel B (EOC)");
        ImGui.SameLine(0f, 14f);
        RenderParamCheckbox(fg, DualFunctionGenModule.ParamBCycle, ref commitUndo);
        RenderParamSlider(fg, DualFunctionGenModule.ParamBRiseMs, w, ref commitUndo);
        RenderParamSlider(fg, DualFunctionGenModule.ParamBFallMs, w, ref commitUndo);
        RenderParamSlider(fg, DualFunctionGenModule.ParamBShape, w, ref commitUndo);
        RenderParamSlider(fg, DualFunctionGenModule.ParamBAtten, w, ref commitUndo);
    }

    private static void RenderTuringMachine(TuringMachineModule tm, ref bool commitUndo)
    {
        const float w = 235f;
        EurorackCvWidgets.DrawTuringRegisterLeds(tm, w, out bool bitChanged);
        if (bitChanged) commitUndo = true;

        if (ImGui.Button("Lock", new Vector2(74f, 0f)))
        {
            tm.SetParameter(TuringMachineModule.ParamLockProb, 0f);
            commitUndo = true;
        }
        ImGui.SameLine(0f, 6f);
        if (ImGui.Button("Random", new Vector2(75f, 0f)))
        {
            tm.TriggerRandomize();
            commitUndo = true;
        }
        ImGui.SameLine(0f, 6f);
        if (ImGui.Button("Invert", new Vector2(74f, 0f)))
        {
            tm.TriggerInvertBits();
            commitUndo = true;
        }

        DrawNodeSeparator(w);
        RenderParamSlider(tm, TuringMachineModule.ParamLockProb, w, ref commitUndo);
        RenderParamSlider(tm, TuringMachineModule.ParamLength, w, ref commitUndo);
        RenderParamSlider(tm, TuringMachineModule.ParamRangeOct, w, ref commitUndo);
        RenderParamSlider(tm, TuringMachineModule.ParamSlewMs, w, ref commitUndo);
        RenderParamCheckbox(tm, TuringMachineModule.ParamBipolar, ref commitUndo);
    }

    private static void RenderAudioToClock(AudioToClockModule a2c, ref bool commitUndo)
    {
        const float w = 245f;
        EurorackCvWidgets.DrawAudioToClockPanel(a2c, w);
        DrawNodeSeparator(w);
        RenderParamSlider(a2c, AudioToClockModule.ParamSensitivity, w, ref commitUndo);
        RenderParamEnum(a2c, AudioToClockModule.ParamSubMult, w, ref commitUndo);
        RenderParamSlider(a2c, AudioToClockModule.ParamKickThresh, w, ref commitUndo);
        RenderParamSlider(a2c, AudioToClockModule.ParamSnareThresh, w, ref commitUndo);
        RenderParamSlider(a2c, AudioToClockModule.ParamHatThresh, w, ref commitUndo);
        RenderParamSlider(a2c, AudioToClockModule.ParamMinRetrigMs, w, ref commitUndo);
    }

    private static void RenderArpeggiator(ArpeggiatorModule arp, ref bool commitUndo)
    {
        const float w = 230f;
        EurorackCvWidgets.DrawArpeggiatorRibbon(arp, w, 48f);
        DrawNodeSeparator(w);
        RenderParamEnum(arp, ArpeggiatorModule.ParamMode, w, ref commitUndo);
        RenderParamEnum(arp, ArpeggiatorModule.ParamChordType, w, ref commitUndo);
        RenderParamSlider(arp, ArpeggiatorModule.ParamOctaves, w, ref commitUndo);
        RenderParamSlider(arp, ArpeggiatorModule.ParamGateLen, w, ref commitUndo);
        if ((ArpeggiatorMode)Math.Clamp((int)MathF.Round(arp.GetParameter(ArpeggiatorModule.ParamMode)), 0, 5) == ArpeggiatorMode.ChordStrum)
        {
            RenderParamSlider(arp, ArpeggiatorModule.ParamStrumMs, w, ref commitUndo);
        }
        RenderParamSlider(arp, ArpeggiatorModule.ParamTranspose, w, ref commitUndo);
        RenderParamCheckbox(arp, ArpeggiatorModule.ParamLatch, ref commitUndo);
    }

    private static void RenderCvLogic(CvLogicBernoulliModule cvl, ref bool commitUndo)
    {
        const float w = 235f;
        EurorackCvWidgets.DrawLogicAndComparatorPanel(cvl, w);
        DrawNodeSeparator(w);
        RenderParamEnum(cvl, CvLogicBernoulliModule.ParamCompMode, w, ref commitUndo);
        RenderParamSlider(cvl, CvLogicBernoulliModule.ParamCompCenter, w, ref commitUndo);
        RenderParamSlider(cvl, CvLogicBernoulliModule.ParamCompWidth, w, ref commitUndo);
        DrawNodeSeparator(w);
        RenderParamSlider(cvl, CvLogicBernoulliModule.ParamCoinProb, w, ref commitUndo);
        RenderParamCheckbox(cvl, CvLogicBernoulliModule.ParamCoinToggle, ref commitUndo);
        RenderParamEnum(cvl, CvLogicBernoulliModule.ParamLogic3Mode, w, ref commitUndo);
    }

    private static void RenderStemWriter(StemWriterModule sw, AppController controller, ref bool commitUndo)
    {
        const float w = 305f;
        bool rec = sw.IsRecording;

        string folderName = string.IsNullOrWhiteSpace(sw.OutputDirectory)
            ? "(Select Folder)"
            : Path.GetFileName(sw.OutputDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(folderName)) folderName = sw.OutputDirectory;

        ImGui.TextUnformatted($"Folder: {Truncate(folderName, 20)}");
        ImGui.SameLine(0f, 6f);
        ImGui.BeginDisabled(rec);
        if (ImGui.SmallButton("Browse..."))
        {
            NativeFileDialog.OpenFolderAsync(folder =>
            {
                if (!string.IsNullOrWhiteSpace(folder))
                {
                    controller.EnqueueMainThreadAction(() =>
                    {
                        sw.OutputDirectory = folder;
                        controller.CommitUndoSnapshot();
                    });
                }
            }, sw.OutputDirectory);
        }

        string prefix = sw.SessionPrefix;
        ImGui.SetNextItemWidth(135f);
        if (ImGui.InputText("##sw_pref", ref prefix, 64))
        {
            sw.SessionPrefix = prefix;
        }
        if (ImGui.IsItemDeactivatedAfterEdit()) commitUndo = true;

        ImGui.SameLine(0f, 6f);
        ImGui.SetNextItemWidth(w - 141f);
        if (ImGui.BeginCombo("##sw_fmt", OutputAudioFormatInfo.GetDisplayName(sw.Format)))
        {
            foreach (OutputAudioFormat fmt in OutputAudioFormatInfo.AllFormats)
            {
                if (ImGui.Selectable(OutputAudioFormatInfo.GetDisplayName(fmt), fmt == sw.Format))
                {
                    sw.Format = fmt;
                    sw.BitrateKbps = OutputAudioFormatInfo.GetDefaultBitrateKbps(fmt);
                    commitUndo = true;
                }
            }
            ImGui.EndCombo();
        }

        bool ts = sw.AppendTimestamp;
        if (ImGui.Checkbox("Date/Time##swts", ref ts))
        {
            sw.AppendTimestamp = ts;
            commitUndo = true;
        }
        ImGui.SameLine(0f, 10f);
        bool onlyConn = sw.OnlyConnectedStems;
        if (ImGui.Checkbox("Connected Only##swoc", ref onlyConn))
        {
            sw.OnlyConnectedStems = onlyConn;
            commitUndo = true;
        }
        ImGui.EndDisabled();

        DrawNodeSeparator(w);

        // 6 Synchronized Stem Lanes (Arm toggle, editable label, live connection status & peak meter)
        for (int s = 0; s < StemWriterModule.StemCount; s++)
        {
            ImGui.PushID(s + 900);
            ImGui.BeginDisabled(rec);
            bool armed = sw.IsStemArmed(s);
            if (ImGui.Checkbox($"##arm", ref armed))
            {
                sw.SetStemArmed(s, armed);
                commitUndo = true;
            }
            ImGui.SameLine(0f, 4f);

            string stemName = sw.GetStemName(s);
            ImGui.SetNextItemWidth(112f);
            if (ImGui.InputText("##sname", ref stemName, 32))
            {
                sw.SetStemName(s, stemName);
            }
            if (ImGui.IsItemDeactivatedAfterEdit()) commitUndo = true;
            ImGui.EndDisabled();

            ImGui.SameLine(0f, 6f);
            bool connected = sw.IsStemConnected(s);
            Vector4 dotCol = connected
                ? new Vector4(0.32f, 0.85f, 1.0f, 1.0f)
                : new Vector4(0.45f, 0.45f, 0.50f, 0.65f);
            ImGui.TextColored(dotCol, connected ? "IN" : "--");

            ImGui.SameLine(0f, 6f);
            var (pl, pr) = sw.GetStemPeaks(s);
            MeterWidgets.DrawStereoHorizontalMeter(pl, pr, 118f, 6f);
            ImGui.PopID();
        }

        DrawNodeSeparator(w);

        RenderParamSlider(sw, StemWriterModule.ParamGainDb, w, ref commitUndo);
        RenderParamCheckbox(sw, StemWriterModule.ParamSoftLimit, ref commitUndo);

        if (rec)
        {
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.82f, 0.18f, 0.18f, 1f));
            if (ImGui.Button($"STOP ({sw.ActiveRecordingStemCount} stems {FormatTime((float)sw.RecordedSeconds)})", new Vector2(188f, 0f)))
            {
                sw.StopLiveRecording();
                controller.SetStatus($"Saved {sw.LastWrittenPaths.Count} synchronized stems to {sw.OutputDirectory}");
            }
            ImGui.PopStyleColor();
        }
        else
        {
            if (ImGui.Button("REC ALL STEMS (Live)", new Vector2(188f, 0f)))
            {
                // Build exact connected input mask from current graph so live REC works even immediately after patching!
                bool[] mask = new bool[StemWriterModule.StemCount];
                foreach (PatchCable c in controller.Engine.Graph.Cables)
                {
                    if (c.TargetNodeId == sw.Id && (uint)c.TargetPortIndex < StemWriterModule.StemCount)
                    {
                        mask[c.TargetPortIndex] = true;
                    }
                }
                if (sw.StartLiveRecording(mask))
                {
                    controller.SetStatus($"Recording {sw.ActiveRecordingStemCount} synchronized stems -> {sw.OutputDirectory}");
                }
                else
                {
                    controller.SetStatus($"Stem REC failed: {sw.StatusError}");
                }
            }
        }

        ImGui.SameLine(0f, 6f);
        if (ImGui.Button("Offline Stems...", new Vector2(111f, 0f)))
        {
            controller.OfflineRenderTargetNodeId = sw.Id;
            controller.OpenOfflineRenderRequested = true;
        }

        if (!string.IsNullOrEmpty(sw.StatusError))
        {
            ImGui.TextColored(new Vector4(1f, 0.4f, 0.4f, 1f), Truncate(sw.StatusError, 42));
        }
    }

    private static void RenderStickyNote(StickyNoteModule note, ref bool commitUndo)
    {
        float w = note.WidthPx;

        // Compact studio color tag swatches + S/M/W card size buttons
        StickyNoteColor[] colors =
        [
            StickyNoteColor.Amber,
            StickyNoteColor.Teal,
            StickyNoteColor.Sage,
            StickyNoteColor.Violet,
            StickyNoteColor.Rose,
            StickyNoteColor.Slate,
        ];

        for (int i = 0; i < colors.Length; i++)
        {
            if (i > 0) ImGui.SameLine(0f, 3f);
            StickyNoteColor c = colors[i];
            var theme = PatchTheme.GetStickyNoteNodeColors(c);
            Vector4 swatch = PatchTheme.ToVec4(theme.TitleBar);
            bool selected = note.ColorTheme == c;

            ImGui.PushStyleColor(ImGuiCol.Button, swatch);
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, PatchTheme.ToVec4(theme.TitleBarHovered));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, PatchTheme.ToVec4(theme.TitleBarSelected));
            if (selected)
            {
                ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 1.5f);
            }
            if (ImGui.Button($"##snc{i}", new Vector2(16f, 16f)))
            {
                note.ColorTheme = c;
                commitUndo = true;
            }
            if (selected)
            {
                ImGui.PopStyleVar();
            }
            ImGui.PopStyleColor(3);
            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip(c.ToString());
            }
        }

        // Right-aligned S / M / W card size toggles
        float sizeStripW = 66f;
        float pad = MathF.Max(6f, w - (colors.Length * 19f) - sizeStripW);
        ImGui.SameLine(0f, pad);
        ReadOnlySpan<(string Label, StickyNoteSizePreset Preset)> sizes =
        [
            ("S", StickyNoteSizePreset.Compact),
            ("M", StickyNoteSizePreset.Medium),
            ("W", StickyNoteSizePreset.Wide),
        ];
        for (int i = 0; i < sizes.Length; i++)
        {
            if (i > 0) ImGui.SameLine(0f, 2f);
            bool active = note.SizePreset == sizes[i].Preset;
            if (active)
            {
                ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.35f, 0.56f, 0.78f, 0.9f));
            }
            if (ImGui.Button($"{sizes[i].Label}##snsz{i}", new Vector2(20f, 16f)))
            {
                note.SizePreset = sizes[i].Preset;
                commitUndo = true;
            }
            if (active) ImGui.PopStyleColor();
        }

        string text = note.NoteText;
        if (ImGui.InputTextMultiline("##note_body", ref text, StickyNoteModule.MaxTextLength, new Vector2(w, note.TextHeightPx)))
        {
            note.NoteText = text;
        }
        if (ImGui.IsItemDeactivatedAfterEdit())
        {
            commitUndo = true;
        }
    }

    private static void RenderSubPatch(SubPatchModule sub, AppController controller, ref bool commitUndo)
    {
        const float w = 255f;

        ImGui.TextDisabled($"{sub.InnerNodeCount} mods | {sub.InnerCableCount} cables");
        ImGui.SameLine(0f, 8f);
        if (ImGui.SmallButton("Unpack"))
        {
            int capturedId = sub.Id;
            controller.EnqueueMainThreadAction(() => controller.UnpackSubPatchNode(capturedId));
        }
        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("Expand all inner modules back onto the canvas and reconnect cables");
        }

        ImGui.SameLine(0f, 4f);
        bool editOpen = _subPatchMacroEditOpen.TryGetValue(sub.Id, out bool openFlag) && openFlag;
        if (editOpen) ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.24f, 0.54f, 0.68f, 0.95f));
        if (ImGui.SmallButton(editOpen ? "Done" : "Macros"))
        {
            _subPatchMacroEditOpen[sub.Id] = !editOpen;
            editOpen = !editOpen;
        }
        if (editOpen) ImGui.PopStyleColor();

        DrawNodeSeparator(w);

        // Render active Macro sliders (with double-click numeric input & right-click MIDI Learn)
        int shownMacros = 0;
        for (int m = 0; m < SubPatchModule.MacroCount; m++)
        {
            if (!sub.HasMacroBinding(m)) continue;
            shownMacros++;

            string label = sub.GetMacroDisplayLabel(m);
            float v = sub.GetParameter(m);
            ParameterDescriptor p = sub.Parameters[m];

            ImGui.SetNextItemWidth(w);
            if (ImGui.SliderFloat($"##spm{m}", ref v, 0f, 1f, $"{Truncate(label, 22)}: %.2f", ImGuiSliderFlags.NoInput))
            {
                sub.SetParameter(m, v);
            }
            bool openedPopup = ValueInputPopup.AttachToLastSlider(
                $"{sub.DisplayName} — {label}",
                v, 0f, 1f, 0.5f, ValueInputKind.Float, "",
                val => sub.SetParameter(m, val));
            if (!openedPopup && ImGui.IsItemDeactivatedAfterEdit())
            {
                commitUndo = true;
            }
            AttachSliderContextMenu(sub, m, p, ref commitUndo);
        }

        if (shownMacros == 0 && !editOpen)
        {
            ImGui.TextDisabled("No macros mapped. Click 'Macros'.");
        }

        if (!editOpen)
        {
            return;
        }

        DrawNodeSeparator(w);
        ImGui.TextDisabled("Macro Assignments:");

        IReadOnlyList<SubPatchMacroBinding> bindings = sub.MacroBindings;
        for (int i = 0; i < bindings.Count; i++)
        {
            SubPatchMacroBinding b = bindings[i];
            ImGui.PushID(i + 500);
            if (ImGui.SmallButton("x"))
            {
                sub.RemoveMacroBinding(b.MacroIndex, b.TargetNodeId, b.TargetParamKey);
                commitUndo = true;
            }
            ImGui.SameLine(0f, 4f);
            ImGui.TextUnformatted($"M{b.MacroIndex + 1}: {Truncate(b.Label, 26)}");
            ImGui.PopID();
        }

        // Picker to bind any inner module's parameter to Macro 1..8
        IReadOnlyList<PatchNode> innerNodes = sub.InnerGraph.Nodes;
        List<PatchNode> paramNodes = innerNodes.Where(n => n.Module.Parameters.Count > 0).ToList();
        if (paramNodes.Count == 0)
        {
            ImGui.TextDisabled("(No controllable inner modules)");
            return;
        }

        if (!_subPatchMacroPicker.TryGetValue(sub.Id, out var pick))
        {
            pick = (0, 0, 0);
        }
        int slot = Math.Clamp(pick.Slot, 0, SubPatchModule.MacroCount - 1);
        int nodeIdx = Math.Clamp(pick.InnerNodeIdx, 0, paramNodes.Count - 1);
        PatchNode chosenNode = paramNodes[nodeIdx];
        int paramIdx = Math.Clamp(pick.ParamIdx, 0, chosenNode.Module.Parameters.Count - 1);

        ImGui.SetNextItemWidth(62f);
        if (ImGui.BeginCombo("##sp_slot", $"M{slot + 1}"))
        {
            for (int s = 0; s < SubPatchModule.MacroCount; s++)
            {
                if (ImGui.Selectable($"M{s + 1}", s == slot)) slot = s;
            }
            ImGui.EndCombo();
        }

        ImGui.SameLine(0f, 4f);
        string nodePreview = string.IsNullOrWhiteSpace(chosenNode.CustomLabel)
            ? chosenNode.Module.DisplayName
            : chosenNode.CustomLabel;
        ImGui.SetNextItemWidth(w - 66f);
        if (ImGui.BeginCombo("##sp_mod", Truncate(nodePreview, 20)))
        {
            for (int i = 0; i < paramNodes.Count; i++)
            {
                string nm = string.IsNullOrWhiteSpace(paramNodes[i].CustomLabel)
                    ? $"{paramNodes[i].Module.DisplayName} #{paramNodes[i].Id}"
                    : paramNodes[i].CustomLabel!;
                if (ImGui.Selectable($"{nm}##spn{i}", i == nodeIdx))
                {
                    nodeIdx = i;
                    paramIdx = 0;
                    chosenNode = paramNodes[nodeIdx];
                }
            }
            ImGui.EndCombo();
        }

        ParameterDescriptor chosenParam = chosenNode.Module.Parameters[paramIdx];
        ImGui.SetNextItemWidth(w - 58f);
        if (ImGui.BeginCombo("##sp_prm", Truncate(chosenParam.Name, 22)))
        {
            for (int p = 0; p < chosenNode.Module.Parameters.Count; p++)
            {
                if (ImGui.Selectable($"{chosenNode.Module.Parameters[p].Name}##spp{p}", p == paramIdx))
                {
                    paramIdx = p;
                    chosenParam = chosenNode.Module.Parameters[paramIdx];
                }
            }
            ImGui.EndCombo();
        }

        ImGui.SameLine(0f, 4f);
        if (ImGui.Button("Bind", new Vector2(54f, 0f)))
        {
            string shortMod = Truncate(nodePreview, 12);
            sub.AddOrUpdateMacroBinding(new SubPatchMacroBinding(
                slot,
                chosenNode.Id,
                chosenParam.Key,
                chosenParam.Min,
                chosenParam.Max,
                $"{shortMod}: {chosenParam.Name}"));
            commitUndo = true;
        }

        _subPatchMacroPicker[sub.Id] = (slot, nodeIdx, paramIdx);
    }

    private static void RenderParamSlider(IAudioModule module, int paramIdx, float width, ref bool commitUndo)
    {
        ParameterDescriptor p = module.Parameters[paramIdx];
        float v = module.GetParameter(paramIdx);
        ImGuiSliderFlags flags = ImGuiSliderFlags.NoInput;
        if (p.Scale == ParameterScale.Logarithmic)
        {
            flags |= ImGuiSliderFlags.Logarithmic;
        }
        string unit = string.IsNullOrEmpty(p.Unit) ? "" : $" {p.Unit}";
        string fmt = MathF.Abs(p.Max - p.Min) >= 100f ? $"{p.Name}: %.0f{unit}" : $"{p.Name}: %.2f{unit}";

        ImGui.SetNextItemWidth(width);
        if (ImGui.SliderFloat($"##p{paramIdx}", ref v, p.Min, p.Max, fmt, flags))
        {
            module.SetParameter(paramIdx, v);
        }
        bool openedPopup = ValueInputPopup.AttachToLastSlider(
            $"{module.DisplayName} — {p.Name}",
            v,
            p.Min,
            p.Max,
            p.Default,
            ValueInputKind.Float,
            p.Unit,
            val => module.SetParameter(paramIdx, val));
        if (!openedPopup && ImGui.IsItemDeactivatedAfterEdit())
        {
            commitUndo = true;
        }
        AttachSliderContextMenu(module, paramIdx, p, ref commitUndo);
    }

    private static void AttachSliderContextMenu(IAudioModule module, int paramIdx, ParameterDescriptor p, ref bool commitUndo)
    {
        AppController? controller = _activeRenderController;
        if (controller is null) return;

        if (!ImGui.BeginPopupContextItem($"##sctx{paramIdx}"))
        {
            return;
        }

        ImGui.TextDisabled($"{module.DisplayName} — {p.Name}");
        ImGui.Separator();

        if (ImGui.MenuItem($"Reset to Default ({p.Default:0.##})"))
        {
            module.SetParameter(paramIdx, p.Default);
            commitUndo = true;
        }

        int? boundCc = controller.MidiLearnMap.GetBoundCc(module.Id, paramIdx);
        string learnLabel = boundCc.HasValue
            ? $"Re-Learn MIDI CC (Currently CC #{boundCc.Value})"
            : "MIDI Learn (Twist USB Knob)";
        if (ImGui.MenuItem(learnLabel))
        {
            string label = $"{module.DisplayName}: {p.Name}";
            controller.MidiLearnMap.ArmLearn(module.Id, paramIdx, label, (cc, lbl) =>
            {
                controller.EnqueueMainThreadAction(() => controller.SetStatus($"MIDI Learned CC #{cc} -> {lbl}"));
            });
            controller.SetStatus($"MIDI Learn armed for {label} — twist any USB MIDI CC knob...");
        }
        if (boundCc.HasValue && ImGui.MenuItem($"Clear MIDI CC #{boundCc.Value}"))
        {
            controller.MidiLearnMap.UnbindParameter(module.Id, paramIdx);
            controller.SetStatus($"Cleared MIDI CC #{boundCc.Value} from {p.Name}");
        }

        if (module is not XyMacroControllerModule)
        {
            List<XyMacroControllerModule> xyNodes = controller.Engine.Graph.Nodes
                .Select(n => n.Module)
                .OfType<XyMacroControllerModule>()
                .ToList();

            if (xyNodes.Count > 0 && ImGui.BeginMenu("Map to XY Pad / Macro"))
            {
                foreach (XyMacroControllerModule xy in xyNodes)
                {
                    if (ImGui.BeginMenu($"{xy.DisplayName} (#{xy.Id})"))
                    {
                        for (int s = 0; s < XyMacroControllerModule.SourceCount; s++)
                        {
                            MacroSourceSlot slot = (MacroSourceSlot)s;
                            if (ImGui.MenuItem($"{XyMacroControllerModule.SourceNames[s]} ({p.Min:0.##} -> {p.Max:0.##})"))
                            {
                                xy.AddOrUpdateMapping(slot, module.Id, p.Key, p.Min, p.Max);
                                controller.SetStatus($"Mapped {XyMacroControllerModule.SourceNames[s]} -> {module.DisplayName}: {p.Name}");
                                commitUndo = true;
                            }
                        }
                        ImGui.EndMenu();
                    }
                }
                ImGui.EndMenu();
            }
        }

        ImGui.EndPopup();
    }

    private static void RenderParamCheckbox(IAudioModule module, int paramIdx, ref bool commitUndo)
    {
        ParameterDescriptor p = module.Parameters[paramIdx];
        bool v = module.GetParameter(paramIdx) >= 0.5f;
        if (ImGui.Checkbox($"{p.Name}##p{paramIdx}", ref v))
        {
            module.SetParameter(paramIdx, v ? 1f : 0f);
            commitUndo = true;
        }
    }

    private static void RenderParamEnum(IAudioModule module, int paramIdx, float width, ref bool commitUndo)
    {
        ParameterDescriptor p = module.Parameters[paramIdx];
        string[] labels = p.EnumLabels ?? [];
        int idx = Math.Clamp((int)MathF.Round(module.GetParameter(paramIdx)), 0, Math.Max(0, labels.Length - 1));
        string preview = idx < labels.Length ? labels[idx] : idx.ToString();

        ImGui.SetNextItemWidth(width);
        if (ImGui.BeginCombo($"##p{paramIdx}", $"{p.Name}: {preview}"))
        {
            for (int i = 0; i < labels.Length; i++)
            {
                if (ImGui.Selectable(labels[i], i == idx))
                {
                    module.SetParameter(paramIdx, i);
                    commitUndo = true;
                }
            }
            ImGui.EndCombo();
        }
    }

    /// <summary>
    /// Draws a horizontal separator strictly bounded to a node's local width <paramref name="width"/>.
    /// Avoids ImGui.Separator(), which spans the entire patchbay canvas WorkRect when called inside an ImPatch node.
    /// </summary>
    private static void DrawNodeSeparator(float width)
    {
        Vector2 pos = ImGui.GetCursorScreenPos();
        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        uint col = ImGui.GetColorU32(ImGuiCol.Separator);
        float y = MathF.Floor(pos.Y + 2.5f) + 0.5f;
        dl.AddLine(new Vector2(pos.X, y), new Vector2(pos.X + width, y), col, 1f);
        ImGui.Dummy(new Vector2(width, 5f));
    }

    private static string FormatTime(float seconds)
    {
        int total = Math.Max(0, (int)seconds);
        int mins = total / 60;
        int secs = total % 60;
        return $"{mins:00}:{secs:00}";
    }

    private static string Truncate(string text, int maxLen) =>
        text.Length <= maxLen ? text : string.Concat(text.AsSpan(0, maxLen - 3), "...");
}
