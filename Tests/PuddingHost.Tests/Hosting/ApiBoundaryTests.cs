using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;
using PuddingAgent.Connectors;
using PuddingAgent.Controllers;
using PuddingCode.Platform;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Security;
using PuddingPlatform.Services;

namespace PuddingHost.Tests.Hosting;

public sealed class ApiBoundaryTests : IDisposable
{
    private readonly SymmetricSecurityKey _jwt = new(RandomNumberGenerator.GetBytes(32));
    private readonly string _machine = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly IHost _host;
    private TestServer Server => _host.GetTestServer();

    public ApiBoundaryTests()
    {
        _host = new HostBuilder().ConfigureWebHost(web => web.UseTestServer().ConfigureServices(services =>
        {
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { [SkillHubApiKeyAuthentication.ApiKeyConfigKey] = _machine }).Build());
            services.AddSingleton<WebSocketConnector>();
            services.AddControllers().AddApplicationPart(typeof(KeyVaultController).Assembly)
                .AddApplicationPart(typeof(WebSocketController).Assembly);
            services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                .AddJwtBearer(options => options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidIssuer = "test", ValidAudience = "test", IssuerSigningKey = _jwt
                })
                .AddScheme<SkillHubApiKeyOptions, SkillHubApiKeyAuthenticationHandler>(
                    SkillHubApiKeyAuthentication.Scheme, _ => { });
            services.AddAuthorization(options => options.AddPolicy(SkillHubApiPolicyNames.SkillHubClient, policy =>
                policy.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme, SkillHubApiKeyAuthentication.Scheme)
                    .RequireAuthenticatedUser()));
        }).Configure(app =>
        {
            app.UseWebSockets();
            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            // 对管理端点只执行实际路由和授权，放行后短路，避免读写业务数据。
            app.Use(async (context, next) =>
            {
                var action = context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>();
                if (action != null && action.ControllerTypeInfo.AsType() != typeof(WebSocketController))
                    context.Response.StatusCode = StatusCodes.Status204NoContent;
                else
                    await next();
            });
            app.UseEndpoints(routes => routes.MapControllers());
        })).Start();
    }

    public void Dispose() => _host.Dispose();

    private string Token(string role) => new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
        "test", "test", [new Claim(ClaimTypes.NameIdentifier, "server-user"), new Claim(ClaimTypes.Role, role)],
        expires: DateTime.UtcNow.AddMinutes(5), signingCredentials: new SigningCredentials(_jwt, SecurityAlgorithms.HmacSha256)));

    private async Task<HttpStatusCode> Status(string method, string path, string? role = null, string? machine = null)
    {
        using var client = Server.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (role != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(role));
        if (machine != null) request.Headers.Add(SkillHubApiKeyAuthentication.HeaderName, machine);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    [Fact]
    public async Task SensitiveControllers_OnlyAcceptAdminJwt()
    {
        foreach (var (method, path) in new[]
        {
            ("GET", "/api/keyvault/secrets"), ("GET", "/api/keyvault/usage"), ("POST", "/api/keyvault/secrets"),
            ("GET", "/api/keyvault/secrets/id"), ("PUT", "/api/keyvault/secrets/id"), ("DELETE", "/api/keyvault/secrets/id"),
            ("POST", "/api/keyvault/inject"), ("POST", "/api/keyvault/strip"),
            ("GET", "/api/roles"), ("GET", "/api/roles/id"), ("POST", "/api/roles"),
            ("PUT", "/api/roles/id"), ("DELETE", "/api/roles/id"),
            ("GET", "/api/channel-providers"), ("PUT", "/api/channel-providers/id"),
            ("GET", "/api/skill-packages"), ("GET", "/api/skill-packages/id"), ("POST", "/api/skill-packages"),
            ("PUT", "/api/skill-packages/id"), ("PUT", "/api/skill-packages/id/file"),
            ("DELETE", "/api/skill-packages/id"), ("GET", "/api/skill-packages/id/download-url")
        })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await Status(method, path));
            Assert.Equal(HttpStatusCode.Forbidden, await Status(method, path, "user"));
            Assert.Equal(HttpStatusCode.Unauthorized, await Status(method, path, machine: _machine));
            Assert.Equal(HttpStatusCode.NoContent, await Status(method, path, "admin"));
        }
    }

    [Fact]
    public async Task SkillHub_WritesRequireAdminOrVerifiedMachine()
    {
        const string hub = "/api/skill-hub/";
        Assert.Equal(HttpStatusCode.NoContent, await Status("GET", hub + "skills", "user"));
        foreach (var (method, suffix) in new[]
        {
            ("POST", "skills"), ("POST", "skills/id/versions"), ("PATCH", "skills/id"),
            ("DELETE", "skills/id"), ("POST", "installs")
        })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await Status(method, hub + suffix));
            Assert.Equal(HttpStatusCode.Forbidden, await Status(method, hub + suffix, "user"));
            Assert.Equal(HttpStatusCode.Forbidden, await Status(method, hub + suffix, "user", "invalid"));
            Assert.Equal(HttpStatusCode.NoContent, await Status(method, hub + suffix, "admin"));
            Assert.Equal(HttpStatusCode.NoContent, await Status(method, hub + suffix, machine: _machine));
        }
    }

    [Fact]
    public async Task WebSocket_OnlyHandshakeIdentityReachesGateway()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, await Status("GET", "/ws/connect"));
        var events = new List<PuddingIngressEnvelope>();
        await Server.Services.GetRequiredService<WebSocketConnector>().StartAsync(new ConnectorContext
        {
            Log = _ => { },
            OnEventReceived = (evt, _) => { events.Add(evt); return Task.CompletedTask; }
        });
        var client = Server.CreateWebSocketClient();
        client.ConfigureRequest = request =>
        {
            request.Headers.Authorization = "Bearer " + Token("user");
            request.Headers.Origin = "http://localhost";
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var socket = await client.ConnectAsync(new Uri("ws://localhost/ws/connect"), timeout.Token);
        foreach (var frame in new[] { """{"type":"auth","user":"other"}""", """{"type":"chat","content":"test"}""" })
            await socket.SendAsync(Encoding.UTF8.GetBytes(frame).AsMemory(), WebSocketMessageType.Text, true, timeout.Token);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", timeout.Token);
        var evt = Assert.Single(events);
        Assert.Equal("server-user", evt.UserExternalId);
        Assert.Equal("server-user", evt.Metadata["authenticatedUser"]);
        Assert.Equal("test", evt.MessageText);
    }

    [Fact]
    public void KeyVault_RequiresDirectLoopbackByDefault()
    {
        var http = new DefaultHttpContext();
        http.Request.Path = "/api/keyvault";
        Assert.True(ApiSurfacePolicy.ShouldBlock(http));
        http.Request.Path = "/API/KEYVAULT/secrets";
        http.Connection.RemoteIpAddress = IPAddress.Loopback.MapToIPv6();
        Assert.False(ApiSurfacePolicy.ShouldBlock(http));
        http.Request.Headers["X-Forwarded-For"] = "203.0.113.1";
        Assert.True(ApiSurfacePolicy.ShouldBlock(http));
        http.Request.Headers.Clear();
        http.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.1");
        Assert.True(ApiSurfacePolicy.ShouldBlock(http));
        http.Request.Path = "/api/keyvault-other";
        Assert.False(ApiSurfacePolicy.ShouldBlock(http));
    }

    [Fact]
    public async Task PackageVersion_AcceptsReleaseAndPrereleaseBeforeLookingUpPackage()
    {
        await using var db = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var controller = new SkillPackageApiController(db, null!, NullLogger<SkillPackageApiController>.Instance);
        foreach (var version in new[] { "1.0.0", "2.1.3-rc.1+build.5", new string('a', 64) })
        {
            var update = await controller.UpdateFile("missing", version, null!, default);
            Assert.IsType<Microsoft.AspNetCore.Mvc.NotFoundResult>(update.Result);
        }
    }

    [Fact]
    public async Task PackageVersion_RejectsInvalidSegmentsBeforeDatabaseOrStorageAccess()
    {
        var controller = new SkillPackageApiController(null!, null!, NullLogger<SkillPackageApiController>.Instance);
        foreach (var version in new[] { "", " ", ".", "..", "1..0", "1/2", "1\\2", "1%2f2", "1\n", new string('1', 65) })
        {
            var update = await controller.UpdateFile("id", version, null!, default);
            var upload = await controller.Upload("id", "name", null, version, null, null!, default);
            Assert.IsType<Microsoft.AspNetCore.Mvc.BadRequestObjectResult>(update.Result);
            Assert.IsType<Microsoft.AspNetCore.Mvc.BadRequestObjectResult>(upload.Result);
        }
    }
}
