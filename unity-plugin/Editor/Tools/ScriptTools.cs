// ScriptTools — manage_script, apply_text_edits tool implementations.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    internal static class ScriptTools
    {
        /// <summary>
        /// An existing file edit_script / apply_text_edits may rewrite: inside Assets/ or an
        /// embedded package (Packages/&lt;name&gt;/), no '..' segments; a bare path is looked up
        /// under the authoring root, then Assets/.
        /// </summary>
        private static bool TryResolveEditableFile(string path, out string fullPath, out Dictionary<string, object> error)
        {
            error = null;
            if (ProjectPathResolver.TryResolveExistingFileForWrite(path, out fullPath, out _, out var notFound, out var why)) return true;
            error = notFound
                ? new Dictionary<string, object> { { "error", why } }
                : ToolError.Make(ToolErrorCodes.PathOutsideRoot, why, "Only files in Assets/ or an embedded Packages/<name>/ folder can be edited (project settings: manage_project_settings).", false);
            return false;
        }

        /// <summary>Lowercase hex SHA-256 of the UTF-8 bytes of <paramref name="content"/>.</summary>
        private static string Sha256Hex(string content)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            var bytes = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(content));
            var sb = new System.Text.StringBuilder(bytes.Length * 2);
            foreach (var b in bytes)
                sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        /// <summary>File extensions whose edits trigger a script compilation.</summary>
        private static bool TriggersCompilation(string path)
        {
            var ext = Path.GetExtension(path)?.ToLowerInvariant();
            return ext == ".cs" || ext == ".asmdef" || ext == ".asmref";
        }

        /// <summary>
        /// Writes a script, waits for Unity to compile it, and returns the
        /// compiler errors/warnings in the tool response.
        ///
        /// Domain reloads are NOT locked: holding LockReloadAssemblies can
        /// defer the compile itself indefinitely in an unfocused editor. On a
        /// successful compile the reload cuts the connection before the
        /// response is sent — the TS bridge re-sends the request after
        /// reconnect, the rewrite is a no-op, and the recorded outcome of the
        /// compile that started since the call's original start
        /// (CompilationWaiter.TryGetOutcomeSince) is returned. Failed compiles
        /// don't reload, so they respond directly.
        /// </summary>
        private static async Task<object> WriteAndCompileAsync(string fullPath, string resultKey, string relPath, string content, string warning = null)
        {
            // Only compiles that started after this call did (or after the
            // original call, for a re-send) belong to it.
            var since = ExecutionLedger.Resumed?.StartedUtc ?? DateTime.UtcNow;
            var unchanged = File.Exists(fullPath) && File.ReadAllText(fullPath) == content;
            CompilationOutcome outcome = null;

            if (!unchanged)
            {
                File.WriteAllText(fullPath, content);
                AssetDatabase.Refresh();
            }
            else if (!EditorApplication.isCompiling)
            {
                // No-op rewrite — typically the re-send after a domain reload.
                // Return the outcome of the compile the first attempt caused
                // instead of waiting (or worse, forcing a recompile → reload loop).
                outcome = CompilationWaiter.TryGetOutcomeSince(since);
            }

            // Only force a compile when we actually changed something; forcing
            // one on an unchanged retry would trigger another reload and loop.
            outcome ??= await CompilationWaiter.WaitForCompilationAsync(requestIfNoneStarts: !unchanged, notBeforeUtc: since);

            var result = new Dictionary<string, object>
            {
                { resultKey, relPath },
                { "sha256", Sha256Hex(content) },
                { "compilation", outcome.ToDict() }
            };
            if (!outcome.Success)
                result["hint"] = "The file was saved but it now contains compilation errors that need to be fixed.";
            if (warning != null)
                result["warning"] = warning;
            return result;
        }

        /// <summary>
        /// Reads the script body from either 'content' (canonical) or the
        /// common-mistake alias 'contents'. Returns an actionable error when
        /// both are supplied with different values.
        /// </summary>
        private static string GetContentArg(Dictionary<string, object> args, out string error)
        {
            error = null;
            var hasContent = args.ContainsKey("content") && args["content"] != null;
            var hasContents = args.ContainsKey("contents") && args["contents"] != null;
            if (hasContent && hasContents &&
                ToolRegistry.GetString(args, "content") != ToolRegistry.GetString(args, "contents"))
            {
                error = "Both 'content' and 'contents' were provided with different values; pass only 'content'.";
                return null;
            }
            if (hasContent) return ToolRegistry.GetString(args, "content");
            if (hasContents) return ToolRegistry.GetString(args, "contents");
            return "";
        }

        /// <summary>
        /// Warns when a new script's resolved path lands in a top-level Assets
        /// subtree that does not already contain any .cs files — a common sign
        /// the caller expected an existing project subtree (e.g. wrote
        /// "Scripts/Foo.cs" and got "Assets/Scripts/Foo.cs" instead of the
        /// project's "Assets/&lt;Product&gt;/Scripts/Foo.cs"). Returns null when
        /// the path looks fine.
        /// </summary>
        private static string SuspiciousAssetsPathWarning(string fullPath)
        {
            try
            {
                var assetsRoot = Application.dataPath.Replace('\\', '/');
                var normalized = fullPath.Replace('\\', '/');
                if (!normalized.StartsWith(assetsRoot + "/", StringComparison.OrdinalIgnoreCase))
                    return null;

                var rel = normalized.Substring(assetsRoot.Length + 1); // e.g. "Scripts/Foo.cs"
                var firstSlash = rel.IndexOf('/');
                if (firstSlash < 0) return null; // directly under Assets/ — nothing to compare
                var topLevel = rel.Substring(0, firstSlash);
                var topLevelDir = Path.Combine(assetsRoot, topLevel);

                // If this top-level folder is brand-new (we just created it) or
                // has no other .cs, flag it — the file likely belongs in an
                // existing code subtree.
                var existingCs = Directory.Exists(topLevelDir)
                    ? Directory.EnumerateFiles(topLevelDir, "*.cs", SearchOption.AllDirectories)
                        .Any(f => !string.Equals(f.Replace('\\', '/'), normalized, StringComparison.OrdinalIgnoreCase))
                    : false;
                if (existingCs) return null;

                var otherCodeRoots = Directory.EnumerateDirectories(assetsRoot)
                    .Where(d => Directory.EnumerateFiles(d, "*.cs", SearchOption.AllDirectories).Any())
                    .Select(d => "Assets/" + Path.GetFileName(d))
                    .Take(5)
                    .ToList();
                if (otherCodeRoots.Count == 0) return null;

                return $"Path resolved to Assets/{rel}, a top-level folder with no existing C# scripts. " +
                       $"If you meant an existing code subtree, one of these already contains scripts: {string.Join(", ", otherCodeRoots)}.";
            }
            catch { return null; }
        }

        /// <summary>
        /// Deletes now-empty directories upward from <paramref name="startDir"/>
        /// (and their .meta files) until a non-empty dir or the Assets root is
        /// reached. Returns the asset paths removed.
        /// </summary>
        private static List<string> DeleteEmptyDirsUpward(string startDir)
        {
            var removed = new List<string>();
            try
            {
                var assetsRoot = Path.GetFullPath(Application.dataPath);
                var dir = startDir;
                while (!string.IsNullOrEmpty(dir))
                {
                    var full = Path.GetFullPath(dir);
                    if (string.Equals(full, assetsRoot, StringComparison.OrdinalIgnoreCase)) break;
                    if (!full.StartsWith(assetsRoot, StringComparison.OrdinalIgnoreCase)) break;
                    if (!Directory.Exists(full)) break;
                    // Empty = no files and no subdirectories (ignore the folder's
                    // own .meta, which lives in the parent).
                    if (Directory.EnumerateFileSystemEntries(full).Any()) break;

                    var assetPath = ProjectPathResolver.ToAssetPath(full);
                    if (AssetDatabase.DeleteAsset(assetPath))
                        removed.Add(assetPath);
                    else
                        break;
                    dir = Path.GetDirectoryName(full);
                }
            }
            catch { /* best-effort cleanup */ }
            return removed;
        }

        [MCPTool("manage_script", Description = "Create, read, update, or delete C# scripts in the Unity project. Create/update wait for compilation and report compiler errors in the response. create refuses an existing file unless overwrite:true + confirm:true (identical content is a no-op); delete REQUIRES confirm:true (not undoable via Ctrl+Z); create/update/delete support dryRun:true (nothing is written or compiled). Bare paths resolve under the authoring root (default Assets/).", Destructive = true, Tags = new[] { "scripts" }, ResumableActions = new[] { "create", "update", "read", "list" })]
        [MCPParam("action", Required = true, EnumValues = new[] { "create", "read", "update", "delete", "list" }, Description = "Action to perform")]
        [MCPParam("path", Description = "Script path relative to the authoring root (default Assets/), e.g. 'Scripts/MyScript.cs' → 'Assets/Scripts/MyScript.cs'; an explicit 'Assets/…' path is accepted too.")]
        [MCPParam("overwrite", Type = "boolean", Description = "create: replace an existing file (also requires confirm:true). Prefer update for existing scripts.")]
        [MCPParam("confirm", Type = "boolean", Description = "Required (true) for irreversible actions: delete, and create with overwrite over an existing file. Without it the call is refused with CONFIRM_REQUIRED and nothing changes.")]
        [MCPParam("dryRun", Type = "boolean", Description = "Preview what a mutating action would do without doing it (wins over confirm).")]
        [MCPParam("content", Description = "Full script content (for create/update). Alias: 'contents' is also accepted.")]
        [MCPParam("directory", Description = "Directory to list scripts in (for list action)")]
        [MCPParam("startLine", Type = "number", Description = "1-based first line to return (for read; default 1)")]
        [MCPParam("lineCount", Type = "number", Description = "Number of lines to return (for read; max 2000)")]
        [MCPParam("page", Type = "number", Description = "1-based page number (for list; default 1)")]
        [MCPParam("pageSize", Type = "number", Description = "Scripts per page (for list; default 20, max 50)")]
        internal static object ManageScript(Dictionary<string, object> args)
        {
            var action = ToolRegistry.GetString(args, "action");

            switch (action)
            {
                case "read":
                    {
                        var path = ToolRegistry.GetString(args, "path");
                        if (string.IsNullOrEmpty(path))
                            return new Dictionary<string, object> { { "error", "path is required" } };

                        if (!ProjectPathResolver.TryResolveAssetsPath(path, false, out var fullPath, out var pathError))
                            return new Dictionary<string, object> { { "error", pathError } };
                        if (!File.Exists(fullPath))
                            return new Dictionary<string, object> { { "error", $"File not found: {path}" } };

                        var content = File.ReadAllText(fullPath);
                        var lines = SplitLines(content);
                        var totalLines = lines.Length;
                        var rangeRequested = args.ContainsKey("startLine") || args.ContainsKey("lineCount");
                        var startLine = Math.Max(1, ToolRegistry.GetInt(args, "startLine", 1));
                        var lineCount = rangeRequested
                            ? Math.Max(0, Math.Min(2000, ToolRegistry.GetInt(args, "lineCount", 2000)))
                            : totalLines;
                        var selectedLines = rangeRequested
                            ? lines.Skip(startLine - 1).Take(lineCount).ToArray()
                            : lines;
                        var returnedLines = selectedLines.Length;
                        var endLine = returnedLines > 0 ? startLine + returnedLines - 1 : Math.Min(totalLines, startLine - 1);

                        return new Dictionary<string, object>
                        {
                            { "path", path },
                            { "content", rangeRequested ? string.Join("\n", selectedLines) : content },
                            { "sha256", Sha256Hex(content) },
                            { "lines", totalLines },
                            { "totalLines", totalLines },
                            { "startLine", startLine },
                            { "endLine", endLine },
                            { "returnedLines", returnedLines },
                            { "hasMore", endLine < totalLines }
                        };
                    }

                case "create":
                    {
                        var path = ToolRegistry.GetString(args, "path");
                        var content = GetContentArg(args, out var contentKeyError);
                        if (contentKeyError != null)
                            return new Dictionary<string, object> { { "error", contentKeyError } };
                        if (string.IsNullOrEmpty(path))
                            return new Dictionary<string, object> { { "error", "path is required" } };
                        if (string.IsNullOrEmpty(content))
                            return new Dictionary<string, object> { { "error", "content is required (pass the script text in 'content')" } };

                        if (!ProjectPathResolver.TryResolveAuthoringPath(path, false, out var fullPath, out var pathError))
                            return ToolError.Make(ToolErrorCodes.PathOutsideRoot, pathError, "Use a path under the authoring root (manage_editor get_authoring_root), or widen it with set_authoring_root.");

                        // An existing file is only replaced with overwrite:true + confirm:true.
                        // Identical content is a no-op (also the post-domain-reload retry of
                        // this very create), so it needs neither.
                        var exists = File.Exists(fullPath);
                        var identical = exists && File.ReadAllText(fullPath) == content;
                        var assetPathForGate = ProjectPathResolver.ToAssetPath(fullPath);
                        if (exists && !identical && !ToolRegistry.GetBool(args, "overwrite") && !MutationGate.IsDryRun(args))
                            return AuthoringAssets.ExistsError(assetPathForGate, "path", "use action 'update' to change an existing script; overwrite keeps the GUID");
                        var createGate = MutationGate.Check(args, "create",
                            exists && !identical ? $"REPLACE the existing file '{assetPathForGate}' ({content.Length} chars{(TriggersCompilation(path) ? "; a compile follows" : "")}; not undoable via Ctrl+Z)"
                                : identical ? $"nothing ('{assetPathForGate}' already has this exact content)"
                                : $"create '{assetPathForGate}' ({content.Length} chars{(TriggersCompilation(path) ? "; a compile follows" : "")})",
                            requiresConfirm: exists && !identical,
                            preview: () => new Dictionary<string, object> { { "assetPath", assetPathForGate }, { "exists", exists }, { "unchanged", identical }, { "triggersCompilation", TriggersCompilation(path) } });
                        if (createGate != null) return createGate;

                        var dir = Path.GetDirectoryName(fullPath);
                        if (!Directory.Exists(dir))
                            Directory.CreateDirectory(dir);

                        var pathWarning = SuspiciousAssetsPathWarning(fullPath);

                        if (TriggersCompilation(path))
                            return WriteAndCompileAsync(fullPath, "created", path, content, pathWarning);

                        File.WriteAllText(fullPath, content);
                        AssetDatabase.Refresh();

                        var createResult = new Dictionary<string, object> { { "created", path }, { "sha256", Sha256Hex(content) } };
                        if (pathWarning != null) createResult["warning"] = pathWarning;
                        return createResult;
                    }

                case "update":
                    {
                        var path = ToolRegistry.GetString(args, "path");
                        var content = GetContentArg(args, out var contentKeyError);
                        if (contentKeyError != null)
                            return new Dictionary<string, object> { { "error", contentKeyError } };
                        if (string.IsNullOrEmpty(path))
                            return new Dictionary<string, object> { { "error", "path is required" } };
                        if (string.IsNullOrEmpty(content))
                            return new Dictionary<string, object> { { "error", "content is required (pass the script text in 'content')" } };

                        if (!ProjectPathResolver.TryResolveAuthoringPath(path, false, out var fullPath, out var pathError))
                            return ToolError.Make(ToolErrorCodes.PathOutsideRoot, pathError, "Use a path under the authoring root (manage_editor get_authoring_root), or widen it with set_authoring_root.");
                        if (!File.Exists(fullPath))
                            return new Dictionary<string, object> { { "error", $"File not found: {path}" } };

                        var updateAssetPath = ProjectPathResolver.ToAssetPath(fullPath);
                        var previousContent = File.ReadAllText(fullPath);
                        var updateGate = MutationGate.Check(args, "update",
                            previousContent == content ? $"nothing ('{updateAssetPath}' already has this exact content)"
                                : $"replace the content of '{updateAssetPath}' ({previousContent.Length} → {content.Length} chars{(TriggersCompilation(path) ? "; a compile follows" : "")}; not undoable via Ctrl+Z)",
                            requiresConfirm: false,
                            preview: () => new Dictionary<string, object> { { "assetPath", updateAssetPath }, { "unchanged", previousContent == content }, { "sha256Before", Sha256Hex(previousContent) }, { "sha256After", Sha256Hex(content) } });
                        if (updateGate != null) return updateGate;

                        if (TriggersCompilation(path))
                            return WriteAndCompileAsync(fullPath, "updated", path, content);

                        File.WriteAllText(fullPath, content);
                        AssetDatabase.Refresh();

                        return new Dictionary<string, object> { { "updated", path }, { "sha256", Sha256Hex(content) } };
                    }

                case "delete":
                    {
                        var path = ToolRegistry.GetString(args, "path");
                        if (string.IsNullOrEmpty(path))
                            return new Dictionary<string, object> { { "error", "path is required" } };

                        if (!ProjectPathResolver.TryResolveAuthoringPath(path, false, out var fullPath, out var pathError))
                            return ToolError.Make(ToolErrorCodes.PathOutsideRoot, pathError);
                        var assetPath = ProjectPathResolver.ToAssetPath(fullPath);
                        var parentDir = Path.GetDirectoryName(fullPath);
                        var gate = MutationGate.Check(args, "delete", $"permanently delete script '{assetPath}' (not undoable via Ctrl+Z; a compile follows)", requiresConfirm: true,
                            preview: () => new Dictionary<string, object> { { "assetPath", assetPath }, { "exists", File.Exists(fullPath) } });
                        if (gate != null) return gate;
                        if (!AssetDatabase.DeleteAsset(assetPath))
                            return new Dictionary<string, object> { { "error", $"Could not delete: {assetPath}" } };

                        var deleteResult = new Dictionary<string, object> { { "deleted", path } };
                        var removedDirs = DeleteEmptyDirsUpward(parentDir);
                        if (removedDirs.Count > 0) deleteResult["removedEmptyDirectories"] = new List<object>(removedDirs.Cast<object>());
                        return deleteResult;
                    }

                case "list":
                    {
                        var directory = ToolRegistry.GetString(args, "directory", "");
                        if (!ProjectPathResolver.TryResolveAssetsPath(directory, true, out var searchDir, out var pathError))
                            return new Dictionary<string, object> { { "error", pathError } };
                        if (!Directory.Exists(searchDir))
                            return new Dictionary<string, object> { { "error", $"Directory not found: {directory}" } };

                        var files = ProjectPathResolver.GetFilesUnderRoot(searchDir, "*.cs")
                            .Select(ProjectPathResolver.ToAssetPath)
                            .Select(f => f.Substring("Assets/".Length))
                            .OrderBy(f => f, StringComparer.Ordinal)
                            .ToList();

                        var pagingRequested = args.ContainsKey("page") || args.ContainsKey("pageSize");
                        if (!pagingRequested)
                            return new Dictionary<string, object> { { "scripts", files }, { "count", files.Count } };

                        var page = Math.Max(1, ToolRegistry.GetInt(args, "page", 1));
                        var pageSize = Math.Max(1, Math.Min(50, ToolRegistry.GetInt(args, "pageSize", 20)));
                        var pageCount = (files.Count + pageSize - 1) / pageSize;
                        var pageOffset = (long)(page - 1) * pageSize;
                        var scripts = pageOffset >= files.Count
                            ? new List<string>()
                            : files.Skip((int)pageOffset).Take(pageSize).ToList();

                        return new Dictionary<string, object>
                        {
                            { "scripts", scripts },
                            { "count", files.Count },
                            { "page", page },
                            { "pageSize", pageSize },
                            { "pageCount", pageCount },
                            { "hasMore", page < pageCount }
                        };
                    }

                default:
                    return new Dictionary<string, object> { { "error", $"Unknown action: {action}" } };
            }
        }

        private static string[] SplitLines(string content)
        {
            if (content.Length == 0)
                return new string[0];

            var lines = content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            if (lines.Length > 0 && lines[lines.Length - 1].Length == 0)
                return lines.Take(lines.Length - 1).ToArray();
            return lines;
        }

        [MCPTool("apply_text_edits", Description = "Apply surgical text edits to a file (line-range replacements). More efficient than rewriting entire scripts. C# edits wait for compilation and report compiler errors in the response. A re-send after the edit's own compile reloaded the domain is checked against the hashes recorded before the write and never applies the edits twice.", Tags = new[] { "scripts" }, ResumesAfterReload = true)]
        [MCPParam("path", Required = true, Description = "File path relative to project root")]
        [MCPParam("edits", Required = true, Type = "array", Description = "Array of edits to apply", JsonSchema = "{\"type\":\"array\",\"items\":{\"type\":\"object\",\"properties\":{\"startLine\":{\"type\":\"number\",\"description\":\"1-based start line\"},\"endLine\":{\"type\":\"number\",\"description\":\"1-based end line (inclusive)\"},\"newText\":{\"type\":\"string\",\"description\":\"Replacement text\"}},\"required\":[\"startLine\",\"endLine\",\"newText\"]}}")]
        [MCPParam("expectedSha256", Description = "Optional SHA-256 (lowercase hex) of the file content as last read; the edit fails if the file changed since")]
        internal static object ApplyTextEdits(Dictionary<string, object> args)
        {
            var path = ToolRegistry.GetString(args, "path");
            if (string.IsNullOrEmpty(path))
                return new Dictionary<string, object> { { "error", "path is required" } };

            if (!TryResolveEditableFile(path, out var fullPath, out var pathError))
                return pathError;
            if (!File.Exists(fullPath))
                return new Dictionary<string, object> { { "error", $"File not found: {path}" } };

            var edits = args.ContainsKey("edits") ? args["edits"] as List<object> : null;
            if (edits == null || edits.Count == 0)
                return new Dictionary<string, object> { { "error", "edits array is required" } };

            var originalContent = File.ReadAllText(fullPath);
            var expectedSha256 = ToolRegistry.GetString(args, "expectedSha256");
            var shaMismatch = !string.IsNullOrEmpty(expectedSha256)
                && !string.Equals(Sha256Hex(originalContent), expectedSha256, StringComparison.OrdinalIgnoreCase);

            // Re-send after this call's own compile reloaded the domain: line
            // numbers now point past the edit, so re-applying would hit other lines.
            var resumeError = TryResumeWrite(originalContent, path, out var resumeNote);
            if (resumeError != null) return resumeError;
            if (resumeNote != null)
            {
                var appliedBefore = resumeNote.TryGetValue("n", out var n) && int.TryParse(n, out var count) ? count : 0;
                return ResumedWriteAsync(fullPath, "path", path, originalContent, new Dictionary<string, object> { { "applied", appliedBefore } });
            }

            var lines = new List<string>(SplitLines(originalContent));
            var originalJoined = string.Join("\n", lines) + "\n";

            // Validate EVERY edit before touching anything (all-or-nothing): a
            // misspelled key or an out-of-range line refuses the whole call.
            var validated = ValidateTextEdits(edits, lines.Count, out var editProblems, out var editWarnings);
            if (validated == null)
                return ToolError.Make(ToolErrorCodes.InvalidArgs,
                    $"apply_text_edits: nothing was changed — {editProblems.Count} invalid edit(s): " + string.Join("; ", editProblems.OfType<Dictionary<string, object>>().Select(p => p["error"])),
                    "Each edit is {startLine, endLine, newText} with 1 ≤ startLine ≤ endLine ≤ lineCount (manage_script read shows the lines).", false,
                    new Dictionary<string, object> { { "editProblems", editProblems }, { "lineCount", lines.Count } });

            // Apply edits in reverse order to preserve line numbers
            var sortedEdits = validated.OrderByDescending(e => e.start).ToList();

            int applied = 0, skipped = 0, alreadyApplied = 0;
            foreach (var edit in sortedEdits)
            {
                var startLine = edit.start - 1; // Convert to 0-based
                var endLine = edit.end - 1;
                var newText = edit.text;

                var newLines = newText.Replace("\r\n", "\n").Split('\n');

                // Idempotency guard: if the file already contains exactly newText at startLine,
                // this edit was applied before (duplicate edit entry or client retry after a
                // timeout). Re-applying would insert the block a second time whenever newText
                // begins with the original line — the classic "block duplicated, CS0102 cascade"
                // failure. Skip instead.
                if (startLine + newLines.Length <= lines.Count)
                {
                    bool identical = true;
                    for (int i = 0; i < newLines.Length; i++)
                    {
                        if (!string.Equals(lines[startLine + i], newLines[i], StringComparison.Ordinal))
                        {
                            identical = false;
                            break;
                        }
                    }
                    if (identical && newLines.Length > endLine - startLine + 1)
                    {
                        alreadyApplied++;
                        continue;
                    }
                }

                lines.RemoveRange(startLine, endLine - startLine + 1);
                lines.InsertRange(startLine, newLines);
                applied++;
            }

            var newContent = string.Join("\n", lines) + "\n";

            // Preserve the file's dominant line ending: SplitLines normalized to
            // LF for editing, but rewriting a CRLF file with bare LF churns every
            // line in git diffs (and fights .gitattributes/editorconfig).
            var crlfCount = CountOccurrences(originalContent, "\r\n");
            var lfTotal = CountOccurrences(originalContent, "\n");
            var writeCrLf = crlfCount > lfTotal - crlfCount;
            // Nothing applied (every edit already present): keep the file byte-for-byte
            // (no added trailing newline, no rewrite, no compile).
            var contentToWrite = applied == 0 ? originalContent : writeCrLf ? newContent.Replace("\n", "\r\n") : newContent;

            // SHA precondition: reject when the file changed since it was read —
            // UNLESS this is a post-domain-reload retry that already sees the
            // post-edit content (alreadyApplied idempotency, or a no-op result),
            // in which case the current sha legitimately differs.
            if (shaMismatch && !(applied == 0 && alreadyApplied > 0) && newContent != originalJoined)
            {
                return new Dictionary<string, object>
                {
                    { "error", "expectedSha256 mismatch: the file changed since it was read; re-read the file and retry." },
                    { "actualSha256", Sha256Hex(originalContent) }
                };
            }

            if (applied > 0) RecordPlannedWrite(originalContent, contentToWrite, applied);

            if (TriggersCompilation(fullPath))
            {
                return ApplyEditsAndCompileAsync(fullPath, path, contentToWrite, applied, skipped, alreadyApplied, editWarnings);
            }

            if (contentToWrite != originalContent)
            {
                try
                {
                    File.WriteAllText(fullPath, contentToWrite);
                }
                catch (IOException ex)
                {
                    return new Dictionary<string, object> { { "error", $"Failed to write file: {ex.Message}" } };
                }

                AssetDatabase.Refresh();
            }

            var result = new Dictionary<string, object>
            {
                { "applied", applied },
                { "path", path },
                { "sha256", Sha256Hex(contentToWrite) }
            };
            if (skipped > 0)
                result["skipped"] = skipped;
            if (alreadyApplied > 0)
                result["alreadyApplied"] = alreadyApplied;
            if (contentToWrite == originalContent)
                result["unchanged"] = true;
            if (editWarnings.Count > 0)
                result["argWarnings"] = editWarnings;
            return result;
        }

        private static readonly string[] TextEditKeys = { "startLine", "endLine", "newText" };

        /// <summary>
        /// Validate apply_text_edits entries: each an object with integer startLine/endLine
        /// (1 ≤ startLine ≤ endLine ≤ <paramref name="lineCount"/>) and a string newText,
        /// no two edits overlapping. Unknown keys become warnings (with did-you-mean; a
        /// misspelling of a required key is reported with the problem). Null when any
        /// edit is invalid.
        /// </summary>
        internal static List<(int start, int end, string text)> ValidateTextEdits(List<object> edits, int lineCount, out List<object> problems, out List<object> warnings)
        {
            problems = new List<object>();
            warnings = new List<object>();
            var result = new List<(int start, int end, string text, int index)>();
            for (var i = 0; i < edits.Count; i++)
            {
                if (!(edits[i] is Dictionary<string, object> e))
                {
                    problems.Add(new Dictionary<string, object> { { "edit", i }, { "error", $"edits[{i}] must be an object {{startLine, endLine, newText}}." } });
                    continue;
                }
                var unknown = e.Keys.Where(k => !TextEditKeys.Contains(k)).ToList();
                foreach (var k in unknown)
                {
                    var guess = StringSuggest.Closest(k, TextEditKeys);
                    var w = new Dictionary<string, object> { { "edit", i }, { "key", k }, { "message", $"edits[{i}]: unknown key '{k}'" + (guess != null ? $" — did you mean '{guess}'?" : "") } };
                    if (guess != null) w["didYouMean"] = guess;
                    warnings.Add(w);
                }
                string Missing(string key)
                {
                    var alias = unknown.FirstOrDefault(k => StringSuggest.Closest(k, TextEditKeys) == key);
                    return $"edits[{i}] is missing '{key}'" + (alias != null ? $" (got '{alias}' — did you mean '{key}'?)" : "") + ".";
                }
                var errs = new List<string>();
                long start = 0, end = 0;
                if (!e.TryGetValue("startLine", out var s) || s == null) errs.Add(Missing("startLine"));
                else if (!SerializedEdit.TryLong(s, out start)) errs.Add($"edits[{i}].startLine must be an integer.");
                if (!e.TryGetValue("endLine", out var en) || en == null) errs.Add(Missing("endLine"));
                else if (!SerializedEdit.TryLong(en, out end)) errs.Add($"edits[{i}].endLine must be an integer.");
                string text = null;
                if (!e.TryGetValue("newText", out var t) || t == null) errs.Add(Missing("newText"));
                else if (!(t is string ts)) errs.Add($"edits[{i}].newText must be a string.");
                else text = ts;
                if (errs.Count == 0)
                {
                    if (start < 1 || end < start || end > lineCount)
                        errs.Add($"edits[{i}] lines {start}–{end} are out of range (the file has {lineCount} line(s); need 1 ≤ startLine ≤ endLine ≤ {lineCount}).");
                }
                if (errs.Count > 0)
                {
                    problems.Add(new Dictionary<string, object> { { "edit", i }, { "error", string.Join(" ", errs) } });
                    continue;
                }
                result.Add(((int)start, (int)end, text, i));
            }
            var ordered = result.OrderBy(r => r.start).ToList();
            for (var k = 1; k < ordered.Count; k++)
            {
                if (ordered[k].start <= ordered[k - 1].end)
                    problems.Add(new Dictionary<string, object> { { "edit", ordered[k].index }, { "error", $"edits[{ordered[k].index}] (lines {ordered[k].start}–{ordered[k].end}) overlaps edits[{ordered[k - 1].index}] (lines {ordered[k - 1].start}–{ordered[k - 1].end})." } });
            }
            return problems.Count > 0 ? null : result.Select(r => (r.start, r.end, r.text)).ToList();
        }

        private static async Task<object> ApplyEditsAndCompileAsync(string fullPath, string relPath, string content, int applied, int skipped, int alreadyApplied, List<object> warnings)
        {
            var writeResult = await WriteAndCompileAsync(fullPath, "path", relPath, content) as Dictionary<string, object>;
            writeResult["applied"] = applied;
            if (skipped > 0)
                writeResult["skipped"] = skipped;
            if (alreadyApplied > 0)
                writeResult["alreadyApplied"] = alreadyApplied;
            if (warnings != null && warnings.Count > 0)
                writeResult["argWarnings"] = warnings;
            return writeResult;
        }

        // ─── edit_script: fuzzy string-replacement editing ─────────────────

        [MCPTool("edit_script", Description = "Edit a text file (C#, shader, uxml, uss, json, …) by exact string replacement. oldString must match exactly once (or set expectedOccurrences). Matching tolerates leading/trailing whitespace differences per line and adapts the replacement's indentation to the file. C# edits wait for compilation and report compiler errors in the response. Prefer this over rewriting whole files. A re-send after the edit's own compile reloaded the domain is checked against the hashes recorded before the write and never applies the edit twice. When oldString is not found, closestMatch shows the best partial match and the first line that differs.", Tags = new[] { "scripts" }, ResumesAfterReload = true)]
        [MCPParam("path", Required = true, Description = "File path relative to project root or Assets/")]
        [MCPParam("oldString", Required = true, Description = "The exact text to replace (include a few surrounding lines for uniqueness)")]
        [MCPParam("newString", Required = true, Description = "The replacement text")]
        [MCPParam("expectedOccurrences", Type = "number", Description = "How many occurrences to replace (default 1; fails if the actual count differs)")]
        [MCPParam("expectedSha256", Description = "Optional SHA-256 (lowercase hex) of the file content as last read; the edit fails if the file changed since")]
        internal static object EditScript(Dictionary<string, object> args)
        {
            var path = ToolRegistry.GetString(args, "path");
            if (string.IsNullOrEmpty(path))
                return new Dictionary<string, object> { { "error", "path is required" } };

            if (!TryResolveEditableFile(path, out var fullPath, out var pathError))
                return pathError;
            if (!File.Exists(fullPath))
                return new Dictionary<string, object> { { "error", $"File not found: {path}" } };

            var oldString = ToolRegistry.GetString(args, "oldString");
            var newString = ToolRegistry.GetString(args, "newString");
            if (string.IsNullOrEmpty(oldString))
                return new Dictionary<string, object> { { "error", "oldString is required" } };
            var expected = ToolRegistry.GetInt(args, "expectedOccurrences", 1);

            var content = File.ReadAllText(fullPath);
            // LLMs emit \n; files on Windows are often \r\n. Normalize for
            // matching, restore the file's dominant line ending on write.
            var usesCrLf = content.Contains("\r\n");
            var normalized = usesCrLf ? content.Replace("\r\n", "\n") : content;
            var findNorm = oldString.Replace("\r\n", "\n");
            var replaceNorm = newString.Replace("\r\n", "\n");

            var expectedSha256 = ToolRegistry.GetString(args, "expectedSha256");
            var shaMismatch = !string.IsNullOrEmpty(expectedSha256)
                && !string.Equals(Sha256Hex(content), expectedSha256, StringComparison.OrdinalIgnoreCase);

            // The re-send of this very call after its compile reloaded the
            // domain: decide from the hashes recorded before the write, never by
            // matching again (a deletion no longer matches; an insertion whose
            // newString contains oldString would match a second time).
            var resumeError = TryResumeWrite(content, path, out var resumeNote);
            if (resumeError != null) return resumeError;
            if (resumeNote != null)
            {
                var replaced = resumeNote.TryGetValue("n", out var n) && int.TryParse(n, out var count) ? count : expected;
                return ResumedWriteAsync(fullPath, "edited", path, content, new Dictionary<string, object> { { "replacements", replaced } });
            }

            var (result, matches) = FuzzyReplace(normalized, findNorm, replaceNorm, expected);
            var alreadyAppliedRetry = false;
            if (result == null)
            {
                // oldString gone but newString present: most likely the same
                // edit re-sent under a new request id (a client-side retry after
                // a lost response). Reported as alreadyApplied, not as an edit.
                if (matches == 0 && !string.IsNullOrEmpty(replaceNorm) && normalized.Contains(replaceNorm))
                {
                    result = normalized;
                    matches = 0;
                    alreadyAppliedRetry = true;
                }
                else
                {
                    var failure = new Dictionary<string, object>
                    {
                        { "error", matches == 0
                            ? "oldString not found in the file (even with whitespace-tolerant matching)."
                            : $"oldString matched {matches} time(s), expected {expected}. Add surrounding context lines to make it unique, or set expectedOccurrences." }
                    };
                    if (matches == 0)
                    {
                        var closest = DescribeClosestMatch(normalized, findNorm);
                        if (closest != null) failure["closestMatch"] = closest;
                    }
                    return failure;
                }
            }

            // SHA precondition: reject when the file changed since it was read —
            // UNLESS this is a post-domain-reload retry (newString already present),
            // in which case the current sha legitimately reflects the applied edit.
            if (shaMismatch && !alreadyAppliedRetry)
            {
                return new Dictionary<string, object>
                {
                    { "error", "expectedSha256 mismatch: the file changed since it was read; re-read the file and retry." },
                    { "actualSha256", Sha256Hex(content) }
                };
            }

            var finalContent = usesCrLf ? result.Replace("\n", "\r\n") : result;
            var extras = new Dictionary<string, object> { { "replacements", matches } };
            if (alreadyAppliedRetry)
            {
                extras["alreadyApplied"] = true;
                extras["note"] = "oldString was not found but newString is already in the file, so nothing was changed. Verify this is the edit you meant.";
            }
            var joined = JoinedLineWarning(findNorm, replaceNorm);
            if (joined != null && !alreadyAppliedRetry) extras["warning"] = joined;
            if (!alreadyAppliedRetry) RecordPlannedWrite(content, finalContent, matches);

            if (TriggersCompilation(fullPath))
                return WithExtrasAsync(WriteAndCompileAsync(fullPath, "edited", path, finalContent), extras);

            if (finalContent != content)
            {
                File.WriteAllText(fullPath, finalContent);
                AssetDatabase.Refresh();
            }
            var editResult = new Dictionary<string, object> { { "edited", path }, { "sha256", Sha256Hex(finalContent) } };
            foreach (var kv in extras) editResult[kv.Key] = kv.Value;
            return editResult;
        }

        // ─── Resume after a domain reload (ExecutionLedger) ────────────────

        /// <summary>
        /// Records, before the write, the hashes a re-send of this call needs to
        /// tell "already written" from "never written" (main thread, no-op
        /// outside a tracked call).
        /// </summary>
        private static void RecordPlannedWrite(string before, string after, int count)
        {
            ExecutionLedger.Annotate(ExecutionLedger.FormatNote(new Dictionary<string, string>
            {
                { "pre", Sha256Hex(before) },
                { "post", Sha256Hex(after) },
                { "n", count.ToString(System.Globalization.CultureInfo.InvariantCulture) }
            }));
        }

        /// <summary>
        /// For the re-send of a call that already started before a domain reload:
        /// returns the recorded note via <paramref name="appliedNote"/> when the file
        /// already holds the post-edit content (do not apply again), an error when
        /// the file changed to something else since, and null/null when the write
        /// never happened (apply normally).
        /// </summary>
        internal static Dictionary<string, object> TryResumeWrite(string currentContent, string path, out Dictionary<string, string> appliedNote)
        {
            appliedNote = null;
            var resumed = ExecutionLedger.Resumed;
            if (resumed == null) return null;
            var note = ExecutionLedger.ParseNote(resumed.Note);
            if (!note.TryGetValue("pre", out var pre) || !note.TryGetValue("post", out var post)) return null;
            var current = Sha256Hex(currentContent);
            if (string.Equals(current, post, StringComparison.Ordinal))
            {
                appliedNote = note;
                return null;
            }
            if (string.Equals(current, pre, StringComparison.Ordinal)) return null;
            return ToolError.Make(ToolErrorCodes.Interrupted,
                $"This request already wrote '{path}' before a domain reload interrupted it, and the file has changed again since. The edit was NOT applied a second time.",
                "Re-read the file (manage_script read) and send a new edit if one is still needed.", false,
                new Dictionary<string, object> { { "actualSha256", current }, { "postEditSha256", post } });
        }

        /// <summary>Answers a resumed call whose edit is already on disk: no write, the compile outcome of the pre-reload compile.</summary>
        private static object ResumedWriteAsync(string fullPath, string resultKey, string relPath, string content, Dictionary<string, object> extras)
        {
            extras["resumedAfterDomainReload"] = true;
            extras["note"] = "The edit was written before a domain reload interrupted this call; it was not applied again.";
            if (TriggersCompilation(fullPath))
                return WithExtrasAsync(WriteAndCompileAsync(fullPath, resultKey, relPath, content), extras);
            var result = new Dictionary<string, object> { { resultKey, relPath }, { "sha256", Sha256Hex(content) } };
            foreach (var kv in extras) result[kv.Key] = kv.Value;
            return result;
        }

        private static async Task<object> WithExtrasAsync(Task<object> write, Dictionary<string, object> extras)
        {
            var result = await write as Dictionary<string, object>;
            if (result == null) return result;
            foreach (var kv in extras)
            {
                // Keep the compile hint/warning of the write itself.
                if (result.ContainsKey(kv.Key) && (kv.Key == "warning" || kv.Key == "note")) result[kv.Key] = result[kv.Key] + " " + kv.Value;
                else result[kv.Key] = kv.Value;
            }
            return result;
        }

        /// <summary>
        /// Warns when the replacement swallows a line break the pattern had at its
        /// end (or start): the neighbouring line is joined onto the edited one,
        /// which later edits then fail to match.
        /// </summary>
        internal static string JoinedLineWarning(string find, string replace)
        {
            if (string.IsNullOrEmpty(replace)) return null;
            if (find.EndsWith("\n") && !replace.EndsWith("\n"))
                return "oldString ended with a line break but newString does not, so the following line was joined onto the edited one. Add the trailing newline to newString if that was not intended.";
            if (find.StartsWith("\n") && !replace.StartsWith("\n"))
                return "oldString started with a line break but newString does not, so the edited text was joined onto the previous line. Add the leading newline to newString if that was not intended.";
            return null;
        }

        /// <summary>
        /// When oldString is not found: the place that matches the most leading
        /// lines of the pattern (whitespace-tolerant) and the first line that
        /// differs, or a line that contains the pattern's first line inside
        /// longer text (two lines merged by an earlier edit). Null when nothing
        /// resembles the pattern.
        /// </summary>
        internal static Dictionary<string, object> DescribeClosestMatch(string content, string find)
        {
            var lines = content.Split('\n');
            var pattern = find.Split('\n').SkipWhile(string.IsNullOrWhiteSpace).Reverse().SkipWhile(string.IsNullOrWhiteSpace).Reverse().ToArray();
            if (pattern.Length == 0) return null;

            int bestStart = -1, bestLength = 0;
            for (var i = 0; i < lines.Length; i++)
            {
                var k = 0;
                while (k < pattern.Length && i + k < lines.Length && string.Equals(lines[i + k].Trim(), pattern[k].Trim(), StringComparison.Ordinal)) k++;
                if (k > bestLength) { bestLength = k; bestStart = i; }
            }
            if (bestLength > 0)
            {
                var differingFileLine = bestStart + bestLength;
                return new Dictionary<string, object>
                {
                    { "line", bestStart + 1 },
                    { "matchedLines", bestLength },
                    { "patternLines", pattern.Length },
                    { "firstDifference", new Dictionary<string, object>
                        {
                            { "patternLine", bestLength + 1 },
                            { "fileLine", differingFileLine + 1 },
                            { "expected", pattern[bestLength] },
                            { "actual", differingFileLine < lines.Length ? lines[differingFileLine] : "<end of file>" }
                        } }
                };
            }

            var first = pattern[0].Trim();
            if (first.Length == 0) return null;
            for (var i = 0; i < lines.Length; i++)
            {
                var trimmed = lines[i].Trim();
                if (trimmed.Length > first.Length && trimmed.IndexOf(first, StringComparison.Ordinal) >= 0)
                    return new Dictionary<string, object>
                    {
                        { "line", i + 1 },
                        { "matchedLines", 0 },
                        { "patternLines", pattern.Length },
                        { "actual", lines[i] },
                        { "hint", "The first line of oldString appears inside this longer line — an earlier edit may have joined two lines. Copy the line exactly as it is now." }
                    };
            }
            return null;
        }

        /// <summary>
        /// Replaces occurrences of <paramref name="find"/> in <paramref name="content"/>.
        /// First tries exact matching; if that finds nothing, retries with
        /// per-line whitespace-tolerant matching and re-indents the replacement
        /// to the matched block's actual indentation.
        /// Returns (newContent, matchCount); newContent is null when the match
        /// count does not equal <paramref name="expected"/>.
        /// </summary>
        private static (string, int) FuzzyReplace(string content, string find, string replace, int expected)
        {
            // Pass 1: exact.
            var exactCount = CountOccurrences(content, find);
            if (exactCount > 0)
            {
                if (exactCount != expected) return (null, exactCount);
                return (ReplaceAll(content, find, replace), exactCount);
            }

            // Pass 2: whitespace-tolerant, line-based.
            var contentLines = content.Split('\n');
            var findLines = find.Split('\n');
            // Ignore fully-empty leading/trailing lines in the pattern.
            var f = findLines.SkipWhile(string.IsNullOrWhiteSpace).Reverse().SkipWhile(string.IsNullOrWhiteSpace).Reverse().ToArray();
            if (f.Length == 0) return (null, 0);

            var matchStarts = new List<int>();
            for (int i = 0; i + f.Length <= contentLines.Length; i++)
            {
                bool match = true;
                for (int j = 0; j < f.Length; j++)
                {
                    if (!string.Equals(contentLines[i + j].Trim(), f[j].Trim(), StringComparison.Ordinal))
                    {
                        match = false;
                        break;
                    }
                }
                if (match) matchStarts.Add(i);
            }

            if (matchStarts.Count != expected || matchStarts.Count == 0)
                return (null, matchStarts.Count);

            // Rebuild, replacing matched line ranges (back to front) with the
            // replacement re-indented to the matched block's indentation.
            var lines = contentLines.ToList();
            var replaceLines = replace.Split('\n');
            var patternIndent = LeadingWhitespace(f[0]);

            foreach (var start in matchStarts.AsEnumerable().Reverse())
            {
                var actualIndent = LeadingWhitespace(lines[start]);
                var adapted = replaceLines.Select(line =>
                {
                    if (string.IsNullOrWhiteSpace(line)) return line;
                    // Swap the pattern's base indent for the file's actual indent.
                    if (patternIndent.Length > 0 && line.StartsWith(patternIndent))
                        return actualIndent + line.Substring(patternIndent.Length);
                    if (patternIndent.Length == 0)
                        return actualIndent + line;
                    return line;
                }).ToList();

                lines.RemoveRange(start, f.Length);
                lines.InsertRange(start, adapted);
            }

            return (string.Join("\n", lines), matchStarts.Count);
        }

        private static string LeadingWhitespace(string line)
        {
            int i = 0;
            while (i < line.Length && (line[i] == ' ' || line[i] == '\t')) i++;
            return line.Substring(0, i);
        }

        private static int CountOccurrences(string content, string find)
        {
            int count = 0, index = 0;
            while ((index = content.IndexOf(find, index, StringComparison.Ordinal)) >= 0)
            {
                count++;
                index += find.Length;
            }
            return count;
        }

        private static string ReplaceAll(string content, string find, string replace)
        {
            return content.Replace(find, replace);
        }
    }
}

#endif
