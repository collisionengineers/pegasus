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
| Release | `1.30.0`, tag `v1.30.0`, source `d3f2e502afa7c1a6fabb580b696c416365cee845`, which `main` holds |
| Migration head | `20261218155912_AddCaseQueryCategories` |
| WhatsApp | On since release 1.25.0 (15 December 2026). Readers `cealex_may25` on `CEALEX-MAY25` and `ce_lisa_oct2025` on `CE-LISA-OCT2025` (and `ce_ben`, below), each PC's `PegasusWhatsAppSyncProduction` task, posting since 08:25Z and 08:28Z on 15 December 2026; their tokens are the Key Vault secrets `whatsapp-reader-cealex-may25-token` and `whatsapp-reader-ce-lisa-oct2025-token`. The `pegasus-prod` azd environment holds `PEGASUS_WHATSAPP_READERS` and `PEGASUS_WHATSAPP_OWN_NUMBERS` (two numbers, the test instance's). **Automatic image intake** was unticked at the release (operator, 15 December 2026: *"unticked."*) and ticked by the operator afterwards (*"yes it is ticked"*; read on at 09:05Z, with no chat linked to a contact and none switched on, so nothing filed yet). On 15 and 16 December 2026 the 146 chat links suggested by a phone number match were confirmed in one run through the application's own link decision, under the operator's account (operator: *"I want to enable all the contacts that match by phone number"*, then *"One-off run by the lead"* and *"Approve, start tonight"* for the exact list): 157 links read Confirmed afterwards, and the one chat where two contacts share a number is left for the operator. A third reader, `ce_ben` on the office PC `PGUSER` (ce-ben, on the office network, not on Tailscale), is live since release 1.27.0: its Key Vault secret `whatsapp-reader-ce-ben-token` and the Web identity's grant at that secret exist since 23:51Z on 15 December 2026, the release's provision set its token setting, and its `PegasusWhatsAppSyncProduction` task started at 22:36:36Z on 16 December 2026 (operator: *"ensure ce-ben is getting enabled on this release with readers"*) |
| Estate | Live Cases, not a disposable estate: a wipe or a destructive migration destroys real work |
| Azure target | Listed in the [release skill](../.agents/skills/pegasus-release/SKILL.md). The Web runs on one Linux B2 instance with Always On and the `/health/warm` start-up ping: the operator's chosen warm settings, not a minimum |
| Secrets | The Web and the Worker resolve them server-side through app-setting Key Vault references, each with its own managed identity |
| Database | Azure SQL Standard S1 (20 DTU) in UK South, raised from S0 (10 DTU) at 12:52Z on 18 December 2026, during Release 1.29.0. Two settings are on since 13:35Z on 11 December 2026: statistics refresh in the background (`AUTO_UPDATE_STATISTICS_ASYNC`), and identical statements arriving together share one plan build (`OPTIMIZED_SP_EXECUTESQL`). Neither is declared in `infra/`, so a rebuilt or restored-into-new database needs them set again |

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

## Release 1.30.0 - 19 December 2026 (deployment live)

Release 1.30.0 deployed `dev` at the merge of #2880: every query carries a category (TPI Query, Client Query or Miscellaneous) and the Queries section shows the message that raised it (#2879, issue #2877), the CAP card carries a visible note when it values a month other than the incident month (#2876, #2880), and the seasonal Pegasus mark (#2878). Normal route after an additive migration; no provision; one Web restart, with no shutdown notice.

| Observation | Value |
| --- | --- |
| Source | `d3f2e502afa7c1a6fabb580b696c416365cee845`, promoted from `6d47aa0e7ee76f594ef44ed3c3da5cd5e1215842` after the smoke; `main` and the annotated tag `v1.30.0` read it back |
| Packages | manifest `75727E15A0C43E42E75FC71E42B1E74292870EA8ACF9C36A73250F1D0A542F61`; `web.zip` `7284884672731A45AC05C8CC4DC67A7773B331C61E2C76CD20EA17CAB1444787`; `worker.zip` `6E1C3AF4EF77A8E18CEE374CA6F0DA4EEBE5433818516085D62CAD2E52C34469`; `classifier.zip` `B4DAB26FA44BE93773A8EF7B11A88BB2A8CB4F178646A6DEA6E3EF5AFA7AC34A`; `efbundle` `990C9BCB5C37D73E359EADEF1EB6AC4E785B8DF90684B8E74401E55357F1CB4B` |
| Candidate CI | dev push run 50467820539 green; #2874, #2876, #2879 and #2880 green. #2878 was merged with `[skip ci]` on the operator's word and reports no check; GitHub can run none on a merged pull request whose commit carries the marker. On the operator's word (*"aight do a ci run then lol"*, then *"approved, accept 2881"*) #2881 ran CI on the tree of #2878's merge commit (run 50481371945, 14 checks green, closed unmerged), and the run used a copy of `Invoke-Release.ps1` changed only to judge #2878 by that run. The test instance served the candidate |
| Migration | additive: `20261218155912_AddCaseQueryCategories` (four columns, their back-fill, two check constraints); head read back. Restore point 2026-12-19T11:53:27Z (`earliestRestoreDate` 2026-12-12T11:53:27Z). All 30 production queries read back Miscellaneous; none of the 929 classification decisions opened a query, so none changed |
| Deployment | on the operator's message of 19 December 2026 (*"approved, accept 2881, skip countdown, release when green"*), after the approval request named the SHA and the manifest hash. Shutdown notice explicitly skipped. Web OneDeploy `cbb7438f-416c-4b8f-a0af-6d58a297beae` started 11:54:12Z and the site was up 93 s later; Worker `640fda29-266c-4b10-b989-46c712fd4dae`; classifier `b62d1fc0-02ad-4206-9448-a5e6eff66fc0` |
| Smoke | passed at 11:59:54Z |
| Focused check | at 12:00Z and again at 12:31Z: `/diagnostics/version` read 1.30.0 at the SHA; no exception, no warning or error line and no alert fired since the release; the only failed requests were 18 `GET /health/warm` 503s from 11:55:10Z to 11:55:28Z while the site warmed; each Worker timer ran 34 or 35 times and the classifier 35 times with none failed. No Case page was opened in production in that half hour (a Saturday), and the changed pages were not walked in a browser on production |
| Evidence | `artifacts/releases/release-1.30.0-d3f2e502` and `artifacts/performance/query-store-range-before-1.30.0-20261219T1114Z.tsv` on `cemattypc-1` |
| Owed | the Query Store after window, as a row on #2668 |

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
