using System.Globalization;
using System.Numerics;
using Hexa.NET.ImGui;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.App.UI.Widgets;

/// <summary>
/// Root-level floating numeric input popup triggered by double-clicking any module slider.
/// Preserves the pre-click value so click #1 of a double-click never jumps the parameter,
/// validates type/range live as you type, supports audio shortcuts (1.5k, 50%, A4/C#3),
/// and clamps out-of-range numbers with a live amber warning.
/// </summary>
public static class ValueInputPopup
{
    private const string PopupId = "##ModuleValueInputPopup";

    // Pre-click value snapshot preserved across the full double-click window so click #1 never jumps the parameter
    private static uint _stableItemId;
    private static float _stableValue;
    private static uint _click1ItemId;
    private static float _click1PreValue;
    private static double _click1Time = -10.0;

    // Active popup state
    private static bool _openPending;
    private static bool _focusInput;
    private static Vector2 _anchorPos;
    private static string _title = string.Empty;
    private static string _buffer = string.Empty;
    private static float _min;
    private static float _max;
    private static float? _defaultValue;
    private static ValueInputKind _kind;
    private static string _unit = string.Empty;
    private static Action<float>? _applyCallback;
    private static bool _commitUndoOnApply = true;

    public static bool IsOpen => _openPending || ImGui.IsPopupOpen(PopupId);

    /// <summary>
    /// Attaches double-click numeric entry to the ImGui slider submitted immediately before this call.
    /// Returns true on the exact frame the double-click popup opens (allowing callers to skip click-1 undo commits).
    /// </summary>
    public static bool AttachToLastSlider(
        string title,
        float currentValue,
        float min,
        float max,
        float? defaultValue,
        ValueInputKind kind,
        string? unit,
        Action<float> applyValue,
        bool commitUndo = true)
    {
        uint itemId = ImGui.GetItemID();
        bool hovered = ImGui.IsItemHovered();
        double now = ImGui.GetTime();
        double dblWindow = Math.Max(0.30, ImGui.GetIO().MouseDoubleClickTime + 0.05);

        // Capture untouched resting value while hovering outside an active double-click sequence
        if (hovered && !ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            bool insideSameItemDblWindow = itemId == _click1ItemId && (now - _click1Time) <= dblWindow;
            if (!insideSameItemDblWindow)
            {
                _stableItemId = itemId;
                _stableValue = currentValue;
            }
        }

        // On click #1 press, freeze the pre-click value for the duration of the double-click window
        if (ImGui.IsItemActivated() && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            bool isSecondClick = itemId == _click1ItemId && (now - _click1Time) <= dblWindow;
            if (!isSecondClick)
            {
                _click1ItemId = itemId;
                _click1PreValue = _stableItemId == itemId ? _stableValue : currentValue;
                _click1Time = now;
            }
        }

        if (hovered && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
        {
            float initialValue = _click1ItemId == itemId ? _click1PreValue : currentValue;
            // Restore the untouched pre-click value so click #1 never shifts the parameter
            if (_click1ItemId == itemId && MathF.Abs(currentValue - initialValue) > 1e-6f)
            {
                applyValue(initialValue);
            }

            _click1ItemId = 0;
            Open(
                title,
                initialValue,
                min,
                max,
                defaultValue,
                kind,
                unit,
                applyValue,
                commitUndo,
                ImGui.GetMousePos() + new Vector2(8f, 8f));
            return true;
        }

        return false;
    }

    public static void Open(
        string title,
        float initialValue,
        float min,
        float max,
        float? defaultValue,
        ValueInputKind kind,
        string? unit,
        Action<float> applyValue,
        bool commitUndo,
        Vector2 screenAnchor)
    {
        _title = title;
        _min = min;
        _max = max;
        _defaultValue = defaultValue;
        _kind = kind;
        _unit = unit ?? string.Empty;
        _applyCallback = applyValue;
        _commitUndoOnApply = commitUndo;
        _anchorPos = screenAnchor;
        _buffer = kind == ValueInputKind.Integer
            ? ((int)MathF.Round(initialValue)).ToString(CultureInfo.InvariantCulture)
            : FormatEditableNumber(initialValue);
        _openPending = true;
        _focusInput = true;
    }

    /// <summary>
    /// Renders the floating numeric input popup at root window level (outside ImPatch node clipping).
    /// </summary>
    public static void Render(AppController controller)
    {
        if (_openPending)
        {
            _openPending = false;
            ImGui.SetNextWindowPos(_anchorPos, ImGuiCond.Appearing);
            ImGui.OpenPopup(PopupId);
        }

        if (!ImGui.BeginPopup(PopupId, ImGuiWindowFlags.AlwaysAutoResize))
        {
            return;
        }

        ImGui.TextUnformatted(_title);
        ImGui.TextDisabled(BuildRangeHint());
        ImGui.Separator();

        if (_focusInput)
        {
            ImGui.SetKeyboardFocusHere(0);
            _focusInput = false;
        }

        ImGui.SetNextItemWidth(240f);
        bool enterPressed = ImGui.InputText(
            "##val_input",
            ref _buffer,
            64,
            ImGuiInputTextFlags.AutoSelectAll | ImGuiInputTextFlags.EnterReturnsTrue);

        ValueParseResult parsed = ParameterValueParser.TryParse(_buffer, _min, _max, _kind, _unit);

        if (!parsed.IsValid)
        {
            ImGui.TextColored(new Vector4(1.0f, 0.42f, 0.42f, 1.0f), parsed.Message ?? "Invalid value.");
        }
        else if (parsed.WasClamped)
        {
            if (!string.IsNullOrEmpty(parsed.ParsedHint))
            {
                ImGui.TextColored(new Vector4(0.45f, 0.90f, 0.65f, 1.0f), parsed.ParsedHint);
            }
            ImGui.TextColored(new Vector4(1.0f, 0.82f, 0.32f, 1.0f), parsed.Message ?? "Value will be clamped.");
        }
        else if (!string.IsNullOrEmpty(parsed.ParsedHint))
        {
            ImGui.TextColored(new Vector4(0.45f, 0.90f, 0.65f, 1.0f), parsed.ParsedHint);
        }

        if (enterPressed)
        {
            if (parsed.IsValid)
            {
                ApplyAndClose(controller, parsed.ClampedValue);
            }
            else
            {
                // Keep popup open & re-focus input so the user can fix the typo immediately
                _focusInput = true;
            }
        }

        ImGui.Spacing();
        ImGui.BeginDisabled(!parsed.IsValid);
        if (ImGui.Button("Apply", new Vector2(74f, 0f)))
        {
            ApplyAndClose(controller, parsed.ClampedValue);
        }
        ImGui.EndDisabled();

        if (_defaultValue.HasValue)
        {
            ImGui.SameLine();
            if (ImGui.Button("Default", new Vector2(74f, 0f)))
            {
                ApplyAndClose(controller, Math.Clamp(_defaultValue.Value, _min, _max));
            }
        }

        ImGui.SameLine();
        if (ImGui.Button("Cancel", new Vector2(74f, 0f)) || ImGui.IsKeyPressed(ImGuiKey.Escape))
        {
            _applyCallback = null;
            ImGui.CloseCurrentPopup();
        }

        ImGui.EndPopup();
    }

    private static void ApplyAndClose(AppController controller, float value)
    {
        _applyCallback?.Invoke(value);
        if (_commitUndoOnApply)
        {
            controller.CommitUndoSnapshot();
        }
        _applyCallback = null;
        ImGui.CloseCurrentPopup();
    }

    private static string BuildRangeHint()
    {
        if (_kind == ValueInputKind.Integer)
        {
            return $"Whole number: {(int)MathF.Round(_min)} .. {(int)MathF.Round(_max)}";
        }

        string unitLower = _unit.Trim().ToLowerInvariant();
        string baseRange = $"Range: {ParameterValueParser.FormatValue(_min, _unit)} .. {ParameterValueParser.FormatValue(_max, _unit)}";
        if (unitLower == "hz")
        {
            return $"{baseRange}  (e.g. 440, 1.5k, A4)";
        }
        if (_min >= -1.01f && _max <= 1.01f)
        {
            return $"{baseRange}  (e.g. 0.5 or 50%)";
        }
        if (unitLower == "ms")
        {
            return $"{baseRange}  (e.g. 250 or 1.2s)";
        }
        return baseRange;
    }

    private static string FormatEditableNumber(float v)
    {
        if (MathF.Abs(v) < 1e-5f) return "0";
        return MathF.Abs(v) >= 100f
            ? v.ToString("0.##", CultureInfo.InvariantCulture)
            : v.ToString("0.###", CultureInfo.InvariantCulture);
    }
}
