# Developing this library

## Running Tests

To run the EndToEndTests locally, you'll need to set some environment variables to allow the tests to connect to a SQL Server:

| Variable | Purpose |
| - | - |
| `SQL_IntegrationTest_Instance` | The database host, e.g. `localhost`. Defaults to `(local)` |
| `SQL_IntegrationTest_Username` | Username to use to connect, e.g. `sa` |
| `SQL_IntegrationTest_Password` | Password to use to connect |
| `SQL_IntegrationTest_SnapshotPath` | Optional. A directory on the SQL Server machine to write backups to. If unset, the server's default backup directory is used, which needs SQL Server 2019 or later |

On Windows, leave the username and password unset to connect with Windows authentication. Otherwise, set both.

Note the SQL user you supply here must have privileges to create databases.

The test run creates a number of databases prefixed with `IntegrationTesting-EndToEnd-`, and drops most of them when it finishes. It leaves behind:

- the databases `IntegrationTesting-EndToEnd-pool-1` and `IntegrationTesting-EndToEnd-customised-1`
- backup files named `IntegrationTesting-EndToEnd-pool`, `-customised`, `-later-run` and `-standalone`, on the SQL Server's disk

You may wish to clean these up.

## Folder Structure

| Folder | Namespace | Contents |
|---|---|---|
| (root) | `Octopus.IntegrationTesting` | The pool, its options, and the abstractions a database engine plugs in to. |
| `SqlServer` | `Octopus.IntegrationTesting.SqlServer` | The SQL Server database provider for the pool, `DiskBackupStrategy` and `FileResetScriptStore`. |
| `SqlServer/Backups` | `Octopus.IntegrationTesting.SqlServer.Backups` | Standalone backup and restore. |
| `SqlServer/ResetScripts` | `Octopus.IntegrationTesting.SqlServer.ResetScripts` | Generates the scripts which delete and re-insert a database's rows, and the SQL Server implementation of `ISqlGenerationHelper`, which formats SQL identifiers and literals. |
| `docs` | | Documentation |

> [!IMPORTANT]
> Nothing in the root folder may reference anything in the `SqlServer` folder. The `SqlServer` folder may be extracted into a separate assembly in future, leaving the root folder as a database-agnostic core. See [Future Direction](#future-direction).

The only package the assembly depends on is `Microsoft.Data.SqlClient`.

## Future Direction

For now this is a single assembly, to keep things simple. The intended future is to split it:

- `Octopus.IntegrationTesting`: a core library holding the pool and the database-agnostic abstractions. This is the code in the root folder.
- `Octopus.IntegrationTesting.SqlServer`: a satellite assembly for SQL Server. This is the code in the `SqlServer` folder.
- `Octopus.IntegrationTesting.Postgres` (or similar): satellite assemblies for other database engines, each implementing `ITestDatabaseProvider` and `ITestDatabase`, and an `IDatabaseBackupStrategy` if the engine can copy databases.

The folders and namespaces already follow that split, so that it needs no changes to the code which uses the library. To keep it that way, nothing in the root folder may reference anything in the `SqlServer` folder, and everything specific to SQL Server belongs under `SqlServer`.
