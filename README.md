# ScriptRunner

[![Windows Build and Release](https://github.com/cccsdh/DoughnutsPublishing.ScriptRunner/actions/workflows/build-windows.yml/badge.svg)](https://github.com/cccsdh/DoughnutsPublishing.ScriptRunner/actions/workflows/build-windows.yml)
[![Linux Build and Release](https://github.com/cccsdh/DoughnutsPublishing.ScriptRunner/actions/workflows/build-linux.yml/badge.svg)](https://github.com/cccsdh/DoughnutsPublishing.ScriptRunner/actions/workflows/build-linux.yml)

ScriptRunner is a free, open-source **SQL script runner** for **PostgreSQL, SQL Server, MySQL, Oracle, IBM DB2 and SQLite**, built on .NET 10. Use it three ways, all backed by the same engine:

| Mode | Use it for |
|---|---|
| **Interactive console UI** | Pick a database, a saved connection and the scripts to run from keyboard-driven menus. |
| **Command line (CLI)** | Run a folder or a list of scripts with no prompts, from CI/CD pipelines, scheduled jobs or other programs, with meaningful exit codes. |
| **.NET library** (`Dnp.ScriptRunner.Core`) | Call `SqlScriptRunner.RunAsync(...)` directly from your own application: migrations at startup, deployment tools, integration-test fixtures. |

It runs `.sql` files, `.txt` script lists and inline SQL in a reproducible, auditable way, and can generate a schema create script (DDL, optionally with data) from any live database.

Website and documentation: **https://cccsdh.github.io/DoughnutsPublishing.ScriptRunner/**, including a [guide to running SQL migrations with the journal](https://cccsdh.github.io/DoughnutsPublishing.ScriptRunner/sql-migrations/).

For a walkthrough of every interactive prompt, including the schema create script feature, see the [User Guide](USER_GUIDE.md). For the library API, see [ScriptRunner.Core/README.md](ScriptRunner.Core/README.md).


## Key features

- One SQL script runner for six database providers: PostgreSQL, SQL Server, MySQL, Oracle, DB2 and SQLite
- Three ways to run: interactive console UI, non-interactive CLI, or direct calls from your own .NET code
- Run one-off or batched scripts, `.txt` script lists with nested `>>` references and `#` / `--` comments (so a list can document the release), and `GO`-separated batches
- Embed JSON, XML or text files into statements with `<DnPJson>`, `<DnPXml>` and `<DnPTxt>` tags
- Timestamped run log for every run; CLI exit codes and an optional JSON summary for CI/CD pipelines
- Choose to stop, skip the file, or continue when a statement fails (prompted, `--on-error`, or a callback in the library)
- Migration journal: record applied scripts with a checksum and skip them on later runs, so the same deploy can run every time
- Optional transaction per file, `$(Variable)` substitution, dry run, per-statement timeout and `;` / Oracle `/` statement splitting
- Generate a schema create script (DDL) directly from a live database connection, for any supported provider
- Optionally include INSERT statements for existing table data alongside the generated schema
- Windows x64 and Linux x64

## Requirements

- Windows x64 or Linux x64
- .NET 10 runtime to run a prebuilt release, or the .NET 10 SDK to build from source (https://dotnet.microsoft.com)

## Download

Each release on the [Releases](https://github.com/cccsdh/DoughnutsPublishing.ScriptRunner/releases) page has one download per platform (each includes the example scripts in an `examples` folder); the tool and library are on nuget.org:

- Windows x64: `ScriptRunner-win-x64-<version>.zip`, run `Dnp.ScriptRunner.exe`
- Linux x64: `ScriptRunner-linux-x64-<version>.tar.gz`, extract with `tar -xzf` and run `./Dnp.ScriptRunner`
- .NET tool: `dotnet tool install -g DoughnutsPublishing.ScriptRunner.Tool` from [nuget.org](https://www.nuget.org/packages/DoughnutsPublishing.ScriptRunner.Tool), then run `scriptrunner` (needs the .NET 10 runtime; Windows x64 and Linux x64)
- .NET library: `dotnet add package DoughnutsPublishing.ScriptRunner` from [nuget.org](https://www.nuget.org/packages/DoughnutsPublishing.ScriptRunner) (the `.nupkg` is also attached to each release) to call ScriptRunner from your own code (see [Use as a library](#use-as-a-library-call-from-your-own-programs))

Each platform is built and released by its own GitHub Actions workflow (`build-windows.yml` and `build-linux.yml`). Both publish into the same release for a given commit.

### Install as a .NET tool

The tool needs the [.NET 10 runtime](https://dotnet.microsoft.com/download/dotnet/10.0) and runs on Windows x64 and Linux x64; `dotnet tool install` downloads only the build for your platform.

```bash
# Install for your user account, then run it from any terminal
dotnet tool install -g DoughnutsPublishing.ScriptRunner.Tool
scriptrunner

# Update to the latest version / remove it
dotnet tool update -g DoughnutsPublishing.ScriptRunner.Tool
dotnet tool uninstall -g DoughnutsPublishing.ScriptRunner.Tool
```

To pin the version for a repository or CI job, install it as a local tool instead. The version is recorded in `.config/dotnet-tools.json`, which you commit, and `dotnet tool restore` installs it on another machine:

```bash
dotnet new tool-manifest            # once per repository
dotnet tool install DoughnutsPublishing.ScriptRunner.Tool
dotnet scriptrunner --help          # local tools run through dotnet
```

The tool includes the example scripts. Copy them to a folder of your own with `scriptrunner --copy-examples ./scriptrunner-examples`; the `sqlite` set runs without a database server.

## Build

Restore packages and build the solution:

```bash
dotnet restore
dotnet build --configuration Release
```

A build targets the operating system you build on. To produce a build for a specific platform, publish with a runtime identifier:

```bash
dotnet publish ./ScriptRunner/Dnp.ScriptRunner.csproj -c Release -r win-x64 --self-contained false -o ./publish/win-x64
dotnet publish ./ScriptRunner/Dnp.ScriptRunner.csproj -c Release -r linux-x64 --self-contained false -o ./publish/linux-x64
```

The DB2 driver comes from a different IBM package on each platform (`Net.IBM.Data.Db2` on Windows, `Net.IBM.Data.Db2-lnx` on Linux). The console project picks the right one from the runtime identifier; the Core library only compiles against it.

## Run

Installed as a .NET tool, run `scriptrunner`. From a release download, run `Dnp.ScriptRunner.exe` (Windows) or `./Dnp.ScriptRunner` (Linux). From source (adjust the project path if needed):

```bash
dotnet run --project ./ScriptRunner/Dnp.ScriptRunner.csproj
```

Or execute the produced binary from the `bin` folder after a build:

```bash
# Windows
./ScriptRunner/bin/Release/net10.0/win-x64/Dnp.ScriptRunner.exe

# Linux
./ScriptRunner/bin/Release/net10.0/linux-x64/Dnp.ScriptRunner
```

Paths inside scripts (`.txt` list entries and embedded file tags such as `<DnPTxt>..\languages\China.json</DnPTxt>`) can use either `\` or `/`, so the same scripts run on both Windows and Linux. On Linux, file names are case-sensitive.

## Command-line (non-interactive) mode

ScriptRunner runs without any prompts when given command-line options. This makes it easy to call from CI/CD pipelines, scheduled tasks, shell scripts or any other program that can start a process.

```bash
Dnp.ScriptRunner --provider <DatabaseType> --connection "<ConnectionString>" --dir "<ScriptsDirectory>" [file ...] [options]
```

Run `Dnp.ScriptRunner --help` for the full list. The main options:

| Option | Meaning |
|---|---|
| `-p`, `--provider` | PostgreSQL, SqlServer, Sqlite, MySQL, Oracle or DB2 (case-insensitive) |
| `-c`, `--connection` | Connection string. If omitted, read from the `SCRIPTRUNNER_CONNECTION` environment variable, which keeps passwords out of the command line |
| `-d`, `--dir` | Scripts directory. With no files named, every `.sql`/`.txt` file in it runs in name order |
| `file ...` | Specific `.sql` / `.txt` files to run, in order, relative to the scripts directory or absolute |
| `--on-error stop\|continue\|skip-file` | What to do when a statement fails (default `stop`) |
| `--journal` | Record each applied `.sql` file (with a SHA-256 checksum) in a journal table and skip it on later runs |
| `--journal-table <name>` | Journal table name, optionally `schema.table` (default `ScriptRunnerJournal`; created if missing). Used with `--journal` |
| `--journal-mismatch fail\|warn` | When a journaled script has changed since it was applied: fail and stop the run (default), or skip it with a warning |
| `--transaction-per-file` | Run each `.sql` file in a transaction and roll it back if any statement fails. MySQL and Oracle commit DDL implicitly, so `CREATE`/`ALTER`/`DROP` cannot be rolled back there |
| `--var Name=Value` | Replace `$(Name)` in scripts (repeatable). Names without a `--var` fall back to environment variables. Substitution only happens when at least one `--var` is given |
| `--dry-run` | Show the statements that would run (after variables and embedded files are resolved) without executing anything |
| `--separator go\|semicolon\|oracle-slash` | How scripts are split into statements (default: `GO` lines only) |
| `--timeout <seconds>` | Per-statement timeout (default 1800, `0` = none) |
| `--log-dir <dir>` | Where to write the run log (default: the scripts directory) |
| `-o`, `--output json` | Print a machine-readable summary on stdout; progress goes to stderr |
| `--save` | Save the connection string and directory to the user settings for the interactive mode (not done by default) |
| `--workflow-upsert` | Treat `INSERT INTO Workflows` statements that use an embedded file tag as an upsert keyed on `Name` (off by default) |
| `--copy-examples <folder>` | Copy the bundled example scripts into a folder and exit (existing files are kept) |
| `-h`, `--help` / `--version` | Show all options / the version |

Examples:

```bash
# Run everything in the folder
Dnp.ScriptRunner -p PostgreSQL -c "Host=localhost;Username=app;Password=pass;Database=mydb" -d /srv/sql

# Deploy step: connection from the environment, skip scripts already applied, JSON summary for the pipeline
export SCRIPTRUNNER_CONNECTION="Server=db;Database=app;User Id=deploy;Password=$DB_PASSWORD;TrustServerCertificate=True"
Dnp.ScriptRunner -p SqlServer -d ./sql --journal --transaction-per-file --var Env=prod -o json > deploy-result.json

# Preview what would run
Dnp.ScriptRunner -p Sqlite -c "Data Source=app.db" -d ./sql --dry-run
```

The original positional form, `Dnp.ScriptRunner <DatabaseType> "<ConnectionString>" "<ScriptsDirectory>" [file ...]`, still works and accepts the options above too.

A timestamped `script-run-results-<timestamp>.log` is written for every run, and the process exits with:

| Exit code | Meaning |
|---|---|
| `0` | All statements succeeded (or there was nothing to run) |
| `1` | One or more statements failed, a journaled script changed, or the run was cancelled (Ctrl+C) |
| `2` | Unknown database type |
| `3` | Scripts directory not found |
| `5` | Fatal error, such as the connection could not be opened (details in the run log) |
| `6` | Invalid or missing command-line arguments |


## Use as a library (call from your own programs)

The script engine lives in the `Dnp.ScriptRunner.Core` class library, which has no console or UI dependency. The console app is a thin front end over it, so your own application gets exactly the same behavior:

```csharp
using Dnp.ScriptRunner;

var result = await SqlScriptRunner.RunAsync(
    new ScriptRunOptions(DatabaseProvider.PostgreSQL, "Host=localhost;Username=app;Password=pass;Database=mydb")
    {
        ScriptDirectory = "/srv/app/sql",                 // all .sql/.txt files, in name order
        ErrorAction = ScriptErrorAction.Stop,             // or Continue / SkipFile, or decide per failure with OnError
        JournalTable = "ScriptRunnerJournal",             // optional: skip scripts already applied
        TransactionPerFile = true,                        // optional: roll back a file that fails
        OnEvent = e => Console.WriteLine(e.Message)       // progress: file started, statement ok/failed, warnings
    });

Console.WriteLine($"{result.StatementsSucceeded} ok, {result.StatementsFailed} failed");

// Inline SQL and schema generation are one call each
await SqlScriptRunner.RunSqlAsync(new ScriptRunOptions(DatabaseProvider.Sqlite, "Data Source=app.db"), "CREATE TABLE IF NOT EXISTS T (Id INTEGER);");
string ddl = SqlScriptRunner.GenerateSchemaScript(DatabaseProvider.SqlServer, connectionString, includeData: true);
```

Add it from NuGet as [`DoughnutsPublishing.ScriptRunner`](https://www.nuget.org/packages/DoughnutsPublishing.ScriptRunner), or reference the project from source:

```bash
dotnet add package DoughnutsPublishing.ScriptRunner
# or
dotnet add reference path/to/Dnp.ScriptRunner/ScriptRunner.Core/Dnp.ScriptRunner.Core.csproj
```

If you use DB2, also add IBM's driver package for your platform (`Net.IBM.Data.Db2` on Windows, `Net.IBM.Data.Db2-lnx` on Linux). The full API reference, options table and more examples are in [ScriptRunner.Core/README.md](ScriptRunner.Core/README.md).


## Project layout

| Project | Description |
|---|---|
| `ScriptRunner.Core/Dnp.ScriptRunner.Core.csproj` | Class library: the script engine, database providers and schema generation (`SqlScriptRunner`) |
| `ScriptRunner/Dnp.ScriptRunner.csproj` | Console app: interactive UI and CLI mode, built on the library |
| `ScriptRunner.Tests/Dnp.ScriptRunner.Tests.csproj` | MSTest unit tests, including end-to-end library tests against SQLite |


## Schema create script generation

In interactive mode, after you enter or select a connection string, ScriptRunner asks:

> **Generate a schema create script for this connection?**

Answering **No** continues into the normal script-running flow (pick a scripts directory, select files, run them).

Answering **Yes** switches into a separate, one-shot workflow:

1. You're asked **Include data (INSERT statements for each table) in the script as well?**
2. You pick (or create) an output directory. If the directory doesn't exist yet, it is created automatically.
3. ScriptRunner connects to the database and generates a single `.sql` file named `schema-create-<DatabaseType>-<timestamp>.sql` in that directory, then exits — no scripts are run in this mode.

The generated script includes, for every user schema/database reachable via the connection:

- `CREATE SCHEMA` (or the provider's equivalent) statements, for providers that have a separate schema concept
- `CREATE TABLE` statements, including columns, defaults, identity/auto-increment columns, primary/unique/foreign key constraints, and indexes
- Views, functions, stored procedures, and triggers
- If you opted in at step 1, an `INSERT INTO` statement for every existing row in every table

Each object is generated using the target database's own native DDL-reflection mechanism, so the output matches what the database actually has, not a best-effort guess:

| Provider | Schema statement | Table DDL source | Views / functions / procedures / triggers |
|---|---|---|---|
| PostgreSQL | `CREATE SCHEMA IF NOT EXISTS` | `information_schema` + `pg_constraint` / `pg_indexes` | `pg_get_viewdef`, `pg_get_functiondef`, `pg_get_triggerdef` |
| SQL Server | Guarded `CREATE SCHEMA` (skipped for `dbo`) | `sys.columns` + `sys.key_constraints` / `sys.foreign_keys` / `sys.indexes` | `sys.sql_modules.definition` (each object separated by `GO`, since SQL Server requires these to be alone in their batch) |
| MySQL | `CREATE SCHEMA IF NOT EXISTS` + `USE` (schema = database in MySQL) | `SHOW CREATE TABLE` | `SHOW CREATE VIEW` / `PROCEDURE` / `FUNCTION` / `TRIGGER` |
| Oracle | Not applicable (schema = the connected user) | `DBMS_METADATA.GET_DDL('TABLE', ...)` | `DBMS_METADATA.GET_DDL('VIEW'/'FUNCTION'/'PROCEDURE'/'TRIGGER', ...)` |
| DB2 | `CREATE SCHEMA` | `SYSCAT.COLUMNS` + `SYSCAT.TABCONST` / `SYSCAT.REFERENCES` / `SYSCAT.INDEXES` | `SYSCAT.VIEWS` / `SYSCAT.ROUTINES` / `SYSCAT.TRIGGERS` (`TEXT` column) |
| SQLite | Not applicable (no schema concept) | Original `CREATE TABLE` text from `sqlite_master` | Also read directly from `sqlite_master` (SQLite has no stored procedure/function concept) |

If a particular object can't be scripted (for example, a permissions issue on one table), a `-- Failed to generate DDL for ...` comment is written in its place and generation continues with the remaining objects.

**Notes on the data option:**
- Values are formatted from each column's actual type (numbers unquoted, strings quoted and escaped, dates/binary formatted per provider).
- SQL Server tables with an identity column are wrapped in `SET IDENTITY_INSERT ... ON/OFF` so the existing key values can be reinserted as-is.
- Tables are scripted in the same order as the schema (alphabetical for most providers), which is **not** foreign-key-dependency aware — you may need to reorder statements or disable constraint checking when loading the data into a fresh database with FK relationships.


## UI Prompt Examples

Main Screen:
![Example usage screenshot](ScriptRunner/images/MainScreen.png)

Connection Screen:
![Example usage screenshot](ScriptRunner/images/Connection.png)

Script Management Screen:
![Example usage screenshot](ScriptRunner/images/Scripts.png)

Script Selection Screen:
![Example usage screenshot](ScriptRunner/images/ScriptSelection.png)

End of Run Screen:
![Example usage screenshot](ScriptRunner/images/EndOfRun.png)

Generate Create Script Screen:
![Example usage screenshot](ScriptRunner/images/GenerateCreateScript.png)

Include Data Screen:
![Example usage screenshot](ScriptRunner/images/IncludeData.png)



## Contributing

Contributions are welcome. Typical workflow:

1. Fork the repository
2. Create a feature branch
3. Add tests and update documentation
4. Open a pull request describing the changes

Follow existing coding styles and include unit/integration tests for new behavior.

### Running the tests

`dotnet test` runs the unit tests and the SQLite engine tests. The database tests (`DatabaseIntegrationTests`) run against real PostgreSQL, SQL Server and MySQL servers, and are skipped unless a connection string is set for that database. The `Database Tests` workflow runs them in CI against service containers. To run them locally with Docker:

```bash
docker run -d --rm --name sr-pg -e POSTGRES_PASSWORD=ScriptRunner_Test1 -e POSTGRES_DB=srtest -p 5432:5432 postgres:17
docker run -d --rm --name sr-mssql -e ACCEPT_EULA=Y -e MSSQL_SA_PASSWORD=ScriptRunner_Test1 -p 1433:1433 mcr.microsoft.com/mssql/server:2022-latest
docker run -d --rm --name sr-mysql -e MYSQL_ROOT_PASSWORD=ScriptRunner_Test1 -e MYSQL_DATABASE=srtest -p 3306:3306 mysql:8.4

export SCRIPTRUNNER_TEST_POSTGRES="Host=localhost;Port=5432;Database=srtest;Username=postgres;Password=ScriptRunner_Test1"
export SCRIPTRUNNER_TEST_SQLSERVER="Server=localhost,1433;Database=master;User Id=sa;Password=ScriptRunner_Test1;TrustServerCertificate=True"
export SCRIPTRUNNER_TEST_MYSQL="Server=localhost;Port=3306;Database=srtest;User ID=root;Password=ScriptRunner_Test1;AllowPublicKeyRetrieval=True"
dotnet test --filter "TestCategory=Database"
```

Set only the variables for the databases you have; the others are skipped. Oracle and DB2 are not covered.

## License

This project is licensed under the MIT License. See the `LICENSE` file in the repository for the full license text.

## Contact

For questions or support, open an issue in this repository.
