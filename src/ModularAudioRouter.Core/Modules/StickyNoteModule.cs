using System.Text.Json;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public enum StickyNoteColor
{
    Slate = 0,
    Amber = 1,
    Teal = 2,
    Rose = 3,
    Violet = 4,
    Sage = 5,
}

public enum StickyNoteSizePreset
{
    Compact = 0,
    Medium = 1,
    Wide = 2,
}

/// <summary>
/// Zero-CPU canvas annotation card for documenting signal flow, tuning notes, and performance cues.
/// Participates seamlessly in ImPatch selection, dragging, copy/paste, Rack snippets, Undo/Redo, and JSON patches.
/// </summary>
public sealed class StickyNoteModule : ModuleBase
{
    public const int MaxTextLength = 2048;

    private string _noteText = "Patch notes:\n- Tip: Right-click title to rename\n- Use color tags to group sections";
    private StickyNoteColor _colorTheme = StickyNoteColor.Amber;
    private StickyNoteSizePreset _sizePreset = StickyNoteSizePreset.Medium;

    public override string TypeId => "sticky_note";
    public override string DisplayName => "Sticky Note";
    public override ModuleCategory Category => ModuleCategory.Utility;

    public string NoteText
    {
        get => _noteText;
        set => _noteText = string.IsNullOrEmpty(value)
            ? string.Empty
            : (value.Length > MaxTextLength ? value[..MaxTextLength] : value);
    }

    public StickyNoteColor ColorTheme
    {
        get => _colorTheme;
        set => _colorTheme = value;
    }

    public StickyNoteSizePreset SizePreset
    {
        get => _sizePreset;
        set => _sizePreset = value;
    }

    public float WidthPx => _sizePreset switch
    {
        StickyNoteSizePreset.Compact => 220f,
        StickyNoteSizePreset.Wide => 380f,
        _ => 290f,
    };

    public float TextHeightPx => _sizePreset switch
    {
        StickyNoteSizePreset.Compact => 86f,
        StickyNoteSizePreset.Wide => 185f,
        _ => 130f,
    };

    public StickyNoteModule(int id)
        : base(id, inputs: [], outputs: [], parameters: [])
    {
    }

    public override void Process(in ProcessContext ctx)
    {
        // Pure documentation node — zero DSP cost.
    }

    public override void WriteCustomState(Utf8JsonWriter writer)
    {
        writer.WriteString("text", _noteText);
        writer.WriteString("color", _colorTheme.ToString());
        writer.WriteString("size", _sizePreset.ToString());
    }

    public override void ReadCustomState(JsonElement element)
    {
        if (element.TryGetProperty("text", out JsonElement t) && t.ValueKind == JsonValueKind.String)
        {
            NoteText = t.GetString() ?? string.Empty;
        }

        if (element.TryGetProperty("color", out JsonElement c) &&
            c.ValueKind == JsonValueKind.String &&
            Enum.TryParse<StickyNoteColor>(c.GetString(), ignoreCase: true, out StickyNoteColor parsedColor))
        {
            _colorTheme = parsedColor;
        }

        if (element.TryGetProperty("size", out JsonElement s) &&
            s.ValueKind == JsonValueKind.String &&
            Enum.TryParse<StickyNoteSizePreset>(s.GetString(), ignoreCase: true, out StickyNoteSizePreset parsedSize))
        {
            _sizePreset = parsedSize;
        }
    }
}
