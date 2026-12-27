using Agent42.Agents;

namespace Agent42.Backend;

/// <inheritdoc cref="IAppService"/>
public sealed class AppService(IGrainFactory grains, IAppRunner runner, IAppSecretProtector protector) : IAppService
{
    public async Task<AppRunResult> RunAsync(
        string userId, string name, string input, string? expectedHash = null, CancellationToken cancellationToken = default)
    {
        var apps = grains.GetGrain<IUserAppsGrain>(userId);
        var approved = (await apps.GetAppAsync(name))?.Approved;
        if (approved is null)
        {
            return Refused($"There is no approved app named '{name}'.");
        }

        if (expectedHash is not null && approved.Hash != expectedHash)
        {
            return Refused($"The app '{name}' changed since this turn started. Try again.");
        }

        if (input.Length > AppLimits.MaxInputChars)
        {
            return Refused($"The input is over {AppLimits.MaxInputChars} characters.");
        }

        var ciphertexts = await apps.GetSecretCiphertextsAsync(approved.SecretNames);
        var secrets = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var secretName in approved.SecretNames)
        {
            if (!ciphertexts.TryGetValue(secretName, out var ciphertext) || protector.Unprotect(ciphertext) is not { } value)
            {
                return Refused($"The secret '{secretName}' has no value. Set it in Settings > Apps.");
            }

            secrets[secretName] = value;
        }

        return await runner.RunAsync(new AppRunRequest(approved.Code, input, secrets), cancellationToken);
    }

    private static AppRunResult Refused(string reason) => new(AppRunStatus.Refused, -1, "", reason);
}
