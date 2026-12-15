// PortFileWriterTests — the discovery file carries the session token. On
// Windows it keeps the entries the temp folder passes on, minus broad groups,
// so sandbox accounts that were given the temp folder still read it, unless
// the folder lets others reshape those entries; on macOS and Linux it is mode
// 0600. It is replaced in one rename. The handshake log
// names token fingerprints, never token characters.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

using NUnit.Framework;

namespace UnityMCP.Tests
{
    public class PortFileWriterTests
    {
        private const string User = "S-1-5-21-111-222-333-1001";
        private const string Sandbox = "S-1-5-21-111-222-333-1005";
        private string _dir;

        [SetUp]
        public void SetUp()
        {
            _dir = Path.Combine(ResolvedTempPath(), "unity-mcp-portfile-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        }

        /// <summary>
        /// The temp folder after links (on Windows), so that the links a test makes are the
        /// first ones on their path even where the temp path itself goes through one.
        /// </summary>
        private static string ResolvedTempPath()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return Path.GetTempPath();
            try
            {
                PortFileWriter.Windows.FolderSecurity(Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar), out _, out _, out var final);
                return PortFileWriter.DosPath(final) ?? Path.GetTempPath();
            }
            catch (Exception) { return Path.GetTempPath(); }
        }

        [TearDown]
        public void TearDown()
        {
            try { Directory.Delete(_dir, true); } catch { }
        }

        [Test]
        public void RestrictDaclKeepsSandboxAndAdministrativeEntries()
        {
            // A per-user TEMP that Codex's sandbox setup has extended.
            var inherited = "D:AI(A;ID;0x1301bf;;;S-1-5-21-444-555-666-1029)" +
                $"(A;ID;0x1301bf;;;{Sandbox})(A;ID;FA;;;SY)(A;ID;FA;;;BA)(A;ID;FA;;;{User})";
            Assert.AreEqual("D:P(A;;0x1301bf;;;S-1-5-21-444-555-666-1029)" +
                $"(A;;0x1301bf;;;{Sandbox})(A;;FA;;;SY)(A;;FA;;;BA)(A;;FA;;;{User})",
                PortFileWriter.RestrictDacl(inherited, User));
        }

        [Test]
        public void RestrictDaclDropsBroadGroupsAndGrantsTheUser()
        {
            // A redirected TEMP such as C:\Temp, open to every local account.
            var inherited = "D:AI(A;ID;FA;;;BA)(A;ID;0x1200a9;;;BU)(A;ID;0x1301bf;;;AU)(A;ID;FR;;;WD)" +
                "(A;ID;0x1200a9;;;S-1-5-21-111-222-333-513)(A;ID;0x1301bf;;;S-1-5-11)(A;ID;0x1200a9;;;IU)(A;ID;FA;;;SY)";
            Assert.AreEqual($"D:P(A;;FA;;;BA)(A;;FA;;;SY)(A;;FA;;;{User})", PortFileWriter.RestrictDacl(inherited, User));
            Assert.AreEqual($"D:P(A;;FA;;;{User})", PortFileWriter.RestrictDacl("D:NO_ACCESS_CONTROL", User), "a null DACL grants the user alone");
        }

        [Test]
        public void RestrictDaclKeepsDenyEntriesFirstAndParsesConditionalEntries()
        {
            var inherited = "D:AI(A;ID;FA;;;SY)(D;ID;FA;;;S-1-5-21-111-222-333-1006)(XA;ID;FX;;;WD;(@User.Project Any_of {1}))" +
                $"(A;ID;0x1200a9;;;{User})(D;ID;0x10000;;;WD)";
            Assert.AreEqual($"D:P(D;;FA;;;S-1-5-21-111-222-333-1006)(D;;0x10000;;;WD)(A;;FA;;;SY)(A;;0x1200a9;;;{User})(A;;FA;;;{User})",
                PortFileWriter.RestrictDacl(inherited, User));
        }

        [TestCase("(A;;FA;;;S-1-5-21-111-222-333-1006)", TestName = "an entry that is not inherited")]
        [TestCase("(A;ID;FA;;;AU)", TestName = "Authenticated Users with full control")]
        [TestCase("(A;ID;0x1301bf;;;BU)(A;ID;0x40000;;;WD)", TestName = "Everyone with WRITE_DAC")]
        [TestCase("(A;ID;WO;;;S-1-5-21-111-222-333-513)", TestName = "Domain Users with WRITE_OWNER")]
        public void RestrictDaclGrantsTheUserAloneWhenTheProbeCannotBeTrusted(string entries)
        {
            // Someone who may change the probe's permissions could have added an entry for
            // an account of their own, which would not look broad.
            var inherited = $"D:AI(A;ID;FA;;;SY)(A;ID;0x1301bf;;;{Sandbox}){entries}(A;ID;FA;;;{User})";
            Assert.AreEqual($"D:P(A;;FA;;;{User})", PortFileWriter.RestrictDacl(inherited, User));
        }

        [Test]
        public void RestrictDaclRecognizesTheUserUnderAnSddlAlias()
        {
            // Under SYSTEM (a service, a CI agent) SDDL names the user SY.
            Assert.AreEqual("D:P(A;;FA;;;SY)(A;;FA;;;BA)", PortFileWriter.RestrictDacl("D:AI(A;ID;FA;;;SY)(A;ID;FA;;;BA)", "S-1-5-18"));
            Assert.AreEqual("D:P(A;;FA;;;LS)(A;;FA;;;S-1-5-19)", PortFileWriter.RestrictDacl("D:AI(A;ID;FA;;;LS)(A;ID;FA;;;S-1-5-19)", "s-1-5-19"));
            Assert.AreEqual("D:P(A;;FA;;;BA)(A;;FA;;;S-1-5-20)", PortFileWriter.RestrictDacl("D:AI(A;ID;FA;;;BA)", "S-1-5-20"));
        }

        [TestCase("WD")]
        [TestCase("S-1-5-32-545")]
        [TestCase("S-1-5-21-1-2-3-513")]
        [TestCase("S-1-5-21-1-2-3-501")]
        public void BroadPrincipalsAreRecognized(string sid) => Assert.IsTrue(PortFileWriter.IsBroadPrincipal(sid));

        [TestCase("SY")]
        [TestCase("BA")]
        [TestCase("S-1-5-21-1-2-3-1001")]
        [TestCase("S-1-5-21-1-2-3-5130")]
        public void NarrowPrincipalsAreKept(string sid) => Assert.IsFalse(PortFileWriter.IsBroadPrincipal(sid));

        [Test]
        public void WritesContentWithTheRestrictedAccessAndLeavesNoTempFile()
        {
            var path = Path.Combine(_dir, "unity-mcp.0123abcd.port");
            PortFileWriter.Write(path, "{\"port\":52719,\"token\":\"first\"}");
            Assert.AreEqual("{\"port\":52719,\"token\":\"first\"}", File.ReadAllText(path));
            AssertRestricted(path);
            CollectionAssert.AreEqual(new[] { path }, Directory.GetFiles(_dir));
        }

        [Test]
        public void ReplacesAnExistingFileWrittenWithDefaultPermissions()
        {
            var path = Path.Combine(_dir, "unity-mcp.0123abcd.port");
            File.WriteAllText(path, "{\"port\":1,\"token\":\"older and longer content\"}");
            PortFileWriter.Write(path, "{\"port\":2}");
            Assert.AreEqual("{\"port\":2}", File.ReadAllText(path));
            AssertRestricted(path);
            CollectionAssert.AreEqual(new[] { path }, Directory.GetFiles(_dir));
        }

        [Test]
        public void OnWindowsAFolderOpenToEveryoneLosesItsBroadEntries()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) Assert.Ignore("Windows access lists only.");
            var user = PortFileWriter.Windows.CurrentUserSid();
            SetFolderDacl(_dir, $"D:P(A;OICI;FA;;;{user})(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)(A;OICI;0x1200a9;;;WD)(A;OICI;0x1301bf;;;{Sandbox})");
            var path = Path.Combine(_dir, "unity-mcp.0123abcd.port");
            PortFileWriter.Write(path, "{\"port\":3}");
            Assert.AreEqual(PortFileWriter.Windows.CanonicalSddl($"D:P(A;;FA;;;{user})(A;;FA;;;BA)(A;;0x1301bf;;;{Sandbox})"), PortFileWriter.Windows.DaclSddl(path));
            Assert.AreEqual("{\"port\":3}", File.ReadAllText(path));
            CollectionAssert.AreEqual(new[] { path }, Directory.GetFiles(_dir), "the probe file is gone");
        }

        [Test]
        public void OnWindowsTheComputedEntriesMatchARealNewFileAndNoFileIsCreated()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) Assert.Ignore("Windows access lists only.");
            var user = PortFileWriter.Windows.CurrentUserSid();
            SetFolderDacl(_dir, $"D:P(A;OICI;FA;;;{user})(A;OICI;0x1301bf;;;{Sandbox})(A;OICI;GA;;;CO)");
            PortFileWriter.Windows.FolderSecurity(_dir, out var folder, out var inherited, out var final);
            StringAssert.EndsWith(Path.GetFileName(_dir), PortFileWriter.DosPath(final), "the final path of the folder itself");
            Assert.IsEmpty(Directory.GetFiles(_dir), "nothing is created to compute the entries");
            Assert.IsTrue(PortFileWriter.FolderIsTrustworthy(folder, user, PortFileWriter.Windows.CanonicalSid), folder);
            StringAssert.Contains($"(A;ID;0x1301bf;;;{Sandbox})", inherited);

            var real = Path.Combine(_dir, "real.txt");
            File.WriteAllText(real, "x");
            // The entries only: the result may be marked auto-inherited (AI) when the real file is not,
            // and the port file's DACL is rebuilt from the entries as a protected one anyway.
            Assert.AreEqual(Entries(PortFileWriter.Windows.DaclSddl(real)), Entries(inherited), "the same entries Windows gives a real new file (CREATOR OWNER resolved)");
            Assert.AreEqual("S-1-5-18", PortFileWriter.Windows.CanonicalSid("SY"));
            Assert.AreEqual(user, PortFileWriter.Windows.CanonicalSid(user));
        }

        [Test]
        public void OnWindowsAFolderWhosePermissionsEveryoneMayChangeGrantsTheUserAlone()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) Assert.Ignore("Windows access lists only.");
            var user = PortFileWriter.Windows.CurrentUserSid();
            SetFolderDacl(_dir, $"D:P(A;OICI;FA;;;{user})(A;OICI;0x1301bf;;;{Sandbox})(A;;0x40000;;;WD)");
            Assert.AreEqual($"D:P(A;;FA;;;{user})", PortFileWriter.Windows.PortFileDacl(_dir));
            var path = Path.Combine(_dir, "unity-mcp.0123abcd.port");
            PortFileWriter.Write(path, "{\"port\":4}");
            Assert.AreEqual(PortFileWriter.Windows.CanonicalSddl($"D:P(A;;FA;;;{user})"), PortFileWriter.Windows.DaclSddl(path));
        }

        private static string Entries(string dacl) => dacl.IndexOf('(') < 0 ? "" : dacl.Substring(dacl.IndexOf('('));

        private const string TempFolder = "O:S-1-5-21-111-222-333-1001D:PAI(A;OICI;0x1301bf;;;S-1-5-21-444-555-666-1029)" +
            "(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FA;;;S-1-5-21-111-222-333-1001)";

        [Test]
        public void ATypicalPerUserTempFolderIsTrusted()
        {
            Assert.IsTrue(PortFileWriter.FolderIsTrustworthy(TempFolder, User));
            Assert.IsTrue(PortFileWriter.FolderIsTrustworthy(TempFolder.Replace("O:S-1-5-21-111-222-333-1001", "O:BA"), User), "owned by Administrators");
            Assert.IsTrue(PortFileWriter.FolderIsTrustworthy("O:SYG:SYD:PAI(A;OICI;0x1200a9;;;BU)(A;CIIO;FA;;;BU)(A;OICI;FA;;;BA)", User),
                "a shared temp folder: Users may read, and get full control only of the subfolders they create");
            Assert.AreEqual("SY", PortFileWriter.SddlSection("O:SYG:BAD:P(A;;FA;;;SY)", 'O'));
            Assert.AreEqual("BA", PortFileWriter.SddlSection("O:SYG:BAD:P(A;;FA;;;SY)", 'G'));
            Assert.AreEqual("P(A;;FA;;;SY)", PortFileWriter.SddlSection("O:SYG:BAD:P(A;;FA;;;SY)", 'D'));
            Assert.IsNull(PortFileWriter.SddlSection("O:SYG:BAD:P(A;;FA;;;SY)", 'S'));
        }

        [TestCase("O:S-1-5-21-111-222-333-1006D:PAI(A;OICI;FA;;;S-1-5-21-111-222-333-1001)", TestName = "owned by another account")]
        [TestCase("O:SYD:NO_ACCESS_CONTROL", TestName = "a null DACL")]
        [TestCase("O:SYD:PAI(A;OICI;FA;;;SY)(A;;0x40000;;;WD)", TestName = "Everyone may change the folder's permissions")]
        [TestCase("O:SYD:PAI(A;OICI;FA;;;SY)(A;OIIO;FA;;;AU)", TestName = "Authenticated Users get full control of new files")]
        [TestCase("O:SYD:PAI(A;OICI;FA;;;SY)(A;CI;WO;;;S-1-5-21-111-222-333-513)", TestName = "Domain Users may take ownership")]
        [TestCase("O:BAG:SYD:AI(A;OICIID;FA;;;BA)(A;OICIID;FA;;;SY)(A;OICIID;0x1200a9;;;BU)(A;ID;0x1301bf;;;AU)(A;OICIIOID;SDGXGWGR;;;AU)",
            TestName = "a shared C-colon-Temp: Authenticated Users may delete, and so rename, the folder")]
        [TestCase("O:SYD:PAI(A;OICI;FA;;;SY)(A;;SD;;;WD)", TestName = "Everyone may delete the folder")]
        public void AFolderOthersCanReshapeIsNotTrusted(string folder) => Assert.IsFalse(PortFileWriter.FolderIsTrustworthy(folder, User));

        private const string DriveRoot = "D:PAI(A;;LC;;;AU)(A;OICIIO;SDGXGWGR;;;AU)(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)";

        [Test]
        public void AParentThatLetsOthersDeleteItsChildrenIsNotTrusted()
        {
            Assert.IsTrue(PortFileWriter.FolderIsTrustworthy(TempFolder, User, null, DriveRoot), "a drive root: Authenticated Users may add folders, not delete them");
            Assert.IsTrue(PortFileWriter.FolderIsTrustworthy(TempFolder, User, null, "D:(A;OICI;0x1301bf;;;BU)"), "modify without delete-child");
            Assert.IsTrue(PortFileWriter.FolderIsTrustworthy(TempFolder, User, null, "D:(A;CIIO;FA;;;BU)"), "full control of subfolders only, not of the parent itself");
            Assert.IsFalse(PortFileWriter.FolderIsTrustworthy(TempFolder, User, null, "D:PAI(A;OICI;FA;;;SY)(A;;DT;;;AU)"));
            Assert.IsFalse(PortFileWriter.FolderIsTrustworthy(TempFolder, User, null, "D:(A;;0x40;;;WD)"));
            Assert.IsFalse(PortFileWriter.FolderIsTrustworthy(TempFolder, User, null, "D:(A;OICI;FA;;;BU)"));
            Assert.IsFalse(PortFileWriter.FolderIsTrustworthy(TempFolder, User, null, "D:NO_ACCESS_CONTROL"));
        }

        private const string ProfileLink = "D:AI(A;ID;FA;;;S-1-5-21-111-222-333-1001)(A;ID;FA;;;SY)(A;ID;FA;;;BA)";

        private static KeyValuePair<string, PortFileWriter.LinkInfo> Link(string path, string owner, string dacl = ProfileLink) =>
            new KeyValuePair<string, PortFileWriter.LinkInfo>(path, new PortFileWriter.LinkInfo { Owner = owner, Dacl = dacl });

        [Test]
        public void AReparsePointAnotherAccountMadeOnThePathIsNotTrusted()
        {
            var trusted = new[] { Link(@"C:\Users\someone\Temp", User), Link(@"D:\Mounted", "BA"), Link(@"E:\Linked", "S-1-5-18") };
            Assert.IsNull(PortFileWriter.UntrustedReparsePoint(trusted, User));
            Assert.IsNull(PortFileWriter.UntrustedReparsePoint(new KeyValuePair<string, PortFileWriter.LinkInfo>[0], User));
            Assert.AreEqual(@"C:\Temp", PortFileWriter.UntrustedReparsePoint(new[] { trusted[0], Link(@"C:\Temp", "S-1-5-21-111-222-333-1006") }, User));
        }

        [TestCase("D:AI(A;ID;0x1301bf;;;AU)(A;OICIID;FA;;;SY)", TestName = "a junction under C-colon: Authenticated Users may modify it")]
        [TestCase("D:(A;;0x100;;;WD)", TestName = "Everyone may write its attributes, which repoints it")]
        [TestCase("D:(A;;DC;;;BU)", TestName = "Users may write its data, which repoints it")]
        [TestCase("D:(A;;GW;;;AU)", TestName = "generic write for Authenticated Users")]
        [TestCase("D:(A;;FW;;;AU)", TestName = "file generic write for Authenticated Users")]
        [TestCase("D:(A;;SD;;;AU)", TestName = "Authenticated Users may delete it")]
        [TestCase("D:(A;;WD;;;AU)", TestName = "Authenticated Users may change its permissions")]
        [TestCase("D:NO_ACCESS_CONTROL", TestName = "a null DACL")]
        public void ALinkOthersMayRepointOrReplaceIsNotTrusted(string dacl)
        {
            Assert.IsFalse(PortFileWriter.LinkIsTrustworthy(new PortFileWriter.LinkInfo { Owner = User, Dacl = dacl }, User));
            Assert.AreEqual(@"C:\T", PortFileWriter.UntrustedReparsePoint(new[] { Link(@"C:\T", User, dacl) }, User));
        }

        [Test]
        public void ALinkOnlyItsOwnerAndAdministratorsMayChangeIsTrusted()
        {
            Assert.IsTrue(PortFileWriter.LinkIsTrustworthy(new PortFileWriter.LinkInfo { Owner = User, Dacl = ProfileLink }, User));
            Assert.IsTrue(PortFileWriter.LinkIsTrustworthy(new PortFileWriter.LinkInfo { Owner = User, Dacl = "D:AI(A;ID;0x1200a9;;;BU)(A;OICIIOID;GA;;;AU)(A;ID;FA;;;BA)" }, User),
                "Users may read it; an entry that only passes on to children does not apply to the link");
            Assert.IsTrue(PortFileWriter.LinkIsTrustworthy(new PortFileWriter.LinkInfo { Owner = User, Dacl = $"D:(A;;0x1301bf;;;{Sandbox})" }, User), "a sandbox account named on purpose");
            Assert.IsFalse(PortFileWriter.LinkIsTrustworthy(new PortFileWriter.LinkInfo { Owner = User, Dacl = null }, User), "a DACL that was not read");
            Assert.IsFalse(PortFileWriter.LinkIsTrustworthy(new PortFileWriter.LinkInfo { Owner = "S-1-5-21-111-222-333-1006", Dacl = ProfileLink }, User));
        }

        [Test]
        public void OnWindowsAFolderWhoseParentLetsEveryoneDeleteItsChildrenGrantsTheUserAlone()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) Assert.Ignore("Windows access lists only.");
            var user = PortFileWriter.Windows.CurrentUserSid();
            var parentDacl = $"D:P(A;OICI;FA;;;{user})(A;OICI;0x1301bf;;;{Sandbox})";
            SetFolderDacl(_dir, parentDacl);
            var temp = Path.Combine(_dir, "temp");
            Directory.CreateDirectory(temp);
            StringAssert.Contains(Sandbox, PortFileWriter.Windows.PortFileDacl(temp), "a parent nobody else may change keeps the sandbox entry");
            SetFolderDacl(_dir, parentDacl + "(A;;DT;;;AU)");
            Assert.AreEqual($"D:P(A;;FA;;;{user})", PortFileWriter.Windows.PortFileDacl(temp));
            SetFolderDacl(_dir, parentDacl);
            SetFolderDacl(temp, $"D:P(A;OICI;FA;;;{user})(A;OICI;0x1301bf;;;{Sandbox})(A;;SD;;;AU)");
            Assert.AreEqual($"D:P(A;;FA;;;{user})", PortFileWriter.Windows.PortFileDacl(temp), "Authenticated Users may delete the folder itself");
        }

        [Test]
        public void OnWindowsAJunctionTheUserMadeIsFollowedAndItsOwnerChecked()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) Assert.Ignore("Windows junctions only.");
            var user = PortFileWriter.Windows.CurrentUserSid();
            var target = Path.Combine(_dir, "target");
            var link = Path.Combine(_dir, "link");
            Directory.CreateDirectory(target);
            SetFolderDacl(target, $"D:P(A;OICI;FA;;;{user})(A;OICI;0x1301bf;;;{Sandbox})");
            Junction(link, target);
            try
            {
                var points = PortFileWriter.Windows.ReparsePoints(link);
                RequireOwnLinksFirst(points, link);
                var own = points[0].Value;
                Assert.IsTrue(PortFileWriter.IsTrustedOwner(own.Owner, user, PortFileWriter.Windows.CanonicalSid),
                    $"a junction is owned by the account that made it (or Administrators when elevated): {own.Owner}");
                Assert.IsTrue(PortFileWriter.LinkIsTrustworthy(own, user, PortFileWriter.Windows.CanonicalSid), own.Dacl);
                StringAssert.Contains(Sandbox, PortFileWriter.Windows.PortFileDacl(link), "the user's own junction keeps the sandbox entry");
            }
            finally
            {
                Directory.Delete(link);
            }
        }

        [Test]
        public void OnWindowsAJunctionToAFolderWhoseParentLetsEveryoneDeleteItsChildrenGrantsTheUserAlone()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) Assert.Ignore("Windows junctions only.");
            var user = PortFileWriter.Windows.CurrentUserSid();
            var parentDacl = $"D:P(A;OICI;FA;;;{user})(A;OICI;0x1301bf;;;{Sandbox})";
            var shared = Path.Combine(_dir, "R");
            Directory.CreateDirectory(shared);
            SetFolderDacl(shared, parentDacl);
            var real = Path.Combine(shared, "Temp");
            Directory.CreateDirectory(real);
            var home = Path.Combine(_dir, "home");
            Directory.CreateDirectory(home);
            var link = Path.Combine(home, "Temp");
            Junction(link, real);
            try
            {
                RequireOwnLinksFirst(PortFileWriter.Windows.ReparsePoints(link), link);
                PortFileWriter.Windows.FolderSecurity(link, out _, out _, out var final);
                StringAssert.EndsWith(Path.Combine("R", "Temp"), PortFileWriter.DosPath(final), "the file lands in the junction's target");
                StringAssert.Contains(Sandbox, PortFileWriter.Windows.PortFileDacl(link));
                // The link's own parent (home) is fine; the target's parent lets Everyone rename the target.
                SetFolderDacl(shared, parentDacl + "(A;;DT;;;WD)");
                Assert.AreEqual($"D:P(A;;FA;;;{user})", PortFileWriter.Windows.PortFileDacl(link));
            }
            finally
            {
                Directory.Delete(link);
            }
        }

        [Test]
        public void OnWindowsAChainOfJunctionsIsFollowedHopByHop()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) Assert.Ignore("Windows junctions only.");
            var user = PortFileWriter.Windows.CurrentUserSid();
            var real = Path.Combine(_dir, "real");
            Directory.CreateDirectory(real);
            SetFolderDacl(real, $"D:P(A;OICI;FA;;;{user})(A;OICI;0x1301bf;;;{Sandbox})");
            Directory.CreateDirectory(Path.Combine(_dir, "mid"));
            Directory.CreateDirectory(Path.Combine(_dir, "home"));
            var second = Path.Combine(_dir, "mid", "Temp");
            var first = Path.Combine(_dir, "home", "Temp");
            Junction(second, real);
            try
            {
                Junction(first, second);
                try
                {
                    var points = PortFileWriter.Windows.ReparsePoints(first);
                    RequireOwnLinksFirst(points, first);
                    Assert.IsTrue(points.Exists(point => point.Key == second), "the second hop is reached only through the first one's target: " + Describe(points));
                    PortFileWriter.Windows.FolderSecurity(first, out _, out _, out var final);
                    StringAssert.EndsWith(Path.DirectorySeparatorChar + "real", PortFileWriter.DosPath(final));
                    StringAssert.Contains(Sandbox, PortFileWriter.Windows.PortFileDacl(first), "links the user made, to a protected folder, keep the sandbox entry");
                }
                finally { Directory.Delete(first); }
            }
            finally { Directory.Delete(second); }
        }

        [Test]
        public void OnWindowsAJunctionAuthenticatedUsersMayModifyGrantsTheUserAlone()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) Assert.Ignore("Windows junctions only.");
            var user = PortFileWriter.Windows.CurrentUserSid();
            var real = Path.Combine(_dir, "real");
            Directory.CreateDirectory(real);
            SetFolderDacl(real, $"D:P(A;OICI;FA;;;{user})(A;OICI;0x1301bf;;;{Sandbox})");
            // Like C:\ for a folder made directly in it: a new junction inherits Modify for Authenticated Users.
            var open = Path.Combine(_dir, "open");
            Directory.CreateDirectory(open);
            SetFolderDacl(open, $"D:P(A;OICI;FA;;;{user})(A;CI;0x1301bf;;;AU)");
            var link = Path.Combine(open, "T");
            Junction(link, real);
            try
            {
                var points = PortFileWriter.Windows.ReparsePoints(link);
                RequireOwnLinksFirst(points, link);
                Assert.IsTrue(PortFileWriter.IsTrustedOwner(points[0].Value.Owner, user, PortFileWriter.Windows.CanonicalSid), "the user's own junction");
                Assert.IsFalse(PortFileWriter.LinkIsTrustworthy(points[0].Value, user, PortFileWriter.Windows.CanonicalSid), points[0].Value.Dacl);
                Assert.AreEqual($"D:P(A;;FA;;;{user})", PortFileWriter.Windows.PortFileDacl(link), "any authenticated account could repoint it");
            }
            finally
            {
                Directory.Delete(link);
            }
        }

        private static LinkInfoTable Links(params (string path, string owner, string target)[] links)
        {
            var table = new LinkInfoTable();
            foreach (var (path, owner, target) in links) table[path] = new PortFileWriter.LinkInfo { Owner = owner, Dacl = ProfileLink, Target = target };
            return table;
        }

        private sealed class LinkInfoTable : Dictionary<string, PortFileWriter.LinkInfo>
        {
            public PortFileWriter.LinkInfo Probe(string path) => TryGetValue(path, out var link) ? link : null;
        }

        [Test]
        public void FollowLinksReportsALinkReachedThroughAnotherLinksTarget()
        {
            const string other = "S-1-5-21-111-222-333-1006";
            // home\Temp is the user's junction to R\Temp, which another account replaced with a junction to its own folder.
            var links = Links((@"C:\home\Temp", User, @"C:\R\Temp"), (@"C:\R\Temp", other, @"C:\Users\other"));
            var walked = PortFileWriter.FollowLinks(@"C:\home\Temp\sub", links.Probe, out var end);
            CollectionAssert.AreEqual(new[] { @"C:\home\Temp", @"C:\R\Temp" }, walked.ConvertAll(link => link.Key));
            Assert.AreEqual(@"C:\Users\other\sub", end);
            Assert.AreEqual(@"C:\R\Temp", PortFileWriter.UntrustedReparsePoint(walked, User));
            // The resolved path alone shows no link at all.
            Assert.IsEmpty(PortFileWriter.FollowLinks(end, links.Probe, out _));
        }

        [Test]
        public void FollowLinksResolvesRelativeLinksAndRefusesLoopsAndRemoteTargets()
        {
            var relative = Links((@"C:\a\link", User, PortFileWriter.ResolveLinkTarget(@"C:\a\link", @"..\b", true)));
            PortFileWriter.FollowLinks(@"C:\a\link\c", relative.Probe, out var end);
            Assert.AreEqual(@"C:\b\c", end);
            Assert.Throws<IOException>(() => PortFileWriter.FollowLinks(@"C:\loop", Links((@"C:\loop", User, @"C:\loop")).Probe, out _));
            Assert.Throws<IOException>(() => PortFileWriter.FollowLinks(@"C:\remote\x", Links((@"C:\remote", User, null)).Probe, out _));
            Assert.Throws<IOException>(() => PortFileWriter.FollowLinks(@"\\server\share\Temp", Links().Probe, out _));
        }

        [Test]
        public void ADriveLetterMappedToAFolderIsRefusedWhereverTheWalkMeetsIt()
        {
            Func<string, bool> plain = root => root != @"S:\"; // S: stands for a subst drive
            Assert.Throws<IOException>(() => PortFileWriter.FollowLinks(@"S:\Temp", Links().Probe, out _, plain), "the temp path is on it");
            var throughLink = Links((@"C:\home\Temp", User, @"S:\Temp"));
            Assert.Throws<IOException>(() => PortFileWriter.FollowLinks(@"C:\home\Temp", throughLink.Probe, out _, plain), "a link's target is on it");
            PortFileWriter.FollowLinks(@"C:\home\Temp", Links((@"C:\home\Temp", User, @"D:\Temp")).Probe, out var end, plain);
            Assert.AreEqual(@"D:\Temp", end, "volumes are walked as before");
            PortFileWriter.FollowLinks(@"S:\Temp", Links().Probe, out _); // without the check (unit tests of the walk alone)

            Assert.IsTrue(PortFileWriter.IsBareDevice(@"\Device\HarddiskVolume3"), "a volume");
            Assert.IsTrue(PortFileWriter.IsBareDevice(@"\Device\Ramdisk"), "a RAM disk");
            Assert.IsFalse(PortFileWriter.IsBareDevice(@"\??\C:\Work\tmp"), "subst");
            Assert.IsFalse(PortFileWriter.IsBareDevice(@"\Device\HarddiskVolume3\Work\tmp"), "a raw target into a folder");
            Assert.IsFalse(PortFileWriter.IsBareDevice(@"\Device\"), "no device name");
            Assert.IsFalse(PortFileWriter.IsBareDevice(null));
        }

        [Test]
        public void LinkTargetsAndFinalPathsAreReadAsLocalDrivePaths()
        {
            Assert.AreEqual(@"C:\b\c", PortFileWriter.ResolveLinkTarget(@"C:\a\link", @"\??\C:\b\c", false));
            Assert.AreEqual(@"D:\", PortFileWriter.ResolveLinkTarget(@"C:\a\link", @"\??\D:", false));
            Assert.AreEqual(@"\\?\Volume{01234567-89ab-cdef-0123-456789abcdef}\", PortFileWriter.ResolveLinkTarget(@"C:\mnt", @"\??\Volume{01234567-89ab-cdef-0123-456789abcdef}\", false));
            Assert.IsNull(PortFileWriter.ResolveLinkTarget(@"C:\a\link", @"\??\UNC\server\share", false), "a remote target");
            Assert.IsNull(PortFileWriter.ResolveLinkTarget(@"C:\a\link", @"\Device\HarddiskVolume3\x", false));

            Assert.AreEqual(@"C:\Users\someone\AppData\Local\Temp", PortFileWriter.DosPath(@"\\?\C:\Users\someone\AppData\Local\Temp"));
            Assert.AreEqual(@"C:\Temp", PortFileWriter.DosPath(@"C:\Temp"));
            Assert.IsNull(PortFileWriter.DosPath(@"\\?\UNC\server\share\Temp"), "a network share");
            Assert.IsNull(PortFileWriter.DosPath(@"\\?\Volume{01234567-89ab-cdef-0123-456789abcdef}\Temp"));
            Assert.IsNull(PortFileWriter.DosPath(""));

            Assert.IsTrue(PortFileWriter.SplitRoot(@"\\?\Volume{01234567-89ab-cdef-0123-456789abcdef}\a\.\b\..\c", out var root, out var parts));
            Assert.AreEqual(@"\\?\Volume{01234567-89ab-cdef-0123-456789abcdef}\", root);
            CollectionAssert.AreEqual(new[] { "a", "c" }, parts);
            Assert.IsFalse(PortFileWriter.SplitRoot(@"\\server\share", out _, out _));
        }

        private static byte[] ReparseBuffer(uint tag, string substitute, uint? symlinkFlags)
        {
            var name = Encoding.Unicode.GetBytes(substitute);
            var header = symlinkFlags.HasValue ? 20 : 16;
            var buffer = new byte[header + name.Length + 2 + name.Length + 2]; // substitute and print name
            BitConverter.GetBytes(tag).CopyTo(buffer, 0);
            BitConverter.GetBytes((ushort)(buffer.Length - 8)).CopyTo(buffer, 4);
            BitConverter.GetBytes((ushort)0).CopyTo(buffer, 8);
            BitConverter.GetBytes((ushort)name.Length).CopyTo(buffer, 10);
            BitConverter.GetBytes((ushort)(name.Length + 2)).CopyTo(buffer, 12);
            BitConverter.GetBytes((ushort)name.Length).CopyTo(buffer, 14);
            if (symlinkFlags.HasValue) BitConverter.GetBytes(symlinkFlags.Value).CopyTo(buffer, 16);
            name.CopyTo(buffer, header);
            name.CopyTo(buffer, header + name.Length + 2);
            return buffer;
        }

        [Test]
        public void ReparseDataNamesTheTargetOfJunctionsAndSymbolicLinksOnly()
        {
            var junction = ReparseBuffer(0xA0000003, @"\??\C:\target", null);
            Assert.IsTrue(PortFileWriter.ParseReparseBuffer(junction, junction.Length, out var substitute, out var relative));
            Assert.AreEqual(@"\??\C:\target", substitute);
            Assert.IsFalse(relative);

            var symlink = ReparseBuffer(0xA000000C, @"..\b", 1);
            Assert.IsTrue(PortFileWriter.ParseReparseBuffer(symlink, symlink.Length, out substitute, out relative));
            Assert.AreEqual(@"..\b", substitute);
            Assert.IsTrue(relative);

            var placeholder = ReparseBuffer(0x9000001A, "x", null);
            Assert.IsFalse(PortFileWriter.ParseReparseBuffer(placeholder, placeholder.Length, out _, out _), "a cloud placeholder is the folder itself");

            var otherLink = ReparseBuffer(0xA000001D, "x", null);
            Assert.IsTrue(PortFileWriter.ParseReparseBuffer(otherLink, otherLink.Length, out substitute, out _));
            Assert.IsNull(substitute, "another kind of link: its target is not read, so it cannot be followed");
        }

        private static void Junction(string link, string target)
        {
            using var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { UseShellExecute = false, CreateNoWindow = true });
            mklink.WaitForExit(10000);
            if (!mklink.HasExited || mklink.ExitCode != 0 || !Directory.Exists(link)) Assert.Ignore("Could not create a junction here.");
        }

        /// <summary>
        /// The test's own link must be the first one the walk meets; if the scratch folder's own
        /// path already went through a link, the test cannot tell its links apart, so it skips.
        /// </summary>
        private static void RequireOwnLinksFirst(List<KeyValuePair<string, PortFileWriter.LinkInfo>> points, string link)
        {
            var index = points.FindIndex(point => point.Key == link);
            Assert.GreaterOrEqual(index, 0, "the test's link was not seen: " + Describe(points));
            if (index > 0) Assert.Ignore("The scratch folder's own path passes through a link: " + Describe(points));
        }

        private static string Describe(List<KeyValuePair<string, PortFileWriter.LinkInfo>> points) =>
            string.Join(", ", points.ConvertAll(point => point.Key + " (" + point.Value.Owner + ")").ToArray());

        [Test]
        public void TokenFingerprintIsAShortSha256()
        {
            // SHA-256("abc") = ba7816bf 8f01cfea …
            Assert.AreEqual("ba7816bf", MCPServer.TokenFingerprint("abc"));
            Assert.AreEqual("<empty>", MCPServer.TokenFingerprint(""));
            Assert.AreEqual("<empty>", MCPServer.TokenFingerprint(null));
        }

        [Test]
        public void TokenMismatchLineNamesFingerprintsNotTokenCharacters()
        {
            var expected = Guid.NewGuid().ToString("N");
            var supplied = Guid.NewGuid().ToString("N");
            var line = MCPServer.DescribeTokenMismatch(supplied, expected);
            StringAssert.DoesNotContain(expected.Substring(0, 8), line);
            StringAssert.DoesNotContain(supplied.Substring(0, 8), line);
            StringAssert.Contains($"got fingerprint {MCPServer.TokenFingerprint(supplied)}", line);
            StringAssert.Contains($"expected {MCPServer.TokenFingerprint(expected)}", line);
            StringAssert.Contains("got fingerprint <empty>", MCPServer.DescribeTokenMismatch("", expected));
        }

        private void AssertRestricted(string path)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                var user = PortFileWriter.Windows.CurrentUserSid();
                var actual = PortFileWriter.Windows.DaclSddl(path);
                var expected = PortFileWriter.RestrictDacl(PortFileWriter.Windows.InheritedDacl(_dir), user, PortFileWriter.Windows.CanonicalSid);
                Assert.AreEqual(PortFileWriter.Windows.CanonicalSddl(expected), actual);
                StringAssert.StartsWith("D:P", actual);
                StringAssert.Contains(PortFileWriter.Windows.CanonicalSddl($"D:(A;;FA;;;{user})").Substring(2), actual);
            }
            else
                Assert.AreEqual("600", PosixMode(path));
        }

        private static string PosixMode(string path)
        {
            var mac = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
            var info = new ProcessStartInfo("stat", mac ? $"-f %Lp \"{path}\"" : $"-c %a \"{path}\"")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            using var process = Process.Start(info);
            var output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            return output;
        }

        private const int DaclSecurityInformation = 4;
        private const int ProtectedDaclSecurityInformation = unchecked((int)0x80000000);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW")]
        private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string sddl, uint revision, out IntPtr descriptor, IntPtr size);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetFileSecurityW")]
        private static extern bool SetFileSecurity(string name, int info, IntPtr descriptor);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);

        private static void SetFolderDacl(string folder, string sddl)
        {
            Assert.IsTrue(ConvertStringSecurityDescriptorToSecurityDescriptor(sddl, 1, out var descriptor, IntPtr.Zero), $"SDDL {sddl}");
            try { Assert.IsTrue(SetFileSecurity(folder, DaclSecurityInformation | ProtectedDaclSecurityInformation, descriptor), $"SetFileSecurity error {Marshal.GetLastWin32Error()}"); }
            finally { LocalFree(descriptor); }
        }
    }
}

#endif
