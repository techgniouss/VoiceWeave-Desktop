using System.Text.Json;

namespace VoiceWeave.Core;

/// <summary>One finished dictation. Only the text and a few facts about it are kept, never the audio.</summary>
public sealed record HistoryEntry(Guid Id, DateTimeOffset When, string Text, string Mode, double Seconds);

/// <summary>
/// The list of past dictations, newest first, saved as one JSON object per line so adding an entry is a cheap append.
/// Old entries fall away by count and, optionally, by age.
/// </summary>
public sealed class HistoryStore
{
    private readonly string _path;
    private readonly int _maxEntries;
    private readonly TimeSpan? _retention;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _gate = new();
    private readonly List<HistoryEntry> _entries = new(); // oldest first on disk, exposed newest first
    private readonly Func<string, string>? _protect;
    private readonly Func<string, string?>? _unprotect;

    /// <summary>Marks a line that was passed through <c>protect</c>; older lines are plain JSON and still load.</summary>
    private const string ProtectedPrefix = "enc1:";

    /// <param name="protect">Scrambles a line before it is written (the app uses the Windows account's own key), so the file is not readable text.</param>
    /// <param name="unprotect">Undoes <paramref name="protect"/>; null when the line cannot be read (another account, damage).</param>
    public HistoryStore(string path, int maxEntries = 1000, TimeSpan? retention = null, Func<DateTimeOffset>? clock = null,
        Func<string, string>? protect = null, Func<string, string?>? unprotect = null)
    {
        _protect = protect;
        _unprotect = unprotect;
        _path = path;
        _maxEntries = maxEntries;
        _retention = retention;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        Load();
    }

    /// <summary>Raised after any change, so a window showing the list can refresh.</summary>
    public event Action? Changed;

    public IReadOnlyList<HistoryEntry> All
    {
        get { lock (_gate) return _entries.OrderByDescending(e => e.When).ToList(); }
    }

    public IReadOnlyList<HistoryEntry> Search(string query)
    {
        var q = query.Trim();
        var all = All;
        return q.Length == 0 ? all : all.Where(e => e.Text.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    public void Add(HistoryEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Text)) return;
        lock (_gate)
        {
            _entries.Add(entry);
            if (Prune()) Rewrite();
            else AppendLine(entry);
        }
        Changed?.Invoke();
    }

    public bool Delete(Guid id)
    {
        lock (_gate)
        {
            if (_entries.RemoveAll(e => e.Id == id) == 0) return false;
            Rewrite();
        }
        Changed?.Invoke();
        return true;
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            Rewrite();
        }
        Changed?.Invoke();
    }

    private void Load()
    {
        lock (_gate)
        {
            if (!File.Exists(_path)) return;
            var legacy = false;
            foreach (var raw in File.ReadLines(_path))
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                var line = raw;
                if (raw.StartsWith(ProtectedPrefix, StringComparison.Ordinal))
                {
                    if (_unprotect == null || _unprotect(raw[ProtectedPrefix.Length..]) is not { } plain) continue; // cannot be read here: skipped, not fatal
                    line = plain;
                }
                else legacy = true;
                try
                {
                    var entry = JsonSerializer.Deserialize<HistoryEntry>(line);
                    if (entry != null && !string.IsNullOrWhiteSpace(entry.Text)) _entries.Add(entry);
                }
                catch (JsonException) { /* a damaged line must not lose the rest of the history */ }
            }
            // Plain lines from an older version are rewritten scrambled the first time.
            if (Prune() || (legacy && _protect != null)) Rewrite();
        }
    }

    /// <summary>Drops entries beyond the cap or older than the retention period; returns whether anything was dropped.</summary>
    private bool Prune()
    {
        var before = _entries.Count;
        if (_retention is { } keep)
        {
            var cutoff = _clock() - keep;
            _entries.RemoveAll(e => e.When < cutoff);
        }
        if (_entries.Count > _maxEntries)
        {
            var extra = _entries.Count - _maxEntries;
            var oldest = _entries.OrderBy(e => e.When).Take(extra).Select(e => e.Id).ToHashSet();
            _entries.RemoveAll(e => oldest.Contains(e.Id));
        }
        return _entries.Count != before;
    }

    private void AppendLine(HistoryEntry entry)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        File.AppendAllText(_path, Encode(entry) + "\n");
    }

    private string Encode(HistoryEntry entry)
    {
        var json = JsonSerializer.Serialize(entry);
        return _protect == null ? json : ProtectedPrefix + _protect(json);
    }

    private void Rewrite()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        var temp = _path + ".tmp";
        File.WriteAllLines(temp, _entries.OrderBy(e => e.When).Select(Encode));
        File.Move(temp, _path, overwrite: true);
    }
}
