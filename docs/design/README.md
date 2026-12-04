# Pegasus visual design

This is the visual reference for the staff application in `src/Pegasus.Web`:
the page hierarchy, the shell, tokens, colour, type, icons, components,
shared partials and brand assets. Engineers and agents changing any Web page
read it with the mandatory
[UI guardrails](../../.agents/skills/pegasus-ui-guardrails/SKILL.md). What a
page does belongs to its area doc under [product](../product/README.md); the
Case page's layout is owned by [case workspace](../product/case-workspace.md)
and the guardrails'
[Case workspace reference](../../.agents/skills/pegasus-ui-guardrails/references/case-workspace.md).
Past mockup rounds are kept in the
[design archive](https://github.com/collisionengineers/pegasus-design-archive)
as history, not requirements.

## Product character

Pegasus is an operational, desktop-first case-management tool for an
office of about eight staff, not a marketing site, document system, mobile
product or command centre. Pages are compact working surfaces for scanning,
comparing, deciding and reviewing evidence. The pages keep their responsive
breakpoints, but there is no mobile-specific staff product.

## Design principles

- Border-led rather than decorative: cool light-neutral ground, white
  panels, dark charcoal navigation and near-black text.
- Collision red is sparse: primary actions, the current route, visible
  focus and urgent emphasis.
- Colour follows meaning (see [state chips](#state-chips)): amber for
  waiting or incomplete, navy for Review and work in hand, blue for running
  and informational work, green for an operation or outcome that succeeded,
  red for one that failed and for danger, purple for a Case with an open
  Query, neutral for everything settled or absent.
- State is never conveyed by colour alone; every `.status` chip carries
  text.
- 3px corners, 1px hairline borders, `--shadow` only on raised surfaces,
  and a 12px gap rhythm.
- Compact density: 40px rows, 36px controls, 12-16px panel padding, 13.5px
  body text.
- Inter Variable for all text, Lucide line icons only, and the refined
  Pegasus mark as the only brand image.
- Screens carry no lede or subtitle: eyebrow, one H1 and the content.
  Guidance appears only beside a control whose action has a consequence the
  operator must understand, and is one sentence.
- <a id="source-tags"></a>**Source tags.** Where a value came from is one
  word in a small `src-tag` pill in the cell's label line, the same in read
  and edit: Extracted, E-mail, Lookup, Principal, Principal API, Automatic,
  Photo link, Triage or AI. Lookup reads blue, AI navy, every other word
  neutral. A value staff typed or corrected carries no tag. There is no
  provenance icon or hover tooltip. The Mileage box's hover title is not
  provenance: it is the last MOT reading and its test date
  ([vehicle checks](../product/vehicle-checks-and-valuations.md#mileage)).
- **Read and edit look the same.** A Case field renders in the same place
  in both modes as a box: greyed where it cannot be edited (every field
  while reading; derived, identity or locked fields while editing) and a
  white control where it can. No padlock marks a field, and a greyed box is
  a value, never a disabled control.
- Every drawn control has a handler; an inert control is a defect.

## Page hierarchy

Every authenticated page is built in this order:

1. the shell: rail and utility bar;
2. the page header: eyebrow, title, freshness and the safe primary action;
3. the operational panes, table, workbench or record;
4. the named workflow, evidence, lease or exception state and its
   consequential action;
5. provenance, external identity, permanent history and limitations.

The Case record and the Unidentified record have no page header: their
sticky identity ribbon carries the reference as the page's H1 (see
[record frames](#record-frames)). Other single-record pages (a message, a
Vehicle images record, a photo link) keep the page header.

## Shell

`_Layout` draws the shell: the `.app-shell` grid of a sticky 220px
`.app-rail` beside the `.app-column`.

### Rail

The rail is the dark `--nav` to `--nav-2` gradient with a 3px `--red` top
stripe. Top to bottom:

1. **Brand:** the refined Pegasus mark at 52px beside "PEGASUS" and "Case
   management".
2. **"Work"** label, then the links in this order:
   1. Work Centre (`/`), `layout-dashboard`;
   2. Inbox, `inbox`, and Upload, `upload`, where the deployment composes
      mail intake;
   3. Cases, `list-checks`, also current on Unidentified, Vehicle images
      and retained-source pages;
   4. Photo capture, `camera`, while photo capture is switched on;
   5. Search, `search`.
3. **"Manage"** label and Administration, `settings`, for Administrators
   only; absent for everyone else.
4. **Collapse** control.
5. **Rail foot:** the health line (dot and "Current · HH:MM", the page's one
   clock) and the user block (initials, name, role and the account button).

The current route has a white ground, a `--red` left border and a red icon,
with `aria-current="page"`; the border is the non-colour cue. No rail item
carries a count.

Collapse folds the rail to 64px: icons stay and each label becomes the
link's `title`. The `pegasus-rail` cookie remembers the choice per browser,
and `Presentation/ShellPreferences.cs` reads it so the server paints the
collapsed rail with no flash.

Below 980px the rail lies down as a horizontal bar of links: the Work and
Manage labels, Collapse, the health line and the user block hide, the
current-route border moves to the bottom edge, and the account button
appears in the utility bar.

### Utility bar

The utility bar is dark, sticky and 48px high (`--utility-h`) with a 3px
`--red` top border. It holds the global search input with its "Ctrl K"
hint, the primary **New case** link to the creation form, and the bell, whose
`.bell-count` shows the person's unread count and is absent at zero. At
760px it wraps and search takes its own row. What the bell, search and
command palette do is owned by [Work Centre](../product/work-centre.md).

There is no strip of open-record tabs under the utility bar on any page.

### Main column and dialogs

`main.app-main` holds `.content`, capped at 1580px (`--content-max`) and
centred with 18px page padding, so a wide monitor shows equal margins. A
one-time confirmation from another page shows as a dismissible success
notice at the top of the content. Every page carries the skip link, the
toast region and the shell dialogs (`_ShellDialogs`).

The **Account** dialog shows Name, Role and Idle lock; Release notes,
Report a problem and Change password in its body; and Close and the danger
**Sign out** in its foot.

## Frames

### Navless frame

`_LayoutAuth` is the frame for pages that are not places in the
application: sign-in, password change, access denied, the connector consent
and Pegasus Desktop sign-in page, the error and status pages, and the
Glass's window. It is two planes on one centre line:

- `auth-identity`: the charcoal `--nav` panel with the 3px `--red` top
  stripe, the refined mark at 96px, "PEGASUS", "Case management" and the
  "Collision Engineers" caption (`auth-company`);
- `auth-panel`: the white panel holding the page's `auth-card` (360px, or
  720px with `auth-card--wide` for the consent page), with a 23px H1, a
  20px field gap and one full-width primary button.

Below 980px the identity panel becomes a strip above the card with the mark
at 64px. The sign-in password field has a Show / Hide control
(`password-reveal`), shipped hidden and revealed by `site.js`. The Glass's
window's card uses `glass-wait` for its status line and `glass-case` for the
Case's reference and registration.

### Record frames

The **Case record** is one scrolling page under a sticky block of the 56px
identity ribbon and the 40px section row, with a 285px aside that folds
above the sections below 1441px. Its sections, aside cards, actions and
edit states are owned by [case workspace](../product/case-workspace.md) and
the guardrails' Case workspace reference; change them only on an explicit
design instruction.

The **Unidentified record** uses the same frame with the ribbon alone:
the reference under "Unidentified", Received, Kind, Source, Needs attention,
the state chip, Back to Cases and Refresh. The column holds panels for the
retained e-mail or files, Extracted photographs, Registration readings and
History. The aside's one card is Resolve while the item is open (Link to
Case first, Close with reason set apart at the bottom) or the outcome with
Reopen; below 1441px it folds above the column and its actions run in a
row.

## Dialogs, menus and feedback

- A dialog is `.dialog` inside `.dialog-backdrop`. Opening it moves focus to
  its first control, traps focus inside, and makes the rest of the page
  `inert`; Escape closes it where that is safe, and focus returns to the
  control that opened it.
- A click on a dialog's backdrop, the Evidence and Case viewers included,
  closes it only when the press also began on the backdrop. A press that
  starts inside and ends outside, such as a dragged text selection, closes
  nothing.
- A document opened from inside a dialog shows in the Case or Evidence
  viewer over it, and Escape closes the viewer first.
- The Request to edit dialog has no close control and no Escape; its
  behaviour is owned by [case workspace](../product/case-workspace.md).
- A menu is a `details.menu` with a `.menu-body`, one open at a time,
  closed by Escape or an outside click. A More menu holds two or more acts;
  a single act is its own button beside the primary, and More takes the
  size of the buttons beside it. An item the record does not yet permit
  sits disabled in a `.menu-gated` span whose `title` states why.
- Toasts live in `.toast-region`, are announced politely, never carry an
  action the page does not also offer, and carry the shared `.dismiss` ×.
- A pressed action shows its busy state (`pegasusBusy` in `site.js`): the
  turning `loader` glyph and its words from `OperatorLabels.Busy`, "Still …"
  after five seconds, with the form's other submit buttons standing aside.
  The pressed button is never disabled; a busy form refuses another submit.
  An action answered in place that succeeds holds the `check` glyph and its
  done word in green for 1.4 seconds; a download stays busy until its file
  arrives.

## Tokens

`src/Pegasus.Web/wwwroot/css/site.css` declares every token once on
`:root`. No page declares a literal colour, radius or size, and there is no
second token file.

### Colour

| Token | Value | Role |
| --- | --- | --- |
| `--bg` | `#f1f3f4` | Page ground |
| `--surface` | `#fff` | Panels, rows, dialogs |
| `--surface-2` | `#f8f9f9` | Panel heads, fact cells, hover |
| `--surface-3` | `#e9edef` | Pressed, selected row, icon wells |
| `--ink` | `#202629` | Text |
| `--muted` | `#626b70` | Secondary text |
| `--quiet` | `#7d878c` | Tertiary text, eyebrows |
| `--line` | `#d2d8db` | Hairline borders |
| `--line-strong` | `#9da9ae` | Control borders |
| `--nav` | `#24282b` | Rail, utility bar, navless identity panel |
| `--nav-2` | `#30363a` | Rail gradient end, dark buttons |
| `--nav-text` | `#f5f5f3` | Text on `--nav` |
| `--nav-muted` | `#bcc3c6` | Secondary text on `--nav` |
| `--red` | `#c9222b` | Primary action, current route, top stripes |
| `--red-dark` | `#9e1720` | Pressed primary |
| `--amber` / `--amber-bg` | `#975b07` / `#fff4dc` | Waiting, incomplete, Held, exceptions |
| `--navy` / `--navy-bg` | `#274f70` / `#eaf1f6` | Review and work in hand |
| `--green` / `--green-bg` | `#2b643d` / `#e9f4ec` | Succeeded, confirmed |
| `--blue` / `--blue-bg` | `#285f88` / `#eaf3f8` | Links, running and informational work |
| `--danger` / `--danger-bg` | `#98272c` / `#fff0f1` | Danger actions, blocked, failed |
| `--purple` / `--purple-bg` | `#5b3f8f` / `#f1ecf9` | A Case with an open Query |
| `--focus` | `#d3232a` | Keyboard focus ring |
| `--shadow` | `0 8px 24px rgba(25,39,45,.09)` | Hovered gallery items, open menus, toast |

Green never stands for progress, availability or a generic positive action;
it is kept for an operation or outcome that succeeded. The `--*-bg` tints
are the only soft fills.

### State chips

A state chip is `.status` with one tone modifier and always a text label.
Pages pass the label; `OperatorLabels.StatusTone` is the one table that
picks the tone. `.status--plain` drops the chip's dot.

| Modifier | Tone | Typical labels |
| --- | --- | --- |
| `.status--amber` | `--amber` on `--amber-bg` | Not ready, Held, No Case Found, Unidentified, pending, stale, chase due |
| `.status--navy` | `--navy` on `--navy-bg` | Review, With Engineer, Editing, Unread, finding recorded |
| `.status--blue` | `--blue` on `--blue-bg` | Running, Repairable, an opened photo link |
| `.status--green` | `--green` on `--green-bg` | Report sent, Sent, Linked, Case created, Saved, Roadworthy, Working |
| `.status--purple` | `--purple` on `--purple-bg` | Query |
| `.status--red` | `--danger` on `--danger-bg` | Failed, Could not be read, Unavailable, Rejected, Unroadworthy, Overdue |
| `.status--neutral` | `#57534e` on `#f3f2f0` (fixed values, not tokens) | Closed, Dismissed, Current, unknown |

### Typography

Application text uses **Inter Variable** (upright), vendored under
`src/Pegasus.Web/wwwroot/fonts/inter/` with its SIL Open Font License 1.1
text, served from the application with `font-display: swap`. No external
font stylesheet or CDN is used; the production Content Security Policy
allows only the application's own origin.

```css
--font: "Inter Variable", Inter, ui-sans-serif, system-ui, -apple-system,
        "Segoe UI", Roboto, "Helvetica Neue", Arial, sans-serif;
--mono: ui-monospace, SFMono-Regular, Consolas, "Liberation Mono", monospace;
```

| File | Licence | SHA-256 |
| --- | --- | --- |
| `fonts/inter/InterVariable.woff2` | SIL OFL 1.1 (`fonts/inter/LICENSE.txt`, SHA-256 `262481E844521B326F5ECD053E59B98C8B2DA78C8EE1BDBB6E8174305E54935A`) | `693B77D4F32EE9B8BFC995589B5FAD5E99ADF2832738661F5402F9978429A8E3` |

- Body text is 13.5px; page titles 21px with a 3px `--red` left rule;
  eyebrows 10-11px uppercase with tracking; metric values and Case
  references may use weight 700 or more.
- One H1 per page, in `.page-title` or, on a record frame, the ribbon.
- `--mono` is for references, registrations and technical handles only.
- Tw Cen MT and Futura are marketing, logo and document faces, not
  application fonts.

### Shape, borders and focus

| Token or rule | Value |
| --- | --- |
| `--radius` | `3px`: controls, chips, rows |
| `--radius-lg` | `4px`: panels, dialogs, panes |
| Borders | `1px solid var(--line)`; controls `var(--line-strong)` |
| Keyboard focus | `3px solid var(--focus)`, `outline-offset: 2px`; text inputs take a `--navy` ring and selects a `--blue` one; the utility search takes `--navy` on its dark ground |
| Selection | A selected row takes a tinted ground and a left bar; a selected tab takes a `--red` underline and text |
| Depth | Border-first. `--shadow` raises a hovered `gallery-item`, open menus and pickers, and the toast; dialogs carry their own deeper shadow |

Chips and counts may be pill-shaped; panels, cards and controls stay on the
two radii.

### Spacing, layout and breakpoints

| Token | Value |
| --- | --- |
| `--rail` | `220px` (64px collapsed) |
| `--content-max` | `1580px` |
| `--gap` | `12px` |
| `--page-pad` | `18px` (12px at 760px) |
| `--row` | `40px` |
| `--control` | `36px` |
| `--utility-h` | `48px` (96px at 760px) |

Spacing steps are 4, 8, 12, 18 and 24px. Panels and panes are `--gap`
apart and panel bodies pad 12-16px.

Layouts are desktop-first and reflow at these widths:

| Max width | Reflow |
| --- | --- |
| 1460, 1300, 1180px | The Photo capture lists drop their less essential columns in three steps |
| 1440px | Record frames fold the aside above the column |
| 1360px | `case-context` hides; admin grids drop to two columns |
| 1180px | `queue-layout`'s first pane narrows to 170px; the advanced search grid takes three columns; `case-overview-grid` stacks |
| 1100px | `pane-layout--3` drops its first pane; the identity ribbon wraps three items to a row |
| 980px | The rail lies down; `admin-nav` wraps into rows; `--content-max` is released; the Work Centre ledgers fold Owner and Received into the task cell |
| 900px | The repair spec form takes two columns |
| 760px | Single column: panes stack with a top border, fact grids take one column and metric strips two, page actions wrap, dialogs pad 10px |

The reflow keeps a constrained desktop window or 200% zoom usable; it does
not make a mobile product. Page stylesheets add their own steps inside this
scale. Reduced motion removes every transition; forced colours outline the
current route, the selected tab and section link, and primary and dark
buttons in `CanvasText` and `ButtonText`.

### Motion

There is no motion system and no duration or easing tokens. Hover and focus
transitions run about 140ms (`.13s` to `.14s ease`); dialog and toast
entrance is one opacity and translate step. The one spin (`pegasus-spin`,
linear, 0.8 to 1 s) turns the Refresh icon, the loader glyph on a busy button and a
loading viewer; it decorates words that already say what is happening, so
reduced motion stops it and loses nothing. Scroll reveals, staggered
entrances, hover scaling and button lift are excluded.

## Assets

### Logo

The governed master is `docs/design/brand/logos/logo_no_margin.png`, the red
gear-C Collision Engineers lockup:

```text
SHA-256: E7247BE45911C46905343473E4C57B9F6ED7A450563D19C508C2D9652C2C63E2
```

`src/Pegasus.Infrastructure` embeds it from that path for the report
renderer, and the report-logo test pins its checksum. The Web shell does not
use the master; it uses the two refined Pegasus marks, copied byte for byte:

| Asset | Source and SHA-256 | Web copy and SHA-256 | Used by |
| --- | --- | --- | --- |
| Refined mark, 128px | `docs/design/brand/logos/pegasus-mark-refined-128.png`<br>`1D6758A5F9D90EA4539DBB498BF0171A93C23B85E9C3868BDDC7D6ABC724A1CB` | `src/Pegasus.Web/wwwroot/images/pegasus-mark-refined-128.png`<br>`1D6758A5F9D90EA4539DBB498BF0171A93C23B85E9C3868BDDC7D6ABC724A1CB` | `_Layout`, the rail brand at 52px |
| Refined mark, 256px | `docs/design/brand/logos/pegasus-mark-refined-256.png`<br>`E3C9712DE05E18D93BD21857F3961A8832941D91D942FA1E34F513944B545E1D` | `src/Pegasus.Web/wwwroot/images/pegasus-mark-refined-256.png`<br>`E3C9712DE05E18D93BD21857F3961A8832941D91D942FA1E34F513944B545E1D` | `_LayoutAuth`, the identity panel at 96px |

- Never redraw the gear, extract it from a screenshot, recolour the master
  or invent another mark.
- Copy or optimise a brand asset for a runtime only with a checksum in this
  file.
- `docs/design/brand/` is the durable source; keep it in place.

### Report assets

Reports are QuestPDF code in `src/Pegasus.Infrastructure/Reports`, with no
template file or document stylesheet; the renderer embeds the master logo,
Liberation Sans and the Principal letterhead images it prints. The vehicle
plan's geometry is owned by Core, and the Case page and the report each draw
it in their own colours. Signatures come from the Sign-off Engineer
account's stored image; the files under `docs/design/brand/signatures/` are
supplied evidence, not application resources. Report content is owned by
[reports and sending](../product/reports-and-sending.md).

### Icons

Lucide is the only icon system: 24 by 24 line glyphs with round caps and
joins in `currentColor`, which the `.icon` rule draws at 18px with a 1.8
stroke. No emoji, Unicode dingbats, hand-drawn icons or infrastructure
symbols. The provider-neutral label for AI handoff is "Send to AI".

`src/Pegasus.Web/wwwroot/images/lucide-sprite.svg` is the glyph record: one
fingerprinted file of 81 `<symbol>` elements, used as
`<svg class="icon"><use href="…#icon-…"/></svg>` through `IconSprite.Href`.
The `.icon` rule applies the stroke and caps, which a `<use>` clone does not
inherit. Every glyph carries `aria-hidden="true"`; an icon-only button
carries the accessible name. `wwwroot/favicon.ico` is not part of the icon
system.

Each checksum is the SHA-256 of the glyph's UTF-8
`<symbol id="icon-…">…</symbol>` element in the sprite (Lucide v0.344.0).

| Lucide id | Glyph SHA-256 | Main uses |
| --- | --- | --- |
| layout-dashboard | 4AF770710618BE583D08835DCD2A993D820E9363C632558300E631A5018B3000 | Rail: Work Centre |
| inbox | D16DB1E408C93693286D9237456965B2EFAD4C279F8D935E5A3AF672A0AF5CB9 | Rail: Inbox; Inbox scopes |
| upload | 0C0151067F1B30B85AAF6805022C7FE3C7EB99F3F792705F0B41DB85558C5E30 | Rail: Upload; the picker's drop target |
| list | 0DB51A810849580D442E62E8ABD4E7A60063419AAB19DE94ABE6932938FAAF5B | Repair Spec section |
| folder-open | 67F58774BB9437769B01DB639BFCD1D36C474C3ED0F54A784180ED28DEA243A3 | Command palette: Search |
| image | CEEBF527AED25201398D2C1E31DCFE6267CB7CAD95873771A5371DC4A6BF8721 | Image records, gallery, image-led rows |
| loader | 465B8F3CB2BF55A7E24020ED0DBBB8889B459067F0726CA9823096D966CEF049 | Busy buttons, running jobs |
| layout-grid | 4E1BD5FDEDB37C02C0F269937F3F3FC692DC4EE269DB0DD217BCCDE2281785F0 | Command palette: Administration; QR code |
| search | 952DB09E029919CD450AD0FEB8CC55F5BAACD91D807C976A7A0E28A9575E893F | Rail: Search; utility search; palette; DVLA and MOT lookup |
| plus | C73FC35CF2FB795464D0C22E80F1813767F46CC8B90E318A4EA48407C50632E1 | New case, Add, Create, Add impact |
| refresh-cw | 3C170FEBF30E95F23CEFEC720790C6054E0E008079F6B07E6C40D8F8D6BEFE65 | The one Refresh control (`_RefreshButton`) |
| chevron-right | 9E0C76988880A796061C1B7C22AABF234E0DDD486F5FE590B2EFBE378168C616 | Row affordance, stepper |
| chevron-left | 15600F6026449B1774765FC1D3FEB031B138A5BBBBDCAE093BBF74916FC9FC1C | Back, pagination, rail Collapse |
| chevron-down | 1F53994823DCEF6CADA4CEC22977DA374C990426263586E4EC311A143D7DBAEC | Disclosure, select, section fold |
| arrow-right | 8D71DDF9FA45179F46B6BBF17B1F6EFE7E75CE2268A52339C57D63F254F01543 | Open full record, transitions |
| user | F65ADAD280F676F332453250E16AA79746715C589E370973D9457DF176742E56 | Staff accounts, With Engineer, Assign, Claimant and parties |
| more-horizontal | C1A4C4920823A69EC2AC52D857C011D4EEF7E4BDE6051F3D8A2665EEAB25BE60 | Account button, overflow menus |
| clock | A6C097EC634E7D5B12F7455B463F77B3B96FD57C00585F8780BFC90A683701CB | Freshness, due |
| alert-circle | 563457371665FE2C918D74439CBD5CCFF0382D39B39691DBB7228EEAC26F6F42 | Error summary, blocked |
| alert-triangle | B90088818042B44505F214F711BB9D79F5751ED6D3E489699D5DC9BF01C2989C | Warning notice, Report a problem, Case alerts |
| check | A3E47237FD915A5F988C75EE90F1E85EA2C3E682E7301829C87CA627DB4E4F27 | Save, confirm, a finished busy action |
| check-circle | D2F9F42C4597323E817B24647215BC97274BCECF121B2FEBA78328976FC43953 | Confirmed completion |
| file | E9F859A5D8F33262E1D99A22ECDBBD38C861D10F27E4E64F4FB440B12C9D7E31 | Document rows |
| mail | 1B61B1C98D63DE2270AA1B5E498115F209A86EB4B9C8EACB64D973EC8D14A367 | Mail rows, correspondence |
| link | 419DB6E93B579C03EB3E8FFD3498C344C54DA7938C6F8EFB11C69BDE4C012AAC | Case link; Administration: Integrations |
| pencil | 08192262945F01FEBD377BF1787E4E4D419BB648BF7B752C5591CB82D0D0017F | Edit Case, inline edit |
| save | 0B1F6DF1117FFB3E57BBA5988DD06ED944BCCE696F5391A7B94729E3BE90006C | Save |
| x | EEAAD857AC2A8C02C12BACD1232559E6190E739218BA0CA3457861C8B250F5A5 | Dialog close, dismiss, remove, clear |
| pause | 43EDFC801EEACF83F9FEE24E626EEF5CBECB912DF129A5F29169D9AF623D2839 | Place on Hold, Held |
| play | 64A039BF1E3597839C384747686ABC3C47E23270CD65AD964A545061049B01D4 | Release Hold, start, Retry this work |
| file-text | C75ABDDDD4E58A169641EC70691CC9A80BE27C6930BE2C7B39CCD7786B2E9EB6 | Report, instruction evidence |
| settings | 226BD5FD178DA1D5EB8734369D6BF56870809FA8D2D1C7A4966AFB5C739E8130 | Rail: Administration; configuration; settings menus |
| lock | E4A1E7A018F319FF030CDBDBC117F1CE534A0ED88927A1FCD23E01D42672882F | Edit lease, locked or gated state |
| external-link | 99C14E88809325736E0A0A9F0B6FE25595D2FF2F1C591D6233A7B6307C695492 | Retained source, Pop out, open elsewhere |
| eye | 57B4281848CB50D30ACA66B35D19EA218869C1D801C49F68950A0E4553C145B0 | Preview, Open report, Show key |
| bell | E4137E4553F7468B1ECA9CE3D1721D0D64D32DDDED6CFE39B9645AAE624FCA4C | Utility bar notifications |
| log-out | 3FD7B9C0DA0180F45E195BD78DEE6C7616830D5108B7D06C71095073C66498B3 | Sign out |
| history | 0A079AF07AF7B2180D62C54555376688E9E59B76ECE6B00069882C2D6B7608CF | Timeline, History |
| copy | 57C19CB0D47669A9209EE0E97D952D169EC16340A50A1A5F6E0C48300A3FD45D | Copy reference, copy link |
| download | 23C34A5D75EE3B4256A7EC2D89C92E7FF20F83C500D753D878AC6956795D8710 | Save as, Export case |
| folder | AA09149FD90B101E57C3EE895B3B8E26A637DE49054FC3934ADB04D44391129B | Folder scopes, Case Files |
| info | F8A3505045B576526C28DD34580C9F5FCE03E8162A44439B54FF3013729AA5E5 | Informational notice |
| car | 95D81365198304961775C6F6D8AF7336155B479E0B83999ECF2DDEB3B6385659 | Vehicle section; Administration: Unroadworthy reasons |
| archive | 5E37C25B5019E3BEC630670AF534085D0EC8A7DED60A527CA5E5D0189FC86BE1 | Archive, Deleted Items |
| send | 567F1008963A9513C9F8F40EC8E4F8E981A697747E95C92707ED3C0B153D4CDB | Send |
| map-pin | 7E6FDC7F65C5E3BFE64A72C8067348C5E7F2C255D21AF332698D1F72C314C844 | Inspection details |
| key | 0A496C495CF20E3EB681AD8FFAADE7D9B4CA9A22869C842D1DA833430A9861B7 | Change password, keys |
| shield | DC47E83DA00C351F99CB71550D9C473778E5B9ED77EA53C5C6363E6DB5797572 | Roles and access, consent |
| trash-2 | BDC20CCC528299464BC8852314626B17A8247752FB07181C8E4472CD55BF3211 | Delete estimate, remove line, Delete message |
| rotate-cw | D716E6418C8814CA369A43E86BF60C03D0D7F2C85B9C53309F62063532B0BB3E | Rotate view right |
| sparkles | 08C2C4D0FF60EACA5067A5BE176C844952C55FC81B9047CF1FB105C80C0CE6D4 | Send to AI and AI drafts |
| reply | 375ED4D581B49E8229371F88865AE3443A367891A401DDE63D810BDB7AB9AB38 | Reply; Triage Reply with finding |
| flag | 708EC43687246B094825BB270B7183154D6193FC2F7763FBE6FED4D9ED32CBDA | Flag message; Release notes |
| list-checks | 3F03C3F128C5C21F348860C63561EB430BC7F3FD152F07B5499C4FADE643E13A | Rail: Cases |
| arrow-up | F434D050FA5820052226CC0B907F1C949DE8163EDCCB3D2C2DEBB1397A11AC22 | Report wording: Move up |
| arrow-down | B9674C6E5CC4B78425D60908D272290AE7BC799A61A8B8842525A7ABECD5AA87 | Report wording: Move down |
| images | 3736526CF1887288E9D504986D739ADFE2BF83FA0A5411F37529ECD5E87F0285 | Unassigned Images, vehicle images, report images |
| unlink | FA6C00D4700751303B08AF8A35E90B3CE581A77DA80F428F585130BACB39DAE4 | Unlink a message; Triage Unlink case |
| rotate-ccw | B734EDCBA8DF037C834EAB8A45DC181625008FEEBD20C4109D8F2486A33C27BE | Rotate view left |
| crop | D6D10FFBF5D570C7F3CE47D5BA7C34C1ADA38EABD5C18F26164BB1A64A16A109 | Viewer and tile Crop |
| grip-vertical | 93D0BBD15AB6203E42D45A911F90B3BAB3D287E56AD4140804311B15FA062074 | Image tile: drag to reorder |
| clipboard-list | F3B645C69B9060E6FA73E840EF5C864A2E4E4AB24750EB32A045D7DDBD4421C6 | Open the Triage; Record finding |
| zoom-in | F32744E452483FCC60A24618A5C05630138A6C07806F647D510CE82726F0E8B2 | Viewer Zoom |
| bar-chart | DB920FF9B7CE38B0D2703AE4B696B0682A3DCFE46B9BADE4260DFCF685BABB42 | Administration: Management Reports |
| bot | 91A0B1650FB3AE4CAC2615A264F8F023989CEFB119F21012937B322B5F941CCC | Administration: Automation & AI |
| file-spreadsheet | 16CF1ECDEF4DF9F53F2B22B78B633FBB9754BEC4ACF9D3BB9FEAEF3B0EB00DD9 | Management Reports: Download workbook |
| heart-pulse | 995A8F1F889A4EC78A7CD23E35DC50DAA9B7983AD78FDAA370D70F6608EC2718 | Administration: Service health |
| pound-sterling | 72454D0BBC72046B76787C89101DC263E6060D4F4AF8B2DDD47EF2BB9976171A | Administration: Valuation presets |
| scroll-text | 9AD7578BF07319745EE8D157FDE09551A4AD21445317910C61AA569A2BB550F5 | Administration: Logs |
| square | 7FA36224EAE826CF7CE1320F27BB389EF13B3FA5D359948A7A78720FEF80E8ED | An unticked item; tile In report off |
| square-check | 05FC6728D20C44ACD31C6226C6B99396AD5B490B89460D8E018CC004655A7F41 | Tile In report on; Case Tasks |
| undo | EE6DD129D3AD4ADD8FE1C87A3CDC8DE2E28B129C006C3F2AE52C5EB0C5FC2794 | Restore, Reopen, restore composed wording |
| tag | DD7CD667273A81E81C0901A77A43153FC8A1C8FC51FDFB98F5CFDF2AB7AC4596 | Image tile: Tag |
| file-image | DAE10E1CDF7EE095323DC27D60CF5A113ADB9830B2A02A2A90BF11FAEEED3808 | Image tile: print on its own page |
| mail-open | 02B6080FE619C000EA414770A608F38F623664387E60F227B185C134641C1A10 | Administration: Templates |
| camera | 08402EEB94664F771FCAFBDDF9E0D122B27CA3113245262C898599F72F60BB0C | Rail: Photo capture; Send photo link; Administration: Photo links |
| aperture | 876FA54FB306FC79253303BBA33CFFF3544B66EA6B038DDD4B61F87C9692D242 | Viewer: Take snapshot from a video |
| text | 34D0476D663BE4F0ED14BDF8542B0F64D0F11B37D5C77B989521FA05F4E215E1 | Message dialog: plain-text switch |
| mail-search | 196F212500D2766A00FDD03AFBC1A79B6EB8E3726B2EB62BCFC034366CD90CED | Administration: Mail classifier |
| message-square | 1CE1CA6906613F829DAC6E9D953C3BE0A32CB2FC650C9EAB8ADA2F02043BE8DB | Administration › Integrations WhatsApp panel; Case Files WhatsApp tab |
| pin | 6DC8B72653B81F20DAB547181866995AEDA7834F91C0B0C77C9977158BDCE0D0 | Pinned notes: the card's head, and the pin button on each pinned note and Case note row |

### Imagery and evidence

The only decorative image in the staff application is the refined Pegasus
mark, always beside text that names the product. No marketing photography
and no generated or substitute images are used. Case images, e-mails and
documents are operational evidence, not decoration: never generate
placeholder cases, damage images, e-mails, documents or people for the
interface or for operator review.

### Public capture surface

The guided photo capture app, served from `src/Pegasus.Web/wwwroot/capture/`
with its own Collision Engineers branding, guide imagery and stricter
security policy, is a public surface for customers and firms' staff. It
sits outside the shell and outside the imagery rule above; the app as built
is its design reference. The staff pages that manage photo links follow
this file. What it does is owned by
[photo capture](../product/photo-capture.md).

## Presentation rules

These apply to every operator surface and are review rules: a change that
breaks one does not merge.

### Enforced presentation rules

1. **Words, never codes.** No enum name, snake_case code, hash, storage key,
   path, byte count or version integer appears as operator text.
   `Pegasus.Web.Presentation.OperatorLabels` is the one place a persisted
   code becomes words; no page keeps its own map. Where a code carries a
   distinction the operator must act on, the distinction is kept and only
   the spelling changes.
2. **No raw identifiers.** GUIDs, correlation ids, sequence ids and external
   transport handles are internal. Where an operator needs a handle, show
   the business reference: Case/PO, Image reference, U-reference or
   registration.
3. **One clock.** Every date and time renders in Europe/London through
   `OperatorLabels`; `ToLocalTime()` is never correct, because the deployed
   server runs in UTC.
4. **Sizes in MB**, to one decimal, and only where the operator can act on
   the size.
5. **Designed states.** Every screen has empty, loading and failure states
   in business language, never a description of the query. A known count of
   zero shows `0`; an unavailable count is never shown as zero. A query that
   fails keeps its last good value and time visible. An unknown-record URL
   renders the styled not-found page.
6. **Absent versus disabled.** A capability the deployment does not compose
   is absent: no inert card, no "Unavailable" placeholder, no unlinked
   route. A control whose record does not yet meet a condition is present,
   disabled and states the condition ("Available in Review"), or uses the
   section's dashed `.gated` availability label. An excluded capability is
   absent, never a disabled control. The one named exception is the Vehicle
   history panel, which says "Experian is not connected" on a host without
   Experian ([vehicle checks](../product/vehicle-checks-and-valuations.md)).
7. **Counts and times need populated data.** An empty database returns the
   same zero as a correct count query, and a Europe/London workstation shows
   the right time by accident; prove both with stored rows and a non-London
   clock, or on the test instance.

### No explanatory copy and page economy

- **A field is a label and a control.** No hint sentence, no "Required." or
  "Optional.", no format guidance. A required field shows the `req` marker
  on its label and carries the `required` attribute.
- **No how-it-works copy.** A page never explains its mechanics, how a
  figure is worked out, or what a button will do, and headings carry no
  introductory sentence. A consequence sentence appears only where the
  owning area doc fixes its wording.
- **Only populated, relevant sections render.** In read-only view a section
  with nothing recorded and no available action is absent, not an empty
  panel; edit-only sections render only while editing.
- **Filters are dropdowns; tables sort newest first.** Filters are labelled
  `select` controls that submit on change with a no-script fallback, not
  rows of pill tabs. Column headers are server-side sort links. The
  Contacts list is the exception: one panel per contact type, sorted by
  name, with no sort control.

### Words operators never see

The word "intake" never appears in operator text except the
Administrator's Intake log tab; use Inbox, Upload, received files or vehicle
images. Nor do: `bounded`, `projection`, `lease`, `opaque`, `ingress`,
`composed`, `artifact`, `durable`, `aggregate`, `caller`,
`correlation identifier` and `bytes`, or Azure, OCR, AI-mechanics, queue,
extraction-engine, deployment, adapter or version terms. "Provider" is never
operator copy; "Principal" is the word. These remain valid code
identifiers. Review enforces this list; no CI check does.

## Accessibility

The staff pages support keyboard and pointer use, screen readers, 200% zoom,
forced colours and reduced motion at the supported desktop widths. Every
page needs:

- the skip link, semantic landmarks and headings, and labelled navigation;
- semantic tables with captions, headers and sort state;
- keyboard row selection: a row is one focusable full-row button named by
  its text, and ArrowUp and ArrowDown move through the list;
- explicit pane and tab relationships;
- field errors tied to their fields, and an error summary;
- visible focus and practical 44px targets;
- restrained live announcements and non-colour state cues;
- safe modal focus handling (see [dialogs](#dialogs-menus-and-feedback));
- permanent consequences visible without hover or colour;
- server authorisation whatever the route's visibility.

## Component map

`site.css` holds the shared class vocabulary below; a page composes these
classes before adding its own. A page's own classes live in its
[page stylesheet](#page-stylesheets). The end of `site.css` keeps a
delimited `LEGACY` block of earlier page rules for pages not yet ported; it
is not vocabulary for new work.

### Shell classes

| Class | Role |
| --- | --- |
| `app-shell`, `app-rail`, `app-column`, `app-main`, `content` | Grid, rail, column, main landmark, 1580px content |
| `brand`, `brand-copy`, `primary-nav`, `nav-label`, `nav-link` | Rail lockup and navigation |
| `rail-collapse`, `rail-collapsed` (on `app-shell`), `[data-rail-toggle]` | The 64px collapsed rail and its control |
| `rail-health`, `rail-user`, `avatar` | Rail foot |
| `utility-bar`, `utility-search`, `utility-actions`, `utility-account` | The dark bar; the account button shows below 980px |
| `bell-wrap`, `bell-count`, `row-list`, `row-form`, `row-button--unread` | The bell and the Notifications dialog's one-button rows |
| `external-shell`, `auth-identity`, `auth-brand`, `auth-company`, `auth-panel`, `auth-card`, `auth-card--wide`, `password-reveal`, `glass-wait`, `glass-case` | The navless frame and the Glass's window card |
| `skip-link`, `sr-only` | Accessibility |

### Page classes

| Class | Role |
| --- | --- |
| `page-header`, `page-title`, `eyebrow`, `page-actions` | Header row |
| `btn`, `btn--primary`, `btn--dark`, `btn--danger`, `btn--danger-solid`, `btn--small`, `btn--icon` | The one button family: `--primary` is `--red`, `--dark` is `--nav` (`--nav-2` on hover), `--danger` the danger outline and `--danger-solid` its filled form for a final destructive confirm, `--icon` a compact icon-only button |
| `freshness`, `freshness-status`, `health-dot`, `refresh-button` | The freshness line and the one Refresh control, whose label reads "Refreshing" and icon spins while it runs |
| `busy-spin`, `busy-done`, `[data-busy]` and its `data-busy-*` attributes | Action feedback ([dialogs, menus and feedback](#dialogs-menus-and-feedback)) |
| `metric-strip`, `metric-strip--2`, `metric-strip--3`, `metric-strip--5`, `metric` | Count buttons |
| `panel`, `panel-head`, `panel-body`, `panel-body--compact`, `sub-panel` | Bordered sections |
| `notice`, `notice--info`, `notice--success`, `notice--warning`, `notice--danger` | Inline notice with a left rule |
| `status`, its tone modifiers and `status--plain` | State chip ([state chips](#state-chips)) |
| `tabs`, `tab` | `tablist` and `tab` with `aria-selected`; where each tab is its own address (`?tab=`), a `nav` of links with `aria-current="page"` |
| `pane-layout`, `pane-layout--2`, `pane-layout--3`, `pane`, `pane-head`, `pane-body`, `pane-scroll`, `queue-layout` | Multi-pane workspaces; `queue-layout` is the Cases form: the queue rail beside its list |
| `scope-list`, `scope-button`, `row-button` | Left-pane scopes with icon well and count; selectable rows with arrow-key movement |
| `fact-grid`, `fact`, `definition-list`, `definition` | Label and value cells |
| `pagination`, `empty`, `table-wrap` | Bounded pagination; an empty result, shown only where an action exists; the table scroll container |
| `menu`, `menu-body`, `menu-sep`, `menu-gated` | A `details` menu and a disabled item with its reason |

### Record classes

| Class | Role |
| --- | --- |
| `record`, `record-head`, `record-accent`, `record-bar`, `record-body` | Single-record container: a message and the Upload sheet |
| `sticky-block` (`[data-sticky-block]`) | A record frame's sticky block, measured at runtime into `--sticky-h` |
| `ribbon`, `ribbon-facts`, `ribbon-item`, `ribbon-ref`, `ribbon-registration`, `ribbon-value`, `ribbon-chips`, `ribbon-actions` | The 56px identity ribbon; the `ribbon-value` in `ribbon-ref` is the page's H1 |
| `section-row`, `section-nav`, `section-link`, `section-tools` | The 40px section row; the link in view carries `aria-current` |
| `workspace`, `workspace-aside`, `context-card` | A record frame's column beside its 285px aside, and the aside's context cards |
| `record-section`, `panel[data-collapse]`, `panel-collapse`, `is-collapsed`, `is-editing`, `is-locked` | A foldable section panel, remembered per browser, and the record's edit and read-only states |
| `fg`, `fc`, `fv`, `fi`, `ro` | One-look cells: the value (`fv`) is a greyed box that becomes its white control (`fi`) while editing; `ro` keeps a cell read-only while the rest edits |
| `src-tag`, `src-tag--lookup`, `src-tag--ai`, `src-tag--warn` | The [source tag](#source-tags); the same pill names other short origins |
| `gated`, `avail` | The dashed availability label, once per section head |
| `figures`, `figure`, `blocker-list`, `blocker` | Aside figures, and outstanding requirements as links to what clears them |
| `case-overview-grid`, `decision-card`, `estimate-tabs`, `estimate-editor`, `estimate-form-grid`, `estimate-table`, `estimate-totals`, `viewer-stage`, `gallery` | Overview layout, a message decision, the Repair Spec editor, the viewer stage and the image gallery |

### Dialogs and feedback classes

| Class | Role |
| --- | --- |
| `dialog-backdrop`, `dialog`, `dialog-head`, `dialog-body`, `dialog-foot` | Modal dialog |
| `mail-compose-dialog` and its `mail-compose-*` parts, `dialog--send`, `send-files`, `send-file`, `recip-box` | The one send-e-mail dialogue, drawn by `_MailComposer` from a `MailComposerView` at 880px: fields that scroll above a pinned footer; From, To and Cc (and Case / PO where offered) in two columns, then Subject, Message and attachments or Files rows; Cancel and the one primary Send. A composer's own fields are its slots; without script, or after a refused send, it renders as a page card |
| `command-dialog`, `report-preview` | Command palette; report draft preview |
| `toast-region`, `toast` | Toasts |

### Utility classes

The Content Security Policy forbids inline styles, so these utilities stand
in for them: `mb-2`, `mt-2`, `cluster--between`, `field--narrow`,
`no-border`, `rot-90`, `rot-180` and `rot-270`. A new utility needs a
second caller.

### Page stylesheets

A page's own classes live in its stylesheet under `wwwroot/css/`, loaded in
the page's `Styles` section and scoped to that page. The stylesheet is the
record of those classes.

| Stylesheet | Pages | Main class families |
| --- | --- | --- |
| `work-centre.css` | Work Centre | `wc-*` |
| `cases-index.css` | Cases | the Cases list |
| `case-workspace.css`, `triage.css` | The Case record, Triage Cases and the images window | damage plan (`damage-*`, `dm`), `valuation-card`, `next-step`, `notes-timeline`, `doc-list`, `derived` |
| `inbox.css` | Inbox, messages and a Case's mail | `inbox-*`, `dialog--mail`, `mail-stack`, `mail-settings-*`, `mail-sent` |
| `whatsapp.css` | `/WhatsApp` and Case Files WhatsApp tab | `wa-*` |
| `upload.css` | Upload, upload status and New case | `up-*` |
| `unidentified.css`, `pre-case-images.css` | Unidentified record | `unidentified-*` |
| `image-record.css`, `pre-case-images.css` | Vehicle images record | the image record |
| `photo-capture.css` | Photo capture pages and photo link parts of other pages | `pc-*`, `photo-link-*`, `photo-capture-*` |
| `admin.css`, `logs.css` | Administration pages and the consent page | administration panels and logs |

### Shared partials

| Partial | Role |
| --- | --- |
| `_Layout`, `_LayoutAuth` | The shell and the navless frame |
| `_ShellDialogs` | Account, Notifications, command palette, What's new and Report a problem; the Account, palette and problem content (`_ShellAccountDialog`, `_ShellCommandDialog`, `_ShellProblemDialog`) is fetched when each first opens |
| `_AdminNav` | Administration navigation |
| `_PageHeader`, `_StatusChip`, `_RefreshButton`, `_FreshnessBanner`, `_ErrorSummary` | Page header, chip, Refresh and freshness, error summary |
| `_ReasonDialog` | A dialog naming the requirement and consequence, with a labelled reason, confirm and cancel |
| `_EvidenceViewer`, `_ImageGallery` | Evidence viewer and image gallery |
| `_MailComposer`, `_MailComposeCard`, `_MailComposeForm`, `_MailSendStatus` | The one send-e-mail dialogue and its page form |
| `_UploadPicker`, `_UploadReview` and its parts, `_UploadDestinationCard` | Upload |
| `_PhotoCaptureDetails`, `_PhotoLinkDefaults` | What a photo link's sender told us, and photo link settings |
| `_NotificationList`, `_ReleaseNoteBody` | Notification rows and a release note |
| `wwwroot/images/lucide-sprite.svg` | The icon sprite |
| `Presentation/OperatorLabels*.cs` | The one label map |
| `Presentation/ShellPageFilter.cs` | The bell's unread count and the release note for the shell |

## Changing the design

A design change is made only on an explicit instruction; the
[guardrails](../../.agents/skills/pegasus-ui-guardrails/SKILL.md) list what
needs one and how to verify it. A change that is authorised edits this file,
`site.css` or the page stylesheet, the assets and the affected tests in one
pull request, keeps checksum proof for any copied brand asset, and adds no
second token file, class vocabulary, shell or record frame.
