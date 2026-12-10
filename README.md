# MeterPush: how the monthly push works

MeterPush is a .NET console app. It reads meter data from the `JMSGPILOT` SQL Server database and sends it, one service at a time, to the `MeterReadingService` SOAP API (`setMonthly`).

This document describes the **monthly push (`setMonthly`)** and, in section 8, the **hourly push (`setHourly`)**. Both run from the web page (`MeterPush.Web`); the command-line app only runs the monthly push.

**Important rules that apply to the web page (monthly and hourly):**
- **Only the meters of the meter list are sent.** The list is the Excel file `All meter numbers.xlsx` (path in `MeterPush.Web\appsettings.json`, `AllMetersFile`). A meter that is not in it is skipped with the reason `not in the meter list`; if the file cannot be read, nothing is sent (monthly: the preview/upload shows an error; hourly: the run fails). The command-line app is not restricted. See section 2.
- **Monthly consumption rule:** this month's `consumed_units` may not be above last month's sent `consumed_units` + 120% (check 7); a meter with no consumed units from last month is not sent.
- **API endpoint:** the vendor address is the `ENDPOINT` row in `dbo.PushConfig` (GLOBAL). Since 2026-11-30 it is `https://wss.tgsouthernpower.org/tsspd/services/MeterReadingService.MeterReadingServiceHttpSoap11Endpoint/` (the old `117.239.151.73:9999` address was down). To change it run an `UPDATE` as in `sql\12_change_endpoint_to_wss.sql`; no code change.

---

## 1. Folder layout

```
winamr/
  README.md                       this file
  MeterPush/                      the command-line app (run from this folder)
    Program.cs                    command-line options, starts the monthly push
    MonthlyPush.cs                the whole monthly push (plan, checks, send, log); shared with the web app
    HourlyPush.cs                 the hourly push (readings of an hour, checks, send, log); shared with the web app
    ParallelSend.cs               sends records several at a time (monthly and hourly)
    Soap.cs                       builds the SOAP envelope, posts it, classifies the reply (shared)
    Opts.cs                       the options record and the opening-reading row (shared)
    appsettings.json              SQL Server connection string
  MeterPush.Web/                  the browser page (run from this folder)
    Program.cs                    the page's API (preview, upload, send, history, templates, downloads)
    Runner.cs                     runs previews and sends in the background, keeps the previews
    Scheduler.cs                  the automatic hourly push (every hour) and its counts
    MeterList.cs                  reads the meter list (All meter numbers.xlsx)
    OpeningFile.cs                reads the opening-readings file and builds its template
    UploadFile.cs                 reads an uploaded .xlsx / .csv file
    XlsxWriter.cs                 writes the Excel downloads
    wwwroot/index.html            the page (Monthly, Hourly: Manual, Hourly: Automatic, History tabs)
    start-web.bat                 starts the page (by hand)
    run-forever.bat               keeps the page running and starts it again if it stops (used by the automatic start)
    install-autostart.ps1         registers the Windows task that starts the page when Windows starts
    remove-autostart.ps1          removes that task
    logs/                         autostart.log (starts / stops) and web.log (last run's output); not in git
    appsettings.json              connection string, access code, address (http://0.0.0.0:5080), AllMetersFile
  sql/                            run these yourself (SSMS or sqlcmd -I)
    01_create_PushConfig.sql          global settings + hourly draft mapping
    02_create_PushConfig_Monthly.sql  monthly mapping + push log tables
    03_monthly_quote_and_ukscno.sql   Quote column (its ukscno part is superseded: ukscno is now UniqueServiceNo)
    03_monthly_max_increase.sql       120% rule setting
    04_create_PushData_Monthly.sql    table with the values sent / skipped per service
    05_create_PushLog_Hourly.sql      hourly log table
    06_create_PushRun_Hourly.sql      hourly run summary table (Automatic tab)
    07_trim_PushLog_Hourly_xml.sql    clears the stored request XML of old accepted hourly records
    08_sync_hourly_run_from_log.sql   fixes the run rows of hours that were sent manually
    09_fix_took_2026-10-16.sql        one-off fix of a run's duration
    10_add_SentBytes_PushRun_Hourly.sql  adds the Size (KB) column
    11_mark_file_sends_2026-11-01.sql    marks the 2026-11-01 records sent from a file with " (from file)"
    12_change_endpoint_to_wss.sql        points ENDPOINT to the https wss address (already run)
    13_index_PushLog_Hourly_date_status.sql  index (ReadingDate, Status) that speeds up the hourly counts; run at a quiet time (not HH:00-HH:08)
  preview/                        CSV previews and a sample request for Postman
  All meter numbers.xlsx          the meter list (not in git; columns dc, service, meter no, meter phy address, dc phy address)
  billing dates.xlsx              example opening-readings file (not in git)
```

Not in git (`.gitignore` / left out on purpose): `bin/`, `obj/`, `.vs/`, `billing dates.xlsx`, `All meter numbers.xlsx`, `MeterPush.Web/data/`, copies and Excel lock files (`~$...xlsx`).

## 2. How to run

Run everything from the `MeterPush` folder:

```powershell
cd C:\Users\ecil\Desktop\winamr\MeterPush

dotnet build -c Release                                              # once, after any code change
```

**1. Preview only (no API call, nothing written to the log):**
```powershell
dotnet run -c Release --no-build -- --op monthly --dry-run --date 2026-10-01 --csv ..\preview\monthly_preview_2026-10-01.csv
```
It writes the preview file `monthly_preview_2026-10-01.csv` (one row per record to be pushed, with exactly the request parameters as columns, password hidden; services already sent OK are left out) and `monthly_preview_2026-10-01_skipped.csv` (skipped services with the reason), prints the counts and one sample request. Excel shows `01` as `1`; open the CSV in Notepad to see the real value. It then stops. Open the CSV and check it.

**2. Push to the API (after you checked the preview):**
```powershell
dotnet run -c Release --no-build -- --op monthly --date 2026-10-01 --limit 1   # first test: ONE real service
dotnet run -c Release --no-build -- --op monthly --date 2026-10-01             # everything
```
Without `--dry-run`/`--csv` the app writes the preview file first (default `MeterPush\preview\monthly_<date>.csv`) and then **sends straight away**, with no confirmation. To look at the data without sending, use the preview-only command above, or start with `--limit 1`.

**3. Resend services already logged OK (`--ignore-log`):**
```powershell
dotnet run -c Release --no-build -- --op monthly --date 2026-10-01 --ignore-log --dry-run --csv ..\preview\monthly_resend_2026-10-01.csv   # preview of the resend, nothing sent
dotnet run -c Release --no-build -- --op monthly --date 2026-10-01 --ignore-log --limit 2                                               # test with 2 services
dotnet run -c Release --no-build -- --op monthly --date 2026-10-01 --ignore-log                                                         # resend everything
```
Normally a service already logged `OK` for the push date is skipped, so a rerun only sends new or failed services. With `--ignore-log` the log is ignored when choosing what to send: every service that passes the checks is sent again (the services are sent in service-number order). The replies `Successful` and `Record already updated` both count as accepted. The existing rows in `PushLog_Monthly` and `PushData_Monthly` for those services are updated with the new reply and values, and no extra rows are added. Services that now fail a check are not resent, and their old `OK` log rows are left as they are. Use it when the data was sent in an older format, for example the first 2026-10-01 pushes that used the old `ukscno`.

| Option | Meaning |
|---|---|
| `--op monthly` | Run only the monthly push. Always include it for now, because without it the draft hourly push runs too. |
| `--dry-run` | Build the preview and print one sample request. Nothing is sent and nothing is written to the database. |
| `--csv file.csv` | Where to write the preview (and `file_skipped.csv`). Implies `--dry-run`. |
| `--limit N` | Preview and send at most N records. Use `1` for a first test. |
| `--date yyyy-MM-dd` | The push date. The default is today. |
| `--ignore-log` | Also send the services already logged OK in the push date's month (resend everything). Their log and data rows are updated with the new reply and values. |

The exit code is `0` if no service failed and `1` if any failed.

### Web page (for people who don't use the command line)

`MeterPush.Web` is a small web app that does the same monthly push in a browser. It uses the same code as the console app (`MonthlyPush.cs`, `Soap.cs`, `Opts.cs` are shared), and the same tables.

**With the UI (browser page)**

- Folder: `C:\Users\ecil\Desktop\winamr\MeterPush.Web`

```powershell
cd C:\Users\ecil\Desktop\winamr\MeterPush.Web
dotnet build -c Release          # once, and after any code change
.\start-web.bat                  # in PowerShell the .\ is needed; or: dotnet bin\Release\net7.0\MeterPush.Web.dll
```

Keep that window open while the page is in use. Press `Ctrl+C` (and answer `Y`) to stop it. The window also shows the push log lines.

**Start automatically when Windows starts (so a restart of the PC brings the page back, including the hourly scheduler):**

1. Build once: `dotnet build -c Release` in `MeterPush.Web`. Stop any page started by hand (Ctrl+C), otherwise the automatic copy waits for it.
2. In PowerShell **as administrator**, one line at a time:
   ```powershell
   cd C:\Users\ecil\Desktop\winamr\MeterPush.Web
   powershell -ExecutionPolicy Bypass -File .\install-autostart.ps1
   Start-ScheduledTask -TaskName MeterPushWeb
   ```
3. It registers the Windows task `MeterPushWeb`: it runs as SYSTEM (nobody has to log in), starts 1 minute after Windows starts, and runs `run-forever.bat`, which starts the page again 30 seconds after it stops or crashes. It never starts a second copy while port 5080 is in use (so a page started by hand is left alone). It runs the **built** files; it does not build.
4. Check: `Get-ScheduledTask -TaskName MeterPushWeb` (State `Running`), `MeterPush.Web\logs\autostart.log` (a "starting" line per start), and open `http://<PC>:5080`.
5. After a code change: `Stop-ScheduledTask -TaskName MeterPushWeb`, `dotnet build -c Release`, `Start-ScheduledTask -TaskName MeterPushWeb`. (Stopping the task does not always stop the page itself; if port 5080 is still in use, end `dotnet.exe` running `MeterPush.Web.dll` in Task Manager.)
6. Remove: `powershell -ExecutionPolicy Bypass -File .\remove-autostart.ps1` (as administrator).

After a restart the hourly scheduler catches up the current hour until HH:59; hours missed while the PC was off still need Hourly: Manual.

**Without the UI (command line):** see the commands at the top of this section; run them from `C:\Users\ecil\Desktop\winamr\MeterPush`.

Open `http://<this PC's name or IP>:5080` from any PC on the network. The address and the access code are in `MeterPush.Web\appsettings.json` (`Urls`, `AccessCode`). Change the code before sharing the page. Windows may ask to allow the app through the firewall; allow port 5080 for the private network only. Keep it inside the network.

- **Mode (Run tab):** **Manual** is the flow below (preview, check, then confirm Send). **Automatic** changes the button to **Run now (preview + send)**: the page reads the meter data and sends straight away, with no review and no confirmation, then shows the result (saved in History). The same rules apply: meters already accepted on any day of the push date's month are not sent again (a new month starts empty) unless "also resend" is ticked, skipped meters are held back, and it stops after 5 failures in a row. The choice is remembered in the browser.
- **Run tab:** pick the push date (optionally "test with only N meters" and "also resend meters already sent"), press **Preview**. It reads the meter data (1 to 5 minutes) and shows how many records will be sent, how many are already sent and how many are skipped and why. A table lists every record (click a row to see all 39 values and the XML), another lists the skipped meters. Both can be downloaded as CSV. **Send to vendor API** asks for a confirmation and then sends exactly what the preview showed (several at a time, see Parallel sending), with a progress bar and a **Stop** button (the page shows only the accepted and failed counts, not a line per meter; failed meters are listed). A preview can be sent only once, so nothing is sent twice by accident.
- **Quick test (test box filled in):** with a number in "test with only N meters" the page does not read every meter. It looks at the meters one by one, straight from their own modem tables (same selection rule as the procedure, same checks), until N are ready - seconds instead of minutes. The counts on the preview then cover only the meters it looked at (the page says so). Leave the box empty for the full run. Console: `--limit N` does the same; add `--full-read` to read every meter first, and `--verify-quick 25` compares the quick reader with the procedure (read-only).
- **Send from a file (Run tab, "Or send from a file"):** upload an Excel (.xlsx, first sheet) or CSV file, one row per meter, first row = column names (same names as the setMonthly fields; **Download template** gives them). The values are sent as they are - nothing is read from the meter tables - with **no checks on the values**: none of the skip rules (MD limit, consumption rule, missing values, 9-digit ukscno, repeated meters) is applied and every row is sent as it is; a blank cell or a missing data column is simply not sent. Only two things still apply: the **meter-list rule** (a service that is not in the meter list is skipped with `not in the meter list`) and the **already-sent check** (a meter already accepted in the push date's month is not sent again unless "also resend" is ticked). **Do not put `0` in a date column** (`meter_chgdt`, `diff_amt_bldt`, `diff_amt_sentdt`, `op_rdgdt`, `bill_date`, ...): the vendor rejects it with `ORA-01847: day of month must be between 1 and last day of month` (seen on 2026-12-02, 104 meters failed); leave those cells blank. Records sent from a file are marked `(from file)` in the log's Detail column and are counted in the "via Excel upload" figure of the sent summary. Blank cells or missing columns for the fixed fields take the standard value from `PushConfig_Monthly` (status 01, billing_type kWh, bill_date = push date, ...); username/password always come from the settings. `meter_no` is sent in single quotes and `scno` without spaces automatically. Dates may be text in the usual format (14/10/2026 11:30:00 PM) or Excel dates. An optional `service_no` column (0216 00011) lets the page recognise meters already sent (otherwise it is matched through scno). The push date and the "also resend" tick above are used. An upload always shows the preview first (it ignores Automatic mode); sending, History and the `PushData_Monthly` record work as for a normal run.
- **Opening readings from Excel (Run tab, optional):** press **Download template (Excel)** for the file to fill: columns `Service No`, `UKSCNO` (optional cross-check), `Opening Reading` (last month closing reading) and `Opening Date` (optional, becomes `op_rdgdt`), plus a second sheet that explains what to fill; meters are matched on the service number. A billing file with `METER NO` still works and is matched on the meter number. Choose an Excel/CSV file (columns `METER NO`, `CLOSING READING`, optional `Service No` and `Present month reading date`; other columns are ignored) before Preview. The file's closing reading is used as the **opening reading** of that meter, so `consumed_units` = closing reading of the last day of the previous month (from the DB) minus the file's reading. `op_rdgdt` is that meter's `Present month reading date` (`dd.MM.yyyy` text or an Excel date). Meters are matched on the meter number (the closing reading's `MSN`) and cross-checked on the service number; a meter that is not in the file, has no closing reading in it, appears twice in it, or has another service number keeps the normal opening reading (push date minus one month). The file is kept in memory only (nothing is stored in the database); the plan shows how many meters used it.
- **Meters sent / not sent (Run tab):** three boxes show, for the month of the selected push date, the meters in the **all-meters list**, the **unique meters sent** (accepted on any push day of that month; a meter sent twice counts once, with the split "via preview / via Excel upload / unique total") and the meters **not sent yet** (with the reasons: skipped for a check, rejected, or never attempted). The list is the Excel/CSV file named in `MeterPush.Web\appsettings.json` (`AllMetersFile`, a `service` column and optionally `Meter No` and `DC`); it is read from that path, nothing is uploaded, and it is re-read automatically if the file changes. **This list also decides what may be sent:** monthly (preview, Automatic, upload) and hourly (Manual and the automatic scheduler) send only the meters in it, so add a meter to the file before it can be pushed. A meter that was sent but is not in the list (for example `0216 00242`) shows in the sent count but not in the list count. **Download sent (Excel)** has every accepted meter with all the API values sent; **Download not sent (Excel)** has the not-sent meters of the list with status, reason and the API values that were built for them (blank for meters that were never attempted, because nothing was read for them).
- **History tab:** per push date, the counts of sent (OK), failed and skipped meters; a filterable list; click a row to see everything that was sent and the API's reply. **Retry failed** opens the Run tab for that date (failed meters are included automatically).
- Only one preview or send runs at a time. A preview is kept for 3 hours.
- It needs the same settings as the console app (`PushConfig`, `PushConfig_Monthly`, `PushData_Monthly`).

## 3. Step by step: what a monthly run does

### Step 1: Load the configuration
- `dbo.PushConfig` rows with `Operation = 'GLOBAL'` give the API endpoint (`ENDPOINT`, https wss address), the SOAP username and password, the HTTP timeout (`TIMEOUT_SEC`, 60 s) and `MONTHLY_MAX_INCREASE_PCT` (default 120), `MONTHLY_MAX_MD` (6) and `HOURLY_MAX_MD` (7).
- `dbo.PushConfig_Monthly` gives the mapping: one row per `setMonthly` parameter, sorted by `SortOrder` (the WSDL order). See section 5.

### Step 2: Work out the two dates
- **Push date** is today, or the `--date` value.
- **Opening date** depends only on the month of the push date. For a push date in November (closing = 31 Oct) the opening reading is taken from **30 Sep**; a service with no reading that day uses **29 Sep**, then **1 Oct, 2 Oct, 3 Oct, 4 Oct, 5 Oct** (the first date that has a reading). The same dates apply to push dates 1 Nov, 2 Nov, ... 30 Nov. A service with no reading on any of them is skipped. (`OPENING_FORWARD_DAYS` is no longer used.)
- **Closing date** is the last day of the month before the push date, whatever day of the month the push date is (push 2026-11-01, 11-02 or 11-03 all use 2026-10-31). A service with no reading that day takes the latest reading of the day before; `CLOSING_LOOKBACK_DAYS` (default 1, `dbo.PushConfig` GLOBAL) says how many earlier days are tried. A service with no closing reading on any of those days is not part of the run.

### Step 3: Read the meter readings (stored procedure)
All the dates the run may need (push date, the seven opening dates above, last day of the previous month plus `MD_LOOKBACK_DAYS` days before it) are requested **in parallel**, each call on its own connection, `PROC_PARALLELISM` (default 5) at a time. The console prints a line when each call starts and when it returns, with the number of services and the seconds it took. The older description of two calls below is the core of it.

The app calls `dbo.PrBLSTotalDCWiseMeterDataInstantDay @Date, @DC = NULL, @stmt = 'ALL'`:
- Once for the closing date (last day of the previous month, then `CLOSING_LOOKBACK_DAYS` earlier days). This is the **NEW** reading, used for the closing values, `meter_no`, `rmd_kva`, `rmd_kwh` and `date_time`.
- Once for the opening date. This is the **OLD** reading, used for the opening values.

The procedure is the same one the existing UI uses. Each call takes roughly 20 to 40 seconds. What the procedure does:
- It finds the active meters on **feeders 6, 11 and 19** (`ServiceDetails.FeederId IN (6,11,19)` and `ServiceDetails.IsActive = 1`), through `ModemDetails` and `LogDCDetails`.
- It reads each meter's own table, which is named after the modem IMEI, for readings on that calendar day. It joins `ServiceDetails`, `DCDetails`, `ConsumerDetails`, `MeterDetails`, `MeterModel` and `StatusDetails`.
- It keeps readings where the phase current and `MDkW` are not null.
- It returns **one row per service** for that day.
- It returns these columns: `DC SNo`, `Service No`, `MSN`, `Meter Reading(kWh)`, `Meter Reading(kVAh)`, `MD kW`, `MD kVA`, `Date & Time` and others.

The app keeps the results in memory, keyed by `Service No`.

### Step 4: Read the service master data
From `dbo.ServiceDetails` (`IsActive = 1`) the app loads `ServiceNo`, `UniqueServiceNo` and `ContractedLoad`. It joins them to the procedure rows on `ServiceNo`. If a `ServiceNo` appears twice, it keeps the row with a usable 9-digit unique number.

### Step 5: Load what is already sent
From `dbo.PushLog_Monthly` it loads the services with `Status = 'OK'` for this push date, so they are not sent twice.

### Step 6: Go through each service, in `ServiceNo` order
Each service in the push-date result is checked in this order. The first check that fails **skips** the service. The reason is listed in the `_skipped.csv` preview, and in a real run it is written to `PushLog_Monthly` with `Status = 'SKIPPED'`.

The opening and closing kWh are read from the procedure only for checks 6 and 7. The real opening reading is **not sent** (`opening_kwh` and `opening_kvah` are fixed `0`), but `consumed_units` is sent: closing kWh minus the opening kWh reading.

| # | Check | Skip reason in the log |
|---|---|---|
| 0 | The service is not in the meter list (`All meter numbers.xlsx`); web page only | `not in the meter list - only the meters of the meter list are sent` |
| 1 | Already logged OK for this push date | not sent again, and left out of the preview |
| 2 | The service is not in `ServiceDetails` with `IsActive = 1` | `service not found (active) in ServiceDetails` |
| 3 | `ServiceDetails.UniqueServiceNo` is not exactly 9 digits (or empty) | `no valid 9-digit UniqueServiceNo in ServiceDetails` |
| 4 | The service has no reading on the opening date (last day of the month before the closing month), the day before it, or the 1st to 5th of the closing month | `no reading for <opening date>, the day before, or <1st> to <5th> (opening)` |
| 5 | A mapped value can't be built (missing column), or the opening/closing kWh is missing | the error message / `opening or closing kWh reading missing` |
| 6 | Closing is lower than opening by **more than 1 kWh**, for example a replaced meter (a difference from -1 to 0 is nil consumption, see below) | `closing < opening (consumed -x) - meter replaced/rolled over?` |
| 7 | **The 120% rule:** this month's `consumed_units` is greater than last month's `consumed_units` (the value sent last month) plus `MONTHLY_MAX_INCREASE_PCT` percent, i.e. last month x 2.2 (500 last month -> limit 1100) | `consumption 1150 > 1100 (last month 500 + 120%)` |
| 8 | `rmd_kva` or `rmd_kwh` is greater than `MONTHLY_MAX_MD` (default 6) | `rmd_kva 28592807.76 > 6` |

A service with no MD value (no reading on the allowed days) is skipped before these checks, with the reason `no rmd_kva/rmd_kwh reading on <date> or the N day(s) before`.

About the 120% rule (check 7):
- Last month's value is the `consumed_units` of the latest accepted record of the previous calendar month in `dbo.PushData_Monthly` (what was sent).
- A service with **no consumed units from last month** (not sent last month, or a blank value) is **not sent**; the skip reason is `no consumed units from last month to compare with ...`. A last month of 0 is a value: the limit is then 0, so only 0 is sent.
- Exactly at the limit is sent; only above it is skipped. Uploads from a file are not checked.

### Step 7: Build the values
Each mapped parameter is filled according to its `SourceType`. See section 5.

### Step 8: Build the request, write the preview, send
- The preview file is written first and the records are then sent without a confirmation (see section 2).
- The values are put in a SOAP 1.1 `setMonthly` envelope (namespace `http://service.tg.spd`), in `SortOrder`.
- Elements with an empty value are left out.
- Parameters with `Quote = 1` are wrapped in single quotes (`'A08798'`). The API puts the values straight into its own SQL, so text values need the quotes.
- It is one HTTP POST per service. **The app waits for each reply before sending the next one**, at about 5 services per second.
- The request goes to the `ENDPOINT` setting with the header `SOAPAction: "urn:setMonthly"`.

### Step 9: Read the reply and log it
The API replies with HTTP 200 even when its own insert fails, so the app reads the text in `<return>`:

| Reply | Treated as | Logged as |
|---|---|---|
| `Successful` | accepted | `OK` |
| `Record already updated` | accepted (the record already exists) | `OK` |
| Starts with `Un-Successful`, `fail` or `error`, or contains `ORA-nnnnn` | failed | `FAILED` |
| SOAP Fault, non-200 HTTP code, timeout or network error | failed | `FAILED` |
| Anything else | accepted | `OK`, with the text in `Detail` |

- Every reply is written to `PushLog_Monthly.Detail`.
- The console prints one line per service, for example `0216 00011 (021600011) -> Successful`.
- After 5 failures in a row the app stops. Rerunning the same command retries the failed services and skips the OK ones.
- **Parallel sending (monthly and hourly):** records are sent `SEND_PARALLELISM` at a time, default **100** (own threads, see `ParallelSend.cs`). To change it, add a `GLOBAL` row to `dbo.PushConfig` with `ParamName = 'SEND_PARALLELISM'` and the number in `SourceValue` (1 = one at a time). Replies arrive in any order, so the log is not in service order. The 5-failures stop counts failures in the order the replies arrive; records already in flight when it triggers (up to 99 more) still finish and are logged. Results are written to the database in batches (hourly: up to 100 records per command; monthly: 4 per command, because each monthly record has ~50 columns and larger commands cost SQL Server more to compile than they save), flushed every 3 seconds and when the send ends or stops. For hourly, the request XML is stored only for FAILED records (`sql\07_trim_PushLog_Hourly_xml.sql` clears it for old accepted ones).
- At the end it prints a count per reply and `done - accepted X, skipped Y, failed Z`.

## 4. Tables

| Table / object | Used for |
|---|---|
| `dbo.PrBLSTotalDCWiseMeterDataInstantDay` (stored procedure) | Meter readings for a given date (NEW and OLD). Reads the per-IMEI meter tables and several master tables. |
| `dbo.ServiceDetails` | `ServiceNo` (to match the procedure result), `UniqueServiceNo` (sent as `ukscno`), `ContractedLoad`. Only rows with `IsActive = 1`. |
| `dbo.PushConfig` | Global settings: endpoint, SOAP username and password, timeout, `MONTHLY_MAX_INCREASE_PCT`. Also holds the draft hourly mapping. |
| `dbo.PushConfig_Monthly` | The parameter mapping for `setMonthly`. |
| `dbo.PushLog_Monthly` | One row per service and push date: `OK`, `FAILED` or `SKIPPED`, with the reply or reason. |
| `dbo.PushData_Monthly` | One row per service and push date with every parameter value as sent (or as built, for skipped services), the reply or skip reason, the opening kWh and the dates the opening and MD readings came from, and the request XML (password masked). Written during a real run (not by `--dry-run`/`--csv`). Created by `sql\04_create_PushData_Monthly.sql`. |

`PushLog_Monthly` has a unique key on `(PushDate, ServiceNo)`. A rerun updates the row instead of adding a new one.

## 5. Where each `setMonthly` value comes from

`SourceType` values in `PushConfig_Monthly`:
`PROC_NEW` = column of the procedure result for the push date, `PROC_OLD` = column for the opening date, `PROC_PREVEND` = column for the last day of the previous month (a third procedure call), `SERVICE` = column of `ServiceDetails`, `PUSHDATE` = push date shifted by `DateOffsetMonths`, `CALC` = a subtraction of two other parameters, `CONST` = fixed text (empty means the element is not sent).

| Parameter | Source | Notes |
|---|---|---|
| `ukscno` | `ServiceDetails.UniqueServiceNo` | The 9-digit unique number, for example `101463320` |
| `meter_no` | `PROC_NEW` `MSN` | Sent in single quotes: `'A08798'` |
| `meter_phase` | `CONST` `1` | |
| `tariff_category` | `CONST` `1` | |
| `date_time` | `PROC_NEW` `Date & Time` | Format `dd/MM/yyyy hh:mm:ss tt`, for example `01/10/2026 08:30:00 PM` |
| `op_rdgdt` | the date the opening reading was taken from | `dd/MM/yyyy`. Normally 30 Sep for a November push (or the fallback date that had a reading); with an opening-readings file, that meter's `Present month reading date`. |
| `bill_date` | push date | `dd/MM/yyyy` |
| `bill_processdt` | push date | `dd/MM/yyyy` |
| `rmd_kva` | `PROC_PREVEND` `MD kVA` | From the last day of the month before the push date (push 2026-10-01 -> 2026-09-30), latest reading that day. `MD_LOOKBACK_DAYS` (now 1) says how many earlier days are searched when a meter has no reading that day (09-30, then 09-29). **A meter with no MD value after that is skipped** (`no rmd_kva/rmd_kwh reading on 2026-09-30 or the 1 day(s) before`). Left out if none is found. |
| `rmd_kwh` | `PROC_PREVEND` `MD kW` | Same date logic as `rmd_kva`. The procedure has no MD kWh, so MD kW is used |
| `contract_load` | `CONST` `null` (being tested) | The API needs the element: left empty or out, every request fails with `Un-Successful:null` (seen on 2026-10-06: all 5 records sent without it failed, all records sent with `ServiceDetails.ContractedLoad` were accepted). Now sent as the text `null`; if the API rejects that, go back to `SERVICE` `ContractedLoad` (without trailing zeros: `1.00` becomes `1`) |
| `billing_type` | `CONST` `kWh` | Not quoted |
| `opening_kwh` | `CONST` `0` | Fixed `0`; the real opening reading is only used for the checks and `consumed_units` |
| `opening_kvah` | `CONST` `0` | |
| `closing_kwh` | `PROC_NEW` `Meter Reading(kWh)` | Reading on the last day of the previous month (or the day before, if none) |
| `closing_kvah` | `PROC_NEW` `Meter Reading(kVAh)` | Reading on the last day of the previous month (or the day before, if none) |
| `status` | `CONST` `01` | |
| `noof_months` | `CONST` `1` | |
| `billing_status` | `CONST` `01` | |
| `consumed_units` | `CALC` `closing_kwh - opening_kwh_reading` | Closing kWh minus the opening kWh reading (not sent itself), rounded to 2 decimals, e.g. `53.25` |
| `energy_consumed_amount`, `fixed_charges`, `minimum_charges`, `customer_charges`, `total_deduction_amount`, `ed_charges`, `op_balance`, `adj_charges`, `closing_balance` | `CONST` `0` | No source in the DB |
| `old_finkwh`, `old_finkvah`, `old_rmd`, `diff_amt` | `CONST` `0` | |
| `meter_chgdt`, `diff_amt_bldt`, `diff_amt_sentdt` | `CONST` empty | The elements are not sent. They must stay empty: sent as `0` the vendor rejects the record with `ORA-01847` |
| `scno` | `ServiceDetails.ServiceNo` | Spaces removed: `0216 00003` becomes `021600003`; not quoted |
| `username`, `password` | `PushConfig` global settings | `SOAP_USERNAME`, `SOAP_PASSWORD` |

**Changing a mapping needs no code change.** Update the row in `PushConfig_Monthly`, for example:
```sql
UPDATE dbo.PushConfig_Monthly SET SourceValue = '2' WHERE ParamName = 'tariff_category';
UPDATE dbo.PushConfig_Monthly SET Quote = 0       WHERE ParamName = 'meter_no';
UPDATE dbo.PushConfig       SET SourceValue = '150' WHERE ParamName = 'MONTHLY_MAX_INCREASE_PCT';
```
A new `SERVICE` column also needs a small addition in `MonthlyPush.FromService`.

## 6. Checking the results (SSMS, database `JMSGPILOT`)

```sql
-- totals by status
SELECT Status, COUNT(*) AS cnt FROM dbo.PushLog_Monthly
WHERE PushDate = '2026-10-01' GROUP BY Status;

-- the API's replies and how many of each
SELECT Detail, COUNT(*) AS cnt FROM dbo.PushLog_Monthly
WHERE PushDate = '2026-10-01' AND Status = 'OK' GROUP BY Detail ORDER BY cnt DESC;

-- failures and skips with the reason
SELECT ServiceNo, Status, Detail FROM dbo.PushLog_Monthly
WHERE PushDate = '2026-10-01' AND Status <> 'OK' ORDER BY Status, Detail, ServiceNo;
```

To send a skipped or failed service again after fixing the cause, delete its log row (or set it to `FAILED`) and rerun the same command:
```sql
DELETE FROM dbo.PushLog_Monthly WHERE PushDate = '2026-10-01' AND ServiceNo = '0216 00003';
```

## 7. Assumptions and known limits

- **`ukscno` is `ServiceDetails.UniqueServiceNo`.** Services without a valid 9-digit value are skipped. Some values are duplicated or junk (for example `123456789`), so check the preview.
- **The 5,427 records pushed on 2026-10-01 used the old `ukscno` (service number without spaces) and the old field set.** They are marked OK in `PushLog_Monthly`, so a rerun skips them until their log rows are deleted.
- **`rmd_kwh` is the procedure's `MD kW`**, because there is no MD kWh column.
- **Opening is the reading one month before the push date, closing is the reading of the last day of the previous month (day before as fallback)**, but only the closing values are sent. The opening values are used for the skip checks.
- **Only feeders 6, 11 and 19 are covered**, because the stored procedure filters on them.
- **A service with no reading on the opening date can't be sent** (about 290 on 2026-10-01).
- **"Record already updated" is logged as OK.** The app does not tell you whether that run changed anything on the server.
- **Nil consumption = status 09:** when `consumed_units` is from -1 to +1 (0 included), the program sends `status` and `billing_status` as `09` instead of the configured `01` (`MonthlyPush.NilConsumptionStatus`, applied in `BuildValues` after `consumed_units` is calculated). A consumption between -1 and 0 (for example opening 6195 from the file, closing 6194.64) is sent as `0`, not as a negative number. The preview and the history show the status. Meters sent from an uploaded file keep the file's values. The other codes (02, 03, 05, 11, 99) are not produced by the program.
- **The reading time varies.** `date_time` is the time of each meter's latest reading that day, so it is different for each meter.
- **Credentials:** the SQL Server password is stored as plain text in `appsettings.json`, and the SOAP password is in `dbo.PushConfig`. Restrict access to both.
- **Vendor outages:** if the vendor does not answer, the sends fail with a timeout and the run stops after 5 failures in a row (seen on 2026-11-14 and on 2026-11-30 at 14:00: the vendor accepted the connection but never replied). Nothing is lost: contact the vendor, then resend the missed hours with Hourly: Manual (a meter keeps its reading for that hour) or rerun the monthly push (accepted meters are skipped).
- **Meters whose kWh is 0 or never changes:** a reading row exists even when the kWh in it is 0.00, so a meter can respond every day and still report 0 (checked 2026-12: 16 of 22 sampled meters were 0.00 all year, 4 were stuck at one tiny value). That is a meter problem, not a communication problem. Under the consumption rule such a meter is held back as soon as it shows any consumption after a 0 month (limit = 0).
- **A bad one-day reading in the closing month** (for example `21,279,060.94` for `0216 05024` on 2026-11-30, the day before it was normal again) becomes a huge `consumed_units` and is held back by the consumption rule; give the meter a correct closing/opening reading through the opening-readings file.
- **Opening-readings file:** a billing file has both an "opening reading" (last month's opening) and a "closing reading" (last month's closing = this push's opening); the reader prefers `closing reading`.

## 8. The hourly push (`setHourly`)

**Web page (Hourly tab):** the final mapping is in `MeterPush/HourlyPush.cs` (`Fields`) and is also listed on the tab. For the reading date and the chosen hour (default: the current hour), the app reads each meter's latest reading in the hour before it (for 11:00: after 10:00:00 up to 11:00:00; a row at exactly 10:00:00 belongs to the 10:00 hour) straight from the modem tables, with the same selection rule as `dbo.PrBLSTotalDCWiseMeterDataInstantDay` but for the hour instead of "the newest reading of the day" - so a meter that has since reported a later reading (e.g. 11:30) is still sent for 11:00 and the time the run starts does not matter. Those meters are sent with `reading_time` = `HH:00:00`. Values come from the same columns of that reading `Meter Reading(kVAh)`, `Meter Reading(kWh)`, `MD kW`, `MD kVA`, `MSN`, `Power Factor`; `unique_scno` and `scno` are built as in setMonthly; everything else is a fixed value. Same Manual / Automatic modes, stop after 5 failures in a row, and the same quick test: with a number in the test box only the meters needed are read, straight from their modem tables (same selection rule as the procedure), until that many have a reading in the chosen hour's window. What was sent is kept in `dbo.PushLog_Hourly` (create it with `sql\05_create_PushLog_Hourly.sql`); a meter already sent OK for the same date and hour is not sent again unless "also resend" is ticked. **Only meters of the meter list are sent** (others are skipped with `not in the meter list`; an unreadable list fails the run, nothing is sent). **Junk readings are not sent:** a meter whose `rmd_kw` or `rmd_kva` is above 7 is skipped (reason `rmd_kw 29,298,958.34 is above the limit of 7`, shown under "MD value above the limit (junk reading)" in the Preview and counted as skipped in Automatic runs). The limit is 7 unless `dbo.PushConfig` has a row `GLOBAL` / `HOURLY_MAX_MD`. Failed records show a plain-language "Failed because" (for the vendor reply `ORA-01438` the values of 10 million or more are named). The command-line app does not run this new hourly push yet.

**Automatic hourly push (Hourly: Automatic tab):** the web program has a scheduler. When it is switched ON in that tab, it runs at the start of every hour for the **previous** hour (20:00 pushes the 19:00 readings, 21:00 the 20:00 readings, ...; at 00:00 it pushes 23:00 of the day before): same as Automatic mode on the Hourly tab (every meter's latest reading in the hour before it, whatever later readings it has; meters already sent for that hour are not sent again; `SEND_PARALLELISM` at a time). A run stops after 5 failures in a row (for example when the vendor does not answer; each request waits at most `TIMEOUT_SEC`, 60 s). The distinct sent / failed counts of the day use `NOLOCK`, a 120 s timeout and a 30 s cache, so the tab does not time out while a run is writing (run `sql\13_index_PushLog_Hourly_date_status.sql` once, at a quiet time, to make them faster). A run that cannot start at HH:00 (another push is running, or the program was just started) still starts until HH:59; if it was waiting for a free slot and the hour ended, it is recorded as Missed. If a run fails before it has anything to send (for example the database times out while the lists are loaded, as happened at 00:00 on 2026-10-16), loading is tried 3 times 20 s apart, and if the run still fails it is tried again a minute later until HH:59 (at most 3 runs per hour). A run that already sent records, or found nothing to send, is not repeated. A manual send of an hour (Hourly: Manual, Preview + Send or Automatic mode) updates that hour in the Automatic tab: the accepted / failed counts and the API replies are recalculated from the hour's records in `dbo.PushLog_Hourly` (a meter sent again replaces its earlier record), and the hour's latest run row is overwritten (a row is added if the scheduler never ran for it). The last column of the runs table, **Size (KB)**, is the total size of the SOAP requests sent in that run (every record posted, accepted or not; for a manual send it is added to the hour's size). It needs the column from `sql\10_add_SentBytes_PushRun_Hourly.sql`; until that is run, and for older runs, it shows "-". Hours sent manually before this existed can be fixed with `sql\08_sync_hourly_run_from_log.sql`. It runs only while `start-web.bat` is running. The switch is stored in `dbo.PushConfig` (`GLOBAL`, `HOURLY_SCHEDULER` = `ON`/`OFF`, default OFF). Create the summary table with `sql\06_create_PushRun_Hourly.sql` (one row per run: result Passed / Partial / Failed / Nothing / Missed, counts, API replies); the meters are in `dbo.PushLog_Hourly`. The tab refreshes by itself (every 5 seconds while a run is active, otherwise every 30; not while the browser tab is hidden), has a Date box with Today / Yesterday and loads only that date. The three boxes at the top show the latest push's accepted and failed counts and the failures of the whole selected day (with how many different meters). The table shows the accepted and failed counts per run; click a run to see its API replies and its failed meters, and download only the failed meters as Excel. Failed meters are not retried by the scheduler - use Hourly: Manual (Preview includes them) while the meters still have their reading at that hour. The Manual tabs also have **Download failed meters (Excel)** after a send (monthly and hourly), and the hourly history has **Download failed only**.

The text below describes the old first draft (console app only), which is replaced by the web page above.

The hourly mapping is still the first draft. It lives in `dbo.PushConfig` (`Operation = 'setHourly'`): a stored `SOURCE_QUERY` on `dbo.PeriodicalDataLive`, plus one row per field, with a `LAST_ID` watermark. It will be replaced by a `PushConfig_Hourly` table once the final field mapping is decided. The API's quoting rules for text fields (as for `meter_no` above) have not been tested for it. Do not run it against the live API yet.
