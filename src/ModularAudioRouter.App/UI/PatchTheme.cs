using System.Numerics;
using Hexa.NET.ImGui;
using ImPatch;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.App.UI;

/// <summary>
/// Configures ImPatch using its built-in StyleColorsDark() defaults cleanly,
/// paired with signal-shape grammar (Circle = Audio, Triangle = CV), signal-coded Eurorack
/// cable colors with optional live activity glow, Sticky Note / Sub-Patch node themes,
/// and ImGui custom widget colors.
/// </summary>
public static class PatchTheme
{
    // ImGui DrawList widget colors (ABGR packed uints for meters, scope, and EQ response curve)
    public const uint MeterBg = 0xFF1A1A1E;
    public const uint MeterBorder = 0xFF42424C;
    public const uint MeterGreen = 0xFF5CE66B;
    public const uint MeterYellow = 0xFF38D4FF;
    public const uint MeterRed = 0xFF4444F5;
    public const uint MeterHold = 0xFFF0F0F5;

    public const uint ScopeBg = 0xFF14161A;
    public const uint ScopeGrid = 0xFF282C34;
    public const uint ScopeZeroLine = 0xFF444C5C;
    public const uint ScopeAudioTrace = 0xFFF0C842; // Crisp cyan-sky trace
    public const uint ScopeCvTrace = 0xFF3EA6FF;    // Warm amber trace

    public const uint EqBg = 0xFF14161A;
    public const uint EqGrid = 0xFF2B2F3A;
    public const uint EqZeroDb = 0xFF555E70;
    public const uint EqCurve = 0xFFF2C94C;
    public const uint EqFill = 0x33F2C94C;
    public const uint EqBandDot = 0xFF40B2FF;

    public static uint Rgba(byte r, byte g, byte b, byte a = 255) =>
        ((uint)a << 24) | ((uint)b << 16) | ((uint)g << 8) | r;

    public static Vector4 ToVec4(uint abgr) => new(
        (abgr & 0xFF) / 255f,
        ((abgr >> 8) & 0xFF) / 255f,
        ((abgr >> 16) & 0xFF) / 255f,
        ((abgr >> 24) & 0xFF) / 255f);

    public static void ApplyDefaultImPatchStyle()
    {
        NodeEditor.StyleColorsDark();
        ImPatchStyle style = NodeEditor.GetStyle();
        style.LinkThickness = 3.0f;
        style.LinkSlack = 0.08f; // Verified fractional cable sag (8%)

        ImPatchIO io = NodeEditor.GetIO();
        io.HoldLinksOnClick = true;
        io.EditableLinkPoints = true;
        io.LooseLinkEnds = true;
        io.LinkBranchModifier = ModifierKey.Shift; // Shift+drag off any cable to create an ImPatch junction branch!
        io.SwingingLinks = true;
        io.LinkDetachWithModifierClick = ModifierKey.Alt;
        io.MultipleSelectModifier = ModifierKey.Ctrl;
    }

    public static void SyncInteractivePreferences(AppController controller, float deltaTime)
    {
        ImPatchStyle style = NodeEditor.GetStyle();
        style.LinkSlack = controller.CableSagEnabled ? Math.Clamp(controller.CableSlackFraction, 0f, 0.35f) : 0f;

        ImPatchIO io = NodeEditor.GetIO();
        io.SwingingLinks = controller.CableSagEnabled && controller.CableSwingEnabled;
        io.LinkSwingStep = Math.Clamp(deltaTime, 1f / 240f, 1f / 20f);
    }

    public static PinShape GetPinShape(PortKind kind) =>
        kind == PortKind.Audio ? PinShape.CircleFilled : PinShape.TriangleFilled;

    public static (uint Normal, uint Hovered) GetPinColors(PortKind kind) =>
        kind == PortKind.Audio
            ? (Rgba(78, 186, 232), Rgba(130, 220, 255))
            : (Rgba(240, 174, 62), Rgba(255, 212, 118));

    public static uint GetCablePresetBaseRgb(CableColorPreset preset) => preset switch
    {
        CableColorPreset.Cyan => Rgba(64, 186, 232),
        CableColorPreset.Blue => Rgba(88, 138, 245),
        CableColorPreset.Amber => Rgba(238, 168, 56),
        CableColorPreset.Orange => Rgba(242, 122, 54),
        CableColorPreset.Red => Rgba(236, 82, 86),
        CableColorPreset.Green => Rgba(82, 204, 124),
        CableColorPreset.Purple => Rgba(186, 108, 242),
        CableColorPreset.Pink => Rgba(238, 108, 184),
        CableColorPreset.White => Rgba(226, 230, 238),
        CableColorPreset.Gray => Rgba(142, 148, 160),
        _ => Rgba(64, 186, 232),
    };

    public static (uint Link, uint Hovered, uint Selected) GetCableColors(
        PatchGraph graph,
        PatchCable cable,
        bool signalCoded,
        bool activityGlow)
    {
        PatchNode? srcNode = graph.FindNode(cable.SourceNodeId);
        PatchNode? dstNode = graph.FindNode(cable.TargetNodeId);

        PortKind srcKind = srcNode is not null && (uint)cable.SourcePortIndex < (uint)srcNode.Module.Outputs.Count
            ? srcNode.Module.Outputs[cable.SourcePortIndex].Kind
            : PortKind.Audio;
        PortKind dstKind = dstNode is not null && (uint)cable.TargetPortIndex < (uint)dstNode.Module.Inputs.Count
            ? dstNode.Module.Inputs[cable.TargetPortIndex].Kind
            : srcKind;

        uint baseCol = ResolveBaseCableColor(cable.ColorPreset, cable.IsFeedback, srcKind, dstKind, signalCoded);
        float glow = activityGlow ? ComputeQuantizedActivity(srcNode?.Module, srcKind) : 0f;
        return BuildCableStateColors(baseCol, glow);
    }

    public static (uint Link, uint Hovered, uint Selected) GetLooseCableColors(
        PatchGraph graph,
        LoosePatchCable loose,
        bool signalCoded,
        bool activityGlow)
    {
        PatchNode? srcNode = graph.FindNode(loose.SourceNodeId);
        PortKind srcKind = srcNode is not null && (uint)loose.SourcePortIndex < (uint)srcNode.Module.Outputs.Count
            ? srcNode.Module.Outputs[loose.SourcePortIndex].Kind
            : PortKind.Audio;

        uint baseCol = ResolveBaseCableColor(loose.ColorPreset, isFeedback: false, srcKind, srcKind, signalCoded);
        float glow = activityGlow ? ComputeQuantizedActivity(srcNode?.Module, srcKind) : 0f;
        return BuildCableStateColors(baseCol, glow);
    }

    public static (uint TitleBar, uint TitleBarHovered, uint TitleBarSelected, uint Body, uint BodyHovered, uint BodySelected) GetStickyNoteNodeColors(
        StickyNoteColor theme) => theme switch
    {
        StickyNoteColor.Amber => (
            Rgba(146, 108, 34), Rgba(170, 128, 44), Rgba(192, 146, 54),
            Rgba(44, 39, 28, 240), Rgba(52, 46, 33, 245), Rgba(60, 53, 38, 250)),
        StickyNoteColor.Teal => (
            Rgba(34, 122, 134), Rgba(44, 144, 158), Rgba(56, 166, 180),
            Rgba(26, 40, 44, 240), Rgba(31, 47, 52, 245), Rgba(36, 55, 62, 250)),
        StickyNoteColor.Rose => (
            Rgba(148, 56, 78), Rgba(172, 68, 92), Rgba(194, 80, 108),
            Rgba(44, 29, 34, 240), Rgba(52, 34, 40, 245), Rgba(60, 40, 47, 250)),
        StickyNoteColor.Violet => (
            Rgba(106, 68, 152), Rgba(124, 82, 174), Rgba(142, 96, 196),
            Rgba(36, 30, 46, 240), Rgba(43, 36, 55, 245), Rgba(50, 42, 64, 250)),
        StickyNoteColor.Sage => (
            Rgba(52, 126, 78), Rgba(64, 148, 94), Rgba(76, 168, 108),
            Rgba(28, 41, 33, 240), Rgba(33, 49, 39, 245), Rgba(39, 57, 46, 250)),
        _ => ( // Slate
            Rgba(76, 86, 102), Rgba(92, 104, 122), Rgba(108, 122, 142),
            Rgba(34, 37, 43, 240), Rgba(41, 45, 52, 245), Rgba(48, 53, 62, 250)),
    };

    public static (uint TitleBar, uint TitleBarHovered, uint TitleBarSelected) GetSubPatchTitleColors() => (
        Rgba(42, 118, 138),
        Rgba(54, 140, 164),
        Rgba(68, 162, 188));

    private static uint ResolveBaseCableColor(
        CableColorPreset preset,
        bool isFeedback,
        PortKind srcKind,
        PortKind dstKind,
        bool signalCoded)
    {
        if (preset != CableColorPreset.Auto)
        {
            return GetCablePresetBaseRgb(preset);
        }

        if (!signalCoded)
        {
            return isFeedback ? Rgba(236, 82, 86) : Rgba(61, 133, 224, 210);
        }

        if (isFeedback)
        {
            return Rgba(238, 86, 86); // Vivid coral-red for 1-block feedback loops
        }

        if (srcKind != dstKind)
        {
            return Rgba(196, 108, 244); // Electric violet for Audio <-> CV cross-patch
        }

        return srcKind == PortKind.Audio
            ? Rgba(62, 182, 232) // Crisp studio cyan for Stereo Audio
            : Rgba(240, 168, 54); // Warm Eurorack amber for Audio-Rate CV
    }

    /// <summary>
    /// Quantizes live audio/CV meter energy into 16 clean steps (exact 0 when silent)
    /// so FrameGuard still skips redundant GPU redraws when the patch is idle.
    /// </summary>
    private static float ComputeQuantizedActivity(IAudioModule? source, PortKind kind)
    {
        if (source is null) return 0f;

        float raw = kind == PortKind.Audio
            ? MathF.Max(source.MeterPeakLeft, source.MeterPeakRight)
            : MathF.Abs(source.MeterCv);

        if (raw < 0.008f) return 0f;

        float norm = kind == PortKind.Audio
            ? Math.Clamp(MathF.Pow(Math.Clamp(raw, 0f, 1.25f) / 1.0f, 0.55f), 0f, 1f)
            : Math.Clamp(raw, 0f, 1f);

        return MathF.Round(norm * 16f) / 16f;
    }

    private static (uint Link, uint Hovered, uint Selected) BuildCableStateColors(uint baseAbgr, float glow01)
    {
        byte r = (byte)(baseAbgr & 0xFF);
        byte g = (byte)((baseAbgr >> 8) & 0xFF);
        byte b = (byte)((baseAbgr >> 16) & 0xFF);

        // Subtle live brightness lift when signal flows (max +32% toward bright highlight)
        float boost = glow01 * 0.34f;
        byte lr = LerpByte(r, 255, boost);
        byte lg = LerpByte(g, 255, boost);
        byte lb = LerpByte(b, 255, boost);
        byte la = (byte)Math.Clamp((int)(210 + glow01 * 45f), 205, 255);

        uint normal = Rgba(lr, lg, lb, la);
        uint hovered = Rgba(LerpByte(r, 255, 0.38f), LerpByte(g, 255, 0.38f), LerpByte(b, 255, 0.38f), 255);
        uint selected = Rgba(LerpByte(r, 255, 0.58f), LerpByte(g, 255, 0.58f), LerpByte(b, 255, 0.58f), 255);
        return (normal, hovered, selected);
    }

    private static byte LerpByte(byte a, byte b, float t) =>
        (byte)Math.Clamp((int)MathF.Round(a + (b - a) * t), 0, 255);

    public static string GetCategoryTag(ModuleCategory category) => category switch
    {
        ModuleCategory.Input => "[IN]",
        ModuleCategory.Cv => "[CV]",
        ModuleCategory.Effect => "[FX]",
        ModuleCategory.Utility => "[UTL]",
        ModuleCategory.Monitor => "[MON]",
        ModuleCategory.Output => "[OUT]",
        _ => "[MOD]",
    };
}
