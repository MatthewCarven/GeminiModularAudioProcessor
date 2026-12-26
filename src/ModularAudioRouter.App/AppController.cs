using System.Collections.Concurrent;
using System.Numerics;
using ModularAudioRouter.Audio.Windows;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Media;
using ModularAudioRouter.Core.Modules;
using ModularAudioRouter.Core.Serialization;

namespace ModularAudioRouter.App;

public sealed class AppController : IDisposable
{
    public ModuleRegistry Registry { get; }
    public AudioEngine Engine { get; }
    public WasapiOutputDriver OutputDriver { get; }
    public WasapiSpeakerOutputManager SpeakerOutputManager { get; }
    public WasapiInputManager InputManager { get; }
    public MidiInputManager MidiManager { get; }
    public MidiCcLearnMap MidiLearnMap { get; } = new();
    public UndoHistory History { get; } = new();

    private readonly bool _hardwareAudioEnabled;

    public IReadOnlyList<AudioDeviceInfo> RenderDevices { get; private set; } = [];
    public IReadOnlyList<AudioDeviceInfo> CaptureDevices { get; private set; } = [];
    public IReadOnlyList<MidiDeviceInfo> MidiDevices { get; private set; } = [];

    // Cable physics & UI preferences (respecting ImPatch defaults!)
    public bool CableSagEnabled { get; set; } = true;
    public float CableSlackFraction { get; set; } = 0.08f;
    public bool CableSwingEnabled { get; set; } = true;
    public bool ShowMiniMap { get; set; } = true;

    public string? CurrentPatchFilePath { get; set; }
    public string StatusMessage { get; private set; } = "Ready";
    public double StatusMessageUntilTime { get; private set; }

    // Node positions pending one-time push to ImPatch after load/add
    private readonly HashSet<int> _pendingPositionSyncNodeIds = [];
    private readonly ConcurrentQueue<Action> _mainThreadActions = new();
    public bool PendingSettleLinks { get; set; }
    public bool PendingShakeLinks { get; set; }

    // Offline render background task state
    private CancellationTokenSource? _offlineCts;
    private Task<OfflineRenderResult>? _offlineTask;
    private OfflineRenderProgress _offlineProgress = new(0, null, 0f, "Idle");
    private OfflineRenderResult? _lastOfflineResult;

    // Batch folder render background task state
    private CancellationTokenSource? _batchCts;
    private Task<BatchFolderRenderResult>? _batchTask;
    private BatchFolderRenderProgress _batchProgress = new(0, 0, "Idle", 0f);
    private BatchFolderRenderResult? _lastBatchResult;

    public bool IsOfflineRendering => _offlineTask is { IsCompleted: false };
    public OfflineRenderProgress OfflineProgress => _offlineProgress;
    public OfflineRenderResult? LastOfflineResult => _lastOfflineResult;

    public bool IsBatchRendering => _batchTask is { IsCompleted: false };
    public BatchFolderRenderProgress BatchProgress => _batchProgress;
    public BatchFolderRenderResult? LastBatchResult => _lastBatchResult;

    // Modal triggers
    public bool OpenAudioSettingsRequested { get; set; }
    public bool OpenOfflineRenderRequested { get; set; }
    public bool OpenBatchRenderRequested { get; set; }
    public int OfflineRenderTargetNodeId { get; set; }

    public AppController(bool startHardwareAudio = true)
    {
        _hardwareAudioEnabled = startHardwareAudio;
        Registry = DefaultModuleRegistry.Create();
        Engine = new AudioEngine(AudioConstants.DefaultSampleRate, AudioConstants.DefaultBlockSize);
        OutputDriver = new WasapiOutputDriver(Engine);
        SpeakerOutputManager = new WasapiSpeakerOutputManager(() => Engine.MasterMuted);
        InputManager = new WasapiInputManager();
        MidiManager = new MidiInputManager();
        MidiManager.ControlChangeReceived += OnMidiControlChange;

        RefreshAudioDevices();
        BuildStarterDefaultPatch();

        if (startHardwareAudio)
        {
            OutputDriver.Start();
            if (!string.IsNullOrEmpty(OutputDriver.LastError))
            {
                SetStatus(OutputDriver.LastError);
            }
        }
    }

    public void RefreshAudioDevices()
    {
        RenderDevices = WasapiDeviceEnumerator.GetRenderDevices();
        CaptureDevices = WasapiDeviceEnumerator.GetCaptureDevices();
        MidiDevices = MidiInputManager.GetMidiInputDevices();
    }

    public void ConnectMidiToKeyboard(KeyboardCvModule kbd, int deviceIndex)
    {
        if (MidiManager.Connect(kbd, deviceIndex, out string? error))
        {
            SetStatus(deviceIndex < 0 ? "MIDI disconnected (Mouse/QWERTY active)" : $"Connected MIDI: {kbd.MidiDeviceName}");
        }
        else
        {
            SetStatus($"MIDI connect failed: {error}");
        }
    }

    public void ConnectGlobalMidiCcDevice(int deviceIndex)
    {
        if (MidiManager.ConnectGlobalCcDevice(deviceIndex, out string? error))
        {
            SetStatus(deviceIndex < 0 ? "Global MIDI CC disconnected" : $"MIDI CC Learn listening on: {MidiManager.GlobalCcDeviceName}");
        }
        else
        {
            SetStatus($"MIDI CC connect failed: {error}");
        }
    }

    private void OnMidiControlChange(int ccNumber, int ccValue)
    {
        // Route incoming USB MIDI CCs to any XY/Macro Rack nodes AND global right-click MIDI Learn bindings
        IReadOnlyList<PatchNode> nodes = Engine.Graph.Nodes;
        for (int i = 0; i < nodes.Count; i++)
        {
            if (nodes[i].Module is XyMacroControllerModule xy &&
                xy.HandleIncomingMidiCc(ccNumber, ccValue, out string? learnedSlot) &&
                learnedSlot is not null)
            {
                string capturedSlot = learnedSlot;
                EnqueueMainThreadAction(() => SetStatus($"MIDI Learned CC #{ccNumber} -> {xy.DisplayName}: {capturedSlot}"));
            }
        }

        MidiLearnMap.ProcessIncomingCc(ccNumber, ccValue, Engine.Graph);
    }

    public void SetSpeakerOutputDevice(SpeakerOutModule spk, string? deviceId, string? deviceName)
    {
        spk.DeviceId = deviceId ?? string.Empty;
        spk.DeviceName = deviceName ?? string.Empty;
        if (SpeakerOutputManager.ConfigureNode(spk, Engine.SampleRate, OutputDriver.LatencyMs, _hardwareAudioEnabled))
        {
            SetStatus(string.IsNullOrEmpty(spk.DeviceId)
                ? $"Speaker Out -> (Default: {OutputDriver.ActiveDeviceName})"
                : $"Speaker Out -> {spk.DeviceName}");
        }
        else
        {
            SetStatus($"Speaker Out device failed: {spk.StatusError}");
        }
    }

    public void ReconcileSpeakerOutputs()
    {
        SpeakerOutputManager.ReconcileGraph(Engine.Graph, Engine.SampleRate, OutputDriver.LatencyMs, _hardwareAudioEnabled);
    }

    public void RestartActiveAudioInputs()
    {
        InputManager.RestartAll(Engine.SampleRate);
    }

    public void EnqueueMainThreadAction(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        _mainThreadActions.Enqueue(action);
    }

    public void ProcessPendingMainThreadActions()
    {
        while (_mainThreadActions.TryDequeue(out Action? action))
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                SetStatus($"Action error: {ex.Message}");
            }
        }
    }

    public void SetStatus(string message, double durationSeconds = 6.0)
    {
        StatusMessage = message;
        StatusMessageUntilTime = Environment.TickCount64 * 0.001 + durationSeconds;
    }

    public bool ConsumePendingPositionSync(int nodeId) => _pendingPositionSyncNodeIds.Remove(nodeId);

    public void MarkAllNodePositionsForSync()
    {
        _pendingPositionSyncNodeIds.Clear();
        foreach (PatchNode node in Engine.Graph.Nodes)
        {
            _pendingPositionSyncNodeIds.Add(node.Id);
        }
        PendingSettleLinks = true;
    }

    public PatchNode AddModule(string typeId, Vector2 gridPosition, bool recordUndo = true)
    {
        int id = Engine.Graph.AllocateNodeId();
        IAudioModule module = Registry.Create(typeId, id);
        PatchNode node = Engine.Graph.AddNode(module, gridPosition);
        _pendingPositionSyncNodeIds.Add(node.Id);
        Engine.RebuildGraph();

        if (recordUndo)
        {
            CommitUndoSnapshot();
        }

        SetStatus($"Added {module.DisplayName}");
        return node;
    }

    public void RemoveNode(int nodeId, bool recordUndo = true)
    {
        InputManager.StopCapture(nodeId);
        SpeakerOutputManager.StopNode(nodeId);
        MidiManager.Disconnect(nodeId);
        MidiLearnMap.UnbindNode(nodeId);
        if (Engine.Graph.RemoveNode(nodeId, disposeModule: true))
        {
            Engine.RebuildGraph();
            if (recordUndo)
            {
                CommitUndoSnapshot();
            }
        }
    }

    public PatchNode? DuplicateNode(int nodeId)
    {
        PatchNode? existing = Engine.Graph.FindNode(nodeId);
        if (existing is null)
        {
            return null;
        }

        PatchNode copy = AddModule(existing.Module.TypeId, existing.GridPosition + new Vector2(40f, 40f), recordUndo: false);
        for (int i = 0; i < existing.Module.Parameters.Count; i++)
        {
            copy.Module.SetParameter(i, existing.Module.GetParameter(i));
        }
        copy.Module.Bypassed = existing.Module.Bypassed;
        if (existing.Module is SpeakerOutModule srcSpk && copy.Module is SpeakerOutModule dstSpk &&
            !string.IsNullOrEmpty(srcSpk.DeviceId))
        {
            SetSpeakerOutputDevice(dstSpk, srcSpk.DeviceId, srcSpk.DeviceName);
        }
        Engine.RebuildGraph();
        CommitUndoSnapshot();
        return copy;
    }

    public bool TryCreateCable(int startPinId, int endPinId, int? trunkLinkId = null, int trunkPointIndex = 0)
    {
        if (!PinIdCodec.TryNormalizeConnection(startPinId, endPinId, out int srcNode, out int srcPort, out int dstNode, out int dstPort))
        {
            SetStatus("Cannot connect Input to Input or Output to Output.");
            return false;
        }

        PatchCable? added = Engine.Graph.AddCable(srcNode, srcPort, dstNode, dstPort);
        if (added is null)
        {
            return false;
        }

        if (trunkLinkId.HasValue)
        {
            added.TrunkLinkId = trunkLinkId.Value;
            added.TrunkPointIndex = trunkPointIndex;
        }

        Engine.RebuildGraph();
        CommitUndoSnapshot();
        if (added.IsFeedback)
        {
            SetStatus("Feedback loop patched (1-block delay applied automatically).");
        }
        return true;
    }

    public void RemoveCable(int cableId, bool recordUndo = true)
    {
        if (Engine.Graph.RemoveCable(cableId))
        {
            Engine.RebuildGraph();
            if (recordUndo)
            {
                CommitUndoSnapshot();
            }
        }
    }

    public void AddLooseCable(int startedAtPinId, Vector2 endGridPos)
    {
        var (nodeId, dir, portIdx) = PinIdCodec.Decode(startedAtPinId);
        if (dir != PortDirection.Output)
        {
            return;
        }

        if (Engine.Graph.AddLooseCable(nodeId, portIdx, endGridPos) is not null)
        {
            CommitUndoSnapshot();
        }
    }

    public void HandleDroppedFile(string filePath, Vector2 spawnGridPos)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        // Dropped folder -> spawn a Playlist / Jukebox Deck queued with the entire folder!
        if (Directory.Exists(filePath))
        {
            PatchNode deckNode = AddModule("playlist_deck", spawnGridPos, recordUndo: false);
            var deck = (PlaylistDeckModule)deckNode.Module;
            int added = deck.AddFolder(filePath, includeSubdirectories: false, autoPlayIfEmpty: true);
            PatchNode? spk = Engine.Graph.Nodes.FirstOrDefault(n => n.Module is SpeakerOutModule);
            if (spk is not null && !Engine.Graph.Cables.Any(c => c.TargetNodeId == spk.Id))
            {
                Engine.Graph.AddCable(deckNode.Id, PlaylistDeckModule.OutAudio, spk.Id, SpeakerOutModule.InAudio);
                Engine.RebuildGraph();
            }
            SetStatus(added > 0
                ? $"Loaded {added} tracks from folder {Path.GetFileName(filePath)}"
                : "No media files found in dropped folder.");
            CommitUndoSnapshot();
            return;
        }

        if (!File.Exists(filePath))
        {
            return;
        }

        if (filePath.EndsWith(".patch.json", StringComparison.OrdinalIgnoreCase) ||
            filePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            LoadPatchFromFile(filePath);
            return;
        }

        PatchNode node = AddModule("file_reader", spawnGridPos, recordUndo: false);
        var reader = (FileReaderModule)node.Module;
        if (reader.LoadFile(filePath, autoPlay: true))
        {
            // If a Speaker Out exists and has no connections yet, wire convenience audio link
            PatchNode? spk = Engine.Graph.Nodes.FirstOrDefault(n => n.Module is SpeakerOutModule);
            if (spk is not null && !Engine.Graph.Cables.Any(c => c.TargetNodeId == spk.Id))
            {
                Engine.Graph.AddCable(node.Id, FileReaderModule.OutAudio, spk.Id, SpeakerOutModule.InAudio);
                Engine.RebuildGraph();
            }
            SetStatus($"Loaded audio from {Path.GetFileName(filePath)}");
        }
        else
        {
            SetStatus($"Failed to load media: {reader.StatusError}");
        }
        CommitUndoSnapshot();
    }

    public void CommitUndoSnapshot()
    {
        History.Commit(PatchSerializer.Serialize(Engine.Graph, Engine.SampleRate, Engine.BlockSize));
    }

    public void Undo()
    {
        string? snapshot = History.Undo();
        if (snapshot is not null)
        {
            ReplaceGraphFromJson(snapshot, recordUndo: false);
            SetStatus("Undo");
        }
    }

    public void Redo()
    {
        string? snapshot = History.Redo();
        if (snapshot is not null)
        {
            ReplaceGraphFromJson(snapshot, recordUndo: false);
            SetStatus("Redo");
        }
    }

    public void SavePatchToFile(string path)
    {
        try
        {
            string json = PatchSerializer.Serialize(Engine.Graph, Engine.SampleRate, Engine.BlockSize);
            File.WriteAllText(path, json);
            CurrentPatchFilePath = path;
            SetStatus($"Saved patch: {Path.GetFileName(path)}");
        }
        catch (Exception ex)
        {
            SetStatus($"Save failed: {ex.Message}");
        }
    }

    public void LoadPatchFromFile(string path)
    {
        try
        {
            string json = File.ReadAllText(path);
            ReplaceGraphFromJson(json, recordUndo: true);
            CurrentPatchFilePath = path;
            SetStatus($"Loaded patch: {Path.GetFileName(path)}");
        }
        catch (Exception ex)
        {
            SetStatus($"Load failed: {ex.Message}");
        }
    }

    public void ReplaceGraphFromJson(string json, bool recordUndo)
    {
        InputManager.StopAll();
        SpeakerOutputManager.StopAll();
        MidiManager.DisconnectAll();
        MidiLearnMap.ClearAll();
        using PatchGraph loaded = PatchSerializer.Deserialize(json, Registry, out int sr, out int bs);

        // Transfer nodes/cables into Engine.Graph cleanly without double-disposing loaded modules
        Engine.Graph.Clear(disposeModules: true);
        foreach (PatchNode node in loaded.Nodes.ToList())
        {
            PatchNode added = Engine.Graph.AddNode(node.Module, node.GridPosition);
            added.CustomLabel = node.CustomLabel;
        }
        foreach (PatchCable cable in loaded.Cables)
        {
            PatchCable? added = Engine.Graph.AddCable(cable.SourceNodeId, cable.SourcePortIndex, cable.TargetNodeId, cable.TargetPortIndex, cable.Id);
            if (added is not null)
            {
                added.BendPoints.AddRange(cable.BendPoints);
                added.TrunkLinkId = cable.TrunkLinkId;
                added.TrunkPointIndex = cable.TrunkPointIndex;
            }
        }
        foreach (LoosePatchCable loose in loaded.LooseCables)
        {
            LoosePatchCable? added = Engine.Graph.AddLooseCable(loose.SourceNodeId, loose.SourcePortIndex, loose.FreeEndGridPosition, loose.Id);
            if (added is not null)
            {
                added.BendPoints.AddRange(loose.BendPoints);
            }
        }

        // Prevent `using loaded` from disposing modules now owned by Engine.Graph
        loaded.Clear(disposeModules: false);

        if (sr != Engine.SampleRate || bs != Engine.BlockSize)
        {
            Engine.ConfigureFormat(sr, bs);
            if (OutputDriver.IsRunning)
            {
                OutputDriver.SwitchDevice(OutputDriver.ActiveDeviceId, OutputDriver.LatencyMs);
            }
        }
        else
        {
            Engine.RebuildGraph();
        }

        ReconcileSpeakerOutputs();
        MarkAllNodePositionsForSync();
        if (recordUndo)
        {
            History.Reset(PatchSerializer.Serialize(Engine.Graph, Engine.SampleRate, Engine.BlockSize));
        }
    }

    public void NewEmptyPatch()
    {
        InputManager.StopAll();
        SpeakerOutputManager.StopAll();
        Engine.Graph.Clear(disposeModules: true);
        AddModule("speaker_out", new Vector2(620f, 220f), recordUndo: false);
        CurrentPatchFilePath = null;
        MarkAllNodePositionsForSync();
        History.Reset(PatchSerializer.Serialize(Engine.Graph, Engine.SampleRate, Engine.BlockSize));
        SetStatus("Created new patch");
    }

    public void BuildStarterDefaultPatch()
    {
        InputManager.StopAll();
        SpeakerOutputManager.StopAll();
        Engine.Graph.Clear(disposeModules: true);

        PatchNode reader = AddModule("file_reader", new Vector2(40f, 120f), recordUndo: false);
        PatchNode eq = AddModule("equalizer", new Vector2(360f, 80f), recordUndo: false);
        PatchNode echo = AddModule("echo", new Vector2(720f, 80f), recordUndo: false);
        PatchNode reverb = AddModule("reverb", new Vector2(1020f, 80f), recordUndo: false);
        PatchNode speaker = AddModule("speaker_out", new Vector2(1330f, 60f), recordUndo: false);
        PatchNode disk = AddModule("disk_writer", new Vector2(1330f, 280f), recordUndo: false);

        Engine.Graph.AddCable(reader.Id, FileReaderModule.OutAudio, eq.Id, EqualizerModule.InAudio);
        Engine.Graph.AddCable(eq.Id, EqualizerModule.OutAudio, echo.Id, EchoModule.InAudio);
        Engine.Graph.AddCable(echo.Id, EchoModule.OutAudio, reverb.Id, ReverbModule.InAudio);
        Engine.Graph.AddCable(reverb.Id, ReverbModule.OutAudio, speaker.Id, SpeakerOutModule.InAudio);
        Engine.Graph.AddCable(reverb.Id, ReverbModule.OutAudio, disk.Id, DiskWriterModule.InAudio);

        Engine.RebuildGraph();
        MarkAllNodePositionsForSync();
        History.Reset(PatchSerializer.Serialize(Engine.Graph, Engine.SampleRate, Engine.BlockSize));
    }

    public void PlayAllFileReaders()
    {
        foreach (PatchNode node in Engine.Graph.Nodes)
        {
            if (node.Module is FileReaderModule fr)
            {
                fr.Play();
            }
            else if (node.Module is PlaylistDeckModule deck)
            {
                deck.Play();
            }
        }
    }

    public void PauseAllFileReaders()
    {
        foreach (PatchNode node in Engine.Graph.Nodes)
        {
            if (node.Module is FileReaderModule fr)
            {
                fr.Pause();
            }
            else if (node.Module is PlaylistDeckModule deck)
            {
                deck.Pause();
            }
        }
    }

    public void StopAllFileReaders()
    {
        foreach (PatchNode node in Engine.Graph.Nodes)
        {
            if (node.Module is FileReaderModule fr)
            {
                fr.Stop();
            }
            else if (node.Module is PlaylistDeckModule deck)
            {
                deck.Stop();
            }
        }
    }

    public void ToggleAudioInputCapture(AudioInputModule module)
    {
        if (module.IsCapturing)
        {
            InputManager.StopCapture(module.Id);
            SetStatus($"Stopped {module.DisplayName}");
        }
        else
        {
            if (InputManager.StartCapture(module, Engine.SampleRate))
            {
                SetStatus($"Capturing ({module.CaptureMode})");
            }
            else
            {
                SetStatus($"Capture failed: {module.StatusError}");
            }
        }
    }

    public void StartOfflineRender(
        int targetDiskWriterNodeId,
        string outputPath,
        OutputAudioFormat format,
        int bitrateKbps,
        OfflineDurationMode durationMode,
        double fixedDurationSeconds,
        double tailSeconds,
        bool appendTimestamp = false)
    {
        if (IsOfflineRendering)
        {
            return;
        }

        string patchJson = PatchSerializer.Serialize(Engine.Graph, Engine.SampleRate, Engine.BlockSize);
        var request = new OfflineRenderRequest(
            PatchJson: patchJson,
            TargetDiskWriterNodeId: targetDiskWriterNodeId,
            OutputPath: outputPath,
            Format: format,
            SampleRate: Engine.SampleRate,
            BlockSize: Engine.BlockSize,
            BitrateKbps: bitrateKbps,
            DurationMode: durationMode,
            FixedDurationSeconds: fixedDurationSeconds,
            TailSeconds: tailSeconds,
            AppendTimestamp: appendTimestamp);

        _lastOfflineResult = null;
        _offlineProgress = new OfflineRenderProgress(0, null, 0f, "Starting...");
        _offlineCts?.Dispose();
        _offlineCts = new CancellationTokenSource();
        CancellationToken ct = _offlineCts.Token;

        var progress = new Progress<OfflineRenderProgress>(p => _offlineProgress = p);

        _offlineTask = Task.Run(() =>
        {
            OfflineRenderResult res = OfflineRenderer.Render(request, Registry, progress, ct);
            _lastOfflineResult = res;
            if (res.Succeeded)
            {
                SetStatus($"Offline render complete ({res.RenderedSeconds:0.0}s) -> {Path.GetFileName(res.OutputPath)}");
            }
            else if (res.Cancelled)
            {
                SetStatus("Offline render cancelled.");
            }
            else
            {
                SetStatus($"Offline render failed: {res.ErrorMessage}");
            }
            return res;
        }, ct);
    }

    public void CancelOfflineRender()
    {
        try { _offlineCts?.Cancel(); } catch { }
    }

    public void StartBatchFolderRender(
        string inputDir,
        string outputDir,
        OutputAudioFormat format,
        int bitrateKbps,
        double tailSeconds,
        bool includeSubdirectories)
    {
        if (IsBatchRendering)
        {
            return;
        }

        string patchJson = PatchSerializer.Serialize(Engine.Graph, Engine.SampleRate, Engine.BlockSize);
        var req = new BatchFolderRenderRequest(
            PatchJson: patchJson,
            InputDirectory: inputDir,
            OutputDirectory: outputDir,
            OutputFormat: format,
            SampleRate: Engine.SampleRate,
            BlockSize: Engine.BlockSize,
            BitrateKbps: bitrateKbps,
            TailSeconds: tailSeconds,
            IncludeSubdirectories: includeSubdirectories);

        _lastBatchResult = null;
        _batchProgress = new BatchFolderRenderProgress(0, 0, "Scanning folder...", 0f);
        _batchCts?.Dispose();
        _batchCts = new CancellationTokenSource();
        CancellationToken ct = _batchCts.Token;

        var progress = new Progress<BatchFolderRenderProgress>(p => _batchProgress = p);

        _batchTask = Task.Run(() =>
        {
            BatchFolderRenderResult res = BatchFolderRenderer.RenderFolder(req, Registry, progress, ct);
            _lastBatchResult = res;
            SetStatus(res.Cancelled
                ? $"Batch cancelled ({res.SucceededCount}/{res.TotalFiles} completed)."
                : $"Batch finished: {res.SucceededCount}/{res.TotalFiles} succeeded, {res.FailedCount} failed.");
            return res;
        }, ct);
    }

    public void CancelBatchRender()
    {
        try { _batchCts?.Cancel(); } catch { }
    }

    public IReadOnlyList<string> DiscoverBuiltInPresets()
    {
        string baseDir = Path.Combine(AppContext.BaseDirectory, "presets");
        if (!Directory.Exists(baseDir))
        {
            return [];
        }

        return Directory.GetFiles(baseDir, "*.patch.json")
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public void Dispose()
    {
        CancelOfflineRender();
        CancelBatchRender();
        try { _offlineTask?.Wait(3000); } catch { }
        try { _batchTask?.Wait(3000); } catch { }
        _offlineCts?.Dispose();
        _batchCts?.Dispose();

        MidiManager.Dispose();
        InputManager.Dispose();
        SpeakerOutputManager.Dispose();
        OutputDriver.Dispose();
        Engine.Dispose();
    }
}
