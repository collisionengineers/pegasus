# Configuration reference

What each setting means. [Operations](../operations.md) records the values
deployed now; the [runbook](../runbook.md) and the skills own the procedures
that change them.

## Configuration and secrets

| Boundary | Owner |
| --- | --- |
| Web composition and the named SQL Server connection | `src/Pegasus.Web/Program.cs` and environment configuration |
| Development profile and launch path | `src/Pegasus.Web/Properties/launchSettings.json` |
| Ignored local state | `artifacts/` |
| Target Azure parameters and topology | `infra/` and `azure.yaml` |
| Which mailboxes intake polls, and their exact tenant identities | The `ApprovedMailboxes` allowlist, edited on `/Administration/Mailboxes`. Each poll and Sent claim uses the persisted mailbox's identity, folder, capability and generation, not a global Graph setting. |

Tool availability does not authorize external action.

Use managed identity and scoped RBAC. General application secrets live in
Key Vault. The exceptions are per-staff-account vendor credentials and session
material, and the [integration logins](#integration-logins), protected with
Data Protection in the existing SQL database under the matching key-ring
recovery contract. Never commit secret values, connection strings, readable
passwords, generated credentials, or data not approved for public source
control.

## Document intelligence configuration

The optional Production Worker OCR adapter reads
`DocumentIntelligence:Endpoint` as an absolute HTTPS URI and reuses the
credential selected by `AzureIdentity:WorkerClientId`. It adds no API-key
setting. An absent endpoint leaves the provider and processor unregistered;
an OCR work row then fails closed through the external-work dispatcher.
`DevelopmentOffline` refuses the endpoint as a Production-only setting and
composes no OCR provider, unless `Features:LiveOcr` is on
([local opt-in features](#local-opt-in-features)): then the endpoint is
required and validated as in Production, and the same adapter and processor
are composed over the hosted test instance's Graph app registration. The
durable OCR store is available to both hosts.

The production Bicep module declares one `FormRecognizer` S0 account with a
custom subdomain, disabled local authentication and a resource-scoped
`Cognitive Services User` assignment for the Worker identity only. It
supplies the Worker endpoint; Web receives neither the setting nor the role.
The `DOCUMENT_INTELLIGENCE_ACCOUNT_ID` and `DOCUMENT_INTELLIGENCE_ENDPOINT`
deployment outputs identify the exact account for release read-back.

Activating OCR goes through the authorized release route. Read back the
account's SKU, custom subdomain, `disableLocalAuth`, scoped assignment and
Worker endpoint before the approved qualified-page canary. Keep the OCR
operation, API and model identity and the result hash; replaying the same
operation proves retained-output recovery, not a new provider submission.
Web denial needs an identity-scoped check, not just an absent setting. To
roll OCR back, remove the Worker endpoint through the approved configuration
route and keep the account and the retained operation evidence. Keep local
authentication disabled; never fall back to keys. Infrastructure read-back
alone does not prove accepted extraction.

## Problem reports

`GitHub:ProblemReports:Token` and `GitHub:ProblemReports:Repository` connect
Report a problem to one repository's issues; `GitHub:ProblemReports:Labels`
is an optional comma-separated list of labels applied to every issue. The
two required settings are configured together or not at all: with neither,
every report is kept as Not sent with the reason and an Administrator
retries once the settings exist; with only one, the host refuses to start.
Production requires both. The token is a fine-grained personal access token
scoped to that repository with Issues read and write only, held in Key Vault
and delivered to Web as `GitHub__ProblemReports__Token` through a versioned
secret URI reference; the Worker receives neither setting. Rotating the
token is a new secret version and a configuration read-back, not a release.
The repository is `collisionengineers/pegasus`. Each issue carries the
reporter's complete text and the captured diagnostic snapshot, including a
server exception and stack when available; the report is also kept in
Pegasus.

## Photo capture

Guided photo capture has four settings. `Features:DashboardReader`, listed
with them, gates the dashboard photograph reader.

| Setting | Effect |
| --- | --- |
| `Features:PhotoCapture` | The composition gate. Off, nothing of photo capture is registered: `/c`, `/s`, `/capture` and `/PhotoCapture` answer 404 before routing, and the rail item, the Case ribbon's Send photo link, the contact's Photo links tab and Administration › Photo links are absent. Bicep sets it on Web and on the Worker, which settles captures. |
| `Features:DashboardReader` | Off by default in Web and Worker. One Bicep parameter feeds both. The operator chose “Auto-fill when it passes checks (Recommended)”; the reader remains off until its measured accuracy is reviewed. Only photographs arriving or linked while it is on are queued. |
| `PhotoCapture:PublicOrigin` | The absolute `https` origin printed in photo links and standing links, required when the gate is on. Production's is `https://pegasus-prod-web-252ow37gij.azurewebsites.net/`; the hosted test instance's is its `:8443` Funnel origin. Bicep sets it on Web. |
| `TextMessages:Endpoint` | The Azure Communication Services endpoint a photo link text goes through. Bicep sets it on Web from the resource it creates; the Web's managed identity holds Contributor on that resource. |
| `TextMessages:From` | The SMS-enabled UK mobile number, in E.164, texts are sent from. It is bought on the resource in the portal and set through `PEGASUS_PHOTO_LINK_TEXT_FROM`; while it is empty, or outside Production, no page offers Send by text. |

None is a secret, so none is in Key Vault. The capture limits are constants
in Core, not configuration. A photo link's starting values and the
lifetimes it offers are settings an Administrator changes on Administration
› Photo links, not deployment settings.

## WhatsApp

| Setting | Effect |
| --- | --- |
| `WhatsApp:Readers:<id>:Token` | One bearer token per office PC WhatsApp reader, keyed by its stable reader id (`1` to `32` lowercase ASCII letters, digits, hyphens or underscores, starting with a letter or digit). Secrets; never logged. Every configured reader must have a non-empty, distinct token. With no reader configured, the reader endpoints, the WhatsApp pages with their rail and palette entry, and the Case WhatsApp tab are off; Administration › Configuration has no WhatsApp panel and Service health has no WhatsApp rows. The Automation MCP WhatsApp tools remain registered under their scope, as do the stores, and read any rows held; `pegasus_whatsapp_status` answers `Configured` with no reader rows. With at least one reader configured, the Web composes the reader surfaces. |
| `WhatsApp:OwnNumbers` | Collision Engineers' own phone numbers, so a message sent from one of them in a group counts as Collision Engineers'. A list (`WhatsApp:OwnNumbers:0`, `:1`, and so on) or one value with the numbers separated by commas or semicolons. A number may be written with spaces, a leading `+` or `00`, or a leading `0` for the UK's `44`; messages the office account itself sent always count. Optional. Both hosts read it: the Web to tell whose message it is, the Worker so a Collision Engineers number is no evidence a chat belongs to a contact. |

In the local settings file (`Read-PegasusLocalSettingsFile`) the keys are
`WhatsApp__Readers__<id>__Token` and `WhatsApp__OwnNumbers`; both hosts accept
the `WhatsApp__` prefix. Because local env-file keys must match
`^[A-Za-z_][A-Za-z0-9_]*$` and `__` separates configuration sections (so `__`
inside `<id>` or a trailing `_` before `__Token` misbinds the key), a reader
`<id>` written in the local settings file must be `1` to `32` lowercase ASCII
letters, digits and single internal underscores, starting and ending with a
letter or digit (for example `cealex_may25`, no `-`, `__` or trailing `_`),
whereas general `WhatsApp:Readers:<id>:Token` configuration syntax
(`WhatsAppReaderIds.IsValid`) also accepts hyphens, repeated underscores and a
trailing underscore.

In production, `infra/main.bicep` accepts two optional `azd` deployment inputs
that default to empty ([deployment inputs](../runbook.md#release-deployment-inputs)):
`PEGASUS_WHATSAPP_READERS` (comma-separated reader ids using lowercase ASCII
letters, digits and single internal underscores) projects each `<id>` to
`WhatsApp__Readers__<id>__Token` on the Web App as a Key Vault reference to
`whatsapp-reader-<id-with-hyphens>-token` (mapping `_` to `-` for Key Vault's
character rules), and `PEGASUS_WHATSAPP_OWN_NUMBERS` projects to
`WhatsApp__OwnNumbers` on both Web and Worker. Leaving either input empty omits
its setting on both Web and Worker, and leaving `PEGASUS_WHATSAPP_READERS`
empty keeps the reader surfaces off.

With `PEGASUS_CLASSIFIER_ACTIVATION=approved`, Web gets
`AutomationMcp:WhatsAppClassifierClientId` (`whatsapp-classifier`) and
`AutomationMcp:WhatsAppClassifierClientSecret`. The classifier app gets the
same pair as `WA_CLASSIFIER_CLIENT_ID` and `WA_CLASSIFIER_CLIENT_SECRET`.
Both secret references use the versioned `WHATSAPP_CLASSIFIER_CLIENT_SECRET_URI`
([deployment inputs](../runbook.md#release-deployment-inputs)). The timer
uses the HTTPS origin of `PEGASUS_MCP_URL` for both MCP and `PEGASUS_TOKEN_URL`
and refuses redirects. Both timers read `CLASSIFIER_MODEL` and
`CLASSIFIER_DRY_RUN` (case-insensitively). `PEGASUS_WHATSAPP_CLASSIFIER_DISABLED`
sets `AzureWebJobs.classifyWhatsApp.Disabled` (default `false`) to stop the
WhatsApp timer alone across provisions. The separate
WhatsApp test CLI accepts only the hosted test origin and loopback. Test
writes require `WA_CLASSIFIER_DRY_RUN=false` and
`WA_CLASSIFIER_ENABLE_TEST_WRITES=true`.

How long messages not linked to a Case are kept is a workflow setting an
Administrator changes on Administration › Configuration, not a deployment
setting ([WhatsApp](../product/whatsapp.md)).

## Local opt-in features

The `DevelopmentOffline` profile accepts nine opt-ins that the hosted test
instance uses to reach the vendors it is allowed to. The Web reads eight of
them and the Worker reads `Features:LiveVehicleLookup`,
`Features:LiveBoxCustody`, `Features:LiveGraphMail` and `Features:LiveOcr`.
Each is read only in that profile: a Production host carrying one refuses to
start naming the key, as it does for `Features:LocalIntake`.

| Setting | Effect |
| --- | --- |
| `Features:LiveVehicleLookup` | Both hosts compose the live DVLA/DVSA adapter from `Dvla:*` and `Dvsa:*` (parsed at start) instead of the replay folder: the Worker for a Case's queued lookups, which the Web records as `production_live`, and the Web for a staff press on a Case and for the Tools page. |
| `Features:LiveBoxCustody` | Both hosts compose the production storage shape (blob-backed intake artifacts, cached document reads, Box case custody) over the run's Azurite `transient-intake` container, with the fenced local-test Box root `425169015650`. It cannot be combined with `Features:LocalDocumentCustody`. |
| `Features:LiveGlass` | The Web composes the Glass's gateway from `Glass:*` at start. Without it, or in any host without Glass's, the Case page offers no Glass's control and refuses the command. |
| `Features:LiveGuideValuation` | The Web composes the Glass's, Cazana and Brego guide valuations, as Production does, with the logins the run's own database holds ([integration logins](#integration-logins)). It requires `Features:LiveGlass`, whose options Glass's valuation reads. A login not set leaves its card unavailable. Without it an offline host offers no Get valuation. |
| `Features:LiveExperian` | The Web composes the Experian vehicle history check and CAP's guide valuation, as Production does, from `Experian:BaseUri` and `Experian:TokenUri`, each act with its own login from the run's database, read on each call. Without it an offline host says Experian is not connected and its CAP card is unavailable. |
| `Features:LiveGraphMail` | Both hosts compose Production's Graph mail side (the mail client, the Inbox and Sent sources and their pollers, staff and report send and the answered-instruction move in the Worker; the mailbox resolver, access check, search and staff send in the Web) over a `ClientSecretCredential` built from `Graph:TenantId`, `Graph:ClientId` and `Graph:ClientSecret`, parsed at start. The Worker maintains change subscriptions only when `Graph:ChangeNotificationUrl` (the Funnelled webhook path on the instance's public host) and `Graph:ChangeNotificationClientState` are both set, checked at start: one without the other fails the start naming the missing key, and with neither the five-minute recovery poll carries mail. |
| `Features:LiveOcr` | The Worker composes Production's Document Intelligence OCR adapter and processor against `DocumentIntelligence:Endpoint`, production's account, which the profile otherwise refuses; the endpoint is required and validated as in Production. The adapter authenticates with a `ClientSecretCredential` built from the `Graph:*` registration `Features:LiveGraphMail` uses, which needs `Cognitive Services User` on that account; it is handed to the adapter alone. A missing endpoint or key fails the start naming it. Without it an offline host composes no OCR provider and OCR work fails closed. |
| `Features:LiveClassifierRuns` | The Web reads the live classifier's runs from the `runs` table of its own storage account, named by `ClassifierRuns:TableEndpoint` (an absolute HTTPS URI, required), so the Mail classifier page shows them beside the instance's own. The read authenticates with a `ClientSecretCredential` built from the `Graph:*` registration `Features:LiveGraphMail` uses, which needs `Storage Table Data Reader` on that account; it is handed to the read alone. It reads when the page opens and keeps nothing. A missing endpoint or key fails the start naming it. Without it the page says live runs are not shown here. |
| `Features:PasswordSignIn` | The automatic offline sign-in stops answering; the Identity cookie and `/Account/SignIn` are used, and `--initialize-development` sets `DevelopmentOffline:AdministratorPassword` on the local Administrator each time it runs. The lifecycle requires it for a run with a public origin. |

`Features:AutomationMcp` with `AutomationMcp:UseDevelopmentKeys`, and
`Features:PrincipalApi`, already compose offline and need no further switch.
`AutomationMcp:DesktopRedirectUris` offers sign-in from Pegasus Desktop: one
or more `http` addresses on a loopback IP address, comma or semicolon
separated, such as `http://127.0.0.1/callback`. Without it there is no
Pegasus Desktop client. No deployment definition sets it, so production
offers no such sign-in.

The lifecycle passes these settings to the hosts from the ignored local
settings file described in the [runbook](../runbook.md); no tracked file
carries them.

## Integration logins

The logins of the Glass's valuation, Cazana Companion, Brego and two
Experian accounts are not settings: they are held in the database,
protected with the Web host's key ring, and an Administrator replaces each
on Administration > Integrations. Each provider reads its login on each
call, never at start-up, so a login not set or unreadable makes that card or
check unavailable rather than stopping the host. The Worker reads none.

The settings that held these logins before (`Glass:ValuationAccount:*`,
`Cazana:CompanionAccount:*`, `Brego:ValuationAccount:*`,
`Experian:HistoryAccount:*` and `Experian:CapAccount:*`) are removed, and
nothing reads their Key Vault secrets or Brego's old
`authentication-ring/brego-session.json`.

## Glass's valuation

The Glass's valuation account is an
[integration login](#integration-logins): a username and a password. The
valuation uses the repair estimate's `Glass:MarketValueAssessorBaseUri` and
`Glass:RequestTimeoutSeconds`. `DevelopmentOffline` composes no Glass's
valuation unless `Features:LiveGuideValuation` is set, so its Glass's card
says the source is unavailable.

## Cazana valuation

The Cazana Companion account is an
[integration login](#integration-logins): an e-mail address and a password.
The Cazana API origin (`https://api.cazana.com`) and a 30-second timeout are
fixed in the adapter. `DevelopmentOffline` composes no Cazana valuation
unless `Features:LiveGuideValuation` is set, so its Cazana card says the
source is unavailable.

## Brego valuation

The Brego valuation account is an [integration login](#integration-logins):
its e-mail address and, when it has one, its password, with the stored
sign-in (the Cognito refresh token and the `brego-session` cookie) kept and
renewed beside it. The account is linked on Administration > Integrations,
by its e-mailed sign-in link or its saved password and the six-digit code
Brego e-mails when it asks to approve the device; no setting, script or
storage role is involved ([runbook](../runbook.md)). Where the Web composes
its Graph mail reads, Refresh login and a Get valuation that finds the
sign-in gone read Brego's sign-in e-mail from the account's own mailbox,
which needs the host's Graph identity to have Exchange access to that
mailbox; it adds no setting. `DevelopmentOffline` composes no Brego
valuation unless `Features:LiveGuideValuation` is set, so its Brego card
says the source is unavailable.

## Experian accounts

Experian issues an account per permission, so Pegasus holds two. Each act
signs in with its own account only; neither reads the other's. Each account
is an [integration login](#integration-logins): a client id, a client
secret, a username and a password.

| Purpose | Production user | UAT user (test instance) |
| --- | --- | --- |
| Run Experian check (condition records) | `pattersonaapi` | `pattersonaapiuat` |
| CAP's Get valuation (CAP valuations) | `merceraapi` | `merceraapiuat` |

`Experian:BaseUri` and `Experian:TokenUri`, Experian's API root and OAuth2
token endpoint, are shared by both accounts: production uses
`https://uk-api.experian.com/ukci/automotive` and
`https://uk-api.experian.com/oauth2/v1/token`, UAT the same paths on
`uat-uk-api.experian.com`. Both must be HTTPS on an `experian.com` host.
Both are Production required settings: the Web host checks at start-up that
each is present and stops, naming the key, when one is not. They are plain
settings (`Experian__BaseUri`, `Experian__TokenUri`); the Worker receives
neither. `DevelopmentOffline` composes no Experian unless
`Features:LiveExperian` is set, so its Vehicle history area says Experian is
not connected and its CAP card says the source is unavailable; the hosted
test instance sets it, with both UAT accounts as its own integration logins.
