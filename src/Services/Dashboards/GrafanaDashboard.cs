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

using System.Text.Json.Nodes;

namespace NodeGuard.Services.Dashboards;

/// <summary>
/// The parts of a Grafana dashboard JSON model the in-app renderer understands. Anything panel-specific
/// (options, field config) stays as JSON so new options can be read without changing this model.
/// </summary>
public sealed class GrafanaDashboard
{
    public required string Title { get; init; }

    public required string Uid { get; init; }

    public required string TimeFrom { get; init; }

    public required string TimeTo { get; init; }

    public int GraphTooltip { get; init; }

    public required IReadOnlyList<TemplateVariableDefinition> Variables { get; init; }

    /// <summary>Every panel in layout order. Rows are included (type "row"), and so are panels nested in collapsed rows.</summary>
    public required IReadOnlyList<GrafanaPanel> Panels { get; init; }

    public IEnumerable<GrafanaPanel> DataPanels => Panels.Where(p => p.Type != "row");

    public GrafanaPanel? Panel(int id) => Panels.FirstOrDefault(p => p.Id == id);

    private IReadOnlyDictionary<int, GridPos>? _layout;

    /// <summary>
    /// Panel positions after Grafana's vertical compaction (react-grid-layout): every panel floats up until it
    /// touches the panel above, so gaps left in the JSON do not show as empty space.
    /// </summary>
    public IReadOnlyDictionary<int, GridPos> Layout => _layout ??= CompactVertically(Panels);

    public static IReadOnlyDictionary<int, GridPos> CompactVertically(IEnumerable<GrafanaPanel> panels)
    {
        var placed = new List<(int Id, GridPos Pos)>();
        foreach (var panel in panels.OrderBy(p => p.GridPos.Y).ThenBy(p => p.GridPos.X))
        {
            var pos = panel.GridPos;
            var bottom = placed.Count == 0 ? 0 : placed.Max(p => p.Pos.Y + p.Pos.H);
            pos = pos with { Y = Math.Min(bottom, pos.Y) };
            while (pos.Y > 0 && !placed.Any(p => Collides(p.Pos, pos)))
            {
                pos = pos with { Y = pos.Y - 1 };
            }

            while (placed.Select(p => p.Pos).FirstOrDefault(p => Collides(p, pos)) is { } hit)
            {
                pos = pos with { Y = hit.Y + hit.H };
            }

            placed.Add((panel.Id, pos with { X = Math.Max(0, pos.X), Y = Math.Max(0, pos.Y) }));
        }

        return placed.ToDictionary(p => p.Id, p => p.Pos);
    }

    private static bool Collides(GridPos a, GridPos b) =>
        a.X + a.W > b.X && a.X < b.X + b.W && a.Y + a.H > b.Y && a.Y < b.Y + b.H;

    public static GrafanaDashboard Parse(JsonNode root)
    {
        var panels = new List<GrafanaPanel>();
        if (root["panels"] is JsonArray panelArray)
        {
            foreach (var panelNode in panelArray.OfType<JsonObject>())
            {
                var panel = GrafanaPanel.Parse(panelNode);
                panels.Add(panel);
                if (panel.Type == "row" && panelNode["panels"] is JsonArray nested)
                {
                    panels.AddRange(nested.OfType<JsonObject>().Select(GrafanaPanel.Parse));
                }
            }
        }

        var variables = new List<TemplateVariableDefinition>();
        if (root["templating"]?["list"] is JsonArray list)
        {
            variables.AddRange(list.OfType<JsonObject>().Select(TemplateVariableDefinition.Parse));
        }

        return new GrafanaDashboard
        {
            Title = Json.String(root["title"]) ?? "Dashboard",
            Uid = Json.String(root["uid"]) ?? string.Empty,
            TimeFrom = Json.String(root["time"]?["from"]) ?? "now-6h",
            TimeTo = Json.String(root["time"]?["to"]) ?? "now",
            GraphTooltip = Json.Int(root["graphTooltip"]) ?? 0,
            Variables = variables,
            Panels = panels,
        };
    }
}

public sealed record GridPos(int X, int Y, int W, int H);

public sealed class GrafanaPanel
{
    public required int Id { get; init; }

    public required string Type { get; init; }

    public required string Title { get; init; }

    public string? Description { get; init; }

    public required GridPos GridPos { get; init; }

    /// <summary>Panel min interval ("30m", "1h"), Grafana's "Min interval" query option.</summary>
    public string? Interval { get; init; }

    public int? MaxDataPoints { get; init; }

    public bool Collapsed { get; init; }

    public required IReadOnlyList<GrafanaTarget> Targets { get; init; }

    public required JsonObject FieldConfigDefaults { get; init; }

    public required JsonArray Overrides { get; init; }

    public required JsonObject Options { get; init; }

    public required IReadOnlyList<GrafanaTransformation> Transformations { get; init; }

    /// <summary>Grafana version the panel was saved with. Grafana migrates a panel's options only when it differs from its own.</summary>
    public string? PluginVersion { get; init; }

    public static GrafanaPanel Parse(JsonObject node)
    {
        var grid = node["gridPos"];
        var transformations = new List<GrafanaTransformation>();
        if (node["transformations"] is JsonArray tArray)
        {
            foreach (var t in tArray.OfType<JsonObject>())
            {
                transformations.Add(new GrafanaTransformation(
                    Json.String(t["id"]) ?? string.Empty,
                    (t["options"] as JsonObject)?.DeepClone() as JsonObject ?? new JsonObject(),
                    Json.Bool(t["disabled"]) ?? false));
            }
        }

        var targets = new List<GrafanaTarget>();
        if (node["targets"] is JsonArray targetArray)
        {
            targets.AddRange(targetArray.OfType<JsonObject>().Select(GrafanaTarget.Parse));
        }

        return new GrafanaPanel
        {
            Id = Json.Int(node["id"]) ?? 0,
            Type = Json.String(node["type"]) ?? string.Empty,
            Title = Json.String(node["title"]) ?? string.Empty,
            Description = Json.String(node["description"]),
            GridPos = new GridPos(Json.Int(grid?["x"]) ?? 0, Json.Int(grid?["y"]) ?? 0, Json.Int(grid?["w"]) ?? 24, Json.Int(grid?["h"]) ?? 8),
            Interval = Json.String(node["interval"]),
            MaxDataPoints = Json.Int(node["maxDataPoints"]),
            Collapsed = Json.Bool(node["collapsed"]) ?? false,
            Targets = targets,
            FieldConfigDefaults = (node["fieldConfig"]?["defaults"] as JsonObject)?.DeepClone() as JsonObject ?? new JsonObject(),
            Overrides = (node["fieldConfig"]?["overrides"] as JsonArray)?.DeepClone() as JsonArray ?? new JsonArray(),
            Options = (node["options"] as JsonObject)?.DeepClone() as JsonObject ?? new JsonObject(),
            Transformations = transformations,
            PluginVersion = Json.String(node["pluginVersion"]),
        };
    }
}

public sealed record GrafanaTransformation(string Id, JsonObject Options, bool Disabled);

public sealed class GrafanaTarget
{
    public required string RefId { get; init; }

    public string? RawSql { get; init; }

    /// <summary>"table" or "time_series" (Grafana's default when absent).</summary>
    public string Format { get; init; } = "time_series";

    public bool Hide { get; init; }

    /// <summary>True for server-side expressions (datasource "__expr__").</summary>
    public bool IsExpression { get; init; }

    /// <summary>Expression type ("math", "reduce", ...), only for expressions.</summary>
    public string? ExpressionType { get; init; }

    public string? Expression { get; init; }

    public static GrafanaTarget Parse(JsonObject node)
    {
        var dsType = Json.String(node["datasource"]?["type"]);
        var dsUid = Json.String(node["datasource"]?["uid"]);
        var isExpression = dsType == "__expr__" || dsUid == "__expr__" || (node["rawSql"] is null && node["expression"] is not null);
        return new GrafanaTarget
        {
            RefId = Json.String(node["refId"]) ?? "A",
            RawSql = Json.String(node["rawSql"]),
            Format = Json.String(node["format"]) ?? "time_series",
            Hide = Json.Bool(node["hide"]) ?? false,
            IsExpression = isExpression,
            ExpressionType = isExpression ? Json.String(node["type"]) : null,
            Expression = isExpression ? Json.String(node["expression"]) : null,
        };
    }
}
