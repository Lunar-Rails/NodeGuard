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

namespace NodeGuard.Services.Dashboards;

/// <summary>
/// Port of the subset of Grafana server-side expressions the dashboard uses: "math" expressions over
/// numbers (labelled values) and series, with Grafana's result conversion and label union rules
/// (pkg/expr converter.go and mathexp/exp.go).
/// </summary>
public static class ServerSideExpressions
{
    public abstract record SseValue(Dictionary<string, string>? Labels);

    public sealed record SseNumber(Dictionary<string, string>? Labels, double? Value) : SseValue(Labels);

    public sealed record SseScalar(double? Value) : SseValue((Dictionary<string, string>?)null);

    public sealed record SseSeries(Dictionary<string, string>? Labels, List<(DateTime Time, double? Value)> Points) : SseValue(Labels);

    public sealed record SseNoData() : SseValue((Dictionary<string, string>?)null);

    /// <summary>pkg/expr ResultConverter.Convert for SQL datasource frames.</summary>
    public static List<SseValue> Convert(IReadOnlyList<DataFrame> frames)
    {
        if (frames.Count == 0)
        {
            return new List<SseValue> { new SseNoData() };
        }

        if (frames.Count == 1)
        {
            var frame = frames[0];
            if (frame.Fields.Count == 0)
            {
                return new List<SseValue> { new SseNoData() };
            }

            if (TimeSeriesSchema.Of(frame).Kind == TimeSeriesKind.Not && IsNumberTable(frame))
            {
                return ExtractNumberSet(frame).Cast<SseValue>().ToList();
            }
        }

        var values = new List<SseValue>();
        foreach (var frame in frames)
        {
            var schema = TimeSeriesSchema.Of(frame);
            if (schema.Kind != TimeSeriesKind.Wide)
            {
                throw new DashboardQueryException($"input data must be a wide series but got type {schema.Kind.ToString().ToLowerInvariant()} (input refid)");
            }

            foreach (var valueIndex in schema.ValueIndices)
            {
                var time = frame.Fields[schema.TimeIndex];
                var value = frame.Fields[valueIndex];
                var points = new List<(DateTime, double?)>(frame.Length);
                for (var i = 0; i < frame.Length; i++)
                {
                    var t = time.Values[i] as DateTime? ?? throw new DashboardQueryException("time series with null time stamps are not supported");
                    points.Add((t, value.NumberAt(i)));
                }

                values.Add(new SseSeries(value.Labels is null ? null : new Dictionary<string, string>(value.Labels), points));
            }
        }

        return values;
    }

    private static bool IsNumberTable(DataFrame frame)
    {
        var numeric = frame.Fields.Count(f => f.Type == DataFieldType.Number);
        var other = frame.Fields.Count(f => f.Type is not DataFieldType.Number and not DataFieldType.String);
        return numeric == 1 && other == 0;
    }

    private static List<SseNumber> ExtractNumberSet(DataFrame frame)
    {
        var numericIndex = frame.Fields.FindIndex(f => f.Type == DataFieldType.Number);
        var stringFields = frame.Fields.Where(f => f.Type == DataFieldType.String).ToList();
        var numbers = new List<SseNumber>(frame.Length);
        for (var row = 0; row < frame.Length; row++)
        {
            var value = frame.Fields[numericIndex].NumberAt(row) ?? double.NaN;
            Dictionary<string, string>? labels = null;
            foreach (var field in stringFields)
            {
                labels ??= new Dictionary<string, string>();
                labels[field.Name] = field.Values[row] as string
                                     ?? throw new DashboardQueryException("failed to read a string label value (null)");
            }

            numbers.Add(new SseNumber(labels, value));
        }

        return numbers;
    }

    /// <summary>Evaluates a math expression and returns its result frames, named after <paramref name="refId"/>.</summary>
    public static List<DataFrame> EvaluateMath(string refId, string expression, IReadOnlyDictionary<string, List<SseValue>> vars) =>
        ToFrames(refId, EvaluateMathValues(expression, vars));

    /// <summary>
    /// Evaluates a math expression. Grafana keeps these values as they are for any expression that refers to this one;
    /// they are not read back from their frames.
    /// </summary>
    public static List<SseValue> EvaluateMathValues(string expression, IReadOnlyDictionary<string, List<SseValue>> vars)
    {
        var node = new Parser(expression).ParseExpression();
        return Walk(node, vars);
    }

    /// <summary>The frames Grafana returns for expression results, one per value.</summary>
    public static List<DataFrame> ToFrames(string refId, IEnumerable<SseValue> values) =>
        values.Select(v => ToFrame(refId, v)).ToList();

    private static DataFrame ToFrame(string refId, SseValue value)
    {
        switch (value)
        {
            case SseNumber n:
                return ResultFrame(refId, "numeric-multi",
                    new DataField(refId, DataFieldType.Number, new List<object?> { n.Value }, n.Labels));
            case SseScalar s:
                return ResultFrame(refId, "numeric-multi",
                    new DataField(refId, DataFieldType.Number, new List<object?> { s.Value }));
            case SseSeries s:
                return ResultFrame(refId, "timeseries-multi",
                    new DataField("Time", DataFieldType.Time, s.Points.Select(p => (object?)p.Time).ToList()) { Nullable = false },
                    new DataField(refId, DataFieldType.Number, s.Points.Select(p => (object?)p.Value).ToList(), s.Labels));
            default:
                return new DataFrame("no data") { RefId = refId };
        }
    }

    private static DataFrame ResultFrame(string refId, string type, params DataField[] fields)
    {
        var frame = new DataFrame(string.Empty, fields.ToList()) { RefId = refId };
        frame.Meta.Type = type;
        return frame;
    }

    private static List<SseValue> Walk(Node node, IReadOnlyDictionary<string, List<SseValue>> vars)
    {
        switch (node)
        {
            case ScalarNode s:
                return new List<SseValue> { new SseScalar(s.Value) };
            case VarNode v:
                return vars.TryGetValue(v.Name, out var values) ? values : new List<SseValue>();
            case UnaryNode u:
                return Walk(u.Arg, vars).Select(value => Unary(u.Op, value)).ToList();
            case BinaryNode b:
                return Binary(b, Walk(b.Left, vars), Walk(b.Right, vars));
            case FuncNode f:
                return Walk(f.Arg, vars).Select(value => Function(f.Name, value)).ToList();
            default:
                throw new DashboardQueryException("expr: can not walk node");
        }
    }

    private static SseValue Unary(string op, SseValue value) => value switch
    {
        SseScalar s => new SseScalar(s.Value is { } f ? UnaryOp(op, f) : null),
        SseNumber n => new SseNumber(n.Labels, n.Value is { } f ? UnaryOp(op, f) : null),
        SseSeries s => new SseSeries(s.Labels, s.Points.Select(p => (p.Time, p.Value is { } f ? UnaryOp(op, f) : (double?)null)).ToList()),
        _ => value,
    };

    private static double UnaryOp(string op, double a)
    {
        if (double.IsNaN(a)) return double.NaN;
        return op switch
        {
            "!" => a == 0 ? 1 : 0,
            "-" => -a,
            _ => throw new DashboardQueryException($"expr: unknown unary operator {op}"),
        };
    }

    private static SseValue Function(string name, SseValue value)
    {
        double Apply(double v) => name switch
        {
            "abs" => Math.Abs(v),
            "log" => Math.Log(v),
            "ceil" => Math.Ceiling(v),
            "floor" => Math.Floor(v),
            "round" => Math.Round(v, MidpointRounding.AwayFromZero),
            "is_nan" => double.IsNaN(v) ? 1 : 0,
            "is_inf" => double.IsInfinity(v) ? 1 : 0,
            "is_number" => double.IsNaN(v) || double.IsInfinity(v) ? 0 : 1,
            _ => throw new DashboardQueryException($"expr: unsupported function {name}"),
        };

        return value switch
        {
            SseScalar s => new SseScalar(s.Value is { } f ? Apply(f) : null),
            SseNumber n => new SseNumber(n.Labels, n.Value is { } f ? Apply(f) : null),
            SseSeries s => new SseSeries(s.Labels, s.Points.Select(p => (p.Time, p.Value is { } f ? Apply(f) : (double?)null)).ToList()),
            _ => value,
        };
    }

    private static List<SseValue> Binary(BinaryNode node, List<SseValue> a, List<SseValue> b)
    {
        var results = new List<SseValue>();
        foreach (var (labels, left, right) in Union(a, b))
        {
            results.Add(BinaryValue(node.Op, labels, left, right));
        }

        return results;
    }

    /// <summary>mathexp union: pairs values whose labels are compatible.</summary>
    private static List<(Dictionary<string, string>? Labels, SseValue A, SseValue B)> Union(List<SseValue> a, List<SseValue> b)
    {
        var unions = new List<(Dictionary<string, string>?, SseValue, SseValue)>();
        if (a.Count == 0 || b.Count == 0) return unions;
        if ((a.Count == 1 || b.Count == 1) && (a[0] is SseNoData || b[0] is SseNoData))
        {
            unions.Add((null, a[0], b[0]));
            return unions;
        }

        foreach (var x in a)
        {
            foreach (var y in b)
            {
                var xl = x.Labels ?? new Dictionary<string, string>();
                var yl = y.Labels ?? new Dictionary<string, string>();
                Dictionary<string, string>? labels;
                if (LabelsEqual(xl, yl) || xl.Count == 0 || yl.Count == 0)
                {
                    labels = xl.Count == 0 ? y.Labels : x.Labels;
                }
                else if (xl.Count == yl.Count)
                {
                    continue;
                }
                else if (Contains(xl, yl))
                {
                    labels = x.Labels;
                }
                else if (Contains(yl, xl))
                {
                    labels = y.Labels;
                }
                else
                {
                    continue;
                }

                unions.Add((labels, x, y));
            }
        }

        if (unions.Count == 0 && a.Count == 1 && b.Count == 1)
        {
            unions.Add((null, a[0], b[0]));
        }

        return unions;
    }

    private static bool LabelsEqual(Dictionary<string, string> a, Dictionary<string, string> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);

    private static bool Contains(Dictionary<string, string> superset, Dictionary<string, string> subset) =>
        subset.All(kv => superset.TryGetValue(kv.Key, out var v) && v == kv.Value);

    private static SseValue BinaryValue(string op, Dictionary<string, string>? labels, SseValue a, SseValue b)
    {
        switch (a)
        {
            case SseNoData:
                return a;
            case SseScalar sa when b is SseScalar sb:
                return new SseScalar(sa.Value is { } x && sb.Value is { } y ? BinaryOp(op, x, y) : null);
            case SseScalar sa when b is SseNumber nb:
                return NumberOp(labels, op, nb, sa.Value, numberFirst: false);
            case SseScalar sa when b is SseSeries rb:
                return SeriesNumberOp(labels, op, rb, sa.Value, seriesFirst: false);
            case SseSeries ra when b is SseScalar sb:
                return SeriesNumberOp(labels, op, ra, sb.Value, seriesFirst: true);
            case SseSeries ra when b is SseNumber nb:
                return SeriesNumberOp(labels, op, ra, nb.Value, seriesFirst: true);
            case SseSeries ra when b is SseSeries rb:
                return SeriesSeriesOp(labels, op, ra, rb);
            case SseNumber na when b is SseScalar sb:
                return NumberOp(labels, op, na, sb.Value, numberFirst: true);
            case SseNumber na when b is SseNumber nb:
                return NumberOp(labels, op, na, nb.Value, numberFirst: true);
            case SseNumber na when b is SseSeries rb:
                return SeriesNumberOp(labels, op, rb, na.Value, seriesFirst: false);
            case not null when b is SseNoData:
                return b;
            default:
                throw new DashboardQueryException($"not implemented: binary {op}");
        }
    }

    private static SseNumber NumberOp(Dictionary<string, string>? labels, string op, SseNumber number, double? scalar, bool numberFirst)
    {
        if (number.Value is not { } f || scalar is not { } s) return new SseNumber(labels, null);
        return new SseNumber(labels, numberFirst ? BinaryOp(op, f, s) : BinaryOp(op, s, f));
    }

    private static SseSeries SeriesNumberOp(Dictionary<string, string>? labels, string op, SseSeries series, double? scalar, bool seriesFirst)
    {
        var points = series.Points.Select(p =>
        {
            if (p.Value is not { } f || scalar is not { } s) return (p.Time, (double?)null);
            return (p.Time, (double?)(seriesFirst ? BinaryOp(op, f, s) : BinaryOp(op, s, f)));
        }).ToList();
        return new SseSeries(labels, points);
    }

    private static SseSeries SeriesSeriesOp(Dictionary<string, string>? labels, string op, SseSeries a, SseSeries b)
    {
        var bPoints = new Dictionary<DateTime, double?>();
        foreach (var (time, value) in b.Points)
        {
            bPoints[time] = value;
        }

        var points = new List<(DateTime, double?)>();
        foreach (var (time, value) in a.Points)
        {
            if (!bPoints.TryGetValue(time, out var other)) continue;
            points.Add((time, value is { } x && other is { } y ? BinaryOp(op, x, y) : null));
        }

        return new SseSeries(labels, points);
    }

    /// <summary>mathexp binaryOp (NaN-propagating; || and &amp;&amp; short-circuit first).</summary>
    public static double BinaryOp(string op, double a, double b)
    {
        switch (op)
        {
            case "||" when a != 0:
                return 1;
            case "&&" when a == 0:
                return 0;
        }

        if (double.IsNaN(a) || double.IsNaN(b)) return double.NaN;
        return op switch
        {
            "+" => a + b,
            "-" => a - b,
            "*" => a * b,
            "/" => a / b,
            "**" => Math.Pow(a, b),
            "%" => a % b, // same sign rule as Go's math.Mod
            "==" => a == b ? 1 : 0,
            "!=" => a != b ? 1 : 0,
            ">" => a > b ? 1 : 0,
            "<" => a < b ? 1 : 0,
            ">=" => a >= b ? 1 : 0,
            "<=" => a <= b ? 1 : 0,
            "||" => a != 0 || b != 0 ? 1 : 0,
            "&&" => a != 0 && b != 0 ? 1 : 0,
            _ => throw new DashboardQueryException($"expr: unknown operator {op}"),
        };
    }

    private abstract record Node;

    private sealed record ScalarNode(double Value) : Node;

    private sealed record VarNode(string Name) : Node;

    private sealed record UnaryNode(string Op, Node Arg) : Node;

    private sealed record BinaryNode(string Op, Node Left, Node Right) : Node;

    private sealed record FuncNode(string Name, Node Arg) : Node;

    /// <summary>Recursive-descent parser for the math expression grammar (bosun-style precedence).</summary>
    private sealed class Parser
    {
        private static readonly string[][] Levels =
        {
            new[] { "||" },
            new[] { "&&" },
            new[] { "==", "!=", ">=", "<=", ">", "<" },
            new[] { "+", "-" },
            new[] { "*", "/", "%" },
            new[] { "**" },
        };

        private readonly string _text;
        private int _pos;

        public Parser(string text)
        {
            _text = text;
        }

        public Node ParseExpression()
        {
            var node = ParseLevel(0);
            SkipSpace();
            if (_pos != _text.Length)
            {
                throw new DashboardQueryException($"expr: unexpected '{_text[_pos..]}' in '{_text}'");
            }

            return node;
        }

        private Node ParseLevel(int level)
        {
            if (level == Levels.Length) return ParseUnary();
            var left = ParseLevel(level + 1);
            while (true)
            {
                SkipSpace();
                var op = Levels[level].FirstOrDefault(o => string.CompareOrdinal(_text, _pos, o, 0, o.Length) == 0 &&
                                                            !(o == "*" && _text.Length > _pos + 1 && _text[_pos + 1] == '*'));
                if (op is null) return left;
                _pos += op.Length;
                var right = ParseLevel(level + 1);
                left = new BinaryNode(op, left, right);
            }
        }

        private Node ParseUnary()
        {
            SkipSpace();
            if (_pos < _text.Length && (_text[_pos] == '-' || _text[_pos] == '!'))
            {
                var op = _text[_pos].ToString();
                _pos++;
                return new UnaryNode(op, ParseUnary());
            }

            return ParsePrimary();
        }

        private Node ParsePrimary()
        {
            SkipSpace();
            if (_pos >= _text.Length) throw new DashboardQueryException($"expr: unexpected end of '{_text}'");
            var c = _text[_pos];
            if (c == '(')
            {
                _pos++;
                var inner = ParseLevel(0);
                SkipSpace();
                Expect(')');
                return inner;
            }

            if (c == '$')
            {
                _pos++;
                if (_pos < _text.Length && _text[_pos] == '{')
                {
                    var end = _text.IndexOf('}', _pos);
                    if (end < 0) throw new DashboardQueryException("expr: unterminated ${");
                    var name = _text[(_pos + 1)..end];
                    _pos = end + 1;
                    return new VarNode(name);
                }

                var start = _pos;
                while (_pos < _text.Length && (char.IsLetterOrDigit(_text[_pos]) || _text[_pos] == '_')) _pos++;
                return new VarNode(_text[start.._pos]);
            }

            if (char.IsDigit(c) || c == '.')
            {
                var start = _pos;
                while (_pos < _text.Length && (char.IsDigit(_text[_pos]) || _text[_pos] == '.')) _pos++;
                if (_pos < _text.Length && (_text[_pos] == 'e' || _text[_pos] == 'E'))
                {
                    _pos++;
                    if (_pos < _text.Length && (_text[_pos] == '+' || _text[_pos] == '-')) _pos++;
                    while (_pos < _text.Length && char.IsDigit(_text[_pos])) _pos++;
                }

                return new ScalarNode(double.Parse(_text[start.._pos], NumberStyles.Float, CultureInfo.InvariantCulture));
            }

            if (char.IsLetter(c))
            {
                var start = _pos;
                while (_pos < _text.Length && (char.IsLetterOrDigit(_text[_pos]) || _text[_pos] == '_')) _pos++;
                var name = _text[start.._pos];
                SkipSpace();
                Expect('(');
                var arg = ParseLevel(0);
                SkipSpace();
                Expect(')');
                return new FuncNode(name, arg);
            }

            throw new DashboardQueryException($"expr: unexpected '{c}' in '{_text}'");
        }

        private void Expect(char c)
        {
            if (_pos >= _text.Length || _text[_pos] != c)
            {
                throw new DashboardQueryException($"expr: expected '{c}' in '{_text}'");
            }

            _pos++;
        }

        private void SkipSpace()
        {
            while (_pos < _text.Length && char.IsWhiteSpace(_text[_pos])) _pos++;
        }
    }
}
