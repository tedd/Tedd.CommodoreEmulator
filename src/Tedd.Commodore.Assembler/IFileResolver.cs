using System;
using System.Collections.Generic;
using System.IO;

namespace Tedd.Commodore.Assembler;

/// <summary>
/// Resolves <c>.include</c> source files and <c>.incbin</c> / <c>.payload</c> binary files.
/// Implement this interface to supply virtual or in-memory project files.
/// </summary>
public interface IFileResolver
{
    /// <summary>Reads a text source file. Returns null if not found.</summary>
    string? ReadText(string path, string? currentFile, IReadOnlyList<string> searchPaths, out string resolvedPath);

    /// <summary>Reads a binary payload file. Returns null if not found.</summary>
    byte[]? ReadBytes(string path, string? currentFile, IReadOnlyList<string> searchPaths, out string resolvedPath);
}

/// <summary>
/// Default file resolver that searches relative to the current source file, configured include paths,
/// and the current working directory.
/// </summary>
public sealed class FileSystemResolver : IFileResolver
{
    public static FileSystemResolver Instance { get; } = new();

    public string? ReadText(string path, string? currentFile, IReadOnlyList<string> searchPaths, out string resolvedPath)
    {
        resolvedPath = ResolvePath(path, currentFile, searchPaths) ?? path;
        return File.Exists(resolvedPath) ? File.ReadAllText(resolvedPath) : null;
    }

    public byte[]? ReadBytes(string path, string? currentFile, IReadOnlyList<string> searchPaths, out string resolvedPath)
    {
        resolvedPath = ResolvePath(path, currentFile, searchPaths) ?? path;
        return File.Exists(resolvedPath) ? File.ReadAllBytes(resolvedPath) : null;
    }

    private static string? ResolvePath(string path, string? currentFile, IReadOnlyList<string> searchPaths)
    {
        if (Path.IsPathRooted(path))
            return File.Exists(path) ? Path.GetFullPath(path) : null;

        if (!string.IsNullOrEmpty(currentFile))
        {
            var dir = Path.GetDirectoryName(currentFile);
            if (!string.IsNullOrEmpty(dir))
            {
                var candidate = Path.Combine(dir, path);
                if (File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
        }

        foreach (var dir in searchPaths)
        {
            var candidate = Path.Combine(dir, path);
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }

        if (File.Exists(path))
            return Path.GetFullPath(path);

        return null;
    }
}

/// <summary>
/// In-memory file resolver for unit tests, IDE integration, or programmatic builds without touching disk.
/// </summary>
public sealed class InMemoryFileResolver : IFileResolver
{
    private readonly Dictionary<string, string> _textFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, byte[]> _binaryFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly IFileResolver? _fallback;

    public InMemoryFileResolver(IFileResolver? fallback = null)
    {
        _fallback = fallback;
    }

    public InMemoryFileResolver AddText(string path, string content)
    {
        _textFiles[Normalize(path)] = content ?? throw new ArgumentNullException(nameof(content));
        return this;
    }

    public InMemoryFileResolver AddBinary(string path, byte[] data)
    {
        _binaryFiles[Normalize(path)] = data ?? throw new ArgumentNullException(nameof(data));
        return this;
    }

    public string? ReadText(string path, string? currentFile, IReadOnlyList<string> searchPaths, out string resolvedPath)
    {
        var key = Normalize(path);
        if (_textFiles.TryGetValue(key, out var text))
        {
            resolvedPath = key;
            return text;
        }
        if (_fallback is not null)
            return _fallback.ReadText(path, currentFile, searchPaths, out resolvedPath);
        resolvedPath = path;
        return null;
    }

    public byte[]? ReadBytes(string path, string? currentFile, IReadOnlyList<string> searchPaths, out string resolvedPath)
    {
        var key = Normalize(path);
        if (_binaryFiles.TryGetValue(key, out var data))
        {
            resolvedPath = key;
            return data;
        }
        if (_fallback is not null)
            return _fallback.ReadBytes(path, currentFile, searchPaths, out resolvedPath);
        resolvedPath = path;
        return null;
    }

    private static string Normalize(string path) => path.Replace('\\', '/');
}
