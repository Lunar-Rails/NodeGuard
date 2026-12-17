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

namespace NodeGuard.Services.Dashboards;

/// <summary>
/// Value kinds a <see cref="DataField"/> can hold. Mirrors the subset of Grafana field types the
/// routing dashboard produces: numbers are always stored as <see cref="double"/>, times as UTC
/// <see cref="DateTime"/>, strings as <see cref="string"/> and booleans as <see cref="bool"/>.
/// </summary>
public enum DataFieldType
{
    Number,
    Time,
    String,
    Boolean,
    Other,
}

/// <summary>
/// A column of a <see cref="DataFrame"/>, the same shape Grafana uses between its backend, its
/// transformations and its panels.
/// </summary>
public sealed class DataField
{
    public DataField(string name, DataFieldType type, List<object?>? values = null, Dictionary<string, string>? labels = null)
    {
        Name = name;
        Type = type;
        Values = values ?? new List<object?>();
        Labels = labels;
    }

    public string Name { get; set; }

    public DataFieldType Type { get; set; }

    /// <summary>Postgres type the column came from, when it came straight from SQL.</summary>
    public string? SourceType { get; set; }

    /// <summary>Labels, Grafana style (a series' dimensions). Null when the field has none.</summary>
    public Dictionary<string, string>? Labels { get; set; }

    public List<object?> Values { get; set; }

    /// <summary>Field config after the panel defaults and overrides are applied.</summary>
    public FieldConfig Config { get; set; } = new();

    /// <summary>Per-render state Grafana keeps on a field (display name cache, series index, range).</summary>
    public DataFieldState State { get; set; } = new();

    public bool Nullable { get; set; } = true;

    public int Length => Values.Count;

    public bool IsNumeric => Type == DataFieldType.Number;

    public double? NumberAt(int index)
    {
        return Values[index] switch
        {
            double d => d,
            null => null,
            bool b => b ? 1 : 0,
            _ => null,
        };
    }

    public DateTime? TimeAt(int index) => Values[index] as DateTime?;

    public DataField CloneEmpty()
    {
        return new DataField(Name, Type, new List<object?>(), Labels is null ? null : new Dictionary<string, string>(Labels))
        {
            SourceType = SourceType,
            Nullable = Nullable,
            Config = Config.Clone(),
            State = State.Clone(),
        };
    }

    public DataField Clone()
    {
        var copy = CloneEmpty();
        copy.Values = new List<object?>(Values);
        return copy;
    }
}

public sealed class DataFieldState
{
    public string? DisplayName { get; set; }

    public bool? MultipleFrames { get; set; }

    public int SeriesIndex { get; set; }

    public NumericRange? Range { get; set; }

    public DataFieldState Clone() => (DataFieldState)MemberwiseClone();
}

public readonly record struct NumericRange(double? Min, double? Max)
{
    public double Delta => (Max ?? 0) - (Min ?? 0);
}

public sealed class FrameMeta
{
    public string? ExecutedQueryString { get; set; }

    /// <summary>Grafana dataplane frame type ("timeseries-wide", "numeric-multi", ...) or null.</summary>
    public string? Type { get; set; }

    public List<string> Notices { get; set; } = new();

    public FrameMeta Clone() => new()
    {
        ExecutedQueryString = ExecutedQueryString,
        Type = Type,
        Notices = new List<string>(Notices),
    };
}

public sealed class DataFrame
{
    public DataFrame(string? name = null, List<DataField>? fields = null)
    {
        Name = name;
        Fields = fields ?? new List<DataField>();
    }

    public string? Name { get; set; }

    public string? RefId { get; set; }

    public List<DataField> Fields { get; set; }

    public FrameMeta Meta { get; set; } = new();

    public int Length => Fields.Count == 0 ? 0 : Fields[0].Length;

    public DataFrame Clone()
    {
        return new DataFrame(Name, Fields.Select(f => f.Clone()).ToList())
        {
            RefId = RefId,
            Meta = Meta.Clone(),
        };
    }
}

/// <summary>
/// Time series shape of a frame, as the Grafana plugin SDK's <c>Frame.TimeSeriesSchema()</c> computes it.
/// </summary>
public enum TimeSeriesKind
{
    Not,
    Long,
    Wide,
}

public sealed record TimeSeriesSchema(TimeSeriesKind Kind, int TimeIndex, IReadOnlyList<int> FactorIndices, IReadOnlyList<int> ValueIndices)
{
    public static TimeSeriesSchema Of(DataFrame frame)
    {
        if (frame.Fields.Count == 0)
        {
            return new TimeSeriesSchema(TimeSeriesKind.Not, -1, Array.Empty<int>(), Array.Empty<int>());
        }

        var timeIndex = frame.Fields.FindIndex(f => f.Type == DataFieldType.Time);
        if (timeIndex < 0)
        {
            return new TimeSeriesSchema(TimeSeriesKind.Not, -1, Array.Empty<int>(), Array.Empty<int>());
        }

        var factors = new List<int>();
        for (var i = 0; i < frame.Fields.Count; i++)
        {
            if (frame.Fields[i].Type is DataFieldType.String or DataFieldType.Boolean)
            {
                factors.Add(i);
            }
        }

        var values = new List<int>();
        for (var i = 0; i < frame.Fields.Count; i++)
        {
            if (i != timeIndex && !factors.Contains(i))
            {
                values.Add(i);
            }
        }

        if (values.Count == 0)
        {
            return new TimeSeriesSchema(TimeSeriesKind.Not, timeIndex, factors, values);
        }

        return new TimeSeriesSchema(factors.Count == 0 ? TimeSeriesKind.Wide : TimeSeriesKind.Long, timeIndex, factors, values);
    }
}

/// <summary>
/// Compares strings the way Go does (<c>a &lt; b</c> on UTF-8 bytes, i.e. by code point), so sorts that
/// Grafana's backend performs come out in the same order here.
/// </summary>
public sealed class CodePointComparer : IComparer<string>
{
    public static readonly CodePointComparer Instance = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;

        var ex = x.EnumerateRunes();
        var ey = y.EnumerateRunes();
        while (true)
        {
            var hasX = ex.MoveNext();
            var hasY = ey.MoveNext();
            if (!hasX || !hasY)
            {
                return hasX == hasY ? 0 : hasX ? 1 : -1;
            }

            var cmp = ex.Current.Value.CompareTo(ey.Current.Value);
            if (cmp != 0) return cmp;
        }
    }
}
