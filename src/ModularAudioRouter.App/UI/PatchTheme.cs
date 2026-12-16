using Hexa.NET.ImGui;
using ImPatch;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.App.UI;

/// <summary>
/// Configures ImPatch using its built-in StyleColorsDark() defaults cleanly,
/// paired with signal-shape grammar (Circle = Audio, Triangle = CV) and ImGui custom widget colors.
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
