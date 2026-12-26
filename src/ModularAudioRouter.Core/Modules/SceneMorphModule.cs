using System.Text.Json;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public enum SceneMorphCurve
{
    SmoothSCurve = 0,
    Linear = 1,
    FastSnap = 2,
}

/// <summary>
/// Live Scene Snapshots &amp; Patch Morphing Controller (Scenes A - H).
/// Captures parameter &amp; bypass snapshots of every sibling module in the patch and either:
/// - Smoothly glides from the current patch state to any stored Scene (A..H) over Morph Time (0..8000 ms), OR
/// - Continuously crossfades the entire patch between Scene A and Scene B via slider or Morph CV!
/// Zero allocations and zero locks on the real-time audio thread; automatically yields manual knob control
/// the instant a morph finishes.
/// </summary>
public sealed class SceneMorphModule : ModuleBase, IGraphAwareModule, INodeIdRemappableModule
{
    public const int SceneCount = 8;

    public const int InMorphCv = 0;
    public const int InNextSceneTrig = 1;
    public const int InSceneSelectCv = 2;

    public const int OutMorphPosCv = 0;
    public const int OutSceneChangedTrig = 1;

    public const int ParamMorphAb = 0;
    public const int ParamMorphTimeMs = 1;
    public const int ParamMorphCurve = 2;
    public const int ParamSceneA = 3;
    public const int ParamSceneB = 4;
    public const int ParamMorphCvDepth = 5;

    public static readonly string[] SceneLabels = ["A", "B", "C", "D", "E", "F", "G", "H"];

    public static readonly string[] CurveLabels =
    [
        "Smooth S-Curve",
        "Linear",
        "Fast Snap",
    ];

    private sealed class SceneSlotData
    {
        public bool HasData;
        public string Name = string.Empty;
        // Key = (NodeId, ParamKey) -> value; separate map for Bypassed
        public readonly Dictionary<int, Dictionary<string, float>> NodeParams = [];
        public readonly Dictionary<int, bool> NodeBypassed = [];
    }

    private readonly struct CompiledSceneParam
    {
        public readonly IAudioModule Target;
        public readonly int ParamIndex;
        public readonly bool IsLog;
        public readonly bool IsDiscrete;
        public readonly float Value;

        public CompiledSceneParam(IAudioModule target, int paramIndex, bool isLog, bool isDiscrete, float value)
        {
            Target = target;
            ParamIndex = paramIndex;
            IsLog = isLog;
            IsDiscrete = isDiscrete;
            Value = value;
        }
    }

    private readonly struct CompiledSceneBypass
    {
        public readonly IAudioModule Target;
        public readonly bool Bypassed;

        public CompiledSceneBypass(IAudioModule target, bool bypassed)
        {
            Target = target;
            Bypassed = bypassed;
        }
    }

    private sealed class CompiledSceneSlot
    {
        public readonly CompiledSceneParam[] Params;
        public readonly CompiledSceneBypass[] Bypasses;

        public CompiledSceneSlot(CompiledSceneParam[] @params, CompiledSceneBypass[] bypasses)
        {
            Params = @params;
            Bypasses = bypasses;
        }
    }

    private readonly struct CompiledParamTarget
    {
        public readonly IAudioModule Target;
        public readonly int ParamIndex;
        public readonly bool IsLog;
        public readonly bool IsDiscrete;
        public readonly float ValA;
        public readonly float ValB;

        public CompiledParamTarget(IAudioModule target, int paramIndex, bool isLog, bool isDiscrete, float valA, float valB)
        {
            Target = target;
            ParamIndex = paramIndex;
            IsLog = isLog;
            IsDiscrete = isDiscrete;
            ValA = valA;
            ValB = valB;
        }
    }

    private readonly struct CompiledBypassTarget
    {
        public readonly IAudioModule Target;
        public readonly bool BypassA;
        public readonly bool BypassB;

        public CompiledBypassTarget(IAudioModule target, bool bypassA, bool bypassB)
        {
            Target = target;
            BypassA = bypassA;
            BypassB = bypassB;
        }
    }

    private sealed class CompiledMorphPlan
    {
        public static readonly CompiledMorphPlan Empty = new([], []);
        public readonly CompiledParamTarget[] Params;
        public readonly CompiledBypassTarget[] Bypasses;

        public CompiledMorphPlan(CompiledParamTarget[] @params, CompiledBypassTarget[] bypasses)
        {
            Params = @params;
            Bypasses = bypasses;
        }
    }

    private readonly object _sceneLock = new();
    private readonly SceneSlotData[] _slots = new SceneSlotData[SceneCount];
    private IAudioModule[] _boundModules = [];

    // Lock-free compiled plans consumed on the real-time audio thread
    private readonly CompiledSceneSlot?[] _compiledSlots = new CompiledSceneSlot?[SceneCount];
    private CompiledMorphPlan _abPlan = CompiledMorphPlan.Empty;
    private CompiledMorphPlan _recallPlan = CompiledMorphPlan.Empty;
    private CompiledParamTarget[] _cvRecallParamScratch = [];
    private CompiledBypassTarget[] _cvRecallBypassScratch = [];
    private int _cvRecallParamCount;
    private int _cvRecallBypassCount;
    private int _useCvRecallScratch;

    // Recall transition state (lock-free atomic handoff from UI/CV to audio thread)
    private int _recallActive;
    private float _recallProgress;
    private float _recallDurationSec;
    private int _activeSceneIndex = -1;

    // Continuous A/B crossfade change tracking (only writes targets when moved -> manual knob edits stay free!)
    private float _lastAppliedAbMorph = -1f;
    private bool _prevNextTrigHigh;
    private int _lastSelectCvSlot = -1;
    private int _sceneChangedTrigSamples;

    private float _liveMorphPos;

    public override string TypeId => "scene_morph";
    public override string DisplayName => "Scene Snapshots & Morph";
    public override ModuleCategory Category => ModuleCategory.Cv;

    public int ActiveSceneIndex => Volatile.Read(ref _activeSceneIndex);
    public bool IsRecallMorphing => Volatile.Read(ref _recallActive) != 0;
    public float LiveMorphPos => Volatile.Read(ref _liveMorphPos);

    public SceneMorphModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InMorphCv, "Morph A<->B CV", PortKind.Cv, PortDirection.Input, "Continuously morphs every knob across the patch between Scene A and Scene B"),
                new PortDescriptor(InNextSceneTrig, "Next Scene Trig", PortKind.Cv, PortDirection.Input, "Rising trigger cycles smoothly to the next stored scene"),
                new PortDescriptor(InSceneSelectCv, "Scene Select CV", PortKind.Cv, PortDirection.Input, "0..1 CV selects and glides between stored scenes A-H"),
            ],
            [
                new PortDescriptor(OutMorphPosCv, "Morph Pos CV", PortKind.Cv, PortDirection.Output, "Live [0..1] morph progress output"),
                new PortDescriptor(OutSceneChangedTrig, "Scene Trig Out", PortKind.Cv, PortDirection.Output, "5 ms pulse whenever a new scene recall begins"),
            ],
            [
                new ParameterDescriptor(ParamMorphAb, "morph_ab", "Morph A <-> B", 0f, 1f, 0f),
                new ParameterDescriptor(ParamMorphTimeMs, "morph_time_ms", "Recall Glide", 0f, 8000f, 450f, "ms"),
                new ParameterDescriptor(ParamMorphCurve, "morph_curve", "Morph Curve", 0f, 2f, 0f, "", ParameterScale.Enum, CurveLabels),
                new ParameterDescriptor(ParamSceneA, "scene_a", "Morph Scene A", 0f, SceneCount - 1, 0f, "", ParameterScale.Enum, SceneLabels),
                new ParameterDescriptor(ParamSceneB, "scene_b", "Morph Scene B", 0f, SceneCount - 1, 1f, "", ParameterScale.Enum, SceneLabels),
                new ParameterDescriptor(ParamMorphCvDepth, "morph_cv_depth", "Morph CV Depth", -1f, 1f, 1.0f),
            ])
    {
        for (int i = 0; i < SceneCount; i++)
        {
            _slots[i] = new SceneSlotData { Name = $"Scene {SceneLabels[i]}" };
        }
    }

    public bool HasScene(int slotIndex)
    {
        if ((uint)slotIndex >= SceneCount) return false;
        lock (_sceneLock) return _slots[slotIndex].HasData;
    }

    public string GetSceneName(int slotIndex)
    {
        if ((uint)slotIndex >= SceneCount) return string.Empty;
        lock (_sceneLock) return _slots[slotIndex].Name;
    }

    public int StoredSceneCount
    {
        get
        {
            lock (_sceneLock)
            {
                int c = 0;
                for (int i = 0; i < SceneCount; i++)
                {
                    if (_slots[i].HasData) c++;
                }
                return c;
            }
        }
    }

    public void BindGraphSnapshot(IReadOnlyList<IAudioModule> allModules)
    {
        IAudioModule[] copy = new IAudioModule[allModules.Count];
        for (int i = 0; i < allModules.Count; i++)
        {
            copy[i] = allModules[i];
        }
        Volatile.Write(ref _boundModules, copy);
        RebuildAllCompiledPlans();
    }

    /// <summary>
    /// Captures all sibling module parameter values &amp; bypass states into Scene slot <paramref name="slotIndex"/> (0..7).
    /// </summary>
    public bool StoreScene(int slotIndex, string? customName = null)
    {
        if ((uint)slotIndex >= SceneCount) return false;

        IAudioModule[] modules = Volatile.Read(ref _boundModules);
        lock (_sceneLock)
        {
            SceneSlotData slot = _slots[slotIndex];
            slot.NodeParams.Clear();
            slot.NodeBypassed.Clear();

            for (int m = 0; m < modules.Length; m++)
            {
                IAudioModule mod = modules[m];
                if (mod.Id == Id || mod is SceneMorphModule)
                {
                    continue;
                }

                var pMap = new Dictionary<string, float>(mod.Parameters.Count);
                for (int p = 0; p < mod.Parameters.Count; p++)
                {
                    pMap[mod.Parameters[p].Key] = mod.GetParameter(p);
                }
                slot.NodeParams[mod.Id] = pMap;
                if (mod.SupportsBypass)
                {
                    slot.NodeBypassed[mod.Id] = mod.Bypassed;
                }
            }

            slot.HasData = true;
            if (!string.IsNullOrWhiteSpace(customName))
            {
                slot.Name = customName.Trim();
            }
        }

        Volatile.Write(ref _activeSceneIndex, slotIndex);
        RebuildAllCompiledPlans();
        return true;
    }

    public void ClearScene(int slotIndex)
    {
        if ((uint)slotIndex >= SceneCount) return;
        lock (_sceneLock)
        {
            SceneSlotData slot = _slots[slotIndex];
            slot.HasData = false;
            slot.NodeParams.Clear();
            slot.NodeBypassed.Clear();
            slot.Name = $"Scene {SceneLabels[slotIndex]}";
        }
        if (ActiveSceneIndex == slotIndex)
        {
            Volatile.Write(ref _activeSceneIndex, -1);
        }
        RebuildAllCompiledPlans();
    }

    public void RemapNodeIds(IReadOnlyDictionary<int, int> nodeIdMap)
    {
        ArgumentNullException.ThrowIfNull(nodeIdMap);
        lock (_sceneLock)
        {
            for (int s = 0; s < SceneCount; s++)
            {
                SceneSlotData slot = _slots[s];
                if (!slot.HasData) continue;

                var remappedParams = new Dictionary<int, Dictionary<string, float>>(slot.NodeParams.Count);
                foreach ((int oldId, Dictionary<string, float> pMap) in slot.NodeParams)
                {
                    int targetId = nodeIdMap.TryGetValue(oldId, out int mappedId) ? mappedId : oldId;
                    remappedParams[targetId] = pMap;
                }
                slot.NodeParams.Clear();
                foreach ((int k, Dictionary<string, float> v) in remappedParams) slot.NodeParams[k] = v;

                var remappedBypass = new Dictionary<int, bool>(slot.NodeBypassed.Count);
                foreach ((int oldId, bool byp) in slot.NodeBypassed)
                {
                    int targetId = nodeIdMap.TryGetValue(oldId, out int mappedId) ? mappedId : oldId;
                    remappedBypass[targetId] = byp;
                }
                slot.NodeBypassed.Clear();
                foreach ((int k, bool v) in remappedBypass) slot.NodeBypassed[k] = v;
            }
        }
        RebuildAllCompiledPlans();
    }

    /// <summary>
    /// Initiates a smooth glide (or instant recall if MorphTimeMs == 0) from live patch values to Scene <paramref name="slotIndex"/>.
    /// </summary>
    public bool RecallScene(int slotIndex, bool instant = false)
    {
        if ((uint)slotIndex >= SceneCount) return false;

        IAudioModule[] modules = Volatile.Read(ref _boundModules);
        CompiledMorphPlan plan;

        lock (_sceneLock)
        {
            SceneSlotData targetSlot = _slots[slotIndex];
            if (!targetSlot.HasData) return false;

            var paramTargets = new List<CompiledParamTarget>(64);
            var bypassTargets = new List<CompiledBypassTarget>(16);

            for (int m = 0; m < modules.Length; m++)
            {
                IAudioModule mod = modules[m];
                if (mod.Id == Id || mod is SceneMorphModule) continue;

                if (targetSlot.NodeParams.TryGetValue(mod.Id, out Dictionary<string, float>? savedParams))
                {
                    for (int p = 0; p < mod.Parameters.Count; p++)
                    {
                        ParameterDescriptor desc = mod.Parameters[p];
                        if (!savedParams.TryGetValue(desc.Key, out float targetVal)) continue;

                        float curVal = mod.GetParameter(p);
                        bool isDiscrete = desc.Scale is ParameterScale.Bool or ParameterScale.Enum;
                        bool isLog = desc.Scale == ParameterScale.Logarithmic && curVal > 0f && targetVal > 0f;
                        paramTargets.Add(new CompiledParamTarget(mod, p, isLog, isDiscrete, curVal, targetVal));
                    }
                }

                if (mod.SupportsBypass && targetSlot.NodeBypassed.TryGetValue(mod.Id, out bool targetByp))
                {
                    bypassTargets.Add(new CompiledBypassTarget(mod, mod.Bypassed, targetByp));
                }
            }

            plan = new CompiledMorphPlan(paramTargets.ToArray(), bypassTargets.ToArray());
        }

        Volatile.Write(ref _activeSceneIndex, slotIndex);
        float glideSec = instant ? 0f : Math.Clamp(GetParameter(ParamMorphTimeMs), 0f, 8000f) * 0.001f;

        if (glideSec <= 0.001f)
        {
            ApplyPlan(plan, 1.0f);
            Volatile.Write(ref _recallActive, 0);
            Volatile.Write(ref _liveMorphPos, 1.0f);
            Volatile.Write(ref _sceneChangedTrigSamples, Math.Max(8, (int)(SampleRate * 0.005)));
            return true;
        }

        Volatile.Write(ref _recallPlan, plan);
        Volatile.Write(ref _useCvRecallScratch, 0);
        Volatile.Write(ref _recallDurationSec, glideSec);
        Volatile.Write(ref _recallProgress, 0f);
        Volatile.Write(ref _recallActive, 1);
        Volatile.Write(ref _sceneChangedTrigSamples, Math.Max(8, (int)(SampleRate * 0.005)));
        return true;
    }

    /// <summary>
    /// Lock-free, zero-allocation scene recall used when triggered by audio-rate CV inside Process().
    /// </summary>
    private void TriggerCvRecallLockFree(int slotIndex, int sampleRate)
    {
        if ((uint)slotIndex >= SceneCount) return;
        CompiledSceneSlot? slot = Volatile.Read(ref _compiledSlots[slotIndex]);
        if (slot is null) return;

        CompiledParamTarget[] pScratch = Volatile.Read(ref _cvRecallParamScratch);
        CompiledBypassTarget[] bScratch = Volatile.Read(ref _cvRecallBypassScratch);
        int pCount = Math.Min(slot.Params.Length, pScratch.Length);
        int bCount = Math.Min(slot.Bypasses.Length, bScratch.Length);

        for (int i = 0; i < pCount; i++)
        {
            ref readonly CompiledSceneParam src = ref slot.Params[i];
            float curVal = src.Target.GetParameter(src.ParamIndex);
            bool isLog = src.IsLog && curVal > 0f && src.Value > 0f;
            pScratch[i] = new CompiledParamTarget(src.Target, src.ParamIndex, isLog, src.IsDiscrete, curVal, src.Value);
        }

        for (int i = 0; i < bCount; i++)
        {
            ref readonly CompiledSceneBypass src = ref slot.Bypasses[i];
            bScratch[i] = new CompiledBypassTarget(src.Target, src.Target.Bypassed, src.Bypassed);
        }

        Volatile.Write(ref _activeSceneIndex, slotIndex);
        Volatile.Write(ref _sceneChangedTrigSamples, Math.Max(8, (int)(sampleRate * 0.005)));

        float glideSec = Math.Clamp(GetParameter(ParamMorphTimeMs), 0f, 8000f) * 0.001f;
        if (glideSec <= 0.001f)
        {
            ApplyTargets(pScratch, pCount, bScratch, bCount, 1.0f);
            Volatile.Write(ref _recallActive, 0);
            Volatile.Write(ref _liveMorphPos, 1.0f);
            return;
        }

        _cvRecallParamCount = pCount;
        _cvRecallBypassCount = bCount;
        Volatile.Write(ref _useCvRecallScratch, 1);
        Volatile.Write(ref _recallDurationSec, glideSec);
        Volatile.Write(ref _recallProgress, 0f);
        Volatile.Write(ref _recallActive, 1);
    }

    private void RecallNextStoredSceneLockFree(int sampleRate)
    {
        int start = ActiveSceneIndex;
        for (int offset = 1; offset <= SceneCount; offset++)
        {
            int cand = ((start + offset) % SceneCount + SceneCount) % SceneCount;
            if (Volatile.Read(ref _compiledSlots[cand]) is not null)
            {
                TriggerCvRecallLockFree(cand, sampleRate);
                return;
            }
        }
    }

    public bool RecallNextStoredScene()
    {
        int start = ActiveSceneIndex;
        for (int offset = 1; offset <= SceneCount; offset++)
        {
            int cand = ((start + offset) % SceneCount + SceneCount) % SceneCount;
            if (HasScene(cand))
            {
                return RecallScene(cand);
            }
        }
        return false;
    }

    protected override void OnParameterChanged(int paramIndex, float value)
    {
        if (paramIndex is ParamSceneA or ParamSceneB)
        {
            RebuildAbMorphPlan();
            _lastAppliedAbMorph = -1f;
        }
    }

    private void RebuildAllCompiledPlans()
    {
        IAudioModule[] modules = Volatile.Read(ref _boundModules);
        int maxParams = 0;
        int maxBypasses = 0;
        for (int m = 0; m < modules.Length; m++)
        {
            if (modules[m].Id == Id || modules[m] is SceneMorphModule) continue;
            maxParams += modules[m].Parameters.Count;
            if (modules[m].SupportsBypass) maxBypasses++;
        }

        if (_cvRecallParamScratch.Length < maxParams)
        {
            Volatile.Write(ref _cvRecallParamScratch, new CompiledParamTarget[Math.Max(16, maxParams)]);
        }
        if (_cvRecallBypassScratch.Length < maxBypasses)
        {
            Volatile.Write(ref _cvRecallBypassScratch, new CompiledBypassTarget[Math.Max(8, maxBypasses)]);
        }

        lock (_sceneLock)
        {
            for (int s = 0; s < SceneCount; s++)
            {
                SceneSlotData slot = _slots[s];
                if (!slot.HasData)
                {
                    Volatile.Write(ref _compiledSlots[s], null);
                    continue;
                }

                var pList = new List<CompiledSceneParam>(maxParams);
                var bList = new List<CompiledSceneBypass>(maxBypasses);
                for (int m = 0; m < modules.Length; m++)
                {
                    IAudioModule mod = modules[m];
                    if (mod.Id == Id || mod is SceneMorphModule) continue;

                    if (slot.NodeParams.TryGetValue(mod.Id, out Dictionary<string, float>? savedParams))
                    {
                        for (int p = 0; p < mod.Parameters.Count; p++)
                        {
                            ParameterDescriptor desc = mod.Parameters[p];
                            if (!savedParams.TryGetValue(desc.Key, out float v)) continue;
                            bool isDiscrete = desc.Scale is ParameterScale.Bool or ParameterScale.Enum;
                            bool isLog = desc.Scale == ParameterScale.Logarithmic;
                            pList.Add(new CompiledSceneParam(mod, p, isLog, isDiscrete, v));
                        }
                    }

                    if (mod.SupportsBypass && slot.NodeBypassed.TryGetValue(mod.Id, out bool byp))
                    {
                        bList.Add(new CompiledSceneBypass(mod, byp));
                    }
                }

                Volatile.Write(ref _compiledSlots[s], new CompiledSceneSlot(pList.ToArray(), bList.ToArray()));
            }
        }

        RebuildAbMorphPlan();
    }

    private void RebuildAbMorphPlan()
    {
        int idxA = Math.Clamp((int)MathF.Round(GetParameter(ParamSceneA)), 0, SceneCount - 1);
        int idxB = Math.Clamp((int)MathF.Round(GetParameter(ParamSceneB)), 0, SceneCount - 1);
        IAudioModule[] modules = Volatile.Read(ref _boundModules);

        CompiledMorphPlan plan;
        lock (_sceneLock)
        {
            SceneSlotData slotA = _slots[idxA];
            SceneSlotData slotB = _slots[idxB];
            if (!slotA.HasData || !slotB.HasData)
            {
                plan = CompiledMorphPlan.Empty;
            }
            else
            {
                var paramTargets = new List<CompiledParamTarget>(64);
                var bypassTargets = new List<CompiledBypassTarget>(16);

                for (int m = 0; m < modules.Length; m++)
                {
                    IAudioModule mod = modules[m];
                    if (mod.Id == Id || mod is SceneMorphModule) continue;

                    slotA.NodeParams.TryGetValue(mod.Id, out Dictionary<string, float>? mapA);
                    slotB.NodeParams.TryGetValue(mod.Id, out Dictionary<string, float>? mapB);
                    if (mapA is not null && mapB is not null)
                    {
                        for (int p = 0; p < mod.Parameters.Count; p++)
                        {
                            ParameterDescriptor desc = mod.Parameters[p];
                            if (!mapA.TryGetValue(desc.Key, out float vA) || !mapB.TryGetValue(desc.Key, out float vB))
                            {
                                continue;
                            }

                            bool isDiscrete = desc.Scale is ParameterScale.Bool or ParameterScale.Enum;
                            bool isLog = desc.Scale == ParameterScale.Logarithmic && vA > 0f && vB > 0f;
                            paramTargets.Add(new CompiledParamTarget(mod, p, isLog, isDiscrete, vA, vB));
                        }
                    }

                    if (mod.SupportsBypass &&
                        slotA.NodeBypassed.TryGetValue(mod.Id, out bool bA) &&
                        slotB.NodeBypassed.TryGetValue(mod.Id, out bool bB))
                    {
                        bypassTargets.Add(new CompiledBypassTarget(mod, bA, bB));
                    }
                }

                plan = new CompiledMorphPlan(paramTargets.ToArray(), bypassTargets.ToArray());
            }
        }

        Volatile.Write(ref _abPlan, plan);
    }

    public override void Reset()
    {
        base.Reset();
        Volatile.Write(ref _recallActive, 0);
        _lastAppliedAbMorph = -1f;
        _prevNextTrigHigh = false;
        _lastSelectCvSlot = -1;
        Volatile.Write(ref _sceneChangedTrigSamples, 0);
    }

    public override void Process(in ProcessContext ctx)
    {
        CvBuffer posOut = ctx.GetCvOut(OutMorphPosCv);
        CvBuffer trigOut = ctx.GetCvOut(OutSceneChangedTrig);

        // 1) Next Scene Trigger CV
        if (ctx.IsInputConnected(InNextSceneTrig))
        {
            float[] trigVals = ctx.GetCvIn(InNextSceneTrig).Values;
            bool fired = false;
            for (int i = 0; i < ctx.BlockSize; i++)
            {
                bool high = trigVals[i] >= 0.5f;
                if (high && !_prevNextTrigHigh) fired = true;
                _prevNextTrigHigh = high;
            }
            if (fired)
            {
                RecallNextStoredSceneLockFree(ctx.SampleRate);
            }
        }
        else
        {
            _prevNextTrigHigh = false;
        }

        // 2) Scene Select CV (0..1 maps cleanly across stored scene slots)
        if (ctx.IsInputConnected(InSceneSelectCv))
        {
            float cv = Math.Clamp(ctx.GetCvIn(InSceneSelectCv).Values[0], 0f, 1f);
            int targetSlot = MapCvToStoredSlot(cv);
            if (targetSlot >= 0 && targetSlot != _lastSelectCvSlot)
            {
                _lastSelectCvSlot = targetSlot;
                TriggerCvRecallLockFree(targetSlot, ctx.SampleRate);
            }
        }
        else
        {
            _lastSelectCvSlot = -1;
        }

        var curve = (SceneMorphCurve)Math.Clamp((int)MathF.Round(GetParameter(ParamMorphCurve)), 0, 2);
        float blockSec = (float)ctx.BlockSize / ctx.SampleRate;
        float outPos;

        // 3) Active timed Recall Glide takes priority while running; otherwise handle continuous A<->B Morph
        if (Volatile.Read(ref _recallActive) != 0)
        {
            float dur = MathF.Max(0.001f, Volatile.Read(ref _recallDurationSec));
            float nextProg = Math.Clamp(Volatile.Read(ref _recallProgress) + blockSec / dur, 0f, 1f);
            Volatile.Write(ref _recallProgress, nextProg);

            float shaped = ShapeCurve(nextProg, curve);
            if (Volatile.Read(ref _useCvRecallScratch) != 0)
            {
                ApplyTargets(Volatile.Read(ref _cvRecallParamScratch), _cvRecallParamCount, Volatile.Read(ref _cvRecallBypassScratch), _cvRecallBypassCount, shaped);
            }
            else
            {
                CompiledMorphPlan plan = Volatile.Read(ref _recallPlan);
                ApplyPlan(plan, shaped);
            }
            outPos = shaped;

            if (nextProg >= 1.0f)
            {
                Volatile.Write(ref _recallActive, 0);
            }
        }
        else
        {
            float baseMorph = Math.Clamp(GetParameter(ParamMorphAb), 0f, 1f);
            float cvDepth = GetParameter(ParamMorphCvDepth);
            float morphCv = ctx.IsInputConnected(InMorphCv) ? ctx.GetCvIn(InMorphCv).Values[0] * cvDepth : 0f;
            float targetMorph = Math.Clamp(baseMorph + morphCv, 0f, 1f);
            float shaped = ShapeCurve(targetMorph, curve);
            outPos = shaped;

            CompiledMorphPlan abPlan = Volatile.Read(ref _abPlan);
            if (abPlan.Params.Length > 0 && MathF.Abs(shaped - _lastAppliedAbMorph) > 1e-5f)
            {
                ApplyPlan(abPlan, shaped);
                _lastAppliedAbMorph = shaped;
            }
        }

        Array.Fill(posOut.Values, outPos);

        int rem = Volatile.Read(ref _sceneChangedTrigSamples);
        for (int i = 0; i < ctx.BlockSize; i++)
        {
            if (rem > 0)
            {
                trigOut.Values[i] = 1.0f;
                rem--;
            }
            else
            {
                trigOut.Values[i] = 0.0f;
            }
        }
        Volatile.Write(ref _sceneChangedTrigSamples, rem);
        Volatile.Write(ref _liveMorphPos, outPos);
        UpdateCvMeter(posOut);
    }

    private int MapCvToStoredSlot(float norm01)
    {
        // Fast lock-free stack-only scan across 8 slots
        Span<int> stored = stackalloc int[SceneCount];
        int count = 0;
        for (int i = 0; i < SceneCount; i++)
        {
            if (Volatile.Read(ref _compiledSlots[i]) is not null) stored[count++] = i;
        }
        if (count == 0) return -1;
        int idx = Math.Clamp((int)MathF.Floor(norm01 * count), 0, count - 1);
        return stored[idx];
    }

    private static float ShapeCurve(float t, SceneMorphCurve curve) => curve switch
    {
        SceneMorphCurve.SmoothSCurve => t * t * (3f - 2f * t), // Hermite smoothstep
        SceneMorphCurve.FastSnap => 1f - (1f - t) * (1f - t) * (1f - t),
        _ => t,
    };

    private static void ApplyPlan(CompiledMorphPlan plan, float t) =>
        ApplyTargets(plan.Params, plan.Params.Length, plan.Bypasses, plan.Bypasses.Length, t);

    private static void ApplyTargets(CompiledParamTarget[] pList, int pCount, CompiledBypassTarget[] bList, int bCount, float t)
    {
        for (int i = 0; i < pCount; i++)
        {
            ref readonly CompiledParamTarget entry = ref pList[i];
            float val;
            if (entry.IsDiscrete)
            {
                val = t < 0.5f ? entry.ValA : entry.ValB;
            }
            else if (entry.IsLog)
            {
                // Geometric/logarithmic interpolation for Hz frequency sliders -> musical sweep!
                val = entry.ValA * MathF.Pow(entry.ValB / entry.ValA, t);
            }
            else
            {
                val = entry.ValA + (entry.ValB - entry.ValA) * t;
            }
            entry.Target.SetParameter(entry.ParamIndex, val);
        }

        for (int i = 0; i < bCount; i++)
        {
            ref readonly CompiledBypassTarget entry = ref bList[i];
            entry.Target.Bypassed = t < 0.5f ? entry.BypassA : entry.BypassB;
        }
    }

    public override void WriteCustomState(Utf8JsonWriter writer)
    {
        lock (_sceneLock)
        {
            writer.WriteStartArray("scenes");
            for (int s = 0; s < SceneCount; s++)
            {
                SceneSlotData slot = _slots[s];
                writer.WriteStartObject();
                writer.WriteBoolean("hasData", slot.HasData);
                writer.WriteString("name", slot.Name);
                if (slot.HasData)
                {
                    writer.WriteStartObject("nodes");
                    foreach ((int nodeId, Dictionary<string, float> pMap) in slot.NodeParams)
                    {
                        writer.WriteStartObject(nodeId.ToString());
                        foreach ((string k, float v) in pMap)
                        {
                            writer.WriteNumber(k, v);
                        }
                        writer.WriteEndObject();
                    }
                    writer.WriteEndObject();

                    writer.WriteStartObject("bypasses");
                    foreach ((int nodeId, bool byp) in slot.NodeBypassed)
                    {
                        writer.WriteBoolean(nodeId.ToString(), byp);
                    }
                    writer.WriteEndObject();
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
    }

    public override void ReadCustomState(JsonElement element)
    {
        if (!element.TryGetProperty("scenes", out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        lock (_sceneLock)
        {
            int idx = 0;
            foreach (JsonElement scEl in arr.EnumerateArray())
            {
                if (idx >= SceneCount) break;
                SceneSlotData slot = _slots[idx++];
                slot.NodeParams.Clear();
                slot.NodeBypassed.Clear();
                slot.HasData = scEl.TryGetProperty("hasData", out JsonElement hd) && hd.ValueKind == JsonValueKind.True;
                slot.Name = scEl.TryGetProperty("name", out JsonElement nm) && nm.ValueKind == JsonValueKind.String
                    ? nm.GetString() ?? $"Scene {SceneLabels[idx - 1]}"
                    : $"Scene {SceneLabels[idx - 1]}";

                if (slot.HasData && scEl.TryGetProperty("nodes", out JsonElement nodesEl) && nodesEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty nodeProp in nodesEl.EnumerateObject())
                    {
                        if (!int.TryParse(nodeProp.Name, out int nodeId) || nodeProp.Value.ValueKind != JsonValueKind.Object) continue;
                        var pMap = new Dictionary<string, float>();
                        foreach (JsonProperty pProp in nodeProp.Value.EnumerateObject())
                        {
                            if (pProp.Value.TryGetSingle(out float fv))
                            {
                                pMap[pProp.Name] = fv;
                            }
                        }
                        slot.NodeParams[nodeId] = pMap;
                    }
                }

                if (slot.HasData && scEl.TryGetProperty("bypasses", out JsonElement bypEl) && bypEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty bProp in bypEl.EnumerateObject())
                    {
                        if (int.TryParse(bProp.Name, out int nodeId))
                        {
                            slot.NodeBypassed[nodeId] = bProp.Value.ValueKind == JsonValueKind.True;
                        }
                    }
                }
            }
        }

        RebuildAllCompiledPlans();
    }
}
