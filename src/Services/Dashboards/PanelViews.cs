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

namespace NodeGuard.Services.Dashboards;

/// <summary>What a panel renders, independent of any UI framework.</summary>
public abstract record PanelView;

public sealed record NoDataView(string Message = "No data") : PanelView;

public sealed record StatItemView(string Title, string Value, string Color);

public sealed record StatView(IReadOnlyList<StatItemView> Items, string ColorMode, bool ShowTitles, bool Vertical) : PanelView;

public sealed record GaugeItemView(string Title, string Value, string Color, double Percent);

public sealed record GaugeBand(double FromPercent, double ToPercent, string Color);

public sealed record GaugeView(IReadOnlyList<GaugeItemView> Items, IReadOnlyList<GaugeBand> Bands, bool ShowThresholdMarkers, bool ShowTitles) : PanelView;

public sealed record BarGaugeItemView(string Title, string Value, string Color, double Percent, string GradientCss);

public sealed record BarGaugeView(IReadOnlyList<BarGaugeItemView> Items, bool ShowUnfilled, string DisplayMode) : PanelView;

/// <summary>A legend entry. <see cref="Hidden"/> entries start switched off (Grafana's "hide from visualization").</summary>
public sealed record LegendItemView(string Name, string Color, IReadOnlyList<string> Values, bool Hidden = false);

/// <param name="ShowHeader">Grafana shows a table legend's column titles only when the legend is sortable (not for pie charts).</param>
public sealed record LegendView(string Placement, bool AsTable, IReadOnlyList<string> Columns, IReadOnlyList<LegendItemView> Items, bool ShowHeader = true);

/// <summary>A chart drawn by ECharts in the browser; <see cref="OptionJson"/> is the ECharts option.</summary>
public sealed record ChartView(string Kind, string OptionJson, LegendView? Legend) : PanelView;

public sealed record TableCellView(string Text, string? Color, string? Background, string? TextOnBackground);

/// <param name="Align">"left", "right" or "center".</param>
public sealed record TableColumnView(string Header, string Align, string CellType);

/// <summary>
/// A table panel. Cells are formatted on demand so tables with tens of thousands of rows only format the
/// rows the browser actually shows.
/// </summary>
public sealed record TableView(IReadOnlyList<TableColumnView> Columns, int RowCount, int? InitialSortColumn,
    bool InitialSortDescending, string CellHeight, Func<int, int, TableCellView> Cell, Func<int, int, IComparable?> SortKey) : PanelView;
