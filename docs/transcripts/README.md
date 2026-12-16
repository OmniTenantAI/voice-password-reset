# Call transcripts

One text file for each call the voice agent answered, named by when the call started (UTC) and the last six
characters of its session id.

They are redacted before they are kept. The caller's line that gave the **account identifier** or the
**verification code** is replaced whole, for example `[redacted: the caller gave a verification code]`. Every
figure, anything spelled out, email addresses, links and any line that mentions a password are removed too, and
nothing a caller says is written down once the reset link has been sent. The removal is pattern matching on what
the speech service heard, not a guarantee, so each file is read before it is committed.

- A service run from a clone (Development) writes its files here itself when each call ends
  (`Voice__TranscriptFolder`).
- A hosted service has no copy of this repository to write to. `scripts/save-transcripts.ps1` reads its calls
  and writes the same files here; add `-Watch` to keep it running during a demo.

Both cover calls with audio. Steps driven by hand from the demo console are not calls and leave no file.
