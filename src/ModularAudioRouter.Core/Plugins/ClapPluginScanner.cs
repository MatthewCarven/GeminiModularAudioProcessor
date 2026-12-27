using System.Runtime.InteropServices;
using System.Text;

namespace ModularAudioRouter.Core.Plugins;

/// <summary>
/// Discovers installed 64-bit CLAP (<c>.clap</c>) audio plugins across standard Windows/OS search paths
/// (<c>%COMMONPROGRAMFILES%\CLAP</c>, <c>%LOCALAPPDATA%\Programs\Common\CLAP</c>, and <c>CLAP_PATH</c>)
/// and probes their <c>clap_entry</c> plugin factory metadata safely.
/// </summary>
public static unsafe class ClapPluginScanner
{
    public static IReadOnlyList<string> GetStandardSearchDirectories()
    {
        var dirs = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            string trimmed = path.Trim();
            if (Directory.Exists(trimmed) && seen.Add(trimmed))
            {
                dirs.Add(trimmed);
            }
        }

        if (OperatingSystem.IsWindows())
        {
            string? commonProgramFiles = Environment.GetEnvironmentVariable("CommonProgramFiles");
            if (!string.IsNullOrWhiteSpace(commonProgramFiles))
            {
                TryAdd(Path.Combine(commonProgramFiles, "CLAP"));
            }

            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                TryAdd(Path.Combine(localAppData, "Programs", "Common", "CLAP"));
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(home)) TryAdd(Path.Combine(home, ".clap"));
            TryAdd("/usr/lib/clap");
        }

        string? envClapPath = Environment.GetEnvironmentVariable("CLAP_PATH");
        if (!string.IsNullOrWhiteSpace(envClapPath))
        {
            foreach (string seg in envClapPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                TryAdd(seg);
            }
        }

        return dirs;
    }

    public static IReadOnlyList<ClapPluginDescriptorInfo> ScanInstalledPlugins()
    {
        var catalog = new List<ClapPluginDescriptorInfo>();
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string dir in GetStandardSearchDirectories())
        {
            try
            {
                foreach (string file in Directory.EnumerateFiles(dir, "*.clap", SearchOption.AllDirectories))
                {
                    if (!seenFiles.Add(file)) continue;
                    ProbeFile(file, catalog);
                }
            }
            catch
            {
                // Ignore inaccessible system folders
            }
        }

        catalog.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return catalog;
    }

    public static IReadOnlyList<ClapPluginDescriptorInfo> ProbeFile(string clapFilePath)
    {
        var list = new List<ClapPluginDescriptorInfo>();
        ProbeFile(clapFilePath, list);
        return list;
    }

    private static void ProbeFile(string clapFilePath, List<ClapPluginDescriptorInfo> results)
    {
        if (!File.Exists(clapFilePath)) return;

        using ClapLibraryHandle? lib = ClapLibraryPool.Acquire(clapFilePath, out _);
        if (lib is null || lib.Factory == null) return;

        ClapAbi.ClapPluginFactory* factory = lib.Factory;
        if (factory->GetPluginCount == null || factory->GetPluginDescriptor == null) return;

        uint count = factory->GetPluginCount(factory);
        for (uint i = 0; i < count; i++)
        {
            ClapAbi.ClapPluginDescriptor* desc = factory->GetPluginDescriptor(factory, i);
            if (desc == null) continue;

            string id = ReadUtf8(desc->Id);
            string name = ReadUtf8(desc->Name);
            if (string.IsNullOrWhiteSpace(id)) continue;
            if (string.IsNullOrWhiteSpace(name)) name = id;

            string vendor = ReadUtf8(desc->Vendor);
            string version = ReadUtf8(desc->Version);
            string description = ReadUtf8(desc->Description);
            bool isInstrument = HasFeature(desc->Features, "instrument");

            results.Add(new ClapPluginDescriptorInfo(
                clapFilePath,
                id,
                name,
                vendor,
                version,
                description,
                isInstrument));
        }
    }

    internal static string ReadUtf8(byte* ptr)
    {
        if (ptr == null) return string.Empty;
        return Marshal.PtrToStringUTF8((nint)ptr) ?? string.Empty;
    }

    internal static string ReadFixedUtf8(byte* ptr, int maxLen)
    {
        if (ptr == null || maxLen <= 0) return string.Empty;
        int len = 0;
        while (len < maxLen && ptr[len] != 0) len++;
        return len == 0 ? string.Empty : Encoding.UTF8.GetString(new ReadOnlySpan<byte>(ptr, len));
    }

    private static bool HasFeature(byte** features, string target)
    {
        if (features == null) return false;
        for (int i = 0; i < 64 && features[i] != null; i++)
        {
            string feat = ReadUtf8(features[i]);
            if (string.Equals(feat, target, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
