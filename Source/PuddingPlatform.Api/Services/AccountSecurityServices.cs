using PuddingAuthentication;
using PuddingPlatform.Utils;

namespace PuddingPlatform.Services;

public sealed record PasswordChallenge(MfaAccount Account, string PasswordHash);

public static class AccountSecurityServices
{
    public static void AddAccountSecurity(this IServiceCollection services,
        IConfiguration config, string dataRoot)
    {
        services.AddSingleton<LoginBruteForceGuard>();
        services.AddSingleton(sp => new PasskeyService(sp.GetRequiredService<UserMfaStore>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System,
            config["Auth:WebAuthn:RpId"] ?? "localhost",
            config.GetSection("Auth:WebAuthn:AllowedOrigins").Get<string[]>() ?? []));
        services.AddSingleton(sp => new UserMfaStore(dataRoot,
            PuddingJwtSettings.FromConfiguration(config).Key, PasswordHasher.Hash,
            PasswordHasher.Verify, sp.GetService<TimeProvider>() ?? TimeProvider.System));
        services.AddSingleton(sp => new MfaChallengeStore<PasswordChallenge>(
            sp.GetService<TimeProvider>() ?? TimeProvider.System));
    }
}
