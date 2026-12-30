# Phone alerts with ntfy

MailReminder can send two kinds of message to your phone through [ntfy](https://ntfy.sh): urgent alerts (sign in again, Ollama unreachable, an account that keeps failing, a message parked) and one daily digest (counts, review items waiting, accounts not polled lately). Without ntfy they only go to the log.

**You do not need a subscription.** ntfy is open source, and there are two free ways to use it:

| | A. The free public service (ntfy.sh) | B. Your own ntfy server on the NAS |
| --- | --- | --- |
| Cost | Free, no account | Free |
| Setup | Five minutes, no server | A second small app on TrueNAS |
| Privacy | Messages pass through ntfy.sh. The topic name acts as the password | Everything stays on your network |
| Alerts when you are away from home | Yes | Only if your phone can reach the NAS from outside (VPN such as Tailscale, a tunnel, or a reverse proxy with HTTPS) |
| Limits | About 250 messages a day per sender. This app sends a handful | None |

What the messages contain: account ids from your config (such as `ms-personal`), counts, short hashes of message ids and plain-English instructions. **Never** a subject, a sender, an address, an amount or any email text. That is why option A is reasonable even though the service is public.

Start with A. Move to B later if you want everything on your own network. Only the `NtfyUrl` setting changes.

The two paid ntfy plans (Pro and Business) only add higher limits and reserved topic names. You don't need them.

---

## Option A: the free public service

1. **Install the ntfy app** on your phone (Android: Google Play or F-Droid. iPhone: the App Store).
2. **Choose a topic name that nobody can guess.** On ntfy.sh anyone who knows a topic name can read it and post to it, so the name is your password. Make a long random one. On the NAS shell, or any machine with OpenSSL:

   ```
   echo "mailreminder-$(openssl rand -hex 12)"
   ```

   It prints something like `mailreminder-3f9a1c0b7d2e48a65b1c9d04`. Do not use a name like `mailreminder` or your own name.
3. **Subscribe** in the app: tap **+**, leave the server as `ntfy.sh`, enter the topic name, subscribe. Allow notifications when the phone asks. On Android, also exempt the app from battery optimisation, or alerts can arrive late.
4. **Test it from the NAS shell** (use your topic):

   ```
   curl -d "Hello from the NAS" https://ntfy.sh/<your-topic>
   ```

   The message should arrive on your phone within a few seconds. If it doesn't, fix this before touching the app.
5. **Tell MailReminder.** In `/mnt/tank/apps/mail-reminder/config/appsettings.json`:

   ```json
   "Alerts": { "NtfyUrl": "https://ntfy.sh", "Topic": "<your-topic>", "DigestEnabled": true, "DigestTime": "07:30" }
   ```

   There is no token for the public service, so you don't need `secrets/ntfy-token.txt`. Restart the app.

Go to "Check that it works" below.

---

## Option B: your own server on the NAS

This is a second TrueNAS custom app, separate from `mail-reminder`. It was written from the ntfy documentation and has not been run on a TrueNAS box, so treat the menu names as a guide. The ntfy reference is <https://docs.ntfy.sh/config/>.

### 1. Folder

In the TrueNAS shell, next to the other app:

```
cd /mnt/tank/apps
sudo mkdir -p ntfy/data
sudo chown -R 568:568 ntfy
sudo chmod 700 ntfy/data
```

(Create `tank/apps/ntfy` as a dataset in the UI instead if you want it snapshotted on its own.)

### 2. The app

**Apps > Discover Apps > Custom App** (or **Install via YAML**), name it `ntfy`, and paste this. Replace `<nas-ip>` with the NAS's LAN address. The official image is `binwiederhier/ntfy`.

```yaml
services:
  ntfy:
    image: binwiederhier/ntfy
    container_name: ntfy
    command: serve
    restart: unless-stopped
    user: "568:568"
    cap_drop: [ALL]
    security_opt: ["no-new-privileges:true"]
    environment:
      TZ: Australia/Sydney
      NTFY_BASE_URL: http://<nas-ip>:8080
      NTFY_LISTEN_HTTP: ":8080"
      NTFY_CACHE_FILE: /var/lib/ntfy/cache.db
      NTFY_AUTH_FILE: /var/lib/ntfy/auth.db
      NTFY_AUTH_DEFAULT_ACCESS: deny-all
      NTFY_UPSTREAM_BASE_URL: https://ntfy.sh
    ports:
      - "8080:8080"
    volumes:
      - /mnt/tank/apps/ntfy/data:/var/lib/ntfy
```

What the settings do:

- `NTFY_BASE_URL` is the address your phone uses to reach the server. If you later put the server behind HTTPS (for example `https://ntfy.example.com`), change it here and in `NtfyUrl`. It must not contain a path.
- `NTFY_AUTH_DEFAULT_ACCESS: deny-all` means nothing can be read or posted without a login. Always set this on your own server.
- `NTFY_UPSTREAM_BASE_URL: https://ntfy.sh` is only for iPhones. iOS can't keep a connection open, so a self-hosted server asks ntfy.sh to wake the phone. The request carries no message text, only a message id. It does no harm on Android, and you can delete the line if you don't have an iPhone.
- Port 8080 is used inside the container so it runs without any extra privileges. Change the left-hand number in `ports` if 8080 is taken on the NAS.

Deploy it, then check `sudo docker logs --tail 20 ntfy` shows it listening on `:8080`.

### 3. Create two users

Following least privilege, one user for MailReminder that can only post, and one for your phone that can only read. Pick the topic name (it no longer needs to be a secret, but keep it unusual): here `mailreminder`.

```
sudo docker exec -it ntfy ntfy user add mailreminder-bot
sudo docker exec -it ntfy ntfy user add phone
sudo docker exec ntfy ntfy access mailreminder-bot mailreminder write-only
sudo docker exec ntfy ntfy access phone mailreminder read-only
```

Each `user add` asks for a password: choose a long one and keep it in your password manager. Then make a token for the bot, which the app will send as its login:

```
sudo docker exec ntfy ntfy token add mailreminder-bot
```

It prints a token that starts with `tk_`. Save it on the MailReminder side, without a trailing newline:

```
sudo sh -c 'printf "%s" "<the tk_ token>" > /mnt/tank/apps/mail-reminder/secrets/ntfy-token.txt'
sudo chown 568:568 /mnt/tank/apps/mail-reminder/secrets/ntfy-token.txt
sudo chmod 600 /mnt/tank/apps/mail-reminder/secrets/ntfy-token.txt
```

### 4. Test it from the NAS

```
curl -u mailreminder-bot:<its password> -d "Hello from the NAS" http://<nas-ip>:8080/mailreminder
```

You should get a JSON reply. A reply `{"code":40301,...}` means the user or its access is wrong. (Posting without `-u` should be refused, which proves `deny-all` works.)

### 5. Phone

1. Install the ntfy app.
2. In **Settings > General > Default server**, enter `http://<nas-ip>:8080` (the same value as `NTFY_BASE_URL`).
3. Under **Settings > Manage users**, add the server with the `phone` user and its password.
4. Tap **+**, enter the topic `mailreminder`, and subscribe. Run the `curl` from step 4 again: it should arrive.

At home on Wi-Fi this works as is. **Away from home the phone can't reach a LAN address.** To get alerts everywhere, choose one:

- **Tailscale** (simplest): install it on the NAS and the phone, then use the NAS's Tailscale name or address as `NTFY_BASE_URL` and in the phone app.
- A **tunnel or reverse proxy** with a valid HTTPS certificate (for example Cloudflare Tunnel, or your existing proxy). Use the HTTPS address as `NTFY_BASE_URL` and `NtfyUrl`. Do not expose plain port 8080 to the internet.
- Or use option A for alerts and keep this server only for other things.

### 6. Tell MailReminder

In `/mnt/tank/apps/mail-reminder/config/appsettings.json`:

```json
"Alerts": { "NtfyUrl": "http://<nas-ip>:8080", "Topic": "mailreminder", "DigestEnabled": true, "DigestTime": "07:30" }
```

Use the NAS's LAN address and not `localhost`: inside the `mail-reminder` container `localhost` is the container itself. Restart the `mail-reminder` app.

---

## Check that it works

1. **The log.** `sudo docker logs --tail 40 mail-reminder` should show no `ntfy returned HTTP ...` line. A `401` or `403` means the token is missing or wrong (option B) or the topic is wrong.
2. **The digest.** The first digest is sent on the first cycle after `DigestTime` on any day it hasn't been sent. If you restart the app after 07:30 and none went out today, one arrives within a cycle, and the log says `Daily digest sent for yyyy-MM-dd`. If it was already sent today, the next one comes tomorrow morning. Use the `curl` test above in the meantime.
3. **An alert.** An alert is sent the same way. The easiest one to see on purpose is stopping Ollama for about 35 minutes: after three failed cycles you get "Ollama unavailable" at high priority. Start Ollama again afterwards. Nothing is lost while it is down.

A message ntfy refuses is never counted as sent: the alert or digest is tried again on the next cycle.

---

## Other options

MailReminder can only talk to ntfy at the moment. If you'd prefer another service, these are the usual alternatives. Each would need a small change to the app, which is easy to add on request:

- **Pushover**: a one-off purchase per platform after a free trial, no subscription.
- **Telegram bot**: free. You create a bot with @BotFather and send messages to your own chat.
- **Email to yourself** over SMTP: free, but slower and easy to miss.
- **Gotify**: another self-hosted server, Android only.

ntfy is the simplest to run and works on both Android and iPhone, which is why the app uses it.
