using Microsoft.EntityFrameworkCore;
using Sef.Local.Data;

namespace Sef.Local;

public sealed class LocalProgram
{
    public static async Task<int> Main(string[] args)
    {
        var dataDirectory = Environment.GetEnvironmentVariable("SEF_LOCAL_DATA");
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            await Console.Error.WriteLineAsync("SEF_LOCAL_DATA is required.");
            return 64;
        }
        Directory.CreateDirectory(dataDirectory);
        await using var db = new LocalDbContext(new DbContextOptionsBuilder<LocalDbContext>()
            .UseSqlite(LocalDbContext.ConnectionString(dataDirectory))
            .Options);
        await db.Database.MigrateAsync();
        return 0;
    }
}
