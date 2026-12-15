# Voice-assisted password reset (Azure voice AI exercise)

An inbound phone agent that walks a caller through a password reset for a synthetic account, and a minimal
browser form where the new password is typed. The agent never hears, asks for or repeats a password; the
backend, not the model, decides what is allowed; success is announced only from the reset system's receipt.

- **Stack:** ASP.NET Core on .NET 10, Azure Communication Services Call Automation with bidirectional audio
  streaming, Azure Voice Live for speech-to-speech with tool calls, SQLite for the session store.
- **Start here:** [docs/SETUP.md](docs/SETUP.md) has the commands, configuration names, trust boundaries,
  known limitations, and a plain statement of what has and has not been run.
- **To run it yourself:** [docs/RUN-IT-YOURSELF.md](docs/RUN-IT-YOURSELF.md) goes from a clone to a running
  service in three levels: on your machine, in a container, and in your own Azure with a phone number.

```
dotnet test
dotnet run --project src/VoiceReset.Api --launch-profile http
```

## Layout

| Path | What it is |
|---|---|
| `src/VoiceReset.Api/Recovery` | The state machine (`RecoveryOrchestrator`), the durable store and the reconciler. The policy enforcement point. |
| `src/VoiceReset.Api/Services` | The mock enterprise services as this service sees them (`Contracts.cs`), HTTP adapters for them chosen by configuration (`Http/`, wire format provisional), and in-process stand-ins (`Mock/`). |
| `src/VoiceReset.Api/Voice` | ACS webhooks, the call bridge to Voice Live, the agent's prompt and its tool surface. |
| `src/VoiceReset.Api/Web` | The reset form, and development-only routes for running the journey without a phone. |
| `src/VoiceReset.Api/Web/Demo` | The demo console served at `/demo` in Development: the call, the caller's inbox and the backend's state on one page. |
| `tests/VoiceReset.Tests` | Tests of the above. |
| `scripts/try-it.ps1` | Runs one reset end to end against a local run, with no phone. [docs/TRY-IT-LOCALLY.md](docs/TRY-IT-LOCALLY.md) has the same steps by hand. |
| `scripts/assess.ps1` | Checks a submission JSON against the brief's field rules, then attacks the deployment it names: bad input, failure paths, and scripted test calls. See [docs/SETUP.md](docs/SETUP.md). |
| `docs/submission.template.json` | The submission fields from the brief, to be completed. The completed file is `docs/submission/submission.json`. |

This is an exercise artifact. It is not production-ready and makes no claim to be.
