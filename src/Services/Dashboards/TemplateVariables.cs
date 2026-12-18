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
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NodeGuard.Services.Dashboards;

public sealed record VariableOption(string Text, string Value);

/// <summary>A Grafana template variable as defined in the dashboard JSON.</summary>
public sealed class TemplateVariableDefinition
{
    public const string AllValue = "$__all";

    public required string Name { get; init; }

    /// <summary>"custom", "query", "textbox", "datasource", ...</summary>
    public required string Type { get; init; }

    public string? Label { get; init; }

    public bool Multi { get; init; }

    public bool IncludeAll { get; init; }

    public bool Hidden { get; init; }

    /// <summary>Options for custom variables (static) — query variables get theirs at runtime.</summary>
    public IReadOnlyList<VariableOption> StaticOptions { get; init; } = Array.Empty<VariableOption>();

    /// <summary>SQL of a query variable.</summary>
    public string? QuerySql { get; init; }

    public string? TextField { get; init; }

    public string? ValueField { get; init; }

    public IReadOnlyList<string> DefaultValues { get; init; } = Array.Empty<string>();

    public string? Description { get; init; }

    public string DisplayLabel => string.IsNullOrWhiteSpace(Label) ? Name : Label!;

    /// <summary>Whether the variable takes part in the in-app dashboard (the datasource picker does not).</summary>
    public bool IsSupported => Type is "custom" or "query" or "textbox";

    public static TemplateVariableDefinition Parse(JsonObject node)
    {
        var type = Json.String(node["type"]) ?? "custom";
        var query = node["query"];
        string? sql = null;
        string? textField = null;
        string? valueField = null;
        if (type == "query")
        {
            sql = query is JsonObject queryObject
                ? Json.String(queryObject["rawSql"]) ?? Json.String(node["definition"])
                : Json.String(query) ?? Json.String(node["definition"]);
            textField = Json.String(query?["meta"]?["textField"]);
            valueField = Json.String(query?["meta"]?["valueField"]);
        }

        var options = type == "custom" ? ParseCustomOptions(Json.String(query) ?? string.Empty) : Array.Empty<VariableOption>();
        var current = node["current"]?["value"];
        var defaults = Json.Strings(current).ToList();
        if (type == "textbox" && defaults.Count == 0 && Json.String(query) is { } textboxDefault)
        {
            defaults.Add(textboxDefault);
        }

        return new TemplateVariableDefinition
        {
            Name = Json.String(node["name"]) ?? string.Empty,
            Type = type,
            Label = Json.String(node["label"]),
            Description = Json.String(node["description"]),
            Multi = Json.Bool(node["multi"]) ?? false,
            IncludeAll = Json.Bool(node["includeAll"]) ?? false,
            Hidden = (Json.Int(node["hide"]) ?? 0) == 2,
            StaticOptions = options,
            QuerySql = sql,
            TextField = textField,
            ValueField = valueField,
            DefaultValues = defaults,
        };
    }

    /// <summary>Grafana's custom variable parsing: comma separated, "text : value" pairs, "\," escapes a comma.</summary>
    public static IReadOnlyList<VariableOption> ParseCustomOptions(string query)
    {
        var result = new List<VariableOption>();
        foreach (Match item in Regex.Matches(query, @"(?:\\,|[^,])+"))
        {
            var text = item.Value.Replace("\\,", ",");
            var pair = Regex.Match(text, @"^\s*(.+)\s:\s(.+)$");
            result.Add(pair.Success
                ? new VariableOption(pair.Groups[1].Value.Trim(), pair.Groups[2].Value.Trim())
                : new VariableOption(text.Trim(), text.Trim()));
        }

        return result;
    }
}

/// <summary>
/// Current values of the dashboard variables, with Grafana's interpolation rules for the Postgres
/// datasource. Every value is checked against the variable's options before it can reach SQL.
/// </summary>
public sealed class TemplateVariableValues
{
    private static readonly Regex VariablePattern = new(@"\$(\w+)|\[\[(\w+?)(?::(\w+))?\]\]|\$\{(\w+)(?::([^\}]+))?\}", RegexOptions.Compiled);
    private static readonly Regex NumericTextbox = new(@"^-?\d+(\.\d+)?$", RegexOptions.Compiled);

    private readonly Dictionary<string, TemplateVariableDefinition> _definitions;
    private readonly Dictionary<string, IReadOnlyList<VariableOption>> _options = new();
    private readonly Dictionary<string, IReadOnlyList<string>> _selected = new();

    public TemplateVariableValues(IEnumerable<TemplateVariableDefinition> definitions)
    {
        _definitions = definitions.Where(d => d.IsSupported).ToDictionary(d => d.Name);
        foreach (var def in _definitions.Values)
        {
            _options[def.Name] = def.StaticOptions;
            _selected[def.Name] = def.DefaultValues.Count > 0 ? def.DefaultValues : FirstOption(def);
        }
    }

    private TemplateVariableValues(TemplateVariableValues source)
    {
        _definitions = source._definitions;
        foreach (var (name, options) in source._options) _options[name] = options;
        foreach (var (name, selected) in source._selected) _selected[name] = selected.ToList();
    }

    /// <summary>An independent copy, so a running query keeps the values it started with.</summary>
    public TemplateVariableValues Clone() => new(this);

    public IEnumerable<TemplateVariableDefinition> Definitions => _definitions.Values;

    public IReadOnlyList<VariableOption> OptionsFor(string name) => _options.TryGetValue(name, out var o) ? o : Array.Empty<VariableOption>();

    public IReadOnlyList<string> SelectedFor(string name) => _selected.TryGetValue(name, out var s) ? s : Array.Empty<string>();

    public bool IsAllSelected(string name) => SelectedFor(name).Contains(TemplateVariableDefinition.AllValue);

    /// <summary>Options of a query variable, resolved at runtime. Grafana keeps the first occurrence of each text.</summary>
    public void SetQueryOptions(string name, IEnumerable<VariableOption> options)
    {
        var unique = new List<VariableOption>();
        var seen = new HashSet<string>();
        foreach (var option in options)
        {
            if (seen.Add(option.Text)) unique.Add(option);
        }

        _options[name] = unique;
        if (_definitions.TryGetValue(name, out var def))
        {
            var current = _selected.TryGetValue(name, out var s) ? s : Array.Empty<string>();
            if (!current.Contains(TemplateVariableDefinition.AllValue))
            {
                var stillValid = current.Where(v => unique.Any(o => o.Value == v)).ToList();
                _selected[name] = stillValid.Count > 0 ? stillValid : def.IncludeAll ? new[] { TemplateVariableDefinition.AllValue } : FirstOption(unique);
            }
        }
    }

    /// <summary>Selects values. Returns false (and changes nothing) when a value is not allowed.</summary>
    public bool TrySelect(string name, IReadOnlyList<string> values)
    {
        if (!_definitions.TryGetValue(name, out var def) || values.Count == 0) return false;
        if (!IsAllowed(def, values)) return false;
        _selected[name] = values.ToList();
        return true;
    }

    public bool IsAllowed(TemplateVariableDefinition def, IReadOnlyList<string> values)
    {
        if (values.Count == 0) return false;
        if (values.Count > 1 && !def.Multi) return false;
        foreach (var value in values)
        {
            if (value == TemplateVariableDefinition.AllValue)
            {
                if (!def.IncludeAll || values.Count > 1) return false;
                continue;
            }

            switch (def.Type)
            {
                case "textbox":
                    if (!NumericTextbox.IsMatch(value)) return false;
                    break;
                default:
                    if (OptionsFor(def.Name).All(o => o.Value != value)) return false;
                    break;
            }
        }

        return true;
    }

    /// <summary>Resolved values ("All" expanded to every option value), as Grafana sends them to a datasource.</summary>
    public IReadOnlyList<string> ResolvedValues(string name)
    {
        var selected = SelectedFor(name);
        if (selected.Contains(TemplateVariableDefinition.AllValue))
        {
            return OptionsFor(name).Select(o => o.Value).ToList();
        }

        return selected;
    }

    /// <summary>Interpolates variables into SQL with the Postgres datasource's quoting rules.</summary>
    public string InterpolateSql(string sql)
    {
        return VariablePattern.Replace(sql, match =>
        {
            var name = VariableName(match);
            if (!_definitions.TryGetValue(name, out var def)) return match.Value;
            var values = ResolvedValues(name);
            // Grafana's Postgres interpolateVariable: multi-value or include-all variables are always
            // quoted literals (a single value included); plain variables are inlined with ' escaped.
            if (def.Multi || def.IncludeAll)
            {
                return string.Join(",", values.Select(QuoteLiteral));
            }

            var single = values.Count > 0 ? values[0] : string.Empty;
            return single.Replace("'", "''");
        });
    }

    /// <summary>Interpolates variables into display text (titles): the value, Grafana's "glob" format for multi values.</summary>
    public string InterpolateText(string text)
    {
        return VariablePattern.Replace(text, match =>
        {
            var name = VariableName(match);
            if (!_definitions.ContainsKey(name)) return match.Value;
            var values = ResolvedValues(name);
            return values.Count == 1 ? values[0] : "{" + string.Join(",", values) + "}";
        });
    }

    public IReadOnlyDictionary<string, IReadOnlyList<string>> Snapshot() =>
        _selected.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value.ToList());

    public string CacheKey() => string.Join("&", _selected.OrderBy(kv => kv.Key, StringComparer.Ordinal)
        .Select(kv => kv.Key + "=" + string.Join(",", kv.Value)));

    private static string VariableName(Match match)
    {
        for (var i = 1; i < match.Groups.Count; i++)
        {
            if (match.Groups[i].Success && (i == 1 || i == 2 || i == 4)) return match.Groups[i].Value;
        }

        return string.Empty;
    }

    private static string QuoteLiteral(string value) => "'" + value.Replace("'", "''") + "'";

    private static IReadOnlyList<string> FirstOption(TemplateVariableDefinition def) =>
        def.IncludeAll ? new[] { TemplateVariableDefinition.AllValue } : FirstOption(def.StaticOptions);

    private static IReadOnlyList<string> FirstOption(IReadOnlyList<VariableOption> options) =>
        options.Count > 0 ? new[] { options[0].Value } : Array.Empty<string>();

    public static string FormatNumber(double value) => value.ToString(CultureInfo.InvariantCulture);
}
