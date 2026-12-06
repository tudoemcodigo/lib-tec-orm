using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Testcontainers.PostgreSql;
using TEC.Core.Common.Results;
using TEC.Core.Domain;
using TEC.Core.Security;
using TEC.ORM.Abstractions;
using TEC.ORM.EntityFrameworkCore;
using TEC.ORM.EntityFrameworkCore.Configuration;
using TEC.ORM.EntityFrameworkCore.Diagnostics;
using TEC.ORM.EntityFrameworkCore.Security;
using TEC.ORM.EntityFrameworkCore.Security.RowLevelSecurity;
using TEC.ORM.EntityFrameworkCore.SoftDelete;
using TEC.ORM.PostgreSql.Dialect;
using TEC.ORM.Queries;

namespace TEC.ORM.Tests.Security.RowLevelSecurity;

/// <summary>
/// Row-Level Security contra PostgreSQL real (container): a política no banco, o papel da aplicação sem BYPASSRLS e a
/// transação com <c>set_config</c> do TEC.ORM. Exige Docker.
/// </summary>
[Category(TestCategories.Integration)]
public sealed class RowLevelSecurityPostgreSqlTests
{
    private const string Setting = "app.tenant_id";
    private const string AppPassword = "app-test-only";

    [Test]
    public async Task Tenant_sees_only_its_own_rows_through_the_repository()
    {
        var (created, id) = await CreateAsync("tenant-a", "contrato-a");

        var tenantA = await Repository("tenant-a");
        var tenantB = await Repository("tenant-b");

        var seenByA = await tenantA.Repository.GetByIdAsync(id);
        var seenByB = await tenantB.Repository.GetByIdAsync(id);

        await Assert.That(created.IsSuccess).IsTrue();
        await Assert.That(seenByA.IsSuccess).IsTrue();
        await Assert.That(seenByB.IsSuccess).IsFalse();
    }

    [Test]
    public async Task Operation_without_tenant_is_refused_and_reads_nothing()
    {
        var (_, id) = await CreateAsync("tenant-a", "contrato-sem-tenant");

        var semTenant = await Repository(tenant: null);
        var result = await semTenant.Repository.GetByIdAsync(id);

        await Assert.That(result.IsSuccess).IsFalse();
    }

    [Test]
    public async Task Command_outside_a_transaction_is_refused_not_silently_empty()
    {
        await CreateAsync("tenant-a", "contrato-fora-da-transacao");
        await using var context = await ContextAsync("tenant-a");

        // Sem transação o tenant não existiria: a consulta falha alto, em vez de devolver zero linhas
        await Assert.That(async () => await context.Docs.AsNoTracking().ToListAsync()).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Tenant_is_not_visible_to_the_next_request_on_the_same_pooled_connection()
    {
        // Tenants próprios do teste: a tabela é compartilhada pela suíte, e linhas de outros testes não podem contar aqui
        string a = UniqueTenant(), b = UniqueTenant();
        await CreateAsync(a, "doc-a-1");
        await CreateAsync(a, "doc-a-2");
        await CreateAsync(b, "doc-b-1");

        int countA = await CountInTransactionAsync(a);
        int countB = await CountInTransactionAsync(b);
        int countAAgain = await CountInTransactionAsync(a);

        await Assert.That(countA).IsEqualTo(2);
        await Assert.That(countB).IsEqualTo(1);
        await Assert.That(countAAgain).IsEqualTo(2);
    }

    [Test]
    public async Task Tenant_cannot_insert_a_row_for_another_tenant()
    {
        await using var context = await ContextAsync("tenant-a");
        await using var transaction = await context.Database.BeginTransactionAsync();
        context.Docs.Add(new Doc { Id = Guid.NewGuid(), TenantId = "tenant-b", Name = "invasao" });

        // A política WITH CHECK recusa a linha de outro tenant
        await Assert.That(async () => await context.SaveChangesAsync()).Throws<DbUpdateException>();
    }

    [Test]
    public async Task Application_role_cannot_bypass_row_level_security()
    {
        await using var connection = await OpenAppConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT current_user || ':' || (SELECT rolbypassrls::text FROM pg_roles WHERE rolname = current_user)";

        var value = (string?)await command.ExecuteScalarAsync();

        await Assert.That(value).IsEqualTo("gap_app:false");
    }

    [Test]
    public async Task Dapper_query_runs_with_the_tenant_of_the_identity()
    {
        string a = UniqueTenant(), b = UniqueTenant();
        await CreateAsync(a, "relatorio-a");
        await CreateAsync(b, "relatorio-b");

        var executor = new OrmQueryExecutor(new AppConnection(), new OrmOperationRunner(NullLogger<OrmOperationRunner>.Instance, Options()),
            Options(), null, new User(a));

        var rows = await executor.QueryAsync<DocRow>(SqlQuery.Create("relatorios", "SELECT \"Name\" FROM docs ORDER BY \"Name\""));

        await Assert.That(rows.IsSuccess).IsTrue();
        await Assert.That(rows.Value!.Select(r => r.Name).ToArray()).IsEquivalentTo(new[] { "relatorio-a" });
    }

    // ---------------- Infraestrutura ----------------

    private static readonly Lazy<Task<PostgreSqlContainer>> Container = new(StartContainerAsync);

    private static async Task<PostgreSqlContainer> StartContainerAsync()
    {
        var container = new PostgreSqlBuilder().WithImage("postgres:17-alpine").WithUsername("postgres").WithPassword("super-test-only")
            .WithDatabase("gap_test").Build();
        await container.StartAsync();

        // Papel da aplicação sem BYPASSRLS; tabela com FORCE RLS: nem o dono da tabela contorna a política
        await ExecAsync(container, """
            CREATE ROLE gap_app LOGIN PASSWORD 'app-test-only' NOBYPASSRLS;
            CREATE TABLE docs ("Id" uuid PRIMARY KEY, "TenantId" text NOT NULL, "Name" text NOT NULL,
                "IsDeleted" boolean NOT NULL DEFAULT false, "DeletedAt" timestamptz NULL);
            ALTER TABLE docs ENABLE ROW LEVEL SECURITY;
            ALTER TABLE docs FORCE ROW LEVEL SECURITY;
            CREATE POLICY tenant_isolation ON docs
                USING ("TenantId" = current_setting('app.tenant_id', true))
                WITH CHECK ("TenantId" = current_setting('app.tenant_id', true));
            GRANT SELECT, INSERT, UPDATE, DELETE ON docs TO gap_app;
            """);
        return container;
    }

    private static async Task ExecAsync(PostgreSqlContainer container, string sql)
    {
        await using var connection = new NpgsqlConnection(container.GetConnectionString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string> AppConnectionStringAsync()
    {
        var container = await Container.Value;
        return new NpgsqlConnectionStringBuilder(container.GetConnectionString())
        {
            Username = "gap_app",
            Password = AppPassword
        }.ConnectionString;
    }

    private static async Task<NpgsqlConnection> OpenAppConnectionAsync()
    {
        var connection = new NpgsqlConnection(await AppConnectionStringAsync());
        await connection.OpenAsync();
        return connection;
    }

    private static OrmOptions Options()
    {
        var options = new OrmOptions
        {
            ConnectionSecretName = "pg-test",
            Dialect = new PostgreSqlDialect(),
            EnableRowLevelSecurity = true
        };
        options.Validate();
        return options;
    }

    private static async Task<DocsContext> ContextAsync(string? tenant)
    {
        var options = new DbContextOptionsBuilder<DocsContext>()
            .UseNpgsql(await AppConnectionStringAsync())
            .AddInterceptors(
                new TenantTransactionInterceptor(() => tenant, new PostgreSqlDialect().TenantSessionSql!, Setting),
                new TenantCommandGuardInterceptor())
            .Options;
        return new DocsContext(options);
    }

    private static async Task<(Result<Doc> Result, Guid Id)> CreateAsync(string tenant, string name)
    {
        var id = Guid.NewGuid();
        var repository = await Repository(tenant);
        var result = await repository.Repository.CreateAsync(new Doc { Id = id, TenantId = tenant, Name = name });
        return (result, id);
    }

    private static async Task<(DocsContext Context, OrmRepository<Doc, Guid> Repository)> Repository(string? tenant)
    {
        var context = await ContextAsync(tenant);
        var options = Options();
        var runner = new OrmOperationRunner(NullLogger<OrmOperationRunner>.Instance, options);
        return (context, new OrmRepository<Doc, Guid>(context, runner, options));
    }

    private static string UniqueTenant() => "tenant-" + Guid.NewGuid().ToString("N");

    private static async Task<int> CountInTransactionAsync(string tenant)
    {
        await using var context = await ContextAsync(tenant);
        await using var transaction = await context.Database.BeginTransactionAsync();
        return await context.Docs.AsNoTracking().CountAsync();
    }

    private sealed class User(string tenant) : ICurrentUser
    {
        public PrincipalKind Kind => PrincipalKind.User;

        public string? Id => "usuario-teste";

        public string? TenantId => tenant;
    }

    private sealed class AppConnection : IOrmConnectionSecurity
    {
        public async Task<Result<DbConnection>> OpenConnectionAsync(OrmConnectionKind kind, CancellationToken cancellationToken)
        {
            var connection = new NpgsqlConnection(await AppConnectionStringAsync());
            await connection.OpenAsync(cancellationToken);
            return Result.Success<DbConnection>(connection);
        }

        public Task<Result> ConfigureConnectionAsync(DbConnection connection, OrmConnectionKind kind, CancellationToken cancellationToken) =>
            Task.FromResult(Result.Success());
    }

    public sealed class DocRow
    {
        public string Name { get; set; } = string.Empty;
    }
}

public sealed class Doc : IEntity<Guid>, ISoftDelete
{
    public Guid Id { get; set; }

    public string TenantId { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public bool IsDeleted { get; set; }

    public DateTimeOffset? DeletedAt { get; set; }
}

public sealed class DocsContext(DbContextOptions<DocsContext> options) : DbContext(options)
{
    public DbSet<Doc> Docs => Set<Doc>();

    // As convenções do TEC.ORM (filtro de exclusão lógica, auditoria) são obrigatórias, como em qualquer contexto da aplicação
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) =>
        configurationBuilder.AddTecOrmConventions();

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<Doc>(entity => entity.ToTable("docs"));
}
