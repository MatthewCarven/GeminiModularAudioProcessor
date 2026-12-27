using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Modules;
using NAudio.Midi;

namespace ModularAudioRouter.Audio.Windows;

/// <summary>
/// Manages Windows USB &amp; Virtual MIDI Output devices (e.g. hardware synths, loopMIDI, Microsoft GS Wavetable Synth)
/// via NAudio.Midi 3.3.0, draining lock-free <see cref="MidiOutModule"/> queues on a single lightweight pump thread.
/// </summary>
public sealed class MidiOutputManager : IDisposable
{
    private readonly object _lock = new();
    private readonly Dictionary<int, (MidiOut Midi, MidiOutModule Source)> _sessions = [];
    private CancellationTokenSource? _pumpCts;
    private Thread? _pumpThread;
    private volatile bool _disposed;

    public static IReadOnlyList<MidiDeviceInfo> GetMidiOutputDevices()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        var list = new List<MidiDeviceInfo>();
        try
        {
            int count = MidiOut.NumberOfDevices;
            for (int i = 0; i < count; i++)
            {
                try
                {
                    MidiOutCapabilities caps = MidiOut.DeviceInfo(i);
                    list.Add(new MidiDeviceInfo(i, caps.ProductName));
                }
                catch
                {
                    // Skip broken endpoints
                }
            }
        }
        catch
        {
            // Gracefully return empty if WinMM MIDI subsystem unavailable
        }

        return list;
    }

    public bool Connect(MidiOutModule source, int deviceIndex, out string? error)
    {
        Disconnect(source.Id);
        error = null;
        source.StatusError = null;

        if (deviceIndex < 0)
        {
            source.MidiDeviceIndex = -1;
            source.MidiDeviceName = "None (Disconnected)";
            return true;
        }

        if (!OperatingSystem.IsWindows())
        {
            error = "MIDI output requires Windows.";
            source.StatusError = error;
            return false;
        }

        try
        {
            if (deviceIndex >= MidiOut.NumberOfDevices)
            {
                error = "Selected MIDI Out device is no longer connected.";
                source.StatusError = error;
                return false;
            }

            string name = MidiOut.DeviceInfo(deviceIndex).ProductName;
            var midiOut = new MidiOut(deviceIndex);

            lock (_lock)
            {
                if (_disposed)
                {
                    midiOut.Dispose();
                    return false;
                }

                _sessions[source.Id] = (midiOut, source);
                EnsurePumpRunningLocked();
            }

            source.MidiDeviceIndex = deviceIndex;
            source.MidiDeviceName = name;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            source.StatusError = error;
            source.MidiDeviceIndex = -1;
            source.MidiDeviceName = "None (Disconnected)";
            return false;
        }
    }

    public void ReconcileGraph(PatchGraph graph, bool hardwareAudioEnabled)
    {
        DisconnectAll();
        if (!hardwareAudioEnabled || !OperatingSystem.IsWindows())
        {
            return;
        }

        IReadOnlyList<MidiDeviceInfo> devices = GetMidiOutputDevices();
        if (devices.Count == 0)
        {
            return;
        }

        foreach (PatchNode node in graph.Nodes)
        {
            if (node.Module is not MidiOutModule midiOut) continue;
            string wanted = midiOut.MidiDeviceName;
            if (string.IsNullOrWhiteSpace(wanted) || wanted.StartsWith("None", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            MidiDeviceInfo? match = devices.FirstOrDefault(d =>
                string.Equals(d.ProductName, wanted, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                Connect(midiOut, match.DeviceIndex, out _);
            }
        }
    }

    public void Disconnect(int nodeId)
    {
        if (!OperatingSystem.IsWindows()) return;

        MidiOut? toDispose = null;
        MidiOutModule? src = null;
        lock (_lock)
        {
            if (_sessions.Remove(nodeId, out var session))
            {
                toDispose = session.Midi;
                src = session.Source;
            }
        }

        if (src is not null)
        {
            src.MidiDeviceIndex = -1;
        }

        if (toDispose is not null)
        {
            try { toDispose.Reset(); } catch { }
            try { toDispose.Dispose(); } catch { }
        }
    }

    public void DisconnectAll()
    {
        if (!OperatingSystem.IsWindows()) return;

        List<(MidiOut Midi, MidiOutModule Source)> list;
        lock (_lock)
        {
            list = [.. _sessions.Values];
            _sessions.Clear();
        }

        foreach (var (midi, src) in list)
        {
            src.MidiDeviceIndex = -1;
            try { midi.Reset(); } catch { }
            try { midi.Dispose(); } catch { }
        }
    }

    private void EnsurePumpRunningLocked()
    {
        if (_pumpThread is { IsAlive: true }) return;
        _pumpCts = new CancellationTokenSource();
        CancellationToken ct = _pumpCts.Token;
        _pumpThread = new Thread(() => PumpLoop(ct))
        {
            Name = "MidiOutPump",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
        };
        _pumpThread.Start();
    }

    private void PumpLoop(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return;

        var snapshot = new List<(MidiOut Midi, MidiOutModule Source)>(8);
        while (!ct.IsCancellationRequested)
        {
            snapshot.Clear();
            lock (_lock)
            {
                foreach (var entry in _sessions.Values)
                {
                    snapshot.Add(entry);
                }
            }

            bool sentAny = false;
            for (int i = 0; i < snapshot.Count; i++)
            {
                var (midi, src) = snapshot[i];
                while (src.TryDequeueMessage(out int rawMsg))
                {
                    sentAny = true;
                    try
                    {
                        midi.Send(rawMsg);
                    }
                    catch (Exception ex)
                    {
                        src.StatusError = ex.Message;
                        break;
                    }
                }
            }

            Thread.Sleep(sentAny ? 1 : 2);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        CancellationTokenSource? cts;
        Thread? thread;
        lock (_lock)
        {
            cts = _pumpCts;
            _pumpCts = null;
            thread = _pumpThread;
            _pumpThread = null;
        }

        try { cts?.Cancel(); } catch { }
        if (thread is not null && thread.IsAlive && thread != Thread.CurrentThread)
        {
            thread.Join(500);
        }
        cts?.Dispose();
        DisconnectAll();
    }
}
