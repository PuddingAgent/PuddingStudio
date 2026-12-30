using Microsoft.AspNetCore.Builder;
using PuddingCode.Configuration;
using PuddingPlatform;

namespace PuddingAgent.Services;

public static partial class PuddingServiceCollectionExtensions
{
    private static void AddBootstrapServices(
        WebApplicationBuilder builder,
        PuddingDataPaths dataPaths)
    {
        // ── Bootstrap 初始化 ─────────────────────────────────
        var stateFilePath = Path.Combine(dataPaths.RuntimeRoot, "bootstrap-state.json");

        if (!File.Exists(stateFilePath))
        {
            var secretBytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            var secret = Convert.ToBase64String(secretBytes);
            var initialState = System.Text.Json.JsonSerializer.Serialize(new
            {
                Bootstrap = new { Secret = secret, Initialized = false }
            });
            File.WriteAllText(stateFilePath, initialState);
        }

        builder.Configuration.AddJsonFile(stateFilePath, optional: true, reloadOnChange: true);
        builder.Services.AddBootstrapServices(stateFilePath);
    }
}
