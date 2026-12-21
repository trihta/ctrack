#!/usr/bin/env bash
# Outside check of a live ctrack server, without signing in. Run by .github/workflows/security-live.yml
# after each release and weekly; can also be run by hand: security/live-check.sh budget.example.com
#
# Environment:
#   ALLOWED_PORTS  TCP ports that may be open (default 22,80,443,8443). 8443 is the admin console behind an IP allowlist.
#   FEDERATION     "on" if federation is enabled on the server (default off)
#   MIN_CERT_DAYS  fail when the certificate expires sooner (default 14; Caddy renews at about 1/3 of lifetime)
#   REPORT         markdown report file (default live-check.md)
set -uo pipefail

DOMAIN="${1:?usage: live-check.sh <domain>}"
ALLOWED_PORTS="${ALLOWED_PORTS:-22,80,443,8443}"
FEDERATION="${FEDERATION:-off}"
MIN_CERT_DAYS="${MIN_CERT_DAYS:-14}"
REPORT="${REPORT:-live-check.md}"
BASE="https://$DOMAIN"
failures=0

: > "$REPORT"
log()  { echo "$1" | tee -a "$REPORT"; }
pass() { log "- ✅ $1"; }
fail() { log "- ❌ $1"; failures=$((failures + 1)); }
warn() { log "- ⚠️ $1"; }

status() { curl -s -o /dev/null -w '%{http_code}' --max-time 15 "$@"; }
headers() { curl -s -D - -o /dev/null --max-time 15 "$@" | tr -d '\r' | tr 'A-Z' 'a-z'; }

log "## Live security check: $DOMAIN"
log ""
log "Run at $(date -u +%Y-%m-%dT%H:%MZ)."
log ""

log "### Certificate and HTTPS"
if ! getent hosts "$DOMAIN" > /dev/null; then fail "$DOMAIN does not resolve"; fi
if curl -s -o /dev/null --max-time 15 "$BASE/health"; then pass "HTTPS works with a certificate the system trusts"
else fail "HTTPS connection failed or the certificate is not trusted (curl: $(curl -s -o /dev/null --max-time 15 "$BASE/health" 2>&1 | head -c 200))"; fi

cert=$(echo | openssl s_client -servername "$DOMAIN" -connect "$DOMAIN:443" 2>/dev/null | openssl x509 -noout -enddate -issuer 2>/dev/null)
end=$(echo "$cert" | sed -n 's/^notAfter=//p')
if [ -n "$end" ]; then
  days=$(( ( $(date -d "$end" +%s) - $(date +%s) ) / 86400 ))
  if [ "$days" -ge "$MIN_CERT_DAYS" ]; then pass "certificate valid for $days more days"
  else fail "certificate expires in $days days: renewal is not working (check: docker compose logs caddy)"; fi
  issuer=$(echo "$cert" | sed -n 's/^issuer=//p')
  if echo "$issuer" | grep -qi "let's encrypt"; then pass "issued by Let's Encrypt"; else warn "issuer is not Let's Encrypt: $issuer"; fi
else
  fail "could not read the certificate"
fi

code=$(status "http://$DOMAIN/")
loc=$(headers "http://$DOMAIN/" | sed -n 's/^location: //p')
if [[ "$code" =~ ^30[178]$ && "$loc" == https://* ]]; then pass "plain HTTP redirects to HTTPS ($code)"
else fail "plain HTTP does not redirect to HTTPS (status $code, location '$loc')"; fi

log ""
log "### Security headers"
h=$(headers "$BASE/")
check_header() { # name, required substring (lower case), explanation
  local v; v=$(echo "$h" | sed -n "s/^$1: //p" | head -n1)
  if [ -n "$v" ] && [[ "$v" == *"$2"* ]]; then pass "$1: $v"; else fail "$1 missing or wrong (got '$v', want '$2'): $3"; fi
}
check_header strict-transport-security "max-age=31536000" "browsers must always use HTTPS"
check_header x-content-type-options "nosniff" "stops browsers guessing file types"
check_header x-frame-options "deny" "stops clickjacking"
check_header content-security-policy "default-src 'self'" "blocks injected scripts"
check_header referrer-policy "strict-origin" "keeps paths out of other sites' logs"
if echo "$h" | grep -q '^server:'; then warn "a Server header is sent: $(echo "$h" | sed -n 's/^server: //p')"; else pass "no Server header"; fi

log ""
log "### What the public can reach"
expect() { # description, expected status regex, curl args...
  local what="$1" want="$2"; shift 2
  local got; got=$(status "$@")
  if [[ "$got" =~ ^($want)$ ]]; then pass "$what ($got)"; else fail "$what: expected $want, got $got"; fi
}
expect "health check answers" "200" "$BASE/health"
expect "API refuses requests without a session" "401" "$BASE/api/me"
expect "API refuses account list without a session" "401" "$BASE/api/accounts"
expect "API refuses writes without a session" "401|403" -X POST -H "Content-Type: application/json" -H "X-Ctrack-Csrf: 1" -d '{"name":"x"}' "$BASE/api/accounts"
expect "development sign-in is off" "404" "$BASE/auth/dev?email=probe@example.com"
expect "agent API refuses a forged token" "401" -H "Authorization: Bearer ctra_forged" "$BASE/agent/jobs/next"
if [ "$FEDERATION" = "on" ]; then expect "federation document published" "200" "$BASE/.well-known/ctrack-instance"
else
  # The web app answers unknown paths with its own page, so check that no instance document is served.
  if curl -s --max-time 15 "$BASE/.well-known/ctrack-instance" | grep -q '"keys"'; then fail "federation is off: an instance document is published"
  else pass "federation is off (no instance document)"; fi
fi
expect "web app is served" "200" "$BASE/"
# The admin console on 8443 answers only allowlisted IPs; this check runs from elsewhere, so it must be dropped.
admin=$(curl -s -o /dev/null -w '%{http_code}' --max-time 10 "https://$DOMAIN:8443/Login" || true)
if [ "$admin" = "000" ]; then pass "admin console (8443) drops a non-allowlisted IP"; else fail "admin console on 8443 answered a non-allowlisted IP with $admin: check CTRACK_ADMIN_ALLOW"; fi
expect "unknown app routes fall back to the app" "200" "$BASE/some/app/route"
for path in /.env /.git/config /docker-compose.yml /backup.sh /Caddyfile; do
  body=$(curl -s --max-time 15 "$BASE$path" | head -c 300)
  if echo "$body" | grep -qiE 'PASSWORD|\[core\]|services:|pg_dump|reverse_proxy'; then fail "$path exposes server files"; else pass "$path does not expose server files"; fi
done

log ""
log "### Open ports"
if command -v nmap > /dev/null; then
  # The 1000 most common ports, plus the ones this stack uses internally.
  open=$( { nmap -Pn -T4 --top-ports 1000 --open -oG - "$DOMAIN" 2>/dev/null
            nmap -Pn -T4 -p 5432,6379,8080,8081,2375,2376,3000,9000 --open -oG - "$DOMAIN" 2>/dev/null; } \
    | grep -oE '[0-9]+/open/tcp' | cut -d/ -f1 | sort -nu | tr '\n' ',' | sed 's/,$//')
  log "- open TCP ports: ${open:-none}"
  for p in ${open//,/ }; do
    if [[ ",$ALLOWED_PORTS," == *",$p,"* ]]; then pass "port $p is expected"
    else fail "port $p is open but should not be (admin console is 8081, Postgres 5432): check UFW, the Vultr firewall and ADMIN_BIND"; fi
  done
else
  warn "nmap not installed; ports not checked"
fi

log ""
if [ "$failures" -eq 0 ]; then log "**All checks passed.**"; else log "**$failures check(s) failed.**"; fi
exit $(( failures > 0 ? 1 : 0 ))
