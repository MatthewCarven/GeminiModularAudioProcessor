using System.Runtime.InteropServices;
using System.Text;
using Hexa.NET.SDL3;
using SDLWindow = Hexa.NET.SDL3.SDLWindow;

namespace ModularAudioRouter.App.Platform;

public static class NativeFileDialog
{
    private const int OfnOverwritePrompt = 0x00000002;
    private const int OfnNoChangeDir = 0x00000008;
    private const int OfnAllowMultiSelect = 0x00000200;
    private const int OfnPathMustExist = 0x00000800;
    private const int OfnFileMustExist = 0x00001000;
    private const int OfnExplorer = 0x00080000;

    private static nint _ownerSdlWindow;

    // Pinned static delegate so GC never collects the native callback passed to SDL_ShowOpenFolderDialog
    private static readonly unsafe SDLDialogFileCallback FolderDialogCallback = OnSdlFolderDialogComplete;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OpenFileName
    {
        public int lStructSize;
        public nint hwndOwner;
        public nint hInstance;
        public string? lpstrFilter;
        public string? lpstrCustomFilter;
        public int nMaxCustFilter;
        public int nFilterIndex;
        public nint lpstrFile;
        public int nMaxFile;
        public nint lpstrFileTitle;
        public int nMaxFileTitle;
        public string? lpstrInitialDir;
        public string? lpstrTitle;
        public int Flags;
        public short nFileOffset;
        public short nFileExtension;
        public string? lpstrDefExt;
        public nint lCustData;
        public nint lpfnHook;
        public string? lpTemplateName;
        public nint pvReserved;
        public int dwReserved;
        public int FlagsEx;
    }

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetOpenFileNameW(ref OpenFileName ofn);

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetSaveFileNameW(ref OpenFileName ofn);

    [DllImport("user32.dll")]
    private static extern nint GetActiveWindow();

    public static void SetOwnerWindow(nint sdlWindowPtr)
    {
        Volatile.Write(ref _ownerSdlWindow, sdlWindowPtr);
    }

    public static string? OpenFile(string title, string filter, string? initialDirectory = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        const int maxChars = 4096;
        nint fileBuffer = Marshal.AllocHGlobal(maxChars * sizeof(char));
        try
        {
            Marshal.WriteInt16(fileBuffer, 0);
            var ofn = new OpenFileName
            {
                lStructSize = Marshal.SizeOf<OpenFileName>(),
                hwndOwner = GetActiveWindow(),
                lpstrFilter = filter,
                lpstrFile = fileBuffer,
                nMaxFile = maxChars,
                lpstrInitialDir = Directory.Exists(initialDirectory) ? initialDirectory : null,
                lpstrTitle = title,
                Flags = OfnExplorer | OfnFileMustExist | OfnPathMustExist | OfnNoChangeDir,
            };

            return GetOpenFileNameW(ref ofn) ? Marshal.PtrToStringUni(fileBuffer) : null;
        }
        finally
        {
            Marshal.FreeHGlobal(fileBuffer);
        }
    }

    public static string? SaveFile(string title, string filter, string defaultExtension, string? defaultFileName = null, string? initialDirectory = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        const int maxChars = 4096;
        nint fileBuffer = Marshal.AllocHGlobal(maxChars * sizeof(char));
        try
        {
            unsafe
            {
                new Span<byte>((void*)fileBuffer, maxChars * sizeof(char)).Clear();
            }

            if (!string.IsNullOrWhiteSpace(defaultFileName))
            {
                string safeName = defaultFileName.Length >= maxChars ? defaultFileName[..(maxChars - 1)] : defaultFileName;
                char[] chars = safeName.ToCharArray();
                Marshal.Copy(chars, 0, fileBuffer, chars.Length);
            }

            var ofn = new OpenFileName
            {
                lStructSize = Marshal.SizeOf<OpenFileName>(),
                hwndOwner = GetActiveWindow(),
                lpstrFilter = filter,
                lpstrFile = fileBuffer,
                nMaxFile = maxChars,
                lpstrInitialDir = Directory.Exists(initialDirectory) ? initialDirectory : null,
                lpstrTitle = title,
                lpstrDefExt = defaultExtension.TrimStart('.'),
                Flags = OfnExplorer | OfnPathMustExist | OfnOverwritePrompt | OfnNoChangeDir,
            };

            return GetSaveFileNameW(ref ofn) ? Marshal.PtrToStringUni(fileBuffer) : null;
        }
        finally
        {
            Marshal.FreeHGlobal(fileBuffer);
        }
    }

    public static IReadOnlyList<string> OpenMultipleFiles(string title, string filter, string? initialDirectory = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        const int maxChars = 65536;
        nint fileBuffer = Marshal.AllocHGlobal(maxChars * sizeof(char));
        try
        {
            unsafe
            {
                new Span<byte>((void*)fileBuffer, maxChars * sizeof(char)).Clear();
            }

            var ofn = new OpenFileName
            {
                lStructSize = Marshal.SizeOf<OpenFileName>(),
                hwndOwner = GetActiveWindow(),
                lpstrFilter = filter,
                lpstrFile = fileBuffer,
                nMaxFile = maxChars,
                lpstrInitialDir = Directory.Exists(initialDirectory) ? initialDirectory : null,
                lpstrTitle = title,
                Flags = OfnExplorer | OfnAllowMultiSelect | OfnFileMustExist | OfnPathMustExist | OfnNoChangeDir,
            };

            if (!GetOpenFileNameW(ref ofn))
            {
                return [];
            }

            // OFN_EXPLORER multi-select format:
            // Single selection -> "C:\dir\file.mp3\0\0"
            // Multi selection  -> "C:\dir\0file1.mp3\0file2.mp3\0\0"
            var parts = new List<string>();
            int offset = 0;
            while (offset < maxChars)
            {
                string? s = Marshal.PtrToStringUni(fileBuffer + offset * sizeof(char));
                if (string.IsNullOrEmpty(s))
                {
                    break;
                }
                parts.Add(s);
                offset += s.Length + 1;
            }

            if (parts.Count == 0) return [];
            if (parts.Count == 1) return parts;

            string dir = parts[0];
            var result = new List<string>(parts.Count - 1);
            for (int i = 1; i < parts.Count; i++)
            {
                result.Add(Path.Combine(dir, parts[i]));
            }
            return result;
        }
        finally
        {
            Marshal.FreeHGlobal(fileBuffer);
        }
    }

    /// <summary>
    /// Opens the modern non-blocking native Windows Explorer folder picker via SDL3.
    /// Never blocks the OpenGL render loop or deadlocks on MTA threads!
    /// Invokes <paramref name="onFolderSelected"/> with the chosen directory path (or null if canceled).
    /// </summary>
    public static unsafe void OpenFolderAsync(Action<string?> onFolderSelected, string? defaultLocation = null)
    {
        ArgumentNullException.ThrowIfNull(onFolderSelected);
        if (!OperatingSystem.IsWindows())
        {
            onFolderSelected(null);
            return;
        }

        GCHandle handle = GCHandle.Alloc(onFolderSelected);
        nint ownerPtr = Volatile.Read(ref _ownerSdlWindow);
        SDLWindowPtr windowPtr = ownerPtr != nint.Zero
            ? new SDLWindowPtr((SDLWindow*)ownerPtr)
            : default;

        byte[]? defaultBytes = !string.IsNullOrWhiteSpace(defaultLocation) && Directory.Exists(defaultLocation)
            ? Encoding.UTF8.GetBytes(defaultLocation + "\0")
            : null;

        try
        {
            if (defaultBytes is not null)
            {
                fixed (byte* locPtr = defaultBytes)
                {
                    SDL.ShowOpenFolderDialog(FolderDialogCallback, (void*)GCHandle.ToIntPtr(handle), windowPtr, locPtr, false);
                }
            }
            else
            {
                SDL.ShowOpenFolderDialog(FolderDialogCallback, (void*)GCHandle.ToIntPtr(handle), windowPtr, (byte*)null, false);
            }
        }
        catch
        {
            if (handle.IsAllocated) handle.Free();
            onFolderSelected(null);
        }
    }

    private static unsafe void OnSdlFolderDialogComplete(void* userdata, byte** filelist, int filter)
    {
        if (userdata == null)
        {
            return;
        }

        GCHandle handle = GCHandle.FromIntPtr((nint)userdata);
        Action<string?>? callback = null;
        try
        {
            callback = handle.Target as Action<string?>;
        }
        finally
        {
            if (handle.IsAllocated) handle.Free();
        }

        if (callback is null)
        {
            return;
        }

        string? selectedFolder = null;
        if (filelist != null && filelist[0] != null)
        {
            selectedFolder = Marshal.PtrToStringUTF8((nint)filelist[0]);
        }

        callback(selectedFolder);
    }
}
