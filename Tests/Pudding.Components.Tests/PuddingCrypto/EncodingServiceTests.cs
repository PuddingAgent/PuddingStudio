using System.Text;
using PuddingCrypto;

namespace PuddingCrypto.Tests;

[TestClass]
[TestCategory("Component.PuddingCrypto")]
[TestCategory("Domain.Foundation")]
public sealed class EncodingServiceTests
{
    // RFC 4648 Section 10 test vectors for Base64.
    [TestMethod]
    [DataRow("", "")]
    [DataRow("f", "Zg==")]
    [DataRow("fo", "Zm8=")]
    [DataRow("foo", "Zm9v")]
    [DataRow("foob", "Zm9vYg==")]
    [DataRow("fooba", "Zm9vYmE=")]
    [DataRow("foobar", "Zm9vYmFy")]
    public void Base64_Rfc4648_Vectors_RoundTrip(string input, string expectedBase64)
    {
        var encoded = EncodingService.EncodeText("base64", input);
        Assert.AreEqual(expectedBase64, encoded);

        var decoded = EncodingService.Decode("base64", encoded);
        Assert.AreEqual(input, decoded.Utf8Text);
    }

    [TestMethod]
    public void Base64Url_Decodes_Both_Padded_And_Unpadded()
    {
        byte[] raw = [0xFB, 0xEF, 0xFF, 0xFE, 0x01];
        var encoded = EncodingService.Encode("base64url", raw);
        Assert.IsFalse(encoded.Contains('+'));
        Assert.IsFalse(encoded.Contains('/'));
        Assert.IsFalse(encoded.Contains('='));

        var decodedUnpadded = EncodingService.Decode("base64url", encoded);
        CollectionAssert.AreEqual(raw, decodedUnpadded.Bytes);

        var padded = encoded + new string('=', (4 - encoded.Length % 4) % 4);
        var decodedPadded = EncodingService.Decode("base64url", padded);
        CollectionAssert.AreEqual(raw, decodedPadded.Bytes);
    }

    [TestMethod]
    public void Base58_Known_Vectors_And_LeadingZeros()
    {
        Assert.AreEqual("JxF12TrwUP45BMd", EncodingService.EncodeText("base58", "Hello World"));
        Assert.AreEqual("Hello World", EncodingService.Decode("base58", "JxF12TrwUP45BMd").Utf8Text);

        byte[] withZeros = [0x00, 0x00, 0x01, 0x02];
        var encoded = EncodingService.Encode("base58", withZeros);
        Assert.IsTrue(encoded.StartsWith("11", StringComparison.Ordinal));
        CollectionAssert.AreEqual(withZeros, EncodingService.Decode("base58", encoded).Bytes);
    }

    [TestMethod]
    public void Base58Check_WithVersion_RoundTrip_And_CorruptChecksum_Fails()
    {
        byte[] hash160 = Convert.FromHexString("00010966776006953D5567439E5E39F86A0D273BEE")[1..];
        var encoded = EncodingService.Encode("base58check", hash160, versionByte: 0x00);
        Assert.AreEqual("16UwLL9Risc3QfPqBUvKofHmBQ7wMtjvM", encoded);

        var decoded = EncodingService.Decode("base58check", encoded);
        Assert.AreEqual((byte)0x00, decoded.VersionByte);
        CollectionAssert.AreEqual(hash160, decoded.Bytes[1..]);

        // Flip last character -> checksum must fail.
        var tampered = encoded[..^1] + (encoded[^1] == 'M' ? 'N' : 'M');
        Assert.ThrowsExactly<FormatException>(() => EncodingService.Decode("base58check", tampered));
    }

    [TestMethod]
    public void Hex_Url_UnicodeEscape_HtmlEntity_RoundTrips()
    {
        // Hex
        var hex = EncodingService.EncodeText("hex", "Pudding!");
        Assert.AreEqual("50756464696e6721", hex);
        Assert.AreEqual("Pudding!", EncodingService.Decode("hex", "0x" + hex.ToUpperInvariant()).Utf8Text);

        // URL
        var urlInput = "hello world & 你好=100%";
        var urlEncoded = EncodingService.EncodeText("url", urlInput);
        Assert.AreEqual(urlInput, EncodingService.Decode("url", urlEncoded).Utf8Text);

        // Unicode escape (\uXXXX and \xXX)
        var uniInput = "中文ABC";
        var uniEncoded = EncodingService.EncodeText("unicode_escape", uniInput);
        StringAssert.Contains(uniEncoded, @"\u4e2d");
        Assert.AreEqual(uniInput, EncodingService.Decode("unicode_escape", uniEncoded).Utf8Text);
        Assert.AreEqual("AB", EncodingService.Decode("unicode_escape", @"\x41\x42").Utf8Text);

        // HTML entity
        var htmlInput = "<script>alert('a&b')</script>";
        var htmlEncoded = EncodingService.EncodeText("html_entity", htmlInput);
        StringAssert.Contains(htmlEncoded, "&amp;");
        Assert.AreEqual(htmlInput, EncodingService.Decode("html_entity", htmlEncoded).Utf8Text);
        Assert.AreEqual("A", EncodingService.Decode("html_entity", "&#x41;").Utf8Text);
    }

    [TestMethod]
    public void JwtDecode_Parses_Header_And_Payload_Without_Verifying()
    {
        var header = EncodingService.EncodeBase64Url(Encoding.UTF8.GetBytes("""{"alg":"HS256","typ":"JWT"}"""));
        var payload = EncodingService.EncodeBase64Url(Encoding.UTF8.GetBytes("""{"sub":"u-1","role":"admin"}"""));
        var token = $"{header}.{payload}.fake_sig_not_verified";

        var result = EncodingService.DecodeJwt(token);
        Assert.IsFalse(result.SignatureVerified);
        Assert.AreEqual("HS256", result.Header.GetProperty("alg").GetString());
        Assert.AreEqual("u-1", result.Payload.GetProperty("sub").GetString());
        Assert.AreEqual("fake_sig_not_verified", result.SignatureBase64Url);
    }
}
