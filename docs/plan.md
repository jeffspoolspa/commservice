# commsservice — plan

## Slices

1. **Send.**
   - 1a, built: skeleton, caller keys, SendText and SendEmail with the ledger and idempotency, and the reads by
     contact point, by reference and by id.
   - 1b, to do: deploy (Railway service, its database, the provider keys and the Senders as variables), and one
     real text and one real email sent through it.
2. **Texts and calls in.**
   - 2a, built: reading RingCentral's texts and company call log into the ledger, three months back on the first
     read and every few minutes after; a sent text's delivery brought up to date; query by number; `GET /v1/sources`.
     Checked against a stand-in for RingCentral only. The record shapes are from RingCentral's guides.
   - 2b, to do, with 1b: the first read against the real account (`sync texts`, `sync calls`), and the shapes
     corrected where the real answers differ. The call log needs the RingCentral user behind the JWT to be an admin;
     texts are those of that user's extension only.
   - Known gap: a text left `unconfirmed` that did go is seen again as a text nobody asked for; the two are not
     yet matched.
3. **Mail in, callbacks, suppressions.**
   - 3a, built: suppressions (scope marketing or all; made by a hard bounce, a complaint, the provider's own list
     and a STOP reply; set and lifted by callers), the check before every send, and Resend's signed callbacks
     moving an email to delivered or failed. Checked locally with calls signed by a test secret; no real call from
     Resend yet. To turn on: a webhook in Resend pointing at `/v1/hooks/resend`, its signing secret as
     `Providers__Resend__WebhookSecret`.
   - 3b, built: reading the Gmail mailbox (inbox and sent, three months back, bodies kept, attachments not);
     query by address. Checked against a stand-in for Gmail only. To turn on: a Google service account allowed by
     the Workspace admin to read mail (domain-wide delegation, scope `gmail.readonly`), then
     `Providers__Gmail__Mailbox`, `__ServiceAccountEmail`, `__PrivateKey` and `Ingestion__Mailbox=true`.
   - The mailbox's copy of an email this service sent is recognised by recipient, subject and time (ten minutes),
     not by its Message-ID.
   - 3c, built: an email read from a mailbox keeps its Message-ID and those before it, and a send can name the email
     it answers (`inReplyTo`), so the answer lands in the same thread. Mail read before this has none, and is
     answered with a new email.
   - 3d, built: every email has a thread. Resend's callbacks give the Message-ID of what we send, so a customer's
     reply joins the very email it answers. A message in the Resend inbox comes without the ids it answers, so it
     joins a thread only when something names it. The id Resend gives is the one Gmail has for the same email
     (checked 2026-12-30). To confirm with one real reply: that Resend passes our two headers on unchanged.
   - To confirm on the real account: whether a bounce report says which recipient bounced. Until then an email
     with a cc or a blind copy takes only a delivery from a report, and nobody on it is suppressed.
4. **Calls out and events.**
   - 4a, built: PlaceCall (RingOut) as `POST /v1/calls`; the placed call is matched to its call-log record (same
     number, started within ten minutes of the ask) and becomes how it went. Checked with the outbox and a scripted
     RingCentral only; no real call placed.
   - 4b, to do: events out to callers.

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
- Who is rung first on PlaceCall: built as the caller naming a phone (`ring`), else one default
  (`Senders__RingFirst`). A default per office is not built.
