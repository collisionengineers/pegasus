# Operations

The deployed estate as last recorded: what production runs, the hosted test
instance, mail and Box access, alerts and support, the latest page reading
and release, and what is owed. It is a record, not a fresh cloud reading, and
it grants no permission to change anything: writes follow the runbook's
[operational authority](runbook.md#operational-authority). Procedures are in
the [runbook](runbook.md) and the release and test-instance skills. Every
earlier dated record is one row in [operations history](operations-history.md).

## Production

| Fact | Value |
| --- | --- |
| Release | `1.26.0`, tag `v1.26.0`, source `ce5662ada59bbb25bec94ec20d60a8a9ae873d10`, which `main` holds |
| Migration head | `20261215230000_DocumentVersionSha256Index` |
| WhatsApp | On since release 1.25.0 (15 December 2026). Readers `cealex_may25` on `CEALEX-MAY25` and `ce_lisa_oct2025` on `CE-LISA-OCT2025`, each PC's `PegasusWhatsAppSyncProduction` task, posting since 08:25Z and 08:28Z on 15 December 2026; their tokens are the Key Vault secrets `whatsapp-reader-cealex-may25-token` and `whatsapp-reader-ce-lisa-oct2025-token`. The `pegasus-prod` azd environment holds `PEGASUS_WHATSAPP_READERS` and `PEGASUS_WHATSAPP_OWN_NUMBERS` (two numbers, the test instance's). **Automatic image intake** was unticked at the release (operator, 15 December 2026: *"unticked."*) and ticked by the operator afterwards (*"yes it is ticked"*; read on at 09:05Z, with no chat linked to a contact and none switched on, so nothing filed yet). On 15 and 16 December 2026 the 146 chat links suggested by a phone number match were confirmed in one run through the application's own link decision, under the operator's account (operator: *"I want to enable all the contacts that match by phone number"*, then *"One-off run by the lead"* and *"Approve, start tonight"* for the exact list): 157 links read Confirmed afterwards, and the one chat where two contacts share a number is left for the operator. A third reader, `ce_ben` on the office PC `PGUSER` (ce-ben, on the office network, not on Tailscale), is prepared and not yet live: its Key Vault secret `whatsapp-reader-ce-ben-token` and the Web identity's grant at that secret exist since 23:51Z on 15 December 2026 and `PEGASUS_WHATSAPP_READERS` names it (operator: *"Approved"*); it starts with the next release that provisions |
| Estate | Live Cases, not a disposable estate: a wipe or a destructive migration destroys real work |
| Azure target | Listed in the [release skill](../.agents/skills/pegasus-release/SKILL.md). The Web runs on one Linux B2 instance with Always On and the `/health/warm` start-up ping: the operator's chosen warm settings, not a minimum |
| Secrets | The Web and the Worker resolve them server-side through app-setting Key Vault references, each with its own managed identity |
| Database | Azure SQL Standard S0 (10 DTU) in UK South. Two settings are on since 13:35Z on 11 December 2026: statistics refresh in the background (`AUTO_UPDATE_STATISTICS_ASYNC`), and identical statements arriving together share one plan build (`OPTIMIZED_SP_EXECUTESQL`). Neither is declared in `infra/`, so a rebuilt or restored-into-new database needs them set again |

## Hosted test instance

| Fact | Value |
| --- | --- |
| Host | The operator's WSL machine `cemattypc-1`, the Tailscale node that owns `cemattypc-1.tail432b53.ts.net`. `scripts/PegasusPlatform.ps1` holds the origin, and the lifecycle and the production copy refuse any other machine |
| Run | `83ec377dd6f249d59c2e8ae8e96459c3`, Web port 7139, from the host's primary clone. It serves `dev`'s tip unless the operator names a branch or pull request |
| Origin | `https://cemattypc-1.tail432b53.ts.net/`, Funnelled whole on 443, behind password sign-in |
| Funnel on 8443 | `/hooks/microsoft-graph/mail`, and `/c`, `/s` and `/capture` while photo capture is on there. It is on, and `PhotoCapture__PublicOrigin` is the 8443 origin |
| Opt-ins on | Live DVLA/DVSA, Box custody, Glass's, the Glass's, Cazana and Brego guide valuations, Experian, Graph mail, OCR, the Principal API, password sign-in, photo capture, and the Automation MCP with development keys, its own client secret, the claude.ai connector redirect and the Pegasus Desktop loopback redirect; and the live classifier's runs on the Mail classifier page |
| Box | Custody under the local-test root `425169015650`; folder-name search only under the old-system folder `3220448509` |
| Graph identity | The `CollisionSpike Graph Intake` registration, client id `5d37a155-2af8-4878-b96a-6faad5207137`, with its own secret `pegasus-test-instance (2026-11-03)`, which expires on 3 November 2027. Exchange RBAC grants it `Application Mail.Read`, `Mail.ReadWrite` and `Mail.Send` on scope `CollisionSpike-Intake-Prod`, whose filter is instructions@, desk@, engineers@, info@ and pegasustest@. Its other scope, `CS-Intake-EngDigital`, covers engineers@ and digital@ |
| Azure roles | The registration's service principal (`e25ca6f2-3eb2-4ea8-9953-229efcfd8893`) holds `Cognitive Services User` on production's Document Intelligence account `pegasus-prod-ocr-252ow37gij`, for OCR, and `Storage Table Data Reader` on the live classifier's storage account `pegclass252ow37gij` |
| Mailboxes | Its own `pegasustest@collisionengineers.co.uk`, Receiving and Sending, never approved on production. A production mailbox is used only while the operator enables it there |
| Data | Staff use and production copies. Not disposable: Reset of its run needs `-Approve` on the operator's word |
| WhatsApp readers | `cealex_may25` on the office PC `CEALEX-MAY25`, since 2 December 2026, `ce_lisa_oct2025` on `CE-LISA-OCT2025`, since 11 December 2026, and `ce_ben` on `PGUSER` (ce-ben, reached at its office network address through the Funnelled origin), since 00:23Z on 16 December 2026. All three post to this instance from each PC's `PegasusWhatsAppSync` task; production has its own task on each PC (Production, above). Each PC holds its own key |

## Mail

| Fact | Value |
| --- | --- |
| Production identities | The Worker identity `pegasus-prod-worker-id-252ow37gij` and the Web identity each hold `Application Mail.Read`, `Mail.ReadWrite` and `Mail.Send` on the Exchange scope `Pegasus Production Instructions Mailbox`: instructions@, desk@, engineers@ and info@. The Worker's `Mail.Send`, which scheduled mail needs, dates from 16 December 2026 |
| digital@ | Neither production identity can read it. It is the Brego account's mailbox, so Brego's sign-in e-mail is read only on the test instance until the operator approves that Exchange change |
| Approved on production | instructions@ is the intake, with the staff-forward route; desk@, engineers@ and info@ are ticked for Sending only, so only their Sent Items are retained (read back after Release 1.15.0) |

<a id="approved-box-integration-test-target"></a>
<a id="approved-box-custody-root"></a>

## Box roots

| Folder | Use |
| --- | --- |
| `405543781910` ("pegasus") | Production custody root. Case folders are created only beneath it, and both production hosts carry it |
| `3220448509` | Old-system case folders: a folder-name search only, by production's Web and the test instance |
| `392761581105` | The only eligible controlled integration-test boundary, confined to an approved disposable test subtree |
| `445395263790` ("Holding") | Production holding folder, a child of the custody root, for intake whose destination is not settled automatically; `BOX_HOLDING_FOLDER_ID` in the azd environment (since Release 1.20.0; `415928884118` before it no longer exists) |
| `425169015650` | Local-test custody root for a hosted `DevelopmentOffline` run with `Features:LiveBoxCustody`; its holding folder is a child the operator creates |

The Box user `digital@collisionengineers.co.uk` owns the roots, with an
unlimited allowance. Production authenticates with the `box-config-json` JWT
configuration and the `box-client-secret` Key Vault secret; the Box SDK
refreshes short-lived tokens at runtime, and a static access token is never a
setting. No folder here is standing write authority. Every custody write stays
beneath the configured root; what custody writes is in
[documents](product/documents.md).

## Monitoring and alerts

All eight rules page the action group `pegasus-prod-operations`, which has the
release input `PEGASUS_ALERT_EMAIL` and optional `PEGASUS_ALERT_EMAIL_SECOND`
(`infra/modules/platform.bicep`).

| Rule | Severity | Fires when | Auto-resolves |
| --- | --- | --- | --- |
| `pegasus-prod-web-http5xx` | 1 | The Web App returns more than one HTTP 5xx in five minutes | Yes |
| `pegasus-prod-web-readiness` | 1 | Three or more failed `/health/ready` probes in 15 minutes | Yes |
| `pegasus-prod-case-folder-hold` | 1 | A Case's recorded Box folder is confirmed absent or trashed and its approved root is readable | Yes, after the hold signal stops |
| `pegasus-prod-stale-inbox` | 1 | Three or more failed `PendingWorkRecoveryFunction` runs in 15 minutes | Yes |
| `pegasus-prod-application-exceptions` | 2 | Every 15 minutes over 30: a correlated Web or Worker exception on a failed operation, one exception signature on three or more operations, or an uncorrelated signature in three or more minutes | Yes |
| `pegasus-prod-matching-failures` | 2 | Three or more image or Triage pairing step failures in 15 minutes | Yes |
| `pegasus-prod-chasing-failures` | 2 | One or more due-work sweep failures, or sweeps over their 60-second budget, in an hour | Yes |
| `pegasus-prod-telemetry-daily-cap` | 3 | Billable ingestion since 00:00Z reaches 80 % of the 0.5 GB daily cap (`telemetryDailyCapGb`, set on the component and the workspace) | No |

The Case-folder rule uses an unsampled metric for each active hold, split by
Case. The Worker repeats it while the durable hold exists; the alert uses the
existing operations action group. Delivery is best effort: the daily telemetry
cap or an outage can prevent e-mail, while the hold remains visible on Files
and Health. Provisioning the rule requires a provisioning release.

Log Analytics keeps 31 days, and the portal's own 90 % cap warning e-mail
stays. The budget `pegasus-prod-monthly` is 75 a month on the resource group,
e-mailing the same address at 50, 80 and 100 % actual and 100 % forecast. The
database keeps 7 days of point-in-time restore and the storage accounts keep
deleted blobs for 7 days, both declared in `infra/`. Three delete locks
exist: `pegasus-prod-sql-database-lock`,
`pegasus-prod-transport-storage-lock` and
`pegasus-prod-custody-storage-lock`; a release that deletes a locked
resource deletes the lock by name first.

## Support and incident response

Alex provides first-line application support and receives the security,
availability, failure and cost alerts. Critical incidents are acknowledged at
once while Alex is in the staffed office, and as soon as reasonably possible
outside staffed hours; there is no 24/7 commitment. Emergency production
access is Alex and specifically designated Administrators or Azure operators.
Credentials and grants are not kept here.

## Repository

| Fact | Value |
| --- | --- |
| GitHub | `collisionengineers/pegasus`. Rulesets `dev` 26469537, `main` 26469538 and `release tags` 26469540, all active; the one bypass actor is the repository-admin role, the operator's account. Specification: [runbook](runbook.md#branch-and-tag-protection) |
| GitLab mirror | `gitlab.com/collisionengineers-group/pegasus` (project 88963702) takes every pushed branch and tag from `.github/workflows/mirror.yml`, through a deploy key held as the Actions secret `GITLAB_MIRROR_SSH_KEY`. Its CI and Issues are off; issues and pull requests are not mirrored |
| CI and problem reports | CI runs on GitHub-hosted runners. Problem reports are filed as issues in the GitHub repository |

<a id="page-p95-reading---30-november-2026-read-only-observation"></a>

## Page p95 (latest reading)

Read from `pegasus-prod-appi-252ow37gij` through its workspace
`pegasus-prod-logs-252ow37gij` with this query; `AppRequests` is server time,
sampled. The budgets are in [engineering](engineering.md).

```kusto
AppRequests | where TimeGenerated > ago(7d)
| extend Page = tostring(split(Name, '?')[0])
| summarize Count = count(), P95 = round(percentile(DurationMs, 95)) by Page
```

**1.5.1** runs from 1.5.1's smoke (16:03:22Z, 9 November 2026) to 1.6.0's Web
stop (14:43:18Z, 11 November), the only span that ran the slowness changes.
**Week** is the seven days to 13:00Z on 30 November 2026, on 1.11.0 to 1.12.0.
Each cell gives rows / p50 / p95 in ms.

| Page | 1.5.1 | Week | 9 Nov p95 | 5 Nov p95 | Budget |
| --- | --- | --- | --- | --- | --- |
| `GET /Index` | 55 / 143 / 812 | 38 / 307 / 2,057 | 1,422 | 3,035 | 500 |
| `GET /Mail/Index` | 49 / 49 / 595 | 31 / 113 / 946 | 459 | 990 | 500 |
| `GET /Cases/Index` | 46 / 32 / 563 | 51 / 71 / 811 | 334 | 2,290 | 500 |
| `GET /Cases/Details` | 124 / 131 / 543 | 428 / 156 / 735 | 448 | 1,157 | 500 |
| `POST /Cases/Details` (all handlers) | 102 / 184 / 1,540 | 223 / 307 / 5,541 | 8,901 | 14,211 | 300 |
| `GET /Mail/Message` | 5 / 114 / 1,684 | 2 / 694 / 2,202 | 2,998 | 3,158 | 300 |
| `GET /Search/Index` | 10 / 52 / 737 | 18 / 101 / 1,663 | 822 | 2,139 | 1,000 |

Handlers: the 1.5.1 column is from the unsampled `AppServiceHTTPLogs`
(`TimeTaken`), which is off since 1.6.0; the week is sampled `AppRequests`.

| Handler | 1.5.1 (unsampled) | Week (sampled rows) | 9 Nov p95 | 5 Nov p95 | Budget |
| --- | --- | --- | --- | --- | --- |
| `Save` | 110 / 0.21 s / 0.58 s | 119 / 0.28 s / 0.78 s | 1.0 s | 3.4 s | 0.3 s |
| `GenerateReport` | 6 / 9.1 s / 12.1 s | 11 / 6.7 s / 15.8 s | 11.4 s | 42 s | 3 s |
| `SendReport` | 3 / 2.0 s / 5.5 s | 8 / 1.7 s / 3.7 s | 7.3 s | 22 s | 3 s |

In the week every page and handler above is over its budget. The reading's
per-request statement counts and Query Store comparison are in its history row.

## Release 1.26.0 - 15 December 2026 (deployment live)

Release 1.26.0 deployed `dev` at the merge of #2802: the combined pull requests #2768, #2792 and #2801 (scheduled e-mail sends and their Work Centre tab, the Principal salvage matrix, report names by Case type, one claimant VAT registration choice, the Audatex Additional Costs read, the WhatsApp grouping and Case-link changes, and the fixes they carry) and the WhatsApp skip of a set Pegasus already holds (#2802). Destructive route after sixteen migrations, with provision; the Web was stopped from 22:11Z and served again, smoked, at 22:34Z.

| Observation | Value |
| --- | --- |
| Source | `ce5662ada59bbb25bec94ec20d60a8a9ae873d10`, promoted from `59ebaa4715b6e9b27eb3fe5c71d3275a92ebdc76` after the smoke; `main` and the annotated tag `v1.26.0` read it back |
| Packages | manifest `9E5F33EEECF1B75BFD51A771551AC07764811682812B2EBF1EC86E45A3DA7F9B`; `web.zip` `8CBF68E7F4C23B3A2A7995220A386FEA8A8C02FDE2165BEC42C3F41C53C96079`; `worker.zip` `9EF427DE9557AE4D5BAF69FAAB65C3E35AFFE6AA0A0C22CC4467C4B1C1F4B9A6`; `classifier.zip` `E70A406859DCB6ED378D95DC1A88244C6B89B469894678C6288605645DF34D4B`; `efbundle` `1FAFF28EF9672464D46DC49ACD969570DBE5FDA2861389124B500250CB7D7B33` |
| Candidate CI | dev push run 49646675158 green; every pull request in the range green; nothing was waived. The test instance served the candidate and its Smoke passed |
| Migration | sixteen, from `20261214162713_AddActionHistoryActorIndex` to the head `20261215230000_DocumentVersionSha256Index`. One is non-additive: `20261215210000_UnifyClaimantVatRegistration` rewrites the two stored claimant VAT answers into one, forward only; its three guard counts read 0 on production at 21:37Z and 21:55Z. Restore point 2026-12-15T22:11:49Z before SQL (`earliestRestoreDate` 2026-12-08T22:11:49Z) |
| Deployment | on the operator's approval of 15 December 2026 (*"Approved to start now"*, after *"okay, prep release, use a 10min timer for staff"*); the 10 minute shutdown countdown completed; classifier, Worker and Web stopped and read back at 22:11:27Z; Web OneDeploy `4c0f100e-783b-4da9-a7e7-a77de153bf88` to the stopped site; `azd provision --no-state` succeeded in 108 s; Worker `458589b9-51fc-4739-8c45-a1a13fbd3f80`; classifier `59654b8c-7b54-4817-afb6-363ba1bfa996` |
| Resume | the first run's smoke refused at 22:28Z: the newest Inbox poll was 17 minutes old, because the migrations (an index build on the action history among them) kept the estate stopped past the smoke's 15 minute limit and the Worker's five-minute poll had not yet run. The Worker's timers were read running, the 22:30Z poll completed, and the same approved line resumed |
| Smoke | passed at 22:34:36Z; the maintenance schedule was cleared at 22:34:36Z |
| Focused check | `/diagnostics/version` read 1.26.0 at the SHA; the claimant VAT answers read only true or false; both new indexes exist. Alerts: `pegasus-prod-web-http5xx` fired at 22:16Z on the stopped site and resolved; the application exceptions alert fired at 22:34Z on one SQL timeout in `StagedArtifactReconciliationFunction` at 22:26Z, on the cold database. No exception from 22:30Z to 00:30Z on 16 December, and the only failed requests were five the browser cancelled (499) |
| Evidence | `artifacts/releases/release-1.26.0-ce5662ad` on `cemattypc-1`; Query Store before the release in `artifacts/performance/query-store-before-1.26.0-20261215T2155Z.json` |
| Owed | Rows on #2668: the Query Store reading after a day, and the checks of the pull requests this release carries |

## Retained evidence and recovery basis

Releases before 39 are in the
[baseline operations record](https://github.com/collisionengineers/pegasus/blob/af1625fae8ac8018054c95e988907f6c44fa4639/docs/operations.md)
(failed attempts, hashes, rollout limits, rollback artifacts, old cost
observations); Release 39 onward is one row each in
[operations history](operations-history.md). Each release's artifacts are
kept at `artifacts/releases/release-<version>-<sha8>` on the release
workstation, and from 1.0.0 every released SHA carries `v<version>`. Choose
recovery from the exact release's evidence: a later source fix does not imply
a deployed repair or rollback compatibility. The production point-in-time
recovery drill has not run. A new observation records the UTC time,
environment, artifact or revision, migration, observed activation and the
checks actually performed.

## Owed

| Issue | What is owed |
| --- | --- |
| [#2668](https://github.com/collisionengineers/pegasus/issues/2668) | Every check owed after a release or a merge, one row each, ticked when made |
| [#2669](https://github.com/collisionengineers/pegasus/issues/2669) | Every open question for the operator, one row each |
| [#1732](https://github.com/collisionengineers/pegasus/issues/1732) | The production recovery drill, run once |
