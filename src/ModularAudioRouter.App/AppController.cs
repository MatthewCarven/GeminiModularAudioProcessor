using System.Collections.Concurrent;
using System.Numerics;
using ModularAudioRouter.Audio.Windows;
using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Media;
using ModularAudioRouter.Core.Modules;
using ModularAudioRouter.Core.Plugins;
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
    public MidiOutputManager MidiOutManager { get; }
    public MidiCcLearnMap MidiLearnMap { get; } = new();
    public UndoHistory History { get; } = new();

    private readonly bool _hardwareAudioEnabled;

    public IReadOnlyList<AudioDeviceInfo> RenderDevices { get; private set; } = [];
    public IReadOnlyList<AudioDeviceInfo> CaptureDevices { get; private set; } = [];
    public IReadOnlyList<MidiDeviceInfo> MidiDevices { get; private set; } = [];
    public IReadOnlyList<MidiDeviceInfo> MidiOutputDevices { get; private set; } = [];
    public IReadOnlyList<ClapPluginDescriptorInfo> InstalledClapPlugins { get; private set; } = [];
    public bool HasScannedClapPlugins { get; private set; }

    // Cable physics & UI preferences (respecting ImPatch defaults!)
    public bool CableSagEnabled { get; set; } = true;
    public float CableSlackFraction { get; set; } = 0.08f;
    public bool CableSwingEnabled { get; set; } = true;
    public bool ShowMiniMap { get; set; } = true;
    public bool SignalCodedCablesEnabled { get; set; } = true;
    public bool CableActivityGlowEnabled { get; set; } = true;

    public string? CurrentPatchFilePath { get; set; }
    public string StatusMessage { get; private set; } = "Ready";
    public double StatusMessageUntilTime { get; private set; }

    // Internal clipboard fallback (mirrored with ImGui OS clipboard when active)
    private string? _internalClipboardRackJson;
    private IReadOnlyList<ModuleRegistration>? _spliceableModulesCache;

    // Node positions pending one-time push to ImPatch after load/add
    private readonly HashSet<int> _pendingPositionSyncNodeIds = [];
    private readonly ConcurrentQueue<Action> _mainThreadActions = new();
    public List<int> PendingSelectNodeIds { get; } = [];
    public bool PendingSettleLinks { get; set; }
    public bool PendingShakeLinks { get; set; }
    public bool PendingFramePatch { get; set; }
    public bool PendingAutoLayout { get; set; }
    public bool PendingSelectAll { get; set; }
    public bool PendingCopySelection { get; set; }
    public bool PendingPasteClipboard { get; set; }
    public bool PendingDuplicateSelection { get; set; }
    public bool PendingCollapseSelection { get; set; }
    public bool PendingSaveSelectionAsRack { get; set; }
    public bool PendingRenameSelectedNode { get; set; }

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
        MidiOutManager = new MidiOutputManager();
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
        MidiOutputDevices = MidiOutputManager.GetMidiOutputDevices();
    }

    public void ScanInstalledClapPlugins()
    {
        InstalledClapPlugins = ClapPluginScanner.ScanInstalledPlugins();
        HasScannedClapPlugins = true;
        SetStatus(InstalledClapPlugins.Count == 0
            ? "No .clap plugins found in standard CLAP folders (use Browse... or drag & drop a .clap file)."
            : $"Found {InstalledClapPlugins.Count} CLAP plugin(s).");
    }

    public void ConnectMidiOut(MidiOutModule midiOut, int deviceIndex)
    {
        if (MidiOutManager.Connect(midiOut, deviceIndex, out string? error))
        {
            SetStatus(deviceIndex < 0 ? "MIDI Out disconnected" : $"MIDI Out -> {midiOut.MidiDeviceName}");
        }
        else
        {
            SetStatus($"MIDI Out failed: {error}");
        }
    }

    public void ReconcileMidiOutputs()
    {
        MidiOutManager.ReconcileGraph(Engine.Graph, _hardwareAudioEnabled);
    }

    public void ApplyAudioSettings(
        string? deviceId,
        int latencyMs,
        WasapiAudioMode mode,
        bool useRawMode,
        int sampleRate,
        int blockSize)
    {
        if (sampleRate != Engine.SampleRate || blockSize != Engine.BlockSize)
        {
            Engine.ConfigureFormat(sampleRate, blockSize);
        }

        OutputDriver.SwitchDevice(deviceId, latencyMs, mode, useRawMode);
        ReconcileSpeakerOutputs();
        RestartActiveAudioInputs();

        if (!string.IsNullOrEmpty(OutputDriver.LastError))
        {
            SetStatus(OutputDriver.LastError);
        }
        else
        {
            SetStatus($"Audio: {OutputDriver.ModeStatusSummary} | {Engine.SampleRate} Hz / {Engine.BlockSize}f");
        }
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
        InputManager.RestartAll(Engine.SampleRate, OutputDriver.RequestedMode, OutputDriver.LatencyMs);
    }

    private void WireOscRemoteCallbacks()
    {
        foreach (PatchNode node in Engine.Graph.Nodes)
        {
            if (node.Module is OscBridgeModule osc)
            {
                osc.OnRemoteParameterMessage = HandleOscRemoteParameter;
            }
        }
    }

    private void HandleOscRemoteParameter(int nodeId, string paramKey, float value)
    {
        PatchNode? target = Engine.Graph.FindNode(nodeId);
        if (target is null) return;

        IReadOnlyList<ParameterDescriptor> parms = target.Module.Parameters;
        for (int i = 0; i < parms.Count; i++)
        {
            if (string.Equals(parms[i].Key, paramKey, StringComparison.OrdinalIgnoreCase))
            {
                target.Module.SetParameter(i, value);
                return;
            }
        }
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

        // Pump native CLAP plugin main-thread callbacks & Win32 editor windows cleanly
        IReadOnlyList<PatchNode> nodes = Engine.Graph.Nodes;
        for (int i = 0; i < nodes.Count; i++)
        {
            if (nodes[i].Module is ClapPluginHostModule clap)
            {
                clap.PollMainThread();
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
        if (module is OscBridgeModule osc)
        {
            osc.OnRemoteParameterMessage = HandleOscRemoteParameter;
        }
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
        MidiOutManager.Disconnect(nodeId);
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
        List<PatchNode> copies = DuplicateNodes([nodeId], new Vector2(44f, 44f));
        return copies.Count > 0 ? copies[0] : null;
    }

    public List<PatchNode> DuplicateNodes(IReadOnlyCollection<int> nodeIds, Vector2 offset)
    {
        if (nodeIds.Count == 0) return [];

        Vector2 minPos = new(float.MaxValue, float.MaxValue);
        int validCount = 0;
        foreach (int id in nodeIds)
        {
            PatchNode? n = Engine.Graph.FindNode(id);
            if (n is null) continue;
            minPos = Vector2.Min(minPos, n.GridPosition);
            validCount++;
        }
        if (validCount == 0) return [];

        RackDocument doc = RackSerializer.ExportSelection(Engine.Graph, nodeIds, MidiLearnMap.GetBindingsSnapshot());
        if (!RackSerializer.ImportIntoGraph(
                Engine.Graph,
                doc,
                Registry,
                minPos + offset,
                out List<PatchNode> created,
                out List<MidiCcBinding> createdMidi))
        {
            return [];
        }

        if (createdMidi.Count > 0)
        {
            MidiLearnMap.AddBindings(createdMidi);
        }

        SyncNewlyAddedNodes(created);
        Engine.RebuildGraph();
        ReconcileSpeakerOutputs();
        CommitUndoSnapshot();
        SetStatus(created.Count == 1
            ? $"Duplicated {created[0].Module.DisplayName}"
            : $"Duplicated {created.Count} modules");
        return created;
    }

    public string? CopySelectionToRackJson(IReadOnlyCollection<int> nodeIds)
    {
        if (nodeIds.Count == 0) return null;
        string json = RackSerializer.SerializeSelection(Engine.Graph, nodeIds, MidiLearnMap.GetBindingsSnapshot());
        _internalClipboardRackJson = json;
        SetStatus(nodeIds.Count == 1 ? "Copied 1 module" : $"Copied {nodeIds.Count} modules");
        return json;
    }

    public string? GetInternalClipboardRackJson() => _internalClipboardRackJson;

    public bool TryPasteRackJson(string? json, Vector2 originGridPos, bool requireFormatTag = true, string? actionLabel = null)
    {
        string? candidate = !string.IsNullOrWhiteSpace(json) ? json : _internalClipboardRackJson;
        if (!RackSerializer.TryParse(candidate, out RackDocument? doc, requireFormatTag) || doc is null)
        {
            if (requireFormatTag && !string.IsNullOrWhiteSpace(_internalClipboardRackJson) &&
                RackSerializer.TryParse(_internalClipboardRackJson, out RackDocument? fallback, requireFormatTag: true) &&
                fallback is not null)
            {
                doc = fallback;
            }
            else
            {
                return false;
            }
        }

        if (!RackSerializer.ImportIntoGraph(
                Engine.Graph,
                doc,
                Registry,
                originGridPos,
                out List<PatchNode> created,
                out List<MidiCcBinding> createdMidi))
        {
            return false;
        }

        if (createdMidi.Count > 0)
        {
            MidiLearnMap.AddBindings(createdMidi);
        }

        SyncNewlyAddedNodes(created);
        Engine.RebuildGraph();
        ReconcileSpeakerOutputs();
        CommitUndoSnapshot();

        string verb = actionLabel ?? "Pasted";
        string rackSuffix = string.IsNullOrWhiteSpace(doc.Name) ? "" : $" ({doc.Name})";
        SetStatus($"{verb} {created.Count} module{(created.Count == 1 ? "" : "s")}{rackSuffix}");
        return true;
    }

    public bool SaveSelectionAsRackFile(IReadOnlyCollection<int> nodeIds, string filePath, string? rackName = null)
    {
        if (nodeIds.Count == 0)
        {
            SetStatus("Select at least one module to save as a Rack.");
            return false;
        }

        try
        {
            string name = string.IsNullOrWhiteSpace(rackName)
                ? Path.GetFileNameWithoutExtension(filePath).Replace(".rack", "", StringComparison.OrdinalIgnoreCase)
                : rackName.Trim();
            string json = RackSerializer.SerializeSelection(Engine.Graph, nodeIds, MidiLearnMap.GetBindingsSnapshot(), name);
            File.WriteAllText(filePath, json);
            SetStatus($"Saved Rack '{name}' ({nodeIds.Count} modules)");
            return true;
        }
        catch (Exception ex)
        {
            SetStatus($"Save Rack failed: {ex.Message}");
            return false;
        }
    }

    public bool ImportRackFromFile(string filePath, Vector2 originGridPos)
    {
        try
        {
            string json = File.ReadAllText(filePath);
            if (!TryPasteRackJson(json, originGridPos, requireFormatTag: false, actionLabel: "Imported Rack"))
            {
                SetStatus($"Rack file has no recognized modules: {Path.GetFileName(filePath)}");
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            SetStatus($"Import Rack failed: {ex.Message}");
            return false;
        }
    }

    public bool CollapseSelectionIntoSubPatch(IReadOnlyCollection<int> nodeIds, string? rackName = null)
    {
        if (!SubPatchBuilder.CollapseSelection(Engine.Graph, nodeIds, Registry, rackName, out PatchNode? subNode, out string msg))
        {
            SetStatus(msg);
            return false;
        }

        if (subNode is not null)
        {
            SyncNewlyAddedNodes([subNode]);
        }

        Engine.RebuildGraph();
        CommitUndoSnapshot();
        SetStatus(msg);
        return true;
    }

    public bool UnpackSubPatchNode(int subPatchNodeId)
    {
        if (!SubPatchBuilder.UnpackSubPatch(Engine.Graph, subPatchNodeId, Registry, out List<PatchNode> unpacked, out string msg))
        {
            SetStatus(msg);
            return false;
        }

        SyncNewlyAddedNodes(unpacked);
        Engine.RebuildGraph();
        CommitUndoSnapshot();
        SetStatus(msg);
        return true;
    }

    public bool SpliceModuleOntoCable(int cableId, string typeId, Vector2? positionOverride = null)
    {
        if (!GraphOperations.SpliceModuleOntoCable(Engine.Graph, cableId, typeId, Registry, positionOverride, out PatchNode? inserted, out string msg))
        {
            SetStatus(msg);
            return false;
        }

        if (inserted is not null)
        {
            SyncNewlyAddedNodes([inserted]);
        }

        Engine.RebuildGraph();
        CommitUndoSnapshot();
        SetStatus(msg);
        return true;
    }

    public void RemoveNodesAndHealCables(IReadOnlyCollection<int> nodeIds)
    {
        if (nodeIds.Count == 0) return;

        int removedCount = 0;
        int healedTotal = 0;
        foreach (int nodeId in nodeIds)
        {
            InputManager.StopCapture(nodeId);
            SpeakerOutputManager.StopNode(nodeId);
            MidiManager.Disconnect(nodeId);
            MidiLearnMap.UnbindNode(nodeId);

            if (GraphOperations.RemoveNodeAndHealCables(Engine.Graph, nodeId, out int healed))
            {
                removedCount++;
                healedTotal += healed;
            }
        }

        if (removedCount > 0)
        {
            Engine.RebuildGraph();
            CommitUndoSnapshot();
            SetStatus(healedTotal > 0
                ? $"Removed {removedCount} node(s) and reconnected {healedTotal} cable(s)."
                : $"Removed {removedCount} node(s).");
        }
    }

    public void AutoLayoutPatch(Func<PatchNode, Vector2>? nodeSizeProvider = null)
    {
        if (Engine.Graph.Nodes.Count == 0) return;

        PatchAutoLayout.ArrangeGraph(Engine.Graph, nodeSizeProvider);

        // Clear stale manual bend points so freshly arranged cables drape cleanly
        foreach (PatchCable c in Engine.Graph.Cables)
        {
            c.BendPoints.Clear();
            c.TrunkLinkId = null;
            c.TrunkPointIndex = 0;
        }

        MarkAllNodePositionsForSync();
        PendingFramePatch = true;
        CommitUndoSnapshot();
        SetStatus($"Auto-arranged {Engine.Graph.Nodes.Count} nodes left-to-right.");
    }

    public void RenameNode(int nodeId, string? newLabel)
    {
        PatchNode? node = Engine.Graph.FindNode(nodeId);
        if (node is null) return;

        string? cleaned = string.IsNullOrWhiteSpace(newLabel) ? null : newLabel.Trim();
        node.CustomLabel = cleaned;
        if (node.Module is SubPatchModule sp)
        {
            sp.RackName = cleaned ?? "Sub-Patch Rack";
        }
        CommitUndoSnapshot();
        SetStatus(cleaned is null
            ? $"Reset name to {node.Module.DisplayName}"
            : $"Renamed node to '{cleaned}'");
    }

    public IReadOnlyList<ModuleRegistration> GetSpliceableModules()
    {
        if (_spliceableModulesCache is not null) return _spliceableModulesCache;

        var list = new List<ModuleRegistration>();
        foreach (ModuleRegistration reg in Registry.Registrations)
        {
            if (reg.TypeId is "subpatch" or "sticky_note") continue;
            using IAudioModule probe = Registry.Create(reg.TypeId, 0);
            if (probe.Inputs.Count > 0 && probe.Outputs.Count > 0)
            {
                list.Add(reg);
            }
        }
        _spliceableModulesCache = list;
        return _spliceableModulesCache;
    }

    public IReadOnlyList<string> DiscoverBuiltInRacks()
    {
        string baseDir = Path.Combine(AppContext.BaseDirectory, "racks");
        if (!Directory.Exists(baseDir))
        {
            return [];
        }

        return Directory.GetFiles(baseDir, "*.rack.json")
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private void SyncNewlyAddedNodes(IReadOnlyList<PatchNode> nodes)
    {
        PendingSelectNodeIds.Clear();
        for (int i = 0; i < nodes.Count; i++)
        {
            _pendingPositionSyncNodeIds.Add(nodes[i].Id);
            PendingSelectNodeIds.Add(nodes[i].Id);
        }
        PendingSettleLinks = true;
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

        if (filePath.EndsWith(".rack.json", StringComparison.OrdinalIgnoreCase))
        {
            ImportRackFromFile(filePath, spawnGridPos);
            return;
        }

        if (filePath.EndsWith(".mid", StringComparison.OrdinalIgnoreCase) ||
            filePath.EndsWith(".midi", StringComparison.OrdinalIgnoreCase))
        {
            PatchNode midNode = AddModule("midi_player", spawnGridPos, recordUndo: false);
            var mid = (MidiFilePlayerModule)midNode.Module;
            if (mid.LoadMidiFile(filePath, autoPlay: true))
            {
                SetStatus($"Loaded MIDI {Path.GetFileName(filePath)} ({mid.Song.Notes.Length} notes)");
            }
            else
            {
                SetStatus($"Failed to load MIDI: {mid.StatusError}");
            }
            CommitUndoSnapshot();
            return;
        }

        if (filePath.EndsWith(".sf2", StringComparison.OrdinalIgnoreCase))
        {
            PatchNode sfNode = AddModule("soundfont_player", spawnGridPos, recordUndo: false);
            var sf = (SoundFontPlayerModule)sfNode.Module;
            if (sf.LoadSf2File(filePath))
            {
                PatchNode? spk = Engine.Graph.Nodes.FirstOrDefault(n => n.Module is SpeakerOutModule);
                if (spk is not null && !Engine.Graph.Cables.Any(c => c.TargetNodeId == spk.Id))
                {
                    Engine.Graph.AddCable(sfNode.Id, SoundFontPlayerModule.OutAudio, spk.Id, SpeakerOutModule.InAudio);
                    Engine.RebuildGraph();
                }
                SetStatus($"Loaded SoundFont {sf.Bank.BankName} ({sf.Bank.Presets.Count} presets)");
            }
            else
            {
                SetStatus($"Failed to load SoundFont: {sf.StatusError}");
            }
            CommitUndoSnapshot();
            return;
        }

        if (filePath.EndsWith(".clap", StringComparison.OrdinalIgnoreCase))
        {
            PatchNode clapNode = AddModule("clap_host", spawnGridPos, recordUndo: false);
            var clap = (ClapPluginHostModule)clapNode.Module;
            if (clap.LoadPluginFile(filePath))
            {
                SetStatus($"Loaded CLAP plugin: {clap.LoadedDescriptor?.Name ?? Path.GetFileName(filePath)}");
            }
            else
            {
                SetStatus($"CLAP load failed: {clap.StatusError}");
            }
            CommitUndoSnapshot();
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
        History.Commit(PatchSerializer.Serialize(Engine.Graph, Engine.SampleRate, Engine.BlockSize, MidiLearnMap.GetBindingsSnapshot()));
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
            string json = PatchSerializer.Serialize(Engine.Graph, Engine.SampleRate, Engine.BlockSize, MidiLearnMap.GetBindingsSnapshot());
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
        MidiOutManager.DisconnectAll();
        MidiLearnMap.ClearAll();
        using PatchGraph loaded = PatchSerializer.Deserialize(json, Registry, out int sr, out int bs, out List<MidiCcBinding> midiBindings);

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
                added.ColorPreset = cable.ColorPreset;
            }
        }
        foreach (LoosePatchCable loose in loaded.LooseCables)
        {
            LoosePatchCable? added = Engine.Graph.AddLooseCable(loose.SourceNodeId, loose.SourcePortIndex, loose.FreeEndGridPosition, loose.Id);
            if (added is not null)
            {
                added.BendPoints.AddRange(loose.BendPoints);
                added.ColorPreset = loose.ColorPreset;
            }
        }

        // Prevent `using loaded` from disposing modules now owned by Engine.Graph
        loaded.Clear(disposeModules: false);

        if (midiBindings.Count > 0)
        {
            MidiLearnMap.RestoreBindings(midiBindings);
        }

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
        ReconcileMidiOutputs();
        WireOscRemoteCallbacks();
        MarkAllNodePositionsForSync();
        if (recordUndo)
        {
            History.Reset(PatchSerializer.Serialize(Engine.Graph, Engine.SampleRate, Engine.BlockSize, MidiLearnMap.GetBindingsSnapshot()));
        }
    }

    public void NewEmptyPatch()
    {
        InputManager.StopAll();
        SpeakerOutputManager.StopAll();
        MidiOutManager.DisconnectAll();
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
        MidiOutManager.DisconnectAll();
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
            if (node.Module is FileReaderModule fr) fr.Play();
            else if (node.Module is PlaylistDeckModule deck) deck.Play();
            else if (node.Module is MidiFilePlayerModule mid) mid.Play();
        }
    }

    public void PauseAllFileReaders()
    {
        foreach (PatchNode node in Engine.Graph.Nodes)
        {
            if (node.Module is FileReaderModule fr) fr.Pause();
            else if (node.Module is PlaylistDeckModule deck) deck.Pause();
            else if (node.Module is MidiFilePlayerModule mid) mid.Pause();
        }
    }

    public void StopAllFileReaders()
    {
        foreach (PatchNode node in Engine.Graph.Nodes)
        {
            if (node.Module is FileReaderModule fr) fr.Stop();
            else if (node.Module is PlaylistDeckModule deck) deck.Stop();
            else if (node.Module is MidiFilePlayerModule mid) mid.Stop();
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
            if (InputManager.StartCapture(module, Engine.SampleRate, OutputDriver.RequestedMode, OutputDriver.LatencyMs))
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
        bool appendTimestamp = false,
        LufsNormalizationOptions? lufsNormalization = null,
        bool remuxIntoSourceVideo = false,
        bool renderMultiTrackStems = false,
        string? stemOutputDirectory = null,
        string? stemSessionPrefix = null)
    {
        if (IsOfflineRendering)
        {
            return;
        }

        string patchJson = PatchSerializer.Serialize(Engine.Graph, Engine.SampleRate, Engine.BlockSize, MidiLearnMap.GetBindingsSnapshot());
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
            AppendTimestamp: appendTimestamp,
            LufsNormalization: lufsNormalization,
            RemuxIntoSourceVideo: remuxIntoSourceVideo,
            RenderMultiTrackStems: renderMultiTrackStems,
            StemOutputDirectory: stemOutputDirectory,
            StemSessionPrefix: stemSessionPrefix);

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
                if (res.OutputPaths is { Count: > 1 })
                {
                    SetStatus($"Exported {res.OutputPaths.Count} synchronized stems ({res.RenderedSeconds:0.0}s) -> {Path.GetFileName(res.OutputPath)}");
                }
                else if (res.VideoRemuxed)
                {
                    SetStatus($"Video remuxed (-c:v copy, {res.RenderedSeconds:0.0}s) -> {Path.GetFileName(res.OutputPath)}");
                }
                else if (res.Loudness is LoudnessMeasurement lm)
                {
                    SetStatus($"Mastered ({lm.FinalLufs:0.1} LUFS, {lm.FinalTruePeakDb:0.1} dBTP) -> {Path.GetFileName(res.OutputPath)}");
                }
                else
                {
                    SetStatus($"Offline render complete ({res.RenderedSeconds:0.0}s) -> {Path.GetFileName(res.OutputPath)}");
                }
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
        bool includeSubdirectories,
        bool remuxVideoFiles = false,
        LufsNormalizationOptions? lufsNormalization = null)
    {
        if (IsBatchRendering)
        {
            return;
        }

        string patchJson = PatchSerializer.Serialize(Engine.Graph, Engine.SampleRate, Engine.BlockSize, MidiLearnMap.GetBindingsSnapshot());
        var req = new BatchFolderRenderRequest(
            PatchJson: patchJson,
            InputDirectory: inputDir,
            OutputDirectory: outputDir,
            OutputFormat: format,
            SampleRate: Engine.SampleRate,
            BlockSize: Engine.BlockSize,
            BitrateKbps: bitrateKbps,
            TailSeconds: tailSeconds,
            IncludeSubdirectories: includeSubdirectories,
            RemuxVideoFiles: remuxVideoFiles,
            LufsNormalization: lufsNormalization);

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
            string remuxNote = res.VideoRemuxedCount > 0 ? $" ({res.VideoRemuxedCount} video remuxed)" : "";
            SetStatus(res.Cancelled
                ? $"Batch cancelled ({res.SucceededCount}/{res.TotalFiles} completed)."
                : $"Batch finished: {res.SucceededCount}/{res.TotalFiles} succeeded{remuxNote}, {res.FailedCount} failed.");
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

        MidiOutManager.Dispose();
        MidiManager.Dispose();
        InputManager.Dispose();
        SpeakerOutputManager.Dispose();
        OutputDriver.Dispose();
        Engine.Dispose();
    }
}
