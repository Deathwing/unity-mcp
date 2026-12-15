// PortFileWriter — writes the Editor's discovery file, which carries the
// session token, so that other people's accounts cannot read it.
//
// The content goes into a new, uniquely named file next to the target. That
// file is restricted before anything is written to it:
//   - Windows: created with a protected DACL. It keeps the entries the temp
//     folder passes on to new files, except those for broad groups (Everyone,
//     Authenticated Users, Users, Guests, Interactive, Domain Users and the
//     like), and grants the current user full access. Identities that were
//     given the temp folder on purpose keep reading the file, such as SYSTEM,
//     the Administrators group and sandbox accounts (Codex's
//     CodexSandboxUsers). The inherited entries are computed from the temp
//     folder's security descriptor, read through a handle to the folder, the
//     way Windows computes them for a new file (CreatePrivateObjectSecurityEx).
//     The file grants the current user alone when the folder cannot be
//     trusted: its owner is not the user, SYSTEM, Administrators or
//     TrustedInstaller; a broad group may change its permissions or those of
//     new files (and so could name an account of its own); a broad group may
//     delete, and so rename, the folder (DELETE on it, or delete-child on the
//     parent of its resolved path: a shared C:\Temp); a junction, symbolic
//     link or mount point on the way to it was made by another account, or a
//     broad group may change or delete it (every link is followed to its
//     target, hop by hop, through the path as written and as resolved by
//     GetFinalPathNameByHandle); a drive letter on the way is mapped to a
//     folder (subst) or its mapping cannot be read; the folder resolves to a
//     network share; a link on the way cannot be followed (another kind of
//     link, a target that is not a local drive or volume path, more than 63
//     links), or a folder or link on the way, the folder itself or its parent
//     cannot be read; or an inherited entry is not marked inherited. The
//     checks run
//     just before the file is created by path: an account that may rename the
//     resolved folder's parent or a folder above it, or that swaps a folder on
//     the path in between, is not covered.
//   - macOS / Linux: created with mode 0600 by creat(). Permissions are
//     checked when a file is opened, so a chmod after creating the file would
//     leave a window in which another user could open it and read the token
//     later. The name ends in a random GUID, so nobody can plant a file or link
//     under it beforehand. (open() would allow O_EXCL, but it is variadic, and
//     a P/Invoke call passes its mode wrongly on Apple Silicon.)
// Then one rename replaces the target. Readers never see half-written JSON. In
// a shared sticky /tmp, a file another user planted under the target name makes
// the rename fail instead of receiving the token.
//
// A process running as the same user (the MCP server, the CLI) reads the file
// as before.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

using Microsoft.Win32.SafeHandles;

namespace UnityMCP
{
    internal static class PortFileWriter
    {
        /// <summary>Writes <paramref name="content"/> to <paramref name="path"/>; other people's accounts cannot read it.</summary>
        internal static void Write(string path, string content)
        {
            var bytes = new UTF8Encoding(false).GetBytes(content);
            var temp = Path.Combine(Path.GetDirectoryName(path) ?? ".", $"{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
            try
            {
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    Windows.CreateRestricted(temp, bytes);
                    Windows.Replace(temp, path);
                }
                else
                {
                    Posix.CreateRestricted(temp, bytes);
                    Posix.Replace(temp, path);
                }
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
        }

        // Principals that include other people's accounts. Their entries are not
        // passed on to the port file. SDDL aliases and the SIDs they stand for.
        private static readonly HashSet<string> BroadPrincipals = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "WD", "S-1-1-0",        // Everyone
            "AU", "S-1-5-11",       // Authenticated Users
            "BU", "S-1-5-32-545",   // Users
            "BG", "S-1-5-32-546",   // Guests
            "PU", "S-1-5-32-547",   // Power Users
            "RU", "S-1-5-32-554",   // Pre-Windows 2000 Compatible Access
            "RD", "S-1-5-32-555",   // Remote Desktop Users
            "AN", "S-1-5-7",        // Anonymous Logon
            "IU", "S-1-5-4",        // Interactive
            "NU", "S-1-5-2",        // Network
            "SU", "S-1-5-6",        // Service
            "S-1-5-1",              // Dialup
            "S-1-5-3",              // Batch
            "S-1-5-13",             // Terminal Server User
            "S-1-5-14",             // Remote Interactive Logon
            "S-1-5-15",             // This Organization
            "S-1-5-113",            // Local account
            "S-1-2-0",              // Local
            "S-1-2-1",              // Console Logon
            "DU", "DG", "DC", "LG", // Domain Users, Domain Guests, Domain Computers, Guest account
        };

        // Domain or machine accounts that every user belongs to, or the guest account:
        // RID 501 (Guest), 513 (Domain Users, "None" on a workgroup machine), 514, 515.
        private static readonly Regex BroadDomainSid = new Regex(@"^S-1-5-21(-\d+){3}-(501|513|514|515)$", RegexOptions.CultureInvariant);

        internal static bool IsBroadPrincipal(string sid) =>
            BroadPrincipals.Contains(sid) || BroadDomainSid.IsMatch(sid);

        // SDDL writes some SIDs as two-letter aliases. These are the ones that do not
        // depend on the machine or domain; Windows resolves the rest (LA, LG, DU …).
        private static readonly Dictionary<string, string> WellKnownAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "SY", "S-1-5-18" }, { "LS", "S-1-5-19" }, { "NS", "S-1-5-20" },
            { "BA", "S-1-5-32-544" }, { "BU", "S-1-5-32-545" }, { "BG", "S-1-5-32-546" },
            { "PU", "S-1-5-32-547" }, { "RU", "S-1-5-32-554" }, { "RD", "S-1-5-32-555" },
            { "WD", "S-1-1-0" }, { "AU", "S-1-5-11" }, { "AN", "S-1-5-7" }, { "IU", "S-1-5-4" },
            { "NU", "S-1-5-2" }, { "SU", "S-1-5-6" }, { "CO", "S-1-3-0" }, { "OW", "S-1-3-4" },
        };

        /// <summary>A SID or SDDL alias in the S-1-… form, for the aliases that need no lookup.</summary>
        internal static string WellKnownSid(string sid) =>
            sid == null ? "" : WellKnownAliases.TryGetValue(sid, out var full) ? full : sid.ToUpperInvariant();

        /// <summary>
        /// The port file's DACL, from the DACL a new file in the temp folder inherits:
        /// protected, so nothing is inherited later; allow entries for broad groups
        /// dropped; the rest kept as explicit entries (deny entries first, as Windows
        /// expects); and full access for <paramref name="userSid"/> added, so the Editor
        /// can replace the file on its next write. <paramref name="canonicalSid"/> turns a
        /// SID or alias into the S-1-… form (SDDL writes SYSTEM as SY, for example).
        ///
        /// The result grants the user alone when an entry is not inherited (the folder
        /// passes nothing on and Windows applied the token's default DACL), or when a broad
        /// group may change the permissions of new files.
        /// </summary>
        internal static string RestrictDacl(string inheritedSddl, string userSid, Func<string, string> canonicalSid = null)
        {
            var canonical = canonicalSid ?? WellKnownSid;
            var user = canonical(userSid);
            var userOnly = $"D:P(A;;FA;;;{userSid})";
            var deny = new List<string>();
            var allow = new List<string>();
            var userHasFullAccess = false;
            foreach (var ace in SddlAces(inheritedSddl))
            {
                var fields = ace.Split(new[] { ';' }, 7);
                if (fields.Length < 6) return userOnly;
                var type = fields[0].ToUpperInvariant();
                var flags = fields[1].ToUpperInvariant();
                var inherited = false;
                var kept = new StringBuilder();
                for (var i = 0; i + 1 < flags.Length; i += 2)
                {
                    var flag = flags.Substring(i, 2);
                    if (flag == "ID") inherited = true;
                    else kept.Append(flag); // explicit from now on
                }
                if (!inherited) return userOnly;
                var denies = type == "D" || type == "OD" || type == "XD";
                var trustee = canonical(fields[5]);
                if (!denies && (IsBroadPrincipal(fields[5]) || IsBroadPrincipal(trustee)))
                {
                    if (CanChangePermissions(fields[2])) return userOnly;
                    continue;
                }
                // A deny entry only takes access away, so it stays whoever it names.
                fields[1] = kept.ToString();
                var text = "(" + string.Join(";", fields) + ")";
                if (denies) deny.Add(text);
                else
                {
                    allow.Add(text);
                    if (type == "A" && string.Equals(trustee, user, StringComparison.OrdinalIgnoreCase) &&
                        (fields[2] == "FA" || fields[2] == "GA" || string.Equals(fields[2], "0x1f01ff", StringComparison.OrdinalIgnoreCase))) userHasFullAccess = true;
                }
            }
            if (!userHasFullAccess) allow.Add($"(A;;FA;;;{userSid})");
            return "D:P" + string.Concat(deny) + string.Concat(allow);
        }

        private const uint WriteData = 0x00000002, DeleteChild = 0x00000040, WriteAttributes = 0x00000100;
        private const uint DeleteRight = 0x00010000, WriteDac = 0x00040000, WriteOwner = 0x00080000;

        /// <summary>True when an SDDL access mask includes WRITE_DAC, WRITE_OWNER or full control.</summary>
        private static bool CanChangePermissions(string rights) => Grants(rights, WriteDac | WriteOwner);

        /// <summary>
        /// True when an SDDL access mask (hex, or two-letter codes) includes any of
        /// <paramref name="bits"/>, generic rights mapped as for a file (GA = full control,
        /// GW = FILE_GENERIC_WRITE …). A mask that cannot be read counts as everything.
        /// </summary>
        private static bool Grants(string rights, uint bits) => (RightsMask(rights) & bits) != 0;

        private static uint RightsMask(string rights)
        {
            uint mask = 0;
            if (rights.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                if (!uint.TryParse(rights.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out mask)) return uint.MaxValue;
            }
            else
            {
                if (rights.Length % 2 != 0) return uint.MaxValue;
                for (var i = 0; i < rights.Length; i += 2)
                {
                    var code = RightsCode(rights.Substring(i, 2).ToUpperInvariant());
                    if (code == null) return uint.MaxValue;
                    mask |= code.Value;
                }
            }
            // The file generic mapping (FILE_ALL_ACCESS, FILE_GENERIC_WRITE, _READ, _EXECUTE).
            if ((mask & 0x10000000) != 0) mask |= 0x1f01ff;
            if ((mask & 0x40000000) != 0) mask |= 0x120116;
            if ((mask & 0x80000000) != 0) mask |= 0x120089;
            if ((mask & 0x20000000) != 0) mask |= 0x1200a0;
            return mask;
        }

        private static uint? RightsCode(string code)
        {
            switch (code)
            {
                case "GA": return 0x10000000; case "GW": return 0x40000000; case "GR": return 0x80000000; case "GX": return 0x20000000;
                case "FA": return 0x1f01ff; case "FW": return 0x120116; case "FR": return 0x120089; case "FX": return 0x1200a0;
                case "KA": return 0xf003f; case "KW": return 0x20006; case "KR": return 0x20019; case "KX": return 0x20019;
                case "RC": return 0x20000; case "SD": return DeleteRight; case "WD": return WriteDac; case "WO": return WriteOwner;
                case "CC": return 0x1; case "DC": return WriteData; case "LC": return 0x4; case "SW": return 0x8; case "RP": return 0x10;
                case "WP": return 0x20; case "DT": return DeleteChild; case "LO": return 0x80; case "CR": return WriteAttributes;
                default: return null;
            }
        }

        private const string TrustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

        /// <summary>
        /// True when the temp folder's own descriptor (SDDL with owner and DACL) lets nobody
        /// outside the trusted set decide which entries new files inherit, or swap the folder:
        /// the owner is the user, SYSTEM, Administrators or TrustedInstaller, the DACL is not
        /// null, and no broad group may change permissions (WRITE_DAC, WRITE_OWNER, full
        /// control) on the folder itself or, through an entry that passes on to files, on new
        /// files; nor delete (and so rename) the folder itself. The parent's DACL
        /// (<paramref name="parentDacl"/>, when the folder has a parent) must not let a broad
        /// group delete its children (FILE_DELETE_CHILD), which also renames the folder.
        /// </summary>
        internal static bool FolderIsTrustworthy(string folderSddl, string userSid, Func<string, string> canonicalSid = null, string parentDacl = null)
        {
            var canonical = canonicalSid ?? WellKnownSid;
            var owner = SddlSection(folderSddl, 'O');
            if (string.IsNullOrEmpty(owner) || !IsTrustedOwner(owner, userSid, canonical)) return false;
            var dacl = SddlSection(folderSddl, 'D');
            if (dacl == null || dacl.IndexOf("NO_ACCESS_CONTROL", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            foreach (var ace in BroadAllowEntries(dacl, canonical))
            {
                if (ace == null) return false;
                var appliesToFolder = !HasFlag(ace[1], "IO");
                var appliesToFiles = HasFlag(ace[1], "OI");
                if ((appliesToFolder || appliesToFiles) && CanChangePermissions(ace[2])) return false;
                if (appliesToFolder && Grants(ace[2], DeleteRight)) return false; // rename the folder away
            }
            if (parentDacl == null) return true;
            var parent = parentDacl.StartsWith("D:", StringComparison.Ordinal) ? parentDacl.Substring(2) : parentDacl;
            if (parent.IndexOf("NO_ACCESS_CONTROL", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            foreach (var ace in BroadAllowEntries(parent, canonical))
            {
                if (ace == null) return false;
                if (!HasFlag(ace[1], "IO") && Grants(ace[2], DeleteChild)) return false; // FILE_DELETE_CHILD on the parent
            }
            return true;
        }

        /// <summary>True for the owners the port file trusts: the user, SYSTEM, Administrators, TrustedInstaller.</summary>
        internal static bool IsTrustedOwner(string owner, string userSid, Func<string, string> canonicalSid = null)
        {
            var canonical = canonicalSid ?? WellKnownSid;
            var ownerSid = canonical(owner);
            return string.Equals(ownerSid, canonical(userSid), StringComparison.OrdinalIgnoreCase) ||
                   ownerSid == "S-1-5-18" || ownerSid == "S-1-5-32-544" || string.Equals(ownerSid, TrustedInstaller, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// The first link (junction, symbolic link, mount point) on the way to the temp folder that
        /// cannot be trusted, or null. Another account could point such a link at a folder of its
        /// own that passes every other check (see <see cref="LinkIsTrustworthy"/>).
        /// </summary>
        internal static string UntrustedReparsePoint(IEnumerable<KeyValuePair<string, LinkInfo>> links, string userSid, Func<string, string> canonicalSid = null)
        {
            foreach (var link in links)
                if (!LinkIsTrustworthy(link.Value, userSid, canonicalSid)) return link.Key;
            return null;
        }

        /// <summary>
        /// True when a link is owned by the user, SYSTEM, Administrators or TrustedInstaller, its
        /// DACL is not null, and no broad group may repoint it in place or replace it: no broad
        /// allow entry that applies to the link itself grants FILE_WRITE_DATA or
        /// FILE_WRITE_ATTRIBUTES (either one lets FSCTL_SET_REPARSE_POINT change the target),
        /// DELETE, WRITE_DAC, WRITE_OWNER or a generic right that includes one of them.
        /// </summary>
        internal static bool LinkIsTrustworthy(LinkInfo link, string userSid, Func<string, string> canonicalSid = null)
        {
            var canonical = canonicalSid ?? WellKnownSid;
            if (link == null || string.IsNullOrEmpty(link.Owner) || !IsTrustedOwner(link.Owner, userSid, canonical)) return false;
            var dacl = link.Dacl == null ? null : link.Dacl.StartsWith("D:", StringComparison.Ordinal) ? link.Dacl.Substring(2) : link.Dacl;
            if (dacl == null || dacl.IndexOf("NO_ACCESS_CONTROL", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            foreach (var ace in BroadAllowEntries(dacl, canonical))
            {
                if (ace == null) return false;
                if (!HasFlag(ace[1], "IO") && Grants(ace[2], WriteData | WriteAttributes | DeleteRight | WriteDac | WriteOwner)) return false;
            }
            return true;
        }

        /// <summary>The allow entries of a DACL body that name a broad group, as split fields (flags upper-cased); null for an entry that cannot be parsed.</summary>
        private static IEnumerable<string[]> BroadAllowEntries(string dacl, Func<string, string> canonical)
        {
            foreach (var ace in SddlAces(dacl))
            {
                var fields = ace.Split(new[] { ';' }, 7);
                if (fields.Length < 6) { yield return null; yield break; }
                var type = fields[0].ToUpperInvariant();
                if (type != "A" && type != "OA" && type != "XA") continue;
                if (!IsBroadPrincipal(fields[5]) && !IsBroadPrincipal(canonical(fields[5]))) continue;
                fields[1] = fields[1].ToUpperInvariant();
                yield return fields;
            }
        }

        private static bool HasFlag(string flags, string flag)
        {
            for (var i = 0; i + 1 < flags.Length; i += 2)
                if (string.CompareOrdinal(flags, i, flag, 0, 2) == 0) return true;
            return false;
        }

        /// <summary>A section of an SDDL string ('O' owner, 'G' group, 'D' DACL, 'S' SACL), without its prefix; null when absent.</summary>
        internal static string SddlSection(string sddl, char section)
        {
            if (string.IsNullOrEmpty(sddl)) return null;
            var starts = new List<int>();
            var depth = 0;
            for (var i = 0; i + 1 < sddl.Length; i++)
            {
                var c = sddl[i];
                if (c == '(') depth++;
                else if (c == ')') depth--;
                else if (depth == 0 && sddl[i + 1] == ':' && (c == 'O' || c == 'G' || c == 'D' || c == 'S')) starts.Add(i);
            }
            for (var k = 0; k < starts.Count; k++)
            {
                if (sddl[starts[k]] != section) continue;
                var begin = starts[k] + 2;
                var end = k + 1 < starts.Count ? starts[k + 1] : sddl.Length;
                return sddl.Substring(begin, end - begin);
            }
            return null;
        }

        /// <summary>The ACE strings of an SDDL DACL, without their outer parentheses (conditional ACEs nest).</summary>
        private static IEnumerable<string> SddlAces(string sddl)
        {
            if (string.IsNullOrEmpty(sddl)) yield break;
            var depth = 0;
            var start = -1;
            for (var i = 0; i < sddl.Length; i++)
            {
                if (sddl[i] == '(')
                {
                    if (depth++ == 0) start = i + 1;
                }
                else if (sddl[i] == ')' && depth > 0 && --depth == 0)
                    yield return sddl.Substring(start, i - start);
            }
        }

        /// <summary>A link on a path: the owner and DACL ("D:…") of the link itself, and its absolute target (null when it cannot be followed).</summary>
        internal sealed class LinkInfo
        {
            public string Owner;
            public string Dacl;
            public string Target;
        }

        /// <summary>Windows stops after 63 reparse points while resolving a name; so does the walk.</summary>
        private const int MaxLinkHops = 63;

        /// <summary>
        /// Walks <paramref name="path"/> one component at a time and follows every link
        /// (junction, symbolic link, mount point) to its target, hop by hop, as Windows does when
        /// it opens the path. Returns each link, links reached through another link's target
        /// included; <paramref name="end"/> is the folder the path leads to.
        /// <paramref name="probe"/> returns null for a component that is not a link.
        /// <paramref name="plainDrive"/> says whether a drive root ("X:\") is a volume rather
        /// than a folder mapped to a letter (subst), whose own path the walk cannot see. A link
        /// whose target cannot be followed, a mapped drive, or too many hops throws.
        /// </summary>
        internal static List<KeyValuePair<string, LinkInfo>> FollowLinks(string path, Func<string, LinkInfo> probe, out string end, Func<string, bool> plainDrive = null)
        {
            var links = new List<KeyValuePair<string, LinkInfo>>();
            if (!SplitRoot(path, out var root, out var parts)) throw new IOException("Not a local path: " + path);
            RequirePlainDrive(root, plainDrive);
            for (var i = 0; i < parts.Count; i++)
            {
                var current = JoinPath(root, parts, i + 1);
                var link = probe(current);
                if (link == null) continue;
                links.Add(new KeyValuePair<string, LinkInfo>(current, link));
                if (links.Count > MaxLinkHops) throw new IOException("Too many links on " + path);
                if (link.Target == null || !SplitRoot(link.Target, out var targetRoot, out var targetParts))
                    throw new IOException("A link that cannot be followed: " + current);
                RequirePlainDrive(targetRoot, plainDrive);
                targetParts.AddRange(parts.GetRange(i + 1, parts.Count - i - 1));
                root = targetRoot;
                parts = targetParts;
                i = -1; // walk the target from its root: it may pass through links of its own
            }
            end = JoinPath(root, parts, parts.Count);
            return links;
        }

        private static void RequirePlainDrive(string root, Func<string, bool> plainDrive)
        {
            if (plainDrive != null && root.Length == 3 && root[1] == ':' && !plainDrive(root))
                throw new IOException("A drive letter mapped to a folder (subst): " + root);
        }

        /// <summary>
        /// True when a drive letter's QueryDosDevice target is a bare device
        /// (\Device\HarddiskVolume3, \Device\Ramdisk), false for a folder: subst's \??\C:\…, or a
        /// raw \Device\HarddiskVolume3\folder target, which hides the folder's path from the walk
        /// just as subst does.
        /// </summary>
        internal static bool IsBareDevice(string target) =>
            target != null &&
            target.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase) &&
            target.Length > 8 &&
            target.IndexOf('\\', 8) < 0;

        /// <summary>
        /// Splits a local path (C:\…, \\?\C:\…, \\?\Volume{…}\…) into its root and its
        /// components, with "." and ".." applied. False for a UNC or other remote path.
        /// </summary>
        internal static bool SplitRoot(string path, out string root, out List<string> parts)
        {
            root = null;
            parts = null;
            if (string.IsNullOrEmpty(path)) return false;
            var text = path.Replace('/', '\\');
            string rest;
            if (text.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
            {
                var end = text.IndexOf('\\', 4);
                root = end < 0 ? text + "\\" : text.Substring(0, end + 1);
                rest = end < 0 ? "" : text.Substring(end + 1);
            }
            else
            {
                if (text.StartsWith(@"\\?\", StringComparison.Ordinal)) text = text.Substring(4);
                if (text.Length < 2 || !char.IsLetter(text[0]) || text[1] != ':' || (text.Length > 2 && text[2] != '\\')) return false;
                root = text.Substring(0, 2) + "\\";
                rest = text.Length > 3 ? text.Substring(3) : "";
            }
            parts = new List<string>();
            foreach (var part in rest.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (part == ".") continue;
                if (part == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); continue; }
                parts.Add(part);
            }
            return true;
        }

        private static string JoinPath(string root, List<string> parts, int count) => root + string.Join("\\", parts.GetRange(0, count).ToArray());

        /// <summary>
        /// The absolute target of a link at <paramref name="linkPath"/> from its substitute name
        /// (\??\C:\…, \??\Volume{…}\…, or a path relative to the link's folder); null for a
        /// remote (UNC) or unknown target.
        /// </summary>
        internal static string ResolveLinkTarget(string linkPath, string substitute, bool relative)
        {
            if (string.IsNullOrEmpty(substitute)) return null;
            if (relative)
            {
                if (substitute.StartsWith("\\", StringComparison.Ordinal)) return null;
                return linkPath.Substring(0, linkPath.LastIndexOf('\\') + 1) + substitute;
            }
            if (!substitute.StartsWith(@"\??\", StringComparison.Ordinal)) return null;
            var rest = substitute.Substring(4);
            if (rest.StartsWith("Volume{", StringComparison.OrdinalIgnoreCase)) return @"\\?\" + rest;
            if (rest.Length >= 2 && char.IsLetter(rest[0]) && rest[1] == ':' && (rest.Length == 2 || rest[2] == '\\')) return rest.Length == 2 ? rest + "\\" : rest;
            return null; // UNC\server\share (remote) or a device path
        }

        /// <summary>
        /// Reads a REPARSE_DATA_BUFFER. False when the reparse point is not a name surrogate
        /// (OneDrive placeholders and the like: the folder is itself, not a redirection). For a
        /// junction, mount point or symbolic link, <paramref name="substitute"/> is its target;
        /// for another kind of name surrogate it stays null, and the link cannot be followed.
        /// </summary>
        internal static bool ParseReparseBuffer(byte[] buffer, int length, out string substitute, out bool relative)
        {
            const uint nameSurrogate = 0x20000000, mountPoint = 0xA0000003, symbolicLink = 0xA000000C;
            substitute = null;
            relative = false;
            if (buffer == null || length < 8) return true;
            var tag = BitConverter.ToUInt32(buffer, 0);
            if ((tag & nameSurrogate) == 0) return false;
            int names;
            if (tag == mountPoint) names = 16;
            else if (tag == symbolicLink && length >= 20)
            {
                relative = (BitConverter.ToUInt32(buffer, 16) & 1) != 0; // SYMLINK_FLAG_RELATIVE
                names = 20;
            }
            else return true;
            if (length < 16) return true;
            int offset = BitConverter.ToUInt16(buffer, 8), size = BitConverter.ToUInt16(buffer, 10);
            if (names + offset + size > length) return true;
            substitute = Encoding.Unicode.GetString(buffer, names + offset, size);
            return true;
        }

        /// <summary>
        /// The final path GetFinalPathNameByHandle gave, as a drive path (\\?\ removed); null for a
        /// UNC or other remote path (\\?\UNC\server\share) or anything else that is not on a drive.
        /// </summary>
        internal static string DosPath(string finalPath)
        {
            if (string.IsNullOrEmpty(finalPath) || finalPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return null;
            var path = finalPath.StartsWith(@"\\?\", StringComparison.Ordinal) ? finalPath.Substring(4) : finalPath;
            return path.Length >= 3 && char.IsLetter(path[0]) && path[1] == ':' && path[2] == '\\' ? path : null;
        }

        internal static class Windows
        {
            private const uint GenericWrite = 0x40000000;
            private const uint CreateNew = 1;
            private const uint FileAttributeNormal = 0x80;
            private const uint TokenQuery = 0x0008;
            private const int TokenUserClass = 1;
            private const uint SddlRevision1 = 1;
            private const uint MoveFileReplaceExisting = 0x1;
            private const int FileObject = 1;
            private const int DaclSecurityInformation = 4;
            private const int OwnerSecurityInformation = 1;
            private const uint ReadControl = 0x00020000;
            private const uint FileShareAll = 0x7; // read, write and delete
            private const uint OpenExisting = 3;
            private const uint FileFlagBackupSemantics = 0x02000000; // needed to open a directory
            private const uint FileFlagOpenReparsePoint = 0x00200000; // the link itself, not its target
            private const uint FileReadAttributes = 0x0080;
            private const uint InvalidFileAttributes = 0xFFFFFFFF;
            private const uint FileAttributeReparsePoint = 0x0400;
            private const uint FsctlGetReparsePoint = 0x000900A8;
            private const uint DriveRemote = 4;
            private const uint SefDaclAutoInherit = 0x01;
            private const uint SefAvoidPrivilegeCheck = 0x08;

            [StructLayout(LayoutKind.Sequential)]
            private struct GenericMapping
            {
                public uint GenericRead;
                public uint GenericWrite;
                public uint GenericExecute;
                public uint GenericAll;
            }

            // FILE_GENERIC_READ, FILE_GENERIC_WRITE, FILE_GENERIC_EXECUTE, FILE_ALL_ACCESS.
            private static GenericMapping FileMapping => new GenericMapping { GenericRead = 0x120089, GenericWrite = 0x120116, GenericExecute = 0x1200a0, GenericAll = 0x1f01ff };

            [StructLayout(LayoutKind.Sequential)]
            private struct SecurityAttributes
            {
                public int Length;
                public IntPtr SecurityDescriptor;
                public int InheritHandle;
            }

            [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateFileW")]
            private static extern SafeFileHandle CreateFile(string name, uint access, uint share, ref SecurityAttributes attributes, uint disposition, uint flags, IntPtr template);

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool WriteFile(SafeFileHandle file, byte[] buffer, uint count, out uint written, IntPtr overlapped);

            [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "MoveFileExW")]
            private static extern bool MoveFileEx(string existing, string replacement, uint flags);

            [DllImport("kernel32.dll")]
            private static extern IntPtr GetCurrentProcess();

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool CloseHandle(IntPtr handle);

            [DllImport("kernel32.dll")]
            private static extern IntPtr LocalFree(IntPtr memory);

            [DllImport("advapi32.dll", SetLastError = true)]
            private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

            [DllImport("advapi32.dll", SetLastError = true)]
            private static extern bool GetTokenInformation(IntPtr token, int infoClass, IntPtr info, int length, out int returned);

            [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "ConvertSidToStringSidW")]
            private static extern bool ConvertSidToStringSid(IntPtr sid, out IntPtr text);

            [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW")]
            private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string sddl, uint revision, out IntPtr descriptor, IntPtr size);

            [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "ConvertSecurityDescriptorToStringSecurityDescriptorW")]
            private static extern bool ConvertSecurityDescriptorToStringSecurityDescriptor(IntPtr descriptor, uint revision, int info, out IntPtr text, out uint length);

            [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetNamedSecurityInfoW")]
            private static extern int GetNamedSecurityInfo(string name, int type, int info, out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);

            [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateFileW")]
            private static extern SafeFileHandle CreateFileDefaultSecurity(string name, uint access, uint share, IntPtr attributes, uint disposition, uint flags, IntPtr template);

            [DllImport("advapi32.dll", EntryPoint = "GetSecurityInfo")]
            private static extern int GetSecurityInfo(SafeFileHandle handle, int type, int info, out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);

            [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "ConvertStringSidToSidW")]
            private static extern bool ConvertStringSidToSid(string text, out IntPtr sid);

            [DllImport("advapi32.dll", SetLastError = true)]
            private static extern bool CreatePrivateObjectSecurityEx(IntPtr parentDescriptor, IntPtr creatorDescriptor, out IntPtr newDescriptor,
                IntPtr objectType, bool isContainerObject, uint autoInheritFlags, IntPtr token, ref GenericMapping genericMapping);

            [DllImport("advapi32.dll", SetLastError = true)]
            private static extern bool DestroyPrivateObjectSecurity(ref IntPtr descriptor);

            [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "GetFinalPathNameByHandleW")]
            private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint length, uint flags);

            [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "GetFileAttributesW")]
            private static extern uint GetFileAttributes(string name);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetDriveTypeW")]
            private static extern uint GetDriveType(string root);

            [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "QueryDosDeviceW")]
            private static extern uint QueryDosDevice(string device, StringBuilder target, uint length);

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool DeviceIoControl(SafeFileHandle device, uint code, IntPtr input, uint inputSize, [Out] byte[] output, uint outputSize, out uint returned, IntPtr overlapped);

            private static string s_userSid;

            /// <summary>The SID of the user this process runs as (S-1-5-21-…).</summary>
            internal static string CurrentUserSid()
            {
                var cached = s_userSid;
                if (cached != null) return cached;
                if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out var token)) throw new Win32Exception(Marshal.GetLastWin32Error());
                var buffer = IntPtr.Zero;
                try
                {
                    GetTokenInformation(token, TokenUserClass, IntPtr.Zero, 0, out var length);
                    if (length <= 0) throw new Win32Exception(Marshal.GetLastWin32Error());
                    buffer = Marshal.AllocHGlobal(length);
                    if (!GetTokenInformation(token, TokenUserClass, buffer, length, out _)) throw new Win32Exception(Marshal.GetLastWin32Error());
                    // TOKEN_USER starts with SID_AND_ATTRIBUTES, whose first field is the SID pointer.
                    if (!ConvertSidToStringSid(Marshal.ReadIntPtr(buffer), out var text)) throw new Win32Exception(Marshal.GetLastWin32Error());
                    try { return s_userSid = Marshal.PtrToStringUni(text); }
                    finally { LocalFree(text); }
                }
                finally
                {
                    if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
                    CloseHandle(token);
                }
            }

            /// <summary>The DACL of <paramref name="path"/> in SDDL.</summary>
            internal static string DaclSddl(string path)
            {
                var status = GetNamedSecurityInfo(path, FileObject, DaclSecurityInformation, out _, out _, out _, out _, out var descriptor);
                if (status != 0) throw new Win32Exception(status);
                try { return ToSddl(descriptor, DaclSecurityInformation); }
                finally { LocalFree(descriptor); }
            }

            /// <summary>The parts <paramref name="info"/> names of a descriptor, in SDDL. Does not free it.</summary>
            private static string ToSddl(IntPtr descriptor, int info)
            {
                if (!ConvertSecurityDescriptorToStringSecurityDescriptor(descriptor, SddlRevision1, info, out var text, out _))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                try { return Marshal.PtrToStringUni(text); }
                finally { LocalFree(text); }
            }

            /// <summary>
            /// The temp folder's owner and DACL (<paramref name="folderSddl"/>), the DACL a new file
            /// created in it by this process inherits (<paramref name="inheritedSddl"/>), and the
            /// folder's final path after every link (<paramref name="finalPath"/>, as
            /// GetFinalPathNameByHandle gives it), all read through one handle to the folder.
            /// Windows computes the inherited DACL the way it does for a real file (generic rights
            /// mapped, CREATOR OWNER replaced), but no file is created, so nobody can change one in
            /// between.
            /// </summary>
            internal static void FolderSecurity(string directory, out string folderSddl, out string inheritedSddl, out string finalPath)
            {
                using var folder = CreateFileDefaultSecurity(directory, ReadControl, FileShareAll, IntPtr.Zero, OpenExisting, FileFlagBackupSemantics, IntPtr.Zero);
                if (folder.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
                finalPath = FinalPath(folder);
                var status = GetSecurityInfo(folder, FileObject, OwnerSecurityInformation | DaclSecurityInformation, out _, out _, out _, out _, out var descriptor);
                if (status != 0) throw new Win32Exception(status);
                var token = IntPtr.Zero;
                try
                {
                    folderSddl = ToSddl(descriptor, OwnerSecurityInformation | DaclSecurityInformation);
                    if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out token)) throw new Win32Exception(Marshal.GetLastWin32Error());
                    var mapping = FileMapping;
                    if (!CreatePrivateObjectSecurityEx(descriptor, IntPtr.Zero, out var created, IntPtr.Zero, false,
                            SefDaclAutoInherit | SefAvoidPrivilegeCheck, token, ref mapping))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    try { inheritedSddl = ToSddl(created, DaclSecurityInformation); }
                    finally { DestroyPrivateObjectSecurity(ref created); }
                }
                finally
                {
                    LocalFree(descriptor);
                    if (token != IntPtr.Zero) CloseHandle(token);
                }
            }

            /// <summary>The DACL a new file in <paramref name="directory"/> inherits (see <see cref="FolderSecurity"/>).</summary>
            internal static string InheritedDacl(string directory)
            {
                FolderSecurity(directory, out _, out var inherited, out _);
                return inherited;
            }

            /// <summary>The final path of an open file or folder (FILE_NAME_NORMALIZED, VOLUME_NAME_DOS): links resolved, long names.</summary>
            private static string FinalPath(SafeFileHandle handle)
            {
                var buffer = new StringBuilder(512);
                var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
                if (length >= buffer.Capacity)
                {
                    buffer = new StringBuilder((int)length + 1);
                    length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
                }
                if (length == 0 || length >= buffer.Capacity) throw new Win32Exception(Marshal.GetLastWin32Error());
                return buffer.ToString(0, (int)length);
            }

            /// <summary>A SID or SDDL alias in the S-1-… form, resolved by Windows (LA, DU and the like included).</summary>
            internal static string CanonicalSid(string sid)
            {
                if (string.IsNullOrEmpty(sid) || !ConvertStringSidToSid(sid, out var binary)) return WellKnownSid(sid);
                try
                {
                    if (!ConvertSidToStringSid(binary, out var text)) return WellKnownSid(sid);
                    try { return Marshal.PtrToStringUni(text); }
                    finally { LocalFree(text); }
                }
                finally { LocalFree(binary); }
            }

            /// <summary>An SDDL DACL as Windows writes it back (aliases, rights), for comparisons.</summary>
            internal static string CanonicalSddl(string sddl)
            {
                if (!ConvertStringSecurityDescriptorToSecurityDescriptor(sddl, SddlRevision1, out var descriptor, IntPtr.Zero))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                try { return ToSddl(descriptor, DaclSecurityInformation); }
                finally { LocalFree(descriptor); }
            }

            /// <summary>
            /// Every link (junction, symbolic link, mount point) Windows passes through to open
            /// <paramref name="directory"/>, followed hop by hop (see <see cref="FollowLinks"/>),
            /// each with the owner of the link itself.
            /// </summary>
            internal static List<KeyValuePair<string, LinkInfo>> ReparsePoints(string directory) => FollowLinks(Path.GetFullPath(directory), ProbeLink, out _, PlainDrive);

            /// <summary>
            /// True when a drive letter names a device (\Device\HarddiskVolume3 and the like), false
            /// for a letter mapped to a folder (subst's \??\C:\…, or a raw \Device\…\folder target)
            /// or one that cannot be read.
            /// </summary>
            private static bool PlainDrive(string root)
            {
                var target = new StringBuilder(1024);
                return QueryDosDevice(root.Substring(0, 2), target, (uint)target.Capacity) != 0 &&
                       IsBareDevice(target.ToString());
            }

            /// <summary>Null when <paramref name="path"/> is not a link; otherwise its owner and target.</summary>
            private static LinkInfo ProbeLink(string path)
            {
                var name = path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path : @"\\?\" + path;
                var attributes = GetFileAttributes(name);
                if (attributes == InvalidFileAttributes) throw new Win32Exception(Marshal.GetLastWin32Error());
                if ((attributes & FileAttributeReparsePoint) == 0) return null;
                using var link = CreateFileDefaultSecurity(name, ReadControl | FileReadAttributes, FileShareAll, IntPtr.Zero, OpenExisting, FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
                if (link.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
                var data = new byte[16 * 1024]; // MAXIMUM_REPARSE_DATA_BUFFER_SIZE
                if (!DeviceIoControl(link, FsctlGetReparsePoint, IntPtr.Zero, 0, data, (uint)data.Length, out var returned, IntPtr.Zero))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                if (!ParseReparseBuffer(data, (int)returned, out var substitute, out var relative)) return null;
                // Owner and DACL of the link itself, through the same handle the target was read from.
                var status = GetSecurityInfo(link, FileObject, OwnerSecurityInformation | DaclSecurityInformation, out _, out _, out _, out _, out var descriptor);
                if (status != 0) throw new Win32Exception(status);
                try
                {
                    var sddl = ToSddl(descriptor, OwnerSecurityInformation | DaclSecurityInformation);
                    var dacl = SddlSection(sddl, 'D');
                    return new LinkInfo
                    {
                        Owner = CanonicalSid(SddlSection(sddl, 'O')),
                        Dacl = dacl == null ? null : "D:" + dacl,
                        Target = ResolveLinkTarget(path, substitute, relative),
                    };
                }
                finally { LocalFree(descriptor); }
            }

            /// <summary>The DACL of a folder, read through a handle (long paths included).</summary>
            private static string DirectoryDacl(string path)
            {
                using var folder = CreateFileDefaultSecurity(@"\\?\" + path, ReadControl, FileShareAll, IntPtr.Zero, OpenExisting, FileFlagBackupSemantics, IntPtr.Zero);
                if (folder.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
                var status = GetSecurityInfo(folder, FileObject, DaclSecurityInformation, out _, out _, out _, out _, out var descriptor);
                if (status != 0) throw new Win32Exception(status);
                try { return ToSddl(descriptor, DaclSecurityInformation); }
                finally { LocalFree(descriptor); }
            }

            /// <summary>
            /// The DACL for a port file in <paramref name="directory"/> (see <see cref="RestrictDacl"/>).
            /// The user alone, unless: the folder resolves to a local drive path; no link on the way
            /// to it, through the path as written or as resolved and each link's target followed hop
            /// by hop, was made by another account; and the folder and the parent of its resolved
            /// path pass <see cref="FolderIsTrustworthy"/>.
            /// </summary>
            internal static string PortFileDacl(string directory)
            {
                var user = CurrentUserSid();
                try
                {
                    var full = Path.GetFullPath(directory);
                    if (full.Length > Path.GetPathRoot(full).Length) full = full.TrimEnd('\\', '/');
                    FolderSecurity(full, out var folder, out var inherited, out var finalPath);
                    var resolved = DosPath(finalPath);
                    if (resolved != null && GetDriveType(resolved.Substring(0, 3)) != DriveRemote &&
                        UntrustedReparsePoint(FollowLinks(full, ProbeLink, out _, PlainDrive), user, CanonicalSid) == null &&
                        UntrustedReparsePoint(FollowLinks(resolved, ProbeLink, out _, PlainDrive), user, CanonicalSid) == null)
                    {
                        // The parent that can rename the folder is the one of the folder the file lands in.
                        var parent = Path.GetDirectoryName(resolved);
                        var parentDacl = string.IsNullOrEmpty(parent) ? null : DirectoryDacl(parent);
                        if (FolderIsTrustworthy(folder, user, CanonicalSid, parentDacl)) return RestrictDacl(inherited, user, CanonicalSid);
                    }
                }
                catch (Exception) { }
                // The folder cannot be read, resolved or trusted: grant the current user alone.
                return $"D:P(A;;FA;;;{user})";
            }

            internal static void CreateRestricted(string path, byte[] bytes)
            {
                if (!ConvertStringSecurityDescriptorToSecurityDescriptor(PortFileDacl(Path.GetDirectoryName(path) ?? "."), SddlRevision1, out var descriptor, IntPtr.Zero))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                try
                {
                    var attributes = new SecurityAttributes
                    {
                        Length = Marshal.SizeOf(typeof(SecurityAttributes)),
                        SecurityDescriptor = descriptor,
                        InheritHandle = 0
                    };
                    using var file = CreateFile(path, GenericWrite, 0, ref attributes, CreateNew, FileAttributeNormal, IntPtr.Zero);
                    if (file.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
                    if (!WriteFile(file, bytes, (uint)bytes.Length, out var written, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error());
                    if (written != bytes.Length) throw new IOException($"Wrote {written} of {bytes.Length} bytes to {path}.");
                }
                finally { LocalFree(descriptor); }
            }

            internal static void Replace(string temp, string path)
            {
                // The renamed file keeps its own DACL. A scanner that briefly holds the
                // target without delete sharing makes the rename fail, so retry a little.
                for (var attempt = 1; ; attempt++)
                {
                    if (MoveFileEx(temp, path, MoveFileReplaceExisting)) return;
                    var error = Marshal.GetLastWin32Error();
                    if (attempt >= 3) throw new Win32Exception(error);
                    Thread.Sleep(25);
                }
            }
        }

        private static class Posix
        {
            private const int Interrupted = 4; // EINTR, the same on Linux and macOS
            private const int OwnerReadWrite = 0x180; // 0600

            private static bool IsMac => RuntimeInformation.IsOSPlatform(OSPlatform.OSX);

            internal static void CreateRestricted(string path, byte[] bytes)
            {
                var fd = IsMac ? Mac.creat(path, OwnerReadWrite) : Linux.creat(path, OwnerReadWrite);
                if (fd < 0) throw Failure("creat", path);
                var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
                try
                {
                    var offset = 0;
                    while (offset < bytes.Length)
                    {
                        var address = IntPtr.Add(pinned.AddrOfPinnedObject(), offset);
                        var count = new IntPtr(bytes.Length - offset);
                        var written = (IsMac ? Mac.write(fd, address, count) : Linux.write(fd, address, count)).ToInt64();
                        if (written < 0)
                        {
                            if (Marshal.GetLastWin32Error() == Interrupted) continue;
                            throw Failure("write", path);
                        }
                        offset += (int)written;
                    }
                }
                finally
                {
                    pinned.Free();
                    if (IsMac) Mac.close(fd); else Linux.close(fd);
                }
            }

            internal static void Replace(string temp, string path)
            {
                if ((IsMac ? Mac.rename(temp, path) : Linux.rename(temp, path)) != 0) throw Failure("rename", path);
            }

            private static IOException Failure(string call, string path) =>
                new IOException($"{call} failed for {path} (errno {Marshal.GetLastWin32Error()}).");

            private static class Linux
            {
                private const string Libc = "libc.so.6";
                [DllImport(Libc, SetLastError = true)] internal static extern int creat(string path, int mode);
                [DllImport(Libc, SetLastError = true)] internal static extern IntPtr write(int fd, IntPtr buffer, IntPtr count);
                [DllImport(Libc, SetLastError = true)] internal static extern int close(int fd);
                [DllImport(Libc, SetLastError = true)] internal static extern int rename(string from, string to);
            }

            private static class Mac
            {
                private const string Libc = "/usr/lib/libSystem.B.dylib";
                [DllImport(Libc, SetLastError = true)] internal static extern int creat(string path, int mode);
                [DllImport(Libc, SetLastError = true)] internal static extern IntPtr write(int fd, IntPtr buffer, IntPtr count);
                [DllImport(Libc, SetLastError = true)] internal static extern int close(int fd);
                [DllImport(Libc, SetLastError = true)] internal static extern int rename(string from, string to);
            }
        }
    }
}

#endif
