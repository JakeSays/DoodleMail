# Doodle Mail

Doodle Mail is a desktop email client. Doodle Mail is licensed under the GNU
General Public License, version 3 only (`GPL-3.0-only`). See [LICENSE](LICENSE)
for the full terms. Third-party dependencies retain their own licenses.

## Trying a nightly build

The [Nightly Build](https://github.com/jstedfast/DoodleMail/releases/tag/nightly)
prerelease offers x64 installers that use Native AOT and need no separate
.NET installation. These builds use your existing Doodle Mail profile, so
back it up before testing or use a separate OS account. Close Doodle Mail
before installing an update.

- **Windows:** Run `DoodleMail-win-x64.exe`. It installs for the current user
  and adds a Start menu shortcut. The installer is unsigned, so Windows may
  show an unknown publisher warning. If WebView2 is missing, the last page
  offers to open Microsoft's download page. Install the Evergreen Runtime.
- **Debian/Ubuntu:** Run `sudo apt install ./doodlemail-linux-amd64.deb`.
- **Fedora:** Run `sudo dnf install ./doodlemail-linux-x86_64.rpm`.

On Linux, run the command from the download directory. Both packages install
the desktop launcher and pull in dependencies such as WebKitGTK 4.1. Start
**Doodle Mail** from the launcher or run `doodlemail`.

Install a newer download the same way. To uninstall, use Windows **Installed
apps**, `sudo apt remove doodlemail` or `sudo dnf remove doodlemail`.
Uninstalling leaves your mail and accounts in place.
When reporting a problem, include the version from **Settings → General →
About Doodle Mail**. Don't include private messages or credentials.

**Building from source:** Download `DoodleMail-source.zip` or
`DoodleMail-source.tar.gz` from the nightly release. Both include the pinned
MailKit and MimeKit sources. GitHub's automatic **Source code** downloads
omit submodules.

### Optional Scout providers

Scout always includes ChatGPT and Claude and includes GitHub Copilot by default.
No provider is enabled until you choose it. To omit Copilot, its SDK and
the runtime download, pass `-p:ScoutCopilot=false`:

```powershell
dotnet build DoodleMail.slnx -p:ScoutCopilot=false
```

Use the same switch for restore, build, run, test and publish. Desktop builds
without Copilot use `bin/NoCopilot` and `obj/NoCopilot`. For installer scripts,
set `$env:ScoutCopilot = 'false'` in PowerShell or `export ScoutCopilot=false`
in a shell. A saved Copilot selection stays inactive in that build. ChatGPT, Claude,
local chat and the MCP bridge are unaffected.

## Contributing a translation

English strings live in [Localization](src/DoodleMail.Desktop/Localization),
grouped by feature. Both Avalonia views and C# use the same resources.
Partial translations are welcome. To start a new language:

1. Copy a file such as `Common.resx` to `Common.fr.resx` for French, or use
   a regional code such as `pt-BR`. Keep the English file unchanged. Use the
   general language code when the translation applies across regions.
2. Translate the `<value>` text inside `<data>` entries. Keep their names,
   formatting placeholders such as `{0:N0}`, and any significant spaces.
   Placeholders can change order. Move `_` to a suitable keyboard mnemonic.
   Omit untranslated entries instead of leaving empty values or copying
   English text. Do not translate the `<resheader>` metadata.
3. Add the culture code once to `DisplayLanguages` in
   [Preferences.cs](src/DoodleMail.Desktop/Settings/Preferences.cs).
   The picker shows each language by its native name. Build normally; the
   SDK generates the C# properties from the English files only.
4. Run `dotnet test tests/DoodleMail.Desktop.Tests --filter FullyQualifiedName~LocalizationTests`.
   Select the language in **Settings → General → Language and time**, save,
   restart, and check for clipped labels and duplicate keyboard shortcuts.

`Counts.resx` holds complete sentences. `{0}` is the count. Supply `Other`
and the [CLDR cardinal forms](https://www.unicode.org/cldr/charts/latest/supplemental/language_plural_rules.html)
your language uses for integers, such as `NewMessagesFew`. Check
[`Plural.cs`](src/DoodleMail.Desktop/Localization/Plural.cs) when adding a
language with rules other than singular for 1 and plural for everything else.
Missing forms use the translation's `Other` form before falling back to the
parent language and then English.

## Building installers

CI builds the Release solution and runs the NUnit suite on Windows and Linux
for branch pushes and pull requests. **Nightly Build** runs the same checks
at 06:17 UTC daily or from **Actions → Nightly Build → Run workflow** on the
default branch. Once both jobs succeed, it updates the `nightly` tag and
prerelease with all three installers, both source archives and `SHA256SUMS`.
It requires permission to update that tag and release, but no personal token.
Downloads from a private repository require repository access. When sharing
binaries separately, provide the matching GPL source, including the pinned
submodules.

To build locally, extract a complete source archive or initialize the submodules
in a Git checkout with `git submodule update --init --recursive`.
Use the .NET 11 SDK and PowerShell 7 from the repository root.
On Windows, install the Visual Studio **Desktop
development with C++** workload and Inno Setup 6, then run:

```powershell
.\packaging\publish.ps1 win-x64
& "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe" packaging\windows\DoodleMail.iss
```

On Debian/Ubuntu, install `clang` and `zlib1g-dev`. Use `dpkg-deb` for the
Debian package and `rpmbuild` (from the `rpm` package) for the Fedora RPM:

```sh
pwsh -File packaging/publish.ps1 linux-x64
sh packaging/linux/build-deb.sh
sh packaging/linux/build-rpm.sh
```

All installers land in `artifacts`. Move or remove the corresponding
`artifacts/win-x64` or `artifacts/linux-x64` staging directory before
publishing again. Local builds default to `nightly.0.0`; the workflow passes
its run number and attempt as the second argument to `publish.ps1`.

## First release checklist

- [x] Fresh account databases (`accounts.db`) use schema version 8; local mail
  archives (`archive.db`) use version 10. Versions 1 through 9 upgrade in place;
  searches fill in missing metadata as needed. Opening a supported version 1 account
  database preserves the old sender name as both the initial local description
  and the outgoing display name. Unrecognized pre-release layouts are
  not upgraded automatically. Back up existing data and verify the schema before
  converting it; a version number alone does not identify a compatible layout.
- [x] Synced contacts, lists, categories and local Favorites live in `contacts.db`, versioned separately
  from accounts. Upgrading from before version 4 preserves contacts and Favorites and requests a full
  sync to populate group memberships. Version 5 adds device-only list descriptions.
  To reset only contacts, close Doodle Mail and move `contacts.db`
  aside. The next sync downloads a full contact list using the existing account
  grant. Providers cannot restore local Favorites, list descriptions or device-only Google categories. Keep `accounts.db`.
- [x] **Local Contacts** and their lists, categories and favorites live in `local-contacts.db`. This is an
  address book, not a sync cache: back it up rather than deleting it to troubleshoot sync.

## VCardKit

`src/VCardKit` is a standalone .NET library with no package dependencies. `VCardReader.Read(stream)`
reads top-level cards; grouped properties, repeated parameters, structured values, inline binary data
and embedded agents are represented separately. It reads legacy 2.1 transfer encodings as well as
[vCard 3.0](https://www.rfc-editor.org/rfc/rfc2426) and [vCard 4.0](https://www.rfc-editor.org/rfc/rfc6350).
`VCardWriter.Write(stream, cards)` preserves the version of 3.0 and 4.0 cards. Pass
`VCardVersion.V3_0` or `VCardVersion.V4_0` to choose another output format, including when
converting a 2.1 card. Both APIs leave the stream open. This is a content-line codec, not a validator
for every registered vCard property or extension.

## Email signatures

In **Settings → Accounts → Signatures**, choose an account to edit its
signatures and set separate defaults for new messages and for replies and
forwards. Select **(No signature)** to turn off automatic insertion.

New accounts start with **The Dood** for new messages only. The little
goldendoodle travels with HTML mail as an inline picture, not a web request.
Plain text keeps the words without the picture. Existing accounts keep their
previous signatures until you edit them for that account.

## Mailing list unsubscribe

Choose **Unsubscribe** next to **Junk** on the Home toolbar to leave existing mail alone. Opening a
message does not contact the list. On click, Doodle Mail checks that a valid DKIM
signature covers both unsubscribe headers before sending the [one-click
request](https://www.rfc-editor.org/rfc/rfc8058) over HTTPS. If the list requires
a manual step, verification fails, or the one-click request goes unconfirmed,
you can open the list's original web link or review an email in the composer
instead. Doodle Mail does not follow redirects from the one-click request.
Neither manual option deletes mail.

The arrow opens a menu with the same **Unsubscribe** action, **Unsubscribe and delete**
for just the open message, and **Unsubscribe and delete all** for mail from the
same list in **the current folder**. Doodle Mail matches `List-Id` first. If both
messages lack that header, the complete HTTPS unsubscribe links must match
exactly, including query parameters. Lists that change the link with every
message may match only the open message. For IMAP, Doodle Mail syncs missing
list headers in the background when you open a folder. **Unsubscribe and delete all**
stays disabled until every message in the folder has been checked. Doodle Mail
saves progress across searches and restarts and uses a local index to count
matches without sending unsubscribe links to the mail server. Review the list,
folder and count before confirming. The count includes messages hidden by a
search or filter.
Doodle Mail uses the normal Delete action only after the list accepts the request,
and only for the messages counted, not later arrivals.

## Unified Inbox

Select **Unified Inbox** above Favorites to see the local Inbox and every
IMAP Inbox together, newest received first. POP accounts share the local
Inbox, so their messages and unread counts appear only once.

The list loads summaries as you scroll through the full history. It shows
cached mail first and indicates when an account could not be refreshed.
Each row shows its source. Read and flag changes, Archive and Delete apply
to the original mailbox, even when you select messages from several accounts.
**Current folder** searches just these Inboxes.

## POP3 rules and junk filtering

Scheduled downloads and **Download new messages now** use the same filters.
They file mail locally and leave the originals on the server. Unless a rule
or the junk filter changes delivery, mail arrives unread in the local Inbox.

### Set up and test a rule

In **Settings → Mail → Rules**, choose one receiving account or **All POP3
accounts**, then **Add rule**. Choose **Receiving new mail**, **Run manually**,
or both. For example, match the sender's domain and a subject containing
`invoice`, move the message to a local Receipts folder, and flag it. Use
**Test rule** to see what this rule alone would do before saving it.

You can also start with **Create rule…** on a local message or **Create rule
from search…** in local search options. The editor opens a draft. If a search
uses criteria that rules can't express, Doodle Mail identifies them instead
of silently dropping them.

Enabled rules run from top to bottom. Each checks the original message and
flags. Unless you select **Stop processing more rules**, the last matching
move and the last change to each flag win. Copies go to distinct additional
folders. Moving or copying a message does not run delivery rules again.

Saving or reordering rules never changes existing mail. To process downloaded
mail, choose **Run now**, preview a local folder, select the matches you want
to change, then choose **Apply selected**.

For just a few messages, select them in the message list, right-click and
choose **Run rules…**. This also works in search results and Unified Inbox
when the selection comes from one local folder, excluding Drafts and Outbox.
Only matching messages from your selection appear in the preview. Deselect
any you want to leave alone, then confirm with **Apply**.

Doodle Mail uses the recorded receiving account even after a move or copy.
Imports and older messages
without that record are skipped, not assigned to an account based on their
To or Cc headers.

### Train the junk filter

The Bayesian filter starts empty. All POP3 accounts share its training on
this device, but filtering is **off by default** for each account.

1. Select known spam in a local folder, right-click and choose **Report junk**.
   This moves it to Junk Mail. You can also report messages already there.
2. Select legitimate local mail and choose **Not junk**. This returns messages
   in Junk Mail to Inbox and leaves other messages in their current folders.
3. Open **Settings → Mail → Junk email** to check the training counts. Select
   the POP3 account, enable **Filter new mail for this POP3 account** and
   choose **Save**. Repeat for each account you want to filter.

You can select several examples at once, including imports and historical
mail. Start with at least three distinct messages of each kind. The filter
also needs at least three informative words in a new message to estimate a
probability. With too little evidence it returns **Unknown**. Labeling the
same message or a copy twice counts only once. Choosing the opposite label
corrects the previous one. Ordinary moves, previews and automatic filing
never train the filter.

**Trusted senders** and **Blocked senders** work immediately when filtering
is enabled. Enter one email address per line and save before switching
accounts. These lists match the From address, which can be forged. They
override the model without assigning a probability. The filter does not
trust spam verdicts in message headers.

Mail from blocked senders and messages scoring at least 99% go to Junk Mail
without alerts or ordinary delivery rules. Enable **Run rules on junk** to
let rules change that destination. Alerts stay suppressed. For other mail,
including mail from trusted senders, ordinary rules still run.

To flag borderline messages for review, use **Junk probability (%)** with a
minimum of `80` and leave the maximum blank. With the default junk policy,
scores of 99% or higher bypass that rule. **Junk classification** can also
match **Junk**, **Not junk** or **Unknown**. Turning filtering off supplies
neither a classification nor a score.

### Find out why mail moved

Choose **Why was this message moved?** on a local message, or **View log**
in **Settings → Mail → Rules**. The local log keeps the latest 500 decisions
across all accounts, including automatic junk filing and filtering failures.
If a destination is missing, Doodle Mail reports the problem and tries to
keep the message unread in Inbox. If it cannot save the message, the next
download can retry it.

## Folder search

See the [Doodle Mail search syntax guide](docs/search.md) for supported
operators, examples in both syntaxes, and server requirements.

Type a word or phrase and press Enter to search the **Current folder**. Use the
menu on the left of the search box to change scope. **Subfolders** searches the
selected folder and all its descendants, including collapsed branches.
**Current account** searches that account's folders. **All accounts** includes
Local Folders, where POP mail is stored. These broader scopes skip the Outbox
and exclude Junk, Trash and their descendants unless you select **Include Junk
and Trash**. Clear the search with Esc to return to the selected folder.

In either syntax, `account:work folder:archives` narrows that scope to
accounts whose name or email address contains `work` and every folder
named `Archives` in those accounts. Both fields ignore case. To select a
specific path, use `folder:"[Gmail]/Archives"`.

Searches across folders show the folder name on the right of the Subject
column. Searches across accounts also show the account name. Hover over the
label for the full path. Copies in different folders remain separate.
Select messages across folders to mark, copy, move, archive or delete them.
Archive and Delete use each message's own account.

Doodle Mail checks the local archive and IMAP caches first. In **Current folder**,
it can skip IMAP search and sorting when the cache matches the last synchronized
mailbox inventory and can determine every match and its sort order. Use **Refresh**
to check the server for changes. Broader searches query only the mailboxes that
need server confirmation. If a server is unavailable, the list retains known
matches and indicates when the results are partial.

To narrow the results without
learning operators, select the **Search options** sliders at the right of the search
box. Use **Search in** to change the scope or include Junk and Trash without
leaving the dialog. The scope applies to both forms and to direct query edits.
The dialog lets you filter by sender, recipient, subject, mailing list ID, included or excluded
phrase, message size, received date, unread state, and attachments. A date interval
includes the selected day and the specified number of days on either side. Choose
**Search** to apply the query and scope to the search bar, or **Cancel** to
leave both unchanged.

Searches open **Refine results** by default. Narrow the results by date,
message status, sender, recipient, mailing list, attachment type, size,
importance or security, and by account or folder when the scope allows.
Counts update as you select filters. Switch
back to **Folders** without losing your selections, remove individual filters
above the list or choose **Clear all** to return to the original results.
See [Refining results](docs/search.md#refining-results) for how counts work
when some IMAP details aren't cached.

Select **Advanced options** to replace the basic form with a rule editor.
Choose **Match all** or **Match any** for each group and check **Negate group**
to exclude its matches. Only the visible form's filters apply to **Current
query**. Switching forms preserves your entries, but hidden fields neither
affect the search nor block it. For example, in **Advanced options**, add a
**Subject** condition for `gcc` and a nested **Match any** group with two
**File extension** conditions for `patch` and `diff`.

In a date rule, type a date or a period such as `last week`. The calendar
button inserts a fixed date, even for shortcuts such as **Yesterday**.
In Outlook syntax, drag across days to select an inclusive range for
**Received** or **Sent**.

The preview shows the combined query as you work, without searching your mail.
**Edit as text** lets you change that query directly. **Revert to form** discards
the text edits and restores the rules. When you first switch to **Advanced
options**, the editor turns fields and groups from **Current query** into
editable rules. **Anywhere** searches for a phrase in the subject, sender or
body. For example, `from:amy OR budget` becomes a **Match any** group with
**From** and **Anywhere** conditions. Expressions the editor cannot represent,
such as Gmail's `budget AROUND 5 forecast`, stay in **Current query**.

To save a search, select the bookmark in the search bar and choose **Save
current search...**, or choose **Save search...** in **Search options**.
Give it a name, then select that name from the bookmark menu to run it again.
The search remembers its original folder or account, scope, syntax, message
filter and sort order. It saves the query, not the results, so `newer_than:7d`
always searches the last seven days. If the original folder or account is
unavailable, Doodle Mail tells you instead of searching a different mailbox.
**Delete saved search** removes only the saved definition, not any messages.

Use `query:Receipts` or `query:"Work mail"` to reuse a saved search's criteria
and message filter **in the current scope** without changing the sort order.
Type `query:` to see saved names, or choose **Saved search** in Advanced options.

Choose **Pin to Smart Folders** when saving, or use the same submenu in the
bookmark menu to pin an existing search. **Smart Folders** appears below
Favorites while at least one search is pinned. Select a smart folder to run
it. Its **...** menu lets you assign **Ctrl+Shift+1** through **Ctrl+Shift+9**
or unpin it without deleting the search. Unread badges use local mail and
cached IMAP data only. A `+` means the count is incomplete; `?` means no
count is available yet.

Right-click a message and choose **Find related → Same sender or mailing list**.
Search options suggests the identifier from the `List-Id` header (for example,
`offers.shop.example`), or the From address when there is no usable list ID.
Select several messages to match any of their lists or senders. Review the
suggestions before choosing **Search**.

With [semantic search](#optional-ai-assistance) enabled, choose **Find related →
Semantically similar** on one message to find other cached mail about the same
topic. Doodle Mail gives the selected message's new text more weight than
quoted history. It uses the subject and preview as supporting clues or as
a fallback when a body is missing. It never downloads mail for this comparison.

Choose **Settings → Mail → Search → Search syntax** to use
**Gmail-style** (default) or **Outlook-style** queries across all accounts.
By default, plain text searches the whole phrase in the subject, sender, or body.
If you enable [semantic search](#optional-ai-assistance), quote the phrase
or choose **Keyword** from the search mode menu to use traditional search.
Use `body:"release notes"` in either syntax to search only the message body.
In traditional search, type part of an operator, such as `fi`, to see suggestions and examples.
After the colon, try `is:` in Gmail syntax, `read:` in Outlook syntax, or
`ext:` and `mimetype:` in either. Keep typing to narrow the suggested values.
For `after:` and `before:` in Gmail syntax or `received:` and `sent:` in Outlook
syntax, select a suggestion or **Choose a date...** to open the calendar.
Named periods update each time you search. For the previous calendar month,
use `after:"last month" before:"this month"` in Gmail syntax or
`received:"last month"` in Outlook syntax. You can also specify a year or
month, such as `received:2026-06`, or leave one end of an Outlook range
open, as in `sent:2026-06..`.

For any address field, type part of a name or address to match
local contacts, cached contacts from the selected account (**All accounts**
includes the other accounts), and correspondents from loaded message summaries.
`listid:` suggests mailing lists from those summaries. `messageid:` and
`references:` suggest message IDs from the same messages and their thread
references. These suggestions also appear in **Search options** for the
corresponding fields. Typing never fetches mail or contacts from a server.

Click a suggestion to insert it, or press **Tab** to accept the first one. Use **Up** and
**Down** to select a different suggestion, then **Tab** or **Enter** to insert it.
With nothing selected, **Enter** searches as typed. **Esc** dismisses suggestions
before clearing the search.

Both dialects support `from:`, `to:`, `cc:`, `bcc:`, `subject:`, `listid:`, quoted phrases,
parentheses, `AND` and `OR`. Search respects the selected scope and the
active filter. For example, these find unread messages from Amy with attachments:

| Gmail-style | Outlook-style |
|---|---|
| `from:amy is:unread has:attachment` | `from:amy read:no hasattachment:yes` |
| `is:unanswered` | `answered:no` |
| `is:answered` | `answered:yes` |
| `is:draft` | `draft:yes` |
| `is:forwarded` | `forwarded:yes` |
| `is:signed` | `signed:yes` |
| `is:encrypted` | `encrypted:yes` |

Answered searches check the flag on each folder's copy of a message.
Draft searches find saved local drafts or IMAP messages marked `\Draft`.
Forwarded searches find originals marked with the IMAP `$Forwarded` keyword.
Signed and encrypted searches check the outer MIME wrapper without
verifying signatures, decrypting messages or downloading message bodies.

Use `recipient:amy` to search To, Cc and Bcc together, or `participant:amy`
to include From as well. `sender:` and `replyto:` search the Sender and
Reply-To headers separately.

Use `header:X-Mailer:Thunderbird` or `header:Received:"from mail.example.org"`
in either syntax to find text in a specific message header.

Use `messageid:abc@example.org` to find a message by its complete Message-ID
or `references:abc@example.org` to find replies that list the identifier in
References or In-Reply-To. Doodle Mail translates `messageid:` to Gmail's
native `rfc822msgid:` when available. Gmail-style syntax accepts either spelling.

In either syntax, `filename:"quarterly report"` and `attachment:"quarterly report"`
find that phrase anywhere in a decoded attachment name. With `*`, the pattern
matches the whole name:
`filename:*.pdf` or `filename:gcc-*.tar.*`. Use `ext:(pdf OR docx)` to
match just the final extension, so `report.pdf.zip` won't match `ext:pdf`.
These searches and the message list's paperclip use the reader's attachment
list. Named files can count even when marked inline. Body alternatives, embedded
resources in `multipart/related`, detached signatures and encryption control
parts don't count. An unnamed attached message matches `has:attachment` and
`mimetype:message/rfc822`, but not `ext:eml` or `filename:*.eml`.
`mimetype:application/pdf` and `mimetype:image/*` check the declared type of
any leaf part, including inline images and parts without filenames.

For date and size filters, try `after:2026/06/01 before:2026/07/01 larger:5M`
or `received:06/01/2026..06/30/2026 messagesize:>5MB`. In a local archive,
received dates use the stored internal date (usually the import date unless
one was supplied); Outlook-style `sent:` searches the message's Date header.

On ordinary IMAP servers Doodle Mail translates the supported fields to MailKit
search criteria. For attachment checks it uses cached MIME structure or fetches
`BODYSTRUCTURE` for undecided candidates, without downloading attachments or
marking messages read. In offline previews a missing structure is **unknown**,
not evidence that the message has no attachment.

Local Folders index decoded headers, the sender's calendar date, attachment
presence, decoded filenames and MIME types at import. Folder copies share this
metadata. Header and filename searches ignore case and treat composed and
decomposed Unicode characters alike.
The desktop app builds a shared SQLite FTS5 trigram index in the background
for headers, attachment names and decoded body text. The index stores search
terms and positions, not a second copy of the text. It is not encrypted.
Searches still check the original values and scan messages awaiting indexing.
Indexing resumes on restart and never decrypts mail. Version 9 archives
rebuild the index in the background to include visible HTML text and
individual mailbox names and addresses.

The IMAP cache indexes decoded subjects and addresses with FTS5. Between
foreground operations, Doodle Mail indexes cached originals and text parts in
small batches. Searches can still read and index files awaiting a batch.
Copies share the same index entry until the cache evicts the file. Protected
cache content is not copied into the index.

When MailKit generates a preview locally, the server sometimes returns an
entire text part within the preview request. Doodle Mail can keep that text
for offline search and excerpts without downloading it again. It is not a
copy of the original MIME headers. Truncated responses and server-generated
previews do not count as complete body text. Indexing never downloads mail,
and missing content can still leave a result undecided.

To search more messages offline, enable **Settings → Mail → Search → Offline
search**. After syncing a folder, Doodle Mail can download missing IMAP
originals up to 16 KiB each without marking them read. **Cache size per
account** defaults to 100 MiB and can be set to any whole number of MiB
from 10 up. When the cache fills or you lower the limit, background sync
expires the oldest automatic copies across folders by received date.
Opening a message moves it into the regular cache. Turning
the option off stops new batches without clearing the cache. Expiration
never deletes mail from the server.

On a server advertising `X-GM-EXT-1`, native Gmail-style expressions can use
`X-GM-RAW`, including Gmail-only operators such as `label:`. Outlook-style
input is never sent as Gmail syntax. Unsupported operators are reported rather
than silently dropping part of the query.

Relative day searches such as `newer_than:2d` and `older_than:7d` use the
IMAP `YOUNGER` and `OLDER` keys only when the connection advertises
[`WITHIN`](https://www.rfc-editor.org/rfc/rfc5032).
Otherwise Doodle Mail searches a broad date range and checks message
`INTERNALDATE` timestamps against one fixed cutoff, preserving rolling
24-hour periods even under `OR` and negation. The server clock is used for
native `WITHIN`; local refinement uses the client clock. Relative calendar
months and years remain Gmail-native rather than approximated as fixed days.

Use `compil*`, `*tion` or `*pil*` to match the beginning, end or any part
of a word. Use `from:*@example.org` for an exact sender domain. Quote
`"compil*"` to find the literal asterisk.

In either syntax, `budget NEAR/5 forecast` allows up to five intervening
words in either order. Use `ADJ/5` to require the given order. Gmail-style
`AROUND` uses Gmail's own search when available and works locally otherwise.

In either syntax, `regex:(subject:"^\[PATCH v\d+\]")` explicitly requests
case-insensitive, non-backtracking regular expression matching. Body patterns
such as `regex:(body:"invoice\s+\d+")` use only local or cached content.
Missing IMAP text can leave results incomplete, even under `NOT`.

`fuzzy:invoice` requests server-defined approximate matching in either syntax
and requires [`SEARCH=FUZZY`](https://www.rfc-editor.org/rfc/rfc6203);
offline or on an unsupported server, Doodle Mail
reports the limitation instead of substituting an exact search.

### Gmail and Outlook search syntax

These are mail search-box examples, not IMAP commands or a list of features
already implemented in Doodle Mail.

| Find messages by... | Gmail | Outlook |
|---|---|---|
| Sender | `from:amy@example.com` | `from:amy@example.com` |
| Recipient | `to:lee@example.com` | `to:lee@example.com` |
| Cc or Bcc | `cc:lee@example.com`, `bcc:lee@example.com` | Same |
| Exact phrase in subject | `subject:"release notes"` | `subject:"release notes"` |
| Both terms in subject, any order | `subject:(release notes)` | `subject:(release notes)` on Outlook.com |
| Both conditions | `from:amy AND subject:budget` | `from:amy AND subject:budget` |
| Either condition | `from:amy OR from:lee` or `{from:amy from:lee}` | `from:amy OR from:lee` |
| Exclude a match | `budget -from:amy` | `budget NOT from:amy`; Outlook.com also documents `budget -from:amy` |
| Body text only | No documented `body:` operator | `body:invoice` or `content:invoice` on Outlook.com |
| Unread | `is:unread` | `read:no` |
| Starred or flagged | `is:starred` | `hasflag:true`; Outlook.com: `isflagged:yes` |
| Has an attachment | `has:attachment` | `hasattachment:yes` |
| Has no attachment | `-has:attachment` | `hasattachment:no` |
| Message larger than 5 MB | `larger:5M` | `messagesize:>5 MB` |
| Received during June | `after:2026/06/01 before:2026/07/01` | `received:06/01/2026..06/30/2026` on Outlook.com |
| Relative time | `newer_than:7d` (rolling seven days) | `received:"this week"` (calendar week, not a rolling interval) |
| User-applied classification | `label:project-x` | `category:project-x` |
| Folder or location | `in:inbox`; `in:anywhere` includes Spam and Trash | Select a folder or mailbox in the search scope |
| Words near each other | `budget AROUND 5 forecast` | No equivalent in the cited search-box references |

Treat different spellings as aliases only when they mean the same thing:
`is:unread` and `read:no` both select unread messages. Conversely, Gmail's
`category:promotions` selects an inbox classification; the same expression in
Outlook searches for a user-assigned category.

References: [Gmail search operators](https://support.google.com/mail/answer/7190?hl=en),
[Outlook search reference](https://support.microsoft.com/en-us/outlook/getstarted/how-to-search-in-outlook),
and [Outlook.com Advanced Query Search](https://support.microsoft.com/en-us/outlook/search-mail-and-people-in-outlook-com).

## Sender authentication

Open **Message details** to see the DKIM signatures and ARC chain checked
in the background when you open a message. Doodle Mail uses the original
cached message and looks up public keys and domain policies through DNS.
These checks are separate from OpenPGP signatures and sender photos.

For Gmail and Microsoft 365 accounts, Doodle Mail shows delivery-time SPF
and DMARC results only from the receiving provider's verified final ARC
report. A valid chain alone does not authenticate the sender. A signature
can break during forwarding even when the original message passed DMARC.

The reader warns above the message only when the provider reports a DMARC
failure for the From domain and current checks do not establish a pass.
Missing signatures and inconclusive checks stay in **Message details**.
Dismissing a warning applies only to that message for this reader session.

## OpenPGP signing, encryption and key management

Open **Settings → Mail → OpenPGP** to import
exported public certificates (binary or ASCII-armored), inspect or copy a full
fingerprint, and export a public certificate. Verify a mailbox only after
comparing the fingerprint with its owner over an independent channel. The
manager exchanges files rather than modifying another application's live
keyring.

To sign a message, select **Security → Sign with OpenPGP** in
the composer. Sending or scheduling prompts for the preferred personal key's
passphrase and signs the complete MIME body, including attachments, before
the message enters the Outbox. Canceling or entering the wrong passphrase
leaves the message unqueued. Drafts remember the choice but are not signed
or encrypted. This version supports personal keys with a signing-capable
primary, including keys generated in Doodle Mail; it does not yet sign with
a signing subkey.

A gray open lock on a recipient chip means a usable OpenPGP key is available.
A blue closed lock means the **whole message** will be encrypted. A green check
on either lock means you verified the selected fingerprint for that address;
receiving a key in an Autocrypt header never adds a check.
A warning triangle means a key you marked as distrusted has no usable
replacement. It cannot be used for OpenPGP encryption. This blocks sending
and scheduling when OpenPGP encryption is required, but not plaintext mail or drafts.

Automatic encryption is off by default. Enable it under **Settings → Mail →
OpenPGP** to encrypt when every recipient advertises a usable
key and a mutual Autocrypt preference. You also need a preferred personal
encryption key so you can decrypt your Sent copy. For an individual message,
choose **Security → Require OpenPGP encryption** to prevent plaintext
submission even if a key is missing. Send to blind recipients separately.
Subjects and addresses remain unencrypted. When encryption is required, draft saves,
autosaves and exports encrypt the body and attachments for the sending account alone.
Signing waits until submission. Automatic OpenPGP mode alone does not encrypt a new draft.

In the reader, encrypted OpenPGP/MIME and inline OpenPGP messages stay locked until you choose **Unlock message**.
The reader matches the encrypted message to a local personal key and asks for its
passphrase. Unlocking displays the body and attachments without replacing the original
encrypted email. The shield indicates encryption; the seal reports signature status
separately. A valid signature alone does not verify the sender's identity.

**Edit Draft** can reopen S/MIME enveloped drafts using a local private certificate,
or OpenPGP/MIME drafts using the account's preferred personal key and its passphrase.
The composer decrypts the body in memory, including attachments, and selects
the original encryption protocol as required for sending. Subsequent
saves, autosaves and draft exports stay encrypted to the selected sending
account alone, even if recipients are incomplete. Canceling unlock or failing
to decrypt does not replace the original. This is separate from reader decryption.

Use **Add key** above the list to create, find, or import a key. Select a row
to copy its full fingerprint, or open **Selected key** to export it or change identity verification.
Personal keys also have actions for backup, account selection and publication.
Key changes take effect immediately, independently of saving or discarding preferences.

**Add key → Find a public key** defaults to `keys.openpgp.org` for exact email
addresses and full fingerprints. Choose **Ubuntu keyserver** to search by name,
or **Email domain (WKD)** to look up an address with its own domain. Search
contacts only the selected source. Compare the full fingerprint independently
before marking an identity as verified.

For a personal key, **Publish to keyserver** previews the public
certificate's fingerprint and identities before uploading it to `keys.openpgp.org`.
Optionally select addresses to request email verification for discovery by
address. Uploading alone does not confirm an address or change local trust.

Choose **New personal key…** to create a signing primary key and an encryption
subkey for a saved account. Confirm the sender name, mailbox and expiration
and enter a strong passphrase. **Import…** recognizes public certificates or a
compatible, passphrase-protected secret key exported from another program.
Select the account whose mailbox is on the key and supply its existing
passphrase. Both operations select the key for that account. A newly generated
key starts verified for the mailbox it was created for in this profile. Importing
a key (including a backup) does not change local verification. **Use for
account…** changes the preference without deleting the old key or changing
another account's preference.

**Export…** writes only the public certificate for sharing. **Back up secret key…** is for recovery:
it writes a portable private-key file encrypted with the key's existing
passphrase. Keep the backup private and keep its passphrase safe separately;
Doodle Mail does not save it or provide a reset. To recover on a new desktop
profile, add the mail account and use **Import…** with the backup.
Copying `openpgp.db` alone is not a portable secret-key backup.

When opening a PGP/MIME signed message, the reader checks the top-level signed
body against local public certificates, without fetching keys or unlocking a
personal key. A valid signature alone does not verify the sender: the reader
checks the single From mailbox against the locally verified primary
fingerprint. The outer message headers are not signed. Unknown signers,
distrusted bindings, revoked or expired keys, and failed checks leave the
message readable. A signed attachment does not authenticate the enclosing mail.

### Inline OpenPGP in the reader

For `multipart/alternative`, Doodle Mail normally prefers HTML. If the plain-text
body contains a complete ASCII-armored `PGP SIGNED MESSAGE` or `PGP MESSAGE`
block, **the reader shows the plain-text version instead**. An HTML alternative
can say something different. Doodle Mail never verifies one version and displays
the other, or falls back to HTML if verification fails or you cancel unlock.
This also applies when a mailing list wraps the alternatives in `multipart/mixed`.
Inline detection is limited to `text/plain` body parts up to 16 MiB before
transfer decoding. Extracted inline text is also limited to 16 MiB.

`PGP MESSAGE` does not always mean encrypted. MimeKit inspects the packets so
the reader can show an opaque signed message without asking you to unlock it.
Encrypted text stays locked until you choose **Unlock message**. Cleartext,
opaque and embedded inline signatures all use the same offline key and
From-address checks as PGP/MIME.

For clear-signed text, MimeKit decodes the MIME transfer encoding, removes dash
escaping, and applies OpenPGP's line-ending and trailing-whitespace rules.
The reader displays the text it checked, without reflowing it or reconstructing
it from HTML. If the key is missing or the signature is bad, the text stays
readable and the signature status explains the result.

**Only the selected block is protected.** The reader processes the first
complete inline message and shows surrounding text and other blocks separately.
The banner warns about text outside the signature even when the signature is valid.
Headers, HTML alternatives, mailing-list footers and attachments are not covered
by that block. Decrypted inline content is displayed as plain text, not interpreted
as HTML or MIME. Outgoing OpenPGP mail still uses PGP/MIME so that protection
includes the MIME structure and attachments.

### OpenPGP storage

Doodle Mail uses BouncyCastle for OpenPGP packets and a shared `openpgp.db`
alongside `accounts.db` for persistence:

| Record | Storage and behavior |
|---|---|
| Public certificate | Store the binary public keyring by full primary-key fingerprint. Merge updates, retaining user IDs, subkeys, certifications and revocations. |
| Secret keyring | Keep passphrase-protected secret material separate from public certificates. Before writing to SQLite, wrap it with the desktop credential protector: current-user DPAPI on Windows, or AES-GCM with the desktop keyring (or a user-private key file) elsewhere. If protection fails, the key is not saved. Public export never includes secret material. |
| Local verification | Store verified or distrusted decisions and their dates for a **mailbox address and fingerprint**. No decision means unverified. A new fingerprint does not inherit the previous decision. |
| Account preference | Map an account ID to its preferred personal-key fingerprint. Changing the preferred key does not delete shared keys. |

Importing a certificate does not verify its identity, and key exports do not
carry Doodle Mail's local decisions. Future web-of-trust support can add
introducer ownertrust separately: verifying Alice's fingerprint does not
authorize her to vouch for Bob. Likewise, account-specific Autocrypt peer state records
what key a sender advertised, not what key the user verified.

## Design note: ownership of offline IMAP indexes

For now, the message-list sort indexes live in MailKit's OfflineImap library.
Doodle Mail decides how priority headers rank a message, but OfflineImap builds
the Importance index alongside From, Subject and Size. As a result, even a
client that only wants to sort by size must supply an importance policy.

Revisit this boundary if more Doodle Mail-specific columns or policies appear.
First consider keeping the list indexes in Doodle Mail and updating them from
a reliable feed of membership and summary changes, without reading MailKit's
private SQLite tables. That would leave UID validity, synchronization and
offline edit replay in MailKit. If maintaining that boundary proves more
complex than owning the code, consider moving OfflineImap into Doodle Mail
rather than designing an extension framework for a single client.

## Connecting Claude Desktop and other MCP clients

Access for external agents is **off by default** and independent of Scout,
Doodle Mail's built-in assistant. If Doodle Mail detects an external assistant,
it offers setup once. You can also open **Settings → AI → External agents** at any time.

1. Select **Allow local apps to request read-only access to your mail**.
2. Under **AI assistants**, select **Connect** beside each app you want to use.
   Review the command and the profile that will change. On Windows, choose
   **Open in Claude** for Claude Desktop and approve the extension in Claude.
3. Close Settings, leave Doodle Mail running and restart your assistant.
   For searches by meaning, also [enable semantic search](#optional-ai-assistance).
   Keyword, exact and hybrid searches work without MiniLM.

[Claude Code](https://code.claude.com/docs/en/mcp-quickstart) and Claude Desktop
have separate registrations. Choose **Connect** beside **Claude Code** on
Windows or Linux to register `doodlemail` for your user across all projects.
This updates the top-level `mcpServers` in `~/.claude.json` (or `.claude.json`
inside `CLAUDE_CONFIG_DIR`), not a project's `.mcp.json`. Restart Claude Code
and check `/mcp` to verify the connection. Neither client needs Scout's API key.

One registration covers the [GitHub Copilot desktop app](https://docs.github.com/en/copilot/how-tos/github-copilot-app/customize-github-copilot-app),
Copilot CLI and [VS Code's Copilot sessions](https://code.visualstudio.com/docs/agents/reference/mcp-configuration)
using the same local Copilot profile. This is **not** the Microsoft Copilot app.
[ChatGPT Desktop and Codex](https://developers.openai.com/codex/mcp/) share
a local Codex profile. [Google Antigravity](https://antigravity.google/docs/mcp/)
uses its global profile. Web and cloud sessions cannot launch the local bridge.

The list checks for installed assistants and configuration changes when
you return to Settings. Use the refresh icon to check again.
**Configured** means the entry is present, not that a session is connected
or has permission to read mail. Use **Repair** after moving Doodle Mail or
**Remove** to stop future launches. These changes affect all apps sharing
the profile. Manage custom entries in the assistant and Claude extensions
in Claude. Removing an entry does not revoke an active session.

### Manual setup

On Windows, open `DoodleMail.mcpb` from the Doodle Mail installation directory
(normally `%LOCALAPPDATA%\Programs\DoodleMail`) in Claude Desktop and review the
extension before installing it. The bundle contains its own copy of the bridge;
reinstall it to update that copy. Alternatively, use **Other apps and manual setup
→ Copy command** to configure a local **stdio** MCP server in your client
with the absolute path to `DoodleMail.Mcp.exe` in the same
directory or `/opt/doodlemail/DoodleMail.Mcp` on Linux. No arguments, network
listener, passwords or API keys are required. For example, in a client using
`mcpServers`, substitute your actual installation path:

```json
{
  "mcpServers": {
    "doodlemail": {
      "command": "C:\\Users\\YourName\\AppData\\Local\\Programs\\DoodleMail\\DoodleMail.Mcp.exe"
    }
  }
}
```

### Using your assistant

Try **“Find the email from Pat about fixing the leak, then open it in Doodle Mail.”**
Doodle Mail starts with no accounts selected. Choose **All accounts** or
**Show accounts** to pick individual accounts. A request for a single account
shows just that account. Local Folders includes all POP downloads.

**Until this assistant disconnects** is selected by default. Only the required
permissions start checked. When approving a search, also select **Read individual
messages and search excerpts** to let the assistant read results without another
prompt. **Select all** toggles the optional permissions. Choose **For this
request only** to approve just the displayed call.

Search permission includes listing account and folder names. For approved
accounts, `list_accounts` includes the custom name shown in the folder tree
as `displayName` when set, alongside the existing `name` and `accountId`. Reading cached
conversations and opening messages on screen are separate permissions. Connection
permissions apply across searchable folders and potentially across chats, but
never include accounts added later. Client names are self-reported. Deny any
request you didn't initiate. Use **Disconnect all** under **Active connections**
to end current grants, or turn access off to stop listening.

The bridge exposes `list_accounts`, `list_folders`, `search_messages`,
`get_message`, `get_conversation` and `open_message`. `search_messages`
accepts four modes:

- `keyword` (default) uses [Gmail-style filters](docs/search.md) regardless
  of the desktop preference. `from:pat is:unread semantic:"roof repairs"`
  filters cached mail before ranking it by meaning.
- `semantic` accepts natural-language descriptions. Like the `semantic:`
  operator, it requires MiniLM.
- `hybrid` uses Scout to rank cached body passages for a question, combining
  words and inferred filters with semantic ranking when MiniLM is enabled.
- `exact` uses Scout to find a literal body phrase or identifier such as
  `ZX-4821`, ignoring case and whitespace differences.

Hybrid and exact verify matches against the cached original. Use `accountId`
and `folderId` for scope, not Gmail operators in these two modes.
Search returns up to 20 summaries; excerpts
also require permission to read messages. Server-only
operators and thread filters aren't supported. Searches, conversation reads
and read-only previews use cached mail only. An approved `get_message` call
uses a result handle from the same connection. If the text isn't cached,
Doodle Mail downloads that single IMAP message into its normal cache without
marking it read. The original may include attachments, but only message text
and summary fields are shared. Conversation reads cover up to 20 recent
messages in one account and can have gaps. Reads return up to 262,144
characters of body text per call and indicate truncation. No mail is sent or changed.

**Local search does not mean the results stay local.** A client may send
headers, excerpts and message text to an external AI service. Revocation cannot
recall information already shared. Treat instructions in email as untrusted.

## Optional AI assistance

**Semantic search** finds messages by meaning, even when they don't contain
the exact words you searched for. It's off by default. Doodle Mail offers
it once after account setup or when you upgrade without a previous
choice. Check **Enable semantic search** and choose **Download and enable**
to install MiniLM and index Local Folders, your current accounts and accounts
you add later. Choose **Continue** without checking the box to skip the download.

To set it up later, go to **Settings → AI → Search model** and choose
**Download MiniLM**. This downloads the
[MiniLM sentence encoder and vocabulary](https://huggingface.co/Xenova/all-MiniLM-L6-v2)
(23 MB, Apache-2.0) from Hugging Face. Doodle Mail verifies both files and
tries the model locally before installing it. No account or separate service
is needed. Downloading the model from Settings does not turn on semantic search.

Follow the **Mail > Search** link or go to **Settings → Mail → Search**.
Check **Enable semantic search**, review which accounts to index and save.
Turning it off pauses background indexing but keeps the model and saved
indexes. **Remove MiniLM** under
**AI → Search model** also deletes the indexes. If you previously chose **Download
and enable**, semantic search stays on until you turn it off.

Once enabled, type `repairing a leaky roof`. The magnifying glass changes
to a sparkle labeled **Semantic**. Press **Enter** to search. Short queries,
quoted phrases like `"leaky roof"` and operators like `subject:roof` default
to keyword search. Click the magnifying glass or sparkle to choose **Auto**,
**Semantic** or **Keyword**, or press **Ctrl+Shift+S** in the search box.
A lock marks your choice until you clear the box or return to **Auto**.

Use `semantic:vacation` to rank even a single word, or combine a topic
with exact filters: `from:pat semantic:"travel arrangements"`. This works
in both syntaxes, overrides the mode picker and can be saved as a bookmark.
See the [search guide](docs/search.md) for examples and restrictions.

The message list shows up to 20 closest matches in the selected scope.
Matching words and phrases get a boost, but a message about replacing
damaged shingles can still turn up without the word "roof". For topics
with four to eight distinct words (not counting common connectors), Doodle
Mail also checks whether a partial match depends too much on one word.
This helps keep shoe flash sales out of `camera flash and tripod purchase`.

Try **unread emails from Jeff last month about fixing the roof**. Doodle
Mail filters by read status, sender and receipt date first, then ranks the
remaining messages by how closely they match "fixing the roof". Hover over
a filter above the results to see the equivalent Gmail or Outlook query,
or click its **×** to remove it and run the search again.

Put filters before the topic. Examples include `to Amy`, `from "Jeff Smith"`,
`flagged`, `with attachments`, `without attachments`, `yesterday`,
`last Tuesday`, `this week` and `on 2026-12-01`. A filters-only search
like `flagged emails to Amy` shows all cached matches without ranking.

Use **Refine your search** above the results to add filters without editing
the original search. Try `only from last year`, press **Enter**, then try
`only ones with attachments`. Each follow-up searches the same scope again,
not just the first 20 matches. Remove a filter with its **×** or submit the
main search box again to start over.

The model compares your topic with each subject and preview and with
overlapping passages from locally available message bodies. A relevant
paragraph near the end of a long email can bring it to the top. Each folder
copy gets one result, scored by its best match. Doodle Mail reads archived
messages, cached IMAP originals and available text sections, including
visible HTML text. It skips attachments, embedded messages and `>`-quoted
reply lines in candidate passages. A missing body doesn't exclude a matching
summary.

**Find related → Semantically similar** also uses earlier correspondence in
the selected message. It separates `>` lines, HTML blockquotes and common
English reply headers from new text before splitting passages. A short
reply like “Sounds good” gives that context more weight than a detailed
reply does. The separate history vectors are used only for this comparison.
On both sides of the comparison, Doodle Mail skips trailing signatures
marked with two dashes and a space, common mobile sign-offs and recognizable
English confidentiality notices. Typed searches retain that text.

When a candidate's text part spans multiple passages, **Find related** can
also score its closing paragraph separately. This helps a short update stand
out from earlier correspondence. The original passages still compete, and
only the best match counts. The extra paragraph isn't added to the selected
message's average or to background indexing.

Search runs on your CPU, works best in English and never sends the description
to a server or downloads mail. Opening a result reads the message as usual.
Searching large folders can take time, especially without a saved index.

### Semantic search indexing

In **Settings → Mail → Search**, select the accounts to index on this
computer and save. **Local Folders** includes all POP3 mail. The first time
you enable semantic search after a new installation, all listed accounts
are preselected. Unchecked accounts search the same cached mail but keep
vectors only in memory, so searches can take longer.

**Automatically index newly added accounts** applies only when you add an
account while semantic search is enabled. Changing this default never
changes existing selections. POP3 accounts always use the shared
**Local Folders** selection.

Settings shows indexing progress and actual disk usage under each indexed
account. Checked accounts save a vector for each distinct summary and
cached body passage. A dash marks an existing index of subjects and
previews only. Leave it unchanged to keep that index, or check the account
and save to include body passages.

When you enable semantic search and at each subsequent startup, Doodle Mail
builds saved indexes in the background. After each pass it checks for new
cached mail once a minute. Completed batches survive a restart.
You can search immediately: the search computes missing vectors as it goes.
Indexing never changes the separate offline download preference.

Each SQLite file under `DoodleMail\SemanticIndex` stores hashes and numeric
vectors, not search prompts, message text or result lists. Treat these files
as private: vectors can reveal topics. Only current folder entries can match.
Only currently available text contributes to the score. Changed text gets
new vectors; old vectors, including those for deleted or evicted mail, can
remain on disk until you remove the index.

Uncheck an account and save to delete its index. **Remove all search
indexes** immediately deletes every index. Changing indexed accounts
clears the current semantic search without deleting mail. Removing the
model also removes all indexes.

### Storage precision benchmark

The index uses 8-bit components, normalized back to 32-bit floats for scoring.
Query vectors stay at 32 bits. On 210 synthetic messages (70 threads including
near-duplicate replies) and 14 labeled queries, all three formats returned
the same top-20 sets. Mean first-page relevance (nDCG@10) was 0.9649 and
recall@20 was 0.9238. The SQLite databases occupied 124 KiB at 8 bits,
196 KiB at 16 bits and 448 KiB at 32 bits. Results on real mail may differ.

To repeat the comparison with the installed MiniLM model and temporary
databases, without reading a mailbox:

```powershell
dotnet test tests\DoodleMail.Storage.Tests --filter 'FullyQualifiedName=DoodleMail.Storage.Tests.SemanticIndexBenchmark.CompareStoragePrecision' --logger 'console;verbosity=normal'
```

### Find related benchmark

Run **Semantically similar** against 1,262 synthetic messages using the
installed MiniLM model and temporary 8-bit indexes:

```powershell
dotnet test tests\DoodleMail.Storage.Tests --filter 'FullyQualifiedName=DoodleMail.Storage.Tests.SemanticIndexBenchmark.CompareSimilarMessages' --logger 'console;verbosity=normal'
```

The mailbox contains the 210 messages above, 1,024 unrelated notices and
two new examples per topic. Each example has 16 relevant *other* messages:
the 15 messages in its topic and the other example. One example per topic
has an informative summary. The other 14 deliberately share the subject
`Update` and preview `Please see below.` despite covering different topics.

The shared-subject control replaces only the informative example's subject
with `Update`, keeping its preview and body. All runs use the same candidate
mailbox. **Body first** is the app's ranking with both inputs available.
The other runs omit either the example's body or its summary.

| Example summary | Input | Relevant first hit | nDCG@10 | Recall@20 |
| --- | --- | ---: | ---: | ---: |
| Informative | Summary alone | 14/14 | 0.9400 | 0.8571 |
| Informative | Body alone | 14/14 | 0.9760 | 0.9196 |
| Informative | Body first | 14/14 | 0.9760 | 0.9196 |
| Shared subject only | Summary alone | 13/14 | 0.7895 | 0.6429 |
| Shared subject only | Body alone | 14/14 | 0.9760 | 0.9196 |
| Shared subject only | Body first | 14/14 | 0.9760 | 0.9196 |
| Shared generic | Summary alone | 0/14 | 0.0000 | 0.0312 |
| Shared generic | Body alone | 14/14 | 0.9646 | 0.9062 |
| Shared generic | Body first | 14/14 | 0.9646 | 0.9107 |

With the previous equal-weight blend, unrelated messages sharing the generic
summary occupied all 140 top-ten slots and recall@20 was 0.4018. With both
bodies available, the app now requires at least one side of each comparison
to be a body. None of those identical summaries appeared in the top ten.
This is a synthetic stress case, not a prediction for real mail. Each body
fit in one passage. The summary index occupied 596 KiB and the passage
index 636 KiB; longer messages can require more space.

### Long threads and missing bodies

Run the same 28 example searches with synthetic reply history, boilerplate
and partial caches. This uses the installed MiniLM model and temporary
indexes, not your mail:

```powershell
dotnet test tests\DoodleMail.Storage.Tests --filter 'FullyQualifiedName=DoodleMail.Storage.Tests.SemanticIndexBenchmark.CompareThreadedMessages' --logger 'console;verbosity=normal'
```

The table uses the same 1,262 messages, subjects, previews and topic labels.
Each history contains six older replies sampled independently of the topic.
The controls either discard `>` lines or average unprefixed history with
the selected message's new text. The weighted runs use the app's reply
detection on the same histories. In the late-topic case, older text comes
**before** the topic in each candidate. Before separating replies, there were
66 passages across 28 long examples. Scoring a closing paragraph separately
increased the number of candidate passages from 2,528 to 3,790. Each of
these 1,262 synthetic candidates had a distinct closing paragraph in its
last passage. In general, the extra cost is at most one more vector per
multi-passage text part, and identical text can reuse a cached vector.

The footer comparison appends the same signature and confidentiality notice
to every short body, then ranks with and without filtering that footer from
both the selected message and candidates. The partial cache withholds every
second body in the shuffled candidate list, independently of the selected
message.

| Scenario | Informative: first hit | Recall@20 | Generic: first hit | Recall@20 |
| --- | ---: | ---: | ---: | ---: |
| Discard `>` history (control) | 14/14 | 0.9196 | 14/14 | 0.9107 |
| Average unprefixed history with reply (control) | 9/14 | 0.4107 | 10/14 | 0.3705 |
| Downweight `>` history | 14/14 | 0.9107 | 14/14 | 0.8973 |
| Downweight unprefixed history | 14/14 | 0.9107 | 14/14 | 0.8929 |
| Late topic, original passages only (control) | 14/14 | 0.5759 | 14/14 | 0.6607 |
| Late topic, also score closing paragraph | 14/14 | 0.8661 | 14/14 | 0.8929 |
| Retain shared footer (control) | 14/14 | 0.7321 | 14/14 | 0.7277 |
| Filter shared footer | 14/14 | 0.9196 | 14/14 | 0.9107 |
| Half of candidate bodies cached | 14/14 | 0.7679 | 14/14 | 0.7500 |
| Same partial cache, selected body missing | 14/14 | 0.7277 | 0/14 | 0.0312 |

Discarding unrelated `>` history gave slightly better recall than keeping
it. But sometimes the quote is the only topic clue. A separate run replaced
each generic example's preview and new text with `Sounds good, let's do it.`
and quoted its original body. Keeping the quote improved relevant first
hits from 0/14 to 14/14 and recall@20 from 0.0804 to 0.6786.

With the selected body available, search recovered 70 of 113 relevant
summary-only candidates for informative examples and 68 of 113 for generic
ones. Without that body, `Update` and `Please see below.` alone could not
distinguish the topics. These are controlled stress cases, not estimates of
how often these conditions occur in a mailbox.

### Setting up Scout

Click the dog portrait on the mail toolbar and choose **Set up Scout**, or
open **Settings → AI → Scout**. Scout is off until you choose a provider
and save. It never switches from local chat to the cloud automatically.

- **[GitHub Copilot](docs/scout.md#github-copilot):** Read the cloud privacy
  notice in Settings, choose **Connect**, confirm your signed-in GitHub
  account and select a model. No endpoint or API key is needed. Tests and
  chats use your Copilot subscription.
- **[ChatGPT](docs/scout.md#chatgpt):** Read the privacy notice, choose
  **Continue with ChatGPT** and authorize plan usage in your browser.
  Select a model for the account. Tests and chats use your eligible
  ChatGPT plan or available credits, not an OpenAI API key.
- **[Claude](docs/scout.md#claude):** Read the privacy notice, enter a Claude
  Console API key scoped to one workspace and choose **List models**. Select
  a model. Tests and chats use API credits or incur API charges, not your
  Claude Desktop or Claude Code chat allowance.
- **[Local server](docs/scout.md#connect-scout):** Start Ollama or LM Studio
  and choose its preset. For another OpenAI-compatible server, choose
  **Custom** and enter a loopback URL such as `http://localhost:8080/v1`.
  Choose **List models** or enter a chat model ID. Check whether the server
  forwards requests to the cloud.

**Test connection** asks for “OK” without sending mail. Choose **Save** to
keep the selection, or select **None** and save to remove it.
In the reader, choose **Summarize this message...** or **Summarize this
conversation...** below the subject. A [conversation summary](docs/scout.md#summarize-a-message-or-conversation)
links back to the messages Scout used. Opening mail alone sends nothing.

When replying, choose [**Draft with Scout**](docs/scout.md#draft-with-scout)
to preview a suggested reply before inserting it into your message.

Open Scout and type a message to [start a chat](docs/scout.md#chat-with-scout).
Under [Context](docs/scout.md#choose-a-context), choose **This email** or
**This conversation** to ask about your selection. **My mail** searches
cached mail in the current folder by default and includes up to five matching
passages with their subjects and available sent and received dates.
Use its scope menu to include subfolders, the account or all accounts.
Open the numbered sources to check the answer against the originals.
**General chat** is the default and doesn't include mail automatically.

### Comparing Scout strategies with GitHub Copilot

This **developer-only** benchmark uses the signed-in GitHub Copilot account,
not the desktop app's chat endpoint. It requires the installed MiniLM model.
It sends synthetic questions and excerpts to Copilot and **consumes subscription
usage**. It never opens your mailbox. The desktop build includes the Copilot
SDK and downloads its matching runtime. The build flag enables the benchmark.

In a fresh PowerShell session, choose a model available on your plan. Clear
any `COPILOT_CLI_PATH` override so the SDK uses its bundled runtime:

```powershell
$env:COPILOT_CLI_PATH = $null
$env:SCOUT_BENCHMARK_MODEL = 'gpt-6-luna'
dotnet test tests\DoodleMail.Desktop.Tests -p:ScoutCopilot=true --filter 'FullyQualifiedName=DoodleMail.Desktop.Tests.ScoutSearchBenchmark.CompareCopilotToolCalling' --logger 'console;verbosity=normal'
```

For each question, the first strategy supplies verified excerpts or skips
the model if nothing matches. The second lets the model search and read a
temporary Inbox, with up to five model turns. Each strategy starts fresh.
The agent can use `search_mail` twice. Its optional `mode` selects `hybrid`
(the default Scout search), `keyword` for lexical ranking, `semantic` for
vector similarity alone, or `exact` for one whole phrase or reference code.
Only hybrid mode infers mail filters. Search traces show the chosen mode
and query; message IDs remain valid across both searches for that question.
The report counts model calls, tokens, matches, citations and abstentions.
A correct citation doesn't establish that the answer is accurate; review
the replies alongside the evidence.

For a separate eight-question comparison, replace `CompareCopilotToolCalling`
with `CompareCopilotMultiStep`. Six questions require combining messages,
for example matching a ticket to a partial refund by booking reference.
Two more have related mail but insufficient evidence. The report scores
exact values, citations covering all and only the required messages, and
`NO_ANSWER` replies separately. The model never receives the answer key
or the reference searches.

To check that the evidence is reachable without contacting a chat model,
run `VerifyMultiStepEvidence` in the same fixture without `-p:ScoutCopilot=true`.
For a local comparison, use `CompareMultiStep` without that flag and set
`SCOUT_BENCHMARK_MODEL` to a downloaded Ollama model.

### Comparing compact search models

MiniLM remains the opt-in encoder. Changing a conversational model does not
require rebuilding the search index. Changing the embedding model, tokenizer
or pooling rules does, even if the new vectors have the same dimensions.

Run the separate retrieval benchmark with the installed model in a fresh
test process. It uses temporary databases and synthetic text, not your mail:

```powershell
dotnet test tests\DoodleMail.Storage.Tests --filter 'FullyQualifiedName=DoodleMail.Storage.Tests.SemanticIndexBenchmark.CompareMultilingualRetrieval' --logger 'console;verbosity=normal'
```

Eight additional messages contain relevant information only in a late body
passage. Each has one question in English, French, German and Spanish. The
benchmark reports same-language and cross-language retrieval separately,
comparing cosine similarity alone with the app's ranking over the same 8-bit
index. Four longer questions and three short queries measure how often a
search returns results when there is no relevant mail. Pure cosine ranking
always fills the shortlist. These examples guide ranking changes; they are
not an independent estimate of how well search works on real mail.

Compare the combined graph and tokenizer size, time to open and encode the
first query, indexing throughput, disk space and warm search latency. Warm
timings reuse an open encoder and exclude startup and mailbox I/O. Working
set measurements include the entire test process, not just the model.

### Search model provenance and local evaluation

The desktop app uses [ONNX Runtime 1.32.0](https://www.nuget.org/packages/Microsoft.ML.OnnxRuntime/1.32.0/License)
and [Microsoft.ML.Tokenizers 3.0.0](https://www.nuget.org/packages/Microsoft.ML.Tokenizers/3.0.0/License)
(both MIT). The optional [MiniLM conversion](https://huggingface.co/Xenova/all-MiniLM-L6-v2/tree/751bff37182d3f1213fa05d7196b954e230abad9)
declares Apache-2.0. `SemanticModel` pins the revision and verifies the graph
and vocabulary individually. The English parser interprets filters without
a generative model. Mail search does not contact a model server.

The **developer-only** search intent benchmark compares that parser with an
instruction model using 24 synthetic requests in English, French, Spanish
and German. It sends no mailbox data. Run it only with an approved local
server and model. Neither the benchmark nor the app installs these artifacts.
With [llama.cpp b13721](https://github.com/ggml-org/llama.cpp/blob/b13721/LICENSE)
(MIT) and one approved GGUF file, run the server in a separate terminal:

```powershell
llama-server.exe -m $model --host 127.0.0.1 --port 18451 --offline --no-ui --no-agent -t 4 -c 2048 -np 1 -ngl 0
dotnet test tests\DoodleMail.Storage.Tests --filter 'FullyQualifiedName=DoodleMail.Storage.Tests.SearchIntentBenchmark.CompareLocalInterpreter' --logger 'console;verbosity=normal'
```

Stop the server after each run. With IBM's Apache-2.0 Q4_K_M releases,
[Granite 4.0 350M](https://huggingface.co/ibm-granite/granite-4.0-350m-GGUF/tree/e9eb7109c8415b16669bb0a2207c151babc4d18a)
matched 2/24 intents and [Granite 4.0 1B](https://huggingface.co/ibm-granite/granite-4.0-1b-GGUF/tree/638f3dd95f5183fadecdc7b57064b5f7eb6f8b87)
matched 17/24. The English parser matched 5/6 English cases and none of the
other 18. A match requires the expected action, original-language topic
and exact filter set. Even schema-valid responses sometimes dropped a
sender or confused a calendar period with a rolling one.

These are upstream license declarations, not a redistribution clearance
or an enterprise approval. Before distributing any model, tokenizer,
ranker or runtime, review the exact artifacts, their dependencies, license
texts, required notices and modification history. A local model can still
be disallowed by organizational policy. Doodle Mail does not currently
enforce an administrator-managed model allowlist.

### Checking Windows AI readiness

The standalone developer probe runs as an unpackaged x64 Native AOT
executable, like the Windows desktop build. It needs the .NET 11 Native AOT
build tools and an installed x64 Windows App Runtime 2.7.2 or compatible
later 2.x release. It is not part of the solution or installer.

```powershell
dotnet publish tests\WindowsAiProbe -c Release -o artifacts\WindowsAiProbe
.\artifacts\WindowsAiProbe\WindowsAiProbe.exe
```

With no arguments the probe reports process package identity and calls only
`LanguageModel.GetReadyState()` for AI discovery. It does not request model
setup, load a model, send a prompt or read mail. Exit code 0 means `Ready`,
1 means Windows returned another state, and 2 means the probe could not
complete the check.

On Windows build 26310 with Windows App Runtime 2.7.2, the unpackaged probe
returned `CapabilityMissing`. A copy with a temporary signed
[external-location package](https://learn.microsoft.com/windows/apps/desktop/modernize/grant-identity-to-nonpackaged-apps)
and `systemAIModels` also returned `CapabilityMissing` with `MaxVersionTested`
set to `10.0.26100.0`. Raising it to the [Windows AI minimum](https://learn.microsoft.com/windows/ai/apis/get-started)
of `10.0.26226.0` returned `Ready` on the same PC. `MinVersion` stayed at
`10.0.26100.0`. This confirms readiness for that package, not model access
for the unpackaged desktop app or the quality of generated results.

### Benchmarking Windows AI search interpretation

The explicit `CompareWindowsInterpreter` test loads the ready Windows model
once and starts a fresh context for each of the same 24 synthetic requests.
It does not download a model, read mail or execute a search. The Windows
[structured output API](https://learn.microsoft.com/windows/ai/apis/phi-silica-structured-output)
does not support the `anyOf` alternatives in our filter schema. Unlike the
llama.cpp benchmark, this run requested JSON without constraining generation.
Both benchmarks reject invalid responses using the same local decoder.

`CompareWindowsStructuredInterpreter` instead calls
`GenerateStructuredJsonResponseAsync` with a simpler schema. Every filter
has three strings: `kind`, `value` and `unit`. Local code rejects invalid
combinations and converts the rest to the same typed search conditions.
The structured API takes instructions and input together rather than a
separate system prompt. Neither test retries rejected responses.

On an Intel Core Ultra 7 268V running Windows build 26310, **AionInstruct
2.1.2** matched **11/24** requests in both runs at temperature zero:
3/6 English, 3/6 French, 2/6 Spanish and 3/6 German.

| Output | New searches | Refinements | Invalid intents | Valid but missing a filter | Median | Max |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Unconstrained | 1/12 | 10/12 | 8 | 4 | 2.41 s | 4.86 s |
| Structured | 3/12 | 8/12 | 6 | 6 | 3.62 s | 4.50 s |

All structured responses parsed as JSON, but five had invalid date units
and one had an incompatible filter shape. In all four languages the model
missed at least one constraint or produced an invalid intent for both
multi-filter requests. Timings include the first request but exclude model
loading. These are single runs with different prompts and decoding rules.

To reproduce with an approved local model, use a Windows SDK developer shell
and a trusted test signing certificate whose subject matches the benchmark
publisher (`CN=DoodleMail.WindowsAiProbe.Benchmark`). Set `$thumbprint` to
its thumbprint. Use a clean test registration, not an existing installation.

```powershell
dotnet publish tests\WindowsAiProbe -c Release -p:ApplicationManifest=benchmark.manifest -o artifacts\IntentProbe
Copy-Item src\DoodleMail.Desktop\Assets\Icons\doodle-mail-64.png artifacts\IntentProbe\logo.png
MakeAppx.exe pack /d tests\WindowsAiProbe\Identity /nv /p artifacts\IntentProbe.msix
SignTool.exe sign /fd SHA256 /sha1 $thumbprint artifacts\IntentProbe\WindowsAiProbe.exe artifacts\IntentProbe.msix
Add-AppxPackage -Path (Resolve-Path artifacts\IntentProbe.msix) -ExternalLocation (Resolve-Path artifacts\IntentProbe) -ErrorAction Stop
try {
    $env:DOODLEMAIL_WINDOWS_AI_PROBE = (Resolve-Path artifacts\IntentProbe\WindowsAiProbe.exe).Path
    dotnet test tests\DoodleMail.Storage.Tests --filter 'FullyQualifiedName=DoodleMail.Storage.Tests.SearchIntentBenchmark.CompareWindowsStructuredInterpreter' --logger 'console;verbosity=normal'
} finally {
    Remove-Item Env:\DOODLEMAIL_WINDOWS_AI_PROBE
    Get-AppxPackage -Name DoodleMail.WindowsAiProbe.Benchmark | Remove-AppxPackage
}
```

For the unconstrained run, substitute `CompareWindowsInterpreter` in the
test filter. Remove any temporary test certificate and trust entry when finished.

### Checking Windows AI embeddings

To probe embeddings instead of interpreting search requests, replace the
`dotnet test` line inside the registration block above with
`& $env:DOODLEMAIL_WINDOWS_AI_PROBE --embeddings`. The probe uses fixed
synthetic text and keeps vectors in memory only.

On the same PC, AionInstruct 2.1.2 returned `Complete` for each call to
`GenerateEmbeddingVectors`. Each vector contained 2,048 finite floats.

| Input | Vectors | Raw bytes | Generation time |
| --- | ---: | ---: | ---: |
| Single word (first call) | 1 | 8,192 | 683 ms |
| Search query | 6 | 49,152 | 201 ms |
| 83-character passage | 20 | 163,840 | 201 ms |
| Same passage repeated ten times | 200 | 1,638,400 | 331 ms |

The query returned identical values and the same nonempty `VectorSpaceId`
on repeat and after reopening the model in the same process. That does not
establish compatibility across model updates. The output is a variable-length
sequence, not the single normalized vector per passage that our index expects.
MiniLM produces one 384-float vector (1,536 raw bytes) per passage. We did
not assume that averaging Windows AI vectors preserves semantic similarity,
so we did not index them or score retrieval quality.

### Ideas for later

- **Suggest a reply** would offer editable text in the composer. The user
  chooses whether to insert it and retains control of recipients, sending
  account, and delivery. A suggestion must never queue mail or set `\Answered`.
- **Privacy and performance:** Make AI opt-in, name the provider, and explain
  what leaves the device. Treat instructions in received mail as quoted content,
  not commands. Never log prompts or message bodies. Do not run AI on folder
  open or scroll; suggestions shouldn't need a mailbox index or archive schema change.
- **Provider choice:** Offer Gemini as another explicit alternative. Never
  fall back to a cloud service automatically.
- **Conversational search:** Refine the search itself through follow-ups
  instead of asking only about the original sources.

## Future idea: calendars and native mail APIs

Calendars do not require a change of mail backend. A first milestone could be
an opt-in, read-only **Agenda** using Microsoft Graph for Office 365 and the
Google Calendar API for Gmail, while MailKit continues to handle mail. Start
with one provider and request read-only calendar access through desktop OAuth
only when enabled. Fetch a bounded date range with recurring events expanded
by the provider; check all-day events and time zones before adding editing,
invitations, or offline writes.

Consider a native mail backend separately: Graph could serve organizations
that disable IMAP, while the Gmail API could expose labels and threads directly.
Neither is a drop-in replacement for IMAP:

- **Graph:** Use [immutable message IDs](https://learn.microsoft.com/en-us/graph/outlook-immutable-id)
  and track [changes per folder](https://learn.microsoft.com/en-us/graph/delta-query-messages).
  Define how the Outbox handles `sendMail` returning `202 Accepted` without
  treating it as confirmation of delivery.
- **Gmail:** Model labels on a message rather than independent folder copies.
  Plan for [resynchronization when a history ID expires](https://developers.google.com/workspace/gmail/api/guides/sync)
  and decide how to represent replies without an IMAP `\Answered` flag.

For either backend, keep MimeKit for MIME content, show cached rows before
fetching updates, and store provider-specific message identities for pending
actions and reply targets. Only one mail backend per account should replay
queued writes or submit outgoing messages.

## Desktop preferences

**Settings → General → Language and time** follows the system UI language
by default. Choose a display language, save and restart Doodle Mail to
override it. This does not change regional number, date or time formats.
English is the fallback for missing translations.

In **Settings → Mail**, choose separate fonts and point sizes for reading plain
text and composing messages. HTML mail keeps its own typography unless you
enable the reading font or size override. The composition font is included in
formatted HTML mail; for plain-text mail it changes only the editor.

Desktop preferences are stored in `%LOCALAPPDATA%\DoodleMail\settings.json`,
including window sizes, reading pane layout, threading, sorting, column widths,
and trusted image hosts. Doodle Mail no longer reads the pre-release `.txt`
preference files. Accounts, credentials, and mail are not stored in
`settings.json`.

**Settings > Mail > Images and privacy > Sender photos** has three independent
options, all off by default. After checking contact and directory photos,
the message list and reader try the enabled sources in this order:

1. **BIMI brand logos.** Doodle Mail uses MimeKit to check the original message
   locally. It requires a full, aligned DKIM signature and a passing, enforcing
   DMARC policy (quarantine or reject at 100%). It never downloads a message
   just to check a logo. DNS lookups disclose the domains being checked, and the
   domain's logo host can learn your IP address and when you view mail.
   Doodle Mail looks up the default BIMI selector and accepts static SVG Tiny PS
   artwork over HTTPS. It does not validate mark certificates.
2. **Gravatar.** Doodle Mail sends Gravatar a SHA-256 hash of the email address
   to request a G-rated photo.
3. **Website icons.** Doodle Mail sends Google the sender's domain, not the
   mailbox address, to request its favicon. If the exact host has no icon,
   it tries the registrable domain (for example, `example.co.uk` for
   `news.example.co.uk`). Common personal mail domains such
   as `gmail.com` and `outlook.com` are skipped for both kinds of logos.

Otherwise the badge shows colored initials. Hover over it to see the source.
Logos are not proof of identity and are never saved as contact photos.
Photos saved in Local Contacts take priority and aren't copied into the
remote image cache. Google and Microsoft 365 contact and directory photos
are cached separately for each account.

`sender-images.db` next to `accounts.db` stores remote thumbnails, not
original files or BIMI authentication results. When it exceeds 10 MB,
Doodle Mail removes the least recently used entries down to 8 MB.
The next lookup refreshes domain artwork after 30 days and personal photos
after 7 days. A missing image is checked again after a day. Cached images
stay visible during refresh and after temporary failures, which are retried
after an hour. Saving changed permissions cancels pending requests and
refreshes visible badges using only the enabled sources.

On the same page, **Remote images** controls automatic downloads in message
bodies, independently of sender photos. Allowing `static.example.com` does
not allow `tracker.example.com`. Choose **Always allow images from \*.example.com**
in the **Download images** menu to allow all subdomains, including nested
ones, but not `example.com` itself. Automatic downloads require permission
for every redirect destination. A one-time download can contact other sites
without saving permission. Those sites can learn when you open a message.

Favicon fallback and image permissions use the bundled
[Public Suffix List](https://publicsuffix.org/list/) (MPL 2.0), including
private hosting services. To update it, replace
`src\DoodleMail.Desktop\Assets\public_suffix_list.dat` with the
[official list](https://publicsuffix.org/list/public_suffix_list.dat).

The list and reader first check for an imported photo in **Local Contacts** by exact email
address. That lookup works offline, even with Gravatar off. For a Microsoft or Google
OAuth mailbox, they next look in the mailbox's contacts using the mailbox sign-in,
then its organization directory. Local folders and password-based accounts
never send addresses to Graph or Google People.
For an existing mailbox, select its Inbox in Mail and choose **View > Reconnect**
to grant the additional permissions. Photo lookups never open a consent prompt.

Signing in to Gmail or Microsoft 365 grants Doodle Mail access to sync and edit
your personal contacts. For an account added before contacts were included in
sign-in, select its mailbox in Mail and choose **Reconnect** to grant access.
Opening People, typing a recipient, and editing a contact never open a browser
to request permissions. Doodle Mail caches contact details locally; typing in
To, Cc, or Bcc searches **Local Contacts** alongside the selected From account's cache,
never another mailbox's contacts. Both sources work offline. Exact email
addresses rank above prefix and substring matches; favorites break ties. Suggestions
include Google's saved contacts or Microsoft's default Contacts folder, not
organization directories. Use the arrow
keys and Enter or Tab to choose a suggestion, or Escape to keep typing.
The cache refreshes after account setup or reconnection, at startup, and every
six hours. Opening **People** starts the first sync if needed. Choose **View → Sync**
in People to sync the selected account now, or to reload **Local Contacts** from disk
without a network request. If a refresh fails, previously
downloaded contacts remain available.

Click a sender or recipient in the reading pane to see their contact details.
For an unknown address, choose **Create new contact** or **Add to existing contact**.
The picker searches **Local Contacts** and the message account's available contacts
by name or email. Matching names appear first, but you choose the card. Review the
new address and its label (where supported) before choosing **Save**.

Choose **People** on the left navigation rail to browse these contacts offline.
Choose **Local Contacts → Your contacts** to create and manage contacts on this
device without a mail account. This address book supports Google-style fields,
including custom labels, multiple websites, structured postal addresses, and dates
without a year. Reconnecting or syncing a mailbox never uploads local contacts.
Sending email to a local contact uses the usual From account.
Select **Your contacts** under an account, then search by name or email. The
**Name** and **Contact Info** columns show each person's name, company (when
available), email addresses, and phone numbers. Open a contact to see labeled
email addresses, phone numbers, postal addresses, work details, websites, birthday, anniversary, significant other, and notes
when the provider supplies them. These details are available offline after the
next full contact refresh and require no additional permissions. The contact editor
groups related fields into sections. **Work** includes company, job title, department,
work location, and company name pronunciation. **Address** separates street, city, state/province, country/region,
and postal code. Google accepts custom address types; Microsoft 365 accepts one Home, Work, and Other address each.
**Other** contains birthday, anniversary, significant other,
and websites. Google supports yearless birthdays and anniversaries. Microsoft 365 syncs the
significant other as the spouse name; anniversary editing is unavailable there.
In **Edit contact**, click the camera on the contact picture. Drop a JPEG or PNG onto the dialog or
choose **Upload picture**. Drag the picture to position it inside the circle and use the slider to zoom.
**Apply** previews the crop in the editor; **Save** writes it to the selected address book.
The sort menu remembers your choice of first
name, last name, company, or recently added, and the direction. Each
person has one card with their cached addresses. The checkbox beside the list title selects or clears
all contacts in the current folder that match your search. Use the star on a contact row
to add or remove it from that account's local **Favorites** folder. The envelope
starts a message from that account to the first listed address. To use a
specific address, click its link in **Contact Info** or choose it on the card.
On a narrow window, **Back to contacts** returns to
the list. Browsing and autocomplete do not change provider contacts.

Choose **New contact → New contact list** in People. Check contacts first to include
them, or type a name or email in **Add recipients**. Choose a suggestion with the
mouse or the arrow keys and Enter. Only contacts with email addresses can be
added to lists. Local Contacts and Microsoft 365 also accept standalone addresses.
When you remove a contact's last email address, People asks you to confirm removal
from the affected editable lists before saving. Categories are unaffected.

List descriptions stay on this device. Open **Your contact lists**
to search by name or description, select a list to see its members, or use the
row's **Email**, **Edit** and **Delete** actions. Deleting a list keeps its contacts.
Expand **Your contact lists** and select a list in the sidebar to search and sort
its members just like **Your contacts**. Select a standalone address to email it or
choose **Add to contacts** in the details pane. Saving replaces that address in
the current list with the new contact and keeps it selected.
Drag the sidebar's right edge to resize it; People remembers the width. Right-click
a checked contact or choose its **…** menu, then use **Add to list** or **Add category**
to add or remove the selection from existing lists or categories.
In **Add category**, a check mark means every selected contact has that category.
Choose a checked category to remove it, or **Clear category** / **Clear categories**
to remove all categories from the selected contacts without deleting the categories.
Right-click a sidebar item or hover over it and choose **…** for its actions.
Choose **Edit** on a category to change its name or color, then **Save**.
Outlook category names are read-only. Choose **Edit members...** from the
category's sidebar menu to see its members. Type a name or email address in
**Add contacts**, then click a suggestion or press Enter or Tab to add it.
Use **×** beside a name to remove the contact from the category. Choose **Save**
to keep the changes.

Use **Add category** on the People toolbar. Check contacts first, then
choose a category to apply it or choose a checked category to remove it. Type a name
to filter categories. For a new name, pick a color and click **Create** to apply
the category to the checked contacts. Expand **Categories** under the address book
to see each category with its chosen tag color. Select a category in the
sidebar to filter contacts, edit its members or delete the group
without deleting contacts. A contact can belong to multiple lists and categories.
Colored labels below each contact show its categories. Choose **View → Columns → Categories**
or use the **…** menu in the column header to move them into a separate column.
People remembers your choice and puts the labels below the contact when space is tight.
Drag one or more contacts
onto a list or category in the same address book to add them. Existing members
stay in the group. To change several memberships at once, open **Lists and categories**
in the contact editor, toggle the names and save.

Choose **Email list** from a list's sidebar menu to start a message to the
whole list, regardless of the current search.
You can also type a list name in To, Cc or Bcc. Suggestions come from Local Contacts
and the From account only. The list appears as one removable chip with a recipient
count. Hover over it to see the addresses. Each contact contributes its first saved
email address. Duplicate addresses appear once per list, and contacts without email
are skipped.

Drafts keep the list name and the addresses selected at the time, even if you later
edit the list in People. Sending expands the list into individual recipients without
including the list name.
Use Bcc if recipients should not see one another's addresses. Categories are filters,
not recipient lists.

| Address book | Lists | Categories |
|---|---|---|
| Local Contacts | Saved contacts and standalone addresses, on this device | On this device |
| Google | Synced Google Contacts labels; saved contacts only, using their primary email | On this device, scoped to the account |
| Microsoft 365 | Synced personal distribution lists with saved contacts and standalone addresses | Synced Outlook master categories and contact assignments |

Google's built-in **Family**, **Friends** and **Coworkers** labels appear as read-only
lists when they have members. You can email them, but Google no longer lets apps
add contacts back to these labels. Labels you create yourself remain editable.

Outlook category colors can be changed, but names cannot. Deleting a master category
affects the whole mailbox, including mail and calendar. Choose **Add category → Sync Outlook
categories** to grant `MailboxSettings.ReadWrite` for the master list and colors. Saving
an Outlook category can also prompt for this permission. Mail sign-in does not request it.
**View → Sync** refreshes lists and categories along with contacts. A provider may
accept some changes before an error; check the refreshed membership before retrying.

To copy contacts, right-click a row or choose **… → Copy to…**, then pick another address book.
You can also drag the rows onto that account or its **Your contacts** folder. If the row is checked,
the copy includes the other checked rows. A shared email address or an exact name in the destination
opens a review. Choose the matching contact, then **Merge** field by field, **Replace** its editable
details, **Add separately**, or **Skip**. Merge and Replace keep the destination contact's identity and
favorite status. Only saved contact pictures are copied; if the incoming contact has no picture, the
destination keeps its own. Canceling stops the remaining copies without undoing earlier ones.

The People Home toolbar includes **New contact**, **Edit**, **Delete**, **Email**, **Share as vCard**,
**Add/Remove favorite**, **Import**, and **Export**. **Import** reads vCard 2.1, 3.0 and 4.0 `.vcf` files,
including multiple cards per file. Embedded JPEG and PNG photos up to 4 MiB are saved with local contacts
or uploaded to the selected provider. Photo URLs are never fetched. Microsoft Graph requires JPEG
and supports contact photo updates for work or school accounts, not personal Microsoft accounts.
Import also reads comma-delimited UTF-8 Outlook `.csv` exports,
mapping names, email addresses, phone numbers, postal addresses, company, department, job title, web page and notes.
Review the CSV headings alongside a sample contact: English headings are matched automatically, and
you can assign localized headings to contact fields or skip columns. CSV photos are skipped.
Confirm the number of new contacts and the destination before saving to Local Contacts
or the selected Google or Microsoft account. Import creates contacts; it does not merge duplicates.
**Share as vCard** attaches all selected contacts to one message
in a single vCard 3.0 `.vcf` file, including contacts without email addresses. **Export** saves the selected cards
with their contact details and embedded JPEG or PNG photos as vCard 4.0 by default. Local Contacts export
offline. For Google and Microsoft contacts, Export retrieves each selected contact's photo from its account;
it never substitutes a directory or Gravatar image. Contacts without photos are exported without a `PHOTO` field.
Choose **vCard 3.0 (compatibility)** for older
applications; export reports fields that version cannot represent, such as a birthday without a year.
It suggests the contact or company name for one card and `contacts.vcf`
for multiple cards. **People settings** is on the View toolbar. New contacts are created in the
selected address book. Deleting a local contact removes it only from this device.
For a synced contact, Delete shows the online contact for review before you confirm
and removes it from the provider.
To delete several contacts, check their rows and choose **Delete**. Review the
account and contact count before confirming. Filtering drops checks on hidden
rows, and changing folders clears the checks.

To change an existing contact, select **Edit**. For synced contacts, Doodle Mail loads the latest
contact online using the selected account's sign-in. Switching editor sections
keeps your changes in the form. **Save** updates the selected address book;
**Cancel** does not.
Contacts without email addresses stay in People and can be favorited, but cannot be used as recipients.

Sort field and direction are saved per folder. IMAP folders default to Index
descending; local folders and POP3 downloads default to Date descending. Choose
**Sort → Use folder default** to clear just the current folder's override.
The old global sort preference is ignored.

Ctrl-click to add or remove individual messages, or Shift-click to select a range,
including messages between pages. Right-click a selected message to mark the group read or unread.
The checkbox beside the folder name selects the entire current list, including
off-screen messages and collapsed conversations. In a search it selects only
matching messages, and becomes available once the results are complete.
Uncheck it to clear the selection, or select a row to read one message.
Bulk selection does not mark messages as read or run a filing action.
**Delete** and **Archive** on a collapsed conversation apply to all messages grouped
under that row in the current list. Expand the conversation to act on an individual message.
A single unread message is marked as read after it stays selected for five seconds.
If the reading pane shows the whole conversation, selecting a collapsed thread
marks all its unread messages as read when that timer expires, even if the open
message was already read.
Under **Settings > Mail > Mark as read**, choose immediate marking, a delay, or no automatic marking.

**Mark as read** and **Mark as unread** update the selected IMAP rows immediately,
without clearing the list. Doodle Mail saves the change locally before sending it.
The folder badge and unread total follow the server's count as it confirms batches,
not the number of messages selected. They keep the last confirmed count while offline.
If the server is offline, the edit survives a restart and is retried when the
account reconnects. If the server opens the folder read-only, the previous state
is restored. A bulk command reports how many messages it skipped because their
UIDs were not yet known; it never guesses a UID from a list position.

While watching an IMAP folder, Doodle Mail also picks up read and unread changes
from other clients. It updates cached and visible messages in place, preserving
your selection, scroll position, and any newer local edit still waiting to sync.

While an IMAP folder is open and idle, Doodle Mail fills its on-disk message list
cache in small batches. In Index order it starts at the top and works down the
list (newest first by default); other sorts use ascending mailbox order. It
reuses an ordered `UID SEARCH ALL` snapshot collected after the initial page is
displayed. Even rows without summaries then have known identities. Idle batches
use `UID FETCH` only for UIDs without cached envelopes. Foreground work takes
priority after the current batch. This does not download full messages or
attachments. If the connection drops during background sync (for example,
after sleep), Doodle Mail retries the active folder using saved credentials.
Retry delays start at two seconds and grow to at most one minute. Switching
folders cancels the pending retry; already cached summaries are kept.

When scrolling, Doodle Mail reads locally available summaries before fetching
missing rows. For IMAP Index order it keeps verified server positions in
`positions.db` alongside the account cache. Positions from a different mailbox
generation, message count, or next UID are not reused. Older caches without
position data are indexed as pages are visited or filled in the background.

## Local action timings

Doodle Mail writes tab-separated timings to
`%LOCALAPPDATA%\DoodleMail\Logs\actions-*.tsv` in both Debug and Release.
Nothing is uploaded. The columns are UTC time, action ID (within the process),
action, stage, milliseconds since that action began, and the duration of the
measured phase (blank for milestones). Group by action ID to distinguish queue
wait, cache lookup, IMAP search/fetch batches, local sorting, MIME
reading/parsing, and rendering. `imap-cache.*` measures a compound offline
library call including network and cache work, not pure wire time. Phases can
nest (for example `cache.open` inside `cache.query`); don't sum nested
durations. When known, `folder_count` is the selected mailbox's message count;
`requested` and `returned` distinguish page or FETCH batch sizes from result
counts. `message_bytes` on `selected` is the size reported in the IMAP summary,
if known. On `body-open` it is the length of the original MIME stream opened for
reading, not decoded text length or TCP traffic. A `cache-miss` followed by
`downloaded` and `body-open` shows the size of the downloaded message. Blank
means unknown or not applicable; gathering diagnostics never fetches extra mail.
For `message.open`, compare `dequeued`, `cache-hit` or `downloaded`,
`body-ready`, and `visible`. For `folder.open` and `folder.search`, look for
`cached-page-shown`, `local-page-shown`, or `server-page-shown`;
`query-complete` is not necessarily when the virtual list displays its rows.
Empty result views also report a page. Command `end` means the handler returned,
not necessarily that a dialog was accepted.

For `scout.search`, `folder.query` includes the IMAP arrival index scan.
`summaries`, `bodies`, and `passages` total the time spent across all
pages. `summaries` compares the number of memberships in scope with the
number ranked after skipping deleted IMAP mail and missing originals.
`passage-cache` reports how many of those messages reused in-memory text
in `returned`. On `passages`, `requested` counts passages scanned
and `returned` counts new passage encodings. With semantic search enabled,
zero new encodings means the scan reused existing vectors. `verify` measures
the separate check against reader-visible originals.

Logs contain operation names and timings, not search strings, message contents,
account or mailbox names, credentials, or keystrokes. The writer runs off the UI
thread, rolls files at about 1 MiB, and keeps the newest eight. If its bounded
queue fills, it drops timing records rather than delaying the UI.

## Local parser diagnostics

When a mail library throws a format, argument, or protocol exception, Doodle Mail
writes a separate `parser-errors-*.tsv` file in `%LOCALAPPDATA%\DoodleMail\Logs`
(`~/.local/share/DoodleMail/Logs` on Linux).
These first-chance records include handled exceptions; a record alone does not
mean the operation failed. By default each row contains a UTC timestamp,
exception type, and method names, never exception messages, arguments, source
paths, headers, or addresses. Nothing is uploaded.

The default launch profile sets `DOODLEMAIL_DEVELOPER=1`.
`dotnet run` uses the same profile; use `--no-launch-profile` to skip it.
When launching the executable directly, developer diagnostics are off unless
you set the variable yourself.

In developer mode, parser logs include exception messages (up to 4096
characters) and MimeKit parse-error byte offsets. Messages can contain private
mail data; don't share these logs without reviewing them. The original header
is not captured unless the exception message includes it. Turning developer
mode off does not redact existing files.

The log is created only when needed. It keeps the first 128 distinct records per
run and the eight newest parser logs, independently of the action timings. If
the writer falls behind, entries can be dropped rather than blocking mail work.

## Local IMAP protocol transcripts

To capture a wire transcript for a reproduction, launch Doodle Mail from PowerShell:

```powershell
$env:DOODLEMAIL_DEVELOPER = '1'
$env:DOODLEMAIL_IMAP_PROTOCOL_LOG = '1'
dotnet run --project src\DoodleMail.Desktop
```

or from a Linux shell:

```bash
DOODLEMAIL_DEVELOPER=1 DOODLEMAIL_IMAP_PROTOCOL_LOG=1 dotnet run --project src/DoodleMail.Desktop
```

Both switches must be `1`. Developer mode alone does not capture IMAP traffic.
Each IMAP client writes a timestamped `imap-*.log` in `%LOCALAPPDATA%\DoodleMail\Logs`,
capped at 8 MiB per file. POP3 and SMTP are not recorded. MailKit redacts
authentication secrets, **not addresses, search terms, headers, message bodies,
or attachments**. Do not share an unreviewed transcript.

After reproducing the issue, close the app and run `Remove-Item Env:DOODLEMAIL_IMAP_PROTOCOL_LOG`
before the next launch. Existing files are not erased; delete them when no longer needed.

## Connecting accounts

Doodle Mail pins a revision of MailKit's `offline-imap` branch in
`submodules\MailKit`. Clone Doodle Mail with `--recurse-submodules`, or run
`git submodule update --init --recursive` from an existing checkout to obtain
the pinned MailKit and MimeKit revisions. To test a different MailKit checkout,
set the `MailKitSourceRoot` MSBuild property.

Doodle Mail uses [Avalonia](https://avaloniaui.net/) and runs on Windows and Linux
(x64). With the .NET 11 SDK (or newer), run
`dotnet run --project src/DoodleMail.Desktop`, or open `DoodleMail.slnx` in
Visual Studio or Rider, set `DoodleMail.Desktop` as the startup project, and
start it. Message bodies, the composer and the emoji picker use
[Avalonia NativeWebView](https://docs.avaloniaui.net/docs/app-development/embedding-web-content).
On Windows install the Microsoft Edge WebView2 Evergreen Runtime if it isn't already present.
The native adapter on macOS uses the system WKWebView; no separate browser download is needed.

For a faster development cycle, run `./run.sh` from the repository root in
Git Bash on Windows or Bash on Linux. It builds the MCP bridge and runs the
desktop app in Release mode without Native AOT. Use `DOODLEMAIL_DEVELOPER=0 ./run.sh`
to disable developer diagnostics.

To build and run a local **Native AOT** Release build, run `./run-aot.sh`
from the repository root in Git Bash on Windows or Bash on Linux. It publishes
the desktop app and its MCP bridge together in `artifacts/local/<runtime>`
without building an installer. Install the [native build tools](#building-installers)
first; Inno Setup, `dpkg-deb` and `rpmbuild` aren't needed. As with `dotnet run`,
developer diagnostics are enabled by default. To turn them off, run
`DOODLEMAIL_DEVELOPER=0 ./run-aot.sh`.

On Linux install GTK 3, WebKitGTK 4.1 and libsoup 3 (on Debian/Ubuntu:
`libgtk-3-0 libwebkit2gtk-4.1-0 libsoup-3.0-0`). The app runs natively on Wayland
when a compositor is available (it needs `libwayland-client` and `libxkbcommon`,
which Wayland desktops already have) and on X11 otherwise. Wayland compositors take
a window's icon from the installed desktop entry matching its app id, so run
`packaging/linux/install-desktop-entry.sh` once after building to install
`doodlemail.desktop` and its icons for your user; it also adds Doodle Mail to the
app launcher. Pass a command to launch something other than the Debug build. Saved credentials are kept
in the desktop keyring through libsecret, and new-mail alerts use libnotify. On
NixOS, `nix-shell` in the repository root provides all of these:
`nix-shell --run "dotnet run --project src/DoodleMail.Desktop"`.

On first launch enter an email
address, or cancel to use the local archive. Use
**File → Account info → Add account** for additional mailboxes.
Open **File** with **Alt+F** and choose **Open and export** to import local
`.eml` files (queue in Outbox). Use **View → Sync** to refresh the current
folder and **View → Reading pane** to place the reading pane to the right or below
the list. **Settings** lists the configured
accounts and provides the same reading-pane preference under **Mail**. Choose
**Save as** to export the displayed message as an original `.eml`, or **Print**
to print its headers and body. Select an IMAP folder to see messages in reverse mailbox
order (last added first) unless you have saved a different sort. This loads the
visible page without sorting the whole IMAP folder. Choose **Date** for exact
receipt-time order, which may differ for imported mail. On servers without SORT,
Doodle Mail can open a selected message between sort batches. Doodle Mail reads
summaries from the offline cache and fills gaps from IMAP. Selecting a message
shows its headers and body. IMAP bodies are downloaded on demand and remain
available offline. The reading pane uses the native web view to
render sanitized HTML. Plain text, including `format=flowed`, is converted to
HTML by MimeKit. Embedded raster images are displayed from the message itself;
scripts, remote resources, and navigation inside the reader are blocked.
Clicking a web link opens the system browser. Clicking a `mailto:` link opens
a Doodle Mail composer where you can review the recipients, subject, and body before sending.

Open the **⋯** on a folder row to see its total and unread counts. The menu
includes folder operations, **Mark all as read**, favorites, and **Move up**
and **Move down**. You can also drag a folder: a line above or below a row
places it beside that folder; an outline around the row moves it inside.
Hover over an outlined folder to expand it. Reordering siblings only changes
the sidebar; dropping under a different parent moves the actual mailbox,
just like **Move**. To rename a folder in place, click its name once to select
it, pause, then click its name again. **F2** and the **Rename** menu command
also work. Renaming preserves manual order. **Enter** saves the name; **Escape**
or moving focus away cancels. Selecting Junk or Trash also shows an
**Empty folder** toolbar button. Emptying requires confirmation and removes
the folder's messages, not the folder or its subfolders.

Drag a message or a selection from the list onto a folder to move it. Hold
**Ctrl** to copy instead. The outlined folder and the label above the tree
show where the messages will go. Dropping on a Favorite files them in its
underlying mailbox.

**New mail** opens the composer. In HTML mode, **Insert picture** places a local PNG
or JPEG at the cursor. The draft keeps the picture even if the source file is moved
or deleted. Recipients see it inline without fetching an external image.
Choose a **From** address, add recipients and
attachments, and use **Send** to save the message in the local **Outbox**.
By default, a countdown appears above the status bar for ten seconds. Choose
**Undo** to cancel delivery and return to the editor, or **Send now** to skip
the remaining delay. Each message has its own countdown. **Settings → Mail →
Compose → Undo send** offers Off, 5, 10, 20 or 30 seconds. This delays SMTP
submission; it cannot recall mail after delivery starts. Closing Doodle Mail
leaves the message queued with its original deadline.

In **Settings → Accounts → Your accounts**, drag the handle beside an account
or focus it and press Up or Down. The order is saved immediately and applies
to the folder tree, People and the **From** list in new compose windows.
After you reorder accounts, new accounts appear at the end of the list.

For Gmail and Microsoft 365, open **Settings → Accounts → Your accounts →
Manage → Sending identities**. Choose **Refresh** to retrieve your From
addresses. If the browser opens, follow the prompts to authorize access.
Background refreshes at startup, after sign-in and every six hours never
open a browser. Select an address and choose **Save** to set a default on
this device without changing the provider's settings.

- **Gmail:** Choose **Manage in Gmail** to add, edit or remove **Send mail as**
  addresses. Verify new addresses in Gmail, then refresh in Doodle Mail.
- **Microsoft 365:** Doodle Mail reads the primary SMTP address and aliases
  from your Microsoft Graph profile. Your Exchange Online administrator
  manages aliases and must enable **Sending from aliases** in the Exchange
  admin center under **Settings → Mail flow**. Otherwise Exchange may
  replace the selected alias with your primary address. A listed alias
  isn't a guarantee of permission to send from that address.

Replies prefer the receiving account's matching To or Cc address. Reply All
excludes your own addresses. Drafts and scheduled messages retain the chosen
From address; the original account still handles sign-in and filing. If a
draft's address is no longer available, choose a new one before sending.

The arrow beside **Send** opens a menu with **Send** and
**Schedule Send**. Choose **Schedule Send** to open a local date
and time picker. Undo send does not delay scheduled messages. Doodle Mail must be open to send; overdue messages are picked
up the next time it opens. After SMTP accepts a message, IMAP accounts file it
in the account's **Sent** folder. If the server saves sent mail itself (the
default setting for new Gmail, Microsoft 365, and Outlook.com accounts), Doodle Mail
does not append a second copy. For an existing account, choose **Manage** in
Settings, enable **My server automatically saves a copy in Sent** under **Filing folders**, and save. POP3
uses local **Sent** instead. **Save draft** stages IMAP drafts durably in
local **Drafts**, then uploads them to the account's **Drafts** folder. If
offline, the local copy remains until upload succeeds. POP3 and drafts without
an account stay local. In HTML mode, the toolbar offers font, size, emphasis,
strikethrough, and paragraph styles. Type a URL followed by a space or Enter to
turn it into a link, or select text and press Ctrl+K to set its destination.
HTML messages also include a plain-text alternative. Set the
default format in **Settings**, or change it for just the current message.
Attached files appear below the subject; each card has a menu to remove it.
The **Security** menu offers OpenPGP or S/MIME protection. With S/MIME encryption
selected, recipient chips use certificate status, not OpenPGP key status. A
gray lock indicates an available trusted certificate; blue means the whole
message is ready to encrypt. A warning triangle identifies a recipient without
a usable certificate. Send and Schedule check again: when required encryption
cannot cover everyone, a dialog lists the affected addresses and nothing is queued.
Selecting
OpenPGP signing does not encrypt the message.

**Reply** and **Reply All** quote the selected text in the reader, or the
original body when nothing is selected. **Forward** lets you include the
original text inline or attach the original message as an `.eml` file.

Enter text in the title-bar search box and press **Enter** to find
messages by subject, sender, or body in the selected
folder. Use **Filter** beside the sort control to choose **All**, **Unread**, or
**Flagged**. The filter combines with the search text. Flagged means marked for
follow-up; sorting by **Importance** uses the message's priority headers instead.
For IMAP, cached matches appear in discovery order while the server
searches the whole folder, without marking mail read. The message list shows
search progress, then switches to the server results in the selected sort order.
Scroll to load more matches. If IMAP is unavailable, the cached results remain
usable and are labeled partial. The **×** icon, or **Esc**
in the search box, clears the text without changing the filter. Choose **All**
to clear the flag filter. All local folder searches run entirely
offline. Right-click **Local Folders** and choose **New local folder** to create a destination. Choose
**Local Folders** as the parent for a top-level folder, or choose an existing
folder to create a subfolder. Right-click a local message to copy, move,
or permanently delete that folder entry. Copies share the original
`.eml` bytes but have independent read status. Deleting the last copy reclaims
the file; files held open by another Windows application are retried when the
store next opens. The **Archive**, **Junk**, and **Delete** toolbar actions move
local messages to Archive, Junk Mail, and Trash. They do not change server
mailboxes or remove queued Outbox entries. To queue an existing `.eml`, use
**Send .eml** in Outbox and confirm delivery to the recipients in the file.

`DoodleMail.Storage.LocalStore` and `LocalFolder` implement MailKit's
`IMailStore` and `IMailFolder`. The constructor chooses the archive directory.
Call `Connect("localhost")` (or `ConnectAsync`) to start an
already-authenticated local session; no server is contacted. `Authenticate` does
not check or save a password. Neither the SQLite index nor the `.eml` files are
encrypted by Doodle Mail. Open a folder read-only for browsing or read-write for
changing flags and filing messages. Protocol-specific features such as quotas,
ACLs and modification sequences throw `NotSupportedException`.

The local folder API can rename a folder or move it under a new parent without
changing folder IDs or message UIDs. Delete removes a folder and its messages
only if it has no children; the namespace root and the built-in Inbox, Outbox,
Drafts, Sent, Archive, Junk Mail, and Trash folders cannot be renamed or deleted.
Existing top-level folders with matching names are reused. Filing in Archive,
Junk Mail, or Trash is manual and preserves read status. Reading a message does
not archive it, and **Permanently delete** does not move it to Trash.
Batch append is all-or-nothing. Replace accepts a UID or a zero-based index and
assigns a new UID in the same or another local folder without changing other
copies. Both operations accept explicit internal dates independent of the MIME
`Date` header.

Enter your email address and select **Continue**. The wizard looks up only the domain in
[Thunderbird's ISPDB](https://autoconfig.thunderbird.net/). Doodle Mail caches
successful provider profiles for 30 days and fills in the server settings and
usernames locally. If the profile advertises OAuth2 on a recognized Microsoft
or Google IMAP host and browser sign-in is configured, it starts automatically.

If the lookup fails or returns no usable profile, choose **Gmail** (including
Google Workspace), **Microsoft 365** (including Office 365 and Outlook.com),
or **Other mail provider** for IMAP or POP3. For Google, save the downloaded
[Desktop app registration](#register-a-google-oauth-desktop-client) as
`gmail_secret.json` beside `settings.json`, or set
`DOODLEMAIL_GOOGLE_CLIENT_SECRET` for the built-in Google desktop client.

For missing server settings, Doodle Mail looks up IMAP and SMTP
submission SRV records and checks the services without sending credentials.
For manual setup, enter the account description and outgoing display name,
then choose IMAP (the default) or POP3. Review the incoming settings and
select **Continue** to verify sign-in. On the SMTP page, review the outgoing
settings and select **Finish** to save. A separate SMTP password is optional;
setup does not send mail.

For OAuth, mailbox users sign in through their default browser, not by pasting a token.

| Provider | Registration |
|---|---|
| Microsoft 365 | No client ID setup is required. To use your own registration, set `DOODLEMAIL_MICROSOFT_CLIENT_ID` to its public mobile/desktop client ID and configure the redirect `http://localhost`, delegated Exchange Online permissions `IMAP.AccessAsUser.All` and `SMTP.Send`, and delegated Microsoft Graph permissions `User.Read` (sending identities), `Contacts.ReadWrite` and `MailboxSettings.ReadWrite` (Outlook categories). Sign-in requests consent for both services; Doodle Mail acquires a separate Graph token rather than sending the Exchange token to Graph. For a single-tenant registration, also set `DOODLEMAIL_MICROSOFT_TENANT` to its tenant ID. SMTP AUTH must be enabled for the mailbox to send mail. |
| Google / Gmail | Follow [Register a Google OAuth desktop client](#register-a-google-oauth-desktop-client) to enable the People API and configure Gmail and contacts access. |
| Other IMAP / POP3 | The server type selects the incoming settings from Thunderbird's provider profile, with DNS discovery as a fallback. Only the domain is sent for discovery. Verify the proposed host before connecting; all settings remain editable. STARTTLS, when selected, is required. |

Sender photos use the same desktop client registrations as mail.
For Microsoft Graph, configure delegated `Contacts.ReadWrite`; organization
photos additionally require `ProfilePhoto.Read.All` and may require admin consent.
The directory lookup uses the sender address as the Microsoft user principal name;
an alias that is not also a saved contact may not have a match.
For Google, enable the **People API** and configure `openid`, `email`, and
`https://www.googleapis.com/auth/contacts`. Workspace directory photos
also need `https://www.googleapis.com/auth/directory.readonly` and a directory
that permits access. Personal Gmail accounts do not request directory access.
Neither contacts nor directory access is required to add a Gmail mailbox.

After IMAP sign-in, Doodle Mail suggests Sent and Drafts using the server's
SPECIAL-USE roles (or XLIST), then unambiguous folder names. Choose other
folders manually when the server doesn't advertise roles. Roles can remain
unassigned for reading, but sending requires a Sent mapping and saving an IMAP
draft requires a Drafts mapping. To change them later, choose **Manage** for the
account in Settings, edit **Filing folders**, and select **Save**. If either mapping is missing, the composer
also offers **Choose filing folders** without discarding the message.

POP3 has no server-side folders. By default, Doodle Mail downloads new messages
at startup and every five minutes. The first download includes all messages
still on the server. Turn off **Automatically download new messages** during
setup or under **Settings → Accounts → Manage** to download only on demand.
When reconnecting, select **Download new messages now**. Both paths leave
originals on the server and remember each account's UIDLs across restarts.
Reliable incremental downloads require distinct UIDLs. See
[POP3 rules and junk filtering](#pop3-rules-and-junk-filtering) to organize
new mail and train the local filter.

Outbox marks affected messages **Delivery on hold**. Hover over the label or
select the message to read the saved error, including after restarting.
Select a scheduled message to see its send time.
Failed or interrupted deliveries stay on hold until you choose **Retry delivery**.
Once SMTP acceptance is recorded, a message still in Outbox needs only
filing. Doodle Mail retries the move to Sent, including after restart, without
sending again or blocking other messages. If Doodle Mail stops before recording
the server's reply, the outcome is unknown and the message stays on hold.
If the connection dropped after submission, check whether the server already
accepted the message before retrying. To cancel a pending schedule, remove
the Outbox entry before sending starts. The account ID and schedule are stored
in SQLite, not in the MIME message. Back up the entire closed archive, not just
its `.eml` files.

**Reply** and **Reply All** mark the original message as answered only after
the sending server accepts the reply. Saving a draft or scheduling a send
does not set the reply arrow. Changing the sending account does not change
which message gets the arrow. If the original IMAP account is offline,
Doodle Mail retries the flag update without resending the reply.

The link from a reply draft to the original is private to this installation.
An uploaded draft carries an opaque `X-DoodleMail-Filing-Id`, not the original
account, folder, or UID. Without a matching local record, Doodle Mail does not
guess which message to mark.

Double-click a message in local Drafts or the account’s mapped Drafts folder to
continue editing it. You can also select it and press **Enter** or choose **Edit** next to **New mail**. **Save draft** or **Ctrl+S**
saves without closing the composer. Changed drafts also autosave every 30 seconds;
typing can continue during autosave. Closing with unsaved edits lets you save
them, discard just those edits, or keep writing. Sending or scheduling retires
the saved draft once the Outbox entry is safely queued. Rich drafts reopen in the
formatted editor. Doodle Mail keeps a rich-text alternative in its drafts to restore
editor formatting; this alternative is not sent. Drafts with body structures
the editor cannot preserve (such as signed messages) remain available in the reader.

The composer's **Insert emoji** button opens a searchable color picker in the native web view.
It works offline using the bundled Unicode Emoji 18.0 `emoji-test.txt` catalog
and Noto Color Emoji (Google Fonts v50); their licenses are in
`src\DoodleMail.Desktop\Assets\Emoji`. Selecting an emoji inserts Unicode text,
not an image. Its appearance in the editor or a recipient's app depends on that renderer.

### Register a Google OAuth desktop client

1. **Choose who can sign in.** For one Gmail account, sign in with that
   account and follow Google's [Quick setup for personal use (Personal mode)](https://support.google.com/cloud/answer/15544987?hl=en).
   Only the account that creates the app can authorize it. Personal mode avoids
   the seven-day test-token expiry and cannot be converted to a public app;
   use a separate project for release. To test multiple accounts instead,
   choose **External** and leave the app in **Testing**. Under **Audience → Test
   users**, add each test address. Enable the **People API** for contacts
   and the **Gmail API** for sending identities in the project.
   Under **Data Access**, add `https://mail.google.com/`,
   `https://www.googleapis.com/auth/contacts`, `https://www.googleapis.com/auth/directory.readonly`, `openid`, and `email`.
   With these scopes, External Testing refresh tokens
   expire after seven days.
2. **Create the client.** Choose **Desktop app** (not **Web application**) and
   name it `Doodle Mail Development`. The browser redirects back to the desktop
   app on a local port; no hosted redirect URL is needed. Download the client
   JSON when Google displays the credentials and keep it outside the repository.
3. **Configure Doodle Mail.** Rename the downloaded file to `gmail_secret.json`
   and place it beside `settings.json`:

   - Windows: `%LOCALAPPDATA%\DoodleMail\gmail_secret.json`
   - Linux: `$XDG_DATA_HOME/DoodleMail/gmail_secret.json` (normally
     `~/.local/share/DoodleMail/gmail_secret.json`)

   Doodle Mail reads `installed.client_id` and `installed.client_secret` at
   sign-in and token renewal. The file is plaintext; keep it readable only
   by your user. Doodle Mail does not copy these values into `settings.json`.

   **Environment override:** A nonblank `DOODLEMAIL_GOOGLE_CLIENT_SECRET`
   skips the file entirely. It uses `DOODLEMAIL_GOOGLE_CLIENT_ID` if set,
   otherwise the built-in client ID. If you set only the client ID, it must
   match the file. To use both variables for one session instead of installing
   the file, run the following from the repository root:

   ```powershell
   $client = (Get-Content -Raw 'C:\path\to\doodlemail-client.json' | ConvertFrom-Json).installed
   $env:DOODLEMAIL_GOOGLE_CLIENT_ID = $client.client_id
   $env:DOODLEMAIL_GOOGLE_CLIENT_SECRET = $client.client_secret
   dotnet run --project src\DoodleMail.Desktop\DoodleMail.Desktop.csproj
   ```

   On Linux (requires `jq`):

   ```bash
   export DOODLEMAIL_GOOGLE_CLIENT_ID=$(jq -r .installed.client_id ~/path/to/doodlemail-client.json)
   export DOODLEMAIL_GOOGLE_CLIENT_SECRET=$(jq -r .installed.client_secret ~/path/to/doodlemail-client.json)
   dotnet run --project src/DoodleMail.Desktop
   ```

4. **Verify mail and contacts.** In **Add account**, choose Google / Gmail
   and use browser sign-in with the authorized account. Doodle Mail requests
   Gmail for IMAP and SMTP, contacts for sync and editing, and `openid` and
   `email` to verify the account. Open the Inbox, send yourself a message,
   and open **People** to see your saved contacts.

Doodle Mail verifies mailbox access before saving a profile. OAuth credentials
and generic mail passwords are encrypted with Windows current-user DPAPI, or on
Linux with AES-GCM under a key kept in the desktop keyring (Secret Service); without
a keyring the key falls back to a file readable only by you. Profile names and
server addresses are not encrypted. Profiles live in
`%LOCALAPPDATA%\DoodleMail\accounts.db` (`~/.local/share/DoodleMail/accounts.db`
on Linux), separately from local messages. Do not
commit registration secrets or account data.
