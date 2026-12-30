# Exported Shepherd Term Teams flow

**[`sterm-teams-flow.zip`](sterm-teams-flow.zip)** is the exported Power Automate package. New users import it ([import steps](../teams-flow.md#import-the-flow-new-users)); nothing in it is tied to one person.

It was exported from a working flow (verified end to end: text answers, button answers and plain notifications). Before committing, the creator/last-modified ids and the connection display name were replaced with placeholders; there's no e-mail, tenant id or URL inside. The flow logic: `kind == question` → *Post adaptive card and wait for a response* → OneDrive *Create file* `/cmux/answers/<questionId>.json` → *Terminate*; otherwise the template's *Post card in a chat or channel* steps post the card. Every Teams step uses *Flow bot → Chat with Flow bot*, Recipient `triggerBody()?['recipient']`, card `triggerBody()?['card']`.

It was exported before the rename from cmux, so inside it the flow is still called *cmux Teams flow*, the card update reads *✅ Sent to cmux*, and answers go to `/cmux/answers`. The folder name is load-bearing (Shepherd Term watches `%OneDriveCommercial%\cmux\answers` by default, for this package and for flows users already imported); the display texts are cosmetic and can be renamed in Power Automate after importing.

To update it, export again:

Export it from **My flows → ⋯ → Export → Package (.zip)**, with the flow set to **Create as new** and every connection set to **Select during import** ([export steps](../teams-flow.md#export-the-flow-to-share-it)).

Before committing:

- **No connection secrets.** A package holds connection *references*, never credentials. Each importer picks their own Microsoft Teams and OneDrive for Business connections. Don't add exported connection files or anything else from your environment.
- **No trigger URL.** The HTTP POST URL is a secret, and it isn't part of the package anyway: every imported copy gets a new URL. Never commit it here or in `sterm.env`.
- **No personal addresses.** Every Teams action must use Recipient = `triggerBody()?['recipient']` (Shepherd Term sends it), not a typed e-mail. Search the package's `definition.json` for `@` and check that none of the hits is someone's e-mail address.
- Update this folder whenever the flow changes, and note the change in the commit message.
