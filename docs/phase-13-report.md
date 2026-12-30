# Phase 13 report: owner control panel and reporting

KITE MOBILE ERP · Nextdab · version 0.13.0 · December 2026

## Summary

Phase 13 gives the owner one view of the whole business and the reports of master prompt section 20.

1. **The owner control panel.** The dashboard of a user with `OWNER.DASHBOARD` opens with today's and this month's figures for the business (sales, invoices, gross profit, repairs in work and ready to collect, stock value, what customers owe, trade-ins), the same figures branch by branch with a total that is their sum, what needs attention (a branch server not heard from, changes that could not be applied, open sync conflicts, backups that failed or are missing, ledger-check differences, credit limits exceeded, IMEI conflicts, negative stock, approvals waiting, the licence ending or suspended), and a way from each branch into its reports.
2. **Twenty-four reports**, each on screen and as PDF, Excel and CSV: sales summary, sales by category, sales by day, new phones sold, used and refurbished phones sold, accessories, spare parts (sold and used in repairs), trade-ins, stock on hand, stock valuation against the ledger, IMEI and serial search, repairs, technician performance, technician commissions, customer credit, supplier balances, purchases, expenses, VAT, gross profit, net profit, cash and bank, branch comparison, and a consolidated trial balance with a column per branch.
3. **Consolidated equals the sum of the branches.** Each report covers one branch or all the branches the user works at; the totals over all branches are the sum of each branch's totals, and head office's report of a branch is that branch server's own.
4. **"Data as of" on every report.** Each branch's line says how current its figures are: live for the branches kept on this server; for a branch with its own server, the time up to which head office holds and has applied everything that branch recorded. A branch cut off keeps its earlier time at head office until its records arrive.
5. **Read models.** The consolidated sales and ledger figures come from daily read models refreshed after every committed change, the server's own and those applied from a branch server's batch, so reports never slow the till or the sync path.
6. **Permissions and audit.** A report needs `RPT.VIEW` and the permission to see its subject; it shows only the user's branches; exports need `RPT.EXPORT` and each one is recorded in the audit log.
7. **Screens** in English and Arabic: the owner control panel on the dashboard, and Reports (catalogue by group, dates or "as at", branch, search, table with totals, drill-down into a branch, PDF, Excel, CSV and print).

The exit gate passed on GitHub Actions. CI run `52737920614` on commit `26e2d67` has all thirty jobs green, including the new Phase 13 exit gate and the Phase 13 browser walk-through (`e2e/phase13.mjs`, 20 checks against three real servers, their PostgreSQL databases and Chrome).

## Exit gate (blueprint section 25, row 13)

"Owner control panel and reporting | Read models, exports | L | Consolidated reports equal sum of branches with as-of times."

| Check | Where it is tested | Result |
|---|---|---|
| Every report: totals over all branches = sum of each branch's | `Phase13ExitGateTests`, `Phase13Tests`, `e2e/phase13.mjs` | 24 reports, at head office with three branch servers and on one server with several branches: no difference |
| Head office's report of a branch = the branch server's own | `Phase13ExitGateTests` | 72 branch reports compared (24 reports × 3 branch servers): identical totals |
| Figures are the documents' | `Phase13Tests`, `Phase13ExitGateTests` | sales, VAT and cost equal the sale lines; the phone lists add up to their categories; stock on hand equals the stock ledger |
| Each branch with its "data as of" | `Phase13ExitGateTests`, `Phase13Tests`, `e2e/phase13.mjs`, `21_phase13_reporting.sql` | head office's own branch live; each branch server's time at or after its last change and never after now; a branch server's own reports cover its own branch, live |
| A branch cut off | `Phase13ExitGateTests`, `e2e/phase13.mjs` | the branch sells on; head office's figures and time for it do not move; the consolidated report carries the earlier time; when the link is back head office has the sales and the time moves on |
| Read models match their sources | `Phase13ExitGateTests`, `Phase13Tests`, `21_phase13_reporting.sql` | `rpt.check()` clean on every server; a damaged model is found and a rebuild puts it right |
| Exports | `Phase13Tests`, `e2e/phase13.mjs`, unit tests | PDF, Excel (right to left in Arabic) and CSV; each export in the audit log |

**In the database** (`db/tests/21_phase13_reporting.sql`): the read models equal their sources after a refresh; a phone keeps the category of its condition when sold (a refurbished phone sold, returned and reclassified stays "refurbished"); sales applied from a branch server's batch (replica mode) are queued like local ones; a credit note counts against the day; a refresh of part of the queue leaves the rest for the next round; a damaged model is found and a rebuild repairs it; "data as of": live for a branch kept here, nothing for a branch server never heard from, the newest applied change for a branch server older than 0.13.0, head office's completeness time otherwise, held back to just before an event received but not yet applied or failed, and moving on once it is applied; a branch server lists only its own branch; the application cannot read the queue or change a read model, and sees only its branches' rows.

**The exit-gate test** (`Phase13ExitGateTests`, CI job `phase13-exit-gate`, with `KITE_P13_SALES=30`): head office and three branch servers (Sohar, Nizwa, Sur), each on its own database with its own certificate. Each branch opens stock and two phones, sells cables and cases, sells a phone, takes a cable back and pays its rent; head office sells too; everything syncs. Then every one of the 24 reports is run at head office for all branches and for each branch, and at each branch server for its own branch; each branch's "data as of" is checked against the time of its last change; Sohar is cut off and sells three more times; the link is restored.

On CI: every report's consolidated totals equal the sum of its branches (consolidated net sales 1,339.998), and all 72 branch reports at head office equal the branch servers' own. "Data as of" at head office after syncing:

| Branch | Data as of at head office | Its last change |
|---|---|---|
| B02 Sohar | 11:06:41.152 | 11:06:36.404 |
| B03 Nizwa | 11:06:41.231 | 11:06:37.677 |
| B04 Sur | 11:06:41.331 | 11:06:38.930 |

Sohar cut off at 11:06:44.193: head office stayed at 11:06:41.152 with net sales 413.332 while Sohar had 441.904; after reconnecting head office had 441.904, as of 11:06:44.769. The read models matched their sources on all four servers; no problems (32 s in all, most of it starting four servers).

**The single-server tests** (`Phase13Tests`, 4 tests): every report as JSON, PDF, Excel and CSV with totals equal to the sum of the branches; the figures against the documents; exports audited (with report, format, branch and rows); an unknown report, format or backwards period refused; an inventory controller sees the stock and purchase reports only and cannot export; a branch manager sees only their branch, and "not found" for another; a cashier has no reports; a switched-off module's reports are not offered; the owner panel's totals are the sum of its branches; the read-model check is clean before and after a rebuild.

**The browser walk-through** (`e2e/phase13.mjs`, CI job `e2e-phase13`): head office and two branch servers, each its own process and database, joined over TLS; 20 checks:

1. Sohar and Nizwa join; every server sells cables, Sohar also an iPhone and a return; head office's report of each branch equals the branch's own.
2. The owner control panel at head office: three branches, today's sales the sum of the branches, ten invoices.
3. The consolidated sales summary equals the sum of the three branch reports; head office's branch is live, the others carry their time; Excel and PDF downloaded in the browser and both in the audit log; drilling into Sohar shows Sohar only.
4. Nizwa's server is stopped; Sohar sells on and head office has it; Nizwa stays at its earlier time while Sohar's moves on; Nizwa comes back and its time moves on.
5. At Sohar, its own server's sales summary: Sohar only, live, with its own figures.
6. Reports and the owner control panel in Arabic; head office's read models match its documents.

## What was built

**Database** (`V0022__reporting_read_models.sql`):

- schema `rpt` with `rpt.sales_day` (branch, day, category: new, used and refurbished phones, accessories, spare parts, services, consumables), `rpt.sales_docs_day` (documents by type) and `rpt.ledger_day` (branch, day, account, the year-end close apart);
- one definition per model (`rpt.sales_day_of`, `rpt.sales_docs_day_of`, `rpt.ledger_day_of`) used by the refresh and by the check;
- `rpt.queue`, fed by statement triggers on sales, sale lines and journal lines that fire in replica mode too; `rpt.refresh` (one at a time), `rpt.rebuild` and `rpt.check`;
- `sales.sale_line.device_condition`: a phone's condition when sold, set by the database, so its category does not change if it is returned and reclassified;
- `sync.peer_cursor.complete_until` and `rpt.branch_as_of()`: each branch this server holds and how current it is;
- row-level security on the read models; the permissions `RPT.VIEW`, `RPT.EXPORT` and `OWNER.DASHBOARD` (owner; branch manager and accountant `RPT.VIEW` and `RPT.EXPORT`; inventory controller `RPT.VIEW`); the models are built from existing data during the upgrade.

**Server:**

- `GET /api/v1/reports` (the catalogue the user may run), `GET /api/v1/reports/{id}?from&to&date&branchId&q&format=json|pdf|xlsx|csv&lang=en|ar`, `GET /api/v1/reports/as-of`, `GET /api/v1/reports/check`, `POST /api/v1/reports/rebuild`, `GET /api/v1/owner/overview`;
- the report catalogue and its queries (`RptCore`), the PDF (`ReportPdf`, QuestPDF, A4, landscape when wide, the heading and each branch's "data as of" on every page), the Excel and CSV writers (`XlsxWriter`, `CsvWriter` in `Kite.Platform`);
- `ReportRefresher` (every 20 seconds; every report also refreshes before it reads);
- sync completeness: branch servers send `CompleteBefore` and `Remaining` with each batch and file and `CompleteBefore` with each heartbeat; head office keeps it in `complete_until`;
- the accounting statements' "data as of" now come from `rpt.branch_as_of()`.

**Web app:** the owner control panel on the dashboard and Reports, in English and Arabic; the in-memory demo has the catalogue, figures that add up and three branches with their times.

**Nextdab Admin is unchanged.** Phase 13 adds nothing to what a server sends at check-in, no licence kind, switchable part, command or message, and does not touch the check-in address. The two new sync fields travel only between the customer's own servers.

## Tests

| Suite | Result |
|---|---|
| Database (PostgreSQL 16 and 17) | 22 of 22 files |
| Server unit tests | 175 passed (13 for Phase 13: totals and ratios, cell wording in any culture, the workbook's parts, numbers, dates, totals and frozen heading, Arabic right to left, control characters and sheet names, cell references, CSV quoting and formula protection) |
| Server integration tests | 92 passed (5 for Phase 13: the catalogue check, the three single-server tests and the exit gate) |
| Web (Vitest) | 109 passed in 20 files; 5 for Phase 13 (owner panel adding up its branches with alerts and drill-down; a report for all branches and one with exports and printing; a branch manager's reports and the IMEI search; Arabic; cell wording) |
| Browser walk-through | Phase 13: 20 checks passed; the eleven earlier walk-throughs passed again on the new build |

## Problems found and fixed during Phase 13 testing

1. **A returned phone would have moved category.** The read model took a phone's condition at the time of the report, so a new phone sold, returned and reclassified as used moved its sale from "new" to "used". The condition at the sale is now kept on the line (ADR 101).
2. **"Data as of" overstated head office's figures.** The statements used the branch server's last contact, which said nothing about work still queued at the branch. Head office now uses what the branch server says it has sent, held back by anything not yet applied; and the branch's time is taken before it reads its events, back to the start of its oldest open transaction, so an event committed after the read is never left out (ADR 102).
3. **Ledger lines without a branch would have vanished from the consolidated trial balance.** They now have their own column when there are any.
4. **A margin of 19.15% showed as 19.1%** in the web app (floating point). Margins are rounded in whole numbers.
5. **The walk-through's drill-down check ran before the branch's report had loaded** (seen on CI only): it now waits for the branch's report.
6. Smaller fixes: a column name in the as-of function; the Phase 12 "every table has a sync rule" check now lists the report tables as kept on each server.

## Decisions and departures from the blueprint

- **ADR 101:** consolidated reports read daily read models kept by a change queue.
- **ADR 102:** "data as of" is how far head office holds and has applied a branch server's records.
- **ADR 103:** reports and exports follow the subject's permission and the user's branches.

Departures:

- **Read models for the consolidated figures only.** Sales and the ledger have read models; lists (phones sold, stock, trade-ins, credit, suppliers, repairs, commissions) read the modules' tables directly (read-only queries, never their write paths). They can be given read models later if a business grows large enough to need them.
- **Printing is the PDF.** "Print" opens the report's PDF in the browser's viewer; there is no separate print layout of the screen.
- **No scheduled or e-mailed reports, and no charts** in this phase; the panel shows figures and the branch comparison as a table.
- **Upgrading.** The migration builds the read models from existing data (on a large database this adds to the upgrade time). Upgrade head office and the branch servers together: until a branch server runs 0.13.0, head office shows it as of the newest change applied from it.
