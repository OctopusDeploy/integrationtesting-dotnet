# Developing this library

### Running Tests

To run the EndToEndTests locally, you'll need to set some environment variables to allow the tests to connect to a SQL Server:

| Variable | Purpose |
| - | - |
| `SQL_IntegrationTest_Instance` | The database host, e.g. `localhost` |
| `SQL_IntegrationTest_Username` | username to use to connect, e.g. `sa` |
| `SQL_IntegrationTest_Password` | password to use to connect |

Note the SQL user you supply here must have privileges to create databases.
The test run will create databases named `IntegrationTesting-EndToEnd-pool-N` and `IntegrationTesting-EndToEnd-customised-N` where N is a zero-based number.

It won't delete them itself; you may wish to clean up after it.

### Folder Structure

| Folder | Namespace | Contents |
|---|---|---|
| (root) | `Octopus.IntegrationTesting` | The pool, its options, and the abstractions a database engine plugs in to. |
| `SqlServer` | `Octopus.IntegrationTesting.SqlServer` | The SQL Server database provider for the pool, `DiskBackupStrategy` and `FileResetScriptStore`. |
| `SqlServer/Backups` | `Octopus.IntegrationTesting.SqlServer.Backups` | Standalone backup and restore. |
| `SqlServer/ResetScripts` | `Octopus.IntegrationTesting.SqlServer.ResetScripts` | Generates the scripts which delete and re-insert a database's rows, and the SQL Server implementation of `ISqlGenerationHelper`, which formats SQL identifiers and literals. |
| `docs` | | Documentation |

> [!IMPORTANT]
> Nothing in the root folder may reference anything in the `SqlServer` folder. The `SqlServer` folder may be extracted into a separate assembly in future, leaving the root folder as a database-agnostic core. See [Future Direction](#where-this-is-heading).

The only package the assembly depends on is `Microsoft.Data.SqlClient`.

### Future Direction

For now this is a single assembly, to keep things simple. The intended future is to split it:

- `Octopus.IntegrationTesting`: a core library holding the pool and the database-agnostic abstractions. This is the code in the root folder.
- `Octopus.IntegrationTesting.SqlServer`: a satellite assembly for SQL Server. This is the code in the `SqlServer` folder.
- `Octopus.IntegrationTesting.Postgres` (or similar): satellite assemblies for other database engines, each implementing `ITestDatabaseProvider` and `ITestDatabase`, and an `IDatabaseBackupStrategy` if the engine can copy databases.

The folders and namespaces already follow that split, so that it needs no changes to the code which uses the library. To keep it that way, nothing in the root folder may reference anything in the `SqlServer` folder, and everything specific to SQL Server belongs under `SqlServer`.