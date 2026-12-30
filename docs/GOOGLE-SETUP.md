# Adding a Gmail account to MailReminder

MailReminder can read a Gmail account's inbox with read-only access and turn bills and appointments into reminders, exactly as it does for a Microsoft mailbox. Events are still written to the Outlook calendar. A Gmail account can never be written to by this app.

There are two ways in. Use the first unless it is blocked:

| | Gmail API (recommended) | IMAP with an app password (fallback) |
| --- | --- | --- |
| Access | Read-only Google sign-in (`gmail.readonly`) | A 16-character app password, which gives **full** mailbox access to anything that holds it |
| Upkeep | Sign in once. Tokens refresh by themselves | None, until you revoke the password |
| Risk if leaked | Read access to mail | Read, send and delete. The code only opens folders read-only, but the password itself allows more |
| Needs | A Google Cloud project, once, for all your Gmail accounts | 2-Step Verification on the account |

Both need a consumer `@gmail.com` account. Google Workspace accounts often block third-party sign-in and don't allow app passwords.

---

## Option A: the Gmail API

### A1. Create the Google Cloud project (once, for all your Gmail accounts)

1. Go to https://console.cloud.google.com and sign in with one of your Gmail accounts.
2. Create a project named `MailReminder`.
3. Go to **APIs & Services > Library**, search for **Gmail API**, and select **Enable**.
4. Go to **Google Auth Platform** (older consoles call it **OAuth consent screen**) and set it up:
   - **App name:** `MailReminder`. **User support email:** your address.
   - **Audience:** **External**.
   - **Test users:** add every Gmail address you want to read.
   - **Data access (scopes):** add exactly one scope, `https://www.googleapis.com/auth/gmail.readonly`. Add nothing else.
5. Go to **Clients > Create client**, choose application type **Desktop app**, name it `MailReminder`, and download the JSON file. Keep it somewhere private. It's called the client file below.

Google moves these menus around, so go by the names. The scope is the part that matters.

### A2. Stop the 7-day expiry

While the consent screen is in **Testing**, Google expires the sign-in after **7 days**, and you would have to repeat A4 weekly.

- In the Google Auth Platform **Audience** page, try **Publish app** (set the status to **In production**). If that works, you'll see an "unverified app" warning when you sign in. Click **Advanced**, then **Go to MailReminder (unsafe)**. It is your own app and you are the only user.
- If **Publish** is disabled for your project, the 7-day limit stays. Use Option B for that account instead.

You can tell which one you have after 8 days: if the worker still reads the account, it is not expiring.

### A3. Describe the account in the settings

Add the account to `Accounts.Gmail` in your settings file (on the NAS, and in `appsettings.Local.json` on the PC where you'll sign in):

```json
"Accounts": {
  "Gmail": [
    { "Id": "gmail-1", "Address": "<you>@gmail.com", "Mode": "Api", "Labels": ["INBOX"] }
  ]
}
```

- `Id` becomes part of a file name: letters, digits, `.`, `_` and `-` only.
- `Address` must be the account's full address. The app checks the sign-in belongs to it and refuses a token for any other mailbox.
- `Labels` defaults to `INBOX`. Use `"Label_123"`-style ids or names for other labels.

Put the client file on the NAS as `secrets/google-client.json` (it only identifies the app and is low sensitivity, but it still stays out of git).

### A4. Sign in (on a PC with a browser)

From the repository folder on the PC:

```
dotnet run --project src/MailReminder.Cli -- auth google --account gmail-1 --client <path to client file> --out gmail-1.token.json
```

A browser opens. Sign in as the Gmail account and approve **read-only** access. The command then:

1. Checks the sign-in belongs to the configured address. Nothing is written if it doesn't.
2. Writes `gmail-1.token.json`. This file is **plaintext** and holds a refresh token. Treat it like a password.

If Google returns no refresh token, remove the app at https://myaccount.google.com/permissions and run the command again.

### A5. Move the token to the NAS and encrypt it

Send the file straight into the container's memory-only `/tmp`, so it never lands on the NAS disk (replace `nas` with your NAS address and the container name if TrueNAS prefixed it):

```
ssh <you>@nas "sudo docker exec -i mail-reminder sh -c 'cat > /tmp/gmail-1.token.json'" < gmail-1.token.json
```

Then, on the NAS shell:

```
sudo docker exec mail-reminder dotnet /app/cli/MailReminder.Cli.dll import-token google --account gmail-1 --file /tmp/gmail-1.token.json --config /app/worker/appsettings.Production.json
```

It encrypts the token into `keys/google-gmail-1.bin`, deletes the plaintext, and refuses any token whose scope is not exactly `gmail.readonly`.

Finally, **delete `gmail-1.token.json` on your PC**, including the recycle bin and any sync folder.

### A6. Check it

Restart the app. The log should show the account in the next cycle (`Cycle done: N messages, 0 accounts failed`). The first cycle reads the last 14 days. After that it only asks Gmail for what changed since last time.

---

## Option B: IMAP with an app password

1. On the Google account, turn on **2-Step Verification** (https://myaccount.google.com/security).
2. Create an **app password** named `MailReminder` (https://myaccount.google.com/apppasswords). Google shows 16 characters once.
3. If the account's Gmail settings show IMAP as disabled, enable it. Newer accounts have it on.
4. Save the password on the NAS as `secrets/imap-<id>.txt`, mode `600`, and nothing else in the file:

   ```
   sudo sh -c 'printf "%s" "<the 16 characters>" > /mnt/tank/apps/mail-reminder/secrets/imap-gmail-2.txt'
   sudo chown 568:568 /mnt/tank/apps/mail-reminder/secrets/imap-gmail-2.txt
   sudo chmod 600 /mnt/tank/apps/mail-reminder/secrets/imap-gmail-2.txt
   ```
5. Describe the account:

   ```json
   { "Id": "gmail-2", "Address": "<other>@gmail.com", "Mode": "Imap", "Folders": ["INBOX"] }
   ```
6. Restart the app.

**Sender checks in IMAP mode:** the source is hard-wired to `imap.gmail.com`, so it trusts only the `Authentication-Results` header written by `mx.google.com`, the same as the Gmail API.

**How it stays read-only:** the code connects to `imap.gmail.com` over TLS and can only open a folder read-only. It never sets flags, moves, deletes or expunges, and there is a test that fails if any code path could. The password is still all-powerful if it leaks, so keep `secrets/` at mode `700` on an encrypted dataset, and revoke the app password if you ever doubt it.

---

## What to expect

- **Shadow first.** Leave a new Gmail account in shadow mode (`Worker.DryRun: true`) for about a week before enabling calendar writes. Read the results as in the TrueNAS guide.
- **Sender checks.** For Gmail the worker reads only the `Authentication-Results` header stamped by `mx.google.com` and only the topmost one. A sender can't fake a "pass" by adding their own header.
- **No replies, no changes.** Nothing is sent, labelled, archived or deleted in the Gmail account.

## If something goes wrong

| What you see | Cause | Fix |
| --- | --- | --- |
| Alert "Sign in again" for a Gmail account | The token was revoked, expired (the 7-day Testing limit), or never imported | Repeat A4 and A5, or use Option B |
| `import-token` says the scope must be exactly gmail.readonly | The token was made with another scope | Make sure the consent screen has only `gmail.readonly`, remove the app at myaccount.google.com/permissions, and sign in again |
| `auth google` says it was a different mailbox | You signed in as another Google account | Run it again and choose the account in `Address` |
| Google shows "access blocked" or "app not verified" and won't continue | The address isn't a test user, or the app is in Testing and can't be published | Add the address under Test users, or use Option B |
| Alert "Sign in again" for an IMAP account | The app password is wrong, revoked, or the file is empty | Create a new app password and replace the file |
| Log: `belongs to a different mailbox` | The imported token is for another account | Import the right token for that account id |
| Nothing is read after the first cycle | `Labels` or `Folders` name something that doesn't exist | Check the names. Gmail labels are case-insensitive |
