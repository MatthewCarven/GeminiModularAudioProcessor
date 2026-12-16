namespace ModularAudioRouter.App;

/// <summary>
/// Lightweight snapshot-based Undo/Redo history using serialized patch JSON.
/// </summary>
public sealed class UndoHistory
{
    private readonly int _maxDepth;
    private readonly List<string> _undoStack = [];
    private readonly List<string> _redoStack = [];
    private string? _currentSnapshot;

    public bool CanUndo => _undoStack.Count > 0;
    public bool CanRedo => _redoStack.Count > 0;

    public UndoHistory(int maxDepth = 50)
    {
        _maxDepth = Math.Max(4, maxDepth);
    }

    public void Reset(string initialSnapshot)
    {
        _undoStack.Clear();
        _redoStack.Clear();
        _currentSnapshot = initialSnapshot;
    }

    public void Commit(string newSnapshot)
    {
        if (string.Equals(_currentSnapshot, newSnapshot, StringComparison.Ordinal))
        {
            return;
        }

        if (_currentSnapshot is not null)
        {
            _undoStack.Add(_currentSnapshot);
            if (_undoStack.Count > _maxDepth)
            {
                _undoStack.RemoveAt(0);
            }
        }

        _currentSnapshot = newSnapshot;
        _redoStack.Clear();
    }

    public string? Undo()
    {
        if (_undoStack.Count == 0)
        {
            return null;
        }

        if (_currentSnapshot is not null)
        {
            _redoStack.Add(_currentSnapshot);
        }

        int last = _undoStack.Count - 1;
        string target = _undoStack[last];
        _undoStack.RemoveAt(last);
        _currentSnapshot = target;
        return target;
    }

    public string? Redo()
    {
        if (_redoStack.Count == 0)
        {
            return null;
        }

        if (_currentSnapshot is not null)
        {
            _undoStack.Add(_currentSnapshot);
        }

        int last = _redoStack.Count - 1;
        string target = _redoStack[last];
        _redoStack.RemoveAt(last);
        _currentSnapshot = target;
        return target;
    }
}
