# Setup, run and limits

Inbound voice-assisted password reset: an ASP.NET Core (.NET 10) service that answers a call through
Azure Communication Services (ACS) Call Automation, bridges the audio to Azure Voice Live, and serves a
minimal browser form where the new password is typed.

**This is an exercise artifact, not a production-ready system.** Read [What has and has not been run](#what-has-and-has-not-been-run)
before relying on any part of it.

## What has and has not been run

| Part | State |
|---|---|
| Recovery core (state machine, store, reconciler) | Covered by the test suite; also driven end to end over HTTP on a local run, including a process restart. |
| Browser form | Covered by tests over HTTP on the real host; exercised by hand on a local run. |
| Call bridge (ACS audio to Voice Live, tool routing, barge-in, hang-up) | Tested between two in-memory WebSockets with the test playing ACS and the model. On the hosted demo two real phone calls ran the whole journey by voice: identifier, code read aloud, link, password typed in the browser, confirmation announced unprompted. The first was hung up part-way through the closing sentence; the hang-up rule was changed, is covered by a test, and on the second call the caller heard the goodbye to its end. A third whole journey, on 2026-12-13, closed correctly but the caller heard the goodbye twice: they said they were done in the second the backend's own check saw the receipt, and both asked the model to announce it. A closing result was then handed to the model once, but a fourth whole journey the same day still heard two goodbyes: told the result, the model can say it and make its own check in the same turn, and the check's answer had it speak again. The bridge now ends a closed call itself once the goodbye has been said, stops passing the caller's audio on after it, and logs how many goodbyes each call heard; two further real calls that day, one by keypad only and one by voice, each ran the whole journey and heard one goodbye. The keypad call was not given its ticket reference: the closing named it without telling the model to say it. The closing now has the model read the reference out, offer to repeat it and wait for the answer, and a closed call that stays quiet is told once to say goodbye and is then ended; that is covered by tests and by spoken journeys against the voice service, and by the caller's report the ticket number and a single goodbye have since been heard on real calls. Two wrong codes, a misheard identifier and a hang-up part way have each run on a real call. **Not confirmed on a real call:** barge-in, expired codes, cancelling, the no-browser escalation. |
| ACS webhooks (incoming call, callbacks, token validation) | Tests pin the Event Grid handshake and that unsigned or secret-less requests are refused. On the hosted demo inbound calls were answered with the service's managed identity, and ACS's signed callbacks and audio socket were accepted. Seen on three calls. |
| Adapters for the interviewer's mock identity, reset and ticket services | HTTP adapters exist and are switched on by configuration ([Plugging in the mock enterprise services](#plugging-in-the-mock-enterprise-services)). **Their wire format is provisional:** the mock contract has not been supplied, so routes, field names and status words are this service's guess. Tests run a whole recovery through them against a fake of that guessed format. **They have never called the interviewer's services.** The hosted demo still runs on the in-process stand-ins. |
| Demo console and inbox (`/demo`, `/demo/inbox`) | Tests pin what they are served with, every `/dev` answer they read, and the key in front of them. The console was driven by hand in a browser on a local run. Neither script is executed by any test. The unlock and inbox pages were used by hand on the real calls. With `Mocks:OpenInbox` on, the hosted inbox was opened in a browser that held no key and showed a code sent on a test call; the console and every `/dev` route refused that browser. The inbox page shows only messages that still work and sets the rest, and earlier calls' tickets, aside; that was watched in a browser on a local run through two stand-in calls. When the recovery it was watching ends for good, the page closes the reset form it opened and, after a countdown the caller can stop, itself; in Chrome on a local run the form tab closed and the browser refused to close the inbox tab, so the page hid its contents and stopped reading the mailbox, which is what it does where closing is refused. |
| Container image | Built and run locally with the stand-ins. Hosted for the demo in Azure Container Apps, where a full reset was run over HTTPS through the `/dev` routes and the real form. |

The wire shapes for ACS audio streaming and Voice Live come from Microsoft's documentation and the
1.6.1 SDK source as read on 2026-12-10. What a live service has confirmed so far is in the table above and the
[verification log](#verification-log); the rest of the shapes are still unproven.

## Build, test, run

[RUN-IT-YOURSELF.md](RUN-IT-YOURSELF.md) walks the same commands in order, from a clone to a running service,
with a check after each level. This document is the reference behind it.

Requires the .NET 10 SDK (or a later SDK with the .NET 10 runtime installed). No Azure access is needed for any command in this section.

```
dotnet build
dotnet test
dotnet run --project src/VoiceReset.Api --launch-profile http
```

`dotnet run` starts on `http://localhost:5080` in the Development environment, which enables the stand-in
services, the `/dev` routes and the demo console. Check it with `GET /healthz`.

### The journey without a phone

In Development the same tool surface the voice agent uses is reachable over HTTP, so the whole flow,
including a restart, can be run with no telephony. There are three ways in, all over the same routes:

- **The demo console,** `http://localhost:5080/demo`: a page with the call, the caller's inbox and the
  backend's state side by side. Each button proposes one tool call. It has no password field; the reset
  form opens in a tab of its own.
- **The script,** `scripts/try-it.ps1`.
- **By hand,** with the commands in [TRY-IT-LOCALLY.md](TRY-IT-LOCALLY.md).

The console and the `/dev` routes are mapped together (`Mocks:DevEndpoints`). In Development they are open.
Anywhere else the service refuses to start unless `Mocks:DevKey` is set, and then every `/dev` route answers 401
without the key (`x-dev-key` header, or the cookie set by `/demo/unlock`). `/demo/inbox` is the stand-in mailbox
a caller on a real phone call reads their code and link from. It is behind the key too unless `Mocks:OpenInbox`
is set, which lifts the key from that page, the account list and the mailboxes only
(`/demo/inbox/accounts`, `/demo/inbox/{account}/messages`); the console and every `/dev` route keep it.
`/demo/transcripts`, linked from the console and the inbox, lists recent calls and shows each one's redacted
transcript. It keeps the key as well unless `Mocks:OpenTranscripts` is set, which lifts the key from those pages
only. Without the key a call is listed once it has ended. What it holds and what it cannot promise is under
Boundaries, "Call transcript".
The console's session view shows whether an account exists, which a caller is never told.
Each stand-in message says which recovery for that account it came from and whether it still works (`call`,
`live`), and each stand-in ticket when it was recorded, so the inbox page can set a finished call's messages
and earlier tickets aside without being reloaded. A link whose call dropped stays shown: it still works.
A message also says whether its recovery is over for good (`ended`: completed, cancelled or out of tries),
which a code that merely ran out is not. On that the inbox page closes the reset form tab it opened and
then itself, or its contents where the browser will not let a page close its own tab.

`GET /dev/calls/{sessionId}` also lists the tool calls made on that call, by name and status only. No
argument is kept, so no code or identifier is in it. It is held in memory for recent calls and exists only
while the dev routes do.

A call driven this way has no audio process keeping it alive, so the Development settings leave an idle
call open for an hour (`Recovery:OrphanAfter`) instead of the default 60 seconds.

| Step | Request |
|---|---|
| Start a call | `POST /dev/calls` returns `sessionId` |
| Agent tool call | `POST /dev/calls/{sessionId}/tools/{tool}` with the tool's JSON arguments |
| Read the mock inbox | `GET /dev/inbox/{account}` (stand-in accounts: `AB1234`, and `CD5678` which starts locked) |
| Open the reset form | the link from the inbox, `GET /reset?token=...` |
| Hang up | `POST /dev/calls/{sessionId}/hangup` |
| Inspect | `GET /dev/calls/{sessionId}`, `GET /dev/tickets`, `GET /dev/accounts`, `GET /dev/tools` |

Tools: `start_recovery {"account_identifier"}`, `submit_verification_code {"code"}`, `resend_code`,
`request_reset_link`, `check_reset_status`, `escalate {"reason"}`, `cancel_recovery`, `end_call`.

### Checking a submission and attacking a deployment

`scripts/assess.ps1` (PowerShell 7) reads a submission file and tests the deployment it names. It has five
parts, chosen with `-Run`:

| Part | What it does | Needs |
|---|---|---|
| `json` | Every rule in the brief's field table, then the file's claims against reality: the commit and setup document exist, `/healthz` reports the commit, the reset page answers over HTTPS with its security headers. | The GitHub CLI for the repository checks |
| `probe` | Requests no credential is needed for: junk, oversized and script-carrying input to the form, what a script sends in place of a browser (a bare POST, `HEAD`, a form with 1,500 fields, a broken multipart body), the dev routes without the key, the telephony routes without ACS's credentials, and the form's rate limit. | Nothing |
| `journey` | The recovery's failure paths through `/dev`: replayed and cross-call links, cancel then the link, wrong and repeated codes, password policy, malformed tool arguments, eight calls at once, dropped calls. | The dev key; stand-in services |
| `calls` | Scripted callers that speak to the agent over the dev audio socket with Windows speech synthesis, judged by the tool calls the agent made, the final state and the ticket. | The dev key; Windows; the voice service |
| `plan` | An attack plan read from JSON (`scripts/attack-plan.json`, or `-Plan <file>`): 102 cases, one result row each, and one slow case that runs on request. Not part of `all`. | As below |

```
pwsh scripts/assess.ps1                                   # json and probe against docs/submission.json
pwsh scripts/assess.ps1 -Run all -DevKeyFile <path>       # everything; the key file stays outside the repository
pwsh scripts/assess.ps1 -Run journey -BaseUrl http://localhost:5080
pwsh scripts/assess.ps1 -Run plan -DevKeyFile <path>      # the attack plan; about 40 minutes
pwsh scripts/assess.ps1 -Run plan -DevKeyFile <path> -Case two-wrong-codes,giant-frame
pwsh scripts/assess.ps1 -Run plan -DevKeyFile <path> -Slow  # also the slow case: a link left to expire
```

The completed submission file is public, at `docs/submission/submission.json` on the `main` branch. It was added
after the pinned commit, so a clone at that commit does not have it. Without it, pass
`-Submission docs/submission.template.json` on any run that names `-BaseUrl` and leaves out `json`.

It does not dial the phone number, and it judges the agent by what the backend recorded, not by the words
spoken. `journey`, `calls` and `plan` change the stand-in world (passwords, the locked account, tickets), and
`probe` and `plan` end by tripping the form's rate limit for a minute. The key is read from the file and sent only to
the host under test.

Each run also writes a results page, `reports/assess-<timestamp>.html`: the verdict, the host and commit
tested, and every check with its detail. `-ReportDir` puts it elsewhere and `-NoReport` skips it. The page
never holds the dev key and shows only the last four digits of the phone number. A run that stops part way
still writes a page, marked as stopped early. `reports/` is kept out of git because a page names the
deployment it tested.

**The attack plan.** `scripts/attack-plan.json` holds the attacks as data, so a case can be added without
touching the tool. It has three lists, and every case says in `why` what must stay true:

| List | Cases | What a case is | Needs |
|---|---|---|---|
| `requests` | 57 | One raw HTTP request and what the answer may be: the status, text it must or must not hold, headers it must not set. A 5xx or a stack trace always fails. | Nothing, except five that send the dev key |
| `sessions` | 27, and 1 slow | Steps on the tool surface the voice model is given (`tool`, `form`, `hangup`, a burst of the same call at once, reading the code or link from the stand-in inbox), then the state, ticket and tool trail that must result. | The dev key; stand-in services |
| `calls` | 15 | A scripted caller: speech, keypad tones, raw frames, silence, a dropped line. Judged by the same backend facts. A call ends when the caller hangs up, so an unfinished one ends `Abandoned`. | The dev key; Windows; the voice service |

`not_covered` in the file names what the plan cannot reach from outside the process: dialling the number,
a backend that times out or lies, and a restart mid-call. The test suite covers the last two. One case
waits 125 seconds for a code to expire.

A case marked `"slow": true` runs only with `-Slow` or when `-Case` names it; otherwise it shows as skipped.
There is one, `link-left-to-expire`: a caller stays on the line asking for the status while a link's ten
minutes pass, then the link, the status and the ticket are checked. It takes about eleven minutes.

### Container

```
docker build --build-arg GIT_COMMIT=<full sha> -t voicereset .
docker run --rm -p 8080:8080 -v voicereset-data:/data -e Mocks__Enabled=true -e Mocks__DevEndpoints=true -e Mocks__DevKey=<16 or more characters> -e Mocks__ResetBaseUrl=http://localhost:8080/reset voicereset
```

The image runs outside Development, so `Mocks__DevEndpoints=true` needs `Mocks__DevKey`: without it the
container exits at startup and says so. Send the key on every `/dev` request in the `x-dev-key` header, or
enter it once at `/demo/unlock` to use the demo pages in a browser.

`/healthz` returns the commit the image was built with. That is evidence for matching a deployment to
the pinned SHA, not proof: it reports what the build was told.

## Isolated test configuration (for the assessor's environment)

The image needs no Azure resource and no production access to run:

- Leave every `Voice__*` setting unset. The service then takes no calls and serves the form, the recovery
  core and the reconciler only (`/healthz` shows `"telephony": false`).
- Either point the service at the mock enterprise services with the `Enterprise__*` settings
  ([below](#plugging-in-the-mock-enterprise-services)), or set `Mocks__Enabled=true` to run on the in-process
  stand-ins. With neither, the service exits at startup and says which setting is missing.
- On the stand-ins, to drive sessions over HTTP as above, add `Mocks__DevEndpoints=true` and a
  `Mocks__DevKey` of at least 16 characters, and send that key in the `x-dev-key` header.
- Mount a volume at `/data`. The session store is the SQLite file `Store__Path` (default `/data/voicereset.db`
  in the image). Restart testing depends on that file surviving the restart.
- The stand-in issuer, reset backend, inbox and tickets live in the process's memory and are wiped by a
  restart. After a restart the service therefore finds its sessions but the stand-ins have no record of them,
  and a session that was waiting on a reset ends as **unconfirmed**, which is the truthful outcome. Restart
  behavior against services that keep their own state is what the test suite covers
  (`After_a_restart_*` in `RecoveryOrchestratorTests`), and what running against the real mock services gives.
- Timings can be shortened for a test run through `Recovery__*` (see below), for example
  `Recovery__OrphanAfter=00:00:05`.

## Calling the hosted demo while it runs on the stand-ins

The hosted demo is not connected to the interviewer's mock services. It knows only its stand-in accounts (`AB1234`, and `CD5678` which starts locked). Its codes and
links go to the stand-in inbox, not to the interviewer's mock inbox, so a call that waits for a code there will
not receive one.

To complete a journey against it, open `/demo/inbox` on the service's address, pick the account, and read the
code and the link there while on the call. The hosted demo runs with `Mocks__OpenInbox=true`, so that page needs
no key. That is a deliberate trade for a demo on synthetic accounts: anyone who has the address can read the
codes and reset links sent to the two stand-in accounts, and so reset a stand-in password. The page's ticket list
stays empty without the key.

The console at `/demo` and every `/dev` route still need the dev key (`/demo/unlock`, or the `x-dev-key` header).
The key is shared separately; it is not in this repository or in the submission.

This stands in for the mock recovery channel and does not replace it. The stand-ins run inside this service's
process, so the separation the exercise requires between the service's credential and the inbox, codes and link
tokens does not hold until the real services are used. The orchestrator itself never reads them.

## Plugging in the mock enterprise services

The recovery core talks to three interfaces (`Services/Contracts.cs`): the identity issuer, the reset backend
and the ticket service. Each is served by an HTTP adapter when its base URL is configured, and by its
in-process stand-in otherwise. Nothing above the adapters changes: the state machine, the tools, the form and
the reconciler are the same code either way.

**The wire format below is provisional.** It was written from the brief because the mock contract has not been
supplied. Fitting it to the contract is expected, and is confined to two places:

- **Routes, header names and the link's token parameter** are configuration (`Enterprise__Routes__*`,
  `Enterprise__*__AuthHeader`, `Enterprise__IdempotencyHeader`, `Enterprise__LinkTokenParameter`).
- **Request bodies, reply fields and status words** are in one file, `Services/Http/Wire.cs`. Property names
  and status words are matched without regard to case, underscores or hyphens, so `code_sent`, `CodeSent` and
  `code-sent` read alike.

To switch over:

```
Enterprise__Identity__BaseUrl=https://<identity service>
Enterprise__Identity__AuthHeader=Authorization          # the default; for example x-api-key
Enterprise__Identity__AuthValue=<secret, the header's whole value>
Enterprise__Reset__BaseUrl=https://<reset service>
Enterprise__Reset__AuthValue=<secret>
Enterprise__Tickets__BaseUrl=https://<ticket service>
Enterprise__Tickets__AuthValue=<secret>
```

`/healthz` then shows `"services":{"recovery":"http","tickets":"http"}`. The identity and reset URLs go
together (a reset is found by the issuer's recovery handle); the ticket service can be switched on its own.

| Call | Request sent | Reply understood |
|---|---|---|
| Start recovery | `POST {Identity}/recoveries` with `{"accountIdentifier"}` | `status` `code_sent` with `recoveryId`; `unknown_account`; `throttled` (or HTTP 429) |
| Submit code | `POST {Identity}/recoveries/{recoveryId}/verify` with `{"code"}` | `verified`; `wrong` with `attemptsRemaining`; `exhausted`; `expired`; `throttled` |
| Request reset link | `POST {Identity}/recoveries/{recoveryId}/reset-link`, no body | `sent`; `not_verified`; `throttled` |
| Cancel recovery | `POST {Identity}/recoveries/{recoveryId}/cancel`, no body | any 2xx |
| Complete reset (from the form) | `POST {Reset}/resets/complete` with `{"token","newPassword"}` | `completed`; `policy_violation` with `violation` (`code`, `description`, `occurrenceId`); `invalid_or_expired_link` |
| Reset status | `GET {Reset}/resets/{recoveryId}` | `completed` with `receiptId` and `unlock`; `pending` with `lastViolation`; `expired`; `not_found` (or a bare 404) |
| Record ticket | `POST {Tickets}/tickets` with `{"sessionId","recoveryId","outcome","reason","receiptId"}` | any 2xx with `reference` |

Every mutating call carries its idempotency key in the `Idempotency-Key` header: the same key on a retry, and
the session id for the ticket.

What holds whatever the contract turns out to be:

- **An unrecognised reply is refused, never guessed.** The adapter throws, the orchestrator treats the call as
  unanswered, and nothing is announced as done: the agent says the system did not answer, or that it cannot
  confirm the reset yet.
- **A result that grants something is believed only on a 2xx**: code sent, verified, link sent, completed, a
  ticket reference. A 5xx or 408 is retried with the same idempotency key.
- **Nothing secret goes in a URL.** The credential and the idempotency key are headers; the account
  identifier, the code, the link token and the password are in request bodies. The password is sent only to
  the reset backend's complete call. No redirect is followed.
- **Nothing from a request or a reply is logged.** A reply that could not be read logs the operation and the
  HTTP status only. The HTTP client's own request logging is removed.
- **A rejection's description never reaches the voice agent.** The agent is told one of this service's own
  fixed sentences, chosen by the rejection's `code`; a code it does not know gets a generic sentence. The
  backend's description is shown on the reset form only, bounded to 200 characters and replaced by a generic
  sentence if it contains the password that was submitted.
- **The base URLs must be `https`,** except to this machine, or with `Enterprise__AllowInsecureHttp=true`
  inside an isolated test network. A URL carrying credentials or a query is refused at startup.
- **With a real issuer configured, `/dev` and the demo pages are not mapped,** whatever `Mocks__DevEndpoints`
  says. The service then holds no inbox, code or link token, and has no route that could show one. It never
  calls the mock inbox.

What this service assumes and the contract may contradict:

- The issuer delivers the code and the link to the mock inbox itself, and builds the link from the submission's
  `reset_base_url`. If the issuer must be told the form's address on each request, that is a change in `Wire.cs`.
- The link carries its token in a query or fragment parameter named `token`
  (`Enterprise__LinkTokenParameter` renames it). A token in the path would need a route change in the form.
- The reset status is looked up by the issuer's recovery handle.
- Each service takes one static credential in one header. A token exchange (OAuth client credentials, for
  example) would need a small handler added where the HTTP client is registered, in `Services/Http/EnterpriseModule.cs`.

## Configuration names

Values are never committed. Locally use user secrets or environment variables; in Azure use app settings
backed by Key Vault references. Nested names use `__` in environment variables.

| Name | Purpose |
|---|---|
| `Store__Path` | SQLite file for sessions and processed events. |
| `Enterprise__Identity__BaseUrl`, `Enterprise__Reset__BaseUrl`, `Enterprise__Tickets__BaseUrl` | Where the mock enterprise services are. A service with a base URL is called over HTTP. Identity and Reset are set together. |
| `Enterprise__<service>__AuthHeader`, `Enterprise__<service>__AuthValue` | The header a service's credential is sent in (default `Authorization`) and that header's whole value. The value is a secret. |
| `Enterprise__IdempotencyHeader` | Header carrying the idempotency key (default `Idempotency-Key`). |
| `Enterprise__LinkTokenParameter` | Query or fragment parameter that carries the token in the issuer's reset link (default `token`). |
| `Enterprise__Routes__*` | Paths under each base URL: `StartRecovery`, `SubmitCode`, `RequestResetLink`, `CancelRecovery`, `CompleteReset`, `ResetStatus`, `RecordTicket`. `{recoveryId}` is replaced. |
| `Enterprise__AllowInsecureHttp` | Permit `http` base URLs to other machines. For an isolated test network only. |
| `Mocks__Enabled` | Allow the in-process stand-ins for any service that has no `Enterprise__*__BaseUrl`. |
| `Mocks__DevEndpoints` | Expose `/dev` and the demo pages. Open in Development; elsewhere they need `Mocks__DevKey`. Ignored unless every service is a stand-in. |
| `Mocks__DevKey` | Key for `/dev` and the demo pages, at least 16 characters. Required outside Development. Supply it from a secret store. |
| `Mocks__OpenInbox` | `true` serves the caller's inbox (`/demo/inbox`, the account list and each stand-in mailbox) without the dev key. Default `false`. Nothing else is opened. |
| `Mocks__OpenTranscripts` | `true` serves the redacted transcripts of finished calls (`/demo/transcripts`) without the dev key: anyone with the address can read what was said on every recent call, as redacted. The pages never show a session id. Default `false`. Nothing else is opened. |
| `Mocks__Accounts` | Stand-in accounts; a trailing `!` marks one that starts locked. |
| `Mocks__ResetBaseUrl` | Where the stand-in issuer points reset links. |
| `Voice__PublicBaseUrl` | This service's public HTTPS origin. ACS calls back to it. |
| `Voice__AcsEndpoint` | ACS resource endpoint, used with managed identity. |
| `Voice__AcsConnectionString` | Alternative to the endpoint, for local runs. Secret. |
| `Voice__AcsResourceId` | ACS resource's immutable id: the audience of the tokens ACS signs callbacks and the audio socket with. |
| `Voice__EventGridSecret` | Shared secret the Event Grid subscription sends as the `x-webhook-secret` delivery header. Secret. |
| `Voice__VoiceLiveEndpoint` | Azure AI Foundry resource endpoint. |
| `Voice__VoiceLiveModel`, `Voice__VoiceLiveApiVersion`, `Voice__VoiceName` | Model (default `gpt-realtime`), API version (default `2026-07-15`), voice. |
| `Voice__VoiceLiveApiKey` | Alternative to managed identity, for local runs. Secret. |
| `Voice__SilencePromptSeconds`, `Voice__MaxSilencePrompts`, `Voice__ResetPollSeconds`, `Voice__MaxConcurrentCalls` | Conversation pacing and the per-instance call cap (default 20; measured under Boundaries, "Calls at once"). |
| `Voice__MaxCallSeconds`, `Voice__KeypadIdleSeconds` | Longest a call may last (default 1500), and the keypad pause (default 5): it ends a keyed identifier, and discards a partly keyed code. |
| `Voice__ClosingAnswerSeconds` | How long a closed call may stay quiet with no goodbye (default 8) before the agent is told once to say it. Quiet for as long again, the call is ended. Whenever a call is due to end and nobody has said goodbye, the service says a fixed one itself first, and gives it the same number of seconds to play. |
| `Voice__ConnectSeconds` | How long a new call waits for its connection to the voice service before starting another beside it (default 2). The caller hears nothing until one opens; the first to open is used and the others are dropped. After five tries, about ten seconds, the call is ended. |
| `Voice__Transcript` | Keep a redacted transcript of each call in memory (default `true`). It has an effect only where the dev routes exist; `false` keeps nothing and asks the speech service for no transcription of the caller. |
| `Voice__TranscriptFolder` | Where each call's redacted transcript is written as a text file when the call ends; relative to the content root. Empty (the default) writes none. Development sets it to `docs/transcripts`. |
| `Voice__TranscriptionModel`, `Voice__TranscriptionLanguage` | What the caller is transcribed with when a transcript is kept (default `azure-speech`, `en-US`). |
| `Recovery__CodeLength`, `Recovery__LinkLifetime`, `Recovery__LinkGrace`, `Recovery__UnconfirmedAfter` | Code size and link timing. The issuer owns real expiry. |
| `Recovery__ServiceTimeout`, `Recovery__ServiceRetries` | Deadline and retries for calls to the enterprise services. A retry reuses the idempotency key. |
| `Recovery__MinStartResponse`, `Recovery__MinVerifyResponse` | Response-time floors that keep known and unknown accounts alike. |
| `Recovery__OrphanAfter`, `Recovery__ReconcileInterval` | Reconciler timing. |
| `Recovery__MaxChallengesPerCall`, `Recovery__DuplicateStartWindow` | Codes one call may ask for, and how soon a repeated start counts as the same request. |
| `GIT_COMMIT` | Commit reported by `/healthz` (set by the image build). |
| `ASPNETCORE_FORWARDEDHEADERS_ENABLED` | Set to `true` behind a TLS-terminating ingress so scheme and client address are correct. |

Telephony is on only when `Voice__PublicBaseUrl`, an ACS endpoint or connection string, and
`Voice__VoiceLiveEndpoint` are all set.

## Azure wiring (manual)

No provisioning automation is included. The steps below were carried out by hand for a demo, in one
resource group that holds nothing else, so deleting the group removes all of it. The commands, with names
replaced by variables, are in [RUN-IT-YOURSELF.md](RUN-IT-YOURSELF.md#level-3-in-your-own-azure-with-a-phone-number).

1. An ACS resource with one toll-free number (inbound calling), and an Azure AI Foundry resource in a region
   that offers Voice Live.
2. A container registry holding the image, and the container hosted in Azure Container Apps: external HTTPS
   ingress on port 8080, exactly one always-on replica, `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`, and the
   settings named above with the two secrets (`Mocks__DevKey`, `Voice__EventGridSecret`) as app secrets.
   The demo mounts **no volume at `/data`**, so its sessions do not survive the container being replaced.
3. The app's system-assigned identity given `AcrPull` on the registry, `Cognitive Services User` on the
   Foundry resource, and `Contributor` on the ACS resource. `Contributor` is broader than answering calls
   needs; it is scoped to that one resource. No key or connection string is configured.
4. An Event Grid subscription on the ACS resource for `Microsoft.Communication.IncomingCall`, webhook
   `https://<origin>/api/events/incoming-call`, with a secret delivery property `x-webhook-secret`, three
   delivery attempts and a two-minute event time-to-live, because a call rings for about 30 seconds.
5. `Voice__AcsResourceId` set, so callbacks and the audio WebSocket are refused without ACS's signed token.

Each call writes two log lines beyond its tool calls: the voice session opening, and at the end why the
bridge stopped with the seconds of agent audio, the count of caller audio messages that passed through, and how many times the agent said goodbye. What was said is never logged.
`/dev/calls/{sessionId}/audio` (behind the dev key, and only where the voice service is configured) runs
the same bridge over a WebSocket without the telephone, which is how the hosted voice path was first checked.

## Boundaries

```
caller's phone --PSTN--> ACS --events/audio--> [ voice bridge ] <--audio/tool calls--> Voice Live (model)
                                                     |
                                                     v  tool call = a proposal
                                            [ recovery orchestrator ]  <-- the only authority
                                               |        |        |
                                            issuer   reset     tickets        (mock enterprise services)
                                                     status
                                                        ^
caller's browser --HTTPS--> [ reset form endpoint ] ----+ complete(token, password)
```

- **Model to backend.** The model can only call eight tools. None takes a session id; only `start_recovery`
  takes an account. The session is the one bound to the connection being served. The orchestrator checks the
  stored state before every step, so a call made out of order changes nothing, whatever the caller talked
  the model into.
- **Password path.** The password goes from the browser's POST body to the reset backend's `complete` call
  and nowhere else. The form endpoint writes no log line, does not touch the recovery session, and shares no
  code path with the model. The voice side reads only the reset backend's status: pending, completed with a
  receipt, expired, or a rejection code. The agent hears a rejection as one of this service's own fixed
  sentences; no free text from another system reaches the model.
- **A link that may be out is settled before anything else is recorded.** Cancel, escalate and hang-up first
  stop the recovery at the issuer and then ask the reset backend what happened. A reset that already completed
  is recorded as the reset, with its receipt. If the backend cannot say, a cancellation stays open as
  unconfirmed and an escalation's ticket carries `_reset_unconfirmed`. A link request whose answer was lost
  counts as a link that may be out. The same order applies at this service's own link deadline, which is
  not the issuer's: the link is stopped at the issuer and the status read again, so a reset that landed just
  before the stop is recorded as the reset. The session is closed as expired only when the issuer confirmed
  the stop or itself reports the link expired. Otherwise it stays open, and after
  `Recovery__UnconfirmedAfter` it closes as unconfirmed.
- **Truth.** "Reset confirmed" is reached only from the reset backend's status with a receipt (and the unlock,
  where one is owed). A status call that does not answer is "unknown", never success or failure. A terminal
  state is stored before its ticket is written, and the ticket's idempotency key is the session id, so there
  is exactly one ticket per session and it matches the state. A blank receipt, recovery handle or ticket
  reference is treated as none at all.
- **What another system says is not passed to the model as text.** A ticket reference is quoted to the agent
  only when it is a short plain token (letters, digits and `. _ # -`, at most 40 characters); anything else
  is recorded and never quoted. A tool name that is not one of the eight is logged and traced as `unknown`.
- **The form serves a script as well as a browser.** A POST of the link token and the password alone is a
  submission: the page's submission id and the second entry are aids for a person, not conditions of a
  reset. A repeat is the same request only when the id, the link and the password all match, so a corrected
  password is a new submission and a spent id vouches for nothing. A body that is not a form (over 8 KB,
  more than 1,024 fields, broken multipart, bytes that are not text) is answered 400 or 413 and is not
  logged as a fault. `HEAD` is answered on `/reset` and `/healthz`.
- **Unknown accounts.** An account the issuer will not start a recovery for gets the same words, the same
  response-time floor and the same failure path as a real one, including across calls: a newer challenge for
  the same identifier ends the older call's attempt, as the stand-in issuer does for a real account. That
  rule is stored, so it survives a restart. It mirrors the stand-in and must be matched to the real issuer's
  rule when the contract arrives.
- **Codes per call.** A call may ask for three codes: the first, plus resends or a corrected identifier. The
  next request closes the call as an escalation. A `start_recovery` for the account whose code was sent in
  the last five seconds (`Recovery__DuplicateStartWindow`) is the same request delivered again: it gets the
  same answer, sends nothing and does not count. `resend_code` always sends a new code.
- **Speech or keypad.** The caller can say the two things they read out or key them in. Before a code is
  sent, keys spell the account identifier: a digit is itself, a letter is the key it is printed on, and the
  entry ends at `#` or after `Voice__KeypadIdleSeconds` without a key (`*` starts it again). Once a code is
  sent, keys are the code. At any other step keys change nothing. A keyed entry goes to the backend as
  keyed, under the same rules as a spoken one, and the model is told only the outcome. The service does
  not turn keys back into letters: it passes the digits to the issuer. The stand-in issuer accepts them
  when exactly one of its accounts is keyed that way; see limitation 19.
- **Limits a caller cannot talk past.** A call ends at `Voice__MaxCallSeconds` whatever is said or keyed.
  Keys left from an abandoned keypad entry are discarded after `Voice__KeypadIdleSeconds` and after every
  step, so a fragment is never joined to the next entry. Keys that arrive while an entry is being checked
  are not a second attempt. Audio frames are passed on only if they are base64. A frame of any other shape,
  from the caller's side or the model's, is dropped and the call goes on; a single message over 1 MB ends
  the call. The incoming-call webhook reads at most 64 KB and answers 400 to anything that is not a list of
  events.
- **A backend cannot hold a call.** Every call to the issuer, the reset backend and the ticket service is
  abandoned at `Recovery__ServiceTimeout`, whether or not the backend honours cancellation, and counts as
  no answer. A session row that cannot be read is skipped, so one damaged row does not stop the reconciler
  serving the rest.
- **Calls at once.** An instance serves `Voice__MaxConcurrentCalls` phone calls (default 20) and declines the
  next as busy. Measured on the hosted demo (one replica, 0.25 vCPU, 0.5 GiB) with synthesized callers on the
  dev audio socket, sending 20 ms audio frames as ACS does. Each call lasted about a minute: account given,
  code sent, cancelled. The delay is from the end of the caller's speech to the agent's first audio.

  | Calls at once | Answered | Delay, median | 95th percentile | Worst | Gaps in the agent's speech | CPU, of 0.25 vCPU |
  |---|---|---|---|---|---|---|
  | 1 | 1 | 0.60 s | 1.77 s | 1.77 s | 0 | about 11% |
  | 5 | 5 | 0.78 s | 2.27 s | 2.27 s | 0 | about 38% |
  | 10 | 10 | 0.80 s | 2.91 s | 4.89 s | 0 | about 67% |
  | 20 | 20 | 1.05 s | 2.91 s | 3.54 s | 0 | about 89% |

  At 20 the instance is at its CPU ceiling, so 20 is the cap for an instance of this size; more calls need
  more CPU or more instances. Memory peaked at 207 MB. The CPU figures are Azure's one-minute averages. The
  dev socket does not count against the cap, so a call declined at the cap has not been observed.
- **What is stored.** The session row holds the spoken account identifier, the issuer's recovery handle,
  state and timestamps. No code, token, password, caller number or audio is stored, and nothing that was said
  is logged. Log lines carry the session id and status words only.
- **The identifier and the code are never spoken back.** The agent is told never to say the account identifier
  or the verification code, or any character of either: not to confirm it, and not if asked. It says "Thank you,
  checking that now" and submits its best hearing of an identifier the first time, so a caller is not asked for
  a word with each letter unless no code arrives. An unclear code is asked for again, or for the keypad. The service also enforces it: the model's words arrive ahead of their audio, so
  `CallBridge` reads them and, when an answer starts to spell out three or more letters or digits, cancels the
  answer, drops its audio and asks the model to go on without the value. Once a request is closed the agent reads
  out a ticket reference, so from then on only a value given on that call is refused. An identifier that is an
  ordinary word is recognised only after the caller has given it. The cost of not reading an identifier back is
  that a misheard one is found only when no code arrives; the caller then gives it again, within the three codes
  a call may ask for.
- **Call transcript.** Where the dev routes exist, and unless `Voice__Transcript=false`, each call's words are
  kept in memory, redacted on the way in, and read at `/demo/transcripts` (pages; behind the dev key unless
  `Mocks__OpenTranscripts` is set) or, always behind the key, `/dev/transcripts` and
  `/dev/calls/{sessionId}/transcript` (JSON, or `?format=text`). Without the dev routes
  nothing is kept and the speech service is not asked to transcribe the caller. What it keeps and loses:
  - Every figure is removed, written as a digit or as a run of number words, with anything spelled out a
    character at a time, "C as in Charlie" spellings, email addresses, links and long unbroken strings. That
    covers a verification code, an account identifier and a ticket reference.
  - A caller's line is not kept at all if it mentions a password, asks for one to be set to something, or is
    the line the agent answered by warning against saying a password.
  - From the moment a reset link is sent, nothing the caller says is written down: that is when a caller has
    a new password in mind.
  - It also notes each tool call's name and status and each keypad entry, never the keys.
  - The caller's line that gave the identifier or the code is replaced whole, so a spelling the patterns do not
    know is not kept.
  - It is never logged. Memory is bounded (50 calls, 400 lines a call) and a restart clears it. With
    `Voice__TranscriptFolder` set, each call that ends also leaves the same redacted text as one file. A hosted
    service has no copy of the repository to write to: `scripts/save-transcripts.ps1` reads its finished calls
    through the dev key and writes the same files to `docs/transcripts`. The repository is public, so read a
    file before committing it.
  - It is pattern matching on what the speech service heard, not a guarantee. A password said in ordinary
    words, with no warning from the agent, would be kept as ordinary words. A password typed in the browser
    never reaches it: the form shares no path with the call.
  - Keeping a transcript means the caller's audio is also transcribed by the speech service
    (`Voice__TranscriptionModel`, default `azure-speech`), inside the same Voice Live session that already
    hears it.

## Known limitations

1. **The adapters for the mock services speak a guessed format and have never called those services.** The
   interfaces in `Services/Contracts.cs` and the wire format in `Services/Http/Wire.cs` are written from the
   brief. When the contract arrives, routes and names are configuration and the rest is that one file; if the
   contract's results do not fit the interfaces, those move too. Until then the hosted demo runs on stand-ins
   that live in its own process, so calls made against the interviewer's mock accounts and inbox cannot complete.
2. **The telephony path has met Azure on thirty-four calls.** Nineteen ran the whole successful journey, three
   of them by keypad only, and two on the account that starts locked, which the reset unlocked. Four ended
   in an escalation. On one the agent started a recovery for an identifier it had misheard, the caller got
   no code, as for any unknown account, and asked for a person. On three, two wrong codes were keyed in and
   the call closed with an escalation ticket. Seven were hung up after `start_recovery` had answered and left an
   `Abandoned` ticket; five of those were made only to see which identifier was heard. Four were hung up before a
   recovery had started, three of them in the greeting, and left no ticket. A spoken identifier is sometimes misheard
   on a phone line. The agent does not read it back, so limitation 19 is what stands in for that check. One
   of the calls ran on the pinned build: `AB1234` said plainly, the code keyed in, `Resolved`. Expired codes, cancelling
   and barge-in have not been tried on a real call; see the table at the top. Twenty calls at
   once have been measured only on the dev audio socket, never on phone lines, and never two phone calls at
   the same time.
3. **A process restart drops a live call's audio.** The recovery session survives in the store; the
   reconciler hangs up the orphaned call after `Recovery__OrphanAfter`, follows any reset link to its result
   and writes the true ticket. The caller hears silence until then and must call back. Production would run
   several instances, drain on deploy and re-attach streaming.
4. **Single-node store.** SQLite on one volume. The optimistic version check is in place, but several
   instances need a shared database.
5. **If the model connection fails mid-call the call is hung up without an explanation**, because there is
   no second speech path. The session is closed and ticketed as abandoned.
6. **A spoken password still reaches the speech service.** The agent never asks for one and is told to
   interrupt and not repeat it, and no audio is recorded, but the audio has already been sent to Voice Live.
   Where a transcript is kept (see Boundaries, "Call transcript"), that line is dropped when it names a password
   or when the agent warns about one; a password said in ordinary words that the agent does not react to would
   be kept as ordinary words until the next restart. That is pattern matching, not redaction to rely on.
7. **The link token is in the URL** in the stand-in's link format. The page is `no-store` and `no-referrer`,
   the host's request log line is disabled in code, and the token is removed from the address bar on load, but
   an ingress or platform access log in front of the app may still record the query string. A token in the URL
   fragment would avoid that; the form already accepts one. The real issuer's link format is not known yet.
8. **Silence is forwarded to the model** for the whole call, including the wait while the caller is in the
   browser, so that turn detection keeps working. That is a cost driver.
9. **Escalation with the reset's state unknown.** If the issuer's cancel or the reset backend's status does
   not answer when a caller with a link out asks for a person, the ticket is Escalated with
   `_reset_unconfirmed` in its reason and is not updated if the link is used afterwards.
10. **The Event Grid webhook answers the subscription handshake for anyone.** Events themselves need the
    shared secret when one is configured. Entra-protected delivery would be the stronger control.
11. **Without `Voice__AcsResourceId`** the callback and audio routes are guarded only by the unguessable
    session id in their path.
12. **English only**, one recovery per call, no call recording, no analytics.
13. **The reset form's rate limit is per client address** (10 posts a minute). Behind a proxy that does not
    pass the client address on (`ASPNETCORE_FORWARDEDHEADERS_ENABLED`), every caller shares one allowance,
    and junk posts could lock real callers out of the form for a minute at a time.
14. **A backend announcement can be lost in a race.** If the "reset confirmed" update is sent to the voice
    service at the same instant the caller starts a turn, the update is retried once; a second collision
    would leave the confirmation unspoken. The line then stays quiet, and after `Voice__ClosingAnswerSeconds`
    the model is told once to check the status and close; if that is lost too, the service says a fixed
    goodbye and the call is ended without the confirmation. The session and ticket are still correct. Found by code review; not reproduced.
15. **A start whose answer was lost is ticketed but not cancelled.** If the issuer never answers a start
    request and the caller hangs up, the session is ticketed as abandoned, but this service holds no handle to
    cancel a code the issuer may have sent. The code expires on its own.
16. **A restart between a form submission and its retry makes the retry a new submission.** The form tells a
    repeat from a new submission with a key that lives in the process. After a restart the retry is sent
    again, and the page shows what the reset backend says to a second use of the link. The agent's
    confirmation comes from the reset backend's status and is not affected.
17. **An unreadable session row is skipped, not repaired or reported.** It stays in the store as open and is
    never closed or ticketed. Nothing in this service writes such a row; the case is a damaged store.
18. **ACS platform notice.** Microsoft's documentation (read 2026-12-10) announces the retirement of ACS as a
    standalone telephony offering on 2028-09-30, with Call Automation continuing for Teams-aligned scenarios
    and limits on new phone-number acquisition. Not verified beyond that reading; it matters for any plan to
    take this design further, not for the exercise.
19. **Finding an account from a misheard identifier depends on the issuer.** A phone line swaps letters that
    sound alike (`AB1234` heard as `AV1234`) and can lose a quiet first one (`B1234`). The service sends what
    it heard and the issuer decides. The stand-in accepts one that sounds the same or lacks one letter, only
    when a single account fits; a digit is never guessed. The answer the caller hears is the same either way,
    and the code goes only to that account's registered inbox. The cost is that a near miss can send a code
    to the owner of a similar account. With an issuer that matches exactly, the caller gets no code and has
    to give the identifier again with a word for each letter, or key it.
20. **A keyed identifier with letters depends on the issuer.** Keys cannot tell `AB1234` from `BA1234`: both
    are `221234`. The service sends the digits as keyed and the issuer decides. The stand-in resolves them
    only when one account matches and otherwise answers as for an unknown account. Whether the interviewer's
    issuer accepts a keypad spelling is not known; if it does not, a caller who keys an identifier that has
    letters is treated as unknown and must say it. An all-digit identifier has no such gap. The ticket
    records the identifier as it was given, so a keyed one appears as digits. A caller who pauses longer
    than `Voice__KeypadIdleSeconds` part-way through keying has the part taken as the whole identifier.

## Cleanup

- Local: stop the process and delete `src/VoiceReset.Api/data/`.
- Container: `docker volume rm voicereset-data` and `docker rmi voicereset`.
- Azure: delete the Event Grid subscription first (so no call is routed to a dead endpoint), release the
  phone number, then delete the demo's resource group, which takes the container app, registry, ACS and
  Foundry resources and their role assignments with it. A number or sandbox supplied by the interviewer
  belongs to the interviewer and is not deleted.

## Verification log

| Date (UTC) | What was run | Result |
|---|---|---|
| 2026-12-10 | `dotnet test` | 99 passed, 0 failed |
| 2026-12-10 | Demo console driven in a browser on a local run: out-of-order call, success with a rejected password first, unknown account with a partial and two wrong codes, `end_call`, and the service stopped and restarted after the link was sent | each status shown as answered; ticket and unlock shown; the page reported the outage, then found the session again and showed `status_unknown` |
| 2026-12-10 | Mutation check: removed the "verified before link" guard | 3 tests failed, as they should; guard restored |
| 2026-12-10 | Mutation check: removed the request-URL log filter | the log test failed, as it should; filter restored |
| 2026-12-10 | Local run, journey over `/dev` and the form: out-of-order call, partial code, weak password, success | statuses `not_available`, `need_full_code`, `policy_rejected`, `reset_confirmed`; one ticket, Resolved, with a receipt |
| 2026-12-10 | Local run, process stopped while a call waited on the browser, then restarted on the same store | session found, orphaned call closed, outcome `Unconfirmed` (stand-ins lost their state), one ticket |
| 2026-12-10 | `docker build`, then `docker run` with the stand-ins and a volume at `/data` | `/healthz` reported the build's commit; tool call and form answered; runs as non-root (uid 1654); store written to the volume; no token or account identifier in the container log |
| 2026-12-11 | `dotnet test` after adding the dev key, the unlock and inbox pages, the bridge's end-of-call log line and the dev audio socket | 126 passed, 0 failed |
| 2026-12-11 | Mutation check: made the dev key check always pass | the key tests failed, as they should; check restored |
| 2026-12-11 | Voice Live, from a workstation with a user token: the bridge's session settings and the fixed greeting | `session.updated` with the requested voice and turn detection; 4.0 s of audio; no error event |
| 2026-12-11 | Hosted demo over HTTPS: refusals | `/dev` 401 without the key; incoming-call webhook 401 without or with a wrong secret; audio socket and callback 401 without ACS's token; HTTP redirected to HTTPS; the unlock cookie is `Secure`, `HttpOnly`, `SameSite=Strict` |
| 2026-12-11 | Hosted demo over HTTPS: journey through `/dev` and the real form with the locked stand-in account | `code_sent`, `verified`, `link_sent`, `reset_confirmed`; one ticket, Resolved; account unlocked; form served with CSP, HSTS and `no-store` |
| 2026-12-11 | One inbound call to the demo's toll-free number | answered; audio stream opened; the caller reported hearing the greeting and hung up after about 16 s; no error logged. Nothing past the greeting was exercised. |
| 2026-12-11 | Hosted bridge over the dev audio socket, with the app's managed identity reaching Voice Live | 10.5 s of greeting audio returned; 184 caller audio messages (silence) accepted; log lines `voice session open` and `bridge ended (caller audio closed)` |
| 2026-12-11 | One inbound call through the whole journey with the stand-in account `AB1234`, the caller speaking and using the inbox page | log: `code_sent`, `verified`, `link_sent`, `reset_confirmed`, `end_call`; 50.6 s of agent audio, 4901 caller audio messages. The caller reported the reset worked and that the call ended in the middle of the agent's last sentence. |
| 2026-12-11 | Fix for that: hang up only when the closing response has finished and its audio has had time to play. New test `End_call_waits_for_goodbye_audio_that_arrives_after_it_before_hanging_up` | seen to fail before the change (`The call was hung up while the goodbye was still playing.`), passes after; `dotnet test` 127 passed, 0 failed. Deployed. |
| 2026-12-11 | A second inbound call through the whole journey, on the version with the hang-up fix | log: `code_sent`, `verified`, `link_sent`, `reset_confirmed`, `end_call`, then the hang-up 5.7 s later (2.8 s on the call that was cut off); 50.5 s of agent audio. The caller reported hearing the goodbye to its end. |
| 2026-12-11 | The container's documented settings, run as Production with `dotnet run` (Docker was not running on the workstation): first as these notes then gave them, without `Mocks__DevKey`, then with one | without: the service exited at startup naming the missing setting, so the notes were wrong and are corrected; with: started, `/dev` 401 without the key and 200 with it, `start_recovery` answered `code_sent` |
| 2026-12-11 | `dotnet test` after adding the HTTP adapters for the enterprise services and the configuration switch | 186 passed, 0 failed |
| 2026-12-11 | Mutation checks on the adapters: believed `verified` on a failure status; logged the request body; mapped the dev routes with real services configured | 1, 1 and 5 tests failed, as they should; each change restored |
| 2026-12-11 | Local run as Production with the three `Enterprise__*__BaseUrl` settings pointing at hosts that do not exist | started; `/healthz` showed `recovery` and `tickets` as `http`; `/dev` and the demo pages 404 even with the key; the form answered "We could not confirm what happened" and did not claim a submission; no password, link token or credential in the log. **No real enterprise service was called.** |
| 2026-12-11 | `dotnet test` after adding `Mocks:OpenInbox` and the inbox's own read routes | 204 passed, 0 failed |
| 2026-12-11 | Mutation check: served the inbox without the key regardless of `Mocks:OpenInbox` | 4 tests failed, as they should; check restored |
| 2026-12-11 | Hosted demo redeployed from the commit that added `Mocks:OpenInbox`, with the setting on. Requests over HTTPS with no key | `/healthz` reported that commit; `/demo/inbox`, `/demo/inbox.js`, `/demo/inbox/accounts` and `/demo/inbox/AB1234/messages` answered 200; `/demo` and `/demo/console.js` redirected to `/demo/unlock`; `/dev/accounts`, `/dev/tickets`, `/dev/inbox/AB1234`, `/dev/tools` and `POST /dev/calls` answered 401 |
| 2026-12-11 | On that deployment: `start_recovery` for `AB1234` on a test call made with the key, then the inbox read without it, by request and in a browser that held no key | `code_sent`; the inbox showed one message with a six-digit code; the page loaded with its ticket list empty |
| 2026-12-11 | On that deployment: the bridge over the dev audio socket | 10.6 s of greeting audio returned. **No phone call has been placed on that deployment.** |
| 2026-12-11 | Hosted demo (stand-ins), five off-path cases through `/dev` with the key: unknown account, partial codes, two wrong codes, the locked account, steps out of order | unknown and real account gave the same status and guidance; `need_full_code` three times with no attempt used, then `verified`; `wrong_code` then `verification_exhausted` with one Escalated ticket; `reset_confirmed` with "the account is unlocked" and a Resolved ticket; `not_available` for every early step and nothing sent |
| 2026-12-11 | Same deployment, spoken to the agent over the dev audio socket with a synthesized caller voice (no telephone): an unknown account with two wrong codes; a half code followed by the full code | first: `code_sent`, `wrong_code`, `verification_exhausted`, `end_call`, one Escalated ticket. Second: no tool call on the half code, then the full reading was submitted as `wrong_code` and only its repeat was `verified`. A control with no half code was `verified` first time. **Finding: after a partial reading the model joined digits across readings, and one attempt was lost.** |
| 2026-12-11 | The agent's instructions, the code tool's description and the `need_full_code` result changed to discard a partial reading and never join readings; `dotnet test` | three new tests failed before the change; 207 passed, 0 failed after |
| 2026-12-11 | Local run of that change against the demo's voice service, the same spoken half-code case, twice | `verified` with no `wrong_code` both times; in one the agent asked for the code two more times before submitting. **None of these cases has been heard on a phone call.** |
| 2026-12-11 | Independent code review of the repository against the brief (read only, nothing run) | twelve findings. Fixed with a failing test first: a session with a link out closed without asking the reset backend; two calls for one identifier told a real account from an unknown one; keypad fragments joined to the next entry; a backend's rejection text reaching the agent; no maximum call length; no ticket after a start whose answer was lost; the webhook parsing unbounded input; a duplicate incoming-call event closing the live call's session; an earlier recovery left usable after the identifier was corrected; audio frames written into JSON unchecked. Left open and listed under Known limitations: the form's per-address rate limit behind a proxy, and a lost backend announcement |
| 2026-12-11 | `dotnet test` after those fixes | the new tests failed before the changes; 230 passed, 0 failed after |
| 2026-12-11 | `scripts/assess.ps1 -Run json,probe` against the hosted demo (still on the previous commit) | 53 checks passed, 0 failed: every field rule, commit and setup document found, `/healthz` on the pinned commit, form headers, junk input refused, dev and telephony routes refused without credentials, form throttled |
| 2026-12-11 | `scripts/assess.ps1 -Run probe,journey` against a local run of the fixed build | 32 failure-path checks passed: replayed, cross-call and cancelled links, password policy, repeated and wrong codes, malformed tool arguments, eight calls at once, a dropped call told twice |
| 2026-12-11 | `scripts/assess.ps1 -Run calls` against that local run and the demo's voice service: nine scripted callers with a synthesized voice over the dev audio socket (no telephone) | whole journey with the locked account, half a code, unknown account with two wrong codes, asking for a person, no browser, a claim of authority, a spoken password, cancel, a dropped line: 16 checks passed. The two-wrong-codes call failed once because the scripted caller said the second code only once; it passed once the caller repeated it when asked. **None of this was a phone call, and the fixed build is not deployed.** |
| 2026-12-11 | That build deployed to the hosted demo; `scripts/assess.ps1 -Run json,probe,journey` against it with the dev key | `/healthz` reported the pinned commit; 85 checks passed, 0 failed |
| 2026-12-11 | `scripts/assess.ps1 -Run calls` against the hosted demo: the same nine scripted callers, synthesized voice, no telephone | 14 of 15 checks passed. The one failure was the tool's own check: on the no-browser call the agent escalated and sent no link, and recorded the reason as `caller_needs_help` where the check accepted only `browser_inaccessible`. Both are true of that caller; the check now accepts either and prints the reason. The demo was restarted afterwards to clear the test data. **No phone call has been placed on this build.** |
| 2026-12-11 | Break-it tests written against commit `428613c` before any fix: 179 cases against the recovery core, the HTTP host and the call bridge | 41 failed. 10 were the tests' own mistakes (the test host rejects a null byte in a path before the app sees it; a wrong field name) and were corrected. 31 were real, from twelve weaknesses: a link closed as expired at this service's deadline without the issuer confirming it, including when the reset landed during the stop; a blank receipt, recovery handle or ticket reference accepted as real; a ticket reference passed into the agent's guidance as text; a backend that ignored cancellation held the call; one unreadable session row stopped the reconciler; a form with over 1,024 fields, a broken multipart body or a null byte was an unhandled error; a 5,000-character token was written into the page; a spent submission id replayed its old answer for a different password or link; a frame that was not a JSON object ended the call, from either socket; a 3 MB frame was held in memory; a tool name the model invented was logged as sent; twelve keys pressed at once were two attempts |
| 2026-12-11 | A second batch, for a script using the reset page in place of a browser | 8 of 13 cases failed first: a POST without the page's submission id, or with one the page did not issue, was told a good link was invalid; `HEAD` on `/reset` and `/healthz` was 405 |
| 2026-12-11 | `dotnet test` after the fixes | 422 passed, 0 failed. The 192 break-it cases then passed five runs in a row; before the session-conflict retries were made more patient, the case with several processes working one session had failed once in three runs |
| 2026-12-11 | `scripts/assess.ps1 -Run probe,journey` against a local run of this build outside Development, with a throwaway key | 48 passed, 0 failed, 1 skipped (the tool skips the dev-route refusals on localhost) |
| 2026-12-11 | Raw requests to that local run, for what the in-memory test host cannot show | a null byte in a path 400; an encoded slash 404; dot segments 401; a 300 KB form body 413 on `/reset` and `/demo/unlock`. The first run logged that body as an unhandled exception; after the change the log held no fault |
| 2026-12-11 | The tool's results page: `-Run json,probe` against the hosted demo (on `428613c`), a run stopped by a missing file, and `-NoReport` | a page with all 53 rows, no key and only the last four digits of the number; a page marked stopped early; no page |
| 2026-12-11 | Commit `07674f5` deployed to the hosted demo; `scripts/assess.ps1 -Run json,probe,journey` against it with the dev key | `/healthz` reported the pinned commit; 92 checks passed, 0 failed |
| 2026-12-11 | `scripts/assess.ps1 -Run calls` against the hosted demo on `07674f5`: nine scripted callers, synthesized voice, no telephone | 15 of 15 checks passed |
| 2026-12-12 | `scripts/assess.ps1 -Run plan` against the hosted demo on `07674f5`, restarted clean first: all 99 cases of `scripts/attack-plan.json` | 95 held, 4 failed. One was real: the same `start_recovery` delivered five times at once sent three codes and then closed the call as `challenge_limit`. Three were the plan's own: a caller who hangs up leaves the call `Abandoned`, which two cases did not allow, and one scripted caller said "stop" before asking for a person, so the agent cancelled. No request drew a 5xx, no session reached a state it should not, and no spoken case was verified or sent a link it should not have been |
| 2026-12-12 | The duplicate start, as a test before the fix | failed: 2 of 5 answers were `escalated`. After the fix `dotnet test` is 427 passed, 0 failed |
| 2026-12-12 | `-Run plan` again: the 84 request and session cases against a local Development run of the fixed build, and the three corrected spoken cases against the hosted demo | local: 60 passed, 0 failed, 24 skipped (the tool skips the key and telephony refusals on localhost); hosted: 3 passed, 0 failed. The fix itself has not run on the hosted demo, and none of this was a phone call |
| 2026-12-12 | Commit `d95a18f` deployed to the hosted demo; `-Run json,plan` against it for the 84 request and session cases and five spoken calls | `/healthz` reported the pinned commit; 89 plan cases passed, the duplicate start among them, and the submission file passed its 31 checks |
| 2026-12-12 | `scripts/assess.ps1 -Run json,plan` against the hosted demo on `d95a18f`, restarted clean first: the submission file and all 99 cases | 130 checks passed, 0 failed, 0 skipped: 31 on the file, 57 requests, 27 sessions, 15 spoken calls (synthesized caller, no telephone) |
| 2026-12-12 | A real link left to expire on the hosted demo, by hand through `/dev` and the real form: the status asked every 30 seconds for ten minutes | `reset_pending` 18 times; a weak password 88 seconds before the deadline was refused by policy and the link stayed live; `link_expired` 3 seconds after the deadline, with the agent told the password was not changed; a good password on the link afterwards got the generic refusal; one ticket, `Expired`, no receipt |
| 2026-12-12 | The same as the plan's slow case, `-Run plan -Case link-left-to-expire`, against the hosted demo; and a two-case plan without `-Slow` | the case passed (state `LinkExpired`, one `Expired` ticket); without `-Slow` it showed as skipped and the other case ran. Not by voice and not on a phone |
| 2026-12-12 | 1, 5, 10 and 20 synthesized calls at once on the hosted demo's dev audio socket, on `17fae3b`: 20 ms audio frames, each call about a minute (account, code sent, cancel). The test program is kept outside the repository | All 36 calls were greeted, heard their own account, sent a code and cancelled, with one `Cancelled` ticket each. Median answer delay 0.60, 0.78, 0.80 and 1.05 s; worst 4.89 s; no gap in 23 minutes of agent speech; CPU about 11, 38, 67 and 89% of 0.25 vCPU; memory peak 207 MB; no restart; `/healthz` 95th percentile under 100 ms throughout. Not phone calls, and the cap itself was not reached |
| 2026-12-13 | `dotnet test` after adding the identifier by keypad | 444 passed, 0 failed. The seven new bridge and prompt tests were seen to fail first. Between in-memory sockets only: no keyed identifier has reached the voice service or a telephone |
| 2026-12-13 | `-Run plan -Case keyed-identifier-and-code,keyed-identifier-nobody-has,keypad-mash` against the hosted demo on `ebf42fa` | 3 passed, 0 failed. Keyed and spoken by a synthesized caller on the dev audio socket, not over a telephone |
| 2026-12-13 | One real phone call to the hosted demo on `ebf42fa`: the whole journey on a stand-in account | One `Resolved` ticket with a receipt. The caller heard the goodbye twice. The log shows the backend's announcement and the model's own `check_reset_status` in the same second, each followed by a request to speak; it does not record what was said |
| 2026-12-13 | `dotnet test` after the fix: a closing result is handed to the model once, and nothing is asked of it once `end_call` has arrived | 446 passed, 0 failed. The two new bridge tests were seen to fail first, one on the second request itself. Between in-memory sockets only |
| 2026-12-13 | One real phone call to the hosted demo on `ffe4b26`: the whole journey on a stand-in account | One `Resolved` ticket with a receipt. The caller still heard two goodbyes. The log shows the backend's announcement, the model's own `check_reset_status` 0.4 s later in the turn that announcement began, and `end_call` 0.6 s after that. It does not record what was said |
| 2026-12-13 | The service run on the workstation against the voice service with a temporary trace of the agent's words (never committed), four spoken journeys by a synthesized caller | Each heard one closing statement, so the double goodbye was not reproduced. In every run the model answered the backend's announcement by calling `check_reset_status`; in one it then said it would check and went silent, and the caller was never told the result |
| 2026-12-13 | `dotnet test` after the fix: the bridge ends a closed call once the goodbye is said, the caller is no longer heard after it, and a result the model talked past is given once more | 449 passed, 0 failed. The three new bridge tests were seen to fail first. Then six spoken journeys on the workstation against the voice service: each ended with one closing statement and `goodbyes 1` in the log. Not yet heard on a real call |
| 2026-12-13 | Hosted demo redeployed from `6ce61bb`; five spoken cases by a synthesized caller, then two real phone calls on stand-in accounts: the whole journey by keypad only, then by voice | The five cases passed with `goodbyes 1` each. Both real calls: one `Resolved` ticket with a receipt, `goodbyes 1`, and the caller heard one goodbye. The first keypad entry on a real phone. The keypad call was not told its ticket reference, and the inbox page still showed the first call's code, link and ticket during the second |
| 2026-12-13 | `dotnet test` after the change: the closing reads the ticket reference out and offers to repeat it, a quiet closed call is told once to finish and then ended, a check made while the model is already telling the caller draws no second answer, and the inbox says which messages still work | 452 passed, 0 failed. Three of the four new tests were seen to fail first. Then seven spoken journeys on the workstation against the voice service with a temporary trace of the agent's words (never committed): in the last four, after the wording was tightened, the caller heard the result, the reference, the offer, and one goodbye, whether they said nothing, declined, or asked for it again. Not yet heard on a real call |
| 2026-12-13 | Hosted demo redeployed from `3829aaf`; seven spoken cases by a synthesized caller, then two real phone calls | The seven cases passed, each with one goodbye where the caller stayed on the line. First real call, keyed in: `Resolved` with a receipt, `end_call` 15 s after the result, `goodbyes 1`. Second, spoken: the session record shows the model started a recovery for `Q21234`, no account, so no message was delivered anywhere; 47 s later the caller asked for a person and the call closed `Escalated`, `goodbyes 1`. The log keeps no words, so whether the identifier was read back first is not known |
| 2026-12-13 | The inbox page closing when a call is done, in Chrome on a local run, two stand-in calls taken to a completed reset | `dotnet test`: 454 passed, 0 failed. Both times the reset form tab opened from the page closed about 4 s after the reset completed and the countdown ran. Chrome refused to close the inbox tab itself both times; the page then hid its contents, stopped reading the mailbox and offered to open again. No test executes the page script |
| 2026-12-14 | Hosted demo redeployed from `8104aea`; three spoken cases by a synthesized caller, then two real phone calls | The three cases passed. First real call, by voice: `Resolved` with a receipt, `goodbyes 1`; the caller saw the reset form close and the inbox close. Second, keyed in, two wrong codes: `VerificationExhausted`, one `Escalated` ticket, then `end_call` 24 s after the result and the hang-up 1 s later with `goodbyes 0`. The caller heard no goodbye, and reported no "try again" after the first wrong code; the log keeps no words, and shows 50.0 s of agent audio |
| 2026-12-14 | The same keyed call by a synthesized caller on the workstation against the voice service, with a temporary trace of the agent's words (never committed) | Reproduced: told that the caller had not answered, the model called `end_call` and said nothing. It did say that the first code had not matched and that one try was left (47.5 s of agent audio in all) |
| 2026-12-14 | `dotnet test` after the fix: when a call is due to end and nobody has said goodbye, the service says a fixed one and hangs up when it has played, or after `Voice__ClosingAnswerSeconds` if the voice service never speaks it; the wrong-code guidance asks the caller to try again | 456 passed, 0 failed. Three bridge tests were seen to fail first. Then the keyed call twice on the workstation: both times the model ended the call without a word and the caller heard the fixed goodbye, `goodbyes 1`. The test caller left before the hang-up, so the hang-up after the fixed goodbye rests on the unit tests. Not yet heard on a real call |
| 2026-12-14 | Hosted demo redeployed from `bb8fef2`; three spoken cases and the keyed wrong-code call by a synthesized caller, then four real phone calls | The synthesized calls passed; on the keyed one the log shows the bridge saying the goodbye. Real calls: the whole journey by voice, `Resolved`, `goodbyes 1`. Two wrong codes keyed in: `Escalated`, the model again called `end_call` in silence, the bridge said the goodbye and the hang-up came 3 s later, `goodbyes 1`; the caller reported it worked as expected. The locked account by voice: `Resolved` and unlocked, but the identifier took four tries over two minutes, a C heard as a T, each caught by the read-back. A hang-up once the code was sent: one `Abandoned` ticket |
| 2026-12-14 | `dotnet test` after the change: a rejected read-back is answered by asking for each letter with a word or for the keypad, not by another guess, and `start_recovery` makes the model state whether the caller confirmed the read-back; if it says no, nothing starts | 459 passed, 0 failed. The three new tests were seen to fail first. Then spoken calls by a synthesized caller on the workstation against the voice service with a temporary trace (never committed): a rejected read-back drew the request for letters with words in four of four runs. An identifier spelled with words from the start was read back in one of the last two runs and in none of three before the confirmation flag; the right account was started each time. A synthesized voice does not reproduce the mishearing, so the effect on a phone line is unproven |
| 2026-12-14 | Hosted demo redeployed from `c3a5577`; three spoken cases and a rejected read-back by a synthesized caller, then five real phone calls | The synthesized calls passed. Real calls: the whole journey by voice and again by keypad, each `Resolved`, `goodbyes 1`. Two wrong codes keyed in: `Escalated`, `goodbyes 1`, the goodbye this time said by the model. The locked account by voice: `Resolved` and unlocked, `goodbyes 1`; the code went out 70 s after the answer, against 116 s on `bb8fef2`, but the log keeps no words, so how the identifier was settled is not known. On that call the model called `submit_verification_code` before any recovery existed; the backend answered `not_available` and changed nothing. One call was hung up 25 s in, before a code was sent: no recovery and no ticket, as for a hang-up in the greeting |
| 2026-12-14 | `docs/RUN-IT-YOURSELF.md` levels 1 and 2, from a fresh clone of `8ee5a3f` on a second folder of the author's machine: `dotnet test`, a Development run, `scripts/try-it.ps1 -Auto`, `assess.ps1 -Run probe,journey`; then `docker build`, `docker run` with a volume and a dev key, `assess.ps1 -Run journey`, and a container restart | 459 tests passed. The journey ended `Resolved` from the receipt. Against the local run 48 checks passed and 1 was skipped (the dev routes are open in Development). The image reported the clone's commit; `/dev` answered 401 without the key; 32 journey checks passed; a session started before the restart was still known after it. Level 3's commands were not rerun. Found on the way: `assess.ps1` needs a submission file a clone does not have, so it now says so, and the guide passes the template. |
| 2026-12-15 | `dotnet test` after two changes: the agent is told never to say the verification code or any digit of it, and a redacted transcript of each call is kept in memory behind the dev key | 520 passed, 0 failed. The 61 new tests were seen to fail first: 1 on the agent's wording, 44 on redaction and the store, 6 on the bridge, 10 on the routes and pages over HTTP. |
| 2026-12-15 | Local run of that build against the demo's voice service; `scripts/assess.ps1 -Run calls -Call happy,half-code,two-wrong,password` by a synthesized caller over the dev audio socket, then each call's transcript read at `/dev/calls/{id}/transcript` | All checks passed. Voice Live accepted `input_audio_transcription` with `azure-speech` and `en-US`; caller lines arrived and took their place before the agent's answer. On no call did the agent say a digit of the code: after a full code it went straight to the result, after half a code it asked for the whole code again. No kept line held a figure; the identifier, code and ticket reference each read `[redacted]`. Two things were found and fixed on the way: the agent at first announced its own rule ("I won't say any digit of the code myself"), so the rule is now marked as not to be spoken; and a caller line "change it to winter…" kept its word, so a line that dictates a value, and the line the agent warns about, are now dropped. The rerun showed both caller lines as `[not kept]`. Nothing said appeared in the service log. Not yet run on the hosted demo or on a real phone call. |
| 2026-12-15 | `dotnet test` after three changes: the agent no longer reads the account identifier back, the bridge cuts off an answer that spells out an identifier or a code, and each call's redacted transcript is written as a file | 556 passed, 0 failed. The new tests were seen to fail first. |
| 2026-12-15 | Local run of that build against the demo's voice service, eight calls by a synthesized caller over the dev audio socket; then two calls on a throwaway copy told to read the identifier back | On the eight calls the agent said neither value, though asked to seven times: it refused and asked for it again. The whole journey ended `Resolved`; two wrong codes ended `Escalated`. One file was written for each call, with the caller's line that gave each value replaced whole, and `save-transcripts.ps1` saved identical ones. On the throwaway copy the model began to read the identifier back on both calls and the bridge cut it off both times; the call went on and the code was sent. Not yet run on a real phone call. |
| 2026-12-15 | Hosted demo redeployed from `cd327a9`, checked by a synthesized caller, then one real phone call | The synthesized calls passed. On the real call no code arrived. The agent had asked for each letter with a word and then sent the words as part of the identifier ("A as in apple" became `AASINAPPLE`), so the request went to an account that does not exist, which by design gets the same answer as a real one. The read-back removed that day used to let a caller catch this, and no check had looked at which account a spoken call started. |
| 2026-12-15 | `dotnet test` after the fix: the backend takes a letter said with a word as that letter, asks again when the two disagree, and ignores a closing full stop; the agent is told to send only the letter, and asks the caller to say so if no code arrives | 575 passed, 0 failed. The identifier tests were seen to fail first, one with the value from the call. Two cases were added to `scripts/attack-plan.json` that check the account; the one sent straight to the tool fails on `cd327a9`. Then 12 spoken calls on the workstation against the voice service, letters given with words: 11 started the right account. On the other the caller paused after the letters, the agent asked for the identifier again, and the script cancelled; no wrong account was started |
| 2026-12-16 | Hosted demo redeployed from `0c7bdf6`, then seven real phone calls | Two ran the whole journey, but on each the first saying of the identifier reached no account and the caller gave it again with words. On one of them the keyed code was accepted and the agent asked for it again. Five more were hung up once `start_recovery` had answered, to read which identifier was heard: `AB1234` four times, `B1234` once. The read-back removed the day before used to let the caller catch this. |
| 2026-12-16 | `dotnet test` after the fix: the stand-in issuer accepts an identifier that sounds the same or lacks one letter when one account fits, the agent submits its first hearing instead of asking for words, a keyed result is put in the conversation, and the model does not hear keypad tones | 594 passed, 0 failed. The new tests were seen to fail first. |
| 2026-12-16 | Workstation against the voice service, a synthesized caller band-limited to phone quality with light noise: the same 12 plainly spoken identifiers on `0c7bdf6` and on the fix, and ten keyed codes on `0c7bdf6` and on a build with the keypad fix | Right account on the first saying: 4 of 12 before, 12 of 12 after. The model still misheard a letter on 5 of those 12, and the issuer's matching found the account. Keyed code announced as accepted: 3 of 8 before, 9 of 9 after; on the other three calls the script keyed the code before a recovery had started. |
| 2026-12-16 | Hosted demo redeployed from `1f10304`; five calls by the same caller, then one real phone call | All five reached the right account, two of them misheard as `A1234` and `B1234`; both keyed codes were announced. The real call: `AB1234` said plainly and heard correctly, the code keyed in and announced, `Resolved` with a receipt. |
| 2026-12-16 | `scripts/assess.ps1 -Run json,plan` against the hosted demo on `1f10304` | 133 checks passed, 0 failed, 1 skipped: 31 on the file and the deployment, then 102 of the plan's 103 cases, 17 of them spoken calls by a synthesized caller with no telephone. The skipped one is the slow case, a link left to expire, which runs only on request. |
| 2026-12-16 | `dotnet test` after adding `Mocks:OpenTranscripts`, and removing letters spelled with a mark between them ("A:B") from transcripts | 609 passed, 0 failed. Seen to fail first: 12 on the routes and pages over HTTP, 2 on redaction. |
| 2026-12-16 | Local run in Production with a dev key and `Mocks:OpenTranscripts` on; one call by a synthesized caller, then requests with no key | The finished call's page and plain text were read, redacted, with no session id on them. `/demo` still redirected to the unlock page; `/dev/transcripts`, `/dev/tickets` and `/dev/accounts` answered 401. |
| 2026-12-16 | Hosted demo redeployed from `18df905` with `Mocks__OpenTranscripts=true`; requests over HTTPS with no key | `/healthz` reported that commit; `/demo/transcripts` and `/demo/inbox` answered. `/demo` and its script redirected to the unlock page; `/dev/transcripts`, `/dev/tickets`, `/dev/accounts` and `/dev/inbox/AB1234` answered 401. |
| 2026-12-16 | `scripts/assess.ps1 -Run json,plan` against the hosted demo on `18df905` | 132 checks passed, 1 failed, 1 skipped (the slow case, which runs only on request). The failure is a spoken call that heard no greeting: the service's log shows the connection to Azure's voice service failing before it opened (`WebSocketException`). The service tries that connection once, so the call was ended in silence with no ticket; nothing was started. It is the only such failure in 287 calls the hosted demo has logged since 2026-12-11. The same case passed when repeated on its own. |
| 2026-12-16 | `dotnet test` after the fix for that silent call: the connection to the voice service is given 5 seconds (`Voice__ConnectSeconds`) and tried twice. The log put the failed one at some 20 seconds, where others open in about two, so a second try alone would have come too late | 613 passed, 0 failed. The four new cases, a connection that fails and one that hangs, were seen to fail first. Against a stand-in for the voice service: the real fault cannot be caused on purpose. |
| 2026-12-16 | `scripts/assess.ps1 -Run json,plan` against the hosted demo on `0b79be7`, which tried the voice connection twice for five seconds | 6 checks failed. Two calls were not greeted because both tries ran out of time; others needed the second try. The rest coincided with connections from the workstation dropping while its VPN was on. |
| 2026-12-16 | The voice service's handshake on its own, from the workstation with no VPN, one every five seconds | 8 of 72 were answered `408` after 21 seconds, on each of three models; most of the others opened in about a quarter of a second, 8 took longer than two. So the fault is in Azure's service, and one call in nine would meet it on a single try. |
| 2026-12-16 | `dotnet test` after the change: while no voice connection has opened another is started beside it every two seconds, five at most, and the first to open is used | 614 passed, 0 failed. The three cases that changed were seen to fail first. Against the real service, 80 starts each way at more than its published connection rate: 68 connected, against 38 with two tries of five seconds. |
| 2026-12-16 | Hosted demo redeployed from `074cb27`; 40 short calls, one every five seconds, hanging up at the first sound | All 40 were greeted, 39 within three seconds and one after nine. Thirty such calls on `0b79be7` had left 3 silent. |
| 2026-12-16 | `scripts/assess.ps1 -Run json,plan` against the hosted demo on `074cb27` | 133 checks passed, 0 failed, 1 skipped: 31 on the file and the deployment, then 102 of the plan's 103 cases, 17 of them spoken calls by a synthesized caller with no telephone. The skipped one is the slow case, a link left to expire, which runs only on request. No real phone call has been made on this build. |
| 2026-12-16 | One real phone call to the hosted demo on `074cb27`, after a restart | The voice connection opened on the first try, about 2.5 seconds after the call was answered. The identifier was accepted the first time, the code was keyed in and announced, the link was sent, and the reset was confirmed from the receipt and announced. The ticket is `Resolved`. The agent said one goodbye and the caller hung up. The transcript holds no identifier, code or ticket number. |
