using CP6.Platform.EntityFramework.InboxV1;
using CP6.Platform.EntityFramework.OutboxV2;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using static M0Environment;

internal sealed class ProbeDatabase(NpgsqlConnection connection, string schema) : DbContext
{
    protected override void OnConfiguring(DbContextOptionsBuilder options) => options.UseNpgsql(connection);

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.AddCallerTransactionInboxV1(schema);
        model.AddPostgreSqlOutboxV2(schema);
        model.Entity<ProbeEffect>().ToTable("ProbeEffect", schema).HasKey(x => new { x.TenantId, x.Aggregate });
        model.Entity<ProbeFence>().ToTable("ProbeFence", schema).HasKey(x => x.Id);
    }

    internal static async Task Run(M0Environment env, Func<string, Task> cases)
    {
        var schema = "m0_" + Guid.NewGuid().ToString("N");
        await using var migrations = env.Source(TestDb, Migration);
        await using var tcp = await migrations.OpenAsync();
        await using var model = new ProbeDatabase(tcp, schema);
        var migration = model.Database.GenerateCreateScript() + OutboxPostgreSqlV2.GuardMigrationSql(schema) + $"""

            CREATE TABLE {schema}.claims (
                tenant_id uuid NOT NULL, claim_key text NOT NULL, state text NOT NULL,
                request_hash text NOT NULL, result text NOT NULL, id uuid NOT NULL DEFAULT gen_random_uuid(),
                PRIMARY KEY (tenant_id, id)
            );
            CREATE UNIQUE INDEX one_open_claim ON {schema}.claims (tenant_id, claim_key) WHERE state = 'open';
            ALTER TABLE {schema}.claims ENABLE ROW LEVEL SECURITY;
            ALTER TABLE {schema}.claims FORCE ROW LEVEL SECURITY;
            CREATE POLICY tenant_login ON {schema}.claims USING (
                tenant_id = CASE session_user
                  WHEN 'cp6_agent_test_runtime' THEN '11111111-1111-4111-8111-111111111111'::uuid
                  WHEN 'cp6_agent_test_runtime_b' THEN '22222222-2222-4222-8222-222222222222'::uuid
                END
            );
            CREATE TABLE {schema}.intent_guard (
                tenant_id uuid, owner_id text, intent_id text, input_hash text NOT NULL, receipt bytea NOT NULL,
                PRIMARY KEY (tenant_id, owner_id, intent_id)
            );
            CREATE TABLE {schema}.intent_effect (
                tenant_id uuid, owner_id text, intent_id text,
                PRIMARY KEY (tenant_id, owner_id, intent_id),
                FOREIGN KEY (tenant_id, owner_id, intent_id)
                    REFERENCES {schema}.intent_guard (tenant_id, owner_id, intent_id)
            );
            GRANT USAGE ON SCHEMA {schema} TO cp6_agent_test_runtime, cp6_agent_test_runtime_b;
            GRANT SELECT, INSERT, UPDATE ON ALL TABLES IN SCHEMA {schema} TO cp6_agent_test_runtime;
            GRANT SELECT, INSERT, UPDATE ON {schema}.claims TO cp6_agent_test_runtime_b;
            """;
        var evidence = "/srv/cp6/evidence/cp6-agent/m0-02";
        await File.WriteAllTextAsync(Path.Combine(evidence, "fixture-migration.sql"), migration);

        await using (var rehearsal = await tcp.BeginTransactionAsync())
        {
            await Sql(tcp, migration, rehearsal);
            await rehearsal.RollbackAsync();
        }
        Check((bool?)await Sql(tcp, $"SELECT to_regnamespace('{schema}') IS NULL") == true, "DDL 回滚无残留");
        await using (var applied = await tcp.BeginTransactionAsync())
        {
            await Sql(tcp, migration, applied);
            await applied.CommitAsync();
        }
        Pass("DB-迁移 DDL 回滚、同一迁移重跑提交");
        try
        {
            await cases(schema);
        }
        finally
        {
            await Sql(tcp, $"DROP SCHEMA {schema} CASCADE");
            Check((bool?)await Sql(tcp, $"SELECT to_regnamespace('{schema}') IS NULL") == true, "测试 schema 已清理");
        }
    }
}

internal sealed class ProbeEffect
{
    public Guid TenantId { get; set; }
    public string Aggregate { get; set; } = "";
    public int Version { get; set; }
    public string Hash { get; set; } = "";
    public byte[] Receipt { get; set; } = [];
}

internal sealed class ProbeFence
{
    public string Id { get; set; } = "";
    public bool ReadAllowed { get; set; } = true;
}
