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
using System.Diagnostics.Metrics;

namespace NodeGuard.Services.Dashboards;

public static class RoutingDashboardDefaults
{
    /// <summary>
    /// Panels that start disabled in a browser that has no saved choice ("Lite"). These were the panels
    /// whose queries took over 10 s on a production-sized database over the dashboard's default range.
    /// </summary>
    public static readonly IReadOnlyList<int> LiteDisabledPanelIds = new[] { 113, 206, 800, 801, 401, 402, 3, 1, 6, 303 };

    /// <summary>Auto-refresh switches itself off after this long, so a forgotten tab stops querying the database.</summary>
    public static readonly TimeSpan AutoRefreshMaxDuration = TimeSpan.FromMinutes(15);

    public static readonly IReadOnlyList<(string Label, TimeSpan Interval)> AutoRefreshIntervals = new[]
    {
        ("1m", TimeSpan.FromMinutes(1)),
        ("5m", TimeSpan.FromMinutes(5)),
        ("15m", TimeSpan.FromMinutes(15)),
    };

    public static readonly IReadOnlyList<(string Label, string From, string To)> TimePresets = new[]
    {
        ("Last 24 hours", "now-24h", "now"),
        ("Last 7 days", "now-7d", "now"),
        ("Last 30 days", "now-30d", "now"),
        ("Last 90 days", "now-90d", "now"),
        ("Last 6 months", "now-6M", "now"),
        ("Last 1 year", "now-1y", "now"),
    };

    /// <summary>Browser storage key (ProtectedLocalStorage) for this browser's dashboard choices.</summary>
    public const string StorageKey = "routing-dashboard:v1";

    /// <summary>Panel width assumed when the browser has not reported one yet (px).</summary>
    public const int FallbackPanelWidth = 1200;
}

public static class RoutingDashboardTelemetry
{
    public const string Name = "NodeGuard.RoutingDashboard";

    public static readonly ActivitySource ActivitySource = new(Name);

    public static readonly Meter Meter = new(Name);

    public static readonly Histogram<double> PanelDuration =
        Meter.CreateHistogram<double>("routing_dashboard.panel.duration", "ms", "Time to load one routing dashboard panel (queue + queries + processing)");

    public static readonly Histogram<double> QueryDuration =
        Meter.CreateHistogram<double>("routing_dashboard.query.duration", "ms", "Database time of one routing dashboard query");
}
