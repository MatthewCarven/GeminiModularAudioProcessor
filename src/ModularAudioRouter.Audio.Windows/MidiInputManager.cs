using ModularAudioRouter.Core.Modules;
using NAudio.Midi;

namespace ModularAudioRouter.Audio.Windows;

public sealed record MidiDeviceInfo(int DeviceIndex, string ProductName);

/// <summary>
/// Manages Windows USB MIDI input devices via NAudio.Midi 3.3.0 and forwards
/// Note On/Off, Velocity, Pitch Bend, and CC1 Mod Wheel messages to KeyboardCvModule nodes.
/// </summary>
public sealed class MidiInputManager : IDisposable
{
    private readonly Dictionary<int, (MidiIn Midi, KeyboardCvModule Target)> _sessions = [];

    public static IReadOnlyList<MidiDeviceInfo> GetMidiInputDevices()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        var list = new List<MidiDeviceInfo>();
        try
        {
            int count = MidiIn.NumberOfDevices;
            for (int i = 0; i < count; i++)
            {
                try
                {
                    MidiInCapabilities caps = MidiIn.DeviceInfo(i);
                    list.Add(new MidiDeviceInfo(i, caps.ProductName));
                }
                catch
                {
                    // Skip broken MIDI endpoints
                }
            }
        }
        catch
        {
            // Gracefully return empty if MIDI subsystem unavailable
        }

        return list;
    }

    public bool Connect(KeyboardCvModule target, int deviceIndex, out string? error)
    {
        Disconnect(target.Id);
        error = null;

        if (deviceIndex < 0)
        {
            target.MidiDeviceIndex = -1;
            target.MidiDeviceName = "None (Mouse / QWERTY)";
            return true;
        }

        if (!OperatingSystem.IsWindows())
        {
            error = "MIDI input requires Windows.";
            return false;
        }

        try
        {
            if (deviceIndex >= MidiIn.NumberOfDevices)
            {
                error = "Selected MIDI device is no longer connected.";
                return false;
            }

            string name = MidiIn.DeviceInfo(deviceIndex).ProductName;
            var midiIn = new MidiIn(deviceIndex);
            midiIn.MessageReceived += (_, e) =>
            {
                if (e.MidiEvent is not null) HandleMidiEvent(target, e.MidiEvent);
            };
            midiIn.Start();

            target.MidiDeviceIndex = deviceIndex;
            target.MidiDeviceName = name;
            _sessions[target.Id] = (midiIn, target);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            target.MidiDeviceIndex = -1;
            target.MidiDeviceName = "None (Mouse / QWERTY)";
            return false;
        }
    }

    public void Disconnect(int nodeId)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        if (_sessions.Remove(nodeId, out var session))
        {
            try { session.Midi.Stop(); } catch { }
            try { session.Midi.Dispose(); } catch { }
            session.Target.AllNotesOff();
        }
    }

    public void DisconnectAll()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        foreach (var session in _sessions.Values)
        {
            try { session.Midi.Stop(); } catch { }
            try { session.Midi.Dispose(); } catch { }
            session.Target.AllNotesOff();
        }
        _sessions.Clear();
    }

    private static void HandleMidiEvent(KeyboardCvModule target, MidiEvent midiEvent)
    {
        switch (midiEvent)
        {
            case NoteOnEvent noteOn:
                if (noteOn.Velocity > 0)
                {
                    target.NoteOn(noteOn.NoteNumber, noteOn.Velocity / 127f);
                }
                else
                {
                    target.NoteOff(noteOn.NoteNumber);
                }
                break;

            case NoteEvent noteOff when noteOff.CommandCode == MidiCommandCode.NoteOff:
                target.NoteOff(noteOff.NoteNumber);
                break;

            case PitchWheelChangeEvent bend:
                // 0..16383 centered at 8192 -> [-1, +1]
                target.SetPitchBend((bend.Pitch - 8192) / 8192f);
                break;

            case ControlChangeEvent cc when cc.Controller == MidiController.Modulation:
                target.ModWheelValue = cc.ControllerValue / 127f;
                break;

            case ControlChangeEvent cc when (int)cc.Controller == 123: // All Notes Off
                target.AllNotesOff();
                break;
        }
    }

    public void Dispose() => DisconnectAll();
}
