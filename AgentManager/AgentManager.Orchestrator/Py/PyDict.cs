using System.Collections;

namespace AgentManager.Orchestrator.Py;

/// <summary>A Python dict with string keys: insertion-ordered, a re-assigned key keeps its first position.</summary>
public sealed class PyDict : IEnumerable<KeyValuePair<string, object?>>
{
    private readonly List<string> _keys = [];
    private readonly Dictionary<string, object?> _values = new(StringComparer.Ordinal);

    public int Count => _keys.Count;

    public IReadOnlyList<string> Keys => _keys;

    public object? this[string key]
    {
        get => _values[key];
        set
        {
            if (!_values.ContainsKey(key))
            {
                _keys.Add(key);
            }
            _values[key] = value;
        }
    }

    public bool ContainsKey(string key)
    {
        return _values.ContainsKey(key);
    }

    public object? Get(string key, object? fallback = null)
    {
        return _values.TryGetValue(key, out var value) ? value : fallback;
    }

    public bool Remove(string key)
    {
        if (!_values.Remove(key))
        {
            return false;
        }
        _keys.Remove(key);
        return true;
    }

    public void Update(PyDict other)
    {
        foreach (var pair in other)
        {
            this[pair.Key] = pair.Value;
        }
    }

    public PyDict Copy()
    {
        var copy = new PyDict();
        copy.Update(this);
        return copy;
    }

    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
    {
        foreach (var key in _keys)
        {
            yield return new KeyValuePair<string, object?>(key, _values[key]);
        }
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return GetEnumerator();
    }
}
