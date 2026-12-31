# Mail Reminder

Turns the bills and appointments that arrive by email into reminder events in your Outlook calendar, using a language model that runs on your own hardware.

You could make those events by hand. This does it for you: it reads the mail, finds the due dates and booked times, and puts them in your calendar with reminders already set. Nothing is sent to a cloud AI service. The model runs on your own [Ollama](https://ollama.com) server, so your mail never leaves your network except to the mail and calendar providers you already use.

## What it does

- **Reads mail** from a Microsoft 365 / Outlook.com mailbox (Microsoft Graph) and from Gmail accounts (Gmail API, or IMAP as a fallback). Mail access is read-only.
- **Finds bills and appointments.** A local model (tested with Gemma 4 12B on Ollama) reads each email that passes a cheap pre-filter and returns JSON: what it is, the date, the amount, a reference.
- **Checks the answer with plain code.** Dates, amounts and sources are validated before anything is written. Anything doubtful goes to a "Review" category instead of being trusted.
- **Writes calendar events** to the Outlook calendar with reminders: a bill gets a reminder at 09:00 two days before it is due, and an appointment gets reminders a week, a day and an hour ahead. Writing is idempotent, so a retry or a restored database never creates a duplicate.
- **Spots repeats.** A booking followed by its confirmation, or the same bill worded two ways, becomes one event.
- **Can invite other people, from a list you set.** A partner can be invited when an email asks for them to attend, and a work calendar can get appointments that fall in working hours. Both are off until you turn them on.
- **Tells you when something is wrong.** An optional phone alert through [ntfy](https://ntfy.sh) and a once-a-day digest.
- **Has an optional web page** (off by default, read-only) that lists the mail it has looked at, what it decided and why, with filters.

## How it stays safe

The design assumes email is hostile and a language model can be fooled by it.

- **The model only reads and answers.** It gets text in and gives JSON out. It has no tools, credentials or addresses, so an email that says "ignore your instructions" has nothing to act on.
- **Invitees come only from your settings.** An address in an email can never become an attendee.
- **Shadow mode first.** `DryRun` is on by default: the app does everything except write to the calendar, and the web page shows what it would have done. Switch it off only after reviewing that.
- **Minimal permissions.** Microsoft Graph: `User.Read`, `Mail.Read`, `Calendars.ReadWrite`, `offline_access`. Gmail: `gmail.readonly`. Nothing else is ever requested.
- **No mail content in logs.** Logs carry message ids and hashes, not subjects, senders or bodies. A test fails if a log call mentions them.
- **Secrets stay out of the repo.** Tokens live in files on the host, encrypted where the platform allows. Your own emails and settings are never committed.

## How it works

```
mail source ──► skip native invites ──► pre-filter ──► Ollama extractor (text in, JSON out)
                                                              │
calendar  ◄── idempotent write ◄── invite policy ◄── validate ◄┘ dedupe
```

It polls every 10 minutes, remembers its place per account, and keeps its state in a small SQLite database. If Ollama is down or slow, mail simply stays pending and is tried next cycle. If other apps share your Ollama server, an optional setting makes it wait while another model is loaded instead of pushing it out of memory.

## Getting started

You need: a .NET 10 SDK to build, an Ollama server with a suitable model pulled, and an app registration for each Microsoft account (and a Google Cloud project for Gmail).

```
dotnet build -warnaserror
dotnet test
```

Try the extractor on one saved email, without touching any mailbox or calendar:

```
dotnet run --project src/MailReminder.Cli -- test-extract path/to/email.eml
```

It prints what the model found, whether validation accepts it, who would be invited and why not.

The intended home is a container on a home server. The full walkthrough, written for TrueNAS but applicable to any Docker host, is in [docs/TRUENAS-SETUP.md](docs/TRUENAS-SETUP.md).

## Documentation

| | |
| --- | --- |
| [docs/TRUENAS-SETUP.md](docs/TRUENAS-SETUP.md) | Install, settings, sign-in, shadow mode, going live, invites, upgrades, troubleshooting |
| [docs/ENTRA-SETUP.md](docs/ENTRA-SETUP.md) | Registering the Microsoft app |
| [docs/GOOGLE-SETUP.md](docs/GOOGLE-SETUP.md) | Adding a Gmail account |
| [docs/NTFY-SETUP.md](docs/NTFY-SETUP.md) | Phone alerts |
| [docs/corpus.md](docs/corpus.md) | The test corpus and the `eval` command |
| [docs/PLAN.md](docs/PLAN.md) | The design and the reasoning behind it |

## Command line

`MailReminder.Cli` is the toolbox for setup and checking:

| Command | Purpose |
| --- | --- |
| `test-extract <file>` | Run the extractor on one `.eml` or `.msg` and explain the result |
| `eval <dir>`, `check-corpus` | Score the model against a set of emails with known answers (precision, recall, date accuracy) |
| `auth`, `import-token` | Sign in to Microsoft or Google |
| `calendar-check`, `calendar-selftest` | Prove calendar access works before going live |
| `replay` | Preview or write one earlier message |
| `health` | The container health check |

## Accuracy

The extractor is scored with `eval` against a corpus of emails with the correct answers recorded. A prompt or model change should not ship unless precision stays at or above 95%, every date is exact, and there are no wrong partner invites. Real emails are never committed; the repo carries synthetic ones.

Known limit: a model this size can skip an appointment that is dated the same day the email arrives when the email is very terse (just a date and times). A full sentence is enough.

## Project layout

```
src/MailReminder.Core            rules: pre-filter, validation, invite policy, dedupe, the cycle
src/MailReminder.Infrastructure  Graph, Gmail, IMAP, Ollama, SQLite, ntfy
src/MailReminder.Worker          the service
src/MailReminder.Cli             the command-line tool
src/MailReminder.Web             the optional processed-mail page
tests/                           unit tests, no network calls
corpus/synthetic                 made-up emails with expected results
deploy/                          Dockerfile and compose file
```

## Status

A personal project, built to scratch my own itch and shared as it is. It works for the author's setup (an Australian household, Microsoft 365, TrueNAS, Ollama on a local GPU box), and the date conventions and time zone (dd/mm/yyyy, Australia/Sydney) reflect that. Expect to adapt it to yours.

## Licence

[MIT](LICENSE)
