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
| Release | `8.0.0`, tag `v8.0.0`, source `cf712c1efc9a7986f3db509046702267ff7924c4`, which `main` holds |
| Migration head | `20261204040000_HistoryCheckPreviousTotalLoss` |
| Estate | Live Cases, not a disposable estate: a wipe or a destructive migration destroys real work |
| Azure target | Listed in the [release skill](../.agents/skills/pegasus-release/SKILL.md). The Web runs on one Linux B2 instance with Always On and the `/health/warm` start-up ping: the operator's chosen warm settings, not a minimum |
| Secrets | The Web and the Worker resolve them server-side through app-setting Key Vault references, each with its own managed identity |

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

## Mail

| Fact | Value |
| --- | --- |
| Production identities | The Worker identity `pegasus-prod-worker-id-252ow37gij` holds `Application Mail.Read` and `Mail.ReadWrite`, and the Web identity those two and `Mail.Send`, on the Exchange scope `Pegasus Production Instructions Mailbox`: instructions@, desk@, engineers@ and info@ |
| digital@ | Neither production identity can read it. It is the Brego account's mailbox, so Brego's sign-in e-mail is read only on the test instance until the operator approves that Exchange change |
| Approved on production | instructions@ is the intake, with the staff-forward route; desk@, engineers@ and info@ are ticked for Sending only, so only their Sent Items are retained (read back after Release 8.0.0) |

<a id="approved-box-integration-test-target"></a>
<a id="approved-box-custody-root"></a>

## Box roots

| Folder | Use |
| --- | --- |
| `405543781910` ("pegasus") | Production custody root. Case folders are created only beneath it, and both production hosts carry it |
| `3220448509` | Old-system case folders: a folder-name search only, by production's Web and the test instance |
| `392761581105` | The only eligible controlled integration-test boundary, confined to an approved disposable test subtree |
| `425169015650` | Local-test custody root for a hosted `DevelopmentOffline` run with `Features:LiveBoxCustody`; its holding folder is a child the operator creates |

The Box user `digital@collisionengineers.co.uk` owns the roots, with an
unlimited allowance. Production authenticates with the `box-config-json` JWT
configuration and the `box-client-secret` Key Vault secret; the Box SDK
refreshes short-lived tokens at runtime, and a static access token is never a
setting. No folder here is standing write authority. Every custody write stays
beneath the configured root; what custody writes is in
[documents](product/documents.md).

## Monitoring and alerts

All seven rules page the action group `pegasus-prod-operations`, which has one
e-mail receiver, the release input `PEGASUS_ALERT_EMAIL`
(`infra/modules/platform.bicep`).

| Rule | Severity | Fires when | Auto-resolves |
| --- | --- | --- | --- |
| `pegasus-prod-web-http5xx` | 1 | The Web App returns more than one HTTP 5xx in five minutes | Yes |
| `pegasus-prod-web-readiness` | 1 | Three or more failed `/health/ready` probes in 15 minutes | Yes |
| `pegasus-prod-stale-inbox` | 1 | Three or more failed `PendingWorkRecoveryFunction` runs in 15 minutes | Yes |
| `pegasus-prod-application-exceptions` | 2 | Every 15 minutes over 30: a correlated Web or Worker exception on a failed operation, one exception signature on three or more operations, or an uncorrelated signature in three or more minutes | Yes |
| `pegasus-prod-matching-failures` | 2 | Three or more image or Triage pairing step failures in 15 minutes | Yes |
| `pegasus-prod-chasing-failures` | 2 | One or more due-work sweep failures, or sweeps over their 60-second budget, in an hour | Yes |
| `pegasus-prod-telemetry-daily-cap` | 3 | Billable ingestion since 00:00Z reaches 80 % of the 0.5 GB daily cap (`telemetryDailyCapGb`, set on the component and the workspace) | No |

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

**2.4.1** runs from 2.4.1's smoke (16:03:22Z, 9 November 2026) to 3.0.0's Web
stop (14:43:18Z, 11 November), the only span that ran the slowness changes.
**Week** is the seven days to 13:00Z on 30 November 2026, on 5.3.0 to 5.4.0.
Each cell gives rows / p50 / p95 in ms.

| Page | 2.4.1 | Week | 9 Nov p95 | 5 Nov p95 | Budget |
| --- | --- | --- | --- | --- | --- |
| `GET /Index` | 55 / 143 / 812 | 38 / 307 / 2,057 | 1,422 | 3,035 | 500 |
| `GET /Mail/Index` | 49 / 49 / 595 | 31 / 113 / 946 | 459 | 990 | 500 |
| `GET /Cases/Index` | 46 / 32 / 563 | 51 / 71 / 811 | 334 | 2,290 | 500 |
| `GET /Cases/Details` | 124 / 131 / 543 | 428 / 156 / 735 | 448 | 1,157 | 500 |
| `POST /Cases/Details` (all handlers) | 102 / 184 / 1,540 | 223 / 307 / 5,541 | 8,901 | 14,211 | 300 |
| `GET /Mail/Message` | 5 / 114 / 1,684 | 2 / 694 / 2,202 | 2,998 | 3,158 | 300 |
| `GET /Search/Index` | 10 / 52 / 737 | 18 / 101 / 1,663 | 822 | 2,139 | 1,000 |

Handlers: the 2.4.1 column is from the unsampled `AppServiceHTTPLogs`
(`TimeTaken`), which is off since 3.0.0; the week is sampled `AppRequests`.

| Handler | 2.4.1 (unsampled) | Week (sampled rows) | 9 Nov p95 | 5 Nov p95 | Budget |
| --- | --- | --- | --- | --- | --- |
| `Save` | 110 / 0.21 s / 0.58 s | 119 / 0.28 s / 0.78 s | 1.0 s | 3.4 s | 0.3 s |
| `GenerateReport` | 6 / 9.1 s / 12.1 s | 11 / 6.7 s / 15.8 s | 11.4 s | 42 s | 3 s |
| `SendReport` | 3 / 2.0 s / 5.5 s | 8 / 1.7 s / 3.7 s | 7.3 s | 22 s | 3 s |

In the week every page and handler above is over its budget. The reading's
per-request statement counts and Query Store comparison are in its history row.

## Release 11.0.0 - 7 December 2026 (deployment live)

Release 11.0.0 deployed `dev` at the merge of #2488. The range is three pull requests on `dev`'s own line (51 commits since `v10.0.0`): reading PCH's third-party total-loss original reports and typing every PCH inspection request as Inspection + Audit (#2484); Create audit on a standalone Audit Case with the `ap.` reference, its Case list rows, fees, Box folder and sending rule (#2485); and PCH's Create audit Next action at the same moment as Inspection + Audit (#2488). Destructive route, approved by the operator ("release approved"; window: "Now"); the Web was down from its containment at 19:31:43Z to its start at 19:34:44Z.

| Observation | Value |
| --- | --- |
| Source | `050ec01f987ec446b779e8a62ba888ae633cf6c0`, promoted from `1762df6032bd1a383578f6230a69d07380a165c9` after the smoke; `main` and the annotated tag `v11.0.0` read it back |
| Packages | manifest `D8C341C7E7860CFB486DF4D03AA9CFFC466F155882EE750AF1A0FF9EB83780F0`; `web.zip` `6463293BFCB2D46FA86EAC3474F5309648FAF527BB0DF7DE34E1D4286784D650`; `worker.zip` `C7A6D13B5E42EC770C320BCE24FB71AEA758B86C20A6B7498AF661840662173B`; `classifier.zip` `D40CD00D88311EF9BF4F7F01DF6EF5414E62D2E50E1BB08F7D25B131FB164436`; `efbundle` `1D985788150A1300B7744DF2008615AA832847B2525F05475AA5033ADC656F42` |
| Candidate CI | dev push run 47896059159 green; the preflight listed #2484, #2485 and #2488, each green; nothing was waived. The preflight proposed 10.1.0; the two non-additive migrations made it MAJOR |
| Containment and restore | classifier, Worker and Web stopped and read back at 19:31:43Z; restore point 2026-12-07T19:32:03Z before SQL (earliestRestoreDate 2026-11-30T19:32:03Z) |
| Migration | head `20261207140000_RemoveCaseReportFaoTheCourt` to `20261207160000_PchSendingRuleIncludesApPrefix`, two migrations, both non-additive: `AllowStandaloneAuditWorkReference` drops and re-adds `CK_Cases_AuditReference` with an `ap.` arm for a standalone Audit; `PchSendingRuleIncludesApPrefix` rewrites PCH's `RefPrefix` condition `["a"]` to `["a","ap"]`. Read before: PCH held the exact condition, and the 62 Cases with an Audit reference all met the widened constraint. Read back: both |
| Deployment | Web OneDeploy `67212d07-97ac-4956-a11e-a5c6909568a5`; Worker `9ddbcca6-579e-4414-8a9e-3dec140db138`; classifier `5dde39c3-aaf9-4f2c-b318-bad022b63042`, `Running`; `azd provision --no-state` 94 s |
| Smoke | passed at 19:39:02Z; `/diagnostics/version` reads `11.0.0` at the SHA. The test instance served the candidate. Every Key Vault reference on the three apps resolved; the Inbox polled at 19:30:00Z. No changed journey was walked on production |
| Evidence | `artifacts/releases/release-11.0.0-050ec01f` on `cemattypc-1`; Query Store before window `artifacts/performance/query-store-11.0.0-before-20261207T1928Z.tsv` (7 December 13:30Z to 19:28Z) |
| Owed | the Query Store after window, and Mark as original report on a.PCH26221-p, a.PCH26233-p, a.PCH26245-p, a.PCH26249-p and a.PCH26250-p (#2489) |

## Release 10.0.0 - 7 December 2026 (deployment live)

Written on 7 December 2026 after the fact, from the run's retained record, logs and the activity log. Release 10.0.0 deployed `dev` at the merge of #2465. The range is three pull requests on `dev`'s own line (17 commits since `v9.0.0`): the Occurrence key overflow that failed standalone Audits in production since 9.0.0 (#2472, issue #2471); a Principal's report addressee on the "Report sending" tab, with the Case FAO switch removed (#2470); and the market research Manual / AI switch (#2465). Destructive route; the operator approved in advance ("proceed to deploy when ready, full auth granted"; window: when ready), not in the one message naming the values. The Web was down from its containment at 13:12:59Z to its start at 13:16:02Z.

| Observation | Value |
| --- | --- |
| Source | `1762df6032bd1a383578f6230a69d07380a165c9`, promoted from `d49fcfc8b1727f66e052e56e9c7c3a183ff2f6d0` after the smoke; `main` and the annotated tag `v10.0.0` read it back |
| Packages | manifest `21F6FFAA54E29CFBC7E0640E54E2D31CEEFDA3B480DDB52969716433F8DA9447`; `web.zip` `66EEA7FF6E0E46042E70BC33C3C81C72BFD9F388080A51DCBE4B5CF8D6D9DF5D`; `worker.zip` `BF73044B84EC619EB554EF3E7A3CE6516A8F6D4AF16178D0A3CCD20E33FC76CC`; `classifier.zip` `535E0C5228C79837D18E0435A58BD91F317029EE743B468AFA0EA624A0A12BBD`; `efbundle` `A9BAD229F7AF5480611D0A1DCE8129C54DD676313340CA947C14A8557DFBEF0A` |
| Candidate CI | dev push run 47824223183 green; the preflight listed #2465, #2470 and #2472, each green; nothing was waived. The preflight proposed 9.1.0; the non-additive migration made it MAJOR |
| Containment and restore | classifier, Worker and Web stopped and read back at 13:12:59Z; restore point 2026-12-07T13:13:44Z before SQL (earliestRestoreDate 2026-11-30T13:13:44Z) |
| Migration | head `20261207010000_AllowWorkerReadMileageHistory` to `20261207140000_RemoveCaseReportFaoTheCourt`, three migrations; non-additive: `RemoveCaseReportFaoTheCourt` deletes every `report.fao_the_court` row from `CaseAssessmentFields`, and `TypedMarketResearchSource` runs raw SQL |
| Deployment | Web OneDeploy `55939d95-7ba5-4ba8-b719-7a87392065ac`; Worker `52231bf0-a324-4920-802f-889c492abb63`; classifier `4cf2e08b-2a10-4acb-b15d-12f0c5bd4cc3`, `Running`; `azd provision --no-state` 80 s |
| Smoke | passed at 13:20:35Z. The test instance served the candidate. No changed journey was walked on production |
| Evidence | `artifacts/releases/release-10.0.0-1762df60` on `cemattypc-1`; Query Store before window `artifacts/performance/query-store-10.0.0-before-20261207T1310Z.tsv`; no after window was taken |
| Owed | the five standalone Audits that failed under #2471 between 9.0.0 and 10.0.0 are retried only on the operator's word (#2471) |

## Release 9.0.0 - 7 December 2026 (deployment live)

Written on 7 December 2026 after the fact, from the run's retained record, logs and the activity log. Release 9.0.0 deployed `dev` at the merge of #2454. The range is two combined pull requests on `dev`'s own line (274 commits since `v8.0.0`): exact Graph item ids, the Principal-filtered Inbox search and the Release 8.0.0 record (#2446, from #2443, #2404 and #2418); and the mileage ladder, its check, the reader (off), valuations and the ledger consolidation (#2454, from #2447, #2449 to #2453 and #2460). Destructive route, run under the operator's overnight orders ("Once you're satisfied we aren't regressing, you proceed with the deployment"), after a read-only replay of the mileage changes against production and the test instance found no regression. The Web was down from its containment at 04:01:56Z to its start at 04:05:08Z.

| Observation | Value |
| --- | --- |
| Source | `d49fcfc8b1727f66e052e56e9c7c3a183ff2f6d0`, promoted from `cf712c1efc9a7986f3db509046702267ff7924c4` after the smoke; `main` and the annotated tag `v9.0.0` read it back |
| Packages | manifest `72EBAC737E9EB5CAA2AF6CA6D281A21F0C1D1F9D82604393C08394A1C555A99F`; `web.zip` `6D9EB02BB8B5B252A290EAD0499B475520B093673E66782B3032732158D3A2CC`; `worker.zip` `2348906ACAB4A87A37966B9A8827C5E4B4790976DC60C393D9F1622BE2C86692`; `classifier.zip` `A64CAA4E6EB34036F7D424C4AC43073F7555D827CE67AD072BD2EF0F3116165A`; `efbundle` `73F5BD0554F9A051130409411A8E55EF25DDC2F938558C30228F6A7B20F8628A` |
| Candidate CI | dev push run 47744607937 green; the preflight listed #2446 and #2454, each green; nothing was waived. The preflight proposed 8.1.0; the non-additive migrations made it MAJOR |
| Containment and restore | classifier, Worker and Web stopped and read back at 04:01:56Z; restore point 2026-12-07T04:02:13Z before SQL (earliestRestoreDate 2026-11-30T04:02:13Z) |
| Migration | head `20261204040000_HistoryCheckPreviousTotalLoss` to `20261207010000_AllowWorkerReadMileageHistory`, seven migrations; non-additive: `ExactGraphItemIdentities` alters four columns and swaps three indexes, `DashboardMileageReadings` drops a table, and three run raw SQL |
| Deployment | Web OneDeploy `82387ee2-ca0c-47c1-915d-05e699b46fee`; Worker `f054cd70-f632-476e-a2bf-3504c5bcbea3`; classifier `6d196fd9-0500-4bdc-ac21-e4042e4cfb50`, `Running`; `azd provision --no-state` 111 s |
| Smoke | the first run's smoke failed at 04:09:23Z ("The newest inbound poll completed 1953 minutes ago"); the same approved line run again passed at 04:13:48Z, after the Inbox polled at 04:10:02Z. The test instance served the candidate |
| Evidence | `artifacts/releases/release-9.0.0-d49fcfc8` on `cemattypc-1`, with both runs' logs in `artifacts/releases/logs/`; Query Store before window `artifacts/performance/query-store-9.0.0-before-20261207T0400Z.tsv`; no after window was taken |
| Owed | standalone Audits failed in production from this release until 10.0.0 (#2471) |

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
| [#2417](https://github.com/collisionengineers/pegasus/issues/2417) | The cause of the rise in statement time that Release 8.0.0's Query Store after window shows |
| [#2382](https://github.com/collisionengineers/pegasus/issues/2382) | WhatsApp switched over to production, when the operator says |
| [#1846](https://github.com/collisionengineers/pegasus/issues/1846) | A second alert recipient outside Exchange: `PEGASUS_ALERT_EMAIL_SECOND` is unset |
| [#1732](https://github.com/collisionengineers/pegasus/issues/1732) | The production recovery drill, run once |
| [#2177](https://github.com/collisionengineers/pegasus/issues/2177) | The 14 integration login secrets retired from Key Vault, their `*_SECRET_URI` keys unset in the azd environment, and `authentication-ring/brego-session.json` deleted |
| [#2163](https://github.com/collisionengineers/pegasus/issues/2163) | The four old `experian-*` Key Vault secrets retired |
