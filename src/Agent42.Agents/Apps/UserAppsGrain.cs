using Orleans.Runtime;

namespace Agent42.Agents;

[GenerateSerializer]
[Alias("Agent42.Agents.UserAppsState")]
public sealed class UserAppsState
{
    [Id(0)] public List<UserApp> Apps { get; set; } = [];
    [Id(1)] public Dictionary<string, string> Secrets { get; set; } = new(StringComparer.Ordinal);
    [Id(2)] public int Revision { get; set; }
}

/// <inheritdoc cref="IUserAppsGrain"/>
public sealed class UserAppsGrain(
    [PersistentState("apps", AgentGrain.StorageProviderName)] IPersistentState<UserAppsState> state)
    : Grain, IUserAppsGrain
{
    private List<UserApp> Apps => state.State.Apps;

    public Task<UserAppsSnapshot> GetAsync() => Task.FromResult(new UserAppsSnapshot(
        [.. Apps.OrderBy(a => a.Name, StringComparer.Ordinal)],
        [.. state.State.Secrets.Keys.Order(StringComparer.Ordinal)],
        state.State.Revision));

    public Task<UserApp?> GetAppAsync(string name) => Task.FromResult(Find(name));

    public async Task<string?> SaveDraftAsync(string name, AppVersion version)
    {
        if (!AppNames.IsApp(name))
        {
            return "An app name is a lower-case letter followed by up to 39 lower-case letters, digits or underscores.";
        }

        if (version.Problem() is { } problem)
        {
            return problem;
        }

        var app = Find(name);
        if (app is null && Apps.Count >= AppLimits.MaxApps)
        {
            return $"You already have {AppLimits.MaxApps} apps. Delete one first.";
        }

        // A draft identical to what runs needs no review.
        var pending = app?.Approved?.Hash == version.Hash ? null : version;
        Put((app ?? new UserApp { Name = name }) with { Pending = pending, BuildError = null });
        await state.WriteStateAsync();
        return null;
    }

    public async Task RecordBuildErrorAsync(string name, string error)
    {
        var app = Find(name);
        if (!AppNames.IsApp(name) || (app is null && Apps.Count >= AppLimits.MaxApps))
        {
            return;
        }

        var text = error.Length > AppLimits.MaxBuildErrorChars ? error[..AppLimits.MaxBuildErrorChars] : error;
        Put((app ?? new UserApp { Name = name }) with { BuildError = text });
        await state.WriteStateAsync();
    }

    public async Task<AppDecisionResult> ApproveAsync(string name, string hash)
    {
        var app = Find(name);
        if (app?.Pending is not { } pending)
        {
            return AppDecisionResult.NotFound;
        }

        if (pending.Hash != hash)
        {
            return AppDecisionResult.Stale;
        }

        Put(app with { Approved = pending, Pending = null, BuildError = null, FailureReported = false });
        state.State.Revision++;
        await state.WriteStateAsync();
        return AppDecisionResult.Done;
    }

    public async Task<AppDecisionResult> RejectAsync(string name, string hash)
    {
        var app = Find(name);
        if (app?.Pending is not { } pending)
        {
            return AppDecisionResult.NotFound;
        }

        if (pending.Hash != hash)
        {
            return AppDecisionResult.Stale;
        }

        if (app.Approved is null)
        {
            Apps.Remove(app);
        }
        else
        {
            Put(app with { Pending = null });
        }

        await state.WriteStateAsync();
        return AppDecisionResult.Done;
    }

    public async Task<bool> DeleteAsync(string name)
    {
        if (Apps.RemoveAll(a => a.Name == name) == 0)
        {
            return false;
        }

        state.State.Revision++;
        await state.WriteStateAsync();
        return true;
    }

    public async Task<bool> RecordScheduledRunAsync(string name, bool failed)
    {
        if (Find(name) is not { } app || app.FailureReported == failed)
        {
            return false;
        }

        Put(app with { FailureReported = failed });
        await state.WriteStateAsync();
        return failed;
    }

    public async Task<string?> SetSecretAsync(string name, string ciphertext)
    {
        if (!AppNames.IsSecret(name))
        {
            return "A secret name is upper-case letters, digits and underscores, and not PATH, HOME, TMPDIR or DOTNET_*.";
        }

        if (!state.State.Secrets.ContainsKey(name) && state.State.Secrets.Count >= AppLimits.MaxSecretsPerUser)
        {
            return $"You already have {AppLimits.MaxSecretsPerUser} secrets.";
        }

        state.State.Secrets[name] = ciphertext;
        await state.WriteStateAsync();
        return null;
    }

    public async Task DeleteSecretAsync(string name)
    {
        if (state.State.Secrets.Remove(name))
        {
            await state.WriteStateAsync();
        }
    }

    public Task<Dictionary<string, string>> GetSecretCiphertextsAsync(List<string> names) =>
        Task.FromResult(names.Distinct(StringComparer.Ordinal)
            .Where(state.State.Secrets.ContainsKey)
            .ToDictionary(n => n, n => state.State.Secrets[n], StringComparer.Ordinal));

    private UserApp? Find(string name) => Apps.Find(a => a.Name == name);

    private void Put(UserApp app)
    {
        var index = Apps.FindIndex(a => a.Name == app.Name);
        if (index < 0)
        {
            Apps.Add(app);
        }
        else
        {
            Apps[index] = app;
        }
    }
}
