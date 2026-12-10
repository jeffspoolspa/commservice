# commsservice — plan

## Slices

1. **Send.** Skeleton, caller keys, SendText and SendEmail with the ledger and idempotency: a port of jpsinternal's
   `src/Comms` sends. Then `src/Comms` in jpsinternal becomes a thin client behind its existing `IComms` and
   `IMessages`, so no other module changes.
2. **Texts and calls in.** RingCentral ingestion of texts and the call log, three months back. Query by number.
3. **Mail in.** The jpsbilling Gmail mailbox, three months back. Query by address. Resend callbacks and suppressions.
4. **Calls out and events.** PlaceCall (RingOut). Events out to callers. Retire the Windmill SMS, email and
   RingCentral scripts.

## Decisions (Carter, 2026-12-10)

- Name `commsservice`; .NET, Postgres, Railway, as the sibling services.
- The service stores its own copy of every communication rather than passing reads through to providers.
- One mailbox to start: `jpsbilling@jeffspoolspa.com`, Gmail, bodies stored.
- Templates and brand stay in jpsinternal.
- "Make a call" is RingOut.
- Backfill three months.
- Marketing mail goes from its own domain with Reply-To the jpsbilling mailbox; no inbox on the marketing domain.

## Open

- The marketing sending domain: a subdomain of jeffspoolspa.com, or a separate domain.
- Who is rung first on PlaceCall: the caller names the staff extension, or a default per office.
- Which events jpsinternal consumes first (a reply opening a Support ticket is the likely one).
