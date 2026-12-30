# Deploying MailReminder on TrueNAS

This page takes you from an empty TrueNAS box to a worker polling your mailbox in shadow mode. The worker reads mail and records what it would do. While `Worker.DryRun` is `true` (the default) it writes nothing to any calendar. Section 8 covers switching on calendar writes, and no version sends invites yet.

What was tested: the same Dockerfile and compose settings (non-root user 568, read-only root filesystem, all capabilities dropped, 512 MB limit) were run on Docker Desktop, including sign-in, restarts and a mid-cycle kill. The TrueNAS-specific parts below (menu names, app naming) were written from documentation, not from a TrueNAS box, so treat the UI labels as a guide. They change between TrueNAS versions.

## 0. Before you start

- [ ] TrueNAS SCALE 24.10 or later (custom apps are Docker Compose based).
- [ ] The Entra app registration exists and you have its **application (client) ID** and, for a Microsoft 365 mailbox, your **tenant ID**. See [ENTRA-SETUP.md](ENTRA-SETUP.md).
- [ ] Ollama is reachable from the NAS and has the model installed. From the TrueNAS shell:

  ```
  curl -s http://<ollama-host>:11434/api/tags
  ```

  The reply should list `gemma4:12b-it-q8_0` (or whichever tag you configure). On the Ollama host, `OLLAMA_HOST=0.0.0.0` makes it listen on the LAN, and its firewall should allow the LAN only.
- [ ] A release tag exists in Git (for example `v0.3.0`). You build from a tag, never from `main`.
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
   | `secrets/` | optional `ntfy-token.txt` | read-only |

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
  "Calendar": { "AccountId": "ms-personal" },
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
  "Alerts": { "NtfyUrl": "", "Topic": "" }
}
```

Notes:

- Backslashes in JSON are doubled: `Inbox\\Receipts`.
- Leave both `Enabled` switches `false` while you are only watching. Even with `DryRun` off, no invite goes out until a role's `Enabled` is `true`. Turning one on needs that role's address.
- `TrustedSenders` and `AlwaysInviteSenders` entries are either `@domain` (that exact domain) or a full address.
- `TrustedAuthservId` (optional, per Microsoft account, for example `hotmail.com`) makes only a topmost `Authentication-Results` header written by that server count as the sender verdict. Leave it out unless you know your mailbox host's name.
- The settings are checked when the app starts. A mistake stops it with a clear message in the logs, and the container then restarts and fails again. Read the logs (section 6) rather than guessing.
- Storage paths already default to `/data`, `/keys` and `/secrets`, which match the compose file, so don't set them.
- The file contains your IDs and addresses. Keep it on the NAS. Never commit it.

Optional phone alerts: set `NtfyUrl` and `Topic`, and if your ntfy server needs a token, save it as `secrets/ntfy-token.txt` (`sudo chmod 600`). Without ntfy, alerts only appear in the log.

## 3. Get the image onto the NAS

Choose **one** option. Option B is the safer default while the repository is private.

### Option A: let the compose file build from Git

Works if the NAS can fetch the repository without credentials, which means a public repository. `deploy/compose.yaml` already has the build line:

```
build:
  context: https://github.com/<your-github-user>/mail-reminder.git#v0.3.0
  dockerfile: deploy/Dockerfile
```

Skip to section 4 and paste `deploy/compose.yaml`, with the pool paths adjusted.

### Option B: clone, build once, run the image

For a private repository, use a read-only credential made for this one job: a **deploy key** (preferred) or a **fine-grained token** limited to this repository with read-only Contents access.

```
cd /mnt/tank/apps/mail-reminder
sudo git clone --branch v0.3.0 --depth 1 https://github.com/<your-github-user>/mail-reminder.git src
sudo docker build -f src/deploy/Dockerfile -t mail-reminder:0.3.0 src
```

If you cloned with a token in the URL, remove it from the stored remote straight away:

```
sudo git -C src remote set-url origin https://github.com/<your-github-user>/mail-reminder.git
```

The first build downloads the .NET images and takes a few minutes. Check it with `sudo docker images mail-reminder`.

## 4. Create the app

1. Go to **Apps > Discover Apps > Custom App** (the label may read **Install via YAML**).
2. Name it `mail-reminder`.
3. Paste the YAML below. For Option A, use `deploy/compose.yaml` from the repository instead (it contains the `build:` block).

   ```yaml
   services:
     mail-reminder:
       image: mail-reminder:0.3.0
       container_name: mail-reminder
       restart: unless-stopped
       user: "568:568"
       read_only: true
       tmpfs: [/tmp]
       cap_drop: [ALL]
       security_opt: ["no-new-privileges:true"]
       mem_limit: 512m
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
5. Save and deploy. The app publishes no ports. It only makes outbound connections (Microsoft, Ollama, ntfy).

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

3. It prints a short code and an address. Open the address in any browser, enter the code, and sign in as the account whose mail should be read. Approve the consent screen the first time.
4. Success prints `Signed in. The inbox has N messages.` The running worker picks the sign-in up at its next poll. No restart is needed.

The token is stored encrypted in `keys/`. It survives restarts and upgrades. If the code expires (about 15 minutes), run the command again.

### Gmail accounts

To read a Gmail account as well, follow [GOOGLE-SETUP.md](GOOGLE-SETUP.md). In short: add the account under `Accounts.Gmail` in `config/appsettings.json`, put the Google client file in `secrets/google-client.json` (Gmail API) or the app password in `secrets/imap-<id>.txt` (IMAP), and import the sign-in token with `import-token google`. Restart the app afterwards. Calendar writes still go to the Microsoft account in `Calendar.AccountId`.

## 6. Check that it works

```
sudo docker logs --tail 40 mail-reminder
```

Look for:

- `Polling every 00:10:00 in shadow mode (no calendar writes)`
- `Cycle done: <N> messages, 0 accounts failed`. The first cycle reads the last 14 days (`BackfillDays`) and can take a few minutes because every candidate message goes through the model.
- Later cycles show `Cycle done: 0 messages` when there is no new mail.

Also check:

- **Health:** `sudo docker inspect mail-reminder --format '{{.State.Health.Status}}'` should say `healthy` once the 15-minute start period ends.
- **Files:** `data/` now holds `mailreminder.db` and `heartbeat`. `keys/` holds `msal-ms-personal.bin` and a `dp/` folder.
- **Restart test:** restart the app from the UI. The next cycle should log `0 messages` and no sign-in alert, which shows the token and the database survived.

The logs deliberately contain no subjects, bodies or addresses. They show account ids, short hashes of message ids, outcomes and error types.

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

## 8. Going live (calendar writes)

Only do this when the shadow-mode review in section 7 looks right and your corpus numbers pass (precision at least 95%, every date exact, no wrong invites). Until then leave `Worker.DryRun` as `true`.

1. Take a ZFS snapshot of the dataset.
2. In `config/appsettings.json`, set `"Worker": { "DryRun": false }` and restart the app.
3. The log shows `LIVE: calendar writes are ON` each cycle. Each new bill or appointment that reaches the model now creates one event in the calendar of `Calendar.AccountId`: Accepted items in the `Auto-Reminder` category, Review items in `Auto-Reminder: Review`. No invites are sent in this version.
4. Check the first few events in Outlook: the date, the time zone, and a reminder at 09:00 for bills.
5. To stop writing, set `DryRun` back to `true` and restart. Events already created stay. Delete them in Outlook, or filter by category.

Notes:

- Invites are a separate step: see "Turning on invites" below.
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
2. Option B: `git -C src fetch --tags`, `git -C src checkout <new tag>`, then build with a new tag, for example `-t mail-reminder:0.4.0`. Option A: change the tag in the `context:` line.
3. Edit the app's YAML: change the `image:` tag (and the build `context:` tag for Option A), then save to redeploy.
4. Roll back by pointing the YAML at the previous tag. If the new version changed the database, roll back from the snapshot instead.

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

## 12. Removing it

Stop and delete the app in the TrueNAS UI. To remove the stored sign-in, delete the dataset's `keys/` contents. To revoke access at Microsoft's end, remove the app's consent in the Entra portal (Enterprise applications) or delete the registration.
