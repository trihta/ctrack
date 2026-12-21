# 0003 Admin console as a separate app with local accounts
Date: 2026-12-21 · Status: accepted

Context: Operating the service must be fully separated from the end-user layer, and admins must not be able to read finances.
Decision: Separate app, port and cookie; admin accounts in their own database (password + required authenticator, created only via CLI on the server); reachable only over a VPN; database role without financial grants.
Consequences: Admin features that need user data must be designed around the directory and health data only.
