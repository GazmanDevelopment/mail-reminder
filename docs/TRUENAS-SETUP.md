# Deploying MailReminder on TrueNAS

This page takes you from an empty TrueNAS box to a worker polling your mailbox in shadow mode, and then through the later steps: calendar writes (section 8), invites (section 8), Gmail accounts, OCR for scanned PDFs, the daily digest and JSON logs. The worker reads mail and records what it would do. While `Worker.DryRun` is `true` (the default) it writes nothing to any calendar, and no invite goes out until you switch a role on.

**Already running an earlier version (v0.3.0 was the shadow-mode build)?** Skip to section 9a (from v0.3.0), 9b (from v0.7.1), 9c (from v0.8.0) or 9d (from v0.8.1). They list exactly what changed and what to do. This page was first written for v0.3.0 and has been brought up to v0.8.2.

What was tested: the same Dockerfile and compose settings (non-root user 568, read-only root filesystem, all capabilities dropped) were run on Docker Desktop for the shadow-mode build, including sign-in, restarts and a mid-cycle kill. The OCR tools added in v0.7.0 (Tesseract and `pdftoppm`) have **not** been run yet: the unit tests use stand-ins for them. Section 6 has a short check that proves they work in your container. The TrueNAS-specific parts below (menu names, app naming) were written from documentation, not from a TrueNAS box, so treat the UI labels as a guide. They change between TrueNAS versions.

## 0. Before you start

- [ ] TrueNAS SCALE 24.10 or later (custom apps are Docker Compose based).
- [ ] The Entra app registration exists and you have its **application (client) ID** and, for a Microsoft 365 mailbox, your **tenant ID**. See [ENTRA-SETUP.md](ENTRA-SETUP.md).
- [ ] Ollama is reachable from the NAS and has the model installed. From the TrueNAS shell:

  ```
  curl -s http://<ollama-host>:11434/api/tags
  ```

  The reply should list `gemma4:12b-it-q8_0` (or whichever tag you configure). On the Ollama host, `OLLAMA_HOST=0.0.0.0` makes it listen on the LAN, and its firewall should allow the LAN only.
- [ ] A release tag exists in Git (this page uses `v0.8.2`). You build from a tag, never from `main`.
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
    "Model": "gemma4:12b-it-q8_0"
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
    "DefaultAppointmentMinutes": 30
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
    "TrustedSenders": ["@<your dentist's domain>", "@<your GP's domain>"]
  },
  "Alerts": { "NtfyUrl": "", "Topic": "", "DigestEnabled": true, "DigestTime": "07:30" }
}
```

Notes:

- Backslashes in JSON are doubled: `Inbox\\Receipts`.
- The two `Calendar` options after `AccountId` are shown with their defaults, so you can see them and change them: `AppointmentReminderMinutes` is how long before an appointment its reminder fires (10080 = 1 week, 1440 = 1 day, 0 to 40320), and `DefaultAppointmentMinutes` is how long an appointment lasts when the email gives a start but no end time (30, from 1 to 1440). You can delete either line to get the same default. See "Appointment length and reminder" below.
- Leave both `Enabled` switches `false` while you are only watching. Even with `DryRun` off, no invite goes out until a role's `Enabled` is `true`. Turning one on needs that role's address.
- `TrustedSenders` and `AlwaysInviteSenders` entries are either `@domain` (that exact domain) or a full address.
- `TrustedAuthservId` (optional, per Microsoft account, for example `hotmail.com`) makes only a topmost `Authentication-Results` header written by that server count as the sender verdict. Leave it out unless you know your mailbox host's name.
- The settings are checked when the app starts. A mistake stops it with a clear message in the logs, and the container then restarts and fails again. Read the logs (section 6) rather than guessing.
- Storage paths already default to `/data`, `/keys` and `/secrets`, which match the compose file, so don't set them.
- The file contains your IDs and addresses. Keep it on the NAS. Never commit it.

Optional phone alerts: set `NtfyUrl` and `Topic`, and if your ntfy server needs a token, save it as `secrets/ntfy-token.txt` (`sudo chmod 600`). Without ntfy, alerts only appear in the log. [NTFY-SETUP.md](NTFY-SETUP.md) walks through it step by step, using the free public ntfy.sh service or your own server on the NAS (no subscription either way).

**Appointment length and reminder.** Appointments get a reminder 1 week before they start, and an appointment with a start time but no end time lasts 30 minutes. Both are settings in the `Calendar` section and need no entry unless you want a different value: `"Calendar": { "AccountId": "ms-personal", "AppointmentReminderMinutes": 10080, "DefaultAppointmentMinutes": 30 }`. `AppointmentReminderMinutes` is minutes before the start (1440 is one day, 10080 is one week) and can be 0 to 40320 (4 weeks; Microsoft publishes no limit, so that cap is ours). `DefaultAppointmentMinutes` can be 1 to 1440. A value outside its range stops the app at start-up with a message in the log. The work-invite check (does the appointment fall in working hours?) uses the same default length. Bills are not affected: they use `BillReminderDaysBefore` and `BillReminderTime`. Events already in your calendar keep the length and reminder they were created with. If your settings file on the NAS sets `AppointmentReminderMinutes` itself (for example `1440` from an older copy), that value wins over the new default, so change or remove it. An appointment that starts less than a week after its email is processed gets a reminder time that has already passed, so Outlook shows the reminder straight away: that is a heads-up, and there is no second reminder closer to the day. `calendar-selftest --commit` (section 8) creates its test event with your configured reminder and checks that the calendar kept it.

**Daily digest.** Once a day, from `DigestTime` (07:30 Sydney time) on the first cycle after it, the app sends one short message to the same ntfy topic: how many messages it handled in the last 24 hours by outcome, how many review items are waiting (from the last 14 days), how many were parked after repeated failures, and any account that has not had a successful poll for over an hour or whose latest poll failed (it comes at high priority when there is one). It holds counts and your account ids from the config, nothing from any email. It is sent once per day even if the app restarts. Set `DigestEnabled` to `false` to turn it off. With no ntfy URL the digest is written to the log instead. `StaleAfterMinutes` (default 60) and `ReviewWindowDays` (default 14) change what counts as stale and as waiting.

**Scanned PDFs.** The image includes Tesseract (English) and `pdftoppm`. A PDF attachment with no text layer is turned into page images and read by OCR: at most the first 5 pages, and 30 seconds in total for each file, and at most 3 scanned files per email. If OCR cannot read a file, that file counts as having no text and the email carries on. The `Ocr` section (`Enabled`, `MaxPages`, `TimeoutSeconds`, `MaxFilesPerMessage`, `Language`) can change this; it needs no entry unless you want to. The page images exist only in the container's temporary folder for a few seconds and are deleted straight away. OCR is on by default and needs nothing from you beyond the new image; set `"Ocr": { "Enabled": false }` to switch it off.

## 3. Get the image onto the NAS

Choose **one** option. Option B is the safer default while the repository is private.

### Option A: let the compose file build from Git

Works if the NAS can fetch the repository without credentials, which means a public repository. `deploy/compose.yaml` already has the build line:

```
build:
  context: https://github.com/<your-github-user>/mail-reminder.git#v0.8.2
  dockerfile: deploy/Dockerfile
```

Skip to section 4 and paste `deploy/compose.yaml`, with the pool paths adjusted.

### Option B: clone, build once, run the image

For a private repository, use a read-only credential made for this one job: a **deploy key** (preferred) or a **fine-grained token** limited to this repository with read-only Contents access.

```
cd /mnt/tank/apps/mail-reminder
sudo git clone --branch v0.8.2 --depth 1 https://github.com/<your-github-user>/mail-reminder.git src
sudo docker build -f src/deploy/Dockerfile -t mail-reminder:0.8.2 src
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
       image: mail-reminder:0.8.2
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

**What it shows.** For each email: when it arrived (dd/mm/yyyy, Sydney time), the account, the sender's domain, a status (event created, no bill or appointment found, skipped, held for review, shadow mode, failed), what the app found (counterparty, amount, date), an "Archive?" column, and an "Open email" link to the message in Outlook or Gmail. The advice has three values: **Safe to archive** (the app made an event from everything it found, or the email was a native calendar invite that Outlook handles itself), **Glance first: nothing found** (the app found no bill or appointment in it, or never read it because the filters skipped it, so archive it only if you can see it is not one), and **Keep for now** (something is waiting on you, it failed, or it was processed in shadow mode, where no event exists yet). The advice is only advice: the page cannot touch your mail. It never shows subjects, email text or sender addresses; the Gmail "Open email" link does contain your own Gmail address. Emails processed before v0.8.0 show the sender as "not recorded". There is a From/To date filter, 7 days by default. Filters by sender and status come later.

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
| The sender's DMARC result is a pass (`RequireAuthenticatedSender`) | yes | yes |
| The sender is in `TrustedSenders` (text route), or in `Spouse.AlwaysInviteSenders` (rule route) | yes | `TrustedSendersOnly`, default yes |
| The email asks for the partner, and the model's quoted words are in the email | text route only | no |
| The kind is allowed | yes | appointment only |
| The appointment overlaps your working hours on a working day | no | yes |
| The role's `Enabled` is `true` | yes | yes |

An unknown DMARC result gives at most a "Suggested: invite ..." note in the event. A failed one gives nothing.

## 9. Upgrading and rolling back

1. Take a ZFS snapshot of `tank/apps/mail-reminder`. Database changes are forward-only.
2. Option B: `git -C src fetch --tags`, `git -C src checkout <new tag>`, then build with a new tag, for example `-t mail-reminder:0.8.2`. Option A: change the tag in the `context:` line.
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
2. **Build `v0.8.2`** (Option B: `fetch --tags`, `checkout v0.8.2`, then `sudo docker build -f src/deploy/Dockerfile -t mail-reminder:0.8.2 src` from `/mnt/tank/apps/mail-reminder`). The image is now based on Microsoft's ASP.NET Core image (a little bigger than before), so the first build pulls it and needs internet. This is required even if you never use the page.
3. **Edit the app's YAML:** change `image:` to `mail-reminder:0.8.2` (and the build `context:` tag for Option A), and add under the service:

   ```yaml
   ports:
     - "8088:8088"
   ```
4. **Settings file: nothing is required.** The page is off unless you add `"Web": { "Enabled": true }`.
5. **Database: upgraded automatically** on first start (a new `sender_domain` column). Existing rows keep working and show the sender as "not recorded"; new mail gets its sender domain recorded. The snapshot is your way back.
6. **Check the log** for `Polling every 00:10:00`, `Web page is off (Web.Enabled is false)` and one clean `Cycle done`. Then follow section 7a if you want the page.

### 9c. Upgrading from v0.8.0 to v0.8.1

v0.8.1 changes two defaults and adds two settings (see "Appointment length and reminder" in section 2). Appointments with a start but no end time now last 30 minutes (was 60), and appointment reminders fire 1 week before (was 1 day).

1. **Snapshot** `tank/apps/mail-reminder`, then build the newest tag (`v0.8.2` or later) and change the YAML `image:` (and the Option A `context:` tag) as in 9b. No other YAML change.
2. **Settings file:** if it sets `AppointmentReminderMinutes` itself (for example `1440`), that value still wins. Remove it to get the new one-week default.
3. **Database:** unchanged.
4. **Check the log** for one clean `Cycle done`. Events already in the calendar keep their old length and reminder.
5. **Before going live**, run `calendar-selftest --commit` (section 8). It now also checks that Outlook.com keeps the one-week reminder.

### 9d. Upgrading from v0.8.1 to v0.8.2

v0.8.2 only restyles the processed-mail web page (section 7a): a green and cream look with a styled sign-in page. Nothing else changes: no settings, no database change, no new permissions.

1. **Snapshot** `tank/apps/mail-reminder`, then build `v0.8.2` and change the YAML `image:` (and the Option A `context:` tag) as in 9b.
2. **Check the log** for one clean `Cycle done`. If you use the page, reload it.

## 10. Backup

- Add the dataset to your existing periodic snapshot task.
- Exclude it from any replication target that is not encrypted. It holds a refresh token that can read your mailbox.
- To move to new hardware, restore the dataset. The sign-in comes with it. If you only copy `config/` and `data/` and leave `keys/` behind, you will have to sign in again.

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
