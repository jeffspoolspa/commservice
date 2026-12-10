# commsservice

The one interface to email, text and calls. Other systems send and read communications only through this service's
API, and it is the only system that holds the Resend, Gmail and RingCentral credentials. Design: `docs/design.md`.
Build order and decisions: `docs/plan.md`.

- `src/Domain` — the rules: what a communication is, how a send moves from requested to delivered or failed, when a
  contact point is suppressed, how a repeated send is answered.
- `src/Application` — sends and reads as callers ask for them, ingestion, and the ports Providers and Ledger fill.
- `src/Providers` — the only code that knows Resend, Gmail or RingCentral.
- `src/Ledger` — the only code that knows the database (schema `comms`).
- `src/Service` — the host: the API, caller keys, the ingestion workers.

Secrets are never in the repo: locally `dotnet user-secrets --project src/Service`; in production, Railway variables.
