using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using PuddingCrypto;

namespace PuddingCrypto.Tests;

[TestClass]
[TestCategory("Component.PuddingCrypto")]
[TestCategory("Domain.Foundation")]
public sealed class OpenSslInteropTests
{
    private const string OpenSslPath = @"C:\Program Files\Git\usr\bin\openssl.exe";

    private static string RequireOpenSsl()
    {
        if (File.Exists(OpenSslPath))
            return OpenSslPath;

        var env = Environment.GetEnvironmentVariable("OPENSSL_BIN");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env))
            return env;

        Assert.Inconclusive($"OpenSSL executable not found at '{OpenSslPath}'.");
        return string.Empty;
    }

    private static (int ExitCode, byte[] Stdout, string Stderr) RunOpenSsl(string exe, string[] args, byte[]? stdin = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi)!;
        if (stdin is { Length: > 0 })
        {
            proc.StandardInput.BaseStream.Write(stdin, 0, stdin.Length);
            proc.StandardInput.BaseStream.Flush();
        }
        proc.StandardInput.Close();

        using var stdoutMs = new MemoryStream();
        using var stderrMs = new MemoryStream();
        var tOut = proc.StandardOutput.BaseStream.CopyToAsync(stdoutMs);
        var tErr = proc.StandardError.BaseStream.CopyToAsync(stderrMs);
        proc.WaitForExit(20_000);
        Task.WaitAll(tOut, tErr);

        return (proc.ExitCode, stdoutMs.ToArray(), Encoding.UTF8.GetString(stderrMs.ToArray()));
    }

    [TestMethod]
    public void OpenSsl_Sm3_Matches_PuddingCrypto()
    {
        var exe = RequireOpenSsl();
        var payload = Encoding.UTF8.GetBytes("PuddingCrypto SM3 cross-check with OpenSSL 3.5.8!");

        var (exitCode, stdout, stderr) = RunOpenSsl(exe, ["dgst", "-sm3", "-r"], payload);
        Assert.AreEqual(0, exitCode, stderr);

        var openSslHex = Encoding.UTF8.GetString(stdout).Trim().Split(' ')[0].ToLowerInvariant();
        var puddingHex = Convert.ToHexString(DigestService.Hash("sm3", payload)).ToLowerInvariant();
        Assert.AreEqual(openSslHex, puddingHex);
    }

    [TestMethod]
    public void OpenSsl_Sm4_Ecb_And_Cbc_Match_PuddingCrypto()
    {
        var exe = RequireOpenSsl();
        const string keyHex = "0123456789abcdeffedcba9876543210";
        const string ivHex = "00112233445566778899aabbccddeeff";
        var key = Convert.FromHexString(keyHex);
        var iv = Convert.FromHexString(ivHex);

        // 1. SM4-ECB -nopad (GM/T 0005 single block)
        var block = Convert.FromHexString(keyHex);
        var ecbRes = RunOpenSsl(exe, ["enc", "-sm4-ecb", "-K", keyHex, "-nopad"], block);
        Assert.AreEqual(0, ecbRes.ExitCode, ecbRes.Stderr);
        var puddingEcb = SmCryptoService.Sm4Encrypt(block, key, Sm4Mode.Ecb, pkcs7Padding: false);
        CollectionAssert.AreEqual(ecbRes.Stdout, puddingEcb.Ciphertext);

        // 2. SM4-CBC with PKCS#7 padding (encrypt in OpenSSL, decrypt in PuddingCrypto and compare ciphertexts)
        var plaintext = Encoding.UTF8.GetBytes("Cross-check SM4-CBC between OpenSSL and PuddingCrypto");
        var cbcRes = RunOpenSsl(exe, ["enc", "-sm4-cbc", "-K", keyHex, "-iv", ivHex], plaintext);
        Assert.AreEqual(0, cbcRes.ExitCode, cbcRes.Stderr);
        var puddingCbc = SmCryptoService.Sm4Encrypt(plaintext, key, Sm4Mode.Cbc, iv, pkcs7Padding: true);
        CollectionAssert.AreEqual(cbcRes.Stdout, puddingCbc.Ciphertext);
        CollectionAssert.AreEqual(plaintext, SmCryptoService.Sm4Decrypt(cbcRes.Stdout, key, Sm4Mode.Cbc, iv, pkcs7Padding: true));
    }

    [TestMethod]
    public void OpenSsl_Sm2_SignVerify_And_EncryptDecrypt_BidirectionalInterop()
    {
        var exe = RequireOpenSsl();
        var tempDir = Path.Combine(Path.GetTempPath(), "pudding-sm2-interop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var pair = SmCryptoService.GenerateSm2KeyPair(includePem: true);
            var privPath = Path.Combine(tempDir, "sm2.key");
            var pubPath = Path.Combine(tempDir, "sm2.pub");
            var msgPath = Path.Combine(tempDir, "msg.bin");
            var osslSigPath = Path.Combine(tempDir, "ossl.sig");
            var puddingSigPath = Path.Combine(tempDir, "pudding.sig");
            var osslEncPath = Path.Combine(tempDir, "ossl.enc");
            var puddingEncPath = Path.Combine(tempDir, "pudding.enc");

            File.WriteAllText(privPath, pair.PrivateKeyPem!);
            File.WriteAllText(pubPath, pair.PublicKeyPem!);
            var msg = Encoding.UTF8.GetBytes("SM2 bidirectional interop with OpenSSL 3.5.8");
            File.WriteAllBytes(msgPath, msg);

            // 1. OpenSSL signs with GM/T 0009 default distid "1234567812345678" -> PuddingCrypto verifies using its default userId
            var signRes = RunOpenSsl(exe, ["pkeyutl", "-sign", "-inkey", privPath, "-in", msgPath, "-rawin", "-digest", "sm3", "-pkeyopt", "distid:1234567812345678", "-out", osslSigPath]);
            Assert.AreEqual(0, signRes.ExitCode, signRes.Stderr);
            var osslSig = File.ReadAllBytes(osslSigPath);
            Assert.IsTrue(SmCryptoService.Sm2Verify(msg, osslSig, pair.PublicKeyPem!),
                "PuddingCrypto failed to verify OpenSSL SM2 signature.");

            // 2. PuddingCrypto signs (DER, default userId) -> OpenSSL verifies with GM/T 0009 distid "1234567812345678"
            var puddingSig = SmCryptoService.Sm2Sign(msg, pair.PrivateKeyPem!, format: Sm2SignatureFormat.Der);
            File.WriteAllBytes(puddingSigPath, puddingSig);
            var verifyRes = RunOpenSsl(exe, ["pkeyutl", "-verify", "-pubin", "-inkey", pubPath, "-in", msgPath, "-rawin", "-digest", "sm3", "-pkeyopt", "distid:1234567812345678", "-sigfile", puddingSigPath]);
            Assert.AreEqual(0, verifyRes.ExitCode, verifyRes.Stderr + Encoding.UTF8.GetString(verifyRes.Stdout));

            // 3. OpenSSL encrypts -> PuddingCrypto decrypts
            var encRes = RunOpenSsl(exe, ["pkeyutl", "-encrypt", "-pubin", "-inkey", pubPath, "-in", msgPath, "-out", osslEncPath]);
            Assert.AreEqual(0, encRes.ExitCode, encRes.Stderr);
            var osslCipher = File.ReadAllBytes(osslEncPath);
            var decByPudding = SmCryptoService.Sm2Decrypt(osslCipher, pair.PrivateKeyPem!);
            CollectionAssert.AreEqual(msg, decByPudding);

            // 4. PuddingCrypto encrypts (ASN.1 DER) -> OpenSSL decrypts
            var puddingCipher = SmCryptoService.Sm2Encrypt(msg, pair.PublicKeyPem!, Sm2CipherOrder.C1C3C2, asn1Der: true);
            File.WriteAllBytes(puddingEncPath, puddingCipher);
            var decRes = RunOpenSsl(exe, ["pkeyutl", "-decrypt", "-inkey", privPath, "-in", puddingEncPath]);
            Assert.AreEqual(0, decRes.ExitCode, decRes.Stderr);
            CollectionAssert.AreEqual(msg, decRes.Stdout);

            // 5. OpenSSL generates multi-block SM2 PARAMETERS + PKCS#8 PRIVATE KEY -> PuddingCrypto parses & signs
            var ecparamRes = RunOpenSsl(exe, ["ecparam", "-name", "SM2", "-genkey"]);
            Assert.AreEqual(0, ecparamRes.ExitCode, ecparamRes.Stderr);
            var multiBlockPem = Encoding.ASCII.GetString(ecparamRes.Stdout);
            StringAssert.Contains(multiBlockPem, "BEGIN PRIVATE KEY");
            var ecparamPrivBytes = SmCryptoService.ParseSm2PrivateKey(multiBlockPem);
            Assert.AreEqual(32, ecparamPrivBytes.Length);
            var ecparamPubHex = Convert.ToHexString(SmCryptoService.DeriveSm2PublicKey(ecparamPrivBytes)).ToLowerInvariant();
            var ecparamSig = SmCryptoService.Sm2Sign(msg, multiBlockPem);
            Assert.IsTrue(SmCryptoService.Sm2Verify(msg, ecparamSig, ecparamPubHex));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public void OpenSsl_X509_Fields_Match_PuddingCrypto()
    {
        var exe = RequireOpenSsl();
        var tempDir = Path.Combine(Path.GetTempPath(), "pudding-x509-interop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            using var rsa = RSA.Create(2048);
            var now = DateTimeOffset.UtcNow;
            var req = new CertificateRequest("CN=interop.pudding.test, O=PuddingInterop", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var cert = req.CreateSelfSigned(now.AddHours(-1), now.AddDays(30));

            var certPath = Path.Combine(tempDir, "cert.pem");
            File.WriteAllText(certPath, cert.ExportCertificatePem());

            var res = RunOpenSsl(exe, ["x509", "-in", certPath, "-noout", "-subject", "-serial", "-dates", "-fingerprint", "-sha256", "-text"]);
            Assert.AreEqual(0, res.ExitCode, res.Stderr);
            var output = Encoding.UTF8.GetString(res.Stdout);

            var parsed = X509Service.ParseCertificates(certPath).Single();

            StringAssert.Contains(output, "interop.pudding.test");
            StringAssert.Contains(parsed.Subject, "CN=interop.pudding.test");

            // Serial match (normalize leading zero / colons, case-insensitive)
            var normalizedSerial = parsed.Serial.TrimStart('0').ToUpperInvariant();
            StringAssert.Contains(output.Replace(":", "", StringComparison.Ordinal).ToUpperInvariant(), normalizedSerial);

            // Validity dates match (OpenSSL prints e.g. "notBefore=Dec 18 ... 2026 GMT")
            StringAssert.Contains(output, parsed.NotBeforeUtc.Year.ToString());
            StringAssert.Contains(output, parsed.NotAfterUtc.Year.ToString());
            StringAssert.Contains(output, "notBefore=");
            StringAssert.Contains(output, "notAfter=");

            // Fingerprint match (strip colons from OpenSSL output)
            var normalizedOutput = output.Replace(":", "", StringComparison.Ordinal).ToLowerInvariant();
            StringAssert.Contains(normalizedOutput, parsed.Sha256Fingerprint);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
