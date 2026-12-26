# Security

Talerino keeps people's finances, so reports about security are very welcome.

## Report a problem privately

Please **don't open a public issue**. Use **Security › Report a vulnerability** at the top of this repository, or [this form](https://github.com/talerino/talerino-server/security/advisories/new). Only you and the maintainers can read it.

If the form is not available, open an issue that says only that you would like to report a security problem, without any details, and you will be told how.

Helpful in a report:

- what somebody could do, and what they would need for it (an account, a shared community, access to the network);
- the steps, against an installation of your own with made-up data;
- the build number (under Settings, or in the admin console) or the commit.

Please leave out real data, also your own.

## What happens then

This is a spare-time project without fixed response times. You can expect an honest answer, a fix as soon as possible for anything that exposes people's data, and your name in the notes if you like. There is no reward in money. Please give the fix time to reach people before you publish the details.

## Test only what is yours

[docs/easy-install.md](docs/easy-install.md) sets up an installation to test on in about ten minutes. Please don't test on servers that belong to others, and don't use attacks that overload a service or trick people.

## Supported versions

Only the newest build gets fixes. Updating is described in [docs/easy-install.md](docs/easy-install.md) and [docs/operations.md](docs/operations.md).

## How it is protected

[docs/security-privacy.md](docs/security-privacy.md) describes who can see what, what is encrypted, and what is not protected against. [docs/server-hardening.md](docs/server-hardening.md) is for people who run a server.
