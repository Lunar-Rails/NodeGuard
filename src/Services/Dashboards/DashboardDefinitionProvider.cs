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
using System.Text.RegularExpressions;

namespace NodeGuard.Services.Dashboards;

/// <summary>
/// Loads the Grafana dashboards embedded in the assembly. The routing dashboard is
/// docker/grafana/provisioning/dashboards/routing.json — the same file local Grafana provisions — so the
/// in-app view and Grafana never drift apart.
/// </summary>
public sealed class DashboardDefinitionProvider
{
    public const string RoutingResourceName = "NodeGuard.Dashboards.routing.json";

    private static readonly Regex MacroUse = new(@"\$(__[A-Za-z]+)\(", RegexOptions.Compiled);
    private static readonly Regex VariableUse = new(@"\$(\w+)|\$\{(\w+)", RegexOptions.Compiled);

    private static readonly HashSet<string> SupportedMacros = new() { "__timeFilter", "__timeFrom", "__timeTo", "__timeGroup", "__timeGroupAlias" };

    private static readonly HashSet<string> SupportedOverrideProperties = new()
    {
        "color", "unit", "decimals", "min", "max", "displayName", "mappings", "thresholds", "noValue", "links",
        "custom.drawStyle", "custom.lineWidth", "custom.fillOpacity", "custom.axisPlacement", "custom.axisLabel", "custom.lineStyle",
        "custom.showPoints", "custom.pointSize", "custom.lineInterpolation", "custom.spanNulls", "custom.axisSoftMin",
        "custom.axisSoftMax", "custom.scaleDistribution", "custom.gradientMode", "custom.cellOptions", "custom.hideFrom",
        "custom.stacking", "custom.barAlignment", "custom.barWidthFactor", "custom.axisCenteredZero", "custom.axisGridShow",
        "custom.thresholdsStyle",
    };

    /// <summary>Grafana release this port follows; panels saved with it get no option migrations in Grafana.</summary>
    public const string GrafanaVersion = "12.4.2";

    /// <summary>
    /// Settings rendered only for these values: field config paths, and panel options as "type.option". The cell type
    /// "color-background-solid" renders as a plain cell, as in Grafana 12.4.
    /// </summary>
    private static readonly Dictionary<string, string[]> SupportedValues = new()
    {
        ["custom.align"] = new[] { "auto" },
        ["custom.barAlignment"] = new[] { "0" },
        ["custom.cellOptions.type"] = new[] { "auto", "color-text", "color-background", "color-background-solid" },
        ["custom.drawStyle"] = new[] { "line", "bars" },
        ["custom.lineInterpolation"] = new[] { "linear", "smooth" },
        ["custom.show"] = new[] { "points" },
        ["custom.stacking.mode"] = new[] { "none", "normal" },
        ["fieldMinMax"] = new[] { "false" },
        ["thresholds.mode"] = new[] { "absolute" },
        ["barchart.stacking"] = new[] { "none", "normal" },
        ["bargauge.displayMode"] = new[] { "gradient" },
        ["bargauge.showUnfilled"] = new[] { "true" },
        ["piechart.pieType"] = new[] { "pie" },
        ["piechart.sort"] = new[] { "desc" },
        ["stat.colorMode"] = new[] { "value" },
        ["stat.textMode"] = new[] { "auto" },
        ["xychart.mapping"] = new[] { "auto" },
    };

    private readonly Lazy<GrafanaDashboard> _routing = new(() => LoadEmbedded(RoutingResourceName));

    public GrafanaDashboard Routing => _routing.Value;

    public static GrafanaDashboard LoadEmbedded(string resourceName)
    {
        using var stream = typeof(DashboardDefinitionProvider).Assembly.GetManifestResourceStream(resourceName)
                           ?? throw new InvalidOperationException($"Embedded dashboard '{resourceName}' not found");
        var root = JsonNode.Parse(stream) ?? throw new InvalidOperationException($"Embedded dashboard '{resourceName}' is empty");
        return GrafanaDashboard.Parse(root);
    }

    /// <summary>
    /// Every Grafana feature the dashboard uses that the in-app renderer does not implement. Empty means the
    /// dashboard renders completely; the unit tests fail otherwise.
    /// </summary>
    public static IReadOnlyList<string> FindUnsupportedFeatures(GrafanaDashboard dashboard)
    {
        var problems = new List<string>();
        var variableNames = dashboard.Variables.Select(v => v.Name).ToHashSet();
        foreach (var variable in dashboard.Variables)
        {
            if (!variable.IsSupported && variable.Type != "datasource")
            {
                problems.Add($"variable '{variable.Name}': type '{variable.Type}'");
            }
        }

        foreach (var panel in dashboard.Panels)
        {
            var where = $"panel {panel.Id} '{panel.Title}'";
            if (!PanelRenderer.SupportedPanelTypes.Contains(panel.Type))
            {
                problems.Add($"{where}: panel type '{panel.Type}'");
            }

            if (panel.Type == "row") continue;

            // Grafana migrates the legacy options.footer into field footers only for panels saved with another version.
            if (panel.Type == "table" && Json.Bool(panel.Options["footer"]?["show"]) == true && panel.PluginVersion != GrafanaVersion)
            {
                problems.Add($"{where}: table footer (saved with Grafana {panel.PluginVersion ?? "unknown"})");
            }

            foreach (var target in panel.Targets)
            {
                if (target.RawSql is null)
                {
                    problems.Add($"{where}: target {target.RefId} has no raw SQL");
                    continue;
                }

                if (target.Format is not ("table" or "time_series")) problems.Add($"{where}: target format '{target.Format}'");
                foreach (Match macro in MacroUse.Matches(target.RawSql))
                {
                    if (!SupportedMacros.Contains(macro.Groups[1].Value)) problems.Add($"{where}: macro ${macro.Groups[1].Value}");
                }

                if (Regex.IsMatch(target.RawSql, @"\$\{\w+[:.]")) problems.Add($"{where}: variable with a format");
                foreach (Match use in VariableUse.Matches(target.RawSql))
                {
                    var name = use.Groups[1].Success ? use.Groups[1].Value : use.Groups[2].Value;
                    if (name.StartsWith("__", StringComparison.Ordinal)) continue;
                    if (!variableNames.Contains(name)) problems.Add($"{where}: unknown variable ${name}");
                }
            }

            foreach (var transformation in panel.Transformations)
            {
                if (!Transformations.Supported.Contains(transformation.Id))
                {
                    problems.Add($"{where}: transformation '{transformation.Id}'");
                }
            }

            CheckValues(where, panel.Type + ".", option => Json.String(panel.Options[option]), problems);
            CheckFieldConfig(where, new FieldConfig((JsonObject)panel.FieldConfigDefaults.DeepClone()), problems);
            foreach (var rule in panel.Overrides.OfType<JsonObject>())
            {
                var matcherId = Json.String(rule["matcher"]?["id"]);
                if (matcherId is null || !FieldMatchers.SupportedIds.Contains(matcherId))
                {
                    problems.Add($"{where}: override matcher '{matcherId}'");
                }

                var overrideConfig = new FieldConfig();
                foreach (var property in (rule["properties"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                {
                    var id = Json.String(property["id"]) ?? string.Empty;
                    if (!SupportedOverrideProperties.Contains(id)) problems.Add($"{where}: override property '{id}'");
                    if (property["value"] is { } value) overrideConfig.Set(id, value);
                }

                CheckFieldConfig(where, overrideConfig, problems);
            }

            var calcs = Json.Strings(panel.Options["reduceOptions"]?["calcs"])
                .Concat(Json.Strings(panel.Options["legend"]?["calcs"]));
            foreach (var calc in calcs)
            {
                if (!FieldReducers.DisplayNames.ContainsKey(calc)) problems.Add($"{where}: reducer '{calc}'");
            }
        }

        return problems;
    }

    private static void CheckFieldConfig(string where, FieldConfig config, List<string> problems)
    {
        if (config.Unit is { Length: > 0 } unit && !ValueFormatter.SupportedUnits.Contains(unit))
        {
            problems.Add($"{where}: unit '{unit}'");
        }

        if (config.ColorMode is { } mode && mode is not ("thresholds" or "fixed" or "palette-classic") && !GrafanaColors.IsContinuous(mode))
        {
            problems.Add($"{where}: color mode '{mode}'");
        }

        CheckValues(where, string.Empty, config.GetString, problems);
        foreach (var type in (config.Mappings ?? new JsonArray()).Select(m => Json.String(m?["type"])).Where(t => t != "value"))
        {
            problems.Add($"{where}: value mapping type '{type}'");
        }

        if (config.Get("custom.footer") is not null || config.Get("custom.displayMode") is not null)
        {
            problems.Add($"{where}: table footer or legacy display mode");
        }
    }

    private static void CheckValues(string where, string prefix, Func<string, string?> read, List<string> problems)
    {
        foreach (var (key, allowed) in SupportedValues.Where(s => s.Key.StartsWith(prefix, StringComparison.Ordinal)))
        {
            if (read(key[prefix.Length..]) is { } value && !allowed.Contains(value)) problems.Add($"{where}: {key} '{value}'");
        }
    }
}
