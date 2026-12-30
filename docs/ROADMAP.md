# Roadmap

Planned work that has been agreed on but not built yet. Newest ideas at the bottom of each section.

## Teams

### Updates without a reply
Agents can send an informational card that doesn't wait for an answer, e.g. "tests passed, starting the build".

- CLI: `cmux notify --update "<text>"` (and the equivalent for OSC notifications, so hooks like Claude Code's *Stop* can use it).
- The card still has an optional **Reply** box. Anything typed there is typed into that agent's pane (text + Enter), even though the agent didn't ask. Claude Code accepts typed messages while it works.
- No automatic "still waiting" follow-ups for updates.

### Message an agent at any time
Start a conversation from Teams instead of only answering questions.

- **Any card stays usable** for its lifetime (default 24 h, configurable up to the flow's 30-day wait limit): replying to an older card still reaches that pane, as long as the pane exists.
- A **"Message an agent" card** that cmux keeps in the chat: an `Input.ChoiceSet` dropdown of open panes (workspace / pane title) plus a text box. Submitting types the text + Enter into the chosen pane. Each card accepts one response, so cmux posts a fresh one after every use (and when panes open/close, at most once per minute).
- Reuses the existing flow (`kind: question`) and security model: random question id as the capability, the responder must match, and the chosen pane must still exist.
