using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace TEC.ORM.EntityFrameworkCore.Security.RowLevelSecurity;

/// <summary>
/// Grava o tenant em toda transação aberta pelo EF Core (explícita ou implícita do <c>SaveChanges</c>), antes de qualquer
/// comando dela. Sem tenant, a transação não começa.
/// </summary>
internal sealed class TenantTransactionInterceptor(Func<string?> tenantId, string sql, string setting) : DbTransactionInterceptor
{
    public override async ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection, TransactionEndEventData eventData,
        DbTransaction result, CancellationToken cancellationToken = default)
    {
        await TenantSession.ApplyAsync(connection, result, sql, setting, tenantId() ?? string.Empty, cancellationToken)
            .ConfigureAwait(false);
        return result;
    }

    public override DbTransaction TransactionStarted(DbConnection connection, TransactionEndEventData eventData, DbTransaction result)
    {
        TenantSession.Apply(connection, result, sql, setting, tenantId() ?? string.Empty);
        return result;
    }
}
