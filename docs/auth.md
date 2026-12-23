# Authentication
Summary: Users sign in with Google or Microsoft Entra through the OpenID Connect code flow with PKCE, handled entirely by the API. The browser only holds an HttpOnly session cookie with the ctrack user id.
Code: src/Ctrack.Api/SignIn.cs, src/Ctrack.Api/SignInPolicy.cs, src/Ctrack.Api/ActiveUserMiddleware.cs, src/Ctrack.Api/CsrfHeaderMiddleware.cs, src/Ctrack.Api/Program.cs, db/migrations/0009_review_fixes.sql
Related: security-privacy.md, admin.md
Last updated: 2026-12-23

## Flow

1. Browser goes to `/auth/login/google` or `/auth/login/entra` (optional `returnUrl`, must be a path on this site, `SignIn.LocalAddress`; anything else leads to the start page).
2. API redirects to the provider; callback at `/auth/callback/{provider}`.
3. On a valid token the API calls `app.resolve_user(provider, subject, email, name, email_verified)`, which finds the user by provider and subject or creates a new one, and returns its id. Disabled users are refused.
4. The API replaces the provider's claims with a minimal principal (`ctrack_uid`, name, email) and issues the `ctrack` cookie. Provider tokens are not stored.

## Identity rules

- Google subject: `sub`. Entra subject: `tid:oid` (stable per person across apps).
- **Accounts are never linked by email.** Each provider identity is its own ctrack user; signing in with Google and with Microsoft gives two accounts. (Linking by email let an unverified address take over a later, verified sign-in; CODE_REVIEW.md F-01.)
- **When an email is trusted** (`users.email_verified`, rules in `SignInPolicy`): Google when its `email_verified` claim is true; Entra only for **trusted tenants**: the tenant in `TenantId` when it is a tenant id, and those in `AllowedTenantIds`. Any Entra tenant's admin can put any address in a user's email claim, so other tenants' emails are not trusted. Trusting a tenant means trusting its admins with the addresses of its users.
- Only trusted emails count for: the sign-up allowlist, email invitations to communities (`app.my_email()`), and adding people to accounts by email (`app.find_user_by_email`, which refuses to guess when two trusted accounts share an address).
- Personal Microsoft accounts come from the consumer tenant `9188040d-6c67-4c5b-b112-36a304b66dad`; add it to `AllowedTenantIds` to trust them.
- Multi-tenant Entra (`TenantId=common` or `organizations`) checks the token issuer's tenant exactly against `AllowedTenantIds` when set.
- The development sign-in (`/auth/dev`, Development only) marks emails as trusted, so test users can accept invitations.
- Data Protection keys (which protect the cookie) are persisted to a Docker volume (`DataProtection:KeysPath`), so redeploys keep users signed in.

## Registration

Closed by default. A first-time login is accepted when `Auth:OpenRegistration=true`, or when its email is **trusted** (above) and in `Auth:AllowedEmails`. With Entra this means the person's tenant must be trusted; an allowlisted email from another tenant is refused. Invitations by link are a planned improvement.

## When sign-in fails

A refused or failed sign-in (`OnRemoteFailure`) goes back to `/?signin_error=<reason>` and the sign-in page shows it. Our own refusals keep their text ("Registration is closed…", "Account disabled"); library errors become a generic message, and the API logs `Sign-in with <provider> refused: <reason>`.

## Sessions and CSRF

- Cookie: HttpOnly, Secure, SameSite=Lax, 8 hours sliding. Logout: `POST /api/logout`.
- Every signed-in request checks that the user is still active (`ActiveUserMiddleware`, `app.session_user_active`, cached 30 seconds per user). A user disabled in the admin console is refused within 30 seconds and their cookie is removed; their receipt agents stop working at once (`app.agent_authenticate` requires an active owner).
- State-changing `/api` calls must send the `X-Ctrack-Csrf` header; browsers cannot add it cross-site without CORS, which is not enabled.
- Rate limit: 300 requests per minute per user (or IP when signed out); receipt uploads additionally `Receipts:UploadsPerHour` (default 100) per user.

## Known gaps

- No way yet to link a second sign-in method to an existing account.
- No absolute session lifetime: an active session keeps sliding (it still ends within 30 seconds of the user being disabled).
