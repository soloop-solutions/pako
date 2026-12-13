using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Sef.Cloud.Data;
using Sef.Core.Store;

namespace Sef.Tests;

public class StoreDialectTests
{
    private static string MigrationPath([CallerFilePath] string source = "") =>
        Directory.GetFiles(Path.Combine(Path.GetDirectoryName(source)!, "..", "..", "src", "Sef.Cloud", "Data", "Migrations"), "*_InitialSefSchema.cs")
            .Single();

    [Fact]
    public void CloudTrigger_GuardsExactlySignedColumns()
    {
        var migration = File.ReadAllText(MigrationPath());
        var start = migration.IndexOf("CREATE FUNCTION sef.coupons_write_once()", StringComparison.Ordinal);
        var end = migration.IndexOf("$$ LANGUAGE plpgsql;", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "The coupons write-once trigger was not found in InitialSefSchema.");
        var columns = Regex.Matches(migration[start..end], @"OLD\.""""(\w+)"""" IS DISTINCT FROM NEW\.""""\1""""")
            .Select(m => m.Groups[1].Value)
            .ToList();
        Assert.Equal(17, columns.Count);
        Assert.Equal(columns, SignedColumns.Coupons);
    }

    [Fact]
    public async Task NpgsqlDialect_TryAcquire_SecondCallerGetsNull_ReleasedOnDispose()
    {
        await using var database = await SefDatabase.CreateAsync();
        await using var first = database.CreateContext();
        await using var second = database.CreateContext();
        var key = $"sef-test:{Guid.NewGuid():D}";

        var held = await NpgsqlStoreDialect.Instance.TryAcquireAsync(first, key, CancellationToken.None);
        Assert.NotNull(held);
        Assert.Null(await NpgsqlStoreDialect.Instance.TryAcquireAsync(second, key, CancellationToken.None));

        await held.DisposeAsync();
        var again = await NpgsqlStoreDialect.Instance.TryAcquireAsync(second, key, CancellationToken.None);
        Assert.NotNull(again);
        await again.DisposeAsync();
        Assert.Same(NpgsqlStoreDialect.Instance, first.Dialect);
    }
}
