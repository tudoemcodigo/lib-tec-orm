using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace TEC.ORM.EntityFrameworkCore.Security.RowLevelSecurity;

/// <summary>
/// Contexto de tenant gravado na transação (RLS). Falha fechada: sem tenant, a operação é recusada antes de tocar o banco.
/// </summary>
/// <remarks>
/// A gravação é feita com <c>set_config(nome, valor, true)</c> dentro da transação, por isso é local a ela: termina no
/// COMMIT/ROLLBACK e não vaza para outra requisição que reutilize a mesma conexão, mesmo com PgBouncer em modo transação.
/// </remarks>
public static class TenantSession
{
    /// <summary>Devolve o tenant ou recusa a operação. Vazio ou só espaços é recusado.</summary>
    /// <exception cref="InvalidOperationException">Não há tenant na identidade da operação.</exception>
    public static string Require(string? tenantId)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
            throw new InvalidOperationException("RLS: a operação não tem tenant na identidade; recusada (falha fechada).");
        return tenantId;
    }

    /// <summary>Grava o tenant na transação informada, com o SQL do dialeto (que recebe <c>@setting</c> e <c>@tenant</c>).</summary>
    [SuppressMessage("Security", "CA2100", Justification = "SQL é a constante do dialeto (ISqlDialect.TenantSessionSql), nunca entrada do usuário; valores vão como parâmetros.")]
    public static async Task ApplyAsync(DbConnection connection, DbTransaction transaction, string sql, string setting,
        string tenantId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        ArgumentException.ThrowIfNullOrWhiteSpace(setting);
        var tenant = Require(tenantId);

        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.Transaction = transaction;
            command.CommandText = sql;
            AddParameter(command, "@setting", setting);
            AddParameter(command, "@tenant", tenant);
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Versão síncrona de <see cref="ApplyAsync"/>, para o caminho síncrono do EF Core (sem bloquear sobre async).</summary>
    [SuppressMessage("Security", "CA2100", Justification = "SQL é a constante do dialeto (ISqlDialect.TenantSessionSql), nunca entrada do usuário; valores vão como parâmetros.")]
    public static void Apply(DbConnection connection, DbTransaction transaction, string sql, string setting, string tenantId)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        ArgumentException.ThrowIfNullOrWhiteSpace(setting);
        var tenant = Require(tenantId);

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        AddParameter(command, "@setting", setting);
        AddParameter(command, "@tenant", tenant);
        command.ExecuteScalar();
    }

    private static void AddParameter(DbCommand command, string name, string value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
