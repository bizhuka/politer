# Politer

Select text anywhere, press **Win + `** (the `~` key), get it rewritten by AI. In classic Outlook the rewrite is applied **in place**: links, images and formatting stay intact.

Uses the GitHub Copilot CLI you're already signed in to (`copilot login`).

## Use

1. Select text (in Outlook: inside a new mail / reply).
2. Press **Win + `**. A popup appears and immediately rewrites the text with the default instruction (fix grammar + make it polite). The changes are highlighted.
3. Press **Enter** to replace the selection, or type your own instruction (e.g. *"shorter, more formal"*, *"translate to German"*) and press Enter to run it.

| Key | Action |
|---|---|
| Enter | Run the instruction / replace if it already ran |
| Ctrl+Enter | Replace |
| Ctrl+R | Retry |
| Ctrl+Shift+C | Copy result and close |
| Ctrl+M | Switch model (Gemini 4 Hydrogen → Sonnet 5.5 → Haiku 5.5 → GPT-6 Luna) |
| Ctrl+D | Toggle change highlighting |
| ↑ / ↓ | Previous instructions |
| Esc | Close |

Settings: double-click the tray icon, or start Politer again.

**Snippets:** press the shortcut with **nothing selected** to open the snippet picker. It shows only the names (never the values). Type to filter, use ↑/↓ and Enter, click a name, or press 1–9. Ctrl+C copies the value instead of inserting it. Snippets live in `snippets.ini` next to `Politer.exe` (or in `%LOCALAPPDATA%\Politer` if that folder isn't writable), one `name=value` per line. Values support `\n` (new line), `\t` (tab) and `\\` (backslash). Edit the file directly or use *Snippets…* in the tray menu or Settings. That editor hides values until you reveal them, and it has the options: paste (the clipboard is restored afterwards and the value is kept out of Win+V history) or type keystrokes (for fields that block paste), and turning the picker off. When it's off, Outlook rewrites the current paragraph instead. Note: the file is plain text. In apps that copy the whole line when nothing is selected (e.g. VS Code), the shortcut rewrites that line instead.

**Bold:** ask for it in the instruction ("highlight the deadline in bold"), or turn on *Let the AI make key phrases bold* in Settings. The AI marks text with `**…**`. Politer turns that into real bold in Outlook, in the preview, and in apps that accept rich paste. Plain-text apps get the text without the asterisks.

**History:** every rewrite (instruction, original, result, and whether it was replaced or copied) is saved as a Markdown file in the `History` folder next to `Politer.exe` and deleted after 24 hours. If that folder isn't writable (e.g. under Program Files), Politer uses `%LOCALAPPDATA%\Politer\History` instead. Open it from the tray menu (*History*). You can switch it off or clear it in Settings.

## How it works

- **Outlook (classic)**: reads the selection from the compose window's Word document over COM. Links and images become markers (`⟦L1⟧…⟦/L1⟧`, `⟦IMG1⟧`). The model must keep them, and they're checked afterwards with one automatic retry. The rewrite is then applied as a word-level diff, so unchanged words keep their formatting. Ctrl+Z undoes the whole rewrite in one step.
- **Other apps**: Ctrl+C → rewrite → Ctrl+V (plain text). Your clipboard is restored afterwards.
- **AI**: one warm `copilot --acp` process with tools and your own MCP servers disabled (that keeps each request at about 5k tokens instead of 27k), so a rewrite takes about 1–4.5 s depending on the model, instead of about 6 s or more for a cold CLI call. Every rewrite runs in a fresh session.

Default model: `gemini-4-hydrogen` (about 3.5–4.5 s per rewrite in tests). `claude-sonnet-5.5` and `claude-haiku-5.5` take about 1–1.5 s (Haiku has the most polite tone in tests). `gpt-6-luna` takes about 1–2 s and stays closer to the original wording.

## Build / run

```bash
dotnet build
dotnet test
dotnet publish src/Politer -c Release -o dist
```

Live tests (AI credits; the Outlook one opens a draft and discards it, never sends):

```powershell
$env:POLITER_LIVE=1; $env:POLITER_OUTLOOK=1; dotnet test
```

Settings: `%APPDATA%\Politer\settings.json`.

Diagnostics: `politer.ini` next to `Politer.exe` (`[Logging] Enabled=true`) controls `politer.log` in the same folder. The log holds events and errors, never your text. It records crashes, UI freezes, Copilot exits and, at startup, how the previous session ended.

## Layout

- `src/Politer.Core`: diff, rewrite planner (markers ↔ document edits), prompt, Copilot ACP client, Word/Outlook bridge
- `src/Politer`: WPF tray app: hotkey, popup, settings, clipboard fallback
- `tests/Politer.Tests`: unit tests, real-Word integration tests, opt-in live tests
