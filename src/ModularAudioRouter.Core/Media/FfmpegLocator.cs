using System.Diagnostics;

namespace ModularAudioRouter.Core.Media;

public static class FfmpegLocator
{
    private static string? _customDirectoryOrBinary;

    public static string? CustomPath
    {
        get => Volatile.Read(ref _customDirectoryOrBinary);
        set => Volatile.Write(ref _customDirectoryOrBinary, string.IsNullOrWhiteSpace(value) ? null : value.Trim());
    }

    public static string ResolveFfmpegExecutable() => ResolveExecutable("ffmpeg");
    public static string ResolveFfprobeExecutable() => ResolveExecutable("ffprobe");

    private static string ResolveExecutable(string baseName)
    {
        string exeName = OperatingSystem.IsWindows() ? $"{baseName}.exe" : baseName;
        string? custom = CustomPath;

        if (!string.IsNullOrWhiteSpace(custom))
        {
            if (Directory.Exists(custom))
            {
                string candidate = Path.Combine(custom, exeName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            else if (File.Exists(custom))
            {
                if (Path.GetFileNameWithoutExtension(custom).Equals(baseName, StringComparison.OrdinalIgnoreCase))
                {
                    return custom;
                }

                string? dir = Path.GetDirectoryName(custom);
                if (!string.IsNullOrEmpty(dir))
                {
                    string sibling = Path.Combine(dir, exeName);
                    if (File.Exists(sibling))
                    {
                        return sibling;
                    }
                }
            }
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (string entry in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    string candidate = Path.Combine(entry, exeName);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
                catch
                {
                    // Ignore malformed PATH entries
                }
            }
        }

        return exeName;
    }

    public static bool TryValidate(out string versionLine, out string? error)
    {
        try
        {
            string exe = ResolveFfmpegExecutable();
            using var proc = new Process();
            proc.StartInfo = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            proc.StartInfo.ArgumentList.Add("-version");

            if (!proc.Start())
            {
                versionLine = string.Empty;
                error = $"Failed to launch {exe}.";
                return false;
            }

            string firstLine = proc.StandardOutput.ReadLine() ?? string.Empty;
            proc.WaitForExit(4000);
            if (proc.ExitCode != 0)
            {
                versionLine = string.Empty;
                error = $"ffmpeg exited with code {proc.ExitCode}.";
                return false;
            }

            versionLine = firstLine;
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            versionLine = string.Empty;
            error = ex.Message;
            return false;
        }
    }
}
