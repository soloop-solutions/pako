using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Pako.Infrastructure;

namespace Pako.Tests;

// Tests run against real Postgres (backend/docker-compose.yml on :5433). A single schema is
// migrated once at process start and its DDL is captured. Subsequent CreateAsync calls either
// clone a fresh schema (first N calls, where N = parallelism) or reuse a pooled schema after
// TRUNCATE. This keeps full isolation (real unique indexes, triggers, transactions, row locks)
// while avoiding the cost of cloning 178 tables per test.
//
// ReturnAsync(db) replaces the old db.DisposeAsync() — it returns the schema to the pool.
// CreateAdditionalContext remains unchanged (extra connections on the same schema).
internal static class PostgresTestDatabase
{
    private static readonly string AdminConnectionString =
        Environment.GetEnvironmentVariable("PAKO_TEST_POSTGRES_CONNECTION")
        ?? "Host=localhost;Port=5433;Database=pako_dev;Username=postgres;Password=postgres";

    private const string TemplateSchema = "test_template";
    private static readonly SemaphoreSlim _initLock = new(1, 1);
    private static bool _templateReady;

    // The full SQL text that creates all tables + indexes + constraints + triggers + sequences
    // in the caller's current search_path, extracted once from the migrated template.
    private static string? _cloneSql;

    // A TRUNCATE ... RESTART IDENTITY CASCADE for every user table, built once from the template.
    private static string? _truncateSql;

    // Schema pool: schemas ready for reuse after TRUNCATE.
    private static readonly ConcurrentBag<string> _pool = new();

    // Tracks which DbContext instance "owns" a schema (only the primary context from CreateAsync).
    // Additional contexts from CreateAdditionalContext are NOT owners.
    private static readonly ConcurrentDictionary<int, string> _owners = new();

    static PostgresTestDatabase()
    {
        using var admin = new NpgsqlConnection(AdminConnectionString);
        admin.Open();

        using (var extension = admin.CreateCommand())
        {
            extension.CommandText = "CREATE EXTENSION IF NOT EXISTS pg_trgm SCHEMA public";
            extension.ExecuteNonQuery();
        }

        // Sweep stale test schemas left behind by crashed runs.
        // Drop one at a time to avoid exhausting Postgres' lock table (each CASCADE acquires
        // locks on every object in the schema; a single DO block with 50+ schemas overflows
        // max_locks_per_transaction × max_connections).
        var staleSchemas = new List<string>();
        using (var list = admin.CreateCommand())
        {
            list.CommandText = "SELECT schema_name FROM information_schema.schemata WHERE schema_name LIKE 'test\\_%' ESCAPE '\\'";
            using var reader = list.ExecuteReader();
            while (reader.Read()) staleSchemas.Add(reader.GetString(0));
        }

        foreach (var schema in staleSchemas)
        {
            using var drop = admin.CreateCommand();
            drop.CommandText = $"DROP SCHEMA \"{schema}\" CASCADE";
            drop.ExecuteNonQuery();
        }
    }

    private static async Task EnsureTemplateAsync()
    {
        if (_templateReady) return;
        await _initLock.WaitAsync();
        try
        {
            if (_templateReady) return;

            // 1. Create and migrate the template schema once.
            await using (var admin = new NpgsqlConnection(AdminConnectionString))
            {
                await admin.OpenAsync();
                await using var cmd = admin.CreateCommand();
                cmd.CommandText = $"CREATE SCHEMA \"{TemplateSchema}\"";
                await cmd.ExecuteNonQueryAsync();
            }

            var templateCs = new NpgsqlConnectionStringBuilder(AdminConnectionString)
                { SearchPath = TemplateSchema, Pooling = false }.ConnectionString;
            var opts = new DbContextOptionsBuilder<PakoDbContext>().UseNpgsql(templateCs).Options;
            await using (var db = new PakoDbContext(opts))
            {
                await db.Database.MigrateAsync();
            }

            // 2. Dump the template schema's DDL and build the TRUNCATE statement.
            await using (var admin = new NpgsqlConnection(AdminConnectionString))
            {
                await admin.OpenAsync();

                var tables = new List<string>();
                await using (var cmd = admin.CreateCommand())
                {
                    cmd.CommandText = $"SELECT tablename FROM pg_tables WHERE schemaname = '{TemplateSchema}' ORDER BY tablename";
                    await using var reader = await cmd.ExecuteReaderAsync();
                    while (await reader.ReadAsync()) tables.Add(reader.GetString(0));
                }

                // Build TRUNCATE statement for all user tables (skip __EFMigrationsHistory).
                var userTables = tables.Where(t => t != "__EFMigrationsHistory").ToList();
                if (userTables.Count > 0)
                {
                    _truncateSql = "TRUNCATE " + string.Join(", ", userTables.Select(t => $"\"{t}\""))
                                   + " RESTART IDENTITY CASCADE";
                }

                await using (var cmd = admin.CreateCommand())
                {
                    cmd.CommandText = $@"
                        CREATE OR REPLACE FUNCTION pg_temp.dump_schema_ddl(src text)
                        RETURNS text LANGUAGE plpgsql AS $$
                        DECLARE
                            rec record;
                            result text := '';
                        BEGIN
                            -- 1. Create all tables (columns, defaults, constraints, indexes)
                            FOR rec IN
                                SELECT c.relname AS tablename
                                FROM pg_class c
                                JOIN pg_namespace n ON n.oid = c.relnamespace
                                WHERE n.nspname = src AND c.relkind = 'r'
                                ORDER BY c.relname
                            LOOP
                                result := result || format(
                                    'CREATE TABLE %I (LIKE %I.%I INCLUDING ALL);',
                                    rec.tablename, src, rec.tablename
                                ) || E'\n';
                            END LOOP;

                            -- 1b. LIKE ... INCLUDING ALL renames indexes; restore the template's index names
                            FOR rec IN
                                SELECT indexname, tablename, replace(substring(indexdef from ' USING .*'), 'public.', '') AS def
                                FROM pg_indexes
                                WHERE schemaname = src
                                ORDER BY tablename, indexname
                            LOOP
                                result := result || format(
                                    'DO $x$ DECLARE old text; BEGIN SELECT indexname INTO old FROM pg_indexes WHERE schemaname = current_schema() AND tablename = %L AND replace(substring(indexdef from '' USING .*''), ''public.'', '''') = %L AND indexname <> %L LIMIT 1; IF old IS NOT NULL THEN EXECUTE format(''ALTER INDEX %%I RENAME TO %%I'', old, %L); END IF; END $x$;',
                                    rec.tablename, rec.def, rec.indexname, rec.indexname
                                ) || E'\n';
                            END LOOP;

                            -- 2. FK constraints (reference tables in the new schema, not the template)
                            FOR rec IN
                                SELECT
                                    cl.relname AS tablename,
                                    con.conname,
                                    replace(
                                        pg_get_constraintdef(con.oid),
                                        format('%I.', src),
                                        ''
                                    ) AS condef
                                FROM pg_constraint con
                                JOIN pg_class cl ON cl.oid = con.conrelid
                                JOIN pg_namespace n ON n.oid = cl.relnamespace
                                WHERE n.nspname = src AND con.contype = 'f'
                            LOOP
                                result := result || format(
                                    'ALTER TABLE %I ADD CONSTRAINT %I %s;',
                                    rec.tablename, rec.conname, rec.condef
                                ) || E'\n';
                            END LOOP;

                            -- 3. Functions (trigger functions created by raw SQL migrations)
                            FOR rec IN
                                SELECT
                                    p.proname,
                                    pg_get_functiondef(p.oid) AS funcdef
                                FROM pg_proc p
                                JOIN pg_namespace n ON n.oid = p.pronamespace
                                WHERE n.nspname = src
                            LOOP
                                -- Rewrite the function definition to remove the schema qualification
                                result := result || replace(rec.funcdef, format('%I.', src), '') || ';' || E'\n';
                            END LOOP;

                            -- 4. Triggers
                            FOR rec IN
                                SELECT
                                    t.tgname,
                                    cl.relname AS tablename,
                                    pg_get_triggerdef(t.oid) AS trigdef
                                FROM pg_trigger t
                                JOIN pg_class cl ON cl.oid = t.tgrelid
                                JOIN pg_namespace n ON n.oid = cl.relnamespace
                                WHERE n.nspname = src
                                    AND NOT t.tgisinternal
                            LOOP
                                -- Rewrite trigger def to remove template schema references
                                result := result || replace(rec.trigdef, format('%I.', src), '') || ';' || E'\n';
                            END LOOP;

                            -- 5. Copy __EFMigrationsHistory rows
                            result := result || format(
                                'INSERT INTO ""__EFMigrationsHistory"" SELECT * FROM %I.""__EFMigrationsHistory"";',
                                src
                            ) || E'\n';

                            RETURN result;
                        END;
                        $$;
                        SELECT pg_temp.dump_schema_ddl('{TemplateSchema}');
                    ";
                    _cloneSql = (string?)await cmd.ExecuteScalarAsync();
                }
            }

            _templateReady = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    /// <summary>
    /// Returns a fresh PakoDbContext on an isolated, empty schema. The schema is either cloned
    /// from the template (first use) or recycled from the pool (TRUNCATE, ~1-5ms).
    /// Call <see cref="ReturnAsync"/> instead of db.DisposeAsync() to return the schema to the pool.
    /// </summary>
    public static async Task<PakoDbContext> CreateAsync(Pako.Infrastructure.Audit.IAuditContext? auditContext = null)
    {
        await EnsureTemplateAsync();

        string schema;
        if (_pool.TryTake(out var pooled))
        {
            schema = pooled;
            await ResetSchemaAsync(schema);
        }
        else
        {
            schema = $"test_{Guid.NewGuid():N}";
            await CloneSchemaAsync(schema);
        }

        var connectionString = new NpgsqlConnectionStringBuilder(AdminConnectionString)
            { SearchPath = schema, Pooling = false }.ConnectionString;
        var options = new DbContextOptionsBuilder<PakoDbContext>().UseNpgsql(connectionString).Options;

        var db = new PakoDbContext(options, auditContext);
        _owners[db.GetHashCode()] = schema;
        return db;
    }

    /// <summary>
    /// Disposes the context and returns its schema to the pool for reuse.
    /// Safe to call on contexts from both CreateAsync and CreateAdditionalContext —
    /// only schemas from CreateAsync are actually pooled.
    /// </summary>
    public static async Task ReturnAsync(PakoDbContext db)
    {
        var hash = db.GetHashCode();
        await db.DisposeAsync();
        if (_owners.TryRemove(hash, out var schema))
        {
            _pool.Add(schema);
        }
    }

    // B5: a genuine concurrency test (50 parallel posts) needs 50 independent connections
    // against the SAME already-migrated schema — a single DbContext isn't thread-safe for
    // concurrent operations, and CreateAsync() always mints a brand-new empty schema, which is
    // the opposite of what's needed here. Same connection string as an existing context (same
    // search_path, same Pooling=false), just no migration — the schema is already there.
    public static PakoDbContext CreateAdditionalContext(PakoDbContext existing, Pako.Infrastructure.Audit.IAuditContext? auditContext = null)
    {
        var connectionString = existing.Database.GetConnectionString()!;
        var options = new DbContextOptionsBuilder<PakoDbContext>().UseNpgsql(connectionString).Options;
        return new PakoDbContext(options, auditContext);
    }

    private static async Task CloneSchemaAsync(string schema)
    {
        await using var admin = new NpgsqlConnection(AdminConnectionString);
        await admin.OpenAsync();
        await using var cmd = admin.CreateCommand();
        cmd.CommandText = $"CREATE SCHEMA \"{schema}\"; SET search_path TO \"{schema}\"; {_cloneSql}";
        await cmd.ExecuteNonQueryAsync();
    }

    // Tables with write-once triggers (audit_entries, fiscal_documents) block TRUNCATE.
    // A TRUNCATE ... RESTART IDENTITY CASCADE built once from the template table list.
    // We disable triggers for the truncation and re-enable immediately after.
    private static string? _resetSql;

    private static async Task ResetSchemaAsync(string schema)
    {
        if (_resetSql == null && _truncateSql != null)
        {
            // Build the full reset SQL once: disable all user triggers, truncate, re-enable.
            _resetSql = "SET session_replication_role = 'replica'; "
                        + _truncateSql + "; "
                        + "SET session_replication_role = 'origin';";
        }
        if (_resetSql == null) return;

        var cs = new NpgsqlConnectionStringBuilder(AdminConnectionString)
            { SearchPath = schema, Pooling = false }.ConnectionString;
        await using var conn = new NpgsqlConnection(cs);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = _resetSql;
        await cmd.ExecuteNonQueryAsync();
    }
}
