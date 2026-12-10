# commsservice — plan

## Slices

1. **Send.**
   - 1a, built: skeleton, caller keys, SendText and SendEmail with the ledger and idempotency, and the reads by
     contact point, by reference and by id.
   - 1b, to do: deploy (Railway service, its database, the provider keys and the Senders as variables), and one
     real text and one real email sent through it.
2. **Texts and calls in.** RingCentral ingestion of texts and the call log, three months back. Query by number.
3. **Mail in.** The jpsbilling Gmail mailbox, three months back. Query by address. Resend callbacks and suppressions.
4. **Calls out and events.** PlaceCall (RingOut). Events out to callers.

## Decisions (Carter, 2026-12-10)

- Name `commsservice`; .NET, Postgres, Railway, as the sibling services.
- The service stores its own copy of every communication rather than passing reads through to providers.
- One mailbox to start: `jpsbilling@jeffspoolspa.com`, Gmail, bodies stored.
- The service is client-agnostic: it knows callers only by their keys, and nothing in it is shaped by one caller.
  Moving a system onto it is that system's work.
- Templates and brand are the caller's own; the service sends rendered content.
- "Make a call" is RingOut.
- Backfill three months.
- Marketing mail goes from its own domain with Reply-To the jpsbilling mailbox; no inbox on the marketing domain.

## Open

- The marketing sending domain: a subdomain of jeffspoolspa.com, or a separate domain.
- Who is rung first on PlaceCall: the caller names the staff extension, or a default per office.
