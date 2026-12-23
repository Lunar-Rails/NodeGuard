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
using NodeGuard.Services.Dashboards;

namespace NodeGuard.Shared.Dashboards;

public enum PanelStatus
{
    Waiting,
    Loading,
    Loaded,
    Error,
    Disabled,
}

/// <summary>What the page knows about one panel: on screen or not, enabled in this browser, latest result.</summary>
public sealed class PanelUiState
{
    public required GrafanaPanel Panel { get; init; }

    public bool Enabled { get; set; } = true;

    public bool Visible { get; set; }

    public int WidthPx { get; set; }

    public PanelStatus Status { get; set; } = PanelStatus.Waiting;

    public PanelResult? Result { get; set; }

    /// <summary>Dashboard generation (time range / variables / refresh) of the last load started.</summary>
    public int Generation { get; set; } = -1;

    /// <summary>Id of the last load started; a result is only applied if it belongs to the latest load.</summary>
    public int RequestId { get; set; }

    public CancellationTokenSource? Cancellation { get; set; }

    public double? RenderMs { get; set; }

    /// <summary>Last database time measured for this panel in this browser (ms).</summary>
    public double? LastDbMs { get; set; }

    /// <summary>Bumped every time a new result arrives, so charts redraw once per result.</summary>
    public int Version { get; set; }

    public string Badge
    {
        get
        {
            if (!Enabled) return LastDbMs is { } last ? $"off · last {FormatMs(last)}" : "off";
            return Status switch
            {
                PanelStatus.Waiting => Result is null ? "waiting" : Summary(Result),
                PanelStatus.Loading => "loading…",
                _ when Result is not null => Summary(Result),
                _ => string.Empty,
            };
        }
    }

    private string Summary(PanelResult result) =>
        $"{FormatMs(result.DbMs)} · {result.Rows.ToString("N0", CultureInfo.InvariantCulture)} rows" + (RenderMs is { } r ? $" · draw {r:0} ms" : string.Empty);

    /// <summary>The CSS class for a database time: slow from 10 s, medium from 3 s.</summary>
    public static string Heat(double? ms, string medium, string slow, string fast = "") => ms switch
    {
        >= 10_000 => slow,
        >= 3_000 => medium,
        _ => fast,
    };

    public static string FormatMs(double ms) => ms switch
    {
        < 1000 => $"{ms:0} ms",
        < 60_000 => (ms / 1000).ToString("0.0", CultureInfo.InvariantCulture) + " s",
        _ => $"{(int)(ms / 60_000)}m {(ms % 60_000) / 1000:0}s",
    };
}

/// <summary>Choices this browser remembers (ProtectedLocalStorage). Auto-refresh is deliberately not stored.</summary>
public sealed class RoutingDashboardBrowserState
{
    public string Preset { get; set; } = "full";

    public List<int> DisabledPanelIds { get; set; } = new();

    public Dictionary<int, double> LastDbMs { get; set; } = new();

    public string? From { get; set; }

    public string? To { get; set; }

    public Dictionary<string, List<string>> Variables { get; set; } = new();

    public static RoutingDashboardBrowserState CreateDefault() => new();
}

public sealed record BrowserInfo(string TimeZone, string Locale);
