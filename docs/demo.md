# Demo server
Summary: A server that shows Talerino to visitors. One click makes an account with sample data for each of them; it is deleted after a set time. How to run one, what visitors can't do, and the sample data.
Code: src/Ctrack.Api/DemoEndpoints.cs, src/Ctrack.Api/Data/sample.sql, db/migrations/0051_demo.sql, web/src/pages/Login.tsx, web/src/Shell.tsx
Related: easy-install.md, security-privacy.md, auth.md
Last updated: 2026-12-26

## Running one

Use a server of its own: never the one with your finances. Install Talerino as in easy-install.md, but don't open the link it prints, because an account that isn't a visitor's switches the demo off. Then put `CTRACK_DEMO_MINUTES=120` into `.env` (5 to 1440) and run `docker compose up -d`. The sign-in page now shows only *Open the demo*.

The API and the database both guard this: `app.demo_start` refuses as soon as anybody else has an account on the server, and `app.demo_clear` only finds accounts that `demo_start` made. Without the setting, `/auth/demo` doesn't exist.

## Why one account for each visitor

A shared account that is reset every two hours would show everybody what the last person typed, and throw people out in the middle. So each visitor has an account of their own, and its time counts from their first click. Row-level security keeps visitors apart as it does people on any other server.

Once a minute the API deletes accounts whose time is over, with `app.delete_my_account` as if the person had done it. At most 300 exist at a time, and one network address can start 20 an hour. A page that is open when the time is over offers a new demo.

## What visitors can't do

`DemoMiddleware` refuses what others could get to see or what costs something: uploading files and receipts, inviting people, connecting agents, backups, plugins, calendar addresses, and everything about signing in. A new function of that kind belongs in its list; `DemoTests` holds examples.

## Sample data

`Data/sample.sql` is thirteen months of a made-up household: accounts, a loan, a card, categories, assets, food, purchase lists, a project with offers, planned costs and a forecast. It runs as the visitor, so the database checks it like anybody's input. `{{English|Slovenian}}` becomes the language of the page. Dates count from today, and the amounts are the same each time, so pictures and videos can be made again. Names of shops are general words, never real ones.
