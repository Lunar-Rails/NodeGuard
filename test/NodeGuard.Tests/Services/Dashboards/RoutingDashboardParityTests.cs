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

using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NodeGuard.Services.Dashboards;
using Xunit.Abstractions;

namespace NodeGuard.Tests.Services.Dashboards;

/// <summary>
/// Runs only when a Grafana and its database are reachable. Set:
///   GRAFANA_PARITY_URL            e.g. http://localhost:3002
///   GRAFANA_PARITY_AUTH           user:password for Grafana's basic auth
///   ROUTING_DASHBOARD_POSTGRES_CONNECTIONSTRING   the database behind the Grafana datasource
/// Optional: GRAFANA_PARITY_DATASOURCE_UID (default nodeguard-postgres), GRAFANA_PARITY_FROM / _TO (default now-7d / now),
/// GRAFANA_PARITY_PANELS (only these ids), GRAFANA_PARITY_SKIP_PANELS (skip these ids).
/// </summary>
public sealed class ParityFactAttribute : FactAttribute
{
    public ParityFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GRAFANA_PARITY_URL")) ||
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GRAFANA_PARITY_AUTH")) ||
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ROUTING_DASHBOARD_POSTGRES_CONNECTIONSTRING")))
        {
            Skip = "Set GRAFANA_PARITY_URL, GRAFANA_PARITY_AUTH and ROUTING_DASHBOARD_POSTGRES_CONNECTIONSTRING to compare the in-app routing dashboard with Grafana.";
        }
    }
}

[Trait("Category", "Parity")]
public class RoutingDashboardParityTests
{
    private const int Resolution = 1000;
    private readonly ITestOutputHelper _output;

    public RoutingDashboardParityTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [ParityFact]
    public async Task EveryPanel_ReturnsWhatGrafanaReturns()
    {
        var grafanaUrl = Environment.GetEnvironmentVariable("GRAFANA_PARITY_URL")!.TrimEnd('/');
        var datasourceUid = Environment.GetEnvironmentVariable("GRAFANA_PARITY_DATASOURCE_UID") is { Length: > 0 } uid ? uid : "nodeguard-postgres";
        var only = Ids("GRAFANA_PARITY_PANELS");
        var skip = Ids("GRAFANA_PARITY_SKIP_PANELS");

        await using var executor = new DashboardQueryExecutor(Environment.GetEnvironmentVariable("ROUTING_DASHBOARD_POSTGRES_CONNECTIONSTRING")!, 3, 600);
        var service = new RoutingDashboardService(new DashboardDefinitionProvider(), executor, NullLogger<RoutingDashboardService>.Instance);
        var dashboard = service.Dashboard;
        var range = DashboardTimeRange.Resolve(
            Environment.GetEnvironmentVariable("GRAFANA_PARITY_FROM") ?? "now-7d",
            Environment.GetEnvironmentVariable("GRAFANA_PARITY_TO") ?? "now",
            DateTime.UtcNow);
        var variables = new TemplateVariableValues(dashboard.Variables);
        foreach (var definition in dashboard.Variables.Where(v => v.Type == "query"))
        {
            variables.SetQueryOptions(definition.Name, await service.LoadVariableOptionsAsync(definition, range, CancellationToken.None));
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(Environment.GetEnvironmentVariable("GRAFANA_PARITY_AUTH")!)));

        var failures = new List<string>();
        var compared = 0;
        foreach (var panel in dashboard.DataPanels)
        {
            if (only.Count > 0 && !only.Contains(panel.Id) || skip.Contains(panel.Id)) continue;
            var request = new PanelRequest(range, variables, Resolution, DisplayContext.Default);
            var ours = Stopwatch.StartNew();
            var mine = await service.QueryPanelAsync(panel, request, CancellationToken.None);
            ours.Stop();

            var grafana = Stopwatch.StartNew();
            var theirs = await QueryGrafanaAsync(http, grafanaUrl, datasourceUid, panel, variables, range, mine.IntervalMs);
            grafana.Stop();

            var problems = Compare(panel, mine, theirs);
            compared++;
            _output.WriteLine($"{(problems.Count == 0 ? "OK  " : "DIFF")} panel {panel.Id,4} in-app {ours.ElapsedMilliseconds,7} ms · grafana {grafana.ElapsedMilliseconds,7} ms · {panel.Title}");
            foreach (var problem in problems.Take(5))
            {
                _output.WriteLine("       " + problem);
            }

            failures.AddRange(problems.Select(p => $"panel {panel.Id}: {p}"));
        }

        _output.WriteLine($"{compared} panels compared, {failures.Count} differences");
        failures.Should().BeEmpty();
    }

    private static HashSet<int> Ids(string variable) =>
        (Environment.GetEnvironmentVariable(variable) ?? string.Empty)
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(int.Parse)
        .ToHashSet();

    private static async Task<JsonObject> QueryGrafanaAsync(HttpClient http, string url, string datasourceUid, GrafanaPanel panel,
        TemplateVariableValues variables, DashboardTimeRange range, long intervalMs)
    {
        var hasExpressions = panel.Targets.Any(t => t.IsExpression);
        var queries = new JsonArray();
        foreach (var target in panel.Targets)
        {
            if (target.Hide && !hasExpressions) continue;
            var query = new JsonObject
            {
                ["refId"] = target.RefId,
                ["intervalMs"] = intervalMs,
                ["maxDataPoints"] = Resolution,
                ["hide"] = target.Hide,
            };
            if (target.IsExpression)
            {
                query["datasource"] = new JsonObject { ["type"] = "__expr__", ["uid"] = "__expr__" };
                query["type"] = target.ExpressionType;
                query["expression"] = target.Expression;
            }
            else
            {
                query["datasource"] = new JsonObject { ["type"] = "grafana-postgresql-datasource", ["uid"] = datasourceUid };
                query["rawSql"] = variables.InterpolateSql(target.RawSql!);
                query["format"] = target.Format;
                query["rawQuery"] = true;
                query["editorMode"] = "code";
            }

            queries.Add(query);
        }

        var body = new JsonObject
        {
            ["from"] = ((long)(range.From - DateTime.UnixEpoch).TotalMilliseconds).ToString(CultureInfo.InvariantCulture),
            ["to"] = ((long)(range.To - DateTime.UnixEpoch).TotalMilliseconds).ToString(CultureInfo.InvariantCulture),
            ["queries"] = queries,
        };
        using var response = await http.PostAsync(url + "/api/ds/query", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
        var text = await response.Content.ReadAsStringAsync();
        return JsonNode.Parse(text) as JsonObject ?? new JsonObject();
    }

    private static List<string> Compare(GrafanaPanel panel, PanelQueryResult mine, JsonObject theirs)
    {
        var problems = new List<string>();
        var results = theirs["results"] as JsonObject ?? new JsonObject();
        foreach (var error in mine.Errors) problems.Add("in-app error: " + error);
        foreach (var (refId, result) in results)
        {
            if (Json.String(result?["error"]) is { } grafanaError)
            {
                problems.Add($"{refId}: grafana error: {grafanaError}");
                continue;
            }

            var theirFrames = (result?["frames"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
            var myFrames = mine.FramesByRefId.TryGetValue(refId, out var f) ? f : new List<DataFrame>();
            var target = panel.Targets.FirstOrDefault(t => t.RefId == refId);
            if (target is { IsExpression: false } && theirFrames.FirstOrDefault()?["schema"]?["meta"]?["executedQueryString"] is { } executed)
            {
                var mySql = mine.Targets.FirstOrDefault(t => t.RefId == refId)?.ExecutedSql;
                var theirSql = Json.String(executed) ?? string.Empty;
                if (mySql != theirSql)
                {
                    var at = 0;
                    while (mySql is not null && at < Math.Min(mySql.Length, theirSql.Length) && mySql[at] == theirSql[at]) at++;
                    string Around(string? s) => s is null ? "null" : s.Substring(Math.Max(0, at - 30), Math.Min(70, s.Length - Math.Max(0, at - 30)));
                    problems.Add($"{refId}: executed SQL differs at {at}: in-app «{Around(mySql)}» grafana «{Around(theirSql)}»");
                }
            }

            // Grafana returns an empty frame (no fields) when a query has no rows.
            theirFrames = theirFrames.Where(fr => (fr["schema"]?["fields"] as JsonArray)?.Count > 0).ToList();
            var myNonEmpty = myFrames.Where(fr => fr.Fields.Count > 0).ToList();
            if (theirFrames.Count != myNonEmpty.Count)
            {
                problems.Add($"{refId}: {myNonEmpty.Count} frames in-app, {theirFrames.Count} in grafana");
                continue;
            }

            for (var i = 0; i < theirFrames.Count; i++)
            {
                problems.AddRange(CompareFrame($"{refId}[{i}]", myNonEmpty[i], theirFrames[i]));
            }
        }

        return problems;
    }

    private static IEnumerable<string> CompareFrame(string where, DataFrame mine, JsonObject theirs)
    {
        var fields = theirs["schema"]?["fields"] as JsonArray ?? new JsonArray();
        var values = theirs["data"]?["values"] as JsonArray ?? new JsonArray();
        var entities = theirs["data"]?["entities"] as JsonArray;
        if (fields.Count != mine.Fields.Count)
        {
            yield return $"{where}: fields [{string.Join(", ", mine.Fields.Select(f => f.Name))}] vs [{string.Join(", ", fields.Select(f => Json.String(f?["name"])))}]";
            yield break;
        }

        for (var c = 0; c < fields.Count; c++)
        {
            var field = mine.Fields[c];
            var name = Json.String(fields[c]?["name"]);
            if (field.Name != name) yield return $"{where}: field {c} named '{field.Name}' vs '{name}'";
            var type = Json.String(fields[c]?["type"]);
            var expectedType = field.Type switch
            {
                DataFieldType.Number => "number",
                DataFieldType.Time => "time",
                DataFieldType.String => "string",
                DataFieldType.Boolean => "boolean",
                _ => "other",
            };
            if (type != expectedType) yield return $"{where}: field '{name}' type {expectedType} vs {type}";
            var labels = (fields[c]?["labels"] as JsonObject)?.ToDictionary(kv => kv.Key, kv => Json.String(kv.Value) ?? string.Empty) ?? new Dictionary<string, string>();
            var myLabels = field.Labels ?? new Dictionary<string, string>();
            if (labels.Count != myLabels.Count || labels.Any(kv => !myLabels.TryGetValue(kv.Key, out var v) || v != kv.Value))
            {
                yield return $"{where}: field '{name}' labels differ";
            }

            var column = values.Count > c ? values[c] as JsonArray ?? new JsonArray() : new JsonArray();
            if (column.Count != field.Length)
            {
                yield return $"{where}: field '{name}' has {field.Length} values vs {column.Count}";
                continue;
            }

            var special = Specials(entities, c);
            var reported = 0;
            for (var r = 0; r < column.Count && reported < 3; r++)
            {
                var expected = special.TryGetValue(r, out var s) ? s : Value(column[r]);
                var actual = field.Values[r] switch
                {
                    DateTime t => (object?)Math.Floor((t - DateTime.UnixEpoch).TotalMilliseconds),
                    var other => other,
                };
                if (!Same(actual, expected))
                {
                    reported++;
                    yield return $"{where}: '{name}' row {r}: {Format(actual)} vs {Format(expected)}";
                }
            }
        }
    }

    private static Dictionary<int, object?> Specials(JsonArray? entities, int column)
    {
        var result = new Dictionary<int, object?>();
        if (entities is null || entities.Count <= column || entities[column] is not JsonObject entity) return result;
        foreach (var (kind, value) in new[] { ("NaN", double.NaN), ("Inf", double.PositiveInfinity), ("NegInf", double.NegativeInfinity) })
        {
            foreach (var index in (entity[kind] as JsonArray ?? new JsonArray()).Select(i => Json.Int(i) ?? -1))
            {
                result[index] = value;
            }
        }

        return result;
    }

    private static object? Value(JsonNode? node) => node switch
    {
        null => null,
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        JsonValue v when Json.Double(v) is { } d && !v.TryGetValue<string>(out _) => d,
        _ => Json.String(node),
    };

    private static bool Same(object? a, object? b)
    {
        if (a is null || b is null) return a is null && b is null;
        if (a is double x && b is double y)
        {
            if (double.IsNaN(x) || double.IsNaN(y)) return double.IsNaN(x) && double.IsNaN(y);
            return Math.Abs(x - y) <= 1e-9 * Math.Max(1, Math.Max(Math.Abs(x), Math.Abs(y)));
        }

        return Equals(a, b);
    }

    private static string Format(object? value) => value switch
    {
        null => "null",
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };
}
