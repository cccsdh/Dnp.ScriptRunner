# DoughnutsPublishing.ScriptRunner.Tool

**ScriptRunner as a .NET tool.** Run SQL scripts and migrations against **PostgreSQL, SQL Server, MySQL, Oracle,
IBM DB2 and SQLite** from an interactive console UI or from the command line in CI/CD pipelines, and generate schema
create scripts from a live database.

## Install

Requires the [.NET 10 runtime](https://dotnet.microsoft.com/download/dotnet/10.0). Windows x64 and Linux x64 are
supported; `dotnet tool install` downloads only the build for your platform.

```bash
dotnet tool install -g DoughnutsPublishing.ScriptRunner.Tool
scriptrunner
```

Update with `dotnet tool update -g DoughnutsPublishing.ScriptRunner.Tool`. To pin the version for a repository or a
CI job, install it as a local tool instead (`dotnet new tool-manifest`, then `dotnet tool install
DoughnutsPublishing.ScriptRunner.Tool`) and run `dotnet scriptrunner`.

## Use

Run `scriptrunner` with no arguments for the interactive mode: pick a database, a connection and the scripts to run.

From the command line or a pipeline:

```bash
scriptrunner -p PostgreSQL -c "Host=db;Database=app;Username=deploy;Password=..." -d ./sql --journal --transaction-per-file
```

- `--journal` records each applied script (with a checksum) in a table and skips it on later runs, so the same
  command can run on every deploy. See the [SQL migrations guide](https://cccsdh.github.io/DoughnutsPublishing.ScriptRunner/sql-migrations/).
- The connection string can come from the `SCRIPTRUNNER_CONNECTION` environment variable instead of `-c`.
- `-o json` prints a machine-readable summary; the exit code is non-zero on any failure.
- `scriptrunner --help` lists every option.

## Examples

The tool includes example scripts for every database, including a SQLite set that runs without a database server.
Copy them to a folder of your own:

```bash
scriptrunner --copy-examples ./scriptrunner-examples
```

## More

- Website and documentation: <https://cccsdh.github.io/DoughnutsPublishing.ScriptRunner/>
- Full command-line reference: <https://github.com/cccsdh/DoughnutsPublishing.ScriptRunner#command-line-non-interactive-mode>
- To run scripts from your own .NET code, use the library package
  [DoughnutsPublishing.ScriptRunner](https://www.nuget.org/packages/DoughnutsPublishing.ScriptRunner).
- Source, issues and releases: <https://github.com/cccsdh/DoughnutsPublishing.ScriptRunner>

Licensed under the MIT License.
