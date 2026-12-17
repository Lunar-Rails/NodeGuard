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
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NodeGuard.Services.Dashboards;

/// <summary>
/// A Grafana field config (unit, decimals, min/max, color, thresholds, mappings, custom.*) kept as JSON,
/// because overrides address it by property path ("custom.drawStyle") exactly as Grafana does.
/// </summary>
public sealed class FieldConfig
{
    public FieldConfig()
    {
        Raw = new JsonObject();
    }

    public FieldConfig(JsonObject raw)
    {
        Raw = raw;
    }

    public JsonObject Raw { get; }

    public FieldConfig Clone() => new((JsonObject)Raw.DeepClone());

    public string? Unit => Json.String(Raw["unit"]);

    public int? Decimals => Json.Int(Raw["decimals"]);

    public double? Min => Json.Double(Raw["min"]);

    public double? Max => Json.Double(Raw["max"]);

    public string? DisplayName => Json.String(Raw["displayName"]);

    public string? DisplayNameFromDS => Json.String(Raw["displayNameFromDS"]);

    public string? NoValue => Json.String(Raw["noValue"]);

    public bool FieldMinMax => Json.Bool(Raw["fieldMinMax"]) ?? false;

    public string? ColorMode => Json.String(Raw["color"]?["mode"]);

    public string? FixedColor => Json.String(Raw["color"]?["fixedColor"]);

    public JsonArray? Mappings => Raw["mappings"] as JsonArray;

    public JsonObject? Custom => Raw["custom"] as JsonObject;

    public ThresholdsConfig? Thresholds => ThresholdsConfig.From(Raw["thresholds"]);

    public JsonNode? Get(string path)
    {
        JsonNode? node = Raw;
        foreach (var part in path.Split('.'))
        {
            node = node is JsonObject obj ? obj[part] : null;
            if (node is null) return null;
        }

        return node;
    }

    public string? GetString(string path) => Json.String(Get(path));

    public double? GetDouble(string path) => Json.Double(Get(path));

    public bool? GetBool(string path) => Json.Bool(Get(path));

    /// <summary>Sets a value by dotted path, creating intermediate objects (Grafana's setOptionImmutably).</summary>
    public void Set(string path, JsonNode? value)
    {
        var parts = path.Split('.');
        var current = Raw;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            if (current[parts[i]] is not JsonObject next)
            {
                next = new JsonObject();
                current[parts[i]] = next;
            }

            current = next;
        }

        current[parts[^1]] = value?.DeepClone();
    }

    public void Remove(string key) => Raw.Remove(key);
}

public sealed record ThresholdStep(double Value, string Color);

public sealed class ThresholdsConfig
{
    public string Mode { get; init; } = "absolute";

    public List<ThresholdStep> Steps { get; init; } = new();

    public static ThresholdsConfig? From(JsonNode? node)
    {
        if (node is not JsonObject obj) return null;
        var steps = new List<ThresholdStep>();
        if (obj["steps"] is JsonArray arr)
        {
            foreach (var step in arr.OfType<JsonObject>())
            {
                var value = Json.Double(step["value"]) ?? double.NegativeInfinity;
                steps.Add(new ThresholdStep(value, Json.String(step["color"]) ?? "green"));
            }
        }

        return new ThresholdsConfig { Mode = Json.String(obj["mode"]) ?? "absolute", Steps = steps };
    }

    /// <summary>Grafana's getActiveThresholdForValue.</summary>
    public ThresholdStep? ActiveFor(double value, double percent)
    {
        if (Steps.Count == 0) return null;
        var compare = Mode == "percentage" ? percent * 100 : value;
        var active = Steps[0];
        for (var i = 1; i < Steps.Count; i++)
        {
            if (compare >= Steps[i].Value)
            {
                active = Steps[i];
            }
            else
            {
                break;
            }
        }

        return active;
    }
}

/// <summary>Tolerant readers for loosely typed Grafana JSON.</summary>
public static class Json
{
    public static string? String(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<string>(out var s)) return s;
        if (value.TryGetValue<JsonElement>(out var e))
        {
            return e.ValueKind switch
            {
                JsonValueKind.String => e.GetString(),
                JsonValueKind.Number => e.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => null,
            };
        }

        return value.ToString();
    }

    public static double? Double(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<double>(out var d)) return d;
        if (value.TryGetValue<int>(out var i)) return i;
        if (value.TryGetValue<long>(out var l)) return l;
        if (value.TryGetValue<JsonElement>(out var e))
        {
            if (e.ValueKind == JsonValueKind.Number) return e.GetDouble();
            if (e.ValueKind == JsonValueKind.String &&
                double.TryParse(e.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }
        }

        if (value.TryGetValue<string>(out var s) &&
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var fromString))
        {
            return fromString;
        }

        return null;
    }

    public static int? Int(JsonNode? node)
    {
        var d = Double(node);
        return d is null ? null : (int)d.Value;
    }

    public static bool? Bool(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<bool>(out var b)) return b;
        if (value.TryGetValue<JsonElement>(out var e))
        {
            if (e.ValueKind == JsonValueKind.True) return true;
            if (e.ValueKind == JsonValueKind.False) return false;
        }

        return null;
    }

    public static IEnumerable<string> Strings(JsonNode? node)
    {
        if (node is JsonArray arr)
        {
            foreach (var item in arr)
            {
                var s = String(item);
                if (s is not null) yield return s;
            }
        }
        else if (String(node) is { } single)
        {
            yield return single;
        }
    }
}
