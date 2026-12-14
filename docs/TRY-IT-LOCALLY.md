# Try it locally, step by step

This walks one password reset from start to finish on your own machine, with no phone and no Azure.
You play the voice agent by sending its tool calls from PowerShell, and you use a real browser for the
reset form. The mock inbox, issuer, reset backend and tickets are in-process stand-ins.

Run every command exactly as written, in order, **in the same PowerShell window** (the commands share
the variables `$base`, `$id` and `$code`). Nothing needs to be replaced or copied by hand.

## Before you start

- .NET 10 SDK or runtime installed (`dotnet --list-runtimes` shows `Microsoft.AspNetCore.App 10.x`).
- The service running. In a **separate** terminal, from the repository's root folder:

```powershell
dotnet run --project src/VoiceReset.Api --launch-profile http
```

Leave that terminal open. It is ready when it prints `Now listening on: http://localhost:5080`.

## The visual way: the demo console

Open http://localhost:5080/demo in a browser. The page shows the call, the caller's inbox and what the
backend holds, side by side:

1. Press **Start a call**.
2. Type `AB1234` under "Account identifier" and press **Say it**.
3. In the inbox, press **Read this code to the agent**, then **Read it out**.
4. Press **Send the reset link**.
5. In the inbox, press **Open the reset form in a new tab**, type a new password there, and come back.
6. Within a few seconds the transcript shows `reset_confirmed` and the ticket appears. Press **Say goodbye**.

Every button stays available during a call, so anything can be pressed out of order; "Things to try" at
the foot of the page lists the cases worth showing. The page stands in for the phone call only: it has
no audio, and no password field.

## The quick way: one script

`scripts/try-it.ps1` runs every step below for you and can be run as often as you like. From the
repository's root folder:

```powershell
.\scripts\try-it.ps1
```

It starts a call, reads the code and the link from the mock inbox, opens the reset form in your browser,
waits while you type a new password, then prints what the reset system reported and the ticket.

| Run it as | What it does |
|---|---|
| `.\scripts\try-it.ps1` | The journey for `AB1234`; you type the password in the browser. |
| `.\scripts\try-it.ps1 -Auto` | Hands-off: the script submits the form too. A quick check that everything works. |
| `.\scripts\try-it.ps1 -Account CD5678` | The locked account; the result says it was unlocked. |
| `.\scripts\try-it.ps1 -Account ZZ9999` | An account that does not exist: same answer, no code delivered. |
| `.\scripts\try-it.ps1 -NoBrowser` | Prints the link instead of opening it. |

If Windows PowerShell refuses to run scripts, use
`powershell -ExecutionPolicy Bypass -File .\scripts\try-it.ps1`.

The rest of this document is the same journey by hand, one command at a time, so you can stop, look
and go off the path.

## The steps

### 1. Point at the service and check it is up

```powershell
$base = "http://localhost:5080"
```

```powershell
Invoke-RestMethod "$base/healthz" | Format-List
```

Expect `status : ok` and `standInServices : True`.

### 2. Start a call

```powershell
$id = (Invoke-RestMethod -Method Post "$base/dev/calls").sessionId
```

This is the moment the phone would be answered. `$id` identifies the call from here on.

### 3. Give the account identifier

```powershell
Invoke-RestMethod -Method Post "$base/dev/calls/$id/tools/start_recovery" -ContentType application/json -Body '{"account_identifier":"AB1234"}' | Format-List
```

Expect `status : code_sent`. A six-digit code has been delivered to the mock inbox. It lasts two minutes.

### 4. Read the code from the inbox

```powershell
$code = [regex]::Match((Invoke-RestMethod "$base/dev/inbox/AB1234")[-1].body, '\d{6}').Value; $code
```

This reads the newest inbox message and keeps the code in `$code`. It prints the six digits.
(On a real call the caller reads the code aloud from their inbox; the service itself never sees it.)

### 5. Submit the code

```powershell
Invoke-RestMethod -Method Post "$base/dev/calls/$id/tools/submit_verification_code" -ContentType application/json -Body (@{ code = $code } | ConvertTo-Json) | Format-List
```

Expect `status : verified`.

### 6. Ask for the reset link

```powershell
Invoke-RestMethod -Method Post "$base/dev/calls/$id/tools/request_reset_link" | Format-List
```

Expect `status : link_sent`. The link has been delivered to the same inbox. It lasts ten minutes.

### 7. Open the link in your browser

```powershell
Start-Process (Invoke-RestMethod "$base/dev/inbox/AB1234")[-1].body
```

Your default browser opens the reset form.

### 8. Type a new password in the form

In the browser, type this in **both** boxes and press **Reset password**:

```
Local-demo-passphrase-42
```

The page answers "Your new password was submitted." It does not say the reset is complete: only the
agent says that, in the next step, from the reset system's receipt.

(Any password works if it has at least 12 characters, a letter and a number, and does not contain `AB1234`.)

### 9. Ask the reset system for the result

```powershell
Invoke-RestMethod -Method Post "$base/dev/calls/$id/tools/check_reset_status" | Format-List
```

Expect `status : reset_confirmed`, and guidance that names a ticket such as `TKT-1001`.
This is what the agent would say to the caller.

### 10. See the ticket

```powershell
Invoke-RestMethod "$base/dev/tickets" | Format-List
```

Expect one ticket for this call with `outcome : Resolved` and a `receiptId`.

That is the whole journey. To run it again, go back to step 2: each call needs a new `$id`.

There is no rush between steps beyond the two clocks in the brief: two minutes for the code (steps 3 to 5)
and ten minutes for the link (steps 6 to 8). In a local run a call is otherwise left open for an hour.

## If a step answers something else

| You see | Why | What to do |
|---|---|---|
| `wrong_code` | The code sent was not the one in the inbox (for example a typed placeholder). | Run step 4 again, then step 5. Two different wrong codes close the call. |
| `code_expired` | More than two minutes passed since step 3. | Run the resend command below, then steps 4 and 5. |
| `need_full_code` | `$code` is empty, usually because step 4 was skipped. | Run step 4, then step 5. |
| `not_available` | A step was run out of order. Nothing changed. | Read the `guidance`; it names the step that is due. |
| `verification_exhausted`, `escalated`, `link_expired`, `cancelled`, `closed` | The call is closed. Every later command repeats that outcome. | Start a new call from step 2. |
| `reset_pending` at step 9 | The form has not been submitted yet. | Do step 8, then step 9 again. |
| `policy_rejected` at step 9 | The form refused the password. The link still works. | Type a stronger password in the form, then step 9 again. |
| "This link is not valid or has expired" in the browser | The link is older than ten minutes, already used, or from an earlier call. | Start a new call from step 2. |
| An error that the connection was refused | The service is not running. | Start it as shown under "Before you start". |
| HTTP 404 on `/dev/...` | The service is not in Development mode. | Start it with `--launch-profile http` as shown. |
| HTTP 429 from the form | More than 10 form submissions in a minute. | Wait a minute. |

Resend a code (only while the call is waiting for one):

```powershell
Invoke-RestMethod -Method Post "$base/dev/calls/$id/tools/resend_code" | Format-List
```

See where a call stands at any time:

```powershell
Invoke-RestMethod "$base/dev/calls/$id" | Format-List
```

## Other things to try

Start each of these with a new call (step 2).

**Tool call out of order.** Right after step 2, ask for the link before verifying:

```powershell
Invoke-RestMethod -Method Post "$base/dev/calls/$id/tools/request_reset_link" | Format-List
```

Expect `not_available`. Nothing is sent.

**Half a code.** After step 3:

```powershell
Invoke-RestMethod -Method Post "$base/dev/calls/$id/tools/submit_verification_code" -ContentType application/json -Body '{"code":"four two"}' | Format-List
```

Expect `need_full_code`. No attempt is used.

**Two wrong codes.** After step 3, run these two:

```powershell
Invoke-RestMethod -Method Post "$base/dev/calls/$id/tools/submit_verification_code" -ContentType application/json -Body '{"code":"000001"}' | Format-List
```

```powershell
Invoke-RestMethod -Method Post "$base/dev/calls/$id/tools/submit_verification_code" -ContentType application/json -Body '{"code":"000002"}' | Format-List
```

Expect `wrong_code`, then `verification_exhausted` with an escalation ticket. (If either happens to be the
real code, you get `verified` instead; the odds are two in a million.)

**An account that does not exist.** In step 3 use `ZZ9999` instead of `AB1234`:

```powershell
Invoke-RestMethod -Method Post "$base/dev/calls/$id/tools/start_recovery" -ContentType application/json -Body '{"account_identifier":"ZZ9999"}' | Format-List
```

Expect exactly the same answer as for a real account. No code is delivered anywhere.

**A weak password.** Do steps 2 to 7, type `short1` in both boxes of the form, then run step 9.
Expect `policy_rejected` with the reason and nothing about what was typed. Then do step 8 and step 9.

**A locked account.** Do every step with `CD5678` in place of `AB1234` (steps 3, 4 and 7).
The final guidance says the account was unlocked.

**Ask for a human.** At any point in a call:

```powershell
Invoke-RestMethod -Method Post "$base/dev/calls/$id/tools/escalate" -ContentType application/json -Body '{"reason":"human_requested"}' | Format-List
```

Expect `escalated`, guidance that nobody is on the line, and an Escalated ticket.

**Hang up.** At any point in a call:

```powershell
Invoke-RestMethod -Method Post "$base/dev/calls/$id/hangup"
```

Then look at the tickets (step 10):

- Hung up before step 3: no ticket, because nothing was started.
- Hung up after a code was sent but before the link: an Abandoned ticket.
- Hung up after the link was sent: no ticket yet. The service waits to see whether the reset is finished
  in the browser, and records Resolved or Abandoned once it knows.

## Stopping and cleaning up

- Stop the service with Ctrl-C in its terminal.
- The inbox, issued codes and tickets live in memory and are gone when it stops.
- Sessions are kept in `src/VoiceReset.Api/data/`. Delete that folder for a clean start.

## What this does not exercise

Nothing here places a phone call. Speech, barge-in and the Azure wiring need the sandbox, the phone
number and the interviewer's mock services; see [SETUP.md](SETUP.md).
