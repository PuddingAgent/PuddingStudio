using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Reflection.Emit;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Security;
using PuddingCode.Swarm;
using PuddingRuntime.Services.Skills;

namespace PuddingRuntimeTests.Services;

[TestClass]
public sealed class SkillPackageDownloadServiceTests
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();
    private static readonly SkillPackageInfo Package = new()
    {
        SkillPackageId = "test", Name = "test", Version = "1.0.0-rc.1", DownloadUrl = "https://example.org/test.zip"
    };

    [TestCleanup]
    public void Cleanup() => _directory.Delete(true);

    [TestMethod]
    [DataRow("../outside", "1")]
    [DataRow("a/b", "1")]
    [DataRow("con", "1")]
    [DataRow("test", "..")]
    [DataRow("test", "1\\2")]
    [DataRow("test", "1\n")]
    public async Task InvalidNamesNeverDownloadOrDelete(string id, string version)
    {
        var outside = Directory.CreateDirectory(Path.Combine(_directory.FullName, "outside"));
        var service = Service(() => throw new AssertFailedException());
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            service.InstallAsync(Package with { SkillPackageId = id, Version = version }, default));
        Assert.IsTrue(Directory.Exists(outside.FullName));
        Assert.IsFalse(Directory.Exists(service.Root));
    }

    [TestMethod]
    public async Task RejectsOversizedOrUnsafeDownloads()
    {
        var service = Service(() => new ByteArrayContent([]) { Headers = { ContentLength = SkillPackageDownloadService.MaxDownloadBytes + 1L } });
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            service.InstallAsync(Package with { DownloadUrl = "https://169.254.169.254/" }, default));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => service.InstallAsync(Package, default));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            SkillArchive.CopyAsync(new MemoryStream(new byte[5]), Stream.Null, 4, default));
        Assert.ThrowsExactly<InvalidDataException>(() => SkillArchive.Child(service.Root, "../skills-other/x"));
    }

    [TestMethod]
    [DataRow("../outside")]
    [DataRow("/absolute")]
    [DataRow(@"C:\absolute")]
    [DataRow(@"a\..\outside")]
    [DataRow("x:stream")]
    [DataRow("link", 0xa000)]
    [DataRow("link", 0, 1024)]
    public async Task InvalidZipOnlyCleansStaging(string name, int mode = 0, int flags = 0)
    {
        var service = Service(() => Zip(z =>
        {
            z.CreateEntry("partial");
            z.CreateEntry(name).ExternalAttributes = mode << 16 | flags;
        }));
        var existing = Directory.CreateDirectory(Path.Combine(service.Root, Package.SkillPackageId));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => service.InstallAsync(Package, default));
        Assert.IsTrue(Directory.Exists(existing.FullName));
        Assert.HasCount(1, Directory.GetFileSystemEntries(service.Root));
        Assert.IsEmpty(Directory.GetFileSystemEntries(existing.FullName));
    }

    [TestMethod]
    [DataRow(TarEntryType.SymbolicLink)]
    [DataRow(TarEntryType.HardLink)]
    public async Task RejectsTarLinks(TarEntryType type)
    {
        var service = Service(() => Tar(new PaxTarEntry(type, "link") { LinkName = "target" }));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => service.InstallAsync(Package, default));
        Assert.IsEmpty(Directory.GetFileSystemEntries(service.Root));
    }

    [TestMethod]
    public async Task RejectsOversizedZipAndTooManyEntries()
    {
        var service = Service(() => Zip(z =>
        {
            for (int i = 0; i <= SkillArchive.MaxEntries; i++) z.CreateEntry($"file-{i}");
        }));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => service.InstallAsync(Package, default));
        service = Service(() => Zip(z =>
        {
            using var stream = z.CreateEntry("large", CompressionLevel.Fastest).Open();
            var buffer = new byte[1024 * 1024];
            for (int i = 0; i <= SkillArchive.MaxFile / buffer.Length; i++) stream.Write(buffer);
        }));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => service.InstallAsync(Package, default));
        Assert.IsEmpty(Directory.GetFileSystemEntries(service.Root));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task PublishesCompletePackageOnce(bool tar)
    {
        var calls = 0;
        var service = Service(() =>
        {
            calls++;
            return tar ? Tar(new PaxTarEntry(TarEntryType.RegularFile, "./a/readme") { DataStream = new MemoryStream([42]) })
                : Zip(z => { using var output = z.CreateEntry("a/readme").Open(); output.WriteByte(42); });
        });
        await service.InstallAsync(Package, default);
        await service.InstallAsync(Package, default);
        Assert.AreEqual(1, calls);
        Assert.AreEqual(42, File.ReadAllBytes(Path.Combine(service.Root, "test/a/readme"))[0]);
    }

    [TestMethod]
    public void ContractValidatorUsesOnlyMetadata()
    {
        var name = "PuddingCode" + Guid.NewGuid().ToString("N");
        var assembly = new PersistedAssemblyBuilder(new AssemblyName(name), typeof(object).Assembly);
        var type = assembly.DefineDynamicModule(name).DefineType("Worker", TypeAttributes.Public);
        type.DefineMethod("Run", MethodAttributes.Static | MethodAttributes.Public, typeof(void), Type.EmptyTypes)
            .GetILGenerator().Emit(OpCodes.Ret);
        type.CreateType();
        assembly.Save(Path.Combine(_directory.FullName, name + ".dll"));
        var contract = new Contract { Id = "test", Files = [], Symbols = ["Worker.Run"], Specification = "" };
        var validator = new ContractValidator();
        Assert.IsTrue(validator.ValidateContract(contract, _directory.FullName).IsValid);
        Assert.IsFalse(validator.ValidateContract(contract with { Symbols = ["Worker.Missing"] }, _directory.FullName).IsValid);
        Assert.IsFalse(AppDomain.CurrentDomain.GetAssemblies().Any(a => !a.IsDynamic && a.GetName().Name == name));
    }

    private SkillPackageDownloadService Service(Func<HttpContent> response) =>
        new(new SkillResponseFactory(response), NullLogger<SkillPackageDownloadService>.Instance)
            { Root = Path.Combine(_directory.FullName, "skills") };

    private sealed class SkillResponseFactory(Func<HttpContent> response) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = response() });
    }

    private static HttpContent Zip(Action<ZipArchive> build)
    {
        using var data = new MemoryStream();
        using (var zip = new ZipArchive(data, ZipArchiveMode.Create)) build(zip);
        return new ByteArrayContent(data.ToArray());
    }

    private static HttpContent Tar(TarEntry entry)
    {
        using var data = new MemoryStream();
        using (var gzip = new GZipStream(data, CompressionMode.Compress))
        using (var writer = new TarWriter(gzip)) writer.WriteEntry(entry);
        return new ByteArrayContent(data.ToArray());
    }
}

[TestClass]
public sealed class OutboundUrlSafetyPolicyTests
{
    [TestMethod]
    [DataRow("file:///tmp/test")]
    [DataRow("ftp://example.org/")]
    [DataRow("https://user@example.org")]
    [DataRow("https://169.254.169.254")]
    [DataRow("https://[::ffff:169.254.169.254]")]
    [DataRow("https://[::1]")]
    [DataRow("https://localhost.")]
    [DataRow("https://127.1")]
    [DataRow("https://[fe80::1]")]
    [DataRow("https://[fd00:ec2::254]")]
    [DataRow("https://example.org:0")]
    [DataRow("https://example.org:10596")]
    [DataRow("https://example.org:8199")]
    [DataRow("https://example.org:8200")]
    public void UnsafeDestinationsAreDeniedEverywhere(string url)
    {
        foreach (var policy in new[] { OutboundUrlSafetyPolicy.Public, OutboundUrlSafetyPolicy.HomeAssistant, OutboundUrlSafetyPolicy.SkillDownload })
            Assert.IsFalse(policy.Allows(new Uri(url)));
    }

    [TestMethod]
    public void LanAndRedirectRulesAreExplicit()
    {
        var lan = new Uri("http://192.168.1.2:8123");
        Assert.IsTrue(OutboundUrlSafetyPolicy.HomeAssistant.Allows(lan));
        Assert.IsFalse(OutboundUrlSafetyPolicy.Public.Allows(lan));
        Assert.IsFalse(OutboundUrlSafetyPolicy.SkillDownload.Allows(new Uri("http://example.org")));
        Assert.IsTrue(OutboundUrlSafetyPolicy.SkillDownload.Allows(new Uri("https://example.org")));
        using var transport = new SocketsHttpHandler();
        using var handler = OutboundUrlSafetyPolicy.Public.CreateHandler(transport);
        Assert.IsTrue(OutboundUrlSafetyPolicy.Public.Allows(new Uri("https://example.org:8080")));
        Assert.IsFalse(transport.AllowAutoRedirect);
        Assert.IsFalse(transport.UseCookies);
        Assert.IsFalse(transport.UseProxy);
        Assert.IsNull(transport.SslOptions.RemoteCertificateValidationCallback);
        Assert.IsNotNull(transport.ConnectCallback);
    }
}
