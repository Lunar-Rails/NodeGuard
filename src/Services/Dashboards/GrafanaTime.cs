/*
 * NodeGuard
 * Copyright (C) 2023  Elenpay
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Affero General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU Affero General Public License for more details.
 *
 * You should have received a copy of the GNU Affero General Public License
 * along with this program.  If not, see http://www.gnu.org/licenses/.
 *
 */

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace NodeGuard.Services.Dashboards;

/// <summary>A dashboard time range: the raw text the user picked and the instants it resolves to.</summary>
public sealed record DashboardTimeRange(string RawFrom, string RawTo, DateTime From, DateTime To)
{
    public bool IsRelative => GrafanaTime.IsRelative(RawFrom) || GrafanaTime.IsRelative(RawTo);

    public static DashboardTimeRange Resolve(string rawFrom, string rawTo, DateTime nowUtc, TimeZoneInfo? timeZone = null)
    {
        // Browser (and therefore Grafana) times have millisecond precision.
        nowUtc = GrafanaTime.TruncateToMilliseconds(nowUtc);
        var from = GrafanaTime.Parse(rawFrom, nowUtc, roundUp: false, timeZone)
                   ?? throw new FormatException($"Invalid time '{rawFrom}'");
        var to = GrafanaTime.Parse(rawTo, nowUtc, roundUp: true, timeZone)
                 ?? throw new FormatException($"Invalid time '{rawTo}'");
        return new DashboardTimeRange(rawFrom, rawTo, GrafanaTime.TruncateToMilliseconds(from), GrafanaTime.TruncateToMilliseconds(to));
    }
}

/// <summary>Grafana date math ("now-7d", "now/d", ISO dates, epoch ms) and interval helpers.</summary>
public static class GrafanaTime
{
    private static readonly Regex DateMathOp = new(@"\G(?:(?<op>[+-])(?<num>\d+)?(?<unit>[smhdwMy])|/(?<round>[smhdwMy]))", RegexOptions.Compiled);

    public static DateTime TruncateToMilliseconds(DateTime value) =>
        new(value.Ticks - value.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);

    public static bool IsRelative(string raw) => raw.TrimStart().StartsWith("now", StringComparison.Ordinal);

    public static DateTime? Parse(string raw, DateTime nowUtc, bool roundUp, TimeZoneInfo? timeZone = null)
    {
        raw = raw.Trim();
        if (raw.Length == 0) return null;

        if (raw.StartsWith("now", StringComparison.Ordinal))
        {
            return ApplyDateMath(nowUtc, raw[3..], roundUp, timeZone ?? TimeZoneInfo.Utc);
        }

        if (Regex.IsMatch(raw, @"^\d{8,}$") && long.TryParse(raw, out var epochMs))
        {
            return DateTime.UnixEpoch.AddMilliseconds(epochMs);
        }

        if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed))
        {
            return DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
        }

        return null;
    }

    private static DateTime? ApplyDateMath(DateTime nowUtc, string math, bool roundUp, TimeZoneInfo timeZone)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, timeZone);
        var index = 0;
        while (index < math.Length)
        {
            var match = DateMathOp.Match(math, index);
            if (!match.Success) return null;
            if (match.Groups["round"].Success)
            {
                local = Round(local, match.Groups["round"].Value[0], roundUp);
            }
            else
            {
                var amount = match.Groups["num"].Success ? int.Parse(match.Groups["num"].Value, CultureInfo.InvariantCulture) : 1;
                if (match.Groups["op"].Value == "-") amount = -amount;
                local = Add(local, match.Groups["unit"].Value[0], amount);
            }

            index += match.Length;
        }

        return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), timeZone);
    }

    private static DateTime Add(DateTime value, char unit, int amount) => unit switch
    {
        's' => value.AddSeconds(amount),
        'm' => value.AddMinutes(amount),
        'h' => value.AddHours(amount),
        'd' => value.AddDays(amount),
        'w' => value.AddDays(7 * amount),
        'M' => value.AddMonths(amount),
        'y' => value.AddYears(amount),
        _ => value,
    };

    private static DateTime Round(DateTime value, char unit, bool roundUp)
    {
        DateTime start = unit switch
        {
            's' => new DateTime(value.Year, value.Month, value.Day, value.Hour, value.Minute, value.Second),
            'm' => new DateTime(value.Year, value.Month, value.Day, value.Hour, value.Minute, 0),
            'h' => new DateTime(value.Year, value.Month, value.Day, value.Hour, 0, 0),
            'd' => value.Date,
            'w' => value.Date.AddDays(-(int)value.DayOfWeek),
            'M' => new DateTime(value.Year, value.Month, 1),
            'y' => new DateTime(value.Year, 1, 1),
            _ => value,
        };
        if (!roundUp) return start;
        return Add(start, unit, 1).AddMilliseconds(-1);
    }

    /// <summary>Grafana's roundInterval (packages/grafana-data rangeutil.ts).</summary>
    public static long RoundInterval(double interval)
    {
        long[][] table =
        {
            new long[] { 10, 1 }, new long[] { 15, 10 }, new long[] { 35, 20 }, new long[] { 75, 50 },
            new long[] { 150, 100 }, new long[] { 350, 200 }, new long[] { 750, 500 }, new long[] { 1500, 1000 },
            new long[] { 3500, 2000 }, new long[] { 7500, 5000 }, new long[] { 12500, 10000 }, new long[] { 17500, 15000 },
            new long[] { 25000, 20000 }, new long[] { 45000, 30000 }, new long[] { 90000, 60000 }, new long[] { 210000, 120000 },
            new long[] { 450000, 300000 }, new long[] { 750000, 600000 }, new long[] { 1050000, 900000 },
            new long[] { 1500000, 1200000 }, new long[] { 2700000, 1800000 }, new long[] { 5400000, 3600000 },
            new long[] { 9000000, 7200000 }, new long[] { 16200000, 10800000 }, new long[] { 32400000, 21600000 },
            new long[] { 86400000, 43200000 }, new long[] { 604800000, 86400000 }, new long[] { 1814400000, 604800000 },
            new long[] { 3628800000, 2592000000 },
        };
        foreach (var row in table)
        {
            if (interval < row[0]) return row[1];
        }

        return 31536000000;
    }

    /// <summary>Grafana's calculateInterval: range / resolution, rounded, never below the panel's min interval.</summary>
    public static long CalculateIntervalMs(DateTime from, DateTime to, int resolution, string? minInterval)
    {
        var lowLimit = string.IsNullOrWhiteSpace(minInterval) ? 1 : IntervalToMs(minInterval!);
        var interval = RoundInterval((to - from).TotalMilliseconds / Math.Max(1, resolution));
        return Math.Max(interval, lowLimit);
    }

    /// <summary>Grafana's intervalToMs/describeInterval ("30m", "1h", "1d", "1w", "1M", "1y", "500ms").</summary>
    public static long IntervalToMs(string interval)
    {
        var match = Regex.Match(interval.Trim(), @"^(\d+(?:\.\d+)?)(ms|s|m|h|d|w|M|y)$");
        if (!match.Success)
        {
            throw new FormatException($"Invalid interval '{interval}'");
        }

        var count = double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        long unit = match.Groups[2].Value switch
        {
            "ms" => 1,
            "s" => 1000,
            "m" => 60_000,
            "h" => 3_600_000,
            "d" => 86_400_000,
            "w" => 604_800_000,
            "M" => 2_592_000_000,
            "y" => 31_536_000_000,
            _ => 1,
        };
        return (long)(count * unit);
    }

    /// <summary>The Grafana SDK's gtime.FormatInterval, used for the text of $__interval.</summary>
    public static string FormatInterval(long intervalMs)
    {
        const long second = 1000, minute = 60 * second, hour = 60 * minute, day = 24 * hour, year = 365 * day;
        if (intervalMs >= year) return $"{intervalMs / year}y";
        if (intervalMs >= day) return $"{intervalMs / day}d";
        if (intervalMs >= hour) return $"{intervalMs / hour}h";
        if (intervalMs >= minute) return $"{intervalMs / minute}m";
        if (intervalMs >= second) return $"{intervalMs / second}s";
        if (intervalMs >= 1) return $"{intervalMs}ms";
        return "1ms";
    }

    /// <summary>The Grafana SDK's gtime.ParseInterval: d/w/M/y are calendar units from now (UTC), the rest is a Go duration.</summary>
    public static TimeSpan ParseGoInterval(string text, DateTime nowUtc)
    {
        var date = Regex.Match(text, @"^(\d+)([dwMy])$");
        if (date.Success)
        {
            var n = int.Parse(date.Groups[1].Value, CultureInfo.InvariantCulture);
            return date.Groups[2].Value switch
            {
                "d" => nowUtc.AddDays(n) - nowUtc,
                "w" => nowUtc.AddDays(n * 7) - nowUtc,
                "M" => nowUtc.AddMonths(n) - nowUtc,
                _ => nowUtc.AddYears(n) - nowUtc,
            };
        }

        return ParseGoDuration(text);
    }

    /// <summary>Go's time.ParseDuration ("1h30m", "500ms", "1.5h").</summary>
    public static TimeSpan ParseGoDuration(string text)
    {
        var matches = Regex.Matches(text, @"(\d+(?:\.\d*)?|\.\d+)(ns|us|µs|ms|s|m|h)");
        if (matches.Count == 0 || string.Concat(matches.Select(m => m.Value)) != text)
        {
            throw new FormatException($"time: invalid duration \"{text}\"");
        }

        double ticks = 0;
        foreach (Match m in matches)
        {
            var value = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            ticks += m.Groups[2].Value switch
            {
                "ns" => value / 100,
                "us" or "µs" => value * 10,
                "ms" => value * TimeSpan.TicksPerMillisecond,
                "s" => value * TimeSpan.TicksPerSecond,
                "m" => value * TimeSpan.TicksPerMinute,
                _ => value * TimeSpan.TicksPerHour,
            };
        }

        return TimeSpan.FromTicks((long)Math.Round(ticks));
    }

    /// <summary>Go's time.RFC3339Nano for a UTC instant (fraction without trailing zeros).</summary>
    public static string FormatRfc3339Nano(DateTime utc)
    {
        utc = utc.Kind == DateTimeKind.Utc ? utc : utc.ToUniversalTime();
        var text = utc.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        var fractionTicks = utc.Ticks % TimeSpan.TicksPerSecond;
        if (fractionTicks != 0)
        {
            text += "." + (fractionTicks * 100).ToString("D9", CultureInfo.InvariantCulture).TrimEnd('0');
        }

        return text + "Z";
    }

    /// <summary>
    /// Go's %v for a float64 (strconv 'g' with the shortest precision): shortest round-trip digits, exponent
    /// form when the decimal exponent is below -4 or at least 6. E.g. 10800 → "10800", 2592000 → "2.592e+06".
    /// </summary>
    public static string FormatGoFloat(double value)
    {
        if (double.IsNaN(value)) return "NaN";
        if (double.IsPositiveInfinity(value)) return "+Inf";
        if (double.IsNegativeInfinity(value)) return "-Inf";
        if (value == 0) return double.IsNegative(value) ? "-0" : "0";

        var negative = value < 0;
        var (digits, decimalPoint) = Digits(Math.Abs(value).ToString("R", CultureInfo.InvariantCulture));

        var exponent = decimalPoint - 1;
        var sb = new StringBuilder();
        if (negative) sb.Append('-');
        if (exponent < -4 || exponent >= 6)
        {
            // %e with the shortest mantissa
            sb.Append(digits[0]);
            if (digits.Length > 1)
            {
                sb.Append('.').Append(digits, 1, digits.Length - 1);
            }

            sb.Append('e').Append(exponent < 0 ? '-' : '+');
            var exp = Math.Abs(exponent);
            sb.Append(exp < 10 ? "0" + exp : exp.ToString(CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        if (decimalPoint <= 0)
        {
            sb.Append("0.").Append('0', -decimalPoint).Append(digits);
        }
        else if (decimalPoint >= digits.Length)
        {
            sb.Append(digits).Append('0', decimalPoint - digits.Length);
        }
        else
        {
            sb.Append(digits, 0, decimalPoint).Append('.').Append(digits, decimalPoint, digits.Length - decimalPoint);
        }

        return sb.ToString();
    }

    /// <summary>Significant digits and decimal point position of a round-trip ("R") number.</summary>
    internal static (string Digits, int DecimalPoint) Digits(string roundTrip)
    {
        var mantissa = roundTrip;
        var exponent = 0;
        var e = roundTrip.IndexOfAny(new[] { 'E', 'e' });
        if (e >= 0)
        {
            mantissa = roundTrip[..e];
            exponent = int.Parse(roundTrip[(e + 1)..], CultureInfo.InvariantCulture);
        }

        var dot = mantissa.IndexOf('.');
        var intPart = dot >= 0 ? mantissa[..dot] : mantissa;
        var fracPart = dot >= 0 ? mantissa[(dot + 1)..] : string.Empty;
        var all = intPart + fracPart;
        var decimalPoint = intPart.Length + exponent;
        var trimmedLeading = all.TrimStart('0');
        decimalPoint -= all.Length - trimmedLeading.Length;
        var digits = trimmedLeading.TrimEnd('0');
        if (digits.Length == 0) digits = "0";
        return (digits, decimalPoint);
    }
}
