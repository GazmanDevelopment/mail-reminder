# Deploying MailReminder on TrueNAS

This page takes you from an empty TrueNAS box to a worker polling your mailbox in shadow mode, and then through the later steps: calendar writes (section 8), invites (section 8), Gmail accounts, OCR for scanned PDFs, the daily digest and JSON logs. The worker reads mail and records what it would do. While `Worker.DryRun` is `true` (the default) it writes nothing to any calendar, and no invite goes out until you switch a role on.

**Already running an earlier version (v0.3.0 was the shadow-mode build)?** Skip to section 9a (from v0.3.0), 9b (from v0.7.1), 9c (from v0.8.0), 9d (from v0.8.1), 9e (from v0.8.2), 9f (from v0.9.0), 9g (from v0.10.0), 9h (from v0.11.0) or 9i (from v0.12.0). They list exactly what changed and what to do. This page was first written for v0.3.0 and has been brought up to v0.13.0.

What was tested: the same Dockerfile and compose settings (non-root user 568, read-only root filesystem, all capabilities dropped) were run on Docker Desktop for the shadow-mode build, including sign-in, restarts and a mid-cycle kill. The OCR tools added in v0.7.0 (Tesseract and `pdftoppm`) have **not** been run yet: the unit tests use stand-ins for them. Section 6 has a short check that proves they work in your container. The TrueNAS-specific parts below (menu names, app naming) were written from documentation, not from a TrueNAS box, so treat the UI labels as a guide. They change between TrueNAS versions.

## 0. Before you start

- [ ] TrueNAS SCALE 24.10 or later (custom apps are Docker Compose based).
- [ ] The Entra app registration exists and you have its **application (client) ID** and, for a Microsoft 365 mailbox, your **tenant ID**. See [ENTRA-SETUP.md](ENTRA-SETUP.md).
- [ ] Ollama is reachable from the NAS and has the model installed. From the TrueNAS shell:

  ```
  curl -s http://<ollama-host>:11434/api/tags
  ```

  The reply should list `gemma4:12b-it-q8_0` (or whichever tag you configure). On the Ollama host, `OLLAMA_HOST=0.0.0.0` makes it listen on the LAN, and its firewall should allow the LAN only.
- [ ] A release tag exists in Git (this page uses `v0.13.0`). You build from a tag, never from `main`.
- [ ] You know your pool name. The examples use `tank`. Change the paths if yours differs.

## 1. Create the dataset

1. In the TrueNAS UI go to **Datasets**, select your pool, then **Add Dataset**.
2. Name it `apps/mail-reminder` (create `apps` first if it doesn't exist). Result: `tank/apps/mail-reminder`.
3. Under encryption, leave it **on**. This is the main protection for the token cache and the database.
4. Open the **Shell** (System > Shell, or SSH) and create the folders:

   ```
   cd /mnt/tank/apps/mail-reminder
   sudo mkdir config data keys secrets
   sudo chown -R 568:568 /mnt/tank/apps/mail-reminder
   sudo chmod 700 keys secrets data
   sudo chmod 755 config
   ```

   | Folder | Holds | Container access |
   | --- | --- | --- |
   | `config/` | `appsettings.json` (your settings) | read-only |
   | `data/` | SQLite database, heartbeat file | read-write |
   | `keys/` | encrypted token cache, Data Protection key ring | read-write |
   | `secrets/` | optional `ntfy-token.txt`; for Gmail, `google-client.json` or `imap-<id>.txt` (see [GOOGLE-SETUP.md](GOOGLE-SETUP.md)) | read-only |

5. **Do not share `data/` over SMB or NFS**, and do not put the database on a network mount. SQLite's write-ahead log does not behave on network file systems. Sharing `config/` is fine if you want to edit the settings file from your PC.
6. User 568 is the `apps` user on TrueNAS SCALE. If your system uses a different id, use that id here and in the compose file's `user:` line.

## 2. Write the settings file

Create `/mnt/tank/apps/mail-reminder/config/appsettings.json`, for example with `sudo nano`. The image already contains sensible defaults for everything, so this file only needs your own values. Replace each `<...>`.

```json
{
  "Worker": { "DryRun": true },
  "Ollama": {
    "BaseUrl": "http://<ollama-host>:11434",
    "Model": "gemma4:12b-it-q8_0",
    "YieldToOtherModels": false,
    "YieldMaxCycles": 6
  },
  "Accounts": {
    "Microsoft": [
      {
        "Id": "ms-personal",
        "ClientId": "<application (client) id>",
        "TenantId": "<tenant id, or remove this line for a personal Microsoft account>",
        "Folders": ["Inbox", "Inbox\\<a subfolder name, optional>"]
      }
    ]
  },
  "Calendar": {
    "AccountId": "ms-personal",
    "AppointmentReminderMinutes": 10080,
    "ShortNoticeReminderMinutes": [1440, 60],
    "DefaultAppointmentMinutes": 30,
    "DuplicateWindowMinutes": 10,
    "CheckCalendarForDuplicates": true
  },
  "Filters": {
    "IgnoreSenders": [],
    "BillSenders": [],
    "AppointmentSenders": []
  },
  "Invitees": {
    "Spouse": {
      "Enabled": false,
      "Email": "<partner's address, or leave empty to never invite>",
      "Aliases": ["<partner's first name>", "partner", "spouse", "support person"],
      "AllowedKinds": ["appointment", "bill"],
      "TrustedSendersOnly": true,
      "AlwaysInviteSenders": [],
      "ResponseRequested": true
    },
    "Work": {
      "Enabled": false,
      "Email": "<work address, or leave empty>",
      "AllowedKinds": ["appointment"],
      "WorkingHours": { "Days": ["Mon", "Tue", "Wed", "Thu", "Fri"], "Start": "08:00", "End": "17:30" },
      "ResponseRequested": false
    },
    "TrustedSenders": ["@<your dentist's domain>", "@<your GP's domain>"],
    "AuthExemptSenders": []
  },
  "Alerts": { "NtfyUrl": "", "Topic": "", "DigestEnabled": true, "DigestTime": "07:30" },
  "Retention": { "ExtractionDays": 90, "MessageLogDays": 365, "MessageDetailDays": 30 },
  "Web": { "Enabled": false }
}
```

Notes:

- Backslashes in JSON are doubled: `Inbox\\Receipts`.
- The `Calendar` options after `AccountId`, and the `Retention` and `Web` sections, are shown with their defaults so you can see them and change them. You can delete any of those lines to get the same default. `AppointmentReminderMinutes`, `ShortNoticeReminderMinutes` and `DefaultAppointmentMinutes` are explained under "Appointment length and reminder" below, `DuplicateWindowMinutes` and `CheckCalendarForDuplicates` under "Repeats and duplicates", `MessageDetailDays` under "What the app keeps, and for how long", and `Web` in section 7a (it stays off until you turn it on).
- Leave both `Enabled` switches `false` while you are only watching. Even with `DryRun` off, no invite goes out until a role's `Enabled` is `true`. Turning one on needs that role's address.
- `TrustedSenders` and `AlwaysInviteSenders` entries are either `@domain` (that exact domain) or a full address.
- `AuthExemptSenders` (empty by default) lists **full addresses only**, never a domain, whose DMARC result may be *unknown* and still count as verified. It exists for mail you send to yourself, which usually carries no DMARC result, so a flag like "Invite ..." in it would otherwise only ever be a suggestion. Example: `"AuthExemptSenders": ["you@yourdomain.example"]`. It never lets through a result that *failed*, the address must also be trusted (in `TrustedSenders`, by address or domain, or in `Spouse.AlwaysInviteSenders`) or the app will not start, and everything else in the table below still applies. The risk to weigh: "unknown" is not only "I sent it to myself". It is also what a forged email using your address gets when your domain publishes no DMARC policy (the receiving server reports `dmarc=none`), or when the result could not be read (a temporary DNS error, or the app failing to fetch the message headers). So first check that your domain has a DMARC record (`p=quarantine` or `p=reject`), which makes forged mail fail or never arrive, and keep the list to the one or two addresses that need it. Each time the exemption is what let an invite through, the log says "the sender is on AuthExemptSenders and its authentication result was unknown" (the message id only, no address), so you can check it against what you sent. The page and `test-extract` still show "Suggested" or "why not" for any sender not listed.
- `TrustedAuthservId` (optional, per Microsoft account, for example `hotmail.com`) makes only a topmost `Authentication-Results` header written by that server count as the sender verdict. Leave it out unless you know your mailbox host's name.
- The settings are checked when the app starts. A mistake stops it with a clear message in the logs, and the container then restarts and fails again. Read the logs (section 6) rather than guessing.
- Storage paths already default to `/data`, `/keys` and `/secrets`, which match the compose file, so don't set them.
- The file contains your IDs and addresses. Keep it on the NAS. Never commit it.

Optional phone alerts: set `NtfyUrl` and `Topic`, and if your ntfy server needs a token, save it as `secrets/ntfy-token.txt` (`sudo chmod 600`). Without ntfy, alerts only appear in the log. [NTFY-SETUP.md](NTFY-SETUP.md) walks through it step by step, using the free public ntfy.sh service or your own server on the NAS (no subscription either way).

**Sharing Ollama with other apps.** Off by default (`YieldToOtherModels` is `false`): the app loads its model whenever it has mail to read, and Ollama swaps out whatever else was loaded if the graphics card is short of memory. If other apps (a chat page, say) use a *different* model on the same Ollama and one of them keeps getting its model evicted, set `"YieldToOtherModels": true` under `Ollama`. Before loading its model the app then asks Ollama what is loaded (`GET /api/ps`). If another model is loaded and ours is not, that cycle is skipped and the mail stays pending, then it looks again 10 minutes later. After `YieldMaxCycles` skipped cycles in a row (default 6, about an hour) it loads its model anyway, so mail is never held up for ever. `0` means never load while another model is there. Things to know:
- It can only see what is **loaded**, not whether that model is busy right now. A chat model that finished an hour ago still counts until Ollama's own keep-alive unloads it (5 minutes by default, and the cap above covers the case where it never unloads).
- Leave it off if your card can hold both models at once: it would only add delay.
- A skipped cycle is not an outage. No "Ollama unavailable" alert is sent and nothing is parked. The daily digest says how many cycles were held back and how many times the model was loaded anyway. These counts live in memory, so a restart starts them again.
- If Ollama does not answer the check (or is an older version without it), the app carries on and loads the model as if the option were off.
- The `test-extract` command always loads the model, so trying an email by hand is never held back.

**Appointment length and reminder.** Appointments get a reminder 1 week before they start, and an appointment with a start time but no end time lasts 30 minutes. These are settings in the `Calendar` section and need no entry unless you want a different value (the example above shows them). `AppointmentReminderMinutes` is minutes before the start (1440 is one day, 10080 is one week) and can be 0 to 40320 (4 weeks; Microsoft publishes no limit, so that cap is ours). `DefaultAppointmentMinutes` can be 1 to 1440. `ShortNoticeReminderMinutes` is the list of shorter reminders to fall back on (default `[1440, 60]`): if an appointment is less than a week away when its email is processed, the app uses the longest of these that is still ahead, so an appointment three days away gets a reminder one day before, and one later today gets a reminder an hour before. If even the shortest has passed but the appointment has not started, the reminder is at the start, and an appointment that has already started gets no reminder. Entries that are not shorter than `AppointmentReminderMinutes` are ignored, and a list you write replaces the default rather than adding to it. A value outside its range stops the app at start-up with a message in the log. The work-invite check (does the appointment fall in working hours?) uses the same default length. Bills are not affected: they use `BillReminderDaysBefore` and `BillReminderTime`. Events already in your calendar keep the length and reminder they were created with. If your settings file on the NAS sets `AppointmentReminderMinutes` itself (for example `1440` from an older copy), that value wins over the new default, so change or remove it. `calendar-selftest --commit` (section 8) creates its test event with your configured reminder and checks that the calendar kept it.

**Daily digest.** Once a day, from `DigestTime` (07:30 Sydney time) on the first cycle after it, the app sends one short message to the same ntfy topic: how many messages it handled in the last 24 hours by outcome, how many review items are waiting (from the last 14 days), how many were parked after repeated failures, and any account that has not had a successful poll for over an hour or whose latest poll failed (it comes at high priority when there is one). It holds counts and your account ids from the config, nothing from any email. It is sent once per day even if the app restarts. Set `DigestEnabled` to `false` to turn it off. With no ntfy URL the digest is written to the log instead. `StaleAfterMinutes` (default 60) and `ReviewWindowDays` (default 14) change what counts as stale and as waiting.

**Repeats and duplicates.** Two emails often describe the same thing: a booking and then its confirmation, or the same bill worded a little differently. The app treats a new item as a repeat, and writes no second event, when it matches something it already handled:
- **Appointments:** the same provider name (compared loosely: capitals, apostrophes and words such as "the", "Pty" and "Ltd" are ignored, and "TGI Fridays" matches "TGI Friday's Gosford") with a start time within `DuplicateWindowMinutes` (default 10) of the earlier one. The window is short on purpose: two back-to-back slots with the same provider, such as two family members, stay separate, and so do a morning and an afternoon visit. Raise it if confirmations often give a time that differs by more.
- **Bills:** the same provider name and due date, and the same amount or the same reference, with nothing either email gives disagreeing. Two different amounts or references are two bills. If one email gives neither an amount nor a reference, the app cannot tell, so it treats it as a separate bill: an extra reminder is better than a missing one.
- **Your calendar:** when calendar writes are on (`DryRun` false) and `CheckCalendarForDuplicates` is `true`, an appointment is also checked against events already in your Outlook calendar around the same time. If one mentions the same provider name (one you added by hand, say), nothing is written. This only reads your calendar, with the permission the app already has. If your calendar cannot be read at that moment, the app logs it and writes the event anyway.
The page labels the repeat "(repeat: already handled)". In shadow mode a repeat of an earlier shadow row is found too, so the review shows what going live would do. When you go live, a shadow row never blocks the event: an event is only skipped because of another reminder whose event really exists. A repeat can only stop an event being written. It never changes who is invited. Reminders saved before v0.9.0 carry nothing to compare with, so only emails from v0.9.0 on are matched against each other. `DuplicateWindowMinutes` can be 0 (the very same minute) to 240.

**What the app keeps, and for how long.** The app records one row for every email it looks at, so it can tell what it has already done. Each row holds ids, the date, the outcome and the sender's domain, plus the sender (name and address) and subject so the web page can show you which email it is. Those two are cleaned (control characters removed, subject cut to 200 characters, and a sender name that is itself an address is dropped so it cannot pose as another sender) and kept for `Retention.MessageDetailDays` days after the email was processed (default 30, from 1 to 365). After that the app blanks them. The row itself stays, so the app never runs an old email through the model twice, until `MessageLogDays` (365). The model's findings for each item (`ExtractionDays`, 90) and your calendar reminders are separate: reminders are never deleted, and findings are removed after 90 days. At about 1,000 emails a week the database grows by a few megabytes a year, and the 30 days of text is under 1 MB. The text is never written to the logs. To keep less, lower `MessageDetailDays` (the web page then lists fewer days) and `ExtractionDays`. The details can never outlast the row they sit on, so if `MessageLogDays` is set lower than `MessageDetailDays`, the shorter one applies.

**Scanned PDFs.** The image includes Tesseract (English) and `pdftoppm`. A PDF attachment with no text layer is turned into page images and read by OCR: at most the first 5 pages, and 30 seconds in total for each file, and at most 3 scanned files per email. If OCR cannot read a file, that file counts as having no text and the email carries on. The `Ocr` section (`Enabled`, `MaxPages`, `TimeoutSeconds`, `MaxFilesPerMessage`, `Language`) can change this; it needs no entry unless you want to. The page images exist only in the container's temporary folder for a few seconds and are deleted straight away. OCR is on by default and needs nothing from you beyond the new image; set `"Ocr": { "Enabled": false }` to switch it off.

## 3. Get the image onto the NAS

Choose **one** option. Option B is the safer default while the repository is private.

### Option A: let the compose file build from Git

Works if the NAS can fetch the repository without credentials, which means a public repository. `deploy/compose.yaml` already has the build line:

```
build:
  context: https://github.com/<your-github-user>/mail-reminder.git#v0.13.0
  dockerfile: deploy/Dockerfile
```

Skip to section 4 and paste `deploy/compose.yaml`, with the pool paths adjusted.

### Option B: clone, build once, run the image

For a private repository, use a read-only credential made for this one job: a **deploy key** (preferred) or a **fine-grained token** limited to this repository with read-only Contents access.

```
cd /mnt/tank/apps/mail-reminder
sudo git clone --branch v0.13.0 --depth 1 https://github.com/<your-github-user>/mail-reminder.git src
sudo docker build -f src/deploy/Dockerfile -t mail-reminder:0.13.0 src
```

If you cloned with a token in the URL, remove it from the stored remote straight away:

```
sudo git -C src remote set-url origin https://github.com/<your-github-user>/mail-reminder.git
```

The first build downloads the .NET images and, since v0.7.0, installs Tesseract and poppler from the Debian package archive, so it needs internet access and takes several minutes. Check it with `sudo docker images mail-reminder`.

## 4. Create the app

1. Go to **Apps > Discover Apps > Custom App** (the label may read **Install via YAML**).
2. Name it `mail-reminder`.
3. Paste the YAML below. For Option A, use `deploy/compose.yaml` from the repository instead (it contains the `build:` block).

   ```yaml
   services:
     mail-reminder:
       image: mail-reminder:0.13.0
       container_name: mail-reminder
       restart: unless-stopped
       user: "568:568"
       read_only: true
       tmpfs: ["/tmp:size=64m"]
       cap_drop: [ALL]
       security_opt: ["no-new-privileges:true"]
       mem_limit: 768m
       ports:
         - "8088:8088"   # the processed-mail web page (section 7a). Nothing listens unless you switch it on.
       environment:
         DOTNET_ENVIRONMENT: Production
         TZ: Australia/Sydney
       volumes:
         - /mnt/tank/apps/mail-reminder/config/appsettings.json:/app/worker/appsettings.Production.json:ro
         - /mnt/tank/apps/mail-reminder/data:/data
         - /mnt/tank/apps/mail-reminder/keys:/keys
         - /mnt/tank/apps/mail-reminder/secrets:/secrets:ro
       healthcheck:
         test: ["CMD", "dotnet", "/app/cli/MailReminder.Cli.dll", "health", "--config", "/app/worker/appsettings.Production.json"]
         interval: 5m
         timeout: 30s
         retries: 3
         start_period: 15m
   ```

4. Adjust the four `/mnt/tank/...` paths if your pool or dataset name differs. Keep `TZ` as your time zone.
5. Save and deploy. The app makes outbound connections (Microsoft, Ollama, ntfy). The one published port, 8088, is for the optional processed-mail web page and has nothing behind it until you switch the page on (section 7a).

The container will start and log "Sign in again" alerts. That is expected until the next section.

## 5. Sign in once

1. In the TrueNAS shell, find the container name. TrueNAS can add a prefix:

   ```
   sudo docker ps --format '{{.Names}}'
   ```

2. Run the sign-in, using that name:

   ```
   sudo docker exec -it mail-reminder dotnet /app/cli/MailReminder.Cli.dll auth microsoft --account ms-personal --config /app/worker/appsettings.Production.json
   ```

3. It prints a short code and an address. Open the address in any browser, enter the code, and sign in as the account whose mail should be read. Approve the consent screen the first time. It asks for four permissions: read your profile, read your mail, read and write your calendars, and stay signed in. "Read and write your calendars" is what lets calendar writes work later. Nothing is written until you switch `DryRun` off.
4. Success prints `Signed in. The inbox has N messages.` The running worker picks the sign-in up at its next poll. No restart is needed.

The token is stored encrypted in `keys/`. It survives restarts and upgrades. If the code expires (about 15 minutes), run the command again.

### Gmail accounts

To read a Gmail account as well, follow [GOOGLE-SETUP.md](GOOGLE-SETUP.md). In short: add the account under `Accounts.Gmail` in `config/appsettings.json`, put the Google client file in `secrets/google-client.json` (Gmail API) or the app password in `secrets/imap-<id>.txt` (IMAP), and import the sign-in token with `import-token google`. Restart the app afterwards. Calendar writes still go to the Microsoft account in `Calendar.AccountId`.

## 6. Check that it works

```
sudo docker logs --tail 40 mail-reminder
```

Look for:

- `Polling every 00:10:00 in shadow mode (no calendar writes)` (in live mode it reads `LIVE mode (calendar writes are ON)`)
- `Cycle done: <N> messages, 0 accounts failed`. The first cycle reads the last 14 days (`BackfillDays`) and can take a few minutes because every candidate message goes through the model.
- Later cycles show `Cycle done: 0 messages` when there is no new mail.

Also check:

- **Health:** `sudo docker inspect mail-reminder --format '{{.State.Health.Status}}'` should say `healthy` once the 15-minute start period ends.
- **Files:** `data/` now holds `mailreminder.db` and `heartbeat`. `keys/` holds `msal-ms-personal.bin` and a `dp/` folder.
- **Restart test:** restart the app from the UI. The next cycle should log `0 messages` and no sign-in alert, which shows the token and the database survived.

**Check the OCR tools** (v0.7.0 and later). Both commands should print a version:

```
sudo docker exec mail-reminder tesseract --version
sudo docker exec mail-reminder pdftoppm -v
```

To prove a scanned PDF is read end to end, run the extractor on an email that has a scanned (image-only) PDF attached. Save that email as `.msg` (Outlook's Save As) or `.eml`. A phone scan, or a screenshot of a bill printed to PDF from an image, has no text layer. Use a bill you don't mind sitting on the NAS for a minute. The output shows the sender's domain and the extracted items only, never the email text.

`docker cp` can't be used here: the container's `/tmp` is a tmpfs mount and its root is read-only. Put the file in `data/` instead, which the container can read at `/data`. `data/` is private to user 568, so copy to the NAS's `/tmp` first. From your PC (PowerShell):

```
scp .\scan.msg <nas-user>@<nas-host>:/tmp/scan.msg
```

Then on the NAS (use `scan.eml` throughout if you saved an `.eml`):

```
sudo mv /tmp/scan.msg /mnt/tank/apps/mail-reminder/data/scan.msg
sudo chown 568:568 /mnt/tank/apps/mail-reminder/data/scan.msg
sudo docker exec mail-reminder dotnet /app/cli/MailReminder.Cli.dll test-extract /data/scan.msg --config /app/worker/appsettings.Production.json
sudo rm /mnt/tank/apps/mail-reminder/data/scan.msg
```

The command also prints, for each item, `invites:` (who would be invited), `suggested:` (the spouse as a note only, and why) and one `why not:` line for each reason nobody else was invited (for example, the sender is not trusted, the sender's authentication result is unknown, the model did not ask for her, the evidence it quoted is not in the email, or the appointment is outside working hours). The top of the output has `Sender check:` and `Trusted sender:` lines. A `.msg` file carries no authentication header, so its sender check is always "unknown"; the command reads the settings file you point it at, so give it the NAS one (`--config`, as above) to see what the worker would do.

`attachments with text: 1` in the output means the scan was read, and the `Items:` lines show what the model found. `0` with a PDF that has no text layer means OCR is not working: check the logs for `OCR is on but ... is not installed` or an OCR exit code. The PDF must be a real attachment, not pasted into the body of the email. Tesseract here is English only, and a blurry photo reads worse than a clean scan.

**Check the alerts and the digest** (only if you set `NtfyUrl`). From the NAS shell, `curl -d "test" <NtfyUrl>/<Topic>` (add `-H "Authorization: Bearer <token>"` if you use a token) should arrive on your phone. If it does not, the app's alerts will not either. The first digest arrives on the first cycle after `DigestTime`, so if you start the app after 07:30 you get one at once. The log line is `Daily digest sent for yyyy-MM-dd`; a refused one logs `ntfy returned HTTP <status>` and is retried the next cycle.

The logs are one JSON object per line (`@t` time, `@m` message, `@l` level when it is not Information). They deliberately contain no subjects, bodies or addresses. They show account ids, short hashes of message ids, outcomes and error types. To read them as plain text instead, set `"Logging": { "Format": "text" }` in `appsettings.json`. Levels come from `Logging:LogLevel` as usual.

## 7. Shadow mode: what to review

Run for about two weeks before anything is switched on. Each week, look at what the worker decided.

Stop the app first (so the database file is consistent), copy `data/mailreminder.db` (and any `-wal` and `-shm` files next to it) to your PC, restart the app, and open the copy with a SQLite viewer. Useful queries:

```sql
-- what happened to every message
SELECT outcome, COUNT(*) FROM processed_messages GROUP BY outcome;

-- what the model found, and how the checks judged it
SELECT validation, reasons, COUNT(*) FROM extractions GROUP BY validation, reasons;

-- the reminders it would have made
SELECT status, attendees, invited, created_at FROM reminders ORDER BY created_at DESC;
```

The `extractions` table keeps a short excerpt of each email around the date (up to 500 characters). That is personal data, so keep the copy private and delete it when you're done.

Add anything the worker got wrong to your evaluation corpus with its correct answer before changing a filter or prompt. See [corpus.md](corpus.md).

## 7a. The processed-mail web page (optional, v0.8.0 and later)

A small page on your home network that lists the emails the app has processed, newest first, with a status for each, so you can see which ones are done and safe to archive. It is **read-only**: it cannot change your mail, your calendar or the app's data, and it needs no new Microsoft or Google permissions. It is **off by default**.

**What it shows.** For each email: when it arrived (dd/mm/yyyy, Sydney time), the account, the sender (name and address), the subject, a status (event created, no bill or appointment found, skipped, held for review, shadow mode, failed), what the app found (counterparty, amount, date, and "(repeat: already handled)" when it is the same thing as an earlier email or a calendar entry), **Work** and **Spouse** columns (whether that person is invited), an "Archive?" column, and an "Open email" link to the message in Outlook or Gmail. The advice has three values: **Safe to archive** (the app made an event from everything it found, or the email was a native calendar invite that Outlook handles itself), **Glance first: nothing found** (the app found no bill or appointment in it, or never read it because the filters skipped it, so archive it only if you can see it is not one), and **Keep for now** (something is waiting on you, it failed, or it was processed in shadow mode, where no event exists yet). The advice is only advice: the page cannot touch your mail. The sender and subject come straight from the email, so anyone who can see the page can read them: keep it on your home network. It never shows email text, and the Gmail "Open email" link does contain your own Gmail address. The page lists only the last 30 days (`Retention.MessageDetailDays`): after that the app removes the subject and sender, and the entry drops off the page. Emails processed before v0.9.0 never had a subject or sender saved, so they show the sender's domain or "not recorded". Above the list is a filter form: a From/To date range (7 days by default), **Status** (event created, shadow mode, nothing found or skipped, needs you, failed), **Account** (shown when you have more than one), **Others invited** (anyone, work or spouse), **Sender contains** (matches the name, the address or the domain) and **Subject contains**. All of them have to match. The text boxes are plain "contains" searches that ignore capitals, so `%` and `_` are just characters, and they are cut to 100 characters. The filtered address can be bookmarked, and the page links keep the filters. Sender and subject search only the days still kept (`Retention.MessageDetailDays`), and rows from before v0.9.0 match on the sender's domain only. "Clear filters" appears while any filter is on.

**The Work and Spouse columns.** They say whether each of the two people you can invite is on the event made from that email (it is shown by role only, never an address; the addresses come from your settings file). **Invited**: the event was created with them on it. **Would invite**: you are in shadow mode, so nothing has been sent, but the app would invite them once it writes events, because their `Invitees` option is on. **Switched off**: the app chose that person, but their `Invitees` option (`Enabled`) is off in your settings, so a real event has no invite for them, and going live would not add one (the event still gets a "Suggested: invite ..." note for the spouse). The page reads the current settings for this, so it changes the next time the app starts with a different setting. **No**: the app did not choose them. **Suggested: sender not verified** (spouse only; also "sender not trusted" or "sender not trusted or verified"): the email asked for her to be invited, but the sender was not on `Invitees.TrustedSenders`, or the sender's DMARC result was not a pass (an unknown result counts as not passed), so the app only put a "Suggested: invite ..." note on the event and invited nobody. A message you send to yourself often has no DMARC result, so it lands here. **Not recorded**: an event exists but who was invited was not saved (it was already in the calendar when the app looked, or it was written by an older version). **-**: there is no event for the email (nothing found, held for review, or a repeat of something already handled). If an email made several events, the column shows the strongest answer. When a second email repeats something already handled, the invite details belong to the email that made the reminder, so the later email shows "-". The **Others invited** filter finds emails where that person is invited or would be: the "Invited" and "Would invite" rows only.

**Turn it on**

1. **Choose a passphrase**, at least 12 characters, one you use nowhere else. Several random words is fine.
2. **Save it as a secret file** on the NAS shell. Open an editor, type the passphrase as the only line, and save:

   ```
   cd /mnt/tank/apps/mail-reminder/secrets
   sudo nano web-passphrase
   sudo chown 568:568 web-passphrase && sudo chmod 600 web-passphrase
   ```

   A trailing newline is ignored.

   Do not put the passphrase in `appsettings.json`: that file is for settings, and secrets live in the `secrets/` folder.
3. **Switch the page on** in `config/appsettings.json`:

   ```json
   "Web": { "Enabled": true }
   ```

   Port 8088 is the default. The other settings and their defaults: `Port` 8088, `PassphraseSecret` `web-passphrase` (the secret file's name), `PageSize` 50, `DefaultDays` 7, `SessionHours` 12 (how long you stay signed in), `MaxFailures` 5 and `LockoutMinutes` 5 (see below).
4. **Check the app YAML** has the `ports:` entry `"8088:8088"` (section 4). If you built the app before v0.8.0, add it now (section 9b).
5. **Restart the app.** The log shows `Web page is on, listening on 0.0.0.0:8088`. If the passphrase file is missing or shorter than 12 characters the app refuses to start and says so: that is deliberate, so the page is never opened without a lock.
6. **Open it** from a browser on your home network: `http://<the NAS's address>:8088`. Sign in with the passphrase.

**Check it.** Wrong passphrase: refused, and each miss waits a little longer. After 5 wrong ones in a row the login locks for 5 minutes (even the right passphrase is refused during that time) and, if ntfy is set up, you get a "Web page locked" alert. Then sign in properly, and use "Sign out" when you are finished on a shared computer.

**Turn it off.** Set `"Web": { "Enabled": false }` (or delete the `Web` section) and restart the app. Nothing listens on 8088 afterwards, whether or not the `ports:` line stays. To remove it completely, also delete the `ports:` line from the YAML and the `secrets/web-passphrase` file.

**Change the passphrase.** Repeat step 2 with the new passphrase and restart the app. Everyone who was signed in is signed out.

**Keep it private.**
- It is plain `http`, so the passphrase crosses your home network unencrypted. Use a passphrase you use nowhere else, and only on a network you trust.
- **Never forward port 8088 from your router** and never expose it to the internet. For access away from home, use a VPN such as Tailscale to your home network and then use the page as usual.
- The page is only as private as your network. Anyone who can sign in can see your sender domains, bill amounts and counterparties.

## 8. Going live (calendar writes)

Only do this when the shadow-mode review in section 7 looks right and your corpus numbers pass (precision at least 95%, every date exact, no wrong invites). Until then leave `Worker.DryRun` as `true`.

1. Take a ZFS snapshot of the dataset.
   Then, before switching, prove the calendar permission works. This is read-only and writes nothing:

   ```
   sudo docker exec mail-reminder dotnet /app/cli/MailReminder.Cli.dll calendar-check --config /app/worker/appsettings.Production.json
   ```

   If it reports that the calendar refused the request (HTTP 403), the sign-in does not include the calendar permission. Run the sign-in in section 5 again and approve the consent screen, then repeat the check.

   **Optional, and the best proof (v0.7.1 and later): the live self-test.** It creates one event with no attendees about 13 months from now, checks that creating it twice makes one event, reads it back, deletes it and confirms it is gone. It really writes, so nothing may run it while `Worker.DryRun` is `true`: set `DryRun` to `false` in `config/appsettings.json` first. The running app does not notice until it restarts, so it keeps watching only while you test.

   ```
   sudo docker exec mail-reminder dotnet /app/cli/MailReminder.Cli.dll calendar-selftest --commit --config /app/worker/appsettings.Production.json
   ```

   Every line should say `PASS`, ending with `All steps passed. The test event was deleted.` Without `--commit` it only says what it would do. If a line says `FAIL`, it tells you what to look at, and if an event titled "MailReminder self-test (safe to delete)" is left in your calendar, delete it by hand. If you pass, restart the app to go live (step 2). If you are not ready to go live yet, set `DryRun` back to `true` before you restart.
2. In `config/appsettings.json`, set `"Worker": { "DryRun": false }` and restart the app.
3. The log shows `LIVE: calendar writes are ON` each cycle. Each new bill or appointment that reaches the model now creates one event in the calendar of `Calendar.AccountId`: Accepted items in the `Auto-Reminder` category, Review items in `Auto-Reminder: Review`. With both `Invitees.*.Enabled` switches `false` (the default) no invites are sent.
4. Check the first few events in Outlook: the date, the time zone, and a reminder at 09:00 for bills.
5. To stop writing, set `DryRun` back to `true` and restart. Events already created stay. Delete them in Outlook, or filter by category.

Notes:

- Invites are a separate step: see "Turning on invites" below.
- If the calendar keeps failing, the app raises an "account keeps failing" alert after three cycles in a row. A calendar write that keeps failing for the same message for six cycles starts counting attempts, and the message is parked after three. A 403 (permission) stops that account and alerts you after three cycles.
- Mail already processed in shadow mode is not re-read, so only mail arriving after the switch gets events. To write one earlier message, run `replay --message <accountId:messageId> --commit` in the container, which writes only when `DryRun` is `false`. Without `--commit`, `replay` is a preview that changes nothing.
- The first time you see them, Outlook shows the two categories without a colour. Give them colours once under Categories in Outlook. The app can't create them (that needs another permission).
- A lost or restored database cannot cause duplicates: before creating, the app asks the calendar whether an event with the same key already exists.

### Turning on invites

Creating an event with attendees makes Outlook email them, so do this slowly and one person at a time. Do not start until calendar writes have run cleanly for at least a week.

1. **Check who would be invited.** Each event already records the roles it would invite in the `reminders.attendees` column (see section 7). Once invites are on, the `invited` column shows who was actually put on each event. Look at a week of rows and confirm the right events resolve to `["work"]` or `["spouse"]` and nothing odd does.
2. **Work first.** Set `Invitees.Work.Enabled` to `true` (it needs `Work.Email`, the working hours and at least one entry in `TrustedSenders`) and restart. Watch a week of invites. The work account sees the real title, time and place, with the body "Personal appointment, created automatically" and nothing else.
3. **Then your partner.** Set `Invitees.Spouse.Enabled` to `true` and restart. Check the first few invites with them, including what Outlook sends.
4. To stop, set the switch back to `false` and restart. Invites already sent can't be recalled by the app. Delete or update those events in Outlook.

What has to be true before anyone is invited, all at once:

| Rule | Spouse | Work |
| --- | --- | --- |
| The item is Accepted (not held for review) | yes | yes |
| The sender's DMARC result is a pass (`RequireAuthenticatedSender`), or unknown for an address in `AuthExemptSenders` | yes | yes |
| The sender is in `TrustedSenders` (text route), or in `Spouse.AlwaysInviteSenders` (rule route) | yes | `TrustedSendersOnly`, default yes |
| The email asks for the partner, and the model's quoted words are in the email | text route only | no |
| The kind is allowed | yes | appointment only |
| The appointment overlaps your working hours on a working day | no | yes |
| The role's `Enabled` is `true` | yes | yes |

An unknown DMARC result gives at most a "Suggested: invite ..." note in the event, unless the sender's exact address is in `AuthExemptSenders`. A failed one gives nothing, whoever sent it.

## 9. Upgrading and rolling back

1. Take a ZFS snapshot of `tank/apps/mail-reminder`. Database changes are forward-only.
2. Option B: `git -C src fetch --tags`, `git -C src checkout <new tag>`, then build with a new tag, for example `-t mail-reminder:0.13.0`. Option A: change the tag in the `context:` line.
3. Edit the app's YAML: change the `image:` tag (and the build `context:` tag for Option A), then save to redeploy.
4. Roll back by pointing the YAML at the previous tag. If the new version changed the database, roll back from the snapshot instead. The database is upgraded when the new version starts, so a rollback across versions should restore the snapshot rather than just point at the old image.

### 9a. Upgrading from v0.3.0 (shadow mode) to v0.7.1

**Already on v0.7.0?** Only the image changes: build `v0.7.1`, change the `image:` line, redeploy. v0.7.1 adds the `calendar-selftest` command (section 8) and nothing in the settings.

Everything below is a one-off. Nothing here switches on calendar writes or invites, so after the upgrade the app still only watches.

1. **Snapshot** `tank/apps/mail-reminder`.
2. **Tag and build.** In the repository the tag `v0.7.1` must exist. Option B: `sudo git -C /mnt/tank/apps/mail-reminder/src fetch --tags && sudo git -C /mnt/tank/apps/mail-reminder/src checkout v0.7.1`, then `sudo docker build -f src/deploy/Dockerfile -t mail-reminder:0.7.1 src` from `/mnt/tank/apps/mail-reminder`. The build installs Tesseract and poppler, so it needs internet.
3. **Change the app's YAML** (Apps > mail-reminder > Edit) in three places:
   - `image: mail-reminder:0.7.1` (and the build `context:` tag for Option A);
   - `tmpfs: ["/tmp:size=64m"]`, replacing `tmpfs: [/tmp]` (the OCR page images live there briefly);
   - `mem_limit: 768m`, replacing `512m` (Tesseract needs headroom on a full page).
4. **Settings file: nothing is required.** Every new setting has a default, and the existing file keeps working. The invite switches default to off, so a file that already holds `Spouse.Email` and `Work.Email` invites nobody. Optional additions you may want:
   - `"Enabled": false` under `Invitees.Spouse` and `Invitees.Work` (documents the default);
   - `Alerts.DigestEnabled` and `Alerts.DigestTime` (defaults: on, 07:30);
   - the `Ocr` section (defaults: on, 5 pages, 30 seconds, 3 files per email).
5. **Sign-in: nothing to do.** The stored sign-in already asks for the calendar permission, and it survives the upgrade. The check in section 8 (`calendar-check`) proves it before you ever switch `DryRun` off.
6. **Database: upgraded automatically** on first start (a new `invited` column in `reminders`). Your existing shadow rows are kept. Take the snapshot first: it is your way back.
7. **Check the log** for `Polling every 00:10:00 in shadow mode`, one clean `Cycle done`, and no options validation error. The log lines are now JSON, one object per line (section 6).
8. **Run the OCR check and, if you use ntfy, the alert check** from section 6.
9. **Then follow the sections in order, at your own pace:** the shadow review (section 7), going live (section 8), and invites (section 8, "Turning on invites"). Do not skip the week of clean calendar writes before invites.

What changed since v0.3.0, in one list:

| Version step | What it adds | What you must do |
| --- | --- | --- |
| Calendar writes | Events in your calendar, idempotent, only when `DryRun` is `false` | Section 8: `calendar-check`, snapshot, set `DryRun` to `false` |
| Gmail (API and IMAP) | Gmail accounts as mail sources, read-only | [GOOGLE-SETUP.md](GOOGLE-SETUP.md), only if you want Gmail |
| Invites | Spouse and work invites, behind `Invitees.*.Enabled`, sender checks | Section 8, "Turning on invites", only when ready |
| Hardening | OCR for scanned PDFs, daily ntfy digest, JSON logs | New image, `tmpfs` and `mem_limit` in the YAML (step 3 above) |

### 9b. Upgrading from v0.7.1 to v0.8.x

v0.8.0 adds the optional processed-mail web page (section 7a). Nothing switches on by itself: after the upgrade the app behaves exactly as before and nothing listens on port 8088.

1. **Snapshot** `tank/apps/mail-reminder`.
2. **Build `v0.13.0`** (Option B: `fetch --tags`, `checkout v0.13.0`, then `sudo docker build -f src/deploy/Dockerfile -t mail-reminder:0.13.0 src` from `/mnt/tank/apps/mail-reminder`). The image is now based on Microsoft's ASP.NET Core image (a little bigger than before), so the first build pulls it and needs internet. This is required even if you never use the page.
3. **Edit the app's YAML:** change `image:` to `mail-reminder:0.13.0` (and the build `context:` tag for Option A), and add under the service:

   ```yaml
   ports:
     - "8088:8088"
   ```
4. **Settings file: nothing is required.** The page is off unless you add `"Web": { "Enabled": true }`.
5. **Database: upgraded automatically** on first start (a new `sender_domain` column). Existing rows keep working and show the sender as "not recorded"; new mail gets its sender domain recorded. The snapshot is your way back.
6. **Check the log** for `Polling every 00:10:00`, `Web page is off (Web.Enabled is false)` and one clean `Cycle done`. Then follow section 7a if you want the page.

### 9c. Upgrading from v0.8.0 to v0.8.1

v0.8.1 changes two defaults and adds two settings (see "Appointment length and reminder" in section 2). Appointments with a start but no end time now last 30 minutes (was 60), and appointment reminders fire 1 week before (was 1 day).

1. **Snapshot** `tank/apps/mail-reminder`, then build the newest tag (`v0.13.0` or later) and change the YAML `image:` (and the Option A `context:` tag) as in 9b. No other YAML change.
2. **Settings file:** if it sets `AppointmentReminderMinutes` itself (for example `1440`), that value still wins. Remove it to get the new one-week default.
3. **Database:** unchanged.
4. **Check the log** for one clean `Cycle done`. Events already in the calendar keep their old length and reminder.
5. **Before going live**, run `calendar-selftest --commit` (section 8). It now also checks that Outlook.com keeps the one-week reminder.

### 9d. Upgrading from v0.8.1 to v0.8.2

v0.8.2 only restyles the processed-mail web page (section 7a): a green and cream look with a styled sign-in page. Nothing else changes: no settings, no database change, no new permissions.

1. **Snapshot** `tank/apps/mail-reminder`, then build `v0.8.2` and change the YAML `image:` (and the Option A `context:` tag) as in 9b.
2. **Check the log** for one clean `Cycle done`. If you use the page, reload it.


### 9e. Upgrading from v0.8.2 to v0.9.0

v0.9.0 changes these things: appointments less than a week away now get a shorter reminder instead of one that has already passed (see "Appointment length and reminder" in section 2), a probable repeat of a booking or bill no longer makes a second event (see "Repeats and duplicates"), the web page shows each email's sender and subject for 30 days and labels repeats, the sign-in box has more room round its label, and the page has a favicon.

1. **Snapshot** `tank/apps/mail-reminder`, then build `v0.9.0` and change the YAML `image:` (and the Option A `context:` tag) as in 9b. No other YAML change.
2. **Settings file:** nothing is required. The new defaults are `ShortNoticeReminderMinutes` `[1440, 60]`, `DuplicateWindowMinutes` 10, `CheckCalendarForDuplicates` true and `Retention.MessageDetailDays` 30. If your file already sets `AppointmentReminderMinutes` it still applies as the first (longest) reminder.
3. **Database:** upgraded automatically on first start (new columns for the sender, the subject and the repeat check). Emails processed before the upgrade have no subject or sender saved, so the page shows their domain or "not recorded"; mail processed afterwards shows both. The snapshot is your way back.
4. **Privacy:** the page now shows subjects and sender addresses. It is still protected by the passphrase and meant for your home network only (section 7a).
5. **Check the log** for one clean `Cycle done`, then reload the page.

### 9f. Upgrading from v0.9.0 to v0.10.0

v0.10.0 adds filters to the web page: Status, Account (when you have more than one), Sender contains and Subject contains, on top of the From/To dates (see section 7a). Nothing else changes.

1. **Snapshot** `tank/apps/mail-reminder`, then build `v0.10.0` and change the YAML `image:` (and the Option A `context:` tag) as in 9b. No other YAML change.
2. **Settings file and database:** nothing to do. There is no new setting and no database change.
3. **Check the log** for one clean `Cycle done`, then reload the page.

### 9g. Upgrading from v0.10.0 to v0.11.0

v0.11.0 adds **Work** and **Spouse** columns to the web page, showing whether each is invited (or, in shadow mode, would be), and an **Others invited** filter (see section 7a). Nothing else changes.

1. **Snapshot** `tank/apps/mail-reminder`, then build `v0.11.0` and change the YAML `image:` (and the Option A `context:` tag) as in 9b. No other YAML change.
2. **Settings file and database:** nothing to do. There is no new setting. The first start adds one small index to the database automatically (the app was already saving who it chose to invite and who it did).
3. **Check the log** for one clean `Cycle done`, then reload the page.

### 9h. Upgrading from v0.11.0 to v0.12.0

v0.12.0 explains invites. The Spouse column can read **Suggested: sender not verified** (or "not trusted"), `test-extract` prints why nobody was invited, and a new optional setting, `Invitees.AuthExemptSenders`, lets mail you send to yourself count as verified (see "Invitees" in section 2).

1. **Snapshot** `tank/apps/mail-reminder`, then build `v0.12.0` and change the YAML `image:` (and the Option A `context:` tag) as in 9b. No other YAML change.
2. **Settings file:** nothing is required. To let a flag in mail you send to yourself work, add your exact address, for example `"AuthExemptSenders": ["you@yourdomain.example"]` under `Invitees` (a domain is refused, and the address must also be trusted). Read the risk note in section 2 first.
3. **Database:** one small column is added automatically on the first start. Reminders made before the upgrade have no saved reason, so only new emails show "Suggested".
4. **Check the log** for one clean `Cycle done`, then reload the page.

### 9i. Upgrading from v0.12.0 to v0.13.0

v0.13.0 can share Ollama politely. A new optional setting, `Ollama.YieldToOtherModels` (off by default), makes the app wait while another model is loaded instead of pushing it out (see "Sharing Ollama with other apps" in section 2).

1. **Snapshot** `tank/apps/mail-reminder`, then build `v0.13.0` and change the YAML `image:` (and the Option A `context:` tag) as in 9b. No other YAML change.
2. **Settings file:** nothing is required, and with no change the app behaves exactly as before. To turn the new behaviour on, add `"YieldToOtherModels": true` under `Ollama` (and optionally `"YieldMaxCycles": 6`). The old `MaxConcurrency` setting was removed because it did nothing (the app has always sent one request at a time). If your file still has it, the app ignores it, and you can delete the line.
3. **Database:** no change.
4. **Check the log** for one clean `Cycle done`. With the option on, a skipped cycle logs `Held back: ...` and `Cycle done ... held back`.

## 10. Backup

- Add the dataset to your existing periodic snapshot task.
- Exclude it from any replication target that is not encrypted. It holds a refresh token that can read your mailbox.
- To move to new hardware, restore the dataset. The sign-in comes with it. If you only copy `config/` and `data/` and leave `keys/` behind, you will have to sign in again.

### Starting again with an empty database

Deleting `data/mailreminder.db` makes the app forget what it has done, so it **does** read the mail again, but only the last 14 days of it. The saved positions (the "checkpoints", one per account) live in the same file, so they go with it. Your sign-in tokens are separate files in `/secrets` and are not touched. If you would rather clear individual tables than delete the file, the positions only go if you clear the `checkpoints` table as well:

- The app finds new mail from a saved position per account (the "checkpoint"). With no checkpoint it looks back `Worker.BackfillDays` days (default 14) and no further. Mail older than that is not read again, so it will not reappear on the web page.
- If you delete only the message rows and keep the checkpoints, nothing is re-read: the app carries on with new mail from where it was.
- At about 1,000 emails a week, 14 days is around 2,000 emails. The app does at most `MaxMessagesPerCycle` (200) per cycle, one cycle every 10 minutes, so catching up takes a few hours. Only the emails that pass the filters are sent to the model, and that is the slow part.
- Everything read again gets today's date as its processed date and all the current fields (sender, subject, repeat label), but its original received date.
- It also forgets which reminders it made. In shadow mode that does no harm. With calendar writes on, it will look in your calendar first (it finds its own events by a hidden key) and skip any that are already there, but do this in shadow mode, with a snapshot taken first, so you can check the result before anything is written.
- To read further back than 14 days once, raise `BackfillDays` before you start, then set it back.

## 11. When something goes wrong

| Symptom | Likely cause | What to do |
| --- | --- | --- |
| Container restarts in a loop; logs show an options validation error | A mistake in `appsettings.json` (bad GUID, a time or day format, a trusted-sender entry without `@`) | Read the message, fix the file, restart |
| `Permission denied` on `/data` or `/keys` | Folders not owned by 568, or the pool applies an ACL that blocks it | `sudo chown -R 568:568` the dataset, check the ACL type |
| Log: `Model '...' is not installed on the Ollama host` | A typo in `Ollama.Model`, or the model isn't pulled | Run `ollama list` on the Ollama host and match the tag exactly |
| Log: `Extractor unavailable`, then an "Ollama unavailable" alert after 3 cycles | Ollama is off, unreachable or out of memory | Start it, or check `OLLAMA_HOST` and the firewall. Nothing is lost: messages stay pending |
| Alert or log: `Sign in again` | The sign-in expired or was revoked | Repeat section 5 |
| Build fails fetching the repository | The repository is private and Option A has no credentials | Use Option B |
| Times look wrong | `TZ` missing in the YAML | Set `TZ: Australia/Sydney` (or yours) |
| Health stays `unhealthy` after 15 minutes | The worker is not completing cycles, or cannot write `/data/heartbeat` | Check the logs and the `data/` permissions |
| Container restarts in a loop with an options error mentioning `TrustedSenders` | `Invitees.Work.Enabled` is `true` but `TrustedSenders` is empty (work invites need a trusted sender) | Add the senders, or set `Work.TrustedSendersOnly` to `false` if you really want any appointment |
| Calendar alert or log: `The calendar refused the request (HTTP 403)` | The sign-in lacks the calendar permission | Repeat section 5 and approve the consent screen, then `calendar-check` |
| No events appear after `DryRun` is `false` | Mail that arrived before the switch was already processed in shadow mode | Expected. Only new mail gets events. Use `replay --message <accountId:messageId> --commit` for one earlier message |
| Log: `OCR is on but pdftoppm (or tesseract) is not installed` | The container is running an older image than v0.7.0 | Rebuild with the current tag and update the `image:` line |
| Log: `OCR stopped: ... ran out of time` or an exit code, for one PDF | A huge or damaged scan | Nothing to do: that file counts as having no text. Raise `Ocr.TimeoutSeconds` only if it happens often |
| The container is killed and restarts (exit code 137) while reading a PDF | Out of memory | Check `mem_limit` is `768m` or higher |
| Log: `ntfy returned HTTP 401` or `403` | The ntfy topic needs a token | Save it as `secrets/ntfy-token.txt` (`chmod 600`) and restart. The alert and digest are retried next cycle |
| No digest arrives | `DigestEnabled` is `false`, no `NtfyUrl` (it goes to the log instead), or it is not yet `DigestTime` | Search the log for `Daily digest sent` |
| The app stops at start with `Web.Enabled is true, but the secret file 'web-passphrase' is missing or shorter than 12 characters` | The page is switched on without a usable passphrase | Create the secret file (section 7a, step 2), or set `Web.Enabled` to `false` |
| The web page does not load | The page is off, the `ports:` line is missing from the YAML, the app is still starting, or the browser is not on your home network | Check the log for `Web page is on`, the YAML for `"8088:8088"`, and the address (`http://<NAS address>:8088`) |
| The web page says "The database is not ready yet" | The app has only just started and has not created its database | Wait a minute and refresh |
| The sign-in says "Too many wrong attempts" | 5 wrong passphrases in a row (yours, or someone else's) | Wait 5 minutes. If you did not cause it, someone on your network is guessing: change the passphrase and look at who is on the network |
| "Open email" opens the wrong place, or an error, in Outlook | The link is built from the message id and not every mailbox type opens it | Open an issue on the project's GitHub page saying which account type it is (no email details). The row itself is correct |
| The digest says an account is not polled or is failing | Its sign-in expired, Ollama is down, or the account keeps failing | Look at the alert for that account and the log; repeat section 5 for a sign-in problem |

## 12. Removing it

Stop and delete the app in the TrueNAS UI. To remove the stored sign-in, delete the dataset's `keys/` contents. To revoke access at Microsoft's end, remove the app's consent in the Entra portal (Enterprise applications) or delete the registration.
