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
| Release | `1.32.0`, tag `v1.32.0`, source `6b3b50c4305c6bc7dc4850f57787abfa9ef1f11b`, which `main` holds |
| Migration head | `20261223162616_AddPrincipalApiCalls` |
| WhatsApp | On since release 1.25.0 (15 December 2026). Readers `cealex_may25` on `CEALEX-MAY25` and `ce_lisa_oct2025` on `CE-LISA-OCT2025` (and `ce_ben`, below), each PC's `PegasusWhatsAppSyncProduction` task, posting since 08:25Z and 08:28Z on 15 December 2026; their tokens are the Key Vault secrets `whatsapp-reader-cealex-may25-token` and `whatsapp-reader-ce-lisa-oct2025-token`. The `pegasus-prod` azd environment holds `PEGASUS_WHATSAPP_READERS` and `PEGASUS_WHATSAPP_OWN_NUMBERS` (two numbers, the test instance's). **Automatic image intake** was unticked at the release (operator, 15 December 2026: *"unticked."*) and ticked by the operator afterwards (*"yes it is ticked"*; read on at 09:05Z, with no chat linked to a contact and none switched on, so nothing filed yet). On 15 and 16 December 2026 the 146 chat links suggested by a phone number match were confirmed in one run through the application's own link decision, under the operator's account (operator: *"I want to enable all the contacts that match by phone number"*, then *"One-off run by the lead"* and *"Approve, start tonight"* for the exact list): 157 links read Confirmed afterwards, and the one chat where two contacts share a number is left for the operator. A third reader, `ce_ben` on the office PC `PGUSER` (ce-ben, on the office network, not on Tailscale), is live since release 1.27.0: its Key Vault secret `whatsapp-reader-ce-ben-token` and the Web identity's grant at that secret exist since 23:51Z on 15 December 2026, the release's provision set its token setting, and its `PegasusWhatsAppSyncProduction` task started at 22:36:36Z on 16 December 2026 (operator: *"ensure ce-ben is getting enabled on this release with readers"*) |
| Estate | Live Cases, not a disposable estate: a wipe or a destructive migration destroys real work |
| Azure target | Listed in the [release skill](../.agents/skills/pegasus-release/SKILL.md). The Web runs on one Linux B2 instance with Always On and the `/health/warm` start-up ping: the operator's chosen warm settings, not a minimum |
| Secrets | The Web and the Worker resolve them server-side through app-setting Key Vault references, each with its own managed identity. Since release 1.31.0 the Web identity also reads the DVLA and DVSA secrets (`dvla-api-key`, `dvsa-client-id`, `dvsa-client-secret`, `dvsa-api-key`), which the Worker alone read before |
| Database | Azure SQL Standard S1 (20 DTU) in UK South, raised from S0 (10 DTU) at 12:52Z on 18 December 2026, during Release 1.29.0. Two settings are on since 13:35Z on 11 December 2026: statistics refresh in the background (`AUTO_UPDATE_STATISTICS_ASYNC`), and identical statements arriving together share one plan build (`OPTIMIZED_SP_EXECUTESQL`). Query Store may hold 500 MB, raised from 100 MB at 13:43Z on 23 December 2026. None of the three is declared in `infra/`, so a rebuilt or restored-into-new database needs them set again |

## Hosted test instance

| Fact | Value |
| --- | --- |
| Host | The operator's WSL machine `cemattypc-1`, the Tailscale node that owns `cemattypc-1.tail432b53.ts.net`. `scripts/PegasusPlatform.ps1` holds the origin, and the lifecycle and the production copy refuse any other machine |
| Run | `83ec377dd6f249d59c2e8ae8e96459c3`, Web port 7139, from the host's primary clone. It serves `dev`'s tip unless the operator names a branch or pull request |
| Origin | `https://cemattypc-1.tail432b53.ts.net/`, Funnelled whole on 443, behind password sign-in |
| Funnel on 8443 | `/hooks/microsoft-graph/mail`, and `/c`, `/s` and `/capture` while photo capture is on there. It is on, and `PhotoCapture__PublicOrigin` is the 8443 origin |
| Opt-ins on | Live DVLA/DVSA, Box custody, Glass's, the Glass's, Cazana and Brego guide valuations, Experian, Graph mail, OCR, the Principal API, password sign-in, photo capture, and the Automation MCP with development keys, its own client secret, the claude.ai connector redirect and the Pegasus Desktop loopback redirect; and the live classifier's runs on the Mail classifier page |
| Box | Custody under the local-test root `425169015650`; only a read-only search (folder names, and the names and text of what is filed in them) under the old-system folder `3220448509` |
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
| Approved on production | desk@, engineers@, info@ and instructions@ are each ticked for Receiving and Sending (read back on 27 December 2026). desk@, engineers@ and info@ have retained Inbox mail since 23 December 2026 |

<a id="approved-box-integration-test-target"></a>
<a id="approved-box-custody-root"></a>

## Box roots

| Folder | Use |
| --- | --- |
| `405543781910` ("pegasus") | Production custody root. Case folders are created only beneath it, and both production hosts carry it |
| `3220448509` | Old-system case folders: only a read-only search (folder names, and the names and text of what is filed in them), by production's Web and the test instance |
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
and Service health. Provisioning the rule requires a provisioning release.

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
**Week** is the seven days to 17:00Z on 30 December 2026, on 1.31.0 to 1.32.0.
**30 Nov** is the seven days to 13:00Z on 30 November 2026, on 1.11.0 to 1.12.0.
Each cell gives rows / p50 / p95 in ms.

| Page | 1.5.1 | Week | 30 Nov | 9 Nov p95 | 5 Nov p95 | Budget |
| --- | --- | --- | --- | --- | --- | --- |
| `GET /Index` | 55 / 143 / 812 | 135 / 344 / 1,086 | 38 / 307 / 2,057 | 1,422 | 3,035 | 500 |
| `GET /Mail/Index` | 49 / 49 / 595 | 189 / 123 / 931 | 31 / 113 / 946 | 459 | 990 | 500 |
| `GET /Cases/Index` | 46 / 32 / 563 | 489 / 51 / 341 | 51 / 71 / 811 | 334 | 2,290 | 500 |
| `GET /Cases/Details` | 124 / 131 / 543 | 1,929 / 124 / 622 | 428 / 156 / 735 | 448 | 1,157 | 500 |
| `POST /Cases/Details` (all handlers) | 102 / 184 / 1,540 | 689 / 305 / 2,762 | 223 / 307 / 5,541 | 8,901 | 14,211 | 300 |
| `GET /Mail/Message` | 5 / 114 / 1,684 | 43 / 197 / 898 | 2 / 694 / 2,202 | 2,998 | 3,158 | 300 |
| `GET /Search/Index` | 10 / 52 / 737 | 92 / 73 / 570 | 18 / 101 / 1,663 | 822 | 2,139 | 1,000 |

Handlers: the 1.5.1 column is from the unsampled `AppServiceHTTPLogs`
(`TimeTaken`), which is off since 1.6.0; the weeks are sampled `AppRequests`.

| Handler | 1.5.1 (unsampled) | Week (sampled rows) | 30 Nov (sampled rows) | 9 Nov p95 | 5 Nov p95 | Budget |
| --- | --- | --- | --- | --- | --- | --- |
| `Save` | 110 / 0.21 s / 0.58 s | 320 / 0.34 s / 1.30 s | 119 / 0.28 s / 0.78 s | 1.0 s | 3.4 s | 0.3 s |
| `GenerateReport` | 6 / 9.1 s / 12.1 s | 27 / 0.99 s / 4.5 s | 11 / 6.7 s / 15.8 s | 11.4 s | 42 s | 2 s |
| `SendReport` | 3 / 2.0 s / 5.5 s | 21 / 2.1 s / 4.4 s | 8 / 1.7 s / 3.7 s | 7.3 s | 22 s | 3 s |

In the week the Cases list and Search are within budget; every other page and
handler above is over its budget. `GET /Mail/Index` counts text searches with
list opens: without them the list's p95 is 702 ms over the working hours of
23 to 30 December, and a search takes 2 to 7 seconds. The 30 November
reading's per-request statement counts and Query Store comparison are in its
history row.

## Release 1.32.0 - 24 December 2026 (deployment live)

Release 1.32.0 deployed `dev` at the merge of #3051: the phone layout (#3032, five stages), Undo audit, Split images, the reply composer with its conversation, the WhatsApp page and the fixes of 22 December, Response Needed added by staff, Complete on a Next action task, the Case queues sorted by Last Update, and the record of Principal API calls (18 pull requests). Normal route after two additive migrations, with provision; staff were down from 08:57Z to 09:06Z.

| Observation | Value |
| --- | --- |
| Source | `6b3b50c4305c6bc7dc4850f57787abfa9ef1f11b`, promoted from `fe284c4efe2e7ccfc60bafabc99b965f87af4be7` after the smoke; `main` and the annotated tag `v1.32.0` read it back. The script's push from `alex-pc` was refused by the rulesets, so the same leased push was made from `cemattypc-1` at about 09:07Z, and the script's last step (retaining the packages, removing the worktree) was done by hand |
| Packages | manifest `DB5F71703D8095E259930DE146C4B5190CBCB3B2BDAE476926AA0AB750937503`; `web.zip` `36BBBD14CA224300F42B33A62BE4CB4EECB32B6C1ECD97871CA5EEE8851EEFA3`; `worker.zip` `411C408541D1CCD6C82EB67A2DD9BDC720A117EBBE979E1F7EBAC9C8CCAA46AE`; `classifier.zip` `685E9127B31A6511308AD432BE8D6DF96F22A50E8AC92D6149DBDEA0809EF472`; `efbundle` `6D5DF7595F6F1A380C1922E4A0391867A74E113A1A607BB70192D70D98CDE80E` |
| Candidate CI | all 18 merged pull requests green. **Waived by the operator:** the dev push run 51547430261 had not finished when the deploying run read it at about 08:53Z (three jobs passed, the six SQL shards running, none failed); it finished green at 09:06:24Z, four seconds before the smoke. The test instance was moved to the candidate from 08:40:53Z to 08:46:15Z (its smoke passed) and the deploying run read it serving the candidate; the read-only run at 08:43Z ran while it was down, on the same waiver |
| Approval | no approval request was answered: the operator authorised the deployment before the build existed (*"run release immediately if bypass possible, else repoint then release"*, *"this is too cumbersome. i authorize immediate deployment"*, *"no, it will start now"*), and nobody had walked the candidate on the test instance. The waivers were applied in a copy of the release script changed in two places (`artifacts/releases/logs/Invoke-Release.waived-20261224.ps1` on `alex-pc`); `scripts/Invoke-Release.ps1` is unchanged |
| Migration | two, both additive: `20261222185152_AddCaseWorkUndone` and `20261223162616_AddPrincipalApiCalls`; head `20261223162616_AddPrincipalApiCalls` read back. Restore point 2026-12-24T08:56:54Z (`earliestRestoreDate` 2026-12-17T08:56:54Z). From the first Audit undone on production, recovery is forward only (#3008) |
| Deployment | 1-minute countdown on the operator's word (*"run as a 3min staff timer"*, then *"downgrade it to 1min staff timer"*); a first run with 3 minutes was stopped at 08:52:40Z before it had scheduled a countdown, so staff saw nothing of it. Web stopped at 08:57:19Z; Web OneDeploy `2f346032-f84c-4c59-a907-3908ccab545d`; `azd provision` in 101 s; Worker `f23ce043-f305-4d6e-84f7-cb6da3343f18`; classifier `3eb28a32-840a-461e-a12c-ebbf63a10ff4` |
| Smoke | passed at 09:06:28Z; the maintenance schedule was cleared at 09:06:28Z |
| Focused check | at 09:07Z: no exception and no failed request since the release; `PrincipalApiCalls` exists with no row and `ShutdownSchedule` is empty. At 09:17Z: no exception or error trace; of 265 Web requests three failed, one `POST /connect/token` 400 and two `POST /mcp` 401 at 09:12:20Z, an MCP client signing in again as on most days before the release, followed by 42 `POST /mcp` 200; no Worker or classifier request failed. No Principal API call had been made since the release, so no row is recorded yet. The changed pages were not walked in a browser on production |
| Evidence | `artifacts/releases/release-1.32.0-6b3b50c4`, `artifacts/performance/query-store-range-before-1.32.0-20261224T0843Z.tsv` and `artifacts/releases/logs/execute-1.32.0.log` on `alex-pc` |
| Owed | the Query Store after window and the first recorded Principal API call (#3044), as rows on #2668 |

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
