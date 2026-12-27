namespace Agent42.Agents;

/// <summary>
/// One user's apps and app secrets (ADR 0182), keyed by user id. Secrets arrive and leave as ciphertext only: the API
/// encrypts before the grain and the run path decrypts after it.
/// </summary>
public interface IUserAppsGrain : IGrainWithStringKey
{
    Task<UserAppsSnapshot> GetAsync();

    Task<UserApp?> GetAppAsync(string name);

    /// <summary>Stores a version for review. Returns why it was refused, or null.</summary>
    Task<string?> SaveDraftAsync(string name, AppVersion version);

    /// <summary>Records a build that produced no draft. Ignored when a new app would exceed the limit.</summary>
    Task RecordBuildErrorAsync(string name, string error);

    /// <summary>Makes the pending version the runnable one, only if its hash is <paramref name="hash"/>.</summary>
    Task<AppDecisionResult> ApproveAsync(string name, string hash);

    /// <summary>Discards the pending version with that hash. An app with no approved version goes with it.</summary>
    Task<AppDecisionResult> RejectAsync(string name, string hash);

    Task<bool> DeleteAsync(string name);

    /// <summary>Records how a scheduled run ended. True for the first failure since the last success.</summary>
    Task<bool> RecordScheduledRunAsync(string name, bool failed);

    /// <summary>Returns why it was refused, or null.</summary>
    Task<string?> SetSecretAsync(string name, string ciphertext);

    Task DeleteSecretAsync(string name);

    /// <summary>The ciphertexts of those of <paramref name="names"/> that have a value.</summary>
    Task<Dictionary<string, string>> GetSecretCiphertextsAsync(List<string> names);
}
