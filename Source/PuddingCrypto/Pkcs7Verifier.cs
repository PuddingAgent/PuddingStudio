using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.Cms;
using Org.BouncyCastle.Asn1.GM;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Asn1.X9;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Math.EC;
using Org.BouncyCastle.Utilities;

namespace PuddingCrypto;

/// <summary>
/// Verifies a direct SM2 signature using the embedded signer certificate.
/// Does not establish certificate trust, validity dates or revocation status.
/// </summary>
public static class Pkcs7Verifier
{
    private const string GmSignedData = "1.2.156.10197.6.1.4.2.2";
    private const string GmData = "1.2.156.10197.6.1.4.2.1";
    private const int PreviewBytes = 1024; // At most 2 KiB of hex text.

    public static Pkcs7VerificationResult Verify(byte[] pkcs7, byte[]? detachedContent = null, byte[]? userId = null)
    {
        ArgumentNullException.ThrowIfNull(pkcs7);
        var envelope = ContentInfo.GetInstance(Asn1Object.FromByteArray(pkcs7))
            ?? throw new FormatException("Missing PKCS#7 ContentInfo.");
        if (!CmsObjectIdentifiers.SignedData.Equals(envelope.ContentType) && envelope.ContentType.Id != GmSignedData)
            throw new FormatException("Expected PKCS#7 or GM SignedData.");

        var data = SignedData.GetInstance(envelope.Content) ?? throw new FormatException("Missing SignedData.");
        var encapsulated = data.EncapContentInfo;
        if (!CmsObjectIdentifiers.Data.Equals(encapsulated.ContentType) && encapsulated.ContentType.Id != GmData)
            throw new NotSupportedException("Expected encapsulated data content type.");
        var embedded = Asn1OctetString.GetInstance(encapsulated.Content)?.GetOctets();
        if (embedded is not null && detachedContent is not null)
            throw new ArgumentException("Content is already embedded. Omit the detached content.");
        var content = embedded ?? detachedContent
            ?? throw new ArgumentException("Detached SignedData requires content or content_file.");

        var signer = ReadSigner(data);
        var certificate = FindCertificate(data.Certificates, IssuerAndSerialNumber.GetInstance(signer.SignerID.ID));
        var spki = certificate.SubjectPublicKeyInfo;
        if (!X9ObjectIdentifiers.IdECPublicKey.Equals(spki.Algorithm.Algorithm) ||
            !GMObjectIdentifiers.sm2p256v1.Equals(spki.Algorithm.Parameters))
            throw new NotSupportedException("Expected an SM2 signer public key on sm2p256v1.");

        var publicKey = SmCryptoService.BuildPublicKeyParameters(spki.PublicKey.GetOctets());
        var domain = publicKey.Parameters;
        var n = domain.N;
        var signature = signer.Signature.GetOctets();
        if (signature.Length is < 8 or > 72)
            throw new FormatException("Expected a DER-encoded pair of SM2 signature integers.");
        // StandardDsaEncoding enforces canonical DER and rejects negative or oversized scalars.
        var rs = StandardDsaEncoding.Instance.Decode(n, signature);
        var r = rs[0];
        var s = rs[1];
        var t = r.Add(s).Mod(n);
        if (r.SignValue == 0 || s.SignValue == 0 || t.SignValue == 0)
            throw new FormatException("Invalid SM2 signature: r, s and (r+s) mod n must be nonzero.");

        // The point is common to all three candidate digests.
        var point = ECAlgorithms.SumOfTwoMultiplies(domain.G, s, publicKey.Q, t).Normalize();
        if (point.IsInfinity)
            throw new FormatException("Invalid SM2 signature: verification point is at infinity.");
        var x1 = point.AffineXCoord.ToBigInteger();
        var y1 = point.AffineYCoord.ToBigInteger();
        var za = SmCryptoService.ComputeSm2Z(publicKey.Q.GetEncoded(false), userId);
        var digest = SmCryptoService.Sm3Hash(content);
        var base64 = Convert.ToBase64String(digest);
        var ascii = Encoding.ASCII.GetBytes(base64); // CFCA includes the trailing '='.

        Pkcs7Attempt Check(string mode, byte[] e)
        {
            var computedR = new BigInteger(1, e).Add(x1).Mod(n);
            return new(mode, Convert.ToHexStringLower(e), Hex(computedR), computedR.Equals(r));
        }

        Pkcs7Attempt[] attempts =
        [
            Check("standard", SmCryptoService.ComputeSm2EFromZ(za, content)),
            Check("digest", digest),
            Check("cfca", SmCryptoService.ComputeSm2EFromZ(za, ascii)),
        ];

        return new Pkcs7VerificationResult(
            ContentTypeOid: envelope.ContentType.Id,
            DigestAlgorithmOid: signer.DigestAlgorithm.Algorithm.Id,
            SignatureAlgorithmOid: signer.SignatureAlgorithm.Algorithm.Id,
            Signer: new Pkcs7Signer(certificate.Subject.ToString(), certificate.Issuer.ToString(),
                Convert.ToHexStringLower(certificate.SerialNumber.Value.ToByteArrayUnsigned()),
                Convert.ToHexStringLower(SHA256.HashData(certificate.GetDerEncoded()))),
            SignatureHex: Convert.ToHexStringLower(signature),
            Detached: embedded is null,
            ContentLength: content.Length,
            ContentHex: Convert.ToHexStringLower(content.AsSpan(0, Math.Min(PreviewBytes, content.Length))),
            ContentTruncated: content.Length > PreviewBytes,
            Sm3Hex: Convert.ToHexStringLower(digest),
            Sm3Base64: base64,
            Sm3Base64AsciiHex: Convert.ToHexStringLower(ascii),
            ZaHex: Convert.ToHexStringLower(za),
            RHex: Hex(r), SHex: Hex(s), THex: Hex(t), X1Hex: Hex(x1), Y1Hex: Hex(y1),
            Attempts: attempts);
    }

    private static SignerInfo ReadSigner(SignedData data)
    {
        if (data.SignerInfos.Count != 1)
            throw new NotSupportedException("Expected exactly one PKCS#7 signer.");
        var signer = SignerInfo.GetInstance(data.SignerInfos[0]);
        if (signer.SignerID.IsTagged)
            throw new NotSupportedException("Expected issuerAndSerialNumber for signer identification.");
        // RFC 5652 5.4: signed attributes would change the signed bytes. Never ignore them.
        if (signer.SignedAttrs is not null)
            throw new NotSupportedException("Only direct SM2 signatures without signed attributes are supported.");

        var digest = signer.DigestAlgorithm.Algorithm;
        var signature = signer.SignatureAlgorithm.Algorithm;
        if (!GMObjectIdentifiers.sm3.Equals(digest) ||
            !data.DigestAlgorithms.Any(a => AlgorithmIdentifier.GetInstance(a).Algorithm.Equals(digest)))
            throw new NotSupportedException("SM3 must be declared by SignedData and SignerInfo.");
        if (!GMObjectIdentifiers.sm2sign.Equals(signature) && !GMObjectIdentifiers.sm2sign_with_sm3.Equals(signature))
            throw new NotSupportedException($"Unsupported SM2 signature algorithm: {signature.Id}.");
        return signer;
    }

    private static X509CertificateStructure FindCertificate(Asn1Set? certificates, IssuerAndSerialNumber id)
    {
        X509CertificateStructure? match = null;
        if (certificates is not null)
        {
            foreach (var item in certificates)
            {
                if (item is Asn1TaggedObject)
                    continue; // Other CertificateChoices are not X.509 certificates.
                var cert = X509CertificateStructure.GetInstance(item);
                if (!id.SerialNumber.Equals(cert.SerialNumber) || !id.Issuer.Equivalent(cert.Issuer, true))
                    continue;
                if (match is not null)
                    throw new FormatException("Ambiguous signer certificate for issuer and serial number.");
                match = cert;
            }
        }
        return match ?? throw new FormatException("No signer certificate matches the issuer and serial number.");
    }

    private static string Hex(BigInteger value) => Convert.ToHexStringLower(BigIntegers.AsUnsignedByteArray(32, value));
}

public sealed record Pkcs7Signer(string Subject, string Issuer, string SerialHex, string Sha256Fingerprint);

public sealed record Pkcs7Attempt(string Mode, string EHex, string ComputedRHex, bool Verdict);

public sealed record Pkcs7VerificationResult(
    string ContentTypeOid, string DigestAlgorithmOid, string SignatureAlgorithmOid, Pkcs7Signer Signer,
    string SignatureHex, bool Detached, int ContentLength, string ContentHex, bool ContentTruncated,
    string Sm3Hex, string Sm3Base64, string Sm3Base64AsciiHex, string ZaHex,
    string RHex, string SHex, string THex, string X1Hex, string Y1Hex, IReadOnlyList<Pkcs7Attempt> Attempts)
{
    public string? MatchedMode => Attempts.FirstOrDefault(a => a.Verdict)?.Mode;
    public bool Valid => MatchedMode is not null;
}
