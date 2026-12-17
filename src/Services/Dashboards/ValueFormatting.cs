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
using System.Text.Json.Nodes;

namespace NodeGuard.Services.Dashboards;

public sealed record FormattedValue(string Text, string? Prefix = null, string? Suffix = null)
{
    public override string ToString() => (Prefix ?? string.Empty) + Text + (Suffix ?? string.Empty);
}

/// <summary>
/// Port of Grafana's value formats (valueFormats.ts, symbolFormatters.ts, arithmeticFormatters.ts) for the
/// units the dashboard uses, with JavaScript number-to-string semantics so the text matches.
/// </summary>
public static class ValueFormatter
{
    /// <summary>Grafana's currencyBTC uses "฿"; the in-app view uses the Bitcoin sign.</summary>
    public const string BitcoinSymbol = "₿";

    public static readonly IReadOnlySet<string> SupportedUnits = new HashSet<string>
    {
        "none", "short", "percent", "percentunit", "locale", "currencyBTC", "string", "sats",
    };

    public static FormattedValue Format(string? unit, double value, int? decimals, CultureInfo? locale = null)
    {
        switch (unit)
        {
            case null or "" or "none":
                return new FormattedValue(ToFixed(value, decimals));
            case "short":
                return ScaledUnits(1000, new[] { "", " K", " Mil", " Bil", " Tri", " Quadr", " Quint", " Sext", " Sept" }, value, decimals);
            case "percent":
                return new FormattedValue(ToFixed(value, decimals), Suffix: "%");
            case "percentunit":
                return new FormattedValue(ToFixed(100 * value, decimals), Suffix: "%");
            case "locale":
                return new FormattedValue(Locale(value, decimals, locale ?? CultureInfo.InvariantCulture));
            case "currencyBTC":
                return Currency(BitcoinSymbol, value, decimals);
            case "string":
                return new FormattedValue(JsNumber(value));
            default:
                if (unit.StartsWith("suffix:", StringComparison.Ordinal))
                {
                    return new FormattedValue(ToFixed(value, decimals), Suffix: " " + unit[7..]);
                }

                if (unit.StartsWith("prefix:", StringComparison.Ordinal))
                {
                    return new FormattedValue(ToFixed(value, decimals), Prefix: unit[7..]);
                }

                // Unknown units are rendered as a custom suffix, like Grafana's toFixedUnit(id).
                return new FormattedValue(ToFixed(value, decimals), Suffix: " " + unit);
        }
    }

    /// <summary>Grafana's toFixed.</summary>
    public static string ToFixed(double value, int? decimals)
    {
        if (double.IsPositiveInfinity(value)) return "∞";
        if (double.IsNegativeInfinity(value)) return "-∞";
        if (double.IsNaN(value)) return "NaN";
        var dec = decimals ?? DecimalsForValue(value);
        if (value == 0)
        {
            return 0d.ToString("F" + Math.Clamp(dec, 0, 100), CultureInfo.InvariantCulture);
        }

        var factor = dec != 0 ? Math.Pow(10, Math.Max(0, dec)) : 1;
        var formatted = JsNumber(JsRound(value * factor) / factor);
        if (formatted.Contains('e')) return formatted;
        var decimalPos = formatted.IndexOf('.');
        var precision = decimalPos == -1 ? 0 : formatted.Length - decimalPos - 1;
        if (precision < dec)
        {
            var zeros = JsNumber(factor);
            var pad = zeros.Length > 1 ? zeros.Substring(1, Math.Min(zeros.Length - 1, dec - precision)) : string.Empty;
            return (precision > 0 ? formatted : formatted + ".") + pad;
        }

        return formatted;
    }

    /// <summary>Grafana's getDecimalsForValue.</summary>
    public static int DecimalsForValue(double value)
    {
        var abs = Math.Abs(value);
        var log10 = Math.Floor(Math.Log(abs) / Math.Log(10));
        var dec = -log10 + 1;
        var magn = Math.Pow(10, -dec);
        var norm = abs / magn;
        if (norm > 2.25) ++dec;
        if (value % 1 == 0) dec = 0;
        return (int)Math.Max(0, dec);
    }

    private static FormattedValue ScaledUnits(double factor, string[] units, double size, int? decimals, int offset = 0)
    {
        if (double.IsInfinity(size) || double.IsNaN(size)) return new FormattedValue(JsNumber(size));
        var siIndex = size == 0 ? 0 : (int)Math.Floor(Math.Log10(Math.Abs(size)) / Math.Log10(factor));
        var suffix = units[Math.Clamp(offset + siIndex, 0, units.Length - 1)];
        var scaled = size / Math.Pow(factor, Math.Clamp(siIndex, -offset, units.Length - offset - 1));
        return new FormattedValue(ToFixed(scaled, decimals), Suffix: suffix);
    }

    private static FormattedValue Currency(string symbol, double value, int? decimals)
    {
        var negative = value < 0;
        if (negative) value = Math.Abs(value);
        var scaled = ScaledUnits(1000, new[] { "", "K", "M", "B", "T" }, value, decimals);
        var prefix = negative ? "-" + symbol : symbol;
        return scaled with { Prefix = prefix };
    }

    /// <summary>Number.toLocaleString(locale, { maximumFractionDigits: decimals ?? 3 }).</summary>
    public static string Locale(double value, int? decimals, CultureInfo culture)
    {
        if (double.IsNaN(value)) return "NaN";
        if (double.IsInfinity(value)) return value > 0 ? "∞" : "-∞";
        var maxFraction = Math.Clamp(decimals ?? 3, 0, 20);
        var rounded = Math.Round(value, maxFraction, MidpointRounding.AwayFromZero);
        var pattern = "#,##0" + (maxFraction > 0 ? "." + new string('#', maxFraction) : string.Empty);
        return rounded.ToString(pattern, culture);
    }

    /// <summary>JavaScript Math.round: halves round up towards +∞.</summary>
    public static double JsRound(double value)
    {
        var floor = Math.Floor(value);
        return value - floor >= 0.5 ? floor + 1 : floor;
    }

    /// <summary>JavaScript Number.prototype.toString() for a double.</summary>
    public static string JsNumber(double value)
    {
        if (double.IsNaN(value)) return "NaN";
        if (double.IsPositiveInfinity(value)) return "Infinity";
        if (double.IsNegativeInfinity(value)) return "-Infinity";
        if (value == 0) return "0";
        var negative = value < 0;
        var roundTrip = Math.Abs(value).ToString("R", CultureInfo.InvariantCulture);
        var (digits, n) = ShortestDigits(roundTrip);
        var k = digits.Length;
        var sb = new StringBuilder();
        if (negative) sb.Append('-');
        if (k <= n && n <= 21)
        {
            sb.Append(digits).Append('0', n - k);
        }
        else if (0 < n && n <= 21)
        {
            sb.Append(digits, 0, n).Append('.').Append(digits, n, k - n);
        }
        else if (-6 < n && n <= 0)
        {
            sb.Append("0.").Append('0', -n).Append(digits);
        }
        else
        {
            var e = n - 1;
            sb.Append(digits[0]);
            if (k > 1) sb.Append('.').Append(digits, 1, k - 1);
            sb.Append('e').Append(e < 0 ? '-' : '+').Append(Math.Abs(e).ToString(CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    private static (string Digits, int DecimalPoint) ShortestDigits(string roundTrip)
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
        var point = intPart.Length + exponent;
        var trimmed = all.TrimStart('0');
        point -= all.Length - trimmed.Length;
        var digits = trimmed.TrimEnd('0');
        return (digits.Length == 0 ? "0" : digits, point);
    }
}

/// <summary>Grafana light-theme visualization colors (themes/createVisualizationColors.ts) and color schemes.</summary>
public static class GrafanaColors
{
    public const string Fallback = "#808080";
    public const string TextColor = "rgba(36, 41, 46, 1)";
    public const string PanelBackground = "#FFFFFF";

    private static readonly Dictionary<string, string> ByName = new()
    {
        ["super-light-red"] = "#FF7383",
        ["light-red"] = "#F2495C",
        ["red"] = "#E02F44",
        ["semi-dark-red"] = "#C4162A",
        ["dark-red"] = "#AD0317",
        ["super-light-orange"] = "#FFB357",
        ["light-orange"] = "#FF9830",
        ["orange"] = "#FF780A",
        ["semi-dark-orange"] = "#FA6400",
        ["dark-orange"] = "#E55400",
        ["super-light-yellow"] = "#FFEE52",
        ["light-yellow"] = "#FADE2A",
        ["yellow"] = "#F2CC0C",
        ["semi-dark-yellow"] = "#E0B400",
        ["dark-yellow"] = "#CC9D00",
        ["super-light-green"] = "#96D98D",
        ["light-green"] = "#73BF69",
        ["green"] = "#56A64B",
        ["semi-dark-green"] = "#37872D",
        ["dark-green"] = "#19730E",
        ["super-light-blue"] = "#8AB8FF",
        ["light-blue"] = "#5794F2",
        ["blue"] = "#3274D9",
        ["semi-dark-blue"] = "#1F60C4",
        ["dark-blue"] = "#1250B0",
        ["super-light-purple"] = "#CA95E5",
        ["light-purple"] = "#B877D9",
        ["purple"] = "#A352CC",
        ["semi-dark-purple"] = "#8F3BB8",
        ["dark-purple"] = "#7C2EA3",
        ["transparent"] = "rgba(255, 255, 255, 0)",
        ["panel-bg"] = PanelBackground,
        ["text"] = TextColor,
    };

    private static readonly Dictionary<string, string> NativeColors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["magenta"] = "#ff00ff",
        ["fuchsia"] = "#ff00ff",
        ["white"] = "#ffffff",
        ["black"] = "#000000",
        ["gray"] = "#808080",
        ["grey"] = "#808080",
        ["silver"] = "#c0c0c0",
        ["maroon"] = "#800000",
        ["olive"] = "#808000",
        ["lime"] = "#00ff00",
        ["aqua"] = "#00ffff",
        ["cyan"] = "#00ffff",
        ["teal"] = "#008080",
        ["navy"] = "#000080",
        ["pink"] = "#ffc0cb",
        ["brown"] = "#a52a2a",
        ["gold"] = "#ffd700",
        ["indigo"] = "#4b0082",
        ["violet"] = "#ee82ee",
    };

    /// <summary>Grafana's classic palette (light theme names resolved).</summary>
    public static readonly IReadOnlyList<string> ClassicPalette = new[]
    {
        "green", "semi-dark-yellow", "blue", "orange", "red", "purple", "dark-green", "dark-yellow", "dark-blue", "dark-orange",
        "dark-red", "dark-purple", "super-light-green", "super-light-yellow", "super-light-blue", "super-light-orange",
        "super-light-red", "super-light-purple", "#447EBC", "#C15C17", "#890F02", "#0A437C", "#6D1F62", "#584477", "#B7DBAB",
        "#F4D598", "#70DBED", "#F9BA8F", "#F29191", "#82B5D8", "#E5A8E2", "#AEA2E0", "#629E51", "#E5AC0E", "#64B0C8", "#E0752D",
        "#BF1B00", "#0A50A1", "#962D82", "#614D93", "#9AC48A", "#F2C96D", "#65C5DB", "#F9934E", "#EA6460", "#5195CE", "#D683CE",
        "#806EB7", "#3F6833", "#967302", "#2F575E", "#99440A", "#58140C", "#052B51", "#511749", "#3F2B5B", "#E0F9D7", "#FCEACA",
        "#CFFAFF", "#F9E2D2", "#FCE2DE", "#BADFF4", "#F9D9F9", "#DEDAF7",
    }.Select(Resolve).ToArray();

    private static readonly Dictionary<string, string[]> ContinuousSchemes = new()
    {
        ["continuous-GrYlRd"] = new[] { "green", "yellow", "red" },
        ["continuous-RdYlGr"] = new[] { "red", "yellow", "green" },
        ["continuous-BlYlRd"] = new[] { "dark-blue", "super-light-yellow", "dark-red" },
        ["continuous-YlRd"] = new[] { "super-light-yellow", "dark-red" },
        ["continuous-BlPu"] = new[] { "blue", "purple" },
        ["continuous-YlBl"] = new[] { "super-light-yellow", "dark-blue" },
        ["continuous-blues"] = new[] { "panel-bg", "dark-blue" },
        ["continuous-reds"] = new[] { "panel-bg", "dark-red" },
        ["continuous-greens"] = new[] { "panel-bg", "dark-green" },
        ["continuous-purples"] = new[] { "panel-bg", "dark-purple" },
    };

    public static bool IsContinuous(string? mode) => mode is not null && ContinuousSchemes.ContainsKey(mode);

    /// <summary>theme.visualization.getColorByName.</summary>
    public static string Resolve(string? name)
    {
        if (string.IsNullOrEmpty(name)) return Fallback;
        if (ByName.TryGetValue(name, out var color)) return color;
        if (name[0] == '#') return name;
        if (name.Contains("rgb", StringComparison.Ordinal)) return name;
        return NativeColors.TryGetValue(name, out var native) ? native : name;
    }

    public static string PaletteColor(int seriesIndex) => ClassicPalette[((seriesIndex % ClassicPalette.Count) + ClassicPalette.Count) % ClassicPalette.Count];

    /// <summary>d3 interpolateRgbBasis over a continuous scheme, as Grafana's continuous color modes use.</summary>
    public static string Continuous(string mode, double percent)
    {
        var colors = ContinuousSchemes[mode].Select(c => ParseRgb(Resolve(c))).ToArray();
        var t = double.IsNaN(percent) ? 0 : percent;
        var r = Basis(colors.Select(c => c.R).ToArray(), t);
        var g = Basis(colors.Select(c => c.G).ToArray(), t);
        var b = Basis(colors.Select(c => c.B).ToArray(), t);
        return $"rgb({Clamp(r)}, {Clamp(g)}, {Clamp(b)})";
    }

    private static int Clamp(double v) => (int)Math.Max(0, Math.Min(255, ValueFormatter.JsRound(v)));

    private static double Basis(double[] values, double t)
    {
        var n = values.Length - 1;
        int i;
        if (t <= 0)
        {
            t = 0;
            i = 0;
        }
        else if (t >= 1)
        {
            t = 1;
            i = n - 1;
        }
        else
        {
            i = (int)Math.Floor(t * n);
        }

        var v1 = values[i];
        var v2 = values[i + 1];
        var v0 = i > 0 ? values[i - 1] : 2 * v1 - v2;
        var v3 = i < n - 1 ? values[i + 2] : 2 * v2 - v1;
        var t1 = (t - (double)i / n) * n;
        var t2 = t1 * t1;
        var t3 = t2 * t1;
        return ((1 - 3 * t1 + 3 * t2 - t3) * v0 + (4 - 6 * t2 + 3 * t3) * v1 + (1 + 3 * t1 + 3 * t2 - 3 * t3) * v2 + t3 * v3) / 6;
    }

    private static (double R, double G, double B) ParseRgb(string color)
    {
        if (color.StartsWith('#') && color.Length >= 7)
        {
            return (System.Convert.ToInt32(color.Substring(1, 2), 16), System.Convert.ToInt32(color.Substring(3, 2), 16), System.Convert.ToInt32(color.Substring(5, 2), 16));
        }

        var numbers = System.Text.RegularExpressions.Regex.Matches(color, @"[\d.]+").Select(m => double.Parse(m.Value, CultureInfo.InvariantCulture)).ToArray();
        return numbers.Length >= 3 ? (numbers[0], numbers[1], numbers[2]) : (128, 128, 128);
    }
}

public sealed record DisplayValue(string Text, double Numeric, string? Prefix, string? Suffix, string Color, double? Percent)
{
    public string Formatted => (Prefix ?? string.Empty) + Text + (Suffix ?? string.Empty);
}

/// <summary>Port of Grafana's getDisplayProcessor (field/displayProcessor.ts) plus its color scale.</summary>
public static class DisplayProcessor
{
    public static DisplayValue Display(DataField field, object? value, DisplayContext context)
    {
        var config = field.Config;
        var unit = config.Unit;
        var isTime = field.Type == DataFieldType.Time;
        if (field.Type == DataFieldType.String && string.IsNullOrEmpty(unit)) unit = "string";

        double numeric = value switch
        {
            double d => d,
            bool b => b ? 1 : 0,
            DateTime t => (t - DateTime.UnixEpoch).TotalMilliseconds,
            string s when unit != "string" && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => double.NaN,
        };

        string? text = null;
        string? prefix = null;
        string? suffix = null;
        string? color = null;
        double? percent = null;

        if (config.Mappings is { Count: > 0 } mappings)
        {
            var mapped = ValueMappings.Resolve(mappings, value);
            if (mapped is not null)
            {
                if (mapped.Value.Text is not null) text = mapped.Value.Text;
                if (mapped.Value.Color is not null) color = GrafanaColors.Resolve(mapped.Value.Color);
            }
        }

        if (!double.IsNaN(numeric))
        {
            if (text is null && value is not bool)
            {
                if (isTime && value is DateTime time)
                {
                    text = context.FormatDateTime(time);
                }
                else
                {
                    var formatted = ValueFormatter.Format(unit, numeric, config.Decimals, context.Culture);
                    text = formatted.Text;
                    prefix = formatted.Prefix;
                    suffix = formatted.Suffix;
                }
            }

            if (color is null)
            {
                var scale = Scale(field, numeric);
                color = scale.Color;
                percent = scale.Percent;
            }
        }

        if (text is null)
        {
            text = value switch
            {
                null => string.Empty,
                bool b => b ? "true" : "false",
                double d => ValueFormatter.JsNumber(d),
                DateTime t => context.FormatDateTime(t),
                _ => value.ToString() ?? string.Empty,
            };
            if (text.Length == 0 && config.NoValue is { } noValue)
            {
                text = noValue;
            }
        }

        if (color is null)
        {
            var scale = Scale(field, double.NegativeInfinity);
            color = scale.Color;
            percent = scale.Percent;
        }

        return new DisplayValue(text, numeric, prefix, suffix, color, percent);
    }

    /// <summary>getScaleCalculator: percent within the field range and the color for the field's color mode.</summary>
    public static (string Color, double Percent, ThresholdStep? Threshold) Scale(DataField field, double value)
    {
        var range = field.State.Range ?? FieldReducers.MinMaxAndDelta(field);
        double percent = 0;
        if (!double.IsNegativeInfinity(value))
        {
            percent = (value - (range.Min ?? 0)) / range.Delta;
            if (double.IsNaN(percent)) percent = 0;
        }

        var thresholds = field.Config.Thresholds;
        var threshold = thresholds?.ActiveFor(value, percent);
        var mode = field.Config.ColorMode ?? "thresholds";
        string color;
        if (mode == "fixed")
        {
            color = GrafanaColors.Resolve(field.Config.FixedColor ?? GrafanaColors.Fallback);
        }
        else if (mode == "palette-classic")
        {
            color = GrafanaColors.PaletteColor(field.State.SeriesIndex);
        }
        else if (GrafanaColors.IsContinuous(mode))
        {
            color = GrafanaColors.Continuous(mode, percent);
        }
        else
        {
            color = GrafanaColors.Resolve(threshold?.Color ?? GrafanaColors.Fallback);
        }

        return (color, percent, threshold);
    }

    /// <summary>The color a series gets in charts (Grafana's getFieldSeriesColor for non by-value modes).</summary>
    public static string SeriesColor(DataField field)
    {
        var mode = field.Config.ColorMode ?? "thresholds";
        return mode switch
        {
            "fixed" => GrafanaColors.Resolve(field.Config.FixedColor ?? GrafanaColors.Fallback),
            "palette-classic" => GrafanaColors.PaletteColor(field.State.SeriesIndex),
            _ when GrafanaColors.IsContinuous(mode) => GrafanaColors.Continuous(mode, 0),
            _ => GrafanaColors.Resolve(field.Config.Thresholds?.Steps.FirstOrDefault()?.Color ?? GrafanaColors.Fallback),
        };
    }
}

/// <summary>Grafana value mappings (value, range, regex, special) — enough to color statuses.</summary>
public static class ValueMappings
{
    public static (string? Text, string? Color)? Resolve(JsonArray mappings, object? value)
    {
        foreach (var mapping in mappings.OfType<JsonObject>())
        {
            var type = Json.String(mapping["type"]);
            var options = mapping["options"] as JsonObject;
            if (options is null) continue;
            switch (type)
            {
                case "value":
                    {
                        var key = value switch
                        {
                            null => null,
                            double d => ValueFormatter.JsNumber(d),
                            bool b => b ? "true" : "false",
                            _ => value.ToString(),
                        };
                        if (key is not null && options[key] is JsonObject result)
                        {
                            return (Json.String(result["text"]), Json.String(result["color"]));
                        }

                        break;
                    }
                case "range":
                    {
                        if (value is double d &&
                            (Json.Double(options["from"]) is not { } from || d >= from) &&
                            (Json.Double(options["to"]) is not { } to || d <= to) &&
                            options["result"] is JsonObject result)
                        {
                            return (Json.String(result["text"]), Json.String(result["color"]));
                        }

                        break;
                    }
                case "regex":
                    {
                        var pattern = FieldMatchers.ToJsRegex(Json.String(options["pattern"]));
                        if (value is string s && pattern is not null && pattern.IsMatch(s) && options["result"] is JsonObject result)
                        {
                            return (Json.String(result["text"]), Json.String(result["color"]));
                        }

                        break;
                    }
                case "special":
                    {
                        var match = Json.String(options["match"]);
                        var hit = match switch
                        {
                            "null" => value is null,
                            "nan" => value is double d && double.IsNaN(d),
                            "null+nan" => value is null || value is double d2 && double.IsNaN(d2),
                            "true" => value is true,
                            "false" => value is false,
                            "empty" => value is string { Length: 0 },
                            _ => false,
                        };
                        if (hit && options["result"] is JsonObject result)
                        {
                            return (Json.String(result["text"]), Json.String(result["color"]));
                        }

                        break;
                    }
            }
        }

        return null;
    }
}

/// <summary>Per-browser rendering context: time zone and locale of the person viewing the dashboard.</summary>
public sealed class DisplayContext
{
    public static readonly DisplayContext Default = new(TimeZoneInfo.Utc, CultureInfo.InvariantCulture);

    public DisplayContext(TimeZoneInfo timeZone, CultureInfo culture)
    {
        TimeZone = timeZone;
        Culture = culture;
    }

    public TimeZoneInfo TimeZone { get; }

    public CultureInfo Culture { get; }

    /// <summary>Grafana's dateTimeAsSystem default format.</summary>
    public string FormatDateTime(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), TimeZone).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
}
