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
using FluentAssertions;
using NodeGuard.Services.Dashboards;

namespace NodeGuard.Tests.Services.Dashboards;

public class SqlResultConverterTests
{
    [Fact]
    public void Convert_ParsesPostgresTextLikePgx()
    {
        SqlResultConverter.Convert("0.33333333333333333333", 1700).Should().Be(1.0 / 3);
        SqlResultConverter.Convert("12345678901234567890.123456789012345678901234567890", 1700).Should().Be(12345678901234567890.123456789012345678901234567890);
        SqlResultConverter.Convert("7", 20).Should().Be(7.0);
        SqlResultConverter.Convert("NaN", 701).Should().Be(double.NaN);
        SqlResultConverter.Convert("t", 16).Should().Be(true);
        SqlResultConverter.Convert("2026-12-17 15:58:31.729084+01", 1184)
            .Should().Be(new DateTime(2026, 12, 17, 14, 58, 31, DateTimeKind.Utc).AddTicks(7290840));
        SqlResultConverter.Convert("2026-12-17 15:58:31", 1114).Should().Be(new DateTime(2026, 12, 17, 15, 58, 31, DateTimeKind.Utc));
        SqlResultConverter.Convert("2026-12-17", 1082).Should().Be(new DateTime(2026, 12, 17, 0, 0, 0, DateTimeKind.Utc));
        SqlResultConverter.Convert("2026-12-17 10:00:00+05:30", 1184).Should().Be(new DateTime(2026, 12, 17, 4, 30, 0, DateTimeKind.Utc));
    }
}

public class SqlFramingTests
{
    private static DataField Field(string name, DataFieldType type, string? sourceType, params object?[] values) =>
        new(name, type, values.ToList()) { SourceType = sourceType };

    [Fact]
    public void TimeSeries_LongToWide_NamesSeriesByMetric_SortedLikeGo()
    {
        var t1 = 1_700_000_000.0;
        var t2 = t1 + 3600;
        var frame = new DataFrame(string.Empty, new List<DataField>
        {
            Field("time", DataFieldType.Number, "1700", t1, t1, t1, t2),
            Field("metric", DataFieldType.String, "25", "node⚡", "node2", "node3", "node2"),
            Field("value", DataFieldType.Number, "1700", 1.0, 2.0, 3.0, 4.0),
        });

        var wide = SqlFraming.Process(frame, "time_series", null, DateTime.UnixEpoch, DateTime.UnixEpoch.AddYears(60));

        wide.Fields.Select(f => f.Name).Should().Equal("Time", "node2", "node3", "node⚡");
        wide.Fields[0].Values.Should().Equal(DateTime.UnixEpoch.AddSeconds(t1), DateTime.UnixEpoch.AddSeconds(t2));
        wide.Fields[1].Values.Should().Equal(2.0, 4.0);
        wide.Fields[2].Values.Should().Equal(3.0, null);
        wide.Fields[3].Values.Should().Equal(1.0, null);
        wide.Meta.Type.Should().Be(SqlFraming.TimeSeriesWide);
    }

    [Fact]
    public void TimeSeries_FillValue_ResamplesEveryBucket()
    {
        var start = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var frame = new DataFrame(string.Empty, new List<DataField>
        {
            Field("time", DataFieldType.Number, "1700", (start - DateTime.UnixEpoch).TotalSeconds, (start.AddHours(3) - DateTime.UnixEpoch).TotalSeconds),
            Field("value", DataFieldType.Number, "1700", 5.0, 7.0),
        });

        var filled = SqlFraming.Process(frame, "time_series", new FillMissing(FillMode.Value, 0, TimeSpan.FromHours(1)), start.AddMinutes(10), start.AddHours(4));

        filled.Fields[0].Values.Should().Equal(start, start.AddHours(1), start.AddHours(2), start.AddHours(3), start.AddHours(4));
        filled.Fields[1].Values.Should().Equal(5.0, 0.0, 0.0, 7.0, 0.0);
    }

    [Fact]
    public void Table_KeepsColumns_AndConvertsNumericTimeColumn()
    {
        var frame = new DataFrame(string.Empty, new List<DataField>
        {
            Field("time", DataFieldType.Number, "1700", 1_700_000_000.0),
            Field("label", DataFieldType.String, "25", "x"),
        });

        var table = SqlFraming.Process(frame, "table", null, DateTime.UnixEpoch, DateTime.UtcNow);

        table.Fields[0].Type.Should().Be(DataFieldType.Time);
        table.Fields[0].Values[0].Should().Be(DateTime.UnixEpoch.AddSeconds(1_700_000_000));
        table.Fields[1].Name.Should().Be("label");
    }

    [Fact]
    public void EmptyResult_HasNoFields()
    {
        var frame = new DataFrame(string.Empty, new List<DataField> { Field("value", DataFieldType.Number, "1700") });
        SqlFraming.Process(frame, "table", null, DateTime.UnixEpoch, DateTime.UtcNow).Fields.Should().BeEmpty();
    }
}

public class ServerSideExpressionsTests
{
    [Fact]
    public void NumberTable_DividedByConstant_KeepsLabels()
    {
        var sql = new DataFrame(string.Empty, new List<DataField>
        {
            new("Name", DataFieldType.String, new List<object?> { "alice", "bob" }),
            new("total", DataFieldType.Number, new List<object?> { 250_000_000_000.0, 50_000_000_000.0 }),
        });
        var vars = new Dictionary<string, List<ServerSideExpressions.SseValue>> { ["A"] = ServerSideExpressions.Convert(new[] { sql }) };

        var frames = ServerSideExpressions.EvaluateMath("Node", "$A/100000000000", vars);

        frames.Should().HaveCount(2);
        frames[0].Fields[0].Name.Should().Be("Node");
        frames[0].Fields[0].Labels.Should().Equal(new Dictionary<string, string> { ["Name"] = "alice" });
        frames[0].Fields[0].Values.Should().Equal(2.5);
        frames[1].Fields[0].Values.Should().Equal(0.5);
    }

    [Fact]
    public void Series_JoinOnTime()
    {
        var t0 = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        DataFrame Series(params double?[] values) => new(string.Empty, new List<DataField>
        {
            new("time", DataFieldType.Time, values.Select((_, i) => (object?)t0.AddHours(i)).ToList()),
            new("value", DataFieldType.Number, values.Select(v => (object?)v).ToList()),
        });

        var vars = new Dictionary<string, List<ServerSideExpressions.SseValue>>
        {
            ["A"] = ServerSideExpressions.Convert(new[] { Series(1, 3, null) }),
            ["B"] = ServerSideExpressions.Convert(new[] { Series(4, 4, 4) }),
        };

        var frames = ServerSideExpressions.EvaluateMath("%", "(1-$A/$B)", vars);

        frames.Should().ContainSingle();
        frames[0].Fields.Select(f => f.Name).Should().Equal("Time", "%");
        frames[0].Fields[1].Values.Should().Equal(0.75, 0.25, null);
    }

    [Fact]
    public void Ratio_OfTwoSingleNumbers()
    {
        DataFrame Single(double v) => new(string.Empty, new List<DataField> { new("v", DataFieldType.Number, new List<object?> { v }) });
        var vars = new Dictionary<string, List<ServerSideExpressions.SseValue>>
        {
            ["A"] = ServerSideExpressions.Convert(new[] { Single(1) }),
            ["B"] = ServerSideExpressions.Convert(new[] { Single(4) }),
        };

        ServerSideExpressions.EvaluateMath("C", "($A/$B)*100", vars)[0].Fields[0].Values.Should().Equal(25.0);
    }
}

public class RoutingDashboardServiceTests
{
    private sealed class FixedResultExecutor : IDashboardQueryExecutor
    {
        private readonly RawSqlResult _result;

        public FixedResultExecutor(RawSqlResult result) => _result = result;

        public Task<SqlExecution> ExecuteAsync(string sql, CancellationToken cancellationToken) =>
            Task.FromResult(new SqlExecution(_result, TimeSpan.FromMilliseconds(1)));
    }

    [Fact]
    public async Task MathOverSeveralNodes_ReturnsOneLabelledNumberPerNode()
    {
        // Panel 2 sums missed fees per node and divides by 1e11 in the "Node" expression.
        var result = new RawSqlResult();
        result.Columns.Add(new RawSqlColumn("sum", 1700));
        result.Columns.Add(new RawSqlColumn("ManagedNodeName", 25));
        result.Rows.Add(new[] { "250000000000", "alice" });
        result.Rows.Add(new[] { "50000000000", "bob" });
        var service = new RoutingDashboardService(new DashboardDefinitionProvider(), new FixedResultExecutor(result),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<RoutingDashboardService>.Instance);
        var panel = service.Dashboard.DataPanels.Single(p => p.Id == 2);
        var variables = new TemplateVariableValues(service.Dashboard.Variables);
        variables.SetQueryOptions("node", new[] { new VariableOption("alice", "pk-alice"), new VariableOption("bob", "pk-bob") });
        var range = DashboardTimeRange.Resolve("now-7d", "now", DateTime.UtcNow);

        var query = await service.QueryPanelAsync(panel, new PanelRequest(range, variables, 1000, DisplayContext.Default), CancellationToken.None);

        query.Errors.Should().BeEmpty();
        var node = query.FramesByRefId["Node"];
        node.Select(f => f.Fields[0].Labels!["ManagedNodeName"]).Should().Equal("alice", "bob");
        node.Select(f => f.Fields[0].Values[0]).Should().Equal(2.5, 0.5);
    }
}

public class TransformationsTests
{
    [Fact]
    public void CalculateFieldThenOrganize_LikeThePieCharts()
    {
        var frame = new DataFrame(string.Empty, new List<DataField>
        {
            new("from", DataFieldType.String, new List<object?> { "a", "b" }),
            new("sum", DataFieldType.Number, new List<object?> { 100_000_000_000.0, 50_000_000_000.0 }),
        });
        var calc = JsonNode.Parse("""{"binary":{"left":{"matcher":{"id":"byName","options":"sum"}},"operator":"/","right":{"fixed":"100000000000"}},"mode":"binary","replaceFields":false}""")!.AsObject();
        var organize = JsonNode.Parse("""{"excludeByName":{"sum":true},"includeByName":{},"indexByName":{},"renameByName":{}}""")!.AsObject();

        var result = Transformations.Apply(new[]
        {
            new GrafanaTransformation("calculateField", calc, false),
            new GrafanaTransformation("organize", organize, false),
        }, new List<DataFrame> { frame });

        result[0].Fields.Select(f => f.Name).Should().Equal("from", "sum / 100000000000");
        result[0].Fields[1].Values.Should().Equal(1.0, 0.5);
    }

    [Fact]
    public void GroupingToMatrix_PivotsWithNullForEmpty()
    {
        var frame = new DataFrame(string.Empty, new List<DataField>
        {
            new("pair", DataFieldType.String, new List<object?> { "a→b", "a→b", "c→d" }),
            new("reason", DataFieldType.String, new List<object?> { "fee", "liquidity", "fee" }),
            new("missed", DataFieldType.Number, new List<object?> { 1.0, 2.0, 3.0 }),
        });
        var options = JsonNode.Parse("""{"columnField":"reason","rowField":"pair","valueField":"missed","emptyValue":"null"}""")!.AsObject();

        var result = Transformations.GroupingToMatrix(options, new List<DataFrame> { frame });

        result[0].Fields.Select(f => f.Name).Should().Equal("pair\\reason", "fee", "liquidity");
        result[0].Fields[0].Values.Should().Equal("a→b", "c→d");
        result[0].Fields[1].Values.Should().Equal(1.0, 3.0);
        result[0].Fields[2].Values.Should().Equal(2.0, null);
    }

    [Fact]
    public void PartitionByValues_SplitsFramesWithLabels()
    {
        var frame = new DataFrame(string.Empty, new List<DataField>
        {
            new("node", DataFieldType.String, new List<object?> { "alice", "bob", "alice" }),
            new("x", DataFieldType.Number, new List<object?> { 1.0, 2.0, 3.0 }),
        });
        var options = JsonNode.Parse("""{"fields":["node"],"keepFields":false}""")!.AsObject();

        var result = Transformations.PartitionByValues(options, new List<DataFrame> { frame });

        result.Should().HaveCount(2);
        result[0].Fields.Should().ContainSingle(f => f.Name == "x");
        result[0].Fields[0].Labels.Should().Equal(new Dictionary<string, string> { ["node"] = "alice" });
        result[0].Fields[0].Values.Should().Equal(1.0, 3.0);
        result[1].Fields[0].Values.Should().Equal(2.0);
    }
}

public class ValueFormatterTests
{
    [Theory]
    [InlineData("currencyBTC", 0.001234567, 8, "₿0.00123457")]
    [InlineData("currencyBTC", -0.5, 8, "-₿0.50000000")]
    [InlineData("currencyBTC", 1500, 2, "₿1.50K")]
    [InlineData("percentunit", 0.12345, 2, "12.35%")]
    [InlineData("percent", 42, null, "42%")]
    [InlineData("short", 1234567, 0, "1 Mil")]
    [InlineData("none", 0.5, 2, "0.50")]
    [InlineData(null, 2.345, null, "2.35")]
    public void Format_MatchesGrafana(string? unit, double value, int? decimals, string expected)
    {
        ValueFormatter.Format(unit, value, decimals).ToString().Should().Be(expected);
    }

    [Theory]
    [InlineData(1e21, "1e+21")]
    [InlineData(1e-7, "1e-7")]
    [InlineData(123.456, "123.456")]
    [InlineData(0.000001, "0.000001")]
    [InlineData(100, "100")]
    public void JsNumber_MatchesJavaScript(double value, string expected)
    {
        ValueFormatter.JsNumber(value).Should().Be(expected);
    }

    [Fact]
    public void ContinuousScheme_InterpolatesLikeD3Basis()
    {
        GrafanaColors.Continuous("continuous-GrYlRd", 0).Should().Be("rgb(86, 166, 75)");
        GrafanaColors.Continuous("continuous-GrYlRd", 1).Should().Be("rgb(224, 47, 68)");
    }
}

public class FieldDisplayTests
{
    [Fact]
    public void DisplayName_UsesSingleLabelValue()
    {
        var frames = new List<DataFrame>
        {
            new(string.Empty, new List<DataField> { new("Node", DataFieldType.Number, new List<object?> { 1.0 }, new Dictionary<string, string> { ["Name"] = "alice" }) }),
            new(string.Empty, new List<DataField> { new("Node", DataFieldType.Number, new List<object?> { 2.0 }, new Dictionary<string, string> { ["Name"] = "bob" }) }),
        };

        FieldDisplayNames.Get(frames[0].Fields[0], frames[0], frames).Should().Be("Node alice");
        FieldDisplayNames.Get(frames[1].Fields[0], frames[1], frames).Should().Be("Node bob");
    }

    [Fact]
    public void RegexpMatcher_IsAnchored()
    {
        var frame = new DataFrame(string.Empty, new List<DataField>
        {
            new("Rebalances", DataFieldType.Number),
            new("Rebalances [in progress]", DataFieldType.Number),
            new("Cumulative Rebalances", DataFieldType.Number),
        });
        var matcher = FieldMatchers.Create("byRegexp", JsonValue.Create("Rebalances( \\[in progress\\])?"))!;

        frame.Fields.Select(f => matcher(f, frame, new[] { frame })).Should().Equal(true, true, false);
    }

    [Fact]
    public void Overrides_ApplyInOrder_AndSeriesIndexSkipsTime()
    {
        var frame = new DataFrame(string.Empty, new List<DataField>
        {
            new("time", DataFieldType.Time, new List<object?> { DateTime.UtcNow }),
            new("a", DataFieldType.Number, new List<object?> { 1.0 }),
            new("b", DataFieldType.Number, new List<object?> { 2.0 }),
        });
        var defaults = JsonNode.Parse("""{"unit":"currencyBTC","color":{"mode":"palette-classic"}}""")!.AsObject();
        var overrides = JsonNode.Parse("""[{"matcher":{"id":"byName","options":"b"},"properties":[{"id":"unit","value":"percentunit"},{"id":"custom.axisPlacement","value":"right"}]}]""")!.AsArray();

        var result = FieldOverrides.Apply(new[] { frame }, defaults, overrides, "timeseries");

        var fields = result[0].Fields;
        fields[1].Config.Unit.Should().Be("currencyBTC");
        fields[2].Config.Unit.Should().Be("percentunit");
        fields[2].Config.GetString("custom.axisPlacement").Should().Be("right");
        fields[1].State.SeriesIndex.Should().Be(0);
        fields[2].State.SeriesIndex.Should().Be(1);
    }

    [Fact]
    public void AllValues_AreLimitedTo25_AndNamedByStringColumns()
    {
        var frame = new DataFrame(string.Empty, new List<DataField>
        {
            new("peer", DataFieldType.String, Enumerable.Range(0, 30).Select(i => (object?)$"peer{i}").ToList()),
            new("fee", DataFieldType.Number, Enumerable.Range(0, 30).Select(i => (object?)(double)i).ToList()),
        });
        var frames = FieldOverrides.Apply(new[] { frame }, new JsonObject(), new JsonArray(), "piechart");
        var reduce = JsonNode.Parse("""{"values":true,"calcs":["lastNotNull"]}""")!.AsObject();

        var items = FieldDisplayValues.Get(frames, reduce, new JsonArray(), DisplayContext.Default);

        items.Should().HaveCount(25);
        items[0].Title.Should().Be("peer0");
    }

    [Fact]
    public void XyAutoNames_StripCommonTokens()
    {
        PanelRenderer.AutoNames(new List<string> { "apr alice", "apr bob" }).Should().Equal("alice", "bob");
        PanelRenderer.AutoNames(new List<string> { "single" }).Should().Equal("single");
    }
}

public class TablePanelTests
{
    private static GrafanaPanel Table(string pluginVersion) => GrafanaPanel.Parse(JsonNode.Parse($$"""
        {
          "id": 1, "type": "table", "title": "t", "pluginVersion": "{{pluginVersion}}",
          "gridPos": { "x": 0, "y": 0, "w": 12, "h": 8 },
          "options": { "footer": { "show": true, "reducer": ["sum"], "fields": ["Fee", "APR"] } },
          "fieldConfig": {
            "defaults": { "color": { "mode": "thresholds" }, "thresholds": { "mode": "absolute", "steps": [{ "color": "green", "value": null }] } },
            "overrides": [
              { "matcher": { "id": "byName", "options": "Fee" }, "properties": [{ "id": "custom.cellOptions", "value": { "type": "color-background-solid", "mode": "gradient" } }] },
              { "matcher": { "id": "byName", "options": "APR" }, "properties": [{ "id": "custom.cellOptions", "value": { "type": "color-background", "mode": "basic" } }] }
            ]
          }
        }
        """)!.AsObject());

    [Fact]
    public void LegacySolidBackground_RendersPlain_AsInGrafana12()
    {
        var panel = Table(DashboardDefinitionProvider.GrafanaVersion);
        var frame = new DataFrame(string.Empty, new List<DataField>
        {
            new("Fee", DataFieldType.Number, new List<object?> { 1.0 }),
            new("APR", DataFieldType.Number, new List<object?> { 0.5 }),
        });
        var frames = FieldOverrides.Apply(new[] { frame }, panel.FieldConfigDefaults, panel.Overrides, panel.Type);
        var range = DashboardTimeRange.Resolve("now-24h", "now", DateTime.UtcNow);

        var table = (TableView)PanelRenderer.Render(panel, frames, range, DisplayContext.Default, s => s);

        table.Cell(0, 0).Background.Should().BeNull();
        table.Cell(0, 1).Background.Should().NotBeNull();
        table.Columns.Select(c => c.Align).Should().Equal("left", "right");
    }

    [Fact]
    public void LegacyFooter_IsOnlyFlaggedWhenGrafanaWouldMigrateIt()
    {
        static GrafanaDashboard Dashboard(string version) => GrafanaDashboard.Parse(JsonNode.Parse($$"""
            {
              "uid": "u", "title": "t",
              "panels": [{
                "id": 1, "type": "table", "title": "t", "pluginVersion": "{{version}}", "gridPos": { "x": 0, "y": 0, "w": 12, "h": 8 },
                "options": { "footer": { "show": true, "reducer": ["sum"] } }, "fieldConfig": { "defaults": {}, "overrides": [] }
              }]
            }
            """)!);

        DashboardDefinitionProvider.FindUnsupportedFeatures(Dashboard(DashboardDefinitionProvider.GrafanaVersion)).Should().BeEmpty();
        DashboardDefinitionProvider.FindUnsupportedFeatures(Dashboard("11.6.0")).Should().ContainSingle(p => p.Contains("table footer"));
    }
}

public class RoutingDashboardDefinitionTests
{
    private static readonly GrafanaDashboard Dashboard = DashboardDefinitionProvider.LoadEmbedded(DashboardDefinitionProvider.RoutingResourceName);

    [Fact]
    public void EmbeddedDashboard_IsTheRoutingDashboard()
    {
        Dashboard.Uid.Should().Be("ad4n8c6");
        Dashboard.DataPanels.Should().NotBeEmpty();
    }

    [Fact]
    public void EveryFeatureUsed_IsSupportedInApp()
    {
        // When this fails, routing.json started using a Grafana feature the in-app dashboard does not render yet.
        DashboardDefinitionProvider.FindUnsupportedFeatures(Dashboard).Should().BeEmpty();
    }

    [Fact]
    public void InAppDefaults_AreValidForRoutingJson()
    {
        // When this fails, routing.json renamed a variable or changed its options: update RoutingDashboardDefaults.
        var values = new TemplateVariableValues(Dashboard.Variables);
        foreach (var (name, selected) in RoutingDashboardDefaults.VariableDefaults)
        {
            values.TrySelect(name, selected).Should().BeTrue($"{name} = {string.Join(",", selected)} should be one of its options");
        }

        var resolve = () => DashboardTimeRange.Resolve(RoutingDashboardDefaults.DefaultFrom, RoutingDashboardDefaults.DefaultTo, DateTime.UtcNow);
        resolve.Should().NotThrow();
    }

    [Fact]
    public void EverySqlTarget_ExpandsCompletely()
    {
        var values = new TemplateVariableValues(Dashboard.Variables);
        foreach (var variable in Dashboard.Variables.Where(v => v.Type == "query"))
        {
            values.SetQueryOptions(variable.Name, new[] { new VariableOption("alice", "pk_alice"), new VariableOption("bob", "pk_bob") });
        }

        var to = new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
        var context = new MacroContext(to.AddDays(-30), to, 3_600_000, to);
        foreach (var panel in Dashboard.DataPanels)
        {
            foreach (var target in panel.Targets.Where(t => t.RawSql is not null))
            {
                var expanded = SqlMacroEngine.Expand(values.InterpolateSql(target.RawSql!), context);
                expanded.Sql.Should().NotContain("$", $"panel {panel.Id} target {target.RefId} must have every variable and macro expanded");
            }
        }
    }
}
