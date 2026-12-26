# Design
Summary: How Talerino looks and what every page is made of: layout, colours, sizes, components and how they behave, on a computer and on a phone. New screens are put together from these parts; nothing is designed again.
Code: web/src/styles.css, web/src/ui.tsx, panel.tsx, paging.tsx, Choose.tsx, Picker.tsx, FreeInput.tsx, icons.tsx, web/scripts/design.mjs
Related: frontend.md (code, wording), admin.md
Last updated: 2026-12-26

## Principles

1. **Calm.** White, one green, plenty of room. Colour means something or it is not there.
2. **The same everywhere.** The same thing has the same name, place and form on every page. Look for a page that does it already before making anything.
3. **Simple first.** What is needed daily is in sight; the rest is behind a row, a panel or *More*. Do not add a control for something that can be decided for the person.
4. **For someone who knows no accounting.** Professional, complete, without jargon (Wording, frontend.md).
5. **A phone is not a small computer.** Every screen is looked at on both before it is finished.

![A list with filters and an open panel](images/design-list.png)

## A page

From top to bottom, always in this order and on every page:

1. **Head** (`PageHead`): the title on the left; buttons on the right, the main one last, in the corner. Adding is `NewButton`: "New account".
2. **Filters** (`.fields`): each with its label above it, side by side: search first, then drop-downs. Never a row of switches.
3. **Figures** (`.stats`), if the page has any: up to five in one frame.
4. **The list**, then `Pager`. Or, when there is nothing, `Empty`: what belongs here and how to begin.

Everything below the head is inside `Split`.

- **The panel** is the one place for a form or for details: beside the content on a computer, the whole screen on a phone. No form stands on a page by itself or above a list, and no form opens in a window. Exception: one line that is typed again and again, like on a purchase list; it is the last line of its list.
- `PanelForm` for forms, `PanelCard` for details. Buttons: the main one ("Save", or what it does: "Mark as paid"), Cancel, others, and Delete last. The first field has the focus. Escape closes and asks when something was typed. A form closes when it has saved.
- The panel is 320 to 640 px wide, as the screen suggests or as dragged (`ctrack.panelWidth`). Between 801 and 1080 px it lies over the right side.
- **A list of the same kind of things is a table**; the name is a button that opens the details, and buttons stand at the end of the row, two at most. **Things with several figures or buttons of their own are cards** (accounts, projects, agents).
- Paging: `usePages(rows, reset)` for lists loaded as a whole: filter, sort and add up first, page last. `useServerPages` for long ones; the endpoint answers with `Sql.PageAsync` and needs an order without ties. The number of rows is one choice for all lists (`ctrack.pageSize`).

## Sections and cards

- `Section` is a title with its content, 24 px from the next. A card has a frame, 16 px inside, corners of 8 px. No card inside a card: parts of a card are divided by a line.
- A card has, in this order: name and main figure; other figures; what one does with it (one green button at most); **Documents**; what is set up rarely (sharing, deactivating), below a line.
- **Documents** (`Attached`) are a part of their own wherever they stand: icon, title and number on the left, "Add file" on the right, below it who sees new files, then the files.

![Cards with documents and settings divided by lines](images/design-cards.png)

## Name and logo

- The app is called **Talerino**, everywhere a person sees it. `ctrack` is its technical name: the repository, commands (`ctrack-backup`), containers, database, files and settings.
- The logo is a coin in the shape of a C with a T lying in it: white on green, corners of 7/32. The drawing is `web/public/favicon.svg`; `web/scripts/logo.py` makes the other pictures. It is not turned, coloured otherwise or given effects. Exception: the receipt agent's icon beside the clock has the colour of its state.

## Colours

All have a name at the top of `styles.css`. The code uses the names only.

| Name | Colour | For |
|---|---|---|
| `--green` / `--green-dark` / `--green-soft` | #007a47 / #005c35 / #e6f2ec | the main button, the open page, links, income; its darker state; a light ground |
| `--ink` / `--muted` | #17211d / #56605b | text; labels, hints and what matters less |
| `--line` / `--edge` | #dfe5e2 / #c5cfca | dividing lines and frames; the edge of fields and buttons |
| `--white` / `--paper` / `--hover` | #ffffff / #f5f7f6 / #ebefed | pages and cards; the menu, table heads, tiles; under the pointer |
| `--red` / `--red-soft` / `--red-line` | #b3261e / #fff4f2 / #e5b5ae | errors, over budget, expired, deleting; nothing else |
| `--amber` / `--amber-soft` / `--amber-strong` | #9a5b00 / #fff3dc / #d08700 | look at this: no price, nearly over budget |
| `--grey` / `--grey-ink` / `--off` | #f1f2f1 / #3d4340 / #b8c0bc | a neutral mark; something that is off |
| `--chart` | #5b6ee1 | a second colour in charts, beside green and ink |

- Expenses are ink, not red: spending money is normal. Income is green.
- Colour never says something alone: a word or a sign says it too.
- The kinds in the calendar have a colour each; they are used for nothing else.
- Text on its ground has a contrast of 4.5 : 1 or more.

## Text

- Inter for everything, Space Grotesk for the name beside the logo only. Figures in columns have equal widths (`.num`) and stand on the right.
- Sizes: 24 page title, 20 main figures, 16 section titles (semibold), 15 text and fields, 14 small buttons, 13 labels and hints, 12 marks, 11 the bar on a phone. No others.
- Names and figures are semibold; whole sentences never. No capitals for emphasis, no italics except for what is hidden ("Private entry").

## Sizes and spacing

- Distances: 4, 6, 8, 12, 16, 24 px; 28 px at the sides of a page, 14 on a phone.
- Corners: 6 px fields and buttons, 8 px cards, menus and frames, 4 px bars, 12 px the + on a phone, round for marks.
- Fields and buttons are 44 px high, also for fingers. Small buttons in rows and cards are 36 px.
- Shadows only under what lies over the page: menus, lists of suggestions, the panel between 801 and 1080 px.

## Components

| For | Use | Notes |
|---|---|---|
| the main action | `button.primary` | green, one per form or card |
| other actions | `button`, `.small` in rows | white with an edge |
| deleting | `button.danger` | red text, last; always asks, and names what happens |
| choosing from data | `<Choose>` | a plain drop-down up to eight choices, with search beyond |
| choosing from a few fixed words | `<select>` | |
| several of a few | `<Picker>` | with "All" and "Only" |
| a name that may be new | `<ContactInput>`, `<FreeInput>` | suggests while typing |
| two or three views | `.seg` | |
| a state | `.chip` | grey, `green` good, `amber` attention, `red` problem; one or two words |
| yes or no | checkbox with its text on the right | |
| amounts, dates | `<Money>`, `money()`, `date()` | never put together by hand |
| an error | `<ErrorText>` | where it happened, and what to do |
| waiting | `<Loading>`; the button is off while it saves | |

- **Putting away and deleting:** a thing with history is *deactivated* (accounts, cost centres), *retired* (assets) or *archived* (entries of lists) and can be brought back. *Delete* is for good, and only there when nothing gets lost that others need.
- **A row in which several fields stand** has them all at the same height, the same columns as the rows above it, and its button at the outer right.
- **After a change** the page shows it at once, without reloading; a deleted thing is gone from its list.
- Icons: `icons.tsx`, 24 px grid, lines of 1.75 px. An icon without a word has an `aria-label` and a `title`. No emoji, no other set.

## On a phone (up to 800 px)

![A list on a phone](images/design-phone.png)

- The bar at the bottom has four places and the +. The panel is the whole screen.
- Tables leave out columns marked `hide-sm` and say what matters under the name (`show-sm`). Nothing scrolls sideways except a wide table in its frame.
- Fields stand in one or two columns. What is tapped is 44 px high, or has that much room.

## Admin console

The same colours, sizes and wording, with plain pages: no panel, one form per page is fine. Its styles are in `src/Ctrack.Admin/Pages/Shared/_Layout.cshtml`.

## Before a screen is finished

1. Is it made only of the parts above?
2. Seen at 390 and at 1440 px, with long names, with nothing in it, and in Slovenian.
3. Usable with the keyboard; every field has a label.
4. `npm run build`: `scripts/design.mjs` refuses colours without a name, other text sizes and corners, fixed styles in the code, drop-downs over data that cannot be searched, and pages without a head. `scripts/texts.mjs` checks the texts.

A new component, colour or size is added here in the same pull request, with the reason why no existing one fits.
