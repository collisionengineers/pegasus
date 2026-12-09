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
| Release | `1.15.0`, tag `v1.15.0`, source `cf712c1efc9a7986f3db509046702267ff7924c4`, which `main` holds |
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

## Release 1.20.0 - 9 December 2026 (deployment live)

Release 1.20.0 deployed `dev` at the merge of #2576: 43 pull requests since `v1.19.0`, 26 of them on `dev`'s own line, among them WhatsApp intake, viewer, suggested links, classifier and reader health (#2522, #2527, #2529, #2530, #2531, #2545, #2562), Desktop Assessment as a report wording tick (#2561), a second Audit report's own name (#2569), the Audatex invoice-form print (#2566), the Glass's waiting state and reader fixes (#2563, #2568, #2570, #2571), the classifier's existing-job check (#2564) and the Automation MCP's filing and scanned pages (#2572, #2575). Normal route after five additive migrations, with provision; the restart was the only outage. Approved by the operator: "You have authority now for the deploy. I grant it once you okay the dev -> main PR and deem that it passes review"; the review and its sign-offs are on #2586. Production has no WhatsApp reader, token or rows; its Worker's WhatsApp ticks run and find nothing.

| Observation | Value |
| --- | --- |
| Source | `f1f9e5a98764892aafd474aa5530f9a34367d546`, promoted from `2ebe88cca1eab5a048fbb98ca8fba6484db32558` after the smoke; `main` and the annotated tag `v1.20.0` read it back |
| Packages | manifest `048B3C738033CD38A34ADD0567B80B4CDA11256CACF3AB692EE434723201E63B`; `web.zip` `E9C30DC647C926110ACB028D393103B29926790533CD25BDD3E7B0CB3CD35088`; `worker.zip` `80F5017E6483956A03D03967C0F17679DD1AE3B69EED3A7472CC91344B6B1FD8`; `classifier.zip` `53FE992383E9A782B2D4AEFD882E7EBEEE41FACED7924EB476ED1CA7F42FA0AD`; `efbundle` `E4CFEB106803DBF6256800AC51DEE26840555FB10F89A7A99E49BFCD38557A91` |
| Candidate CI | dev push run 48194239784 green; the preflight listed 26 pull requests, each green; nothing was waived. The preflight proposed 1.20.0 (MINOR: a migration); the test instance served the candidate and its Smoke passed |
| Migration | head `20261207223000_AllowWorkerDiscardSupersededUploadGroups` to `20261208140000_SecondAuditReportNames`, five additive migrations: `AddWhatsAppReaderObservations`, `WhatsAppBurstClaims`, `AddClassifierRunSource` (a required column, default `mail`), `WhatsAppReaderStoreEvidence` and `SecondAuditReportNames` (two nullable columns); restore point 2026-12-09T00:30:05Z before SQL (earliestRestoreDate 2026-12-02T00:30:05Z). Rollback boundary: a Glass's session stored in the new state `AwaitingGlass` cannot be read by the 1.19.0 Web package, so count such sessions before any rollback of Web, and settle them or roll forward |
| Deployment | a 2 minute shutdown countdown completed, the first release to show it; `azd provision` succeeded in 116 s, moving `Box__HoldingFolderId` from `415928884118`, which Box answers 404 for, to `445395263790` on Web and Worker (the operator on #2539: "use 445395263790"), and both read it back; Web OneDeploy `fd128fe8-d23d-4a0f-97d7-ae79fe48feac`, package bytes equal to the approved `web.zip`; Worker `09bf86ba-0461-4355-8abe-db27ec30e57e`; classifier `debe81bf-5d12-4b3c-9885-3580d8b5980e`, `Running` |
| Smoke | passed at 00:39:53Z; `/diagnostics/version` reads `1.20.0` at the SHA. Key Vault references resolved: Web 5, Worker 7, classifier 2; the Inbox polled at 00:35:00Z. By 00:34Z the Worker's grouped-image sweep had held five upload groups of 7 and 8 December (45 images) in the new holding folder, after failing on them at every pass before, and their custody reads confirmed. No changed journey was walked on production |
| Evidence | `artifacts/releases/release-1.20.0-f1f9e5a9` on `cemattypc-1`; Query Store before window `artifacts/performance/query-store-before-1.20.0-20261209T0019Z.tsv` (24 hours to 00:19Z) |
| Owed | the Query Store after window (#2588); the `desk@` Sent poll still fails as it did on 1.19.0 (#2481, fix in review); the receipts stranded while the holding folder was missing (#2539) |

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
| [#2511](https://github.com/collisionengineers/pegasus/issues/2511) | Release 1.19.0's Query Store after window and its comparison |
| [#2588](https://github.com/collisionengineers/pegasus/issues/2588) | Release 1.20.0's Query Store after window and its comparison |
| [#2481](https://github.com/collisionengineers/pegasus/issues/2481) | The `desk@` Sent poll, failing since 5 December 2026 on a replayed evidence row: its fix released as a PATCH and both mailboxes' cursors seen to advance |
| [#2539](https://github.com/collisionengineers/pegasus/issues/2539) | The intake stranded while the holding folder was missing: every receipt's files seen held or filed |
| [#2382](https://github.com/collisionengineers/pegasus/issues/2382) | WhatsApp switched over to production, when the operator says |
| [#1846](https://github.com/collisionengineers/pegasus/issues/1846) | A second alert recipient outside Exchange: `PEGASUS_ALERT_EMAIL_SECOND` is unset |
| [#1732](https://github.com/collisionengineers/pegasus/issues/1732) | The production recovery drill, run once |
| [#2177](https://github.com/collisionengineers/pegasus/issues/2177) | The 14 integration login secrets retired from Key Vault, their `*_SECRET_URI` keys unset in the azd environment, and `authentication-ring/brego-session.json` deleted |
| [#2163](https://github.com/collisionengineers/pegasus/issues/2163) | The four old `experian-*` Key Vault secrets retired |
