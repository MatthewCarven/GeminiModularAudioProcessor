using NAudio.CoreAudioApi;

namespace ModularAudioRouter.Audio.Windows;

public sealed record AudioDeviceInfo(
    string Id,
    string FriendlyName,
    bool IsDefault,
    bool IsRender);

public static class WasapiDeviceEnumerator
{
    public static IReadOnlyList<AudioDeviceInfo> GetRenderDevices() =>
        OperatingSystem.IsWindows() ? Enumerate(DataFlow.Render) : [];

    public static IReadOnlyList<AudioDeviceInfo> GetCaptureDevices() =>
        OperatingSystem.IsWindows() ? Enumerate(DataFlow.Capture) : [];

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static MMDevice? ResolveDevice(DataFlow flow, string? deviceId)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            if (!string.IsNullOrWhiteSpace(deviceId))
            {
                try
                {
                    MMDevice specific = enumerator.GetDevice(deviceId);
                    if (specific.State == DeviceState.Active)
                    {
                        return specific;
                    }
                    specific.Dispose();
                }
                catch
                {
                    // Fall back to default device
                }
            }

            if (enumerator.HasDefaultAudioEndpoint(flow, Role.Multimedia))
            {
                return enumerator.GetDefaultAudioEndpoint(flow, Role.Multimedia);
            }
        }
        catch
        {
            // No audio service or headless environment
        }

        return null;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static MMDevice? ResolveExactDevice(DataFlow flow, string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return null;
        }

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            MMDevice specific = enumerator.GetDevice(deviceId);
            if (specific.State == DeviceState.Active && specific.DataFlow == flow)
            {
                return specific;
            }
            specific.Dispose();
        }
        catch
        {
            // Device unplugged or unavailable
        }

        return null;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static IReadOnlyList<AudioDeviceInfo> Enumerate(DataFlow flow)
    {
        var list = new List<AudioDeviceInfo>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string? defaultId = null;
            if (enumerator.HasDefaultAudioEndpoint(flow, Role.Multimedia))
            {
                using MMDevice def = enumerator.GetDefaultAudioEndpoint(flow, Role.Multimedia);
                defaultId = def.ID;
            }

            MMDeviceCollection devices = enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active);
            foreach (MMDevice dev in devices)
            {
                try
                {
                    string id = dev.ID;
                    string name = dev.FriendlyName;
                    list.Add(new AudioDeviceInfo(id, name, id == defaultId, flow == DataFlow.Render));
                }
                catch
                {
                    // Skip broken endpoints
                }
                finally
                {
                    dev.Dispose();
                }
            }
        }
        catch
        {
            // Gracefully return empty list if Windows Audio service unavailable
        }

        return list;
    }
}
