# Calendar
Summary: One view of the dates the app knows already, and a secret address through which other calendars read them (iCalendar). It is not a general calendar: no appointments, nothing is entered here.
Code: db/migrations/0040_calendar.sql, src/Ctrack.Api/CalendarEndpoints.cs, web/src/pages/Calendar.tsx
Related: data-model.md, security-privacy.md
Last updated: 2026-12-25

- `app.calendar(from, to)` is the one list for both. It runs with the rights of whoever asks (row-level security): planned costs with their repeats, instalments from the loan's plan, the end of documents and the last day to give notice, warranties of assets in use, best-before dates of stock, start and end of projects that aren't done, dates of plugins one uses, and the day access to a bank ends (plugins.md; the feed doesn't say which bank). A new kind of date goes into this function, `Kinds` and `Words` in the endpoints, and `groups` on the page.
- `GET /api/calendar?from&to`: at most 400 days.
- The feed: `POST /api/calendar/feed` makes an address `/api/calendar/feed/<secret>.ics`, one per person; a new one ends the old one, `DELETE` stops it, `PUT` changes what it shows. It holds the last month and the next 13, whole days, not busy.
- **The secret is all it takes to read the feed.** 32 random bytes, only their SHA-256 hash in `calendar_feeds`, shown once. The app can't read the hash back, the admin and worker roles have nothing on the table. A wrong secret answers 404. A disabled or deleted person's feed is empty at once.
- Google, Apple or Microsoft store what they read. That is why the person chooses the kinds, amounts are off unless switched on, and the page says where the names go. Notes, IBANs, accounts and categories are never in it.
- The address is a secret in a URL, so no request path may be logged (`Microsoft.AspNetCore` stays at Warning, Caddy has no access log).
- The titles in the feed are made on the server, in English or Slovenian, after the person's language.
