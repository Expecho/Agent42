using System.ComponentModel;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Agent42.Agents;

/// <summary>
/// The app tools of one chat (ADR 0182): <c>build_app</c> and <c>list_apps</c> under the <c>app_builder</c> key, and one
/// <c>app_{name}</c> per approved app whose <c>app:{name}</c> key is listed explicitly.
///
/// <para>Authoring is allow-listed: only a browser-streamed, non-incognito turn (<see cref="AuthoringRefusal"/>). The run
/// functions re-check the selection and the approved version at call time.</para>
/// </summary>
public sealed class AppTools(
    IGrainFactory grains, IAppService? apps, IAppBuilder? builder, ILogger logger, string userId, string conversationId,
    Func<(string Model, IChatClientFactory Factory)> model)
{
    public AITool[] AuthoringFunctions() => apps is null ? [] :
    [
        .. builder is null
            ? Array.Empty<AITool>()
            : [AIFunctionFactory.Create(BuildAsync, name: AppToolLimits.BuildName, description: AppToolLimits.BuildDescription)],
        AIFunctionFactory.Create(ListAsync, name: AppToolLimits.ListName, description: AppToolLimits.ListDescription),
    ];

    /// <summary>One function per app in <paramref name="approved"/> that <paramref name="selected"/> lists.</summary>
    public IEnumerable<AITool> RunFunctions(IEnumerable<UserApp> approved, Func<string, bool> selected) =>
        apps is null
            ? []
            : approved.Where(a => a.Approved is not null && selected(a.Name))
                .OrderBy(a => a.Name, StringComparer.Ordinal)
                .Select(a => RunFunction(a.Name, a.Approved!, selected));

    private AITool RunFunction(string name, AppVersion version, Func<string, bool> selected)
    {
        var hash = version.Hash;
        async Task<string> RunAsync([Description("The app's input.")] string input)
        {
            // A mail-watch turn never runs an app (ADR 0162), whatever wraps the tool.
            if (TurnContext.CurrentOrClosed is { IsClosed: true } or { DraftOnly: true } || !selected(name))
            {
                return $"The app '{name}' can't be run here.";
            }

            try
            {
                return AppToolLimits.Frame(name, await apps!.RunAsync(userId, name, input ?? "", hash));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Running the app {App} failed.", name);
                return $"I could not run the app '{name}'.";
            }
        }

        return AIFunctionFactory.Create(
            RunAsync, name: AppToolLimits.RunPrefix + name,
            description: $"Run the user's own approved app '{name}': {version.Description} Input: {version.InputSchema}");
    }

    private async Task<string> BuildAsync(
        [Description("A lower-case name: letters, digits and underscores.")] string name,
        [Description("The complete specification of what the app does.")] string specification)
    {
        if (AuthoringRefusal() is { } refusal)
        {
            return refusal;
        }

        try
        {
            var (modelId, factory) = model();
            var problem = await builder!.StartAsync(
                new AppBuildRequest(userId, conversationId, name ?? "", specification ?? "", modelId, factory));
            return problem ?? $"The build of '{name}' started and takes a few minutes. When it is ready the user reviews and "
                + "approves it in Settings > Apps. Don't wait or poll for it; tell the user.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Starting the build of app {App} failed.", name);
            return "I could not start the build.";
        }
    }

    private async Task<string> ListAsync()
    {
        if (AuthoringRefusal() is { } refusal)
        {
            return refusal;
        }

        var snapshot = await grains.GetGrain<IUserAppsGrain>(userId).GetAsync();
        return snapshot.Apps.Count == 0
            ? "The user has no apps yet."
            : string.Join('\n', snapshot.Apps.Select(Describe));
    }

    // Never the build error: it holds what unapproved code printed.
    private static string Describe(UserApp app)
    {
        var state = (app.Approved, app.Pending) switch
        {
            (not null, not null) => "approved, with a change waiting for review",
            (not null, null) => "approved",
            (null, not null) => "waiting for review",
            _ => "the last build failed (see Settings > Apps)",
        };
        // Only a description the user approved: a draft's is the builder's unreviewed text.
        return $"{app.Name}: {state}. {app.Approved?.Description}".TrimEnd();
    }

    /// <summary>Why this turn may not write or schedule apps, or null. An allow-list: a browser turn that is saved.</summary>
    public static string? AuthoringRefusal()
    {
        var turn = TurnContext.CurrentOrClosed;
        return turn is { Interactive: true, Ephemeral: false, IsClosed: false }
            ? null
            : "Apps can only be written or scheduled from a normal chat in the web app, not from this run.";
    }
}
