namespace AutoGeniusSync.Services;

// ─────────────────────────────────────────────────────────────
// ERP CALL WINDOWS (set by Cogxim / AutoGenius ERP): calls to the ERP are allowed ONLY inside these IST windows.
//   appsettings: "Sync": { "ErpWindowsIst": [ "07:00-08:00", "19:00-20:00" ] }
// Empty / missing = no restriction (old behaviour).
// Used by the scheduler (when to start, when to stop) and by ErpApiService as a hard gate: no ERP request
// is ever sent outside a window, whatever starts it (timer, manual endpoint, backfill).
// ─────────────────────────────────────────────────────────────
public static class ErpWindow
{
    private static readonly TimeSpan IstOffset = new(5, 30, 0);

    // How long before the window end no NEW ERP work is started (an in-flight call can still finish).
    public static readonly TimeSpan StopBeforeEnd = TimeSpan.FromMinutes(2);

    public sealed record Window(TimeSpan StartIst, TimeSpan EndIst);

    public static List<Window> Parse(IConfiguration config)
    {
        var list = new List<Window>();
        var items = config.GetSection("Sync:ErpWindowsIst").Get<string[]>() ?? Array.Empty<string>();
        foreach (var raw in items)
        {
            var parts = (raw ?? "").Split('-', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && TimeSpan.TryParse(parts[0], out var s) && TimeSpan.TryParse(parts[1], out var e)
                && s >= TimeSpan.Zero && e <= TimeSpan.FromDays(1) && e > s)
                list.Add(new Window(s, e));
        }
        return list.OrderBy(w => w.StartIst).ToList();
    }

    public static bool IsRestricted(IConfiguration config) => Parse(config).Count > 0;

    // End (UTC) of the window that is open at nowUtc; null = no window open now.
    // Without configured windows this returns DateTime.MaxValue (always open).
    public static DateTime? CurrentWindowEndUtc(IConfiguration config, DateTime nowUtc)
    {
        var windows = Parse(config);
        if (windows.Count == 0) return DateTime.MaxValue;
        var nowIst = nowUtc + IstOffset;
        var tod = nowIst.TimeOfDay;
        foreach (var w in windows)
            if (tod >= w.StartIst && tod < w.EndIst)
                return nowIst.Date + w.EndIst - IstOffset;
        return null;
    }

    // Start (UTC) of the window that is open at nowUtc; null = none open (or no windows configured).
    public static DateTime? CurrentWindowStartUtc(IConfiguration config, DateTime nowUtc)
    {
        var nowIst = nowUtc + IstOffset;
        foreach (var w in Parse(config))
            if (nowIst.TimeOfDay >= w.StartIst && nowIst.TimeOfDay < w.EndIst)
                return nowIst.Date + w.StartIst - IstOffset;
        return null;
    }

    public static bool IsOpen(IConfiguration config, DateTime nowUtc) => CurrentWindowEndUtc(config, nowUtc) != null;

    // Start (UTC) of the next window after nowUtc (for log messages).
    public static DateTime? NextWindowStartUtc(IConfiguration config, DateTime nowUtc)
    {
        var windows = Parse(config);
        if (windows.Count == 0) return null;
        var nowIst = nowUtc + IstOffset;
        for (var day = 0; day <= 1; day++)
            foreach (var w in windows)
            {
                var startIst = nowIst.Date.AddDays(day) + w.StartIst;
                if (startIst > nowIst) return startIst - IstOffset;
            }
        return null;
    }

    public static string Describe(IConfiguration config)
    {
        var w = Parse(config);
        return w.Count == 0 ? "no restriction" : string.Join(", ", w.Select(x => $"{x.StartIst:hh\\:mm}-{x.EndIst:hh\\:mm} IST"));
    }
}
