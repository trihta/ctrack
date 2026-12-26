# Analytics
Summary: Overview > Analytics shows income and spending by period and by category, shop, account, person, cost centre or project, compared with another period. Everything is one question that the query line, the menus and clicks change. Nothing is stored but saved views.
Code: src/Ctrack.Api/AnalyticsEndpoints.cs, db/migrations/0047_analytics.sql, web/src/analytics.ts, web/src/QueryLine.tsx, web/src/charts.tsx, web/src/pages/Analytics.tsx
Related: data-model.md, exchange-rates.md, cost-centres.md, security-privacy.md, frontend.md
Last updated: 2026-12-26

## The figures

- As on the overview: income and expenses without transfers, a refund lowers the spending, up to today, each entry at the rate of its day in the person's default currency. A currency without a rate is named (`leftOut`), never silently missing.
- Names are compared without upper and lower case: "Lipa" and "LIPA" are one shop.
- By cost centre, or filtered by one, a payment falls into its parts, exactly as on the cost centre's page (`app.cost_centre_spending`): also those of other people, paid from accounts one can't see. What is in no cost centre stays as the rest.
- Compared with: what was right before, or the same days a year earlier. Whole months are compared with as many whole months, which can be a day or three longer or shorter; a month that is still running with the same days of the one before. Any other time, such as 1 to 10 March once it is over, is compared with as many days right before it.

## The question, and why it is safe

- The page sends JSON: period, interval, grouping, and filters as field and values (`AnalyticsBody`). **Never a text to run.** A field is looked up in a fixed list (`Columns`), an operator in another, and every value is a parameter. What isn't in the lists is refused with 400. A new field goes into that list, into `analytics.ts` and into the tests.
- Row-level security decides about the rows, as everywhere. Entries whose details one may not see count with their amount only, as "Details not visible"; no filter by name, word or "none" finds them.
- It is a POST although it changes nothing, and the page keeps the question in the browser's history and not in the address: names of shops and people don't belong into addresses and logs.
- A question may take 20 seconds in the database, 400 intervals and 20 filters.

## The query line

`category:Groceries shop:"Corner shop" -account:Joint amount:>50 by:shop coffee`

- CodeMirror 6 (MIT) is the editor with the suggestions, liqe (BSD) reads the text and makes a tree of it. `toLook` takes only known fields and values from the tree and says what it doesn't understand; `toText` writes the line when a menu or a click has changed something.
- The words are those of the person's language; the English ones always work. Values of one field widen the choice, different fields narrow it. `-` excludes. `none` finds what has nothing entered. A word on its own is searched in shop, note, category and account.
- The editor brings its own styles, which the content security policy would block as a `<style>` element. In a shadow root it uses a style sheet made by script, which is allowed. Don't move it out of there.
- It is loaded with the page, not with the app (100 kB compressed).

## Saved views

`analytics_views`: a name and the question, one's own only, up to 100. The same name replaces. They name shops and categories, so *Reset my data* deletes them and the export has them.

## Not built

Balances over time, budgets against actual spending, prices.
