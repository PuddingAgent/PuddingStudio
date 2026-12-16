using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Pudding.Ptc.Windows;

namespace Pudding.Ptc;

/// <summary>Provision a new, private offline runtime directory. Never change the source installation.</summary>
[SupportedOSPlatform("windows")]
public static class PtcPackage
{
    // Node v24.21.0, Windows x64.
    private const string ExpectedHash = "BA4E6D110E8C1592A1ECD390F6B05F3DA124B13871A5BE62B341A07A853C6C32";

    internal const int Capacity = 2;

    internal static string Identity(string path, int slot) => $"Pudding.Ptc.{slot}." + Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).ToUpperInvariant())))[..32];

    internal static void Verify(Stream node, Stream script)
    {
        if (Convert.ToHexString(SHA256.HashData(node)) != ExpectedHash)
            throw new InvalidDataException("Unrecognized PTC runtime.");
        using var original = typeof(PtcPackage).Assembly.GetManifestResourceStream("ptc.worker")!;
        if (!SHA256.HashData(script).SequenceEqual(SHA256.HashData(original)))
            throw new InvalidDataException("Unrecognized worker bootstrap.");
    }

    public static void Provision(string sourceNode, string newDirectory)
    {
        if (!Path.IsPathFullyQualified(newDirectory) || Path.Exists(newDirectory))
            throw new ArgumentException("An unused absolute package path is required.");
        using var input = File.OpenRead(sourceNode);
        using var script = typeof(PtcPackage).Assembly.GetManifestResourceStream("ptc.worker")!;
        Verify(input, script);
        input.Position = script.Position = 0;
        var dir = Directory.CreateDirectory(newDirectory);
        using (var output = new FileStream(Path.Combine(dir.FullName, "node.exe"), FileMode.CreateNew))
            input.CopyTo(output);
        using (var output = new FileStream(Path.Combine(dir.FullName, "worker.cjs"), FileMode.CreateNew))
            script.CopyTo(output);

        using var current = WindowsIdentity.GetCurrent();
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        void Grant(SecurityIdentifier id, FileSystemRights rights) =>
            acl.AddAccessRule(new FileSystemAccessRule(id, rights, InheritanceFlags.ObjectInherit |
                InheritanceFlags.ContainerInherit, PropagationFlags.None, AccessControlType.Allow));
        Grant(current.User!, FileSystemRights.FullControl);
        Grant(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl);
        for (int slot = 0; slot < Capacity; slot++)
        {
            Marshal.ThrowExceptionForHR(PtcNative.DeriveAppContainerSidFromAppContainerName(Identity(dir.FullName, slot), out var sid));
            try { Grant(new SecurityIdentifier(sid), FileSystemRights.ReadAndExecute); }
            finally { PtcNative.FreeSid(sid); }
        }
        dir.SetAccessControl(acl);
    }
}
