// UitkTools — manage_uitk: author UI Toolkit screens end to end.
//
//   files      create_uxml / create_uss (content or template), read, write
//              (expectedSha256 guard), validate — every write is imported
//              synchronously and returns the importer's errors/warnings plus a
//              schema check of element types and attributes (UitkValidation).
//   structure  edit_uxml: insert / remove / move / set on the UXML DOM
//              (UxmlDocument, formatting preserved), link_stylesheet on a UXML
//              file or a live document.
//   runtime    setup_document (GameObject + UIDocument + PanelSettings with a
//              theme), get_visual_tree (live document or a UXML laid out
//              offscreen: types, names, classes, text, bindings, rects, resolved
//              style subset; paths usable as ui_interact `element`),
//              modify_element (text, classes, inline style, enabled, visible,
//              value … on the live tree).
//   render     the UI alone as a PNG (UitkPanels offscreen panel / live panel
//              swap) for visual self-checks.
//
// Asset writes are not undoable; setup_document's scene changes are one
// Ctrl+Z step; live tree edits are neither saved nor undoable.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

using UnityEditor;

using UnityEngine;
using UnityEngine.UIElements;

namespace UnityMCP
{
    internal static class UitkTools
    {
        public static readonly string[] Actions =
        {
            "create_uxml", "create_uss", "read", "write", "validate", "edit_uxml", "link_stylesheet",
            "setup_document", "get_visual_tree", "modify_element", "render"
        };

        private const string ElementSpecSchema = @"{ ""type"": ""object"", ""description"": ""Element spec: {type (Button, Label, VisualElement, ScrollView, TextField, Toggle, Slider, DropdownField, … or a custom [UxmlElement] class), name, classes ([..] or 'a b'), text, style (inline 'width: 200px; …' or {width: 200, backgroundColor: '#333'}), attributes {uxml-attribute: value, null removes}, children [specs]}."" }";

        [MCPTool("manage_uitk", Tags = new[] { "ui/uitk" }, Destructive = true,
            Description = "Author and inspect UI Toolkit. Asset writes bypass Undo. Preview with dryRun. Use expectedSha256 for edits and overwrite plus confirm for replacement. modify_element is live only.",
            Details = "Author UI Toolkit UI: UXML/USS files, UIDocuments, the live visual tree, and offscreen renders of the UI alone. Actions: create_uxml / create_uss, read, write, validate, edit_uxml (structural), link_stylesheet, setup_document, get_visual_tree, modify_element, render. " +
            "Every write is imported at once and returns validation {ok, errors, warnings}, including unknown elements and attributes Unity accepts silently. " +
            "Asset writes are saved immediately and are not undoable; modify_element is live only (not saved). create_*/write/edit_uxml/setup_document support dryRun:true; write/edit_uxml take an expectedSha256 guard; replacing a file with create_* needs overwrite:true + confirm:true." + "\n\n" +
                "create_uxml / create_uss: new file at path (authoring-root confined; extension appended) from content or template (empty | menu | hud | settings_panel — named, classed elements ready for scripts); create_uxml stylesheets:[uss…] links USS, createUss:true also writes a matching <name>.uss from the template and links it. " +
            "read: content + sha256 (+ UXML outline of element paths and linked style sheets). write: replace an existing .uxml/.uss/.tss (expectedSha256 guard; malformed XML refused). validate: re-import and report. " +
            "Every write is imported synchronously and returns validation {ok, errors, warnings}: importer errors (XML syntax, missing Style/Template src, USS parse errors, unknown USS properties with did-you-mean) plus a schema check (unknown element types = errors, unknown attributes = warnings, with did-you-mean) — Unity itself accepts both silently. " +
            "edit_uxml: structural edits on the UXML DOM (formatting preserved, all-or-nothing, expectedSha256): operations [{op:insert, parent|before|after, index, element:{type,name,classes,text,style,attributes,children}}, {op:remove, element, all}, {op:move, element, parent|before|after, index}, {op:set, element, all, attributes{k:v|null}, text, name, addClasses, removeClasses, style}]. " +
            "link_stylesheet: add (or remove:true) a USS on a UXML file (<Style src>) or on a live UIDocument (root or `element`, runtime only). " +
            "setup_document: GameObject (target, or new `name` under parent) + UIDocument with uxml, PanelSettings (panelSettings path; else the document's / the project's first; else creates one with Unity's default runtime theme, created if missing), sortingOrder, scaleMode/referenceResolution/match — scene part is one Ctrl+Z step. " +
            "get_visual_tree: live tree of a UIDocument (target; the only active one by default) or of a UXML (path, laid out offscreen at width x height): type, name, classes, text, label + value (a field's caption + edited value, as in ui_interact), binding paths, rect (panel px), resolved style subset (display, size, flex, colors, font size…); depth-limited (depth), paged (offset/limit); `element` starts at a subtree; paths work as ui_interact `element` selectors and edit_uxml selectors. " +
            "modify_element (live, runtime only — not saved, not undoable): set {text, value, addClasses, removeClasses, style{prop: value, null clears}, enabled, visible, display, name, tooltip, pickingMode, focusable} on `element` (all:true for every match). " +
            "render: PNG of the UI alone — a UIDocument's live panel (target) or a UXML (path + stylesheets, theme auto|builtin|none|.tss, panelSettings for scaling) at width x height on `background`; inline unless outputPath (maxResolution caps the inline copy). Needs a graphics device.")]
        [MCPParam("action", Required = true, EnumValues = new[] { "create_uxml", "create_uss", "read", "write", "validate", "edit_uxml", "link_stylesheet", "setup_document", "get_visual_tree", "modify_element", "render" })]
        [MCPParam("path", Description = "UXML/USS/TSS. Create under authoring root. Use UXML for tree/render/link/setup.")]
        [MCPParam("uxml", Description = "Alias for UXML path")]
        [MCPParam("content", Description = "Full file text")]
        [MCPParam("template", EnumValues = new[] { "empty", "menu", "hud", "settings_panel" }, Description = "Starter instead of content")]
        [MCPParam("createUss", Type = "boolean", Description = "Create and link sibling USS")]
        [MCPParam("stylesheets", Type = "array", ItemType = "string", Description = "USS paths to link or preview")]
        [MCPParam("expectedSha256", Description = "Guard write/edit_uxml with previous hash")]
        [MCPParam("operations", Type = "array", JsonSchema = @"{ ""type"": ""array"", ""description"": ""edit_uxml operations, applied in order, all-or-nothing. Selectors: Type, #name, .class, combos, or '/' paths from get_visual_tree / read outline; '(root)' = the UXML root."", ""items"": { ""type"": ""object"", ""properties"": { ""op"": { ""type"": ""string"", ""enum"": [""insert"", ""remove"", ""move"", ""set""] }, ""element"": { ""description"": ""insert: element spec; others: selector"" }, ""parent"": { ""type"": ""string"" }, ""before"": { ""type"": ""string"" }, ""after"": { ""type"": ""string"" }, ""index"": { ""type"": ""number"" }, ""all"": { ""type"": ""boolean"" }, ""attributes"": { ""type"": ""object"" }, ""text"": { ""type"": ""string"" }, ""name"": { ""type"": ""string"" }, ""addClasses"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } }, ""removeClasses"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } }, ""style"": { ""type"": [""string"", ""object""] } }, ""required"": [""op""] } }")]
        [MCPParam("uss", Description = "Stylesheet to link/unlink")]
        [MCPParam("remove", Type = "boolean", Description = "Unlink")]
        [MCPParam("target", Type = "object", JsonSchema = @"{ ""type"": [""string"", ""number"", ""object""], ""description"": ""GameObject handle with a UIDocument (default: the only active one). setup_document: existing GameObject to add/configure the UIDocument on."" }")]
        [MCPParam("name", Description = "New object (UIDocument)")]
        [MCPParam("parent", Type = "object", JsonSchema = @"{ ""type"": [""string"", ""number"", ""object""], ""description"": ""setup_document: parent GameObject handle for the new GameObject."" }")]
        [MCPParam("panelSettings", Description = "Setup/render asset path")]
        [MCPParam("createPanelSettings", Description = "New setup asset under authoring root")]
        [MCPParam("theme", Description = "Setup .tss path. Render auto, builtin, none or .tss")]
        [MCPParam("sortingOrder", Type = "number", Description = "Document draw order")]
        [MCPParam("scaleMode", EnumValues = new[] { "constant_pixel", "scale_with_screen", "constant_physical" }, Description = "New panel default scale_with_screen")]
        [MCPParam("referenceResolution", Type = "object", JsonSchema = @"{ ""type"": [""object"", ""array""], ""description"": ""setup_document: PanelSettings reference resolution {x, y} or [w, h]."" }")]
        [MCPParam("match", Type = "number", Description = "Width/height 0..1")]
        [MCPParam("element", Description = "Type, #name, .class, combination or returned /path for tree, modify or link")]
        [MCPParam("set", Type = "object", Description = "{text,value,addClasses,removeClasses,style,enabled,visible,display,name,tooltip,pickingMode,focusable}. Null clears style fields.")]
        [MCPParam("all", Type = "boolean", Description = "Modify all matches instead of requiring one")]
        [MCPParam("depth", Type = "number", Description = "Tree depth (8)")]
        [MCPParam("limit", Type = "number", Description = "Tree page size 200, max 1000")]
        [MCPParam("offset", Type = "number", Description = "Tree rows skipped")]
        [MCPParam("includeStyles", Type = "boolean", Description = "Resolved styles (true)")]
        [MCPParam("width", Type = "number", Description = "Panel px (screen or 1280)")]
        [MCPParam("height", Type = "number", Description = "Panel px (screen or 720)")]
        [MCPParam("background", Description = "Render #RRGGBB(AA), name or transparent (#262626)")]
        [MCPParam("outputPath", Description = "PNG path, absolute or project-relative")]
        [MCPParam("includeInlineImage", Type = "boolean", Description = "Also inline saved PNG")]
        [MCPParam("maxResolution", Type = "number", Description = "Inline longest edge only")]
        [MCPParam("overwrite", Type = "boolean", Description = "Replace file or non-PanelSettings at default setup path with confirm:true")]
        [MCPParam("confirm", Type = "boolean", Description = "Required with overwrite:true.")]
        [MCPParam("dryRun", Type = "boolean", Description = "Preview without writing")]
        internal static object ManageUitk(Dictionary<string, object> args)
        {
            var action = ToolRegistry.GetString(args, "action");
            try
            {
                switch (action)
                {
                    case "create_uxml": return Create(args, ".uxml");
                    case "create_uss": return Create(args, ".uss");
                    case "read": return Read(args);
                    case "write": return Write(args);
                    case "validate": return Validate(args);
                    case "edit_uxml": return EditUxml(args);
                    case "link_stylesheet": return LinkStylesheet(args);
                    case "setup_document": return SetupDocument(args);
                    case "get_visual_tree": return GetVisualTree(args);
                    case "modify_element": return ModifyElement(args);
                    case "render": return Render(args);
                    default:
                        var s = StringSuggest.Closest(action, Actions);
                        return ToolError.InvalidArgs($"Unknown action '{action}'.", null, s != null ? $"Did you mean '{s}'?" : "See the action enum.");
                }
            }
            catch (Exception ex)
            {
                return ToolError.Make(ToolErrorCodes.ToolException, $"manage_uitk {action} threw {ex.GetType().Name}: {ex.Message}", null, false);
            }
        }

        // ── Shared helpers ────────────────────────────────────────────

        internal static string Sha256Hex(string content)
        {
            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(content));
                var sb = new StringBuilder(bytes.Length * 2);
                foreach (var b in bytes) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        private static bool Has(Dictionary<string, object> args, string key) => args.TryGetValue(key, out var v) && v != null && !(v is string s && s.Length == 0);

        private static string UxmlArg(Dictionary<string, object> args) =>
            Has(args, "uxml") ? ToolRegistry.GetString(args, "uxml") : Has(args, "path") ? ToolRegistry.GetString(args, "path") : null;

        private static readonly string[] UiExtensions = { ".uxml", ".uss", ".tss" };

        /// <summary>
        /// An existing UI file. <paramref name="allowPackages"/> true = read-only use (Assets/ or
        /// any Packages/ path); false = the file is REWRITTEN, so it goes through
        /// ProjectPathResolver.TryResolveExistingFileForWrite (inside Assets/ or an embedded
        /// package, no '..' segments). '.' / '..' segments are refused either way.
        /// </summary>
        private static bool TryExistingFile(string raw, string argName, bool allowPackages, string[] extensions, out string assetPath, out Dictionary<string, object> error)
        {
            assetPath = null;
            error = null;
            if (string.IsNullOrWhiteSpace(raw)) { error = ToolError.InvalidArgs($"{argName} is required (an existing 'Assets/…' file)."); return false; }
            var p = raw.Trim().Replace('\\', '/');
            if (ProjectPathResolver.HasDotSegments(p))
            {
                error = ToolError.Make(ToolErrorCodes.PathOutsideRoot, $"{argName}: '{raw}' must not contain '.' or '..' segments.", "Pass a path inside Assets/ (e.g. 'Assets/UI/Menu.uxml').", false);
                return false;
            }
            var extCheck = Path.GetExtension(p).ToLowerInvariant();
            if (extensions != null && !extensions.Contains(extCheck))
            {
                error = ToolError.InvalidArgs($"{argName} must be a {string.Join(" / ", extensions)} file (got '{p}').");
                return false;
            }
            if (!allowPackages)
            {
                if (!ProjectPathResolver.TryResolveExistingFileForWrite(p, out _, out var projectPath, out var notFound, out var writeWhy))
                {
                    error = notFound
                        ? ToolError.NotFound($"{argName} '{p}'", null, extCheck == ".uxml" ? "Create it with manage_uitk create_uxml." : extCheck == ".uss" ? "Create it with manage_uitk create_uss." : "Check the path (manage_asset find).")
                        : ToolError.Make(ToolErrorCodes.PathOutsideRoot, $"{argName}: {writeWhy}", "Only files inside Assets/ (or an embedded package) can be written.", false);
                    return false;
                }
                assetPath = projectPath;
                return true;
            }
            if (!p.StartsWith("Assets/", StringComparison.Ordinal) && !(allowPackages && p.StartsWith("Packages/", StringComparison.Ordinal)))
                p = ProjectPathResolver.AuthoringRoot + "/" + p.TrimStart('/');
            if (!ProjectPathResolver.TryResolveProjectPath(p, false, out var full, out var why))
            {
                error = ToolError.Make(ToolErrorCodes.PathOutsideRoot, $"{argName}: {why}");
                return false;
            }
            var ext = Path.GetExtension(p).ToLowerInvariant();
            if (!File.Exists(full) && AssetDatabase.LoadMainAssetAtPath(p) == null)
            {
                error = ToolError.NotFound($"{argName} '{p}'", null, ext == ".uxml" ? "Create it with manage_uitk create_uxml." : ext == ".uss" ? "Create it with manage_uitk create_uss." : "Check the path (manage_asset find).");
                return false;
            }
            assetPath = p;
            return true;
        }

        private static string FullPathOf(string assetPath)
        {
            ProjectPathResolver.TryResolveProjectPath(assetPath, false, out var full, out _);
            return full ?? Path.GetFullPath(assetPath);
        }

        private static Dictionary<string, object> WithValidation(Dictionary<string, object> result, Dictionary<string, object> validation, bool written = true)
        {
            result["validation"] = validation;
            var ok = validation.TryGetValue("ok", out var o) && o is bool b && b;
            result["valid"] = ok;
            if (!ok)
                result["warning"] = written
                    ? "Unity reported errors for this file (see validation.errors) — it was written anyway; fix it with write or edit_uxml."
                    : "Unity reported errors for this file (see validation.errors); fix it with write or edit_uxml.";
            return result;
        }

        private static bool TryResolveDocument(Dictionary<string, object> args, out UIDocument doc, out Dictionary<string, object> error)
        {
            doc = null;
            error = null;
            if (Has(args, "target"))
            {
                var handle = ObjectRefResolver.ParseHandle(args["target"]);
                var obj = ObjectRefResolver.Resolve(handle, out var why);
                var go = obj as GameObject ?? (obj as Component)?.gameObject;
                if (go == null)
                {
                    error = ToolError.NotFound($"target '{handle}'", new[] { handle + (why != null ? $" ({why})" : "") }, "Pass the GameObject that has the UIDocument (find_scene_objects / manage_uitk setup_document result).");
                    return false;
                }
                doc = go.GetComponent<UIDocument>();
                if (doc == null)
                {
                    error = ToolError.Make(ToolErrorCodes.ObjectNotFound, $"'{go.name}' has no UIDocument.", "Add one with manage_uitk setup_document {target}.", false,
                        new Dictionary<string, object> { { "object", ObjectRefResolver.Describe(go) } });
                    return false;
                }
                return true;
            }
            var docs = ScreenGeometry.FindAll<UIDocument>().Where(d => d != null && d.isActiveAndEnabled).ToList();
            if (docs.Count == 1) { doc = docs[0]; return true; }
            if (docs.Count == 0)
            {
                error = ToolError.NotFound("Active UIDocument", null, "Create one with manage_uitk setup_document, or pass path (a UXML) to work on the file instead.");
                return false;
            }
            error = ToolError.InvalidArgs($"{docs.Count} active UIDocuments — pass target.", null, "Pick one of the listed documents.");
            error["documents"] = docs.Select(d => (object)ObjectRefResolver.Describe(d.gameObject)).ToList();
            return false;
        }

        // ── create_uxml / create_uss ──────────────────────────────────

        private static object Create(Dictionary<string, object> args, string ext)
        {
            var action = ext == ".uxml" ? "create_uxml" : "create_uss";
            if (!AuthoringAssets.TryResolveNewAssetPath(ToolRegistry.GetString(args, "path"), ext, "path", out var assetPath, out var pathError))
                return pathError;
            var template = ToolRegistry.GetString(args, "template", null);
            string content;
            if (Has(args, "content"))
            {
                if (template != null) return ToolError.InvalidArgs("Pass content or template, not both.");
                content = ToolRegistry.GetString(args, "content");
            }
            else
            {
                template = template ?? "empty";
                var ok = ext == ".uxml" ? UitkTemplates.TryUxml(template, out content) : UitkTemplates.TryUss(template, out content);
                if (!ok) return ToolError.InvalidArgs($"Unknown template '{template}' (use {string.Join(", ", UitkTemplates.Names)}).");
            }

            var exists = AuthoringAssets.Exists(assetPath);
            var overwrite = ToolRegistry.GetBool(args, "overwrite");
            if (exists && !overwrite) return AuthoringAssets.ExistsError(assetPath, "path", "the asset keeps its GUID");

            string ussPath = null;
            string ussContent = null;
            var ussExists = false;
            var linked = new List<object>();
            if (ext == ".uxml")
            {
                if (!UxmlDocument.TryParse(content, out var doc, out var parseError))
                    return ToolError.InvalidArgs(parseError, null, "Fix the XML; nothing was written. The root must be <ui:UXML xmlns:ui=\"UnityEngine.UIElements\">.");
                var sheets = new List<string>();
                if (args.TryGetValue("stylesheets", out var rawSheets) && rawSheets is List<object> sl)
                {
                    foreach (var s in sl)
                    {
                        if (s == null) continue;
                        if (!TryExistingFile(s.ToString(), "stylesheets[]", true, new[] { ".uss" }, out var sp, out var serr)) return serr;
                        sheets.Add(sp);
                    }
                }
                if (ToolRegistry.GetBool(args, "createUss"))
                {
                    ussPath = assetPath.Substring(0, assetPath.Length - ext.Length) + ".uss";
                    ussExists = AuthoringAssets.Exists(ussPath);
                    if (!ussExists && !UitkTemplates.TryUss(template ?? "empty", out ussContent)) UitkTemplates.TryUss("empty", out ussContent);
                    sheets.Add(ussPath);
                }
                foreach (var s in sheets)
                    if (doc.AddStyle(doc.Root, s, assetPath)) linked.Add(s);
                if (linked.Count > 0) content = doc.Serialize();
            }

            var gate = MutationGate.Check(args, action, $"write {(exists ? "(REPLACING) " : "")}'{assetPath}'" + (ussContent != null ? $" and '{ussPath}'" : ""), requiresConfirm: exists,
                () => new Dictionary<string, object> { { "assetPath", assetPath }, { "exists", exists }, { "content", content }, { "linkedStyleSheets", linked } });
            if (gate != null) return gate;

            if (!AuthoringAssets.EnsureParentFolders(assetPath, out var folderError)) return ToolError.Make(ToolErrorCodes.ToolError, folderError);
            var result = new Dictionary<string, object>();
            if (ussContent != null)
            {
                File.WriteAllText(FullPathOf(ussPath), ussContent, new UTF8Encoding(false));
                result["uss"] = WithValidation(new Dictionary<string, object> { { "created", ussPath }, { "sha256", Sha256Hex(ussContent) } }, UitkValidation.ImportAndValidate(ussPath, ussContent));
            }
            else if (ussPath != null) result["uss"] = new Dictionary<string, object> { { "linked", ussPath }, { "note", "Already existed: linked, not overwritten." } };
            File.WriteAllText(FullPathOf(assetPath), content, new UTF8Encoding(false));
            var validation = UitkValidation.ImportAndValidate(assetPath, content);
            result["created"] = assetPath;
            result["assetPath"] = assetPath;
            result["overwritten"] = exists;
            result["sha256"] = Sha256Hex(content);
            if (template != null) result["template"] = template;
            if (linked.Count > 0) result["linkedStyleSheets"] = linked;
            var asset = AssetDatabase.LoadMainAssetAtPath(assetPath);
            if (asset != null) result["object"] = ObjectRefResolver.Describe(asset);
            result["note"] = "Saved to disk (not undoable).";
            return WithValidation(result, validation);
        }

        // ── read / write / validate ───────────────────────────────────

        private static object Read(Dictionary<string, object> args)
        {
            if (!TryExistingFile(ToolRegistry.GetString(args, "path"), "path", true, UiExtensions, out var assetPath, out var error)) return error;
            var content = File.ReadAllText(FullPathOf(assetPath));
            var d = new Dictionary<string, object>
            {
                { "path", assetPath },
                { "kind", Path.GetExtension(assetPath).TrimStart('.').ToLowerInvariant() },
                { "sha256", Sha256Hex(content) },
                { "lines", (long)(content.Count(c => c == '\n') + 1) },
                { "content", content }
            };
            if (assetPath.EndsWith(".uxml", StringComparison.OrdinalIgnoreCase))
            {
                if (UxmlDocument.TryParse(content, out var doc, out var parseError))
                {
                    d["styleSheets"] = doc.StyleReferences(assetPath);
                    var all = doc.AllVisual().ToList();
                    d["elementCount"] = (long)all.Count;
                    d["outline"] = all.Take(300).Select(e => (object)doc.PathOf(e)).ToList();
                    if (all.Count > 300) d["outlineTruncated"] = true;
                }
                else d["parseError"] = parseError;
            }
            return d;
        }

        private static object Write(Dictionary<string, object> args)
        {
            if (!TryExistingFile(ToolRegistry.GetString(args, "path"), "path", false, UiExtensions, out var assetPath, out var error)) return error;
            if (!args.ContainsKey("content") || args["content"] == null) return ToolError.InvalidArgs("write needs content (the full file text).");
            var content = ToolRegistry.GetString(args, "content");
            var full = FullPathOf(assetPath);
            var original = File.ReadAllText(full);
            var expected = ToolRegistry.GetString(args, "expectedSha256", null);
            if (!string.IsNullOrEmpty(expected) && !string.Equals(Sha256Hex(original), expected, StringComparison.OrdinalIgnoreCase))
                return ToolError.Make("SHA_MISMATCH", "expectedSha256 mismatch: the file changed since it was read; nothing was written.", "Re-read it (manage_uitk read) and retry.", false,
                    new Dictionary<string, object> { { "actualSha256", Sha256Hex(original) } });
            if (assetPath.EndsWith(".uxml", StringComparison.OrdinalIgnoreCase) && !UxmlDocument.TryParse(content, out _, out var parseError))
                return ToolError.InvalidArgs(parseError, null, "Fix the XML; nothing was written.");
            if (MutationGate.IsDryRun(args))
                return new Dictionary<string, object> { { "dryRun", true }, { "action", "write" }, { "would", $"replace '{assetPath}' ({original.Length} → {content.Length} chars)" }, { "unchanged", original == content }, { "note", "Nothing was changed. Re-run without dryRun to apply." } };
            var bytes = File.ReadAllBytes(full);
            var bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
            File.WriteAllText(full, content, new UTF8Encoding(bom));
            var result = new Dictionary<string, object> { { "updated", assetPath }, { "sha256", Sha256Hex(content) }, { "unchanged", original == content }, { "note", "Saved to disk (not undoable)." } };
            return WithValidation(result, UitkValidation.ImportAndValidate(assetPath, content));
        }

        private static object Validate(Dictionary<string, object> args)
        {
            if (!TryExistingFile(ToolRegistry.GetString(args, "path"), "path", true, UiExtensions, out var assetPath, out var error)) return error;
            var content = File.ReadAllText(FullPathOf(assetPath));
            var result = new Dictionary<string, object> { { "path", assetPath }, { "sha256", Sha256Hex(content) } };
            if (assetPath.EndsWith(".uxml", StringComparison.OrdinalIgnoreCase) && !UxmlDocument.TryParse(content, out _, out var parseError))
                result["parseError"] = parseError;
            return WithValidation(result, UitkValidation.ImportAndValidate(assetPath, content), written: false);
        }

        // ── edit_uxml ─────────────────────────────────────────────────

        private static object EditUxml(Dictionary<string, object> args)
        {
            if (!TryExistingFile(ToolRegistry.GetString(args, "path"), "path", false, new[] { ".uxml" }, out var assetPath, out var error)) return error;
            if (!(args.TryGetValue("operations", out var rawOps) && rawOps is List<object> ops) || ops.Count == 0)
                return ToolError.InvalidArgs("edit_uxml needs operations: [{op: insert|remove|move|set, …}].");
            var full = FullPathOf(assetPath);
            if (!UxmlDocument.TryLoad(full, out var doc, out var original, out var parseError))
                return ToolError.InvalidArgs(parseError, null, "The file is not well-formed XML; fix it with manage_uitk write.");
            var expected = ToolRegistry.GetString(args, "expectedSha256", null);
            if (!string.IsNullOrEmpty(expected) && !string.Equals(Sha256Hex(original), expected, StringComparison.OrdinalIgnoreCase))
                return ToolError.Make("SHA_MISMATCH", "expectedSha256 mismatch: the file changed since it was read; nothing was written.", "Re-read it (manage_uitk read) and retry.", false,
                    new Dictionary<string, object> { { "actualSha256", Sha256Hex(original) } });

            var applied = new List<object>();
            for (var i = 0; i < ops.Count; i++)
            {
                if (!(ops[i] is Dictionary<string, object> op))
                    return ToolError.InvalidArgs($"operations[{i}] must be an object.");
                var r = ApplyOp(doc, op, out var opError);
                if (r == null)
                    return ToolError.Make(ToolErrorCodes.InvalidArgs, $"operations[{i}] ({ToolRegistry.GetString(op, "op", "?")}): {opError} Nothing was written.",
                        "Selectors: get the paths from manage_uitk read (outline) or get_visual_tree {path}.", false,
                        new Dictionary<string, object> { { "opIndex", (long)i }, { "applied", applied } });
                applied.Add(r);
            }

            var content = doc.Serialize();
            var changed = content != original;
            if (MutationGate.IsDryRun(args))
                return new Dictionary<string, object> { { "dryRun", true }, { "action", "edit_uxml" }, { "would", $"apply {ops.Count} operation(s) to '{assetPath}'" }, { "operations", applied }, { "changed", changed }, { "content", content }, { "note", "Nothing was changed. Re-run without dryRun to apply." } };
            if (!changed) return new Dictionary<string, object> { { "updated", assetPath }, { "changed", false }, { "operations", applied }, { "sha256", Sha256Hex(original) } };
            doc.Save(full, content);
            var result = new Dictionary<string, object> { { "updated", assetPath }, { "changed", true }, { "operations", applied }, { "sha256", Sha256Hex(content) }, { "note", "Saved to disk (not undoable)." } };
            return WithValidation(result, UitkValidation.ImportAndValidate(assetPath, content));
        }

        private static Dictionary<string, object> ApplyOp(UxmlDocument doc, Dictionary<string, object> op, out string error)
        {
            error = null;
            var kind = ToolRegistry.GetString(op, "op", "");
            switch (kind)
            {
                case "insert":
                {
                    if (!(op.TryGetValue("element", out var specRaw) && specRaw is Dictionary<string, object> spec)) { error = "insert needs element: {type, name, classes, text, style, attributes, children}."; return null; }
                    if (!ResolveDestination(doc, op, null, out var parent, out var index, out error)) return null;
                    var el = doc.Build(spec, out error);
                    if (el == null) return null;
                    doc.Insert(parent, index, el);
                    return new Dictionary<string, object> { { "op", "insert" }, { "path", doc.PathOf(el) }, { "parent", parent == doc.Root ? "(root)" : doc.PathOf(parent) } };
                }
                case "remove":
                {
                    var targets = Targets(doc, op, out error);
                    if (targets == null) return null;
                    var paths = targets.Select(t => (object)doc.PathOf(t)).ToList();
                    foreach (var t in targets) UxmlDocument.Detach(t);
                    return new Dictionary<string, object> { { "op", "remove" }, { "removed", paths } };
                }
                case "move":
                {
                    var sel = ToolRegistry.GetString(op, "element", null);
                    if (UxmlDocument.IsRootSelector(sel)) { error = "move needs element (a selector, not the root)."; return null; }
                    var el = doc.FindOne(sel, "element", out error);
                    if (el == null) return null;
                    if (!ResolveDestination(doc, op, el, out var parent, out var index, out error)) return null;
                    for (var a = parent; a != null; a = a.Parent)
                        if (a == el) { error = "cannot move an element into itself or its own descendant."; return null; }
                    var from = doc.PathOf(el);
                    // Indices count the element itself while it is still in place.
                    if (index.HasValue && el.Parent == parent && UxmlDocument.VisualIndex(el) < index.Value) index--;
                    UxmlDocument.Detach(el);
                    doc.Insert(parent, index, el);
                    return new Dictionary<string, object> { { "op", "move" }, { "from", from }, { "path", doc.PathOf(el) } };
                }
                case "set":
                {
                    var targets = Targets(doc, op, out error);
                    if (targets == null) return null;
                    var changes = new List<object>();
                    foreach (var t in targets)
                    {
                        if (op.TryGetValue("attributes", out var ar) && ar is Dictionary<string, object> attrs)
                            foreach (var kv in attrs)
                                if (!UxmlDocument.TrySetAttribute(t, kv.Key, kv.Value, out error)) return null;
                        if (op.ContainsKey("text")) UxmlDocument.TrySetAttribute(t, "text", op["text"], out _);
                        if (op.ContainsKey("name")) UxmlDocument.TrySetAttribute(t, "name", op["name"], out _);
                        if (op.TryGetValue("style", out var st))
                            t.SetAttributeValue("style", st == null ? null : st is Dictionary<string, object> sd ? UxmlDocument.InlineStyle(sd) : st.ToString());
                        var add = op.TryGetValue("addClasses", out var ac) ? UxmlDocument.ClassList(ac) : null;
                        var rem = op.TryGetValue("removeClasses", out var rc) ? UxmlDocument.ClassList(rc) : null;
                        if (add != null || rem != null) UxmlDocument.AddClasses(t, add, rem);
                        changes.Add(t == doc.Root ? "(root)" : doc.PathOf(t));
                    }
                    return new Dictionary<string, object> { { "op", "set" }, { "elements", changes } };
                }
                default:
                    error = $"unknown op '{kind}' (insert, remove, move, set).";
                    return null;
            }
        }

        private static List<XElement> Targets(UxmlDocument doc, Dictionary<string, object> op, out string error)
        {
            var sel = ToolRegistry.GetString(op, "element", null);
            if (string.IsNullOrWhiteSpace(sel)) { error = "element (a selector) is required."; return null; }
            if (ToolRegistry.GetBool(op, "all"))
            {
                var found = doc.Find(sel, out error);
                if (error != null) return null;
                if (found.Count == 0) { error = $"element '{sel}' matches nothing."; return null; }
                if (ToolRegistry.GetString(op, "op") == "remove" && found.Contains(doc.Root)) { error = "the UXML root cannot be removed."; return null; }
                return found;
            }
            var one = doc.FindOne(sel, "element", out error);
            if (one == null) return null;
            if (ToolRegistry.GetString(op, "op") == "remove" && one == doc.Root) { error = "the UXML root cannot be removed."; return null; }
            return new List<XElement> { one };
        }

        /// <summary>parent (+index) or before/after an anchor; defaults to appending under the root.</summary>
        private static bool ResolveDestination(UxmlDocument doc, Dictionary<string, object> op, XElement moving, out XElement parent, out int? index, out string error)
        {
            parent = null;
            index = null;
            error = null;
            var before = ToolRegistry.GetString(op, "before", null);
            var after = ToolRegistry.GetString(op, "after", null);
            if (!string.IsNullOrEmpty(before) || !string.IsNullOrEmpty(after))
            {
                var anchor = doc.FindOne(before ?? after, before != null ? "before" : "after", out error);
                if (anchor == null) return false;
                if (anchor == doc.Root) { error = "before/after cannot be the root; use parent."; return false; }
                if (anchor == moving) { error = "an element cannot be placed relative to itself."; return false; }
                parent = anchor.Parent;
                index = UxmlDocument.VisualIndex(anchor) + (after != null ? 1 : 0);
                return true;
            }
            var parentSel = ToolRegistry.GetString(op, "parent", null);
            parent = doc.FindOne(parentSel, "parent", out error);
            if (parent == null) return false;
            if (op.TryGetValue("index", out var ir) && ir != null && SerializedEdit.TryLong(ir, out var idx)) index = (int)idx;
            return true;
        }

        // ── link_stylesheet ───────────────────────────────────────────

        private static object LinkStylesheet(Dictionary<string, object> args)
        {
            if (!TryExistingFile(ToolRegistry.GetString(args, "uss"), "uss", true, new[] { ".uss", ".tss" }, out var ussPath, out var error)) return error;
            var remove = ToolRegistry.GetBool(args, "remove");
            var uxml = UxmlArg(args);
            if (uxml != null)
            {
                if (!TryExistingFile(uxml, "path", false, new[] { ".uxml" }, out var uxmlPath, out error)) return error;
                var full = FullPathOf(uxmlPath);
                if (!UxmlDocument.TryLoad(full, out var doc, out var original, out var parseError)) return ToolError.InvalidArgs(parseError);
                var owner = doc.FindOne(ToolRegistry.GetString(args, "element", null), "element", out var selError);
                if (owner == null) return ToolError.InvalidArgs(selError);
                var changed = remove ? doc.RemoveStyle(owner, ussPath, uxmlPath) > 0 : doc.AddStyle(owner, ussPath, uxmlPath);
                var res = new Dictionary<string, object> { { "uxml", uxmlPath }, { "uss", ussPath }, { remove ? "unlinked" : "linked", changed } };
                if (!changed)
                {
                    res["note"] = remove ? "The UXML did not reference that style sheet there." : "Already linked.";
                    res["styleSheets"] = doc.StyleReferences(uxmlPath);
                    return res;
                }
                var content = doc.Serialize();
                if (MutationGate.IsDryRun(args))
                    return new Dictionary<string, object> { { "dryRun", true }, { "action", "link_stylesheet" }, { "would", $"{(remove ? "unlink" : "link")} '{ussPath}' {(remove ? "from" : "to")} '{uxmlPath}'" }, { "content", content } };
                doc.Save(full, content);
                res["sha256"] = Sha256Hex(content);
                res["styleSheets"] = doc.StyleReferences(uxmlPath);
                return WithValidation(res, UitkValidation.ImportAndValidate(uxmlPath, content));
            }

            if (!TryResolveDocument(args, out var uiDoc, out error)) return error;
            var sheet = AssetDatabase.LoadAssetAtPath<StyleSheet>(ussPath);
            if (sheet == null) return ToolError.InvalidArgs($"'{ussPath}' did not load as a StyleSheet (import errors? manage_uitk validate).");
            var root = uiDoc.rootVisualElement;
            if (root == null) return ToolError.Make(ToolErrorCodes.ToolError, "The UIDocument has no live root (no PanelSettings / disabled?).");
            var target = root;
            var selector = ToolRegistry.GetString(args, "element", null);
            if (!UxmlDocument.IsRootSelector(selector))
            {
                var found = UitkSupport.FindIn(root, selector, out var selErr);
                if (selErr != null) return ToolError.InvalidArgs(selErr);
                if (found.Count == 0) return ToolError.NotFound($"element '{selector}'", null, "manage_uitk get_visual_tree lists the paths.");
                target = found[0];
            }
            bool did;
            if (remove) { did = target.styleSheets.Contains(sheet); target.styleSheets.Remove(sheet); }
            else { did = !target.styleSheets.Contains(sheet); if (did) target.styleSheets.Add(sheet); }
            return new Dictionary<string, object>
            {
                { "document", ObjectRefResolver.Describe(uiDoc.gameObject) },
                { "element", target == root ? "(root)" : UitkSupport.PathUnder(target, root) },
                { "uss", ussPath },
                { remove ? "unlinked" : "linked", did },
                { "note", !did
                    ? (remove ? "That style sheet was not attached to this element." : "Already attached to this element (e.g. through the UXML's <Style>).")
                    : "Runtime only: lost when the document reloads (exit play mode, re-enable). Link it in the UXML (pass path) to persist." }
            };
        }

        // ── setup_document ────────────────────────────────────────────

        private static object SetupDocument(Dictionary<string, object> args)
        {
            GameObject go = null;
            if (Has(args, "target"))
            {
                var handle = ObjectRefResolver.ParseHandle(args["target"]);
                var obj = ObjectRefResolver.Resolve(handle, out var why);
                go = obj as GameObject ?? (obj as Component)?.gameObject;
                if (go == null) return ToolError.NotFound($"target '{handle}'", new[] { handle + (why != null ? $" ({why})" : "") }, "Omit target to create a new GameObject (name, parent).");
                if (EditorUtility.IsPersistent(go)) return ToolError.InvalidArgs("target is a prefab asset; pass a scene object (or edit the prefab with manage_prefab).");
            }
            GameObject parent = null;
            if (go == null && Has(args, "parent"))
            {
                var ph = ObjectRefResolver.ParseHandle(args["parent"]);
                var po = ObjectRefResolver.Resolve(ph, out var why);
                parent = po as GameObject ?? (po as Component)?.gameObject;
                if (parent == null) return ToolError.NotFound($"parent '{ph}'", new[] { ph + (why != null ? $" ({why})" : "") });
            }

            VisualTreeAsset vta = null;
            var uxml = UxmlArg(args);
            if (uxml != null)
            {
                if (!TryExistingFile(uxml, "uxml", true, new[] { ".uxml" }, out var uxmlPath, out var e)) return e;
                vta = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(uxmlPath);
                if (vta == null) return ToolError.InvalidArgs($"'{uxmlPath}' did not import as a VisualTreeAsset (manage_uitk validate shows why).");
            }

            ThemeStyleSheet theme = null;
            if (Has(args, "theme"))
            {
                if (!TryExistingFile(ToolRegistry.GetString(args, "theme"), "theme", true, new[] { ".tss" }, out var themePath, out var e)) return e;
                theme = AssetDatabase.LoadAssetAtPath<ThemeStyleSheet>(themePath);
                if (theme == null) return ToolError.InvalidArgs($"'{themePath}' is not a ThemeStyleSheet.");
            }

            var existingDoc = go != null ? go.GetComponent<UIDocument>() : null;
            PanelSettings ps = null;
            string newPanelSettingsPath = null;
            var replacingForeignAsset = false;
            if (Has(args, "panelSettings"))
            {
                var p = ToolRegistry.GetString(args, "panelSettings").Replace('\\', '/');
                ps = AssetDatabase.LoadAssetAtPath<PanelSettings>(p);
                if (ps == null) return ToolError.NotFound($"PanelSettings '{p}'", null, "Omit panelSettings to reuse/create one, or pass createPanelSettings:<path>.");
            }
            else if (Has(args, "createPanelSettings"))
            {
                if (!AuthoringAssets.TryResolveNewAssetPath(ToolRegistry.GetString(args, "createPanelSettings"), ".asset", "createPanelSettings", out newPanelSettingsPath, out var pe)) return pe;
                if (AuthoringAssets.Exists(newPanelSettingsPath)) return AuthoringAssets.ExistsError(newPanelSettingsPath, "createPanelSettings", "pass panelSettings to use it");
            }
            else
            {
                ps = existingDoc != null && existingDoc.panelSettings != null ? existingDoc.panelSettings : UitkPanels.FindProjectPanelSettings();
                if (ps == null)
                {
                    if (!AuthoringAssets.TryResolveNewAssetPath("UI/PanelSettings.asset", ".asset", "panelSettings", out newPanelSettingsPath, out var pe)) return pe;
                    if (AuthoringAssets.Exists(newPanelSettingsPath))
                    {
                        ps = AssetDatabase.LoadAssetAtPath<PanelSettings>(newPanelSettingsPath);
                        // Something else lives at the default location: never replace it silently.
                        if (ps == null && !ToolRegistry.GetBool(args, "overwrite"))
                            return AuthoringAssets.ExistsError(newPanelSettingsPath, "the default PanelSettings path",
                                "it is not a PanelSettings asset; or pass createPanelSettings:<other path> / panelSettings:<existing PanelSettings>");
                        if (ps == null) replacingForeignAsset = true;
                    }
                    if (ps != null) newPanelSettingsPath = null;
                }
            }

            // Validate everything before the first write (theme file, PanelSettings asset, scene).
            if (UitkPanels.ValidateConfigure(args) is string configureError) return ToolError.InvalidArgs(configureError);

            var configureKeys = new[] { "scaleMode", "referenceResolution", "match" }.Where(k => Has(args, k)).ToList();
            var planned = new List<object>();
            if (go == null) planned.Add($"create GameObject '{ToolRegistry.GetString(args, "name", "UIDocument")}'" + (parent != null ? $" under {ObjectRefResolver.HierarchyPath(parent)}" : ""));
            if (existingDoc == null) planned.Add("add UIDocument");
            if (newPanelSettingsPath != null) planned.Add($"create PanelSettings '{newPanelSettingsPath}'" + (theme == null && UitkPanels.FindProjectTheme() == null ? " and Unity's default runtime theme" : ""));
            if (ps != null && (configureKeys.Count > 0 || theme != null)) planned.Add($"update PanelSettings '{AssetDatabase.GetAssetPath(ps)}' ({string.Join(", ", configureKeys.Concat(theme != null ? new[] { "theme" } : new string[0]))})");
            if (replacingForeignAsset) planned.Add($"REPLACE the non-PanelSettings asset at '{newPanelSettingsPath}'");
            var setupGate = MutationGate.Check(args, "setup_document", string.Join("; ", planned), requiresConfirm: replacingForeignAsset);
            if (setupGate != null) return setupGate;

            var createdAssets = new List<object>();
            var notes = new List<object>();
            UIDocument doc;
            // One undo group for the PanelSettings edit and the scene changes (the
            // PanelSettings/theme FILES written here are not undoable).
            using (new AuthoringUndoScope("MCP setup UIDocument"))
            {
                if (newPanelSettingsPath != null)
                {
                    if (theme == null)
                    {
                        theme = UitkPanels.EnsureProjectTheme(out var createdTheme, out var themeError);
                        if (theme == null) return themeError;
                        if (createdTheme != null) createdAssets.Add(createdTheme);
                    }
                    var created = UitkPanels.NewPanelSettings(theme);
                    created.scaleMode = PanelScaleMode.ScaleWithScreenSize;
                    created.referenceResolution = new Vector2Int(1920, 1080);
                    created.screenMatchMode = PanelScreenMatchMode.MatchWidthOrHeight;
                    created.match = 0.5f;
                    UitkPanels.Configure(created, args, out var cfgError);
                    if (cfgError != null) { UnityEngine.Object.DestroyImmediate(created); return ToolError.InvalidArgs(cfgError); }
                    if (!AuthoringAssets.EnsureParentFolders(newPanelSettingsPath, out var folderError)) { UnityEngine.Object.DestroyImmediate(created); return ToolError.Make(ToolErrorCodes.ToolError, folderError); }
                    if (replacingForeignAsset) AssetDatabase.DeleteAsset(newPanelSettingsPath);
                    AssetDatabase.CreateAsset(created, newPanelSettingsPath);
                    AssetDatabase.SaveAssetIfDirty(created);
                    ps = created;
                    createdAssets.Add(newPanelSettingsPath);
                }
                else if (configureKeys.Count > 0 || theme != null)
                {
                    Undo.RecordObject(ps, "MCP configure PanelSettings");
                    if (theme != null) ps.themeStyleSheet = theme;
                    UitkPanels.Configure(ps, args, out var cfgError);
                    if (cfgError != null) return ToolError.InvalidArgs(cfgError);
                    EditorUtility.SetDirty(ps);
                    AssetDatabase.SaveAssetIfDirty(ps);
                    notes.Add($"PanelSettings '{AssetDatabase.GetAssetPath(ps)}' was modified and saved (shared by every document using it).");
                }
                if (ps.themeStyleSheet == null)
                    notes.Add("The PanelSettings has no theme: built-in controls render unstyled. Pass theme:<.tss> (Unity's default runtime theme: " + UitkPanels.StandardThemePath + ").");

                if (go == null)
                {
                    go = new GameObject(ToolRegistry.GetString(args, "name", "UIDocument"));
                    if (parent != null) go.transform.SetParent(parent.transform, false);
                    Undo.RegisterCreatedObjectUndo(go, "MCP create UIDocument");
                }
                doc = go.GetComponent<UIDocument>();
                if (doc == null) doc = Undo.AddComponent<UIDocument>(go);
                Undo.RecordObject(doc, "MCP configure UIDocument");
                doc.panelSettings = ps;
                if (vta != null) doc.visualTreeAsset = vta;
                if (Has(args, "sortingOrder")) doc.sortingOrder = ToolRegistry.GetFloat(args, "sortingOrder");
                EditorUtility.SetDirty(doc);
            }

            var result = new Dictionary<string, object>
            {
                { "object", ObjectRefResolver.Describe(go) },
                { "document", new Dictionary<string, object>
                    {
                        { "uxml", doc.visualTreeAsset != null ? AssetDatabase.GetAssetPath(doc.visualTreeAsset) : null },
                        { "sortingOrder", (double)doc.sortingOrder }
                    }
                },
                { "panelSettings", UitkPanels.DescribePanelSettings(ps) },
                { "createdAssets", createdAssets }
            };
            try
            {
                var root = doc.rootVisualElement;
                if (root != null) result["rootChildren"] = (long)root.childCount;
            }
            catch { }
            if (notes.Count > 0) result["notes"] = notes;
            result["next"] = "manage_uitk get_visual_tree / render {target} to check it; ui_interact click {element} in play mode.";
            return result;
        }

        // ── get_visual_tree ───────────────────────────────────────────

        private static object GetVisualTree(Dictionary<string, object> args)
        {
            var depth = Mathf.Clamp(ToolRegistry.GetInt(args, "depth", 8), 0, 64);
            var limit = Mathf.Clamp(ToolRegistry.GetInt(args, "limit", 200), 1, 1000);
            var offset = Math.Max(0, ToolRegistry.GetInt(args, "offset", 0));
            var includeStyles = ToolRegistry.GetBool(args, "includeStyles", true);
            var uxml = UxmlArg(args);

            UitkPanels.Offscreen off = null;
            try
            {
                VisualElement root;
                var result = new Dictionary<string, object>();
                if (uxml != null)
                {
                    if (!TryExistingFile(uxml, "path", true, new[] { ".uxml" }, out var uxmlPath, out var e)) return e;
                    var vta = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(uxmlPath);
                    if (vta == null) return ToolError.InvalidArgs($"'{uxmlPath}' did not import as a VisualTreeAsset (manage_uitk validate shows why).");
                    if (!TryExtraSheets(args, out var sheets, out e)) return e;
                    if (!TryPanelSettingsArg(args, out var template, out e)) return e;
                    var w = Mathf.Clamp(ToolRegistry.GetInt(args, "width", 1920), 1, 8192);
                    var h = Mathf.Clamp(ToolRegistry.GetInt(args, "height", 1080), 1, 8192);
                    ThemeStyleSheet theme = template != null && template.themeStyleSheet != null ? template.themeStyleSheet : null;
                    if (theme == null) theme = UitkPanels.FindProjectTheme();
                    if (theme == null) theme = UitkPanels.BuiltinTheme();
                    off = UitkPanels.Offscreen.Create(w, h, template, theme, Color.clear, out var offError);
                    if (off == null) return ToolError.NotSupported("get_visual_tree of a UXML file needs an offscreen panel: " + offError, "Attach it to a UIDocument (setup_document) and pass target.");
                    off.Load(vta, sheets);
                    root = off.Content;
                    result["source"] = "uxml";
                    result["uxml"] = uxmlPath;
                    result["panelSize"] = new Dictionary<string, object> { { "width", (long)w }, { "height", (long)h } };
                    result["theme"] = theme != null ? (AssetDatabase.GetAssetPath(theme) is string tp && tp.Length > 0 ? tp : "builtin default") : null;
                }
                else
                {
                    if (!TryResolveDocument(args, out var doc, out var e)) return e;
                    root = doc.rootVisualElement;
                    if (root == null) return ToolError.Make(ToolErrorCodes.ToolError, "The UIDocument has no live visual tree (no PanelSettings, or disabled).", "Assign PanelSettings with manage_uitk setup_document.", false);
                    try { if (doc.panelSettings != null) UitkPanels.UpdatePanel(UitkPanels.PanelOf(doc.panelSettings)); } catch { }
                    result["source"] = "document";
                    result["document"] = ObjectRefResolver.Describe(doc.gameObject);
                    result["uxml"] = doc.visualTreeAsset != null ? AssetDatabase.GetAssetPath(doc.visualTreeAsset) : null;
                    result["panelSize"] = new Dictionary<string, object> { { "width", Math.Round(root.layout.width, 1) }, { "height", Math.Round(root.layout.height, 1) } };
                    result["playMode"] = Application.isPlaying;
                }

                var start = root;
                var selector = ToolRegistry.GetString(args, "element", null);
                if (!UxmlDocument.IsRootSelector(selector))
                {
                    var found = UitkSupport.FindIn(root, selector, out var selError);
                    if (selError != null) return ToolError.InvalidArgs(selError);
                    if (found.Count == 0) return ToolError.NotFound($"element '{selector}'", null, "Call get_visual_tree without element to see the paths.");
                    start = found[0];
                    if (found.Count > 1) result["note"] = $"{found.Count} elements match '{selector}'; showing the first ({UitkSupport.PathUnder(start, root)}).";
                }

                var rows = new List<Dictionary<string, object>>();
                Walk(start, root, start == root ? -1 : 0, depth, includeStyles, rows);
                var page = rows.Skip(offset).Take(limit).ToList();
                result["total"] = (long)rows.Count;
                result["offset"] = (long)offset;
                result["count"] = (long)page.Count;
                result["hasMore"] = offset + page.Count < rows.Count;
                result["elements"] = page.Cast<object>().ToList();
                result["coordinates"] = "rect: panel pixels (origin top-left, before panel scaling to the screen).";
                return result;
            }
            finally
            {
                off?.Dispose();
            }
        }

        private static void Walk(VisualElement e, VisualElement root, int level, int maxDepth, bool includeStyles, List<Dictionary<string, object>> rows)
        {
            if (level >= 0)
            {
                var row = Describe(e, root, includeStyles);
                row["depth"] = (long)level;
                if (level >= maxDepth && e.childCount > 0) row["childrenOmitted"] = (long)e.childCount;
                rows.Add(row);
                if (level >= maxDepth) return;
            }
            foreach (var c in e.Children()) Walk(c, root, level + 1, maxDepth, includeStyles, rows);
        }

        internal static Dictionary<string, object> Describe(VisualElement e, VisualElement root, bool includeStyles)
        {
            var d = new Dictionary<string, object>
            {
                { "path", UitkSupport.PathUnder(e, root) },
                { "type", e.GetType().Name }
            };
            if (!string.IsNullOrEmpty(e.name)) d["name"] = e.name;
            var classes = e.GetClasses().ToList();
            if (classes.Count > 0) d["classes"] = classes.Cast<object>().ToList();
            string text = null;
            if (e is TextField tf) text = tf.value;
            else if (e is TextElement te) text = te.text;
            else if (e is Foldout fo) text = fo.text;
            if (text != null) d["text"] = text;
            if (UitkSupport.IsBaseField(e))
            {
                // Same contract as ui_interact / player_ui_query: label = caption, value = the edited value of every field.
                var label = UitkSupport.LabelOf(e);
                if (!string.IsNullOrEmpty(label)) d["label"] = label;
                d["value"] = UitkSupport.ValueOf(e);
            }
            if (e.childCount > 0) d["childCount"] = (long)e.childCount;
            var r = e.worldBound;
            if (!float.IsNaN(r.width))
                d["rect"] = new Dictionary<string, object> { { "x", Math.Round(r.x, 1) }, { "y", Math.Round(r.y, 1) }, { "width", Math.Round(r.width, 1) }, { "height", Math.Round(r.height, 1) } };
            if (!e.enabledInHierarchy) d["enabled"] = false;
            if (!UitkSupport.IsVisible(e)) d["visible"] = false;
            if (e.pickingMode == PickingMode.Ignore) d["pickingMode"] = "ignore";
            if (e.focusable && !(e is TextElement)) d["focusable"] = true;
            if (!string.IsNullOrEmpty(e.tooltip)) d["tooltip"] = e.tooltip;
            if (e is IBindable b && !string.IsNullOrEmpty(b.bindingPath)) d["bindingPath"] = b.bindingPath;
#if UNITY_6000_0_OR_NEWER
            try
            {
                var dsp = e.dataSourcePath.ToString();
                if (!string.IsNullOrEmpty(dsp)) d["dataSourcePath"] = dsp;
                if (e.dataSource != null) d["dataSource"] = e.dataSource is UnityEngine.Object uo ? uo.name : e.dataSource.GetType().Name;
                var infos = e.GetBindingInfos().ToList();
                if (infos.Count > 0)
                    d["bindings"] = infos.Select(i => (object)new Dictionary<string, object>
                    {
                        { "property", i.bindingId.ToString() },
                        { "binding", i.binding?.GetType().Name },
                        { "dataSourcePath", (i.binding as DataBinding)?.dataSourcePath.ToString() }
                    }).ToList();
            }
            catch { }
#endif
            if (includeStyles) d["style"] = UitkStyles.Resolved(e);
            return d;
        }

        private static bool TryExtraSheets(Dictionary<string, object> args, out List<StyleSheet> sheets, out Dictionary<string, object> error)
        {
            sheets = new List<StyleSheet>();
            error = null;
            if (!(args.TryGetValue("stylesheets", out var raw) && raw is List<object> list)) return true;
            foreach (var s in list)
            {
                if (s == null) continue;
                if (!TryExistingFile(s.ToString(), "stylesheets[]", true, new[] { ".uss", ".tss" }, out var p, out error)) return false;
                var sheet = AssetDatabase.LoadAssetAtPath<StyleSheet>(p);
                if (sheet == null) { error = ToolError.InvalidArgs($"'{p}' did not load as a StyleSheet (manage_uitk validate)."); return false; }
                sheets.Add(sheet);
            }
            return true;
        }

        private static bool TryPanelSettingsArg(Dictionary<string, object> args, out PanelSettings ps, out Dictionary<string, object> error)
        {
            ps = null;
            error = null;
            if (!Has(args, "panelSettings")) return true;
            var p = ToolRegistry.GetString(args, "panelSettings").Replace('\\', '/');
            ps = AssetDatabase.LoadAssetAtPath<PanelSettings>(p);
            if (ps == null) { error = ToolError.NotFound($"PanelSettings '{p}'"); return false; }
            return true;
        }

        // ── modify_element ────────────────────────────────────────────

        private static readonly string[] SetKeys = { "text", "value", "addClasses", "addClass", "removeClasses", "removeClass", "style", "enabled", "visible", "display", "name", "tooltip", "pickingMode", "focusable" };

        private static object ModifyElement(Dictionary<string, object> args)
        {
            if (!TryResolveDocument(args, out var doc, out var error)) return error;
            var root = doc.rootVisualElement;
            if (root == null) return ToolError.Make(ToolErrorCodes.ToolError, "The UIDocument has no live visual tree.");
            var selector = ToolRegistry.GetString(args, "element", null);
            if (string.IsNullOrWhiteSpace(selector)) return ToolError.InvalidArgs("modify_element needs element (a selector, e.g. '#play-button' or a get_visual_tree path).");
            if (!(args.TryGetValue("set", out var rawSet) && rawSet is Dictionary<string, object> set) || set.Count == 0)
                return ToolError.InvalidArgs("modify_element needs set: {text, value, addClasses, removeClasses, style, enabled, visible, display, name, tooltip, pickingMode, focusable}.");
            var unknown = set.Keys.Where(k => !SetKeys.Contains(k)).ToList();
            if (unknown.Count > 0)
            {
                var s = StringSuggest.Closest(unknown[0], SetKeys);
                return ToolError.InvalidArgs($"Unknown set key(s): {string.Join(", ", unknown)}" + (s != null ? $" (did you mean '{s}'?)" : "") + $". Supported: {string.Join(", ", SetKeys)}.");
            }
            var found = UitkSupport.FindIn(root, selector, out var selError);
            if (selError != null) return ToolError.InvalidArgs(selError);
            if (found.Count == 0) return ToolError.NotFound($"element '{selector}'", null, "manage_uitk get_visual_tree {target} lists the paths.");
            if (found.Count > 1 && !ToolRegistry.GetBool(args, "all"))
                return ToolError.Make(ToolErrorCodes.InvalidArgs, $"element '{selector}' matches {found.Count} elements.", "Pass all:true to change every match, or use a more specific path.", false,
                    new Dictionary<string, object> { { "matches", found.Take(20).Select(f => (object)UitkSupport.PathUnder(f, root)).ToList() } });

            // Validate everything before touching any element.
            var changed = new List<object>();
            foreach (var el in found)
            {
                var plan = new List<Action>();
                var problems = new List<object>();
                if (set.TryGetValue("style", out var st) && st != null)
                {
                    if (!(st is Dictionary<string, object> sd)) return ToolError.InvalidArgs("set.style must be an object {property: value}.");
                    var applied = new List<object>();
                    var probe = new VisualElement();
                    if (!UitkStyles.TryApply(probe, sd, applied, problems))
                        return ToolError.Make(ToolErrorCodes.InvalidArgs, "set.style: " + string.Join("; ", problems.OfType<Dictionary<string, object>>().Select(p => $"{p["property"]}: {p["error"]}")) + " Nothing was changed.", null, false,
                            new Dictionary<string, object> { { "styleProblems", problems } });
                    plan.Add(() => UitkStyles.TryApply(el, sd, new List<object>(), new List<object>()));
                }
                if (set.TryGetValue("value", out var val))
                {
                    if (!TryValueSetter(el, val, out var setter, out var vErr)) return ToolError.InvalidArgs($"set.value on {el.GetType().Name}: {vErr}");
                    plan.Add(setter);
                }
                if (set.TryGetValue("text", out var text))
                {
                    if (el is TextField tf) plan.Add(() => tf.value = text?.ToString() ?? "");
                    else if (el is TextElement te) plan.Add(() => te.text = text?.ToString() ?? "");
                    else if (el is Foldout fo) plan.Add(() => fo.text = text?.ToString() ?? "");
                    else if (el.GetType().GetProperty("label") is var lp && lp != null && lp.PropertyType == typeof(string) && lp.CanWrite) plan.Add(() => lp.SetValue(el, text?.ToString()));
                    else return ToolError.InvalidArgs($"{el.GetType().Name} has no text (target a Label/Button/TextField, or a field's label).");
                }
                foreach (var key in new[] { "addClasses", "addClass" })
                    if (set.TryGetValue(key, out var ac)) foreach (var c in UxmlDocument.ClassList(ac)) { var cc = c; plan.Add(() => el.AddToClassList(cc)); }
                foreach (var key in new[] { "removeClasses", "removeClass" })
                    if (set.TryGetValue(key, out var rc)) foreach (var c in UxmlDocument.ClassList(rc)) { var cc = c; plan.Add(() => el.RemoveFromClassList(cc)); }
                if (set.TryGetValue("enabled", out var en))
                {
                    if (!SerializedEdit.TryBool(en, out var enb)) return ToolError.InvalidArgs("set.enabled must be a boolean.");
                    plan.Add(() => el.SetEnabled(enb));
                }
                if (set.TryGetValue("visible", out var vis))
                {
                    if (!SerializedEdit.TryBool(vis, out var visb)) return ToolError.InvalidArgs("set.visible must be a boolean.");
                    plan.Add(() => el.visible = visb);
                }
                if (set.TryGetValue("focusable", out var foc))
                {
                    if (!SerializedEdit.TryBool(foc, out var focb)) return ToolError.InvalidArgs("set.focusable must be a boolean.");
                    plan.Add(() => el.focusable = focb);
                }
                if (set.TryGetValue("display", out var disp))
                {
                    var ds = disp is bool db ? (db ? "flex" : "none") : disp?.ToString();
                    if (!UitkStyles.TryEnum<DisplayStyle>(ds, out var dv, out var dErr)) return ToolError.InvalidArgs("set.display: " + dErr);
                    plan.Add(() => el.style.display = dv);
                }
                if (set.TryGetValue("pickingMode", out var pm))
                {
                    if (!UitkStyles.TryEnum<PickingMode>(pm, out var pmv, out var pErr)) return ToolError.InvalidArgs("set.pickingMode: " + pErr);
                    plan.Add(() => el.pickingMode = pmv);
                }
                if (set.TryGetValue("name", out var nm)) plan.Add(() => el.name = nm?.ToString());
                if (set.TryGetValue("tooltip", out var tt)) plan.Add(() => el.tooltip = tt?.ToString());
                changed.Add(new KeyValuePair<VisualElement, List<Action>>(el, plan));
            }

            var results = new List<object>();
            foreach (KeyValuePair<VisualElement, List<Action>> kv in changed)
            {
                foreach (var a in kv.Value) a();
                results.Add(kv.Key);
            }
            try { if (doc.panelSettings != null) UitkPanels.UpdatePanel(UitkPanels.PanelOf(doc.panelSettings)); } catch { }
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "document", ObjectRefResolver.Describe(doc.gameObject) },
                { "changed", set.Keys.Cast<object>().ToList() },
                { "elements", results.Cast<VisualElement>().Select(e => (object)Describe(e, root, true)).ToList() },
                { "note", "Runtime change only: not saved, not undoable, lost when the document reloads (exit play mode / re-enable). Persist it with edit_uxml or the USS." }
            };
        }

        private static bool TryValueSetter(VisualElement el, object raw, out Action setter, out string error)
        {
            setter = null;
            error = null;
            var prop = el.GetType().GetProperty("value", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            if (prop == null || !prop.CanWrite) { error = "the element has no settable value (target a field: Toggle, Slider, TextField, DropdownField, …)."; return false; }
            var t = prop.PropertyType;
            object v;
            if (t == typeof(string)) v = raw?.ToString() ?? "";
            else if (t == typeof(bool)) { if (!SerializedEdit.TryBool(raw, out var b)) { error = "expected a boolean."; return false; } v = b; }
            else if (t == typeof(float)) { if (!SerializedEdit.TryDouble(raw, out var d)) { error = "expected a number."; return false; } v = (float)d; }
            else if (t == typeof(double)) { if (!SerializedEdit.TryDouble(raw, out var d)) { error = "expected a number."; return false; } v = d; }
            else if (t == typeof(int)) { if (!SerializedEdit.TryLong(raw, out var l)) { error = "expected an integer."; return false; } v = (int)l; }
            else if (t == typeof(long)) { if (!SerializedEdit.TryLong(raw, out var l)) { error = "expected an integer."; return false; } v = l; }
            else if (t.IsEnum)
            {
                try { v = Enum.Parse(t, UitkStyles.KebabToPascal(raw?.ToString() ?? ""), true); }
                catch { error = $"expected one of {string.Join(", ", Enum.GetNames(t))}."; return false; }
            }
            else if (t == typeof(Vector2) && raw is List<object> l2 && l2.Count == 2 && SerializedEdit.TryDouble(l2[0], out var x) && SerializedEdit.TryDouble(l2[1], out var y)) v = new Vector2((float)x, (float)y);
            else { error = $"value type {t.Name} is not supported here."; return false; }
            setter = () => prop.SetValue(el, v);
            return true;
        }

        // ── render ────────────────────────────────────────────────────

        private static object Render(Dictionary<string, object> args)
        {
            var reason = UitkPanels.RenderUnsupportedReason();
            if (reason != null) return ToolError.NotSupported("render: " + reason + ".", "Run the editor with a graphics device; get_visual_tree still reports layout and styles.");
            var bg = ToolRegistry.GetString(args, "background", "#262626");
            Color clear;
            if (bg.Equals("transparent", StringComparison.OrdinalIgnoreCase) || bg.Equals("none", StringComparison.OrdinalIgnoreCase)) clear = new Color(0, 0, 0, 0);
            else if (!UitkStyles.TryColor(bg, out clear, out var colorError)) return ToolError.InvalidArgs("background: " + colorError);
            var opts = CaptureCore.ReadOutputOptions(args);
            var uxml = UxmlArg(args);

            Texture2D tex = null;
            UitkPanels.Offscreen off = null;
            var result = new Dictionary<string, object>();
            try
            {
                if (uxml != null)
                {
                    if (!TryExistingFile(uxml, "path", true, new[] { ".uxml" }, out var uxmlPath, out var e)) return e;
                    var vta = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(uxmlPath);
                    if (vta == null) return ToolError.InvalidArgs($"'{uxmlPath}' did not import as a VisualTreeAsset (manage_uitk validate shows why).");
                    if (!TryExtraSheets(args, out var sheets, out e)) return e;
                    if (!TryPanelSettingsArg(args, out var template, out e)) return e;
                    if (!TryRenderTheme(args, template, out var theme, out var themeLabel, out e)) return e;
                    var (w, h) = CaptureCore.ClampDimensions(ToolRegistry.GetInt(args, "width", 1280), ToolRegistry.GetInt(args, "height", 720));
                    off = UitkPanels.Offscreen.Create(w, h, template, theme, clear, out var offError);
                    if (off == null) return ToolError.NotSupported("render: " + offError);
                    var logs = new List<string>();
                    Application.LogCallback cb = (m, s, t) => { if (t != LogType.Log) logs.Add(UitkValidation.CleanMessage(m)); };
                    Application.logMessageReceived += cb;
                    try
                    {
                        off.Load(vta, sheets);
                        tex = off.Render();
                    }
                    finally { Application.logMessageReceived -= cb; }
                    result["source"] = "uxml";
                    result["uxml"] = uxmlPath;
                    result["theme"] = themeLabel;
                    if (template != null) result["panelSettings"] = AssetDatabase.GetAssetPath(template);
                    if (logs.Count > 0) result["warnings"] = logs.Distinct().Take(20).Cast<object>().ToList();
                }
                else
                {
                    if (!TryResolveDocument(args, out var doc, out var e)) return e;
                    if (doc.panelSettings == null) return ToolError.InvalidArgs("The UIDocument has no PanelSettings.", null, "Assign one with manage_uitk setup_document.");
                    if (UitkPanels.IsWorldSpace(doc.panelSettings))
                        return ToolError.NotSupported("render: the document's PanelSettings render in world space (through cameras).", "Use camera_capture to see it in the scene, or render its UXML (path) offscreen.");
                    var screen = ScreenGeometry.GetScreenSize(out _);
                    var (w, h) = CaptureCore.ClampDimensions(ToolRegistry.GetInt(args, "width", (int)screen.x), ToolRegistry.GetInt(args, "height", (int)screen.y));
                    tex = UitkPanels.RenderLive(doc, w, h, clear, out var liveError);
                    if (tex == null) return ToolError.Make(ToolErrorCodes.ToolError, "render failed: " + liveError, "Render the UXML offscreen instead (path).", false);
                    result["source"] = "document";
                    result["document"] = ObjectRefResolver.Describe(doc.gameObject);
                    result["panelSettings"] = AssetDatabase.GetAssetPath(doc.panelSettings);
                    var sharing = UitkPanels.DocumentsSharingPanel(doc);
                    if (sharing.Count > 1)
                        result["panelDocuments"] = sharing.Select(d => (object)UiHitTester.Lite(d.gameObject)).ToList();
                    result["playMode"] = Application.isPlaying;
                }

                var px = tex.GetPixels32();
                var first = px.Length > 0 ? px[0] : default;
                var uniform = px.All(p => p.r == first.r && p.g == first.g && p.b == first.b && p.a == first.a);
                var encoded = CaptureCore.EncodeResult(tex, opts.OutputPath, opts.IncludeInline, opts.MaxResolution);
                foreach (var kv in encoded) result[kv.Key] = kv.Value;
                result["uniform"] = uniform;
                if (uniform) result["warning"] = "The image is a single color: nothing visible was drawn (empty tree, display:none, zero size, or text/background matching the clear color).";
                return result;
            }
            finally
            {
                if (tex != null) UnityEngine.Object.DestroyImmediate(tex);
                off?.Dispose();
            }
        }

        private static bool TryRenderTheme(Dictionary<string, object> args, PanelSettings template, out ThemeStyleSheet theme, out string label, out Dictionary<string, object> error)
        {
            theme = null;
            label = null;
            error = null;
            var t = ToolRegistry.GetString(args, "theme", "auto");
            switch (t)
            {
                case "auto":
                    theme = template != null ? template.themeStyleSheet : null;
                    if (theme == null) theme = UitkPanels.FindProjectTheme();
                    if (theme != null) { label = AssetDatabase.GetAssetPath(theme); return true; }
                    theme = UitkPanels.BuiltinTheme();
                    label = theme != null ? "builtin default" : "none";
                    return true;
                case "builtin":
                    theme = UitkPanels.BuiltinTheme();
                    label = theme != null ? "builtin default" : "none (built-in theme unavailable)";
                    return true;
                case "none":
                    label = "none";
                    return true;
                default:
                    if (!TryExistingFile(t, "theme", true, new[] { ".tss" }, out var p, out error)) return false;
                    theme = AssetDatabase.LoadAssetAtPath<ThemeStyleSheet>(p);
                    if (theme == null) { error = ToolError.InvalidArgs($"'{p}' is not a ThemeStyleSheet."); return false; }
                    label = p;
                    return true;
            }
        }
    }
}

#endif
