# commsservice — plan

## Slices

1. **Send.**
   - 1a, built: skeleton, caller keys, SendText and SendEmail with the ledger and idempotency (a port of
     jpsinternal's `src/Comms` sends), and the reads by contact point, by reference and by id.
   - 1b, to do: deploy (Railway service, its database, the provider keys and the Senders as variables, a caller key
     for jpsinternal); then `src/Comms` in jpsinternal becomes a thin client behind its existing `IComms` and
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

- Slice 1b: what becomes of the messages jpsinternal's `comms` schema already holds. `IMessages` reads them today
  (what was said about a lead, an account, a ticket), so they are either copied into this ledger or read from both
  for a while.
- Slice 1b: jpsinternal sends non-transactional mail (quotes, office notices) from its `Comms:QuoteFrom` address.
  Here a send is transactional or marketing; quotes answer a customer's own request, so they would go as
  transactional unless ruled otherwise.
- The office a message is for was a column in jpsinternal; here it is a reference the caller adds, if it wants it.
- The marketing sending domain: a subdomain of jeffspoolspa.com, or a separate domain.
- Who is rung first on PlaceCall: the caller names the staff extension, or a default per office.
- Which events jpsinternal consumes first (a reply opening a Support ticket is the likely one).
