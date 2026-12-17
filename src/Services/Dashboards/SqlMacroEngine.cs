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

public enum FillMode
{
    Null,
    Previous,
    Value,
}

/// <summary>Gap filling requested by a <c>$__timeGroup(col, interval, fill)</c> macro.</summary>
public sealed record FillMissing(FillMode Mode, double Value, TimeSpan Interval);

public sealed record MacroContext(DateTime From, DateTime To, long IntervalMs, DateTime NowUtc);

public sealed record ExpandedSql(string Sql, FillMissing? Fill);

public sealed class DashboardQueryException : Exception
{
    public DashboardQueryException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}

/// <summary>
/// Port of Grafana's SQL query interpolation for the Postgres datasource (Grafana 12.4): the global
/// substitutions of <c>sqleng.Interpolate</c>, then comment stripping and the macros of
/// <c>grafana-postgresql-datasource/macros.go</c>. The output is byte-identical to Grafana's
/// <c>executedQueryString</c>.
/// </summary>
public static class SqlMacroEngine
{
    private static readonly Regex BlockComment = new(@"/\*.*?\*/", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex LineComment = new(@"--[^\n]*", RegexOptions.Compiled);
    private static readonly Regex Macro = new(@"\$([_a-zA-Z0-9]+)\(([^\)]*)\)", RegexOptions.Compiled);

    public static ExpandedSql Expand(string sql, MacroContext context)
    {
        // sqleng.Interpolate: global substitutions, before comments are stripped.
        sql = sql.Replace("$__interval_ms", context.IntervalMs.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        sql = sql.Replace("$__interval", GrafanaTime.FormatInterval(context.IntervalMs), StringComparison.Ordinal);
        sql = sql.Replace("$__unixEpochFrom()", UnixSeconds(context.From).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        sql = sql.Replace("$__unixEpochTo()", UnixSeconds(context.To).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

        // postgresMacroEngine.Interpolate
        sql = StripComments(sql);
        FillMissing? fill = null;
        string? error = null;
        var source = sql;
        var result = new StringBuilder();
        var lastIndex = 0;
        foreach (Match match in Macro.Matches(source))
        {
            var name = match.Groups[1].Value;
            if (name == "__timeGroup")
            {
                // Pre-5.3 compatibility: a "," right after the (first occurrence of the) macro adds AS "time".
                var index = source.IndexOf(match.Value, StringComparison.Ordinal);
                if (index >= 0)
                {
                    index += match.Value.Length;
                    if (source.Length > index && source[index] == ',')
                    {
                        name = "__timeGroupAlias";
                    }
                }
            }

            var args = match.Groups[2].Value.Split(',').Select(a => a.Trim(' ')).ToArray();
            string replacement;
            try
            {
                replacement = Evaluate(name, args, context, ref fill);
            }
            catch (DashboardQueryException e)
            {
                error ??= e.Message;
                replacement = "macro_error()";
            }

            result.Append(source, lastIndex, match.Index - lastIndex).Append(replacement);
            lastIndex = match.Index + match.Length;
        }

        result.Append(source, lastIndex, source.Length - lastIndex);
        if (error is not null)
        {
            throw new DashboardQueryException("interpolation failed: " + error);
        }

        return new ExpandedSql(result.ToString(), fill);
    }

    public static string StripComments(string sql)
    {
        sql = BlockComment.Replace(sql, string.Empty);
        return LineComment.Replace(sql, string.Empty);
    }

    private static string Evaluate(string name, string[] args, MacroContext context, ref FillMissing? fill)
    {
        switch (name)
        {
            case "__time":
                return $"{args[0]} AS \"time\"";
            case "__timeEpoch":
                return $"extract(epoch from {args[0]}) as \"time\"";
            case "__timeFilter":
                return $"{args[0]} BETWEEN '{GrafanaTime.FormatRfc3339Nano(context.From)}' AND '{GrafanaTime.FormatRfc3339Nano(context.To)}'";
            case "__timeFrom":
                return $"'{GrafanaTime.FormatRfc3339Nano(context.From)}'";
            case "__timeTo":
                return $"'{GrafanaTime.FormatRfc3339Nano(context.To)}'";
            case "__timeGroup":
            case "__unixEpochGroup":
                {
                    if (args.Length < 2)
                    {
                        throw new DashboardQueryException($"macro {name} needs time column and interval and optional fill value");
                    }

                    TimeSpan interval;
                    try
                    {
                        interval = GrafanaTime.ParseGoInterval(args[1].Trim('\''), context.NowUtc);
                    }
                    catch (FormatException)
                    {
                        throw new DashboardQueryException($"error parsing interval {args[1]}");
                    }

                    if (args.Length == 3)
                    {
                        fill = SetupFill(interval, args[2]);
                    }

                    var seconds = GrafanaTime.FormatGoFloat(interval.TotalSeconds);
                    return name == "__timeGroup"
                        ? $"floor(extract(epoch from {args[0]})/{seconds})*{seconds}"
                        : $"floor(({args[0]})/{seconds})*{seconds}";
                }
            case "__timeGroupAlias":
                return Evaluate("__timeGroup", args, context, ref fill) + " AS \"time\"";
            case "__unixEpochGroupAlias":
                return Evaluate("__unixEpochGroup", args, context, ref fill) + " AS \"time\"";
            case "__unixEpochFilter":
                return $"{args[0]} >= {UnixSeconds(context.From)} AND {args[0]} <= {UnixSeconds(context.To)}";
            case "__unixEpochNanoFilter":
                return $"{args[0]} >= {UnixNanos(context.From)} AND {args[0]} <= {UnixNanos(context.To)}";
            case "__unixEpochNanoFrom":
                return UnixNanos(context.From).ToString(CultureInfo.InvariantCulture);
            case "__unixEpochNanoTo":
                return UnixNanos(context.To).ToString(CultureInfo.InvariantCulture);
            default:
                throw new DashboardQueryException($"unknown macro \"{name}\"");
        }
    }

    private static FillMissing SetupFill(TimeSpan interval, string fillMode)
    {
        switch (fillMode)
        {
            case "NULL":
                return new FillMissing(FillMode.Null, 0, interval);
            case "previous":
                return new FillMissing(FillMode.Previous, 0, interval);
            default:
                if (!double.TryParse(fillMode, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                {
                    throw new DashboardQueryException($"error parsing fill value {fillMode}");
                }

                return new FillMissing(FillMode.Value, value, interval);
        }
    }

    private static long UnixSeconds(DateTime utc) =>
        (long)Math.Floor((utc - DateTime.UnixEpoch).TotalSeconds);

    private static long UnixNanos(DateTime utc) => (utc - DateTime.UnixEpoch).Ticks * 100;
}
