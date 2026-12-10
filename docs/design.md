# commsservice — design

The one door to email, text and calls, as ionservice is to ION and qboservice is to QuickBooks. Callers never learn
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

- **Communication.** Unique on (provider, provider id), so ingesting the same fact twice changes nothing. Immutable
  once ingested. An outbound one carries a lifecycle: Requested → Sent → Delivered, or Failed. A send that failed is
  still a communication, and the caller is given its id.
- **Source** (a Line or a Mailbox). Holds its sync cursor and state. Only its own sync advances the cursor.
- **Suppression.** Made by a STOP reply, a hard bounce, a spam complaint or an unsubscribe. A marketing unsubscribe
  never blocks a transactional send.

## Rules

- Decisions live in the domain: whether a send is allowed, what a provider's answer means, when two records are the
  same communication. The Ledger moves rows; Providers translate.
- Every send carries an `Idempotency-Key`. The same key with the same body replays the first answer; the same key
  with another body is refused.
- A send to a suppressed contact point is refused before any provider is called, and the refusal is recorded.
- A send says whether it is marketing or transactional; the scope of suppression and the Sender follow from that.
- A refused or failed recipient is never written into an error text.
- An email seen twice (sent through Resend, then found in the mailbox) is one communication, matched on its RFC
  Message-ID.

## Use cases

- **Commands:** SendText, SendEmail, PlaceCall. PlaceCall is RingCentral RingOut: it rings a staff extension, then
  connects the customer. It is not an automated voice call.
- **Queries:** communications by phone number or email address, filtered by channel, direction, dates and reference;
  one communication whole.
- **Ingestion:** per Source, on a cursor: RingCentral texts and call log; the Gmail mailbox, inbox and sent. Polling
  first; provider push later. First sync backfills three months.
- **Provider callbacks:** Resend delivery, bounce, complaint and unsubscribe events update the communication and
  make suppressions.
- **Events out:** `communication.received`, `message.delivered`, `message.failed`.

## Ports

| Port | Filled by |
|---|---|
| `IEmailSender` | Resend |
| `IMailboxReader` | Gmail (service account, read-only, the one mailbox) |
| `ITextCarrier` | RingCentral |
| `ICallCarrier` | RingCentral |
| `ILedger` | Postgres |

## API (v1, shape only)

- `POST /v1/texts`, `POST /v1/emails`, `POST /v1/calls`
- `GET /v1/communications?phone=…|email=…&channel=&direction=&since=&until=&reference=&cursor=`
- `GET /v1/communications/{id}`
- `POST /v1/hooks/resend` (provider callbacks)

## Not in v1

Templates and brand (they stay in jpsinternal). Receiving mail through Resend: marketing mail carries the jpsbilling
mailbox as Reply-To, so replies are ingested there. Outlook. Call recordings and transcripts. Automated voice.
