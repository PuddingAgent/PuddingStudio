using System.Formats.Asn1;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace PuddingCrypto;

/// <summary>
/// X.509 certificate, CSR, PKCS#12 metadata (never exporting private keys), ASN.1 DER/PEM tree parsing,
/// and offline certificate chain verification.
/// </summary>
public static class X509Service
{
    public static IReadOnlyList<X509CertificateSummary> ParseCertificates(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length == 0)
            throw new ArgumentException("Certificate input cannot be empty.", nameof(data));

        var certs = LoadCertificatesFromBytes(data);
        try
        {
            return certs.Select(ExtractSummary).ToArray();
        }
        finally
        {
            foreach (var c in certs)
                c.Dispose();
        }
    }

    public static IReadOnlyList<X509CertificateSummary> ParseCertificates(string pemOrBase64OrPath)
    {
        var bytes = LoadInputBytes(pemOrBase64OrPath);
        return ParseCertificates(bytes);
    }

    public static CsrSummary ParseCsr(string pemOrBase64OrPath)
    {
        var bytes = LoadInputBytes(pemOrBase64OrPath);
        var text = TryReadAsciiPem(bytes);

        CertificateRequest request;
        bool signatureValid = true;
        if (text is not null && text.Contains("-----BEGIN", StringComparison.Ordinal))
        {
            try
            {
                request = CertificateRequest.LoadSigningRequestPem(
                    text,
                    HashAlgorithmName.SHA256,
                    CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions);
            }
            catch (CryptographicException)
            {
                signatureValid = false;
                request = CertificateRequest.LoadSigningRequestPem(
                    text,
                    HashAlgorithmName.SHA256,
                    CertificateRequestLoadOptions.SkipSignatureValidation | CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions);
            }
        }
        else
        {
            try
            {
                request = CertificateRequest.LoadSigningRequest(
                    bytes,
                    HashAlgorithmName.SHA256,
                    CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions);
            }
            catch (CryptographicException)
            {
                signatureValid = false;
                request = CertificateRequest.LoadSigningRequest(
                    bytes,
                    HashAlgorithmName.SHA256,
                    CertificateRequestLoadOptions.SkipSignatureValidation | CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions);
            }
        }

        var (pubAlg, pubBits, spkiDer) = InspectPublicKey(request.PublicKey);
        var san = ExtractSanFromExtensions(request.CertificateExtensions);
        var extensionOids = request.CertificateExtensions
            .Select(e => new ExtensionInfo(
                e.Oid?.Value ?? string.Empty,
                e.Oid?.FriendlyName,
                e.Critical))
            .ToArray();

        return new CsrSummary(
            Subject: request.SubjectName.Name,
            PublicKeyAlg: pubAlg,
            PublicKeyBits: pubBits,
            SignatureValid: signatureValid,
            San: san,
            Extensions: extensionOids,
            PublicKeySha256Fingerprint: Convert.ToHexString(SHA256.HashData(spkiDer)).ToLowerInvariant());
    }

    /// <summary>
    /// Extracts metadata ONLY from a PKCS#12 (.pfx/.p12) archive. Private key material is never exported.
    /// </summary>
    public static Pkcs12MetadataResult ParsePkcs12(byte[] pfxBytes, string? password = null)
    {
        ArgumentNullException.ThrowIfNull(pfxBytes);
        if (pfxBytes.Length == 0)
            throw new ArgumentException("PKCS#12 input cannot be empty.", nameof(pfxBytes));

        var collection = X509CertificateLoader.LoadPkcs12Collection(
            pfxBytes,
            password,
            X509KeyStorageFlags.EphemeralKeySet);

        try
        {
            var entries = new List<Pkcs12EntrySummary>(collection.Count);
            foreach (var cert in collection)
            {
                var (pubAlg, pubBits, _) = InspectPublicKey(cert.PublicKey);
                entries.Add(new Pkcs12EntrySummary(
                    Alias: string.IsNullOrWhiteSpace(cert.FriendlyName) ? null : cert.FriendlyName,
                    Subject: cert.Subject,
                    Issuer: cert.Issuer,
                    Serial: cert.SerialNumber,
                    NotBeforeUtc: cert.NotBefore.ToUniversalTime(),
                    NotAfterUtc: cert.NotAfter.ToUniversalTime(),
                    SignatureAlgorithm: cert.SignatureAlgorithm.FriendlyName ?? cert.SignatureAlgorithm.Value ?? string.Empty,
                    PublicKeyAlg: pubAlg,
                    PublicKeyBits: pubBits,
                    HasPrivateKey: cert.HasPrivateKey,
                    Sha256Fingerprint: cert.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant()));
            }

            return new Pkcs12MetadataResult(
                EntryCount: entries.Count,
                PrivateKeyExported: false,
                Entries: entries);
        }
        finally
        {
            foreach (var cert in collection)
                cert.Dispose();
        }
    }

    public static Asn1TreeResult ParseAsn1(byte[] rawOrPemBytes, int maxDepth = 16, int maxNodes = 512)
    {
        ArgumentNullException.ThrowIfNull(rawOrPemBytes);
        if (rawOrPemBytes.Length == 0)
            throw new ArgumentException("ASN.1 input cannot be empty.", nameof(rawOrPemBytes));

        string? pemLabel = null;
        byte[] der = ExtractDerBytes(rawOrPemBytes, out pemLabel);

        int nodeCount = 0;
        bool truncated = false;
        var reader = new AsnReader(der, AsnEncodingRules.BER);
        var roots = new List<Asn1Node>();
        int offset = 0;

        while (reader.HasData)
        {
            if (nodeCount >= maxNodes)
            {
                truncated = true;
                break;
            }

            int encodedLen = reader.PeekEncodedValue().Length;
            roots.Add(ReadAsn1Node(reader, der, offset, depth: 0, maxDepth, maxNodes, ref nodeCount, ref truncated));
            offset += encodedLen;
        }

        return new Asn1TreeResult(
            PemLabel: pemLabel,
            TotalBytes: der.Length,
            NodeCount: nodeCount,
            Truncated: truncated,
            Nodes: roots);
    }

    public static VerifyChainResult VerifyChain(
        string leafPathOrPem,
        IReadOnlyList<string>? intermediatePathsOrPems = null,
        IReadOnlyList<string>? rootPathsOrPems = null,
        DateTimeOffset? verificationTimeUtc = null)
    {
        if (string.IsNullOrWhiteSpace(leafPathOrPem))
            throw new ArgumentException("Leaf certificate is required.", nameof(leafPathOrPem));

        var leafCerts = LoadCertificatesFromBytes(LoadInputBytes(leafPathOrPem));
        if (leafCerts.Count == 0)
            throw new FormatException("No certificate found in leaf input.");

        var extraCerts = new List<X509Certificate2>();
        var rootCerts = new List<X509Certificate2>();

        try
        {
            var leaf = leafCerts[0];
            for (int i = 1; i < leafCerts.Count; i++)
                extraCerts.Add(leafCerts[i]);

            if (intermediatePathsOrPems is not null)
            {
                foreach (var item in intermediatePathsOrPems)
                {
                    if (string.IsNullOrWhiteSpace(item)) continue;
                    extraCerts.AddRange(LoadCertificatesFromBytes(LoadInputBytes(item)));
                }
            }

            if (rootPathsOrPems is not null)
            {
                foreach (var item in rootPathsOrPems)
                {
                    if (string.IsNullOrWhiteSpace(item)) continue;
                    rootCerts.AddRange(LoadCertificatesFromBytes(LoadInputBytes(item)));
                }
            }

            using var chain = new X509Chain();
            // Strictly offline verification: no AIA download, no CRL/OCSP network calls.
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.DisableCertificateDownloads = true;

            if (verificationTimeUtc.HasValue)
                chain.ChainPolicy.VerificationTime = verificationTimeUtc.Value.UtcDateTime;

            foreach (var extra in extraCerts)
                chain.ChainPolicy.ExtraStore.Add(extra);

            if (rootCerts.Count > 0)
            {
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                foreach (var root in rootCerts)
                    chain.ChainPolicy.CustomTrustStore.Add(root);
            }

            bool isValid = chain.Build(leaf);

            var elements = new List<ChainElementSummary>(chain.ChainElements.Count);
            foreach (var el in chain.ChainElements)
            {
                elements.Add(new ChainElementSummary(
                    Subject: el.Certificate.Subject,
                    Issuer: el.Certificate.Issuer,
                    Serial: el.Certificate.SerialNumber,
                    NotBeforeUtc: el.Certificate.NotBefore.ToUniversalTime(),
                    NotAfterUtc: el.Certificate.NotAfter.ToUniversalTime(),
                    Sha256Fingerprint: el.Certificate.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant(),
                    Statuses: el.ChainElementStatus.Select(s => $"{s.Status}: {s.StatusInformation.Trim()}").ToArray()));
            }

            var overallStatuses = chain.ChainStatus
                .Select(s => new ChainStatusEntry(s.Status.ToString(), s.StatusInformation.Trim()))
                .ToArray();

            return new VerifyChainResult(
                Valid: isValid,
                OfflineOnly: true,
                TrustMode: rootCerts.Count > 0 ? "CustomRootTrust" : "System",
                ChainLength: elements.Count,
                Chain: elements,
                Statuses: overallStatuses);
        }
        finally
        {
            foreach (var c in leafCerts) c.Dispose();
            foreach (var c in extraCerts) c.Dispose();
            foreach (var c in rootCerts) c.Dispose();
        }
    }

    // -------------------------------------------------------------------------
    // Certificate Extraction & Loading Helpers
    // -------------------------------------------------------------------------

    private static List<X509Certificate2> LoadCertificatesFromBytes(byte[] data)
    {
        var result = new List<X509Certificate2>();
        var text = TryReadAsciiPem(data);

        if (text is not null && text.Contains("-----BEGIN", StringComparison.Ordinal))
        {
            var span = text.AsSpan();
            while (PemEncoding.TryFind(span, out var fields))
            {
                var label = span[fields.Label].ToString();
                var derBytes = Convert.FromBase64String(span[fields.Base64Data].ToString());

                if (label.Equals("CERTIFICATE", StringComparison.OrdinalIgnoreCase) ||
                    label.Equals("X509 CERTIFICATE", StringComparison.OrdinalIgnoreCase) ||
                    label.Equals("TRUSTED CERTIFICATE", StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(X509CertificateLoader.LoadCertificate(derBytes));
                }
                else if (label.Equals("PKCS7", StringComparison.OrdinalIgnoreCase))
                {
                    LoadPkcs7Certificates(derBytes, result);
                }

                span = span[fields.Location.End..];
            }

            if (result.Count > 0)
                return result;
        }

        // Try DER single certificate first, then PKCS#7 SignedData.
        try
        {
            result.Add(X509CertificateLoader.LoadCertificate(data));
            return result;
        }
        catch
        {
            LoadPkcs7Certificates(data, result);
            if (result.Count > 0)
                return result;
        }

        throw new FormatException("Input is not a valid PEM/DER X.509 certificate or PKCS#7 bundle.");
    }

    private static void LoadPkcs7Certificates(byte[] pkcs7Der, List<X509Certificate2> destination)
    {
        var collection = new X509Certificate2Collection();
#pragma warning disable SYSLIB0057 // Fallback import for PKCS#7 certificate bundles
        collection.Import(pkcs7Der);
#pragma warning restore SYSLIB0057
        foreach (var cert in collection)
            destination.Add(cert);
    }

    private static X509CertificateSummary ExtractSummary(X509Certificate2 cert)
    {
        var (pubAlg, pubBits, _) = InspectPublicKey(cert.PublicKey);
        var san = ExtractSanFromExtensions(cert.Extensions);
        var keyUsage = new List<string>();
        var eku = new List<string>();
        string? ski = null;
        string? aki = null;
        bool isCa = false;

        foreach (var ext in cert.Extensions)
        {
            switch (ext)
            {
                case X509KeyUsageExtension ku:
                    keyUsage.AddRange(FormatKeyUsage(ku.KeyUsages));
                    break;
                case X509EnhancedKeyUsageExtension ekuExt:
                    foreach (var oid in ekuExt.EnhancedKeyUsages)
                    {
                        var label = string.IsNullOrEmpty(oid.FriendlyName)
                            ? oid.Value ?? string.Empty
                            : $"{oid.FriendlyName} ({oid.Value})";
                        eku.Add(label);
                    }
                    break;
                case X509SubjectKeyIdentifierExtension skiExt:
                    ski = skiExt.SubjectKeyIdentifier?.ToLowerInvariant();
                    break;
                case X509AuthorityKeyIdentifierExtension akiExt:
                    if (akiExt.KeyIdentifier.HasValue)
                        aki = Convert.ToHexString(akiExt.KeyIdentifier.Value.Span).ToLowerInvariant();
                    break;
                case X509BasicConstraintsExtension bc:
                    isCa = bc.CertificateAuthority;
                    break;
            }
        }

        return new X509CertificateSummary(
            Version: cert.Version,
            Subject: cert.Subject,
            Issuer: cert.Issuer,
            Serial: cert.SerialNumber,
            NotBeforeUtc: cert.NotBefore.ToUniversalTime(),
            NotAfterUtc: cert.NotAfter.ToUniversalTime(),
            San: san,
            KeyUsage: keyUsage,
            Eku: eku,
            Ski: ski,
            Aki: aki,
            SignatureAlgorithm: cert.SignatureAlgorithm.FriendlyName ?? cert.SignatureAlgorithm.Value ?? string.Empty,
            SignatureAlgorithmOid: cert.SignatureAlgorithm.Value ?? string.Empty,
            PublicKeyAlg: pubAlg,
            PublicKeyBits: pubBits,
            Sha1Fingerprint: cert.GetCertHashString(HashAlgorithmName.SHA1).ToLowerInvariant(),
            Sha256Fingerprint: cert.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant(),
            IsCa: isCa,
            IsSelfSigned: string.Equals(cert.Subject, cert.Issuer, StringComparison.Ordinal));
    }

    private static (string Alg, int Bits, byte[] SpkiDer) InspectPublicKey(PublicKey publicKey)
    {
        var spkiDer = publicKey.ExportSubjectPublicKeyInfo();
        var oid = publicKey.Oid.Value ?? string.Empty;
        var friendly = publicKey.Oid.FriendlyName ?? oid;

        using (var rsa = publicKey.GetRSAPublicKey())
        {
            if (rsa is not null)
                return ("RSA", rsa.KeySize, spkiDer);
        }

        using (var ecdsa = publicKey.GetECDsaPublicKey())
        {
            if (ecdsa is not null)
                return ("EC", ecdsa.KeySize, spkiDer);
        }

        using (var dsa = publicKey.GetDSAPublicKey())
        {
            if (dsa is not null)
                return ("DSA", dsa.KeySize, spkiDer);
        }

        // Check for SM2 or other EC keys via SPKI OID inspection.
        if (oid == "1.2.840.10045.2.1")
        {
            int keyBits = publicKey.EncodedKeyValue.RawData.Length switch
            {
                65 or 33 => 256,
                97 or 49 => 384,
                133 or 67 => 521,
                _ => publicKey.EncodedKeyValue.RawData.Length * 8,
            };
            return (friendly, keyBits, spkiDer);
        }

        return (friendly, publicKey.EncodedKeyValue.RawData.Length * 8, spkiDer);
    }

    private static IReadOnlyList<string> ExtractSanFromExtensions(IEnumerable<X509Extension> extensions)
    {
        var list = new List<string>();
        foreach (var ext in extensions)
        {
            if (ext.Oid?.Value != "2.5.29.17")
                continue;

            try
            {
                var reader = new AsnReader(ext.RawData, AsnEncodingRules.DER);
                var seq = reader.ReadSequence();
                while (seq.HasData)
                {
                    var tag = seq.PeekTag();
                    if (tag.TagClass != TagClass.ContextSpecific)
                    {
                        seq.ReadEncodedValue();
                        continue;
                    }

                    switch (tag.TagValue)
                    {
                        case 1:
                            list.Add("email:" + seq.ReadCharacterString(UniversalTagNumber.IA5String, tag));
                            break;
                        case 2:
                            list.Add("DNS:" + seq.ReadCharacterString(UniversalTagNumber.IA5String, tag));
                            break;
                        case 6:
                            list.Add("URI:" + seq.ReadCharacterString(UniversalTagNumber.IA5String, tag));
                            break;
                        case 7:
                        {
                            var ipBytes = seq.ReadOctetString(tag);
                            var ip = ipBytes.Length is 4 or 16
                                ? new IPAddress(ipBytes).ToString()
                                : Convert.ToHexString(ipBytes).ToLowerInvariant();
                            list.Add("IP:" + ip);
                            break;
                        }
                        default:
                            seq.ReadEncodedValue();
                            break;
                    }
                }
            }
            catch
            {
                list.Add(ext.Format(multiLine: false));
            }
        }

        return list;
    }

    private static IEnumerable<string> FormatKeyUsage(X509KeyUsageFlags flags)
    {
        if (flags == X509KeyUsageFlags.None) yield break;
        foreach (X509KeyUsageFlags flag in Enum.GetValues<X509KeyUsageFlags>())
        {
            if (flag != X509KeyUsageFlags.None && flags.HasFlag(flag))
                yield return flag.ToString();
        }
    }

    // -------------------------------------------------------------------------
    // ASN.1 Tree Parser
    // -------------------------------------------------------------------------

    private static Asn1Node ReadAsn1Node(
        AsnReader reader,
        byte[] fullDer,
        int offset,
        int depth,
        int maxDepth,
        int maxNodes,
        ref int nodeCount,
        ref bool truncated)
    {
        nodeCount++;
        var tag = reader.PeekTag();
        var contentSpan = reader.PeekContentBytes();
        var encodedSpan = reader.PeekEncodedValue();
        int headerLen = encodedSpan.Length - contentSpan.Length;

        string tagName = GetTagName(tag);
        string? value = null;
        List<Asn1Node>? children = null;

        if (tag.IsConstructed)
        {
            reader.ReadEncodedValue();
            if (depth >= maxDepth)
            {
                truncated = true;
                value = $"<max depth {maxDepth} reached, {contentSpan.Length} bytes>";
            }
            else
            {
                var inner = new AsnReader(contentSpan, AsnEncodingRules.BER);
                children = [];
                int childOffset = offset + headerLen;
                while (inner.HasData)
                {
                    if (nodeCount >= maxNodes)
                    {
                        truncated = true;
                        break;
                    }

                    int childEncodedLen = inner.PeekEncodedValue().Length;
                    children.Add(ReadAsn1Node(inner, fullDer, childOffset, depth + 1, maxDepth, maxNodes, ref nodeCount, ref truncated));
                    childOffset += childEncodedLen;
                }
            }
        }
        else
        {
            value = ReadPrimitiveValue(reader, tag, contentSpan);
        }

        return new Asn1Node(
            Offset: offset,
            HeaderLength: headerLen,
            ContentLength: contentSpan.Length,
            TagClass: tag.TagClass.ToString(),
            TagValue: tag.TagValue,
            TagName: tagName,
            IsConstructed: tag.IsConstructed,
            Value: value,
            Children: children);
    }

    private static string? ReadPrimitiveValue(AsnReader reader, Asn1Tag tag, ReadOnlyMemory<byte> content)
    {
        if (tag.TagClass == TagClass.Universal)
        {
            try
            {
                switch ((UniversalTagNumber)tag.TagValue)
                {
                    case UniversalTagNumber.Boolean:
                        return reader.ReadBoolean().ToString().ToLowerInvariant();
                    case UniversalTagNumber.Integer:
                    {
                        var bi = reader.ReadInteger();
                        var hex = Convert.ToHexString(content.Span).ToLowerInvariant();
                        return content.Length <= 8
                            ? $"{bi} (0x{hex})"
                            : FormatHexPreview(content.Span);
                    }
                    case UniversalTagNumber.BitString:
                    {
                        var bytes = reader.ReadBitString(out int unused);
                        return $"({bytes.Length * 8 - unused} bits) {FormatHexPreview(bytes)}";
                    }
                    case UniversalTagNumber.OctetString:
                    {
                        var bytes = reader.ReadOctetString();
                        return FormatHexPreview(bytes);
                    }
                    case UniversalTagNumber.Null:
                        reader.ReadNull();
                        return "NULL";
                    case UniversalTagNumber.ObjectIdentifier:
                    {
                        var oidStr = reader.ReadObjectIdentifier();
                        var friendly = new Oid(oidStr).FriendlyName;
                        return string.IsNullOrEmpty(friendly) ? oidStr : $"{oidStr} ({friendly})";
                    }
                    case UniversalTagNumber.UTF8String:
                    case UniversalTagNumber.PrintableString:
                    case UniversalTagNumber.IA5String:
                    case UniversalTagNumber.TeletexString:
                    case UniversalTagNumber.VisibleString:
                    case UniversalTagNumber.BMPString:
                        return reader.ReadCharacterString((UniversalTagNumber)tag.TagValue);
                    case UniversalTagNumber.UtcTime:
                        return reader.ReadUtcTime().ToString("O", CultureInfo.InvariantCulture);
                    case UniversalTagNumber.GeneralizedTime:
                        return reader.ReadGeneralizedTime().ToString("O", CultureInfo.InvariantCulture);
                }
            }
            catch
            {
                // Fallback to raw bytes if primitive decoding fails.
            }
        }

        reader.ReadEncodedValue();
        return FormatHexPreview(content.Span);
    }

    private static string GetTagName(Asn1Tag tag)
    {
        if (tag.TagClass == TagClass.Universal)
        {
            return tag.TagValue switch
            {
                (int)UniversalTagNumber.Sequence => "SEQUENCE",
                (int)UniversalTagNumber.Set => "SET",
                _ => Enum.IsDefined(typeof(UniversalTagNumber), tag.TagValue)
                    ? ((UniversalTagNumber)tag.TagValue).ToString()
                    : $"Universal({tag.TagValue})",
            };
        }

        return $"{tag.TagClass}[{tag.TagValue}]";
    }

    private static string FormatHexPreview(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return string.Empty;
        if (bytes.Length <= 32)
            return Convert.ToHexString(bytes).ToLowerInvariant();

        return $"{Convert.ToHexString(bytes[..32]).ToLowerInvariant()}... ({bytes.Length} bytes)";
    }

    private static byte[] ExtractDerBytes(byte[] rawOrPemBytes, out string? pemLabel)
    {
        pemLabel = null;
        var text = TryReadAsciiPem(rawOrPemBytes);
        if (text is not null && PemEncoding.TryFind(text, out var fields))
        {
            pemLabel = text.AsSpan()[fields.Label].ToString();
            return Convert.FromBase64String(text.AsSpan()[fields.Base64Data].ToString());
        }

        return rawOrPemBytes;
    }

    private static byte[] LoadInputBytes(string inputOrPath)
    {
        if (string.IsNullOrWhiteSpace(inputOrPath))
            throw new ArgumentException("Input is required.", nameof(inputOrPath));

        var trimmed = inputOrPath.Trim();
        if (!trimmed.Contains("-----BEGIN", StringComparison.Ordinal) &&
            trimmed.Length < 1024 &&
            !trimmed.Contains('\n') &&
            File.Exists(trimmed))
        {
            return File.ReadAllBytes(trimmed);
        }

        if (trimmed.Contains("-----BEGIN", StringComparison.Ordinal))
            return Encoding.ASCII.GetBytes(trimmed);

        var cleaned = trimmed.Replace("\r", "", StringComparison.Ordinal)
            .Replace("\n", "", StringComparison.Ordinal)
            .Replace(" ", "", StringComparison.Ordinal);

        if (cleaned.Length % 2 == 0 && cleaned.All(Uri.IsHexDigit) && cleaned.StartsWith("30", StringComparison.OrdinalIgnoreCase))
            return Convert.FromHexString(cleaned);

        return Convert.FromBase64String(cleaned);
    }

    private static string? TryReadAsciiPem(byte[] data)
    {
        // Fast check for PEM header text.
        if (data.Length < 20)
            return null;

        try
        {
            var text = Encoding.UTF8.GetString(data);
            return text.Contains("-----BEGIN", StringComparison.Ordinal) ? text : null;
        }
        catch
        {
            return null;
        }
    }
}

public sealed record X509CertificateSummary(
    int Version,
    string Subject,
    string Issuer,
    string Serial,
    DateTimeOffset NotBeforeUtc,
    DateTimeOffset NotAfterUtc,
    IReadOnlyList<string> San,
    IReadOnlyList<string> KeyUsage,
    IReadOnlyList<string> Eku,
    string? Ski,
    string? Aki,
    string SignatureAlgorithm,
    string SignatureAlgorithmOid,
    string PublicKeyAlg,
    int PublicKeyBits,
    string Sha1Fingerprint,
    string Sha256Fingerprint,
    bool IsCa,
    bool IsSelfSigned);

public sealed record ExtensionInfo(string Oid, string? FriendlyName, bool Critical);

public sealed record CsrSummary(
    string Subject,
    string PublicKeyAlg,
    int PublicKeyBits,
    bool SignatureValid,
    IReadOnlyList<string> San,
    IReadOnlyList<ExtensionInfo> Extensions,
    string PublicKeySha256Fingerprint);

public sealed record Pkcs12EntrySummary(
    string? Alias,
    string Subject,
    string Issuer,
    string Serial,
    DateTimeOffset NotBeforeUtc,
    DateTimeOffset NotAfterUtc,
    string SignatureAlgorithm,
    string PublicKeyAlg,
    int PublicKeyBits,
    bool HasPrivateKey,
    string Sha256Fingerprint);

public sealed record Pkcs12MetadataResult(
    int EntryCount,
    bool PrivateKeyExported,
    IReadOnlyList<Pkcs12EntrySummary> Entries);

public sealed record Asn1Node(
    int Offset,
    int HeaderLength,
    int ContentLength,
    string TagClass,
    int TagValue,
    string TagName,
    bool IsConstructed,
    string? Value,
    IReadOnlyList<Asn1Node>? Children);

public sealed record Asn1TreeResult(
    string? PemLabel,
    int TotalBytes,
    int NodeCount,
    bool Truncated,
    IReadOnlyList<Asn1Node> Nodes);

public sealed record ChainElementSummary(
    string Subject,
    string Issuer,
    string Serial,
    DateTimeOffset NotBeforeUtc,
    DateTimeOffset NotAfterUtc,
    string Sha256Fingerprint,
    IReadOnlyList<string> Statuses);

public sealed record ChainStatusEntry(string Status, string Information);

public sealed record VerifyChainResult(
    bool Valid,
    bool OfflineOnly,
    string TrustMode,
    int ChainLength,
    IReadOnlyList<ChainElementSummary> Chain,
    IReadOnlyList<ChainStatusEntry> Statuses);
