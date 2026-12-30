# Evaluation corpus format

The corpus is the set of `.eml` and Outlook `.msg` files that `eval` runs the extractor against, plus the correct answer for each one.
The whole `corpus/` folder is gitignored. Never commit real emails.

## File types

`eval`, `test-extract` and `replay` accept `.eml` (read with MimeKit) and Outlook `.msg` (read with MsgReader).
`.msg` files don't keep the original raw headers, so the SMTP sender address, date, subject, body, attachments
and message class are used. A `.msg` with a meeting-request message class is treated as a native invite.
Forwarded emails (`FW:` / `Fwd:`) show you as the sender and don't represent real inbound mail, so avoid them
for the real set unless you want to test that case.

## Layout

`eval <corpusDir>` finds every `expected.yaml` under the directory. Each folder containing one is a **set**, and
file names in that `expected.yaml` are relative to that folder. Results are reported per set.

```text
corpus/
  real/
    expected.yaml
    2026-11-03-origin-bill.eml
  synthetic/
    expected.yaml
    appt-01-dentist-plain.eml
```

Real and synthetic emails are kept in separate sets because synthetic emails are cleaner than real ones and
flatter the score. The phase 2 gate (precision, date match, spouse false positives) applies to the `real` set.

## expected.yaml

A map from file name to the expected result for that email.

```yaml
appt-01-dentist-plain.eml:
  note: "Plain text confirmation"        # optional, free text, shown in the per-file diff
  items:
    - kind: appointment                  # required: bill | appointment
      start: "2027-01-15T10:30"          # appointments: required, local time, YYYY-MM-DDTHH:mm
      end: "2027-01-15T11:30"            # optional: only compared when present
      location_contains: "12 Example"    # optional: case-insensitive substring of the extracted location
      invite_spouse: false               # optional, default false
      validation: accepted               # optional: accepted | review. Only checked when present
      counterparty: "Bright Dental"      # optional, informational only, not scored

noise-01-newsletter.eml:
  items: []                              # nothing should be extracted

bill-01-energy.eml:
  items:
    - kind: bill
      due_date: "2027-01-15"             # bills: required, YYYY-MM-DD
      amount: 1234.50                    # optional: compared when present
      reference: "INV-20270042"          # optional: compared ignoring spaces and case
      invite_spouse: false

appt-14-native-invite.eml:
  outcome: skipped_native_invite         # optional: items (default) | skipped_native_invite
  items: []
```

Rules:

- **Quote date and time values.** Unquoted `2027-01-15T10:30` is read by YAML as a timestamp.
- **`start` / `due_date` are exact.** Date and time must match to the minute.
- **All-day events** (a date, or a range of dates, with no time) are written with `start` at midnight, for
  example `"2027-01-23T00:00"`. For a range, `end` is midnight at the start of the day after the last day:
  18 to 20 January 2027 is `start: "2027-01-18T00:00"` and `end: "2027-01-21T00:00"`.
- **Optional fields are only compared when present.** Leave out `end`, `amount`, `reference` or
  `location_contains` where the email doesn't make the answer clear.
- **Sender checks.** Exported emails carry no verification result, so `eval` treats every corpus email as coming from a
  verified sender. Whether an invite is blocked because a sender failed verification is covered by the adversarial
  fixtures in `tests/fixtures/injection`, not by `eval`.
- **"Today".** `eval` sets "today" and "received" from the email's `Date:` header, so relative dates
  ("tomorrow", "next Tuesday") have a fixed answer. An optional `today: "YYYY-MM-DD"` on a file overrides it.
- **`invite_spouse: true`** means the spouse should end up invited to this item, either because the email says the
  partner should attend or be involved, or because the sender is on `Invitees.Spouse.AlwaysInviteSenders` in your
  local config. `eval` counts it as met when the model flagged it or the policy resolved a spouse invite.
  Whether an invite is actually sent for the text route also depends on the trusted sender list.
- **Every `.eml` or `.msg` file in the folder should have an entry.** `eval` warns about files with no entry and entries
  with no file.

## Scoring

`eval` pairs each extracted item with an expected item in the same file: same `kind`, nearest date, each expected
item used once. An extracted item is **correct** when it is paired and its date or start matches exactly, and
every optional field given in the expected item also matches.

| Metric | Definition |
| --- | --- |
| Precision | Correct items among those the validator **Accepted** ÷ all Accepted items |
| Recall | Expected items paired with an extracted item that is Accepted or Review ÷ all expected items |
| Date exact-match | Paired items whose date or start matches exactly ÷ all paired items |
| Spouse false positives | Items the validator did not reject that have `invite_spouse` true, or a resolved spouse invite, where the expected item has `invite_spouse: false` (including items with no expected pair) |
| Spouse misses | Expected `invite_spouse: true` items the model did not flag (reported, not part of the gate) |
| Outcome mismatches | Files where `outcome` differs (for example a native invite that wasn't skipped) |

Rejected items are not counted in any metric, since nothing is written for them. They are tallied separately.

Gate for the real set: precision at least 95%, date exact-match 100%, spouse false positives 0.

## Running it

```text
dotnet run --project src/MailReminder.Cli -- check-corpus corpus
dotnet run --project src/MailReminder.Cli -- test-extract corpus/synthetic/appt-01-dentist-plain.eml
dotnet run --project src/MailReminder.Cli -- eval corpus --set synthetic
dotnet run --project src/MailReminder.Cli -- eval corpus --set real --model gemma4:12b-it-q8_0,qwen3.5:9b-q8_0 --report-timing
```

- `check-corpus` loads every file and checks every `expected.yaml`. It needs no model and prints counts only.
- Settings come from `src/MailReminder.Cli/appsettings.json`, then `appsettings.Local.json` next to it (gitignored).
  Put your real Ollama address there:

  ```json
  { "Ollama": { "BaseUrl": "http://<your-ollama-host>:11434" } }
  ```

  Add `Invitees.TrustedSenders` and `Invitees.Spouse.Aliases` there too, so `eval` resolves invites the way the
  worker will. Rebuild after creating the file, because it is copied to the output folder.
- `--model` takes a tag, a comma-separated list, or can be repeated. Each model is loaded, timed and scored in turn,
  and a comparison table is printed at the end. `--report-timing` adds load time and per-email latency.
- `test-extract` and `eval` print the model's extracted fields and a short excerpt (at most 200 characters) around
  the date text. They never print email bodies.
