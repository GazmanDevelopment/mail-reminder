# CLAUDE.md

## Project
Mail-to-calendar reminder worker. Full plan: docs/PLAN.md. Implement only the phase I name.

## Non-negotiable rules
- Target net10.0. Nullable enabled. TreatWarningsAsErrors on.
- The LLM is an extractor only: text in, JSON out. Never give it tools, credentials or addresses.
- Graph scopes are exactly: User.Read, Mail.Read, Calendars.ReadWrite, offline_access. Gmail scope is exactly gmail.readonly. Never add scopes.
- Attendee email addresses come only from configuration (Invitees section). Never from extracted data.
- Every calendar write goes through ICalendarSink and must be idempotent (transactionId + extended property).
- DryRun defaults to true. Nothing writes to a calendar unless DryRun is false in config.
- No secrets, tokens or real email content in the repo, logs or test fixtures. Log message IDs and hashes, not bodies.
- Unit tests make no network calls. Use fakes or recorded responses.
- Australian date conventions (dd/mm/yyyy) and the Australia/Sydney time zone everywhere.

## Commands
- Build: dotnet build -warnaserror
- Test: dotnet test
- Extract one email: dotnet run --project src/MailReminder.Cli -- test-extract <path.eml>
