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

public class GrafanaTimeTests
{
    [Theory]
    [InlineData(5, 1)]
    [InlineData(1499, 1000)]
    [InlineData(14_123_076, 10_800_000)]
    [InlineData(16_200_000, 21_600_000)]
    [InlineData(40_000_000, 43_200_000)]
    [InlineData(90_000_000, 86_400_000)]
    [InlineData(700_000_000, 604_800_000)]
    [InlineData(2_000_000_000, 2_592_000_000)]
    [InlineData(4_000_000_000, 31_536_000_000)]
    public void RoundInterval_MatchesGrafana(double interval, long expected)
    {
        GrafanaTime.RoundInterval(interval).Should().Be(expected);
    }

    [Fact]
    public void CalculateInterval_RespectsPanelMinInterval()
    {
        var from = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var to = from.AddDays(1);
        // one day over 1500 px is ~57.6 s -> 1m, the panel asks for at least 1h
        GrafanaTime.CalculateIntervalMs(from, to, 1500, null).Should().Be(60_000);
        GrafanaTime.CalculateIntervalMs(from, to, 1500, "1h").Should().Be(3_600_000);
    }

    [Theory]
    [InlineData(500, "500ms")]
    [InlineData(1_000, "1s")]
    [InlineData(60_000, "1m")]
    [InlineData(1_800_000, "30m")]
    [InlineData(10_800_000, "3h")]
    [InlineData(43_200_000, "12h")]
    [InlineData(86_400_000, "1d")]
    [InlineData(604_800_000, "7d")]
    [InlineData(2_592_000_000, "30d")]
    [InlineData(31_536_000_000, "1y")]
    public void FormatInterval_MatchesGrafanaExpandedSql(long intervalMs, string expected)
    {
        GrafanaTime.FormatInterval(intervalMs).Should().Be(expected);
    }

    [Theory]
    [InlineData(1, "1")]
    [InlineData(0.5, "0.5")]
    [InlineData(10_800, "10800")]
    [InlineData(604_800, "604800")]
    [InlineData(2_592_000, "2.592e+06")]
    [InlineData(31_536_000, "3.1536e+07")]
    [InlineData(1_000_000, "1e+06")]
    [InlineData(0.00001, "1e-05")]
    public void FormatGoFloat_MatchesGoPercentV(double value, string expected)
    {
        GrafanaTime.FormatGoFloat(value).Should().Be(expected);
    }

    [Fact]
    public void FormatRfc3339Nano_TrimsTrailingZeros()
    {
        GrafanaTime.FormatRfc3339Nano(new DateTime(2026, 4, 6, 22, 0, 0, DateTimeKind.Utc)).Should().Be("2026-04-06T22:00:00Z");
        GrafanaTime.FormatRfc3339Nano(new DateTime(2026, 12, 17, 12, 37, 32, 371, DateTimeKind.Utc)).Should().Be("2026-12-17T12:37:32.371Z");
    }

    [Fact]
    public void Parse_HandlesDateMathAbsoluteAndEpoch()
    {
        var now = new DateTime(2026, 12, 17, 15, 30, 0, DateTimeKind.Utc);
        GrafanaTime.Parse("now-7d", now, false).Should().Be(now.AddDays(-7));
        GrafanaTime.Parse("now-6M", now, false).Should().Be(now.AddMonths(-6));
        GrafanaTime.Parse("now/d", now, false).Should().Be(new DateTime(2026, 12, 17, 0, 0, 0, DateTimeKind.Utc));
        GrafanaTime.Parse("now/d", now, true).Should().Be(new DateTime(2026, 12, 17, 23, 59, 59, 999, DateTimeKind.Utc));
        GrafanaTime.Parse("2026-04-06T22:00:00.000Z", now, false).Should().Be(new DateTime(2026, 4, 6, 22, 0, 0, DateTimeKind.Utc));
        GrafanaTime.Parse("1712440800000", now, false).Should().Be(new DateTime(2024, 4, 6, 22, 0, 0, DateTimeKind.Utc));
    }
}

public class SqlMacroEngineTests
{
    private static readonly DateTime From = DateTime.UnixEpoch.AddMilliseconds(1712440800000);
    private static readonly DateTime To = DateTime.UnixEpoch.AddMilliseconds(1734444000000);

    private const string Sql = "SELECT '$__interval' AS iv, $__interval_ms AS ivms, $__timeGroup(x, $__interval), $__timeGroupAlias(y,'7d'), $__timeFilter(z), $__unixEpochFrom() -- c\n/* b */ FROM t";

    /// <summary>Expected strings are Grafana 12.4's executedQueryString for the same input.</summary>
    [Theory]
    [InlineData(10_800_000, "SELECT '3h' AS iv, 10800000 AS ivms, floor(extract(epoch from x)/10800)*10800 AS \"time\", floor(extract(epoch from y)/604800)*604800 AS \"time\", z BETWEEN '2024-04-06T22:00:00Z' AND '2024-12-17T14:00:00Z', 1712440800 \n FROM t")]
    [InlineData(2_592_000_000, "SELECT '30d' AS iv, 2592000000 AS ivms, floor(extract(epoch from x)/2.592e+06)*2.592e+06 AS \"time\", floor(extract(epoch from y)/604800)*604800 AS \"time\", z BETWEEN '2024-04-06T22:00:00Z' AND '2024-12-17T14:00:00Z', 1712440800 \n FROM t")]
    [InlineData(500, "SELECT '500ms' AS iv, 500 AS ivms, floor(extract(epoch from x)/0.5)*0.5 AS \"time\", floor(extract(epoch from y)/604800)*604800 AS \"time\", z BETWEEN '2024-04-06T22:00:00Z' AND '2024-12-17T14:00:00Z', 1712440800 \n FROM t")]
    public void Expand_MatchesGrafanaExecutedQuery(long intervalMs, string expected)
    {
        var result = SqlMacroEngine.Expand(Sql, new MacroContext(From, To, intervalMs, To));
        result.Sql.Should().Be(expected);
    }

    [Fact]
    public void TimeGroupWithoutTrailingComma_HasNoAlias_AndFillIsRecorded()
    {
        var result = SqlMacroEngine.Expand("SELECT $__timeGroup(\"EventTimestamp\", '1h', 0) AS \"time\" FROM e GROUP BY 1",
            new MacroContext(From, To, 60_000, To));
        result.Sql.Should().Be("SELECT floor(extract(epoch from \"EventTimestamp\")/3600)*3600 AS \"time\" FROM e GROUP BY 1");
        result.Fill.Should().Be(new FillMissing(FillMode.Value, 0, TimeSpan.FromHours(1)));
    }

    [Fact]
    public void TimeFromAndTo_AreQuotedRfc3339()
    {
        var result = SqlMacroEngine.Expand("SELECT $__timeFrom()::timestamptz, $__timeTo()::timestamptz", new MacroContext(From, To, 60_000, To));
        result.Sql.Should().Be("SELECT '2024-04-06T22:00:00Z'::timestamptz, '2024-12-17T14:00:00Z'::timestamptz");
    }

    [Fact]
    public void UnknownMacro_Fails()
    {
        var act = () => SqlMacroEngine.Expand("SELECT $__nope(x)", new MacroContext(From, To, 60_000, To));
        act.Should().Throw<DashboardQueryException>().WithMessage("*unknown macro*");
    }
}

public class TemplateVariablesTests
{
    private static TemplateVariableValues Variables()
    {
        var definitions = new[]
        {
            TemplateVariableDefinition.Parse(JsonNode.Parse("""{"name":"node","type":"query","multi":true,"includeAll":true,"current":{"value":["$__all"]},"query":{"rawSql":"SELECT 1","meta":{"textField":"Name","valueField":"PubKey"}}}""")!.AsObject()),
            TemplateVariableDefinition.Parse(JsonNode.Parse("""{"name":"applySwapCosts","type":"custom","query":"Yes : 1, No : 0","current":{"value":"1"}}""")!.AsObject()),
            TemplateVariableDefinition.Parse(JsonNode.Parse("""{"name":"aprWindow","type":"custom","query":"Day : day, Week : week","current":{"value":"day"}}""")!.AsObject()),
            TemplateVariableDefinition.Parse(JsonNode.Parse("""{"name":"flowMinSats","type":"textbox","query":"10000000","current":{"value":"10000000"}}""")!.AsObject()),
        };
        var values = new TemplateVariableValues(definitions);
        values.SetQueryOptions("node", new[] { new VariableOption("alice", "pk_a"), new VariableOption("bob", "pk_b'x"), new VariableOption("carol", "pk_c") });
        return values;
    }

    [Fact]
    public void CustomOptions_ParseTextValuePairs()
    {
        TemplateVariableDefinition.ParseCustomOptions("Yes : 1, No : 0").Should().Equal(new VariableOption("Yes", "1"), new VariableOption("No", "0"));
        TemplateVariableDefinition.ParseCustomOptions("0.5 : 0.5, 1 : 1").Should().HaveCount(2);
    }

    [Fact]
    public void InterpolateSql_UsesPostgresQuoting()
    {
        var values = Variables();
        values.InterpolateSql("WHERE k IN ($node) AND $applySwapCosts = 1 AND w = '$aprWindow' AND v >= $flowMinSats AND $__timeFilter(t)")
            .Should().Be("WHERE k IN ('pk_a','pk_b''x','pk_c') AND 1 = 1 AND w = 'day' AND v >= 10000000 AND $__timeFilter(t)");

        values.TrySelect("node", new[] { "pk_c" }).Should().BeTrue();
        values.InterpolateSql("IN ($node)").Should().Be("IN ('pk_c')");
    }

    [Fact]
    public void Values_OutsideTheOptions_AreRejected()
    {
        var values = Variables();
        values.TrySelect("applySwapCosts", new[] { "1; DROP TABLE x" }).Should().BeFalse();
        values.TrySelect("flowMinSats", new[] { "1 OR 1=1" }).Should().BeFalse();
        values.TrySelect("node", new[] { "unknown" }).Should().BeFalse();
        values.TrySelect("flowMinSats", new[] { "250000" }).Should().BeTrue();
        values.InterpolateSql("$flowMinSats").Should().Be("250000");
    }

    [Fact]
    public void InterpolateText_UsesValues()
    {
        Variables().InterpolateText("Top $applySwapCosts").Should().Be("Top 1");
    }
}
