# ProsperQuickenSync

Personal C#/.NET 10 utility for extracting posted Prosper credit-card transactions with Playwright, tracking them in SQLite, and preparing CSV files for manual import into Quicken Classic for Windows.

## Current setup

| Item | Value |
|---|---|
| Quicken account | `Prosper Credit Card` |
| Opening balance/date in Quicken | `$0.00` on **December 18, 2026** |
| Earliest eligible transaction | **December 19, 2026** (inclusive) |
| Incremental overlap | **7 days** |
| Database schema | SQLite **v2** |
| Scheduled task | `ProsperQuickenSync Daily` (name retained from initial setup) |
| Schedule | **Tuesday through Saturday, 8:00 AM Eastern**, weekly |
| Execution | Interactive, only while Windows user is logged on |
| CSV import | **Manual**; never assume CSV generation imports into Quicken |

The original clean baseline consisted of five posted purchases dated December 19–29, 2026 totaling **$1,460.41 owed** (CSV signed total **-$1,460.41**). They were imported into Quicken and batch `20270101164916-43645132` was confirmed in SQLite as **Imported: 5**. A later incremental test retrieved three overlapping transactions, stored zero new records, and generated no new CSV.

## Project locations

Solution root:

```text
C:\Users\andre\source\repos\ProsperQuickenSync\
├── ProsperQuickenSync\
│   ├── ProsperQuickenSync.csproj
│   ├── Program.cs
│   ├── appsettings.json
│   ├── Data\TransactionRepository.cs
│   └── Services\
│       ├── ProsperScraper.cs
│       └── SyncLogger.cs
├── Data\
│   ├── ProsperTransactions.db
│   └── Backups\                 (pre-migration backups when applicable)
├── Exports\                   (generated Quicken CSV batches)
├── Logs\                      (timestamped synchronization logs)
├── Notify-ProsperCsv.ps1      (Windows notification helper)
├── Install-ProsperQuickenSyncTask.ps1
└── Update-ProsperQuickenSyncSchedule.ps1
```

Some scripts are optional once the task has been installed, but **keep copies** for recovery. The current `Program.cs` expects `Notify-ProsperCsv.ps1` at the solution root.

## Configuration

Edit `ProsperQuickenSync\appsettings.json` as needed. The synchronization section should remain:

```json
"Synchronization": {
  "ExportStartDate": "2026-12-19",
  "OverlapDays": 7,
  "AuthenticationTimeoutSeconds": 180
}
```

The Quicken account setting is `Prosper Credit Card`. Keep Prosper dashboard and transaction URLs in the `Prosper` section as currently configured. **Do not store passwords, MFA recovery codes, browser cookies, or authentication tokens in this README or source control.**

**Important:** The database safeguards bind the configured start date and account name to the database. Do not casually change them after transactions have been imported. Back up the database and plan a deliberate migration/reset if either must change.

## Build and run

Open PowerShell in:

```powershell
cd C:\Users\andre\source\repos\ProsperQuickenSync\ProsperQuickenSync
```

Then:

```powershell
dotnet build
dotnet run
dotnet run -- --import-status
dotnet run -- --full
```

- `dotnet run`: normal incremental sync, with seven-day overlap, but never before the configured start date.
- `--import-status`: show pending/exported/imported counts and batch status; no browser sync.
- `--full`: re-scan back to the configured start date; **not** before it.
- `dotnet build`: rebuild after changing C# files. The scheduled task uses `dotnet run --no-build`, so rebuilding is essential after code changes.

### Quicken CSV workflow

1. On a successful sync, check `Exports` for a **new** `ProsperQuicken_<batch-id>.csv`.
2. Back up the Quicken data file before importing if appropriate.
3. In Quicken Classic, import via **File > File Import > Banking Transactions > From (.CSV) File** into `Prosper Credit Card`.
4. Check transaction count, dates, signs, payees, and duplicates. Purchases are negative in the CSV; Quicken may display card balances using its own convention.
5. **Only after successful Quicken import**, confirm the exact batch ID:

```powershell
dotnet run -- --confirm-import BATCH_ID
dotnet run -- --import-status
```

If a CSV was **not** imported, do not confirm it. To cancel an outstanding export and return its transactions to pending, use:

```powershell
dotnet run -- --cancel-export BATCH_ID
```

Do not cancel a batch already imported into Quicken; that could cause duplicates on re-export. Do not import the old 82-transaction historical CSV. Do not delete/recreate the database to fix an ordinary import problem.

## Scheduled synchronization

Windows Task Scheduler task: **`ProsperQuickenSync Daily`**.

- Trigger: weekly on **Tuesday, Wednesday, Thursday, Friday, Saturday**, at **8:00 AM** local Eastern time.
- Run only when the Windows user is logged on; Chrome is visible for Prosper authentication.
- Requires a running PC and an interactive desktop session. If Prosper requests MFA, complete it manually.
- Task action uses `dotnet run --no-build` in the project directory.
- Generated CSVs still require manual Quicken import.

To open Task Scheduler:

```powershell
taskschd.msc
```

To inspect the task in PowerShell:

```powershell
Get-ScheduledTask -TaskName "ProsperQuickenSync Daily" | Select-Object -ExpandProperty Triggers
Get-ScheduledTaskInfo -TaskName "ProsperQuickenSync Daily"
```

To change the schedule to Tuesday–Saturday at 8 AM without recreating the task:

```powershell
$trigger = New-ScheduledTaskTrigger -Weekly -WeeksInterval 1 -DaysOfWeek Tuesday,Wednesday,Thursday,Friday,Saturday -At "8:00AM"
Set-ScheduledTask -TaskName "ProsperQuickenSync Daily" -Trigger $trigger
```

The schedule update was successfully applied and the task was manually launched. A scheduled-run log ended in `Run completed successfully.`

## Logging and desktop notification

- Logs: `C:\Users\andre\source\repos\ProsperQuickenSync\Logs\`
- Each run creates a timestamped `.log` file.
- Look for `[INFO] Run completed successfully.` to confirm an application run completed; check Task Scheduler **Last Run Result** as well.
- An occasional cookie-click timeout may be logged as a warning. A subsequent successful extraction and completion message indicate recovery.
- A Windows notification is requested **only when a new CSV batch is created**, not for zero-new-transaction runs.
- The standalone notification helper was tested successfully. Automatic notification from a future newly generated batch still needs end-to-end verification.

To test the notification without touching SQLite:

```powershell
cd C:\Users\andre\source\repos\ProsperQuickenSync
powershell.exe -NoProfile -STA -ExecutionPolicy Bypass -File .\Notify-ProsperCsv.ps1 -CsvPath "Test.csv" -Count 5
```

The helper displays a Windows notification for a short period. It does not create or import any CSV.

## Backup and recovery

Keep safe copies of:

- The **entire project** (including `.csproj`, source, configuration, and PowerShell scripts).
- `Data\ProsperTransactions.db` and any `Data\Backups` files.
- `Exports` files for unconfirmed batches.
- The Quicken data file and its backups.
- Relevant `Logs` files when troubleshooting.

Before replacing or migrating SQLite, stop all application/scheduled runs and make a verified backup. The repository has schema-version and integrity safeguards, but these do **not** replace independent backups. Preserve the database import state: it prevents duplicate Quicken exports.

**Source control:** Commit code and sanitized sample configuration if desired. Exclude personal SQLite databases, CSV exports, logs, browser profiles, credentials, and secrets. Review `appsettings.json` before publishing.

## Troubleshooting checklist

1. **Build error:** Run `dotnet build` in the project folder; read the first compiler error.
2. **Scheduled task does not open Chrome:** Confirm the task is running in the logged-in interactive session, action path, working directory, and Task Scheduler Last Run Result.
3. **Authentication waits:** Complete Prosper login/MFA in Chrome. Do not bypass authentication.
4. **Cookie warning:** Check whether extraction continued and whether the log ended successfully.
5. **No new CSV:** This is expected if `New transactions stored: 0` and no transactions are pending export.
6. **CSV exists but was not imported:** Leave batch `Exported` until you import it or explicitly cancel it.
7. **Unexpected balance:** Compare posted transactions and statement closing dates. Do not add an unexplained balance adjustment.
8. **Notification missing:** Confirm the helper exists at the solution root and Windows notifications are enabled. Review the latest log for notification warnings.

## Tested milestones

- Clean SQLite v2 baseline with start date December 19, 2026.
- Five baseline transactions imported and confirmed in SQLite.
- Duplicate-safe incremental sync with no redundant CSV.
- Cookie handling and timestamped logs.
- Interactive scheduled task created and updated to Tuesday–Saturday at 8 AM.
- Manually launched scheduled run completed successfully.
- Standalone Windows notification test succeeded.

## Remaining checks / future enhancements

- Confirm an actual **new CSV batch** triggers the notification end to end.
- Consider a more persistent Action Center/Windows toast notification if the short-lived balloon is easy to miss.
- Consider a dedicated `--sync-only` option if needed later; it is **not** part of the documented command set.
- Consider stable Prosper transaction identifiers if the website exposes them, to improve duplicate matching for identical date/description/amount transactions.
