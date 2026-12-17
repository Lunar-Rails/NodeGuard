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

namespace NodeGuard.Services.Dashboards;

/// <summary>
/// Port of Grafana's SQL result post-processing (sqleng <c>processFrame</c>, Grafana 12.4) and the plugin
/// SDK helpers it uses (<c>LongToWide</c>, <c>SortWideFrameFields</c>, <c>ResampleWideFrame</c>).
/// </summary>
public static class SqlFraming
{
    public const string TimeSeriesWide = "timeseries-wide";

    /// <param name="frame">The frame straight from <see cref="SqlResultConverter.ToFrame"/>.</param>
    /// <param name="format">"table" or "time_series" (anything else is treated as time_series, as in Grafana).</param>
    /// <param name="metricTypeOids">Postgres type of each column, to find the metric column.</param>
    public static DataFrame Process(DataFrame frame, string format, FillMissing? fill, DateTime from, DateTime to)
    {
        if (frame.Length == 0)
        {
            frame.Fields = new List<DataField>();
            return frame;
        }

        var isTable = format == "table";
        var timeIndex = -1;
        var timeEndIndex = -1;
        var metricIndex = -1;
        for (var i = 0; i < frame.Fields.Count; i++)
        {
            var name = frame.Fields[i].Name;
            if (name == "time")
            {
                timeIndex = i;
            }

            if (isTable && string.Equals(name, "timeend", StringComparison.OrdinalIgnoreCase))
            {
                timeEndIndex = i;
                continue;
            }

            if (name == "metric")
            {
                metricIndex = i;
            }
            else if (metricIndex == -1 && IsMetricColumn(frame.Fields[i]))
            {
                metricIndex = i;
            }
        }

        if (timeIndex != -1) ConvertTimeColumn(frame, timeIndex);
        if (timeEndIndex != -1) ConvertTimeColumn(frame, timeEndIndex);

        if (isTable)
        {
            return frame;
        }

        if (timeIndex == -1)
        {
            throw new DashboardQueryException("db has no time column: time column is missing; make sure your data includes a time column for time series format or switch to a table format that doesn't require it");
        }

        frame.Fields[timeIndex].Name = "Time";
        for (var i = 0; i < frame.Fields.Count; i++)
        {
            if (i == timeIndex || i == metricIndex) continue;
            if (frame.Fields[i].Type == DataFieldType.String) continue;
            ConvertToFloat(frame.Fields[i]);
        }

        if (TimeSeriesSchema.Of(frame).Kind == TimeSeriesKind.Long)
        {
            var original = frame;
            frame = LongToWide(frame, fill);
            if (original.Fields.Count == 3)
            {
                foreach (var field in frame.Fields)
                {
                    if (field.Labels is { Count: 1 } labels && labels.TryGetValue("metric", out var metricName))
                    {
                        field.Name = metricName;
                        field.Labels = null;
                    }
                }
            }
        }

        if (fill is not null)
        {
            frame = ApplyFill(frame, fill, from, to);
        }

        return frame;
    }

    private static bool IsMetricColumn(DataField field) =>
        field.SourceType is { } oid && uint.TryParse(oid, NumberStyles.Integer, CultureInfo.InvariantCulture, out var typeOid) &&
        SqlResultConverter.IsMetricColumnType(typeOid);

    /// <summary>sqleng convertSQLTimeColumnToEpochMS: numeric epochs become times (seconds/ns detected by magnitude).</summary>
    private static void ConvertTimeColumn(DataFrame frame, int index)
    {
        var field = frame.Fields[index];
        if (field.Type == DataFieldType.Time) return;
        if (field.Type != DataFieldType.Number)
        {
            throw new DashboardQueryException("converting time columns failed: failed to convert time column: unable to convert data to a time field");
        }

        var converted = new List<object?>(field.Length);
        foreach (var value in field.Values)
        {
            if (value is double d)
            {
                var ms = EpochPrecisionToMs(d);
                converted.Add(DateTime.UnixEpoch.AddTicks((long)ms * TimeSpan.TicksPerMillisecond));
            }
            else
            {
                converted.Add(null);
            }
        }

        field.Values = converted;
        field.Type = DataFieldType.Time;
    }

    /// <summary>sqleng epochPrecisionToMS: an exponent of 9 means seconds, 18 means nanoseconds.</summary>
    public static double EpochPrecisionToMs(double value)
    {
        if (value == 0 || double.IsNaN(value) || double.IsInfinity(value)) return value;
        var formatted = GrafanaTime.FormatGoFloat(value);
        var exponent = (int)Math.Floor(Math.Log10(Math.Abs(value)));
        // Use the shortest representation's exponent, as Go's FormatFloat(v, 'e', -1, 64) does.
        var e = formatted.IndexOf('e');
        if (e >= 0)
        {
            exponent = int.Parse(formatted[(e + 1)..], CultureInfo.InvariantCulture);
        }

        return exponent switch
        {
            9 => value * 1e3,
            18 => value / 1e6,
            _ => value,
        };
    }

    private static void ConvertToFloat(DataField field)
    {
        if (field.Type == DataFieldType.Number) return;
        for (var i = 0; i < field.Values.Count; i++)
        {
            field.Values[i] = field.Values[i] switch
            {
                bool b => b ? 1.0 : 0.0,
                double d => d,
                _ => null,
            };
        }

        field.Type = DataFieldType.Number;
    }

    /// <summary>Plugin SDK data.LongToWide.</summary>
    public static DataFrame LongToWide(DataFrame longFrame, FillMissing? fill)
    {
        var schema = TimeSeriesSchema.Of(longFrame);
        if (schema.Kind != TimeSeriesKind.Long)
        {
            throw new DashboardQueryException("failed to convert long to wide series when converting from dataframe: expected long format series input");
        }

        var longLength = longFrame.Length;
        if (longLength == 0)
        {
            throw new DashboardQueryException("failed to convert long to wide series when converting from dataframe: input frame fields have no rows");
        }

        var timeField = longFrame.Fields[schema.TimeIndex];
        var wideTime = new DataField(timeField.Name, DataFieldType.Time) { Nullable = false };
        var wide = new DataFrame(longFrame.Name, new List<DataField> { wideTime }) { Meta = longFrame.Meta.Clone() };

        var sortKeys = schema.FactorIndices.Select(i => longFrame.Fields[i].Name).ToList();
        var lastTime = TimeAt(longFrame, schema, 0);
        wideTime.Values.Add(lastTime);
        var rowCounter = 0;
        var seenFactors = new HashSet<string>();
        var valueFactorToWide = schema.ValueIndices.ToDictionary(i => i, _ => new Dictionary<string, int>());

        for (var row = 0; row < longLength; row++)
        {
            var current = TimeAt(longFrame, schema, row);
            if (current > lastTime)
            {
                rowCounter++;
                lastTime = current;
                for (var w = 0; w < wide.Fields.Count; w++)
                {
                    var field = wide.Fields[w];
                    field.Values.Add(field.Nullable ? null : 0.0);
                    if (w == 0)
                    {
                        field.Values[rowCounter] = current;
                        continue;
                    }

                    if (fill is null) continue;
                    field.Values[rowCounter] = GetMissing(fill, field, rowCounter - 1);
                }
            }

            if (current < lastTime)
            {
                throw new DashboardQueryException("failed to convert long to wide series when converting from dataframe: long series must be sorted ascending by time to be converted");
            }

            var namedKey = new List<KeyValuePair<string, string>>();
            var sliceKey = new List<KeyValuePair<string, string>>();
            foreach (var factorIndex in schema.FactorIndices)
            {
                var value = longFrame.Fields[factorIndex].Values[row];
                var text = value switch
                {
                    string s => s,
                    bool b => b ? "true" : "false",
                    _ => throw new DashboardQueryException(
                        $"failed to convert long to wide series when converting from dataframe: unexpected type, want a string or bool but got type <nil> for '<nil>'"),
                };
                sliceKey.Add(new(factorIndex.ToString(CultureInfo.InvariantCulture), text));
                namedKey.Add(new(longFrame.Fields[factorIndex].Name, text));
            }

            var factorKey = MapKey(sliceKey);
            if (seenFactors.Add(factorKey))
            {
                var firstIndex = wide.Fields.Count;
                for (var offset = 0; offset < schema.ValueIndices.Count; offset++)
                {
                    var longField = longFrame.Fields[schema.ValueIndices[offset]];
                    var labels = new Dictionary<string, string>();
                    foreach (var (key, value) in namedKey)
                    {
                        if (!labels.TryAdd(key, value))
                        {
                            throw new DashboardQueryException($"failed to convert long to wide series when converting from dataframe: duplicate key '{key}' in labels");
                        }
                    }

                    var nullable = longField.Nullable || (fill is not null && fill.Mode != FillMode.Value);
                    var newField = new DataField(longField.Name, longField.Type, labels: labels)
                    {
                        Nullable = nullable,
                        SourceType = longField.SourceType,
                    };
                    for (var i = 0; i <= rowCounter; i++)
                    {
                        newField.Values.Add(nullable ? null : ZeroValue(longField.Type));
                    }

                    wide.Fields.Add(newField);
                    if (fill is not null)
                    {
                        var fillValue = GetMissing(fill, newField, rowCounter - 1);
                        for (var i = 0; i < rowCounter; i++)
                        {
                            newField.Values[i] = fillValue;
                        }
                    }

                    valueFactorToWide[schema.ValueIndices[offset]][factorKey] = firstIndex + offset;
                }
            }

            foreach (var valueIndex in schema.ValueIndices)
            {
                var wideIndex = valueFactorToWide[valueIndex][factorKey];
                wide.Fields[wideIndex].Values[rowCounter] = longFrame.Fields[valueIndex].Values[row];
            }
        }

        SortWideFrameFields(wide, sortKeys);
        wide.Meta.Type = TimeSeriesWide;
        return wide;
    }

    private static object? ZeroValue(DataFieldType type) => type switch
    {
        DataFieldType.Number => 0.0,
        DataFieldType.Boolean => false,
        DataFieldType.String => string.Empty,
        _ => null,
    };

    private static DateTime TimeAt(DataFrame frame, TimeSeriesSchema schema, int row)
    {
        return frame.Fields[schema.TimeIndex].Values[row] as DateTime?
               ?? throw new DashboardQueryException("failed to convert long to wide series when converting from dataframe: unable to convert to wide series, time index has null values");
    }

    /// <summary>tupleLabels.MapKey: sorted by key, JSON encoded.</summary>
    private static string MapKey(List<KeyValuePair<string, string>> tuples)
    {
        var sorted = tuples.OrderBy(t => t.Key, CodePointComparer.Instance).Select(t => new[] { t.Key, t.Value }).ToArray();
        return JsonSerializer.Serialize(sorted);
    }

    /// <summary>data.GetMissing.</summary>
    private static object? GetMissing(FillMissing fill, DataField field, int previousRow) => fill.Mode switch
    {
        FillMode.Null => null,
        FillMode.Value => field.Type == DataFieldType.Number ? fill.Value : null,
        FillMode.Previous => previousRow >= 0 ? field.Values[previousRow] : null,
        _ => null,
    };

    /// <summary>data.SortWideFrameFields: time first, then by name, then by the given label keys.</summary>
    public static void SortWideFrameFields(DataFrame frame, IReadOnlyList<string> keys)
    {
        var schema = TimeSeriesSchema.Of(frame);
        if (schema.Kind != TimeSeriesKind.Wide) return;
        var timeField = frame.Fields[schema.TimeIndex];
        var fields = frame.Fields.ToList();
        // Go swaps the time field with the last field before removing it, then sorts stably.
        var last = fields.Count - 1;
        (fields[schema.TimeIndex], fields[last]) = (fields[last], fields[schema.TimeIndex]);
        fields.RemoveAt(last);

        var sorted = fields
            .Select((field, index) => (field, index))
            .OrderBy(x => x, Comparer<(DataField field, int index)>.Create((a, b) =>
            {
                if (Less(a.field, b.field, keys)) return -1;
                if (Less(b.field, a.field, keys)) return 1;
                return a.index.CompareTo(b.index);
            }))
            .Select(x => x.field)
            .ToList();

        sorted.Insert(0, timeField);
        frame.Fields = sorted;
    }

    private static bool Less(DataField i, DataField j, IReadOnlyList<string> keys)
    {
        var byName = CodePointComparer.Instance.Compare(i.Name, j.Name);
        if (byName < 0) return true;
        if (byName > 0) return false;
        if (i.Labels is null) return true;
        if (j.Labels is null) return false;
        if (keys.Count == 0)
        {
            return CodePointComparer.Instance.Compare(LabelsString(i.Labels), LabelsString(j.Labels)) < 0;
        }

        foreach (var key in keys)
        {
            var iv = i.Labels.TryGetValue(key, out var a) ? a : string.Empty;
            var jv = j.Labels.TryGetValue(key, out var b) ? b : string.Empty;
            var cmp = CodePointComparer.Instance.Compare(iv, jv);
            if (cmp < 0) return true;
            if (cmp > 0) return false;
        }

        return false;
    }

    /// <summary>data.Labels.String(): {k=v, ...} sorted by key.</summary>
    public static string LabelsString(IReadOnlyDictionary<string, string> labels) =>
        "{" + string.Join(", ", labels.OrderBy(kv => kv.Key, CodePointComparer.Instance).Select(kv => $"{kv.Key}={kv.Value}")) + "}";

    /// <summary>sqleng applyFill + sqlutil.ResampleWideFrame.</summary>
    public static DataFrame ApplyFill(DataFrame frame, FillMissing fill, DateTime from, DateTime to)
    {
        var intervalSeconds = (long)fill.Interval.TotalSeconds;
        if (intervalSeconds <= 0) return frame;
        var fromUnix = (long)Math.Floor((from - DateTime.UnixEpoch).TotalSeconds);
        var start = DateTime.UnixEpoch.AddSeconds(fromUnix / intervalSeconds * intervalSeconds);
        var points = (to - start).Ticks / fill.Interval.Ticks;
        if (points > DashboardQueryExecutor.RowLimit)
        {
            frame.Meta.Notices.Add("Fill operation skipped: time range and interval would require more points than the configured row limit");
            return frame;
        }

        var schema = TimeSeriesSchema.Of(frame);
        if (schema.Kind == TimeSeriesKind.Not)
        {
            frame.Meta.Notices.Add("Failed to resample dataframe");
            return frame;
        }

        var result = new DataFrame(frame.Name, frame.Fields.Select(f => f.CloneEmpty()).ToList()) { Meta = frame.Meta };
        var lastSeen = -1;
        var timeField = frame.Fields[schema.TimeIndex];
        var rowLength = frame.Length;
        for (var current = start; current <= to; current = current.Add(fill.Interval))
        {
            var rowIndex = lastSeen > 0 ? lastSeen + 1 : 0;
            var intermediate = new List<int>();
            while (rowIndex != rowLength)
            {
                var t = timeField.Values[rowIndex] as DateTime?
                        ?? throw new DashboardQueryException("Failed to resample dataframe: time point is nil");
                var previous = current - fill.Interval;
                if (t > previous)
                {
                    if (t <= current)
                    {
                        intermediate.Add(rowIndex);
                    }
                    else
                    {
                        break;
                    }
                }

                lastSeen = rowIndex;
                rowIndex++;
            }

            for (var f = 0; f < frame.Fields.Count; f++)
            {
                if (f == schema.TimeIndex)
                {
                    result.Fields[f].Values.Add(current);
                    continue;
                }

                object? value = null;
                if (schema.ValueIndices.Contains(f))
                {
                    value = intermediate.Count > 0
                        ? frame.Fields[f].Values[intermediate[^1]]
                        : GetMissing(fill, frame.Fields[f], lastSeen);
                }
                else if (lastSeen >= 0)
                {
                    value = frame.Fields[f].Values[lastSeen];
                }

                result.Fields[f].Values.Add(value);
            }
        }

        return result;
    }
}
