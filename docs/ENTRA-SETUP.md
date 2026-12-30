# Entra app registration for MailReminder

MailReminder signs in to Microsoft Graph with an app registration in Microsoft Entra ID. This page walks through creating it, wiring it into the config and checking that sign-in works. It takes about 10 minutes.

The app is a **public client**: there is **no client secret**, and nothing you create here is a secret. You finish with two IDs (the application ID and, for a Microsoft 365 mailbox, your tenant ID) that go in your local config only.

## 1. Choose the account type first

Pick the row that matches the mailbox you want to read and write. **Choose before you create the registration.** Changing the sign-in audience afterwards is unreliable: in testing, the portal showed the new value but Microsoft's sign-in service kept rejecting the app (AADSTS9002346) until a fresh registration was made.

| The mailbox is... | Sign-in audience | `TenantId` in config | Authority used |
| --- | --- | --- | --- |
| A personal Microsoft account (outlook.com, hotmail.com, live.com) | Personal Microsoft accounts only | leave blank | `login.microsoftonline.com/consumers` |
| A Microsoft 365 mailbox in **your own** tenant | Accounts in this organizational directory only (single tenant) | your tenant ID | `login.microsoftonline.com/<tenant id>` |
| Someone else's work account (an employer) | Not supported | | |

Why not an employer account: it needs their admin's approval, and it puts your personal bills and appointments into their mailbox, where their retention and eDiscovery rules apply.

A work-style account must have an **Exchange Online mailbox** (a Microsoft 365 licence that includes Exchange). A bare Entra user without a licence has no mail or calendar, and Graph will refuse the calls.

You also need a tenant to hold the registration. If you use a personal Microsoft account, create a free one by signing in to the Entra admin centre (https://entra.microsoft.com) with that account.

## 2. Create the registration in the portal

1. Sign in to https://entra.microsoft.com as an administrator of the tenant.
2. Go to **Identity > Applications > App registrations > New registration**.
3. **Name:** `MailReminder` (any name works).
4. **Supported account types:** choose the audience from step 1.
5. Leave **Redirect URI** empty, then select **Register**.
6. On the app's **Overview** page, copy the **Application (client) ID**. For a Microsoft 365 mailbox, also copy the **Directory (tenant) ID**.
7. Go to **Authentication > Add a platform > Mobile and desktop applications**. Tick `https://login.microsoftonline.com/common/oauth2/nativeclient` and select **Configure**.
8. Still on **Authentication**, scroll to **Advanced settings**, set **Allow public client flows** to **Yes**, and select **Save**. Device code sign-in does not work without this.
9. **Do not** add a client secret or a certificate.
10. Go to **API permissions > Add a permission > Microsoft Graph > Delegated permissions** and add exactly these four:

    | Permission | Why |
    | --- | --- |
    | `User.Read` | Identify the signed-in user |
    | `Mail.Read` | Read mail (never send or change it) |
    | `Calendars.ReadWrite` | Create reminder events (used from phase 4) |
    | `offline_access` | Keep the sign-in alive between polls |

    Add nothing else. The project treats the scope list as fixed.
11. Do not select **Grant admin consent** in the normal case. You approve once, as yourself, at first sign-in (section 5).

Menu labels move around in the portal from time to time. If one differs, the setting names above are what matter.

## 3. Or do the same with the Azure CLI

`az login` signs the CLI in to your tenant. Use `az login --allow-no-subscriptions` if the tenant has no Azure subscription, which is normal here.

Create the registration. Use `PersonalMicrosoftAccount` or `AzureADMyOrg` as the audience, from step 1. The command prints the new application ID:

```
az ad app create --display-name MailReminder --sign-in-audience AzureADMyOrg --is-fallback-public-client true --public-client-redirect-uris "https://login.microsoftonline.com/common/oauth2/nativeclient" --query appId -o tsv
```

Add the four delegated permissions, replacing `<app id>`. The GUIDs are Microsoft Graph's own, in the order `User.Read`, `Mail.Read`, `Calendars.ReadWrite`, `offline_access`:

```
az ad app permission add --id <app id> --api 00000003-0000-0000-c000-000000000000 --api-permissions e1fe6dd8-ba31-4d61-89e7-88639da4683d=Scope 570282fd-fa5c-430d-a7fd-fc8dc98a9dca=Scope 1ec239c2-d7c9-4623-a91a-a9775856bb36=Scope 7427e0e9-2fba-42fe-b0c0-848c9e6a8182=Scope
```

To double-check any GUID against Microsoft's own list (change the name to check another):

```
az ad sp show --id 00000003-0000-0000-c000-000000000000 --query "oauth2PermissionScopes[?value=='Mail.Read'].id" -o tsv
```

Confirm the registration:

```
az ad app show --id <app id> --query "{audience:signInAudience, publicClient:isFallbackPublicClient}"
az ad app permission list --id <app id>
```

You should see the audience you chose, `publicClient: true`, and exactly four `Scope` entries.

To find your tenant ID: `az account show --query tenantId -o tsv`.

## 4. Put the IDs in your config

The IDs are not secrets, but keep them out of the public repository. They belong in a local, gitignored file for development, and in `config/appsettings.json` on the NAS for deployment.

```json
{
  "Accounts": {
    "Microsoft": [
      {
        "Id": "ms-personal",
        "ClientId": "<application (client) id>",
        "TenantId": "<tenant id, or leave out for a personal Microsoft account>",
        "Folders": ["Inbox"]
      }
    ]
  },
  "Calendar": { "AccountId": "ms-personal" }
}
```

- `Id` becomes part of a file name for the token cache, so use letters, digits, `.`, `_` and `-` only.
- `Folders` takes well-known names (`Inbox`, `Archive`, ...), Graph folder ids, or a path of display names such as `Inbox\Receipts`.
- `TenantId` must be a GUID, or blank for a personal account.

## 5. Sign in once

Development machine:

```
dotnet run --project src/MailReminder.Cli -- auth microsoft --account ms-personal
```

In the container:

```
docker exec -it mail-reminder dotnet /app/cli/MailReminder.Cli.dll auth microsoft --account ms-personal --config /app/worker/appsettings.Production.json
```

The command prints a short code and an address. Open the address in any browser, enter the code, and sign in as the account whose mail and calendar should be used. The first time, Microsoft shows a consent screen listing the four permissions. Approve it. The code expires after about 15 minutes, so run the command again if it lapses.

Success looks like: `Signed in. The inbox has N messages.` The sign-in is cached, encrypted, in the keys folder, so it survives restarts.

## 6. If something goes wrong

| What you see | Cause | Fix |
| --- | --- | --- |
| "We couldn't find a Microsoft account" on the device login page | You entered a work or school address, but the app only accepts personal Microsoft accounts | Use a personal Microsoft account, or make a single-tenant registration (section 1) |
| AADSTS9002346: "configured for use by Microsoft Account users only" | The registration is personal-only, but the config has a `TenantId` | Create a new registration with the right audience. Editing the old one did not fix it in testing |
| AADSTS7000218: "client_assertion or client_secret" | **Allow public client flows** is No | Set it to Yes (section 2, step 8) |
| AADSTS700016: "application not found in the directory" | Wrong `ClientId`, or a `TenantId` that is not the registration's tenant | Re-copy both IDs from the app's Overview page |
| AADSTS65001: consent required | The permissions have not been approved | Approve at sign-in. If your tenant blocks user consent, an admin selects **Grant admin consent** on **API permissions** |
| Sign-in works but mail calls fail with a mailbox error (for example `MailboxNotEnabledForRESTAPI`) | The account has no Exchange Online mailbox | Assign a licence that includes Exchange, or use a personal Microsoft account |
| "Sign in again" alert some time later (`invalid_grant`) | The refresh token was revoked or expired (password change, account sign-out everywhere, long idle) | Run the `auth` command again |

## 7. Tidying up

- To delete a registration you no longer use: Entra portal, **App registrations**, select it, **Delete**. Or `az ad app delete --id <app id>`. Anything signed in through it stops working.
- To start again with a different account type, create a new registration, update `ClientId` (and `TenantId`), delete the old token file `msal-<account id>.bin` from the keys folder, and run `auth` again.

## Security notes

- No secret is stored in the registration, so there is nothing to rotate or leak from it. The only secret material is the encrypted token cache in the keys folder.
- The scopes are read mail, identify the user, read and write the calendar, and keep the sign-in. The app cannot send mail, delete mail or change messages.
- The application ID and tenant ID identify your registration and tenant. They are not credentials, but they are personal details, so keep them out of anything you commit to a public repository.
