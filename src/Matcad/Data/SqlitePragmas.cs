using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Matcad.Data;

/// <summary>
/// The per-connection settings of Matcad's SQLite database, run when a connection opens (they are not stored in the file).
/// <c>synchronous=NORMAL</c>: in WAL mode still safe against corruption, and no flush to the disk for every insert of the request log (SD cards).
/// <c>journal_size_limit</c>: the WAL file shrinks back to 64 MB after a large delete instead of keeping its largest size.
/// </summary>
public sealed class SqlitePragmas : DbConnectionInterceptor
{
    private const string Pragmas = "PRAGMA synchronous=NORMAL; PRAGMA journal_size_limit=67108864;";

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        using var command = connection.CreateCommand();
        command.CommandText = Pragmas;
        command.ExecuteNonQuery();
    }

    public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = Pragmas;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
