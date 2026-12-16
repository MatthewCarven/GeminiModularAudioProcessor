namespace ModularAudioRouter.Core.Engine;

public enum ParameterScale
{
    Linear,
    Logarithmic,
    Enum,
    Bool,
}

public sealed record ParameterDescriptor(
    int Index,
    string Key,
    string Name,
    float Min,
    float Max,
    float Default,
    string Unit = "",
    ParameterScale Scale = ParameterScale.Linear,
    string[]? EnumLabels = null);
