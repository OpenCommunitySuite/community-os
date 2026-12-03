using CommunityOS.Modules.Community.Infrastructure;
using CommunityOS.Modules.Platform.Infrastructure;

internal static class CommunityBillingWeb
{
    public static void Map(RouteGroupBuilder routes, RegisterAccessStore access, PostgresBillingStore store)
    {
        var billing = routes.MapGroup("/billing/{community:guid}");
        CommunityBudgetWeb.Map(billing, access, store);
        CommunityBillingRecalculationWeb.Map(billing, access, store);
        CommunityOneOffWeb.Map(billing, access, store);
        CommunityPaymentWeb.Map(billing, access, store);
        CommunityBankWeb.Map(billing, access, store);
        billing.MapGet("/water-accounts", (Guid community, HttpContext http, CancellationToken token) =>
            ReadCurrentAsync(access, http, community,
                async () => Results.Ok(await store.WaterBillingAccountsAsync(community, token)), token));
        billing.MapGet("/water-preview", (Guid community, Guid account, DateOnly from, DateOnly until,
            HttpContext http, CancellationToken token) =>
        {
            if (account == Guid.Empty || from == default || from >= until || until > CommunityElectricityWeb.Today())
                return Task.FromResult<IResult>(Results.BadRequest());
            return access.WithAccessAsync<IResult>(http.Request.Cookies[PlatformWeb.Cookie], community, RegisterPermission.ReadBilling,
                async _ => await store.PreviewWaterAsync(community, account, from, until, token) is { } preview
                    ? Results.Ok(preview) : Results.NotFound(), Results.StatusCode(403), token);
        });
        billing.MapGet("/periods", (Guid community, HttpContext http, CancellationToken token) =>
            ReadCurrentAsync(access, http, community,
                async () => Results.Ok(await store.ListPostedPeriodsAsync(community, token)), token));
        billing.MapGet("/periods/{period:guid}/reconciliation", (Guid community, Guid period, HttpContext http, CancellationToken token) =>
            ReadCurrentAsync(access, http, community,
                async () => await store.ReconcilePeriodAsync(community, period, token) is { } lines
                    ? Results.Ok(lines) : Results.NotFound(), token));
        billing.MapGet("/preview", (Guid community, DateOnly from, DateOnly until, DateOnly calculatedOn, DateOnly dueOn,
            bool? includeWater, HttpContext http, CancellationToken token) =>
        {
            var period = new BillingPeriod(from, until, calculatedOn, dueOn);
            if (!Valid(period)) return Task.FromResult<IResult>(Results.BadRequest());
            return access.WithAccessAsync<IResult>(http.Request.Cookies[PlatformWeb.Cookie], community, RegisterPermission.ReadBilling,
                async _ => Results.Ok(await store.PreviewAsync(community, period, token, includeWater == true)), Results.StatusCode(403), token);
        });
        billing.MapGet("/history", (Guid community, DateOnly from, DateOnly until, HttpContext http, CancellationToken token) =>
            ReadCurrentAsync(access, http, community,
                async () => await store.HistoryAsync(community, new(from, until, default, default), token) is { } result
                    ? Results.Ok(result) : Results.NotFound(), token));
        billing.MapPost("/post", (Guid community, PostInput input, HttpContext http, CancellationToken token) =>
        {
            if (input.Period is not { } period || !Valid(period) ||
                input.Digest is not { Length: 64 } digest || !digest.All(character => character is >= '0' and <= '9' or >= 'A' and <= 'F'))
                return Task.FromResult<IResult>(Results.BadRequest());
            return access.WithAccessAsync<IResult>(http.Request.Cookies[PlatformWeb.Cookie], community, RegisterPermission.PostBilling,
                async actor =>
                {
                    var result = await store.PostAsync(community, period, digest, CommunityElectricityWeb.Actor(actor), token, input.IncludeWater);
                    return result.Result is null ? Results.Conflict(result) : Results.Ok(result);
                }, Results.StatusCode(403), token, billing: new(period.From, period.Until, digest));
        });
    }

    internal static Task<IResult> ReadCurrentAsync(RegisterAccessStore access, HttpContext http, Guid community,
        Func<Task<IResult>> read, CancellationToken token) =>
        access.WithAccessAsync<IResult>(http.Request.Cookies[PlatformWeb.Cookie], community, RegisterPermission.ReadBilling,
            _ => http.Request.Query.ContainsKey("asOf")
                ? Task.FromResult<IResult>(Results.BadRequest(new { Outcome = "unsupported_as_of" }))
                : read(), Results.StatusCode(403), token);

    private static bool Valid(BillingPeriod period) => period.From != default && period.From < period.Until &&
        period.Until <= period.CalculatedOn && period.CalculatedOn <= period.DueOn;

    private sealed record PostInput(BillingPeriod? Period, string? Digest, bool IncludeWater = false);
}
