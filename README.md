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

- `docs/api.md` — the API as its callers see it.

Secrets are never in the repo: locally `dotnet user-secrets --project src/Service`; in production, Railway variables
(`ConnectionStrings__Ledger`, `Providers__Resend__ApiKey`, `Providers__RingCentral__ClientId`,
`Providers__RingCentral__ClientSecret`, `Providers__RingCentral__Jwt`, and who we send as: `Senders__Transactional__Address`,
`__Name`, `__ReplyTo`, `__Bcc__0`, the same under `Senders__Marketing__`, and `Senders__TextLine`;
`Senders__RingFirst` for the staff phone a placed call rings first;
`Providers__Resend__WebhookSecret` for Resend's callbacks on `/v1/hooks/resend`). A sender that is
not set leaves that kind of send refused; one that is set but is not an address stops the service at start.

What is not a secret (senders, the mailbox address, the ingestion switches) is kept in `src/Service/settings.json`
and changed by a merge; only keys, tokens and passwords are variables. A variable still wins over the file.

RingCentral is asked to call `/v1/hooks/ringcentral` when a text arrives or a call ends (`Push` in `settings.json`,
and `Providers__RingCentral__HookToken`, a word of our own making it sends back so we know the call is its). Each
call only brings the next read forward: a text is held within seconds and a call shortly after it ends, instead of
at the next round. Without it nothing is lost; the rounds still read everything.

A call placed through the service is followed while it is going on (`CallWatch` in `settings.json`): RingCentral is
asked every few seconds where the call has got, and that is held as its `callProgress`.

Reading RingCentral's texts and call log is off until `Ingestion__Enabled=true`, and reading the mailbox until
`Ingestion__Mailbox=true` (with `Providers__Gmail__Mailbox`, `__ServiceAccountEmail`, `__PrivateKey`); then they run
every `Ingestion__EveryMinutes` (5). The first read goes back three months. An inbox Resend keeps for us
(`Providers.Resend.Inbox` in `settings.json`) is read the same way, as a second mailbox; that needs a Resend key
that may read, not only send.

Recorded calls are transcribed, newest first, once `Transcription.Enabled` is true in `settings.json` and
`Providers__OpenAI__ApiKey` is set: each recording is fetched from RingCentral and sent to OpenAI, and the text is
kept with the call. A recording over fifteen minutes is sent in pieces; several recordings are worked on at once
(`Transcription.Together`). The turns are kept with their times in the recording.

Each transcript is then read by a general model (`Digest` in `settings.json`, same key): a short summary, topics
from the list there, whose side each speaker is on (us, customer, automated) with a name when one was said, what
the one who rang reached (a person, voicemail, a menu), and whether something is owed after the call. The digest is
kept apart from the transcript; after changing the topics or the model, raise `Digest.Version` and every call is
read again, without any recording being transcribed again.

Callers can be told of events as they happen (`/v1/webhooks`, see `docs/api.md`): a notice is queued in the same
database write that changes a communication, and delivered signed, with retries, by a worker (`Notices` in
`settings.json`).

Caller keys are issued and revoked over `/admin/callers` with `Admin__Key` (see `docs/api.md`), or by command.

Commands: `callers add <name>` (prints a key once), `callers revoke <name>`, `sync texts`, `sync calls` and `sync mail` (one read
to the present, by hand). The service applies its own migrations
on start and runs as one replica. Logs are one JSON object per line, with the caller in scope; no log line carries a
recipient.

Local runs: set `Providers:Outbox` to a folder and nothing is sent; each message is written there as a file.
Tests: `dotnet test`. The ledger's tests run only when `COMMS_TEST_DATABASE` names a scratch Postgres
(`Host=…;Database=…`); they migrate it and write to it.
