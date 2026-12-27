using System.Runtime.InteropServices;

namespace ModularAudioRouter.Core.Plugins;

/// <summary>
/// Reference-counted pool of loaded native <c>.clap</c> dynamic libraries ensuring
/// <c>clap_entry.init(path)</c> and <c>clap_entry.deinit()</c> are always called in matched pairs
/// across plugin scans and multiple simultaneous plugin instances.
/// </summary>
internal sealed unsafe class ClapLibraryHandle : IDisposable
{
    private readonly string _normalizedPath;
    private int _disposed;

    public string FilePath { get; }
    public ClapAbi.ClapPluginEntry* Entry { get; }
    public ClapAbi.ClapPluginFactory* Factory { get; }

    internal ClapLibraryHandle(string normalizedPath, string filePath, ClapAbi.ClapPluginEntry* entry, ClapAbi.ClapPluginFactory* factory)
    {
        _normalizedPath = normalizedPath;
        FilePath = filePath;
        Entry = entry;
        Factory = factory;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            ClapLibraryPool.Release(_normalizedPath);
        }
    }
}

internal static unsafe class ClapLibraryPool
{
    private sealed class EntryRecord
    {
        public required nint LibraryHandle;
        public required ClapAbi.ClapPluginEntry* Entry;
        public required ClapAbi.ClapPluginFactory* Factory;
        public int RefCount;
    }

    private static readonly object s_lock = new();
    private static readonly Dictionary<string, EntryRecord> s_loaded = new(StringComparer.OrdinalIgnoreCase);

    public static ClapLibraryHandle? Acquire(string filePath, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            error = "CLAP plugin file does not exist.";
            return null;
        }

        string fullPath = Path.GetFullPath(filePath);
        lock (s_lock)
        {
            if (s_loaded.TryGetValue(fullPath, out EntryRecord? existing))
            {
                existing.RefCount++;
                return new ClapLibraryHandle(fullPath, filePath, existing.Entry, existing.Factory);
            }

            nint libHandle = 0;
            bool initialized = false;
            ClapAbi.ClapPluginEntry* entryPtr = null;

            try
            {
                if (!NativeLibrary.TryLoad(fullPath, out libHandle))
                {
                    error = $"Failed to load native library '{Path.GetFileName(fullPath)}' (must be 64-bit .clap).";
                    return null;
                }

                if (!NativeLibrary.TryGetExport(libHandle, "clap_entry", out nint entryAddr) || entryAddr == 0)
                {
                    error = $"'{Path.GetFileName(fullPath)}' does not export 'clap_entry'.";
                    NativeLibrary.Free(libHandle);
                    return null;
                }

                entryPtr = (ClapAbi.ClapPluginEntry*)entryAddr;
                if (entryPtr->ClapVersion.Major < 1 || entryPtr->Init == null || entryPtr->GetFactory == null)
                {
                    error = $"Unsupported CLAP ABI version ({entryPtr->ClapVersion.Major}.{entryPtr->ClapVersion.Minor}).";
                    NativeLibrary.Free(libHandle);
                    return null;
                }

                nint pathUtf8 = Marshal.StringToCoTaskMemUTF8(fullPath);
                try
                {
                    if (entryPtr->Init((byte*)pathUtf8) == 0)
                    {
                        error = $"CLAP entry->init() returned false for '{Path.GetFileName(fullPath)}'.";
                        NativeLibrary.Free(libHandle);
                        return null;
                    }
                    initialized = true;
                }
                finally
                {
                    Marshal.FreeCoTaskMem(pathUtf8);
                }

                nint factoryIdUtf8 = Marshal.StringToCoTaskMemUTF8(ClapAbi.PluginFactoryId);
                ClapAbi.ClapPluginFactory* factoryPtr;
                try
                {
                    factoryPtr = (ClapAbi.ClapPluginFactory*)entryPtr->GetFactory((byte*)factoryIdUtf8);
                }
                finally
                {
                    Marshal.FreeCoTaskMem(factoryIdUtf8);
                }

                if (factoryPtr == null)
                {
                    error = "CLAP binary does not provide clap.plugin-factory.";
                    if (entryPtr->Deinit != null) entryPtr->Deinit();
                    NativeLibrary.Free(libHandle);
                    return null;
                }

                var rec = new EntryRecord
                {
                    LibraryHandle = libHandle,
                    Entry = entryPtr,
                    Factory = factoryPtr,
                    RefCount = 1,
                };
                s_loaded[fullPath] = rec;
                return new ClapLibraryHandle(fullPath, filePath, entryPtr, factoryPtr);
            }
            catch (Exception ex)
            {
                error = ex.Message;
                if (initialized && entryPtr != null && entryPtr->Deinit != null)
                {
                    try { entryPtr->Deinit(); } catch { }
                }
                if (libHandle != 0)
                {
                    try { NativeLibrary.Free(libHandle); } catch { }
                }
                return null;
            }
        }
    }

    internal static void Release(string normalizedPath)
    {
        lock (s_lock)
        {
            if (!s_loaded.TryGetValue(normalizedPath, out EntryRecord? rec)) return;
            rec.RefCount--;
            if (rec.RefCount > 0) return;

            s_loaded.Remove(normalizedPath);
            try
            {
                if (rec.Entry != null && rec.Entry->Deinit != null)
                {
                    rec.Entry->Deinit();
                }
            }
            catch
            {
                // Best-effort plugin teardown
            }

            try
            {
                if (rec.LibraryHandle != 0)
                {
                    NativeLibrary.Free(rec.LibraryHandle);
                }
            }
            catch
            {
                // Some plugins hold static thread resources; ignore free errors on unload
            }
        }
    }
}
