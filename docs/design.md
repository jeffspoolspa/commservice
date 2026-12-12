# commsservice — design

The one door to email, text and calls, for any system that holds a caller key. Callers never learn
that Resend, Gmail or RingCentral exist. Own repo, own Postgres database, one key per caller.

## Boundary

- **Knows:** phone numbers, email addresses, messages, calls, our own lines and mailboxes.
- **Does not know:** accounts, customers, invoices, leads, templates, brand. A caller resolves a customer to contact
  points first, then asks by number or address. A caller renders its own content; the service sends what it is given.
- **References:** a caller may tag a send with opaque `{kind, id}` pairs. The service stores them and filters by them
  and never interprets them.

## Language

| Term | Meaning |
|---|---|
| Communication | One email, text or call, inbound or outbound: the fact as it happened. |
| Channel | Email, Text, Call. |
| Direction | Inbound, Outbound. |
| Contact point | A normalized phone number (E.164) or email address (lower-cased). |
| Line | A RingCentral number we own. |
| Mailbox | An inbox we read. Today one: `jpsbilling@jeffspoolspa.com` (Gmail). |
| Sender | The identity an outbound goes as: a from-address or a line. |
| Reference | A caller's opaque tag on a send. |
| Suppression | A contact point we must not send to, with a scope: marketing, or all. |

## Aggregates

- **Communication.** Unique on (provider, provider id), so ingesting the same fact twice changes nothing. What
  was ingested changes only as the provider's own record does: a text's delivery, a call's recording. An outbound one carries a lifecycle: Requested → Sent → Delivered, or Failed, or Unconfirmed (the
  provider gave no answer we can trust; it may have gone). A send that failed is still a communication, and the
  caller is given its id.
- **Source** (a line's texts, the call log, a Mailbox). Holds how far it has been read. Only its own sync moves
  that, and only past a stretch it read whole; each read starts a little before the last one ended, because a
  provider's history is not final when first read.
- **Suppression.** Made by a STOP reply, a hard bounce, a spam complaint, the provider's own refusal, or a caller
  (an unsubscribe it took, a person's decision). One in force per contact point and scope; a lifted one stays as
  history. A marketing unsubscribe never blocks a transactional send.

## Rules

- Decisions live in the domain: whether a send is allowed, what a provider's answer means, when two records are the
  same communication. The Ledger moves rows; Providers translate.
- Every send carries an `Idempotency-Key`. One key is one communication: the same key with the same body answers
  from the record; the same key with another body is refused.
- A repeat asks the provider again only when that cannot send twice: when the provider did not take the first
  request (nothing was sent), or when the provider itself deduplicates on our key (the email provider does, for a
  day). A text that may have gone is never sent again under its key.
- What a provider's answer means is the domain's to say: 401, 403, 408 and 429 are the request not taken; any other
  4xx is a refusal of the message; no answer, a 5xx, or a success that names no message is Unconfirmed.
- A send to a suppressed contact point is refused before any provider is called, and the refusal is recorded.
  Only the recipient is checked, not a cc.
- A hard bounce, a complaint and the provider's own refusal each suppress everything to that address, not only
  marketing: the provider refuses it from then on, and sending to it again costs the sending domain its standing.
- A provider's report names an email, not which recipient it is about. For an email with more than one recipient
  only a delivery is taken from it, and nobody is suppressed.
- A callback is taken only when its signature is the provider's and it is recent.
- A send says whether it is marketing or transactional, always; it is never guessed. The scope of suppression and
  the Sender follow from that. A purpose with no Sender configured is a send refused.
- A refused or failed recipient is never written into an error text.
- A text we sent is found again in the carrier's history by its provider id and only moves forward (sent, then
  delivered or not); who asked for it and why stay. A text of ours younger than two minutes is left for the next
  read, so it is never taken for one nobody asked for.
- A call we placed and the call the log then shows are one communication. The carrier's id for the request is not
  the log's id for the call, so they are matched: outbound, to the same number, started within ten minutes of the
  ask, ours not yet having an outcome.
- A call is answered, voicemail or missed by the carrier's word for how it ended; a word we do not know is missed,
  and the word is kept.
- An email seen twice (sent through this service, then found in the mailbox as the team's copy) is one
  communication. The copy is recognised by the same recipient and subject within ten minutes and is not held.
- Mail in the mailbox is ours going out when the mailbox filed it as sent or it is from one of our sender
  addresses; anything else came in. The first address it was to is its recipient.

## Use cases

- **Commands:** SendText, SendEmail, PlaceCall. PlaceCall is RingCentral RingOut: it rings a staff extension, then
  connects the customer. It is not an automated voice call.
- **Queries:** communications by phone number or email address, filtered by channel, direction, dates and reference;
  one communication whole.
- **Ingestion:** per Source, on a cursor: RingCentral texts and call log; the Gmail mailbox, inbox and sent. Read in
  rounds, and RingCentral's push (a text arrived, a call ended) brings the next read of that history forward; the
  push carries no record of its own. First sync backfills three months.
- **Provider callbacks:** Resend delivery, bounce, complaint and unsubscribe events update the communication and
  make suppressions.
- **Events out:** `communication.received`, `message.delivered`, `message.failed`.

## Ports

| Port | Filled by |
|---|---|
| `IEmailSender` | Resend |
| `IMailbox` | Gmail (service account, read-only, the one mailbox) |
| `ITextCarrier` | RingCentral |
| `ICallCarrier` | RingCentral |
| `ITextLog`, `ICallLog` | RingCentral (message store, company call log) |
| `ISources`, `ISuppressions` | Postgres |
| `ILedger` | Postgres |

## API

`docs/api.md` is the API as built. Still to come: `POST /v1/calls`.

## Not in v1

Templates and brand (the caller's own; the service sends what it is given). Receiving mail through Resend: marketing mail carries the jpsbilling
mailbox as Reply-To, so replies are ingested there. Outlook. Call recordings and transcripts. Automated voice.
