using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace TEC.ORM.EntityFrameworkCore.Security.RowLevelSecurity;

/// <summary>
/// Recusa comando do EF Core fora de transação quando o RLS está ligado. Sem a transação, o tenant gravado por
/// <see cref="TenantTransactionInterceptor"/> não existiria, e o banco devolveria zero linhas em silêncio: falha alta.
/// </summary>
internal sealed class TenantCommandGuardInterceptor : DbCommandInterceptor
{
    private const string Message = "RLS: comando fora de transação; leituras e escritas de tenant precisam de transação (falha fechada).";

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData,
        InterceptionResult<DbDataReader> result)
    {
        Guard(command);
        return result;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
        InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Guard(command);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        Guard(command);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
        InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Guard(command);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        Guard(command);
        return result;
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData,
        InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        Guard(command);
        return ValueTask.FromResult(result);
    }

    private static void Guard(DbCommand command)
    {
        if (command.Transaction is null)
            throw new InvalidOperationException(Message);
    }
}
