using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>One app version as the review page shows it. Secret NAMES only, never a value.</summary>
public sealed record AppVersionResponse(
    string Hash, string Description, string InputSchema, IReadOnlyList<string> SecretNames, string Code, string Tests,
    string TestOutput, IReadOnlyList<string> Packages, DateTimeOffset CreatedAt);

public sealed record AppResponse(string Name, AppVersionResponse? Approved, AppVersionResponse? Pending, string? BuildError);

public sealed record AppsResponse(IReadOnlyList<AppResponse> Apps, IReadOnlyList<string> SecretNames);

/// <summary>Approve or reject exactly the version that was seen.</summary>
public sealed record AppDecisionRequest(string? Hash);

public sealed record AppTestRequest(string? Input);

public sealed record AppTestResponse(string Status, int ExitCode, string Output, string Error);

/// <summary>The body of <c>PUT /api/app-secrets/{name}</c>. Write-only: it is encrypted and never echoed.</summary>
public sealed record AppSecretRequest(string? Value);

/// <summary>
/// Settings &gt; Apps (ADR 0182): list, approve or reject by hash, test run, delete, and the write-only secrets. All 404
/// when apps are off. Approval here protects against mistakes and injected text; it is NOT a boundary against code that
/// can call this host itself.
/// </summary>
public static partial class AgentApi
{
    private static void MapAppEndpoints(IEndpointRouteBuilder app)
    {
        MapAppReviewEndpoints(app);
        MapAppSecretEndpoints(app);
    }

    private static void MapAppReviewEndpoints(IEndpointRouteBuilder app)
    {
        var apps = app.MapGroup("/api/apps").AddEndpointFilter(RequireAppsAsync);

        apps.MapGet("", async (IGrainFactory grains, HttpContext http) =>
        {
            var snapshot = await grains.GetGrain<IUserAppsGrain>(http.GetUserId()).GetAsync();
            return Results.Json(new AppsResponse(
                [.. snapshot.Apps.Select(a => new AppResponse(a.Name, View(a.Approved), View(a.Pending), a.BuildError))],
                snapshot.SecretNames));
        });

        apps.MapPost("/{name}/approve", async (string name, AppDecisionRequest request, IGrainFactory grains, HttpContext http) =>
            Decision(await grains.GetGrain<IUserAppsGrain>(http.GetUserId()).ApproveAsync(name, request.Hash ?? "")));

        apps.MapPost("/{name}/reject", async (string name, AppDecisionRequest request, IGrainFactory grains, HttpContext http) =>
            Decision(await grains.GetGrain<IUserAppsGrain>(http.GetUserId()).RejectAsync(name, request.Hash ?? "")));

        // The APPROVED version only: this hands the app its real secrets.
        apps.MapPost("/{name}/test", async (string name, AppTestRequest request, IServiceProvider services, HttpContext http) =>
        {
            var result = await services.GetRequiredService<IAppService>()
                .RunAsync(http.GetUserId(), name, request.Input ?? "", cancellationToken: http.RequestAborted);
            return Results.Json(new AppTestResponse(result.Status.ToString(), result.ExitCode, result.Output, result.Error));
        });

        apps.MapDelete("/{name}", async (string name, IGrainFactory grains, HttpContext http) =>
            await grains.GetGrain<IUserAppsGrain>(http.GetUserId()).DeleteAsync(name) ? Results.NoContent() : Results.NotFound());
    }

    private static void MapAppSecretEndpoints(IEndpointRouteBuilder app)
    {
        var secrets = app.MapGroup("/api/app-secrets").AddEndpointFilter(RequireAppsAsync);

        secrets.MapPut("/{name}", async (string name, AppSecretRequest request, IServiceProvider services, IGrainFactory grains, HttpContext http) =>
        {
            var value = request.Value ?? "";
            if (value.Length is < AppLimits.MinSecretValueLength or > AppLimits.MaxSecretValueLength)
            {
                return AppProblem($"A secret is {AppLimits.MinSecretValueLength} to {AppLimits.MaxSecretValueLength} characters.");
            }

            var ciphertext = services.GetRequiredService<IAppSecretProtector>().Protect(value);
            return await grains.GetGrain<IUserAppsGrain>(http.GetUserId()).SetSecretAsync(name, ciphertext) is { } problem
                ? AppProblem(problem)
                : Results.NoContent();
        });

        secrets.MapDelete("/{name}", async (string name, IGrainFactory grains, HttpContext http) =>
        {
            await grains.GetGrain<IUserAppsGrain>(http.GetUserId()).DeleteSecretAsync(name);
            return Results.NoContent();
        });
    }

    private static async ValueTask<object?> RequireAppsAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next) =>
        context.HttpContext.RequestServices.GetService<IAppService>() is null ? Results.NotFound() : await next(context);

    private static IResult AppProblem(string problem) =>
        Results.Text(problem, "text/plain", statusCode: StatusCodes.Status400BadRequest);

    private static IResult Decision(AppDecisionResult result) => result switch
    {
        AppDecisionResult.Done => Results.NoContent(),
        AppDecisionResult.Stale => Results.Text(
            "The draft changed since you opened it. Reload and review it again.", "text/plain",
            statusCode: StatusCodes.Status409Conflict),
        _ => Results.NotFound(),
    };

    private static AppVersionResponse? View(AppVersion? version) => version is null
        ? null
        : new AppVersionResponse(
            version.Hash, version.Description, version.InputSchema, version.SecretNames, version.Code, version.Tests,
            version.TestOutput, AppSourceValidation.Packages(version.Code), version.CreatedAt);
}
