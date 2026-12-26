using System.Text;
using WowUI.DevTools.Protocol;

namespace WowUI.DevTools;

/// <summary>
/// Coalescing reversible runtime change ledger inspired by <c>OpenDevTools.Avalonia.DevToolsChangeLedger</c>.
/// Tracks live edits across <c>element.style</c>, matched stylesheet rules, <c>.wowui</c> component <c>@param</c>/<c>Signal</c>
/// properties, classes, attributes, and text with <c>.wowui</c> source locations and AI Markdown / CSS export.
/// </summary>
internal sealed class DevToolsChangeLedger
{
    private sealed class LedgerRecord
    {
        public required int ChangeId;
        public required string Key;
        public required string Kind;
        public required uint NodeId;
        public required string TargetLabel;
        public required string PropertyName;
        public required string OriginalValue;
        public required string CurrentValue;
        public string? SourceFile;
        public int SourceLine;
        public required Action RevertAction;
    }

    private readonly List<LedgerRecord> _records = new(16);
    private readonly Dictionary<string, LedgerRecord> _byKey = new(StringComparer.OrdinalIgnoreCase);
    private int _nextId = 1;
    private bool _isReverting;

    public int Count => _records.Count;

    public void RecordOrUpdate(
        string key,
        string kind,
        uint nodeId,
        string targetLabel,
        string propertyName,
        string oldValue,
        string newValue,
        Action revertToOriginal,
        string? sourceFile = null,
        int sourceLine = 0)
    {
        if (_isReverting) return;

        if (_byKey.TryGetValue(key, out var existing))
        {
            if (string.Equals(existing.OriginalValue, newValue, StringComparison.Ordinal))
            {
                _byKey.Remove(key);
                _records.Remove(existing);
                return;
            }

            existing.CurrentValue = newValue;
            existing.TargetLabel = targetLabel;
            if (!string.IsNullOrEmpty(sourceFile))
            {
                existing.SourceFile = sourceFile;
                existing.SourceLine = sourceLine;
            }
            return;
        }

        if (string.Equals(oldValue, newValue, StringComparison.Ordinal))
        {
            return;
        }

        var rec = new LedgerRecord
        {
            ChangeId = _nextId++,
            Key = key,
            Kind = kind,
            NodeId = nodeId,
            TargetLabel = targetLabel,
            PropertyName = propertyName,
            OriginalValue = oldValue,
            CurrentValue = newValue,
            SourceFile = sourceFile,
            SourceLine = sourceLine,
            RevertAction = revertToOriginal
        };
        _records.Add(rec);
        _byKey[key] = rec;
    }

    public void RemoveByKey(string key)
    {
        if (_byKey.Remove(key, out var existing))
        {
            _records.Remove(existing);
        }
    }

    public void RemoveAllForNode(uint nodeId, string? kindFilter = null)
    {
        for (var i = _records.Count - 1; i >= 0; i--)
        {
            var r = _records[i];
            if (r.NodeId == nodeId && (kindFilter is null || string.Equals(r.Kind, kindFilter, StringComparison.OrdinalIgnoreCase)))
            {
                _byKey.Remove(r.Key);
                _records.RemoveAt(i);
            }
        }
    }

    public bool TryRevert(int changeId, out string? summary)
    {
        summary = null;
        for (var i = 0; i < _records.Count; i++)
        {
            var rec = _records[i];
            if (rec.ChangeId != changeId) continue;

            _records.RemoveAt(i);
            _byKey.Remove(rec.Key);
            _isReverting = true;
            try
            {
                rec.RevertAction();
            }
            finally
            {
                _isReverting = false;
            }

            summary = $"{rec.TargetLabel} -> {rec.PropertyName} reverted to '{rec.OriginalValue}'.";
            return true;
        }
        return false;
    }

    public int RevertAll()
    {
        if (_records.Count == 0) return 0;
        var count = _records.Count;
        _isReverting = true;
        try
        {
            for (var i = _records.Count - 1; i >= 0; i--)
            {
                _records[i].RevertAction();
            }
        }
        finally
        {
            _isReverting = false;
        }
        _records.Clear();
        _byKey.Clear();
        return count;
    }

    public DevToolsChangeEntryDto[] SnapshotDtos()
    {
        if (_records.Count == 0) return Array.Empty<DevToolsChangeEntryDto>();
        var arr = new DevToolsChangeEntryDto[_records.Count];
        for (var i = 0; i < _records.Count; i++)
        {
            var r = _records[i];
            arr[i] = new DevToolsChangeEntryDto(
                r.ChangeId,
                r.Kind,
                r.NodeId,
                r.TargetLabel,
                r.PropertyName,
                r.OriginalValue,
                r.CurrentValue,
                r.SourceFile,
                r.SourceLine);
        }
        return arr;
    }

    public string ExportAiMarkdown()
    {
        if (_records.Count == 0) return string.Empty;
        var sb = new StringBuilder(256);
        sb.AppendLine("## WowUI DevTools Live Runtime Changes");
        sb.AppendLine();

        for (var i = 0; i < _records.Count; i++)
        {
            var r = _records[i];
            var loc = !string.IsNullOrEmpty(r.SourceFile)
                ? (r.SourceLine > 0 ? $" (`{Path.GetFileName(r.SourceFile)}:{r.SourceLine}`)" : $" (`{Path.GetFileName(r.SourceFile)}`)")
                : string.Empty;
            sb.Append("- **").Append(r.TargetLabel).Append("**").Append(loc)
              .Append(" — `").Append(r.PropertyName).Append("` [").Append(r.Kind).Append("]: `")
              .Append(r.OriginalValue.Length == 0 ? "(unset)" : r.OriginalValue)
              .Append("` → `")
              .Append(r.CurrentValue.Length == 0 ? "(unset)" : r.CurrentValue)
              .AppendLine("`");
        }

        return sb.ToString().TrimEnd();
    }
}
