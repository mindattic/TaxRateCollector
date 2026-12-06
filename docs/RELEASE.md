---
layer: release
status: living
---
# TaxRateCollector — Release charter

> The one finish line this repo is working toward. Every open ticket in this repo sits under one of the epics
> below, and every epic is part of the milestone. Work that does not fit is out of scope until this milestone is
> reached (owner, 2026-11-27, MAT-T319).

## 1. What this is
A Blazor Server app (plus a background Worker) that keeps an evidence-backed table of US sales and excise tax
rates for every jurisdiction, each rate bound to the hashed, timestamped .gov document it came from; for the owner
as an internal rate database with CSV / XLSX / SQL / HTML exports.

## 2. The milestone: TaxRateCollector 1.0 local rate database {#milestone}
- **Milestone:** MS-29, "TaxRateCollector 1.0 local rate database"
- **Published means:** an internal tool deployed by `run.ps1` (`/release`) to `<Release folder>\TaxRateCollector`
  (`R:\Apps\TaxRateCollector` here), running against a dedicated `TaxRateCollector` database on the localhost SQL Server instance. No
  cloud hosting (Azure was decommissioned 2026-11-26; the Hetzner move is dropped).
- **The natural stopping point:** the app runs entirely on local SQL with no Azure leftovers in code, config,
  tests or workflows; the full Census jurisdiction and ZIP corpus is imported and counted; the scrapers that
  already exist have been bug-hunted; the importers and background services that feed the data carry NUnit
  coverage; exports include excise rates; and the README, BIBLE and in-app Glossary describe what the code does.
  That is a complete, trustworthy version of what is already built. New data sources and a public API are the
  next milestone, not this one.

## 3. Done when (acceptance checks)
Each line is also a `tickets milestone check`.
1. build — `dotnet build TaxRateCollector.slnx` is clean on main.
2. exists — `<Release folder>\TaxRateCollector` holds the deployed Blazor build.
3. exists — no `database.windows.net` connection string and no `azure-deploy.yml` remain in the repo.
4. signoff — the owner opens the deployed app against localhost SQL, looks up a ZIP in the calculator, and exports
   a state's rates (sales and excise) with their evidence.

## 4. Epics, in priority order
| Priority | Epic (ticket) | What it delivers | Features |
|---|---|---|---|
| 900 | TRC-T101 Runs locally like every app | Dedicated localhost SQL database, no Azure leftovers, run-menu deploy on R: | TRC-T105 Localhost SQL database (990), TRC-T106 Run-menu deploy on R: (980) |
| 800 | TRC-T102 Data and scraper correctness | Full Census and ZIP corpus imported and counted, alcohol scrapers bug-hunted, excise in exports | TRC-T107 Full jurisdiction corpus (890), TRC-T108 Every state scraper correct (880), TRC-T109 Excise in exports (870), TRC-T113 Polish and release 1.0 (860, with sign-off TRC-T212) |
| 700 | TRC-T103 Data pipeline proven by tests | NUnit coverage for importers, scrape background services, demo seeder and Blazor services | TRC-T110 Importer tests (790), TRC-T111 Background service tests (780), TRC-T112 Seeder and Blazor service tests (770) |

## 5. Out of scope (not before this milestone)
The whole product, including what comes after this milestone, is in [`docs/SPEC.md`](SPEC.md). Sequenced into the
next milestones there (approved, queued after this one):
- MS-99 TaxRateCollector 2.0 national coverage: shared SST bulk scraper (RFC 0001), non-SST state and home-rule local
  scrapers, USPS batch validation — E12 Coverage expansion (TRC-T187, 500); Wayback evidence capture and PDF OCR
  cross-checks — E13 Evidence hardening (TRC-T195, 400).
- MS-100 TaxRateCollector 3.0 integration: read-only rates API and rate-change webhooks — E14 Public integration
  surface (TRC-T200, 300); subscription management page — E15 Subscriber self-service (TRC-T205, 200).

Never in the product (SPEC §2.2): cloud hosting of any kind, GraphQL, bulk CSV rate import, PDF export, page
screenshots as evidence, automatic startup backups, keyboard tree navigation, moving logging to MindAttic.Log, and
generic sweeps.

### Retired TODO.md backlog (TRC-T118)
Every open item of the old `TODO.md` is built, in a ticket above, or out of scope. `TODO.md` is no longer a source; this charter and [`SPEC.md`](SPEC.md) are the backlog.
- Full counties and cities seeder, batch USPS validation of jurisdictions: TRC-T107 (corpus), MS-99 E12 (USPS batch).
- Web scraper evidence capture, Wayback fallback, PDF OCR cross-check: capture is built (TRC-T61, T62); Wayback and OCR are MS-99 E13.
- Excise rates in the Master Table export: TRC-T109.
- Shared SST scraper and per-state non-SST scrapers: MS-99 E12.
- Dev admin credentials, Administrator-only write actions, Subscriber read-only Master Table: roles and gating are built (SPEC S6.2.1, TRC-T173).
- Subscription management page: MS-100 E15.
- Evidence file upload and evidence history, per-jurisdiction source URL registry, scheduled scraper, scraper diffing: built or covered by SPEC F1.2 and the scrape stories (scheduler TRC-T63, T98; DiffEngine); anything not yet built is under TRC-T108 and MS-99 E12/E13.
- Integration tests on a seeded database: TRC-T112 (seeder and Blazor service tests), against the localhost SQL Server.
- REST rates endpoint and webhook: MS-100 E14. GraphQL, PDF export, bulk CSV import, screenshots, startup `.bacpac` backup, keyboard navigation: Never (section 5).
- Dockerfile, Azure App Service, GitHub Actions deploy, Key Vault, Blob Storage: Never (cloud hosting, Azure decommissioned 2026-11-26).
- How-tos (new scraper strategy, evidence workflow) and API reference: TRC-T113 (README, BIBLE and Glossary describe the code); the API reference belongs to MS-100 E14.

## 6. Current verified state
- Builds clean; 748 of 748 unit tests passed on 2026-10-03 (BIBLE §6).
- Evidence hashing, DiffEngine change log, cumulative-chain calculator (LAW-6 with combined-rate rows), CA / IL /
  TX strategies, 12 state alcohol scrapers plus Wisconsin sales tax, AI discovery via Legion with a review queue,
  PayPal subscriptions — all built (see README).
- Recent bughunt fixes landed TRC-T71 to TRC-T96 (scrape orchestrator, sanitizer, review, exports, logs, setup,
  glossary).
- Scheduler re-scrapes on `default_update_frequency_days` (TRC-T63, T98); HTML evidence capture with assets
  (TRC-T62) and PDF auto-fetch (TRC-T61).
- `run.ps1` uses the shared run menu (MAT-T306), but no build has yet been deployed under
  `<Release folder>\TaxRateCollector`.
- Development points at LocalDB (TRC-T69); design-time factory, test settings and a GitHub workflow still name
  Azure SQL.

## 7. Decision record
- 2026-11-27 — charter drafted from README/BIBLE/TODO/RFC 0001/tickets; Legion vote: Approve, 9 of 9 voters (plurality quorum reached, consensus 1.0); no dissent.
- Triage: 21 open (excluding this job, TRC-T100) → done 0, duplicate 0, wont-do 8 (TRC-T10, T15, T16, T65, T66, T67, T68 Hetzner, T22 container superseded by TRC-T105), kept 13, new tasks 5 (TRC-T114 to T118).
- 2026-11-30 — MAT-T360 consolidation: 31 open → done 1 (TRC-T121, a514065), superseded 1 (TRC-T17 by TRC-T121),
  wont-do 0, kept 29; spec: built 40 stories, MS-29 14 tasks, MS-99 7 stories, MS-100 4 stories (TRC-T122 to T211).
