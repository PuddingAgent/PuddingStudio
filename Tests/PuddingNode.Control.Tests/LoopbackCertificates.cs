using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using PuddingNode.CA;

namespace PuddingNode.Tests;

internal sealed class LoopbackCertificates
{
    public string Server { get; }
    public string SigningRoot { get; }
    public string PublicRoot { get; }

    public LoopbackCertificates(string directory)
    {
        Server = Path.Combine(directory, "server.pfx");
        SigningRoot = Path.Combine(directory, "signer.pfx");
        PublicRoot = Path.Combine(directory, "root.cer");
        var now = DateTimeOffset.UtcNow;
        using var signing = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        using var root = PuddingNodeCA.CreateRoot(signing, now.AddDays(-6));
        using var serverKey = NodeCertificates.CreateKey();
        var request = new CertificateRequest("CN=localhost", serverKey, HashAlgorithmName.SHA384);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], true));
        using var leaf = request.Create(root, now.AddMinutes(-1), now.AddDays(14), RandomNumberGenerator.GetBytes(16));
        using var matched = leaf.CopyWithPrivateKey(serverKey);
        File.WriteAllBytes(Server, matched.Export(X509ContentType.Pfx));
        File.WriteAllBytes(SigningRoot, root.Export(X509ContentType.Pfx));
        File.WriteAllBytes(PublicRoot, root.RawData);
    }
}
