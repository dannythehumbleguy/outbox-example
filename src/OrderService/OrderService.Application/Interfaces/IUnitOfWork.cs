using System.Data;
using System.Data.Common;

namespace OrderService.Application.Interfaces;

public interface IUnitOfWork
{
    Task ExecuteAsync(Func<DbConnection, IDbTransaction, Task> work);
    Task<T> ExecuteAsync<T>(Func<DbConnection, IDbTransaction, Task<T>> work);
}
