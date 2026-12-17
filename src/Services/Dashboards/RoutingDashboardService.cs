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

namespace NodeGuard.Services.Dashboards;

/// <summary>Everything a panel query depends on: time range, variable values, panel width and the viewer's locale.</summary>
public sealed record PanelRequest(DashboardTimeRange TimeRange, TemplateVariableValues Variables, int WidthPx, DisplayContext Display);

public sealed record TargetRun(string RefId, string? ExecutedSql, double DbMs, double QueueMs, int Rows, string? Error);

public sealed record PanelQueryResult(IReadOnlyDictionary<string, List<DataFrame>> FramesByRefId, IReadOnlyList<DataFrame> ResponseFrames,
    IReadOnlyList<TargetRun> Targets, IReadOnlyList<string> Errors, long IntervalMs, double ProcessingMs);

public sealed record PanelResult(PanelView View, IReadOnlyList<TargetRun> Targets, double TotalMs, double DbMs, double ProcessingMs, long IntervalMs, string? Error)
{
    public int Rows => Targets.Sum(t => t.Rows);
}

/// <summary>
/// Runs a panel of the routing dashboard the way Grafana does: interpolate variables, expand macros, run the
/// SQL, frame the results, evaluate server-side expressions, apply transformations and field overrides, and
/// render a <see cref="PanelView"/>.
/// </summary>
public sealed class RoutingDashboardService
{
    private readonly DashboardDefinitionProvider _definitions;
    private readonly IDashboardQueryExecutor _executor;
    private readonly ILogger<RoutingDashboardService> _logger;

    public RoutingDashboardService(DashboardDefinitionProvider definitions, IDashboardQueryExecutor executor, ILogger<RoutingDashboardService> logger)
    {
        _definitions = definitions;
        _executor = executor;
        _logger = logger;
    }

    public GrafanaDashboard Dashboard => _definitions.Routing;

    /// <summary>Options of a query variable (Grafana's metricFindQuery with the text/value fields from the variable editor).</summary>
    public async Task<IReadOnlyList<VariableOption>> LoadVariableOptionsAsync(TemplateVariableDefinition definition, DashboardTimeRange range, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(definition.QuerySql)) return Array.Empty<VariableOption>();
        var sql = SqlMacroEngine.Expand(definition.QuerySql!, new MacroContext(range.From, range.To, 60_000, DateTime.UtcNow)).Sql;
        var execution = await _executor.ExecuteAsync(sql, cancellationToken);
        var frame = SqlResultConverter.ToFrame(execution.Result);
        var text = frame.Fields.FirstOrDefault(f => f.Name == (definition.TextField ?? "__text"));
        var value = frame.Fields.FirstOrDefault(f => f.Name == (definition.ValueField ?? "__value"));
        var options = new List<VariableOption>();
        if (text is not null || value is not null)
        {
            var textField = text ?? value!;
            var valueField = value ?? text!;
            for (var i = 0; i < frame.Length; i++)
            {
                options.Add(new VariableOption(ValueText(textField.Values[i]), ValueText(valueField.Values[i])));
            }
        }
        else
        {
            foreach (var field in frame.Fields)
            {
                foreach (var v in field.Values)
                {
                    options.Add(new VariableOption(ValueText(v), ValueText(v)));
                }
            }
        }

        return options;
    }

    private static string ValueText(object? value) => value switch
    {
        null => string.Empty,
        double d => ValueFormatter.JsNumber(d),
        _ => value.ToString() ?? string.Empty,
    };

    public async Task<PanelResult> RunPanelAsync(GrafanaPanel panel, PanelRequest request, CancellationToken cancellationToken)
    {
        var total = Stopwatch.StartNew();
        using var activity = RoutingDashboardTelemetry.ActivitySource.StartActivity("routing_dashboard.panel");
        activity?.SetTag("panel.id", panel.Id);
        activity?.SetTag("panel.title", panel.Title);

        var query = await QueryPanelAsync(panel, request, cancellationToken);
        var processing = Stopwatch.StartNew();
        var errors = query.Errors.ToList();
        PanelView view;
        try
        {
            var transformed = Transformations.Apply(panel.Transformations, query.ResponseFrames.ToList());
            var withConfig = FieldOverrides.Apply(transformed, panel.FieldConfigDefaults, panel.Overrides, panel.Type);
            view = PanelRenderer.Render(panel, withConfig, request.TimeRange, request.Display, request.Variables.InterpolateText);
        }
        catch (DashboardQueryException e)
        {
            errors.Add(e.Message);
            view = new NoDataView();
        }

        var targetRuns = query.Targets;
        var dbMs = targetRuns.Sum(r => r.DbMs);
        var totalMs = total.Elapsed.TotalMilliseconds;
        var error = errors.Count > 0 ? string.Join("; ", errors) : null;
        RoutingDashboardTelemetry.PanelDuration.Record(totalMs, new KeyValuePair<string, object?>("panel.id", panel.Id));
        activity?.SetTag("panel.rows", targetRuns.Sum(r => r.Rows));
        activity?.SetTag("panel.db_ms", dbMs);
        if (error is not null) activity?.SetStatus(ActivityStatusCode.Error, error);
        _logger.LogInformation("Routing dashboard panel {PanelId} '{PanelTitle}' loaded in {TotalMs:0} ms (db {DbMs:0} ms, {Rows} rows){Error}",
            panel.Id, panel.Title, totalMs, dbMs, targetRuns.Sum(r => r.Rows), error is null ? string.Empty : " with errors: " + error);

        return new PanelResult(view, targetRuns, totalMs, dbMs, query.ProcessingMs + processing.Elapsed.TotalMilliseconds, query.IntervalMs, error);
    }

    /// <summary>
    /// The Grafana backend half of a panel: SQL targets and server-side expressions, returning the frames
    /// Grafana's /api/ds/query would return (before transformations and field config).
    /// </summary>
    public async Task<PanelQueryResult> QueryPanelAsync(GrafanaPanel panel, PanelRequest request, CancellationToken cancellationToken)
    {
        var resolution = panel.MaxDataPoints ?? Math.Max(1, request.WidthPx);
        var intervalMs = GrafanaTime.CalculateIntervalMs(request.TimeRange.From, request.TimeRange.To, resolution, panel.Interval);
        var hasExpressions = panel.Targets.Any(t => t.IsExpression);
        var sqlTargets = panel.Targets.Where(t => !t.IsExpression && t.RawSql is not null && (hasExpressions || !t.Hide)).ToList();

        // Interpolate before the first await: the variables object belongs to the page and may change afterwards.
        var context = new MacroContext(request.TimeRange.From, request.TimeRange.To, intervalMs, DateTime.UtcNow);
        var prepared = sqlTargets.Select(target =>
        {
            try
            {
                var interpolated = request.Variables.InterpolateSql(target.RawSql!);
                return (Target: target, Expanded: SqlMacroEngine.Expand(interpolated, context), Error: (string?)null);
            }
            catch (DashboardQueryException e)
            {
                return (Target: target, Expanded: (ExpandedSql?)null, Error: e.Message);
            }
        }).ToList();

        var runs = await Task.WhenAll(prepared.Select(p => RunTargetAsync(p.Target, p.Expanded, p.Error, request, cancellationToken)));
        var processing = Stopwatch.StartNew();
        var errors = runs.Where(r => r.Run.Error is not null).Select(r => $"{r.Run.RefId}: {r.Run.Error}").ToList();
        var sqlFrames = runs.ToDictionary(r => r.Run.RefId, r => r.Frames);

        var expressionFrames = new Dictionary<string, List<DataFrame>>();
        if (hasExpressions)
        {
            var vars = new Dictionary<string, List<ServerSideExpressions.SseValue>>();
            foreach (var (refId, frames) in sqlFrames)
            {
                try
                {
                    vars[refId] = ServerSideExpressions.Convert(frames);
                }
                catch (DashboardQueryException e)
                {
                    errors.Add($"{refId}: {e.Message}");
                }
            }

            foreach (var target in panel.Targets.Where(t => t.IsExpression))
            {
                try
                {
                    var frames = ServerSideExpressions.EvaluateMath(target.RefId, target.Expression ?? string.Empty, vars);
                    expressionFrames[target.RefId] = frames;
                    vars[target.RefId] = ServerSideExpressions.Convert(frames.Where(f => f.Fields.Count > 0).ToList());
                }
                catch (DashboardQueryException e)
                {
                    errors.Add($"{target.RefId}: {e.Message}");
                }
            }
        }

        var responseFrames = new List<DataFrame>();
        var byRefId = new Dictionary<string, List<DataFrame>>();
        foreach (var target in panel.Targets)
        {
            var frames = target.IsExpression
                ? expressionFrames.GetValueOrDefault(target.RefId)
                : sqlFrames.GetValueOrDefault(target.RefId);
            if (frames is null || target.Hide) continue;
            byRefId[target.RefId] = frames;
            responseFrames.AddRange(frames);
        }

        return new PanelQueryResult(byRefId, responseFrames, runs.Select(r => r.Run).ToList(), errors, intervalMs, processing.Elapsed.TotalMilliseconds);
    }

    private async Task<(TargetRun Run, List<DataFrame> Frames)> RunTargetAsync(GrafanaTarget target, ExpandedSql? expanded, string? preparationError,
        PanelRequest request, CancellationToken cancellationToken)
    {
        if (expanded is null)
        {
            return (new TargetRun(target.RefId, null, 0, 0, 0, preparationError), new List<DataFrame>());
        }

        var queued = Stopwatch.StartNew();
        try
        {
            var execution = await _executor.ExecuteAsync(expanded.Sql, cancellationToken);
            var queueMs = Math.Max(0, queued.Elapsed.TotalMilliseconds - execution.Duration.TotalMilliseconds);
            RoutingDashboardTelemetry.QueryDuration.Record(execution.Duration.TotalMilliseconds);
            var frame = SqlResultConverter.ToFrame(execution.Result);
            frame.Meta.ExecutedQueryString = expanded.Sql;
            frame.RefId = target.RefId;
            var processed = SqlFraming.Process(frame, target.Format, expanded.Fill, request.TimeRange.From, request.TimeRange.To);
            processed.RefId = target.RefId;
            return (new TargetRun(target.RefId, expanded.Sql, execution.Duration.TotalMilliseconds, queueMs, execution.Result.Rows.Count, null),
                new List<DataFrame> { processed });
        }
        catch (DashboardQueryException e)
        {
            return (new TargetRun(target.RefId, expanded.Sql, queued.Elapsed.TotalMilliseconds, 0, 0, e.Message), new List<DataFrame>());
        }
    }
}
