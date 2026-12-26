using System.Collections.Concurrent;
using WowUI.Compiler.Core;

namespace WowUI.PreviewHost;

/// <summary>
/// Resolves external <c>.wowui</c>, <c>.css</c>, <c>.less</c>, and <c>.svg</c> imports by checking live
/// unsaved IDE text buffers first before falling back to the local filesystem, and caches workspace
/// <c>.wowui</c> / <c>*Token*.cs</c> file indices to avoid repeated recursive disk scans during typing.
/// </summary>
internal sealed class OverlayExternalFileResolver : IWowUiExternalFileResolver
{
    private readonly ConcurrentDictionary<string, string> _buffers = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _indexGate = new();

    private string? _projectRoot;
    private string? _indexedRoot;
    private Dictionary<string, string>? _wowUiByStem;
    private List<string>? _tokenCsFiles;
    private Dictionary<string, string>? _allCsByStem;

    public string? ProjectRoot
    {
        get => _projectRoot;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? null : NormalizeKey(value);
            if (!string.Equals(_projectRoot, normalized, StringComparison.OrdinalIgnoreCase))
            {
                _projectRoot = normalized;
            }
        }
    }

    public void SetBuffer(string filePath, string content)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        var key = NormalizeKey(filePath);
        _buffers[key] = content ?? string.Empty;

        lock (_indexGate)
        {
            if (_wowUiByStem is not null && key.EndsWith(".wowui", StringComparison.OrdinalIgnoreCase))
            {
                var stem = Path.GetFileNameWithoutExtension(key);
                if (!string.IsNullOrEmpty(stem) && !_wowUiByStem.ContainsKey(stem))
                {
                    _wowUiByStem[stem] = key;
                }
            }
            else if (key.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) &&
                     !key.EndsWith(".wowui.cs", StringComparison.OrdinalIgnoreCase))
            {
                var stem = Path.GetFileNameWithoutExtension(key);
                if (_allCsByStem is not null && !string.IsNullOrEmpty(stem) && !_allCsByStem.ContainsKey(stem))
                {
                    _allCsByStem[stem] = key;
                }
                if (_tokenCsFiles is not null &&
                    stem.Contains("Token", StringComparison.OrdinalIgnoreCase) &&
                    !_tokenCsFiles.Contains(key, StringComparer.OrdinalIgnoreCase))
                {
                    _tokenCsFiles.Add(key);
                }
            }
        }
    }

    public void RemoveBuffer(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        _buffers.TryRemove(NormalizeKey(filePath), out _);
    }

    public bool TryGetBuffer(string filePath, out string content)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            content = string.Empty;
            return false;
        }
        return _buffers.TryGetValue(NormalizeKey(filePath), out content!);
    }

    /// <summary>
    /// Enumerates normalized paths of unsaved in-memory buffers located inside <paramref name="directoryPath"/>.
    /// </summary>
    public IEnumerable<string> EnumerateBufferedPathsUnder(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            yield break;
        }

        var prefix = NormalizeKey(directoryPath).TrimEnd('/') + "/";
        foreach (var key in _buffers.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                yield return key;
            }
        }
    }

    /// <summary>
    /// Returns a cached map of component simple name -&gt; normalized <c>.wowui</c> path under <see cref="ProjectRoot"/>.
    /// </summary>
    public IReadOnlyDictionary<string, string> GetProjectWowUiIndex(string? fallbackRoot = null)
    {
        EnsureWorkspaceIndexed(fallbackRoot);
        lock (_indexGate)
        {
            return _wowUiByStem ?? (IReadOnlyDictionary<string, string>)new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// Returns candidate <c>*Token*.cs</c> files for zero-build custom token extraction without re-scanning NTFS on every edit.
    /// </summary>
    public IReadOnlyList<string> FindCandidateTokenSourceFiles(string simpleTokenName, string? fallbackRoot = null)
    {
        EnsureWorkspaceIndexed(fallbackRoot);
        lock (_indexGate)
        {
            var results = new List<string>(4);
            if (_allCsByStem is not null && _allCsByStem.TryGetValue(simpleTokenName, out var exact))
            {
                results.Add(exact);
                return results;
            }

            if (_tokenCsFiles is not null)
            {
                for (var i = 0; i < _tokenCsFiles.Count && results.Count < 16; i++)
                {
                    results.Add(_tokenCsFiles[i]);
                }
            }
            return results;
        }
    }

    private void EnsureWorkspaceIndexed(string? fallbackRoot)
    {
        var effectiveRoot = _projectRoot;
        if (string.IsNullOrWhiteSpace(effectiveRoot) && !string.IsNullOrWhiteSpace(fallbackRoot))
        {
            effectiveRoot = NormalizeKey(fallbackRoot);
        }

        if (string.IsNullOrWhiteSpace(effectiveRoot))
        {
            return;
        }

        lock (_indexGate)
        {
            if (_wowUiByStem is not null &&
                string.Equals(_indexedRoot, effectiveRoot, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var wowUiMap = new Dictionary<string, string>(StringComparer.Ordinal);
            var csByStem = new Dictionary<string, string>(StringComparer.Ordinal);
            var tokenFiles = new List<string>(16);

            var fsRoot = effectiveRoot.Replace('/', Path.DirectorySeparatorChar);
            if (Directory.Exists(fsRoot))
            {
                ScanDirectoryRecursive(fsRoot, wowUiMap, csByStem, tokenFiles, depth: 0);
            }

            foreach (var bufferedKey in _buffers.Keys)
            {
                if (bufferedKey.EndsWith(".wowui", StringComparison.OrdinalIgnoreCase))
                {
                    var stem = Path.GetFileNameWithoutExtension(bufferedKey);
                    if (!string.IsNullOrEmpty(stem) && !wowUiMap.ContainsKey(stem))
                    {
                        wowUiMap[stem] = bufferedKey;
                    }
                }
            }

            _indexedRoot = effectiveRoot;
            _wowUiByStem = wowUiMap;
            _allCsByStem = csByStem;
            _tokenCsFiles = tokenFiles;
        }
    }

    private static void ScanDirectoryRecursive(
        string directory,
        Dictionary<string, string> wowUiMap,
        Dictionary<string, string> csByStem,
        List<string> tokenFiles,
        int depth)
    {
        if (depth > 10) return;

        try
        {
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                if (file.EndsWith(".wowui", StringComparison.OrdinalIgnoreCase))
                {
                    var stem = Path.GetFileNameWithoutExtension(file);
                    if (!string.IsNullOrEmpty(stem) && !wowUiMap.ContainsKey(stem))
                    {
                        wowUiMap[stem] = NormalizeKey(file);
                    }
                }
                else if (file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) &&
                         !file.EndsWith(".wowui.cs", StringComparison.OrdinalIgnoreCase))
                {
                    var stem = Path.GetFileNameWithoutExtension(file);
                    if (!string.IsNullOrEmpty(stem))
                    {
                        var norm = NormalizeKey(file);
                        csByStem.TryAdd(stem, norm);
                        if (stem.Contains("Token", StringComparison.OrdinalIgnoreCase) && tokenFiles.Count < 128)
                        {
                            tokenFiles.Add(norm);
                        }
                    }
                }
            }

            foreach (var subDir in Directory.EnumerateDirectories(directory))
            {
                var name = Path.GetFileName(subDir);
                if (string.Equals(name, "bin", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "obj", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, ".git", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, ".vs", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "node_modules", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "artifacts", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                ScanDirectoryRecursive(subDir, wowUiMap, csByStem, tokenFiles, depth + 1);
            }
        }
        catch
        {
            // Ignore inaccessible directories during workspace indexing.
        }
    }

    public WowPathResolutionResult ResolvePath(string importingFilePath, string relativeImportPath)
    {
        if (string.IsNullOrWhiteSpace(relativeImportPath))
        {
            return new WowPathResolutionResult(
                WowPathResolutionStatus.InvalidPath,
                string.Empty,
                errorMessage: "Import path cannot be empty.");
        }

        var trimmed = relativeImportPath.Trim();
        if (WowUiPathResolver.IsRemoteOrSchemeUri(trimmed))
        {
            return new WowPathResolutionResult(
                WowPathResolutionStatus.RemoteOrAbsoluteUri,
                string.Empty,
                errorMessage: $"Remote or URI-scheme import '{trimmed}' is not supported.");
        }

        if (!WowUiPathResolver.TryCombineRelativePath(
                importingFilePath,
                trimmed,
                out var combinedNormalized,
                out var escapedRoot,
                ProjectRoot))
        {
            return new WowPathResolutionResult(
                escapedRoot ? WowPathResolutionStatus.EscapesProjectRoot : WowPathResolutionStatus.InvalidPath,
                string.Empty,
                errorMessage: escapedRoot
                    ? $"Imported path '{trimmed}' escapes the project root."
                    : $"Invalid import path '{trimmed}'.");
        }

        var key = NormalizeKey(combinedNormalized);
        if (_buffers.ContainsKey(key) || FileExistsSafe(combinedNormalized))
        {
            return new WowPathResolutionResult(
                WowPathResolutionStatus.Ok,
                combinedNormalized,
                actualPath: combinedNormalized);
        }

        return new WowPathResolutionResult(
            WowPathResolutionStatus.NotFound,
            combinedNormalized,
            errorMessage: $"Imported file '{trimmed}' was not found.");
    }

    public bool TryGetFileText(string normalizedPath, out string text)
    {
        if (string.IsNullOrWhiteSpace(normalizedPath))
        {
            text = string.Empty;
            return false;
        }

        var key = NormalizeKey(normalizedPath);
        if (_buffers.TryGetValue(key, out var buffered))
        {
            text = buffered;
            return true;
        }

        try
        {
            var fsPath = normalizedPath.Replace('/', Path.DirectorySeparatorChar);
            if (File.Exists(fsPath))
            {
                text = File.ReadAllText(fsPath);
                return true;
            }
        }
        catch
        {
            // Ignore transient file read errors while the IDE writes atomically.
        }

        text = string.Empty;
        return false;
    }

    private static bool FileExistsSafe(string normalizedPath)
    {
        try
        {
            var fsPath = normalizedPath.Replace('/', Path.DirectorySeparatorChar);
            return File.Exists(fsPath);
        }
        catch
        {
            return false;
        }
    }

    public static string NormalizeKey(string path)
    {
        try
        {
            return WowUiPathResolver.NormalizePath(Path.GetFullPath(path));
        }
        catch
        {
            return WowUiPathResolver.NormalizePath(path);
        }
    }
}
