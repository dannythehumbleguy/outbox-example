using System.Data.Common;

namespace OrderService.Infrastructure.Data;

public interface IDbConnectionFactory
{
    DbConnection CreateConnection();
}
