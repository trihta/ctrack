<div align="center">

<img src="web/public/favicon.svg" width="72" alt="">

# Talerino

**The household's money, things and plans in one place, on your own server.**

[![CI](https://github.com/talerino/talerino-server/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/talerino/talerino-server/actions/workflows/ci.yml)
[![Licence: MIT](https://img.shields.io/badge/licence-MIT-007a3d)](LICENSE)
![.NET 10](https://img.shields.io/badge/.NET-10-512bd4)
![PostgreSQL 17](https://img.shields.io/badge/PostgreSQL-17-336791)
![React 19](https://img.shields.io/badge/React-19-20232a)

<img src="docs/images/overview.png" width="860" alt="Overview: total assets, income, expenses and what is due next">

</div>

Talerino is a self-hosted budget tracker for one person or a whole household. It keeps the ledger, reads your receipts, knows what is in the fridge and what the car really costs, and lets you share all of it, or only parts, with the people you live with.

No bank login, no advertising, no cloud service that reads your receipts. All pictures here show made-up data.

## What it does

| | |
|---|---|
| **Finance** | Ledger with accounts, cards, envelopes and transfers. Planned costs, bills from payment slips (UPN QR) and loan instalments: paying one writes the entry. |
| **Receipts** | Photograph a receipt in the app. It is outlined, cut out and read into merchant, date and items, by a local AI model on your own PC or by the server. |
| **Inventory** | Assets with their value and what they cost per month. Food and consumables with best-before dates. Purchase lists that a receipt ticks off by itself. |
| **Projects** | Estimate a renovation, wedding or holiday: lines, competing offers, a reserve. Then compare planned with really spent. |
| **Communities** | A household owns accounts, things and lists together. What it owns stays when someone leaves. |
| **Your data** | Export everything as tables, JSON and photos, at any time. |

### Receipts, read at home

The receipt agent runs on your own computer with a local vision model ([Qwen3-VL](https://github.com/QwenLM/Qwen3-VL) on [llama.cpp](https://github.com/ggml-org/llama.cpp)). The photo goes from your Talerino server to your PC and nowhere else.

<p align="center"><img src="docs/images/receipts.png" width="760" alt="A receipt and what was read from it: merchant, date, total and four items"></p>

### Shared, with privacy for every entry

An entry is visible to everyone on the account, or shows its amount only: the balance is right for all, and the birthday present stays a surprise. The database itself enforces this with row-level security, so a mistake in the app can't show more.

<p align="center"><img src="docs/images/ledger.png" width="860" alt="Ledger with entries, one of them private"></p>

### Projects, from the estimate to the last payment

<p align="center"><img src="docs/images/project.png" width="860" alt="A kitchen renovation with budget, estimate, spending and forecast"></p>

### On the phone

Install it from the browser like an app. On Android, other apps can share photos and PDFs with it.

<p align="center"><img src="docs/images/phone.png" width="860" alt="Overview, ledger, purchase list and project on a phone"></p>

## How it is built

```mermaid
flowchart LR
  B[Browser or phone] -->|HTTPS| C[Caddy]
  C --> W[Web app<br>React]
  C --> A[API<br>.NET 10]
  A --> P[(PostgreSQL<br>row-level security)]
  K[Worker] --> P
  M[Admin console<br>VPN or IP list] --> P
  G[Receipt agent<br>on your PC] -->|HTTPS, outgoing only| C
```

- **Users** sign in with Google, Microsoft, any OpenID Connect provider (Keycloak, Authentik), or a password with an optional second factor. You choose which, and who may join.
- **Administrators** have separate local accounts with an authenticator. Their database role has no rights on financial tables, so they can run the server without seeing anyone's money.
- **Every change** is tested against a real PostgreSQL, in the browser, and by a suite that attacks the API as another signed-in user.

## Run your own

**At home or to try it**, on a Linux computer with Docker (64-bit Intel or AMD), in about ten minutes:

```bash
curl -fsSLO https://raw.githubusercontent.com/talerino/talerino-server/main/deploy/install.sh
bash install.sh
```

It asks for an address and your e-mail address, and prints a link to sign in. [What it does and what comes next](docs/easy-install.md).

**On a server on the internet** you need **Ubuntu 26.04 LTS** (1 GB of memory is enough to start), a domain name, and about an hour.

1. [Install](docs/install.md): a script prepares the server; the guide explains every step.
2. [Harden](docs/server-hardening.md) it, then read [operations](docs/operations.md) for updates and backups.
3. [Pair the receipt agent](docs/receipt-agent.md) with your account, if you want receipts read at home.

## In the works

- Receipt agent with a window of its own, as a background service, and with PDF receipts
- Backups to a folder on your own computer
- Documents and contracts
- Forecasts: plan income and expenses for a period and compare

More ideas are in the [issues](https://github.com/talerino/talerino-server/issues).

## Develop

```
dotnet build ctrack.slnx
export CTRACK_TEST_PG="Host=localhost;Username=postgres;Password=postgres;Database=postgres"
dotnet test ctrack.slnx
cd web && npm ci && npm run build
```

[docs/README.md](docs/README.md) is the map of the documentation. Found a security problem? Please don't open a public issue with the details.

## Licence

MIT, see [LICENSE](LICENSE). The receipt agent bundles also contain llama.cpp (MIT) and the Qwen3-VL model under its own licence (see `licenses/` in each bundle).
