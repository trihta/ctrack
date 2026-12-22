# Exchange rates and several currencies
Status: agreed with the owner on 2026-12-22 (chat)
Date: 2026-12-22

Comes after documents and before forecasts, which need it (#23).

## Decisions

- **The ledger doesn't change.** Entries and balances stay in their account's currency. Conversion happens only when a total is shown, never in what is stored.
- **Rates table**: day, currency, rate per euro, source. The worker loads the ECB's whole history (since January 1999) once, then new days. It is public data without a person, readable by everyone signed in, writable by the worker only.
- **Which rate**: what one has now uses the latest rate; income and spending use the rate of their day; a month-end balance the rate of that day. On days without a rate, the last one before it. Two other currencies are converted through the euro.
- **Totals are in the default currency** and say so when they contain converted amounts, with the day of the rate. An old rate (a currency the ECB stopped) is shown as old, never used in silence.
- **Transfers between currencies carry two amounts**: what left and what arrived, as the bank did it. cTrack suggests the second one from the rate of the day. This replaces the refusal of 0018. Both numbers are exact, so each account's balance is.
- **Between servers**: a transfer carries both amounts and both currencies, so servers don't have to exchange or agree on rates. Each loads the same published rates for its own totals.
- Rounding only at the end, on the total shown; a sum of converted parts is rounded once.
- `LedgerIntegrityTests` gets currencies in its random changes and works the totals out separately.

## Not now

- Currencies the ECB doesn't publish: later a rate entered by hand or a second source. Until then they are listed apart, as today.
- Cryptocurrencies: another source and more decimals.
- Gains and losses from exchange rates as a report.
