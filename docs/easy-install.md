# Installing with one script
Summary: Talerino on any Linux computer with Docker, in about ten minutes: what the script asks, which address to choose, updating, moving, removing, and what it leaves to you. For a public server with hardening and automatic releases there is install.md.
Code: deploy/install.sh, deploy/install.test.sh, deploy/make-setup.sh, deploy/setup.Dockerfile, .github/workflows/release.yml (job `setup`)
Related: install.md (a server on the internet, step by step), operations.md, admin.md, backups.md, tls-and-dns.md
Last updated: 2026-12-26

**You need:** a computer that stays on, with 64-bit Linux on an Intel or AMD processor, 1 GB of free memory, and [Docker](https://docs.docker.com/engine/install/) with Compose. Ports 80, 443 and 8443 must be free. A Raspberry Pi or another ARM computer doesn't work yet.

```bash
curl -fsSLO https://raw.githubusercontent.com/talerino/talerino-server/main/deploy/install.sh
bash install.sh
```

The script asks for the address, your e-mail address and your name, makes every password and key itself, starts Talerino and prints a link. Open the link and choose your password.

## Which address

| Address | Works from | Certificate |
|---|---|---|
| A name of your own, like `budget.example.com` | everywhere, if ports 80 and 443 reach this computer from the internet | from Let's Encrypt, by itself |
| The computer's address at home, like `192.168.1.10` | your home network | made by Talerino itself; each browser warns once |
| `localhost` | this computer only | as above |

With a certificate that browsers don't know, Talerino can't be installed on a phone like an app. For everyday use choose a name of your own. If the computer is reachable from the internet, read server-hardening.md first.

Another web server or a reverse proxy on ports 80 and 443 can't be used in front of it yet.

## Afterwards

Everything is in `~/talerino`, or in the folder you named: `bash install.sh /srv/talerino`. The data is in Docker's volumes (`docker volume ls`, those that start with `ctrack_`).

- **Keep `.env`.** It holds the keys for documents and passwords. Without it a backup can't be opened completely. Put a copy into your password manager.
- **Update:** run `bash install.sh` in the same way again. Settings and data stay. Make a copy of the data first: an update can change the database, and an older version may not work with it afterwards.
- **A certain version:** `TALERINO_VERSION=112 bash install.sh`, with a build number from versions.md on.
- **Another person:** `docker compose run --rm migrator invite name@example.com` in the folder prints a link for them.
- **Admin console:** `docker compose run --rm admin create-admin yourname`, then `http://localhost:8081` on that computer. From another one: `ssh -L 8081:localhost:8081 you@computer`. admin.md
- **Backups:** set up a recovery key and copies (install.md, step 11). Nothing is backed up before that.
- **Stop:** `docker compose down`. **Remove everything, data included:** `docker compose --profile plugins down -v`, then delete the folder.

Without questions, for scripts: `TALERINO_ADDRESS`, `TALERINO_EMAIL` and `TALERINO_NAME`.

## How it works

Each release makes one more image, `ctrack-setup`: the stack files and the built web app of that version, nothing that runs. The script takes the files out of it, so they always fit the images. It uses the same stack file, `ensure-settings.sh` and `start-stack.sh` as our own server (deployment.md). `CTRACK_CADDY_OPTION` in `.env` tells Caddy that no public certificate is possible. The script refuses to install beside data that is there already, because new passwords wouldn't open it. CI installs and updates it on every pull request (job `easy-install`).
