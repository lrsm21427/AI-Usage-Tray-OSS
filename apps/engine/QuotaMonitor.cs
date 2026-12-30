using System.Globalization;

namespace CodexTray;

internal sealed class QuotaMonitor
{
    private readonly QuotaHistory history = new();
    private readonly QuotaPace pace = new();
    public string? Error => history.Error;

    // Observe actual account polls, never UI ticks. Local records can fill missing days.
    public Quota[] Observe(Account? account, LocalReport local, bool record)
    {
        if (account == null) return [];
        var now = DateTimeOffset.Now;
        history.Update(account, now, persist: record);
        if (local.Quotas.Count > 0) history.Update(account, now, local.Quotas, persist: record);
        return account.Limits.Select(limit =>
        {
            var days = history.Daily(limit);
            var rate = pace.Observe(account.AccountId ?? account.Identity, limit, now);
            double? budget = limit.Reset is { } reset && reset > now ? limit.Remaining / (reset - now).TotalHours : null;
            var forecast = QuotaHistory.Forecast(limit, days, now);
            return new Quota(limit.Id, limit.Name, limit.Remaining,
                limit.Reset?.LocalDateTime.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "",
                rate, budget, forecast?.Label ?? "", days.OrderBy(d => d.Key).Select(d =>
                    new DailyUse(d.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), d.Value.Points, d.Value.Partial)).ToArray());
        }).ToArray();
    }
}
