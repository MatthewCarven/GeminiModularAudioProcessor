using System.Numerics;
using System.Runtime.InteropServices;
using Hexa.NET.ImGui;
using Hexa.NET.ImGui.Backends.OpenGL3;
using Hexa.NET.ImGui.Backends.SDL3;
using Hexa.NET.OpenGL;
using Hexa.NET.SDL3;
using ImPatch;
using ModularAudioRouter.App;
using ModularAudioRouter.App.Platform;
using ModularAudioRouter.App.UI;
using SDLEvent = Hexa.NET.SDL3.SDLEvent;
using SDLWindow = Hexa.NET.SDL3.SDLWindow;

SDL.SetHint(SDL.SDL_HINT_MOUSE_FOCUS_CLICKTHROUGH, "1");
if (!SDL.Init((uint)(SDLInitFlags.Events | SDLInitFlags.Video)))
{
    Console.Error.WriteLine("Failed to initialize SDL3.");
    return;
}

unsafe
{
    float mainScale = SDL.GetDisplayContentScale(SDL.GetPrimaryDisplay());
    if (mainScale <= 0f) mainScale = 1f;

    SDLWindow* window = SDL.CreateWindow(
        "Gemini Modular Audio Router",
        (int)(1520 * mainScale),
        (int)(900 * mainScale),
        (ulong)(SDLWindowFlags.Resizable | SDLWindowFlags.Opengl | SDLWindowFlags.HighPixelDensity));

    if (window == null)
    {
        Console.Error.WriteLine("Failed to create SDL3 OpenGL window.");
        SDL.Quit();
        return;
    }

    uint windowId = SDL.GetWindowID(window);
    NativeFileDialog.SetOwnerWindow((nint)window);
    SDLGLContext glContext = SDL.GLCreateContext(window);
    SDL.GLSetSwapInterval(1); // VSync: a frame that is shown waits for the display

    ImGuiContextPtr guiContext = ImGui.CreateContext();
    ImGui.SetCurrentContext(guiContext);

    ImGuiIOPtr io = ImGui.GetIO();
    io.ConfigFlags |= ImGuiConfigFlags.NavEnableKeyboard;
    io.ConfigFlags |= ImGuiConfigFlags.DockingEnable;

    ImGuiStylePtr style = ImGui.GetStyle();
    style.ScaleAllSizes(mainScale);
    style.FontScaleDpi = mainScale;
    io.ConfigDpiScaleFonts = true;

    ImGuiImplSDL3.SetCurrentContext(guiContext);
    if (!ImGuiImplSDL3.InitForOpenGL(
            new Hexa.NET.ImGui.Backends.SDL3.SDLWindowPtr((Hexa.NET.ImGui.Backends.SDL3.SDLWindow*)window),
            (void*)glContext.Handle))
    {
        Console.Error.WriteLine("Failed to initialize ImGui SDL3 backend.");
        SDL.DestroyWindow(window);
        SDL.Quit();
        return;
    }

    ImGuiImplOpenGL3.SetCurrentContext(guiContext);
    if (!ImGuiImplOpenGL3.Init((byte*)null))
    {
        Console.Error.WriteLine("Failed to initialize ImGui OpenGL3 backend.");
        ImGuiImplSDL3.Shutdown();
        SDL.DestroyWindow(window);
        SDL.Quit();
        return;
    }

    NodeEditor.CreateContext();
    PatchTheme.ApplyDefaultImPatchStyle();

    using var gl = new GL(new SdlOpenGlBindingsContext(window, glContext));
    using var controller = new AppController(startHardwareAudio: true);
    var canvasView = new PatchCanvasView();
    var offlineModal = new OfflineRenderModal();
    var batchModal = new BatchRenderModal();
    var settingsModal = new AudioSettingsModal();

    try
    {
        SDLEvent sdlEvent = default;
        bool exiting = false;

        // Most frames look exactly like the one before. Those are neither drawn nor swapped, so
        // the GPU rests, and the loop waits for an event or one display frame instead of VSync.
        var frameGuard = new FrameGuard();
        bool frameShown = true;
        int displayFrameMs = FramePacing.DisplayFrameMs(window);

        while (!exiting)
        {
            if (!frameShown)
            {
                SDL.WaitEventTimeout((SDLEvent*)null, displayFrameMs);
            }

            SDL.PumpEvents();

            while (SDL.PollEvent(ref sdlEvent))
            {
                ImGuiImplSDL3.ProcessEvent((Hexa.NET.ImGui.Backends.SDL3.SDLEvent*)&sdlEvent);

                if (FramePacing.MayLoseThePicture((SDLEventType)sdlEvent.Type))
                {
                    frameGuard.Invalidate();
                    displayFrameMs = FramePacing.DisplayFrameMs(window);
                }

                switch ((SDLEventType)sdlEvent.Type)
                {
                    case SDLEventType.Quit:
                    case SDLEventType.Terminating:
                        exiting = true;
                        break;

                    case SDLEventType.WindowCloseRequested:
                        if (sdlEvent.Window.WindowID == windowId)
                        {
                            exiting = true;
                        }
                        break;

                    case SDLEventType.WindowRestored:
                        if (sdlEvent.Window.WindowID == windowId && controller.CableSwingEnabled)
                        {
                            controller.PendingShakeLinks = true;
                        }
                        break;

                    case SDLEventType.DropFile:
                    {
                        string? droppedPath = Marshal.PtrToStringUTF8((nint)sdlEvent.Drop.Data);
                        if (!string.IsNullOrWhiteSpace(droppedPath))
                        {
                            Vector2 spawnGrid = -NodeEditor.EditorContextGetPanning() + new Vector2(120f, 120f);
                            controller.HandleDroppedFile(droppedPath, spawnGrid);
                        }
                        break;
                    }
                }
            }

            controller.ProcessPendingMainThreadActions();

            gl.MakeCurrent();
            ImGuiImplOpenGL3.NewFrame();
            ImGuiImplSDL3.NewFrame();
            ImGui.NewFrame();

            TopToolbarView.RenderMenuBar(controller);

            ImGuiViewportPtr viewport = ImGui.GetMainViewport();
            ImGui.SetNextWindowPos(viewport.WorkPos);
            ImGui.SetNextWindowSize(viewport.WorkSize);

            const ImGuiWindowFlags rootFlags =
                ImGuiWindowFlags.NoTitleBar |
                ImGuiWindowFlags.NoResize |
                ImGuiWindowFlags.NoMove |
                ImGuiWindowFlags.NoCollapse |
                ImGuiWindowFlags.NoBringToFrontOnFocus |
                ImGuiWindowFlags.NoNavFocus;

            if (ImGui.Begin("Modular Patchbay", rootFlags))
            {
                TopToolbarView.RenderTransportStrip(controller);
                ImGui.Separator();
                canvasView.Render(controller, io.DeltaTime);
            }
            ImGui.End();

            offlineModal.Render(controller);
            batchModal.Render(controller);
            settingsModal.Render(controller);

            ImGui.Render();
            ImGui.EndFrame();

            controller.ProcessPendingMainThreadActions();

            frameShown = frameGuard.HasChanged(ImGui.GetDrawData());
            if (frameShown)
            {
                gl.MakeCurrent();
                gl.ClearColor(0.09f, 0.10f, 0.12f, 1.0f);
                gl.Clear(GLClearBufferMask.ColorBufferBit);
                ImGuiImplOpenGL3.RenderDrawData(ImGui.GetDrawData());
                gl.SwapBuffers();
            }
        }
    }
    finally
    {
        NativeFileDialog.SetOwnerWindow(nint.Zero);
        // Guaranteed cleanup of WASAPI drivers and all FFmpeg child processes before graphics teardown
        controller.Dispose();
        NodeEditor.DestroyContext();
        ImGuiImplOpenGL3.Shutdown();
        ImGuiImplSDL3.Shutdown();
        ImGui.DestroyContext();
        SDL.DestroyWindow(window);
        SDL.Quit();
    }
}

internal sealed unsafe class SdlOpenGlBindingsContext : HexaGen.Runtime.IGLContext
{
    private readonly SDLWindow* _window;
    private readonly SDLGLContext _context;

    public SdlOpenGlBindingsContext(SDLWindow* window, SDLGLContext context)
    {
        _window = window;
        _context = context;
    }

    public nint Handle => (nint)_window;
    public bool IsCurrent => SDL.GLGetCurrentContext() == _context;
    public void Dispose() { }
    public nint GetProcAddress(string procName) => (nint)SDL.GLGetProcAddress(procName);
    public bool IsExtensionSupported(string extensionName) => SDL.GLExtensionSupported(extensionName);
    public void MakeCurrent() => SDL.GLMakeCurrent(_window, _context);
    public void SwapBuffers() => SDL.GLSwapWindow(_window);
    public void SwapInterval(int interval) => SDL.GLSetSwapInterval(interval);

    public bool TryGetProcAddress(string procName, out nint procAddress)
    {
        procAddress = (nint)SDL.GLGetProcAddress(procName);
        return procAddress != 0;
    }
}
