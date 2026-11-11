<div align="center">

# 🏨 HSK Automation · Backend

**Reads hotel task sheets, colours every room, and marks the PDF**

Built for Novotel & ibis budget Münster City.

![.NET](https://img.shields.io/badge/.NET-8-512BD4?logo=dotnet&logoColor=white)
![Azure Functions](https://img.shields.io/badge/Azure_Functions-v4-0062AD?logo=azurefunctions&logoColor=white)
![SQL Server](https://img.shields.io/badge/Azure_SQL-SQL_Server_2022-CC2927?logo=microsoftsqlserver&logoColor=white)
![PDF](https://img.shields.io/badge/PDF-.NET_Stream_%2B_PdfPig-0F766E)
![Docker](https://img.shields.io/badge/Docker-ready-2496ED?logo=docker&logoColor=white)

[Quick start](#-quick-start) · [How it works](#-how-it-works) · [API](#-api-endpoints) · [Tests](#-tests) · [Frontend repo](https://github.com/jubayer17/HSK-Frontend)

</div>

---

## ✨ What it does

```
 Novotel PDF ─┐                                            ┌─► Marked Novotel PDF
              ├─► Check ─► Read ─► Save ─► Colour ─► Mark ─┤
 ibis PDF ────┘                                            └─► Marked ibis PDF
```

1. Staff upload the two daily **Opera task sheets** through the [frontend](https://github.com/jubayer17/HSK-Frontend).
2. The backend **checks** they are valid, **reads** every room, and **assigns a cleaning colour** using the Director's rhythm rules.
3. It returns one **PDF per hotel**: a designed report (summary, colour legend, room list per task sheet with colour, service and reason), followed by the **original Opera sheet** with a coloured dot next to each room number.

---

## 🧰 Tech stack

| Part | Technology |
|---|---|
| ⚡ App | .NET 8 isolated **Azure Functions** + **Durable Functions** |
| 🗄️ Database | **Azure SQL** (SQL Server in Docker locally) with Dapper |
| 📦 File storage | **Azure Blob Storage** (Azurite locally) |
| 📖 PDF reading | **Camelot Stream + PdfPig fallback** (local .NET) |
| 🖍️ PDF report & marking | **PDFsharp** with the bundled Inter font (Syncfusion is ruled out: blueprint Q7) |
| 🧪 Tests | xUnit + Testcontainers |

---

## 🚀 Quick start

### 1. Install the requirements

- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- [Azure Functions Core Tools v4](https://learn.microsoft.com/azure/azure-functions/functions-run-local)
- [Docker](https://www.docker.com/get-started)
- Python 3

### 2. Set up and run

```bash
git clone https://github.com/jubayer17/HSK-Backend.git
cd HSK-Backend

tools/setup-local.sh          # one time only
docker compose up -d          # starts the database and storage
cd src/HousekeepingParser
func start                    # API runs at http://localhost:7071/api
```

On the first start, the database, tables, storage and demo accounts are created automatically. ✅

### 3. Sign in

| Username | Password | Role |
|---|---|---|
| `director` | `demo` | Director – can change the cleaning rhythm |
| `operations` | `demo` | Operations – uploads and results |

> 💡 To use a different password, run `HSK_DEMO_PASSWORD=yourpass tools/setup-local.sh` before the first start.

### 4. Start the frontend

Follow the [HSK-Frontend quick start](https://github.com/jubayer17/HSK-Frontend#-quick-start) with `NEXT_PUBLIC_USE_MOCK=false`.

---

## 📁 Project structure

```
HSK-Backend/
├── src/
│   ├── HousekeepingParser/          The app
│   │   ├── Functions/               API endpoints, background jobs, timers
│   │   ├── Parsing/                 Reads the task sheet PDFs
│   │   ├── Coloring/                Decides each room's colour
│   │   ├── Rhythm/                  Director's cleaning rhythm rules
│   │   ├── Runs/                    The upload-to-PDF process
│   │   ├── PdfMarking/              Draws the coloured dots
│   │   ├── Accounts/                Sign-in and sessions
│   │   ├── Audit/                   Logs of who did what
│   │   ├── Storage/                 File storage
│   │   ├── Data/                    Database connection and setup
│   │   └── Core/                    Hotels, rooms, colours, Berlin time
│   └── HousekeepingParser.Tests/    Automated tests
├── migrations/                      Database scripts (run automatically)
├── tools/                           Setup scripts
├── docker-compose.yml               Local database and storage
└── Dockerfile                       Production image
```

---

## ⚙️ Configuration

`tools/setup-local.sh` creates `src/HousekeepingParser/local.settings.json` for you. The most important settings:

| Setting | Description |
|---|---|
| `Database__ConnectionString` | Database connection |
| `Storage__ConnectionString` | File storage connection |
| `PdfParser__Timeout` | Cooperative per-file processing budget; default 30 seconds |
| `PdfParser__MaxPages` | Maximum pages per file; default 100 |
| `PdfParser__ForcePdfPigFallback` | Diagnostic switch to test the fallback reader |
| `Email__Mode` | `Outbox` locally, `Azure` for ACS delivery, or legacy `Smtp` |
| `Email__Endpoint` / `Email__ConnectionString` | ACS authentication; use managed identity or Key Vault references in Azure |
| `Auth__SeedUsers__*` | Demo accounts created on start-up |
| `Auth__SecureCookie` | Set to `true` outside local development |
| `Validation__EnforceSheetAge` | Only accept sheets printed in the last 24 h. `false` locally (the samples are old), **`true` in production** |
| `Email__*` | Monthly statement e-mail. `Email__Mode=Outbox` (default) saves `.eml` files instead of sending; `Smtp` sends via `Email__Host` |

Templates: [`local.settings.example.json`](src/HousekeepingParser/local.settings.example.json) and [`.env.example`](.env.example) (local SQL password for `docker compose`).

> 🔐 `local.settings.json` and `.env` contain secrets and are ignored by git.

---

## 🔄 How it works

Each upload starts one **run**. Both files are processed side by side:

| # | Step | What happens |
|:---:|---|---|
| 1 | 📅 **Rhythm** | Makes sure the Director has set a cleaning rhythm |
| 2 | 📖 **Read** | Extracts the text and positions from the PDF |
| 3 | ✅ **Check** | Right report type and page layout ("Room Details", "Resv Status"), known hotel, recent, complete, one sheet per hotel, no duplicates |
| 4 | 💾 **Save** | Stores rooms and totals; warns if rooms, Due Out departures, dirty / clean or credits don't match the totals page |
| 5 | 🎨 **Colour** | Gives every room a colour based on the rhythm and guest stay |
| 6 | 🖍️ **PDF** | Builds the report pages, then adds the original sheet with a coloured dot next to each room number |

### ⏰ Scheduled jobs (Berlin time)

| When | Job |
|---|---|
| 00:05 on the 1st of each month | Activates planned rhythm changes |
| 18:30 every day | Emails today's Task Sheet Report and Übergabe if the daily close is confirmed and they weren't sent yet; otherwise logs "skipped" |
| 10:00 every Monday | Emails last week's (Monday–Sunday) Wochenbericht (once) |
| 06:00 on the 1st of each month | Emails the Leistungsnachweis of the month before (once) |
| 03:30 every day | Deletes old files, logs and expired sessions; clears room-move employee names after 30 days |

---

## 🌐 API endpoints

Base URL: `http://localhost:7071/api` · Sign-in uses a secure session cookie.

#### 🔑 Authentication
| Method | Endpoint | Description |
|---|---|---|
| `POST` | `/auth/login` | Sign in (locked for 2 min after 5 wrong tries) |
| `POST` | `/auth/logout` | Sign out |
| `GET` | `/auth/me` | Current user |

#### 📅 Cleaning rhythm
| Method | Endpoint | Who | Description |
|---|---|---|---|
| `GET` | `/rhythm` | All | Current and planned rhythm per hotel |
| `POST` | `/rhythm` | Director | Set or plan a rhythm (starts on the 1st of a month) |
| `DELETE` | `/rhythm/{hotelId}/scheduled` | Director | Cancel a planned change |
| `GET` | `/rhythm/history` | All | Rhythm change history |

#### 📄 Runs
| Method | Endpoint | Description |
|---|---|---|
| `GET` | `/runs` | Last 100 runs |
| `POST` | `/runs` | Start a run (2 PDFs, guest requests, `cleanerAvailability`, `roomMoves`) |
| `GET` | `/runs/{id}` | Run progress, warnings, totals and room colours |
| `GET` | `/runs/{id}/pdf/{hotelId}` | Report + marked sheet PDF (add `?download=1` to download) |

#### 🌙 Stage 2: day operations and reports
| Method | Endpoint | Who | Description |
|---|---|---|---|
| `GET` | `/dashboard?timeframe=daily\|weekly\|monthly&hotel=all\|1\|2` | All | Financial, workload, check-limit and logic-comparison figures |
| `GET` `POST` | `/room-moves` | All | List / add a room move (confirmed) |
| `GET` `POST` | `/checks` · `DELETE /checks/{id}` | All | Room checks by PM, APM, Selbstcheck and the month's usage |
| `GET` `POST` `PUT` | `/staff` · `/staff/{id}` | Director writes | Staff list with monthly check limits |
| `GET` | `/daily-close?month=` · `/daily-close/{date}` | All | Days of a month / one day (pre-filled when new) |
| `PUT` `POST` | `/daily-close/{date}` · `/confirm` · `/reopen` | All · Director reopens | Save draft, confirm and email, reopen |
| `GET` | `/reports/daily/{date}/{hotelId}/task-sheet.pdf` · `handover.pdf` | All | Daily PDFs |
| `GET` | `/reports/weekly/{date}` · `{date}.pdf` | All | Wochenbericht data / PDF for the Monday–Sunday week of that date |
| `GET` | `/reports/monthly/{yyyy-MM}` · `{yyyy-MM}.pdf` | All | Leistungsnachweis data / PDF |
| `POST` | `/reports/daily/{date}/send` · `/reports/weekly/{date}/send` · `/reports/monthly/{yyyy-MM}/send` | All | Send again |
| `GET` `PUT` | `/settings` | Director writes | Prices, Kostenstelle, flat-rate checks, recipients |

#### ❤️ Health
| Method | Endpoint | Description |
|---|---|---|
| `GET` | `/health` | Is the service up? |

> The data types are shared with the frontend in [`src/lib/types.ts`](https://github.com/jubayer17/HSK-Frontend/blob/main/src/lib/types.ts).

---

## 🧪 Tests

```bash
dotnet test
```

| Test group | Needs | Checks |
|---|---|---|
| Parser | – | Room counts and totals for all 4 sample sheets |
| Privacy | – | No staff names survive reading |
| Colour rules | – | Every rhythm and priority rule |
| PDF | – | Dots are drawn in the right place |
| Real reader | Private sample PDFs | Stream and forced-PdfPig extraction against all four regression PDFs |
| Database | Docker | Full runs, rhythm rules, duplicate checks, data safety |

> ⏭️ Tests that need Docker or the sample PDFs are **skipped automatically** when those aren't available.
> The real-reader tests look in `samples/opera` (or `HSK_SAMPLE_DIR`).
> The mandatory October sample has a separate strict gate: `powershell -File tools/Test-FinalSample.ps1`.
> Missing October inputs are explicitly pending in normal runs and fail the strict gate.

---

## 🐳 Deployment

```bash
docker build -t hsk-backend .
```

The image contains .NET 8 and the NuGet PDF readers. Java and a JAR download are no longer required.
The Docker image is for local runs. Azure runs the code on a Windows Consumption plan.
See [infra/README.md](infra/README.md) for the Consumption template, Key Vault settings and live-hosting verification.

---

<details>
<summary><b>📝 Notes for developers</b> (click to expand)</summary>

<br>

- **PDF reader output.** Camelot Stream supplies row bands; PdfPig supplies exact word positions and the page fallback.
  Diagnostics contain counts and quality scores, never raw PDF text. The archived Camelot `0.0.1-alpha002`
  package is pinned to compatible PdfPig `0.1.5`: current PdfPig removed an API it needs.
  These are extraction diagnostics, not proof of field accuracy. The October acceptance gate remains required.
- **Damaged sample files.** The four sample PDFs had their line endings changed during transfer, which breaks them.
  `PdfBytes.RepairLineEndings` fixes exactly that, and only when needed. Files straight from Opera should be fine.
- **PDF library.** Syncfusion is ruled out (blueprint Q7, free libraries only). Drawing goes through
  `IPdfMarker`, so PDFsharp can be swapped out later.
- **Sign-in.** Simple username and password for now (hashed with PBKDF2). Stage 2 moves to Microsoft Entra ID.
- **Phase 1 update:** report sending supports ACS; daily close, PDF reports and dashboards already exist.
  Follow-up bookings, holidays, room count overrides, carry-over and effective-dated prices: see the change log of 11 November 2026.
  The automatic 06:55 morning start (Q8) is built and switched off until the client confirms it.

</details>

---

## 🔒 Privacy

Real task sheets contain **staff names**. Never commit them. Names are still never read from the Opera PDF.
Since Stage 2 the Director's staff list, the daily close and the room-check log hold names to print the reports
(client sign-off pending, see the Next Stage workflow page); a hotel employee's name on a room move is cleared after 30 days.
PDF files, private expected-result manifests, `.env`, `local.settings.json` and historical reader JARs are ignored by Git.
Committed regression JSON uses fake staff names only.

## Final decision changes (27 October 2026)

See [CHANGELOG.md](CHANGELOG.md) for the file-by-file reasons and verification results.
Room moves now beat special requests and remain Red; uncleaned move-outs enter Liegezimmer.
Waiting uses unfinished stayover service only, with no automatic link from yesterday's Liegezimmer.

Billing preserves signed daily results, groups Monday–Sunday and sums those weekly results into monthly totals.
For a week crossing months, only confirmed dates belonging to the selected month are included. Missing/unconfirmed
days receive no invented allowance. Daily flat-rate flags continue to determine which days receive the allowance.
The cleaner table's new `break_minutes` field is authoritative; the existing hours-based API remains compatible.

Windows local setup:

```powershell
powershell -File tools/Setup-Local.ps1
docker compose up -d
dotnet test HousekeepingParser.sln
Set-Location src/HousekeepingParser
func start
```

Local email stays in Outbox until ACS is configured. Cloud provisioning and actual inbox delivery have not been verified.
