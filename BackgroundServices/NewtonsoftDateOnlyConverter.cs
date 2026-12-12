using System.Globalization;
using Newtonsoft.Json;

namespace AutoGeniusSync.Json;

// MVC reads request bodies with NEWTONSOFT (AddNewtonsoftJson) — the System.Text.Json [JsonConverter] attributes on
// the DTOs are NOT used. Newtonsoft 13.0.3 alone accepts only "yyyy-MM-dd" for DateOnly: "2026-08-13T00:00:00",
// "...Z", "...+05:30", "13-08-2026", "13/08/2026" all FAIL, and with [ApiController] one bad date rejects the
// WHOLE Cogxim batch (400) — job cards silently missing. This converter (registered globally in Program.cs)
// accepts all of them. Timestamps with Z / offset are converted to IST first, so 2026-08-12T18:30:00Z = 13.08.2026.
// Ambiguous "05/12/2026" is read Indian style (dd/MM). A value that is not a date → null (the record is then
// reported as invalid by the controller instead of failing the whole batch).
public sealed class NewtonsoftDateOnlyConverter : JsonConverter
{
    private static readonly TimeZoneInfo Ist = FindIst();
    private static TimeZoneInfo FindIst()
    {
        foreach (var id in new[] { "India Standard Time", "Asia/Kolkata" })
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch { }
        return TimeZoneInfo.CreateCustomTimeZone("IST", TimeSpan.FromMinutes(330), "IST", "IST");
    }

    private static readonly string[] Formats =
    {
        "yyyy-MM-dd", "dd-MM-yyyy", "dd/MM/yyyy", "dd.MM.yyyy", "d-M-yyyy", "d/M/yyyy", "d.M.yyyy",
        "dd-MMM-yyyy", "d-MMM-yyyy", "dd MMM yyyy", "d MMM yyyy", "yyyy/MM/dd", "yyyyMMdd"
    };

    public override bool CanConvert(Type t) => t == typeof(DateOnly) || t == typeof(DateOnly?);

    public static DateOnly? FromDateTime(DateTime dt) => dt.Kind switch
    {
        DateTimeKind.Utc   => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(dt, Ist)),
        DateTimeKind.Local => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(dt.ToUniversalTime(), Ist)),
        _                  => DateOnly.FromDateTime(dt)
    };

    public static DateOnly? Parse(string? s)
    {
        s = s?.Trim();
        if (string.IsNullOrEmpty(s)) return null;
        var datePart = s.Split(' ', 'T')[0];
        if (DateOnly.TryParseExact(datePart, Formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            && !(s.Contains('T') && (s.EndsWith("Z", StringComparison.OrdinalIgnoreCase) || HasOffset(s))))
            return d;
        if (DateOnly.TryParseExact(s, Formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out d)) return d;
        if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto)
            && (s.EndsWith("Z", StringComparison.OrdinalIgnoreCase) || HasOffset(s)))
            return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(dto, Ist).DateTime);
        if (DateTime.TryParse(s, CultureInfo.GetCultureInfo("en-IN"), DateTimeStyles.None, out var dt)) return DateOnly.FromDateTime(dt);
        return null;
    }

    private static bool HasOffset(string s)
    {
        var t = s.IndexOf('T'); if (t < 0) return false;
        var tail = s[(t + 1)..];
        return tail.Contains('+') || tail.LastIndexOf('-') > 0;
    }

    public override object? ReadJson(JsonReader reader, Type objectType, object? existingValue, JsonSerializer serializer)
    {
        DateOnly? v = reader.TokenType switch
        {
            JsonToken.Null or JsonToken.Undefined => null,
            JsonToken.Date => reader.Value switch
            {
                DateTime dt => FromDateTime(dt),
                DateTimeOffset o => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(o, Ist).DateTime),
                _ => null
            },
            JsonToken.String => Parse(reader.Value as string),
            JsonToken.Integer => Parse(Convert.ToString(reader.Value, CultureInfo.InvariantCulture)),   // 20260813
            _ => null
        };
        if (v == null && objectType == typeof(DateOnly)) return default(DateOnly);
        return v;
    }

    public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer)
    {
        if (value is DateOnly d) writer.WriteValue(d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        else writer.WriteNull();
    }
}
