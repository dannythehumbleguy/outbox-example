using System.Data;
using System.Data.Common;
using OrderService.Application.Interfaces;

namespace OrderService.Infrastructure.Data;

public class UnitOfWork(IDbConnectionFactory connectionFactory) : IUnitOfWork
{
    public async Task ExecuteAsync(Func<DbConnection, IDbTransaction, Task> work)
    {
        await using var connection = connectionFactory.CreateConnection();
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await work(connection, transaction);
        await transaction.CommitAsync();
        // No explicit rollback needed: disposing an uncommitted transaction automatically rolls it back.
    }

    public async Task<T> ExecuteAsync<T>(Func<DbConnection, IDbTransaction, Task<T>> work)
    {
        await using var connection = connectionFactory.CreateConnection();
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var result = await work(connection, transaction);
        await transaction.CommitAsync();
        // No explicit rollback needed: disposing an uncommitted transaction automatically rolls it back.
        return result;
    }
}