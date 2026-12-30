# The Shepherd Term Teams flow (ask & answer cards) — experimental

> 🧪 Experimental: off by default in Shepherd Term and subject to change.

Shepherd Term sends every notification to **one Power Automate flow**. The flow posts it to you in Teams. When an agent asks something, the card has a text box and one **Send** button, and the flow saves your answer to OneDrive. OneDrive syncs it to your PC and Shepherd Term types it into the pane that asked.

```text
Shepherd Term ──POST──▶ flow trigger ──kind = question──▶ Post adaptive card and wait for a response ──▶ you tap Send
                     │                                                    │
                     │                                     Create file /cmux/answers/<questionId>.json
                     │                                                    │  (OneDrive sync)
                     └──kind = notify──▶ Post card in a chat              ▼
                                                     %OneDriveCommercial%\cmux\answers ──▶ Shepherd Term ──▶ pane
```

It uses only standard connectors (Microsoft Teams, OneDrive for Business). No premium licence, no Azure app and no IT approval are needed.

- **New user with an exported package?** Go to [Import the flow](#import-the-flow-new-users).
- **Building it the first time?** Follow [Build the flow](#build-the-flow-once), then [export it](#export-the-flow-to-share-it) for everyone else.

---

## What Shepherd Term sends

Every POST has the same shape. Old "Send webhook alerts" flows read `attachments` and ignore everything else. The Shepherd Term flow reads `kind`, `questionId`, `card` and `recipient`.

```json
{
  "type": "message",
  "attachments": [ { "contentType": "application/vnd.microsoft.card.adaptive", "contentUrl": null, "content": { "type": "AdaptiveCard", "version": "1.4", "...": "..." } } ],
  "kind": "question",
  "questionId": "k2m7q4xz5rbd3n6tyw2c4hj7pa",
  "card": "{\"type\":\"AdaptiveCard\",\"version\":\"1.4\",...}",
  "title": "Claude Code",
  "text": "Allow edit of Program.cs?",
  "recipient": "you@company.com"
}
```

- `kind` is `question` (answerable card) or `notify` (plain card).
- `card` is the same Adaptive Card as in `attachments`, as a **string**. That's the form the Teams actions take.
- `recipient` is your Teams sign-in. Using it means the flow has no hardcoded address, so one exported flow works for everyone.
- `questionId` is only present for questions. It is random, used once, and names the answer file.

### Card kinds (no flow changes needed)

Everything answerable is sent as `kind: "question"`, so the flow above handles all of them the same way: post the card, wait for one response, save it as `<questionId>.json`.

| Card | `kind` | Card content | Submitted `data` |
|---|---|---|---|
| Question (`sterm ask`, pane notifications with two-way replies) | `question` | the question, a hint, text box `answer` (*Type your answer…*), **Send** | `questionId`, `action: "text"`, `answer` |
| Update (`sterm notify --update`, OSC `[update] …`) | `question` (`notify` when not tied to a pane) | *ℹ <pane>: <title>*, the text, text box `answer` (*Reply (optional)…*), **Send to agent** | `questionId`, `action: "text"`, `answer` |
| 💬 Message an agent | `question` | dropdown `pane` (`Input.ChoiceSet`, choices *workspace / pane title*, values are random per-card tokens), text box `answer`, **Send** | `questionId`, `action: "text"`, `answer`, `pane` |
| Notification, notices (*… had already finished*) | `notify` | title, text, source line | (not answerable) |

All cards are Adaptive Card **1.4**. The flow merges every input into `data` next to the button's own data, so a *Message an agent* answer looks like:

```json
{"responder":{"userPrincipalName":"you@company.com"},"submitActionId":"Send","data":{"questionId":"q3…","action":"text","answer":"run the tests again","pane":"k7m2x4abqd"}}
```

`pane` is a token only that card maps to a pane; Shepherd Term never puts pane ids on a card. An unknown token, a missing one, a pane that has closed, or a pane at a shell prompt means nothing is typed.

**Lifetime.** Every answerable card can be answered until it expires: **Settings → Notifications → Question lifetime**, default 24 h, at most 720 h (30 days, how long *Post adaptive card and wait for a response* can wait). Older cards keep working after newer ones were sent, as long as their pane is still open.

**The "Message an agent" card.** Shepherd Term keeps one live card. It posts a fresh one right after the live card was used (any submission: the card is spent either way), when it expired, and when panes opened or closed (at most every 5 minutes, and only if the set of panes changed). The live card id is kept in `teams-ask-state.json`, so restarting Shepherd Term doesn't post another one. A replaced card is marked superseded and still works. `teams-inbound.log` shows `MESSAGECARD posted q=… reason=<none|used|expired|panes changed> panes=N` and `MESSAGECARD failed …`.

When you tap **Send**, the flow saves the card submission, for example:

```json
{"responseTime":"…","responder":{"userPrincipalName":"you@company.com","displayName":"…"},"submitActionId":"Send","data":{"answer":"yes, go ahead","action":"text","questionId":"k2m7q4xz5rbd3n6tyw2c4hj7pa"}}
```

`data.action` says what to do. New cards only ever send `text`: a question card is the question, the choices as a hint (`--options` → *Reply with one of: a · b*, `--menu` → *Reply with the number: 1) a  2) b*), a text box and one **Send** button.

| `data.action` | Card button | Shepherd Term types into the pane |
|---|---|---|
| `text` | **Send** (the only button) | `data.answer`, then Enter as a separate write. Empty or missing `answer` (empty text box): **Enter alone**. For a `--menu` question, a single digit 1…n is typed **without** Enter |
| `text:<label>` | older cards' `--options` buttons, e.g. `text:Yes` | the label, then Enter |
| `!1`…`!9`, `!y`, `!n`, `!enter`, `!esc` (also `!up`, `!down`, `!tab`, `!ctrl-c`) | older cards' key and `--menu` buttons | that key only, no Enter |

The last two rows are only accepted so cards already sitting in your chat keep working. Anything else is rejected. Typed text is sanitized (no control characters; line breaks become spaces).

### "✅ Sent to Shepherd Term" and the "still waiting" card

*Post adaptive card and wait for a response* accepts **one** response per card. Its **Update message** (step 18, `✅ Sent to Shepherd Term`; the packaged flow, exported before the rename, says `✅ Sent to cmux`) replaces the card in your chat as soon as you tap Send, so a card can't be answered twice and you can see at a glance which questions you've answered. The update only means the flow got your answer; Shepherd Term types it into the pane a few seconds later, once OneDrive has synced the answer file.

Because the old card is gone, Shepherd Term watches the pane after typing an answer. If the pane prints no new line within **Settings → Notifications → Still waiting after** seconds (default 8; 0 turns it off), the agent probably didn't accept the answer, so Shepherd Term sends a **new** question card for the same pane: *"<pane> is still waiting"*, the original question and choices, and *"Your answer '…' was typed but the agent hasn't moved on."* At most 3 such cards per question, none if you typed into the pane at the PC or closed it, and like any question it waits while Shepherd Term is focused (unless **Away** is on). `teams-inbound.log` shows `FOLLOWUP sent q=… after=… pane=…` or `FOLLOWUP skipped reason=<moved on|local input|pane closed|cap>`.

---

## Build the flow (once)

You start from the Teams template **Send webhook alerts to a chat**, then add one Condition with three actions and change the template's card-posting actions. These steps were verified in a restricted corporate Power Automate environment with standard connectors only. In the new designer the **Code view is read-only**, so every value below is entered field by field.

**Recipient** fields are people pickers: you can't paste an expression into them directly. Click the **⚙** (or the dropdown) next to the *Recipient* label → **Enter custom value**, then **fx** and the expression.

To type an expression, click the field, click **fx** (or type `/` and choose **Insert expression**), paste the expression, then click **Add**.

### A. Create the flow from the template

1. Open [make.powerautomate.com](https://make.powerautomate.com) and sign in with your work account.
2. In the left pane click **Templates**. Search for **`Send webhook alerts to a chat`** and open it.
3. Make sure the **Microsoft Teams** connection shows a green check (sign in if asked), then click **Continue**.
4. If the template asks for a chat, pick any chat. You will change that in step C. Click **Create**.
5. Go to **My flows**, open the new flow and click **Edit**. Optionally rename it (top left) to **`Shepherd Term`**.

### B. Check the trigger

6. Click the trigger **When a Teams webhook request is received**.
7. **Who can trigger the flow**: **Anyone**. Shepherd Term posts without signing in; the secret signature in the URL is what protects it.

### C. Make the template's card posts use the payload

The template already has a step **Initialize variable** (for *Attachments*) followed by a branch, a "switch" on whether *Attachments* is null. Inside it are one or more **Post card in a chat or channel** actions, possibly inside an **Apply to each** loop. Change **every** one of them like this:

8. Click the **Post card in a chat or channel** action.
9. **Post as**: **Flow bot**.
10. **Post in**: **Chat with Flow bot**.
11. **Recipient**: click the **⚙** (or the dropdown) next to the *Recipient* label → **Enter custom value**, then **fx** → `triggerBody()?['recipient']` → **Add**.
12. **Adaptive Card**: clear it, then **fx** → `triggerBody()?['card']` → **Add**.
13. Repeat 8–12 for each other **Post card in a chat or channel** action in that branch.

### D. Add the question branch

14. Hover the arrow directly **below the Initialize variable (Attachments)** step, click **+** → **Add an action**.
15. Search **`Condition`** and choose **Control → Condition**.
16. In the condition row:
    - Left box: **fx** → `triggerBody()?['kind']` → **Add**.
    - Operator: **is equal to**.
    - Right box: type `question`.

**True** branch (three actions):

17. Under **True**, click **+** → **Add an action** → search **`Post adaptive card and wait for a response`** (Microsoft Teams) and select it.
18. Fill it in:
    - **Post as**: **Flow bot**
    - **Post in**: **Chat with Flow bot**
    - **Message**: **fx** → `triggerBody()?['card']` → **Add**
    - **Recipient**: **⚙** / dropdown next to *Recipient* → **Enter custom value** → **fx** → `triggerBody()?['recipient']` → **Add**
    - **Update message**: type `✅ Sent to Shepherd Term`
    - **Should update card** (under *Advanced parameters*, if shown): **Yes**
19. Below it, click **+** → **Add an action** → search **`Create file`** → choose **OneDrive for Business → Create file**. Sign in to OneDrive for Business if asked.
20. Fill it in:
    - **Folder Path**: type `/cmux/answers`. If the picker insists on an existing folder, first create the folders `cmux` → `answers` in your OneDrive (web or File Explorer).
    - **File Name**: **fx** → `concat(triggerBody()?['questionId'], '.json')` → **Add**
    - **File Content**: **fx** → `string(body('Post_adaptive_card_and_wait_for_a_response'))` → **Add**
      (If you renamed the wait action, use its name with spaces replaced by `_`.)
21. Below it, click **+** → **Add an action** → search **`Terminate`** → **Control → Terminate**. **Status**: **Succeeded**. This stops the run so the template's notify post below doesn't also post the card.

**False** branch:

22. Leave it **empty**. Notifications fall through to the template's card post you changed in step C.

### E. Save and connect Shepherd Term

23. Click **Save** (top right). Wait for "Your flow is ready".
24. Click the trigger **When a Teams webhook request is received** and copy **HTTP POST URL**.
25. Give the URL to Shepherd Term, either way:
    - **Settings → Notifications → Flow URL**: paste, then **Save**. It is stored encrypted and never shown again.
    - Or add a line to `%LOCALAPPDATA%\ShepherdTerm\sterm.env`: `STERM_TEAMS_WEBHOOK_URL=<the URL>`
26. In File Explorer, right-click your `OneDrive - <company>\cmux` folder → **Always keep on this device**, so answers download immediately.
27. In Shepherd Term **Settings → Notifications**: tick **Send notifications to Teams** and **Two-way replies**, click **Save**, then click **Test round trip**. Tap **Send** on the card that arrives in Teams (from *Workflows* / Flow bot; the text box can stay empty). Shepherd Term shows **✅ Round trip works (answered from Teams in N s)**.

> ⚠️ Anyone with the HTTP POST URL can post into your Teams chat. Don't commit it, paste it into issues or share screenshots of it.

---

## Export the flow (to share it)

The exported package contains the flow definition only: no URL, no passwords and no connection credentials. Because the recipient comes from Shepherd Term (`triggerBody()?['recipient']`), it contains no e-mail address either.

**Package (.zip):**

1. [make.powerautomate.com](https://make.powerautomate.com) → **My flows**.
2. On the Shepherd Term flow click **⋯** (More commands) → **Export** → **Package (.zip)**.
3. **Name**: `Shepherd Term Teams flow`.
4. Under **Review package content**:
   - The flow: click the setup action and choose **Create as new**, then **Save**.
   - Each connection (Microsoft Teams, OneDrive for Business): leave it as **Select during import**.
5. Click **Export** and save the `.zip`. Commit it as described in [`docs/teams-flow/`](teams-flow/README.md).

**Or send a copy** to a colleague directly: **My flows** → **⋯** on the flow → **Send a copy** → enter their name/e-mail → **Send**. They find it under **My flows** and continue at step 4 of the import below.

---

## Import the flow (new users)

1. Open [make.powerautomate.com](https://make.powerautomate.com) → **My flows** → **Import** → **Import Package (Legacy)**.
2. **Upload** the Shepherd Term package `.zip` (from [`docs/teams-flow/`](teams-flow/README.md) or a colleague).
3. Under **Review package content**:
   - Flow: click **Create as new** in the *Import setup* column. If it says *Update*, click it, choose **Create as new**, **Save**.
   - **Microsoft Teams** connection: click **Select during import**, pick your Teams connection (or **+ Create new**, sign in), **Save**.
   - **OneDrive for Business** connection: the same.
4. Click **Import** and wait for *Import successful*, then click **Open flow**.
5. If the flow is off, click **Turn on** (or **My flows** → **⋯** → **Turn on**).
6. In the editor click the trigger **When a Teams webhook request is received** and copy **HTTP POST URL**. If it's empty, click **Save** first. Every imported copy gets its own URL.
7. Paste the URL into Shepherd Term **Settings → Notifications → Flow URL** and click **Save**, or put it in `%LOCALAPPDATA%\ShepherdTerm\sterm.env` as `STERM_TEAMS_WEBHOOK_URL=<the URL>`.
8. In File Explorer, right-click `OneDrive - <company>\cmux` (it appears after the first answer, or create `cmux\answers` yourself) → **Always keep on this device**.
9. Back in Shepherd Term: tick **Send notifications to Teams**, **Save**, click **Test round trip**, and tap **Send** on the card in Teams.

---

## If something doesn't work

| Symptom | Check |
|---|---|
| No card in Teams | Power Automate → **My flows** → the flow → **Run history**. A failed run shows the failing step. The Settings status line shows the last HTTP result (e.g. `Last error: 404`: wrong or deleted URL). |
| A pane's own notification (OSC 9/99/777 from an agent) never reaches Teams | `teams-inbound.log` has a `DISPATCH outcome=<Sent/Deferred/SkippedAppActive/SkippedNotAgent/Suppressed/NoWebhookUrl/Failed/Error> kind=<question/notify> pane=<id> src=<Osc9/Cli>` line for every notification that reaches Teams forwarding, plus `ISSUED`, `NOT ISSUED (reason)`, `NO QUESTION` and `ERROR <where>: <exception>` lines. No `DISPATCH` line means the notification never reached forwarding. |
| No card while you're working in Shepherd Term | Turn on **Away** (title bar pill, `Ctrl+Shift+Y`) to send right away. Otherwise expected with **Only when Shepherd Term isn't focused** (default). Questions wait (status bar: *Teams ⇄ (1 waiting)*) and are sent when you switch away from or minimize Shepherd Term, or after **Idle before sending** seconds without input; typing into that pane first cancels them. `teams-inbound.log` shows `QUEUED`, `SENT (deferred, …)` or `CANCELLED (local input)`. Plain notifications raised while Shepherd Term is focused are skipped. |
| Card arrives but tapping Send does nothing in Shepherd Term | **Run history**: did *Create file* run? Is there a `<questionId>.json` in OneDrive `cmux/answers` online, and on this PC? Then look at `%LOCALAPPDATA%\ShepherdTerm\logs\teams-inbound.log` (one line per answer: delivered/rejected + reason). |
| "Waiting for your answer in Teams…" times out | The test waits 5 minutes. Check the flow's **Run history** (the run stays *Running* until you answer) and that OneDrive sync is running. |
| Cards go to the wrong person | Settings → Notifications shows *Teams messages go to: …*. Enter your Teams sign-in in **Recipient** if the Windows sign-in is different. |
| Answer rejected: `responder is not my account` | You answered from a different account than the one set in **Recipient** (or the one learned from your first answer). |
| The agent is still waiting after your answer | A *still waiting* card should follow within a few seconds. If it doesn't, `teams-inbound.log` has a `FOLLOWUP skipped reason=…` line (`moved on` means the pane printed a new line). |
| Answer rejected: `agent finished` (you got *"… had already finished; your answer … was not typed"*) | The pane was back at a shell prompt when the answer arrived (the agent exited, e.g. a stray Enter answered its last question), so Shepherd Term didn't type the answer into the shell. Agents with single-key menus should use `sterm ask --menu`. |
| Answer rejected: `expired` / `already answered` / `pane no longer exists` | Questions can be answered once, within the question lifetime (default 24 h, up to 30 days), while the pane is still open. The rejected file is in `answers\rejected` with a `.reason.txt`. |
| *Message an agent*: `no agent running` / `unknown pane choice` / `no pane chosen` / `empty message` | The chosen pane was at a shell prompt (nothing is typed there; you got a notice), the dropdown value wasn't one this card offered, no pane was picked, or the text box was empty. A fresh card follows either way. |
| No *Message an agent* card | **Settings → Notifications → Keep a "Message an agent" card in Teams** must be on, Teams set up (Flow URL, answers folder) and at least one pane open. Look for `MESSAGECARD` lines in `teams-inbound.log`. |
