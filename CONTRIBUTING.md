# Contributing to Talerino

Thank you for wanting to help. Talerino is a spare-time project: ideas, reports and pull requests are welcome, but an answer can take a while, and not everything fits.

## Never put real data here

Everything in this repository is public and stays public: issues, pull requests, pictures, logs, and every commit, also after it is deleted.

- No real names, addresses, account numbers, tax numbers, receipts, bank statements or balances. Make some up; the tests show how.
- No passwords, keys, tokens or `.env` files, and not the address of your server.
- Check pictures and logs before you attach them.

If a key or password did get out, change it first. Deleting it here is not enough.

## Reporting

- **A security problem:** not as an issue. [SECURITY.md](SECURITY.md) says how.
- **Something that does not work:** open an issue with the *Bug report* form.
- **An idea:** open an issue with the *Idea* form, and describe what you want to get done rather than a finished solution.

Look first whether there is an issue already. English is best, Slovenian is fine.

## Changing something

1. **Small fixes** (a mistake, wording, a translation, documentation): send a pull request.
2. **Anything larger:** open an issue first and wait for a yes, so that you don't work for nothing. New features, new dependencies and changes to the database, to sharing or to signing in always count as larger.
3. Work in a branch of your own copy (fork) and open the pull request against `main`.

[docs/README.md](docs/README.md) is the map of the documentation. Read the topics your change touches, and [docs/security-privacy.md](docs/security-privacy.md) for anything about permissions, sharing or people's data.

### Build and test

You need the .NET SDK from `global.json`, Node.js 22 or later, and PostgreSQL 17.

```bash
dotnet build ctrack.slnx
export CTRACK_TEST_PG="Host=localhost;Username=postgres;Password=postgres;Database=postgres"
dotnet test ctrack.slnx
cd web && npm ci && npm run build
```

### Rules that are not up for discussion

- The database decides who sees what (row-level security). A new table needs policies, grants and a test that others cannot read it.
- Administrators never get access to financial data. `ctrack_admin` gets no rights on those tables.
- Notes, payees and amounts are never written to a log or put into an address.
- A migration that was released is never changed; add a new file in `db/migrations/`.
- Every visible text exists in English and Slovenian. If you don't speak one of them, say so in the pull request.
- Screens follow [docs/design.md](docs/design.md).
- The documentation changes together with the code, and a change that people notice gets a line in [docs/CHANGELOG.md](docs/CHANGELOG.md).

### Pull requests

- One subject per pull request, with a short description of what changes for the person using it.
- All checks must pass. For a first contribution they start only after the maintainer has allowed them.
- Tools that write code, AI included, are fine; much of Talerino was made with one. You answer for what you send: understand it, test it, and say what you did not test.

## Licence

Talerino is under the [MIT licence](LICENSE). By sending a contribution you agree that it is published under the same licence, and you confirm that you may give it: that it is your own work, or that its licence allows this. You keep the copyright in your work. There is nothing to sign.
