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
| Call bridge (ACS audio to Voice Live, tool routing, barge-in, hang-up) | Tested between two in-memory WebSockets with the test playing ACS and the model. **Never run against Azure.** |
| ACS webhooks (incoming call, callbacks, token validation) | Compiles against `Azure.Communication.CallAutomation` 1.6.1. Tests pin the Event Grid handshake and that unsigned or secret-less requests are refused. Answering a call has **never run against Azure.** |
| Adapters for the interviewer's mock identity, reset and ticket services | **Do not exist.** The mock contract has not been supplied. The service runs only with its in-process stand-ins (`Mocks:Enabled=true`). |
| Demo console (`/demo`, Development only) | Tests pin what it is served with and every `/dev` answer it reads. Driven by hand in a browser on a local run. Its script is not executed by any test. |
| Container image | Built and run locally with the stand-ins: health, a tool call, the form and the store on the mounted volume. Never deployed. |

The wire shapes for ACS audio streaming and Voice Live come from Microsoft's documentation and the
1.6.1 SDK source as read on 2026-12-10. The first live call is the first real test of them.

## Build, test, run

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

The console and the `/dev` routes are mapped together (`Mocks:DevEndpoints`) and have no authentication.
The console's session view shows whether an account exists, which a caller is never told.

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

### Container

```
docker build --build-arg GIT_COMMIT=<full sha> -t voicereset .
docker run --rm -p 8080:8080 -v voicereset-data:/data -e Mocks__Enabled=true -e Mocks__DevEndpoints=true -e Mocks__ResetBaseUrl=http://localhost:8080/reset voicereset
```

`/healthz` returns the commit the image was built with. That is evidence for matching a deployment to
the pinned SHA, not proof: it reports what the build was told.

## Isolated test configuration (for the assessor's environment)

The image needs no Azure resource and no production access to run:

- Leave every `Voice__*` setting unset. The service then takes no calls and serves the form, the recovery
  core and the reconciler only (`/healthz` shows `"telephony": false`).
- Set `Mocks__Enabled=true`. Add `Mocks__DevEndpoints=true` to drive sessions over HTTP as above.
- Mount a volume at `/data`. The session store is the SQLite file `Store__Path` (default `/data/voicereset.db`
  in the image). Restart testing depends on that file surviving the restart.
- The stand-in issuer, reset backend, inbox and tickets live in the process's memory and are wiped by a
  restart. After a restart the service therefore finds its sessions but the stand-ins have no record of them,
  and a session that was waiting on a reset ends as **unconfirmed**, which is the truthful outcome. Restart
  behavior against services that keep their own state is what the test suite covers
  (`After_a_restart_*` in `RecoveryOrchestratorTests`), and what the real mock adapters will give.
- Timings can be shortened for a test run through `Recovery__*` (see below), for example
  `Recovery__OrphanAfter=00:00:05`.

## Configuration names

Values are never committed. Locally use user secrets or environment variables; in Azure use app settings
backed by Key Vault references. Nested names use `__` in environment variables.

| Name | Purpose |
|---|---|
| `Store__Path` | SQLite file for sessions and processed events. |
| `Mocks__Enabled` | Use the in-process stand-ins. Must be `true` until the real adapters exist. |
| `Mocks__DevEndpoints` | Expose `/dev`. Unauthenticated; local or deliberate demo only. |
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
| `Voice__SilencePromptSeconds`, `Voice__MaxSilencePrompts`, `Voice__ResetPollSeconds`, `Voice__MaxConcurrentCalls` | Conversation pacing and the per-instance call cap. |
| `Recovery__CodeLength`, `Recovery__LinkLifetime`, `Recovery__LinkGrace`, `Recovery__UnconfirmedAfter` | Code size and link timing. The issuer owns real expiry. |
| `Recovery__ServiceTimeout`, `Recovery__ServiceRetries` | Deadline and retries for calls to the mock services. |
| `Recovery__MinStartResponse`, `Recovery__MinVerifyResponse` | Response-time floors that keep known and unknown accounts alike. |
| `Recovery__OrphanAfter`, `Recovery__ReconcileInterval` | Reconciler timing. |
| `GIT_COMMIT` | Commit reported by `/healthz` (set by the image build). |
| `ASPNETCORE_FORWARDEDHEADERS_ENABLED` | Set to `true` behind a TLS-terminating ingress so scheme and client address are correct. |

Telephony is on only when `Voice__PublicBaseUrl`, an ACS endpoint or connection string, and
`Voice__VoiceLiveEndpoint` are all set.

## Azure wiring (manual; not yet performed)

No provisioning automation is included. The steps, none of which has been carried out yet:

1. Host the container with WebSockets enabled, HTTPS ingress, at least one always-on instance and a
   persistent volume for `/data`.
2. Give its managed identity access to the Foundry resource (Microsoft's docs name `Cognitive Services User`
   and `Foundry User`) and to the ACS resource, or use the connection string and key settings above.
3. Create an Event Grid subscription on the ACS resource for `Microsoft.Communication.IncomingCall`, webhook
   `https://<origin>/api/events/incoming-call`, with a delivery property `x-webhook-secret`. Microsoft
   recommends a low retry count and a short event time-to-live, because a call rings for about 30 seconds.
4. Set `Voice__AcsResourceId` so callbacks and the audio WebSocket are refused without ACS's signed token.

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
  receipt, expired, or a safe policy description.
- **Truth.** "Reset confirmed" is reached only from the reset backend's status with a receipt (and the unlock,
  where one is owed). A status call that does not answer is "unknown", never success or failure. A terminal
  state is stored before its ticket is written, and the ticket's idempotency key is the session id, so there
  is exactly one ticket per session and it matches the state.
- **Unknown accounts.** An account the issuer will not start a recovery for gets the same words, the same
  response-time floor and the same failure path as a real one.
- **What is stored.** The session row holds the spoken account identifier, the issuer's recovery handle,
  state and timestamps. No code, token, password, caller number, audio or transcript is stored or logged.
  Log lines carry the session id and status words only.

## Known limitations

1. **No adapters for the real mock services.** Interfaces in `Services/Contracts.cs` are written from the
   brief. When the contract arrives its adapters implement them; the names and result shapes may need to move.
2. **The telephony path has never met Azure.** See the table at the top.
3. **A process restart drops a live call's audio.** The recovery session survives in the store; the
   reconciler hangs up the orphaned call after `Recovery__OrphanAfter`, follows any reset link to its result
   and writes the true ticket. The caller hears silence until then and must call back. Production would run
   several instances, drain on deploy and re-attach streaming.
4. **Single-node store.** SQLite on one volume. The optimistic version check is in place, but several
   instances need a shared database.
5. **If the model connection fails mid-call the call is hung up without an explanation**, because there is
   no second speech path. The session is closed and ticketed as abandoned.
6. **A spoken password still reaches the speech service.** The agent never asks for one and is told to
   interrupt and not repeat it, no transcript is requested and nothing is recorded, but the audio has already
   been sent to Voice Live. This is not redaction.
7. **The link token is in the URL** in the stand-in's link format. The page is `no-store` and `no-referrer`,
   the host's request log line is disabled in code, and the token is removed from the address bar on load, but
   an ingress or platform access log in front of the app may still record the query string. A token in the URL
   fragment would avoid that; the form already accepts one.
8. **Silence is forwarded to the model** for the whole call, including the wait while the caller is in the
   browser, so that turn detection keeps working. That is a cost driver.
9. **Escalation after a link was sent** cancels the recovery at the issuer on a best-effort basis. If that
   cancel fails, the link may remain usable until it expires while the ticket says escalated.
10. **The Event Grid webhook answers the subscription handshake for anyone.** Events themselves need the
    shared secret when one is configured. Entra-protected delivery would be the stronger control.
11. **Without `Voice__AcsResourceId`** the callback and audio routes are guarded only by the unguessable
    session id in their path.
12. **English only**, one recovery per call, no call recording, no analytics.
13. **ACS platform notice.** Microsoft's documentation (read 2026-12-10) announces the retirement of ACS as a
    standalone telephony offering on 2028-09-30, with Call Automation continuing for Teams-aligned scenarios
    and limits on new phone-number acquisition. Not verified beyond that reading; it matters for any plan to
    take this design further, not for the exercise.

## Cleanup

- Local: stop the process and delete `src/VoiceReset.Api/data/`.
- Container: `docker volume rm voicereset-data` and `docker rmi voicereset`.
- Azure: delete the Event Grid subscription first (so no call is routed to a dead endpoint), then the
  container app, then any role assignments made for its identity. The phone number and sandbox resources
  belong to the interviewer.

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
