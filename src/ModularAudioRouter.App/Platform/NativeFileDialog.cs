using System.Runtime.InteropServices;

namespace ModularAudioRouter.App.Platform;

public static class NativeFileDialog
{
    private const int OfnOverwritePrompt = 0x00000002;
    private const int OfnNoChangeDir = 0x00000008;
    private const int OfnPathMustExist = 0x00000800;
    private const int OfnFileMustExist = 0x00001000;
    private const int OfnExplorer = 0x00080000;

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
}
