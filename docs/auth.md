# Authentication
Summary: Users sign in with Google or Microsoft Entra through the OpenID Connect code flow with PKCE, handled entirely by the API. The browser only holds an HttpOnly session cookie with the ctrack user id.
Code: src/Ctrack.Api/SignIn.cs, src/Ctrack.Api/CsrfHeaderMiddleware.cs, src/Ctrack.Api/Program.cs
Related: security-privacy.md, admin.md
Last updated: 2026-12-21

## Flow

1. Browser goes to `/auth/login/google` or `/auth/login/entra` (optional `returnUrl`, must be a local path).
2. API redirects to the provider; callback at `/auth/callback/{provider}`.
3. On a valid token the API calls `app.resolve_user(provider, subject, email, name, email_verified)`, which finds or creates the user and returns its id. Disabled users are refused.
4. The API replaces the provider's claims with a minimal principal (`ctrack_uid`, name, email) and issues the `ctrack` cookie. Provider tokens are not stored.

## Identity rules

- Google subject: `sub`. Entra subject: `tid:oid` (stable per person across apps).
- Linking by email happens only when the provider says the email is verified (Google). Entra emails are not treated as verified, so an Entra login never takes over an existing account by email.
- Multi-tenant Entra (`TenantId=common` or `organizations`) validates the issuer against `AllowedTenantIds` when set.
- Data Protection keys (which protect the cookie) are persisted to a Docker volume (`DataProtection:KeysPath`), so redeploys keep users signed in.

## Registration

Closed by default: a first-time login is accepted only if its email is in `Auth:AllowedEmails` or `Auth:OpenRegistration=true`. Invitations by link are a planned improvement.

## Sessions and CSRF

- Cookie: HttpOnly, Secure, SameSite=Lax, 8 hours sliding. Logout: `POST /api/logout`.
- State-changing `/api` calls must send the `X-Ctrack-Csrf` header; browsers cannot add it cross-site without CORS, which is not enabled.
- Rate limit: 300 requests per minute per user (or IP when signed out).

## Known gaps

- A disabled user keeps their current session until it expires; add a per-request status check or a session table.
