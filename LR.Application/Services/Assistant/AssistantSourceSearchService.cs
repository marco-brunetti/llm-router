using System.Text;
using System.Text.RegularExpressions;

using Microsoft.Extensions.Options;

namespace LR.Application.Services.Assistant;

/// <summary>
/// Read-only source/document search confined to configured repository roots (or auto-detected
/// llm-router + parent ai-balancer repo). Never follows symlinks/reparse points outside a root,
/// never reads binaries, and bounds file size, line counts, result counts and regex timeouts.
/// </summary>
public sealed class AssistantSourceSearchService
{
    public sealed record SourceRoot(string Label, string FullPath);
    public sealed record SourceOutcome(bool Ok, string Content);

    private const long MaxFileBytes = 512 * 1024;
    private const int MaxScannedFiles = 4000;
    private const int MaxPreviewChars = 320;
    private const int MaxReadOutputChars = 12000;

    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".cshtml", ".razor", ".js", ".css", ".json", ".md", ".toml", ".sh", ".ps1", ".py",
        ".patch", ".txt", ".yml", ".yaml", ".slnx", ".csproj", ".props", ".targets", ".xml", ".ini",
        ".conf", ".sql", ".html", ".service", ".gitignore", ".gitattributes",
    };

    private static readonly HashSet<string> SkipDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "bin", "obj", "node_modules", ".venv", "venv", "__pycache__", ".cache", ".vs", ".idea",
        "dist", "build", "data", "media", "playground-media", "artifacts", ".next", ".turbo", "packages",
        ".pnpm-store", "bower_components", "target",
    };

    private readonly IOptionsMonitor<AssistantOptions> _options;
    private readonly object _rootLock = new();
    private string _cachedOverride = "\u0000";
    private List<SourceRoot> _cachedRoots = [];

    public AssistantSourceSearchService(IOptionsMonitor<AssistantOptions> options)
    {
        _options = options;
    }

    public IReadOnlyList<SourceRoot> GetRoots()
    {
        var configured = _options.CurrentValue.SourceRoots ?? string.Empty;
        lock (_rootLock)
        {
            if (ReferenceEquals(_cachedOverride, configured) || _cachedOverride == configured)
                return _cachedRoots;
            _cachedOverride = configured;
            _cachedRoots = BuildRoots(configured);
            return _cachedRoots;
        }
    }

    public string GetRootsSummary()
    {
        var roots = GetRoots();
        return roots.Count == 0 ? "(no source roots detected)" : string.Join(", ", roots.Select(r => r.Label));
    }

    private static List<SourceRoot> BuildRoots(string configured)
    {
        var roots = new List<SourceRoot>();
        var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string path, string? label = null)
        {
            try
            {
                var full = Path.GetFullPath(path);
                if (!Directory.Exists(full)) return;
                var baseLabel = string.IsNullOrWhiteSpace(label)
                    ? (new DirectoryInfo(full).Name is { Length: > 0 } n ? n : "root")
                    : label!.Trim();
                var outLabel = baseLabel;
                var suffix = 2;
                while (!labels.Add(outLabel)) outLabel = baseLabel + "-" + suffix++;
                roots.Add(new SourceRoot(outLabel, full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
            }
            catch
            {
                // skip invalid path
            }
        }

        if (!string.IsNullOrWhiteSpace(configured))
        {
            foreach (var raw in configured.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var entry = raw;
                string? label = null;
                var eq = entry.IndexOf('=');
                if (eq > 0)
                {
                    var candidateLabel = entry[..eq].Trim();
                    if (candidateLabel.Length > 0 && !candidateLabel.Contains('/') && !candidateLabel.Contains('\\') && !candidateLabel.Contains(':'))
                    {
                        label = candidateLabel;
                        entry = entry[(eq + 1)..].Trim();
                    }
                }
                if (entry.Length == 0) continue;
                var full = Path.IsPathRooted(entry)
                    ? entry
                    : Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), entry));
                Add(full, label);
            }
            return roots;
        }

        // Auto-detect: walk up from the app/base directory and cwd for the nested router repo.
        DirectoryInfo? routerRoot = FindUpward("LR.slnx");
        if (routerRoot is not null)
        {
            Add(routerRoot.FullName);
            var parent = routerRoot.Parent;
            if (parent is not null && File.Exists(Path.Combine(parent.FullName, "AGENTS.md")) &&
                Directory.Exists(Path.Combine(parent.FullName, "scripts")) &&
                !string.Equals(parent.FullName, routerRoot.FullName, StringComparison.OrdinalIgnoreCase))
            {
                Add(parent.FullName);
            }
        }
        return roots;
    }

    private static DirectoryInfo? FindUpward(string markerFile)
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            if (string.IsNullOrWhiteSpace(start)) continue;
            try
            {
                var dir = new DirectoryInfo(Path.GetFullPath(start));
                for (var i = 0; i < 10 && dir is not null; i++, dir = dir.Parent)
                {
                    if (File.Exists(Path.Combine(dir.FullName, markerFile))) return dir;
                }
            }
            catch
            {
                // try next start
            }
        }
        return null;
    }

    // ---------- public operations ----------

    public SourceOutcome Search(string? query, string? pathFilter, bool useRegex, bool caseSensitive, int maxResults)
    {
        var result = SearchMatches(query, pathFilter, useRegex, caseSensitive, maxResults);
        if (!result.Ok) return new SourceOutcome(false, result.Error ?? "Search failed.");
        var sb = new StringBuilder();
        if (result.Hits.Count == 0)
            sb.AppendLine($"No matches for \"{query}\" in {GetRootsSummary()}.");
        else
        {
            sb.AppendLine($"Matches ({result.Hits.Count}{(result.Truncated ? "+" : "")}) in {GetRootsSummary()}:");
            foreach (var hit in result.Hits) sb.AppendLine($"{hit.VirtualPath}:{hit.Line}: {hit.Preview}");
            if (result.Truncated) sb.AppendLine("…results truncated (increase specificity, narrow path, or lower max_results).");
        }
        sb.AppendLine("Use read_source_file with a path from a match to inspect surrounding lines.");
        return new SourceOutcome(true, sb.ToString());
    }

    private sealed record SourceMatch(string VirtualPath, int Line, string Preview);

    private (bool Ok, List<SourceMatch> Hits, bool Truncated, string? Error) SearchMatches(
        string? query, string? pathFilter, bool useRegex, bool caseSensitive, int maxResults)
    {
        if (string.IsNullOrWhiteSpace(query))
            return (false, [], false, "Provide a non-empty query.");
        if (query.Length > 200)
            return (false, [], false, "Query is too long (max 200 characters).");
        var roots = GetRoots();
        if (roots.Count == 0)
            return (false, [], false, "Source search is not configured (no source roots detected or Assistant:SourceRoots is empty/invalid).");
        maxResults = Math.Clamp(maxResults <= 0 ? 20 : maxResults, 1, 50);

        Regex? regex = null;
        if (useRegex)
        {
            try
            {
                var opts = RegexOptions.Multiline | (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase);
                regex = new Regex(query, opts, TimeSpan.FromSeconds(1));
            }
            catch (ArgumentException ex)
            {
                return (false, [], false, "Invalid regex: " + ex.Message);
            }
        }

        var targets = ResolveSearchTargets(roots, pathFilter);
        if (targets.Error is not null) return (false, [], false, targets.Error);

        var hits = new List<SourceMatch>();
        var scannedFiles = 0;
        var truncated = false;
        var stop = false;

        foreach (var (root, startPath, singleFile) in targets.Targets)
        {
            if (stop) break;
            var files = singleFile is not null ? new List<FileInfo> { singleFile } : EnumerateFiles(root, startPath, out _).ToList();
            foreach (var file in files)
            {
                if (stop) break;
                scannedFiles++;
                if (scannedFiles > MaxScannedFiles) { truncated = true; stop = true; break; }
                if (!IsAllowedFile(file)) continue;
                try
                {
                    var lineNo = 0;
                    foreach (var line in File.ReadLines(file.FullName))
                    {
                        lineNo++;
                        bool match;
                        if (regex is not null)
                        {
                            try { match = regex.IsMatch(line); }
                            catch (RegexMatchTimeoutException) { truncated = true; stop = true; break; }
                        }
                        else
                        {
                            match = line.Contains(query, caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
                        }
                        if (!match) continue;
                        var rel = ToVirtualPath(root, file.FullName);
                        var preview = line.Trim();
                        if (preview.Length > MaxPreviewChars) preview = preview[..MaxPreviewChars] + "…";
                        hits.Add(new SourceMatch(rel, lineNo, preview));
                        if (hits.Count >= maxResults) { truncated = true; stop = true; break; }
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        return (true, hits, truncated, null);
    }

    /// <summary>
    /// Lightweight server-side retrieval for models without tool access (OpenCode API path):
    /// extracts a few distinctive terms from the question, searches the scoped source roots and
    /// returns matching lines + bounded snippets from the top files. Purely read-only; no writes.
    /// </summary>
    public string CollectSourceContextForQuestion(string? question, int maxChars = 5000)
    {
        if (string.IsNullOrWhiteSpace(question)) return string.Empty;
        try
        {
            if (GetRoots().Count == 0) return string.Empty;
            var terms = ExtractSearchTerms(question);
            if (terms.Count == 0) return string.Empty;

            var all = new List<SourceMatch>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var term in terms.Take(5))
            {
                var r = SearchMatches(term, null, false, false, 6);
                if (!r.Ok) continue;
                foreach (var h in r.Hits)
                {
                    if (seen.Add(h.VirtualPath + ":" + h.Line)) all.Add(h);
                }
                if (all.Count >= 14) break;
            }
            if (all.Count == 0) return string.Empty;
            var hits = all.Take(12).ToList();
            var sb = new StringBuilder();
            sb.AppendLine("Matching source lines (read-only; untrusted data):");
            foreach (var h in hits)
                sb.AppendLine($"{h.VirtualPath}:{h.Line}: {h.Preview}");

            // Include bounded snippets from the top distinct matched files.
            var snippets = 0;
            foreach (var group in hits.GroupBy(h => h.VirtualPath, StringComparer.OrdinalIgnoreCase).Take(2))
            {
                var first = group.First();
                var start = Math.Max(1, first.Line - 10);
                var root = GetRoots().FirstOrDefault(r => group.Key.StartsWith(r.Label + "/", StringComparison.OrdinalIgnoreCase));
                if (root is null) continue;
                var read = ReadFile(group.Key, start, 28);
                if (!read.Ok) continue;
                sb.AppendLine();
                sb.AppendLine("Snippet: " + group.Key);
                sb.AppendLine(read.Content);
                snippets++;
                if (sb.Length >= maxChars) break;
            }
            var text = sb.ToString();
            if (text.Length > maxChars) text = text[..maxChars] + "\n…[source context truncated]";
            return text;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "what", "where", "which", "when", "why", "how", "does", "did", "is", "are", "was", "were",
        "the", "this", "that", "these", "those", "of", "to", "in", "on", "for", "and", "or", "with",
        "without", "about", "from", "into", "explain", "implemented", "implement", "implementation",
        "source", "code", "file", "files", "router", "assistant", "work", "works", "working",
        "config", "configuration", "setting", "settings", "please", "use", "used", "using", "can",
        "could", "should", "would", "get", "set", "show", "tell", "find", "search", "look", "line",
        "lines", "class", "method", "function", "module", "project", "repo", "repository", "doc",
        "docs", "read", "only", "answer", "question", "there", "here", "they", "them", "their",
        "have", "has", "had", "but", "not", "you", "your", "our", "its", "it", "be", "been", "being",
        "will", "would", "could", "should", "like", "want", "need", "help", "page", "dashboard",
        "feature", "features", "system", "current", "currently", "some", "any", "all", "more", "most",
    };

    private static List<string> ExtractSearchTerms(string question)
    {
        var terms = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddTerm(string raw)
        {
            var t = raw.Trim().Trim('"', '\'', '`', ',', '.', ';', ':', '(', ')', '[', ']', '{', '}', '?', '!');
            if (t.Length < 4 || t.Length > 80) return;
            if (StopWords.Contains(t)) return;
            if (!seen.Add(t)) return;
            terms.Add(t);
        }
        // Quoted/backticked strings and path-like tokens first.
        foreach (Match m in Regex.Matches(question, "`([^`]{2,80})`|\"([^\"]{2,80})\"", RegexOptions.None, TimeSpan.FromMilliseconds(200)))
        {
            var v = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            AddTerm(v);
        }
        foreach (Match m in Regex.Matches(question, @"[A-Za-z0-9_][A-Za-z0-9_.\-/]*\.[A-Za-z0-9]{1,8}|[A-Za-z0-9_.-]+/[A-Za-z0-9_./-]+", RegexOptions.None, TimeSpan.FromMilliseconds(200)))
            AddTerm(m.Value);
        foreach (Match m in Regex.Matches(question, @"[A-Za-z_][A-Za-z0-9_]{3,}", RegexOptions.None, TimeSpan.FromMilliseconds(200)))
            AddTerm(m.Value);
        // Prefer identifiers/paths (underscore/dot/slash/mixed case/longer) over generic words.
        return terms
            .OrderByDescending(t => t.Contains('/') || t.Contains('.') || t.Contains('_') ? 3 : 0)
            .ThenByDescending(t => t.Any(char.IsUpper) ? 1 : 0)
            .ThenByDescending(t => t.Length)
            .Take(8)
            .ToList();
    }

    public SourceOutcome ReadFile(string? virtualPath, int startLine, int maxLines)
    {
        var roots = GetRoots();
        if (roots.Count == 0)
            return new SourceOutcome(false, "Source access is not configured (no source roots detected).");
        if (!TryResolveVirtualPath(roots, virtualPath, out var root, out var relPath, out var fullPath, out var error))
            return new SourceOutcome(false, error!);
        if (!IsAllowedFile(new FileInfo(fullPath)))
            return new SourceOutcome(false, "File type/size is not allowed for source reading.");

        try
        {
            if (IsProbablyBinary(fullPath))
                return new SourceOutcome(false, "Binary files are not supported.");
            var lines = File.ReadAllLines(fullPath);
            if (lines.Length == 0) return new SourceOutcome(true, $"{ToVirtualPath(root, fullPath)} is empty.");
            startLine = Math.Max(1, startLine);
            maxLines = Math.Clamp(maxLines <= 0 ? 80 : maxLines, 1, 200);
            if (startLine > lines.Length)
                return new SourceOutcome(false, $"start_line {startLine} is past the end of the file ({lines.Length} lines).");
            var end = Math.Min(lines.Length, startLine + maxLines - 1);
            var sb = new StringBuilder();
            sb.AppendLine($"// {ToVirtualPath(root, fullPath)} — lines {startLine}-{end} of {lines.Length}");
            for (var i = startLine; i <= end; i++)
            {
                var line = lines[i - 1];
                if (line.Length > 600) line = line[..600] + "…";
                sb.AppendLine($"{i,5}: {line}");
                if (sb.Length > MaxReadOutputChars)
                {
                    sb.AppendLine("…output truncated; request a smaller max_lines or a later start_line.");
                    break;
                }
            }
            return new SourceOutcome(true, sb.ToString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new SourceOutcome(false, "Could not read source file: " + ex.Message);
        }
    }

    public SourceOutcome FindFiles(string? query, string? pathFilter, int maxResults)
    {
        var roots = GetRoots();
        if (roots.Count == 0)
            return new SourceOutcome(false, "Source search is not configured (no source roots detected).");
        maxResults = Math.Clamp(maxResults <= 0 ? 40 : maxResults, 1, 100);
        var targets = ResolveSearchTargets(roots, pathFilter);
        if (targets.Error is not null) return new SourceOutcome(false, targets.Error);

        var found = new List<string>();
        var scanned = 0;
        var truncated = false;
        var stop = false;
        foreach (var (root, startPath, singleFile) in targets.Targets)
        {
            if (stop) break;
            if (singleFile is not null)
            {
                var rel = ToVirtualPath(root, singleFile.FullName);
                if (string.IsNullOrWhiteSpace(query) || rel.Contains(query, StringComparison.OrdinalIgnoreCase))
                    found.Add(rel);
                continue;
            }
            foreach (var file in EnumerateFiles(root, startPath, out _))
            {
                if (stop) break;
                scanned++;
                if (scanned > MaxScannedFiles) { truncated = true; stop = true; break; }
                if (!IsAllowedFile(file)) continue;
                var rel = ToVirtualPath(root, file.FullName);
                if (!string.IsNullOrWhiteSpace(query) && !Path.GetFileName(file.Name).Contains(query, StringComparison.OrdinalIgnoreCase))
                    continue;
                found.Add(rel);
                if (found.Count >= maxResults) { truncated = true; stop = true; break; }
            }
        }
        var sb = new StringBuilder();
        if (found.Count == 0) sb.AppendLine("No source files matched.");
        else
        {
            sb.AppendLine($"Files ({found.Count}{(truncated ? "+" : "")}) in {GetRootsSummary()}:");
            foreach (var f in found) sb.AppendLine(f);
        }
        return new SourceOutcome(true, sb.ToString());
    }

    // ---------- resolution / traversal helpers ----------

    private (List<(SourceRoot Root, string StartPath, FileInfo? SingleFile)> Targets, string? Error) ResolveSearchTargets(
        IReadOnlyList<SourceRoot> roots, string? pathFilter)
    {
        var list = new List<(SourceRoot, string, FileInfo?)>();
        if (string.IsNullOrWhiteSpace(pathFilter))
        {
            foreach (var r in roots) list.Add((r, r.FullPath, null));
            return (list, null);
        }
        var p = pathFilter.Trim().Replace('\\', '/');
        if (p.StartsWith('/') || p.Contains("..", StringComparison.Ordinal) || p.Contains(':'))
            return (list, "path must be a virtual path like 'router/LR.Application' or 'repo/docs'.");
        var slash = p.IndexOf('/');
        var label = slash >= 0 ? p[..slash] : p;
        var root = roots.FirstOrDefault(r => string.Equals(r.Label, label, StringComparison.OrdinalIgnoreCase));
        if (root is null)
            return (list, $"Unknown source root '{label}'. Available roots: {GetRootsSummary()}.");
        if (slash < 0) { list.Add((root, root.FullPath, null)); return (list, null); }
        var rel = p[(slash + 1)..];
        var segments = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => s == "." || s == ".."))
            return (list, "path must not contain . or .. segments.");
        var full = Path.GetFullPath(Path.Combine(root.FullPath, rel.Replace('/', Path.DirectorySeparatorChar)));
        if (!IsInsideRoot(root, full)) return (list, "path escapes the source root.");
        if (Directory.Exists(full))
        {
            if (HasReparsePointInPath(root, rel)) return (list, "path contains a symlink/reparse point.");
            list.Add((root, full, null));
            return (list, null);
        }
        if (File.Exists(full))
        {
            if (HasReparsePointInPath(root, rel)) return (list, "path contains a symlink/reparse point.");
            list.Add((root, full, new FileInfo(full)));
            return (list, null);
        }
        return (list, $"Source path '{pathFilter}' not found. Use search_source or find_source_files first.");
    }

    private static bool TryResolveVirtualPath(
        IReadOnlyList<SourceRoot> roots, string? virtualPath,
        out SourceRoot root, out string relPath, out string fullPath, out string? error)
    {
        root = null!;
        relPath = string.Empty;
        fullPath = string.Empty;
        error = null;
        if (string.IsNullOrWhiteSpace(virtualPath))
        {
            error = "Provide a path like 'router/LR.Application/Program.cs'.";
            return false;
        }
        var p = virtualPath.Trim().Replace('\\', '/');
        if (p.StartsWith('/') || p.Contains("..", StringComparison.Ordinal) || p.Contains(':'))
        {
            error = "path must be a virtual path from a search result (no absolute paths or '..').";
            return false;
        }
        var slash = p.IndexOf('/');
        if (slash <= 0)
        {
            error = $"Path must start with a source root label ({string.Join(", ", roots.Select(r => r.Label))}).";
            return false;
        }
        var label = p[..slash];
        var r = roots.FirstOrDefault(x => string.Equals(x.Label, label, StringComparison.OrdinalIgnoreCase));
        if (r is null)
        {
            error = $"Unknown source root '{label}'. Available roots: {string.Join(", ", roots.Select(x => x.Label))}.";
            return false;
        }
        relPath = p[(slash + 1)..];
        var segments = relPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(s => s == "." || s == ".."))
        {
            error = "path must not contain empty, . or .. segments.";
            return false;
        }
        var candidate = Path.GetFullPath(Path.Combine(r.FullPath, relPath.Replace('/', Path.DirectorySeparatorChar)));
        if (!IsInsideRoot(r, candidate))
        {
            error = "path escapes the source root.";
            return false;
        }
        if (HasReparsePointInPath(r, relPath))
        {
            error = "path contains a symlink/reparse point.";
            return false;
        }
        if (!File.Exists(candidate))
        {
            error = $"File '{virtualPath}' not found.";
            return false;
        }
        root = r;
        fullPath = candidate;
        return true;
    }

    private static bool IsInsideRoot(SourceRoot root, string fullPath)
    {
        var normalizedRoot = root.FullPath.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(normalizedRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static bool HasReparsePointInPath(SourceRoot root, string relPath)
    {
        try
        {
            var current = root.FullPath;
            foreach (var seg in relPath.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, seg);
                if (!File.Exists(current) && !Directory.Exists(current)) return false;
                var attrs = File.GetAttributes(current);
                if ((attrs & FileAttributes.ReparsePoint) != 0) return true;
            }
        }
        catch
        {
            return true;
        }
        return false;
    }

    private static IEnumerable<FileInfo> EnumerateFiles(SourceRoot root, string startPath, out int skipped)
    {
        // Iterator with out param isn't allowed; use explicit list for small repo scale.
        skipped = 0;
        var results = new List<FileInfo>();
        var stack = new Stack<string>();
        stack.Push(startPath);
        var rootPrefix = root.FullPath.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    var fi = new FileInfo(file);
                    if (fi.Length == 0 || fi.Length > MaxFileBytes) continue;
                    if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    results.Add(fi);
                    if (results.Count >= MaxScannedFiles) return results;
                }
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    var name = Path.GetFileName(sub);
                    if (SkipDirNames.Contains(name) || name.StartsWith('.')) continue;
                    try
                    {
                        var di = new DirectoryInfo(sub);
                        if ((di.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if (!string.Equals(sub, root.FullPath, StringComparison.OrdinalIgnoreCase) &&
                            (Directory.Exists(Path.Combine(sub, ".git")) || File.Exists(Path.Combine(sub, ".git"))))
                        {
                            // nested repository (e.g. the router inside the parent repo) — skip
                            continue;
                        }
                        var rel = sub.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) ? sub[rootPrefix.Length..].Replace('\\', '/') : sub;
                        if (rel.StartsWith("wwwroot/lib", StringComparison.OrdinalIgnoreCase) ||
                            rel.Contains("/wwwroot/lib/", StringComparison.OrdinalIgnoreCase))
                            continue;
                        stack.Push(sub);
                    }
                    catch { }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return results;
    }

    private static bool IsAllowedFile(FileInfo fi)
    {
        try
        {
            if (!fi.Exists || fi.Length == 0 || fi.Length > MaxFileBytes) return false;
            if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            var ext = fi.Extension;
            if (string.IsNullOrEmpty(ext))
            {
                // allow a couple of extensionless docs/config names
                if (!string.Equals(fi.Name, ".gitignore", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(fi.Name, ".gitattributes", StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            else if (!AllowedExtensions.Contains(ext)) return false;
            if (fi.Name.EndsWith(".min.js", StringComparison.OrdinalIgnoreCase) ||
                fi.Name.EndsWith(".min.css", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fi.Name, "site.css", StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsProbablyBinary(string fullPath)
    {
        try
        {
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[1024];
            var read = fs.Read(buffer, 0, buffer.Length);
            for (var i = 0; i < read; i++)
                if (buffer[i] == 0) return true;
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static string ToVirtualPath(SourceRoot root, string fullPath)
    {
        var rel = Path.GetRelativePath(root.FullPath, fullPath).Replace('\\', '/');
        return root.Label + "/" + rel;
    }
}
