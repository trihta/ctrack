# Authentication
Summary: How people sign in: Google, Microsoft Entra and any OpenID Connect provider, or an address and a password with an optional second factor. Which methods there are is set in the admin console; who somebody is, never. Sessions are rows that can be ended.
Code: src/Ctrack.Core/SignInKinds.cs, src/Ctrack.Core/SealedBox.cs, src/Ctrack.Api/SignIn*.cs, src/Ctrack.Api/OpenIdSignIn.cs, src/Ctrack.Api/Sessions.cs, src/Ctrack.Api/Passwords.cs, src/Ctrack.Api/Egress.cs, src/Ctrack.Admin/Pages/SignIn.cshtml, src/Ctrack.Migrator/SignInLinks.cs, web/src/signIn.ts, web/src/pages/Login.tsx, web/src/pages/Welcome.tsx, web/src/ProfileSignIn.tsx, db/migrations/0033_sign_in.sql
Related: security-privacy.md, admin.md, operations.md
Last updated: 2026-12-23

## Rules that must hold

1. **The console can't get into anybody's account**, not even when somebody has taken it over. It writes methods and invitations; it can't read a secret, set a password, switch off a second factor or tie a way in to a person (no grants, `SignInTests`).
2. **Who vouches decides who somebody is.** `user_identities.provider` is `google`, `entra` (subject `tid:oid`), `local`, or `oidc:` and the issuer exactly as the API found it in the token. Never the method's name or id. Another issuer makes strangers of everybody. Another **client id** keeps people who they are, which is why it has to be approved (below).
3. **Accounts are never joined by address.** The same address through two providers is two accounts. A person connects another way in their profile, shortly after proving that it is them, and can't remove the last way that works.
4. **Nobody registers with a password.** Local accounts begin with an invitation.
5. The last working method can't be switched off (a trigger with a lock, `keep_one_method`), nor, in the console, one without which nobody could get in.

## When the client id changes

Google gives a person the same `sub` for every client, Microsoft the same `oid`. So whoever has the console could store a client id of their own and then needs only something that proves "this is Ana" for *their* client, which they can get if Ana ever signs in to something of theirs. What stands in between:

| Way | Closed by |
|---|---|
| An `id_token` or `access_token` posted straight to the callback. ASP.NET takes one although only a code was asked for (found in the review of 2026-12-23) | refused in `OnMessageReceived`; who somebody is comes only from the token endpoint's answer (`OnTokenValidated` checks it) |
| Changing `response_type` or `response_mode` in the address on the way to the provider | the same: whatever comes back, only a code counts. With `fragment` or `query` the code still goes to Talerino's address, in the victim's browser, where there is no cookie of the attacker's sign-in |
| One-tap and telephone tokens, device flow | they are tokens, not codes for this callback: refused as above |
| A code made for the attacker's client with another callback | the provider refuses it, because the callback, the PKCE proof and the nonce don't fit |
| A code that Google gives a telephone app for its server (`serverAuthCode`), which may be exchanged with other callbacks | **not certain**: PKCE and nonce should stop it, but only Google's own checks decide |

Because of the last line the server doesn't rely on the provider: **people who have signed in before get in only with a client they came with before, or an approved one** (`user_identities.client_id`, `sign_in_clients`). What stands in `.env` is approved. Any other client id, also at an OpenID Connect provider, needs `docker compose run --rm migrator approve-client <google, entra or issuer> <client id>`. Until then they see that the change isn't approved; new people can join. A new client *secret* needs nothing.

## Who does what

| | Console | API | Server's command (migrator) |
|---|---|---|---|
| Methods | writes; can't read secrets | reads, opens secrets, signs in | |
| Who may join | writes | reads | |
| Invitation (new account) | makes | redeems | makes |
| Link for an existing account | | redeems | makes |
| Passwords, factors, codes, sessions | | through the functions of 0033 only | |

The keys, made by `deploy/ensure-settings.sh` with a release and never replaced while something depends on them:

- `CTRACK_SIGNIN_KEY` / `CTRACK_SIGNIN_PUBLIC_KEY`: a key pair (P-256). The console gets the public half and can only seal (`SealedBox`), so a taken-over console can't open what is stored. A sealed secret is bound to kind, issuer and client id: it can't be sent to another server. The private half, in the API only, also makes the key that second factors are sealed with.
- `CTRACK_PASSWORD_KEY`: goes into every hash of a password or code. To replace it: `<old>,<new>`. New hashes use the last one, old ones move at the person's next sign-in; unused recovery codes keep needing the old key, so don't take it out as long as somebody hasn't signed in or made new codes.

A fingerprint of the key stands with everything it made. With another key in `.env` people are told that the server's key doesn't fit, not that their password is wrong. `ensure-settings.sh` makes a key only when the database says clearly that nothing depends on the old one; when it can't ask, it stops.

Without the keys Google and Microsoft from `.env` go on working and the rest says what is missing.

## Methods

`SignInKind.All` is the list of kinds: fields, checks, guide, and who vouches. The console's page and the sign-in page are made from it. `SignInMethods` reads the table every 5 seconds and adds or removes ASP.NET's own OpenID Connect handler per method, so changes need no restart. Until the table could be read once, nothing is offered: the server can't know what was switched off.

- **From `.env`**: Google and Entra as before, shown in the console as "from the server's settings". What is saved in the console counts from then on. Saved without typing the secret again, the one in `.env` stays in use as long as the client id is the same.
- **Callback**: `/auth/callback/google`, `/auth/callback/entra`, `/auth/callback/oidc-<id>`: one per provider, against mix-up. State, nonce, PKCE and a cookie tie the answer to the browser that asked; an `iss` in the answer must fit (RFC 9207).
- **Test** is done by the API (the console only asks for it): the address answers, the issuer is the same, client id and secret are accepted where the protocol tells.
- **Requests to a typed address** (`ProviderClient`): https only, no redirects, 10 seconds, 512 KB, and never to private, loopback, link-local or metadata addresses, checked on the address that is connected to. A provider at home, like Keycloak: put its host name into `CTRACK_SIGNIN_PRIVATE_HOSTS` in `.env`. Loopback and link-local stay closed even then. The certificate must be one that the API's container trusts.
- **A new kind** is one more class. One that doesn't speak OpenID Connect also needs its own steps in the API.

## Addresses

An address counts as confirmed (`users.email_verified`) only from Google with `email_verified`, and from Entra for the directories named **in `.env`** (`ENTRA_TENANT_ID` when it is an ID, `ENTRA_ALLOWED_TENANT_IDS`; personal accounts: `9188040d-6c67-4c5b-b112-36a304b66dad`). Any directory's admin can write any address into a token, so if the console could name trusted directories, whoever took it over could accept somebody else's invitation to a household. The console can let more directories sign in, never make their addresses count. An address from another provider or typed for a local account never counts.

Only confirmed addresses open the list of who may join, invitations to communities (`app.my_email()`) and adding by address (`app.find_user_by_email`). `users.email_from` says who confirmed it: only that provider changes it, and disconnecting it ends it.

**What this means for local accounts:** they can't be invited to a community or added to an account by address until the person has connected Google or a trusted Microsoft directory. A community can invite them with a link (sharing.md).

The same rule decides who can add a password in the profile: only for a confirmed address, because any provider can claim any address and somebody could sit on another person's. For others the server's owner makes a link with `reset-password <number>`.

## Who may join

The first sign-in through a provider needs open registration, or a confirmed address on the list. Both are in the console, or in `.env` until saved there. Somebody whose address can't be confirmed gets an invitation for a local account and connects their provider afterwards.

## Local accounts

- **Password**: 12 to 128 characters, not on the list of common ones (`src/Ctrack.Api/Data`), without the person's name, address or the name of the app. HMAC with the server's key, then Argon2id (32 MB, 3 rounds, 1 lane; stored with the hash). Two at once, one of them kept for people who are signed in or known in this browser; 15 wait, more are told to try again: 64 MB at most.
- **Letters with accents** can be typed in two ways. The server has no Unicode data (`InvariantGlobalization`) and takes the bytes as they come; the browser makes them one (NFKC, `asTyped`). Send passwords only through it.
- **Second factor**: 6-digit codes (RFC 6238), one step of tolerance, each once. Not offered, optional or required. Whoever has one needs it whatever the console says. It belongs to the password: signing in with Google doesn't ask for it.
- **Recovery codes**: 10 of 80 bits, stored as keyed hashes, each once. Every local account gets them at the start, also without a second factor, because they are also the way back from a forgotten password. The other side of it: one code and the address are enough for a new password, and with a second factor one more code. The page says so. Setting up the second factor makes new ones.
- **Guessing**: 5 free tries for an account from one network, 30 per network (an IPv6 /64; 100 for the /48 around it), then the pause doubles up to 5 minutes (15 for codes). Tries on an account from everywhere are counted too, but never make anybody wait by themselves: from the 101st in a day on every network has 2 free tries instead of 5 and pauses of up to an hour. So nobody is kept out by somebody else's guessing. Somebody with the password and 100,000 networks could still guess a second factor in time; the pauses make that slow, not impossible. Tries are counted before they are made. A browser that has signed in to the account before counts by itself (cookie `ctrack_device`); other methods are never affected. Same answer and about the same time for a wrong password, an unknown address and a disabled account.
- **Links** (`/welcome#…`): 256 bits, stored as a hash, once, 7 days (the server's command: 1 day), and one hour after they were first opened. The part behind `#` isn't sent to any server, but some browsers keep the first address in their history: hence the hour.
- **Forgotten**: a recovery code and a new password; or another connected way and a new password in the profile; or a link from the server's command (operations.md). The person is told about the last one in their profile until they confirm.

## Sessions and CSRF

- Cookie `ctrack`: HttpOnly, Secure, SameSite=Lax. It holds the user's id and a random session id; `app.sessions` holds the id's hash, method, times and a short description of the device, no address. 8 hours without use, 30 days at most. Signing out ends it on the server.
- The API keeps a good answer for 30 seconds; what it ends itself ends at once (one API container, deployment.md). Disabling a user ends their sessions (a trigger); the last kept answer runs out within 30 seconds. Their agents stop at once.
- A sign-in never puts one person in the place of another without asking: while somebody is signed in, `/auth/login/…` only leads back into the app, and a password or a link asks first.
- **Cookies from before 2026-12-23** have no session id and don't count: everybody signs in once more after that release.
- Changes to how one signs in need a session proven in the last 5 minutes (password and code, or a visit to a connected provider), end all other sessions, and are in the audit log without details. Google can't be made to ask for its password again; it asks which account.
- ASP.NET's own log lines about signing in are off (`appsettings.json`): they repeat what the provider wrote. Talerino writes one line with the method and one word.
- State-changing `/api` and `/auth` calls need the header `X-Ctrack-Csrf`, which other sites can't send.
- Reasons for a refused sign-in are one word in the address (`?signin_error=closed`); the page has the texts, so a link can't put words into it.
- Rate limit: 300 requests a minute per user, or per address when signed out.

## Development

`/auth/dev` signs in as any address, only with `ASPNETCORE_ENVIRONMENT=Development` and `Auth:DevSignIn=true`. For local accounts set `Auth:SignInKey` and `Auth:PasswordKey` too.

## Passkeys, later

They fit in as one more kind, with a table of public keys per person and `user_identities.provider = 'passkey'`. Connecting, the last way in, the fresh proof and sessions stay as they are. A passkey counts as both factors. Phase 2's key for encrypted data can come from the same passkey (security-privacy.md).

## Known gaps

- A provider can't tell Talerino that somebody was removed there: their session goes on up to its end. Disable the person in the console.
- A session taken over within 5 minutes of signing in can change how the person signs in; the others end and the profile shows it.
