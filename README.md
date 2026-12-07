# CopyFixPaste

CopyFixPaste is a Windows tray app that rewrites text with an LLM. Select text in any app and press a shortcut: it copies the selection, sends it to the provider you chose, and pastes the result over the selection. A second shortcut rewrites text you have already copied and leaves the result on the clipboard.

## Requirements

- Windows 10 or 11
- One provider: a local model server, the Claude CLI, the Antigravity CLI, a Gemini API key or a Claude API key
- To build it: the .NET 10 SDK

## Install

The portable package, `CopyFixPaste-<version>-win-x64-portable.zip`, needs no installation and no .NET. Unpack it to a folder of your choice, such as `%LOCALAPPDATA%\Programs\CopyFixPaste`, and run `CopyFixPaste.exe`. The app has no main window; it adds an icon to the notification area. To update, quit it from the tray menu and replace the exe. Settings stay in `%LOCALAPPDATA%\CopyFixPaste`, not in the program folder.

The first start takes a few seconds longer, because the exe unpacks WPF's native libraries into a cache folder.

To start it at sign-in, turn on **Start CopyFixPaste when you sign in to Windows** in Settings. This adds it to the per-user Run key, needs no admin rights, and appears in Windows Settings > Apps > Startup. After moving `CopyFixPaste.exe`, turn the option on again. Only one instance runs per session: starting it a second time does nothing.

## Build

```
dotnet build CopyFixPaste.slnx -c Release
dotnet test CopyFixPaste.slnx -c Release --no-build
tools\make-portable.ps1
```

`tools\make-portable.ps1` runs the tests, publishes a single self-contained `CopyFixPaste.exe` and packs it with this README, the license and the third-party licenses into `dist\CopyFixPaste-<version>-win-x64-portable.zip`.

## Use

| Action | Default shortcut | What it does |
| --- | --- | --- |
| Rewrite selection | Ctrl+Shift+Alt+F | Copies the selected text, rewrites it and pastes the result over the selection. |
| Rewrite copied text | Ctrl+Shift+Alt+V | Rewrites the text on the clipboard and copies the result. Sends no keystrokes. |

Each rewrite uses one of four levels. Their prompts can be edited in Settings.

| Level | Purpose |
| --- | --- |
| A: Grammar only | Fixes spelling and obvious grammar mistakes. |
| B: Improve text | Fixes grammar and improves the flow, close to the original. |
| C: Professional rewrite | Rewrites the text in a short, professional style. |
| D: Generate prompt | Turns the text into a structured prompt. |

Level selection has three modes:

- **Default level** (the default): the two shortcuts use the default level, B unless you change it.
- **Popup**: a popup at the pointer asks for the level. Press A to D or 1 to 4, or click. Esc or a click elsewhere cancels.
- **Per-level shortcuts**: one shortcut per level (Ctrl+Shift+1 to Ctrl+Shift+4), each running Rewrite selection with that level. The two main shortcuts use the default level.

A spinner follows the pointer while the provider works, and a short notification reports the outcome. Starting a new rewrite cancels the one that is running.

The tray menu has **Rewrite copied text**, **Copy last result**, **Cancel rewrite**, **Settings** and **Exit**. Click the icon to open Settings; right-click it for the menu. **Copy last result** puts the most recent result back on the clipboard; use it when a result was not copied or you have copied something else since.

## When the result is pasted

Rewrite selection always copies the result to the clipboard first. It then pastes it over the selection only if all of these hold:

- **Paste the result over the selection** is on in Settings (the default).
- You have not clicked or pressed a key while waiting.
- The original window, and the control that had the focus, is still in front.
- No modifier key stays held down (it waits up to one second for you to release the shortcut).
- The clipboard still holds the result.

Otherwise the notification says why, and the result stays on the clipboard for you to paste. If the clipboard changed while the provider was working, the result is not copied either; use **Copy last result**.

The result is plain text; formatting is not kept. Undo a paste with Ctrl+Z in the app.

## Providers

Choose the provider in Settings. **Check connection** tests the current choice before you save.

| Provider | Needs | Notes |
| --- | --- | --- |
| Local model | A running Ollama, llama.cpp or vLLM server and its URL | Uses the model that is running and never loads or unloads one. The preferred model matters only when several are running. |
| Claude CLI | Claude Code installed and signed in | Runs a separate `claude -p` without tools, MCP servers, your `CLAUDE.md` or a saved session. It uses the CLI's own login and does not affect an open conversation. |
| Antigravity CLI | The Antigravity CLI (`agy`) installed and signed in | Runs a separate `agy -p` in an empty folder with your Google sign-in. This is the way to use Gemini models without an API key: Google replaced the Gemini CLI with it in 2026. |
| Gemini API | A Gemini API key | This is Google's public API with its own key. To use your Google sign-in instead, choose the Antigravity CLI. |
| Claude API | An Anthropic API key | The default model is `claude-haiku-5-5`. Use `claude-sonnet-5-5` or `claude-opus-5-5` for harder prompts. |

The local server URL defaults to `http://127.0.0.1:11434`, Ollama's port. llama.cpp's `llama-server` listens on 8080 by default and vLLM on 8000. A trailing `/v1` is accepted. The request asks the model not to think, because a rewrite should come back quickly.

The Claude CLI is looked for on `PATH`, in `%USERPROFILE%\.local\bin` and in `%APPDATA%\npm`. Set its path in Settings if it is elsewhere.

The Antigravity CLI is looked for on `PATH` and in `%LOCALAPPDATA%\agy\bin`, where its installer puts it. Unlike the Claude CLI, it can't be told to run without tools or with its own system prompt, so the level prompt and the text are sent together as the `-p` argument. This limits the text to about 30,000 characters. Actions you haven't approved in its settings are refused, and its empty working folder gives it no files to read. Its model IDs, such as `gemini-4-hydrogen-low`, are listed by `agy models`; leave the model empty for its default. A rewrite takes 10 to 20 seconds. The CLI saves every run as a conversation, which holds the text, so CopyFixPaste deletes it once the result is back. A cancelled rewrite can leave one behind; `agy conversations list` shows them and `agy conversations clean` removes them.

API keys are stored in Windows Credential Manager as `CopyFixPaste/Anthropic` and `CopyFixPaste/Gemini`, never in `settings.json`. Each provider reads only its own key.

## Limits

- Terminals receive no keystrokes, because Ctrl+C interrupts the running program there. The list of such apps is in Settings. Windows that run as administrator receive none either, because Windows blocks input from normal apps. In both cases, copy the text yourself and use Rewrite copied text.
- Rewrite selection makes the source app copy your selection. That copy replaces your previous clipboard item and appears in the clipboard history as usual, even if you cancel. Use Rewrite copied text when the previous item matters.
- In VS Code, Ctrl+C with no selection copies the whole line, so Rewrite selection then rewrites that line.
- Apps that give Ctrl+C or Ctrl+V another meaning need the Ctrl+Insert and Shift+Insert pair, which you can choose in Settings.
- Rewrite selection was tested in the VS Code editor, in the Claude Code, Codex and Antigravity panels, in browsers and in the Codex app.

## Privacy

- The text goes only to the provider you selected. With a local model it stays on the machine the server runs on.
- CopyFixPaste asks before sending when it can't verify which app copied the text, and when the text is longer than the character limit (4,000 by default). **Confirm the text and provider before sending** makes it ask every time.
- **Add the rewritten text to Windows clipboard history (Win+V)** controls only the text CopyFixPaste writes.
- The log holds stages, durations and error types. It never holds text, prompts, model output or keys.

| File | Path |
| --- | --- |
| Settings | `%LOCALAPPDATA%\CopyFixPaste\settings.json` (the previous version is kept as `settings.json.bak`) |
| Log | `%LOCALAPPDATA%\CopyFixPaste\logs\diagnostics.log` (moved to `diagnostics.1.log` above 256 KB) |

## Troubleshooting

| Problem | What to do |
| --- | --- |
| "Shortcut not available" at start-up | Another app has registered the shortcut. Choose a different one in Settings. A global shortcut overrides the same keys in every app, so check your editor's shortcuts first (VS Code: Ctrl+K Ctrl+S). |
| "Claude CLI not found" or "Antigravity CLI not found" | Run `where claude` or `where agy` in a terminal and enter the path in Settings. |
| "… needs a sign-in" | Run `claude` or `agy` once in a terminal and sign in. |
| "No model is running" | Start a model on the local server. CopyFixPaste does not load one. |
| "The app copied nothing" | Select text first. If the window runs as administrator or is a terminal, copy the text and use Rewrite copied text. |
| The result was not pasted | The notification gives the reason. The result is on the clipboard, or under **Copy last result**. |
| Anything else | Read the log. Each rewrite writes its stages and the type of any error. |

## Development

| Folder | Contents |
| --- | --- |
| `Core` | The rewrite itself, free of Windows calls: `OperationCoordinator`, selection capture, paste-back, shortcut parsing, prompt format and response parsers. |
| `Services` | Windows and network: clipboard, input, global shortcuts, Credential Manager, the log, and the providers in `Services\Llm`. |
| `Configuration` | `Settings`, its constants, and loading, saving and migrating `settings.json`. |
| `UI` | The Settings window, the level popup, the confirmation dialog, the notification, the working indicator and the tray icon. |
| `Assets` | The icon as SVG, and the tray icons made from it. Run `tools\make-icons.ps1` after changing the SVG. |
| `tests` | xunit tests for all of the above. |

`OperationCoordinator` runs one rewrite: capture, confirmation and level choice, provider call, clipboard commit and paste-back. It reaches the clipboard, keyboard input, the provider and the windows only through interfaces (`IClipboardGateway`, `IInputEnvironment`, `ITextProvider`, `IOperationUi`) and takes time from a `TimeProvider`, so the tests replace Windows with fakes and run without waiting. Provider tests use stub HTTP servers and a stub `claude.cmd`.

The level prompt is sent as the system prompt and the text as the user message, wrapped in `<text>` tags, so that text which reads like a question or an instruction is rewritten and not answered.

The version is major.minor and set in `CopyFixPaste.csproj`. Raise the minor number for new features and the major one for changes that break settings or habits.

Property names and values in `Settings` are the file format. When you rename a property in code, keep its stored name with `[JsonPropertyName]`. The build runs the .NET analyzers and the rules in `.editorconfig`, and must finish without warnings.

## License

Copyright © 2026 [ristflo](https://github.com/ristflo). CopyFixPaste is free software under the MIT License; see [LICENSE](LICENSE). The libraries it includes, and their licenses, are listed in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).
