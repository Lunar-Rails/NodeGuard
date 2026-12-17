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
using System.Globalization;
using System.Text.RegularExpressions;
using Npgsql;
using Npgsql.Schema;
using NodeGuard.Helpers;

namespace NodeGuard.Services.Dashboards;

/// <summary>A column as Postgres described it, with every value kept in Postgres' text form.</summary>
public sealed record RawSqlColumn(string Name, uint TypeOid);

public sealed class RawSqlResult
{
    public List<RawSqlColumn> Columns { get; } = new();

    public List<string?[]> Rows { get; } = new();

    public List<string> Notices { get; } = new();
}

public sealed record SqlExecution(RawSqlResult Result, TimeSpan Duration);

public interface IDashboardQueryExecutor
{
    /// <summary>Runs one dashboard query read-only, under the statement timeout and the global concurrency limit.</summary>
    Task<SqlExecution> ExecuteAsync(string sql, CancellationToken cancellationToken);
}

/// <summary>
/// Runs dashboard SQL on its own small Npgsql pool. Queries run one transaction each, read-only, with a
/// statement timeout; at most <see cref="Constants.ROUTING_DASHBOARD_MAX_CONCURRENT_QUERIES"/> run at once,
/// whatever the number of open dashboards. Values are fetched as text so numeric columns convert to
/// float64 exactly like Grafana's pgx driver does (shortest correctly rounded parse).
/// </summary>
public sealed class DashboardQueryExecutor : IDashboardQueryExecutor, IAsyncDisposable
{
    /// <summary>Grafana's default SQL row limit.</summary>
    public const int RowLimit = 1_000_000;

    private readonly NpgsqlDataSource _dataSource;
    private readonly SemaphoreSlim _gate;
    private readonly int _timeoutSeconds;

    public DashboardQueryExecutor()
        : this(Constants.ROUTING_DASHBOARD_POSTGRES_CONNECTIONSTRING ?? Constants.POSTGRES_CONNECTIONSTRING,
            Constants.ROUTING_DASHBOARD_MAX_CONCURRENT_QUERIES,
            Constants.ROUTING_DASHBOARD_QUERY_TIMEOUT_SECONDS)
    {
    }

    public DashboardQueryExecutor(string connectionString, int maxConcurrentQueries, int timeoutSeconds)
    {
        maxConcurrentQueries = Math.Max(1, maxConcurrentQueries);
        var builder = new NpgsqlConnectionStringBuilder(connectionString)
        {
            ApplicationName = "NodeGuard routing dashboard",
            MaxPoolSize = maxConcurrentQueries,
        };
        _dataSource = NpgsqlDataSource.Create(builder.ConnectionString);
        _gate = new SemaphoreSlim(maxConcurrentQueries, maxConcurrentQueries);
        _timeoutSeconds = Math.Max(1, timeoutSeconds);
    }

    public async Task<SqlExecution> ExecuteAsync(string sql, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var stopwatch = Stopwatch.StartNew();
            await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using (var setup = new NpgsqlCommand(
                             $"SET TRANSACTION READ ONLY; SET LOCAL statement_timeout = '{_timeoutSeconds}s'", connection, transaction))
            {
                await setup.ExecuteNonQueryAsync(cancellationToken);
            }

            var result = new RawSqlResult();
            await using (var command = new NpgsqlCommand(sql, connection, transaction)
                         {
                             AllResultTypesAreUnknown = true,
                             CommandTimeout = _timeoutSeconds + 15,
                         })
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            {
                var first = true;
                do
                {
                    if (reader.FieldCount == 0) continue;
                    var schema = await reader.GetColumnSchemaAsync(cancellationToken);
                    if (first)
                    {
                        foreach (NpgsqlDbColumn column in schema)
                        {
                            result.Columns.Add(new RawSqlColumn(column.ColumnName, column.TypeOID));
                        }

                        first = false;
                    }
                    else if (schema.Count != result.Columns.Count ||
                             schema.Select(c => c.ColumnName).Where((n, i) => n != result.Columns[i].Name).Any())
                    {
                        throw new DashboardQueryException("incompatible result structure between statements");
                    }

                    while (await reader.ReadAsync(cancellationToken))
                    {
                        if (result.Rows.Count == RowLimit)
                        {
                            result.Notices.Add($"Results have been limited to {RowLimit} because the SQL row limit was reached");
                            break;
                        }

                        var row = new string?[reader.FieldCount];
                        for (var i = 0; i < row.Length; i++)
                        {
                            row[i] = await reader.IsDBNullAsync(i, cancellationToken) ? null : reader.GetString(i);
                        }

                        result.Rows.Add(row);
                    }
                } while (await reader.NextResultAsync(cancellationToken));
            }

            await transaction.RollbackAsync(CancellationToken.None);
            return new SqlExecution(result, stopwatch.Elapsed);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.QueryCanceled && !cancellationToken.IsCancellationRequested)
        {
            throw new DashboardQueryException($"db query error: statement timed out after {_timeoutSeconds}s", e);
        }
        catch (PostgresException e)
        {
            throw new DashboardQueryException("db query error: " + e.MessageText, e);
        }
        finally
        {
            _gate.Release();
        }
    }

    public ValueTask DisposeAsync() => _dataSource.DisposeAsync();
}

/// <summary>
/// Converts Postgres text-format results into a <see cref="DataFrame"/> with Grafana's type mapping
/// (sqleng <c>getFieldTypesFromDescriptions</c> / <c>convertPostgresValue</c>).
/// </summary>
public static class SqlResultConverter
{
    private const uint Bool = 16, Bytea = 17, Char = 18, Int8 = 20, Int2 = 21, Int4 = 23, Text = 25, Json = 114,
        Float4 = 700, Float8 = 701, Unknown = 705, Bpchar = 1042, Varchar = 1043, Date = 1082, Timestamp = 1114,
        TimestampTz = 1184, Numeric = 1700, Jsonb = 3802;

    private static readonly Regex TimestampPattern = new(
        @"^(?<date>\d{4,}-\d{2}-\d{2})[ T](?<time>\d{2}:\d{2}:\d{2})(?<frac>\.\d+)?(?:(?<sign>[+-])(?<oh>\d{2})(?::?(?<om>\d{2}))?(?::?(?<os>\d{2}))?)?$",
        RegexOptions.Compiled);

    /// <summary>pgx type names of the "metric" column candidates (sqleng MetricColumnTypes for Postgres).</summary>
    public static bool IsMetricColumnType(uint oid) => oid is Unknown or Text or Varchar or Char or Bpchar;

    public static DataFieldType FieldTypeFor(uint oid) => oid switch
    {
        Int2 or Int4 or Int8 or Float4 or Float8 or Numeric => DataFieldType.Number,
        Bool => DataFieldType.Boolean,
        Timestamp or TimestampTz or Date => DataFieldType.Time,
        Json or Jsonb => DataFieldType.Other,
        _ => DataFieldType.String,
    };

    public static DataFrame ToFrame(RawSqlResult result)
    {
        var fields = new List<DataField>();
        for (var c = 0; c < result.Columns.Count; c++)
        {
            var column = result.Columns[c];
            var field = new DataField(column.Name, FieldTypeFor(column.TypeOid), new List<object?>(result.Rows.Count))
            {
                SourceType = column.TypeOid.ToString(CultureInfo.InvariantCulture),
            };
            foreach (var row in result.Rows)
            {
                field.Values.Add(Convert(row[c], column.TypeOid));
            }

            fields.Add(field);
        }

        var frame = new DataFrame(string.Empty, fields);
        frame.Meta.Notices.AddRange(result.Notices);
        return frame;
    }

    public static object? Convert(string? text, uint oid)
    {
        if (text is null) return null;
        switch (oid)
        {
            case Int2:
            case Int4:
            case Int8:
                return (double)long.Parse(text, CultureInfo.InvariantCulture);
            case Float4:
            case Float8:
            case Numeric:
                return ParseFloat(text);
            case Bool:
                return text == "t" || text == "true";
            case Timestamp:
            case TimestampTz:
            case Date:
                return ParseTimestamp(text);
            case Bytea:
                return text;
            default:
                return text;
        }
    }

    public static double ParseFloat(string text) => text switch
    {
        "NaN" => double.NaN,
        "Infinity" => double.PositiveInfinity,
        "-Infinity" => double.NegativeInfinity,
        _ => double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture),
    };

    /// <summary>Parses Postgres ISO DateStyle output; values without an offset are UTC (as pgx reads them).</summary>
    public static DateTime? ParseTimestamp(string text)
    {
        if (text is "infinity" or "-infinity") return null;
        if (text.Length == 10 && DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dateOnly))
        {
            return DateTime.SpecifyKind(dateOnly, DateTimeKind.Utc);
        }

        var match = TimestampPattern.Match(text);
        if (!match.Success) return null;
        var baseTime = DateTime.ParseExact(match.Groups["date"].Value + " " + match.Groups["time"].Value, "yyyy-MM-dd HH:mm:ss",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        if (match.Groups["frac"].Success)
        {
            var frac = match.Groups["frac"].Value[1..].PadRight(7, '0')[..7];
            baseTime = baseTime.AddTicks(long.Parse(frac, CultureInfo.InvariantCulture));
        }

        if (match.Groups["sign"].Success)
        {
            var offset = new TimeSpan(
                int.Parse(match.Groups["oh"].Value, CultureInfo.InvariantCulture),
                match.Groups["om"].Success ? int.Parse(match.Groups["om"].Value, CultureInfo.InvariantCulture) : 0,
                match.Groups["os"].Success ? int.Parse(match.Groups["os"].Value, CultureInfo.InvariantCulture) : 0);
            baseTime = match.Groups["sign"].Value == "+" ? baseTime - offset : baseTime + offset;
        }

        return DateTime.SpecifyKind(baseTime, DateTimeKind.Utc);
    }
}
