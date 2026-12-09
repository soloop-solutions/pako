using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Pako.Tests.Chaos;

internal sealed record PlanNode(string NodeType, string? Relation, string? Index);

internal sealed record RecordedCommand(string Sql, IReadOnlyList<NpgsqlParameter> Parameters);

internal static class QueryPlan
{
    public static async Task<List<PlanNode>> ExplainAsync(DbContext db, string sql, IEnumerable<NpgsqlParameter>? parameters = null)
    {
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("EXPLAIN (FORMAT JSON) " + sql, connection);
        foreach (var parameter in parameters ?? []) command.Parameters.Add(parameter.Clone());
        var json = (string)(await command.ExecuteScalarAsync())!;
        using var document = JsonDocument.Parse(json);
        var nodes = new List<PlanNode>();
        Walk(document.RootElement[0].GetProperty("Plan"), nodes);
        return nodes;
    }

    public static Task<List<PlanNode>> ExplainAsync(DbContext db, RecordedCommand command) => ExplainAsync(db, command.Sql, command.Parameters);

    public static void AssertNoSeqScan(IReadOnlyCollection<PlanNode> plan, params string[] tables)
    {
        Assert.NotEmpty(plan);
        var scans = plan.Where(n => n.NodeType == "Seq Scan" && n.Relation is not null && tables.Contains(n.Relation)).ToList();
        Assert.True(scans.Count == 0, $"Sequential scan of {string.Join(", ", scans.Select(s => s.Relation))}; plan: {Describe(plan)}");
    }

    public static string Describe(IEnumerable<PlanNode> plan) =>
        string.Join(" > ", plan.Select(n => n.Relation is null ? n.NodeType : $"{n.NodeType}({n.Relation}{(n.Index is null ? "" : "/" + n.Index)})"));

    private static void Walk(JsonElement node, List<PlanNode> nodes)
    {
        nodes.Add(new PlanNode(
            node.GetProperty("Node Type").GetString()!,
            node.TryGetProperty("Relation Name", out var relation) ? relation.GetString() : null,
            node.TryGetProperty("Index Name", out var index) ? index.GetString() : null));
        if (!node.TryGetProperty("Plans", out var children)) return;
        foreach (var child in children.EnumerateArray()) Walk(child, nodes);
    }

    public sealed class Recorder : DbCommandInterceptor
    {
        public ConcurrentQueue<RecordedCommand> Commands { get; } = new();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Enqueue(new RecordedCommand(command.CommandText, command.Parameters.Cast<NpgsqlParameter>().Select(p => p.Clone()).ToList()));
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
