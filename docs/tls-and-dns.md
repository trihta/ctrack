# TLS certificates and DNS
Summary: Caddy gets and renews ctrack's HTTPS certificate from Let's Encrypt by itself; there is no certbot and no cron job. This page covers the DNS records to create, how issuance and renewal work, testing with the staging CA, rate limits, and fixing certificate problems.
Code: deploy/Caddyfile, deploy/docker-compose.yml (service caddy, volume caddy_data), deploy/.env.example (CTRACK_DOMAIN, CTRACK_ACME_CA), security/live-check.sh
Related: install.md, server-hardening.md, operations.md
Last updated: 2026-12-21

## How it works

- `deploy/Caddyfile` names one site, `{$CTRACK_DOMAIN}`. For a public name like that, Caddy uses the ACME protocol to prove to Let's Encrypt that it controls the name, then gets a certificate. Nothing else is needed: no email, no account setup, no certbot.
- Proof uses the **HTTP-01** challenge (Let's Encrypt fetches a token over port 80) or **TLS-ALPN-01** (over port 443). So **ports 80 and 443 must be reachable from the whole internet**, also on IPv6 if you publish an AAAA record.
- Caddy renews about a third of the way before expiry (around 30 days before for today's 90-day certificates), and keeps doing so as Let's Encrypt shortens certificate lifetimes. It also uses Let's Encrypt's renewal information (ARI) to renew early if a certificate is revoked.
- Certificates and the ACME account key live in the Docker volume `caddy_data` (`/data` in the container). Losing it is harmless: Caddy gets a new certificate on the next start (mind the rate limits below). It is not in the database backups and doesn't need to be.
- Caddy redirects plain HTTP to HTTPS, serves HTTP/2 and HTTP/3 (UDP 443), staples OCSP, and uses TLS 1.2 and 1.3 only with modern ciphers. ctrack adds HSTS (`max-age=1 year; includeSubDomains`): once a browser has seen it, it refuses plain HTTP for the domain and its subdomains for a year.
- The CA is pinned to Let's Encrypt with the global option `acme_ca` (by default Caddy would fall back to ZeroSSL). `CTRACK_ACME_CA` overrides it, for the staging CA.
- Let's Encrypt **no longer sends expiry warning emails** (the service ended in June 2025). ctrack's `security-live` workflow checks the certificate after every deploy and weekly, and opens an issue when fewer than 14 days are left, which means renewal is failing.

## DNS records

Create these at your DNS provider before the first start. Example for `budget.example.com` on a server with IPv4 `203.0.113.10`:

| Type | Name | Value | Why |
|---|---|---|---|
| A | `budget` | `203.0.113.10` | the server |
| AAAA | `budget` | the server's IPv6 address | **better leave it out**, see below; and never without IPv6 on the VM **and** in both firewalls (a broken AAAA record makes issuance fail) |
| CAA | `budget` (or the apex `@`) | `0 issue "letsencrypt.org"` | only Let's Encrypt may issue certificates for the name; protects against mis-issuance by other CAs |
| CAA | same | `0 iodef "mailto:you@example.com"` | optional: where CAs report refused requests |

- **Why no AAAA record:** Docker's networks here have IPv4 only. Docker takes IPv6 visitors all the same, but passes them on as if they all came from its own gateway. Everything that looks at where somebody comes from then sees one visitor: the pauses after wrong passwords, the limit of requests, and the list of addresses for the console. With IPv4 only, every visitor has their own address, and everybody can reach the site. (IPv6 in the stack needs Docker 27 and a new `edge` network; not done, because it can't be tried without a server.)
- Use a low TTL (300 s) while setting up, then raise it (3600 s).
- If your DNS provider proxies traffic (Cloudflare's orange cloud), turn the proxy **off** for this name ("DNS only"): the proxy terminates TLS itself and breaks HTTP-01 and the security headers.
- Check from your computer: `dig +short budget.example.com A`, `dig +short budget.example.com AAAA`, `dig +short budget.example.com CAA`. All answers must match what you set; wait for propagation before the first start.
- Don't point other names at the server unless they are in the Caddyfile: Caddy only serves names it knows.

## First start: staging first (recommended)

Every attempt against the production CA counts against rate limits, and a first setup often needs a few tries (DNS not propagated yet, firewall closed). The staging CA issues untrusted test certificates with far higher limits:

1. In `/opt/ctrack/.env`, uncomment `CTRACK_ACME_CA=https://acme-staging-v02.api.letsencrypt.org/directory`.
2. Deploy (or `docker compose up -d caddy`). Watch `docker compose logs -f caddy` until you see `certificate obtained successfully`.
3. `curl -vI https://budget.example.com 2>&1 | grep -i issuer` shows a *(STAGING)* issuer, and browsers warn: that is expected.
4. Comment the line out again and run `docker compose up -d caddy`. Caddy keeps certificates per CA, so it now gets a real one. The browser warning is gone.

You can skip staging if DNS and the firewall are already confirmed: then the first start gets a production certificate directly.

## Rate limits that matter

Let's Encrypt's limits (rolling windows; full list at letsencrypt.org/docs/rate-limits):

- **5 certificates per exact set of names per 7 days.** Reinstalling and deleting `caddy_data` again and again hits this one. Revoking doesn't reset it, and there are no overrides. If you hit it, wait (the limit refills over the week) or use staging meanwhile.
- **50 certificates per registered domain per 7 days**, across all subdomains.
- **Failed validations** are limited too, so fix DNS and firewall problems on staging.

Renewals almost never hit a limit.

## Checking the certificate

```bash
# From anywhere
echo | openssl s_client -servername budget.example.com -connect budget.example.com:443 2>/dev/null \
  | openssl x509 -noout -issuer -subject -dates
curl -sI https://budget.example.com | grep -i strict-transport

# On the server
docker compose logs --since 24h caddy | grep -iE 'certificate|acme|tls'
docker compose exec caddy ls /data/caddy/certificates
```

Or run the outside check by hand: `security/live-check.sh budget.example.com` (needs curl, openssl, optionally nmap).

## Changing the domain

1. Add DNS records for the new name (A, CAA).
2. Update the redirect URIs at Google and Entra (auth.md) to the new name.
3. Set `CTRACK_DOMAIN` in `.env`, `docker compose up -d caddy api`. Caddy gets a certificate for the new name.
4. Update `DEPLOY_HOST` and `DEPLOY_KNOWN_HOSTS` in GitHub if you used the name there, and the `CTRACK_DOMAIN` Actions variable.
5. Users' receipt agents point at the old address: they must re-pair, or keep the old name as an extra site that redirects (add `old.example.com { redir https://budget.example.com{uri} permanent }` to the Caddyfile).

## Troubleshooting

| Symptom | Cause and fix |
|---|---|
| Caddy log: `timeout during connect (likely firewall problem)` | Port 80 or 443 is closed: UFW (`ufw status`), and **the Vultr firewall group** if you use one. Both must allow TCP 80 and 443 from anywhere. |
| `DNS problem: NXDOMAIN` or `no valid A records` | The A record doesn't exist yet or hasn't propagated: `dig +short`. |
| Works over IPv4, fails at Let's Encrypt over IPv6 | An AAAA record points at an address that doesn't reach Caddy: remove the AAAA record or open IPv6 in both firewalls. |
| `CAA record for … prevents issuance` | The CAA record doesn't allow `letsencrypt.org`; fix or remove it. |
| `too many certificates (5) already issued for this exact set of identifiers` | Duplicate certificate limit: stop deleting `caddy_data`; wait, use staging meanwhile. |
| Browser: `NET::ERR_CERT_AUTHORITY_INVALID` with a *(STAGING)* issuer | `CTRACK_ACME_CA` still points at staging. Comment it out, `docker compose up -d caddy`. |
| Browser: `ERR_SSL_PROTOCOL_ERROR` right after the first start | Caddy is still getting the certificate; wait a minute and check the log. |
| Certificate expires soon (issue from `security-live`) | Renewal failing: the Caddy log says why (usually a firewall or DNS change). After fixing, `docker compose restart caddy`. |
| Cloudflare shows error 525/526 | The proxy is on: switch the record to "DNS only". |
