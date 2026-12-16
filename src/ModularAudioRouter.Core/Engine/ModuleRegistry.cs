namespace ModularAudioRouter.Core.Engine;

public sealed record ModuleRegistration(
    string TypeId,
    string DisplayName,
    ModuleCategory Category,
    string Description,
    Func<int, IAudioModule> Factory);

public sealed class ModuleRegistry
{
    private readonly Dictionary<string, ModuleRegistration> _byTypeId = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ModuleRegistration> _ordered = [];

    public IReadOnlyList<ModuleRegistration> Registrations => _ordered;

    public void Register(ModuleRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        if (_byTypeId.ContainsKey(registration.TypeId))
        {
            throw new InvalidOperationException($"Module type '{registration.TypeId}' is already registered.");
        }

        _byTypeId[registration.TypeId] = registration;
        _ordered.Add(registration);
    }

    public bool TryGet(string typeId, out ModuleRegistration? registration) =>
        _byTypeId.TryGetValue(typeId, out registration);

    public IAudioModule Create(string typeId, int nodeId)
    {
        if (!_byTypeId.TryGetValue(typeId, out ModuleRegistration? reg))
        {
            throw new KeyNotFoundException($"Unknown module type '{typeId}'.");
        }

        return reg.Factory(nodeId);
    }

    public IEnumerable<ModuleRegistration> GetByCategory(ModuleCategory category) =>
        _ordered.Where(r => r.Category == category);
}
