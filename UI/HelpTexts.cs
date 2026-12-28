using CopyFixPaste.Configuration;

namespace CopyFixPaste;

/// <summary>
/// The hover help of the Settings window, by field key. A key is the config path of the setting where there is one
/// ("Shortcuts.MainShortcutBehavior", "Modes[*].Thinking"), so the same key finds the change notices. A test checks
/// that every key used in XAML has a text here.
/// </summary>
internal static class HelpTexts
{
    private static readonly Dictionary<string, string> Texts = new(StringComparer.Ordinal)
    {
        // Pages
        ["Tabs.Modes"] = "Your modes: a prompt with its own provider, model, thinking level and shortcuts.",
        ["Tabs.Shortcuts"] = "The two main shortcuts, what they do, and an overview of every shortcut with its conflicts.",
        ["Tabs.Providers"] = "The AI providers, their models and API keys.",
        ["Tabs.Capture"] = "How Rewrite selection copies and pastes, and the clipboard history.",
        ["Tabs.Statistics"] = "Statistics about your rewrites, kept only on this computer.",
        ["Tabs.App"] = "Start-up, help, notifications, updates, installation and the settings file.",
        ["Tabs.About"] = "The version, the author, the license and the project page.",

        // Window
        ["Window.Save"] = "Saves the settings and registers the shortcuts (Ctrl+S). Shown when you have changed something that can be saved. If a shortcut can't be registered, nothing is saved.",
        ["Window.Cancel"] = "Closes the window without saving (Esc).",
        ["Window.ShowChanges"] = "Lists what the update of the settings changed.",
        ["Window.InfoBarClose"] = "Hides this bar for good; it comes back only for a later update of the settings. The changed settings stay highlighted.",

        // Modes
        ["Modes.List"] = "Drag a mode, or press Alt+Up or Alt+Down, to change the order. The popup lists the modes in this order, " +
                         "numbered 1 to 9. The star marks the default mode.",
        ["Modes.Add"] = "Adds a new mode after the selected one.",
        ["Modes.Duplicate"] = "Adds a copy of the selected mode, without its shortcuts.",
        ["Modes.Delete"] = "Deletes the selected mode. The last mode can't be deleted.",
        ["Modes.MoveUp"] = "Moves the selected mode up (Alt+Up).",
        ["Modes.MoveDown"] = "Moves the selected mode down (Alt+Down).",
        ["Modes.IsDefault"] = "The main shortcuts use the default mode unless they ask with the popup. To change it, make another mode the default.",
        ["Modes.RestorePrompt"] = "Puts back the prompt this built-in mode came with.",
        ["Modes[*].Name"] = "The name in the popup, the tray menu and the messages. Each mode needs a different name.",
        ["Modes[*].Prompt"] = "The instruction sent to the model as the system prompt. Your text follows as the user message, so text that " +
                              "reads like a question is rewritten, not answered.",
        ["Modes[*].Provider"] = "Which AI provider rewrites with this mode. Default uses the default provider on the Providers tab.",
        ["Modes[*].Model"] = "Default uses the provider's model on the Providers tab. Pick another ID or type any ID the provider accepts.",
        ["Modes[*].Thinking"] = "How much the model may think before it answers. More thinking takes longer. Default sends what " +
                                "CopyFixPaste 1.1 sent: no thinking setting for the APIs and CLIs, thinking off for a local model. " +
                                "Off asks for the least the model accepts, since some can't switch thinking off. " +
                                "Levels the provider can't use are greyed out.",
        ["Modes[*].ExpectedLength"] = "With \"About the same\", a result much shorter or longer than your text is not pasted until you " +
                                      "confirm it, since the model may have stopped early. Use \"Any length\" for modes that summarise or expand.",
        ["Modes[*].SelectionShortcut"] = "Copies the selected text, rewrites it with this mode and pastes the result over it. " +
                                         "Click the box and press the keys; Backspace clears, Esc keeps the old keys. Always active when set.",
        ["Modes[*].ClipboardShortcut"] = "Rewrites the text on the clipboard with this mode, without sending keystrokes. " +
                                         "Click the box and press the keys. Always active when set.",
        ["Modes[*].SecondKey"] = "Press this key right after a main shortcut to rewrite with this mode. With or without Ctrl, Alt, Shift or " +
                                 "Win. Click the box and press the key; Backspace clears, Esc keeps the old one.",

        // Shortcuts
        ["Shortcuts.RewriteSelection"] = "Copies the selected text, rewrites it and pastes the result over it. A global shortcut overrides " +
                                         "the same keys in every app, so check your editor's shortcuts first (VS Code: Ctrl+K Ctrl+S).",
        ["Shortcuts.RewriteClipboard"] = "Rewrites the text on the clipboard and copies the result, without sending keystrokes. " +
                                         "Also in the tray menu.",
        ["Shortcuts.Clear"] = "Removes this shortcut.",
        ["Shortcuts.MainShortcutBehavior"] = "Use the default mode: the two main shortcuts rewrite at once. Ask with the popup: they show " +
                                             "the modes at the pointer. Wait for a second key: press a mode's second key right after the shortcut.",
        ["Shortcuts.SecondKeyWaitMs"] = "How long a main shortcut waits for a mode's second key before it uses the default mode; the text is " +
                                        "already copied meanwhile. Press the shortcut again to use the default mode at once, or Esc to cancel. " +
                                        "Other keys are ignored.",
        ["Shortcuts.DefaultModeId"] = "The mode the two main shortcuts use when they don't ask, or when no second key is pressed in time.",
        ["Shortcuts.WarnAboutConflicts"] = "Warns about keys that popular apps or Windows use, keys another program holds right now, and " +
                                           "Ctrl+Alt, which is AltGr on many keyboards. Shortcuts that can't be registered are always reported.",
        ["Shortcuts.Overview"] = "Every shortcut that is set, with what it runs. Point at a status to read all its warnings.",

        // Providers
        ["Providers.Default"] = "The provider of every mode set to Default.",
        ["Providers.List"] = "Choose a provider to see and change its settings.",
        ["Providers.Check"] = "Checks the selected provider with the values shown here, including a key you typed but haven't saved.",
        ["Providers.RemoveKey"] = "Removes the saved key from Windows Credential Manager when you save.",
        ["Providers.ClaudeApi.Key"] = "Your Anthropic API key. It is stored in Windows Credential Manager, never in the settings file.",
        ["Providers.ClaudeApi.Model"] = $"The model of modes set to Default. Any model ID your account can use. The default is {ProviderSettings.DefaultAnthropicModel}.",
        ["Providers.Gemini.Key"] = "Your Gemini API key. It is stored in Windows Credential Manager, never in the settings file.",
        ["Providers.Gemini.Model"] = $"The model of modes set to Default. Any model ID your account can use. The default is {ProviderSettings.DefaultGeminiModel}.",
        ["Providers.Local.Url"] = $"The address of Ollama, llama.cpp or vLLM, for example {ProviderSettings.DefaultLocalUrl}.",
        ["Providers.Local.Model"] = "CopyFixPaste uses the model that is running and never loads or unloads one. The preferred model " +
                                    "matters only when several are running. Open the list to see the running models.",
        ["Providers.ClaudeCli.Path"] = "Empty: search PATH, %USERPROFILE%\\.local\\bin and %APPDATA%\\npm. Runs a separate 'claude -p' " +
                                       "without tools, MCP servers, your CLAUDE.md or a saved session.",
        ["Providers.ClaudeCli.Model"] = $"The model of modes set to Default. The default is {ProviderSettings.DefaultClaudeCliModel}; " +
                                        "empty uses the CLI's own default.",
        ["Providers.AntigravityCli.Path"] = "Empty: search PATH and %LOCALAPPDATA%\\agy\\bin. Runs a separate 'agy -p' in an empty folder " +
                                            "with your Antigravity sign-in; actions you haven't approved are refused.",
        ["Providers.AntigravityCli.Model"] = "Empty uses the CLI's own default; 'agy models' lists the models. Some models come in " +
                                             "variants that think more or less.",

        // Capture and clipboard
        ["Capture.CopyKeystroke"] = "The keys Rewrite selection sends to copy and to paste. Use the Insert pair for apps that give " +
                                    "Ctrl+C or Ctrl+V another meaning, and test it in the apps you use.",
        ["Capture.PasteResult"] = "The result is always copied. It is pasted only if you haven't clicked or typed while waiting and the " +
                                  "original window is still in front. Undo with Ctrl+Z in the app.",
        ["Capture.ConfirmBeforeSending"] = "Shows the text and the provider before anything is sent. CopyFixPaste always asks when it " +
                                           "can't verify which app copied the text.",
        ["Capture.CharacterLimit"] = "Asks before sending a longer text. A text too long for the model is never sent, whatever this says.",
        ["Capture.NoKeystrokeApps"] = "Process names, one per line. Terminals are listed because Ctrl+C stops the running program there. " +
                                      "In these apps, copy the text yourself and use Rewrite clipboard.",
        ["Clipboard.KeepHistory"] = "Lets the text CopyFixPaste writes appear in the Windows clipboard history (Win+V). Rewrite selection " +
                                    "also makes the app copy your selection, which appears there as usual.",
        ["Windows.ClipboardHistory"] = "A Windows setting: Windows keeps the last items you copied, and Win+V opens them. If Win+V doesn't " +
                                       "show the history right after you save, sign out of Windows and in again.",
        ["Windows.ClipboardSync"] = "A Windows setting: copied text is synced to your other devices. Needs a Microsoft account signed in to Windows.",
        ["Windows.ClipboardSettings"] = "Opens Settings > System > Clipboard in Windows.",

        // Statistics
        ["Statistics.Enabled"] = "Counts rewrites, words and tokens per day, only on this computer. The few timing values that make the " +
                                 "progress estimate are kept either way; they hold no text.",
        ["Statistics.Reset"] = "Deletes the counts of rewrites, words and tokens at once, after asking. The timing values that the " +
                               "progress bar's estimate uses are kept.",
        ["Statistics.Period"] = "Each column is a day of the last 30 days, a week of the last 26, a month of the last 24, or a year. " +
                                "The tiles add up the same range.",
        ["Statistics.Metric"] = "What the columns count: rewrites, the words of your texts, or tokens sent and received together.",
        ["Statistics.Rewrites"] = "Successful rewrites in the range. Point at a column to see the failed ones too.",
        ["Statistics.InputWords"] = "Words in the texts you rewrote. Chinese and Japanese characters count one word each.",
        ["Statistics.OutputWords"] = "Words in the results.",
        ["Statistics.Tokens"] = "Tokens sent to and received from the models, as the providers report them. ≈ means some are estimated " +
                                "at four characters per token, for providers that don't report them (the CLIs).",
        ["Statistics.AverageTime"] = "How long the provider took for a rewrite, on average, from sending the text to the answer.",

        // App
        ["App.StartWithWindows"] = "A Windows setting, listed in Windows Settings > Apps > Startup. After moving CopyFixPaste.exe, turn it on again.",
        ["Interface.HoverHelp"] = "Shows these explanations when you point at a setting. Warnings are shown either way.",
        ["Interface.ShowNotifications"] = "A short green notification at the bottom right says when a rewrite is done, a grey one when it was " +
                                          "cancelled or changed nothing. Shown either way: yellow when the result is only on the clipboard, " +
                                          "and red when something went wrong. Point at the tray icon to see why.",
        ["Interface.WorkingIndicator"] = "What shows at the pointer while a rewrite runs: a spinner, or a progress bar that fills " +
                                         "according to how long rewrites usually take.",
        ["Updates.CheckAutomatically"] = "Asks GitHub once a day whether a new version exists, and offers it: install it, skip this version, or be " +
                                         "reminded at the next check. Only the version is requested; nothing about you is sent.",
        ["Updates.InstallAutomatically"] = "Downloads, checks and installs a new version without asking, when no rewrite runs and Settings is " +
                                           "closed. CopyFixPaste then restarts by itself.",
        ["Updates.Status"] = "Whether a newer CopyFixPaste exists on GitHub. Updates are checked against a published checksum before " +
                             "they are installed.",
        ["Updates.CheckNow"] = "Asks GitHub now whether a new version exists, also one you skipped, and offers it if there is one.",
        ["Updates.InstallNow"] = "Downloads the new version, checks it against its published checksum and restarts CopyFixPaste with it. " +
                                 "Changes you haven't saved here are lost.",
        ["Updates.ReleaseNotes"] = "Opens the release page on GitHub, with what's new and the download.",
        ["Updates.Skip"] = "Stops offering this version. A newer one is offered again; Check for updates still shows this one.",
        ["Installation.Status"] = "Installed copies live in %LOCALAPPDATA%\\Programs\\CopyFixPaste, per user and without admin rights. A copy " +
                                  "can also run from any folder you unpacked it to.",
        ["Installation.Install"] = "Copies CopyFixPaste and its settings to %LOCALAPPDATA%\\Programs\\CopyFixPaste, adds it to the Start " +
                                   "menu and to Windows' installed apps, and restarts it from there. Save your changes here first.",
        ["Installation.Uninstall"] = "Removes CopyFixPaste, its Start-menu entry and start-up entry, after asking whether your settings go too. " +
                                     "Only CopyFixPaste's own files are deleted.",
        ["Installation.Delete"] = "Deletes this copy: its exe and its documents, after asking whether your settings go too. Only CopyFixPaste's " +
                                  "own files are deleted; the folder stays when it holds anything else.",
        ["Settings.Path"] = "The settings file. It lives next to CopyFixPaste.exe, or in %LOCALAPPDATA%\\CopyFixPaste when that folder is " +
                            "not writable.",
        ["Settings.OpenFolder"] = "Shows the settings file in File Explorer.",
        ["Settings.Export"] = "Saves a copy of the saved settings, for a backup or another computer. API keys are not included. " +
                              "The file CopyFixPaste itself uses and its backups can't be chosen.",
        ["Settings.Import"] = "Loads a settings file, also one of CopyFixPaste 1.1, into this window. Nothing changes until you save. " +
                              "API keys are not imported.",
        ["Settings.Reset"] = "Loads the default settings into this window. Nothing changes until you save.",
        ["Settings.Version"] = "The version of the settings file's format, and when and with which version of CopyFixPaste (in brackets) " +
                               "the file was created and last saved.",
    };

    /// <summary>The help text of a key, or null for a key without one.</summary>
    public static string? Get(string key) => Texts.GetValueOrDefault(key);
}
