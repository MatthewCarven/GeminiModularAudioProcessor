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
    private MidiIn? _globalCcMidi;
    private int _globalCcDeviceIndex = -1;
    private string _globalCcDeviceName = "None (Use Keyboard MIDI)";

    /// <summary>
    /// Fires on any incoming MIDI Control Change (CC 0..127, Value 0..127) from either a connected
    /// Keyboard/MIDI CV node OR the global MIDI CC controller device. Powers live MIDI Learn!
    /// </summary>
    public event Action<int, int>? ControlChangeReceived;

    public int GlobalCcDeviceIndex => _globalCcDeviceIndex;
    public string GlobalCcDeviceName => _globalCcDeviceName;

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

    public bool ConnectGlobalCcDevice(int deviceIndex, out string? error)
    {
        DisconnectGlobalCcDevice();
        error = null;

        if (deviceIndex < 0)
        {
            _globalCcDeviceIndex = -1;
            _globalCcDeviceName = "None (Use Keyboard MIDI)";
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
                error = "Selected MIDI CC device is no longer connected.";
                return false;
            }

            string name = MidiIn.DeviceInfo(deviceIndex).ProductName;
            var midiIn = new MidiIn(deviceIndex);
            midiIn.MessageReceived += (_, e) =>
            {
                if (e.MidiEvent is ControlChangeEvent cc)
                {
                    ControlChangeReceived?.Invoke((int)cc.Controller, cc.ControllerValue);
                }
            };
            midiIn.Start();

            _globalCcMidi = midiIn;
            _globalCcDeviceIndex = deviceIndex;
            _globalCcDeviceName = name;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            _globalCcDeviceIndex = -1;
            _globalCcDeviceName = "None (Use Keyboard MIDI)";
            return false;
        }
    }

    public void DisconnectGlobalCcDevice()
    {
        if (!OperatingSystem.IsWindows())
        {
            _globalCcMidi = null;
            return;
        }

        if (_globalCcMidi is not null)
        {
            try { _globalCcMidi.Stop(); } catch { }
            try { _globalCcMidi.Dispose(); } catch { }
            _globalCcMidi = null;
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

    private void HandleMidiEvent(KeyboardCvModule target, MidiEvent midiEvent)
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

            case ControlChangeEvent cc:
                if (cc.Controller == MidiController.Modulation)
                {
                    target.ModWheelValue = cc.ControllerValue / 127f;
                }
                else if ((int)cc.Controller == 123) // All Notes Off
                {
                    target.AllNotesOff();
                }
                ControlChangeReceived?.Invoke((int)cc.Controller, cc.ControllerValue);
                break;
        }
    }

    public void Dispose()
    {
        DisconnectAll();
        DisconnectGlobalCcDevice();
    }
}
