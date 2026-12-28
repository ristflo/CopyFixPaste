# CopyFixPaste

CopyFixPaste is a Windows tray app that rewrites text with an LLM. Select text in any app and press a shortcut: it copies the selection, sends it to the provider you chose, and pastes the result over the selection. A second shortcut rewrites text you have already copied and leaves the result on the clipboard.

## Requirements

- Windows 10 or 11
- One provider: a local model server, the Claude CLI, the Antigravity CLI, a Gemini API key or a Claude API key
- To build it: the .NET 10 SDK

The [Linux preview](#linux-preview) runs on GNOME with Wayland. It supports global shortcuts and desktop notifications. Build it from source using the instructions below.

## Install

Download `CopyFixPaste-<version>-win-x64-portable.zip` from the [releases](https://github.com/ristflo/CopyFixPaste/releases), unpack it anywhere and run `CopyFixPaste.exe`. It needs no .NET. The app has no main window; it adds an icon to the notification area. The first start takes a few seconds longer, because the exe unpacks WPF's native libraries into a cache folder.

On the first start CopyFixPaste asks two questions:

- **Settings**: with no settings found, start with the defaults or load a settings file (an export from another computer, or the `settings.json` of version 1.1). If CopyFixPaste 1.1 was used before, its settings are taken over without asking, and the 1.1 file is left unchanged, so 1.1 still runs.
- **Install CopyFixPaste for this user (recommended)** or **Run it from this folder**. Installing copies the exe, the documents and the settings to `%LOCALAPPDATA%\Programs\CopyFixPaste`, adds a Start-menu entry and an entry in Windows Settings > Apps > Installed apps, and needs no admin rights. CopyFixPaste then restarts from there and offers to delete the copy you started. "Run it from this folder" is remembered; **Install for this user** on the App page of Settings installs later.

Settings then open on the Modes page once. To start CopyFixPaste at sign-in, turn on **Start when you sign in to Windows** in Settings > App. This adds it to the per-user Run key and appears in Windows Settings > Apps > Startup. Only one instance runs per session: starting it again (from the Start menu, say) opens its Settings.

### Update

CopyFixPaste checks GitHub for a new version two minutes after it starts and then once a day (**Check for updates once a day** in Settings > App, on by default). **Check for updates** on the same page checks at once.

When there is a new version, a small window offers **Download and install**, **Skip this version** and **Remind me later**. After the daily check it appears in the corner of the screen once no rewrite runs, and it doesn't take the keyboard focus, so it can't catch what you are typing in another app; click it to use the keyboard there. **Remind me later**, or closing the window, asks again at the next daily check. A skipped version is not offered again, but a newer one is, and **Check for updates** still shows a skipped one. Until it is installed, the App page shows the new version with **Install now**, **Release notes** and **Skip this version**.

With **Install updates automatically** (off by default) a new version is installed without asking, as soon as no rewrite runs and Settings is closed. Turning it off also stops an update that is still waiting for that; the App page then offers it as usual. Exit never installs a waiting update.

An update downloads the release's portable zip into the `updates` folder next to the settings, checks it against the release's `.sha256` file and that the exe in it is CopyFixPaste in the release's version, and only then swaps the exe: the running one is renamed to `CopyFixPaste.exe.old`, the new one moves in, is compared once more with the one in the package and starts, and it deletes the old exe and the download. Without the checksum file, or if anything doesn't match, nothing is installed and the App page points to the release page, where you can download it by hand: quit CopyFixPaste and replace the exe.

### Uninstall

An installed copy is removed in Windows Settings > Apps > Installed apps, or with **Uninstall…** in Settings > App. A copy that runs from its own folder has **Delete this copy…** there instead. Both ask first, and then whether to delete your settings, statistics and logs too; that answer also removes the API keys from Windows Credential Manager. Only CopyFixPaste's own files are deleted, each by its name: the exe, its README, license files and, if you chose so, the settings, statistics, logs and downloaded updates. In a folder CopyFixPaste didn't install itself into, a license file is deleted, or replaced by an update, only if its text is one that came with CopyFixPaste. A folder is removed only when nothing else is left in it and it is CopyFixPaste's own (the install folder, or one named CopyFixPaste…), so a copy in Downloads or on the Desktop leaves those folders alone. The removal runs in a small script after CopyFixPaste has exited, since a running exe can't be deleted. The Start-menu entry, the start-up entry and the installed-apps entry are removed only when they belong to that copy.

## Build

```
dotnet build CopyFixPaste.slnx -c Release
dotnet test CopyFixPaste.slnx -c Release --no-build
tools\make-portable.ps1
```

`tools\make-portable.ps1` runs the tests, publishes a single self-contained `CopyFixPaste.exe` and packs it with this README, the license and the third-party licenses into `dist\CopyFixPaste-<version>-win-x64-portable.zip`. Next to it, it writes `<zip>.sha256` (the hash and the file name, as `sha256sum` writes them). A release needs both files: the updater installs nothing without the checksum. The script stops if the zip holds anything else, or a license text that isn't listed in `KnownLicenses` in `AppFiles.cs`, by which uninstall and update recognise it; add its hash there, for example after a .NET update. `tools\package-checks.tests.ps1` tests these checks on dummy files.

## Use

| Action | Default shortcut | What it does |
| --- | --- | --- |
| Rewrite selection | Ctrl+Shift+Alt+F | Copies the selected text, rewrites it and pastes the result over the selection. |
| Rewrite clipboard | Ctrl+Shift+Alt+V | Rewrites the text on the clipboard and copies the result. Sends no keystrokes. |

Each rewrite uses a mode: a prompt, optionally with its own provider, model and thinking level. There are four modes to start with; Settings can change them and add more.

| Mode | Purpose |
| --- | --- |
| Grammar only | Fixes spelling and obvious grammar mistakes. |
| Improve text | Fixes grammar and improves the flow, close to the original. |
| Professional rewrite | Rewrites the text in a short, professional style. |
| Generate prompt | Turns the text into a structured prompt. |

The two main shortcuts use the default mode (Improve text unless you change it), show a popup or wait for a second key; **When a main shortcut is pressed** in Settings > Shortcuts sets which. The popup appears at the pointer and lists the modes with the provider and model each would use. In the popup, press a mode's number or its underlined letter, or click it. Esc or a click elsewhere cancels. Each mode can also have two shortcuts of its own: one rewrites the selection, the other the clipboard, with that mode.

With **Wait for a second key** (off by default), a main shortcut waits briefly for the key of a mode: Ctrl+Shift+Alt+F and then P rewrites the selection with Generate prompt. The text is copied during the wait, but nothing is sent until the mode is known. The default mode is used when no second key comes within the **Longest wait** (500 ms; 100 to 10,000), or at once when you press the shortcut again. Esc cancels. The second keys are G (Grammar only), I (Improve text), R (Professional rewrite) and P (Generate prompt); change them, or add one to your own modes, on the Modes page. They can include Ctrl, Alt, Shift and Win. You may keep holding the shortcut's own Ctrl, Shift and Alt while you press the second key. During the wait, the working indicator stands still at the pointer, keys don't reach the app in front, and keys that belong to no mode are ignored. Rewrites from the tray menu don't wait.

A spinner follows the pointer while the provider works, and a short notification at the bottom right reports the outcome: green **Rewritten** (or **Result copied**) when it is done, yellow **New text on clipboard** when the result couldn't replace your text, and red when something went wrong: **Rewrite failed** (a timeout, for example), **No text to rewrite**, **Text too long**, **Result not copied** or **Result not pasted**. Point at the tray icon to see why for the last yellow or red one. **Show a notification when a rewrite is done** in Settings > App turns off the green and grey ones; yellow and red are always shown. Instead of the spinner, Settings > App offers a progress bar below the pointer. It fills towards the time that rewrites of similar length with the same provider, model and thinking level took before. Until there are enough of them, it uses a typical time for the provider. If opening the connection to the provider takes longer than half a second, because the network is slow or has problems, the spinner and the progress bar turn yellow, and the bar stands still until the connection is made. (The Claude and Antigravity CLIs connect by themselves, so their waits are not shown.) Starting a new rewrite cancels the one that is running.

The tray menu has **Rewrite clipboard**, **Rewrite clipboard with** (a mode), **Copy last result**, **Cancel rewrite**, **Settings** and **Exit**. Click the icon to open Settings; right-click it for the menu. **Copy last result** puts the most recent result back on the clipboard; use it when a result was not copied or you have copied something else since.

## Settings

Click the tray icon to open Settings. The global shortcuts keep working while it is open and use the saved settings until you save; only while you are recording a shortcut are they switched off, so that the keys you press reach the recorder. **Save** (or Ctrl+S) appears once you have changed something that can be saved; while a value isn't valid, the bottom of the window says what to fix instead. Save saves nothing if a shortcut can't be registered.

| Page | What it holds |
| --- | --- |
| Modes | The list of modes (add, duplicate, delete, drag or Alt+Up/Down to reorder) and, for the selected one, its name, prompt, provider, model, thinking level, expected result length, its two shortcuts and, if the main shortcuts wait for one, its second key. Thinking levels the provider can't do are greyed out, with the reason in the hover help. |
| Shortcuts | The two main shortcuts, what they do (default mode, popup or wait for a second key), the default mode and an overview of every shortcut with any conflict. |
| Providers | The default provider and each provider's key, URL, path or model. **Check connection** tests the provider selected in the list. |
| Capture & clipboard | Keystrokes, paste-back, confirmation, the character limit, the apps that get no keystrokes, and the clipboard history settings. |
| Statistics | Whether rewrites are counted, and the counts: rewrites, words, tokens and the average time, with a chart by day, week, month or year. Point at a column for its details. **Reset statistics…** deletes the counts, and says so if the file couldn't be written. |
| App | Start with Windows, hover help, notifications, the working indicator, updates (daily check, **Check for updates**, install, release notes, skip), installation (install, uninstall, delete), and the settings file (open, export, import, reset). |
| About | The version (also in the title bar), the author, the license and a link to the project page. |

Pointing at a setting shows what it does; **Show help when pointing at a setting** turns that off. When the settings format changes (after an update or an import), changed settings are marked **Updated** for three days and their pages carry a dot; the bar at the top lists them.

**Conflict warnings**: a shortcut that another shortcut of CopyFixPaste already uses can't be saved. With **Warn about shortcut conflicts** on (the default), Settings and the start-up notification also name keys that Windows or common apps use (such as Win+V or VS Code's Ctrl+Shift+P), warn that Ctrl+Alt is AltGr on many keyboard layouts; Settings also says when another app holds the keys right now.

**Windows clipboard**: the two Windows settings, clipboard history (Win+V) and syncing across devices, are the same ones as in Windows Settings > System > Clipboard; CopyFixPaste writes them only when you change them and save. When your organisation's policy turns a feature off, its switch is disabled. If Win+V doesn't show the history at once after turning it on, sign out and in again.

**Colours**: the windows follow the app mode chosen in Windows Settings > Personalization > Colors, light or dark, and a contrast theme from Accessibility > Contrast themes, also while they are open. The popup and the questions at the pointer are dark in both app modes.

## When the result is pasted

Rewrite selection always copies the result to the clipboard first. It then pastes it over the selection only if all of these hold:

- **Paste the result over the selection** is on in Settings (the default).
- You have not clicked or pressed a key since the text was copied. Clicks on CopyFixPaste's own windows don't count, and neither do the keys that answer its questions before the text is sent.
- CopyFixPaste could check for clicks and keys, which it does only between the copy and the paste.
- The original window, and the control that had the focus, is still in front.
- No modifier key stays held down (it waits up to one second for you to release the shortcut).
- The clipboard still holds the result.

Otherwise the yellow notification says **New text on clipboard**, and the result stays on the clipboard for you to paste; the tray icon's tooltip says why. If the clipboard changed while the provider was working, the result is not copied either; use **Copy last result**.

These checks have limits: input that other programs create (macro and remapping tools) is not seen as yours, and Windows can end the check without telling CopyFixPaste when the computer is very busy. An app that changes its own text or moves the cursor by itself in the meantime isn't noticed either.

The result is plain text; formatting is not kept. Undo a paste with Ctrl+Z in the app.

## Providers

Choose the default provider in Settings, and a different one per mode if you like. **Check connection** tests a provider with the values entered, before you save.

| Provider | Needs | Notes |
| --- | --- | --- |
| Local model | A running Ollama, llama.cpp or vLLM server and its URL | Uses the model that is running and never loads or unloads one. The preferred model matters only when several are running. If the server doesn't say which models are running, nothing is sent. |
| Claude CLI | Claude Code installed and signed in | Runs a separate `claude -p` without tools, MCP servers, your `CLAUDE.md` or a saved session. It uses the CLI's own login and does not affect an open conversation. CopyFixPaste reads the CLI's JSON output, so an answer that was cut off or failed is recognised and never pasted. |
| Antigravity CLI | The Antigravity CLI (`agy`) installed and signed in | Runs a separate `agy -p` in an empty folder with your Google sign-in. This is the way to use Gemini models without an API key: Google replaced the Gemini CLI with it in 2026. |
| Gemini API | A Gemini API key | This is Google's public API with its own key. To use your Google sign-in instead, choose the Antigravity CLI. |
| Claude API | An Anthropic API key | The default model is `claude-haiku-5-5`. Use `claude-sonnet-5-5` or `claude-opus-5-5` for harder prompts. |

The local server URL defaults to `http://127.0.0.1:11434`, Ollama's port. llama.cpp's `llama-server` listens on 8080 by default and vLLM on 8000. A trailing `/v1` is accepted. Enter the final server address because provider requests do not follow HTTP redirects. With the thinking level Default or Off, the request asks the model not to think, because a rewrite should come back quickly; Low, Medium and High ask for that much reasoning. Some Gemini models can't turn thinking off; for them, Off asks for the lowest level they have.

The Claude CLI is looked for on `PATH`, in `%USERPROFILE%\.local\bin` and in `%APPDATA%\npm`. Set its path in Settings if it is elsewhere.

The Antigravity CLI is looked for on `PATH` and in `%LOCALAPPDATA%\agy\bin`, where its installer puts it. Unlike the Claude CLI, it can't be told to run without tools or with its own system prompt, so the mode's prompt and the text are sent together as the `-p` argument. This limits the text to about 30,000 characters. Actions you haven't approved in its settings are refused, and its empty working folder gives it no files to read. Its model IDs, such as `gemini-4-hydrogen-low`, are listed by `agy models`; leave the model empty for its default. A rewrite takes 10 to 20 seconds. The CLI saves every run as a conversation, which holds the text, so CopyFixPaste asks the CLI to delete it once the result is back. Cancellation, an early exit or a failed cleanup can leave one behind; `agy conversations list` shows them and `agy conversations clean` removes them.

API keys are stored in Windows Credential Manager as `CopyFixPaste/Anthropic` and `CopyFixPaste/Gemini`, never in the settings file or an export of it. Each provider reads only its own key. The Claude API provider always uses Anthropic's own address, whatever `ANTHROPIC_BASE_URL` says.

## Limits

- Terminals receive no keystrokes, because Ctrl+C interrupts the running program there. The list of such apps is in Settings. Windows that run as administrator receive none either, because Windows blocks input from normal apps. In both cases, copy the text yourself and use Rewrite clipboard.
- Rewrite selection makes the source app copy your selection. That copy replaces your previous clipboard item and appears in the clipboard history as usual, even if you cancel. Use Rewrite clipboard when the previous item matters.
- While a window that runs as administrator is in front, Windows doesn't show CopyFixPaste the second key: that window receives it, and the default mode is used when the wait is over.
- In VS Code, Ctrl+C with no selection copies the whole line, so Rewrite selection then rewrites that line.
- Apps that give Ctrl+C or Ctrl+V another meaning need the Ctrl+Insert and Shift+Insert pair, which you can choose in Settings.
- **Long texts**: a rewrite replaces the whole text or nothing. Before sending, CopyFixPaste checks that the text fits the model (a local server is asked for its context size) and says so at the pointer when it doesn't; nothing is sent then. A response that shows the model saw only part of the text changes nothing. For modes whose **Expected result length** is *About the same as the text* (Grammar only, Improve text and new modes), a result much shorter or longer than a text of over 400 characters is not pasted without asking.
- Rewrite selection was tested in the VS Code editor, in the Claude Code, Codex and Antigravity panels, in browsers and in the Codex app.

## Privacy

- The text goes only to the provider you selected. With a local model it stays on the machine the server runs on.
- CopyFixPaste asks before sending when it can't verify which app copied the text, and when the text is longer than the character limit (4,000 by default). **Confirm the text and provider before sending** makes it ask every time.
- **Keep the rewritten text in the clipboard history** controls only the text CopyFixPaste writes. The two Windows clipboard switches in Settings change Windows' own settings and affect everything you copy.
- The log holds stages, durations and error types. It never holds text, prompts, model output or keys.
- The update check is one request to `api.github.com` for the latest release, with the generic User-Agent `CopyFixPaste-Updater` and nothing about you or your settings. Updates are downloaded only over HTTPS from GitHub (`github.com` and its download hosts). Turn off **Check for updates once a day** to stop the check.
- The statistics file holds counts per day (rewrites, failures, words, tokens, total time) while **Collect statistics** is on. It also keeps the timing of recent rewrites even with statistics off: the time, provider, model, thinking level, number of characters in and out, duration and whether it worked. These timings drive the progress bar's estimate; the file holds no text. Reset statistics deletes the counts and keeps the timings.

| File | Path |
| --- | --- |
| Settings | `CopyFixPaste.settings.jsonc` next to the exe, or in `%LOCALAPPDATA%\CopyFixPaste` when the exe's folder is not writable (the previous version is kept as `CopyFixPaste.settings.jsonc.bak`) |
| Log | `logs\CopyFixPaste.diagnostics.log` in the same folder as the settings (moved to `CopyFixPaste.diagnostics.1.log` above 256 KB) |
| Statistics | `CopyFixPaste.stats.json` in the same folder as the settings (a damaged file is renamed to `CopyFixPaste.stats.damaged-<time>.json` and a new one started) |
| Updates | `updates\` in the same folder as the settings, while an update is downloaded and installed (the zip, its `.sha256` and the unpacked `CopyFixPaste-<version>` folder); emptied after it |
| Installed program | `%LOCALAPPDATA%\Programs\CopyFixPaste`, with `CopyFixPaste.lnk` in the Start menu's Programs folder and the entry `HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\CopyFixPaste` |

## Troubleshooting

| Problem | What to do |
| --- | --- |
| "Shortcut not available" at start-up | Another app has registered the shortcut. Choose a different one in Settings; the overview on the Shortcuts page shows each shortcut's status. A global shortcut overrides the same keys in every app, so check your editor's shortcuts first (VS Code: Ctrl+K Ctrl+S). |
| "Claude CLI not found" or "Antigravity CLI not found" | Run `where claude` or `where agy` in a terminal and enter the path in Settings. |
| "… needs a sign-in" | Run `claude` or `agy` once in a terminal and sign in. |
| "No model is running" | Start a model on the local server. CopyFixPaste does not load one. |
| A text is "too long" for an Ollama model that should fit it | CopyFixPaste uses the context Ollama loaded the model with: `context_length` in `/api/ps`, else the model's `num_ctx`, else Ollama's default of 4,096 tokens. An older Ollama started with a larger `OLLAMA_CONTEXT_LENGTH` reports neither, so the check assumes 4,096. Update Ollama, or set `num_ctx` in the model's Modelfile. |
| "Save your settings first" when installing | The settings came from the backup, because the file was damaged or missing. Check them in Settings and save; then install. |
| "The app copied nothing" | Select text first. If the window runs as administrator or is a terminal, copy the text and use Rewrite clipboard. |
| The result was not pasted, or a red notification appeared | Point at the tray icon: its tooltip gives the reason. A result is on the clipboard, or under **Copy last result**. |
| An update failed | The App page says why. Unless it says otherwise, nothing was changed; download the new version from the release page, quit CopyFixPaste and replace the exe. |
| CopyFixPaste doesn't start after an update | The update keeps the previous exe as `CopyFixPaste.exe.old` until the new one has started. End any `CopyFixPaste.exe` in Task Manager, rename `CopyFixPaste.exe` to something else and `CopyFixPaste.exe.old` back to `CopyFixPaste.exe`, and start it. |
| Starting CopyFixPaste does nothing | It is already running: the second start opens its Settings. Version 1.1, if it still runs, holds the same lock; quit it from its tray menu first. |
| Anything else | Read the log. Each rewrite writes its stages and the type of any error. |

## Linux (preview)

A first version for Linux does the rewrite itself but has no windows yet: no Settings, no popup and no tray icon. It is tested on Ubuntu 26.04 with GNOME 50 on Wayland. There is no package; build it with the .NET 10 SDK and run it in a terminal on the desktop:

```bash
dotnet build Linux -c Release
Linux/bin/Release/net10.0/copyfixpaste
```

1. The first start opens two dialogs of the desktop. In "Remote Desktop", turn on **Allow Remote Interaction** and **Allow Clipboard Access**, keep **Remember This Selection** on and choose **Share**. CopyFixPaste needs this to press Ctrl+C and Ctrl+V in other apps; nothing is shared with other computers. In the second dialog, add the shortcuts. Later starts ask nothing.
2. When the terminal says "Ready", select text in an app and press the shortcut. Ctrl+C in the terminal ends CopyFixPaste.

The settings are in `~/.local/share/CopyFixPaste/CopyFixPaste.settings.jsonc`, in the same format as on Windows, so you can copy the file from there. Change it in a text editor and start CopyFixPaste again. API keys are kept in the desktop's password store: `copyfixpaste --set-key claude` or `--set-key gemini` saves one, `--delete-key` deletes it. `--forget-permission` makes the next start ask for the permission again.

Messages and questions appear as notifications. GNOME shows their buttons (**Cancel**, **Copy last result**) when the pointer is on them. With the popup turned on in the settings, a notification offers the default mode and two more. If `ConfirmBeforeSending` is on, a separate notification shows the character count and selected provider. Only **Send** confirms the request. The text itself stays out of notifications.

Wayland keeps apps apart, so some protections of the Windows version are missing:

- CopyFixPaste can't see which app is in front. In a terminal, the copy keystroke Ctrl+C stops the running program. Set `"CopyKeystroke": "Ctrl+Insert"` if you often have a terminal in front.
- It can't see whether you clicked or typed while waiting, and pastes into the app that is then in front. Wait for the result before you go on, or set `"PasteResult": false` to get it on the clipboard only.
- The result stays on the clipboard only while CopyFixPaste runs.
- **Wait for a second key** has no effect: the main shortcuts use the default mode at once.
- Shortcuts with keys that differ between keyboard layouts, such as `Oem3`, don't work.

## Development

| Folder | Contents |
| --- | --- |
| `App.xaml.cs` and `App.*.cs` | Windows startup and shutdown, tray and shortcut handling. `App.Installation.cs`, `App.Updates.cs` and `App.OperationUi.cs` connect the corresponding services and windows. |
| `Shared` | The library `CopyFixPaste.Shared`: everything that needs no Windows. It builds and passes its tests on Linux too, for the Linux app. The next five rows describe it. |
| `Shared\Core` | The rewrite itself: `OperationCoordinator`, selection capture, paste-back, shortcut parsing, prompt format, response parsers, word counts and the completion estimate. `ProviderParsers.Local.cs`, `ProviderParsers.Cloud.cs` and `ProviderParsers.Cli.cs` group response handling by protocol. |
| `Shared\Configuration` | The config model (`AppConfig` and its sections), finding, loading, saving and migrating the config file, and change notices. |
| `Shared\Services\Llm` | The providers. |
| `Shared\Services\Statistics` | The statistics file. |
| `Shared\Services\Updates` | The update check, download and exe swap. |
| `Linux` | The Linux app `copyfixpaste`. `Linux\Desktop` reaches the desktop through D-Bus: the XDG desktop portal for shortcuts, keystrokes and the clipboard, notifications, and the Secret Service for API keys. It compiles on Windows too. |
| `Services` | Windows: clipboard, input, global shortcuts, Credential Manager, and install, uninstall and delete in `Services\Installation`. |
| `UI` | The Settings window (split by page into `SettingsWindow.*.cs`, styled by `Theme.xaml` with the colours of `Palette.*.xaml`, which `Appearance.cs` picks, and with hover texts in `HelpTexts.cs`), the mode popup, the prompts at the pointer, the confirmation dialog, the update question, the notification, the two working indicators, the statistics chart and the tray icon. |
| `Assets` | The icons as SVG, and the tray icons made from them. `copy-check.svg` is the tray icon; `app-icon.svg` and, for small sizes, `app-icon-small.svg` are the program icon, `app.ico`. Run `tools\make-icons.ps1` after changing an SVG, and again with `-DocsFolder docs\icons` for the copies in `docs\icons`. |
| `tests` | xunit tests: `CopyFixPaste.Shared.Tests` for the shared library, on Windows and Linux (`dotnet test tests/CopyFixPaste.Shared.Tests`), `CopyFixPaste.Linux.Tests` for the parts of the Linux app that need no desktop, and `CopyFixPaste.Tests` for the Windows app. `tests/linux-desktop/run.sh`, on Linux only, tests the Linux app end to end in an invisible GNOME session of its own, with a real text editor and a stand-in for the AI model. |

`OperationCoordinator` runs one rewrite: capture (with the wait for a second key, `SecondKeyListener`, next to it), confirmation and mode choice, the check that the text fits the model, provider call, the check of the result's length, clipboard commit and paste-back. It reaches the clipboard, keyboard input, the provider and the windows only through interfaces (`IClipboardGateway`, `IInputEnvironment`, `ITextProvider`, `IOperationUi`) and takes time from a `TimeProvider`, so the tests replace Windows with fakes and run without waiting. Provider tests use stub HTTP servers and a stub `claude.cmd`.

The mode's prompt is sent as the system prompt and the text as the user message, wrapped in `<text>` tags (`<text1>` and so on when the text or the prompt has such tags itself), so that text which reads like a question or an instruction is rewritten and not answered.

The version is major.minor.patch, always with all three numbers, and set in `Directory.Build.props`, for all projects; `app.manifest` repeats it with a fourth number, 0. Raise the patch number for fixes, the minor one for new features and the major one for changes that break settings or habits; the numbers after it start again at 0. A release is tagged `v<version>` and carries the portable zip and its `.sha256` file; the updater compares the tag with the running version. Only the name of the zip leaves out a patch number of 0 (`CopyFixPaste-2.12-…` for 2.12.0), because versions up to 2.11.3 look for exactly that name. Attach the `.sha256` file before the zip, and check that a zip already attached to the release has the same SHA-256 as the local one (GitHub shows it as the asset's digest); if not, replace both files.

Command-line arguments, used by the app itself: `--uninstall` (the uninstall entry in Windows), `--after-update <old version>` and `--wait-pid <pid>` (the updater and the installer start the new copy with these; it waits up to 15 seconds for the old process to exit and up to 30 seconds for its single-instance lock), and `--settings` (open Settings after start; a second instance passes it to the running one). A build of the source tree (a `CopyFixPaste.csproj` in the exe's folder or up to five folders above it) never installs, uninstalls, deletes or updates itself. Install and removal work only with the files `AppFiles` names; their tests run in temporary folders with a test registry key, and the cleanup script is tested as text, never run.

Property names and values in `AppConfig` and its sections are the file format; keep a property's name when you rename it in code. `ConfigVersion` is the version of that format, independent of the app version. Every change of a default or of a setting's meaning raises `ConfigVersion` and adds a step to `ConfigMigrator` that reports the change as change notices, which Settings highlights for three days. The app version that wrote or migrated the file is recorded, but never used to decide on a migration. Unknown properties, written by a newer version, are kept when the file is saved. The build runs the .NET analyzers and the rules in `.editorconfig`, and must finish without warnings.

## License

Copyright © 2026 [ristflo](https://github.com/ristflo). CopyFixPaste is free software under the MIT License; see [LICENSE](LICENSE). The libraries it includes, and their licenses, are listed in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).
