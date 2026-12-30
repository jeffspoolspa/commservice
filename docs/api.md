# commsservice — the API as its callers see it

Every `/v1` request names its caller with `Authorization: Bearer <key>`; without a key it is answered 401. A key is
made once (see Caller keys, at the end) and only its hash is kept. JSON is camelCase; enums are words (`text`, `sent`).

## Sending

Every send carries an `Idempotency-Key` header (at most 200 characters, the caller's own, built from its own ids).
One key is one communication: repeating a request never sends a second message.

### `POST /v1/texts`

```json
{ "to": "(912) 555-0142", "body": "See you Tuesday.", "purpose": "transactional",
  "reason": "visit_reminder", "actor": "system", "references": [{ "kind": "visit", "id": "E-1" }] }
```

### `POST /v1/emails`

```json
{ "to": "pat@example.com", "subject": "Your invoice", "html": "<p>…</p>", "text": "…",
  "cc": ["sam@example.com"], "purpose": "transactional", "reason": "invoice_sent",
  "references": [{ "kind": "invoice", "id": "INV-1" }] }
```

- `purpose` is required: `transactional` or `marketing`. It picks the sender. The caller does not choose the
  from-address, the reply-to or the team's blind copy; those belong to the sender.
- `reason` is the caller's label for why (the log is filtered by it). `actor` is who asked; the caller's name when
  absent. `references` are the caller's own tags: a kind (lower-case letters, digits, underscores) and an id. They are
  stored and filtered by, never interpreted.
- `inReplyTo` (emails, optional) is the id of the communication this email answers. The email then lands in that
  one's thread in the recipient's mail program. Use the same subject, with `Re: ` before it: some programs start a
  new thread when the subject changes. It can be an email that came in or one this service sent. The Message-ID of a
  sent one is known seconds after it goes; until then, and for mail held from before 2026-12-30, the answer goes as
  a new email in their mail program, though it still shares the `threadId`. 400 `invalid_request` when the id is not
  an email's.
- The service renders nothing. `html`, `text` and `body` go as given.

### `POST /v1/calls`

`{ "to": "912-555-0142", "purpose": "transactional", "ring": "912-555-0199", "reason": "callback", "actor": "…", "references": [] }`

Places a call between a staff phone and the customer: the carrier rings `ring` first, and when that is answered
it rings `to`, who sees our line. `ring` is optional; without it the configured default phone is rung. It is not
an automated voice call.

`sent` means the carrier started ringing. How the call went arrives minutes later from the call log: the same
communication becomes `answered`, `missed` or `voicemail`, with its duration. A call that may have rung is never
placed again under its key, as with a text.

### The answer to a send

The answer is always the communication (the shape under Reading, without its body), whether it went or not:

| Status | The communication is | What the caller does |
|---|---|---|
| 200 | `sent` | Nothing. |
| 422 | `failed`: refused by us (`invalid_phone_number`, `invalid_email_address`, `sender_not_configured`, `suppressed`) or by the provider (`provider_refused`) | Fix the cause and send under a new key. The same key answers the same failure. |
| 503 | `failed` with `provider_not_taken`: the provider did not take the request (a key, a permission, throttling); nothing was sent | Repeat with the same key; it is sent then. |
| 503 | `unconfirmed`: the provider gave no answer we can trust; it may have gone | An email: repeat with the same key (the provider deduplicates on it for a day). A text: the repeat answers the same and sends nothing, because the carrier does not deduplicate; send under a new key only if a second text is acceptable. |

And, with nothing recorded:

| Status | Code | Meaning |
|---|---|---|
| 400 | `idempotency_key_required` | No `Idempotency-Key`, or one over 200 characters. |
| 400 | `invalid_request`, `invalid_reference` | The request is not a message: no body, no subject, no purpose, a cc that is not an address, a reference that is not one. |
| 409 | `in_progress` | The first request under this key is still running. |
| 422 | `idempotency_mismatch` | This key was already used for a different send. |

`failure` is our code and never repeats the recipient. The provider's own words are kept and shown only as
`providerDetail` on `GET /v1/communications/{id}`; they can name the recipient, so do not log them.

## Reading

### `GET /v1/communications/{id}`

One communication whole:

```json
{ "communication": { "id": "…", "channel": "email", "direction": "outbound", "purpose": "transactional",
    "status": "sent", "from": "…", "to": "pat@example.com", "subject": "Your invoice", "provider": "resend",
    "providerId": "…", "failure": null, "reason": "invoice_sent", "actor": "…", "caller": "…",
    "references": [{ "kind": "invoice", "id": "INV-1" }], "occurredAt": "…", "sentAt": "…", "deliveredAt": null,
    "durationSeconds": null, "callResult": null, "recordingId": null, "ring": null, "callProgress": null, "threadId": "…" },
  "html": "<p>…</p>", "text": null, "body": null, "cc": [], "bcc": [], "replyTo": "…", "fromName": "…",
  "providerDetail": null }
```

`body` is a text's; `html` and `text` are an email's. 404 `not_found` when there is none.

`threadId` is shared by the emails that answer one another, ours and theirs, by the ids their mail programs give
them, never by subject. An email that answers none held starts a thread. It is null for a text or a call. It can
change once, soon after an email is first seen, when an earlier one is found to belong with it: ask with the id of a
communication you know, and take its thread from the answer, rather than keep it.

`occurredAt` is when it happened: when a send was asked for, when a text arrived, when a call started.

| `status` | |
|---|---|
| `requested`, `sent`, `delivered`, `failed`, `unconfirmed` | Something we sent, or a text sent from the carrier's own app. `delivered` and a `failed` with `not_delivered` come from the carrier's record, minutes after the send. |
| `received` | A text or an email that came in. |
| `answered`, `missed`, `voicemail` | A call, either direction. `callResult` is the carrier's own word for how it ended, `durationSeconds` its length, `recordingId` the carrier's id of the recording when there is one. |

A call placed through `POST /v1/calls` is `sent` from the moment the carrier takes it until the carrier's log says
how it went. While it is `sent`, `callProgress` says how far it has got, a few seconds behind the call:

| `callProgress` | |
|---|---|
| `null` | Just placed, or a call this service did not place. |
| `ringingFirst` | The carrier is reaching the phone rung first (`ring`). |
| `ringingTo` | That phone answered; the carrier is reaching `to`. |
| `connected` | Both answered. |
| `ended` | Over. When a phone was not reached, `callResult` is the carrier's word for why (`NoAnswer`, `Busy`, `Rejected`, …). |

It only moves forward, and each move is a `communication.updated` notice. The carrier can stop reporting a call's
progress while the call is still going on; `callProgress` then stays where it was. Either way the log settles the
call shortly after it ends: `status` becomes `answered`, `missed` or `voicemail`, `callProgress` `ended`, and
`durationSeconds`, `callResult` and `recordingId` are the log's.

Mail read from the mailbox has `provider` `gmail`: `received` when it came in, `sent` when it was sent from the
mailbox or is the team's copy of an email one of our sender addresses sent. Its `from` and `to` are the addresses,
so a search by `email` finds it in either direction; attachments are not kept. The mailbox's copy of an email this
service itself sent is not held a second time.

What nobody asked this service to send (mail read from the mailbox, a text that came in, a call, a text typed in the carrier's app) has null
`purpose`, `reason`, `actor` and `caller`. A party that is not a phone number is shown as the carrier gave it; an
extension is `ext:101`.

A call that was recorded has a `recordingId`, and once it has been transcribed its `transcript`: what was said, one
paragraph per turn, each beginning `Speaker A:` or `Speaker B:` (the transcriber tells the voices apart; it does not
know who they are). `transcript` is null until then, and stays null for a call that was not recorded. A recording
over fifteen minutes is transcribed in pieces, and the voices are told apart afresh in each: its turns begin
`Speaker A (part 1):`, and A of one part is not known to be A of the next. When a recording could not be transcribed,
`transcriptFailure` says why in a word or two (`recording_gone`, `transcriber 400 …`).

With the transcript come `turns`, the same turns as data, and `transcriptModel` and `transcribedAt`:

```json
"turns": [
  { "speaker": "A", "side": "us", "name": "Sam", "text": "Thanks for calling.", "start": 0.0, "end": 2.4 },
  { "speaker": "B", "side": "customer", "name": null, "text": "Hi, my pump is loud.", "start": 2.6, "end": 5.1 }
]
```

`speaker` is the transcriber's label, as in `transcript` without the word "Speaker". `start` and `end` are seconds
into the recording. `side` and `name` are null until the call has been digested.

Once a transcript has been read, the call has a `digest`:

```json
"digest": {
  "summary": "The customer's pump is loud. Sam booked a visit for Friday.",
  "topics": ["repair", "scheduling"],
  "speakers": [ { "speaker": "A", "side": "us", "name": "Sam" }, { "speaker": "B", "side": "customer", "name": null } ],
  "reached": "person",
  "followUp": true,
  "followUpNote": "Visit on Friday.",
  "model": "…", "at": "2026-12-11T20:00:00Z"
}
```

- `side` is `us`, `customer` (the other party, whoever they are), `automated` (a menu, a hold message, a voicemail
  greeting) or `unknown`. `name` is given only when it was said in the call.
- `reached` is what the one who rang got: `person`, `voicemail`, `menu` or `nobody`. The carrier cannot tell a call
  that was answered from one that reached the other side's voicemail; this can.
- `topics` come from the service's own list, plus `other`.

A digest is a model's reading of the transcript, not a record: treat it as a good guess. It is null until made, and
`digestFailure` says why in a word or two when it could not be.

### `GET /v1/communications/{id}/recording`

The carrier's recording of a call, as audio (`audio/mpeg`). It is fetched from the carrier when asked for; nothing
is kept here. 404 `no_recording` when the call was not recorded or the carrier no longer has it; 502 when the
carrier did not give it.

### `GET /v1/communications`

Communications with a contact point, tagged with a reference, or of one thread, newest first, without bodies.

| Parameter | |
|---|---|
| `phone` or `email` | The contact point, in any usual spelling; matched normalized against sender and recipient. Not both. |
| `reference` | `kind:id`. |
| `thread` | A `threadId`: every email of that thread. |
| `channel`, `direction` | `email`, `text`, `call`; `inbound`, `outbound`. |
| `since`, `until` | Timestamps; from `since`, before `until`. |
| `limit` | Default 50, at most 200. |
| `cursor` | The `next` of the page before. |

At least one of `phone`, `email`, `reference` and `thread` is required. The answer is `{ "communications": […], "next": "…" }`;
`next` is null on the last page.

### `GET /v1/sources`

How far each provider history has been read, so a caller knows what a search can show:

```json
[{ "key": "ringcentral:texts", "readThrough": "…", "lastRunAt": "…", "lastFailure": null },
 { "key": "ringcentral:calls", "readThrough": "…", "lastRunAt": "…", "lastFailure": null },
 { "key": "gmail:mailbox", "readThrough": "…", "lastRunAt": "…", "lastFailure": null }]
```

Texts, calls and mail are read every few minutes, so a search is behind the carrier by that much. `readThrough` null
means that history has never been read; `lastFailure` is why the last read stopped, and clears on the next good one.

## Suppressions

A suppressed contact point is not sent to: the send is recorded as `failed` with `suppressed` (422) and no provider
is asked. Scope `all` stops every send; scope `marketing` stops only sends with purpose `marketing`.

The service makes suppressions itself, always of scope `all`:

| `cause` | Made when |
|---|---|
| `bounce` | The email provider reports a hard bounce. |
| `complaint` | The recipient marked an email as spam. |
| `provider_list` | The email provider refused the address from its own list. |
| `stop_reply` | A text came in that is only STOP (or STOPALL, UNSUBSCRIBE, CANCEL, END, QUIT). START, UNSTOP or YES lifts it. |

The three from email are made only for an email with one recipient. The provider's report does not say which
recipient it is about, so for an email with a cc or a blind copy nobody is suppressed and only a delivery is taken.

### `GET /v1/suppressions?phone=…` or `?email=…`

The suppressions in force for one contact point:
`[{ "contactPoint": "pat@example.com", "scope": "all", "cause": "bounce", "at": "…", "communication": "…", "note": null }]`.
`communication` is the id of the communication that made it.

### `POST /v1/suppressions`

`{ "email": "pat@example.com", "scope": "marketing", "cause": "unsubscribe", "note": "footer link" }`, or `phone`
in place of `email`. `scope` is required. `cause` is `unsubscribe` or `manual` (the default). The answer is the
suppression; when one of that scope is already in force, the one that stands.

### `DELETE /v1/suppressions?phone=…` or `?email=…`

Lifts every suppression in force for the contact point: `{ "lifted": 1 }`. The email provider keeps its own list;
lifting here does not take an address off it.

## Provider callbacks

`POST /v1/hooks/resend` is for the email provider, not for callers: no caller key, and a call is taken only when
its signature is the provider's (401 otherwise; 503 while no signing secret is configured). It moves an email to
`delivered`, or to `failed` with `not_delivered`, and makes the suppressions above.

## Webhooks

A caller is told of what happens, the moment the service knows it, at an address it names.

### `POST /v1/webhooks`

`{ "url": "https://leads.example.com/hooks/comms", "events": ["communication.received"] }` answers 201 with
`{ "id": "…", "url": "…", "events": […], "createdAt": "…", "secret": "whsec_…" }`. The `secret` is shown only
here: keep it. `url` is a public https address. `events` is optional; without it every event is sent. At most ten
webhooks per caller. `GET /v1/webhooks` lists the caller's own (no secrets); `DELETE /v1/webhooks/{id}` ends one.

| Event | When |
|---|---|
| `communication.received` | A text, an email or a call came in. |
| `communication.recorded` | Something of ours that this service was not asked to send was found at a provider: a text typed in the carrier's app, a call a desk placed, mail sent from the mailbox. |
| `communication.updated` | A communication's status moved: `delivered`, `failed`, `answered`, `missed`, `voicemail`. Or a call placed through this service got further (`callProgress`). The move a send's own answer already told its caller is not repeated. |
| `call.transcribed` | A call has its transcript. |
| `call.digested` | A call has its digest. |

Each notice is a POST of JSON:

```json
{ "id": "…", "type": "communication.received", "createdAt": "2026-12-11T20:00:00Z",
  "communication": { "id": "…", "channel": "text", "direction": "inbound", "status": "received",
                     "from": "+19125550142", "to": "+19125550100", "occurredAt": "…" } }
```

`communication` is the shape under Reading, without its body: read `GET /v1/communications/{id}` for the text of
a message, a transcript or a digest. The same `id` comes again when a notice is repeated, so a receiver that keeps
the ids it has handled handles each once.

- **Checking it is ours.** Notices are signed as the Standard Webhooks specification says, so any of its libraries
  checks one with the secret: headers `webhook-id`, `webhook-timestamp` (seconds) and `webhook-signature`
  (`v1,` then the base64 HMAC-SHA256 of `id.timestamp.body`, keyed with the secret's bytes after `whsec_`).
- **Answering.** Any 2xx within ten seconds takes the notice. Anything else, and it is sent again after 5 seconds,
  30 seconds, 2 minutes, 10 minutes, 1 hour, 6 hours and 24 hours, then given up. Redirects are not followed.
- **Order.** One webhook's notices go in the order they were made; one that fails holds back those behind it.
- **How soon.** A notice goes within a couple of seconds of the service knowing. Delivery reports of email are
  known at once. Texts, calls and mail that come in are known when the provider's history is next read, which is
  every few minutes (`GET /v1/sources`).
- **History.** Nothing is said of a communication more than a day old, so reading old history back in sends nothing.

## Caller keys

For whoever runs the service, not for callers. These exist only when `Admin__Key` (32 characters or more) is set
where the service runs; they take `Authorization: Bearer <admin key>`, and answer 404 when no admin key is set.

### `POST /admin/callers`

`{ "name": "billing" }` → `{ "name": "billing", "key": "comms_…" }`. The key is in this answer once and nowhere
else. 409 when a caller of that name already holds a key.

### `DELETE /admin/callers/{name}`

Revokes that caller's key: 204, or 404 when no caller of that name holds one. A revoked key can still be taken for
up to a minute.
