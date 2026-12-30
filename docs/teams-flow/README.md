# Exported cmux Teams flow

Commit the exported Power Automate package here as **`docs/teams-flow/cmux-teams-flow.zip`**, so new users can import it ([import steps](../teams-flow.md#import-the-flow-new-users)).

Export it from **My flows → ⋯ → Export → Package (.zip)**, with the flow set to **Create as new** and every connection set to **Select during import** ([export steps](../teams-flow.md#export-the-flow-to-share-it)).

Before committing:

- **No connection secrets.** A package holds connection *references*, never credentials. Each importer picks their own Microsoft Teams and OneDrive for Business connections. Don't add exported connection files or anything else from your environment.
- **No trigger URL.** The HTTP POST URL is a secret, and it isn't part of the package anyway: every imported copy gets a new URL. Never commit it here or in `cmux.env`.
- **No personal addresses.** Every Teams action must use Recipient = `triggerBody()?['recipient']` (cmux sends it), not a typed e-mail. Search the package's `definition.json` for `@` and check that none of the hits is someone's e-mail address.
- Update this folder whenever the flow changes, and note the change in the commit message.
